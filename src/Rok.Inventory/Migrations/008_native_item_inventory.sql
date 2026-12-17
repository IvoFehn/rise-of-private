-- Original ItemInfo aggregates. Expire is raw optional int64; no invented clock policy.
-- Fixture writes are explicitly separate from gameplay consumption and rewards.
CREATE TABLE native_item_inventory(
 character_id bigint PRIMARY KEY REFERENCES characters(id),
 revision bigint NOT NULL CHECK(revision>0),
 updated_ms bigint NOT NULL CHECK(updated_ms>=0)
);
CREATE TABLE native_item_state(
 character_id bigint NOT NULL REFERENCES native_item_inventory(character_id),
 item_id integer NOT NULL CHECK(item_id>0),
 revision bigint NOT NULL CHECK(revision>0),
 item_count bigint NOT NULL CHECK(item_count>=0),
 expire_raw bigint CHECK(expire_raw>=0),
 message jsonb NOT NULL CHECK(jsonb_typeof(message)='object'),
 message_sha256 text NOT NULL CHECK(message_sha256 ~ '^[a-f0-9]{64}$'),
 schema_sha256 text NOT NULL CHECK(schema_sha256 ~ '^[a-f0-9]{64}$'),
 catalog_sha256 text NOT NULL CHECK(catalog_sha256 ~ '^[a-f0-9]{64}$'),
 source text NOT NULL CHECK(source='fixture-only'),
 updated_ms bigint NOT NULL CHECK(updated_ms>=0),
 PRIMARY KEY(character_id,item_id),
 CHECK(message ? 'Id' AND (message->>'Id')::integer=item_id),
 CHECK(message ? 'Cnt' AND (message->>'Cnt')::bigint=item_count),
 CHECK((message ? 'Expire' AND expire_raw IS NOT NULL AND (message->>'Expire')::bigint=expire_raw)
    OR (NOT message ? 'Expire' AND expire_raw IS NULL))
);
CREATE TABLE native_item_operations(
 character_id bigint NOT NULL REFERENCES native_item_inventory(character_id),
 operation_key text NOT NULL CHECK(length(operation_key) BETWEEN 1 AND 128),
 fingerprint text NOT NULL CHECK(fingerprint ~ '^[a-f0-9]{64}$'),
 revision bigint NOT NULL CHECK(revision>0),
 result_items jsonb NOT NULL CHECK(jsonb_typeof(result_items)='array'),
 result_sha256 text NOT NULL CHECK(result_sha256 ~ '^[a-f0-9]{64}$'),
 source text NOT NULL CHECK(source='fixture-only'),
 committed_ms bigint NOT NULL CHECK(committed_ms>=0),
 PRIMARY KEY(character_id,operation_key),
 UNIQUE(character_id,revision)
);
CREATE TABLE native_item_outbox(
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 character_id bigint NOT NULL,
 operation_key text NOT NULL,
 revision bigint NOT NULL CHECK(revision>0),
 items jsonb NOT NULL CHECK(jsonb_typeof(items)='array'),
 message_sha256 text NOT NULL CHECK(message_sha256 ~ '^[a-f0-9]{64}$'),
 created_ms bigint NOT NULL CHECK(created_ms>=0),
 UNIQUE(character_id,operation_key),
 FOREIGN KEY(character_id,operation_key) REFERENCES native_item_operations(character_id,operation_key)
);
CREATE INDEX native_item_outbox_actor ON native_item_outbox(character_id,id);
