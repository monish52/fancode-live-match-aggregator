using Dapper;
using MySqlConnector;

namespace Aggregator.Data;

public sealed class MatchConfig
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string PrimaryProvider { get; set; } = "";
    public Dictionary<string, string> ProviderMatchIds { get; set; } = new();
}

/// <summary>Creates the schema (idempotent) and upserts the configured matches and provider id mappings.</summary>
public sealed class DatabaseInitializer(MySqlDataSource db, IConfiguration config, ILogger<DatabaseInitializer> log)
{
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using (var conn = await db.OpenConnectionAsync(ct))
        {
            foreach (var statement in SchemaStatements())
                await conn.ExecuteAsync(statement);
        }

        var matches = config.GetSection("Matches").Get<List<MatchConfig>>() ?? [];
        // Fail at startup on a typo, instead of silently falling back to another provider on every read.
        foreach (var m in matches.Where(m => !m.ProviderMatchIds.ContainsKey(m.PrimaryProvider)))
            throw new InvalidOperationException(
                $"Match {m.Id}: PrimaryProvider '{m.PrimaryProvider}' is not one of its ProviderMatchIds");

        await Db.InTransactionAsync(db, async (conn, tx) =>
        {
            foreach (var m in matches)
            {
                await conn.ExecuteAsync(
                    """
                    INSERT INTO matches (match_id, title, primary_provider)
                    VALUES (@Id, @Title, @PrimaryProvider) AS new
                    ON DUPLICATE KEY UPDATE title = new.title, primary_provider = new.primary_provider
                    """, m, tx);

                foreach (var (provider, providerMatchId) in m.ProviderMatchIds)
                {
                    await conn.ExecuteAsync(
                        """
                        INSERT INTO provider_match_map (provider, provider_match_id, match_id)
                        VALUES (@provider, @providerMatchId, @matchId) AS new
                        ON DUPLICATE KEY UPDATE match_id = new.match_id
                        """, new { provider, providerMatchId, matchId = m.Id }, tx);
                }
            }
            return 0;
        }, ct);

        log.LogInformation("Database ready; {Count} configured match(es)", matches.Count);
    }

    /// <summary>schema.sql split into single statements (comments removed).</summary>
    private static IEnumerable<string> SchemaStatements()
    {
        var asm = typeof(DatabaseInitializer).Assembly;
        var name = asm.GetManifestResourceNames().Single(n => n.EndsWith("schema.sql", StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);

        var withoutComments = string.Join('\n', reader.ReadToEnd().Split('\n')
            .Select(line => line.IndexOf("--", StringComparison.Ordinal) is var i and >= 0 ? line[..i] : line));

        return withoutComments.Split(';')
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
    }
}
