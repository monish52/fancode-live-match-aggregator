using System.Net.Http.Json;
using Scenarios.ProviderA;

// Mock Provider A: posts a scripted, deterministic sequence of webhook events.
//
//   dotnet run --project src/MockProviderA -- [--url <webhook>] [--scenario <name>] [--delay-ms <ms>]
//
// Scenarios:
//   worked-example  steps 1-6 from the brief (ordered, repeated deliveryId, out-of-order ball,
//                   delayed older snapshot, correction of an earlier ball)
//   corrections     a score correction (4,2) and a late lower revision of a ball
//   all             worked-example, then corrections (default)
//
// Like a real provider, it retries a delivery with the SAME deliveryId on a 5xx or a
// connection error, and does not retry a 4xx.

var url = Arg("--url") ?? "http://localhost:5080/webhooks/provider-a";
var scenario = Arg("--scenario") ?? "all";
var delayMs = int.Parse(Arg("--delay-ms") ?? "1000");

IReadOnlyList<Step> corrections =
[
    new("7 score correction (4,2): 11/1", ProviderAScenarios.ScoreCorrection()),
    new("8 late lower revision of b2 (ignored)", ProviderAScenarios.StaleBallRevision()),
];

IReadOnlyList<Step>? steps = scenario switch
{
    "worked-example" => ProviderAScenarios.WorkedExample(),
    "corrections" => corrections,
    "all" => [.. ProviderAScenarios.WorkedExample(), .. corrections],
    _ => null,
};

if (steps is null)
{
    Console.Error.WriteLine($"Unknown scenario '{scenario}'. Use worked-example, corrections or all.");
    return 2;
}

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
Console.WriteLine($"Posting {steps.Count} event(s) to {url}");

foreach (var step in steps)
{
    var result = await DeliverAsync(http, url, step.Event);
    Console.WriteLine($"[{step.Event.DeliveryId}] {step.Name} -> {result}");
    await Task.Delay(delayMs);
}

return 0;

static async Task<string> DeliverAsync(HttpClient http, string url, WebhookEvent evt)
{
    const int maxAttempts = 5;
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            using var response = await http.PostAsJsonAsync(url, evt, ProviderAScenarios.Json);
            var body = await response.Content.ReadAsStringAsync();
            if ((int)response.StatusCode < 500 || attempt == maxAttempts)
                return $"{(int)response.StatusCode} {body}";
            Console.WriteLine($"  {(int)response.StatusCode}, retrying with the same deliveryId");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (attempt == maxAttempts) return $"gave up after {maxAttempts} attempts: {ex.Message}";
            Console.WriteLine($"  {ex.GetType().Name}, retrying with the same deliveryId");
        }
        await Task.Delay(TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt)));
    }
}

string? Arg(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
