using System.Text.Json;

// Own rule local-hero-kvk-v1 (docs/local-rules/formation.md, docs/LOCAL_SERVER_RULES.md).
// ApiHeroListAck.KvkState is the client's HeroHandler.HeroKvkState (HeroHandler proto 23
// OnHeroListAck, Lua line 548). The original 1.1.12.20 client unlocks the Formation building and
// the formation/war-book pages only at HeroKvkState >= 2 (HeroFormationHandler proto 78
// IsOnFormationKVKState). Without the "heroKvk" section (or enabled=false) the historical value 0
// stays unchanged. HeroSeason (tavern season) is not touched by this rule.
public sealed record LocalHeroKvkSettings(string Revision,int Season);

public static class LocalHeroKvk
{
    // Highest value with an analysed client effect: 1..3 select KvK-season content
    // (EquipHandler.GetAwakeSeason, talent K1 overrides below 2); 4 = Season of Conquest
    // switches further pages (KingSkill, ResBank, Reputation) that this server does not run.
    public const int MaxSeason=3;
    public static LocalHeroKvkSettings? Settings {get;set;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static int KvkState=>Settings?.Season??0;

    public static LocalHeroKvkSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalHeroKvkSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("heroKvk",out var k) || !k.GetProperty("enabled").GetBoolean())return null;
        var revision=k.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-hero-kvk-",StringComparison.Ordinal))throw new InvalidDataException("heroKvk.revision must start with local-hero-kvk-");
        var season=k.GetProperty("season").GetInt32();
        if(season is <0 or >MaxSeason)throw new InvalidDataException("heroKvk.season must be 0.."+MaxSeason);
        return new(revision,season);
    }
}
