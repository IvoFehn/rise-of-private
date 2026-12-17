using Npgsql;
using System.Globalization;
using System.Text.Json;
using Rok.Persistence;
using Rok.Inventory;

// Existing accepted prototype mechanics, ported to normalized PostgreSQL state.
// This is one immutable owned-character view. It never resolves a nickname.
public sealed partial class PostgresNativeGameStore : INativeGameStore, INativeHeroRoster, INativeItemInventory, INativeHeroProgression, INativeHeroSkills, INativeDungeonRouting, IDisposable
{
    private readonly NpgsqlDataSource _data;
    private readonly long _account,_character;
    private readonly TimeProvider _clock;
    private readonly NativeBasisRules _rules;
    private readonly BuildingTaskStore? _buildingTasks;
    private readonly ResearchTaskStore? _researchTasks;
    private readonly NativeBasisRules? _techniqueRules;
    private readonly NativeTechniqueEffectsStore? _techniqueEffects;
    private readonly NativeHeroStateStore? _heroState;
    private readonly NativeRiftStateStore? _riftState;
    private readonly NativeDungeonSessionStore? _dungeonSessions;
    public bool DungeonRoutingEnabled=>_dungeonSessions is not null;
    public NativeDungeonSession? AuthorizeDungeonSession(string session)=>_dungeonSessions?.Authorize(_account,_character,session);
    public bool RiftInfoEnabled=>_riftState is not null;
    public NativeRiftSnapshot? RiftInfo()=>_riftState?.Read(_account,_character);
    private readonly NativeItemInventoryStore? _itemState;
    private readonly Rok.Progression.NativeHeroXpTransactionStore? _progression;
    private readonly Rok.Progression.NativeProgressionRules? _progressionRules;
    private readonly Rok.Progression.NativeTalentRootRules? _talentRootRules;
    private readonly Rok.Progression.NativeNormalTalentRules? _normalTalentRules;
    private readonly Rok.Progression.NativeTalentPageRules? _talentPageRules;
    private readonly Rok.Progression.NativeGemResourceNotification? _gemResource;
    public bool PersistedItemsEnabled=>_itemState is not null;
    public NativeItemInventorySnapshot ItemInventory()=>_itemState?.Read(_account,_character)??throw new InvalidOperationException("Owned native inventory is not enabled");
    public NativeItemOutboxEvent[] ItemEventsAfter(long cursor)=>_itemState?.ReadEventsAfter(_account,_character,cursor)??throw new InvalidOperationException("Owned native inventory is not enabled");
    public Dictionary<string,object?> ItemProtocolList(IEnumerable<NativeItemDocument> items)
    {
        if(_itemState is null)throw new InvalidOperationException("Owned native inventory is not enabled");
        return _itemState.ProtocolList(new(_character,0,Array.AsReadOnly(items.ToArray()),0));
    }
    public bool PersistedHeroesEnabled=>_heroState is not null;
    public Dictionary<string,object?>[] HeroRoster()
    {
        if(_heroState is null)throw new InvalidOperationException("Persisted native heroes are not enabled");
        var roster=_heroState.Read(_account,_character);
        if(roster.Length==0)throw new InvalidOperationException("Playable actor has no migrated persisted hero roster");
        return roster.Select(_heroState.ProtocolFields).ToArray();
    }
    public long PlayerId=>checked(1_000_000+_character);
    public string AppUid=>_account.ToString(CultureInfo.InvariantCulture);
    private string Key=>_character.ToString(CultureInfo.InvariantCulture);
    public NativeCharacterProfile Profile
    {
        get
        {
            using var db=_data.OpenConnection();
            string name;int civilization,kingdom;long created;
            using(var cmd=Cmd(db,null,"SELECT name,civilization,kingdom_id,floor(extract(epoch FROM created_at))::bigint FROM characters WHERE id=$1 AND account_id=$2",_character,_account))
            using(var r=cmd.ExecuteReader())
            {
                if(!r.Read())throw new UnauthorizedAccessException("Owned character no longer exists");
                name=r.GetString(0);civilization=r.GetInt32(1);kingdom=r.GetInt32(2);created=r.GetInt64(3);
            }
            var pending=false;
            if(civilization==0)
            {
                if(Scalar(db,null,"SELECT to_regclass('native_character_registrations') IS NOT NULL") is not true)
                    throw new InvalidOperationException("Unregistered character has no native pending lifecycle");
                pending=Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM native_character_registrations WHERE character_id=$1 AND account_id=$2 AND kingdom_id=$3 AND phase='awaiting-civilization')",_character,_account,kingdom) is true;
                if(!pending)throw new InvalidOperationException("Unregistered character has no native pending lifecycle");
            }
            return new(name,civilization,kingdom,created,pending);
        }
    }
    public PostgresNativeGameStore(string connectionString,long account,long character,TimeProvider? clock=null,NativeBasisRules? rules=null,NativeHeroStateStore? heroState=null,NativeItemInventoryStore? itemState=null,Rok.Progression.NativeHeroXpTransactionStore? progression=null,Rok.Progression.NativeProgressionRules? progressionRules=null,Rok.Progression.NativeTalentRootRules? talentRootRules=null,Rok.Progression.NativeNormalTalentRules? normalTalentRules=null,Rok.Progression.NativeTalentPageRules? talentPageRules=null,Rok.Progression.NativeGemResourceNotification? gemResource=null,Rok.Skills.NativeHeroSkillTransactionStore? skills=null,Rok.Skills.NativeHeroSkillRules? skillRules=null,NativeRiftStateStore? riftState=null,NativeDungeonSessionStore? dungeonSessions=null,NativeBasisRules? techniqueRules=null)
    {
        var config=new NpgsqlConnectionStringBuilder(connectionString);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("PostgreSQL game store must use authenticated loopback");
        if((progression is null)!=(progressionRules is null) || progression is not null && (heroState is null || itemState is null) || (talentRootRules is not null || normalTalentRules is not null) && progression is null || talentRootRules is not null && normalTalentRules is not null)throw new ArgumentException("Progression requires matched rules and both original stores, with one talent profile");
        if(normalTalentRules is not null && normalTalentRules.Sha256!=progressionRules?.GlobalSha256)throw new InvalidDataException("Talent and XP must share one global configuration");
        if((talentPageRules is null)!=(gemResource is null) || talentPageRules is not null && (normalTalentRules is null || talentPageRules.Sha256!=progressionRules?.GlobalSha256))throw new InvalidDataException("Page actions require normal talents, one global configuration and the pinned resource receiver");
        if((skills is null)!=(skillRules is null) || skills is not null && (talentPageRules is null || progression is null || skillRules!.Sha256!=progressionRules?.GlobalSha256 || !((Rok.Progression.INativeSkillProgressionHistory)skills).IsBoundTo(progression)))throw new InvalidDataException("Skills require the complete bound progression and one global configuration");
        _data=NpgsqlDataSource.Create(config.ToString());_account=account;_character=character;_clock=clock??TimeProvider.System;_heroState=heroState;_itemState=itemState;_progression=progression;_progressionRules=progressionRules;_talentRootRules=talentRootRules;_normalTalentRules=normalTalentRules;
        _talentPageRules=talentPageRules;_gemResource=gemResource;
        _skills=skills;_skillRules=skillRules;_riftState=riftState;_dungeonSessions=dungeonSessions;
        using var db=_data.OpenConnection();
        if(Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)",character,account) is not true)
        {_data.Dispose();throw new UnauthorizedAccessException("Character is not owned by this account");}
        try
        {
            _rules=rules??NativeBasisRules.Load(Path.Combine(AppContext.BaseDirectory,"game-rules.json"));
            if(_progressionRules is not null && _rules.Json!=_progressionRules.Basis.Json)throw new InvalidDataException("Actor basis differs from unified global configuration");
            _rules.RequireAcceptedClientDisplay();
            using var tasks=new DurableTaskStore(connectionString);tasks.Initialize(_rules);
            if(_rules.BuildingExecution is not null)_buildingTasks=new BuildingTaskStore(connectionString,_rules,_clock);
            _techniqueRules=techniqueRules??(_rules.Techniques is not null?_rules:null);
            if(_techniqueRules?.Techniques is { } techniques)
            {
                _researchTasks=new ResearchTaskStore(connectionString,_techniqueRules,_clock);
                _techniqueEffects=new NativeTechniqueEffectsStore(connectionString,techniques);
            }
        }
        catch{_data.Dispose();throw;}
    }
    public void Dispose(){_researchTasks?.Dispose();_techniqueEffects?.Dispose();_buildingTasks?.Dispose();_data.Dispose();}
    private void Own(string key){if(key!=Key)throw new UnauthorizedAccessException("Foreign character state requested");}
    public CityState Login(string nickname)=>City(Key)??throw new InvalidOperationException("Missing owned city");
    public CityState LoginNative(string nickname)=>Login(nickname);
    public CityState? City(string cityKey)
    {
        Own(cityKey);using var db=_data.OpenConnection();using var cmd=Cmd(db,null,"""
            SELECT c.name,c.gathered,b.level,
            (SELECT amount FROM resources WHERE character_id=c.id AND kind='food'),
            (SELECT amount FROM resources WHERE character_id=c.id AND kind='stone'),
            (SELECT amount FROM resources WHERE character_id=c.id AND kind='wood')
            FROM characters c JOIN buildings b ON b.character_id=c.id AND b.id='1'
            WHERE c.id=$1 AND c.account_id=$2
            """,_character,_account);
        using var r=cmd.ExecuteReader();return r.Read()?new(Key,r.GetString(0),checked((int)r.GetInt64(3)),checked((int)r.GetInt64(4)),checked((int)r.GetInt64(1)),r.GetInt32(2),checked((int)r.GetInt64(5))):null;
    }
    public NativeArmy Army(string key)
    {
        Own(key);using var db=_data.OpenConnection();using var cmd=Cmd(db,null,"SELECT hero_id,hero_level,skill_id,unit_id,unit_count FROM armies WHERE character_id=$1 ORDER BY id",_character);
        using var r=cmd.ExecuteReader();if(!r.Read())throw new InvalidOperationException("Missing owned army");
        return ResolveStoredHero(new(r.GetInt32(0),r.GetInt32(1),r.GetInt32(2),r.GetInt32(3),r.GetInt64(4)));
    }
    private NativeArmy ResolveStoredHero(NativeArmy army)
    {
        if(_heroState is null)return army;
        var snapshot=_heroState.Read(_account,_character).SingleOrDefault(h=>h.Document.HeroId==army.HeroId)
            ??throw new InvalidDataException("Army references an absent owned persisted hero");
        var fields=_heroState.ProtocolFields(snapshot);
        var skills=(object?[])fields.GetValueOrDefault("Skills",Array.Empty<object?>())!;
        var primary=skills.OfType<Dictionary<string,object?>>().SingleOrDefault(s=>s.GetValueOrDefault("Id") is int slot && slot==1)
            ??throw new InvalidDataException("Army references a hero without explicit primary skill slot");
        return army with{HeroLevel=snapshot.Document.Level,SkillId=(int)primary["SkillId"]!};
    }
    public object[] StarterBuildings(string key)
    {
        // The original research detail reads the Campus (Academy, type 13) level
        // from the city object it received, so an owned Campus row must be part
        // of the delivered city. Characters without that row are unaffected. The Watchtower (8) has, like the
        // City Wall (6), no construction job and is listed here when it exists (feature/troops-items).
        Own(key);using var db=_data.OpenConnection();using var cmd=Cmd(db,null,"SELECT id,kind::integer,level,x,y,state FROM buildings WHERE character_id=$1 AND kind IN ('9','6','13','8') ORDER BY id",_character);
        using var r=cmd.ExecuteReader();var result=new List<object>();
        while(r.Read())result.Add(new Dictionary<string,object?>{["Id"]=r.GetString(0),["Type"]=r.GetInt32(1),["Level"]=r.GetInt32(2),["Pos"]=new Dictionary<string,object?>{["X"]=r.GetInt32(3),["Y"]=r.GetInt32(4)},["State"]=r.GetInt32(5)});
        return result.ToArray();
    }
    public ActionResult UpgradeNativeCityHall(string key)
    {
        Own(key);var code=WithLock((db,tx)=>
        {
            var level=(int?)Scalar(db,tx,"SELECT level FROM buildings WHERE character_id=$1 AND id='1'",_character);
            if(level!=1)return "native_level_not_supported";
            if(Balance(db,tx,"food")<3500 || Balance(db,tx,"wood")<3500)return "not_enough_resources";
            Execute(db,tx,"UPDATE resources SET amount=amount-3500 WHERE character_id=$1 AND kind IN ('food','wood')",_character);
            Execute(db,tx,"UPDATE buildings SET level=2 WHERE character_id=$1 AND id='1'",_character);
            Action(db,tx,"upgrade","city_hall:2");return "city_hall_upgraded";
        });return new(code=="city_hall_upgraded",code,code=="city_hall_upgraded"?City(key):null);
    }
    public bool SaveTutorialState(string key,string value)
    {
        Own(key);if(value.Length>16384)return false;
        try{using var json=JsonDocument.Parse(value);if(json.RootElement.ValueKind!=JsonValueKind.Object)return false;}catch(JsonException){return false;}
        return WithLock((db,tx)=>{Execute(db,tx,"INSERT INTO character_values VALUES($1,'FTE_STATE',$2) ON CONFLICT(character_id,key) DO UPDATE SET value=excluded.value",_character,value);Action(db,tx,"tutorial_save","FTE_STATE");return true;});
    }
    public string TutorialState(string key)
    {Own(key);using var db=_data.OpenConnection();return Scalar(db,null,"SELECT value FROM character_values WHERE character_id=$1 AND key='FTE_STATE'",_character) as string??"";}
    public NativeFarm? Farm(string key){Own(key);return WithLock((db,tx)=>ReadFarm(db,tx));}
    public NativeFarmResult CreateFarm(string key,int x,int y,bool instant)
    {
        Own(key);var hall=NativeCityGeometry.TownCenterPosition();
        if(x< -20 || x>16 || y< -20 || y>16 || x<hall.X+9 && x+5>hall.X && y<hall.Y+9 && y+5>hall.Y)return new(false,"invalid_farm_position",null);
        return WithLock((db,tx)=>
        {
            var existing=ReadFarm(db,tx);if(existing is not null)return new NativeFarmResult(false,"farm_already_exists",existing);
            if(_buildingTasks is not null && Scalar(db,tx,"SELECT count(*) FROM durable_jobs WHERE character_id=$1 AND completed_ms IS NULL AND kind IN ('building_upgrade','farm_complete')",_character) is long active && active>=_rules.BuildingExecution!.MaxActive)
                return new NativeFarmResult(false,"construction_queue_full",null);
            if(Scalar(db,tx,"SELECT count(*) FROM buildings WHERE character_id=$1 AND kind='9' AND x<$2+5 AND x+7>$2 AND y<$3+5 AND y+7>$3",_character,x,y) is long occupied && occupied!=0)return new(false,"occupied_farm_position",null);
            if(Balance(db,tx,"wood")<_rules.Farm.WoodCost)return new(false,"not_enough_resources",null);
            var now=Now;var end=checked(now+(instant?0:_rules.Farm.BuildMs));
            Execute(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='wood'",_character,_rules.Farm.WoodCost);
            Execute(db,tx,"INSERT INTO buildings(character_id,id,kind,level,x,y,build_end_ms,production_numerator,updated_ms) VALUES($1,'local-farm-1','2',1,$2,$3,$4,0,$5)",_character,x,y,end,now);
            DurableTaskStore.Enqueue(db,tx,_character,"farm:local-farm-1","farm_complete",end,_rules,new{buildingId="local-farm-1"});
            Action(db,tx,"native_farm_build",$"local-farm-1:1,wood:-100,x:{x},y:{y}");return new(true,"farm_created",new("local-farm-1",x,y,end,0,now,now>=end));
        });
    }
    public NativeFarmResult ReapFarm(string key)
    {
        Own(key);return WithLock((db,tx)=>
        {
            var farm=ReadFarm(db,tx);if(farm is null)return new NativeFarmResult(false,"farm_not_found",null);
            if(!farm.Completed || farm.Food<_rules.Farm.MinHarvest)return new(false,"farm_not_ready",farm);
            Execute(db,tx,"UPDATE resources SET amount=amount+$1 WHERE character_id=$2 AND kind='food'",farm.Food,_character);
            var left=farm.Numerator%3_600_000;
            Execute(db,tx,"UPDATE buildings SET production_numerator=$1 WHERE character_id=$2 AND id='local-farm-1'",left,_character);
            Action(db,tx,"native_farm_reap",$"local-farm-1:food:+{farm.Food}");return new(true,"farm_reaped",farm with{Numerator=left});
        });
    }
    public NativeFarm? CompleteFarm(string key)
    {
        Own(key);return WithLock((db,tx)=>
        {
            var farm=ReadFarm(db,tx);if(farm is null || farm.Completed)return farm;
            Execute(db,tx,"UPDATE buildings SET build_end_ms=$1,updated_ms=$1 WHERE character_id=$2 AND id='local-farm-1'",Now,_character);
            Execute(db,tx,"UPDATE durable_jobs SET due_ms=$1 WHERE character_id=$2 AND job_key='farm:local-farm-1' AND completed_ms IS NULL",Now,_character);
            Action(db,tx,"native_farm_complete","local-farm-1:1");return ReadFarm(db,tx);
        });
    }
    private NativeFarm? ReadFarm(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        NativeFarm farm;using(var cmd=Cmd(db,tx,"SELECT x,y,build_end_ms,production_numerator,updated_ms FROM buildings WHERE character_id=$1 AND id='local-farm-1'",_character))
        using(var r=cmd.ExecuteReader()){if(!r.Read())return null;farm=new("local-farm-1",r.GetInt32(0),r.GetInt32(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4),false);}
        var next=Math.Max(farm.UpdatedMs,Now);var elapsed=Math.Max(0,next-Math.Max(farm.UpdatedMs,farm.BuildEndMs));
        // Preserve the existing local prototype rates/cap, not original-rule claims.
        var cap=checked(_rules.Farm.FoodCapacity*3_600_000);
        var numerator=Math.Min(cap,farm.Numerator+Math.Min(elapsed,cap/_rules.Farm.FoodPerHour)*_rules.Farm.FoodPerHour);
        Execute(db,tx,"UPDATE buildings SET production_numerator=$1,updated_ms=$2 WHERE character_id=$3 AND id='local-farm-1'",numerator,next,_character);
        return farm with{Numerator=numerator,UpdatedMs=next,Completed=next>=farm.BuildEndMs};
    }
    public NativeWorldMarchResult DispatchWorldMarch(string key,int count,float x,float y)
    {
        Own(key);if(count<_rules.March.MinUnits || !float.IsFinite(x) || !float.IsFinite(y))return new(false,"invalid_march",null);
        return WithLock((db,tx)=>
        {
            var prior=ReadMarch(db,tx);if(prior is{Completed:false})return new NativeWorldMarchResult(false,"march_already_active",prior);
            long army;NativeArmy selected;
            using(var cmd=Cmd(db,tx,"SELECT id,hero_id,hero_level,skill_id,unit_id,unit_count FROM armies WHERE character_id=$1 ORDER BY id LIMIT 1",_character))
            using(var r=cmd.ExecuteReader())
            {if(!r.Read())return new(false,"missing_army",null);army=r.GetInt64(0);selected=new(r.GetInt32(1),r.GetInt32(2),r.GetInt32(3),r.GetInt32(4),r.GetInt64(5));}
            selected=ResolveStoredHero(selected);
            var movement=_rules.Movement;
            if(movement is not null && (selected.HeroId!=movement.HeroId || selected.HeroLevel!=movement.HeroLevel ||
                selected.SkillId!=movement.SkillId || selected.UnitId!=movement.UnitId))
                return new(false,"unverified_movement_profile",null);
            if(Execute(db,tx,"UPDATE armies SET unit_count=unit_count-$1 WHERE character_id=$2 AND id=(SELECT min(id) FROM armies WHERE character_id=$2) AND unit_count>=$1",(long)count,_character)!=1)return new(false,"not_enough_units",null);
            var now=Now;var id=prior is null?checked(PlayerId*100000):prior.Id+1;
            var travel=movement?.TravelMilliseconds(Math.Abs((double)(x+20)-x));
            var arrival=checked(now+(travel??_rules.March.OutboundMs));var gathered=checked(arrival+_rules.March.GatherMs);var returned=checked(gathered+(travel??_rules.March.ReturnMs));
            Execute(db,tx,"INSERT INTO marches VALUES($1,$2,$3,$4,$5,$6,$5,$7,$8,$9,$10,false)",_character,id,(long)count,(double)x,(double)y,(double)(x+20),now,arrival,gathered,returned);
            DurableTaskStore.Enqueue(db,tx,_character,"march:"+id,"march_return",returned,_rules,new{marchId=id,armyId=army,count=(long)count});
            var speed=movement?.WireSpeed??5f;
            Execute(db,tx,"INSERT INTO march_motion VALUES($1,$2,$3,$3,$4)",_character,id,speed,_rules.Revision);
            Action(db,tx,"native_world_dispatch",$"march:{id},unit1:-{count},target:2");
            return new(true,"march_started",new(id,count,x,y,x+20,y,now,arrival,gathered,returned,false,1,speed,speed,_rules.Revision));
        });
    }
    public NativeWorldMarch? WorldMarch(string key){Own(key);return WithLock((db,tx)=>ReadMarch(db,tx));}
    private NativeWorldMarch? ReadMarch(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        NativeWorldMarch m;using(var cmd=Cmd(db,tx,"""
            SELECT m.id,m.unit_count,m.start_x,m.start_y,m.dst_x,m.dst_y,m.started_ms,m.arrived_ms,m.collected_ms,m.returned_ms,m.completed,
              coalesce(s.outbound_speed,5::real),coalesce(s.return_speed,5::real),s.rule_revision
            FROM marches m LEFT JOIN march_motion s ON s.character_id=m.character_id AND s.march_id=m.id
            WHERE m.character_id=$1 ORDER BY m.id DESC LIMIT 1
            """,_character))
        using(var r=cmd.ExecuteReader()){if(!r.Read())return null;m=new(r.GetInt64(0),checked((int)r.GetInt64(1)),(float)r.GetDouble(2),(float)r.GetDouble(3),(float)r.GetDouble(4),(float)r.GetDouble(5),r.GetInt64(6),r.GetInt64(7),r.GetInt64(8),r.GetInt64(9),r.GetBoolean(10),1,r.GetFloat(11),r.GetFloat(12),r.IsDBNull(13)?null:r.GetString(13));}
        // Read-only: settlement belongs to the durable independent worker.
        return m with{Phase=m.Completed?4:Now>=m.CollectedMs?3:Now>=m.ArrivedMs?2:1};
    }
    private long Now=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    private T WithLock<T>(Func<NpgsqlConnection,NpgsqlTransaction,T> action)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",_character,_account) is not long)throw new UnauthorizedAccessException("Character ownership changed");
        var result=action(db,tx);tx.Commit();return result;
    }
    private long Balance(NpgsqlConnection db,NpgsqlTransaction tx,string kind)=>(long)(Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",_character,kind)??throw new InvalidOperationException("Missing resource"));
    private void Action(NpgsqlConnection db,NpgsqlTransaction tx,string kind,string detail)=>Execute(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",_character,kind,detail,_clock.GetUtcNow());
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {var cmd=new NpgsqlCommand(sql,db,tx);foreach(var value in values)cmd.Parameters.AddWithValue(value);return cmd;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values){using var cmd=Cmd(db,tx,sql,values);return cmd.ExecuteScalar();}
    private static int Execute(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values){using var cmd=Cmd(db,tx,sql,values);return cmd.ExecuteNonQuery();}
}
