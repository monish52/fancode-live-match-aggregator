-- Applied on every startup. Idempotent: safe to run against an existing database.
-- Ids use utf8mb4_bin so they compare case-sensitively (b1 and B1 are different balls).
-- All DATETIME columns hold UTC.

CREATE TABLE IF NOT EXISTS matches (
  match_id         VARCHAR(64)  NOT NULL,
  title            VARCHAR(200) NOT NULL,
  primary_provider VARCHAR(32)  NOT NULL,
  PRIMARY KEY (match_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

CREATE TABLE IF NOT EXISTS provider_match_map (
  provider          VARCHAR(32)  NOT NULL,
  provider_match_id VARCHAR(128) NOT NULL,
  match_id          VARCHAR(64)  NOT NULL,
  PRIMARY KEY (provider, provider_match_id),
  CONSTRAINT fk_map_match FOREIGN KEY (match_id) REFERENCES matches (match_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- Latest applied snapshot, one row per (match, provider).
-- Sequences from different providers are never compared, so they live in separate rows.
CREATE TABLE IF NOT EXISTS provider_snapshot (
  match_id      VARCHAR(64)  NOT NULL,
  provider      VARCHAR(32)  NOT NULL,
  sequence      BIGINT       NOT NULL,
  revision      INT          NOT NULL,
  status        VARCHAR(32)  NOT NULL,
  innings       INT          NOT NULL,
  runs          INT          NOT NULL,
  wickets       INT          NOT NULL,
  overs         VARCHAR(16)  NOT NULL,   -- opaque provider string, stored unchanged
  provider_time DATETIME(6)  NULL,       -- occurredAt / asOf: display and lag only, never ordering
  applied_at    DATETIME(6)  NOT NULL,
  PRIMARY KEY (match_id, provider),
  CONSTRAINT fk_snapshot_match FOREIGN KEY (match_id) REFERENCES matches (match_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- One row per logical ball per provider. A correction updates the row in place.
CREATE TABLE IF NOT EXISTS commentary (
  match_id      VARCHAR(64)  NOT NULL,
  provider      VARCHAR(32)  NOT NULL,
  ball_id       VARCHAR(128) NOT NULL,
  sequence      BIGINT       NOT NULL,
  revision      INT          NOT NULL,
  innings       INT          NOT NULL,
  over_no       INT          NOT NULL,   -- OVER is a reserved word in MySQL 8
  ball_no       INT          NOT NULL,
  text          TEXT         NOT NULL,
  provider_time DATETIME(6)  NULL,
  updated_at    DATETIME(6)  NOT NULL,
  PRIMARY KEY (match_id, provider, ball_id),
  KEY ix_commentary_order (match_id, provider, sequence),
  CONSTRAINT fk_commentary_match FOREIGN KEY (match_id) REFERENCES matches (match_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- Push idempotency and audit. One row per (provider, deliveryId) ever processed.
CREATE TABLE IF NOT EXISTS inbound_delivery (
  provider       VARCHAR(32)  NOT NULL,
  delivery_id    VARCHAR(128) NOT NULL,
  outcome        VARCHAR(200) NOT NULL,
  received_at    DATETIME(6)  NOT NULL,
  PRIMARY KEY (provider, delivery_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;

-- Poll health per (match, provider). Basis for the stale flags and for failover.
-- Score and commentary are fetched separately, so each has its own consecutive-failure counter.
CREATE TABLE IF NOT EXISTS provider_health (
  match_id             VARCHAR(64) NOT NULL,
  provider             VARCHAR(32) NOT NULL,
  last_success_at      DATETIME(6) NULL,
  last_error_at        DATETIME(6) NULL,
  last_error           TEXT        NULL,
  score_failures       INT         NOT NULL,
  commentary_failures  INT         NOT NULL,
  PRIMARY KEY (match_id, provider),
  CONSTRAINT fk_health_match FOREIGN KEY (match_id) REFERENCES matches (match_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
