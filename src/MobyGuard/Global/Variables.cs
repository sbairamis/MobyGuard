using System.Reflection;

namespace MobyGuard.Global;

public static class Variables
{
    public static string AppVersion { get; } = ResolveAppVersion();

    /// <summary>Failed sign-ins to one account before it is locked for the first time.</summary>
    public static int LoginMaxRetries { get; } = 5;
    public static int LoginLockoutMaxMinutes { get; } = 30;
    public static int LoginFailuresForgottenAfterMinutes { get; } = 60;

    /// <summary>How long an account's browsers and networks are remembered after its last sign-in from them.</summary>
    public static int KnownClientDays { get; } = 30;

    /// <summary>Failed sign-ins from one client address, for any names, before the address is refused.</summary>
    public static int LoginMaxFailuresPerClient { get; } = 50;
    public static int ClientLockoutMinutes { get; } = 30;

    public static int SessionExpiryDays { get; } = 7;
    public static int AuditLogRetentionDays { get; } = 90;

    private static string ResolveAppVersion()
    {
        var infoVersion = typeof(Variables).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (string.IsNullOrWhiteSpace(infoVersion))
        {
            return "v0.0.0-dev";
        }

        var cleanVersion = infoVersion.Split('+', 2)[0].Trim();
        return cleanVersion.StartsWith('v') ? cleanVersion : $"v{cleanVersion}";
    }
}
