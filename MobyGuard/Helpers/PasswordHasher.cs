using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using MobyGuard.Configuration;

namespace MobyGuard.Helpers;

/// <summary>
/// Hashes passwords with PBKDF2 and, when <see cref="PasswordOptions.Pepper"/> is set, with an HMAC of the result
/// keyed by the pepper. The pepper comes last so that it can be added to existing hashes without the passwords.
/// A peppered hash is stored as "peppered:&lt;pepper id&gt;:&lt;hash&gt;"; the id tells a wrong pepper from a wrong password.
/// </summary>
public sealed class PasswordHasher
{
    private const int SaltSizeBytes = 16;
    private const int HashSizeBytes = 32;
    private const int Iterations = 220_000;
    private const string PepperedPrefix = "peppered:";

    private static readonly string DummySalt = GenerateSalt();

    private readonly byte[]? _pepper;
    private readonly string _currentPrefix = string.Empty;
    private readonly string _dummyHash;

    public PasswordHasher(IOptions<PasswordOptions> options)
    {
        if (!string.IsNullOrEmpty(options.Value.Pepper))
        {
            _pepper = Encoding.UTF8.GetBytes(options.Value.Pepper);
            var pepperId = HMACSHA256.HashData(_pepper, "mobyguard-pepper-id"u8).AsSpan(0, 4);
            _currentPrefix = $"{PepperedPrefix}{Convert.ToHexStringLower(pepperId)}:";
        }

        // Has the form of a real hash, but no password belongs to it.
        _dummyHash = _currentPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(HashSizeBytes));
    }

    public bool HasPepper => _pepper is not null;

    public static string GenerateSalt()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(SaltSizeBytes));
    }

    public static bool IsPeppered(string storedHash) => storedHash.StartsWith(PepperedPrefix, StringComparison.Ordinal);

    /// <summary>Whether the stored hash was made with the pepper configured now.</summary>
    public bool UsesCurrentPepper(string storedHash)
        => HasPepper && storedHash.StartsWith(_currentPrefix, StringComparison.Ordinal);

    public string Hash(string password, string salt)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(salt))
        {
            return string.Empty;
        }

        var saltBytes = Encoding.UTF8.GetBytes(salt);
        var hashBytes = Rfc2898DeriveBytes.Pbkdf2(
            password,
            saltBytes,
            Iterations,
            HashAlgorithmName.SHA512,
            HashSizeBytes);

        return AddPepper(Convert.ToBase64String(hashBytes));
    }

    /// <summary>Turns a hash without a pepper into one with it. Returns it unchanged when no pepper is configured.</summary>
    public string AddPepper(string hash)
        => _pepper is null
            ? hash
            : _currentPrefix + Convert.ToBase64String(HMACSHA256.HashData(_pepper, Encoding.UTF8.GetBytes(hash)));

    public bool Verify(string password, string salt, string expectedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(salt) || string.IsNullOrEmpty(expectedHash))
        {
            return false;
        }

        var calculatedHash = Hash(password, salt);
        var actualBytes = Encoding.UTF8.GetBytes(calculatedHash);
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHash);

        return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    /// <summary>
    /// Does the same work as <see cref="Verify"/> when there is no account to check against, so that the response
    /// time does not show that the name is unknown.
    /// </summary>
    public void VerifyDummy(string? password)
    {
        _ = Verify(string.IsNullOrEmpty(password) ? "dummy" : password, DummySalt, _dummyHash);
    }
}
