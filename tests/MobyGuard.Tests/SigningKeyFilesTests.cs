using System.Security.Cryptography.X509Certificates;
using MobyGuard.Auth;
using MobyGuard.Configuration;

namespace MobyGuard.Tests;

public class SigningKeyFilesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mobyguard-key-tests", Guid.NewGuid().ToString("N"));

    private RegistryTokenOptions Options(string? keyDirectory = null) => new()
    {
        Issuer = "mobyguard-token-issuer",
        Service = "registry",
        CertificatePath = Path.Combine(_directory, "certs", "registry-auth.crt"),
        PrivateKeyPath = Path.Combine(keyDirectory ?? Path.Combine(_directory, "keys"), "registry-auth.key"),
        RegistryUrl = "http://registry:5000"
    };

    [Fact]
    public void WithNeitherFile_CreatesAP256KeyAndACertificateTheSignerAccepts()
    {
        var options = Options();
        var clock = new TestClock();
        clock.Freeze();
        var now = clock.GetUtcNow();

        Assert.True(SigningKeyFiles.EnsureExist(options, clock));

        using var signer = new RegistryTokenSigner(Microsoft.Extensions.Options.Options.Create(options), TimeProvider.System);
        Assert.False(string.IsNullOrEmpty(signer.KeyId));

        using var certificate = X509Certificate2.CreateFromPem(File.ReadAllText(options.CertificatePath));
        Assert.Equal("CN=mobyguard-token-issuer", certificate.Subject);
        Assert.Equal(certificate.Subject, certificate.Issuer);
        Assert.Equal(now.Add(SigningKeyFiles.Validity).UtcDateTime, certificate.NotAfter.ToUniversalTime(), TimeSpan.FromSeconds(1));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(options.PrivateKeyPath));
        }
    }

    [Fact]
    public void WithBothFiles_ChangesNothing()
    {
        var options = Options();
        SigningKeyFiles.EnsureExist(options, TimeProvider.System);
        var key = File.ReadAllText(options.PrivateKeyPath);
        var certificate = File.ReadAllText(options.CertificatePath);

        Assert.False(SigningKeyFiles.EnsureExist(options, TimeProvider.System));

        Assert.Equal(key, File.ReadAllText(options.PrivateKeyPath));
        Assert.Equal(certificate, File.ReadAllText(options.CertificatePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithOnlyOneFile_RefusesToStart_AndCreatesNothing(bool keepCertificate)
    {
        var options = Options();
        SigningKeyFiles.EnsureExist(options, TimeProvider.System);
        var kept = keepCertificate ? options.CertificatePath : options.PrivateKeyPath;
        var removed = keepCertificate ? options.PrivateKeyPath : options.CertificatePath;
        var keptContents = File.ReadAllText(kept);
        File.Delete(removed);

        var error = Assert.Throws<InvalidOperationException>(() => SigningKeyFiles.EnsureExist(options, TimeProvider.System));

        Assert.Contains(kept, error.Message);
        Assert.Contains(removed, error.Message);
        Assert.False(File.Exists(removed));
        Assert.Equal(keptContents, File.ReadAllText(kept));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }

        GC.SuppressFinalize(this);
    }
}
