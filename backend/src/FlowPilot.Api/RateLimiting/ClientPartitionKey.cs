using System.Net;
using System.Net.Sockets;
using FlowPilot.Api.ClientContext;

namespace FlowPilot.Api.RateLimiting;

/// <summary>
/// The rate-limit bucket a request belongs to (docs/features/auth.md §4.10, §4.12), from the verified client context
/// only, never from raw headers.
/// </summary>
public static class ClientPartitionKey
{
    /// <summary>Through our proxy, but its client-IP header was missing or malformed: one shared bucket (and logged).</summary>
    public const string ProxyUnknown = "proxy-unknown";

    /// <summary>No IP at all (shouldn't happen behind Render): one shared bucket.</summary>
    public const string Unknown = "unknown";

    public static string For(IClientContextFeature client)
    {
        ArgumentNullException.ThrowIfNull(client);

        if (client.ClientIp is not { } ip)
        {
            return client.IsWebProxy ? ProxyUnknown : Unknown;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4(); // a dual-stack socket may report IPv4 clients this way
        }

        if (ip.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return ip.ToString();
        }

        // One IPv6 customer usually gets a whole /64 and can pick any of its 2^64 addresses, so a per-address
        // limit would be no limit at all. Bucket by the /64 prefix: the first 8 bytes.
        var prefix = ip.GetAddressBytes().AsSpan(0, 8);
        return "v6:" + Convert.ToHexStringLower(prefix) + "::/64";
    }
}
