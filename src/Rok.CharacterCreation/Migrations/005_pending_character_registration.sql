CREATE UNIQUE INDEX characters_registration_identity ON characters(account_id,kingdom_id,id);
CREATE TABLE native_character_registrations(
 character_id bigint PRIMARY KEY,
 account_id bigint NOT NULL,
 kingdom_id integer NOT NULL,
 phase text NOT NULL DEFAULT 'awaiting-civilization' CHECK(phase IN ('awaiting-civilization','initialized')),
 rules_revision text NOT NULL CHECK(length(rules_revision) BETWEEN 1 AND 100),
 max_per_kingdom integer NOT NULL CHECK(max_per_kingdom>0),
 created_at timestamptz NOT NULL DEFAULT now(),
 FOREIGN KEY(account_id,kingdom_id,character_id) REFERENCES characters(account_id,kingdom_id,id)
);
CREATE UNIQUE INDEX native_one_pending_registration ON native_character_registrations(account_id,kingdom_id)
 WHERE phase='awaiting-civilization';
