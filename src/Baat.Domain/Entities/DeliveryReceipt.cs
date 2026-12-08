using Baat.Domain.Common;

namespace Baat.Domain.Entities;

public class DeliveryReceipt : BaseEntity
{
    public Guid MessageId { get; private set; }
    public Message Message { get; private set; } = null!;
    public Guid UserId { get; private set; }
    public ApplicationUser User { get; private set; } = null!;
    public DateTimeOffset DeliveredAt { get; private set; } = DateTimeOffset.UtcNow;
    private DeliveryReceipt() { }
    public DeliveryReceipt(Guid messageId, Guid userId) { MessageId = messageId; UserId = userId; }
}
