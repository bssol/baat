using Baat.Application;
using Baat.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace Baat.Infrastructure;

public sealed class PresenceTracker
{
    private readonly Dictionary<Guid, HashSet<string>> connections = [];
    public bool IsOnline(Guid id) { lock (connections) return connections.ContainsKey(id); }
    public Baat.Domain.Enums.PresenceStatus StatusFor(ApplicationUser user) => !IsOnline(user.Id)
        ? Baat.Domain.Enums.PresenceStatus.Offline : PreferenceFor(user);
    public static Baat.Domain.Enums.PresenceStatus PreferenceFor(ApplicationUser user) =>
        user.HasPresencePreference || user.PresenceStatus != Baat.Domain.Enums.PresenceStatus.Offline
            ? user.PresenceStatus : Baat.Domain.Enums.PresenceStatus.Online;
    public void Add(string userId, string connection) { if (!Guid.TryParse(userId, out var user)) return; lock (connections) { if (!connections.TryGetValue(user, out var set)) connections[user] = set = []; set.Add(connection); } }
    public bool Remove(string userId, string connection) { if (!Guid.TryParse(userId, out var user)) return false; lock (connections) { if (!connections.TryGetValue(user, out var set)) return false; set.Remove(connection); if (set.Count != 0) return false; connections.Remove(user); return true; } }
}

[Authorize]
public sealed class ChatHub(PresenceTracker presence, ChatDb db) : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (Context.UserIdentifier is { } user) presence.Add(user, Context.ConnectionId);
        await Clients.All.SendAsync("PeopleChanged");
        await base.OnConnectedAsync();
    }
    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.UserIdentifier is { } user && presence.Remove(user, Context.ConnectionId) && Guid.TryParse(user, out var id))
        {
            var row = await db.Users.FindAsync(id);
            if (row is not null) { row.LastSeenAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(); }
            await Clients.All.SendAsync("PeopleChanged");
        }
        await base.OnDisconnectedAsync(exception);
    }
}

public sealed class ChatPublisher(IHubContext<ChatHub> hub, ILogger<ChatPublisher> log)
{
    public async Task ChannelAddedAsync(Guid userId)
    {
        try { await hub.Clients.User(userId.ToString()).SendAsync("ChannelsChanged"); }
        catch (Exception ex) { log.LogWarning(ex, "Channel notification failed for {UserId}", userId); }
    }
    public async Task PublishAsync(IEnumerable<Guid> recipients, Message message, string eventName = "MessageCreated")
    {
        try
        {
            await hub.Clients.Users(recipients.Select(id => id.ToString()).ToArray()).SendAsync(eventName,
                new MessageDto(message.Id, message.ConversationId, message.SenderId, message.Content, message.CreatedAt,
                    message.Attachments.Select(a => new AttachmentDto(a.Id, a.FileName, a.ContentType, a.FileSize)).FirstOrDefault(),
                    message.RichContent, message.UpdatedAt, message.DeletedAt));
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Live notification failed for stored message {MessageId}", message.Id);
        }
    }
}
