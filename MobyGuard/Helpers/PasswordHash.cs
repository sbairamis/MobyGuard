using System.Globalization;
using System.Text;

namespace MobyGuard.Helpers;

/// <summary>
/// A stored password hash in the PHC string format, which carries everything needed to check a password except the
/// pepper: <c>$pbkdf2-sha512$i=220000,l=32$&lt;salt&gt;$&lt;hash&gt;</c>.
/// <para>With a pepper the method is <c>pbkdf2-sha512-hmac-sha256</c>, so that other tools do not take it for plain
/// PBKDF2, and <c>keyid</c> tells which pepper was used.</para>
/// </summary>
/// <param name="KeyId">Null for a hash without a pepper.</param>
internal sealed record PasswordHash(int Iterations, string? KeyId, byte[] Salt, byte[] Hash)
{
    private const string Method = "pbkdf2-sha512";
    private const string PepperedMethod = "pbkdf2-sha512-hmac-sha256";

    /// <summary>What v1.1.0 to v2.0.0 used. They did not record it.</summary>
    private const int SeparateColumnsIterations = 220_000;

    public override string ToString()
    {
        var (method, keyId) = KeyId is null ? (Method, string.Empty) : (PepperedMethod, $",keyid={KeyId}");
        return string.Create(
            CultureInfo.InvariantCulture,
            $"${method}$i={Iterations},l={Hash.Length}{keyId}${Encode(Salt)}${Encode(Hash)}");
    }

    /// <summary>Returns null when the text is not a hash in this format.</summary>
    public static PasswordHash? Parse(string text)
    {
        // The text starts with the separator, so the first part is empty.
        if (text.Split('$') is not ["", var method, var parameterList, var encodedSalt, var encodedHash]
            || method is not (Method or PepperedMethod))
        {
            return null;
        }

        int? iterations = null;
        int? length = null;
        string? keyId = null;
        foreach (var parameter in parameterList.Split(','))
        {
            switch (parameter.Split('=', 2))
            {
                case ["i", var value] when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0:
                    iterations = number;
                    break;
                case ["l", var value] when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number):
                    length = number;
                    break;
                case ["keyid", { Length: > 0 } value]:
                    keyId = value;
                    break;
                default:
                    return null;
            }
        }

        return iterations is not null
               && Decode(encodedSalt) is { Length: > 0 } salt
               && Decode(encodedHash) is { Length: > 0 } hash
               && hash.Length == length
               && (keyId is not null) == (method == PepperedMethod)
            ? new PasswordHash(iterations.Value, keyId, salt, hash)
            : null;
    }

    /// <summary>
    /// Reads a hash from before this format, when the hash and the salt were stored in separate columns. The salt was
    /// used as text: its bytes are those of the base64 characters. Returns null when the text is not such a hash.
    /// </summary>
    public static PasswordHash? FromSeparateColumns(string hash, string salt)
        => Decode(hash.TrimEnd('=')) is { Length: > 0 } hashBytes && salt.Length > 0
            ? new PasswordHash(SeparateColumnsIterations, KeyId: null, Encoding.UTF8.GetBytes(salt), hashBytes)
            : null;

    /// <summary>The format uses base64 without padding.</summary>
    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=');

    private static byte[]? Decode(string text)
    {
        var padded = text.PadRight((text.Length + 3) / 4 * 4, '=');
        var buffer = new byte[padded.Length / 4 * 3];
        return Convert.TryFromBase64String(padded, buffer, out var length) ? buffer[..length] : null;
    }
}
