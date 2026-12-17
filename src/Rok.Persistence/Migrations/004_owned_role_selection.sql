CREATE UNIQUE INDEX characters_owned_identity ON characters(account_id,id);
CREATE TABLE account_role_selections(
 account_id bigint PRIMARY KEY REFERENCES accounts(id),
 character_id bigint NOT NULL,
 revision bigint NOT NULL CHECK(revision>0),
 updated_at timestamptz NOT NULL DEFAULT now(),
 FOREIGN KEY(account_id,character_id) REFERENCES characters(account_id,id)
);
CREATE TABLE account_role_selection_history(
 account_id bigint NOT NULL REFERENCES accounts(id),
 revision bigint NOT NULL CHECK(revision>0),
 character_id bigint NOT NULL,
 previous_character_id bigint,
 created_at timestamptz NOT NULL DEFAULT now(),
 PRIMARY KEY(account_id,revision),
 FOREIGN KEY(account_id,character_id) REFERENCES characters(account_id,id),
 FOREIGN KEY(account_id,previous_character_id) REFERENCES characters(account_id,id)
);
