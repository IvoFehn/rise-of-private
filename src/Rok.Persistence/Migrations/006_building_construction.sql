-- Existing local world used schema0. Keep old building identity/level intact.
ALTER TABLE buildings ADD COLUMN native_schema bigint NOT NULL DEFAULT 0 CHECK(native_schema>=0);
ALTER TABLE durable_jobs DROP CONSTRAINT durable_jobs_kind_check;
ALTER TABLE durable_jobs ADD CONSTRAINT durable_jobs_kind_check CHECK(kind IN ('march_return','farm_complete','building_upgrade'));
CREATE TABLE building_constructions(
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  character_id bigint NOT NULL,
  building_id text NOT NULL,
  type integer NOT NULL CHECK(type>0),
  schema bigint NOT NULL CHECK(schema>=0),
  from_level integer NOT NULL CHECK(from_level>=1),
  to_level integer NOT NULL CHECK(to_level=from_level+1),
  rule_row_id bigint NOT NULL CHECK(rule_row_id>0),
  started_ms bigint NOT NULL CHECK(started_ms>=0),
  due_ms bigint NOT NULL CHECK(due_ms>=started_ms),
  cost_ms bigint NOT NULL CHECK(cost_ms=due_ms-started_ms),
  rule_revision text NOT NULL REFERENCES game_rule_snapshots(revision),
  completed_ms bigint CHECK(completed_ms>=due_ms),
  FOREIGN KEY(character_id,building_id) REFERENCES buildings(character_id,id)
);
CREATE UNIQUE INDEX building_constructions_active ON building_constructions(character_id,building_id) WHERE completed_ms IS NULL;
CREATE INDEX building_constructions_character ON building_constructions(character_id,id);
