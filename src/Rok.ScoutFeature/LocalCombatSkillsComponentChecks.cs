using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for local-combat-skills-v1 (combat.skills, docs/local-rules/combat.md "Fertigkeiten, Wut,
// Talente") on an owned disposable rok_dgwt_* clone (scripts/Test-LocalCombatSkills.ps1): original table terms, loadouts
// (active/passive skills, talents, secondary commander), rage and casts, the pure tick (skills off = local-combat-v1 exactly),
// skill damage and healing, one real barbarian battle with a restart in the middle (= pure replay), the client frames
// (AttackNtf CastSkills/SkillAttacks with the skill class, SquareFightNtf rage) and report fields, and one PvP city battle.
// No client, no socket. Writes only the receipt's clone.
public static class LocalCombatSkillsComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("SKILLS_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("SKILLS_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
        public long Ms=>Now.ToUnixTimeMilliseconds();
        public void Set(long ms){if(ms>Ms)Now=DateTimeOffset.FromUnixTimeMilliseconds(ms);}
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);
    private static bool Eq(double a,double b)=>Math.Abs(a-b)<1e-9;

    public static void Run(string cloneReceipt)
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
        var configPath=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled in the checked config");
        if(combatSettings.Skills is not {Enabled:true})throw new InvalidDataException("combat.skills must be enabled in the checked config");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");
        var pvpSettings=LocalPvpSettings.Load(configPath)??throw new InvalidDataException("pvp must be enabled");
        using(var off=JsonDocument.Parse("{\"enabled\":true}"))Check(LocalCombatSkillSettings.Parse(off.RootElement) is null,"without-skills-key-switch-off");
        using(var off=JsonDocument.Parse("{\"skills\":{\"enabled\":false}}"))Check(LocalCombatSkillSettings.Parse(off.RootElement) is null,"skills-enabled-false-switch-off");

        // ---- recovered original inputs, exactly as the host builds them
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
        power.Initialize([(1L,1L),(2L,2L)]);
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,heroCodec,power);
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
        var plain=LocalCombatRules.FromTables(Table,combatSettings with{Skills=null});
        var skills=rules.Skills??throw new InvalidDataException("Skill rules not built");
        Check(plain.Skills is null,"skills-off-rules-have-no-skill-engine");

        // ---- A. original table terms
        Check(skills.RagePerAttack==95 && skills.RagePerHit==16,"rage-gdconst-hero-skill-fury-atk-95-def-16");
        var boudica=skills.Active(36,5)!;
        Check(boudica.Id==3605 && boudica.Rage==1000 && boudica.DamageFactor==600 && boudica.RageReduce==100 && boudica.HealFactor==0 && boudica.DurationSeconds==2 &&
              boudica.Effects.Length==1 && boudica.Effects[0] is {Kind:"atk",OnEnemy:true} && Eq(boudica.Effects[0].Value,-0.25),"skill-3605-damage-600-rage-reduce-100-enemy-attack-minus-25pct-2s");
        var caesar=skills.Active(22,1)!;
        Check(caesar.DamageFactor==0 && caesar.DurationSeconds==5 && caesar.Effects.Count(e=>!e.OnEnemy && e.Kind=="atk" && Eq(e.Value,0.1))==1 &&
              caesar.Effects.Count(e=>e.Kind=="def" && Eq(e.Value,0.1))==1 && caesar.Effects.Count(e=>e.Kind=="dealt" && Eq(e.Value,0.1))==1,"skill-2201-attack-defense-damage-buff-5s");
        var richard=skills.Active(26,5)!;
        Check(richard.HealFactor==1400 && richard.DamageFactor==0 && richard.DurationSeconds==2 && richard.Effects.Single() is {Kind:"taken",OnEnemy:false} && Eq(richard.Effects[0].Value,-0.3),
            "skill-2605-healing-1400-own-damage-taken-minus-30pct");
        var scipio=skills.Active(33,5)!;
        Check(scipio.DurationSeconds==5 && scipio.Effects.Any(e=>e.Kind=="taken" && Eq(e.Value,-0.25)) && scipio.Effects.Any(e=>e.Kind=="dealt" && Eq(e.Value,0.25)),"skill-3305-damage-taken-and-counter-damage");
        var pelagius=skills.Active(37,5)!;
        Check(pelagius.DamageFactor==600 && pelagius.RageGain==100,"skill-3705-direct-plus-additional-damage-and-rage-gain");
        var npc=skills.Npc(2,1);
        Check(npc.Active is {Id:1001,Class:10,Rage:1500,DamageFactor:100} && npc.Static.IsEmpty,"barbarian-leader-hero2-skill-1001-level1");

        // ---- B. loadout: active slot 1, passives slots 2..4 (triggered 90000 ignored), talents of the active page, secondary passives
        var talentMap=Table("talent_map").First(r=>r["Node"].GetDouble()==2);
        var talentId=(int)talentMap["ID"].GetDouble();var talentLevel=(int)talentMap["MaxLv"].GetDouble();
        var talentValue=Table("talent_node").Single(r=>r["ID"].GetDouble()==2 && r["Lv"].GetDouble()==talentLevel)["Param1"].GetDouble();
        JsonObject Hero(int id,params (int Slot,int Skill,int Level)[] s)=>new()
        {
            ["HeroId"]=id,["Level"]=40,["Star"]=4,["CurrentPage"]=1,
            ["Skills"]=new JsonArray(s.Select(x=>(JsonNode)new JsonObject{["Id"]=x.Slot,["SkillId"]=(long)x.Skill,["Level"]=(long)x.Level}).ToArray()),
            ["Pages"]=new JsonArray(new JsonObject{["PageIdx"]=1,["PageName"]="",["Talents"]=new JsonArray(new JsonObject{["Id"]=talentId,["Level"]=talentLevel})},
                new JsonObject{["PageIdx"]=2,["PageName"]="",["Talents"]=new JsonArray(new JsonObject{["Id"]=talentId,["Level"]=talentLevel})})
        };
        var boudicaDoc=Hero(17,(1,36,5),(2,1034,5),(3,1035,5),(4,1051,5));
        var lo=skills.For(boudicaDoc,Hero(3,(1,30,5),(2,1001,5)));
        Check(lo.HeroId==17 && lo.Active?.Id==3605,"loadout-active-from-slot1-class-and-level");
        Check(Eq(lo.NpcDamage,0.25),"loadout-passive-1034-damage-vs-barbarians-10016");
        Check(Eq(lo.Static.DamageDealt,talentValue) && talentValue>0,"loadout-talent-active-page-node2-10006 value="+talentValue);
        Check(Eq(lo.Static.Attributes.GetValueOrDefault(5000),0.05) && lo.Static.Attributes.Count==1,"loadout-secondary-passive-1001-5000-only-own-page-once");
        var lead=skills.For(Hero(3,(1,30,5)),null);
        Check(lead.Active?.Id==3005 && skills.For(null,boudicaDoc)==LocalSkillLoadout.None,"secondary-commander-never-casts");
        var merged=LocalCombatSkills.Merge(new LocalFormationBonus(new Dictionary<int,double>{[5000]=0.1},0.05,0,1,0),lo)!;
        Check(Eq(merged.Attributes[5000],0.15) && Eq(merged.DamageDealt,0.05+talentValue),"static-bonus-merged-with-formation");

        // ---- C. rage and casts (pure)
        var self=new LocalSkillState();var foe=new LocalSkillState{Rage=500};var castTicks=new List<int>();
        for(var t=1;t<=20;t++)
        {
            var c=skills.Rage(self,lo,[foe],t,true,true,1000);
            if(c is not null)castTicks.Add(t);
            if(t==9)Check(Eq(self.Rage,999),"rage-95-plus-16-per-tick (999 after 9 ticks)");
        }
        Check(castTicks.SequenceEqual([10,20]) && self.Casts==2 && self.RageMax==1000 && Eq(self.Rage,0),"cast-at-rage-cost-ticks-10-and-20");
        Check(Eq(foe.Rage,300),"enemy-rage-reduced-100-per-cast");
        Check(foe.Buffs.Count(b=>b.Kind=="atk" && Eq(b.Value,-0.25) && b.From==21 && b.Until==22)==1 && Eq(foe.Sum("atk",21),-0.25) && foe.Sum("atk",23)==0,
            "debuff-from-next-tick-for-2-ticks");
        var npcState=new LocalSkillState();var npcCasts=0;
        for(var t=1;t<=14;t++)if(skills.Rage(npcState,npc,[new LocalSkillState()],t,true,true,1000) is not null)npcCasts++;
        Check(npcCasts==1 && npcState.Casts==1 && npcState.LastCastTick==14,"npc-rage-1500-cast-at-tick-14");

        // ---- D. pure tick: skills off (and on without commanders) = local-combat-v1 exactly
        var l1=rules.Barbarians[1];
        (string Outcome,int Ticks,long Bar,long Healthy,long Wounded) Legacy(long n,int heroLevel)
        {
            var bar=l1.Units.ToDictionary(u=>u.UnitId,u=>u.Count);var pl=new Dictionary<int,long>{[1]=n};double pb=0,pp=0;long w=0;var ticks=0;
            while(true)
            {
                var p=new LocalCombatRules.Side(pl,u=>plain.PlayerStats(u,heroLevel,null,null),plain.Settings.PlayerDamageFactor);
                var e=new LocalCombatRules.Side(bar,u=>LocalCombatRules.EnemyStats(l1,u),plain.Settings.NpcDamageFactor);
                pb+=plain.TickLosses(p,e);pp+=plain.TickLosses(e,p);
                long Whole(ref double x,long total){var v=(long)Math.Min(total,Math.Floor(x));x=v>=total?0:x-v;return v;}
                var bl=Whole(ref pb,e.Total);var ll=Whole(ref pp,p.Total);
                var bd=LocalCombatRules.Distribute(bar,bl);var pd=LocalCombatRules.Distribute(pl,ll);
                bar=bar.ToDictionary(x=>x.Key,x=>x.Value-bd.GetValueOrDefault(x.Key));pl=pl.ToDictionary(x=>x.Key,x=>x.Value-pd.GetValueOrDefault(x.Key));w+=ll;ticks++;
                var o=bar.Values.Sum()<=0?"won":pl.Values.Sum()<=0?"lost":ticks>=plain.Settings.MaxTicks?"retreated":null;
                if(o is not null)return(o,ticks,bar.Values.Sum(),pl.Values.Sum(),w);
            }
        }
        (string Outcome,int Ticks,long Bar,long Healthy,long Wounded,LocalSkillPair? S,List<int> Casts) Run(LocalCombatRules r,long n,int heroLevel,LocalSkillLoadout? player,LocalSkillLoadout? enemy)
        {
            var bar=l1.Units.ToDictionary(u=>u.UnitId,u=>u.Count);var start=bar.ToDictionary(x=>x.Key,x=>x.Value);
            var pl=new Dictionary<int,long>{[1]=n};var w=new Dictionary<int,long>();double pb=0,pp=0;var ticks=0;
            var st=r.Skills is null?null:new LocalSkillPair();var casts=new List<int>();
            while(true)
            {
                var s=r.Step(l1,pl,w,bar,start,pb,pp,ticks+1,heroLevel,null,null,st,player,enemy);
                bar=s.Bar;pl=s.Healthy;w=s.Wounded;pb=s.BarPending;pp=s.PlayerPending;st=s.Skills;ticks++;
                if(s.PlayerCast is not null)casts.Add(ticks);
                var o=bar.Values.Sum()<=0?"won":pl.Values.Sum()<=0?"lost":ticks>=r.Settings.MaxTicks?"retreated":null;
                if(o is not null)return(o,ticks,bar.Values.Sum(),pl.Values.Sum(),w.Values.Sum(),st,casts);
            }
        }
        foreach(var n in new long[]{40,51,100})
        {
            var legacy=Legacy(n,10);var off=Run(plain,n,10,lo,npc);var bare=Run(rules,n,10,LocalSkillLoadout.None,LocalSkillLoadout.None);
            Check(legacy==(off.Outcome,off.Ticks,off.Bar,off.Healthy,off.Wounded) && off.S is null,$"skills-off-step-equals-local-combat-v1 n={n} {legacy}");
            Check(legacy==(bare.Outcome,bare.Ticks,bare.Bar,bare.Healthy,bare.Wounded) && bare.S!.P.Casts==0,$"skills-on-without-commanders-equals-local-combat-v1 n={n}");
        }

        // ---- E. skill damage (Boudica, max skills) and the barbarian leader's skill
        var on40=Run(rules,40,10,lo,npc);var off40=Run(plain,40,10,lo,npc);
        Check(on40.Casts.Count>=1 && on40.Casts[0]==10 && on40.S!.P.SkillDamage>0 && on40.S.P.Casts==on40.Casts.Count,
            $"own-skill-cast-at-tick-10-with-skill-damage casts={string.Join(",",on40.Casts)} dmg={on40.S!.P.SkillDamage:0.##}");
        Check(l1.TotalUnits-on40.Bar>l1.TotalUnits-off40.Bar,$"skills-kill-more-barbarians on={l1.TotalUnits-on40.Bar} off={l1.TotalUnits-off40.Bar}");
        Check(on40.Ticks<14 || on40.S!.E.Casts>=1,"barbarian-leader-casts-after-1500-rage");
        // Damage of one cast = factor/100 x the normal loss rate of that tick (x (1 + skill damage bonus)).
        {
            var pl=new Dictionary<int,long>{[1]=40};var bar=l1.Units.ToDictionary(u=>u.UnitId,u=>u.Count);
            var st=new LocalSkillPair();st.P.Rage=999;
            var s=rules.Step(l1,pl,new Dictionary<int,long>(),bar,bar,0,0,1,10,null,null,st,lo,LocalSkillLoadout.None);
            var p=new LocalCombatRules.Side(pl,u=>LocalCombatSkills.Apply(rules.PlayerStats(u,10,null,LocalCombatSkills.Merge(null,lo)),st.P,1,lo.NpcDamage),rules.Settings.PlayerDamageFactor);
            var e=new LocalCombatRules.Side(bar,u=>LocalCombatRules.EnemyStats(l1,u),rules.Settings.NpcDamageFactor);
            var rate=rules.TickLosses(p,e);
            Check(s.PlayerCast is not null && Eq(s.PlayerCast.Damage,6*rate) && s.BarLoss==(long)Math.Floor(7*rate),$"cast-damage-6x-normal-rate rate={rate:0.###} loss={s.BarLoss}");
            Check(s.Skills!.P.Rage==0 && s.Skills.E.Buffs.Single().Kind=="atk" && st.P.Rage==999,"step-does-not-mutate-input-state");
        }
        // ---- F. healing (Richard): wounded of this battle return, units conserved
        {
            var richardLo=skills.For(Hero(8,(1,26,5)),null);
            var heal=Run(rules,60,10,richardLo,LocalSkillLoadout.None);
            Check(heal.S!.P.Casts>=1 && heal.S.P.Healed>0 && heal.Healthy+heal.Wounded==60,$"heal-returns-wounded healed={heal.S.P.Healed} casts={heal.S.P.Casts}");
        }

        // ---- G. real barbarian battle (character 1, commander 14 as stored) with a restart mid-battle = pure replay
        using var rewards=new LocalRewardGranter(connection,rules.Items.Contains,speedups.Inventory,time);
        var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(11));
        service.Initialize();service.EnableCombat(rules,rewards,hospital,commanders,mail);
        var pvpRules=LocalPvpRules.FromTables(Table,pvpSettings,rules);
        service.EnablePvp(pvpRules,mail);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        Check(Sql("SELECT data_type FROM information_schema.columns WHERE table_name='local_combat_battles' AND column_name='skill_state'") as string=="jsonb","schema-skill-state-column");
        if(Sql("SELECT to_regclass('local_alliance_members') IS NOT NULL") is true)Sql("DELETE FROM local_alliance_members WHERE character_id IN (1,2)");
        void Home(long c){for(var i=0;i<6;i++){var a=service.Active(c);if(a.Count==0)break;time.Set(a.Max(m=>m.LegEndMs)+1);service.Advance();}}
        Home(1);Home(2);
        var castle1=world.Registry.Get(1_000_001)!;var castle2=world.Registry.Get(1_000_002)!;
        LocalGatewayDispatcher Dispatcher(long a,long c)=>new(protocol,new PostgresNativeGameStore(connection,a,c),clock);
        var s1=world.Open(new PostgresNativeGameStore(connection,1,1),Dispatcher(1,1));
        s1.EnterWorldMap();s1.UpdateView(View(castle1.X,castle1.Y));world.PumpOnce();Drain(protocol,s1);
        var heroDoc=JsonNode.Parse((string)(Sql("SELECT coalesce((SELECT message::text FROM local_commander_heroes WHERE character_id=1 AND hero_id=14),(SELECT message::text FROM native_hero_state WHERE character_id=1 AND hero_id=14))")
            ??throw new InvalidDataException("commander 14 absent")))!.AsObject();
        var heroLevel=heroDoc["Level"]!.GetValue<int>();
        var own=skills.For(heroDoc,null);
        Check(own.Active is not null && own.Active.Class==33,$"character1-commander14-active-skill {own.Active?.Id}");
        var expected=LocalCombatBonusAbCheck.Simulate(rules,l1,new Dictionary<int,long>{[1]=40},heroLevel,rules.CombatBuffs(db,null,1),LocalFormationCombat.Current?.Read(db,null,1,14),own);
        var target=service.SpawnBarbarianAt(castle1.X+60,castle1.Y,1);
        var account=(long)Sql("SELECT account_id FROM characters WHERE id=1")!;
        var sent=service.Dispatch(account,1,new Dictionary<string,object?>
        {
            ["Heros"]=new List<object?>{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1}},
            ["Units"]=new List<object?>{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=40L}},["TargetId"]=target.Id,["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f}
        });
        Check(sent.Success,"barbarian-dispatch code="+sent.Code);
        time.Set(sent.March!.LegEndMs);service.Advance();
        var frames=new List<Decoded>();
        LocalCombatBattle B()=>service.BattlesOf(sent.March.Id).Single();
        for(var i=0;i<12 && B().State=="fighting";i++){time.Set(B().NextTickMs);service.Advance();world.PumpOnce();frames.AddRange(Drain(protocol,s1));}
        var mid=B();
        Check(mid.State=="fighting" && mid.Skills is { } ms && ms.P.Casts==1 && ms.P.RageMax==own.Active!.Rage,$"skill-state-persisted-mid-battle ticks={mid.Ticks} rage={mid.Skills?.P.Rage}");
        // restart: a new engine instance continues from the stored row
        service.Dispose();
        service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(11));
        service.Initialize();service.EnableCombat(rules,rewards,hospital,commanders,mail);service.EnablePvp(pvpRules,mail);
        for(var i=0;i<700 && B().State=="fighting";i++){time.Set(B().NextTickMs);service.Advance();world.PumpOnce();frames.AddRange(Drain(protocol,s1));}
        service.SettleCombatFollowUps();
        var done=B();
        long Sum(IReadOnlyDictionary<int,long> d)=>d.Values.Sum();
        var real=new LocalCombatBonusAbCheck.Replay(done.State,done.Ticks,Sum(done.BarStart)-Sum(done.BarUnits),Sum(done.BarUnits),Sum(done.PlayerWounded)+Sum(done.PlayerDead),Sum(done.PlayerUnits));
        Check(real==(expected with{Skills=null,Casts=""}) && done.Skills!.Json()==expected.Skills!.Json(),$"real-battle-with-restart-equals-pure-replay {real.Outcome} t={real.Ticks} casts={expected.Casts}");
        // client frames
        var attacks=frames.Where(f=>f.Name=="ApiAttackNtf").ToList();
        var withCast=attacks.Where(f=>List(f.Fields,"CastSkills").Count>0).ToList();
        Check(withCast.Count>=1 && withCast.Any(f=>List(f.Fields,"CastSkills").Any(c=>(int)c["Skill"]! ==33 && (int)c["HeroId"]! ==14 && (long)c["Defender"]! ==target.Id)),
            "attack-ntf-cast-skills-class-33-hero-14-target-barbarian");
        var sa=withCast.SelectMany(f=>List(f.Fields,"SkillAttacks")).ToList();
        Check(sa.Count>=1 && sa.All(a=>a["SkillId"] is int && a["HeroId"] is int),"attack-ntf-skill-attacks-skill-class-and-hero");
        Check(attacks.All(f=>(int)f.Fields["Damage"]!>=0 && (int)f.Fields["CounterDamage"]!>=0),"attack-ntf-normal-damage-nonnegative");
        var fights=frames.Where(f=>f.Name=="ApiSquareFightNtf" && (long)f.Fields["CharId"]! ==sent.March.Id).ToList();
        var rages=fights.Select(f=>D(D(f.Fields,"FightInfo"),"Rage")).ToList();
        Check(rages.Count>0 && rages.All(r=>(long)r["Max"]! ==1000) && rages.Any(r=>(long)r["Cur"]!>0),"square-fight-ntf-rage-cur-and-skill-rage-max");
        var npcFights=frames.Where(f=>f.Name=="ApiSquareFightNtf" && (long)f.Fields["CharId"]! ==target.Id).Select(f=>D(D(f.Fields,"FightInfo"),"Rage")).ToList();
        Check(npcFights.Count>0 && npcFights.All(r=>(long)r["Max"]! ==1500),"barbarian-rage-max-1500");
        // battle report
        var reportMail=mail.Page(1,"Report",0,50).Mails.Single(m=>m.Id==done.ReportMailId);
        var body=(byte[])protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",mailWire.Entity(reportMail)))["Body"]!;
        var content=JsonNode.Parse(Encoding.UTF8.GetString(body))!.AsObject();
        var atk=content["Attacks"]!.AsObject().Single().Value!.AsObject();
        Check(atk["Damage"]!["Healing"]!.GetValue<long>()==done.Skills!.P.Healed && atk["Kill"]!["Healing"]!.GetValue<long>()==done.Skills.E.Healed,"report-healing-numbers-both-sides");
        var hss=content["SelfChar"]!["HSS"]!.AsArray();
        Check(hss.Count==(heroDoc["Skills"] as JsonArray)!.Count && hss.All(h=>h!["SkillId"]!.GetValue<long>()>0 && h["SkillLevel"]!.GetValue<long>()>=1) &&
              hss.Any(h=>h!["SkillId"]!.GetValue<long>()==33),"report-selfchar-hss-skill-icons");
        Check(atk["CIdt"]!["HSS"]!.AsArray().Single()!["SkillId"]!.GetValue<int>()==10,"report-barbarian-hss-class-10");

        // ---- H. PvP city battle with skills (char 1 -> char 2): casts on the attacker side, report healing, units conserved
        {
            var s2=world.Open(new PostgresNativeGameStore(connection,2,2),Dispatcher(2,2));
            s2.EnterWorldMap();s1.UpdateView(View(castle2.X,castle2.Y));s2.UpdateView(View(castle2.X,castle2.Y));world.PumpOnce();Drain(protocol,s1);Drain(protocol,s2);
            Home(1);
            var pvp=service.Dispatch(account,1,new Dictionary<string,object?>
            {
                ["Heros"]=new List<object?>{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1}},
                ["Units"]=new List<object?>{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=100L}},["TargetId"]=castle2.CharId,["Offensive"]=true,
                ["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f}
            });
            Check(pvp.Success,"pvp-city-attack-dispatch code="+pvp.Code);
            time.Set(pvp.March!.LegEndMs);service.Advance();
            var pvpFrames=new List<Decoded>();
            LocalPvpBattle P()=>service.PvpBattlesOf(pvp.March.Id).Single();
            // Explicit test state (component check only): the attacker starts with 990 rage, so the first tick casts.
            Check(P().State=="fighting" && (int)Sql("SELECT count(*)::int FROM (SELECT 1 FROM local_pvp_battles WHERE id=$1 AND state='fighting') x",P().Id)! ==1,"pvp-battle-fighting");
            Sql("UPDATE local_pvp_battles SET atk=jsonb_set(atk,'{0,Skill}','{\"Rage\":990}'::jsonb,true) WHERE id=$1",P().Id);
            for(var i=0;i<700 && P().State=="fighting";i++){time.Set(P().NextTickMs);service.Advance();world.PumpOnce();pvpFrames.AddRange(Drain(protocol,s1));}
            var pb=P();
            var me=pb.Atk.Single();
            Check(pb.State is "won" or "lost" or "retreated" && me.Skill is not null && pb.Def.All(s=>s.Skill is not null),$"pvp-skill-state-on-every-participant {pb.State} t={pb.Ticks}");
            Check(me.Skill!.Casts>=1 && me.Skill.LastSkill==own.Active!.Id,$"pvp-attacker-casts-from-preset-rage casts={me.Skill!.Casts} ticks={pb.Ticks} last={me.Skill.LastSkill}");
            Check(me.Start.Values.Sum()==me.Units.Values.Sum()+me.Wounded.Values.Sum()+me.Dead.Values.Sum() &&
                  pb.Def.All(s=>s.Start.Values.Sum()==s.Units.Values.Sum()+s.Wounded.Values.Sum()+s.Dead.Values.Sum()),"pvp-units-conserved-with-skills");
            Check(pvpFrames.Any(f=>f.Name=="ApiAttackNtf" && List(f.Fields,"CastSkills").Any(c=>(int)c["Skill"]! ==33)),"pvp-attack-ntf-cast-skills");
            var report=service.PvpReportJson(pb,1);
            var pa=report["Attacks"]!.AsObject().Single().Value!.AsObject();
            Check(pa["Damage"]!["Healing"]!.GetValue<long>()==(me.Skill.Healed) && pa["Kill"]!["Healing"] is JsonValue,"pvp-report-healing-numbers");
            Home(1);
        }
        service.Dispose();
        Console.WriteLine($"SKILLS_CHECKS_PASSED {_passed}");
    }
    private static IReadOnlyDictionary<string,object?> D(IReadOnlyDictionary<string,object?> f,string k)=>(IReadOnlyDictionary<string,object?>)f[k]!;
    private static List<IReadOnlyDictionary<string,object?>> List(IReadOnlyDictionary<string,object?> f,string k)=>
        f.GetValueOrDefault(k) is System.Collections.IEnumerable e?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
    private static VersionedProtocolAdapter.GatewayFrame View(double x,double y)=>new(1004,"ApiUpdateViewReq",
        new Dictionary<string,object?>{["Pos"]=new Dictionary<string,object?>{["X"]=(float)x,["Y"]=(float)y},["Level"]=1});
    private static List<Decoded> Decode(VersionedProtocolAdapter protocol,byte[] bytes)
    {
        var list=new List<Decoded>();
        for(var offset=0;offset<bytes.Length;)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame");
            list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
        }
        return list;
    }
    private static List<Decoded> Drain(VersionedProtocolAdapter protocol,WorldMapSession session)
    {
        var list=new List<Decoded>();
        while(session.Outbox.TryRead(out var bytes))list.AddRange(Decode(protocol,bytes));
        return list;
    }
}
