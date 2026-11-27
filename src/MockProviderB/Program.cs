using Scenarios.ProviderB;

// Mock Provider B: a polling provider with an evolving match.
// Both endpoints answer from the timeline's current step. The step only changes through the
// admin endpoints or the optional auto-advance timer, so every poll is deterministic.

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(new ProviderBTimeline(ProviderBScenarios.Default()));
builder.Services.AddHostedService<AutoAdvance>();

var app = builder.Build();

app.MapGet("/provider/matches/{id}/score", (string id, ProviderBTimeline timeline) =>
    Respond(id, timeline, serve => new ScoreResponse("provider-b", id, serve.Snapshot)));

app.MapGet("/provider/matches/{id}/commentary", (string id, ProviderBTimeline timeline) =>
    Respond(id, timeline, serve => new CommentaryResponse("provider-b", id, serve.Items)));

// Admin: deterministic control of the timeline (used by tests and for manual demos).
app.MapGet("/provider/admin/state", (ProviderBTimeline t) => Describe(t.Current, t.Count));
app.MapPost("/provider/admin/advance", (ProviderBTimeline t) => Describe(t.Advance(), t.Count));
app.MapPost("/provider/admin/reset", (ProviderBTimeline t) =>
{
    t.Reset();
    return Describe(t.Current, t.Count);
});

app.Run();

static IResult Respond(string id, ProviderBTimeline timeline, Func<Serve, object> body)
{
    if (id != ProviderBScenarios.ProviderMatchId)
        return Results.NotFound(new { error = "unknown_match", providerMatchId = id });

    return timeline.Current.Step switch
    {
        Serve serve => Results.Json(body(serve), ProviderBScenarios.Json),
        Fail fail => Results.Json(new { error = "temporarily_unavailable" }, statusCode: fail.StatusCode),
        _ => Results.Problem("unknown step"),
    };
}

static IResult Describe((int Index, PollStep Step) current, int count) =>
    Results.Ok(new { step = current.Index, of = count, name = current.Step.Name });

/// <summary>Advances the timeline every MockProviderB:AutoAdvanceSeconds (0 = off).</summary>
internal sealed class AutoAdvance(ProviderBTimeline timeline, IConfiguration config, ILogger<AutoAdvance> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = config.GetValue("MockProviderB:AutoAdvanceSeconds", 0);
        if (seconds <= 0) return;

        log.LogInformation("Auto-advancing every {Seconds}s; now at step {Name}", seconds, timeline.Current.Step.Name);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var (index, step) = timeline.Advance();
            log.LogInformation("Step {Index}: {Name}", index, step.Name);
            if (index == timeline.Count - 1) return;
        }
    }
}

/// <summary>Marker type so tests can host this app with WebApplicationFactory.</summary>
public sealed class MockProviderBMarker;
