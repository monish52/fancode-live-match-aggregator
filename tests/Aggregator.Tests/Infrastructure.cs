using System.Net;
using System.Net.Http.Json;
using System.Text;
using Aggregator;
using Aggregator.Ingestion.ProviderB;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Scenarios.ProviderA;
using Testcontainers.MySql;

namespace Aggregator.Tests;

/// <summary>
/// One MySQL container for the whole test run; each test gets its own database. Connects as root
/// so it can create those databases.
/// </summary>
public sealed class DatabaseFixture : IAsyncLifetime
{
    private readonly MySqlContainer _container = new MySqlBuilder("mysql:8.4")
        .WithUsername("root")
        .WithPassword("test")
        .Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public async Task<string> CreateDatabaseAsync()
    {
        var name = "t_" + Guid.NewGuid().ToString("N");
        await using (var conn = new MySqlConnection(_container.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand($"CREATE DATABASE {name}", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        return new MySqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
    }
}

[CollectionDefinition("database")]
public sealed class DatabaseCollection : ICollectionFixture<DatabaseFixture>;

/// <summary>
/// The real aggregator, in process, pointed at a given database. The background poller is off;
/// poll tests call ProviderBPoller.PollOnceAsync directly so every poll is deterministic.
/// Pass a mock Provider B to route the poller's HTTP calls to it in memory, or a stub to answer
/// them with exact status codes and bodies.
/// </summary>
public sealed class AggregatorApp(
    string connectionString,
    MockProviderB? providerB = null,
    IReadOnlyDictionary<string, string>? settings = null,
    StubProviderB? stubB = null) : WebApplicationFactory<AggregatorMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:MySql", connectionString);
        builder.UseSetting("ProviderB:Enabled", "false");
        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            builder.UseSetting(key, value);

        if (providerB is not null)
            builder.ConfigureTestServices(services => services
                .AddHttpClient(ProviderBOptions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => providerB.Server.CreateHandler()));
        else if (stubB is not null)
            builder.ConfigureTestServices(services => services
                .AddHttpClient(ProviderBOptions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => stubB));
    }

    public ProviderBPoller Poller => Services.GetRequiredService<ProviderBPoller>();
}

/// <summary>
/// Answers the poller's two Provider B calls with whatever a test sets: any status code and any raw
/// body. Used for cases the scripted mock can't produce, like a malformed 200 or one endpoint failing.
/// </summary>
public sealed class StubProviderB : HttpMessageHandler
{
    public (HttpStatusCode Status, string Body) Score { get; set; } = (HttpStatusCode.ServiceUnavailable, "");
    public (HttpStatusCode Status, string Body) Commentary { get; set; } = (HttpStatusCode.ServiceUnavailable, "");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var (status, body) = request.RequestUri!.AbsolutePath.EndsWith("/score") ? Score : Commentary;
        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    // Prevents the HttpClient factory from disposing the stub between polls; the test owns it.
    protected override void Dispose(bool disposing) { }
}

/// <summary>Mock Provider B, in process. Tests move its timeline with the admin endpoints.</summary>
public sealed class MockProviderB : WebApplicationFactory<MockProviderBMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.UseSetting("MockProviderB:AutoAdvanceSeconds", "0");

    public async Task AdvanceAsync(int steps = 1)
    {
        var client = CreateClient();
        for (var i = 0; i < steps; i++)
            (await client.PostAsync("/provider/admin/advance", null)).EnsureSuccessStatusCode();
    }
}

// Client-side views of the read API responses.
public sealed record ScoreDto(string MatchId, string Status, string? Source, bool Stale, int? Innings, int? Runs, int? Wickets, string? Overs);
public sealed record ProviderHealthDto(DateTime? LastSuccessAt, DateTime? LastErrorAt, string? LastError,
    int ScoreFailures, int CommentaryFailures);
public sealed record ProviderSnapshotDto(long Sequence, int Revision, int Runs, int Wickets, string Overs);
public sealed record ProviderDto(string Provider, string ProviderMatchId, bool IsPrimary, bool IsSource,
    ProviderSnapshotDto? Snapshot, int BallCount, ProviderHealthDto? Health);
public sealed record BallDto(string BallId, long Sequence, int Revision, int Innings, int Over, int Ball, string Text);
public sealed record CommentaryDto(string MatchId, string? Source, bool Stale, List<BallDto> Items);
public sealed record WebhookResultDto(string Result, string DeliveryId, string? MatchId, string? Snapshot,
    int? BallsApplied, int? BallsIgnored);

public static class ApiExtensions
{
    public const string MatchId = "m-1001";
    public const string WebhookPath = "/webhooks/provider-a";

    public static Task<HttpResponseMessage> PostEventAsync(this HttpClient client, WebhookEvent evt) =>
        client.PostAsJsonAsync(WebhookPath, evt, ProviderAScenarios.Json);

    public static async Task<WebhookResultDto> PushAsync(this HttpClient client, WebhookEvent evt)
    {
        var response = await client.PostEventAsync(evt);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<WebhookResultDto>())!;
    }

    public static async Task PushAllAsync(this HttpClient client, IEnumerable<Step> steps)
    {
        foreach (var step in steps) await client.PushAsync(step.Event);
    }

    public static async Task<ScoreDto> GetScoreAsync(this HttpClient client) =>
        (await client.GetFromJsonAsync<ScoreDto>($"/matches/{MatchId}/score"))!;

    public static async Task<CommentaryDto> GetCommentaryAsync(this HttpClient client) =>
        (await client.GetFromJsonAsync<CommentaryDto>($"/matches/{MatchId}/commentary"))!;

    public static async Task<List<ProviderDto>> GetProvidersAsync(this HttpClient client) =>
        (await client.GetFromJsonAsync<List<ProviderDto>>($"/matches/{MatchId}/providers"))!;

    /// <summary>Raw score + commentary bodies, for "state is byte-for-byte unchanged" assertions.</summary>
    public static async Task<string> GetStateAsync(this HttpClient client) =>
        await client.GetStringAsync($"/matches/{MatchId}/score") + "\n" +
        await client.GetStringAsync($"/matches/{MatchId}/commentary");
}
