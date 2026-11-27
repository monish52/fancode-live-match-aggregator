using Aggregator.Domain;

namespace Aggregator.Ingestion.ProviderA;

// Inbound wire contract for Provider A webhooks. Every field is nullable so that a missing
// field becomes a clear 400 from the validator instead of a silent default value.
public sealed record ProviderAEvent(
    string? Provider,
    string? DeliveryId,
    DateTimeOffset? OccurredAt,
    string? ProviderMatchId,
    ProviderASnapshot? Snapshot,
    ProviderACommentary? Commentary);

public sealed record ProviderASnapshot(
    long? Sequence, int? Revision, string? Status, int? Innings, int? Runs, int? Wickets, string? Overs);

public sealed record ProviderACommentary(
    string? BallId, long? Sequence, int? Revision, int? Innings, int? Over, int? Ball, string? Text);

public sealed record WebhookResponse(
    string Result,              // "processed" | "duplicate"
    string DeliveryId,
    string? MatchId,
    string? Snapshot,           // "applied" | "ignored" | "absent"
    int? BallsApplied,
    int? BallsIgnored);

public static class ProviderAMapper
{
    public static List<string> Validate(ProviderAEvent? e)
    {
        var errors = new List<string>();
        if (e is null) { errors.Add("body is required"); return errors; }
        if (e.Provider is not null && e.Provider != Providers.A) errors.Add($"provider must be {Providers.A}");
        if (string.IsNullOrWhiteSpace(e.DeliveryId)) errors.Add("deliveryId is required");
        if (string.IsNullOrWhiteSpace(e.ProviderMatchId)) errors.Add("providerMatchId is required");
        if (e.Snapshot is null && e.Commentary is null) errors.Add("snapshot or commentary is required");
        PayloadRules.MaxLength(errors, "deliveryId", e.DeliveryId, PayloadRules.MaxIdLength);
        PayloadRules.MaxLength(errors, "providerMatchId", e.ProviderMatchId, PayloadRules.MaxIdLength);

        if (e.Snapshot is { } s)
            PayloadRules.Snapshot(errors, "snapshot", s.Sequence, s.Revision, s.Status, s.Innings, s.Runs, s.Wickets, s.Overs);

        if (e.Commentary is { } c)
            PayloadRules.Ball(errors, "commentary", c.BallId, c.Sequence, c.Revision, c.Innings, c.Over, c.Ball, c.Text);

        return errors;
    }

    /// <summary>Call only after Validate returned no errors.</summary>
    public static NormalizedUpdate ToNormalized(ProviderAEvent e, string matchId)
    {
        NormalizedSnapshot? snapshot = e.Snapshot is { } s
            ? new NormalizedSnapshot(s.Sequence!.Value, s.Revision!.Value, s.Status!, s.Innings!.Value,
                s.Runs!.Value, s.Wickets!.Value, s.Overs!, e.OccurredAt)
            : null;

        NormalizedBall[] balls = e.Commentary is { } c
            ? [new NormalizedBall(c.BallId!, c.Sequence!.Value, c.Revision!.Value, c.Innings!.Value,
                c.Over!.Value, c.Ball!.Value, c.Text!, e.OccurredAt)]
            : [];

        return new NormalizedUpdate(matchId, Providers.A, snapshot, balls);
    }
}
