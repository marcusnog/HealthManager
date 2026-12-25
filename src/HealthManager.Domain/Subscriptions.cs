namespace HealthManager.Domain;

public sealed class PendingSubscriptionSignup : Entity
{
    public string AdminEmail { get; set; } = string.Empty;
    public string? ResumeAttemptDigest { get; set; }
    public string Plan { get; set; } = string.Empty;
    public string Cycle { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public string? StripeCheckoutSessionId { get; set; }
    public string? StripeCustomerId { get; set; }
    public string? StripeSubscriptionId { get; set; }
    public string? StripeStatus { get; set; }
    public Guid? InvitationVersion { get; set; }
    public DateTimeOffset? InvitationExpiresAt { get; set; }
    public DateTimeOffset? InvitationSentAt { get; set; }
    public int InvitationAttempts { get; set; }
    public DateTimeOffset? InvitationNextAttemptAt { get; set; }
    public DateTimeOffset? InvitationLeaseUntil { get; set; }
    public DateTimeOffset? InvitationLastRequestedAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();
}

public sealed class ClinicSubscriptionCheckout : TenantEntity
{
    public Guid RequestedByUserId { get; set; }
    public string Plan { get; set; } = string.Empty;
    public string Cycle { get; set; } = string.Empty;
    public string ReplacesSubscriptionId { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public string? StripeCheckoutSessionId { get; set; }
    public string? StripeSubscriptionId { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();
}

public sealed class ClinicSubscription : TenantEntity
{
    public string StripeCustomerId { get; set; } = string.Empty;
    public string StripeSubscriptionId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Plan { get; set; } = string.Empty;
    public string Cycle { get; set; } = string.Empty;
    public DateTimeOffset? CurrentPeriodEnd { get; set; }
    public bool CancelAtPeriodEnd { get; set; }
    /// <summary>True for a live Stripe link; false or null for test, legacy and local trial rows.</summary>
    public bool? StripeLivemode { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();
}
