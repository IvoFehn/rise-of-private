using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// Own rule local-combat-skills-v1 (switch combat.skills, docs/local-rules/combat.md "Fertigkeiten, Wut, Talente"):
// commander skills, rage and talents in the shared local battle engine (barbarians, forts, PvP, rally, garrison).
// Original table values are used where they exist:
//  - rage: gdconst Hero_Skill_Fury_Atk (95, gained per own normal attack tick) and Hero_Skill_Fury_Def (16, gained when
//    attacked); the active skill (skill_Skill Id = HeroInfo.Skills slot 1 SkillId (= Class) x 100 + level) is cast as soon
//    as the rage reaches its rage cost Param1 (1000/1500...); the rage then starts at 0 again;
//  - active skill effects: the parameter roles come from skill_Skill.ShowEffect ("<param>,<format>,LC_HERO_SKILL_VARIABLE_<n>")
//    (VARIABLE_1 "Direct Damage Factor", 18 "Healing Factor", 2 "Attack/Defense Bonus", 15 "Defense Reduction", ...);
//    the buff duration is the first parameter after Param1 that is not listed in ShowEffect and lies in 1..30 (seconds);
//  - passive skills (slots 2..4, skill_Passive Id/Level, Effect1..5/EffectNum1..5) and talents of the active talent page
//    (talent_map Id -> Node, talent_node Node/Lv Buff1..4/Param1..4) as static buffs of the leading commander;
//    passives of the secondary commander count too, its talents and its active skill do not.
// Everything else is an own simplification: one skill damage/heal per cast against the whole opposing side, damage =
// factor / damageFactorUnit x the normal loss rate of this tick, heal = factor / damageFactorUnit x the opposing loss rate
// (wounded of this battle return), buffs/debuffs act from the next tick for the duration. Conditional/triggered passive
// effects (Effect 90000) and every buff type outside SupportedStatic stay without effect.
public sealed record LocalCombatSkillSettings(bool Enabled,string Revision,double RagePerAttack,double RagePerHit,double DamageFactorUnit,
    double DefaultBuffSeconds,bool NpcSkills,bool Passives,bool Talents)
{
    public const string DefaultRevision="local-combat-skills-v1";
    public static LocalCombatSkillSettings? Parse(JsonElement combat)
    {
        if(!combat.TryGetProperty("skills",out var s))return null;
        if(s.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return s.GetBoolean()?new(true,DefaultRevision,0,0,100,3,true,true,true):null;
        if(s.ValueKind!=JsonValueKind.Object || !s.TryGetProperty("enabled",out var e) || !e.GetBoolean())return null;
        T Get<T>(string name,T fallback,Func<JsonElement,T> read)=>s.TryGetProperty(name,out var v)?read(v):fallback;
        var result=new LocalCombatSkillSettings(true,Get("revision",DefaultRevision,v=>v.GetString()??DefaultRevision),
            Get("ragePerAttack",0d,v=>v.GetDouble()),Get("ragePerHit",0d,v=>v.GetDouble()),Get("damageFactorUnit",100d,v=>v.GetDouble()),
            Get("defaultBuffSeconds",3d,v=>v.GetDouble()),Get("npcSkills",true,v=>v.GetBoolean()),Get("passives",true,v=>v.GetBoolean()),
            Get("talents",true,v=>v.GetBoolean()));
        if(!result.Revision.StartsWith("local-combat-skills-",StringComparison.Ordinal) || !double.IsFinite(result.RagePerAttack) || result.RagePerAttack<0 ||
           !double.IsFinite(result.RagePerHit) || result.RagePerHit<0 || !double.IsFinite(result.DamageFactorUnit) || result.DamageFactorUnit<=0 ||
           !double.IsFinite(result.DefaultBuffSeconds) || result.DefaultBuffSeconds is <0 or >600)
            throw new InvalidDataException("Invalid combat.skills rules");
        return result;
    }
}

// Buff kinds of a battle side: atk/def/hp attribute multipliers, dealt (outgoing damage), taken (incoming damage, + = more).
public sealed record LocalSkillEffect(string Kind,double Value,bool OnEnemy);
public sealed record LocalActiveSkill(int Id,int Class,int Level,double Rage,double DamageFactor,double HealFactor,double RageGain,double RageReduce,
    LocalSkillEffect[] Effects,double DurationSeconds);
public sealed record LocalSkillLoadout(int HeroId,LocalActiveSkill? Active,LocalFormationBonus Static,double NpcDamage)
{
    public static readonly LocalSkillLoadout None=new(0,null,LocalFormationBonus.None,0);
}
public sealed class LocalSkillBuff
{
    public string Kind {get;set;}="";
    public double Value {get;set;}
    public int From {get;set;}
    public int Until {get;set;}
    public int Skill {get;set;}
}
// Durable per-side skill state (inside the battle row: local_combat_battles.skill_state, LocalPvpSide.Skill).
public sealed class LocalSkillState
{
    public double Rage {get;set;}
    public double RageMax {get;set;}
    public List<LocalSkillBuff> Buffs {get;set;}=new();
    public int Casts {get;set;}
    public int LastCastTick {get;set;}
    public int LastSkill {get;set;}
    public double SkillDamage {get;set;}
    public long Healed {get;set;}
    public double Sum(string kind,int tick)=>Buffs.Where(b=>b.Kind==kind && b.From<=tick && b.Until>=tick).Sum(b=>b.Value);
    public LocalSkillState Clone()=>JsonSerializer.Deserialize<LocalSkillState>(JsonSerializer.Serialize(this))!;
}
public sealed class LocalSkillPair
{
    public LocalSkillState P {get;set;}=new();
    public LocalSkillState E {get;set;}=new();
    public static LocalSkillPair Parse(string? json)=>string.IsNullOrWhiteSpace(json) || json=="{}"?new():JsonSerializer.Deserialize<LocalSkillPair>(json)??new();
    public string Json()=>JsonSerializer.Serialize(this);
    public LocalSkillPair Clone()=>Parse(Json());
}
// One cast in one tick: the engine turns the multipliers into losses/heals with the current loss rates.
public sealed record LocalSkillCast(LocalActiveSkill Skill,int HeroId,double DamageMultiplier,double HealMultiplier)
{
    public double Damage {get;set;}
    public long Healed {get;set;}
}

public sealed class LocalCombatSkills
{
    public const string Revision=LocalCombatSkillSettings.DefaultRevision;
    public const int Triggered=90000,TotalDamage=10002,NormalDamage=10006,VsBarbarians=10016,DamageTaken=10103;
    public LocalCombatSkillSettings Settings {get;}
    public double RagePerAttack {get;}
    public double RagePerHit {get;}
    private readonly Dictionary<int,LocalActiveSkill> _active=new();
    private readonly Dictionary<(int Id,int Level),(int Type,double Value)[]> _passive=new();
    private readonly Dictionary<int,int> _talentNode=new();
    private readonly Dictionary<(int Node,int Level),(int Type,double Value)[]> _talent=new();
    private readonly Dictionary<(int HeroId,int Star),int> _heroActive=new();

    // ShowEffect variable roles (LC_HERO_SKILL_VARIABLE_<n>, English names in lc_hero.dat; see combat.md).
    private static readonly Dictionary<int,(string Kind,bool OnEnemy)> Buff=new()
    {
        [2]=("atkdef",false),[3]=("dealt",false),[5]=("atk",true),[7]=("dealt-or-taken",false),[10]=("taken-",false),[11]=("dealt",false),
        [12]=("hp",false),[13]=("def",false),[14]=("atk",false),[15]=("def",true),[16]=("atk",true),[17]=("def",false),[19]=("atk",false),
        [22]=("skill",false),[28]=("taken+",true),[41]=("dealt",false),[65]=("all",false),[71]=("all",true),[92]=("taken+",true),[93]=("hp",false),
        [106]=("def",true),[107]=("hp",true),[172]=("hp",false),[10002]=("dealt",false),[10122]=("skill",false),[13008]=("dealt",false)
    };
    // Damage factors (direct, additional, map/garrison, chance, ranged, smite, combo, ...), healing factors.
    private static readonly HashSet<int> Damage=[1,4,80,101,102,130,181,182,202,235,237,331,17301];
    private static readonly HashSet<int> Heals=[18,122,234];
    private const int RageGained=8,RageReduced=9;

    public LocalCombatSkills(Func<string,Dictionary<string,JsonElement>[]> table,LocalCombatSkillSettings settings)
    {
        Settings=settings;
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var consts=table("gdconst_const").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>S(r,"Key")).ToDictionary(g=>g.Key,g=>D(g.First(),"Value"));
        RagePerAttack=settings.RagePerAttack>0?settings.RagePerAttack:consts.GetValueOrDefault("Hero_Skill_Fury_Atk");
        RagePerHit=settings.RagePerHit>0?settings.RagePerHit:consts.GetValueOrDefault("Hero_Skill_Fury_Def");
        if(RagePerAttack<=0)throw new InvalidDataException("Original rage constant Hero_Skill_Fury_Atk missing");
        foreach(var r in table("skill_Skill"))
        {
            var id=I(r,"Id");if(id<=0 || _active.ContainsKey(id))continue;
            var p=Enumerable.Range(0,11).Select(i=>i==0?0:D(r,"Param"+i.ToString(CultureInfo.InvariantCulture))).ToArray();
            var listed=new HashSet<int>();double damage=0,heal=0,gain=0,reduce=0;var effects=new List<LocalSkillEffect>();
            foreach(var part in S(r,"ShowEffect").Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            {
                var f=part.Split(',');
                if(f.Length!=3 || !int.TryParse(f[0],NumberStyles.None,CultureInfo.InvariantCulture,out var param) || param is <1 or >10)continue;
                var name=f[2];const string prefix="LC_HERO_SKILL_VARIABLE_";
                if(!name.StartsWith(prefix,StringComparison.Ordinal) || !int.TryParse(name[prefix.Length..],NumberStyles.None,CultureInfo.InvariantCulture,out var variable))continue;
                listed.Add(param);var value=p[param];
                if(Damage.Contains(variable))damage+=value;
                else if(Heals.Contains(variable))heal+=value;
                else if(variable==RageGained)gain+=value;
                else if(variable==RageReduced)reduce+=value;
                else if(Buff.TryGetValue(variable,out var b))effects.Add(new(b.Kind,value,b.OnEnemy));
            }
            // "Damage Reduction" (VARIABLE_7): a damaging skill weakens the target (Cao Cao/Lohar style: target deals less damage),
            // a non-damaging one protects the own troop (damage taken).
            var resolved=new List<LocalSkillEffect>();
            foreach(var e in effects)
                switch(e.Kind)
                {
                    case "atkdef":resolved.Add(new("atk",e.Value,false));resolved.Add(new("def",e.Value,false));break;
                    case "dealt-or-taken":resolved.Add(damage>0?new("dealt",-e.Value,true):new("taken",-e.Value,false));break;
                    case "taken-":resolved.Add(new("taken",-e.Value,false));break;
                    case "taken+":resolved.Add(new("taken",e.Value,true));break;
                    case "all":foreach(var k in new[]{"atk","def","hp"})resolved.Add(new(k,e.OnEnemy?-e.Value:e.Value,e.OnEnemy));break;
                    default:resolved.Add(e.OnEnemy?e with{Value=-e.Value}:e);break;
                }
            var duration=Enumerable.Range(2,9).Where(i=>!listed.Contains(i)).Select(i=>p[i]).FirstOrDefault(v=>v is >=1 and <=30);
            _active[id]=new(id,I(r,"Class"),I(r,"Level"),p[1],damage,heal,gain,reduce,resolved.ToArray(),duration>0?duration:settings.DefaultBuffSeconds);
        }
        foreach(var r in table("skill_Passive"))
        {
            var effects=Enumerable.Range(1,5).Select(i=>(Type:I(r,"Effect"+i),Value:D(r,"EffectNum"+i))).Where(e=>e.Type>0 && e.Type!=Triggered).ToArray();
            _passive.TryAdd((I(r,"Id"),I(r,"Level")),effects);
        }
        foreach(var r in table("talent_map"))_talentNode.TryAdd(I(r,"ID"),I(r,"Node"));
        foreach(var r in table("talent_node"))
        {
            var effects=Enumerable.Range(1,4).Select(i=>(Type:I(r,"Buff"+i),Value:D(r,"Param"+i))).Where(e=>e.Type>0 && e.Type!=Triggered).ToArray();
            _talent.TryAdd((I(r,"ID"),I(r,"Lv")),effects);
        }
        foreach(var r in table("hero_Hero"))_heroActive.TryAdd((I(r,"HeroID"),Math.Max(1,I(r,"Star"))),I(r,"Skill1"));
        if(_active.Count==0 || _passive.Count==0)throw new InvalidDataException("Original skill tables missing");
    }

    public LocalActiveSkill? Active(int id)=>_active.GetValueOrDefault(id);
    public LocalActiveSkill? Active(int cls,int level)=>cls>0 && level>0?_active.GetValueOrDefault(cls*100+level):null;
    public static bool SupportedStatic(int type)=>LocalFormationCombat.IsAttribute(type) || type is TotalDamage or NormalDamage or VsBarbarians or DamageTaken;

    // Leading commander document (HeroInfo JSON: Skills [{Id slot, SkillId, Level}], Pages/CurrentPage) plus the secondary commander.
    public LocalSkillLoadout For(JsonObject? hero,JsonObject? assist)
    {
        if(hero is null)return LocalSkillLoadout.None;
        var attributes=new Dictionary<int,double>();double dealt=0,taken=0,npc=0;
        void Add(int type,double value)
        {
            if(LocalFormationCombat.IsAttribute(type))attributes[type]=attributes.GetValueOrDefault(type)+value;
            else if(type is TotalDamage or NormalDamage)dealt+=value;
            else if(type==DamageTaken)taken+=value;
            else if(type==VsBarbarians)npc+=value;
        }
        LocalActiveSkill? active=null;
        foreach(var (doc,lead) in new[]{(hero,true),(assist,false)})
        {
            if(doc?["Skills"] is not JsonArray skills)continue;
            foreach(var s in skills.OfType<JsonObject>())
            {
                var slot=s["Id"]?.GetValue<int>()??0;var skill=(int)(s["SkillId"]?.GetValue<long>()??0);var level=(int)(s["Level"]?.GetValue<long>()??0);
                if(slot==1){if(lead)active=Active(skill,level);continue;}
                if(Settings.Passives && _passive.TryGetValue((skill,level),out var effects))foreach(var (t,v) in effects)Add(t,v);
            }
        }
        if(Settings.Talents && hero["Pages"] is JsonArray pages)
        {
            var current=hero["CurrentPage"]?.GetValue<int>()??1;
            foreach(var page in pages.OfType<JsonObject>().Where(p=>(p["PageIdx"]?.GetValue<int>()??0)==current))
                if(page["Talents"] is JsonArray talents)
                    foreach(var t in talents.OfType<JsonObject>())
                        if(_talentNode.TryGetValue(t["Id"]?.GetValue<int>()??0,out var node) && _talent.TryGetValue((node,t["Level"]?.GetValue<int>()??0),out var effects))
                            foreach(var (type,v) in effects)Add(type,v);
        }
        return new(hero["HeroId"]?.GetValue<int>()??0,active,new(attributes,dealt,Math.Clamp(taken,0,0.9),0,0),npc);
    }
    // Commander of an NPC (barbarian / fort leader, hero_Hero HeroID + Star): its star row's active skill at level 1, no passives.
    public LocalSkillLoadout Npc(int heroId,int star)
        =>Settings.NpcSkills && heroId>0 && _heroActive.TryGetValue((heroId,Math.Max(1,star)),out var cls)?new(heroId,Active(cls,1),LocalFormationBonus.None,0):LocalSkillLoadout.None;
    public LocalSkillLoadout Read(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int heroId,int assistId)
    {
        JsonObject? Doc(int id)
        {
            if(character<=0 || id<=0)return null;
            using var c=new NpgsqlCommand("""
                SELECT coalesce((SELECT message::text FROM local_commander_heroes WHERE character_id=$1 AND hero_id=$2),
                                (SELECT message::text FROM native_hero_state WHERE character_id=$1 AND hero_id=$2))
                """,db,tx);
            c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(id);
            return c.ExecuteScalar() is string json?JsonNode.Parse(json)!.AsObject():null;
        }
        return For(Doc(heroId),Doc(assistId));
    }

    // Static passive/talent bonus merged into the formation/war-book bonus (same multipliers, LocalCombatRules.PlayerStats).
    public static LocalFormationBonus? Merge(LocalFormationBonus? formation,LocalSkillLoadout? loadout)
    {
        if(loadout is null || loadout.Static.IsEmpty)return formation;
        if(formation is null || formation.IsEmpty)return loadout.Static;
        var a=formation.Attributes.ToDictionary(p=>p.Key,p=>p.Value);
        foreach(var (k,v) in loadout.Static.Attributes)a[k]=a.GetValueOrDefault(k)+v;
        return new(a,formation.DamageDealt+loadout.Static.DamageDealt,Math.Clamp(formation.DamageTaken+loadout.Static.DamageTaken,0,0.9),formation.Formation,formation.WarBooks);
    }
    // Dynamic skill buffs of a side in tick `tick` (and the vs-barbarian bonus when the enemy is an NPC).
    public static (double Atk,double Def,double Hp) Apply((double Atk,double Def,double Hp) s,LocalSkillState? state,int tick,double npcDamage=0)
    {
        if(state is null && npcDamage==0)return s;
        double Sum(string kind)=>state?.Sum(kind,tick)??0;
        return(s.Atk*Math.Max(0.1,1+Sum("atk"))*Math.Max(0.1,1+Sum("dealt")+npcDamage),s.Def*Math.Max(0.1,1+Sum("def")),
            s.Hp*Math.Max(0.1,1+Sum("hp"))/Math.Max(0.1,1+Sum("taken")));
    }
    // Rage of one side for tick `tick`: +RagePerAttack when it attacks, +RagePerHit when attacked; at the rage cost the
    // active skill is cast (rage back to 0, plus Rage Gained), the enemies lose Rage Reduction, buffs act from the next tick.
    public LocalSkillCast? Rage(LocalSkillState self,LocalSkillLoadout? loadout,IReadOnlyList<LocalSkillState> enemies,int tick,bool attacking,bool attacked,int tickMs)
    {
        self.Buffs.RemoveAll(b=>b.Until<tick);
        if(loadout?.Active is not { } skill || skill.Rage<=0){self.RageMax=0;return null;}
        self.RageMax=skill.Rage;
        if(attacking)self.Rage+=RagePerAttack;
        if(attacked)self.Rage+=RagePerHit;
        if(self.Rage<skill.Rage){return null;}
        self.Rage=Math.Min(skill.Rage,skill.RageGain);
        foreach(var e in enemies)e.Rage=Math.Max(0,e.Rage-skill.RageReduce);
        var ticks=Math.Max(1,(int)Math.Round(skill.DurationSeconds*1000/Math.Max(1,tickMs)));
        foreach(var effect in skill.Effects)
        {
            var buff=new LocalSkillBuff{Kind=effect.Kind,Value=effect.Value,From=tick+1,Until=tick+ticks,Skill=skill.Id};
            if(effect.OnEnemy)foreach(var e in enemies)e.Buffs.Add(new LocalSkillBuff{Kind=buff.Kind,Value=buff.Value,From=buff.From,Until=buff.Until,Skill=buff.Skill});
            else self.Buffs.Add(buff);
        }
        self.Casts++;self.LastCastTick=tick;self.LastSkill=skill.Id;
        return new(skill,loadout.HeroId,skill.DamageFactor/Settings.DamageFactorUnit,skill.HealFactor/Settings.DamageFactorUnit);
    }
}
