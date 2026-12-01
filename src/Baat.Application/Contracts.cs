using Baat.Domain.Entities;
using Baat.Domain.Enums;

namespace Baat.Application;

public sealed record CreateChannel(string Name, bool IsPrivate = false);
public sealed record StartDirectMessage(Guid ContactId);
public sealed record SendMessage(Guid ConversationId, string Content, string? RichContent = null);
public sealed record EditMessage(Guid ConversationId, Guid MessageId, string Content, string? RichContent = null,
    DateTimeOffset? ExpectedUpdatedAt = null);
public sealed record DeleteMessage(Guid ConversationId, Guid MessageId);
public sealed record AddChannelMember(Guid ConversationId, Guid UserId);
public sealed record ListMyConversations();
public sealed record GetHistory(Guid ConversationId, MessageCursor? Before = null, int Limit = 50);
public sealed record MessageCursor(DateTimeOffset CreatedAt, Guid Id);
public sealed record MessagePreview(Guid Id, Guid SenderId, string Content, string? FileName, DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt = null);
public sealed record ConversationDto(Guid Id, string Name, ConversationType Type, bool IsPrivate, bool CanAddMembers = false,
    MessagePreview? Latest = null, int UnreadCount = 0, Guid? ContactId = null);
public sealed record AttachmentDto(Guid Id, string FileName, string ContentType, long FileSize);
public sealed record MessageDto(Guid Id, Guid ConversationId, Guid SenderId, string Content, DateTimeOffset CreatedAt,
    AttachmentDto? Attachment = null, string? RichContent = null, DateTimeOffset? UpdatedAt = null, DateTimeOffset? DeletedAt = null);
public sealed record HistoryPage(IReadOnlyList<MessageDto> Messages, MessageCursor? Next);

public enum ErrorCode { Invalid, Unauthenticated, NotFound, Conflict }
public sealed record Failure(ErrorCode Code, string Detail);
public sealed class Result<T>
{
    private Result(T? value, Failure? error) => (Value, Error) = (value, error);
    public T? Value { get; }
    public Failure? Error { get; }
    public bool Succeeded => Error is null;
    public static Result<T> Ok(T value) => new(value, null);
    public static Result<T> Fail(ErrorCode code, string detail) => new(default, new(code, detail));
}

public interface ICurrentUser { Guid? UserId { get; } }

public interface IChatStore
{
    Task<Result<MessageDto>> EditForSenderAsync(Guid actor, EditMessage request, CancellationToken ct);
    Task<Result<MessageDto>> DeleteForSenderAsync(Guid actor, DeleteMessage request, CancellationToken ct);
    Task<bool> AddChannelMemberAsync(Guid actor, Guid channelId, Guid userId, CancellationToken ct);
    // Insert channel and creator membership in one transaction.
    Task CreateChannelAsync(Conversation channel, CancellationToken ct);
    // Atomically get/create the private DM and both memberships for the unordered pair.
    // Return null for a missing contact. Project the peer's name for the caller.
    Task<ConversationDto?> OpenDirectAsync(Guid actor, Guid contact, CancellationToken ct);
    Task<IReadOnlyList<ConversationDto>> ListForMemberAsync(Guid actor, CancellationToken ct);
    Task<bool> MarkReadAsync(Guid actor, Guid conversationId, Guid messageId, CancellationToken ct);
    // Insert only if SenderId is currently a member, in the same transaction.
    Task<bool> AppendForMemberAsync(Message message, CancellationToken ct);
    // Scope to current membership in the read itself. Null for missing/inaccessible
    // conversations, empty list for accessible empty history. Return newest first,
    // strictly before the exclusive (CreatedAt, Id) cursor, at most take rows.
    Task<IReadOnlyList<MessageDto>?> ReadForMemberAsync(Guid actor, Guid conversationId,
        MessageCursor? before, int take, CancellationToken ct);
}
