using Dapper;
using MySqlConnector;

namespace Aggregator.Data;

/// <summary>Looks up which client match a provider's match id belongs to.</summary>
public static class MatchDirectory
{
    public static async Task<string?> ResolveAsync(MySqlDataSource db, string provider, string providerMatchId)
    {
        await using var conn = await db.OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<string?>(
            "SELECT match_id FROM provider_match_map WHERE provider = @provider AND provider_match_id = @providerMatchId",
            new { provider, providerMatchId });
    }
}
