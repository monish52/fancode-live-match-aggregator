using System.Text.Json;
using System.Text.Json.Serialization;

namespace Scenarios.ProviderA;

// Provider A's wire format, as the provider sends it. Deliberately separate from the aggregator's
// own inbound types: a real provider and consumer don't share code.
public sealed record WebhookEvent(
    string Provider,
    string DeliveryId,
    DateTimeOffset OccurredAt,
    string ProviderMatchId,
    Snapshot? Snapshot,
    Commentary? Commentary);

public sealed record Snapshot(long Sequence, int Revision, string Status, int Innings, int Runs, int Wickets, string Overs);

public sealed record Commentary(string BallId, long Sequence, int Revision, int Innings, int Over, int Ball, string Text);

public sealed record Step(string Name, WebhookEvent Event);

/// <summary>Deterministic Provider A timelines. Used by the mock provider and by the tests.</summary>
public static class ProviderAScenarios
{
    public const string ProviderMatchId = "a-match-1001";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, // absent, not null
    };

    private static readonly DateTimeOffset Start = new(2026, 10, 22, 14, 0, 0, TimeSpan.Zero);

    private static WebhookEvent Event(string deliveryId, int secondsIn, Snapshot? snapshot, Commentary? commentary) =>
        new("provider-a", deliveryId, Start.AddSeconds(secondsIn), ProviderMatchId, snapshot, commentary);

    private static Snapshot Live(long seq, int rev, int runs, int wickets, string overs) =>
        new(seq, rev, "live", 1, runs, wickets, overs);

    private static Commentary Ball(string id, long seq, int rev, int over, int ball, string text) =>
        new(id, seq, rev, 1, over, ball, text);

    private static readonly WebhookEvent D2 =
        Event("d2", 30, Live(2, 1, 4, 1, "0.5"), Ball("b2", 2, 1, 0, 5, "out"));

    /// <summary>
    /// The worked push example from the brief, steps 1 to 6:
    /// ordered delivery, a repeated deliveryId, an out-of-order ball, a delayed older snapshot,
    /// and a correction of an earlier ball.
    /// </summary>
    public static IReadOnlyList<Step> WorkedExample() =>
    [
        new("1 ordered: (1,1) 4/0, ball b1", Event("d1", 0, Live(1, 1, 4, 0, "0.4"), Ball("b1", 1, 1, 0, 4, "four"))),
        new("2 ordered: (2,1) 4/1, ball b2", D2),
        new("3 repeated deliveryId d2", D2),
        new("4 ahead of d3: (4,1) 10/1, ball b4", Event("d4", 90, Live(4, 1, 10, 1, "1.1"), Ball("b4", 4, 1, 1, 1, "driven for six"))),
        new("5 delayed older snapshot (3,1) 8/1, late ball b3", Event("d3", 60, Live(3, 1, 8, 1, "1.0"), Ball("b3", 3, 1, 0, 6, "pulled for four"))),
        new("6 (4,1) repeated + b2 correction rev 2", Event("d5", 120, Live(4, 1, 10, 1, "1.1"), Ball("b2", 2, 2, 0, 5, "out, review stays out"))),
    ];

    /// <summary>A genuine score correction: same sequence, higher revision. Must be applied.</summary>
    public static WebhookEvent ScoreCorrection() =>
        Event("d6", 150, new Snapshot(4, 2, "live", 1, 11, 1, "1.1"), null);

    /// <summary>An older revision of b2 arriving late under a new deliveryId. Must be ignored.</summary>
    public static WebhookEvent StaleBallRevision() =>
        Event("d7", 160, null, Ball("b2", 2, 1, 0, 5, "out"));
}
