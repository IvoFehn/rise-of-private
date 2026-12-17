CREATE TABLE game_rule_snapshots(revision text PRIMARY KEY, checksum text NOT NULL, rules jsonb NOT NULL CHECK(jsonb_typeof(rules)='object'));
CREATE TABLE durable_jobs(
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  character_id bigint NOT NULL REFERENCES characters(id),
  job_key text NOT NULL,
  kind text NOT NULL CHECK(kind IN ('march_return','farm_complete')),
  due_ms bigint NOT NULL CHECK(due_ms>=0),
  rule_revision text NOT NULL REFERENCES game_rule_snapshots(revision),
  payload jsonb NOT NULL CHECK(jsonb_typeof(payload)='object'),
  completed_ms bigint CHECK(completed_ms>=0),
  UNIQUE(character_id,job_key)
);
CREATE INDEX durable_jobs_due ON durable_jobs(character_id,due_ms,id) WHERE completed_ms IS NULL;
CREATE TABLE native_outbox(
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  character_id bigint NOT NULL REFERENCES characters(id),
  job_id bigint NOT NULL UNIQUE REFERENCES durable_jobs(id),
  kind text NOT NULL,
  payload jsonb NOT NULL CHECK(jsonb_typeof(payload)='object'),
  created_ms bigint NOT NULL CHECK(created_ms>=0)
);
CREATE INDEX native_outbox_character ON native_outbox(character_id,id);
CREATE TABLE native_notification_cursors(character_id bigint PRIMARY KEY REFERENCES characters(id),last_acked_id bigint NOT NULL CHECK(last_acked_id>=0));
