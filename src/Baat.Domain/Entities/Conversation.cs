using Baat.Domain.Common;
using Baat.Domain.Enums;

namespace Baat.Domain.Entities;

public class Conversation : BaseEntity
{
    public string Name { get; private set; } = string.Empty;
    public ConversationType Type { get; private set; }
    public bool IsPrivate { get; private set; }
    public Guid CreatedById { get; private set; }
    public ApplicationUser CreatedBy { get; private set; } = null!;
    public ICollection<ConversationMember> Members { get; private set; } = new List<ConversationMember>();
    public ICollection<Message> Messages { get; private set; } = new List<Message>();

    private Conversation() { }
    public Conversation(string name, ConversationType type, Guid createdById, bool isPrivate = false)
    { Name = name; Type = type; CreatedById = createdById; IsPrivate = isPrivate; }
}
