CREATE TABLE character_initialization_snapshots(
 revision text NOT NULL CHECK(length(revision) BETWEEN 1 AND 100),
 civilization integer NOT NULL CHECK(civilization BETWEEN 1 AND 15),
 checksum text NOT NULL CHECK(checksum ~ '^[a-f0-9]{64}$'),
 snapshot_json text NOT NULL CHECK(jsonb_typeof(snapshot_json::jsonb)='object'),
 PRIMARY KEY(revision,civilization),
 UNIQUE(revision,civilization,checksum)
);
CREATE TABLE character_initializations(
 character_id bigint PRIMARY KEY REFERENCES native_character_registrations(character_id),
 account_id bigint NOT NULL,
 kingdom_id integer NOT NULL,
 civilization integer NOT NULL,
 rule_revision text NOT NULL,
 snapshot_checksum text NOT NULL,
 selection_revision bigint NOT NULL CHECK(selection_revision>0),
 completed_at timestamptz NOT NULL DEFAULT now(),
 FOREIGN KEY(account_id,kingdom_id,character_id) REFERENCES characters(account_id,kingdom_id,id),
 FOREIGN KEY(rule_revision,civilization,snapshot_checksum) REFERENCES character_initialization_snapshots(revision,civilization,checksum)
);
CREATE TABLE character_initialization_notices(
 character_id bigint PRIMARY KEY REFERENCES character_initializations(character_id),
 payload_json text NOT NULL CHECK(jsonb_typeof(payload_json::jsonb)='object'),
 created_at timestamptz NOT NULL DEFAULT now(),
 acknowledged_at timestamptz
);
ALTER TABLE character_initializations ADD CONSTRAINT initialization_requires_notice
 FOREIGN KEY(character_id) REFERENCES character_initialization_notices(character_id) DEFERRABLE INITIALLY DEFERRED;
