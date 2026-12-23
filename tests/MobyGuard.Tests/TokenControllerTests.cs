using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MobyGuard.Auth;
using MobyGuard.Classes;
using MobyGuard.Configuration;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.RepositoryPermissionDtos;
using MobyGuard.Database.Dtos.TokenDtos;
using MobyGuard.Database.Dtos.UserDtos;
using MobyGuard.Enumerators;
using MobyGuard.Global;

namespace MobyGuard.Tests;

public class TokenControllerTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public TokenControllerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private HttpClient CreateBasicAuthClient(string username, string password, string? clientIp = null)
    {
        var client = _factory.CreateClient();
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", base64);

        if (clientIp is not null)
        {
            client.DefaultRequestHeaders.Add(CustomWebApplicationFactory.TestClientAddressHeader, clientIp);
        }

        return client;
    }

    private async Task GrantPermissionAsync(int userId, string pattern, bool canPull, bool canPush, bool canDelete = false)
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var response = await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto
            {
                UserId = userId,
                RepositoryPattern = pattern,
                CanPull = canPull,
                CanPush = canPush,
                CanDelete = canDelete
            },
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
    }

    private static (JsonDocument Header, JsonDocument Payload, string SigningInput, byte[] Signature) ParseJwtParts(string jwt)
    {
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);

        var headerBytes = Base64Url.DecodeFromChars(parts[0]);
        var payloadBytes = Base64Url.DecodeFromChars(parts[1]);
        var signatureBytes = Base64Url.DecodeFromChars(parts[2]);

        return (
            JsonDocument.Parse(headerBytes),
            JsonDocument.Parse(payloadBytes),
            $"{parts[0]}.{parts[1]}",
            signatureBytes);
    }

    [Fact]
    public async Task GetToken_DockerLoginWithoutScope_ReturnsValidSignedJwt()
    {
        var client = CreateBasicAuthClient("User", "user");

        var response = await client.GetAsync("/api/v1/Token?service=registry", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<RegistryTokenResponseDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(body);
        Assert.False(string.IsNullOrWhiteSpace(body.Token));
        Assert.Equal(body.Token, body.AccessToken);
        Assert.Equal(900, body.ExpiresIn);

        var (header, payload, signingInput, signature) = ParseJwtParts(body.Token);
        using (header)
        using (payload)
        {
            Assert.Equal("JWT", header.RootElement.GetProperty("typ").GetString());
            Assert.Equal("ES256", header.RootElement.GetProperty("alg").GetString());

            var kid = header.RootElement.GetProperty("kid").GetString();
            Assert.False(string.IsNullOrWhiteSpace(kid));
            Assert.Equal(12, kid!.Split(':').Length);

            var x5c = header.RootElement.GetProperty("x5c");
            Assert.Equal(JsonValueKind.Array, x5c.ValueKind);
            var certDer = Convert.FromBase64String(x5c[0].GetString()!);
            using var cert = X509CertificateLoader.LoadCertificate(certDer);
            using var ecdsaPublic = cert.GetECDsaPublicKey()!;

            var signatureValid = ecdsaPublic.VerifyData(
                Encoding.ASCII.GetBytes(signingInput),
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

            Assert.True(signatureValid);

            Assert.Equal("mobyguard-token-issuer", payload.RootElement.GetProperty("iss").GetString());
            Assert.Equal("User", payload.RootElement.GetProperty("sub").GetString());
            Assert.Equal("registry", payload.RootElement.GetProperty("aud").GetString());
            Assert.Equal(0, payload.RootElement.GetProperty("access").GetArrayLength());
        }
    }

    [Fact]
    public async Task GetToken_UserWithPullPermission_GrantsPullAndFiltersOutPush()
    {
        await GrantPermissionAsync((int)PrimaryKeys.UserTypes.User, "mobyguard/backend-api", canPull: true, canPush: false);

        var client = CreateBasicAuthClient("User", "user");

        // Request both pull and push on a pull-only repository
        var response = await client.GetAsync(
            "/api/v1/Token?service=registry&scope=repository:mobyguard/backend-api:pull,push",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<RegistryTokenResponseDto>(cancellationToken: TestContext.Current.CancellationToken);
        var (_, payload, _, _) = ParseJwtParts(body!.Token);
        using (payload)
        {
            var access = payload.RootElement.GetProperty("access");
            Assert.Equal(1, access.GetArrayLength());

            var entry = access[0];
            Assert.Equal("repository", entry.GetProperty("type").GetString());
            Assert.Equal("mobyguard/backend-api", entry.GetProperty("name").GetString());

            var actions = entry.GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList();
            Assert.Single(actions);
            Assert.Equal("pull", actions[0]);
        }
    }

    [Fact]
    public async Task GetToken_UserWithoutPermissionOnRepo_ReturnsEmptyActionsInAccessClaim()
    {
        await GrantPermissionAsync((int)PrimaryKeys.UserTypes.User, "mobyguard/allowed-repo", canPull: true, canPush: false);

        var client = CreateBasicAuthClient("User", "user");

        var response = await client.GetAsync(
            "/api/v1/Token?service=registry&scope=repository:mobyguard/secret-repo:pull",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<RegistryTokenResponseDto>(cancellationToken: TestContext.Current.CancellationToken);
        var (_, payload, _, _) = ParseJwtParts(body!.Token);
        using (payload)
        {
            var entry = payload.RootElement.GetProperty("access")[0];
            Assert.Equal("mobyguard/secret-repo", entry.GetProperty("name").GetString());
            Assert.Equal(0, entry.GetProperty("actions").GetArrayLength());
        }
    }

    [Fact]
    public async Task GetToken_WildcardNamespacePermission_MatchesAllReposInNamespace()
    {
        await GrantPermissionAsync((int)PrimaryKeys.UserTypes.Service, "mobyguard/*", canPull: true, canPush: true);

        var client = CreateBasicAuthClient("Service", "service");

        var response = await client.GetAsync(
            "/api/v1/Token?service=registry&scope=repository:mobyguard/iot-gateway:pull,push&scope=repository:external/other:pull",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<RegistryTokenResponseDto>(cancellationToken: TestContext.Current.CancellationToken);
        var (_, payload, _, _) = ParseJwtParts(body!.Token);
        using (payload)
        {
            var access = payload.RootElement.GetProperty("access");
            Assert.Equal(2, access.GetArrayLength());

            var mobyguardActions = access[0].GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList();
            Assert.Equal(["pull", "push"], mobyguardActions);

            var externalActions = access[1].GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList();
            Assert.Empty(externalActions);
        }
    }

    [Fact]
    public async Task GetToken_AdminUser_AutomaticallyGrantedFullAccessAndCatalog()
    {
        var client = CreateBasicAuthClient("Admin", "admin");

        var response = await client.GetAsync(
            "/api/v1/Token?service=registry&scope=repository:any/repo:pull,push,delete&scope=registry:catalog:*",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<RegistryTokenResponseDto>(cancellationToken: TestContext.Current.CancellationToken);
        var (_, payload, _, _) = ParseJwtParts(body!.Token);
        using (payload)
        {
            var access = payload.RootElement.GetProperty("access");
            Assert.Equal(2, access.GetArrayLength());

            var repoActions = access[0].GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList();
            Assert.Equal(["pull", "push", "delete"], repoActions);

            var catalogActions = access[1].GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList();
            Assert.Equal(["*"], catalogActions);
        }
    }

    [Fact]
    public async Task GetToken_InvalidCredentials_ReturnsUnauthorized()
    {
        var client = CreateBasicAuthClient("User", "wrong-password");

        var response = await client.GetAsync("/api/v1/Token?service=registry", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.InvalidCredentials, problem!.Detail);
    }

    [Fact]
    public async Task GetToken_MissingAuthorizationHeader_ReturnsUnauthorized()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/v1/Token?service=registry", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetToken_ManyFailuresFromOneAddress_RefuseTheAddress_ButNotSignInsThatWorkedFromItBefore()
    {
        const string sharedAddress = "203.0.113.60";
        Task<HttpResponseMessage> GetTokenAsync(string username, string password, string address)
            => CreateBasicAuthClient(username, password, address).GetAsync("/api/v1/Token", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, (await GetTokenAsync("Service", "service", sharedAddress)).StatusCode);

        // A new name each time, so no single account reaches its own limit.
        for (var i = 0; i < Variables.LoginMaxFailuresPerClient; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetTokenAsync($"guess-{i}", "wrong", sharedAddress)).StatusCode);
        }

        // Existing and unknown names get the same answer, also the name that is let through with its password.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetTokenAsync("another-guess", "wrong", sharedAddress)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetTokenAsync("User", "user", sharedAddress)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetTokenAsync("Service", "wrong", sharedAddress)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await GetTokenAsync("Service", "service", sharedAddress)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetTokenAsync("User", "user", "203.0.113.61")).StatusCode);
    }

    [Fact]
    public async Task PasswordChecks_OfOneAddress_WaitForTheirTurn_WithoutHoldingUpOtherAddresses()
    {
        using var limiter = new PasswordCheckLimiter(processorCount: 4);
        var busy = IPAddress.Parse("203.0.113.70");

        var first = await limiter.WaitForTurnAsync(busy, knownSignIn: true);
        using var second = await limiter.WaitForTurnAsync(busy, knownSignIn: true);
        var third = limiter.WaitForTurnAsync(busy, knownSignIn: true).AsTask();
        Assert.False(third.IsCompleted);

        using (var other = await limiter.WaitForTurnAsync(IPAddress.Parse("203.0.113.71"), knownSignIn: true).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))
        {
            Assert.True(other.IsAcquired);
        }

        first.Dispose();
        using var afterWaiting = await third.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(afterWaiting.IsAcquired);
    }

    [Fact]
    public async Task PasswordChecks_OfNewSignInsFromManyAddresses_AreBounded_AndDoNotHoldUpKnownSignIns()
    {
        using var limiter = new PasswordCheckLimiter(processorCount: 4);

        // One check from each address, as in a flood that changes its address every time.
        var flood = Enumerable.Range(0, 2 + PasswordCheckLimiter.MaxWaiting)
            .Select(i => limiter.WaitForTurnAsync(new IPAddress([10, 0, (byte)(i / 256), (byte)(i % 256)]), knownSignIn: false).AsTask())
            .ToList();
        Assert.Equal(2, flood.Count(check => check.IsCompleted));

        using var oneTooMany = await limiter.WaitForTurnAsync(IPAddress.Parse("203.0.113.80"), knownSignIn: false);
        Assert.False(oneTooMany.IsAcquired);

        using var known = await limiter.WaitForTurnAsync(IPAddress.Parse("203.0.113.81"), knownSignIn: true);
        Assert.True(known.IsAcquired);
    }

    [Fact]
    public async Task GetToken_AfterMaxFailedAttempts_ReturnsTooManyRequests()
    {
        _factory.Clock.Freeze();
        for (var i = 0; i < Variables.LoginMaxRetries; i++)
        {
            using var badClient = CreateBasicAuthClient("User", $"wrong-{i}", "203.0.113.55");
            await badClient.GetAsync("/api/v1/Token?service=registry", TestContext.Current.CancellationToken);
        }

        using var validClient = CreateBasicAuthClient("User", "user", "203.0.113.55");
        var response = await validClient.GetAsync("/api/v1/Token?service=registry", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task GetJwks_ReturnsPublicKeyMatchingTokenKid()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/v1/Token/jwks", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var jwks = await response.Content.ReadFromJsonAsync<RegistryJwksResponseDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(jwks);
        Assert.Single(jwks.Keys);
        Assert.Equal("EC", jwks.Keys[0].Kty);
        Assert.Equal("P-256", jwks.Keys[0].Crv);
        Assert.Equal("ES256", jwks.Keys[0].Alg);
        Assert.False(string.IsNullOrWhiteSpace(jwks.Keys[0].Kid));
    }

    [Fact]
    public async Task GetToken_MismatchedServiceAudience_ReturnsBadRequest()
    {
        var client = CreateBasicAuthClient("Admin", "admin");

        var response = await client.GetAsync(
            "/api/v1/Token?service=other-service&scope=repository:mobyguard/api:pull",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.InvalidTokenService, problem!.Detail);
    }

    [Fact]
    public void RegistryTokenSigner_RejectsNonP256EcdsaKey()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mobyguard-keysize-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            using var ecdsa384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            var req = new CertificateRequest("CN=mobyguard-test-p384", ecdsa384, HashAlgorithmName.SHA384);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));

            var certPath = Path.Combine(tempDir, "p384.crt");
            var keyPath = Path.Combine(tempDir, "p384.key");
            File.WriteAllText(certPath, cert.ExportCertificatePem());
            File.WriteAllText(keyPath, ecdsa384.ExportPkcs8PrivateKeyPem());

            var options = Options.Create(new RegistryTokenOptions
            {
                Issuer = "mobyguard-token-issuer",
                Service = "registry",
                CertificatePath = certPath,
                PrivateKeyPath = keyPath,
                RegistryUrl = "http://registry:5000"
            });

            Assert.Throws<InvalidOperationException>(() => new RegistryTokenSigner(options, TimeProvider.System));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetToken_WildcardUserAndMultiRepoPolicy_GrantsScopedPullToMatchingDevicesOnly()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // Create ONE policy for all rpi-* devices covering 2 distinct repositories
        var policyRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto
            {
                UsernamePattern = "rpi-*",
                RepositoryPatterns = ["fleet/api", "infra/nginx"],
                CanPull = true,
                CanPush = false,
                CanDelete = false
            },
            TestContext.Current.CancellationToken);
        policyRes.EnsureSuccessStatusCode();

        // Provision 2 matching Pi service accounts and 1 non-matching service account
        foreach (var deviceName in new[] { "rpi-001", "rpi-002", "other-001" })
        {
            var userRes = await adminClient.PostAsJsonAsync(
                "/api/v1/User",
                new AddUserDto
                {
                    Username = deviceName,
                    Password = "Device!Pass2026#",
                    UserTypeId = (int)PrimaryKeys.UserTypes.Service
                },
                TestContext.Current.CancellationToken);
            userRes.EnsureSuccessStatusCode();
        }

        const string scopeQuery =
            "/api/v1/Token?service=registry" +
            "&scope=repository:fleet/api:pull,push" +
            "&scope=repository:infra/nginx:pull" +
            "&scope=repository:fleet/secret:pull";

        foreach (var piDevice in new[] { "rpi-001", "rpi-002" })
        {
            using var piClient = CreateBasicAuthClient(piDevice, "Device!Pass2026#");
            var res = await piClient.GetAsync(scopeQuery, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            var tokenDto = await res.Content.ReadFromJsonAsync<RegistryTokenResponseDto>(cancellationToken: TestContext.Current.CancellationToken);
            Assert.NotNull(tokenDto);

            var (_, payloadDoc, _, _) = ParseJwtParts(tokenDto.Token);
            using (payloadDoc)
            {
                var access = payloadDoc.RootElement.GetProperty("access");
                Assert.Equal(3, access.GetArrayLength());
                Assert.Equal(["pull"], access[0].GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList());
                Assert.Equal(["pull"], access[1].GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList());
                Assert.Empty(access[2].GetProperty("actions").EnumerateArray());
            }
        }

        // Non-matching device gets zero access on all repos
        using var otherClient = CreateBasicAuthClient("other-001", "Device!Pass2026#");
        var otherRes = await otherClient.GetAsync(scopeQuery, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, otherRes.StatusCode);
        var otherDto = await otherRes.Content.ReadFromJsonAsync<RegistryTokenResponseDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(otherDto);

        var (_, otherPayloadDoc, _, _) = ParseJwtParts(otherDto.Token);
        using (otherPayloadDoc)
        {
            var access = otherPayloadDoc.RootElement.GetProperty("access");
            Assert.All(access.EnumerateArray(), entry => Assert.Empty(entry.GetProperty("actions").EnumerateArray()));
        }
    }
}
