-- Add an atomic normal-skill journal; all previous checksums/rows stay intact.
ALTER TABLE native_item_state DROP CONSTRAINT native_item_state_source_check;
ALTER TABLE native_item_state ADD CONSTRAINT native_item_state_source_check
 CHECK(source IN ('fixture-only','native-xp-consumption','native-talent-page-action-v1','native-skill-single-candidate-v1'));
ALTER TABLE native_item_operations DROP CONSTRAINT native_item_operations_source_check;
ALTER TABLE native_item_operations ADD CONSTRAINT native_item_operations_source_check
 CHECK(source IN ('fixture-only','native-xp-consumption','native-talent-page-action-v1','native-skill-single-candidate-v1'));
ALTER TABLE native_hero_state DROP CONSTRAINT native_hero_state_source_check;
ALTER TABLE native_hero_state ADD CONSTRAINT native_hero_state_source_check
 CHECK(source IN ('legacy-native-fixture-import','fixture-only','native-xp-consumption','native-talent-page-completion-v1','native-talent-root-allocation-v1','native-normal-talent-single-v1','native-talent-page-action-v1','native-skill-single-candidate-v1'));
CREATE TABLE native_hero_skill_transactions(
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 character_id bigint NOT NULL REFERENCES characters(id),
 operation_key text NOT NULL CHECK(length(operation_key) BETWEEN 1 AND 128),
 fingerprint text NOT NULL CHECK(fingerprint ~ '^[a-f0-9]{64}$'),
 hero_id integer NOT NULL CHECK(hero_id>0),
 request jsonb NOT NULL CHECK(jsonb_typeof(request)='object'),
 request_sha256 text NOT NULL CHECK(request_sha256 ~ '^[a-f0-9]{64}$'),
 rule_revision text NOT NULL REFERENCES native_hero_xp_rule_snapshots(revision),
 rule_checksum text NOT NULL CHECK(rule_checksum ~ '^[a-f0-9]{64}$'),
 input_hero jsonb NOT NULL CHECK(jsonb_typeof(input_hero)='object'),
 input_hero_sha256 text NOT NULL CHECK(input_hero_sha256 ~ '^[a-f0-9]{64}$'),
 input_item jsonb NOT NULL CHECK(jsonb_typeof(input_item)='object'),
 input_item_sha256 text NOT NULL CHECK(input_item_sha256 ~ '^[a-f0-9]{64}$'),
 expected_hero_revision bigint NOT NULL CHECK(expected_hero_revision>0),
 expected_item_revision bigint NOT NULL CHECK(expected_item_revision>0),
 input_item_revision bigint NOT NULL CHECK(input_item_revision>0 AND input_item_revision<=expected_item_revision),
 input_hero_operation_key text NOT NULL,
 input_item_operation_key text NOT NULL,
 input_inventory_operation_key text NOT NULL,
 sculpture_cost integer NOT NULL CHECK(sculpture_cost>0),
 ack jsonb NOT NULL CHECK(jsonb_typeof(ack)='object'),
 ack_sha256 text NOT NULL CHECK(ack_sha256 ~ '^[a-f0-9]{64}$'),
 committed_ms bigint NOT NULL CHECK(committed_ms>=0),
 UNIQUE(character_id,operation_key),
 UNIQUE(character_id,hero_id,expected_hero_revision),
 FOREIGN KEY(character_id,operation_key) REFERENCES native_hero_operations(character_id,operation_key),
 FOREIGN KEY(character_id,operation_key) REFERENCES native_item_operations(character_id,operation_key),
 FOREIGN KEY(character_id,input_hero_operation_key) REFERENCES native_hero_operations(character_id,operation_key),
 FOREIGN KEY(character_id,input_item_operation_key) REFERENCES native_item_operations(character_id,operation_key),
 FOREIGN KEY(character_id,input_inventory_operation_key) REFERENCES native_item_operations(character_id,operation_key),
 CHECK((request->>'Id')::integer=hero_id AND (input_hero->>'HeroId')::integer=hero_id AND (ack->>'Id')::integer=hero_id),
 CHECK((request->>'PieceId')::integer=(input_item->>'Id')::integer)
);
CREATE INDEX native_hero_skill_actor ON native_hero_skill_transactions(character_id,id);
