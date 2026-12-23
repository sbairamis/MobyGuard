using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MobyGuard.Configuration;
using MobyGuard.Database.Dtos.TokenDtos;

namespace MobyGuard.Auth;

public sealed class RegistryTokenSigner : IDisposable
{
    /// <summary>JWS algorithm name for ECDSA P-256 with SHA-256 (RFC 7518, section 3.1).</summary>
    internal const string EcdsaSha256Algorithm = "ES256";

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private readonly RegistryTokenOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly X509Certificate2 _certificate;
    private readonly ECDsa _privateKey;
    private readonly string _keyId;
    private readonly string _certBase64Der;

    public RegistryTokenSigner(IOptions<RegistryTokenOptions> options, TimeProvider timeProvider)
    {
        _options = options.Value;
        _timeProvider = timeProvider;

        if (!File.Exists(_options.CertificatePath))
        {
            throw new FileNotFoundException($"Registry token certificate file not found at '{_options.CertificatePath}'.", _options.CertificatePath);
        }

        if (!File.Exists(_options.PrivateKeyPath))
        {
            throw new FileNotFoundException($"Registry token private key file not found at '{_options.PrivateKeyPath}'.", _options.PrivateKeyPath);
        }

        _certificate = X509Certificate2.CreateFromPemFile(_options.CertificatePath, _options.PrivateKeyPath);
        _privateKey = _certificate.GetECDsaPrivateKey()
                      ?? throw new InvalidOperationException("The configured registry token certificate must have an ECDSA private key.");

        if (_privateKey.KeySize != 256)
        {
            _privateKey.Dispose();
            _certificate.Dispose();
            throw new InvalidOperationException($"The configured registry token ECDSA key must use curve P-256 (256-bit), but was {_privateKey.KeySize}-bit.");
        }

        _keyId = ComputeLibtrustKeyId(_certificate);
        _certBase64Der = Convert.ToBase64String(_certificate.RawData);
    }

    public string KeyId => _keyId;

    public string Service => _options.Service;

    public (string Token, int ExpiresInSeconds, DateTime IssuedAtUtc) CreateToken(
        string subject,
        string? requestedService,
        List<RegistryAccessEntryDto> accessEntries)
    {
        if (!string.IsNullOrWhiteSpace(requestedService)
            && !string.Equals(requestedService.Trim(), _options.Service, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Requested token service '{requestedService}' does not match configured service '{_options.Service}'.", nameof(requestedService));
        }

        var issuedAt = _timeProvider.GetUtcNow().UtcDateTime;
        var expiresInSeconds = _options.TokenExpiryMinutes * 60;
        var expiresAt = issuedAt.AddSeconds(expiresInSeconds);
        var audience = _options.Service;

        var header = new Dictionary<string, object>
        {
            ["typ"] = "JWT",
            ["alg"] = EcdsaSha256Algorithm,
            ["kid"] = _keyId,
            ["x5c"] = new[] { _certBase64Der }
        };

        var issuedUnix = new DateTimeOffset(issuedAt).ToUnixTimeSeconds();
        var expiresUnix = new DateTimeOffset(expiresAt).ToUnixTimeSeconds();

        var payload = new Dictionary<string, object>
        {
            ["iss"] = _options.Issuer,
            ["sub"] = subject,
            ["aud"] = audience,
            ["exp"] = expiresUnix,
            ["nbf"] = issuedUnix,
            ["iat"] = issuedUnix,
            ["jti"] = Guid.NewGuid().ToString(),
            ["access"] = accessEntries
        };

        var headerBase64 = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(header));
        var payloadBase64 = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(payload));
        var signingInput = $"{headerBase64}.{payloadBase64}";

        var signatureBytes = _privateKey.SignData(
            Encoding.ASCII.GetBytes(signingInput),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var signatureBase64 = Base64Url.EncodeToString(signatureBytes);

        return ($"{signingInput}.{signatureBase64}", expiresInSeconds, issuedAt);
    }

    public RegistryJwksResponseDto GetJwks()
    {
        using var publicEcdsa = _certificate.GetECDsaPublicKey()!;
        var parameters = publicEcdsa.ExportParameters(false);

        return new RegistryJwksResponseDto
        {
            Keys =
            [
                new RegistryJwkDto
                {
                    Kty = "EC",
                    Crv = "P-256",
                    Use = "sig",
                    Alg = EcdsaSha256Algorithm,
                    Kid = _keyId,
                    X = Base64Url.EncodeToString(parameters.Q.X!),
                    Y = Base64Url.EncodeToString(parameters.Q.Y!),
                    X5c = [_certBase64Der]
                }
            ]
        };
    }

    // Computes the Docker/Distribution libtrust key identifier from the certificate's SubjectPublicKeyInfo DER bytes.
    public static string ComputeLibtrustKeyId(X509Certificate2 certificate)
    {
        var spkiDer = certificate.PublicKey.ExportSubjectPublicKeyInfo();
        var sha256 = SHA256.HashData(spkiDer);

        // Truncate SHA-256 to the first 240 bits (30 bytes), encode in Base32 (48 chars), and group by 4 chars separated by ':'.
        var base32 = EncodeBase32(sha256.AsSpan(0, 30));
        var sb = new StringBuilder(59);

        for (var i = 0; i < base32.Length; i++)
        {
            if (i > 0 && i % 4 == 0)
            {
                sb.Append(':');
            }

            sb.Append(base32[i]);
        }

        return sb.ToString();
    }

    private static string EncodeBase32(ReadOnlySpan<byte> data)
    {
        var outputLength = (data.Length * 8 + 4) / 5;
        var result = new StringBuilder(outputLength);

        int buffer = data[0];
        int next = 1;
        int bitsLeft = 8;

        while (bitsLeft > 0 || next < data.Length)
        {
            if (bitsLeft < 5)
            {
                if (next < data.Length)
                {
                    buffer <<= 8;
                    buffer |= data[next++] & 0xFF;
                    bitsLeft += 8;
                }
                else
                {
                    int pad = 5 - bitsLeft;
                    buffer <<= pad;
                    bitsLeft += pad;
                }
            }

            int index = 0x1F & (buffer >> (bitsLeft - 5));
            bitsLeft -= 5;
            result.Append(Base32Alphabet[index]);
        }

        return result.ToString();
    }

    public void Dispose()
    {
        _privateKey.Dispose();
        _certificate.Dispose();
    }
}
