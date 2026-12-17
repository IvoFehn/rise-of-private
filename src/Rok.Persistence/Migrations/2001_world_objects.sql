CREATE TABLE world_registry_revisions(revision integer PRIMARY KEY, checksum text NOT NULL CHECK(length(checksum)=64), installed_ms bigint NOT NULL);
CREATE SEQUENCE world_object_revision_seq START 1;
CREATE SEQUENCE world_object_resource_seq START 1;
CREATE SEQUENCE world_object_npc_seq START 1;
CREATE SEQUENCE world_object_march_seq START 1;
CREATE TABLE world_objects(
 char_id bigint PRIMARY KEY,
 kind text NOT NULL CHECK(kind IN ('castle','march','resource','npc','scout')),
 owner_character_id bigint REFERENCES characters(id),
 x double precision NOT NULL CHECK(x>=0 AND x<7200),
 y double precision NOT NULL CHECK(y>=0 AND y<7200),
 cell_x integer NOT NULL CHECK(cell_x BETWEEN 0 AND 39),
 cell_y integer NOT NULL CHECK(cell_y BETWEEN 0 AND 39),
 radius real NOT NULL CHECK(radius>=0),
 revision bigint NOT NULL CHECK(revision>0),
 payload jsonb NOT NULL,
 created_ms bigint NOT NULL,
 updated_ms bigint NOT NULL,
 CHECK(cell_x=floor(x/180)::integer AND cell_y=floor(y/180)::integer),
 CHECK((kind='castle')=(char_id BETWEEN 1000001 AND 1001000000)),
 CHECK(kind<>'castle' OR owner_character_id=char_id-1000000),
 CHECK((kind='resource')=(char_id BETWEEN 1000000000000 AND 1999999999999)),
 CHECK((kind='npc')=(char_id BETWEEN 2000000000000 AND 2999999999999)),
 CHECK((kind='march')=(char_id BETWEEN 3000000000000 AND 3999999999999)),
 CHECK((kind='scout')=(char_id BETWEEN 8000000000000 AND 8000016000000016)));
CREATE UNIQUE INDEX world_objects_one_castle ON world_objects(owner_character_id) WHERE kind='castle';
CREATE INDEX world_objects_cell ON world_objects(cell_x,cell_y);
CREATE INDEX world_objects_owner ON world_objects(owner_character_id);
CREATE TABLE world_object_events(
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 char_id bigint NOT NULL,
 kind text NOT NULL,
 change text NOT NULL CHECK(change IN ('upsert','remove')),
 revision bigint NOT NULL,
 x double precision NOT NULL,
 y double precision NOT NULL,
 created_ms bigint NOT NULL);
CREATE INDEX world_object_events_char ON world_object_events(char_id,id);
CREATE TABLE world_relocations(
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 account_id bigint NOT NULL REFERENCES accounts(id),
 character_id bigint NOT NULL REFERENCES characters(id),
 operation_key text NOT NULL,
 relocate_type integer NOT NULL CHECK(relocate_type IN (1,2)),
 item_id integer CHECK(item_id>0),
 from_x double precision NOT NULL, from_y double precision NOT NULL,
 to_x double precision NOT NULL, to_y double precision NOT NULL,
 castle_revision bigint NOT NULL,
 rule_revision text NOT NULL,
 created_ms bigint NOT NULL,
 UNIQUE(character_id,operation_key));
