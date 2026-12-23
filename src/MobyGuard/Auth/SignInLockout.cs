using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using MobyGuard.Global;

namespace MobyGuard.Auth;

/// <summary>
/// Slows down guessing the password of one account. Failed sign-ins are counted for the name, whatever address they
/// come from, because an attacker can use many addresses. From the fifth failure on, each one locks the name for twice
/// as long as the one before, from one second up to 30 minutes.
/// <list type="bullet">
/// <item>Clients that signed in to the account before have their own count (see <see cref="KnownClientService"/>).
/// Otherwise anybody could keep the owner of an account out by failing to sign in to it.</item>
/// <item>A successful sign-in does not reset a count: an attacker could then go on after every sign-in of a CI job. A
/// count is forgotten after an hour without failures.</item>
/// <item>Sending the same wrong password again does not count. It tells an attacker nothing, and a device that still
/// uses an old password would otherwise keep the account locked.</item>
/// </list>
/// Names without an account are treated the same, so that a lockout does not tell which names exist.
/// </summary>
public sealed class SignInLockout(IMemoryCache cache, TimeProvider timeProvider)
{
    private const int RememberedWrongPasswords = 3;

    private static readonly TimeSpan LongestLock = TimeSpan.FromMinutes(Variables.LoginLockoutMaxMinutes);
    private static readonly TimeSpan ForgetAfter = TimeSpan.FromMinutes(Variables.LoginFailuresForgottenAfterMinutes);

    private readonly Lock _lock = new();

    /// <summary>
    /// Asks to check a password. Returns null while the name is locked for this client. Dispose the attempt after the
    /// check.
    /// </summary>
    /// <param name="knownClient">Identifies a client that signed in to the account before; null for any other.</param>
    public Attempt? TryStart(string username, string? knownClient)
    {
        lock (_lock)
        {
            var count = FindCount(username, knownClient);
            if (count is null || count.Failures < Variables.LoginMaxRetries)
            {
                return new Attempt(this, username, knownClient, reserved: null);
            }

            // One check at a time, so that many requests sent at the end of a lock are not all answered.
            if (count.IsBeingChecked || timeProvider.GetUtcNow() < count.LockedUntil)
            {
                return null;
            }

            count.IsBeingChecked = true;
            return new Attempt(this, username, knownClient, reserved: count);
        }
    }

    public bool IsLocked(string username, string? knownClient)
    {
        lock (_lock)
        {
            return FindCount(username, knownClient) is { } count && timeProvider.GetUtcNow() < count.LockedUntil;
        }
    }

    /// <summary>Forgets all failures for a name, for example when an administrator resets its password.</summary>
    public void Clear(string username)
    {
        lock (_lock)
        {
            cache.Remove(BuildKey(username));
        }
    }

    internal static TimeSpan LockAfter(int failures)
    {
        if (failures < Variables.LoginMaxRetries)
        {
            return TimeSpan.Zero;
        }

        var doublings = failures - Variables.LoginMaxRetries;
        return doublings < 30 && TimeSpan.FromSeconds(1L << doublings) is var duration && duration < LongestLock
            ? duration
            : LongestLock;
    }

    private void CountFailure(string username, string? knownClient, ushort passwordFingerprint)
    {
        lock (_lock)
        {
            var key = BuildKey(username);
            var counts = cache.Get<Dictionary<string, FailureCount>>(key) ?? [];

            var count = FindCount(username, knownClient) ?? new FailureCount();
            if (count.WrongPasswords.Contains(passwordFingerprint))
            {
                return;
            }

            count.WrongPasswords.Enqueue(passwordFingerprint);
            if (count.WrongPasswords.Count > RememberedWrongPasswords)
            {
                count.WrongPasswords.Dequeue();
            }

            var now = timeProvider.GetUtcNow();
            count.Failures++;
            count.LastFailureAt = now;
            count.LockedUntil = now + LockAfter(count.Failures);

            counts[knownClient ?? string.Empty] = count;
            cache.Set(key, counts, ForgetAfter);
        }
    }

    private FailureCount? FindCount(string username, string? knownClient)
        => cache.TryGetValue(BuildKey(username), out Dictionary<string, FailureCount>? counts)
           && counts!.TryGetValue(knownClient ?? string.Empty, out var count)
           && timeProvider.GetUtcNow() - count.LastFailureAt < ForgetAfter
            ? count
            : null;

    /// <summary>
    /// The name is whatever an anonymous client sent, so the key holds a hash of it: its size does not depend on the
    /// request. The name is taken exactly as sent, as the account lookup does. If "Alice" and "alice" shared a count,
    /// the answers would differ for a name that has an account.
    /// </summary>
    private static string BuildKey(string username)
        => $"sign-in-failures:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(username)))}";

    public sealed class Attempt : IDisposable
    {
        private readonly SignInLockout _lockout;
        private readonly string _username;
        private readonly string? _knownClient;
        private readonly FailureCount? _reserved;

        internal Attempt(SignInLockout lockout, string username, string? knownClient, FailureCount? reserved)
        {
            _lockout = lockout;
            _username = username;
            _knownClient = knownClient;
            _reserved = reserved;
        }

        /// <summary>Counts the attempt as failed.</summary>
        /// <param name="passwordFingerprint">Recognizes the same wrong password when it is sent again.</param>
        public void Fail(ushort passwordFingerprint) => _lockout.CountFailure(_username, _knownClient, passwordFingerprint);

        public void Dispose()
        {
            if (_reserved is null)
            {
                return;
            }

            lock (_lockout._lock)
            {
                _reserved.IsBeingChecked = false;
            }
        }
    }

    internal sealed class FailureCount
    {
        public int Failures { get; set; }
        public DateTimeOffset LastFailureAt { get; set; }
        public DateTimeOffset LockedUntil { get; set; }
        public bool IsBeingChecked { get; set; }
        public Queue<ushort> WrongPasswords { get; } = new();
    }
}
