namespace Baat.Domain.Entities;

public sealed class UserAudit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public Guid ActorId { get; set; }
    public Guid UserId { get; set; }
    public string Detail { get; set; } = "";
}
