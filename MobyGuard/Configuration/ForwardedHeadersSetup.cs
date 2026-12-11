using System.Net;

namespace MobyGuard.Configuration;

/// <summary>Addresses whose X-Forwarded-For and X-Forwarded-Proto headers MobyGuard accepts.</summary>
public static class ForwardedHeadersSetup
{
    public static IReadOnlyList<IPNetwork> TrustedProxyNetworks { get; } =
    [
        IPNetwork.Parse("127.0.0.0/8"),     // loopback
        IPNetwork.Parse("10.0.0.0/8"),      // private (RFC 1918)
        IPNetwork.Parse("172.16.0.0/12"),   // private (RFC 1918), includes Docker's default networks
        IPNetwork.Parse("192.168.0.0/16"),  // private (RFC 1918)
        IPNetwork.Parse("::1/128"),         // loopback
        IPNetwork.Parse("fc00::/7"),        // unique local (private) IPv6
    ];
}
