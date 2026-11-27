using Aggregator.Domain;
using Dapper;
using MySqlConnector;

namespace Aggregator.Ingestion;

/// <summary>
/// The single place where provider data changes stored state. Push and poll both call this.
///
/// MySQL's upsert (INSERT ... ON DUPLICATE KEY UPDATE) has no WHERE clause, so each rule is two
/// statements in the caller's transaction:
///   1. insert the row if it does not exist yet (a no-op if it does), then
///   2. UPDATE it only WHERE the stored version is older than the incoming one.
/// Each statement locks the row. The UPDATE evaluates its WHERE against the latest committed
/// version of the row (InnoDB updates always read the current row, not a snapshot), so when two
/// transactions race, the higher version is what ends up stored, in any commit order.
/// Rows affected is reliable because the data source sets UseAffectedRows (see Db).
/// </summary>
public sealed class ApplyService
{
    // "ON DUPLICATE KEY UPDATE match_id = match_id" is a deliberate no-op: insert if absent, else
    // leave the row alone. (INSERT IGNORE would also silence real errors such as a bad foreign key.)
    private const string InsertSnapshotIfAbsentSql =
        """
        INSERT INTO provider_snapshot
          (match_id, provider, sequence, revision, status, innings, runs, wickets, overs, provider_time, applied_at)
        VALUES
          (@MatchId, @Provider, @Sequence, @Revision, @Status, @Innings, @Runs, @Wickets, @Overs, @ProviderTime, UTC_TIMESTAMP(6))
        ON DUPLICATE KEY UPDATE match_id = match_id
        """;

    // Apply only when (sequence, revision) is strictly newer than what is stored for this provider.
    private const string UpdateSnapshotIfNewerSql =
        """
        UPDATE provider_snapshot
        SET sequence = @Sequence, revision = @Revision, status = @Status, innings = @Innings,
            runs = @Runs, wickets = @Wickets, overs = @Overs, provider_time = @ProviderTime,
            applied_at = UTC_TIMESTAMP(6)
        WHERE match_id = @MatchId AND provider = @Provider
          AND (sequence, revision) < (@Sequence, @Revision)
        """;

    private const string InsertBallIfAbsentSql =
        """
        INSERT INTO commentary
          (match_id, provider, ball_id, sequence, revision, innings, over_no, ball_no, text, provider_time, updated_at)
        VALUES
          (@MatchId, @Provider, @BallId, @Sequence, @Revision, @Innings, @Over, @Ball, @Text, @ProviderTime, UTC_TIMESTAMP(6))
        ON DUPLICATE KEY UPDATE match_id = match_id
        """;

    // A greater revision replaces the ball; an equal or lower revision leaves it unchanged.
    // The winning revision also brings its own sequence and descriptive fields.
    private const string UpdateBallIfNewerSql =
        """
        UPDATE commentary
        SET sequence = @Sequence, revision = @Revision, innings = @Innings, over_no = @Over,
            ball_no = @Ball, text = @Text, provider_time = @ProviderTime, updated_at = UTC_TIMESTAMP(6)
        WHERE match_id = @MatchId AND provider = @Provider AND ball_id = @BallId
          AND revision < @Revision
        """;

    public async Task<ApplyResult> ApplyAsync(MySqlConnection conn, MySqlTransaction tx, NormalizedUpdate update)
    {
        var snapshotOutcome = SnapshotOutcome.Absent;
        if (update.Snapshot is { } s)
        {
            var p = new
            {
                update.MatchId, update.Provider,
                s.Sequence, s.Revision, s.Status, s.Innings, s.Runs, s.Wickets, s.Overs,
                ProviderTime = s.ProviderTime?.UtcDateTime,
            };
            var changed = await InsertOrUpdateAsync(conn, tx, InsertSnapshotIfAbsentSql, UpdateSnapshotIfNewerSql, p);
            snapshotOutcome = changed ? SnapshotOutcome.Applied : SnapshotOutcome.Ignored;
        }

        int applied = 0, ignored = 0;
        foreach (var b in update.Commentary)
        {
            var p = new
            {
                update.MatchId, update.Provider,
                b.BallId, b.Sequence, b.Revision, b.Innings, b.Over, b.Ball, b.Text,
                ProviderTime = b.ProviderTime?.UtcDateTime,
            };
            if (await InsertOrUpdateAsync(conn, tx, InsertBallIfAbsentSql, UpdateBallIfNewerSql, p)) applied++;
            else ignored++;
        }

        return new ApplyResult(snapshotOutcome, applied, ignored);
    }

    /// <summary>True when the row was inserted, or updated because the incoming version is newer.</summary>
    private static async Task<bool> InsertOrUpdateAsync(
        MySqlConnection conn, MySqlTransaction tx, string insertSql, string updateSql, object parameters)
    {
        if (await conn.ExecuteAsync(insertSql, parameters, tx) == 1) return true;
        return await conn.ExecuteAsync(updateSql, parameters, tx) == 1;
    }
}
