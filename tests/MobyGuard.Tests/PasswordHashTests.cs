using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MobyGuard.Configuration;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.UserDtos;
using MobyGuard.Enumerators;
using MobyGuard.Helpers;

namespace MobyGuard.Tests;

public class PasswordHashTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private const string Pepper = "test-pepper-0123456789abcdef0123456789abcdef";
    private const string OtherPepper = "other-pepper-0123456789abcdef0123456789abcde";

    // Made with Python's hashlib and hmac, so that the format does not only agree with itself.
    private const string KnownPassword = "correct horse battery staple";
    private const string KnownHash = "$pbkdf2-sha512$i=220000,l=32$AAECAwQFBgcICQoLDA0ODw$lN4RhzxS1ipmmCV8vXRMZU5Vdi9zb5g/hMG1nNsDR4s";
    private const string KnownPepperedHash = "$pbkdf2-sha512-hmac-sha256$i=220000,l=32,keyid=52bd4041$AAECAwQFBgcICQoLDA0ODw$1GvLc2AnD8X6G/QsRpR/EJ4pPBpbfm6GQpejlz999Ho";

    private readonly CustomWebApplicationFactory _factory;

    public PasswordHashTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public void Verify_AcceptsHashesMadeByAnotherImplementation()
    {
        Assert.True(Hasher().Verify(KnownPassword, KnownHash));
        Assert.False(Hasher().Verify("wrong", KnownHash));

        Assert.True(Hasher(Pepper).Verify(KnownPassword, KnownPepperedHash));
        Assert.False(Hasher(Pepper).Verify("wrong", KnownPepperedHash));
        Assert.False(Hasher(OtherPepper).Verify(KnownPassword, KnownPepperedHash));
        Assert.False(Hasher().Verify(KnownPassword, KnownPepperedHash));

        Assert.Equal(KnownPepperedHash, Hasher(Pepper).AddPepper(PasswordHash.Parse(KnownHash)!).ToString());
    }

    [Fact]
    public void Hash_RecordsItsParameters_AndUsesANewSaltEachTime()
    {
        var hash = Hasher().Hash("a-password");

        Assert.Matches(@"^\$pbkdf2-sha512\$i=220000,l=32\$[A-Za-z0-9+/]{22}\$[A-Za-z0-9+/]{43}$", hash);
        Assert.True(Hasher().Verify("a-password", hash));
        Assert.NotEqual(hash, Hasher().Hash("a-password"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a hash")]
    [InlineData("b4EHpBJsR6uihrh45sOXAyCrvGqpbar7pDBwdGQ9LHY=")]
    [InlineData("$pbkdf2-sha512$i=220000,l=32$AAECAwQFBgcICQoLDA0ODw")]
    [InlineData("$pbkdf2-sha512$i=220000,l=31$AAECAwQFBgcICQoLDA0ODw$b4EHpBJsR6uihrh45sOXAyCrvGqpbar7pDBwdGQ9LHY")]
    [InlineData("$pbkdf2-sha512$l=32$AAECAwQFBgcICQoLDA0ODw$b4EHpBJsR6uihrh45sOXAyCrvGqpbar7pDBwdGQ9LHY")]
    [InlineData("$pbkdf2-sha512$i=0,l=32$AAECAwQFBgcICQoLDA0ODw$b4EHpBJsR6uihrh45sOXAyCrvGqpbar7pDBwdGQ9LHY")]
    [InlineData("$pbkdf2-sha512$i=-5,l=32$AAECAwQFBgcICQoLDA0ODw$b4EHpBJsR6uihrh45sOXAyCrvGqpbar7pDBwdGQ9LHY")]
    [InlineData("$pbkdf2-sha512$i=220000,l=32,x=1$AAECAwQFBgcICQoLDA0ODw$b4EHpBJsR6uihrh45sOXAyCrvGqpbar7pDBwdGQ9LHY")]
    [InlineData("$pbkdf2-sha512$i=220000,l=32,keyid=ab$AAECAwQFBgcICQoLDA0ODw$b4EHpBJsR6uihrh45sOXAyCrvGqpbar7pDBwdGQ9LHY")]
    [InlineData("$pbkdf2-sha512-hmac-sha256$i=220000,l=32$AAECAwQFBgcICQoLDA0ODw$b4EHpBJsR6uihrh45sOXAyCrvGqpbar7pDBwdGQ9LHY")]
    [InlineData("$pbkdf2-sha512$i=220000,l=32$*$b4EHpBJsR6uihrh45sOXAyCrvGqpbar7pDBwdGQ9LHY")]
    [InlineData("$argon2id$v=19$m=19456,t=2,p=1$AAECAwQFBgcICQoLDA0ODw$b4EHpBJsR6uihrh45sOXAyCrvGqpbar7pDBwdGQ9LHY")]
    public void AMalformedHash_IsRefused_WithoutAnError(string storedHash)
    {
        Assert.Null(PasswordHash.Parse(storedHash));
        Assert.False(Hasher().Verify("a-password", storedHash));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Pepper)]
    public async Task HashesFromOlderVersions_AreConvertedAtTheStart(string? pepper)
    {
        foreach (var name in new[] { "Admin", "User", "Service" })
        {
            await StoreOldHashAsync(name, name.ToLowerInvariant());
        }

        await using var server = ServerWithPepper(pepper);
        using var client = server.CreateClient();

        var converted = await ReadAccountsAsync();
        var start = pepper is null ? "$pbkdf2-sha512$i=220000,l=32$" : "$pbkdf2-sha512-hmac-sha256$i=220000,l=32,keyid=";
        Assert.All(converted.Values, account => Assert.StartsWith(start, account.Password));
        Assert.All(converted.Values, account => Assert.Equal(string.Empty, account.Salt));

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, "User", "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, "User", "user")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, "Admin", "admin")).StatusCode);
        Assert.Equal(converted, await ReadAccountsAsync());
    }

    [Fact]
    public void AWrongPassword_AnUnknownName_AndAnUnusableHash_TakeTheSameTime()
    {
        var hasher = Hasher();

        // The fastest of several runs is hardly affected by whatever else the machine is doing.
        static TimeSpan Fastest(Action check) => Enumerable.Range(0, 5).Min(_ =>
        {
            var started = Stopwatch.GetTimestamp();
            check();
            return Stopwatch.GetElapsedTime(started);
        });

        var wrongPassword = Fastest(() => hasher.Verify("wrong", KnownHash));
        Assert.InRange(Fastest(() => hasher.VerifyPlaceholder("wrong")) / wrongPassword, 0.7, 1.4);
        Assert.InRange(Fastest(() => hasher.Verify("wrong", "not a hash")) / wrongPassword, 0.7, 1.4);
        Assert.InRange(Fastest(() => hasher.Verify("wrong", KnownPepperedHash)) / wrongPassword, 0.7, 1.4);
    }

    [Fact]
    public async Task SettingAPepper_ProtectsExistingAccounts_AndNewPasswords()
    {
        var ct = TestContext.Current.CancellationToken;
        var before = (await ReadAccountsAsync()).Values.Select(account => PasswordHash.Parse(account.Password)!).ToList();
        Assert.All(before, hash => Assert.Null(hash.KeyId));

        await using var server = ServerWithPepper(Pepper);

        // An account signs in with its old password, changes it, and an administrator creates another one.
        using var admin = server.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(admin, "Admin", "admin")).StatusCode);
        using var user = server.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(user, "User", "user")).StatusCode);
        var change = await user.PutAsJsonAsync("/api/v1/User/me/password", new ChangePasswordDto { CurrentPassword = "user", Password = "Changed-Pass-8842z!" }, ct);
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
        var created = await admin.PostAsJsonAsync("/api/v1/User", new AddUserDto { Username = "new-user", Password = "Created-Pass-5521y!", UserTypeId = (int)PrimaryKeys.UserTypes.User }, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var other = server.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(other, "User", "Changed-Pass-8842z!")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(other, "new-user", "Created-Pass-5521y!")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(other, "new-user", "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(other, "nobody", "wrong")).StatusCode);

        var after = await ReadAccountsAsync();
        Assert.Equal(before.Count + 1, after.Count);
        Assert.All(after.Values, account => Assert.Equal(Hasher(Pepper).KeyId, PasswordHash.Parse(account.Password)!.KeyId));

        // The hashes without the pepper are gone from the files too, not only from the table.
        var files = await ReadDatabaseFilesAsync();
        Assert.All(before, hash => Assert.DoesNotContain(hash.ToString().Split('$')[^1], files, StringComparison.Ordinal));

        // Starting again with the same pepper changes nothing.
        await using var restarted = ServerWithPepper(Pepper);
        using var afterRestart = restarted.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(afterRestart, "Admin", "admin")).StatusCode);
        Assert.Equal(after, await ReadAccountsAsync());
    }

    [Theory]
    [InlineData("", "is not set")]
    [InlineData(OtherPepper, "is not the pepper")]
    public async Task AMissingOrDifferentPepper_StopsTheStart_AndLeavesTheHashesAlone(string pepper, string expectedError)
    {
        await using (var server = ServerWithPepper(Pepper))
        {
            _ = server.Server;
        }

        var accounts = await ReadAccountsAsync();

        await using var misconfigured = ServerWithPepper(pepper);
        var error = Assert.Throws<InvalidOperationException>(() => misconfigured.Server);

        Assert.Contains(expectedError, error.Message);
        Assert.Equal(accounts, await ReadAccountsAsync());
    }

    [Fact]
    public async Task AShortPepper_StopsTheStart_WithoutShowingIt()
    {
        await using var server = ServerWithPepper("too-short-pepper");

        var error = Assert.Throws<OptionsValidationException>(() => server.Server);

        Assert.Contains("at least 32 characters", error.Message);
        Assert.DoesNotContain("too-short-pepper", error.Message);
    }

    private static PasswordHasher Hasher(string? pepper = null) => new(Options.Create(new PasswordOptions { Pepper = pepper }));

    private WebApplicationFactory<Program> ServerWithPepper(string? pepper)
        => _factory.WithWebHostBuilder(builder => builder.UseSetting("PasswordOptions:Pepper", pepper));

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string username, string password)
        => client.PostAsJsonAsync(
            "/api/v1/User/login",
            new LoginUserDto { Username = username, Password = password },
            TestContext.Current.CancellationToken);

    /// <summary>Stores a hash the way v1.1.0 to v2.2.0 did, with the salt in its own column.</summary>
    private async Task StoreOldHashAsync(string username, string password)
    {
        var salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, Encoding.UTF8.GetBytes(salt), 220_000, HashAlgorithmName.SHA512, 32);

        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseContext>().Users
            .Where(u => u.Username == username)
            .ExecuteUpdateAsync(
                update => update.SetProperty(u => u.Password, Convert.ToBase64String(hash)).SetProperty(u => u.Salt, salt),
                TestContext.Current.CancellationToken);
    }

    private async Task<Dictionary<string, (string Password, string Salt)>> ReadAccountsAsync()
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DatabaseContext>().Users
            .AsNoTracking()
            .ToDictionaryAsync(u => u.Username, u => (u.Password, u.Salt), TestContext.Current.CancellationToken);
    }

    /// <summary>The raw content of the database file and its write-ahead log.</summary>
    private async Task<string> ReadDatabaseFilesAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var connectionString = scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.GetConnectionString();
        var path = new SqliteConnectionStringBuilder(connectionString).DataSource;

        var content = string.Empty;
        foreach (var file in new[] { path, $"{path}-wal" }.Where(File.Exists))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.Latin1);
            content += await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        }

        return content;
    }
}
