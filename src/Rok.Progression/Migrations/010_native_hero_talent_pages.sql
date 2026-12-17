-- Existing revisions and every historical hero operation stay unchanged.
-- This repair adds missing empty original pages, never talents or rewards.
ALTER TABLE native_hero_state DROP CONSTRAINT native_hero_state_source_check;
ALTER TABLE native_hero_state ADD CONSTRAINT native_hero_state_source_check
 CHECK(source IN ('legacy-native-fixture-import','fixture-only','native-xp-consumption','native-talent-page-completion-v1'));
