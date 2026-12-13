using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;
using MobyGuard.Global;

namespace MobyGuard.Helpers;

/// <summary>
/// Singleton in-memory store for active sessions, failed sign-ins per client address and recent sign-ins.
/// </summary>
public sealed class SessionCacheService(IMemoryCache cache)
{
    private static readonly TimeSpan ClientFailureWindow = TimeSpan.FromMinutes(Variables.ClientLockoutMinutes);

    private readonly byte[] _knownSignInKey = RandomNumberGenerator.GetBytes(32);

    private readonly ConcurrentDictionary<int, CancellationTokenSource> _tokenCancellationSources = new();
    private readonly Lock _ctsLock = new();
    private readonly Lock _failuresLock = new();

    public void StoreActiveAccessToken(int userId, string jti, TimeSpan expiry)
    {
        if (expiry <= TimeSpan.Zero || string.IsNullOrWhiteSpace(jti))
        {
            return;
        }

        var token = GetUserCancellationToken(userId);
        var options = new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = expiry
        };
        options.AddExpirationToken(new CancellationChangeToken(token));

        cache.Set(BuildActiveTokenKey(userId, jti), true, options);
    }

    public bool IsAccessTokenActive(int userId, string jti)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(jti))
        {
            return false;
        }

        return cache.TryGetValue(BuildActiveTokenKey(userId, jti), out _);
    }

    public void RevokeAccessToken(int userId, string jti)
    {
        if (userId <= 0 || string.IsNullOrWhiteSpace(jti))
        {
            return;
        }

        cache.Remove(BuildActiveTokenKey(userId, jti));
    }

    /// <summary>Counts a failed sign-in against the client address, whatever name it used.</summary>
    public void IncreaseClientLoginFailures(IPAddress? clientAddress)
    {
        var key = BuildClientFailuresKey(clientAddress);

        lock (_failuresLock)
        {
            var currentCount = cache.TryGetValue(key, out int existing) ? existing : 0;
            cache.Set(key, currentCount + 1, ClientFailureWindow);
        }
    }

    /// <summary>Whether the address had too many failed sign-ins, whatever names it used.</summary>
    public bool IsLockedClient(IPAddress? clientAddress)
    {
        lock (_failuresLock)
        {
            return cache.TryGetValue(BuildClientFailuresKey(clientAddress), out int failures)
                   && failures >= Variables.LoginMaxFailuresPerClient;
        }
    }

    /// <summary>Records that this name and password signed in from this address; see <see cref="IsKnownSignIn"/>.</summary>
    public void RememberSignIn(string username, string password, IPAddress? clientAddress)
    {
        cache.Set(
            BuildKnownSignInKey(username, clientAddress),
            FingerprintSignIn(username, password),
            TimeSpan.FromDays(Variables.SessionExpiryDays));
    }

    /// <summary>
    /// Whether this name and password probably signed in from this address recently. It only decides who is let
    /// through to the real password check. The password is part of it so that a client without the password cannot
    /// find out which names signed in from its address.
    /// </summary>
    public bool IsKnownSignIn(string username, string password, IPAddress? clientAddress)
    {
        var fingerprint = FingerprintSignIn(username, password);

        return cache.TryGetValue(BuildKnownSignInKey(username, clientAddress), out ushort known) && known == fingerprint;
    }

    /// <summary>
    /// Only 16 bits are kept: one wrong password in 65,536 also matches, which is harmless here and makes the value
    /// useless for recovering the password from a copy of the memory.
    /// </summary>
    public ushort FingerprintSignIn(string username, string password)
        => BinaryPrimitives.ReadUInt16LittleEndian(
            HMACSHA256.HashData(_knownSignInKey, Encoding.UTF8.GetBytes($"{username}\0{password}")));

    public void RevokeUserAccessTokens(int userId)
    {
        CancellationTokenSource? previous = null;

        lock (_ctsLock)
        {
            if (_tokenCancellationSources.TryGetValue(userId, out previous))
            {
                _tokenCancellationSources[userId] = new CancellationTokenSource();
            }
        }

        // Cancel outside the map lock and avoid disposing while concurrent readers may still register callbacks.
        previous?.Cancel();
    }

    internal void ClearAll()
    {
        lock (_ctsLock)
        {
            foreach (var cts in _tokenCancellationSources.Values)
            {
                cts.Cancel();
            }

            _tokenCancellationSources.Clear();
        }

        if (cache is MemoryCache memoryCache)
        {
            memoryCache.Clear();
        }
    }

    private CancellationToken GetUserCancellationToken(int userId)
    {
        lock (_ctsLock)
        {
            var cts = _tokenCancellationSources.GetOrAdd(userId, _ => new CancellationTokenSource());
            if (cts.IsCancellationRequested)
            {
                cts = new CancellationTokenSource();
                _tokenCancellationSources[userId] = cts;
            }

            return cts.Token;
        }
    }

    private static string BuildActiveTokenKey(int userId, string jti)
    {
        return $"active-token:{userId}:{jti}";
    }

    private static string BuildClientFailuresKey(IPAddress? clientAddress)
    {
        return $"login-attempts:client:{NormalizeIpAddress(clientAddress)}";
    }

    private static string BuildKnownSignInKey(string? username, IPAddress? clientAddress)
    {
        return $"known-sign-in:{HashName(username)}:{NormalizeIpAddress(clientAddress)}";
    }

    /// <summary>Keeps the size of a key independent of the name, which is whatever an anonymous client sent.</summary>
    private static string HashName(string? username)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(username ?? string.Empty)));
    }

    /// <summary>Identifies the client behind an address. An IPv6 client controls a whole /64 network.</summary>
    internal static string NormalizeIpAddress(IPAddress? ipAddress)
    {
        if (ipAddress is null)
        {
            return "unknown";
        }

        if (ipAddress.IsIPv4MappedToIPv6)
        {
            return ipAddress.MapToIPv4().ToString();
        }

        if (ipAddress.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = ipAddress.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return $"{new IPAddress(bytes)}/64";
        }

        return ipAddress.ToString();
    }
}
