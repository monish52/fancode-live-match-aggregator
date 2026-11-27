using Aggregator.Data;
using Aggregator.Ingestion;
using Aggregator.Ingestion.ProviderA;
using Aggregator.Ingestion.ProviderB;
using Aggregator.Read;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Resolved lazily so tests can override ConnectionStrings:MySql.
builder.Services.AddSingleton(sp => Db.CreateDataSource(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("MySql")
    ?? throw new InvalidOperationException("ConnectionStrings:MySql is not configured")));
builder.Services.AddSingleton<DatabaseInitializer>();
builder.Services.AddSingleton<ApplyService>();
builder.Services.AddSingleton<ProviderAWebhook>();
builder.Services.AddSingleton<MatchReadService>();
builder.Services.AddProblemDetails();

// Provider B polling
builder.Services.Configure<ProviderBOptions>(builder.Configuration.GetSection("ProviderB"));
builder.Services.AddHttpClient(ProviderBOptions.HttpClientName, (sp, http) =>
{
    var o = sp.GetRequiredService<IOptions<ProviderBOptions>>().Value;
    http.BaseAddress = new Uri(o.BaseUrl.TrimEnd('/') + "/");
    http.Timeout = TimeSpan.FromMilliseconds(o.TimeoutMs);
});
builder.Services.AddSingleton<ProviderBPoller>();
builder.Services.AddHostedService<ProviderBPollingService>();

var app = builder.Build();
app.UseExceptionHandler();   // unhandled errors (e.g. database down) become 500, so providers retry

await app.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync();

// Ingestion
app.MapPost("/webhooks/provider-a",
    (HttpRequest req, ProviderAWebhook hook, CancellationToken ct) => hook.HandleAsync(req, ct));

// Client read API. The service caches nothing itself; responses may be reused by a CDN or browser
// for up to 1 second (see DESIGN.md, Caching), so there is no invalidation code in this process.
var reads = app.MapGroup("/matches").AddEndpointFilter(async (ctx, next) =>
{
    ctx.HttpContext.Response.Headers.CacheControl = "public, max-age=1";
    return await next(ctx);
});

reads.MapGet("", async (MatchReadService read) => Results.Ok(await read.ListAsync()));

reads.MapGet("/{id}", async (string id, MatchReadService read) =>
    await read.GetAsync(id) is { } m ? Results.Ok(m) : UnknownMatch(id));

reads.MapGet("/{id}/score", async (string id, MatchReadService read) =>
    await read.GetScoreAsync(id) is { } s ? Results.Ok(s) : UnknownMatch(id));

reads.MapGet("/{id}/commentary", async (string id, MatchReadService read) =>
    await read.GetCommentaryAsync(id) is { } c ? Results.Ok(c) : UnknownMatch(id));

// Extra (see DESIGN.md): per-provider state and poll health, to show why a source was chosen.
// Outside the cached group on purpose: when debugging you want the live state.
app.MapGet("/matches/{id}/providers", async (string id, MatchReadService read) =>
    await read.GetProvidersAsync(id) is { } p ? Results.Ok(p) : UnknownMatch(id));

app.Run();

static IResult UnknownMatch(string id) => Results.NotFound(new { error = "unknown_match", matchId = id });
