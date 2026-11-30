using System.Net;
using System.Net.Sockets;

namespace MobyGuard.Helpers;

public static class WebhookUrlValidator
{
    private static readonly string[] BlockedHostSuffixes =
    [
        ".localhost",
        ".local",
        ".internal",
        ".home.arpa"
    ];

    public static bool IsValidPublicWebhookUrl(string? url, out Uri? parsedUri)
    {
        parsedUri = null;

        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        // Require HTTPS and forbid embedded userinfo (e.g. https://user:pass@host)
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || host == "localhost")
        {
            return false;
        }

        foreach (var suffix in BlockedHostSuffixes)
        {
            if (host.EndsWith(suffix, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (IPAddress.TryParse(host, out var ipAddress))
        {
            if (!IsPublicRoutableIp(ipAddress))
            {
                return false;
            }
        }
        else if (!host.Contains('.'))
        {
            // Reject single-label internal hostnames (e.g. "registry", "mobyguard", "metadata")
            return false;
        }

        parsedUri = uri;
        return true;
    }

    public static bool IsPublicRoutableIp(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            var b0 = bytes[0];
            var b1 = bytes[1];
            var b2 = bytes[2];

            // 0.0.0.0/8 (unspecified / "this network")
            if (b0 == 0) return false;
            // 10.0.0.0/8 (RFC 1918 private)
            if (b0 == 10) return false;
            // 100.64.0.0/10 (RFC 6598 CGNAT)
            if (b0 == 100 && b1 >= 64 && b1 <= 127) return false;
            // 127.0.0.0/8 (loopback)
            if (b0 == 127) return false;
            // 169.254.0.0/16 (link-local & cloud metadata 169.254.169.254)
            if (b0 == 169 && b1 == 254) return false;
            // 172.16.0.0/12 (RFC 1918 private)
            if (b0 == 172 && b1 >= 16 && b1 <= 31) return false;
            // 192.0.0.0/24 (IETF protocol assignments)
            if (b0 == 192 && b1 == 0 && b2 == 0) return false;
            // 192.168.0.0/16 (RFC 1918 private)
            if (b0 == 192 && b1 == 168) return false;
            // 198.18.0.0/15 (benchmarking)
            if (b0 == 198 && (b1 == 18 || b1 == 19)) return false;
            // 224.0.0.0/4 (multicast) & 240.0.0.0/4 (reserved / broadcast)
            if (b0 >= 224) return false;

            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IPv6Any.Equals(address)
                || IPAddress.IPv6Loopback.Equals(address)
                || address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || address.IsIPv6Multicast)
            {
                return false;
            }

            var bytes = address.GetAddressBytes();

            // fc00::/7 (Unique Local Addresses - private IPv6)
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return false;
            }

            // 64:ff9b::/96 (NAT64 well-known prefix embedding IPv4 in last 4 bytes)
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B
                && bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0
                && bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
            {
                var embeddedIpv4 = new IPAddress(bytes.AsSpan(12, 4));
                return IsPublicRoutableIp(embeddedIpv4);
            }

            return true;
        }

        return false;
    }

    public static string MaskTargetUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "••••••••";
        }

        var authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        return $"{uri.Scheme}://{authority}/••••••••";
    }

    public static async ValueTask<Stream> ConnectWithSsrfCheckAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);

        if (addresses.Length == 0)
        {
            throw new HttpRequestException($"Unable to resolve webhook host '{host}'.");
        }

        // Reject if ANY resolved address is non-public (prevents DNS rebinding and internal service targeting).
        foreach (var ip in addresses)
        {
            if (!IsPublicRoutableIp(ip))
            {
                throw new HttpRequestException($"Blocked outbound webhook connection to non-public IP address for host '{host}'.");
            }
        }

        Exception? lastException = null;

        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };

            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastException = ex;
            }
        }

        throw lastException ?? new HttpRequestException($"Failed to connect to webhook host '{host}'.");
    }
}
