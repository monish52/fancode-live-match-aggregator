using System.Net;
using System.Text;
using Scenarios.ProviderA;

namespace Aggregator.Tests;

[Collection("database")]
public class PushIngestionTests(DatabaseFixture db)
{
    private static readonly IReadOnlyList<Step> Worked = ProviderAScenarios.WorkedExample();

    private async Task<(AggregatorApp App, HttpClient Client)> StartAsync()
    {
        var app = new AggregatorApp(await db.CreateDatabaseAsync());
        return (app, app.CreateClient());
    }

    private static string[] BallIds(CommentaryDto c) => c.Items.Select(i => i.BallId).ToArray();

    [Fact]
    public async Task Ordered_ingestion_applies_score_and_commentary()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        await client.PushAllAsync(Worked.Take(2));

        var score = await client.GetScoreAsync();
        Assert.Equal((4, 1, "0.5", "live", "provider-a"), (score.Runs, score.Wickets, score.Overs, score.Status, score.Source));
        Assert.Equal(["b1", "b2"], BallIds(await client.GetCommentaryAsync()));
    }

    [Fact]
    public async Task Duplicate_delivery_leaves_state_unchanged()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        await client.PushAllAsync(Worked.Take(2));
        var before = await client.GetStateAsync();

        var result = await client.PushAsync(Worked[2].Event); // d2 again

        Assert.Equal("duplicate", result.Result);
        Assert.Equal(before, await client.GetStateAsync());
    }

    [Fact]
    public async Task Older_snapshot_after_newer_keeps_newer_score_and_inserts_late_ball_in_order()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        await client.PushAllAsync(Worked.Take(4));
        var late = await client.PushAsync(Worked[4].Event); // d3: snapshot (3,1) + ball b3

        Assert.Equal("ignored", late.Snapshot);
        Assert.Equal(1, late.BallsApplied);
        var score = await client.GetScoreAsync();
        Assert.Equal((10, 1, "1.1"), (score.Runs, score.Wickets, score.Overs));
        Assert.Equal(["b1", "b2", "b3", "b4"], BallIds(await client.GetCommentaryAsync()));
    }

    [Fact]
    public async Task Commentary_correction_replaces_text_and_repeated_snapshot_is_ignored()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        await client.PushAllAsync(Worked.Take(5));
        var correction = await client.PushAsync(Worked[5].Event); // d5

        Assert.Equal("ignored", correction.Snapshot); // (4,1) is not strictly newer than (4,1)
        var commentary = await client.GetCommentaryAsync();
        Assert.Equal(["b1", "b2", "b3", "b4"], BallIds(commentary));
        var b2 = Assert.Single(commentary.Items, i => i.BallId == "b2");
        Assert.Equal((2, "out, review stays out"), (b2.Revision, b2.Text));
        var score = await client.GetScoreAsync();
        Assert.Equal((10, 1), (score.Runs, score.Wickets));
    }

    [Fact]
    public async Task Lower_commentary_revision_is_ignored()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        await client.PushAllAsync(Worked);

        var stale = await client.PushAsync(ProviderAScenarios.StaleBallRevision());

        Assert.Equal(0, stale.BallsApplied);
        var b2 = Assert.Single((await client.GetCommentaryAsync()).Items, i => i.BallId == "b2");
        Assert.Equal("out, review stays out", b2.Text);
    }

    [Fact]
    public async Task Score_correction_with_higher_revision_is_applied()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        await client.PushAllAsync(Worked);

        var result = await client.PushAsync(ProviderAScenarios.ScoreCorrection()); // (4,2)

        Assert.Equal("applied", result.Snapshot);
        Assert.Equal(11, (await client.GetScoreAsync()).Runs);
    }

    [Fact]
    public async Task Restart_against_same_database_keeps_score_status_and_commentary()
    {
        var connectionString = await db.CreateDatabaseAsync();
        string before;
        await using (var first = new AggregatorApp(connectionString))
        {
            var client = first.CreateClient();
            await client.PushAllAsync(Worked);
            before = await client.GetStateAsync();
        }

        await using var second = new AggregatorApp(connectionString);
        var after = await second.CreateClient().GetStateAsync();

        Assert.Equal(before, after);
        Assert.Contains("\"runs\":10", after);
    }

    [Fact]
    public async Task Concurrent_snapshots_converge_to_the_highest_tuple()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        var shuffle = new Random(42);

        var events = (
            from seq in Enumerable.Range(1, 15)
            from rev in Enumerable.Range(1, 3)
            select new WebhookEvent("provider-a", $"c-{seq}-{rev}", DateTimeOffset.UnixEpoch, ProviderAScenarios.ProviderMatchId,
                new Snapshot(seq, rev, "live", 1, seq * 10 + rev, 0, $"{seq}.{rev}"), null))
            .OrderBy(_ => shuffle.Next()) // arrival order must not matter (fixed seed, so a failure can be repeated)
            .ToList();

        await Task.WhenAll(events.Select(e => client.PushAsync(e)));

        var score = await client.GetScoreAsync();
        Assert.Equal((153, "15.3"), (score.Runs!.Value, score.Overs));
    }

    [Fact]
    public async Task Concurrent_retries_of_one_delivery_are_processed_once()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        var evt = Worked[0].Event;

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => client.PushAsync(evt)));

        Assert.Single(results, r => r.Result == "processed");
        Assert.Equal(9, results.Count(r => r.Result == "duplicate"));
        Assert.Equal(["b1"], BallIds(await client.GetCommentaryAsync()));
    }

    [Fact]
    public async Task Bad_requests_get_client_errors()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        var unknownProviderMatch = await client.PostEventAsync(Worked[0].Event with { ProviderMatchId = "a-match-404" });
        var malformed = await client.PostAsync(ApiExtensions.WebhookPath, new StringContent("{not json", Encoding.UTF8, "application/json"));
        var empty = await client.PostEventAsync(Worked[0].Event with { Snapshot = null, Commentary = null });
        var tooLong = await client.PostEventAsync(Worked[0].Event with { DeliveryId = new string('d', 129) });
        var unknownMatch = await client.GetAsync("/matches/nope/score");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownProviderMatch.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode); // 400, not a 500 from MySQL
        Assert.Equal(HttpStatusCode.NotFound, unknownMatch.StatusCode);
    }

    [Fact]
    public async Task Known_match_with_no_data_is_scheduled_with_empty_commentary()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        var score = await client.GetScoreAsync();
        var commentary = await client.GetCommentaryAsync();

        Assert.Equal(("scheduled", (int?)null, (string?)null), (score.Status, score.Runs, score.Source));
        Assert.Empty(commentary.Items);
        var raw = await client.GetAsync($"/matches/{ApiExtensions.MatchId}/score");
        Assert.Equal("public, max-age=1", raw.Headers.CacheControl?.ToString()); // edge caching only
    }
}
