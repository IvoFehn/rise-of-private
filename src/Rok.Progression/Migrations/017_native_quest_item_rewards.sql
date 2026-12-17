-- Preserve original1..16 checksums. Add one explicit, atomic normal reward source.
ALTER TABLE native_item_state DROP CONSTRAINT native_item_state_source_check;
ALTER TABLE native_item_state ADD CONSTRAINT native_item_state_source_check
 CHECK(source IN ('fixture-only','native-xp-consumption','native-talent-page-action-v1','native-skill-single-candidate-v1','native-normal-quest-items-v393'));
ALTER TABLE native_item_operations DROP CONSTRAINT native_item_operations_source_check;
ALTER TABLE native_item_operations ADD CONSTRAINT native_item_operations_source_check
 CHECK(source IN ('fixture-only','native-xp-consumption','native-talent-page-action-v1','native-skill-single-candidate-v1','native-normal-quest-items-v393'));
CREATE TABLE native_quest_items_v393_rules(
 revision text PRIMARY KEY,terms jsonb NOT NULL,checksum text NOT NULL CHECK(checksum ~ '^[a-f0-9]{64}$'));
CREATE TABLE native_quest_items_v393_claims(
 character_id bigint NOT NULL REFERENCES characters(id),quest_id integer NOT NULL CHECK(quest_id=6852),
 account_id bigint NOT NULL REFERENCES accounts(id),operation_key text NOT NULL,
 rule_revision text NOT NULL REFERENCES native_quest_items_v393_rules(revision),
 journal jsonb NOT NULL,checksum text NOT NULL CHECK(checksum ~ '^[a-f0-9]{64}$'),committed_ms bigint NOT NULL,
 PRIMARY KEY(character_id,quest_id),UNIQUE(character_id,operation_key),
 FOREIGN KEY(character_id,operation_key) REFERENCES native_item_operations(character_id,operation_key));
CREATE TABLE native_quest_items_v393_outbox(
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL,quest_id integer NOT NULL,
 item_event_id bigint NOT NULL UNIQUE REFERENCES native_item_outbox(id),payload jsonb NOT NULL,
 checksum text NOT NULL CHECK(checksum ~ '^[a-f0-9]{64}$'),created_ms bigint NOT NULL,
 UNIQUE(character_id,quest_id),FOREIGN KEY(character_id,quest_id) REFERENCES native_quest_items_v393_claims(character_id,quest_id));
