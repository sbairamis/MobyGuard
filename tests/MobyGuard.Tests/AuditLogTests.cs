using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MobyGuard.Database.Context;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Helpers;
using MobyGuard.Pagination;
using MobyGuard.Repos;

namespace MobyGuard.Tests;

public class AuditLogTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public AuditLogTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Export_WritesTheEntriesTheSearchMatches_NewestFirst_AsQuotedCsv()
    {
        var admin = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        await AddLogsAsync(
            Log("maria.k", "web/storefront", "Pushed \"1.28.0\"", new DateTime(2026, 12, 1, 9, 30, 5, DateTimeKind.Utc)),
            Log("=HYPERLINK(\"http://evil\")", "web/storefront", "-2+3", new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc)),
            Log("leo.d", "infra/redis", "not exported", new DateTime(2026, 12, 3, 11, 0, 0, DateTimeKind.Utc)));

        var response = await admin.GetAsync(
            "/api/v1/AuditLog/export?SearchBy=2&ValueStr=web/", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Matches(@"^""?mobyguard-audit-log-\d{8}-\d{4}\.csv""?$", response.Content.Headers.ContentDisposition?.FileName);

        var bytes = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(Encoding.UTF8.Preamble.ToArray(), bytes[..3]);

        var lines = Encoding.UTF8.GetString(bytes[3..]).Split("\r\n");
        Assert.Equal(
            "\"ID\",\"Time (UTC)\",\"Event\",\"Who\",\"Who (user ID)\",\"Target\",\"Target (user ID)\",\"Repository\",\"Actions\",\"Details\",\"Client IP\"",
            lines[0]);
        Assert.Equal(4, lines.Length);
        Assert.Equal(string.Empty, lines[3]);

        // Newest first; a formula-like value starts with an apostrophe, and quotes are doubled.
        Assert.Contains("\"2026-12-02T10:00:00Z\",\"Manifest_Pushed\",\"'=HYPERLINK(\"\"http://evil\"\")\"", lines[1]);
        Assert.Contains("\"'-2+3\"", lines[1]);
        Assert.Contains("\"2026-12-01T09:30:05Z\",\"Manifest_Pushed\",\"maria.k\"", lines[2]);
        Assert.Contains("\"Pushed \"\"1.28.0\"\"\"", lines[2]);
        Assert.DoesNotContain(lines, line => line.Contains("infra/redis"));
    }

    [Fact]
    public async Task Export_IsRecordedInTheAuditLog_WithItsSearchAndNumberOfEntries()
    {
        var admin = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        await AddLogsAsync(
            Log("maria.k", "web/storefront", string.Empty, DateTime.UtcNow.AddHours(-2)),
            Log("leo.d", "infra/redis", string.Empty, DateTime.UtcNow.AddHours(-1)));

        var export = await admin.GetAsync("/api/v1/AuditLog/export?SearchBy=2&ValueStr=infra", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);

        var page = await admin.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            $"/api/v1/AuditLog?PageNumber=1&PageSize=20&SearchBy=4&ValueStr={AuditLogEnums.Description.Audit_Log_Exported}",
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(page!.Data!);
        Assert.Equal(nameof(PrimaryKeys.UserTypes.Admin), entry.Username);
        Assert.Equal("search: Repository; value: infra; entries: 1", entry.Details);
    }

    [Fact]
    public async Task Export_WithoutASearch_HasEveryEntry_AndIsForAdminsOnly()
    {
        var user = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);
        var forbidden = await user.GetAsync("/api/v1/AuditLog/export", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var admin = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        int total;
        using (var scope = _factory.Services.CreateScope())
        {
            total = await scope.ServiceProvider.GetRequiredService<DatabaseContext>().AuditLogs
                .CountAsync(TestContext.Current.CancellationToken);
        }

        var csv = await admin.GetStringAsync("/api/v1/AuditLog/export", TestContext.Current.CancellationToken);

        // The header, one line per entry (the export's own entry is written before the file), and the final line end.
        Assert.Equal(total + 3, csv.Split("\r\n").Length);
    }

    [Fact]
    public async Task RetentionDaysZero_KeepsEveryEntry()
    {
        await AddLogsAsync(Log("ancient", "web/storefront", string.Empty, DateTime.UtcNow.AddYears(-5)));

        await using var keepEverything = _factory.WithWebHostBuilder(builder => builder.UseSetting("AuditLogOptions:RetentionDays", "0"));
        using var scope = keepEverything.Services.CreateScope();

        var purged = await scope.ServiceProvider.GetRequiredService<AuditLogRepository>()
            .PurgeExpiredLogsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, purged);
        Assert.True(await scope.ServiceProvider.GetRequiredService<DatabaseContext>().AuditLogs
            .AnyAsync(a => a.Username == "ancient", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("36501")]
    public async Task ARetentionPeriodOutOfRange_StopsTheStart(string days)
    {
        await using var server = _factory.WithWebHostBuilder(builder => builder.UseSetting("AuditLogOptions:RetentionDays", days));

        var error = Assert.Throws<OptionsValidationException>(() => server.Server);

        Assert.Contains("AuditLogOptions:RetentionDays", error.Message);
    }

    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("", "\"\"")]
    [InlineData(null, "\"\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("a,b\r\nc", "\"a,b\r\nc\"")]
    [InlineData("=1+1", "\"'=1+1\"")]
    [InlineData("+1", "\"'+1\"")]
    [InlineData("-1", "\"'-1\"")]
    [InlineData("@SUM(A1)", "\"'@SUM(A1)\"")]
    [InlineData("\tx", "\"'\tx\"")]
    [InlineData("a=b", "\"a=b\"")]
    public void Field_QuotesEveryValue_AndDisarmsFormulas(string? value, string expected)
        => Assert.Equal(expected, AuditLogCsv.Field(value));

    private static AuditLog Log(string username, string repository, string details, DateTime createdAt)
        => new(username, repository, "push", nameof(AuditLogEnums.Description.Manifest_Pushed))
        {
            Details = details,
            ClientIp = "10.0.0.7",
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };

    private async Task AddLogsAsync(params AuditLog[] logs)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        db.AuditLogs.AddRange(logs);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
