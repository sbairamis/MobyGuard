namespace MobyGuard.Configuration;

/// <summary>Host names MobyGuard answers to whatever AllowedHosts lists.</summary>
public static class HostFilteringSetup
{
    /// <summary>
    /// The container's health check calls MobyGuard as localhost, and the registry posts its events to
    /// http://mobyguard:8080. Refusing either breaks the deployment without a visible error, so a deployment only adds
    /// its own domain to AllowedHosts.
    /// </summary>
    public static IReadOnlyList<string> InternalHosts { get; } = ["localhost", "mobyguard"];

    /// <summary>The values ASP.NET Core treats as "any host"; with one of them listed, nothing is added.</summary>
    private static readonly string[] Wildcards = ["*", "0.0.0.0", "[::]"];

    public static List<string> WithInternalHosts(IEnumerable<string> allowedHosts)
    {
        var hosts = allowedHosts.Select(h => h.Trim()).Where(h => h.Length > 0).ToList();
        if (hosts.Any(h => Wildcards.Contains(h)))
        {
            return hosts;
        }

        hosts.AddRange(InternalHosts.Where(internalHost => !hosts.Contains(internalHost, StringComparer.OrdinalIgnoreCase)));
        return hosts;
    }
}
