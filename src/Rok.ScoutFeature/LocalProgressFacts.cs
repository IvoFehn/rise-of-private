using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.PowerV131;

// Current account state read for achievements and battle pass (state queries,
// no journal): building levels, troop stock, research, commanders, power.
public sealed record LocalProgressHero(int HeroId,int Level,int Star,IReadOnlyDictionary<int,int> SkillLevels);
public sealed class LocalProgressFacts
{
    public List<(int Type,int Level)> Buildings {get;}=[];
    public long Troops {get;set;}
    public Dictionary<int,int> Techniques {get;}=[];
    public Dictionary<int,LocalProgressHero> Heroes {get;}=[];
    public PowerSnapshot? Power {get;set;}

    public int MaxLevel(long type)=>Buildings.Where(b=>b.Type==type).Select(b=>b.Level).DefaultIfEmpty(0).Max();
    public int Count(long type,long minLevel=0)=>Buildings.Count(b=>b.Type==type && b.Level>=minLevel);
    public int Technique(long type)=>Techniques.GetValueOrDefault((int)type);

    public static LocalProgressFacts Read(NpgsqlConnection db,NpgsqlTransaction tx,long character,PowerSnapshot? power)
    {
        var f=new LocalProgressFacts{Power=power};
        bool Exists(string table){using var c=new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL",db,tx);c.Parameters.AddWithValue("public."+table);return c.ExecuteScalar() is true;}
        IEnumerable<object[]> Rows(string sql)
        {
            using var c=new NpgsqlCommand(sql,db,tx);c.Parameters.AddWithValue(character);
            using var r=c.ExecuteReader();var list=new List<object[]>();
            while(r.Read()){var row=new object[r.FieldCount];r.GetValues(row);list.Add(row);}
            return list;
        }
        foreach(var r in Rows("SELECT kind,level FROM buildings WHERE character_id=$1"))
        {
            var kind=(string)r[0];
            if(kind=="city_hall")f.Buildings.Add((1,(int)r[1]));
            else if(int.TryParse(kind,NumberStyles.None,CultureInfo.InvariantCulture,out var type))f.Buildings.Add((type,(int)r[1]));
        }
        long Sum(string table)=>Exists(table)?Rows($"SELECT coalesce(sum(unit_count),0)::bigint FROM {table} WHERE character_id=$1").Select(r=>(long)r[0]).Single():0;
        f.Troops=checked(Sum("armies")+Sum("native_training_unit_stock")+Sum("local_troop_stock"));
        if(Exists("technique_states"))
            foreach(var r in Rows("SELECT type,level FROM technique_states WHERE character_id=$1"))
                f.Techniques[(int)r[0]]=Math.Max(f.Techniques.GetValueOrDefault((int)r[0]),(int)r[1]);
        // Local commander rows supersede the retained hero state of the same commander.
        foreach(var table in new[]{"native_hero_state","local_commander_heroes"})
            if(Exists(table))
                foreach(var r in Rows($"SELECT message::text FROM {table} WHERE character_id=$1"))
                {
                    using var doc=JsonDocument.Parse((string)r[0]);var m=doc.RootElement;
                    int I(JsonElement e,string k)=>e.TryGetProperty(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetInt32():0;
                    var skills=new Dictionary<int,int>();
                    if(m.TryGetProperty("Skills",out var s) && s.ValueKind==JsonValueKind.Array)
                        foreach(var skill in s.EnumerateArray())skills[I(skill,"SkillId")]=Math.Max(skills.GetValueOrDefault(I(skill,"SkillId")),I(skill,"Level"));
                    var hero=new LocalProgressHero(I(m,"HeroId"),I(m,"Level"),I(m,"Star"),skills);
                    if(hero.HeroId>0)f.Heroes[hero.HeroId]=hero;
                }
        return f;
    }
}
