namespace Aggregator.Domain;

public static class Providers
{
    public const string A = "provider-a";
    public const string B = "provider-b";
}

public static class MatchStatuses
{
    public const string Scheduled = "scheduled";

    public static readonly IReadOnlySet<string> All =
        new HashSet<string> { "scheduled", "live", "innings_break", "completed", "abandoned" };
}

/// <summary>
/// A provider's snapshot version. Compared lexicographically: sequence first, then revision.
/// (5,1) &gt; (4,9); (4,2) &gt; (4,1); (4,1) is not newer than (4,1).
/// The database enforces the same rule in SQL (see ApplyService); this type documents it
/// and keeps it unit-testable.
/// </summary>
public readonly record struct SnapshotVersion(long Sequence, int Revision) : IComparable<SnapshotVersion>
{
    public int CompareTo(SnapshotVersion other) =>
        Sequence != other.Sequence
            ? Sequence.CompareTo(other.Sequence)
            : Revision.CompareTo(other.Revision);

    public bool IsNewerThan(SnapshotVersion other) => CompareTo(other) > 0;

    public override string ToString() => $"({Sequence},{Revision})";
}

/// <summary>Provider-neutral scoreboard snapshot. Both push and poll adapters produce this.</summary>
public sealed record NormalizedSnapshot(
    long Sequence,
    int Revision,
    string Status,
    int Innings,
    int Runs,
    int Wickets,
    string Overs,
    DateTimeOffset? ProviderTime)
{
    public SnapshotVersion Version => new(Sequence, Revision);
}

/// <summary>Provider-neutral commentary item for one logical ball.</summary>
public sealed record NormalizedBall(
    string BallId,
    long Sequence,
    int Revision,
    int Innings,
    int Over,
    int Ball,
    string Text,
    DateTimeOffset? ProviderTime);

/// <summary>Everything one provider message (webhook or poll response) says about one match.</summary>
public sealed record NormalizedUpdate(
    string MatchId,
    string Provider,
    NormalizedSnapshot? Snapshot,
    IReadOnlyList<NormalizedBall> Commentary);

public enum SnapshotOutcome { Absent, Applied, Ignored }

public sealed record ApplyResult(SnapshotOutcome Snapshot, int BallsApplied, int BallsIgnored)
{
    public string Describe() =>
        $"snapshot={Snapshot.ToString().ToLowerInvariant()};balls_applied={BallsApplied};balls_ignored={BallsIgnored}";
}

/// <summary>
/// Deterministic provider precedence: the match's configured primary first, then the others
/// in ordinal order. The first provider that has stored any data for the match is the source
/// for both score and commentary, so the two never mix providers.
/// </summary>
public static class PrecedenceRule
{
    public static string? ChooseSource(string primaryProvider, IReadOnlyCollection<string> providersWithData)
    {
        if (providersWithData.Contains(primaryProvider)) return primaryProvider;
        return providersWithData.Order(StringComparer.Ordinal).FirstOrDefault();
    }
}
