-- Complete original HeroInfo aggregates, independent of available army stacks.
-- Fixture/import writes are not native progression or reward operations.
CREATE TABLE native_hero_state(
 character_id bigint NOT NULL REFERENCES characters(id),
 hero_id integer NOT NULL CHECK(hero_id>0),
 revision bigint NOT NULL CHECK(revision>0),
 realm_schema bigint NOT NULL CHECK(realm_schema>=0),
 message jsonb NOT NULL CHECK(jsonb_typeof(message)='object'),
 message_sha256 text NOT NULL CHECK(message_sha256 ~ '^[a-f0-9]{64}$'),
 schema_sha256 text NOT NULL CHECK(schema_sha256 ~ '^[a-f0-9]{64}$'),
 catalog_sha256 text NOT NULL CHECK(catalog_sha256 ~ '^[a-f0-9]{64}$'),
 source text NOT NULL CHECK(source IN ('legacy-native-fixture-import','fixture-only')),
 updated_ms bigint NOT NULL CHECK(updated_ms>=0),
 PRIMARY KEY(character_id,hero_id),
 CHECK(message ? 'HeroId' AND (message->>'HeroId')::integer=hero_id)
);
CREATE TABLE native_hero_operations(
 character_id bigint NOT NULL REFERENCES characters(id),
 operation_key text NOT NULL,
 fingerprint text NOT NULL CHECK(fingerprint ~ '^[a-f0-9]{64}$'),
 hero_id integer NOT NULL,
 revision bigint NOT NULL CHECK(revision>0),
 realm_schema bigint NOT NULL CHECK(realm_schema>=0),
 result_message jsonb NOT NULL CHECK(jsonb_typeof(result_message)='object'),
 result_sha256 text NOT NULL CHECK(result_sha256 ~ '^[a-f0-9]{64}$'),
 source text NOT NULL,
 committed_ms bigint NOT NULL CHECK(committed_ms>=0),
 PRIMARY KEY(character_id,operation_key),
 FOREIGN KEY(character_id,hero_id) REFERENCES native_hero_state(character_id,hero_id)
);
CREATE TABLE native_hero_outbox(
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 character_id bigint NOT NULL,
 operation_key text NOT NULL,
 hero_id integer NOT NULL,
 revision bigint NOT NULL,
 message jsonb NOT NULL CHECK(jsonb_typeof(message)='object'),
 message_sha256 text NOT NULL CHECK(message_sha256 ~ '^[a-f0-9]{64}$'),
 created_ms bigint NOT NULL CHECK(created_ms>=0),
 UNIQUE(character_id,operation_key),
 FOREIGN KEY(character_id,operation_key) REFERENCES native_hero_operations(character_id,operation_key)
);
CREATE INDEX native_hero_outbox_actor ON native_hero_outbox(character_id,id);
