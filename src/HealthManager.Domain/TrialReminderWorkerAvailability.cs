namespace HealthManager.Domain;

public sealed class TrialReminderWorkerAvailability
{
    public const int SingletonId = 1;
    public static readonly TimeSpan Validity = TimeSpan.FromMinutes(10);

    public int Id { get; set; } = SingletonId;
    public DateTimeOffset CheckedAt { get; set; }
    public DateTimeOffset? AvailableUntil { get; set; }

    public bool IsAvailable(DateTimeOffset now) =>
        CheckedAt <= now && AvailableUntil > now &&
        AvailableUntil - CheckedAt <= Validity;
}
