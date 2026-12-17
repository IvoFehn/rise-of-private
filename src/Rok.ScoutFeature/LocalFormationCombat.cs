using System.Text.Json.Nodes;
using Npgsql;

// Own rule local-formation-combat-v1 (formation.combatBonus, docs/local-rules/formation.md "Boni im Kampf"):
// the active formation (formation_formation BuffType1..4/BuffValue1..4) and the worn war books
// (SingleWarBook.Buffs {Type, Val}) of the leading commander act on its troops in barbarian and PvP battles.
// The local battle formula (local-combat-v1) has no skills, no healing and no marching speed inside a battle,
// so only these buff types act (buffcount_BuffCount BuffType 2, values are fractions):
//  - 3000..3004 / 4000..4004 / 5000..5004 attack / defence / health of all units or of infantry, cavalry, archers,
//    siege (same aggregation as the city buffs, LocalCombatRules.PlayerStats);
//  - 10006 "normaler Schaden" (Bogenformation +5 %): outgoing damage x (1 + value) (every local hit is a normal attack);
//  - 10103 damage taken (Karree-Formation -2 %): incoming damage x (1 - value).
// Every other type (skill/area/combo/smash damage, healing, gathering, march speed, special modes of formations
// 3/4/8/14/16) has no counterpart in the local battle and stays without effect; the commander documents are read
// once per battle tick batch (worn books cannot change while the commander is away: equipping needs State home).
public sealed record LocalFormationBonus(IReadOnlyDictionary<int,double> Attributes,double DamageDealt,double DamageTaken,int Formation,int WarBooks)
{
    public static readonly LocalFormationBonus None=new(new Dictionary<int,double>(),0,0,0,0);
    public bool IsEmpty=>Attributes.Count==0 && DamageDealt==0 && DamageTaken==0;
}

//
// Own rule local-equipment-combat-v1 (equipment.combatBonus, docs/local-rules/equipment.md "Kampfwirkung"): the bonuses of the
// equipment the leading commander wears (LocalBuffs.GetHeroBuffs = local-equipment-v1 base/talent/awakening/set bonuses, the
// same aggregation the client shows on the commander page) join the formation bonus of that commander. Only the attribute
// types 3000..5004 and 10006/10103 act in the local battle; the secondary commander's equipment does not count (own rule).
// formation == null: the formation part is off (formation.combatBonus false or no formation section), only equipment acts.
public sealed class LocalFormationCombat(LocalFormationRules? rules,bool formationBonus=true,bool equipmentBonus=false)
{
    public const string Revision="local-formation-combat-v1",EquipmentRevision="local-equipment-combat-v1";
    public const int NormalDamage=10006,DamageTakenReduction=10103;
    public static LocalFormationCombat? Current {get;set;}
    public bool FormationBonus=>formationBonus && rules is not null;
    public bool EquipmentBonus=>equipmentBonus;
    public static bool IsAttribute(int type)=>type is >=3000 and <=3004 or >=4000 and <=4004 or >=5000 and <=5004;

    // Equipment bonuses of a commander merged into its formation bonus (attributes, normal damage, damage taken).
    public static LocalFormationBonus WithEquipment(LocalFormationBonus formation,IReadOnlyDictionary<int,double> equipment)
    {
        if(equipment.Count==0)return formation;
        var attributes=new Dictionary<int,double>(formation.Attributes);double dealt=formation.DamageDealt,taken=formation.DamageTaken;var used=false;
        foreach(var (type,value) in equipment.OrderBy(p=>p.Key))
        {
            if(IsAttribute(type)){attributes[type]=attributes.GetValueOrDefault(type)+value;used=true;}
            else if(type==NormalDamage){dealt+=value;used=true;}
            else if(type==DamageTakenReduction){taken+=value;used=true;}
        }
        return used?formation with{Attributes=attributes,DamageDealt=dealt,DamageTaken=Math.Clamp(taken,0,0.9)}:formation;
    }

    public LocalFormationBonus For(JsonObject? hero)
    {
        if(rules is null || hero?["Formation"] is not JsonObject f)return LocalFormationBonus.None;
        var attributes=new Dictionary<int,double>();double dealt=0,taken=0;var count=0;
        void Add(int type,double value)
        {
            if(IsAttribute(type))attributes[type]=attributes.GetValueOrDefault(type)+value;
            else if(type==NormalDamage)dealt+=value;
            else if(type==DamageTakenReduction)taken+=value;
        }
        var formation=f["Formation"]?.GetValue<int>()??0;
        if(formation>0 && rules!.Rows.TryGetValue(formation,out var row))foreach(var (type,value) in row.Buffs)Add(type,value);
        if(f["WarBooks"] is JsonArray worn)
            foreach(var w in worn)
            {
                count++;
                if(w?["WarBook"]?["Buffs"] is JsonArray buffs)
                    foreach(var b in buffs)Add(b!["Type"]!.GetValue<int>(),Convert.ToDouble(LocalWarBookWire.Value(b["Val"]),System.Globalization.CultureInfo.InvariantCulture));
            }
        return new(attributes,dealt,Math.Clamp(taken,0,0.9),formation,count);
    }
    // Commander document of a character: overlay (local_commander_heroes) before the retained native_hero_state row.
    public LocalFormationBonus Read(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int heroId)
    {
        if(character<=0 || heroId<=0)return LocalFormationBonus.None;
        var bonus=LocalFormationBonus.None;
        if(FormationBonus)
        {
            using var c=new NpgsqlCommand("""
                SELECT coalesce((SELECT message::text FROM local_commander_heroes WHERE character_id=$1 AND hero_id=$2),
                                (SELECT message::text FROM native_hero_state WHERE character_id=$1 AND hero_id=$2))
                """,db,tx);
            c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(heroId);
            if(c.ExecuteScalar() is string json)bonus=For(JsonNode.Parse(json)!.AsObject());
        }
        return equipmentBonus?WithEquipment(bonus,Rok.Persistence.LocalBuffs.GetHeroBuffs(db,tx,character,heroId)):bonus;
    }
}
