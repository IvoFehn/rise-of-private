-- Existing march deadlines and legacy rows remain unchanged. New dispatches
-- capture their own wire speeds and the immutable rule revision atomically.
CREATE TABLE march_motion(
 character_id bigint NOT NULL,
 march_id bigint NOT NULL,
 outbound_speed real NOT NULL CHECK(outbound_speed>0 AND outbound_speed<'Infinity'::real),
 return_speed real NOT NULL CHECK(return_speed>0 AND return_speed<'Infinity'::real),
 rule_revision text NOT NULL REFERENCES game_rule_snapshots(revision),
 PRIMARY KEY(character_id,march_id),
 FOREIGN KEY(character_id,march_id) REFERENCES marches(character_id,id)
);
