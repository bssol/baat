using Baat.Domain.Common;
using Baat.Domain.Enums;

namespace Baat.Domain.Entities;

public class Message : BaseEntity
{
    public Guid ConversationId { get; private set; }
    public Conversation Conversation { get; private set; } = null!;
    public Guid SenderId { get; private set; }
    public ApplicationUser Sender { get; private set; } = null!;
    public string Content { get; private set; } = string.Empty;
    public string? RichContent { get; private set; }
    public MessageType Type { get; private set; }
    public Guid? ParentMessageId { get; private set; }
    public Message? ParentMessage { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }
    public ICollection<Attachment> Attachments { get; private set; } = new List<Attachment>();
    public ICollection<ReadReceipt> ReadReceipts { get; private set; } = new List<ReadReceipt>();
    private Message() { }
    public Message(Guid conversationId, Guid senderId, string content, MessageType type = MessageType.Text,
        Guid? parentMessageId = null, string? richContent = null)
    { ConversationId = conversationId; SenderId = senderId; Content = content; Type = type; ParentMessageId = parentMessageId; RichContent = richContent; }
    public void Edit(string content, string? richContent = null)
    {
        if (DeletedAt is not null) throw new InvalidOperationException("Message was deleted.");
        Content = content;
        RichContent = richContent;
        Touch();
    }
    public void Delete()
    {
        if (DeletedAt is not null) return;
        Content = "Message deleted";
        RichContent = null;
        Touch();
        DeletedAt = UpdatedAt;
    }
    private void Touch()
    {
        var now = DateTimeOffset.UtcNow;
        UpdatedAt = UpdatedAt is { } previous && previous >= now ? previous.AddTicks(1) : now;
    }
}
