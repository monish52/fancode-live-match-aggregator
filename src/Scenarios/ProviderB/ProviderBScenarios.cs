using System.Text.Json;
using System.Text.Json.Serialization;

namespace Scenarios.ProviderB;

// Provider B's wire format, as the provider serves it.
public sealed record ScoreResponse(string Provider, string ProviderMatchId, Snapshot Snapshot);

public sealed record Snapshot(
    long Sequence, int Revision, string Status, int Innings, int Runs, int Wickets, string Overs, DateTimeOffset AsOf);

public sealed record CommentaryResponse(string Provider, string ProviderMatchId, IReadOnlyList<Item> Items);

public sealed record Item(
    string BallId, long Sequence, int Revision, int Innings, int Over, int Ball, string Text, DateTimeOffset OccurredAt);

/// <summary>One step of the mock's timeline. Both endpoints answer from the current step.</summary>
public abstract record PollStep(string Name);

/// <summary>Serve this score and this full commentary list.</summary>
public sealed record Serve(string Name, Snapshot Snapshot, IReadOnlyList<Item> Items) : PollStep(Name);

/// <summary>Answer both endpoints with an error status (a temporary outage).</summary>
public sealed record Fail(string Name, int StatusCode = 503) : PollStep(Name);

/// <summary>
/// A deterministic, thread-safe cursor over a list of steps. It only moves when told to
/// (admin endpoint or auto-advance), so tests control exactly what each poll sees.
/// It stays on the last step once it gets there.
/// </summary>
public sealed class ProviderBTimeline(IReadOnlyList<PollStep> steps)
{
    private readonly Lock _gate = new();
    private int _index;

    public int Count => steps.Count;

    public (int Index, PollStep Step) Current
    {
        get { lock (_gate) return (_index, steps[_index]); }
    }

    public (int Index, PollStep Step) Advance()
    {
        lock (_gate)
        {
            if (_index < steps.Count - 1) _index++;
            return (_index, steps[_index]);
        }
    }

    public void Reset()
    {
        lock (_gate) _index = 0;
    }
}

public static class ProviderBScenarios
{
    public const string ProviderMatchId = "b-match-1001";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly DateTimeOffset Start = new(2026, 10, 22, 14, 0, 0, TimeSpan.Zero);

    private static Snapshot Live(long seq, int rev, int runs, int wickets, string overs, int secondsIn) =>
        new(seq, rev, "live", 1, runs, wickets, overs, Start.AddSeconds(secondsIn));

    private static Item Ball(string id, long seq, int rev, int over, int ball, string text, int secondsIn) =>
        new(id, seq, rev, 1, over, ball, text, Start.AddSeconds(secondsIn));

    private static readonly Item X1 = Ball("inn1-0.4", 70, 1, 0, 4, "Short and wide, cut away for four.", 0);
    private static readonly Item X2 = Ball("inn1-0.5", 71, 1, 0, 5, "Edged and taken at slip.", 30);
    private static readonly Item X2Corrected = Ball("inn1-0.5", 71, 2, 0, 5, "Edged and taken at second slip.", 30);
    private static readonly Item X3 = Ball("inn1-1.1", 73, 1, 1, 1, "Launched over long-on for six.", 90);

    /// <summary>
    /// Step 0  first score and ball
    /// Step 1  unchanged (identical body)
    /// Step 2  newer score and a new commentary item
    /// Step 3  stale: an older snapshot tuple with a newer asOf, and a list missing the newest ball
    /// Step 4  temporary error (503)
    /// Step 5  recovery: newer score, a correction of an earlier ball, and a new ball
    /// </summary>
    public static IReadOnlyList<PollStep> Default() =>
    [
        new Serve("0 first score and ball", Live(10, 1, 4, 0, "0.4", 0), [X1]),
        new Serve("1 unchanged", Live(10, 1, 4, 0, "0.4", 0), [X1]),
        new Serve("2 newer score + new ball", Live(11, 1, 4, 1, "0.5", 30), [X1, X2]),
        new Serve("3 stale snapshot (10,1) with a fresh asOf", Live(10, 1, 4, 0, "0.4", 300), [X1]),
        new Fail("4 temporary 503"),
        new Serve("5 recovered: newer score, correction, new ball", Live(13, 1, 10, 1, "1.1", 90), [X1, X2Corrected, X3]),
    ];
}
