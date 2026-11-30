using Aggregator.Domain;
using Aggregator.Ingestion.ProviderB;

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

public class PollBackoffTests
{
    private static readonly ProviderBOptions Options = new() { IntervalMs = 2000, MaxBackoffMs = 15000 };

    [Fact]
    public void Healthy_polls_wait_exactly_the_interval() =>
        Assert.Equal(TimeSpan.FromMilliseconds(2000), ProviderBPollingService.NextDelay(Options, 0));

    // After failures the delay doubles from the interval up to the cap, plus 0-20% jitter.
    [Theory]
    [InlineData(1, 2000)]
    [InlineData(2, 4000)]
    [InlineData(3, 8000)]
    [InlineData(4, 15000)]   // 16 s, capped at 15 s
    [InlineData(50, 15000)]  // stays at the cap
    public void Failed_polls_back_off_with_jitter(int failures, double baseMs)
    {
        for (var i = 0; i < 200; i++) // jitter is random, so check many samples
        {
            var ms = ProviderBPollingService.NextDelay(Options, failures).TotalMilliseconds;
            Assert.InRange(ms, baseMs, baseMs * 1.2);
        }
    }
}
