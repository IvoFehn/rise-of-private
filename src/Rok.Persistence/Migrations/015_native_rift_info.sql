-- State foundation only; fixture/import writes do not establish game rules.
CREATE TABLE native_rift_state(
 character_id bigint PRIMARY KEY REFERENCES characters(id),
 revision bigint NOT NULL CHECK(revision>0),
 message jsonb NOT NULL CHECK(jsonb_typeof(message)='object' AND message ? 'Simple'),
 message_sha256 text NOT NULL CHECK(message_sha256 ~ '^[a-f0-9]{64}$'),
 schema_sha256 text NOT NULL CHECK(schema_sha256 ~ '^[a-f0-9]{64}$'),
 codec_witness_sha256 text NOT NULL CHECK(codec_witness_sha256 ~ '^[a-f0-9]{64}$'),
 source text NOT NULL CHECK(source='fixture-only'),
 updated_ms bigint NOT NULL CHECK(updated_ms>=0)
);
CREATE TABLE native_rift_operations(
 character_id bigint NOT NULL REFERENCES characters(id),
 operation_key text NOT NULL,
 fingerprint text NOT NULL CHECK(fingerprint ~ '^[a-f0-9]{64}$'),
 revision bigint NOT NULL CHECK(revision>0),
 result_message jsonb NOT NULL,
 result_sha256 text NOT NULL CHECK(result_sha256 ~ '^[a-f0-9]{64}$'),
 committed_ms bigint NOT NULL CHECK(committed_ms>=0),
 PRIMARY KEY(character_id,operation_key)
);
CREATE TABLE native_rift_outbox(
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 character_id bigint NOT NULL REFERENCES characters(id),
 operation_key text NOT NULL,
 revision bigint NOT NULL CHECK(revision>0),
 message jsonb NOT NULL,
 message_sha256 text NOT NULL CHECK(message_sha256 ~ '^[a-f0-9]{64}$'),
 created_ms bigint NOT NULL CHECK(created_ms>=0),
 UNIQUE(character_id,operation_key),
 FOREIGN KEY(character_id,operation_key) REFERENCES native_rift_operations(character_id,operation_key)
);
