using System.ComponentModel.DataAnnotations;

namespace MobyGuard.Configuration;

public class HostingOptions
{
    [Required]
    [RegularExpression("^(http|https)$", ErrorMessage = "Scheme must be exactly 'http' or 'https'")]
    public string Scheme { get; init; } = "http";

    [Required]
    public string Ip { get; init; } = "0.0.0.0";

    [Range(1, 65535, ErrorMessage = "Port must be a valid network port between 1 and 65535")]
    public int Port { get; init; } = 5090;

    /// <summary>
    /// Optional comma- or semicolon-separated list of trusted reverse proxy IPs or CIDR ranges
    /// (e.g. "172.18.0.0/16,10.0.0.2"). Loopback (127.0.0.1 and ::1) is always trusted by default, but inside a
    /// Docker container a reverse proxy connects from a bridge network address, so it must be listed here.
    /// Set to "*" only if MobyGuard is strictly unreachable except through a trusted reverse proxy.
    /// </summary>
    public string TrustedProxies { get; init; } = string.Empty;
}
