using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;
using Rok.HospitalUpgradeV264;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.Progression;
using Rok.ProtocolInputs;

public static class BuildingSpeedupComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Current=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Current;}
    public static void PrepareNative(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var catalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var codec=NativeItemDocumentCodec.FromRecoveredSchema(input,catalog,retained);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),codec,retained,catalog,recovered.CityUpgrades,recovered.Input)
            ??throw new InvalidDataException("Configured original speedup rules required");
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        using(var active=new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid()",db,tx))
            if((long)active.ExecuteScalar()! !=0)throw new InvalidOperationException("Fixture requires an unused native test clone");
        speedups.Inventory.Initialize(db,tx);
        var result=speedups.GrantTestItems(db,tx,2,2,"explicit-native-speedup-test-items",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        tx.Commit();
        Console.WriteLine(JsonSerializer.Serialize(new{fixturePrepared=true,earnedReward=false,nativeClientAccepted=false,
            items=new[]{new{Id=34,Cnt=2},new{Id=61,Cnt=3},new{Id=62,Cnt=2}},result.Revision,result.ItemEventId}));
    }
    public static void Run(string baseline,string feature,VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
    {
        var checks=0;void Check(bool value,string why){if(!value)throw new InvalidDataException(why);checks++;}
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var catalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var codec=NativeItemDocumentCodec.FromRecoveredSchema(input,catalog,retained);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),codec,retained,catalog,recovered.CityUpgrades,recovered.Input)
            ??throw new InvalidDataException("Configured original speedup rules required");
        var hero=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        using var progression=new NativeHeroXpTransactionStore(connection,hero,codec,catalog);
        progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        string Snapshot()=> (string)Sql("""
            SELECT jsonb_build_object(
              'state',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,item_id) FROM native_item_state t),
              'inventory',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id) FROM native_item_inventory t),
              'operations',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,revision) FROM native_item_operations t),
              'events',(SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM native_item_outbox t),
              'continuations',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,revision) FROM native_item_continuations t),
              'buildings',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,id) FROM buildings t),
              'jobs',(SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM native_city_upgrade_v286_jobs t),
              'notifications',(SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM native_city_upgrade_v286_outbox t),
              'power',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id) FROM native_power_v105_state t),
              'powerEvents',(SELECT jsonb_agg(to_jsonb(t) ORDER BY job_id) FROM native_city_upgrade_v286_power_events t),
              'resources',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,kind) FROM resources t),
              'actions',(SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM actions t)
            )::text
            """)!;
        Check(new Rok.GameRules.NativeBuildingSpeedupRules(catalog).Items.Count==24,"24 exact original basic item effects");
        var original=progression.ReadBootstrap(2,2);Check(original.Inventory.Revision==6,"Exact retained starting inventory");
        void RejectOrphanNotification(string label)
        {
            var untouched=Snapshot();
            using var tx=db.BeginTransaction();
            speedups.InitializeCity(db,tx);
            SqlIn(tx,"INSERT INTO native_city_upgrade_v286_outbox(job_id,character_id,kind,payload,created_ms) SELECT id,character_id,'speedup:00000000000000000000000000000000','{}'::jsonb,0 FROM native_city_upgrade_v286_jobs WHERE character_id=2 ORDER BY id LIMIT 1");
            try{speedups.Inventory.Verify(db,tx,2,2);throw new Exception("Orphan notification admitted: "+label);}
            catch(InvalidDataException e) when(e.Message=="Unlinked speedup notifications present"){checks++;}
            tx.Rollback();Check(Snapshot()==untouched,"Orphan injection rollback: "+label);
        }
        RejectOrphanNotification("empty continuation journal");
        var clock=new Clock();
        using(var tx=db.BeginTransaction())
        {
            var grant=speedups.GrantTestItems(db,tx,2,2,"component-speedup-fixture",clock.Current.ToUnixTimeMilliseconds());
            Check(grant.Revision==7,"Test allocation advances original inventory");
            tx.Commit();
        }
        RejectOrphanNotification("fixture-only continuation journal");
        var boot=progression.ReadBootstrap(2,2);
        Check(boot.Inventory.Items.Single(i=>i.Id==61).Count==3,"Bootstrap uses authoritative new inventory");
        var page=progression.ReadDeliveryAfter(2,2,original.Cursor);
        Check(page.Events.Count==1 && page.Events[0].Items!.Items.Count==3 && page.Events[0].Hero is null,"Shared item-only delivery");
        Check(progression.ReadDeliveryAfter(2,2,page.After).Events.Count==0,"Delivered cursor does not replay");
        try{progression.RequireWritableProgression();throw new Exception("Old XP write opened");}catch(NativeRetainedHistoryUnavailableException){checks++;}
        try{progression.ReadDeliveryAfter(2,2,new(0,original.Cursor.Hero));throw new Exception("Historical replay opened");}catch(NativeRetainedHistoryUnavailableException){checks++;}
        using(var tx=db.BeginTransaction())
        {
            SqlIn(tx,"SET LOCAL timezone='UTC'");speedups.Inventory.Initialize(db,tx);tx.Commit();
            checks++;
        }
        var beforeGrant=Snapshot();
        try{using var tx=db.BeginTransaction();speedups.GrantTestItems(db,tx,2,2,"second-fixture",clock.Current.ToUnixTimeMilliseconds());tx.Commit();throw new Exception("Fixture repeated");}catch(InvalidDataException){checks++;}
        Check(Snapshot()==beforeGrant,"Rejected fixture rolls back every changed row");
        Sql("UPDATE resources SET amount=50000 WHERE character_id=2 AND kind IN ('food','wood')"); // Disposable component fixture only.
        using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,feature,recovered);
        power.Initialize(new[]{(1L,1L),(2L,2L)});
        using var construction=new ConstructionStore(connection,recovered.Construction,power.ObserveConstruction,clock);
        using var hospitals=new HospitalUpgradeStore(connection,recovered.BaseConstruction with{AdmittedTypes=[14]},power.ObserveHospitalUpgrade,clock);
        using var cities=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups);
        // Real building APIs in component time only. Native tests use real time.
        var hospital=construction.Begin(2,2,14,-12,-10,false,false);
        Check(hospital.Success,"Prepare sourced Hospital1");
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(hospital.Job!.Due);Check(construction.AdvanceDue()==1,"Hospital prerequisite");
        foreach(var level in new[]{2,3,4})
        {
            var upgrade=cities.Begin(2,2,hospital.Job.Building,false,false);Check(upgrade.Success && upgrade.Job!.ToLevel==level,"Prepare real Hospital dependency");
            if(level==3)CheckOverflow(upgrade.Job!);
            else {clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(upgrade.Job!.Due);Check(cities.AdvanceDue()==1,"Dependency completion in component clock");}
        }
        var wall=cities.Begin(2,2,"local-city-wall",false,false);
        Check(wall.Success && wall.Job!.Duration==600000,"Original ten-minute Wall4");
        var protocol=new VersionedProtocolAdapter(input);
        using var actor=new PostgresNativeGameStore(connection,2,2,rules:NativeBasisRules.Load(baseline));
        var wire=new NativeBuildingSpeedupWire(protocol,cities);
        VersionedProtocolAdapter.GatewayFrame Request(Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame("ApiSpeedupReq",fields);
            Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length,"Original API102 roundtrip");
            return frame!;
        }
        Dictionary<string,object?> Single(int id,long count)=>new(){["Type"]=1,["Target"]="local-city-wall",["ItemId"]=id,["ItemCnt"]=count};
        var invalid=wire.Execute(Request(Single(61,0)),actor,Guid.NewGuid().ToString("N"));
        Check(invalid.Denial is not null,"Zero count rejected through native parser");
        var initial=Snapshot();
        var key=Guid.NewGuid().ToString("N");
        try{cities.Speedup(1,2,"local-city-wall",key,[(61,1)]);throw new Exception("Foreign accepted");}catch(UnauthorizedAccessException){checks++;}
        Check(!cities.Speedup(2,2,"not-owned",key,[(61,1)]).Success,"Missing target refused");
        Check(!cities.Speedup(2,2,"local-city-wall",key,[(61,4)]).Success,"Insufficient stock refused");
        Check(!cities.Speedup(2,2,"local-city-wall",key,[(61,1),(61,1)]).Success,"Duplicate item IDs refused");
        Check(!cities.Speedup(2,2,"local-city-wall",key,[(62,long.MaxValue)]).Success,"Overflowing item effect refused");
        Check(Snapshot()==initial,"All denied actions preserve inventory/target/outbox");
        try{cities.Speedup(2,2,"local-city-wall",key,[(61,1)],()=>throw new InvalidOperationException("rollback-speedup"));throw new Exception("Fault committed");}
        catch(InvalidOperationException e) when(e.Message=="rollback-speedup"){checks++;}
        Check(Snapshot()==initial,"Injected precommit failure rolls back item and time atomically");
        var used=wire.Execute(Request(Single(61,1)),actor,key).Result!;
        Check(used.Success && used.Job!.Due==wall.Job!.Due && used.Job.Deadline==wall.Job.Due-60000 && used.Job.Duration==600000,"Original duration retained; sourced 60 seconds removed");
        var afterUse=Snapshot();
        void RejectTamper(string sql,string label)
        {
            using var tx=db.BeginTransaction();
            speedups.Inventory.Verify(db,tx,2,2); // Prime one completed pass.
            SqlIn(tx,sql);
            try{speedups.Inventory.Verify(db,tx,2,2);throw new Exception("Tamper accepted: "+label);}catch(InvalidDataException){checks++;}
            tx.Rollback();Check(Snapshot()==afterUse,"Tamper rollback: "+label);
        }
        RejectTamper("UPDATE buildings SET x=x+1 WHERE character_id=2 AND id='local-city-wall'","pending position");
        RejectTamper("UPDATE buildings SET native_schema=1 WHERE character_id=2 AND id='local-city-wall'","pending realm");
        RejectTamper("UPDATE native_city_upgrade_v286_jobs SET state='completed',completed_ms=due_ms WHERE character_id=2 AND state='upgrading'","forged completion");
        RejectTamper("UPDATE native_city_upgrade_v286_outbox SET payload=jsonb_set(payload,'{EffectiveDue}','0') WHERE character_id=2 AND kind LIKE 'speedup:%'","notification payload");
        RejectTamper("UPDATE native_item_continuations SET command=jsonb_set(command,'{Terms,ReductionMs}','1') WHERE character_id=2 AND command->>'Kind'='original-building-speedup'","captured effect");
        Check(cities.Speedup(2,2,"local-city-wall",key,[(61,1)]).Replayed && Snapshot()==afterUse,"Internal command replay changes no rows");
        try{cities.Speedup(2,2,"local-city-wall",key,[(61,2)]);throw new Exception("Conflicting replay accepted");}catch(NativeItemOperationConflictException){checks++;}
        var second=cities.Speedup(2,2,"local-city-wall",Guid.NewGuid().ToString("N"),[(61,1)]);
        Check(second.Success && second.Job!.Deadline==wall.Job!.Due-120000,"Identical new API intent consumes another item");
        var batchFields=Single(0,0);batchFields["Items"]=new[]{new Dictionary<string,object?>{["ItemId"]=34,["ItemCnt"]=1L},new Dictionary<string,object?>{["ItemId"]=61,["ItemCnt"]=1L}};
        var batch=wire.Execute(Request(batchFields),actor,Guid.NewGuid().ToString("N")).Result!;
        Check(batch.Success && batch.Job!.Deadline==wall.Job!.Due-240000,"Mixed generic/building batch effects");
        var inventory=progression.ReadBootstrap(2,2).Inventory;
        Check(inventory.Items.Single(i=>i.Id==61).Count==0 && inventory.Items.Single(i=>i.Id==34).Count==1,"Exact joint item consumption");
        var delivered=progression.ReadDeliveryAfter(2,2,boot.Cursor);
        Check(delivered.Events.Count==3 && delivered.After.Item==batch.ItemEventId,"Validated native absolute events in order");
        using(var tx=db.BeginTransaction())
        {
            SqlIn(tx,"UPDATE native_item_state SET item_count=99,message=jsonb_set(message,'{Cnt}','99') WHERE character_id=2 AND item_id=61");
            try{speedups.Inventory.Verify(db,tx,2,2);throw new Exception("Tamper accepted");}catch(InvalidDataException){checks++;}
            tx.Rollback();
        }
        var concurrent=Enumerable.Range(0,8).Select(_=>Task.Run(()=>cities.Speedup(2,2,"local-city-wall",Guid.NewGuid().ToString("N"),[(34,1)]))).ToArray();
        Task.WaitAll(concurrent);
        Check(concurrent.Count(t=>t.Result.Success)==1,"Concurrent requests serialize and spend last item once");
        Check(progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==34).Count==0,"Concurrent inventory never negative");
        var effective=concurrent.Single(t=>t.Result.Success).Result.Job!.Deadline;
        using(var reopened=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups))
        {
            Check(reopened.Delivery(2,2,0,true).Jobs.Last(j=>j.Building=="local-city-wall").Deadline==effective,"Reopen preserves effective deadline");
            clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(effective-1);Check(reopened.AdvanceDue()==0,"No early shortened completion");
            clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(effective);Check(reopened.AdvanceDue()==1 && reopened.AdvanceDue()==0,"Shortened task completes exactly once");
        }
        Check(progression.ReadBootstrap(2,2).Inventory.Revision==11,"Completed target still validates inventory continuation");
        var hall=cities.Begin(2,2,"1",false,false);
        Check(hall.Success && hall.Job!.ToLevel==5,"Prepare sourced Hall5 finishing target");
        // Shop purchases: actual Gems/items use the shared continuation
        // transaction. Gem allocations below are disposable component fixtures.
        var purchaseWire=new NativeItemPurchaseWire(protocol,cities);
        VersionedProtocolAdapter.GatewayFrame BuyRequest(int id,long count,bool expire=false)
        {
            var f=new Dictionary<string,object?>{["Id"]=id,["Cnt"]=count};
            if(expire)f["Expire"]=0L;
            var bytes=protocol.Frame("ApiItemBuyReq",f);
            Check(protocol.TryDecodeFrame(bytes,out var decoded,out var length) && length==bytes.Length,"Original API101 roundtrip");
            return decoded!;
        }
        void ExpectPurchaseFailure(string key,string label)
        {
            var before=Snapshot();
            using var tx=db.BeginTransaction();
            SqlIn(tx,"INSERT INTO actions(character_id,kind,detail) VALUES(2,'"+NativeBuildingSpeedups.PurchaseAuditKind+"','"+key+"')");
            try{speedups.Inventory.Verify(db,tx,2,2);throw new Exception("Orphan purchase audit accepted");}
            catch(InvalidDataException){checks++;}
            tx.Rollback();Check(Snapshot()==before,label);
        }
        ExpectPurchaseFailure("orphan-before-any-purchase","Zero-purchase orphan audit rollback");
        Sql("UPDATE resources SET amount=3 WHERE character_id=2 AND kind='gems'");
        var purchaseStart=Snapshot();var purchaseKey=Guid.NewGuid().ToString("N");
        Check(!cities.BuyItem(2,2,61,1,purchaseKey).Success,"Building-only item has no original shop row");
        Check(cities.BuyItem(2,2,34,2,purchaseKey) is {Success:false,Reason:"insufficient-gems"},"Multiple purchase checks the full six-gem price");
        Check(!cities.BuyItem(2,2,35,1,purchaseKey).Success,"Insufficient gems refuse original 40-gem price");
        var missingGems=purchaseWire.Execute(BuyRequest(35,1),actor,purchaseKey);
        Check(missingGems.Result is {Success:false,Reason:"insufficient-gems"} && missingGems.Denial is not null,
            "Wire exposes the committed wallet shortage without a successful purchase");
        Check(protocol.TryDecodeFrame(missingGems.Denial!,out var missingGemsAck,out var missingGemsLength) &&
            missingGemsLength==missingGems.Denial!.Length && missingGemsAck!.ApiId==1,
            "Original shortage is a complete CommAck frame");
        using(var errorJson=JsonDocument.Parse(JsonSerializer.Serialize(missingGemsAck!.Fields)))
            Check(errorJson.RootElement.GetProperty("Api").GetInt32()==101 &&
                errorJson.RootElement.GetProperty("Code").GetInt32()==110,
                "Original API101 callback receives schema-bound GsResNotEnough 110");
        Check(Snapshot()==purchaseStart,"Original shortage response adds no debit, item, event or audit");
        var unsupportedBuy=purchaseWire.Execute(BuyRequest(61,1),actor,purchaseKey);
        Check(protocol.TryDecodeFrame(unsupportedBuy.Denial!,out var unsupportedAck,out _),"Unsupported-item denial decodes");
        using(var errorJson=JsonDocument.Parse(JsonSerializer.Serialize(unsupportedAck!.Fields)))
            Check(errorJson.RootElement.GetProperty("Api").GetInt32()==101 &&
                errorJson.RootElement.GetProperty("Code").GetInt32()==8,
                "Unsupported shop row remains local admission; not relabeled as missing gems");
        Check(purchaseWire.Execute(BuyRequest(34,0),actor,purchaseKey).Denial is not null,"Malformed zero count rejected");
        Check(purchaseWire.Execute(BuyRequest(34,1,true),actor,purchaseKey).Denial is not null,"Unverified Expire field rejected");
        var knownBuy=BuyRequest(34,1);
        Check(purchaseWire.Execute(knownBuy with{PayloadFullyKnown=false},actor,purchaseKey).Denial is not null,"Unknown API101 fields rejected");
        Check(purchaseWire.Execute(knownBuy with{PayloadHasDuplicateScalars=true},actor,purchaseKey).Denial is not null,"Duplicate API101 scalars rejected");
        try{cities.BuyItem(1,2,34,1,purchaseKey);throw new Exception("Foreign purchase admitted");}catch(UnauthorizedAccessException){checks++;}
        Check(Snapshot()==purchaseStart,"Denied purchases preserve all item/payment/audit/target rows");
        try{cities.BuyItem(2,2,34,1,purchaseKey,afterPayment:()=>throw new InvalidOperationException("purchase-payment-fault"));throw new Exception("Payment fault committed");}
        catch(InvalidOperationException e) when(e.Message=="purchase-payment-fault"){checks++;}
        Check(Snapshot()==purchaseStart,"Failure after gem debit rolls back debit, item, inventory and outboxes");
        try{cities.BuyItem(2,2,34,1,purchaseKey,beforeCommit:()=>throw new InvalidOperationException("purchase-commit-fault"));throw new Exception("Purchase fault committed");}
        catch(InvalidOperationException e) when(e.Message=="purchase-commit-fault"){checks++;}
        Check(Snapshot()==purchaseStart,"Precommit fault rolls back payment audit as well");
        // Create an actual old-policy command, then validate/use/replay it under r2.
        using var configDoc=JsonDocument.Parse(File.ReadAllBytes(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS")!));
        var legacyPolicy=configDoc.RootElement.GetProperty("nativeItemPurchases").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.Clone());
        legacyPolicy["revision"]=JsonSerializer.SerializeToElement(NativeShopPurchaseRules.LegacyRevision);
        legacyPolicy["route"]=JsonSerializer.SerializeToElement("original-buy-and-use-single-item");
        var legacyRules=new NativeShopPurchaseRules(JsonSerializer.SerializeToElement(legacyPolicy),recovered.Input);
        var legacySpeedups=new NativeBuildingSpeedups(codec,retained,catalog,recovered.CityUpgrades,legacyRules);
        using var legacyCities=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,legacySpeedups);
        Check(legacyCities.BuyItem(2,2,34,2,purchaseKey) is {Success:false,Reason:"unverified-purchase-quantity"} && Snapshot()==purchaseStart,"Old policy still refuses quantities above one");
        var bought=new NativeItemPurchaseWire(protocol,legacyCities).Execute(knownBuy,actor,purchaseKey).Result!;
        Check(bought.Success && bought.Gems==0 && progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==34).Count==1,"Original 3-gem purchase grants one authoritative item");
        var purchasedUse=cities.Speedup(2,2,"1",Guid.NewGuid().ToString("N"),[(34,1)]);
        Check(purchasedUse.Success && purchasedUse.Job!.Deadline==hall.Job!.Due-60000,"Purchased item uses existing native building action");
        var consumedPurchase=Snapshot();
        Check(cities.BuyItem(2,2,34,1,purchaseKey).Replayed && Snapshot()==consumedPurchase,"Internal purchase replay after consumption gives no additional item/cost");
        try{cities.BuyItem(2,2,35,1,purchaseKey);throw new Exception("Changed purchase replay admitted");}catch(NativeItemOperationConflictException){checks++;}
        try{cities.Speedup(2,2,"1",purchaseKey,[(34,1)]);throw new Exception("Purchase key used as speedup");}catch(NativeItemOperationConflictException){checks++;}
        try{cities.BuyItem(2,2,34,1,key);throw new Exception("Speedup key used as purchase");}catch(NativeItemOperationConflictException){checks++;}
        Check(Snapshot()==consumedPurchase,"Cross-kind replay conflicts preserve every row");
        using(var tx=db.BeginTransaction())
        {
            SqlIn(tx,"DELETE FROM actions WHERE character_id=2 AND kind='"+NativeBuildingSpeedups.PurchaseAuditKind+"'");
            try{speedups.Inventory.Verify(db,tx,2,2);throw new Exception("Missing payment audit admitted");}catch(InvalidDataException){checks++;}
            tx.Rollback();
        }
        ExpectPurchaseFailure("orphan-after-purchase","Nonempty-purchase orphan audit rollback");
        Check(Snapshot()==consumedPurchase,"Audit tamper rollback preserves prior purchase");
        Sql("UPDATE resources SET amount=3 WHERE character_id=2 AND kind='gems'"); // Explicit last-balance fixture.
        var buys=Enumerable.Range(0,8).Select(_=>Task.Run(()=>cities.BuyItem(2,2,34,1,Guid.NewGuid().ToString("N")))).ToArray();
        Task.WaitAll(buys);
        Check(buys.Count(t=>t.Result.Success)==1 && (long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind='gems'")! ==0,"Concurrent purchases spend last 3 gems once");
        Check(progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==34).Count==1,"Concurrent purchase cannot duplicate inventory");
        Sql("UPDATE resources SET amount=9 WHERE character_id=2 AND kind='gems'"); // Simulated external balance change; not an earned reward.
        Check(progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==34).Count==1,"Historical purchase permits later unrelated gem changes");
        var laterKey=Guid.NewGuid().ToString("N");var later=cities.BuyItem(2,2,34,1,laterKey);
        Check(later.Success && later.Gems==6,"Next purchase validates current wallet independently");
        var afterLater=Snapshot();
        Check(!cities.Speedup(2,2,"not-owned",Guid.NewGuid().ToString("N"),[(34,1)]).Success && Snapshot()==afterLater,"Failed follow-up use retains paid-for item");
        using(var reopened=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups))
            Check(reopened.BuyItem(2,2,34,1,laterKey).Replayed && Snapshot()==afterLater,"Purchase receipt and inventory survive reopen");
        Check(protocol.TryDecodeFrame(purchaseWire.Resources(6),out var gemFrame,out _) && gemFrame!.ApiId==121,"Native Gem resource notification uses API121");
        using(var gemJson=JsonDocument.Parse(JsonSerializer.Serialize(gemFrame!.Fields)))
            Check(gemJson.RootElement.GetProperty("Res")[0].GetProperty("Type").GetInt32()==5 && gemJson.RootElement.GetProperty("Res")[0].GetProperty("Value").GetInt64()==6,"Committed absolute Gems projected without unrelated resource changes");
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(cities.Delivery(2,2,0,true).Jobs.Single(j=>j.Id==hall.Job!.Id).Deadline-300000);
        var finishingBefore=Snapshot();var finishingKey=Guid.NewGuid().ToString("N");
        var powerBefore=(long)Sql("SELECT count(*) FROM native_city_upgrade_v286_power_events")!;
        try{cities.Speedup(2,2,"1",finishingKey,[(62,1)],()=>throw new InvalidOperationException("rollback-completion"));throw new Exception("Finish fault committed");}
        catch(InvalidOperationException e) when(e.Message=="rollback-completion"){checks++;}
        Check(Snapshot()==finishingBefore,"Finishing transaction rolls back items, building, power and both outboxes");
        var finishKeys=Enumerable.Range(0,8).Select(_=>Guid.NewGuid().ToString("N")).ToArray();
        var finishers=finishKeys.Select(k=>Task.Run(()=>cities.Speedup(2,2,"1",k,[(62,1)]))).ToArray();
        Task.WaitAll(finishers);
        Check(finishers.Count(t=>t.Result.Success)==1,"Concurrent exact-time requests complete and consume once");
        var winner=Array.FindIndex(finishers,t=>t.Result.Success);
        var finished=finishers[winner].Result;finishingKey=finishKeys[winner];
        Check(progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==62).Count==1,"Exactly one finishing item consumed");
        Check(finished.Success && finished.Job!.State=="completed" && finished.Job.Deadline==clock.Current.ToUnixTimeMilliseconds(),"Exact remaining time completes atomically");
        Check((long)Sql("SELECT count(*) FROM native_city_upgrade_v286_power_events")! ==powerBefore+1 && cities.AdvanceDue()==0,"One completion power event; no simulation duplicate");
        using(var reopened=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups))
            Check(reopened.Delivery(2,2,0,true).Jobs.Last(j=>j.Building=="1").State=="completed","Exact-time completion and history survive reopen");
        var finishedSnapshot=Snapshot();
        using(var tx=db.BeginTransaction())
        {
            SqlIn(tx,"UPDATE native_city_upgrade_v286_jobs SET completed_ms=completed_ms+1 WHERE id="+finished.Job!.Id);
            try{speedups.Inventory.Verify(db,tx,2,2);throw new Exception("Completion timestamp tamper admitted");}catch(InvalidDataException){checks++;}
            tx.Rollback();
        }
        Check(Snapshot()==finishedSnapshot,"Completion tamper rollback preserves every row");
        Check(cities.Speedup(2,2,"1",finishingKey,[(62,1)]).Replayed && Snapshot()==finishedSnapshot,"Completed command replay spends nothing");
        Check(!cities.Speedup(2,2,"1",Guid.NewGuid().ToString("N"),[(62,1)]).Success && Snapshot()==finishedSnapshot,"New intent against completed target spends nothing");

        // Cover every admitted shop row; the native gate separately records
        // which original UI item was actually bought and used.
        Sql("UPDATE resources SET amount=100000 WHERE character_id=2 AND kind='gems'"); // Explicit component fixture.
        var familyGems=100000L;
        foreach(var (itemId,price) in new[]{(34,3L),(35,40L),(36,120L),(37,300L),(38,600L),(39,1000L),(40,1500L),(41,4400L),(42,10000L),(43,40000L)})
        {
            var priorCount=progression.ReadBootstrap(2,2).Inventory.Items.SingleOrDefault(i=>i.Id==itemId)?.Count??0;
            var rowPurchase=purchaseWire.Execute(BuyRequest(itemId,1),actor,Guid.NewGuid().ToString("N")).Result!;
            familyGems-=price;
            Check(rowPurchase.Success && rowPurchase.Gems==familyGems &&
                progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==itemId).Count==priorCount+1,
                "Original shop family row price and item grant: "+itemId);
        }
        // Quantities use one shared payment/inventory transaction, never repeated single buys.
        Sql("UPDATE resources SET amount=120000 WHERE character_id=2 AND kind='gems'");
        var quantityGems=120000L;
        foreach(var (itemId,price) in new[]{(34,3L),(35,40L),(36,120L),(37,300L),(38,600L),(39,1000L),(40,1500L),(41,4400L),(42,10000L),(43,40000L)})
        {
            var priorCount=progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==itemId).Count;
            var rowPurchase=purchaseWire.Execute(BuyRequest(itemId,2),actor,Guid.NewGuid().ToString("N")).Result!;
            quantityGems-=2*price;
            Check(rowPurchase.Success && rowPurchase.Gems==quantityGems &&
                progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==itemId).Count==priorCount+2,
                "Original shop quantity total and absolute item grant: "+itemId);
        }
        var quantityBefore=Snapshot();
        Check(cities.BuyItem(2,2,34,0,Guid.NewGuid().ToString("N")) is {Success:false,Reason:"invalid-purchase-quantity"},"Zero quantity is refused by store");
        Check(cities.BuyItem(2,2,34,-1,Guid.NewGuid().ToString("N")) is {Success:false,Reason:"invalid-purchase-quantity"},"Negative quantity is refused by store");
        Check(cities.BuyItem(2,2,34,long.MaxValue,Guid.NewGuid().ToString("N")) is {Success:false,Reason:"purchase-total-overflow"},"Multiplication overflow is refused before spend");
        var missingQuantity=purchaseWire.Execute(BuyRequest(43,2),actor,Guid.NewGuid().ToString("N"));
        Check(missingQuantity.Result is {Success:false,Reason:"insufficient-gems"} && missingQuantity.Denial is not null,"Unaffordable multiple quantity is refused");
        Check(Snapshot()==quantityBefore,"Invalid, overflow and unaffordable quantities preserve every row");
        foreach(var afterDebit in new[]{true,false})
        {
            Action fault=()=>throw new InvalidOperationException("quantity-rollback");
            try{cities.BuyItem(2,2,34,7,Guid.NewGuid().ToString("N"),afterPayment:afterDebit?fault:null,beforeCommit:afterDebit?null:fault);throw new Exception("Multiple purchase fault committed");}
            catch(InvalidOperationException e) when(e.Message=="quantity-rollback"){checks++;}
            Check(Snapshot()==quantityBefore,"Multiple purchase fault rolls back wallet, items, journals and outbox");
        }
        var actualQuote=speedups.PurchaseQuote(34);
        void RejectPurchaseTerms(NativeShopQuote quote,long count,string expected)
        {
            var untouched=Snapshot();using var tx=db.BeginTransaction();
            var prior=speedups.Inventory.Verify(db,tx,2,2);
            var currentCount=(long)Sql("SELECT item_count FROM native_item_state WHERE character_id=2 AND item_id=34")!;
            var term=new NativeShopPurchaseTerms(101,quote,count,3*count,100,100-3*count);
            var command=speedups.Inventory.Command(2,2,Guid.NewGuid().ToString("N"),prior.Revision,clock.Current.ToUnixTimeMilliseconds(),NativeBuildingSpeedups.PurchaseKind,
                [new(34,currentCount,currentCount+count)],JsonSerializer.SerializeToElement(term));
            try
            {
                speedups.Inventory.Write(db,tx,command,()=>
                {
                    using var insert=new NpgsqlCommand("INSERT INTO actions(character_id,kind,detail,created_at) VALUES(2,$1,$2,$3)",db,tx);
                    insert.Parameters.AddWithValue(NativeBuildingSpeedups.PurchaseAuditKind);
                    insert.Parameters.AddWithValue(NativeBuildingSpeedups.PurchaseAudit(command));
                    insert.Parameters.AddWithValue(DateTimeOffset.FromUnixTimeMilliseconds(command.CommittedMs));insert.ExecuteNonQuery();
                });
                throw new Exception("Invalid purchase terms admitted");
            }
            catch(InvalidDataException e) when(e.Message==expected){checks++;}
            tx.Rollback();Check(Snapshot()==untouched,"Rejected purchase terms preserve complete state");
        }
        RejectPurchaseTerms(legacyRules.Get(34),2,"Exact versioned original purchase terms required");
        RejectPurchaseTerms(actualQuote with{PolicySha256=new string('0',64)},2,"Sourced purchase price, count or payment differs");
        RejectPurchaseTerms(actualQuote with{Revision="unknown"},2,"Unknown purchase revision");
        Sql("UPDATE resources SET amount=6 WHERE character_id=2 AND kind='gems'");
        var concurrentBefore=progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==34).Count;
        var quantityKeys=Enumerable.Range(0,8).Select(_=>Guid.NewGuid().ToString("N")).ToArray();
        var quantityBuys=quantityKeys.Select(k=>Task.Run(()=>cities.BuyItem(2,2,34,2,k))).ToArray();
        Task.WaitAll(quantityBuys);
        Check(quantityBuys.Count(t=>t.Result.Success)==1 && quantityBuys.Count(t=>t.Result.Reason=="insufficient-gems")==7,
            "Eight concurrent quantity-two buys spend the last six gems exactly once");
        Check((long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind='gems'")! ==0 &&
            progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==34).Count==concurrentBefore+2,"Concurrent quantity grant and wallet remain consistent");
        var quantityWinner=quantityKeys[Array.FindIndex(quantityBuys,t=>t.Result.Success)];var quantityCommitted=Snapshot();
        try{cities.BuyItem(2,2,34,1,quantityWinner);throw new Exception("Changed quantity replay admitted");}catch(NativeItemOperationConflictException){checks++;}
        using(var reopened=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups))
            Check(reopened.BuyItem(2,2,34,2,quantityWinner).Replayed && reopened.BuyItem(2,2,34,1,purchaseKey).Replayed && Snapshot()==quantityCommitted,
                "Mixed legacy and quantity history reopens and replays without any debit or grant");
        Sql("UPDATE resources SET amount=70000 WHERE character_id=2 AND kind='gems'");
        var largeBefore=progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==34).Count;
        Check(cities.BuyItem(2,2,34,9999,Guid.NewGuid().ToString("N")) is {Success:true,Gems:40003},"Input-field quantity 9999 uses exact price");
        Check(cities.BuyItem(2,2,34,10000,Guid.NewGuid().ToString("N")) is {Success:true,Gems:10003} &&
            progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==34).Count==largeBefore+19999,"No invented 9999 server cap for original plus-button route");
        // Reach the count boundary through valid purchases, not forged journal/state rows.
        var huge=long.MaxValue/3;
        for(var n=0;n<2;n++)
        {
            Sql("UPDATE resources SET amount=$1 WHERE character_id=2 AND kind='gems'",long.MaxValue);
            Check(cities.BuyItem(2,2,34,huge,Guid.NewGuid().ToString("N")) is {Success:true,Gems:1},"Largest representable three-gem total retains exact int64 arithmetic");
        }
        Sql("UPDATE resources SET amount=$1 WHERE character_id=2 AND kind='gems'",long.MaxValue);
        var atBoundary=Snapshot();
        Check(cities.BuyItem(2,2,34,huge,Guid.NewGuid().ToString("N")) is {Success:false,Reason:"item-count-overflow"} && Snapshot()==atBoundary,
            "Item count overflow after valid purchases is refused before every mutation");
        using(var tx=db.BeginTransaction()){speedups.Inventory.Verify(db,tx,1,1);speedups.Inventory.Verify(db,tx,2,2);tx.Commit();}

        // Resource packs extend this existing component gate. All clock/balance
        // fixtures below belong exclusively to the guarded disposable clone.
        var resourceWire=new NativeResourceItemWire(protocol,cities);
        var resourceRules=new NativeResourceItemRules(configDoc.RootElement.GetProperty("nativeResourceItems"),recovered.Input);
        Check(resourceRules.Quotes.Count==24,"All 24 sourced fixed resource packs admitted");
        string ResourceKey()=>Guid.NewGuid().ToString("N");
        long ResourceBalance(int type)=>(long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind=$1",NativeResourceItemRules.ResourceKind(type))!;
        VersionedProtocolAdapter.GatewayFrame ResourceRequest(int api,params (int Id,long Count)[] items)
        {
            var fields=api==100?new Dictionary<string,object?>{["Id"]=items[0].Id,["Cnt"]=items[0].Count}:
                new Dictionary<string,object?>{["Items"]=items.Select(i=>(object)new Dictionary<string,object?>{
                    ["ItemId"]=i.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),["ItemCnt"]=i.Count}).ToArray()};
            var bytes=protocol.Frame(api==100?"ApiUseItemReq":"ApiBatchUseResourceItemsReq",fields);
            Check(protocol.TryDecodeFrame(bytes,out var f,out var usedBytes) && usedBytes==bytes.Length && f!.ApiId==api,"Original resource API roundtrip "+api);
            return f!;
        }
        Sql("UPDATE resources SET amount=100000 WHERE character_id=2 AND kind='gems'");
        var resourceStart=Enumerable.Range(1,4).ToDictionary(t=>t,ResourceBalance);
        var resourcePrice=100000L;
        var values=new long[]{10000,50000,150000,500000,1500000,5000000,
            10000,50000,150000,500000,1500000,5000000,7500,37500,112500,375000,1125000,3750000,
            3000,15000,50000,200000,600000,2000000};
        var prices=new long[]{25,110,275,825,2300,7000};
        for(var id=1;id<=24;id++)
        {
            var q=resourceRules.Get(id);
            Check(q.UnitValue==values[id-1] && q.ResourceType==(id-1)/6+1 && q.MinCityLevel==(id>=19?10:id>=13?4:1),
                "Original effect and level "+id);
            var buy=cities.BuyItem(2,2,id,2,ResourceKey());resourcePrice-=prices[(id-1)%6]*2;
            Check(buy is {Success:true} && buy.Gems==resourcePrice &&
                progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==id).Count==2,"Original resource shop price and quantity "+id);
        }
        Check(resourcePrice==15720,"Complete resource family two each costs exactly 84280 gems");
        var deniedResource=Snapshot();
        foreach(var id in Enumerable.Range(19,6))
            Check(cities.UseResourceItems(2,2,100,[(id,1)],ResourceKey()) is {Success:false,Reason:"resource-city-level-required"},"Gold use requires actual Hall10: "+id);
        using(var tx=db.BeginTransaction())
        {
            var prior=speedups.Inventory.Verify(db,tx,2,2);
            var fabricatedTerms=new NativeResourceUseTerms(100,10,[new(resourceRules.Get(19),1)],
                [new(4,resourceStart[4],resourceStart[4]+3000)]);
            var fabricated=speedups.Inventory.Command(2,2,ResourceKey(),prior.Revision,clock.Current.ToUnixTimeMilliseconds(),
                NativeBuildingSpeedups.ResourceUseKind,[new(19,2,1)],JsonSerializer.SerializeToElement(fabricatedTerms));
            try
            {
                speedups.Inventory.Write(db,tx,fabricated,()=>
                {
                    using var audit=new NpgsqlCommand("INSERT INTO actions(character_id,kind,detail,created_at) VALUES(2,$1,$2,$3)",db,tx);
                    audit.Parameters.AddWithValue(NativeBuildingSpeedups.ResourceUseAuditKind);
                    audit.Parameters.AddWithValue(NativeBuildingSpeedups.ResourceUseAudit(fabricated));
                    audit.Parameters.AddWithValue(DateTimeOffset.FromUnixTimeMilliseconds(fabricated.CommittedMs));audit.ExecuteNonQuery();
                });
                throw new Exception("Fabricated Hall10 history admitted");
            }
            catch(InvalidDataException e) when(e.Message=="Resource city level has no completed source chain"){checks++;}
            tx.Rollback();
        }
        Check(Snapshot()==deniedResource,"Independent verifier rejects invented Hall10 even with matching item/audit hashes");
        Check(!cities.UseResourceItems(2,2,7993,[(1,1),(19,1)],ResourceKey()).Success && Snapshot()==deniedResource,
            "Batch with unmet final Gold prerequisite has no partial food credit");
        Check(!cities.UseResourceItems(2,2,7993,[(1,1),(7,3)],ResourceKey()).Success && Snapshot()==deniedResource,
            "Batch with insufficient final item is atomic");
        Check(!cities.UseResourceItems(2,2,7993,[(1,1),(1,1)],ResourceKey()).Success &&
            !cities.UseResourceItems(2,2,100,[(1,1),(7,1)],ResourceKey()).Success &&
            !cities.UseResourceItems(2,2,100,[(34,1)],ResourceKey()).Success,"Duplicate IDs, multi-item API100 and nonresource effects denied");
        try{cities.UseResourceItems(1,2,100,[(1,1)],ResourceKey());throw new Exception("Foreign resource use admitted");}
        catch(UnauthorizedAccessException){checks++;}
        Check(Snapshot()==deniedResource,"All resource denials preserve balances, stock and journals");
        var singleResource=ResourceRequest(100,(1,1));
        foreach(var malformed in new[]{singleResource with{PayloadFullyKnown=false},singleResource with{PayloadHasDuplicateScalars=true},
            ResourceRequest(100,(1,0)),ResourceRequest(7993,(1,1),(1,1))})
            Check(resourceWire.Execute(malformed,actor,ResourceKey()).Denial is not null,"Strict resource parser refuses malformed native request");
        var resourceBatchFields=new Dictionary<string,object?>{["Items"]=new object[]{new Dictionary<string,object?>{["ItemId"]="1",["ItemCnt"]=1L,["Type"]=1}}};
        var choiceBytes=protocol.Frame("ApiBatchUseResourceItemsReq",resourceBatchFields);
        Check(protocol.TryDecodeFrame(choiceBytes,out var choiceFrame,out _) &&
            resourceWire.Execute(choiceFrame!,actor,ResourceKey()).Denial is not null,"Choice-box Type field cannot enter fixed pack route");
        var creditKey=ResourceKey();
        try{cities.UseResourceItems(2,2,7993,[(1,1),(7,1)],creditKey,afterCredit:()=>throw new InvalidOperationException("resource-credit-fault"));throw new Exception("Credit fault committed");}
        catch(InvalidOperationException e) when(e.Message=="resource-credit-fault"){checks++;}
        Check(Snapshot()==deniedResource,"Fault after multiple resource credits rolls back all balances, items and events");
        try{cities.UseResourceItems(2,2,7993,[(1,1),(7,1)],creditKey,beforeCommit:()=>throw new InvalidOperationException("resource-commit-fault"));throw new Exception("Resource commit fault committed");}
        catch(InvalidOperationException e) when(e.Message=="resource-commit-fault"){checks++;}
        Check(Snapshot()==deniedResource,"Resource precommit fault rolls back payment audit as well");
        var firstResource=resourceWire.Execute(singleResource,actor,creditKey).Result!;
        Check(firstResource.Success && ResourceBalance(1)==resourceStart[1]+10000 &&
            progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==1).Count==1,"API100 consumes exactly one pack and grants its fixed value");
        var firstResourceState=Snapshot();
        Check(cities.UseResourceItems(2,2,100,[(1,1)],creditKey).Replayed && Snapshot()==firstResourceState,"Internal resource replay never credits twice");
        foreach(var conflict in new Action[]{
            ()=>cities.UseResourceItems(2,2,7993,[(1,1)],creditKey),
            ()=>cities.UseResourceItems(2,2,100,[(1,2)],creditKey),
            ()=>cities.UseResourceItems(2,2,100,[(7,1)],creditKey),
            ()=>cities.BuyItem(2,2,1,1,creditKey),
            ()=>cities.UseResourceItems(2,2,100,[(1,1)],quantityWinner)})
        {
            try{conflict();throw new Exception("Resource replay conflict admitted");}catch(NativeItemOperationConflictException){checks++;}
        }
        Check(Snapshot()==firstResourceState,"Cross-API and cross-kind conflicts preserve resource history");
        var initialUseCursor=progression.ReadBootstrap(2,2).Cursor;
        var mixed=resourceWire.Execute(ResourceRequest(7993,(1,1),(7,2),(13,2)),actor,ResourceKey()).Result!;
        Check(mixed.Success && mixed.Resources!.SequenceEqual(new NativeResourceBalance[]{
            new(1,resourceStart[1]+20000),new(2,resourceStart[2]+20000),new(3,resourceStart[3]+15000)}),"Batch7993 aggregates exact committed resource balances");
        var resourceDelivered=progression.ReadDeliveryAfter(2,2,initialUseCursor);
        Check(resourceDelivered.Events.Count==1 && resourceDelivered.Events[0].Items!.Items.All(i=>i.Count==0) &&
            resourceDelivered.Events[0].Items!.Items.Select(i=>i.Id).SequenceEqual(new[]{1,7,13}),"Shared item outbox carries three absolute zero counts in one event");
        Check(protocol.TryDecodeFrame(resourceWire.Resources(mixed.Resources!),out var resourceFrame,out _) && resourceFrame!.ApiId==121,"Committed mixed balances use native API121");
        using(var j=JsonDocument.Parse(JsonSerializer.Serialize(resourceFrame!.Fields)))
            Check(j.RootElement.GetProperty("Res").EnumerateArray().Select(r=>new NativeResourceBalance(r.GetProperty("Type").GetInt32(),r.GetProperty("Value").GetInt64()))
                .SequenceEqual(mixed.Resources!),"Resource notifications are absolute and exact");
        foreach(var id in Enumerable.Range(1,18).Except(new[]{1,7,13}))
        {
            var before=ResourceBalance((id-1)/6+1);
            var use=resourceWire.Execute(ResourceRequest(100,(id,2)),actor,ResourceKey()).Result!;
            Check(use.Success && ResourceBalance((id-1)/6+1)==before+2*values[id-1],"Native single-item quantity effect "+id);
        }
        Check(ResourceBalance(1)==resourceStart[1]+14420000 && ResourceBalance(2)==resourceStart[2]+14420000 &&
            ResourceBalance(3)==resourceStart[3]+10815000,"Complete FOOD/WOOD/STONE families apply exact original totals");
        var afterFamily=Snapshot();
        Check(!cities.UseResourceItems(2,2,100,[(1,1)],ResourceKey()).Success && Snapshot()==afterFamily,"Empty resource stack cannot be spent twice");

        // Reach the real Gold prerequisite through sourced construction and
        // upgrade stores. Advance only the component clock, never native time.
        using var resourceBuildings=new Rok.ResourceBuildingsV346.ResourceBuildingStore(connection,recovered.ResourceBuildings,power.ObserveResourceBuilding,clock);
        var resourceBuildingWire=new Rok.ResourceBuildingsV347.ResourceBuildingWire(protocol,construction,hospitals,cities,resourceBuildings);
        var chainOps=0;var hall7Ops=0;Dictionary<int,long>? hall7Balances=null;
        (string Id,int Level)? Building(int type)
        {
            using var c=new NpgsqlCommand("SELECT id,level FROM buildings WHERE character_id=2 AND kind=$1 ORDER BY level DESC,id LIMIT 1",db);
            c.Parameters.AddWithValue(type==1?"city_hall":type.ToString());using var r=c.ExecuteReader();
            return r.Read()?(r.GetString(0),r.GetInt32(1)):null;
        }
        (int X,int Y) FreePosition(int type)
        {
            var row=recovered.Construction.Row(type,1);var width=row["Width"].GetInt32();var height=row["Length"].GetInt32();
            var occupied=actor.BuildingSnapshot("2").Where(b=>(int)b["State"]! !=4).Select(b=>{
                var pos=(Dictionary<string,object?>)b["Pos"]!;var r=recovered.Construction.Row((int)b["Type"]!,Math.Max(1,(int)b["Level"]!));
                return(X:(int)pos["X"]!,Y:(int)pos["Y"]!,W:r["Width"].GetInt32(),H:r["Length"].GetInt32());}).Where(b=>b.W>0 && b.H>0).ToArray();
            var half=recovered.Construction.CitySizes[Building(1)!.Value.Level]/2;
            for(var y=-half;y+height<=half+1;y++)for(var x=-half;x+width<=half+1;x++)
                if(occupied.All(b=>x>=b.X+b.W || x+width<=b.X || y>=b.Y+b.H || y+height<=b.Y))return(x,y);
            throw new InvalidDataException("No sourced free component construction position");
        }
        void Reach(int type,int level)
        {
            while((Building(type)?.Level??0)<level)
            {
                var present=Building(type);var next=(present?.Level??0)+1;var row=recovered.Construction.Row(type,next);
                for(var n=1;n<=3;n++){var required=row["PreType"+n].GetInt32();if(required>0)Reach(required,row["PreLevel"+n].GetInt32());}
                if(present is null)
                {
                    var pos=FreePosition(type);
                    if(type==2)
                    {
                        var built=resourceBuildings.Begin(2,2,type,pos.X,pos.Y,false,false);
                        Check(built.Success,"Sourced Farm construction at expanded city: "+built.Reason);
                        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(built.Job!.Due);
                        Check(resourceBuildings.AdvanceDue()==1,"Farm construction completes with power event");
                    }
                    else
                    {
                        var built=construction.Begin(2,2,type,pos.X,pos.Y,false,false);
                        Check(built.Success,"Sourced prerequisite construction type"+type+": "+built.Reason);
                        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(built.Job!.Due);
                        Check(construction.AdvanceDue()==1,"Prerequisite construction completion");
                    }
                }
                else
                {
                    var upgraded=cities.Begin(2,2,present.Value.Id,false,false);
                    Check(upgraded.Success,"Sourced dependency upgrade "+type+"/"+next+": "+upgraded.Reason);
                    if(type==2 && next==7)
                    {
                        using(var simulation=new Rok.CityUpgradeV294.CityUpgradeSimulation(cities,
                            Microsoft.Extensions.Logging.Abstractions.NullLogger<Rok.CityUpgradeV294.CityUpgradeSimulation>.Instance))
                        {
                            var startup=Task.Run(()=>simulation.StartAsync(CancellationToken.None));
                            try { Check(startup.Wait(TimeSpan.FromSeconds(5)),"Pending upgrade simulation releases host startup"); }
                            finally { simulation.StopAsync(CancellationToken.None).GetAwaiter().GetResult(); }
                            Check(cities.Delivery(2,2,0,true).Jobs.Single(j=>j.Id==upgraded.Job!.Id).State=="upgrading",
                                "Starting/stopping simulation preserves a not-due owned Farm7 task");
                        }
                        foreach(var api in new[]{"ApiBuildingListNtf","ApiGetBuildingListAck"})
                        {
                            // The live retained list omitted the newly built farm.
                            // An authoritative full snapshot hid that composition bug.
                            var baselineList=actor.BuildingSnapshot("2").Where(b=>(string)b["Id"]! !=present.Value.Id).ToArray();
                            var bootstrap=protocol.Frame(api,new Dictionary<string,object?>{["List"]=baselineList});
                            var pending=resourceBuildingWire.PrepareBootstrap(bootstrap,actor);
                            Check(protocol.TryDecodeFrame(pending,out var pendingFrame,out _) && pendingFrame!.ApiName==api,
                                "Pending Farm7 retained native list decodes: "+api);
                            using var f=JsonDocument.Parse(JsonSerializer.Serialize(pendingFrame!.Fields));
                            var farm=f.RootElement.GetProperty("List").EnumerateArray().Single(b=>b.GetProperty("Id").GetString()==present.Value.Id);
                            Check(farm.GetProperty("State").GetInt32()==2 && farm.GetProperty("Level").GetInt32()==6 &&
                                farm.GetProperty("EndTime").GetInt64()==upgraded.Job!.Due,
                                "Missing new farm identity reloads at its pending owned upgrade: "+api);
                        }
                        var completeBytes=protocol.Frame("ApiCompleteBuildingProgReq",new Dictionary<string,object?>{["Id"]=present.Value.Id});
                        Check(protocol.TryDecodeFrame(completeBytes,out var completeFrame,out _),"Original farm completion request decodes");
                        var denied=resourceBuildingWire.Reply(completeFrame!,actor,out _);
                        Check(protocol.TryDecodeFrame(denied,out var deniedFrame,out _),"Pending farm completion denial decodes");
                        using var denial=JsonDocument.Parse(JsonSerializer.Serialize(deniedFrame!.Fields));
                        Check(denial.RootElement.GetProperty("Code").GetInt32()==8,"Completed old farm L1 does not acknowledge a pending L7 upgrade");
                    }
                    clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(upgraded.Job!.Due);
                    Check(cities.AdvanceDue()==1,"Dependency upgrade completion");
                }
                chainOps++;
                if(type==1 && next==7){hall7Ops=chainOps;hall7Balances=Enumerable.Range(1,4).ToDictionary(t=>t,ResourceBalance);}
            }
        }
        Reach(1,10);
        Check(Building(1)!.Value.Level==10 && chainOps-hall7Ops==42,"Actual Hall7 to Hall10 dependency chain has 42 committed build actions");
        Check(hall7Balances is not null && hall7Balances[1]-ResourceBalance(1)==762600 &&
            hall7Balances[2]-ResourceBalance(2)==835500 && hall7Balances[3]-ResourceBalance(3)==481000 &&
            hall7Balances[4]==ResourceBalance(4),"Hall7 to10 pays original complete chain costs including zero Gold");
        Check(recovered.Construction.CitySizes[8]==45 && recovered.Construction.CitySizes[9]==45 &&
            recovered.Construction.CitySizes[10]==49,"Sourced Age2/3 city boundaries");
        var farmId=Building(2)!.Value.Id;
        var cityBytes=protocol.Frame("ApiBuildingListNtf",new Dictionary<string,object?>{["List"]=actor.BuildingSnapshot("2")});
        var cityReload=resourceBuildingWire.PrepareBootstrap(cityBytes,actor);
        Check(protocol.TryDecodeFrame(cityReload,out var cityReloadFrame,out _) && cityReloadFrame!.ApiName=="ApiBuildingListNtf","Full construction/city/resource bootstrap roundtrip");
        using(var cityJson=JsonDocument.Parse(JsonSerializer.Serialize(cityReloadFrame!.Fields)))
            Check(cityJson.RootElement.GetProperty("List").EnumerateArray().Single(b=>b.GetProperty("Id").GetString()==farmId).GetProperty("Level").GetInt32()==7,
                "Farm7 survives old L1 construction replay at reconnect");

        foreach(var api in new[]{"ApiBuildingListNtf","ApiGetBuildingListAck"})
        {
            var baselineList=actor.BuildingSnapshot("2").Where(b=>(string)b["Id"]! !=farmId).ToArray();
            var reloaded=resourceBuildingWire.PrepareBootstrap(protocol.Frame(api,new Dictionary<string,object?>{["List"]=baselineList}),actor);
            Check(protocol.TryDecodeFrame(reloaded,out var frame,out _) && frame!.ApiName==api,
                "Completed farm retained native list decodes: "+api);
            using var j=JsonDocument.Parse(JsonSerializer.Serialize(frame!.Fields));
            var entry=j.RootElement.GetProperty("List").EnumerateArray().Single(b=>b.GetProperty("Id").GetString()==farmId);
            Check(entry.GetProperty("Level").GetInt32()==7 && entry.GetProperty("State").GetInt32()==1 &&
                entry.GetProperty("EndTime").GetInt64()==0,"New farm retains completed upgrade after construction-first reload: "+api);
            var farmEntry=actor.BuildingSnapshot("2").Single(b=>(string)b["Id"]! ==farmId);
            foreach(var corrupt in new[]{
                baselineList.Concat(new[]{farmEntry,farmEntry}).ToArray(),
                baselineList.Concat(new[]{farmEntry.ToDictionary(p=>p.Key,p=>p.Key=="Type"?(object?)3:p.Value)}).ToArray()})
            {
                try
                {
                    resourceBuildingWire.PrepareBootstrap(protocol.Frame(api,new Dictionary<string,object?>{["List"]=corrupt}),actor);
                    throw new Exception("Conflicting resource building identity admitted");
                }
                catch(InvalidDataException){checks++;}
            }
            // Hall is baseline-owned; Quarry has a reconstructible construction job.
            var missingHall=baselineList.Where(b=>(int)b["Type"]! !=1).ToArray();
            try
            {
                resourceBuildingWire.PrepareBootstrap(protocol.Frame(api,new Dictionary<string,object?>{["List"]=missingHall}),actor);
                throw new Exception("Unbacked missing existing city identity admitted");
            }
            catch(InvalidDataException e) when(e.Message=="One existing city upgrade identity required"){checks++;}
        }

        var goldBefore=ResourceBalance(4);
        foreach(var id in Enumerable.Range(19,6))
        {
            var usedGold=resourceWire.Execute(ResourceRequest(100,(id,2)),actor,ResourceKey()).Result!;
            Check(usedGold.Success,"Gold pack accepted only after sourced Hall10 "+id);
        }
        Check(ResourceBalance(4)==goldBefore+5736000,"All Gold family effects match the original fixed values");
        var disabledPolicy=configDoc.RootElement.GetProperty("nativeResourceItems").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.Clone());
        disabledPolicy["enabled"]=JsonSerializer.SerializeToElement(false);
        var disabledResources=new NativeResourceItemRules(JsonSerializer.SerializeToElement(disabledPolicy),recovered.Input);
        Check(disabledResources.PolicySha256==resourceRules.PolicySha256,"Activation change preserves captured resource policy hash");
        var disabledInventory=new NativeBuildingSpeedups(codec,retained,catalog,recovered.CityUpgrades,
            new NativeShopPurchaseRules(configDoc.RootElement.GetProperty("nativeItemPurchases"),recovered.Input),disabledResources);
        using(var reopened=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,disabledInventory))
        {
            using(var tx=db.BeginTransaction()){disabledInventory.Inventory.Verify(db,tx,2,2);tx.Commit();}
            var unchanged=Snapshot();
            Check(!reopened.UseResourceItems(2,2,100,[(1,1)],ResourceKey()).Success &&
                !reopened.BuyItem(2,2,1,1,ResourceKey()).Success && Snapshot()==unchanged,"Disabled resource policy validates all mixed history but blocks new resource purchase/use");
        }
        Sql("UPDATE resources SET amount=10000 WHERE character_id=2 AND kind='gems'");
        Check(cities.BuyItem(2,2,1,1,ResourceKey()).Success,"Buy last pack for concurrent use");
        var beforeRace=ResourceBalance(1);var resourceRaceKeys=Enumerable.Range(0,8).Select(_=>ResourceKey()).ToArray();
        var resourceRace=resourceRaceKeys.Select(k=>Task.Run(()=>cities.UseResourceItems(2,2,100,[(1,1)],k))).ToArray();Task.WaitAll(resourceRace);
        Check(resourceRace.Count(t=>t.Result.Success)==1 && ResourceBalance(1)==beforeRace+10000,"Concurrent consumption of last pack credits resources once");
        var raceWinner=resourceRaceKeys[Array.FindIndex(resourceRace,t=>t.Result.Success)];var resourceRaceState=Snapshot();
        using(var reopened=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups))
            Check(reopened.UseResourceItems(2,2,100,[(1,1)],raceWinner).Replayed && reopened.BuyItem(2,2,34,1,purchaseKey).Replayed &&
                reopened.BuyItem(2,2,34,2,quantityWinner).Replayed && Snapshot()==resourceRaceState,"Mixed r1/r2/resource receipts reopen without credits or debits");
        void ResourceTamper(string sql,string why)
        {
            var before=Snapshot();using var tx=db.BeginTransaction();
            speedups.Inventory.Verify(db,tx,2,2); // A later pass must reread tampered rows.
            SqlIn(tx,sql);
            try{speedups.Inventory.Verify(db,tx,2,2);throw new Exception("Resource tamper accepted");}
            catch(InvalidDataException){checks++;}
            tx.Rollback();Check(Snapshot()==before,why);
        }
        ResourceTamper("DELETE FROM actions WHERE character_id=2 AND kind='"+NativeBuildingSpeedups.ResourceUseAuditKind+"'","Missing credit audit rejected without repairing it");
        ResourceTamper("INSERT INTO actions(character_id,kind,detail) VALUES(2,'"+NativeBuildingSpeedups.ResourceUseAuditKind+"','orphan')","Orphan credit audit rejected");
        ResourceTamper("UPDATE actions SET created_at=created_at+interval '0.001 seconds' WHERE character_id=2 AND kind='"+NativeBuildingSpeedups.ResourceUseAuditKind+"'","Cached audit timestamp cannot survive a verification pass");
        ResourceTamper("UPDATE native_city_upgrade_v286_jobs SET completed_ms=0 WHERE character_id=2 AND type=1 AND state='completed'","Cached Hall completion cannot survive a verification pass");
        Check(cities.BuyItem(2,2,1,1,ResourceKey()).Success,"Buy resource overflow fixture pack");
        var normalFood=ResourceBalance(1);
        Sql("UPDATE resources SET amount=$1 WHERE character_id=2 AND kind='food'",long.MaxValue-9999);
        var overflowState=Snapshot();
        Check(cities.UseResourceItems(2,2,100,[(1,1)],ResourceKey()) is {Success:false,Reason:"resource-credit-overflow"} &&
            Snapshot()==overflowState,"Resource balance overflow refuses stock debit and every credit");
        Sql("UPDATE resources SET amount=$1 WHERE character_id=2 AND kind='food'",normalFood);
        Sql("UPDATE resources SET amount=$1 WHERE character_id=2 AND kind='gems'",long.MaxValue);
        var enormousCount=long.MaxValue/25;
        Check(cities.BuyItem(2,2,1,enormousCount,ResourceKey()).Success,"Large stock reached through valid purchase journal");
        var effectOverflowState=Snapshot();
        Check(cities.UseResourceItems(2,2,100,[(1,enormousCount)],ResourceKey()) is {Success:false,Reason:"resource-credit-overflow"} &&
            Snapshot()==effectOverflowState,"Resource effect multiplication overflow is atomic");
        using(var tx=db.BeginTransaction()){speedups.Inventory.Verify(db,tx,1,1);speedups.Inventory.Verify(db,tx,2,2);tx.Commit();}

        // local-new-role-inventory-v1: a role created after the export starts with an empty inventory (revision 0) and
        // receives items through the same verified continuation journal; reads and deliveries admit only journal-backed events.
        {
            var persistence=new PostgresStore(connection);
            var newAccount=persistence.CreateAccount("new-role-items-"+Guid.NewGuid().ToString("N")[..8]).GetAwaiter().GetResult();
            var newRole=persistence.CreateCharacter(newAccount,1,"NewInv"+Guid.NewGuid().ToString("N")[..6],1).GetAwaiter().GetResult();
            persistence.DisposeAsync().AsTask().GetAwaiter().GetResult();
            long Rows(string table)=>(long)Sql("SELECT count(*) FROM "+table+" WHERE character_id=$1",newRole)!;
            using(var tx=db.BeginTransaction())
            {
                var empty=speedups.Inventory.Verify(db,tx,newAccount,newRole);
                Check(empty.Revision==0 && empty.Events.Count==0,"New role: empty inventory at revision 0");tx.Commit();
            }
            Check(progression.ReadBootstrap(newAccount,newRole).Inventory is {Revision:0} inv0 && inv0.Items.Count==0,"New role: bootstrap with empty inventory");
            NativeItemContinuationResult first;
            using(var tx=db.BeginTransaction()){first=speedups.GrantTestItems(db,tx,newAccount,newRole,"new-role-items-1",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());tx.Commit();}
            Check(first.Revision==1 && Rows("native_item_inventory")==1 && Rows("native_item_state")==3 && Rows("native_item_continuations")==1,"New role: first continuation creates inventory revision 1");
            var nrBoot=progression.ReadBootstrap(newAccount,newRole);
            Check(nrBoot.Inventory.Revision==1 && nrBoot.Inventory.Items.Select(i=>(i.Id,i.Count)).OrderBy(x=>x.Id).SequenceEqual(new[]{(34,2L),(61,3L),(62,2L)}),"New role: bootstrap shows the granted items");
            var nrDelivered=progression.ReadDeliveryAfter(newAccount,newRole,new NativeProgressionCursor(0,nrBoot.Cursor.Hero));
            Check(nrDelivered.Events.Count==1 && nrDelivered.Events[0].Items is {Revision:1} && nrDelivered.After.Item==first.ItemEventId,"New role: item event nrDelivered from the journal");
            NativeItemContinuationResult nrSecond;
            using(var tx=db.BeginTransaction()){nrSecond=speedups.GrantTestItems(db,tx,newAccount,newRole,"new-role-items-2",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());tx.Commit();}
            Check(nrSecond.Revision==2 && progression.ReadBootstrap(newAccount,newRole).Inventory.Items.Single(i=>i.Id==61).Count==6,"New role: nrSecond continuation adds up (revision 2)");
            using(var tx=db.BeginTransaction())
            {
                using(var c=new NpgsqlCommand("UPDATE native_item_state SET item_count=item_count+1 WHERE character_id=$1 AND item_id=34",db,tx)){c.Parameters.AddWithValue(newRole);c.ExecuteNonQuery();}
                try{speedups.Inventory.Verify(db,tx,newAccount,newRole);throw new Exception("Tampered new-role state admitted");}
                catch(InvalidDataException e) when(e.Message.StartsWith("Inventory continuation state/history differs",StringComparison.Ordinal)){checks++;}
                tx.Rollback();
            }
            using(var tx=db.BeginTransaction())
            {
                var stale=speedups.Inventory.Command(newAccount,newRole,"new-role-stale",0,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),"x",[new(34,4,5)],JsonSerializer.SerializeToElement(new{}));
                try{speedups.Inventory.Write(db,tx,stale,()=>{});throw new Exception("Stale revision-0 command admitted for a role with inventory");}
                catch(NativeItemRevisionConflictException){checks++;}
                tx.Rollback();
            }
            using(var tx=db.BeginTransaction())
            {
                var retainedZero=speedups.Inventory.Command(2,2,"retained-zero",0,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),"x",[new(34,0,1)],JsonSerializer.SerializeToElement(new{}));
                try{speedups.Inventory.Write(db,tx,retainedZero,()=>{});throw new Exception("Revision-0 command admitted for a retained role");}
                catch(NativeItemRevisionConflictException){checks++;}
                tx.Rollback();
            }
            using(var tx=db.BeginTransaction()){speedups.Inventory.Verify(db,tx,1,1);speedups.Inventory.Verify(db,tx,2,2);speedups.Inventory.Verify(db,tx,newAccount,newRole);tx.Commit();}
            checks++;
        }
        var faultTargetChecks=NativeItemResponseFault.CheckTargets(protocol);checks+=faultTargetChecks;
        Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,faultTargetChecks,nativeClientAccepted=false,originalOverflowCompletionAccepted=false,originalPurchaseDenialMappingsAccepted=false,scope="Atomic native resource packs and shop purchases, sourced Hall10 dependency chain, resource-building reconnect and exact single/batch fault targets; native acceptance and original denial codes remain separate"}));
        void CheckOverflow(CityUpgradeJob target)
        {
            clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(target.Due);
            var dueSnapshot=Snapshot();
            Check(!cities.Speedup(2,2,target.Building,Guid.NewGuid().ToString("N"),[(62,1)]).Success && Snapshot()==dueSnapshot,"Already elapsed job is never charged");
            // Disposable component clock only, no native-session clock changes.
            clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(target.Due-1000);
            var excess=Enumerable.Range(0,8).Select(_=>Task.Run(()=>cities.Speedup(2,2,target.Building,Guid.NewGuid().ToString("N"),[(62,1)]))).ToArray();
            Task.WaitAll(excess);
            Check(excess.All(t=>!t.Result.Success && t.Result.Reason=="excess-time-compensation-unverified"),"Concurrent excess requests are explicitly unadmitted");
            Check(Snapshot()==dueSnapshot,"Excess requests preserve items, resources, building, power and outboxes");
            clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(target.Due-59999);
            var oneMillisecond=cities.Speedup(2,2,target.Building,Guid.NewGuid().ToString("N"),[(34,1)]);
            Check(!oneMillisecond.Success && oneMillisecond.Reason=="excess-time-compensation-unverified" && Snapshot()==dueSnapshot,"Even one millisecond of unverified excess is refused without spend");
            Check(progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==62).Count==2,"Both unused five-minute items remain");
            clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(target.Due);
            Check(cities.AdvanceDue()==1 && cities.AdvanceDue()==0,"Refused speedup leaves natural completion exactly once");
        }
        void SqlIn(NpgsqlTransaction tx,string sql){using var c=new NpgsqlCommand(sql,db,tx);c.ExecuteNonQuery();}
    }
}
