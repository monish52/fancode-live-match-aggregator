# Live Match Data Aggregator

Built as the take-home assignment for FanCode's first interview round.

Ingests one live cricket match from two providers (Provider A pushes webhooks, Provider B is polled), stores both in MySQL, and serves one score and one commentary list through a read API.

Design decisions, trade-offs and limits are in [DESIGN.md](DESIGN.md).

## Prerequisites

- **Docker** (Docker Desktop on macOS or Windows), for MySQL and for the integration tests (Testcontainers starts its own throwaway MySQL).
- **.NET 10 SDK.** You don't need to install it yourself. The setup script checks for one, and if there isn't one, it downloads Microsoft's official installer (`https://dot.net/v1/dotnet-install.*`) and installs the SDK into `.dotnet/` inside this repository. No admin rights are needed, nothing is installed system-wide, and deleting `.dotnet/` removes it. If an install is interrupted, run the script again: it removes the partial install and starts over.

```bash
./setup.sh          # macOS (Apple Silicon or Intel) and Linux
```
```powershell
powershell -ExecutionPolicy Bypass -File .\setup.ps1   # Windows
```

The project targets `net10.0`, and `global.json` pins the SDK to the 10.0 line, so a machine that also has .NET 11 still builds with 10. If you already have a .NET 10 SDK, the script does nothing and you can use plain `dotnet` commands instead of `dev.sh`.

Ports used: MySQL `3307`, aggregator `5080`, Mock Provider B `5090`.

## Run it

`dev.sh` (macOS/Linux) and `dev.ps1` (Windows) run each command with the SDK from setup. Use four terminals from the repository root:

```bash
# 1. MySQL (data is kept in a Docker volume across restarts)
./dev.sh db

# 2. Mock Provider B, auto-advancing through its timeline every 5 seconds
./dev.sh mock-b --MockProviderB:AutoAdvanceSeconds=5

# 3. The aggregator (creates the schema and seeds the match on startup; polls Provider B every 2s)
./dev.sh aggregator

# 4. Mock Provider A: posts the scripted webhook events
./dev.sh mock-a --scenario all --delay-ms 1000
```

On Windows, use `.\dev.ps1` with the same arguments (for example `.\dev.ps1 mock-b --MockProviderB:AutoAdvanceSeconds=5`). Each command maps to plain `dotnet`, e.g. `./dev.sh aggregator` is `dotnet run --project src/Aggregator`.

Mock Provider A options: `--url` (default `http://localhost:5080/webhooks/provider-a`), `--scenario` (`worked-example`, `corrections` or `all`), `--delay-ms` (pause between events). Each line it prints is the event and the aggregator's response.

Mock Provider B without `--MockProviderB:AutoAdvanceSeconds` stays on step 0 until you move it by hand (see below), which is the easiest way to see each case one at a time.

To start again from an empty database: `./dev.sh reset`, then step 1. Reset the database whenever you restart the mocks' scenarios: replaying Mock A against old data returns only `duplicate`, and resetting Mock B alone makes it look frozen, because its sequences go back below what is stored.

## The match

| | Id |
|---|---|
| Client match id | `m-1001` |
| Provider A match | `a-match-1001` |
| Provider B match | `b-match-1001` |

The mapping and the primary provider (`provider-a`) are seed data in `src/Aggregator/appsettings.json` under `Matches`.

## Client API

```bash
curl http://localhost:5080/matches
curl http://localhost:5080/matches/m-1001
curl http://localhost:5080/matches/m-1001/score
curl http://localhost:5080/matches/m-1001/commentary
curl http://localhost:5080/matches/m-1001/providers   # extra: per-provider state and poll health
curl -i http://localhost:5080/matches/unknown/score   # 404
```

| Route | Returns |
|---|---|
| `GET /matches` | Every known match: id, title, status, `source`, `stale`, and the score once one exists. |
| `GET /matches/{id}` | One match with status and score. |
| `GET /matches/{id}/score` | `status`, `innings`, `runs`, `wickets`, `overs`, `source`, `stale`, `providerUpdatedAt`. Before any snapshot: `status: "scheduled"` and null score fields. |
| `GET /matches/{id}/commentary` | `source`, `stale` and `items`: one entry per ball, newest applied revision, ordered by commentary `sequence`. Empty before any ball. |
| `GET /matches/{id}/providers` | What each provider has stored, which is primary, which one the client view uses, and Provider B's poll health. See DESIGN.md. |

`source` is the provider the score and commentary come from. `stale: true` means that provider's most recent polls of that endpoint failed, so the data shown is its last good state. Score and commentary are polled separately, so each has its own flag: on `/score` and `/matches` it covers the score, on `/commentary` the commentary.

The `/matches` routes (except `/providers`) send `Cache-Control: public, max-age=1`, so a CDN or browser may reuse a response for up to a second. The service itself caches nothing; see DESIGN.md.

## Provider endpoints

**Webhook (Provider A pushes here):**

```bash
curl -X POST http://localhost:5080/webhooks/provider-a \
  -H "Content-Type: application/json" \
  -d '{"provider":"provider-a","deliveryId":"d-1042","occurredAt":"2026-10-22T14:03:11.000Z","providerMatchId":"a-match-1001","snapshot":{"sequence":42,"revision":1,"status":"live","innings":1,"runs":98,"wickets":2,"overs":"12.4"},"commentary":{"ballId":"inn1-12.4","sequence":42,"revision":1,"innings":1,"over":12,"ball":4,"text":"Full and straight, driven to long-on for four."}}'
```

Send the same command twice: the second response is `"result":"duplicate"`. The response codes are described in DESIGN.md.

**Mock Provider B:**

```bash
curl http://localhost:5090/provider/matches/b-match-1001/score
curl http://localhost:5090/provider/matches/b-match-1001/commentary
curl http://localhost:5090/provider/admin/state           # current step
curl -X POST http://localhost:5090/provider/admin/advance # next step
curl -X POST http://localhost:5090/provider/admin/reset   # back to step 0
```

Its timeline (`src/Scenarios/ProviderB/ProviderBScenarios.cs`):

| Step | What it serves |
|---|---|
| 0 | First score `(10,1)` 4/0 and one ball |
| 1 | Identical to step 0 (unchanged response) |
| 2 | Newer score `(11,1)` 4/1 and a new ball |
| 3 | Stale: snapshot `(10,1)` with a newer `asOf`, and a list missing the newest ball |
| 4 | HTTP 503 on both endpoints |
| 5 | Recovered: `(13,1)` 10/1, a correction of an earlier ball, and a new ball |

Provider A's scenarios are in `src/Scenarios/ProviderA/ProviderAScenarios.cs`. `worked-example` is steps 1 to 6 of the worked push example in the brief; `corrections` adds a score correction `(4,2)` and a late lower revision of a ball.

Because Provider A is the primary, the client view shows Provider A's data as soon as it has any. To watch Provider B's data on the client API, run the aggregator and Mock B without Mock A (or use `/providers`).

## Tests

```bash
./dev.sh test        # Windows: .\dev.ps1 test
```

Docker must be running. Each test gets its own database in one shared MySQL container. The first run downloads the `mysql:8.4` image (a few minutes); after that the 39 tests take about 40 seconds, most of it MySQL starting up.

| Required case | Test |
|---|---|
| Ordered ingestion | `PushIngestionTests.Ordered_ingestion_applies_score_and_commentary` |
| Duplicate push delivery | `PushIngestionTests.Duplicate_delivery_leaves_state_unchanged` |
| Older snapshot after a newer one, late ball in sequence order | `PushIngestionTests.Older_snapshot_after_newer_keeps_newer_score_and_inserts_late_ball_in_order` |
| Commentary correction | `PushIngestionTests.Commentary_correction_replaces_text_and_repeated_snapshot_is_ignored` |
| Repeated identical polls | `PollIngestionTests.Repeated_identical_polls_do_not_duplicate_anything` |
| Stale poll | `PollIngestionTests.Stale_poll_with_a_fresh_timestamp_loses_to_the_stored_tuple` |
| Provider error keeps last good state | `PollIngestionTests.Provider_error_keeps_last_good_state_and_recovery_resumes` |
| Restart against the same database | `PushIngestionTests.Restart_against_same_database_keeps_score_status_and_commentary` |

Also covered:
- **Push:** score correction `(4,2)`; an equal or lower commentary revision is ignored; the newer score is served while a ball is still missing; bad requests (including oversized values) get client errors.
- **Concurrency:** 45 concurrent snapshots in shuffled order, 10 concurrent retries of one delivery, 10 concurrent corrections of one ball.
- **Poll:** an unreachable provider; an invalid 200 body counts as an error; a failed commentary call marks only the commentary stale; a database error while applying a poll is still recorded.
- **Other:** provider precedence, a mistyped primary provider stops startup, and unit tests for the version comparison, precedence and poll backoff.

## Layout

```
src/Aggregator       ASP.NET Core minimal API: webhook, poller, read API, apply rules (SQL in ApplyService)
src/Scenarios        deterministic provider timelines, shared by both mocks and the tests
src/MockProviderA    console app that posts webhook events
src/MockProviderB    web app that serves the polling endpoints
tests/Aggregator.Tests  unit and integration tests (xUnit, WebApplicationFactory, Testcontainers)
```

## Configuration

`src/Aggregator/appsettings.json`:

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStrings:MySql` | local compose database | Where state is stored |
| `ProviderB:BaseUrl` | `http://localhost:5090` | Mock Provider B |
| `ProviderB:Enabled` | `true` | Run the poller |
| `ProviderB:IntervalMs` | `2000` | Poll interval while healthy |
| `ProviderB:MaxBackoffMs` | `15000` | Longest delay while polls fail |
| `ProviderB:TimeoutMs` | `2000` | Per-request timeout |
| `ProviderB:SkipUnchangedBodies` | `true` | Skip parsing and applying a response body that equals the last applied one (poll health is still recorded) |
| `Matches` | `m-1001` | Seeded matches, provider id mapping and primary provider |

Any key can be overridden on the command line, e.g. `./dev.sh aggregator --ProviderB:IntervalMs=500`.
