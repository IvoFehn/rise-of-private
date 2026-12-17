using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// Own rule local-wall-commander-v1 (docs/local-rules/garrison.md, "Mauerkommandant"). Section "wallCommander" of
// ROK_LOCAL_GAME_RULES (needs pvp, the city wall model of local-pvp-v1). Without it the four requests stay with the idle
// net and CityWallNtf keeps all commander fields 0 (city defence: highest-level free commander, local-pvp-v1).
// Original client 1.1.12.20 (static Lua, UIObjectCityUICityWall):
//  - 374 AssignHeroReq{Id,Label 1 main/2 assistant} (proto 8) while no saved lineup is in use; 385 GarrisonHeroSaveReq
//    {Index,MainHero,AssitHero} (proto 9, only the chosen label non-zero); 386 GarrisonHeroSaveTopReq{Index} (proto 10,
//    "move to top"); 9933 AssignStripSkillReq (KvK strip skills, proto 16). Every callback only compares CommAck.Code.
//  - The window shows only ApiCityWallNtf 1035 (WorldMapHandler 194/195): CurMainHero/CurAssitHero = commanders that
//    defend now (window, hero picker, wall hero list), MainHero/AssitHero (troop overview), HeroSave[{Index,MainHero,
//    AssitHero}] sorted by Index; row N is the entry with Index N, the "in use" row the entry matching Cur*. 5 rows,
//    unlocked at wall level 1/10/15/20/25 (GetCityWallUnlockSlotNum).
// Own rules: the defenders are the first lineup (by Index, unlocked rows) whose main commander is free (not on a march or
// in a garrison); a busy assistant is dropped. Without a usable lineup the direct assignment (374) if its main commander
// is free, otherwise none of the wall -> local-pvp-v1 fallback (highest-level free commander). The pair defends the city
// (CIdt.HId/HId2 in the report, local-combat-skills-v1 skills/talents through the usual loadout of HeroId/HeroId2).
public sealed record LocalWallCommanderSettings(string Revision,int[] SlotUnlockLevels)
{
    public const string RevisionPrefix="local-wall-commander-";
    public static LocalWallCommanderSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalWallCommanderSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        if(!doc.RootElement.TryGetProperty("wallCommander",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(RevisionPrefix,StringComparison.Ordinal))throw new InvalidDataException("Wall commander revision must start with "+RevisionPrefix);
        var levels=s.TryGetProperty("slotUnlockLevels",out var l)?l.EnumerateArray().Select(x=>x.GetInt32()).ToArray():[1,10,15,20,25];
        if(levels.Length is <1 or >5 || levels.Zip(levels.Skip(1)).Any(p=>p.First>p.Second))throw new InvalidDataException("1..5 ascending wall slot unlock levels required");
        return new(revision,levels);
    }
}
public sealed record LocalWallLineup(int Index,int Main,int Assist);
public sealed record LocalWallState(int Main,int Assist,LocalWallLineup[] Lineups,int CurMain,int CurAssist,int Slots);

public sealed partial class LocalMarchService
{
    public const int WallBuildingType=6;
    public static LocalWallCommanderSettings? WallCommanders {get;set;}=LocalWallCommanderSettings.Current;
    private static void EnsureWallTable(NpgsqlConnection db,NpgsqlTransaction? tx)=>Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS local_wall_commanders(
          character_id bigint PRIMARY KEY REFERENCES characters(id),main_hero integer NOT NULL DEFAULT 0,assist_hero integer NOT NULL DEFAULT 0,
          lineups jsonb NOT NULL DEFAULT '[]',revision text NOT NULL,updated_ms bigint NOT NULL);
        """);
    private static int WallSlots(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var level=Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind=$2",character,WallBuildingType.ToString(CultureInfo.InvariantCulture)) is int l?l:0;
        return WallCommanders!.SlotUnlockLevels.Count(u=>level>=u);
    }
    private static (int Main,int Assist,List<LocalWallLineup> Lineups) ReadWall(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('local_wall_commanders') IS NOT NULL") is not true)return(0,0,[]);
        using var c=Cmd(db,tx,"SELECT main_hero,assist_hero,lineups::text FROM local_wall_commanders WHERE character_id=$1",character);
        using var r=c.ExecuteReader();
        if(!r.Read())return(0,0,[]);
        var lineups=JsonNode.Parse(r.GetString(2))!.AsArray().Select(n=>new LocalWallLineup(n!["Index"]!.GetValue<int>(),n["Main"]!.GetValue<int>(),n["Assist"]!.GetValue<int>())).ToList();
        return(r.GetInt32(0),r.GetInt32(1),lineups);
    }
    private static void WriteWall(NpgsqlConnection db,NpgsqlTransaction tx,long character,int main,int assist,IEnumerable<LocalWallLineup> lineups,long now)
    {
        var json=new JsonArray(lineups.OrderBy(l=>l.Index).Select(l=>(JsonNode)new JsonObject{["Index"]=l.Index,["Main"]=l.Main,["Assist"]=l.Assist}).ToArray()).ToJsonString();
        Exec(db,tx,"""
            INSERT INTO local_wall_commanders(character_id,main_hero,assist_hero,lineups,revision,updated_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6)
            ON CONFLICT(character_id) DO UPDATE SET main_hero=excluded.main_hero,assist_hero=excluded.assist_hero,lineups=excluded.lineups,
              revision=excluded.revision,updated_ms=excluded.updated_ms
            """,character,main,assist,json,WallCommanders!.Revision,now);
    }
    // Current state with the defending pair (Cur*) chosen by the own rule above.
    private LocalWallState WallState(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var (main,assist,lineups)=ReadWall(db,tx,character);
        var slots=WallSlots(db,tx,character);
        var owned=OwnedHeroes(db,tx,character).Keys.ToHashSet();var busy=BusyHeroes(db,tx,character);
        bool Free(int hero)=>hero>0 && owned.Contains(hero) && !busy.Contains(hero);
        (int,int) Pair(int m,int a)=>(m,Free(a) && a!=m?a:0);
        var cur=(0,0);
        var usable=lineups.Where(l=>l.Index<=slots && Free(l.Main)).OrderBy(l=>l.Index).FirstOrDefault();
        if(usable is not null)cur=Pair(usable.Main,usable.Assist);
        else if(Free(main))cur=Pair(main,assist);
        return new(main,assist,lineups.Where(l=>l.Index<=slots).OrderBy(l=>l.Index).ToArray(),cur.Item1,cur.Item2,slots);
    }
    public LocalWallState? WallCommanderState(long character)=>WallCommanders is null?null:Read(db=>WallState(db,null,character));
    // CityWallNtf fields (MainHero/AssitHero/CurMainHero/CurAssitHero/HeroSave); rows 1..slots always present (Index needed by
    // the client sort, 0 = empty).
    public void PatchCityWall(Dictionary<string,object?> ntf,long character)
    {
        if(WallCommanders is null)return;
        var s=Read(db=>WallState(db,null,character));
        var first=s.Lineups.FirstOrDefault(l=>l.Index==1);
        ntf["MainHero"]=first is {Main:>0}?first.Main:s.Main;ntf["AssitHero"]=first is {Main:>0}?first.Assist:s.Assist;
        ntf["CurMainHero"]=s.CurMain;ntf["CurAssitHero"]=s.CurAssist;
        ntf["HeroSave"]=Enumerable.Range(1,s.Slots).Select(i=>s.Lineups.FirstOrDefault(l=>l.Index==i) is { } l
            ?(object)new Dictionary<string,object?>{["Index"]=i,["MainHero"]=l.Main,["AssitHero"]=l.Assist}
            :new Dictionary<string,object?>{["Index"]=i,["MainHero"]=0,["AssitHero"]=0}).ToArray();
    }
    // Defence: the wall pair replaces local-pvp-v1's highest-level free commander.
    private (int Hero,int Level)? WallMain(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(WallCommanders is null)return null;
        var s=WallState(db,tx,character);
        if(s.CurMain<=0)return null;
        var doc=OwnedHeroes(db,tx,character)[s.CurMain];var h=Hero(doc,1);
        return(h.HeroId,h.Level);
    }
    internal void ApplyWallCommanders(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalPvpSide city)
    {
        if(WallCommanders is null)return;
        var s=WallState(db,tx,character);
        if(s.CurMain<=0)return;
        var owned=OwnedHeroes(db,tx,character);
        var main=Hero(owned[s.CurMain],1);
        city.HeroId=main.HeroId;city.HeroLevel=main.Level;city.HeroStar=main.Star;city.HeroAwaked=main.Awaked;
        if(s.CurAssist>0)
        {
            var assist=Hero(owned[s.CurAssist],2);
            city.HeroId2=assist.HeroId;city.HeroLevel2=assist.Level;city.HeroStar2=assist.Star;city.HeroAwaked2=assist.Awaked;
        }
    }

    // 374 / 385 / 386 / 9933. Codes: OK 1, BadParam 4, ApiForbid 8 (own refusals; the client only compares with OK).
    public int WallCommand(long account,long character,int api,IReadOnlyDictionary<string,object?> f)
    {
        if(WallCommanders is null)return Forbidden;
        static int I(object? v)=>v switch{int i=>i,long l when l is >=int.MinValue and <=int.MaxValue=>(int)l,_=>0};
        if(api==9933)return Ok; // KvK strip skills: accepted, no effect outside the Lost Kingdom (own rule)
        return Run(db=>
        {
            using var tx=db.BeginTransaction();
            if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)
                throw new UnauthorizedAccessException("Foreign wall commander character");
            EnsureWallTable(db,tx);
            var (main,assist,lineups)=ReadWall(db,tx,character);
            var owned=OwnedHeroes(db,tx,character).Keys.ToHashSet();
            var slots=WallSlots(db,tx,character);
            int code;
            switch(api)
            {
                case 374:
                {
                    var hero=I(f.GetValueOrDefault("Id"));var label=I(f.GetValueOrDefault("Label"));
                    if(label is not (1 or 2) || hero<0 || hero>0 && !owned.Contains(hero)){code=BadParam;break;}
                    if(label==1){main=hero;if(assist==hero)assist=0;if(main==0)assist=0;}
                    else if(main<=0 && hero>0){code=Forbidden;break;} // client: LC_COMMON_WALLCMD_ERROR_ORDER
                    else{assist=hero==main?0:hero;}
                    code=Ok;break;
                }
                case 385:
                {
                    var index=I(f.GetValueOrDefault("Index"));var m=I(f.GetValueOrDefault("MainHero"));var a=I(f.GetValueOrDefault("AssitHero"));
                    if(index<1 || index>slots || m<0 || a<0 || m>0 && !owned.Contains(m) || a>0 && !owned.Contains(a)){code=BadParam;break;}
                    var old=lineups.FirstOrDefault(l=>l.Index==index)??new(index,0,0);
                    var next=m==0 && a==0?new(index,0,0):old with{Main=m>0?m:old.Main,Assist=a>0?a:old.Assist};
                    if(next.Main==0 && next.Assist>0){code=Forbidden;break;}
                    if(next.Assist==next.Main)next=next with{Assist=0};
                    lineups.RemoveAll(l=>l.Index==index);
                    if(next.Main>0)lineups.Add(next);
                    code=Ok;break;
                }
                case 386:
                {
                    var index=I(f.GetValueOrDefault("Index"));
                    var row=lineups.FirstOrDefault(l=>l.Index==index);
                    if(row is null || row.Main<=0){code=BadParam;break;}
                    var order=new List<LocalWallLineup>{row};order.AddRange(lineups.Where(l=>l.Index!=index).OrderBy(l=>l.Index));
                    lineups=order.Select((l,i)=>l with{Index=i+1}).ToList();
                    code=Ok;break;
                }
                default:code=Forbidden;break;
            }
            if(code!=Ok){tx.Rollback();return code;}
            WriteWall(db,tx,character,main,assist,lineups,NowMs);
            tx.Commit();return Ok;
        });
    }
}

// Gateway side: CommAck after the new CityWallNtf (the window refreshes on EVENT_CITY_WALLINFO_CHANGED).
public sealed class LocalWallCommanderWire(LocalMarchService service)
{
    public static readonly string[] Requests=["ApiAssignHeroReq","ApiGarrisonHeroSaveReq","ApiGarrisonHeroSaveTopReq","ApiAssignStripSkillReq"];
    public static bool Handles(int api)=>LocalMarchService.WallCommanders is not null && api is 374 or 385 or 386 or 9933;
    public byte[] Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var p=service.Protocol;
        byte[] Ack(int code)=>p.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=code});
        if(!frame.PayloadFullyKnown || frame.PayloadHasDuplicateScalars)return Ack(LocalMarchService.BadParam);
        var code=service.WallCommand(account,character,frame.ApiId,frame.Fields??new Dictionary<string,object?>());
        if(code!=LocalMarchService.Ok || frame.ApiId==9933 || service.Pvp is null)return Ack(code);
        return service.CityWallFrame(service.CityState(character)).Concat(Ack(code)).ToArray();
    }
}
