-- Durable routing/session foundation; no inferred map, combat or reward rules.
CREATE TABLE native_dungeon_sessions(
 session text PRIMARY KEY CHECK(session ~ '^rok-dungeon-[a-f0-9]{32}$'),
 account_id bigint NOT NULL REFERENCES accounts(id),
 character_id bigint NOT NULL REFERENCES characters(id),
 cfg_id integer NOT NULL CHECK(cfg_id>0),
 dungeon_type integer NOT NULL CHECK(dungeon_type>=0),
 rule_sha256 text NOT NULL CHECK(rule_sha256 ~ '^[a-f0-9]{64}$'),
 revision bigint NOT NULL CHECK(revision>0),
 status text NOT NULL CHECK(status IN ('active','closed')),
 created_ms bigint NOT NULL CHECK(created_ms>=0),
 expires_ms bigint NOT NULL CHECK(expires_ms>created_ms),
 source text NOT NULL CHECK(source='fixture-only')
);
CREATE INDEX native_dungeon_owner_idx ON native_dungeon_sessions(character_id,account_id);
CREATE TABLE native_dungeon_operations(
 character_id bigint NOT NULL REFERENCES characters(id),
 operation_key text NOT NULL CHECK(length(operation_key) BETWEEN 1 AND 128),
 fingerprint text NOT NULL CHECK(fingerprint ~ '^[a-f0-9]{64}$'),
 result jsonb NOT NULL CHECK(jsonb_typeof(result)='object'),
 result_sha256 text NOT NULL CHECK(result_sha256 ~ '^[a-f0-9]{64}$'),
 committed_ms bigint NOT NULL CHECK(committed_ms>=0),
 PRIMARY KEY(character_id,operation_key)
);
CREATE TABLE native_dungeon_outbox(
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 character_id bigint NOT NULL REFERENCES characters(id),
 operation_key text NOT NULL,
 session text NOT NULL REFERENCES native_dungeon_sessions(session),
 revision bigint NOT NULL CHECK(revision>0),
 kind text NOT NULL CHECK(kind IN ('created','closed')),
 result jsonb NOT NULL CHECK(jsonb_typeof(result)='object'),
 result_sha256 text NOT NULL CHECK(result_sha256 ~ '^[a-f0-9]{64}$'),
 created_ms bigint NOT NULL CHECK(created_ms>=0),
 UNIQUE(character_id,operation_key),
 FOREIGN KEY(character_id,operation_key) REFERENCES native_dungeon_operations(character_id,operation_key)
);
