namespace HealthManager.Domain;

public sealed class TrialReminderDelivery : TenantEntity
{
    public Guid SubscriptionId { get; set; }
    public Guid UserId { get; set; }
    public DateTimeOffset TrialEndsAt { get; set; }
    public int DaysBefore { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();
}
