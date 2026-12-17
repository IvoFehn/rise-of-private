-- New item transactions extend the restored ledger; no historical row is rewritten.
ALTER TABLE native_item_state DROP CONSTRAINT native_item_state_source_check;
ALTER TABLE native_item_state ADD CONSTRAINT native_item_state_source_check CHECK(source IN
 ('fixture-only','native-xp-consumption','native-talent-page-action-v1','native-skill-single-candidate-v1','native-normal-quest-items-v393','native-item-continuation-v1'));
ALTER TABLE native_item_operations DROP CONSTRAINT native_item_operations_source_check;
ALTER TABLE native_item_operations ADD CONSTRAINT native_item_operations_source_check CHECK(source IN
 ('fixture-only','native-xp-consumption','native-talent-page-action-v1','native-skill-single-candidate-v1','native-normal-quest-items-v393','native-item-continuation-v1'));
CREATE TABLE native_item_continuations(
 character_id bigint NOT NULL,
 operation_key text NOT NULL,
 revision bigint NOT NULL CHECK(revision>0),
 command jsonb NOT NULL CHECK(jsonb_typeof(command)='object'),
 command_sha256 text NOT NULL CHECK(command_sha256 ~ '^[a-f0-9]{64}$'),
 item_event_id bigint NOT NULL UNIQUE REFERENCES native_item_outbox(id),
 PRIMARY KEY(character_id,operation_key),
 UNIQUE(character_id,revision),
 FOREIGN KEY(character_id,operation_key) REFERENCES native_item_operations(character_id,operation_key)
);
