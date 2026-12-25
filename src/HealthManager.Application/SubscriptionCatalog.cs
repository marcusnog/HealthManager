namespace HealthManager.Application;

/// <summary>Subscription billing mode, decided once at startup. Anything incomplete or doubtful is Off.</summary>
public enum SubscriptionMode { Off, Test, Live }

/// <summary>What the provider says about an open checkout that cannot be used as it is.</summary>
public enum CheckoutResolution { Missing, Expired, Terminated, Unresolved }

public sealed record SubscriptionPrice(string Plan, string Cycle, int AmountCents);

/// <summary>The only source of prices, equal in test and live. Changing a value needs a new catalogue version at Stripe.</summary>
public static class SubscriptionCatalog
{
    public static IReadOnlyList<SubscriptionPrice> Prices { get; } = Array.AsReadOnly(new SubscriptionPrice[]
    {
        new("essencial", "monthly", 9900), new("essencial", "annual", 95040),
        new("profissional", "monthly", 19900), new("profissional", "annual", 191040),
        new("clinica", "monthly", 39900), new("clinica", "annual", 383040)
    });

    /// <summary>Free days, card required, of a first contract. 0 stops the offer without touching running trials.</summary>
    public static readonly int TrialDays = 7;

    /// <summary>pt-BR amount that does not depend on the culture installed on the host.</summary>
    public static string Money(int cents) => "R$ " + (cents / 100m).ToString("#,##0.00",
        new System.Globalization.NumberFormatInfo { NumberDecimalSeparator = ",", NumberGroupSeparator = "." });

    public static int? AmountCents(string plan, string cycle) =>
        Prices.FirstOrDefault(price => price.Plan == plan && price.Cycle == cycle)?.AmountCents;
}
