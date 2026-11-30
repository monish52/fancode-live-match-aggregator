using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Aggregator.Domain;
using Dapper;
using Microsoft.Extensions.Options;
using Aggregator.Data;
using MySqlConnector;

namespace Aggregator.Ingestion.ProviderB;

public sealed class ProviderBOptions
{
    public const string HttpClientName = "provider-b";

    public string BaseUrl { get; set; } = "http://localhost:5090";
    public bool Enabled { get; set; } = true;
    public int IntervalMs { get; set; } = 2000;
    public int MaxBackoffMs { get; set; } = 15000;
    public int TimeoutMs { get; set; } = 2000;

    /// <summary>Skip parsing and applying a response body that is byte-identical to the last one applied
    /// (poll health is still recorded).</summary>
    public bool SkipUnchangedBodies { get; set; } = true;
}

/// <summary>Outcome of one poll of one match, for logs and tests.</summary>
public sealed record PollResult(string MatchId, string Score, string Commentary, IReadOnlyList<string> Errors)
{
    public bool Succeeded => Errors.Count == 0;
}

/// <summary>
/// Polls Provider B once for every mapped match. There is no message identity on this path, so
/// idempotency comes entirely from the snapshot and revision rules in ApplyService: an unchanged
/// or stale response changes nothing.
///
/// Score and commentary are fetched independently. HTTP calls happen before the transaction opens,
/// so no database connection is held across a slow provider. A failed or invalid response applies
/// nothing for that endpoint and is recorded in provider_health; the last good state stays served.
/// </summary>
public sealed class ProviderBPoller(
    MySqlDataSource db,
    IHttpClientFactory httpClientFactory,
    ApplyService apply,
    IOptions<ProviderBOptions> options,
    ILogger<ProviderBPoller> log)
{
    // Last applied body hash per (match, endpoint). In memory on purpose: after a restart the first
    // poll simply re-applies, which the tuple rules make harmless.
    private readonly ConcurrentDictionary<(string MatchId, string Endpoint), string> _lastApplied = new();

    public async Task<IReadOnlyList<PollResult>> PollOnceAsync(CancellationToken ct = default)
    {
        IEnumerable<(string ProviderMatchId, string MatchId)> mappings;
        await using (var conn = await db.OpenConnectionAsync(ct))
        {
            mappings = await conn.QueryAsync<(string, string)>(
                "SELECT provider_match_id, match_id FROM provider_match_map WHERE provider = @Provider ORDER BY match_id",
                new { Provider = Providers.B });
        }

        var results = new List<PollResult>();
        foreach (var (providerMatchId, matchId) in mappings)
            results.Add(await PollMatchAsync(providerMatchId, matchId, ct));
        return results;
    }

    private async Task<PollResult> PollMatchAsync(string providerMatchId, string matchId, CancellationToken ct)
    {
        var http = httpClientFactory.CreateClient(ProviderBOptions.HttpClientName);
        var id = Uri.EscapeDataString(providerMatchId);
        var scoreFetch = await FetchAsync(http, $"provider/matches/{id}/score", ct);
        var commentaryFetch = await FetchAsync(http, $"provider/matches/{id}/commentary", ct);

        var errors = new List<string>();
        string scoreOutcome = "failed", commentaryOutcome = "failed";
        NormalizedSnapshot? snapshot = null;
        IReadOnlyList<NormalizedBall>? balls = null;
        string? scoreHash = null, commentaryHash = null;
        bool scoreFailed = false, commentaryFailed = false;

        if (scoreFetch.Body is { } scoreBody)
        {
            scoreHash = Hash(scoreBody);
            if (IsUnchanged(matchId, "score", scoreHash)) scoreOutcome = "unchanged";
            else
            {
                var (s, error) = ProviderBMapper.ParseScore(scoreBody, providerMatchId);
                if (error is null) snapshot = s;
                else { errors.Add($"score: {error}"); scoreFailed = true; }
            }
        }
        else { errors.Add($"score: {scoreFetch.Error}"); scoreFailed = true; }

        if (commentaryFetch.Body is { } commentaryBody)
        {
            commentaryHash = Hash(commentaryBody);
            if (IsUnchanged(matchId, "commentary", commentaryHash)) commentaryOutcome = "unchanged";
            else
            {
                var (b, error) = ProviderBMapper.ParseCommentary(commentaryBody, providerMatchId);
                if (error is null) balls = b;
                else { errors.Add($"commentary: {error}"); commentaryFailed = true; }
            }
        }
        else { errors.Add($"commentary: {commentaryFetch.Error}"); commentaryFailed = true; }

        try
        {
            (scoreOutcome, commentaryOutcome) = await Db.InTransactionAsync(db, async (conn, tx) =>
            {
                var (score, commentary) = (scoreOutcome, commentaryOutcome);
                if (snapshot is not null || balls is not null)
                {
                    var result = await apply.ApplyAsync(conn, tx, new NormalizedUpdate(matchId, Providers.B, snapshot, balls ?? []));
                    if (snapshot is not null) score = result.Snapshot.ToString().ToLowerInvariant();
                    if (balls is not null) commentary = $"applied={result.BallsApplied},ignored={result.BallsIgnored}";
                }
                await RecordHealthAsync(conn, tx, matchId, scoreFailed, commentaryFailed, errors);
                return (score, commentary);
            }, ct);

            // Remember bodies only once they are committed.
            if (snapshot is not null) _lastApplied[(matchId, "score")] = scoreHash!;
            if (balls is not null) _lastApplied[(matchId, "commentary")] = commentaryHash!;
        }
        catch (MySqlException ex)
        {
            // The apply failed in the database, so the health update rolled back with it. Record the
            // failure in its own transaction, or the view would keep saying "not stale" while B's data
            // stops changing. If the database is down, this throws too and the polling loop backs off.
            errors.Add($"apply failed: {ex.Message}");
            (scoreOutcome, commentaryOutcome) = ("failed", "failed");
            await Db.InTransactionAsync(db, async (conn, tx) =>
            {
                await RecordHealthAsync(conn, tx, matchId, scoreFailed: true, commentaryFailed: true, errors);
                return 0;
            }, ct);
        }

        var pollResult = new PollResult(matchId, scoreOutcome, commentaryOutcome, errors);
        if (pollResult.Succeeded)
            log.LogDebug("Polled {MatchId}: score={Score} commentary={Commentary}", matchId, scoreOutcome, commentaryOutcome);
        else
            log.LogWarning("Poll of {MatchId} had errors; last good state kept: {Errors}", matchId, string.Join(" | ", errors));
        return pollResult;
    }

    private bool IsUnchanged(string matchId, string endpoint, string hash) =>
        options.Value.SkipUnchangedBodies
        && _lastApplied.TryGetValue((matchId, endpoint), out var last)
        && last == hash;

    private static async Task<(string? Body, string? Error)> FetchAsync(HttpClient http, string path, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(path, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return response.IsSuccessStatusCode ? (body, null) : (null, $"http {(int)response.StatusCode}");
        }
        catch (HttpRequestException ex) { return (null, $"connection error: {ex.Message}"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return (null, "timeout"); }
    }

    /// <summary>
    /// Score and commentary each have their own failure counter, so a failed commentary call does not
    /// mark a fresh score stale, and the other way round. A counter goes up by one on a failed poll of
    /// that endpoint and back to 0 on a good one (an "unchanged" body counts as good).
    /// </summary>
    private static Task RecordHealthAsync(MySqlConnection conn, MySqlTransaction tx, string matchId,
        bool scoreFailed, bool commentaryFailed, List<string> errors) =>
        conn.ExecuteAsync(
            """
            INSERT INTO provider_health
              (match_id, provider, last_success_at, last_error_at, last_error, score_failures, commentary_failures)
            VALUES
              (@MatchId, @Provider, IF(@Ok, UTC_TIMESTAMP(6), NULL), IF(@Ok, NULL, UTC_TIMESTAMP(6)), @Error,
               @ScoreFailed, @CommentaryFailed) AS new
            ON DUPLICATE KEY UPDATE
              last_success_at     = COALESCE(new.last_success_at, provider_health.last_success_at),
              last_error_at       = COALESCE(new.last_error_at, provider_health.last_error_at),
              last_error          = COALESCE(new.last_error, provider_health.last_error),
              score_failures      = IF(new.score_failures = 0, 0, provider_health.score_failures + 1),
              commentary_failures = IF(new.commentary_failures = 0, 0, provider_health.commentary_failures + 1)
            """,
            new
            {
                MatchId = matchId, Provider = Providers.B, Ok = errors.Count == 0,
                Error = errors.Count == 0 ? null : string.Join(" | ", errors),
                ScoreFailed = scoreFailed ? 1 : 0, CommentaryFailed = commentaryFailed ? 1 : 0,
            }, tx);

    private static string Hash(string body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
}

/// <summary>Runs the poller on an interval, backing off exponentially (with jitter) while polls fail.</summary>
public sealed class ProviderBPollingService(
    ProviderBPoller poller, IOptions<ProviderBOptions> options, ILogger<ProviderBPollingService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (!o.Enabled)
        {
            log.LogInformation("Provider B polling is disabled");
            return;
        }

        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var results = await poller.PollOnceAsync(stoppingToken);
                failures = results.All(r => r.Succeeded) ? 0 : failures + 1;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures++; // e.g. the database is down; keep the loop alive
                log.LogError(ex, "Provider B poll loop failed");
            }

            try { await Task.Delay(NextDelay(o, failures), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    public static TimeSpan NextDelay(ProviderBOptions o, int consecutiveFailures)
    {
        if (consecutiveFailures == 0) return TimeSpan.FromMilliseconds(o.IntervalMs);
        var backoff = Math.Min(o.MaxBackoffMs, o.IntervalMs * Math.Pow(2, Math.Min(consecutiveFailures, 10) - 1));
        var jitter = Random.Shared.NextDouble() * 0.2 * backoff;
        return TimeSpan.FromMilliseconds(backoff + jitter);
    }
}
