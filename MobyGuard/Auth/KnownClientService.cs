using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MobyGuard.Database.Context;
using MobyGuard.Global;
using MobyGuard.Helpers;

namespace MobyGuard.Auth;

/// <summary>
/// Remembers for 30 days from where an account signed in, so that <see cref="SignInLockout"/> can tell its owner from
/// somebody who guesses the password.
/// <list type="bullet">
/// <item>A browser is recognized by a cookie with a random value, also after its address changed. The cookie does not
/// sign anybody in.</item>
/// <item><c>docker login</c> keeps no cookies. It is recognized by its network, because a provider often gives out
/// another address of the same range.</item>
/// </list>
/// </summary>
public sealed class KnownClientService(
    DatabaseContext context,
    IHttpContextAccessor httpContextAccessor,
    TimeProvider timeProvider)
{
    internal const string DeviceCookieName = "mobyguard_device";
    private const int DeviceTokenBytes = 32;

    private static readonly TimeSpan RememberFor = TimeSpan.FromDays(Variables.KnownClientDays);

    /// <summary>Pulls and pushes sign in all the time. Writing the date once a day is precise enough.</summary>
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(1);

    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;

    /// <summary>Identifies the browser if it signed in to the account before.</summary>
    public async Task<string?> FindDeviceAsync(string username)
        => ReadDeviceCookie() is { } device && await IsKnownAsync(username, device) ? device : null;

    /// <summary>
    /// Identifies the client if the account signed in from its network before. Within the network every address is a
    /// client of its own, so that one device cannot lock out the others.
    /// </summary>
    public async Task<string?> FindInNetworkAsync(string username, IPAddress? clientAddress)
        => DescribeNetwork(clientAddress) is { } network && await IsKnownAsync(username, network)
            ? $"address:{SessionCacheService.NormalizeIpAddress(clientAddress)}"
            : null;

    public async Task RememberNetworkAsync(int userId, IPAddress? clientAddress)
    {
        if (DescribeNetwork(clientAddress) is { } network)
        {
            await RememberAsync(userId, network);
        }
    }

    /// <summary>
    /// Remembers the browser. A cookie that does not belong to this account yet is replaced, so that nobody can plant
    /// a cookie whose value they know.
    /// </summary>
    public async Task RememberDeviceAsync(int userId)
    {
        if (httpContextAccessor.HttpContext is not { } httpContext)
        {
            return;
        }

        var token = httpContext.Request.Cookies[DeviceCookieName];
        var device = ReadDeviceCookie();
        if (device is null || !await context.KnownClients.AnyAsync(c => c.UserId == userId && c.Client == device))
        {
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(DeviceTokenBytes));
            device = DescribeDevice(token);
        }

        await RememberAsync(userId, device);

        httpContext.Response.Cookies.Append(DeviceCookieName, token!, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = httpContext.Request.IsHttps,
            Path = "/",
            Expires = timeProvider.GetUtcNow().Add(RememberFor)
        });
    }

    public Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        var oldest = UtcNow - RememberFor;
        return context.KnownClients.Where(c => c.LastSignInAt < oldest).ExecuteDeleteAsync(cancellationToken);
    }

    private Task<bool> IsKnownAsync(string username, string client)
    {
        var oldest = UtcNow - RememberFor;
        return context.KnownClients.AnyAsync(c => c.Client == client && c.User!.Username == username && c.LastSignInAt >= oldest);
    }

    private async Task RememberAsync(int userId, string client)
    {
        var now = UtcNow;
        var recent = now - RefreshAfter;
        if (await context.KnownClients.AnyAsync(c => c.UserId == userId && c.Client == client && c.LastSignInAt > recent))
        {
            return;
        }

        // One statement, because several sign-ins of the same account often arrive at the same time.
        await context.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "KnownClients" ("UserId", "Client", "LastSignInAt") VALUES ({userId}, {client}, {now})
             ON CONFLICT ("UserId", "Client") DO UPDATE SET "LastSignInAt" = excluded."LastSignInAt"
             """);
    }

    private string? ReadDeviceCookie()
        => httpContextAccessor.HttpContext?.Request.Cookies[DeviceCookieName] is { Length: DeviceTokenBytes * 2 } token
            ? DescribeDevice(token)
            : null;

    /// <summary>Only a hash is stored, so that a copy of the database does not contain usable cookies.</summary>
    private static string DescribeDevice(string token)
        => $"device:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))}";

    /// <summary>The /24 range of an IPv4 address or the /64 range of an IPv6 address.</summary>
    internal static string? DescribeNetwork(IPAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (normalized.AddressFamily != AddressFamily.InterNetwork)
        {
            return $"network:{SessionCacheService.NormalizeIpAddress(normalized)}";
        }

        var bytes = normalized.GetAddressBytes();
        bytes[3] = 0;
        return $"network:{new IPAddress(bytes)}/24";
    }
}
