using Baat.Application;
using Baat.Domain.Entities;
using Baat.Domain.Enums;
using Baat.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;

static class PeopleEndpoints
{
    public static void MapPeopleFeatures(this RouteGroupBuilder api)
    {
        api.MapGet("/profile", async (ChatDb db, ICurrentUser actor, PresenceTracker presence, CancellationToken ct) =>
        {
            var user = await Profiles(db).SingleAsync(u => u.Id == actor.UserId, ct);
            return Results.Ok(Profile(user, presence));
        });
        api.MapPut("/profile", async (ProfileUpdate input, ChatDb db, ICurrentUser actor, PresenceTracker presence,
            IHubContext<ChatHub> hub, CancellationToken ct) =>
        {
            var name = input.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 80 || name.Any(char.IsControl) || !Enum.IsDefined(input.Status))
                return Results.BadRequest("Enter a display name (1–80 characters) and a valid status.");
            var user = await db.Users.SingleAsync(u => u.Id == actor.UserId, ct);
            user.DisplayName = name;
            user.PresenceStatus = input.Status;
            user.HasPresencePreference = true;
            await db.SaveChangesAsync(ct);
            await hub.Clients.All.SendAsync("PeopleChanged", ct);
            return Results.Ok(Profile(user, presence));
        });
        api.MapGet("/contacts", async (ChatDb db, ICurrentUser actor, PresenceTracker presence, CancellationToken ct) =>
            (await Profiles(db).Where(u => u.Id != actor.UserId && u.AccountStatus == "Active").OrderBy(u => u.DisplayName).ToListAsync(ct))
                .Select(u => Profile(u, presence)));
        api.MapGet("/channels/{id:guid}/members", async (Guid id, ChatDb db, ICurrentUser actor, PresenceTracker presence, CancellationToken ct) =>
        {
            if (!await db.Members.AnyAsync(m => m.ConversationId == id && m.UserId == actor.UserId, ct)) return Results.NotFound();
            var ids = db.Members.Where(m => m.ConversationId == id).Select(m => m.UserId);
            var users = await Profiles(db).Where(u => ids.Contains(u.Id)).OrderBy(u => u.DisplayName).ToListAsync(ct);
            return Results.Ok(users.Select(u => Profile(u, presence)));
        });
        api.MapPost("/chats/{id:guid}/delivered", async (Guid id, DeliveryUpTo input, ChatDb db, ICurrentUser actor,
            IHubContext<ChatHub> hub, CancellationToken ct) =>
        {
            if (actor.UserId is not Guid user || !await db.Members.AnyAsync(m => m.ConversationId == id && m.UserId == user, ct) ||
                !await db.Messages.AnyAsync(m => m.ConversationId == id && m.Id == input.MessageId, ct)) return Results.NotFound();
            if (!await db.Set<DeliveryReceipt>().AnyAsync(r => r.MessageId == input.MessageId && r.UserId == user, ct))
            {
                db.Add(new DeliveryReceipt(input.MessageId, user));
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 }) { }
                await Notify(id, db, hub, ct);
            }
            return Results.NoContent();
        });
        api.MapGet("/chats/{id:guid}/receipts", async (Guid id, ChatDb db, ICurrentUser actor, CancellationToken ct) =>
        {
            if (!await db.Members.AnyAsync(m => m.ConversationId == id && m.UserId == actor.UserId, ct)) return Results.NotFound();
            // Each acknowledgment covers messages up to its timestamp/id, matching unread tracking.
            var members = await db.Members.Where(m => m.ConversationId == id).Select(m => new { m.UserId, m.JoinedAt }).ToListAsync(ct);
            var reads = await db.Set<ReadReceipt>().Where(r => r.Message.ConversationId == id).Select(r => new { r.UserId, r.Message.CreatedAt, r.MessageId }).ToListAsync(ct);
            var deliveries = await db.Set<DeliveryReceipt>().Where(r => r.Message.ConversationId == id).Select(r => new { r.UserId, r.Message.CreatedAt, r.MessageId }).ToListAsync(ct);
            var messages = await db.Messages.Where(m => m.ConversationId == id && m.SenderId == actor.UserId && m.DeletedAt == null)
                .Select(m => new { m.Id, m.CreatedAt }).ToListAsync(ct);
            return Results.Ok(messages.Select(m => {
                var recipients = members.Where(u => u.UserId != actor.UserId && u.JoinedAt <= m.CreatedAt).Select(u => u.UserId).ToArray();
                var read = recipients.Count(u => reads.Any(r => r.UserId == u && Covers(r.CreatedAt, r.MessageId, m.CreatedAt, m.Id)));
                var delivered = recipients.Count(u => deliveries.Any(r => r.UserId == u && Covers(r.CreatedAt, r.MessageId, m.CreatedAt, m.Id)) || reads.Any(r => r.UserId == u && Covers(r.CreatedAt, r.MessageId, m.CreatedAt, m.Id)));
                return new { MessageId = m.Id, Recipients = recipients.Length, Delivered = delivered, Read = read };
            }));
        });
    }
    static bool Covers(DateTimeOffset at, Guid id, DateTimeOffset messageAt, Guid messageId) => at > messageAt ||
        at == messageAt && new System.Data.SqlTypes.SqlGuid(id).CompareTo(new System.Data.SqlTypes.SqlGuid(messageId)) >= 0;
    // Avoid loading every picture's binary payload when refreshing people/presence.
    static IQueryable<ApplicationUser> Profiles(ChatDb db) => db.Users.AsNoTracking().Select(u => new ApplicationUser {
        Id = u.Id, DisplayName = u.DisplayName, UserName = u.UserName, AccountStatus = u.AccountStatus,
        PresenceStatus = u.PresenceStatus, HasPresencePreference = u.HasPresencePreference,
        LastSeenAt = u.LastSeenAt, AvatarVersion = u.AvatarVersion, IsAdmin = u.IsAdmin
    });
    static object Profile(ApplicationUser user, PresenceTracker presence) => new { user.Id, Name = user.DisplayName,
        UserName = user.UserName, Status = presence.StatusFor(user),
        PreferredStatus = PresenceTracker.PreferenceFor(user), user.LastSeenAt, user.AvatarVersion, user.IsAdmin };
    public static async Task Notify(Guid id, ChatDb db, IHubContext<ChatHub> hub, CancellationToken ct)
    {
        var recipients = await db.Members.Where(m => m.ConversationId == id).Select(m => m.UserId).ToArrayAsync(ct);
        await hub.Clients.Users(recipients.Select(user => user.ToString()).ToArray()).SendAsync("ReceiptsChanged", id, ct);
    }
}
record ProfileUpdate(string Name, PresenceStatus Status);
record DeliveryUpTo(Guid MessageId);
