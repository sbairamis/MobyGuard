using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using MobyGuard.Configuration;

namespace MobyGuard.Helpers;

/// <summary>
/// Hashes passwords with PBKDF2 and, when <see cref="PasswordOptions.Pepper"/> is set, with an HMAC of the result
/// keyed by the pepper. The pepper comes last so that it can be added to existing hashes without the passwords.
/// Hashes are stored as <see cref="PasswordHash"/> writes them.
/// </summary>
public sealed class PasswordHasher
{
    private const int SaltSizeBytes = 16;
    private const int HashSizeBytes = 32;
    private const int Iterations = 220_000;

    private readonly byte[]? _pepper;
    private readonly string? _keyId;
    private readonly PasswordHash _placeholder;

    public PasswordHasher(IOptions<PasswordOptions> options)
    {
        if (!string.IsNullOrEmpty(options.Value.Pepper))
        {
            _pepper = Encoding.UTF8.GetBytes(options.Value.Pepper);
            _keyId = Convert.ToHexStringLower(HMACSHA256.HashData(_pepper, "mobyguard-pepper-id"u8).AsSpan(0, 4));
        }

        // Has the form of a real hash, but no password belongs to it.
        _placeholder = new PasswordHash(
            Iterations,
            _keyId,
            RandomNumberGenerator.GetBytes(SaltSizeBytes),
            RandomNumberGenerator.GetBytes(HashSizeBytes));
    }

    public bool HasPepper => _pepper is not null;

    /// <summary>Hashes a new password with a new salt.</summary>
    public string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        return new PasswordHash(Iterations, _keyId, salt, Derive(password, salt, Iterations, HashSizeBytes)).ToString();
    }

    /// <summary>
    /// Checks a password. A stored hash that cannot be used takes as long as a wrong password, so that the response
    /// time says nothing about the account.
    /// </summary>
    public bool Verify(string password, string storedHash)
        => Matches(password, PasswordHash.Parse(storedHash) is { } stored && stored.KeyId == _keyId ? stored : _placeholder);

    /// <summary>
    /// Does the same work as <see cref="Verify"/> when there is no account to check against, so that the response
    /// time does not show that the name is unknown.
    /// </summary>
    public void VerifyPlaceholder(string password) => _ = Matches(password, _placeholder);

    /// <summary>The id of the configured pepper, stored with each hash to tell a wrong pepper from a wrong password.</summary>
    internal string? KeyId => _keyId;

    /// <summary>Adds the configured pepper to a hash without one.</summary>
    internal PasswordHash AddPepper(PasswordHash hash)
        => _pepper is null || hash.KeyId is not null
            ? hash
            : hash with { KeyId = _keyId, Hash = HMACSHA256.HashData(_pepper, hash.Hash) };

    private bool Matches(string password, PasswordHash stored)
        => CryptographicOperations.FixedTimeEquals(
            Derive(password, stored.Salt, stored.Iterations, stored.Hash.Length),
            stored.Hash);

    private byte[] Derive(string password, byte[] salt, int iterations, int length)
    {
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA512, length);
        return _pepper is null ? hash : HMACSHA256.HashData(_pepper, hash);
    }
}
