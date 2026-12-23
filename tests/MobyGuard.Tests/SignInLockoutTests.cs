using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using MobyGuard.Auth;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.UserDtos;
using MobyGuard.Enumerators;
using MobyGuard.Global;

namespace MobyGuard.Tests;

public class SignInLockoutTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    private readonly CustomWebApplicationFactory _factory;

    /// <summary>Makes every wrong password a new one.</summary>
    private int _guesses;

    public SignInLockoutTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync()
    {
        await _factory.ResetDatabaseAsync();
        _factory.Clock.Freeze();
    }

    public ValueTask DisposeAsync()
    {
        _factory.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(4, 0)]
    [InlineData(5, 1)]
    [InlineData(6, 2)]
    [InlineData(8, 8)]
    [InlineData(12, 128)]
    [InlineData(15, 1024)]
    [InlineData(16, 1800)]
    [InlineData(1_000, 1800)]
    public void ALock_LastsTwiceAsLongAfterEachFailure_UpTo30Minutes(int failures, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), SignInLockout.LockAfter(failures));
    }

    [Fact]
    public void GuessingOneAccount_IsLimitedPerDay_HoweverItIsTimed()
    {
        // As soon as each lock ends, and with a break after some guesses so that the count is forgotten.
        foreach (var guessesBeforeABreak in Enumerable.Range(4, 20).Append(int.MaxValue))
        {
            var (lockout, clock) = CreateLockout();
            var end = clock.GetUtcNow().AddDays(1);
            var guesses = 0;

            while (clock.GetUtcNow() < end)
            {
                if (TryGuess(lockout, "User"))
                {
                    guesses++;
                    clock.Advance(guesses % guessesBeforeABreak == 0 ? TimeSpan.FromHours(1) : TimeSpan.Zero);
                }
                else
                {
                    clock.Advance(OneSecond);
                }
            }

            Assert.InRange(guesses, 50, 310);
        }
    }

    [Fact]
    public void AnAttemptDuringALock_DoesNotMakeItLonger()
    {
        var (lockout, clock) = CreateLockout();
        Guess(lockout, "User", times: 8);

        for (var i = 0; i < 100; i++)
        {
            Assert.False(TryGuess(lockout, "User"));
        }

        clock.Advance(TimeSpan.FromSeconds(8));
        Assert.True(TryGuess(lockout, "User"));
    }

    [Fact]
    public void WhenALockEnds_OnlyOneAttemptIsCheckedAtATime()
    {
        var (lockout, clock) = CreateLockout();
        Guess(lockout, "User", times: 5);
        clock.Advance(OneSecond);

        using (var first = lockout.TryStart("User", knownClient: null))
        {
            Assert.NotNull(first);
            Assert.Null(lockout.TryStart("User", knownClient: null));
        }

        // The first one succeeded, so the next may follow at once.
        using var second = lockout.TryStart("User", knownClient: null);
        Assert.NotNull(second);
    }

    [Fact]
    public void TheSameWrongPassword_CountsOnce_SoADeviceWithAnOldPasswordDoesNotLockTheAccount()
    {
        var (lockout, _) = CreateLockout();

        for (var i = 0; i < 50; i++)
        {
            using var attempt = lockout.TryStart("User", knownClient: null);
            Assert.NotNull(attempt);
            attempt.Fail(passwordFingerprint: 1);
        }
    }

    [Fact]
    public async Task GuessesFromManyAddresses_LockTheAccountForNewClients_ButNotForKnownOnes()
    {
        using var browser = CreateClient("198.51.100.10");
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(browser, "User", "user")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("198.51.100.20", "User", "user"));
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("198.51.100.20", "Service", "service"));

        await GuessFromManyAddressesAsync(["User", "Service", "Nobody"], guesses: 12);

        // The right password does not help from a new network, and the answer does not tell that it is right.
        Assert.Equal(HttpStatusCode.TooManyRequests, await GetTokenAsync("192.0.2.1", "User", "user"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await GetTokenAsync("192.0.2.1", "User", "wrong"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await GetTokenAsync("192.0.2.1", "Nobody", "wrong"));

        // The browser is known at any address, docker login in the same network.
        MoveTo(browser, "192.0.2.2");
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(browser, "User", "user")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("198.51.100.99", "User", "user"));
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("198.51.100.99", "Service", "service"));
    }

    [Fact]
    public async Task SignInsOfKnownClients_DoNotResetTheCountOfOthers()
    {
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("198.51.100.20", "Service", "service"));
        await GuessFromManyAddressesAsync(["Service"], guesses: 16);

        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("198.51.100.20", "Service", "service"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await GetTokenAsync("192.0.2.1", "Service", "service"));

        _factory.Clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("198.51.100.20", "Service", "service"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await GetTokenAsync("192.0.2.1", "Service", "service"));

        // One more guess after the lock brings back the longest one.
        _factory.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Unauthorized, await GetTokenAsync("192.0.2.3", "Service", "one-more"));
        _factory.Clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(HttpStatusCode.TooManyRequests, await GetTokenAsync("192.0.2.1", "Service", "service"));

        _factory.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("192.0.2.1", "Service", "service"));
    }

    [Fact]
    public async Task AKnownClient_HasItsOwnLimit_WhichDoesNotAffectItsNeighbours()
    {
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("198.51.100.20", "Service", "service"));

        for (var i = 0; i < Variables.LoginMaxRetries; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await GetTokenAsync("198.51.100.21", "Service", NextGuess()));
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, await GetTokenAsync("198.51.100.21", "Service", "service"));
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("198.51.100.20", "Service", "service"));
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("192.0.2.1", "Service", "service"));
    }

    [Fact]
    public async Task KnownClients_AreStillKnownAfterARestart_AndForgottenAfter30Days()
    {
        using var browser = CreateClient("198.51.100.10");
        var deviceCookie = ReadDeviceCookie(await LoginAsync(browser, "User", "user"))!;

        await using (var restarted = _factory.WithWebHostBuilder(_ => { }))
        {
            await GuessFromManyAddressesAsync(["User"], guesses: 12, restarted);

            Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(CreateClient("192.0.2.1", server: restarted), "User", "user")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await LoginAsync(CreateClient("192.0.2.1", deviceCookie, restarted), "User", "user")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("198.51.100.30", "User", "user", restarted));
        }

        _factory.Clock.Advance(TimeSpan.FromDays(Variables.KnownClientDays) + TimeSpan.FromMinutes(1));
        await GuessFromManyAddressesAsync(["User"], guesses: 12);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(CreateClient("192.0.2.1", deviceCookie), "User", "user")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, await GetTokenAsync("198.51.100.10", "User", "user"));

        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<KnownClientService>().PurgeExpiredAsync(TestContext.Current.CancellationToken);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<DatabaseContext>().KnownClients.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheDeviceCookie_BelongsToOneAccount_AndAForeignOneIsReplaced()
    {
        var response = await LoginAsync(CreateClient("198.51.100.10"), "User", "user");
        var cookie = ReadDeviceCookie(response)!;
        var header = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(KnownClientService.DeviceCookieName, StringComparison.Ordinal));
        Assert.Contains("httponly", header, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", header, StringComparison.OrdinalIgnoreCase);

        // It is kept at the next sign-in, stored only as a hash, and useless without the password.
        Assert.Equal(cookie, ReadDeviceCookie(await LoginAsync(CreateClient("192.0.2.1", cookie), "User", "user")));
        using (var scope = _factory.Services.CreateScope())
        {
            var stored = await scope.ServiceProvider.GetRequiredService<DatabaseContext>().KnownClients.Select(c => c.Client).ToListAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain(stored, client => client.Contains(cookie, StringComparison.OrdinalIgnoreCase));
        }

        var me = await CreateClient("192.0.2.1", cookie).GetAsync("/api/v1/User/me", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);

        // For another account it means nothing, and after signing in there it is replaced by a new one.
        await GuessFromManyAddressesAsync(["Admin"], guesses: 12);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginAsync(CreateClient("192.0.2.1", cookie), "Admin", "admin")).StatusCode);
        _factory.Clock.Advance(TimeSpan.FromHours(1));
        Assert.NotEqual(cookie, ReadDeviceCookie(await LoginAsync(CreateClient("192.0.2.1", cookie), "Admin", "admin")));
    }

    [Fact]
    public async Task AdministratorsCanLiftALockout_BySavingTheAccountOrResettingThePassword()
    {
        var admin = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        await GuessFromManyAddressesAsync(["Service"], guesses: 16);
        Assert.Equal(HttpStatusCode.TooManyRequests, await GetTokenAsync("192.0.2.1", "Service", "service"));

        var reset = await admin.PutAsJsonAsync(
            $"/api/v1/User/{(int)PrimaryKeys.UserTypes.Service}/password",
            new ResetPasswordDto { Password = "Reset-Pass-7731k!" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await GetTokenAsync("192.0.2.1", "Service", "Reset-Pass-7731k!"));
    }

    [Theory]
    [InlineData("192.0.2.77", "network:192.0.2.0/24")]
    [InlineData("::ffff:192.0.2.77", "network:192.0.2.0/24")]
    [InlineData("2001:db8:1:2:3:4:5:6", "network:2001:db8:1:2::/64")]
    public void ANetwork_IsA24RangeForIpv4_AndA64RangeForIpv6(string address, string expected)
    {
        Assert.Equal(expected, KnownClientService.DescribeNetwork(IPAddress.Parse(address)));
    }

    private static (SignInLockout Lockout, TestClock Clock) CreateLockout()
    {
        var clock = new TestClock();
        clock.Freeze();
        return (new SignInLockout(new MemoryCache(new MemoryCacheOptions()), clock), clock);
    }

    private bool TryGuess(SignInLockout lockout, string username)
    {
        using var attempt = lockout.TryStart(username, knownClient: null);
        attempt?.Fail((ushort)_guesses++);
        return attempt is not null;
    }

    /// <summary>Starts all guesses before the first one fails, so that none of them is refused.</summary>
    private void Guess(SignInLockout lockout, string username, int times)
    {
        var attempts = Enumerable.Range(0, times).Select(_ => lockout.TryStart(username, knownClient: null)!).ToList();
        attempts.ForEach(attempt => attempt.Fail((ushort)_guesses++));
    }

    private string NextGuess() => $"guess-{_guesses++}";

    /// <summary>Guesses as an attacker with many addresses does, waiting for the end of each lock.</summary>
    private async Task GuessFromManyAddressesAsync(string[] usernames, int guesses, WebApplicationFactory<Program>? server = null)
    {
        for (var i = 1; i <= guesses; i++)
        {
            foreach (var username in usernames)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, await GetTokenAsync($"203.0.{i}.1", username, NextGuess(), server));
            }

            if (i < guesses)
            {
                _factory.Clock.Advance(SignInLockout.LockAfter(i));
            }
        }
    }

    private HttpClient CreateClient(string address, string? deviceCookie = null, WebApplicationFactory<Program>? server = null)
    {
        var client = (server ?? _factory).CreateClient();
        MoveTo(client, address);
        if (deviceCookie is not null)
        {
            client.DefaultRequestHeaders.Add("Cookie", $"{KnownClientService.DeviceCookieName}={deviceCookie}");
        }

        return client;
    }

    private static void MoveTo(HttpClient client, string address)
    {
        client.DefaultRequestHeaders.Remove(CustomWebApplicationFactory.TestClientAddressHeader);
        client.DefaultRequestHeaders.Add(CustomWebApplicationFactory.TestClientAddressHeader, address);
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string username, string password)
        => client.PostAsJsonAsync(
            "/api/v1/User/login",
            new LoginUserDto { Username = username, Password = password },
            TestContext.Current.CancellationToken);

    /// <summary>Signs in the way docker login does: without cookies.</summary>
    private async Task<HttpStatusCode> GetTokenAsync(string address, string username, string password, WebApplicationFactory<Program>? server = null)
    {
        using var client = CreateClient(address, server: server);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
        return (await client.GetAsync("/api/v1/Token?service=registry", TestContext.Current.CancellationToken)).StatusCode;
    }

    private static string? ReadDeviceCookie(HttpResponseMessage response)
        => response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.Where(c => c.StartsWith($"{KnownClientService.DeviceCookieName}=", StringComparison.Ordinal))
                .Select(c => c.Split(';')[0].Split('=')[1])
                .SingleOrDefault()
            : null;
}
