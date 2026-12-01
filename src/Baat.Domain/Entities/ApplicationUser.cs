using Baat.Domain.Enums;
using Microsoft.AspNetCore.Identity;

namespace Baat.Domain.Entities;

public class ApplicationUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = string.Empty;
    public PresenceStatus PresenceStatus { get; set; } = PresenceStatus.Online;
    public bool HasPresencePreference { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public ICollection<ConversationMember> ConversationMembers { get; set; } = new List<ConversationMember>();
    public ICollection<Message> Messages { get; set; } = new List<Message>();
}
