-- Normal technique research state. One row per known technique type; the
-- declared type is the wire identity, the level is the last completed level and
-- state distinguishes idle (1) from researching (2).
CREATE TABLE technique_states(
  character_id bigint NOT NULL REFERENCES characters(id),
  technique_id text NOT NULL,
  type integer NOT NULL CHECK(type>0),
  native_schema bigint NOT NULL CHECK(native_schema>=0),
  level integer NOT NULL CHECK(level>=0),
  state integer NOT NULL CHECK(state IN (1,2)),
  updated_ms bigint NOT NULL CHECK(updated_ms>=0),
  PRIMARY KEY(character_id,technique_id)
);
-- One captured research attempt. The declared rule row, deadline and rule
-- revision are frozen here so a later rule edit cannot change a running task.
CREATE TABLE technique_researches(
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  character_id bigint NOT NULL REFERENCES characters(id),
  technique_id text NOT NULL,
  type integer NOT NULL CHECK(type>0),
  native_schema bigint NOT NULL CHECK(native_schema>=0),
  from_level integer NOT NULL CHECK(from_level>=0),
  to_level integer NOT NULL CHECK(to_level=from_level+1),
  rule_row_id bigint NOT NULL CHECK(rule_row_id>0),
  started_ms bigint NOT NULL CHECK(started_ms>=0),
  due_ms bigint NOT NULL CHECK(due_ms>=started_ms),
  cost_ms bigint NOT NULL CHECK(cost_ms=due_ms-started_ms),
  rule_revision text NOT NULL REFERENCES game_rule_snapshots(revision),
  completed_ms bigint CHECK(completed_ms>=due_ms)
);
CREATE UNIQUE INDEX technique_researches_active ON technique_researches(character_id,technique_id) WHERE completed_ms IS NULL;
CREATE INDEX technique_researches_character ON technique_researches(character_id,id);
-- Additive widening of the durable job kinds. Earlier kinds stay accepted.
ALTER TABLE durable_jobs DROP CONSTRAINT durable_jobs_kind_check;
ALTER TABLE durable_jobs ADD CONSTRAINT durable_jobs_kind_check CHECK(kind IN ('march_return','farm_complete','building_upgrade','technique_upgrade'));
