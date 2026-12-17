// Optional persisted roster. Legacy SQLite test fixtures retain their accepted
// emitter until explicitly migrated; enabling this interface never seeds heroes.
public interface INativeHeroRoster
{
    bool PersistedHeroesEnabled {get;}
    Dictionary<string,object?>[] HeroRoster();
}
