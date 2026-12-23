using System.Net;
using System.Text.Json;
using MobyGuard.Classes;
using MobyGuard.Enumerators;

namespace MobyGuard.Tests;

public class UnexpectedErrorTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public UnexpectedErrorTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync()
    {
        _factory.DatabaseFaults.Clear();
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("/api/v1/RetentionPolicy", "RetentionPolicies")]
    [InlineData("/api/v1/WebhookSubscription", "WebhookSubscriptions")]
    [InlineData("/api/v1/User/1", "Users")]
    public async Task AnUnexpectedError_ReturnsTheGenericProblemResponse_WithoutItsDetails(string path, string table)
    {
        var client = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        HttpResponseMessage response;
        using (_factory.DatabaseFaults.FailQueriesOn(table))
        {
            response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        }

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal(500, problem.GetProperty("status").GetInt32());
        Assert.Equal(ResponseMessages.InternalServerError, problem.GetProperty("detail").GetString());
        Assert.Equal("An error occurred while processing your request.", problem.GetProperty("title").GetString());
        Assert.Equal("https://tools.ietf.org/html/rfc9110#section-15.6.1", problem.GetProperty("type").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("traceId").GetString()));

        Assert.DoesNotContain("Simulated", body);
        Assert.False(problem.TryGetProperty("exception", out _));
    }
}
