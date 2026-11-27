using Aggregator.Domain;

namespace Aggregator.Tests;

public class SnapshotVersionTests
{
    [Theory]
    [InlineData(5, 1, 4, 9, true)]   // sequence decides first
    [InlineData(4, 2, 4, 1, true)]   // same sequence, higher revision
    [InlineData(4, 1, 4, 1, false)]  // equal is not newer
    [InlineData(4, 1, 4, 2, false)]
    [InlineData(3, 9, 4, 1, false)]
    public void Newer_is_lexicographic_sequence_then_revision(long seq, int rev, long otherSeq, int otherRev, bool expected)
    {
        Assert.Equal(expected, new SnapshotVersion(seq, rev).IsNewerThan(new SnapshotVersion(otherSeq, otherRev)));
    }
}

public class PrecedenceRuleTests
{
    [Fact]
    public void Primary_wins_when_it_has_data() =>
        Assert.Equal("provider-a", PrecedenceRule.ChooseSource("provider-a", ["provider-b", "provider-a"]));

    [Fact]
    public void Falls_back_to_another_provider_when_primary_has_nothing() =>
        Assert.Equal("provider-b", PrecedenceRule.ChooseSource("provider-a", ["provider-b"]));

    [Fact]
    public void Fallback_order_is_deterministic() =>
        Assert.Equal("provider-b", PrecedenceRule.ChooseSource("provider-a", ["provider-c", "provider-b"]));

    [Fact]
    public void No_data_means_no_source() =>
        Assert.Null(PrecedenceRule.ChooseSource("provider-a", []));
}
