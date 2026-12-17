-- Extend original single talent bookings without changing any prior migration.
ALTER TABLE native_hero_state DROP CONSTRAINT native_hero_state_source_check;
ALTER TABLE native_hero_state ADD CONSTRAINT native_hero_state_source_check
 CHECK(source IN ('legacy-native-fixture-import','fixture-only','native-xp-consumption','native-talent-page-completion-v1','native-talent-root-allocation-v1','native-normal-talent-single-v1'));
