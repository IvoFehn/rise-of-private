using System.Globalization;
using Npgsql;
using Rok.Persistence;

// Own rule local-scout-target-v1 (docs/local-rules/scouts.md): the target side of scouting foreign cities on
// top of local-pvp-v1 (shield, alliance, wall, home troops, garrison, plunder protection). Read-only except the
// scouting player's own shield, which breaks at dispatch (BreakShield, pvp.attack.breakOwnShield).
// Client contracts (1.1.12.20 bytecode, read only):
// - MailData.Type: Scout "ScoutReport", ScoutFail "ScoutFailReport", ScoutAlertReport "ScoutAlertReport";
//   MailHandler protos 110/112/66 parse the bodies as ApiMailScoutReportInfo / ApiMailScoutFailReportInfo /
//   ApiScoutAlertInfo (= ScoutReportInfo / ScoutFailReportInfo / ScoutAlertInfo).
// - MailHelper.GetScoutFailText: 216 castle -> LC_SCOUT_FAIL_MAIL_TELEPORT, 217 -> LC_SCOUT_FAIL_PROTECTED,
//   218 ScoutFailAntiScout -> LC_SCOUT_FAIL_ANTI ("... Aufklaerungsabwehr-Fernglases ... nicht ausspaehen").
// - MailHandler proto 66: Reason BeScoutSuccess 1 -> LC_SCOUT_SCOUTED_*, BeScoutShield 2 / BeScoutAnti 3 ->
//   LC_SCOUT_SCOUTED_FAILED_TITLE; ScoutPlayerLevel - PlayerLevel selects the danger text.
// - ScoutReport proto 26 (Castle): plunderable Ress, troop + heroes, reinforcements, rally, reserve, from
//   TechLevel 4 the watchtower; proto 28: Random = 1 + (P - 0.5) / 2 (MailHandler proto 110).
// - UIObjectMapCastlePopUp proto 15 (TestShieldOn): the client itself refuses to scout a shielded castle.
public sealed partial class LocalMarchService:ILocalScoutTargets
{
    public const int ScoutWatchtowerType=8;
    // guardtower_Arrow Level -> Num (client WorldMapHandler.GetGuardTowerMaxHp); own rule: the tower is reported intact.
    public IReadOnlyDictionary<int,int> ScoutTowerHp {get;set;}=new Dictionary<int,int>();
    public static Dictionary<int,int> ReadTowerHp(Func<string,Dictionary<string,System.Text.Json.JsonElement>[]> table)
        =>table("guardtower_Arrow").ToDictionary(r=>r["Level"].GetInt32(),r=>r["Num"].GetInt32());

    public LocalScoutTargetInfo Check(NpgsqlConnection db,NpgsqlTransaction tx,long scout,long targetId,long now)
    {
        if(Pvp is null)return new(Forbidden,0,"",0,0,0);
        var castle=WorldObjectRegistry.Get(db,tx,targetId);
        if(castle is null || castle.Kind!=WorldObjectKind.Castle)return new(LocalScoutService.ScoutTargetInvalid,0,"",0,0,0);
        var owner=WorldCharIds.CharacterOfCastle(targetId);
        var name=Scalar(db,tx,"SELECT name FROM characters WHERE id=$1",owner) as string ?? "";
        var hall=HallLevel(db,tx,owner);
        if(owner==scout || SameAlliance(db,tx,scout,owner))return new(LocalScoutService.ScoutTargetInvalid,owner,name,castle.X,castle.Y,hall);
        if(ShieldEnd(db,tx,owner)>now)return new(LocalScoutService.ScoutFailShield,owner,name,castle.X,castle.Y,hall);
        return new(Ok,owner,name,castle.X,castle.Y,hall);
    }

    public void Dispatched(NpgsqlConnection db,NpgsqlTransaction tx,long scout,long now)
    {
        if(Pvp is null)return;
        PvpGate(db,tx);
        BreakShield(db,tx,scout,now);
    }

    public LocalScoutTargetReport Report(NpgsqlConnection db,NpgsqlTransaction tx,long scout,long targetId,double dispatchX,double dispatchY,
        LocalScoutTargetSettings settings,double random,long at)
    {
        var owner=WorldCharIds.KindOf(targetId)==WorldObjectKind.Castle?WorldCharIds.CharacterOfCastle(targetId):0;
        var castle=WorldObjectRegistry.Get(db,tx,targetId);
        var target=owner>0?Player(db,tx,owner):(Name:"",Avatar:LocalAvatar.ForCivilization(1),Hall:1,Power:0L);
        var self=Player(db,tx,scout);
        var alliance=owner>0?AllianceIdOf(db,tx,owner):0;
        var x=castle?.X??dispatchX;var y=castle?.Y??dispatchY;
        var ch=new Dictionary<string,object?>{["Id"]=targetId,["Type"]=3,["Pos"]=Pos(x,y),["Radius"]=castle?.Radius??1f,["Dir"]=Pos(0,1),["AllianceId"]=alliance};
        if(owner>0 && AllianceInfo(db,tx,alliance) is { } a)
            ch["Alliance"]=new Dictionary<string,object?>{["Id"]=a.Id,["Name"]=a.Name,["Abbr"]=a.Abbr,["Logo"]=a.Logo};
        var targetPlayer=owner>0?WorldCharIds.Castle(owner):0L;
        // Order of the failure checks: target gone or teleported (216), peace shield (217), anti-scout buff (218).
        var moved=castle is null || Math.Abs(castle.X-dispatchX)>0.5 || Math.Abs(castle.Y-dispatchY)>0.5;
        var code=moved?LocalScoutService.ScoutFailTargetNil:Pvp is not null && ShieldEnd(db,tx,owner)>at?LocalScoutService.ScoutFailShield:
            AntiScoutActive(db,tx,owner,settings.AntiScoutBuffId,at)?LocalScoutService.ScoutFailAntiScout:Ok;
        byte[]? alert=null;
        if(owner>0 && !moved && settings.AlertTarget)
            alert=_protocol.Encode("ScoutAlertInfo",new Dictionary<string,object?>
            {
                ["ScoutPlayer"]=new Dictionary<string,object?>{["PlayerId"]=WorldCharIds.Castle(scout),["Name"]=self.Name,["Avatar"]=self.Avatar,["ServerId"]=1,["Power"]=self.Power,
                    ["TownCenterLevel"]=self.Hall},
                ["Pos"]=Pos(x,y),["Char"]=ch,
                ["Reason"]=code==Ok?1:code==LocalScoutService.ScoutFailShield?2:3, // ScoutAlertInfo.BeScoutType Success/Shield/Anti
                ["ScoutPlayerLevel"]=self.Hall,["PlayerLevel"]=target.Hall
            });
        if(code!=Ok)
        {
            var fail=_protocol.Encode("ScoutFailReportInfo",new Dictionary<string,object?>
                {["ScoutPlayerId"]=targetPlayer,["Name"]=target.Name,["Char"]=ch,["PlayerId"]=targetPlayer,["Code"]=code,["Avatar"]=target.Avatar});
            return new(code,owner,"ScoutFailReport",fail,alert is null?null:"ScoutAlertReport",alert,$"fail:{code}");
        }
        // Success: the state of the target at arrival.
        var stock=Stock(db,tx,owner);
        var units=stock.Where(p=>p.Value>0).OrderBy(p=>p.Key).Select(p=>(object)new Dictionary<string,object?>{["UnitId"]=p.Key,["Count"]=p.Value}).ToArray();
        var (heroId,heroLevel)=Pvp is null?(0,0):CityCommander(db,tx,owner);
        var heroes=heroId>0?new object[]{new Dictionary<string,object?>{["HeroId"]=heroId,["Level"]=heroLevel,["Star"]=1,["Label"]=1,["Awaked"]=false}}:[];
        var troop=Troop(targetId,targetPlayer,target.Name,units,heroId>0?new object[]{new Dictionary<string,object?>{["HeroId"]=heroId,["Label"]=1,["Level"]=heroLevel}}:[],heroLevel,target.Hall);
        var garrison=Marches(db,tx,"m.target_id=$1 AND m.state='reinforcing' ORDER BY m.id",targetId).Select(g=>(object)Troop(g.Id,WorldCharIds.Castle(g.Character),g.PlayerName,
            g.Units.Where(u=>u.Count>0).Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=u.Count}).ToArray(),
            g.Heroes.Select(h=>(object)new Dictionary<string,object?>{["HeroId"]=h.HeroId,["Label"]=h.Label,["Level"]=h.Level}).ToArray(),
            g.Heroes.Where(h=>h.Label==1).Select(h=>h.Level).FirstOrDefault(),g.HallLevel)).ToArray();
        var ress=Plunderable(db,tx,owner);
        var report=new Dictionary<string,object?>
        {
            ["ScoutPlayerId"]=targetPlayer,["Name"]=target.Name,["Char"]=ch,["PlayerId"]=targetPlayer,["Troop"]=troop,["Heros"]=heroes,
            ["Reinforces"]=garrison,
            ["Ress"]=ress.Select(r=>(object)new Dictionary<string,object?>{["Type"]=r.Type,["Value"]=r.Value}).ToArray(),
            ["TechLevel"]=settings.TechLevel,["Tech2Level"]=settings.TechLevel,["P"]=(float)Math.Clamp(random,0,1),["Avatar"]=target.Avatar
        };
        if(Pvp is not null)
        {
            var city=City(db,tx,owner,at);
            report["Durability"]=new Dictionary<string,object?>{["State"]=city.Burning?2:1,["Max"]=city.DurabilityMax,["Num"]=CurrentDurability(db,tx,owner,at),
                ["Speed"]=city.Speed,["NextUpdateTime"]=city.NextUpdateMs,["Interval"]=city.IntervalMs,["RepairCDEndTime"]=city.RepairCdMs,["StateEndTime"]=city.BurnUntilMs};
        }
        var towerLevel=BuildingLevel(db,tx,owner,ScoutWatchtowerType);
        if(towerLevel>0)
            report["Tower"]=new Dictionary<string,object?>{["HP"]=ScoutTowerHp.GetValueOrDefault(towerLevel),["HPSpeed"]=0,["Interval"]=1000L,["NextUpdateTime"]=at,["Level"]=towerLevel,["TickHP"]=0};
        var body=_protocol.Encode("ScoutReportInfo",report);
        var summary=string.Create(CultureInfo.InvariantCulture,$"ok:units={stock.Values.Sum()},garrison={garrison.Length},ress={string.Join('/',ress.Select(r=>r.Value))},tower={towerLevel}");
        return new(Ok,owner,"ScoutReport",body,alert is null?null:"ScoutAlertReport",alert,summary);
    }

    private static Dictionary<string,object?> Troop(long troopId,long playerId,string name,object[] units,object[] heroes,int heroLevel,int hall)=>new()
    {
        ["TroopId"]=troopId,["PlayerId"]=playerId,["PlayerName"]=name,["Heros"]=heroes,["Units"]=units,["HeroLevel"]=heroLevel,
        ["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L,["TownCenterLevel"]=hall
    };

    // Same quantity a won attack can take (local-pvp-v1 Plunder): floor(max(0, stock - storehouse protection) x plunderShare).
    public (int Type,long Value)[] Plunderable(NpgsqlConnection db,NpgsqlTransaction tx,long owner)
    {
        var protect=Pvp is {Settings.StorageProtection:true}?P.Protected(BuildingLevel(db,tx,owner,LocalPvpRules.BuildingStorage)):[0,0,0,0];
        var share=Pvp?.Settings.PlunderShare??1.0;
        var result=new (int,long)[4];
        for(var r=0;r<4;r++)
        {
            var amount=Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",owner,LocalMarchRules.ResourceKind(r+1)) as long? ?? 0;
            result[r]=(r+1,(long)Math.Floor(Math.Max(0,amount-protect[r])*share));
        }
        return result;
    }
    private static bool AntiScoutActive(NpgsqlConnection db,NpgsqlTransaction tx,long owner,int buffId,long at)
        =>owner>0 && Scalar(db,tx,"SELECT to_regclass('local_item_buffs') IS NOT NULL") is true &&
          Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_item_buffs WHERE character_id=$1 AND buff_type=$2 AND start_ms<=$3 AND end_ms>$3)",owner,buffId,at) is true;
    private static (string Name,string Avatar,int Hall,long Power) Player(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var name=Scalar(db,tx,"SELECT name FROM characters WHERE id=$1",character) as string ?? "";
        var civ=Scalar(db,tx,"SELECT civilization FROM characters WHERE id=$1",character) is int c?c:1;
        var power=Scalar(db,tx,"SELECT to_regclass('native_power_v105_state') IS NOT NULL") is true
            ?Scalar(db,tx,"SELECT peak FROM native_power_v105_state WHERE character_id=$1",character) as long? ?? 0:0;
        return(name,LocalAvatar.Of(character,LocalAvatar.ForCivilization(civ)),HallLevel(db,tx,character),power); // local-avatars-v1
    }
}
