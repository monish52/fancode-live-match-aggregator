# Design

```
Provider A ──POST /webhooks/provider-a──► adapter A ─┐
                                                     ├─► ApplyService ─► MySQL ◄── read API (precedence on read)
Provider B ◄──GET score / commentary──── adapter B ──┘
                                        (poller)
```

Both adapters turn a provider message into the same `NormalizedUpdate` (one match, one provider, an optional snapshot, zero or more balls) and call one `ApplyService`, so the ordering, revision and duplicate rules exist in one place.

The core property: stored values only move forward. A provider's snapshot is the maximum by `(sequence, revision)`, and a ball's text is the maximum by `revision`. Applying an update twice, or updates in any order, gives the same result, which covers retries, repeated polls, delayed messages and concurrent requests.

## Database choice

**MySQL 8.4 (InnoDB)**, accessed with Dapper and hand-written SQL. InnoDB's row locks and primary keys make the version check and the `deliveryId` claim atomic in the database, not in application code, so correctness holds across processes. MySQL also supports the row comparison `(sequence, revision) < (?, ?)` that the rule needs.

The trade-off: MySQL's upsert (`ON DUPLICATE KEY UPDATE`) has no `WHERE` clause, so each rule takes two statements in one transaction (see Concurrency). Postgres can do it in one (`ON CONFLICT ... DO UPDATE ... WHERE`), which is the main thing it would add. SQLite's single writer lock would hide the concurrency question, and MongoDB's filtered `updateOne` is clumsier for tuples.

## Data model

| Table | Key | Holds |
|---|---|---|
| `matches` | `match_id` | Client id, title, `primary_provider` |
| `provider_match_map` | `(provider, provider_match_id)` | Provider id → client match (seed data) |
| `provider_snapshot` | `(match_id, provider)` | Latest applied snapshot **per provider** |
| `commentary` | `(match_id, provider, ball_id)` | One row per ball per provider at its newest revision; indexed on `(match_id, provider, sequence)` |
| `inbound_delivery` | `(provider, delivery_id)` | Processed push deliveries and their outcome |
| `provider_health` | `(match_id, provider)` | Last poll success/error; failure counters for score and commentary |

Data is stored per provider and combined only on read, so sequences from different providers are never compared and the precedence rule can change without re-ingesting. I kept latest state rather than an event log: correction history wasn't required, and an append-only event table would be the next step if it were.

## Concurrency

Each rule is two statements in the request's transaction: insert the row if it is absent, then update it only if the incoming version is newer.

```sql
-- 1. insert if absent; the "update" is a deliberate no-op when the row exists
INSERT INTO provider_snapshot (...) VALUES (...) ON DUPLICATE KEY UPDATE match_id = match_id;
-- 2. apply only when strictly newer for this provider
UPDATE provider_snapshot SET ...
WHERE match_id = ? AND provider = ? AND (sequence, revision) < (?, ?);
-- balls: the same, with  WHERE ... AND revision < ?
```

Both statements lock the row, and an InnoDB `UPDATE` evaluates its `WHERE` against the latest committed row, not the transaction's snapshot. So when two requests race, the higher version is stored whichever commits last, with no read-compare-write gap in C#. Details:
- `INSERT IGNORE` is avoided because it also turns real errors (e.g. a bad foreign key) into warnings.
- The connection sets `UseAffectedRows`, so "rows affected" means "changed" (MySQL's default counts rows matched). Applied = inserted or updated.
- Writes run at `READ COMMITTED`, which avoids most gap locking, and always lock rows in the same order (webhook: delivery, snapshot, ball; poller: snapshot, balls, health), so ordinary row locks cannot deadlock. A deadlock from InnoDB's gap locking is still possible in theory: the victim has already rolled back, so the whole unit of work is retried, up to three attempts.
- Each read endpoint runs its queries in one read-only `REPEATABLE READ` transaction, so a response never mixes two moments. These reads take no locks and never block writers.

Tests send 45 snapshots concurrently in a shuffled order, one delivery 10 times concurrently, and 10 corrections of one ball concurrently, and check the results.

Alternatives considered: one upsert with `IF(newer, ...)` per column (correct only if the version columns are assigned last: fragile); `SELECT ... FOR UPDATE` plus a comparison in code; a per-match in-process lock (one process only); a match-keyed queue (the shape at scale).

**Single-process assumption:** only the poller assumes one instance. Two would be harmless, since polls are idempotent, but wasteful (fix: a lease per match).

## Idempotency

- **Push:** inside the transaction that applies the update, the handler first inserts `(provider, deliveryId)`. If the row exists, it returns `duplicate` and changes nothing; a concurrent retry waits on the key's lock until the first commits (duplicate) or rolls back (proceeds). A repeated `deliveryId` is a duplicate whatever its body, as the contract says a retry carries the same message. Validation and match lookup run before the claim, so a rejected message (400/422) is never recorded and can be fixed and resent under the same id.
- **Poll:** there is no message identity, so the rules alone decide: an unchanged or stale response touches zero rows. The poller also skips parsing and applying when a body matches the last one applied (it still records health); the repeated-poll test runs with that shortcut on and off.

## Push and poll

| | Push (A) | Poll (B) |
|---|---|---|
| Timing | Provider decides | We decide; the interval adds latency |
| Message identity | `deliveryId` | None; tuple/revision rules only |
| Duplicates from | Provider retries | Every unchanged poll |
| Failure signal | Silence, which is ambiguous with balls ~30–60 s apart | Explicit: 503, timeout, invalid body |
| On failure we | Acknowledge only after commit | Keep last good state, record health, back off |
| Payload | One event | Full, growing commentary list |

The poller fetches score and commentary separately, before opening a transaction, so no connection waits on a slow provider, and a newer score is applied even if the commentary call failed. While polls fail, the delay doubles from 2 s to a 15 s cap, with jitter.

## Provider precedence and conflicts

**Rule:** each match has a configured `primary_provider` (`provider-a`). The view uses the first provider, primary first and then the others in ordinal order, that has stored any data for the match, and takes both score and commentary from it. Responses include `source`, and `stale` when that provider's latest polls of that endpoint failed: score and commentary have separate failure counters, so a failed commentary call does not mark a fresh score stale.

I chose whole-provider precedence over per-field merging because mixing (runs from A, wickets from B) can describe a scoreboard that never existed. Commentary is not merged either: `ballId` and `sequence` are provider-scoped, so a merged list would duplicate or misorder balls.

During a primary error the view serves that provider's last good state, marked `stale`. **Automatic failover is designed, not built:** a poll provider is unhealthy after N failures or T seconds without success, a push provider after T seconds of silence while `live` if the other provider advanced meanwhile, with hysteresis against flapping. A switch moves the whole commentary list and can step the score backwards; `source` makes that visible.

## Failure recovery

| Webhook response | Meaning | Provider should |
|---|---|---|
| `200 processed` | Committed (applied, or stale and ignored) | Stop |
| `200 duplicate` | Already processed; nothing changed | Stop |
| `400` / `422` | Invalid payload / unknown `providerMatchId` | Not retry |
| `5xx` / timeout | Not processed, or unknown | Retry with the same `deliveryId` |

**Crash around the acknowledgement:** we respond only after `COMMIT`, and InnoDB's defaults (`innodb_flush_log_at_trx_commit=1`, `sync_binlog=1`) put the commit on disk before it returns. A crash before commit rolls back, so the provider's retry is processed normally. A crash after commit but before the response leaves the delivery recorded, so the retry returns `duplicate` and changes nothing. At-least-once delivery plus idempotent processing gives an exactly-once effect.

**Other failures:**
- **Provider B error:** stored state is untouched, the failing endpoint's counter goes up, and that part of the view shows `stale` while B is the source. If an apply fails in the database, the health update is recorded in a separate transaction.
- **Oversized values:** ids, `overs` and `text` longer than their columns are rejected as invalid (400 for webhooks), so they never reach MySQL as a 500 the provider would retry forever.
- **Database down:** webhooks return 500 (the provider retries), and the poller logs and backs off.
- **Restart:** all state is in MySQL. The schema is created idempotently on startup, and the first re-poll is harmless. A test restarts the app on the same database and compares API output.

## Caching

**Nothing is cached inside the service.** For one match, a read is a few indexed queries, and an in-process cache would add invalidation without a measurable gain. The fan-facing read routes send `Cache-Control: public, max-age=1`, so a CDN or browser can reuse a response for up to a second, at the cost of fans being up to a second behind (`/providers`, the debug view, is not cached). An `ETag` from the source, `(sequence, revision)` and the stale flag would let clients revalidate with `304`.

A server-side cache (the precomputed view below) must be shared by all instances and rebuilt on every change, health included: during a 503 no data changes but `stale` flips. Clearing after commit still races with a slow read that stores old data afterwards, so each view carries a version and only a newer one is stored, the same "only move forward" rule.

## First bottleneck

The read path. Every `GET` runs the precedence lookup and an ordered commentary query, so heavy read traffic saturates the connection pool long before ingestion notices. The next bottleneck is polling full commentary lists that grow all match.

## Hundreds of live matches and heavy reads

Rough assumptions, not measurements:
- **Writes:** a ball roughly every 45 s means 500 live matches × 2 providers is about **25–50 writes/s**, which one MySQL instance handles easily.
- **Polling:** 500 matches × 2 endpoints every 2 s is about **500 requests/s**, mostly unchanged.
- **Reads:** one popular match with 1M viewers refreshing every 5 s is about **200,000 requests/s on one key**.

Reads dominate and concentrate on a few hot matches. Changes, in order:

1. **Precomputed, versioned match view** (e.g. in Redis), rebuilt on each change, so reads stop hitting MySQL.
2. **CDN** with `max-age=1` and `ETag`: 200,000 req/s becomes about one origin request per key per second per edge.
3. **Push to clients** over SSE/WebSocket, sending deltas with the view version so clients detect gaps.
4. **Commentary pagination** (latest N, then `?beforeSequence=`).
5. **Queue-based ingestion:** the webhook writes to a queue keyed by match id (Kafka, or SQS FIFO grouped by match) and returns `202`, meaning "durably accepted". Workers apply in order per match, in parallel across matches, with a DLQ.
6. **Poller fleet** with a lease per match, an interval by status (1 s live, 60 s scheduled), a circuit breaker, and a cursor instead of full lists.
7. **Expiring dedupe keys:** `deliveryId`s only matter within the retry window.
8. **Metrics:** provider lag (`received_at − occurredAt`), stale/duplicate rates, poll errors, end-to-end freshness as an SLO.

## Assumptions

- An **equal** tuple with different content is ignored (the rule is "strictly newer").
- A correction that changes a ball's `sequence` takes the winning revision's sequence. Equal sequences are ordered by `ballId`.
- Status may move "backwards" if the tuple is newer; we trust provider order and don't validate cricket.
- Absent and `null` `snapshot`/`commentary` mean the same thing; a webhook with neither is a 400.
- A match with no data reports `scheduled`, a null score and empty commentary.
- A poll list that omits a ball never deletes it.
- `occurredAt` and `asOf` are for display and lag only, never ordering. A corrected ball shows the time of the event that carried its winning revision.
- `deliveryId` is unique per provider, across matches.
- Ids are case-sensitive (`utf8mb4_bin`), but that collation ignores trailing spaces, so `b1` and `b1 ` would be the same ball; provider ids are assumed not to end in spaces.
- **Extra endpoint** `GET /matches/{id}/providers` shows each provider's stored state, poll health and which one the view chose, so precedence and provider errors are observable (internal auth in production).
- **Limits:** one poller process, no correction history, no auth (as the brief allows; production webhooks would verify an HMAC signature).
