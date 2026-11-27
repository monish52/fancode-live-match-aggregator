using System.Data;
using Aggregator.Domain;
using Dapper;
using MySqlConnector;

namespace Aggregator.Read;

public sealed record ScoreView(
    string Status, int Innings, int Runs, int Wickets, string Overs,
    DateTime? ProviderUpdatedAt, DateTime AppliedAt);

/// <summary>
/// Stale is true when the provider we are serving from has failed its most recent score polls:
/// the score is the last good state, not necessarily the current one.
/// </summary>
public sealed record MatchView(string Id, string Title, string Status, string? Source, bool Stale, ScoreView? Score);

public sealed record ScoreResponse(
    string MatchId, string Status, string? Source, bool Stale,
    int? Innings, int? Runs, int? Wickets, string? Overs,
    DateTime? ProviderUpdatedAt);

public sealed record BallView(
    string BallId, long Sequence, int Revision, int Innings, int Over, int Ball, string Text, DateTime? OccurredAt);

/// <summary>Stale is true when the source's most recent commentary polls failed.</summary>
public sealed record CommentaryResponse(string MatchId, string? Source, bool Stale, IReadOnlyList<BallView> Items);

public sealed record ProviderSnapshotView(
    long Sequence, int Revision, string Status, int Innings, int Runs, int Wickets, string Overs,
    DateTime? ProviderTime, DateTime AppliedAt);

public sealed record ProviderHealthView(
    DateTime? LastSuccessAt, DateTime? LastErrorAt, string? LastError, int ScoreFailures, int CommentaryFailures);

public sealed record ProviderView(
    string Provider, string ProviderMatchId, bool IsPrimary, bool IsSource,
    ProviderSnapshotView? Snapshot, int BallCount, ProviderHealthView? Health);

/// <summary>
/// Builds the single client view. Provider precedence is decided here, at read time, so stored
/// data stays per provider and the rule can change without re-ingesting anything.
/// </summary>
public sealed class MatchReadService(MySqlDataSource db)
{
    private sealed class MatchRow
    {
        public string MatchId { get; init; } = "";
        public string Title { get; init; } = "";
        public string PrimaryProvider { get; init; } = "";
    }

    private sealed class SnapshotRow
    {
        public string Provider { get; init; } = "";
        public long Sequence { get; init; }
        public int Revision { get; init; }
        public string Status { get; init; } = "";
        public int Innings { get; init; }
        public int Runs { get; init; }
        public int Wickets { get; init; }
        public string Overs { get; init; } = "";
        public DateTime? ProviderTime { get; init; }
        public DateTime AppliedAt { get; init; }
    }

    private sealed class BallRow
    {
        public string BallId { get; init; } = "";
        public long Sequence { get; init; }
        public int Revision { get; init; }
        public int Innings { get; init; }
        public int OverNo { get; init; }
        public int BallNo { get; init; }
        public string Text { get; init; } = "";
        public DateTime? ProviderTime { get; init; }
    }

    private sealed class HealthRow
    {
        public string Provider { get; init; } = "";
        public DateTime? LastSuccessAt { get; init; }
        public DateTime? LastErrorAt { get; init; }
        public string? LastError { get; init; }
        public int ScoreFailures { get; init; }
        public int CommentaryFailures { get; init; }
    }

    private sealed record MatchData(
        MatchRow Match,
        Dictionary<string, SnapshotRow> Snapshots,
        Dictionary<string, int> BallCounts,
        Dictionary<string, HealthRow> Health,
        string? Source);

    private const string MatchColumns = "match_id AS MatchId, title AS Title, primary_provider AS PrimaryProvider";

    /// <summary>
    /// Runs one endpoint's reads in a read-only REPEATABLE READ transaction, so all of its queries see
    /// the same snapshot: a write that commits halfway through cannot give one response a score from
    /// before a ball and commentary from after it. InnoDB reads take no locks, so writers never wait.
    /// </summary>
    private async Task<T> ReadAsync<T>(Func<MySqlConnection, MySqlTransaction, Task<T>> read)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true);
        var result = await read(conn, tx);
        await tx.CommitAsync();
        return result;
    }

    public Task<IReadOnlyList<MatchView>> ListAsync() => ReadAsync<IReadOnlyList<MatchView>>(async (conn, tx) =>
    {
        var matches = await conn.QueryAsync<MatchRow>($"SELECT {MatchColumns} FROM matches ORDER BY match_id", transaction: tx);
        var views = new List<MatchView>();
        foreach (var m in matches) views.Add(ToView(await LoadAsync(conn, tx, m)));
        return views;
    });

    public Task<MatchView?> GetAsync(string matchId) => ReadAsync<MatchView?>(async (conn, tx) =>
    {
        var m = await FindAsync(conn, tx, matchId);
        return m is null ? null : ToView(await LoadAsync(conn, tx, m));
    });

    public async Task<ScoreResponse?> GetScoreAsync(string matchId)
    {
        var view = await GetAsync(matchId);
        if (view is null) return null;
        var s = view.Score;
        return new ScoreResponse(view.Id, view.Status, view.Source, view.Stale,
            s?.Innings, s?.Runs, s?.Wickets, s?.Overs, s?.ProviderUpdatedAt);
    }

    public Task<CommentaryResponse?> GetCommentaryAsync(string matchId) => ReadAsync<CommentaryResponse?>(async (conn, tx) =>
    {
        var m = await FindAsync(conn, tx, matchId);
        if (m is null) return null;

        var data = await LoadAsync(conn, tx, m);
        if (data.Source is null) return new CommentaryResponse(m.MatchId, null, false, []);
        var stale = data.Health.TryGetValue(data.Source, out var h) && h.CommentaryFailures > 0;

        // Ordered by the provider's commentary sequence, never by arrival time.
        // ball_id breaks ties so the order stays deterministic if a provider repeats a sequence.
        var balls = await conn.QueryAsync<BallRow>(
            """
            SELECT ball_id AS BallId, sequence AS Sequence, revision AS Revision, innings AS Innings,
                   over_no AS OverNo, ball_no AS BallNo, text AS Text, provider_time AS ProviderTime
            FROM commentary
            WHERE match_id = @MatchId AND provider = @Provider
            ORDER BY sequence, ball_id
            """, new { m.MatchId, Provider = data.Source }, tx);

        return new CommentaryResponse(m.MatchId, data.Source, stale, balls
            .Select(b => new BallView(b.BallId, b.Sequence, b.Revision, b.Innings, b.OverNo, b.BallNo, b.Text, b.ProviderTime))
            .ToList());
    });

    /// <summary>
    /// Debug view: what each provider has sent for this match and how its polling is doing.
    /// Shows why the client view picked its source.
    /// </summary>
    public Task<IReadOnlyList<ProviderView>?> GetProvidersAsync(string matchId) => ReadAsync<IReadOnlyList<ProviderView>?>(async (conn, tx) =>
    {
        var m = await FindAsync(conn, tx, matchId);
        if (m is null) return null;

        var data = await LoadAsync(conn, tx, m);
        var mapped = await conn.QueryAsync<(string Provider, string ProviderMatchId)>(
            "SELECT provider, provider_match_id FROM provider_match_map WHERE match_id = @MatchId ORDER BY provider",
            new { m.MatchId }, tx);

        return mapped.Select(p =>
        {
            data.Snapshots.TryGetValue(p.Provider, out var s);
            data.Health.TryGetValue(p.Provider, out var h);
            return new ProviderView(
                p.Provider, p.ProviderMatchId,
                IsPrimary: p.Provider == m.PrimaryProvider,
                IsSource: p.Provider == data.Source,
                s is null ? null : new ProviderSnapshotView(s.Sequence, s.Revision, s.Status, s.Innings, s.Runs,
                    s.Wickets, s.Overs, s.ProviderTime, s.AppliedAt),
                data.BallCounts.GetValueOrDefault(p.Provider),
                h is null ? null : new ProviderHealthView(h.LastSuccessAt, h.LastErrorAt, h.LastError,
                    h.ScoreFailures, h.CommentaryFailures));
        }).ToList();
    });

    private static Task<MatchRow?> FindAsync(MySqlConnection conn, MySqlTransaction tx, string matchId) =>
        conn.QuerySingleOrDefaultAsync<MatchRow>(
            $"SELECT {MatchColumns} FROM matches WHERE match_id = @matchId", new { matchId }, tx);

    private static async Task<MatchData> LoadAsync(MySqlConnection conn, MySqlTransaction tx, MatchRow m)
    {
        var snapshots = (await conn.QueryAsync<SnapshotRow>(
            """
            SELECT provider AS Provider, sequence AS Sequence, revision AS Revision, status AS Status,
                   innings AS Innings, runs AS Runs, wickets AS Wickets, overs AS Overs,
                   provider_time AS ProviderTime, applied_at AS AppliedAt
            FROM provider_snapshot WHERE match_id = @MatchId
            """, new { m.MatchId }, tx)).ToDictionary(s => s.Provider);

        var ballCounts = (await conn.QueryAsync<(string Provider, long Count)>(
            "SELECT provider, count(*) FROM commentary WHERE match_id = @MatchId GROUP BY provider",
            new { m.MatchId }, tx)).ToDictionary(x => x.Provider, x => (int)x.Count);

        var health = (await conn.QueryAsync<HealthRow>(
            """
            SELECT provider AS Provider, last_success_at AS LastSuccessAt, last_error_at AS LastErrorAt,
                   last_error AS LastError, score_failures AS ScoreFailures,
                   commentary_failures AS CommentaryFailures
            FROM provider_health WHERE match_id = @MatchId
            """, new { m.MatchId }, tx)).ToDictionary(h => h.Provider);

        // "Has data" means a snapshot or at least one ball. So a primary that has only sent commentary
        // is still the source: its score shows as null and the status as scheduled, even if another
        // provider has a live score. Deliberate: score and commentary always come from one provider.
        var providersWithData = snapshots.Keys.Union(ballCounts.Keys).ToHashSet();
        var source = PrecedenceRule.ChooseSource(m.PrimaryProvider, providersWithData);
        return new MatchData(m, snapshots, ballCounts, health, source);
    }

    private static MatchView ToView(MatchData d)
    {
        ScoreView? score = null;
        if (d.Source is not null && d.Snapshots.TryGetValue(d.Source, out var s))
            score = new ScoreView(s.Status, s.Innings, s.Runs, s.Wickets, s.Overs, s.ProviderTime, s.AppliedAt);

        var stale = d.Source is not null
            && d.Health.TryGetValue(d.Source, out var h)
            && h.ScoreFailures > 0;   // commentary has its own flag on /commentary

        // Before any snapshot we only know the match exists; report it as scheduled.
        var status = score?.Status ?? MatchStatuses.Scheduled;
        return new MatchView(d.Match.MatchId, d.Match.Title, status, d.Source, stale, score);
    }
}
