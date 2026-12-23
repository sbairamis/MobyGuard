using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MobyGuard.Configuration;

namespace MobyGuard.Auth;

/// <summary>
/// Creates the token signing key and its certificate on first start, so that a new installation needs no OpenSSL step.
/// Files that exist are never changed.
/// </summary>
public static class SigningKeyFiles
{
    /// <summary>How long a created certificate is valid. The registry refuses tokens once it expires.</summary>
    internal static readonly TimeSpan Validity = TimeSpan.FromDays(3650);

    /// <summary>
    /// Creates a P-256 key and a self-signed certificate at the configured paths when neither exists. Returns true when
    /// it created them. When only one of the two exists it throws rather than create a pair the registry would not
    /// trust.
    /// </summary>
    public static bool EnsureExist(RegistryTokenOptions options, TimeProvider timeProvider)
    {
        var certificateExists = File.Exists(options.CertificatePath);
        var keyExists = File.Exists(options.PrivateKeyPath);

        if (certificateExists && keyExists)
        {
            return false;
        }

        if (certificateExists || keyExists)
        {
            var (present, missing) = certificateExists
                ? (options.CertificatePath, options.PrivateKeyPath)
                : (options.PrivateKeyPath, options.CertificatePath);
            throw new InvalidOperationException(
                $"The registry token signing files are incomplete: '{present}' exists but '{missing}' does not. " +
                "Restore the missing file, or remove both to have a new key and certificate created.");
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={options.Issuer}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var now = timeProvider.GetUtcNow();
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.Add(Validity));

        CreateDirectoryFor(options.PrivateKeyPath);
        CreateDirectoryFor(options.CertificatePath);

        // The key first: when a start stops between the two, the next one reports the leftover key instead of creating
        // a certificate for a key that was never kept.
        WriteNew(options.PrivateKeyPath, key.ExportPkcs8PrivateKeyPem(), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        WriteNew(options.CertificatePath, certificate.ExportCertificatePem(),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        return true;
    }

    private static void CreateDirectoryFor(string path)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
        }
    }

    private static void WriteNew(string path, string contents, UnixFileMode mode)
    {
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            fileOptions.UnixCreateMode = mode;
        }

        using var writer = new StreamWriter(path, fileOptions);
        writer.Write(contents);
    }
}
