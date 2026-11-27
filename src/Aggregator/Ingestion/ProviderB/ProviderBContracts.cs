using System.Text.Json;
using Aggregator.Domain;

namespace Aggregator.Ingestion.ProviderB;

// Inbound wire contract for Provider B poll responses. Nullable so missing fields are reported.
public sealed record ProviderBScoreResponse(string? Provider, string? ProviderMatchId, ProviderBSnapshot? Snapshot);

public sealed record ProviderBSnapshot(
    long? Sequence, int? Revision, string? Status, int? Innings, int? Runs, int? Wickets, string? Overs, DateTimeOffset? AsOf);

public sealed record ProviderBCommentaryResponse(string? Provider, string? ProviderMatchId, List<ProviderBItem>? Items);

public sealed record ProviderBItem(
    string? BallId, long? Sequence, int? Revision, int? Innings, int? Over, int? Ball, string? Text, DateTimeOffset? OccurredAt);

/// <summary>
/// Parses and validates a poll response. A response that fails validation is treated like a
/// provider error: nothing from it is applied, and the last good state stays in place.
/// </summary>
public static class ProviderBMapper
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static (NormalizedSnapshot? Snapshot, string? Error) ParseScore(string body, string providerMatchId)
    {
        ProviderBScoreResponse? r;
        try { r = JsonSerializer.Deserialize<ProviderBScoreResponse>(body, Json); }
        catch (JsonException ex) { return (null, $"invalid score json: {ex.Message}"); }

        var errors = new List<string>();
        if (r is null) return (null, "empty score response");
        if (r.ProviderMatchId != providerMatchId) errors.Add("providerMatchId does not match the request");
        if (r.Snapshot is not { } s) errors.Add("snapshot is required");
        else PayloadRules.Snapshot(errors, "snapshot", s.Sequence, s.Revision, s.Status, s.Innings, s.Runs, s.Wickets, s.Overs);
        if (errors.Count > 0) return (null, string.Join("; ", errors));

        var x = r.Snapshot!;
        return (new NormalizedSnapshot(x.Sequence!.Value, x.Revision!.Value, x.Status!, x.Innings!.Value,
            x.Runs!.Value, x.Wickets!.Value, x.Overs!, x.AsOf), null);
    }

    public static (IReadOnlyList<NormalizedBall>? Balls, string? Error) ParseCommentary(string body, string providerMatchId)
    {
        ProviderBCommentaryResponse? r;
        try { r = JsonSerializer.Deserialize<ProviderBCommentaryResponse>(body, Json); }
        catch (JsonException ex) { return (null, $"invalid commentary json: {ex.Message}"); }

        var errors = new List<string>();
        if (r is null) return (null, "empty commentary response");
        if (r.ProviderMatchId != providerMatchId) errors.Add("providerMatchId does not match the request");
        var items = r.Items ?? [];
        for (var i = 0; i < items.Count; i++)
        {
            var c = items[i];
            PayloadRules.Ball(errors, $"items[{i}]", c.BallId, c.Sequence, c.Revision, c.Innings, c.Over, c.Ball, c.Text);
        }
        if (errors.Count > 0) return (null, string.Join("; ", errors));

        return (items.Select(c => new NormalizedBall(c.BallId!, c.Sequence!.Value, c.Revision!.Value, c.Innings!.Value,
            c.Over!.Value, c.Ball!.Value, c.Text!, c.OccurredAt)).ToList(), null);
    }
}
