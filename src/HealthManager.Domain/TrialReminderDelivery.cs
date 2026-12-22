namespace HealthManager.Domain;

public sealed class TrialReminderDelivery : TenantEntity
{
    public Guid SubscriptionId { get; set; }
    public Guid UserId { get; set; }
    public DateTimeOffset TrialEndsAt { get; set; }
    public int DaysBefore { get; set; }
    public const int MaxAutomaticAttempts = 5;
    public int Sequence { get; set; }
    public Guid? RequestedBy { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? FailedAt { get; set; }
    public DateTimeOffset? SkippedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();
}
