using System.Data;
using Baat.Application;
using Baat.Domain.Entities;
using Baat.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Baat.Infrastructure;

public sealed class ChatStore(ChatDb db, ChatPublisher publisher, IFileStorageService files, ILogger<ChatStore> log) : IChatStore
{
    public Task<Result<MessageDto>> EditForSenderAsync(Guid actor, EditMessage request, CancellationToken ct) =>
        Mutate(actor, request.ConversationId, request.MessageId, request, ct);

    public Task<Result<MessageDto>> DeleteForSenderAsync(Guid actor, DeleteMessage request, CancellationToken ct) =>
        Mutate(actor, request.ConversationId, request.MessageId, null, ct);

    private async Task<Result<MessageDto>> Mutate(Guid actor, Guid conversationId, Guid messageId, EditMessage? edit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (!await db.Members.AnyAsync(m => m.ConversationId == conversationId && m.UserId == actor, ct))
            return Result<MessageDto>.Fail(ErrorCode.NotFound, "Message unavailable.");

        // Serialize edits/deletion of this row so an in-flight edit cannot restore deleted content.
        var message = await db.Messages.FromSqlInterpolated($"SELECT * FROM [dbo].[Messages] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {messageId} AND [ConversationId] = {conversationId} AND [SenderId] = {actor}")
            .Include(m => m.Attachments).SingleOrDefaultAsync(ct);
        if (message is null) return Result<MessageDto>.Fail(ErrorCode.NotFound, "Message unavailable.");
        await db.Entry(message).ReloadAsync(ct);
        if (edit is not null && message.DeletedAt is not null)
            return Result<MessageDto>.Fail(ErrorCode.NotFound, "Message was deleted.");
        if (edit is not null && (message.Type != MessageType.Text || message.Attachments.Count != 0))
            return Result<MessageDto>.Fail(ErrorCode.Invalid, "Only text and formatted messages can be edited.");
        if (edit is not null && edit.ExpectedUpdatedAt != message.UpdatedAt)
            return Result<MessageDto>.Fail(ErrorCode.Conflict, "This message changed elsewhere. Cancel and reopen Edit to load the latest version.");
        if (edit is null && message.DeletedAt is not null)
            return Result<MessageDto>.Ok(ToDto(message));

        var deletedFiles = edit is null ? message.Attachments.Select(a => a.StoragePath).ToArray() : [];
        if (edit is null)
        {
            message.Delete();
            db.RemoveRange(message.Attachments);
            message.Attachments.Clear();
        }
        else message.Edit(edit.Content, edit.RichContent);
        await db.SaveChangesAsync(ct);
        var recipients = await db.Members.Where(m => m.ConversationId == conversationId).Select(m => m.UserId).ToArrayAsync(ct);
        await tx.CommitAsync(ct);
        await publisher.PublishAsync(recipients, message, "MessageUpdated");
        foreach (var storagePath in deletedFiles)
        {
            if (!Guid.TryParse(storagePath, out var key)) continue;
            try { files.Delete(key); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning(ex, "Could not remove file {Key} for deleted message {MessageId}", key, messageId);
            }
        }
        return Result<MessageDto>.Ok(ToDto(message));
    }

    private static MessageDto ToDto(Message message) => new(message.Id, message.ConversationId, message.SenderId,
        message.Content, message.CreatedAt, message.DeletedAt is null ? message.Attachments
            .Select(a => new AttachmentDto(a.Id, a.FileName, a.ContentType, a.FileSize)).FirstOrDefault() : null,
        message.RichContent, message.UpdatedAt, message.DeletedAt);
    public async Task<bool> AddChannelMemberAsync(Guid actor, Guid channelId, Guid userId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var allowed = await db.Conversations.AnyAsync(c => c.Id == channelId &&
            c.Type == ConversationType.Channel && c.CreatedById == actor &&
            c.Members.Any(m => m.UserId == actor), ct);
        if (!allowed || !await db.Users.AnyAsync(u => u.Id == userId && u.AccountStatus == "Active", ct)) return false;
        var exists = await db.Members.AnyAsync(m => m.ConversationId == channelId && m.UserId == userId, ct);
        if (!exists)
        {
            db.Members.Add(new ConversationMember(channelId, userId));
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        if (!exists)
        {
            var recipients = await db.Members.Where(m => m.ConversationId == channelId).Select(m => m.UserId).ToListAsync(ct);
            foreach (var recipient in recipients) await publisher.ChannelAddedAsync(recipient);
        }
        return true;
    }
    public async Task CreateChannelAsync(Conversation channel, CancellationToken ct)
    {
        db.Add(channel);
        await db.SaveChangesAsync(ct);
    }

    public async Task<ConversationDto?> OpenDirectAsync(Guid actor, Guid contact, CancellationToken ct)
    {
        if (actor == contact) return null;
        var key = string.Concat(new[] { actor, contact }.Order().Select(id => id.ToString("N")));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource={key}, @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=10000;
            IF @result < 0 THROW 51000, 'Could not acquire DM lock.', 1;
            """, ct);
        var peer = await db.Users.Where(u => u.Id == contact && u.AccountStatus == "Active").Select(u => u.DisplayName).SingleOrDefaultAsync(ct);
        if (peer is null) return null;
        var dm = await db.Conversations.SingleOrDefaultAsync(c => EF.Property<string>(c, "DirectKey") == key, ct);
        if (dm is null)
        {
            dm = new Conversation("", ConversationType.DirectMessage, actor, true);
            dm.Members.Add(new(dm.Id, actor));
            dm.Members.Add(new(dm.Id, contact));
            db.Add(dm).Property("DirectKey").CurrentValue = key;
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(dm.Id, peer, dm.Type, true, ContactId: contact);
    }

    public async Task<IReadOnlyList<ConversationDto>> ListForMemberAsync(Guid actor, CancellationToken ct) =>
        await (from member in db.Members
               where member.UserId == actor
               let conversation = member.Conversation
               let lastRead = db.Set<ReadReceipt>()
                   .Where(r => r.UserId == actor && r.Message.ConversationId == member.ConversationId)
                   .OrderByDescending(r => r.Message.CreatedAt).ThenByDescending(r => r.MessageId)
                   .Select(r => r.Message).FirstOrDefault()
               select new ConversationDto(conversation.Id,
                   conversation.Type == ConversationType.Channel ? conversation.Name :
                       conversation.Members.Where(p => p.UserId != actor).Select(p => p.User.DisplayName).First(),
                   conversation.Type, conversation.IsPrivate,
                   conversation.Type == ConversationType.Channel && conversation.CreatedById == actor,
                   conversation.Messages.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
                       .Select(m => new MessagePreview(m.Id, m.SenderId,
                           m.Content.Length > 160 ? m.Content.Substring(0, 160) : m.Content,
                           m.Attachments.Select(a => a.FileName).FirstOrDefault(), m.CreatedAt, m.UpdatedAt)).FirstOrDefault(),
                   conversation.Messages.Count(m => m.DeletedAt == null && m.SenderId != actor && m.CreatedAt >= member.JoinedAt &&
                       (lastRead == null || m.CreatedAt > lastRead.CreatedAt ||
                        m.CreatedAt == lastRead.CreatedAt && m.Id.CompareTo(lastRead.Id) > 0)),
                   conversation.Type == ConversationType.DirectMessage
                       ? conversation.Members.Where(p => p.UserId != actor).Select(p => (Guid?)p.UserId).FirstOrDefault()
                       : null)).ToListAsync(ct);

    public async Task<bool> MarkReadAsync(Guid actor, Guid conversationId, Guid messageId, CancellationToken ct)
    {
        if (!await db.Members.AnyAsync(m => m.ConversationId == conversationId && m.UserId == actor, ct) ||
            !await db.Messages.AnyAsync(m => m.Id == messageId && m.ConversationId == conversationId, ct))
            return false;

        var receipts = db.Set<ReadReceipt>();
        if (await receipts.AnyAsync(r => r.UserId == actor && r.MessageId == messageId, ct))
            return true;

        receipts.Add(new ReadReceipt(messageId, actor));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Another tab acknowledged the same message.
        }
        return true;
    }

    public async Task<bool> AppendForMemberAsync(Message message, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (!await db.Members.AnyAsync(m => m.UserId == message.SenderId &&
            m.ConversationId == message.ConversationId, ct)) return false;
        db.Add(message);
        await db.SaveChangesAsync(ct);
        var recipients = await db.Members.Where(m => m.ConversationId == message.ConversationId)
            .Select(m => m.UserId).ToListAsync(ct);
        await tx.CommitAsync(ct);
        await publisher.PublishAsync(recipients, message);
        return true;
    }

    public async Task<IReadOnlyList<MessageDto>?> ReadForMemberAsync(Guid actor, Guid conversationId,
        MessageCursor? before, int take, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (!await db.Members.AnyAsync(m => m.UserId == actor && m.ConversationId == conversationId, ct)) return null;
        var query = db.Messages.Where(m => m.ConversationId == conversationId);
        if (before is not null)
            query = query.Where(m => m.CreatedAt < before.CreatedAt ||
                (m.CreatedAt == before.CreatedAt && m.Id.CompareTo(before.Id) < 0));
        var rows = await query.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Take(take).Select(m => new MessageDto(m.Id, m.ConversationId, m.SenderId, m.Content, m.CreatedAt,
                m.Attachments.Select(a => new AttachmentDto(a.Id, a.FileName, a.ContentType, a.FileSize)).FirstOrDefault(),
                m.RichContent, m.UpdatedAt, m.DeletedAt)).ToListAsync(ct);
        await tx.CommitAsync(ct);
        return rows;
    }
}
