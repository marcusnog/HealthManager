using System.Net;

namespace HealthManager.Api;

public static class TrustedProxies
{
    /// <summary>Parses a comma-separated CIDR list. Invalid entries and /0 are dropped, never widened:
    /// an empty result must not enable forwarded headers, which would then trust every client.</summary>
    public static (IReadOnlyList<IPNetwork> Networks, int Ignored) Parse(string? value)
    {
        var entries = (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var networks = new List<IPNetwork>();
        foreach (var entry in entries)
            if (IPNetwork.TryParse(entry, out var network) && network.PrefixLength > 0)
                networks.Add(network);
        return (networks, entries.Length - networks.Count);
    }
}
