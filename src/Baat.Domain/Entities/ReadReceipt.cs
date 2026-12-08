using Baat.Domain.Common;

namespace Baat.Domain.Entities;

public class ReadReceipt : BaseEntity
{
    public Guid MessageId { get; private set; }
    public Message Message { get; private set; } = null!;
    public Guid UserId { get; private set; }
    public ApplicationUser User { get; private set; } = null!;
    public DateTimeOffset ReadAt { get; private set; } = DateTimeOffset.UtcNow;
    private ReadReceipt() { }
    public ReadReceipt(Guid messageId, Guid userId) { MessageId = messageId; UserId = userId; }
}
