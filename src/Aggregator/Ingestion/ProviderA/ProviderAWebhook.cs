using System.Text.Json;
using Aggregator.Data;
using Aggregator.Domain;
using Dapper;
using MySqlConnector;

namespace Aggregator.Ingestion.ProviderA;

/// <summary>
/// POST /webhooks/provider-a
///
/// Response contract:
///   200 processed  - committed. State was updated, or the update was stale and ignored.
///   200 duplicate  - this deliveryId was already processed; nothing changed.
///   400            - malformed payload. Do not retry.
///   422            - unknown providerMatchId. Do not retry.
///   5xx / timeout  - not processed, or unknown. Retry with the same deliveryId.
///
/// We respond only after the transaction commits. A crash before commit rolls everything back and
/// the provider's retry is processed normally. A crash after commit but before the response means
/// the retry hits the inbound_delivery primary key and returns "duplicate" with no state change.
/// </summary>
public sealed class ProviderAWebhook(MySqlDataSource db, ApplyService apply, ILogger<ProviderAWebhook> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IResult> HandleAsync(HttpRequest request, CancellationToken ct)
    {
        ProviderAEvent? evt;
        try { evt = await JsonSerializer.DeserializeAsync<ProviderAEvent>(request.Body, Json, ct); }
        catch (JsonException ex) { return Results.BadRequest(new { error = "invalid_json", detail = ex.Message }); }

        var errors = ProviderAMapper.Validate(evt);
        if (errors.Count > 0) return Results.BadRequest(new { error = "invalid_payload", errors });

        var matchId = await MatchDirectory.ResolveAsync(db, Providers.A, evt!.ProviderMatchId!);
        if (matchId is null)
        {
            log.LogWarning("Unknown provider match {ProviderMatchId} in delivery {DeliveryId}", evt.ProviderMatchId, evt.DeliveryId);
            return Results.UnprocessableEntity(new { error = "unknown_provider_match", evt.ProviderMatchId });
        }

        var update = ProviderAMapper.ToNormalized(evt, matchId);

        var response = await Db.InTransactionAsync(db, async (conn, tx) =>
        {
            // Claim the deliveryId first. A concurrent request with the same id waits on the primary
            // key's lock until we commit (then it sees the row: duplicate) or roll back (then it proceeds).
            // The update is a deliberate no-op, so 0 rows affected means "already claimed".
            var claimed = await conn.ExecuteAsync(
                """
                INSERT INTO inbound_delivery (provider, delivery_id, outcome, received_at)
                VALUES (@Provider, @DeliveryId, 'pending', UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE delivery_id = delivery_id
                """, new { Provider = Providers.A, evt.DeliveryId }, tx);

            if (claimed == 0)
                return new WebhookResponse("duplicate", evt.DeliveryId!, matchId, null, null, null);

            var result = await apply.ApplyAsync(conn, tx, update);
            await conn.ExecuteAsync(
                "UPDATE inbound_delivery SET outcome = @Outcome WHERE provider = @Provider AND delivery_id = @DeliveryId",
                new { Outcome = result.Describe(), Provider = Providers.A, evt.DeliveryId }, tx);

            log.LogInformation("Delivery {DeliveryId} for {MatchId}: {Outcome}", evt.DeliveryId, matchId, result.Describe());
            return new WebhookResponse("processed", evt.DeliveryId!, matchId,
                result.Snapshot.ToString().ToLowerInvariant(), result.BallsApplied, result.BallsIgnored);
        }, ct);

        return Results.Ok(response);
    }
}
