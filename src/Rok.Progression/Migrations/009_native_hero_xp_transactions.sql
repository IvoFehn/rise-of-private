-- New standalone module. The old embedded migrations/checksums are unchanged.
ALTER TABLE native_item_state DROP CONSTRAINT native_item_state_source_check;
ALTER TABLE native_item_state ADD CONSTRAINT native_item_state_source_check
 CHECK(source IN ('fixture-only','native-xp-consumption'));
ALTER TABLE native_item_operations DROP CONSTRAINT native_item_operations_source_check;
ALTER TABLE native_item_operations ADD CONSTRAINT native_item_operations_source_check
 CHECK(source IN ('fixture-only','native-xp-consumption'));
ALTER TABLE native_hero_state DROP CONSTRAINT native_hero_state_source_check;
ALTER TABLE native_hero_state ADD CONSTRAINT native_hero_state_source_check
 CHECK(source IN ('legacy-native-fixture-import','fixture-only','native-xp-consumption'));
CREATE TABLE native_hero_xp_rule_snapshots(
 revision text PRIMARY KEY CHECK(length(revision) BETWEEN 1 AND 128),
 snapshot jsonb NOT NULL CHECK(jsonb_typeof(snapshot)='object'),
 checksum text NOT NULL CHECK(checksum ~ '^[a-f0-9]{64}$')
);
CREATE TABLE native_hero_xp_transactions(
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 character_id bigint NOT NULL REFERENCES characters(id),
 operation_key text NOT NULL CHECK(length(operation_key) BETWEEN 1 AND 128),
 fingerprint text NOT NULL CHECK(fingerprint ~ '^[a-f0-9]{64}$'),
 request jsonb NOT NULL CHECK(jsonb_typeof(request)='object'),
 request_sha256 text NOT NULL CHECK(request_sha256 ~ '^[a-f0-9]{64}$'),
 rule_revision text NOT NULL REFERENCES native_hero_xp_rule_snapshots(revision),
 rule_checksum text NOT NULL CHECK(rule_checksum ~ '^[a-f0-9]{64}$'),
 input_hero jsonb NOT NULL CHECK(jsonb_typeof(input_hero)='object'),
 input_hero_sha256 text NOT NULL CHECK(input_hero_sha256 ~ '^[a-f0-9]{64}$'),
 input_items jsonb NOT NULL CHECK(jsonb_typeof(input_items)='array'),
 input_items_sha256 text NOT NULL CHECK(input_items_sha256 ~ '^[a-f0-9]{64}$'),
 expected_hero_revision bigint NOT NULL CHECK(expected_hero_revision>0),
 expected_item_revision bigint NOT NULL CHECK(expected_item_revision>0),
 experience_granted bigint NOT NULL CHECK(experience_granted>0),
 committed_ms bigint NOT NULL CHECK(committed_ms>=0),
 UNIQUE(character_id,operation_key),
 FOREIGN KEY(character_id,operation_key) REFERENCES native_item_operations(character_id,operation_key),
 FOREIGN KEY(character_id,operation_key) REFERENCES native_hero_operations(character_id,operation_key)
);
CREATE INDEX native_hero_xp_actor ON native_hero_xp_transactions(character_id,id);
