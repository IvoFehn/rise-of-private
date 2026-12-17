using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// A/B preparation for the original-client test of local-formation-combat-v1 (formation.combatBonus,
// docs/local-rules/formation.md "Boni im Kampf"; scripts/Test-LocalCombatBonusAb.ps1). On a DISPOSABLE copy of the
// client clone it composes the host's battle inputs exactly like Program.cs (city buffs: research, VIP, buff items,
// city skins; formation bonus only with combatBonus=true), prints the commander's equipped bonus, a formula sweep
// over troop counts (bonus on vs off) and then runs ONE real barbarian battle through LocalMarchService (dispatch,
// arrival, ticks, hospital, follow-ups, report mail) and prints the numbers the client report shows.
// Writes only the receipt's disposable clone. No client, no socket.
public static class LocalCombatBonusAbCheck
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
        public long Ms=>Now.ToUnixTimeMilliseconds();
        public void Set(long ms){if(ms>Ms)Now=DateTimeOffset.FromUnixTimeMilliseconds(ms);}
    }
    public sealed record Replay(string Outcome,int Ticks,long BarKilled,long BarLeft,long Wounded,long Survivors)
    {
        // local-combat-skills-v1 (not part of the equality used for the real-vs-replay check)
        public LocalSkillPair? Skills {get;init;}
        public string Casts {get;init;}="";
    }

    // Pure replay of LocalMarchService.TickOnce (the same LocalCombatRules.Step, same rounding and carry-over).
    public static Replay Simulate(LocalCombatRules rules,LocalBarbarianRow row,IReadOnlyDictionary<int,long> start,int heroLevel,
        IReadOnlyDictionary<int,double>? cityBuffs,LocalFormationBonus? formation,LocalSkillLoadout? player=null,bool withSkills=true)
    {
        var bar=row.Units.ToDictionary(u=>u.UnitId,u=>u.Count);var barStart=bar.ToDictionary(x=>x.Key,x=>x.Value);var healthy=start.ToDictionary(p=>p.Key,p=>p.Value);
        var wounded=new Dictionary<int,long>();
        double pb=0,pp=0;var ticks=0;
        var skills=rules.Skills is null || !withSkills?null:new LocalSkillPair();var npc=rules.Skills?.Npc(row.HeroId,row.HeroStar);
        var casts=new List<string>();
        while(true)
        {
            var s=rules.Step(row,healthy,wounded,bar,barStart,pb,pp,ticks+1,heroLevel,cityBuffs,formation,skills,player,npc);
            bar=s.Bar;healthy=s.Healthy;wounded=s.Wounded;pb=s.BarPending;pp=s.PlayerPending;skills=s.Skills;ticks++;
            if(s.PlayerCast is { } pc)casts.Add($"t{ticks}:own {pc.Skill.Id} dmg {pc.Damage:0.##} heal {pc.Healed}");
            if(s.EnemyCast is { } ec)casts.Add($"t{ticks}:npc {ec.Skill.Id} dmg {ec.Damage:0.##} heal {ec.Healed}");
            long B()=>bar.Values.Sum();long P()=>healthy.Values.Sum();
            var outcome=B()<=0?"won":P()<=0?"lost":ticks>=rules.Settings.MaxTicks?"retreated":null;
            if(outcome is not null)return new(outcome,ticks,row.TotalUnits-B(),B(),wounded.Values.Sum(),P()){Skills=skills,Casts=string.Join("; ",casts)};
        }
    }

    public static void Run(string cloneReceipt,int unit,long count,int level,int hero,int sweepMax)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt)))
        {
            var r=receipt.RootElement;
            if(r.GetProperty("purpose").GetString()!="native-feature" || !r.GetProperty("cloneVerified").GetBoolean() ||
               cfg.Database!=r.GetProperty("database").GetString() || cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1")
                throw new InvalidDataException("Matching owned disposable clone required");
        }
        if(unit<1 || count is <1 or >1_000_000 || level is <1 or >40 || hero<1 || sweepMax is <0 or >100_000)throw new ArgumentException("Bounded A/B parameters required");
        var configPath=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled in the checked config");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");

        // ---- recovered original inputs, exactly as the host builds them (LocalCombatComponentChecks)
        var input=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!),
            Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military?File.ReadAllBytes(military):null);
        Dictionary<string,JsonElement>[] Table(string name)=>recovered.Input.Table(name);
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var itemCodec=Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is null || expression is null?null:VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),itemCodec,retained,itemCatalog,
            recovered.CityUpgrades,recovered.Input,countHistory)??throw new InvalidDataException("Configured inventory continuation required");
        var heroCodec=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        using(var progression=new Rok.Progression.NativeHeroXpTransactionStore(connection,heroCodec,itemCodec,itemCatalog))
        {progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);}
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!,recovered,technique);
        var commanderRules=new LocalCommanderRules(recovered.Input,LocalGameRules.Current?.Commanders??throw new InvalidDataException("commanders section required"));
        power.Commanders=commanderRules;
        LocalCommanderStore.InitializeSchema(connection);
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,heroCodec,power);

        // ---- city buffs as Program.cs composes them (research.applyBuffs, VIP shop boni, buff items, city skins)
        var sources=new List<string>();
        if(technique is not null && LocalGameRules.Current?.Research is {ApplyBuffs:true})
        {
            using(var buffDb=new NpgsqlConnection(connection)){buffDb.Open();LocalBuffs.Install(buffDb,null);}
            LocalBuffs.Configure(new LocalBuffs(technique.Techniques!,NativeTechniqueResearch.BuffOperations(recovered.Input),connection));sources.Add("research");
        }
        LocalShopRules.Install(LocalShopRules.Current,recovered.Input);
        if(LocalVipShopRules.Current is {BuffsEnabled:true})sources.Add("vip");
        if(LocalItemBuffSettings.Current is { } itemBuffSettings)
        {
            var store=new LocalItemBuffStore(connection,itemBuffSettings,new LocalItemBuffRules(recovered.Input));
            LocalItemBuffStore.Current=store;LocalBuffs.ConfigureItems(store.BuffEntries);sources.Add("items");
        }
        if(LocalCitySkinSettings.Current is { } skinSettings)
        {
            var store=new LocalCitySkinStore(connection,skinSettings,new LocalCitySkinRules(recovered.Input,LocalAvatarSettings.Current is not null));
            LocalCitySkinStore.Current=store;LocalBuffs.ConfigureSkins(store.BuffEntries);sources.Add("skins");
        }
        // local-civilization-buffs-v1 exactly as Program.cs (civilization bonus of the character's civilization).
        if(LocalCivilizationBuffSettings.Current is not null)
        {
            LocalCivilizationBuffs.Current=new LocalCivilizationBuffs(name=>recovered.Input.Table(name)){Connection=connection};
            LocalBuffs.ConfigureCivilization(LocalCivilizationBuffs.Current.BuffEntries);sources.Add("civilization");
        }
        // ---- formation bonus exactly as Program.cs: LocalFormationCombat.Current only with formation.combatBonus
        var formationSettings=LocalGameRules.Current?.Formation is {Enabled:true} fs?fs:throw new InvalidDataException("formation section required");
        var formationRules=new LocalFormationRules(recovered.Input,formationSettings);
        power.Formation=formationRules; // commander power with formation and worn war books, as Program.cs (kill experience re-projects it)
        if(formationSettings.WarBooks)formationRules.WarBookPower=new LocalWarBookRules(name=>recovered.Input.Table(name)).Power;
        LocalFormationCombat.Current=formationSettings.CombatBonus?new LocalFormationCombat(formationRules):null;

        var time=new ManualTime();
        var hospitalSettings=LocalGameRules.Current.Hospital??throw new InvalidDataException("hospital section required");
        using var hospital=new LocalHospitalStore(connection,new LocalHospitalRules(recovered.Input,hospitalSettings),speedups,power.ObserveLocalTroops,time);
        var protocol=new VersionedProtocolAdapter(input);
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var worldConfig=(WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled")) with{ConsumeItems=false};
        var clock=new NativeWorldClock();
        using var world=new WorldMapService(worldConfig,connection,protocol,clock,(a,c)=>c*1000,backgroundPump:false);
        world.Initialize();
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        var mailWire=new LocalMailWire(protocol,mail);
        var marchRules=LocalMarchRules.FromTables(Table,marchSettings);
        var rules=LocalCombatRules.FromTables(Table,combatSettings);
        using var rewards=new LocalRewardGranter(connection,rules.Items.Contains,speedups.Inventory,time);
        using var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(11));
        service.Initialize();
        service.EnableCombat(rules,rewards,hospital,commanders,mail);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        const long character=1;
        var account=(long)Sql("SELECT account_id FROM characters WHERE id=$1",character)!;
        var stock=Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=$2",character,unit) as long? ?? 0;
        if(stock<count)throw new InvalidDataException($"Character 1 has only {stock} units of {unit}");
        string? heroJson=null;
        foreach(var t in new[]{"local_commander_heroes","native_hero_state"})
            if((heroJson=Sql($"SELECT message::text FROM {t} WHERE character_id=$1 AND hero_id=$2",character,hero) as string) is not null)break;
        var heroDoc=JsonNode.Parse(heroJson??throw new InvalidDataException("Commander absent"))!.AsObject();
        var heroLevel=heroDoc["Level"]!.GetValue<int>();
        var equipped=new LocalFormationCombat(formationRules).For(heroDoc);           // what the commander wears
        var active=LocalFormationCombat.Current is null?null:equipped;                // what the battle uses
        var cityBuffs=rules.CombatBuffs(db,null,character);
        var row=rules.Barbarians[level];
        // local-combat-skills-v1 (combat.skills): the commander's skills/talents (no secondary commander in this check).
        var loadout=rules.Skills?.For(heroDoc,null);
        var startUnits=new Dictionary<int,long>{[unit]=count};
        string F(double v)=>v.ToString("0.####",CultureInfo.InvariantCulture);
        Console.WriteLine($"AB_SETUP rules={configPath} combatBonus={formationSettings.CombatBonus} cityBuffs={combatSettings.CityBuffs} buffSources={string.Join('+',sources)} (alliance/KvK sources not composed)");
        Console.WriteLine($"AB_COMMANDER hero={hero} level={heroLevel} star={heroDoc["Star"]} formation={equipped.Formation} warBooks={equipped.WarBooks} damageDealt={F(equipped.DamageDealt)} damageTaken={F(equipped.DamageTaken)} attributes={string.Join(",",equipped.Attributes.OrderBy(a=>a.Key).Select(a=>a.Key+":"+F(a.Value)))}");
        if(rules.Skills is { } sk)
        {
            var a=loadout?.Active;var npcActive=sk.Npc(row.HeroId,row.HeroStar).Active;
            string Skill(LocalActiveSkill? s)=>s is null?"none":$"{s.Id} (class {s.Class} lv {s.Level}) rage {F(s.Rage)} damageFactor {F(s.DamageFactor)} healFactor {F(s.HealFactor)} rageGain {F(s.RageGain)} rageReduce {F(s.RageReduce)} duration {F(s.DurationSeconds)}s effects {string.Join(",",s.Effects.Select(e=>(e.OnEnemy?"enemy ":"self ")+e.Kind+" "+F(e.Value)))}";
            Console.WriteLine($"AB_SKILLS on revision={sk.Settings.Revision} ragePerAttack={F(sk.RagePerAttack)} ragePerHit={F(sk.RagePerHit)} damageFactorUnit={F(sk.Settings.DamageFactorUnit)}");
            Console.WriteLine($"AB_SKILLS_OWN skills={string.Join(",",(heroDoc["Skills"] as JsonArray??[]).OfType<JsonObject>().Select(s=>s["Id"]+":"+s["SkillId"]+"/"+s["Level"]))} active={Skill(a)}");
            Console.WriteLine($"AB_SKILLS_STATIC damageDealt={F(loadout!.Static.DamageDealt)} damageTaken={F(loadout.Static.DamageTaken)} vsBarbarians={F(loadout.NpcDamage)} attributes={string.Join(",",loadout.Static.Attributes.OrderBy(x=>x.Key).Select(x=>x.Key+":"+F(x.Value)))}");
            Console.WriteLine($"AB_SKILLS_NPC hero={row.HeroId} star={row.HeroStar} active={Skill(npcActive)}");
        }
        else Console.WriteLine("AB_SKILLS off");
        Console.WriteLine($"AB_CITY_BUFFS {string.Join(",",cityBuffs.Where(b=>b.Key is >=3000 and <=5004).OrderBy(b=>b.Key).Select(b=>b.Key+":"+F(b.Value)))}");
        var on=rules.PlayerStats(unit,heroLevel,cityBuffs,equipped);var off=rules.PlayerStats(unit,heroLevel,cityBuffs,null);
        Console.WriteLine($"AB_STATS unit={unit} off=atk {F(off.Atk)} def {F(off.Def)} hp {F(off.Hp)} | on=atk {F(on.Atk)} def {F(on.Def)} hp {F(on.Hp)}");
        Console.WriteLine($"AB_BARBARIAN level={level} units={string.Join(",",row.Units.Select(u=>u.UnitId+"x"+u.Count))} atk/def/hp={string.Join(";",row.Units.Select(u=>F(u.Atk)+"/"+F(u.Def)+"/"+F(u.Hp)))} barLevel={service.PveInfo(character).BarLevel}");
        // ---- formula sweep: troop counts where bonus on/off differ in outcome
        if(sweepMax>0)
        {
            string Show(Replay r)=>$"{r.Outcome} t={r.Ticks} killed={r.BarKilled} left={r.BarLeft} wounded={r.Wounded} survivors={r.Survivors}";
            var step=Math.Max(1,sweepMax/200);
            for(var n=step;n<=sweepMax;n+=step)
            {
                var a=Simulate(rules,row,new Dictionary<int,long>{[unit]=n},heroLevel,cityBuffs,equipped,loadout);var b=Simulate(rules,row,new Dictionary<int,long>{[unit]=n},heroLevel,cityBuffs,null,null,withSkills:false);
                if(a.Outcome!=b.Outcome || sweepMax<=100 || n%Math.Max(step,10)==0)Console.WriteLine($"AB_SWEEP n={n} ON {Show(a)} | OFF {Show(b)}{(a.Outcome!=b.Outcome?"  <== outcome differs":"")}");
            }
        }
        var expected=Simulate(rules,row,startUnits,heroLevel,cityBuffs,active,loadout);
        Console.WriteLine($"AB_EXPECTED {(active is null?"OFF":"ON")}{(rules.Skills is null?"":" SKILLS")} n={count} outcome={expected.Outcome} ticks={expected.Ticks} barKilled={expected.BarKilled} barLeft={expected.BarLeft} wounded={expected.Wounded} survivors={expected.Survivors}");
        if(expected.Skills is { } es)
            Console.WriteLine($"AB_EXPECTED_SKILLS ownCasts={es.P.Casts} ownSkillDamage={F(es.P.SkillDamage)} ownHealed={es.P.Healed} npcCasts={es.E.Casts} npcSkillDamage={F(es.E.SkillDamage)} npcHealed={es.E.Healed} casts=[{expected.Casts}]");

        // ---- one real battle through the march service
        var castle=world.Registry.Get(WorldCharIds.Castle(character))??throw new InvalidDataException("Castle of character 1 absent");
        var target=service.SpawnBarbarianAt(castle.X+60,castle.Y,level);
        var fields=new Dictionary<string,object?>
        {
            ["Heros"]=new List<object?>{new Dictionary<string,object?>{["HeroId"]=hero,["Label"]=1}},
            ["Units"]=new List<object?>{new Dictionary<string,object?>{["UnitId"]=unit,["Count"]=count}},["TargetId"]=target.Id,["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f}
        };
        var sent=service.Dispatch(account,character,fields);
        if(!sent.Success)throw new InvalidDataException("Dispatch refused with code "+sent.Code);
        time.Set(sent.March!.LegEndMs);service.Advance();
        for(var i=0;i<2000 && service.BattlesOf(sent.March.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*5);service.Advance();}
        service.SettleCombatFollowUps();
        var battle=service.BattlesOf(sent.March.Id).Single();
        long Sum(IReadOnlyDictionary<int,long> d)=>d.Values.Sum();
        var real=new Replay(battle.State,battle.Ticks,Sum(battle.BarStart)-Sum(battle.BarUnits),Sum(battle.BarUnits),Sum(battle.PlayerWounded)+Sum(battle.PlayerDead),Sum(battle.PlayerUnits));
        if(real!=(expected with{Skills=null,Casts=""}))throw new InvalidOperationException($"AB_MISMATCH real={real} expected={expected}");
        var mailEntity=mail.Page(character,"Report",0,50).Mails.Single(m=>m.Id==battle.ReportMailId);
        var body=(byte[])protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",mailWire.Entity(mailEntity)))["Body"]!;
        var content=JsonNode.Parse(Encoding.UTF8.GetString(body))!.AsObject();
        var attack=content["Attacks"]!.AsObject().Single().Value!.AsObject();
        string Stat(JsonNode n)=>string.Join(" ",new[]{"Max","Cnt","Death","BadHurt","Power"}.Select(k=>k+"="+n[k]));
        Console.WriteLine($"AB_REPORT {(active is null?"OFF":"ON")} n={count} Def={attack["Def"]} ({(attack["Def"]!.GetValue<int>()==2?"victory":"defeat")}) ticks={battle.Ticks} Bts..Ets={content["Bts"]}..{content["Ets"]} ({content["Ets"]!.GetValue<long>()-content["Bts"]!.GetValue<long>()} s)");
        Console.WriteLine($"AB_REPORT_SELF Damage: {Stat(attack["Damage"]!)} | SOv: {content["SOv"]!.ToJsonString()}");
        Console.WriteLine($"AB_REPORT_ENEMY Kill: {Stat(attack["Kill"]!)} | OOv: {content["OOv"]!.ToJsonString()}");
        if(battle.Skills is { } rs)
        {
            if(expected.Skills is null || rs.Json()!=expected.Skills.Json())throw new InvalidOperationException("AB_MISMATCH skill state real="+rs.Json()+" expected="+expected.Skills?.Json());
            Console.WriteLine($"AB_REPORT_SKILLS Damage.Healing={attack["Damage"]!["Healing"]} Kill.Healing={attack["Kill"]!["Healing"]} SelfChar.HSS={content["SelfChar"]!["HSS"]?.ToJsonString()??"-"} CIdt.HSS={attack["CIdt"]!["HSS"]?.ToJsonString()??"-"}");
        }
        Console.WriteLine($"AB_REPORT_EXTRA NpcAtkExp={attack["NpcAtkExp"]} loot={(attack["NpcKillLoot"]?.ToJsonString()??"-")} reward={battle.RewardState} exp={battle.ExpState}");
        Console.WriteLine("AB_DONE real battle == formula replay");
        LocalFormationCombat.Current=null;LocalBuffs.ConfigureItems(null);LocalBuffs.ConfigureSkins(null);LocalBuffs.Configure(null);
    }
}
