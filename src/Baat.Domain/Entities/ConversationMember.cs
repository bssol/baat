using Baat.Domain.Common;

namespace Baat.Domain.Entities;

public class ConversationMember : BaseEntity
{
    public Guid ConversationId { get; private set; }
    public Conversation Conversation { get; private set; } = null!;
    public Guid UserId { get; private set; }
    public ApplicationUser User { get; private set; } = null!;
    public bool IsAdmin { get; private set; }
    public DateTimeOffset JoinedAt { get; private set; } = DateTimeOffset.UtcNow;
    private ConversationMember() { }
    public ConversationMember(Guid conversationId, Guid userId, bool isAdmin = false)
    { ConversationId = conversationId; UserId = userId; IsAdmin = isAdmin; }
}
