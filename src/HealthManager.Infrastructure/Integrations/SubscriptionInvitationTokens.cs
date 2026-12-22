using System.Security.Cryptography;
using HealthManager.Application;
using Microsoft.AspNetCore.DataProtection;

namespace HealthManager.Infrastructure.Integrations;

public sealed class SubscriptionInvitationTokens(IDataProtectionProvider provider) : ISubscriptionInvitationTokens
{
    private readonly ITimeLimitedDataProtector protector = provider
        .CreateProtector("HealthManager.SubscriptionInvitation.v1").ToTimeLimitedDataProtector();

    public string Protect(Guid signupId, Guid invitationVersion, DateTimeOffset expiresAt) =>
        protector.Protect($"{signupId:N}.{invitationVersion:N}", expiresAt);

    public SubscriptionInvitation? Unprotect(string token)
    {
        try
        {
            var payload = protector.Unprotect(token, out var expiry).Split('.');
            if (payload.Length != 2 || !Guid.TryParseExact(payload[0], "N", out var signupId) ||
                !Guid.TryParseExact(payload[1], "N", out var version)) return null;
            return new SubscriptionInvitation(signupId, version, expiry);
        }
        catch (CryptographicException) { return null; }
        catch (FormatException) { return null; }
    }
}
