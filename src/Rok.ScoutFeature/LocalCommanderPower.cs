using System.Text.Json;
using Npgsql;
using Rok.Persistence;

namespace Rok.PowerV131;

// Own rule local-commanders-v1: commander power for every owned hero. Inputs are
// the original rows (hero_Hero star1, hero_HeroExp, skill_Skill/skill_Passive via
// the pinned scalar catalog, talent_node of the active page, hero_Awake.AddPower).
public sealed partial class NativePowerStore
{
    public LocalCommanderRules? Commanders {get;set;}
    // Own rule local-formation-v1: formation_formation.Power of the active formation (client HeroHandler.GetHeroPower
    // proto 244, Lua 5853-5857 formationPower). Null: HeroInfo.Formation counts 0 (rule switched off later).
    public LocalFormationRules? Formation {get;set;}
    private (long Power,int Heroes) ProjectCommanders(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalCommanderRules rules)
    {
        var heroes=new SortedDictionary<int,string>();
        using(var cmd=new NpgsqlCommand("SELECT hero_id,realm_schema,message::text FROM native_hero_state WHERE character_id=$1",db,tx))
        {
            cmd.Parameters.AddWithValue(character);using var reader=cmd.ExecuteReader();
            while(reader.Read())
            {
                if(reader.GetInt64(1)!=0)throw new NotSupportedException("Nonzero hero realm schema has no commander power rule");
                heroes[reader.GetInt32(0)]=reader.GetString(2);
            }
        }
        using(var cmd=new NpgsqlCommand("SELECT hero_id,message::text FROM local_commander_heroes WHERE character_id=$1",db,tx))
        {
            cmd.Parameters.AddWithValue(character);using var reader=cmd.ExecuteReader();
            while(reader.Read())heroes[reader.GetInt32(0)]=reader.GetString(1);
        }
        long total=0;
        foreach(var (id,json) in heroes)
        {
            using var doc=JsonDocument.Parse(json);var h=doc.RootElement;
            if(h.GetProperty("HeroId").GetInt32()!=id)throw new InvalidDataException("Stored commander identity differs");
            // Own rule local-equipment-v1 mirrors worn equipment into Equipments; its power is added below.
            // Own rule local-formation-v1 writes HeroInfo.Formation; its power (formation and worn war books) is added below.
            foreach(var key in new[]{"Equipments","MiniSkillIdx","MiniSkillLv"})
                if(!(key=="Equipments" && Equipment is not null) && h.TryGetProperty(key,out var extra) && !(extra.ValueKind==JsonValueKind.Array && extra.GetArrayLength()==0) && !(extra.ValueKind==JsonValueKind.Number && extra.GetInt32()==0))
                    throw new NotSupportedException("Additional commander power fields are unadmitted");
            var skills=h.TryGetProperty("Skills",out var list)?list.EnumerateArray().Select(s=>new NativeLegacySkillPowerInput(s.GetProperty("Id").GetInt32(),s.GetProperty("SkillId").GetInt64(),s.GetProperty("Level").GetInt64())).ToArray():[];
            // Own rule local-warbooks-v1: worn war books count formation_warbook.Power (LocalFormationRules.Power); without that rule they are unadmitted.
            if(Formation?.WarBookPower is null && h.TryGetProperty("Formation",out var formation) && formation.ValueKind==JsonValueKind.Object &&
               formation.TryGetProperty("WarBooks",out var books) && books.ValueKind==JsonValueKind.Array && books.GetArrayLength()>0)
                throw new NotSupportedException("War books on a commander are unadmitted");
            total=checked(total+_scalars.ProjectPlainLegacyHero(id,h.GetProperty("Level").GetInt64(),skills).BaselinePower+rules.TalentPower(h)+rules.AwakePower(h)+
                (Formation?.Power(h)??0));
        }
        if(Equipment is { } equipment)total=checked(total+ProjectEquipment(db,tx,character,equipment,heroes.Keys));
        return(total,heroes.Count);
    }
    // Called inside the commander transaction after the overlay write.
    public (long Observed,long OldPeak,long Peak) ObserveCommander(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        Own(db,tx,account,character);var current=Project(db,tx,character);var old=GetPeak(db,tx,account,character);var peak=Math.Max(old,current.Total);
        using var update=new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2",db,tx);
        update.Parameters.AddWithValue(character);update.Parameters.AddWithValue(account);update.Parameters.AddWithValue(peak);
        if(update.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned commander peak missing");
        return(current.Total,old,peak);
    }
}
