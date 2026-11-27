using Scenarios.ProviderA;

namespace Aggregator.Tests;

// Mock Provider B timeline (ProviderBScenarios.Default):
//   0 first score (10,1) 4/0 and ball inn1-0.4
//   1 unchanged
//   2 newer score (11,1) 4/1 and new ball inn1-0.5
//   3 stale: snapshot (10,1) 4/0 with a fresh asOf, list without inn1-0.5
//   4 temporary 503
//   5 recovered: (13,1) 10/1, inn1-0.5 corrected to revision 2, new ball inn1-1.1
[Collection("database")]
public class PollIngestionTests(DatabaseFixture db)
{
    private sealed class Harness(AggregatorApp app, MockProviderB provider) : IAsyncDisposable
    {
        public AggregatorApp App => app;
        public MockProviderB Provider => provider;
        public HttpClient Client { get; } = app.CreateClient();

        public async Task PollAsync(int times = 1)
        {
            for (var i = 0; i < times; i++) await app.Poller.PollOnceAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await app.DisposeAsync();
            await provider.DisposeAsync();
        }
    }

    private async Task<Harness> StartAsync(bool skipUnchangedBodies = true)
    {
        var provider = new MockProviderB();
        var app = new AggregatorApp(await db.CreateDatabaseAsync(), provider,
            new Dictionary<string, string> { ["ProviderB:SkipUnchangedBodies"] = skipUnchangedBodies.ToString() });
        return new Harness(app, provider);
    }

    private static string[] BallIds(CommentaryDto c) => c.Items.Select(i => i.BallId).ToArray();

    [Fact]
    public async Task First_poll_stores_score_and_commentary()
    {
        await using var h = await StartAsync();

        await h.PollAsync();

        var score = await h.Client.GetScoreAsync();
        Assert.Equal(("provider-b", 4, 0, "0.4", false), (score.Source, score.Runs, score.Wickets, score.Overs, score.Stale));
        Assert.Equal(["inn1-0.4"], BallIds(await h.Client.GetCommentaryAsync()));
    }

    // Run with and without the body-hash shortcut, so the snapshot and revision rules alone are
    // shown to make repeated polls harmless.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repeated_identical_polls_do_not_duplicate_anything(bool skipUnchangedBodies)
    {
        await using var h = await StartAsync(skipUnchangedBodies);
        await h.PollAsync();
        var before = await h.Client.GetStateAsync();

        await h.PollAsync(times: 3);       // same step
        await h.Provider.AdvanceAsync();   // step 1: identical body
        var results = await h.App.Poller.PollOnceAsync();

        Assert.Equal(before, await h.Client.GetStateAsync());
        var r = Assert.Single(results);
        Assert.Equal(skipUnchangedBodies ? ("unchanged", "unchanged") : ("ignored", "applied=0,ignored=1"),
            (r.Score, r.Commentary));
    }

    [Fact]
    public async Task Newer_score_and_new_ball_are_applied()
    {
        await using var h = await StartAsync();
        await h.PollAsync();

        await h.Provider.AdvanceAsync(2);  // step 2
        await h.PollAsync();

        var score = await h.Client.GetScoreAsync();
        Assert.Equal((4, 1, "0.5"), (score.Runs, score.Wickets, score.Overs));
        Assert.Equal(["inn1-0.4", "inn1-0.5"], BallIds(await h.Client.GetCommentaryAsync()));
    }

    [Fact]
    public async Task Stale_poll_with_a_fresh_timestamp_loses_to_the_stored_tuple()
    {
        await using var h = await StartAsync();
        await h.PollAsync();
        await h.Provider.AdvanceAsync(2);
        await h.PollAsync();
        var before = await h.Client.GetStateAsync();

        await h.Provider.AdvanceAsync();   // step 3: (10,1) with a newer asOf, shorter list
        var r = Assert.Single(await h.App.Poller.PollOnceAsync());

        Assert.Equal("ignored", r.Score);
        Assert.Equal(before, await h.Client.GetStateAsync()); // the omitted ball is not deleted either
    }

    [Fact]
    public async Task Provider_error_keeps_last_good_state_and_recovery_resumes()
    {
        await using var h = await StartAsync();
        await h.PollAsync();
        await h.Provider.AdvanceAsync(2);
        await h.PollAsync();
        var goodState = await h.Client.GetStateAsync();

        await h.Provider.AdvanceAsync(2);  // step 4: 503
        var failed = Assert.Single(await h.App.Poller.PollOnceAsync());
        await h.PollAsync();               // and again

        Assert.False(failed.Succeeded);
        Assert.Contains("http 503", failed.Errors[0]);
        var score = await h.Client.GetScoreAsync();
        Assert.True(score.Stale);
        Assert.Equal((4, 1), (score.Runs, score.Wickets));
        Assert.Equal(new[] { "inn1-0.4", "inn1-0.5" }, BallIds(await h.Client.GetCommentaryAsync()));
        var health = (await h.Client.GetProvidersAsync()).Single(p => p.Provider == "provider-b").Health!;
        Assert.Equal((2, 2), (health.ScoreFailures, health.CommentaryFailures)); // both endpoints failed twice
        // Byte-for-byte the last good state, except that score and commentary now say stale.
        Assert.Equal(goodState.Replace("\"stale\":false", "\"stale\":true"), await h.Client.GetStateAsync());

        await h.Provider.AdvanceAsync();   // step 5: recovered, with a correction
        await h.PollAsync();

        score = await h.Client.GetScoreAsync();
        Assert.Equal((10, 1, false), (score.Runs, score.Wickets, score.Stale));
        var commentary = await h.Client.GetCommentaryAsync();
        Assert.Equal(["inn1-0.4", "inn1-0.5", "inn1-1.1"], BallIds(commentary));
        Assert.Equal((2, "Edged and taken at second slip."),
            commentary.Items.Where(i => i.BallId == "inn1-0.5").Select(i => (i.Revision, i.Text)).Single());
    }

    [Fact]
    public async Task Primary_provider_wins_when_both_providers_have_data()
    {
        await using var h = await StartAsync();
        await h.Client.PushAllAsync(ProviderAScenarios.WorkedExample()); // provider A: 10/1, b1..b4
        await h.PollAsync();                                             // provider B: 4/0, one ball

        var score = await h.Client.GetScoreAsync();
        Assert.Equal(("provider-a", 10, 1), (score.Source, score.Runs, score.Wickets));
        Assert.Equal(["b1", "b2", "b3", "b4"], BallIds(await h.Client.GetCommentaryAsync()));

        var providers = await h.Client.GetProvidersAsync();
        var a = providers.Single(p => p.Provider == "provider-a");
        var b = providers.Single(p => p.Provider == "provider-b");
        Assert.Equal((true, true, 4), (a.IsPrimary, a.IsSource, a.BallCount));
        Assert.Equal((false, false, 1, 10L), (b.IsPrimary, b.IsSource, b.BallCount, b.Snapshot!.Sequence));
    }

    [Fact]
    public async Task Provider_unreachable_is_recorded_and_serves_nothing_new()
    {
        // No mock wired in: the poller's HTTP calls go to a port nothing listens on.
        await using var app = new AggregatorApp(await db.CreateDatabaseAsync(), settings: new Dictionary<string, string>
        {
            ["ProviderB:BaseUrl"] = "http://127.0.0.1:1",
            ["ProviderB:TimeoutMs"] = "500",
        });

        var r = Assert.Single(await app.Poller.PollOnceAsync());

        Assert.False(r.Succeeded);
        var client = app.CreateClient();
        Assert.Equal("scheduled", (await client.GetScoreAsync()).Status);
    }
}
