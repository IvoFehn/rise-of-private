using System.Buffers.Binary;
using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Npgsql;
using Rok.PowerV131;

// Real-database component check for new-character-v1/fte-skip (WP2/3/5).
// Phase "create": register a pending role per configured account, refuse
// invalid civilizations, initialize through the regular gateway handler
// (ApiCivilizationInitReq -> LoginAck + bootstrap), then re-login.
// Phase "restart": a fresh host process must load and project the same roles.
// The fixed native ports are never bound: each connection is an ephemeral
// loopback pair handed to ScoutFeatureSocket's exact gateway handler.
public static class NewCharacterComponentChecks
{
    private static object? F(this VersionedProtocolAdapter.GatewayFrame frame,string key)=>frame.Fields?.GetValueOrDefault(key);
    private static int _checks;
    // Castle placement rules of the host's world map (null when the world map is off).
    private static Rok.Persistence.WorldPlacementRules? _placement;
    private static void Check(bool ok,string what)
    {
        if(!ok)throw new InvalidDataException("NEW_CHARACTER_CHECK_FAILED: "+what);
        _checks++;Console.WriteLine("NEW_CHARACTER_CHECK ok "+what);
    }

    public static async Task Run(IServiceProvider services,NativeQuestProfilesV520 profiles,string receiptPath,string phase)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(receiptPath)))
        {
            var r=receipt.RootElement;var database=new NpgsqlConnectionStringBuilder(connection).Database;
            if(!r.GetProperty("cloneVerified").GetBoolean() || r.GetProperty("database").GetString()!=database || r.GetProperty("parentDatabase").GetString()==database)
                throw new InvalidDataException("Verified isolated clone receipt for this database required");
        }
        if(phase is not ("create" or "restart" or "legacy"))throw new ArgumentException("Phase create, restart or legacy required");
        var protocol=services.GetRequiredService<VersionedProtocolAdapter>();
        // Same constructor dependencies as the hosted gateway, without starting other services.
        var socket=ActivatorUtilities.CreateInstance<ScoutFeatureSocket>(services);
        var power=services.GetRequiredService<NativePowerStore>();
        _placement=services.GetService<WorldMapService>()?.Config.Placement;
        var rules=NewCharacterRules.Active??throw new InvalidDataException("new-character-v1 rules must be active");
        Check(services.GetService<NativeCharacterInitializer>() is not null,"initializer registered");
        // Civilization per configured account, in profile order: first non-Rome
        // (exercises the start-commander power admission), second Rome/Hero14.
        var civilizations=new[]{2,1};
        var ports=profiles.Ports.ToArray();
        await using var data=NpgsqlDataSource.Create(connection);
        if(phase=="legacy")
        {
            // Regression: historical roles (no spawn row, retained history) are unchanged.
            foreach(var port in ports)await Legacy(protocol,socket,power,profiles.Credential(port),data);
            Console.WriteLine("NEW_CHARACTER_COMPONENT_CHECK_PASSED phase=legacy checks="+_checks);
            return;
        }
        for(var i=0;i<ports.Length && i<civilizations.Length;i++)
        {
            var credential=profiles.Credential(ports[i]);var account=long.Parse(credential.AppUid);var civ=civilizations[i];
            if(phase=="create")await Create(protocol,socket,profiles,power,rules,data,credential,account,civ);
            else await Restart(protocol,socket,profiles,power,rules,data,credential,account,civ);
        }
        // Spawn rule: distinct tiles, never the default tile of historical roles.
        await using(var cmd=data.CreateCommand("SELECT count(*),count(DISTINCT (kingdom_id,tile_x,tile_y)),count(*) FILTER (WHERE tile_x=$1 AND tile_y=$2) FROM native_character_spawns"))
        {
            cmd.Parameters.AddWithValue(rules.Spawn.DefaultX/rules.Spawn.TileSize);cmd.Parameters.AddWithValue(rules.Spawn.DefaultY/rules.Spawn.TileSize);
            await using var r=await cmd.ExecuteReaderAsync();await r.ReadAsync();
            Check(r.GetInt64(0)==Math.Min(ports.Length,civilizations.Length) && r.GetInt64(1)==r.GetInt64(0) && r.GetInt64(2)==0,"spawn tiles distinct and not the default tile");
        }
        Console.WriteLine("NEW_CHARACTER_COMPONENT_CHECK_PASSED phase="+phase+" checks="+_checks);
    }

    private static async Task Create(VersionedProtocolAdapter protocol,ScoutFeatureSocket socket,NativeQuestProfilesV520 profiles,NativePowerStore power,
        NewCharacterRules rules,NpgsqlDataSource data,LocalSdkCredentials credential,long account,int civ)
    {
        var pending=await profiles.RegisterPending(credential,CancellationToken.None);
        Check(pending.Civilization==0,$"account {account}: pending role {pending.CharacterId} registered (created={pending.Created})");
        var playerId=1_000_000+pending.CharacterId;
        await using(var gateway=await Gateway.Open(protocol,socket))
        {
            var check=await gateway.Request("ApiAccCheckPlayerReq",new(){["Acc"]=Acc(credential)},"ApiAccCheckPlayerAck");
            Check(check.F("RoleNeedCivInit") is true && check.F("RoleId") is long role && role==playerId,"AccCheckPlayer reports civilization choice");
            var login=await gateway.Request("ApiLoginReq",Login(credential),"ApiLoginAck");
            Check(login.F("Civilization") is null or 0 && login.F("TownCenterLevel") is null or 0,"pending LoginAck has civilization 0");
            await gateway.Request("ApiCivilizationNewTagReq",new(),"ApiCivilizationNewTagAck");
            foreach(var invalid in new[]{0,16,-1})
            {
                var refused=await gateway.Request("ApiCivilizationInitReq",new(){["Civilization"]=invalid},"ApiCommAck");
                Check(refused.F("Code") is 2 && refused.F("Api") is 18,$"civilization {invalid} refused with code 2");
            }
            Check(await Scalar<int>(data,"SELECT civilization FROM characters WHERE id=$1",pending.CharacterId)==0,"refusals left the role pending");
            var frames=await gateway.Collect("ApiCivilizationInitReq",new(){["Civilization"]=civ},"ApiLoginAck");
            var ack=frames.Single(f=>f.ApiName=="ApiLoginAck");var projected=power.Read(account,pending.CharacterId);
            Check(ack.F("Civilization") is int c && c==civ && ack.F("OriCivilization") is int o && o==civ,$"API18 answered by LoginAck civilization {civ}");
            Check(ack.F("TownCenterLevel") is int hall && hall==(rules.FteSkip?.CityHallLevel??rules.CityHallLevel),"LoginAck City Hall level of the start state");
            Check(ack.F("Power") is long p && p==projected.Total && p>0,$"LoginAck power {projected.Total} from projection");
            Check(frames.Any(f=>f.ApiName=="ApiBuffNtf"),"regular login bootstrap notifications follow");
            await Bootstrap(gateway,rules,credential,playerId,civ,pending.CharacterId,data);
        }
        await using(var gateway=await Gateway.Open(protocol,socket))
        {
            var again=await gateway.Request("ApiLoginReq",Login(credential),"ApiLoginAck");
            Check(again.F("Civilization") is int c && c==civ,"second login returns stored civilization");
            await Bootstrap(gateway,rules,credential,playerId,civ,pending.CharacterId,data);
        }
        await StoredState(data,rules,account,pending.CharacterId,civ);
    }

    private static async Task Restart(VersionedProtocolAdapter protocol,ScoutFeatureSocket socket,NativeQuestProfilesV520 profiles,NativePowerStore power,
        NewCharacterRules rules,NpgsqlDataSource data,LocalSdkCredentials credential,long account,int civ)
    {
        var character=checked(profiles.SelectedActor(credential).PlayerId-1_000_000);
        Check(await Scalar<int>(data,"SELECT civilization FROM characters WHERE id=$1",character)==civ,$"restart selects initialized role {character}");
        try{await profiles.RegisterPending(credential,CancellationToken.None);Check(false,"third role refused");}
        catch(Rok.CharacterCreation.CharacterLimitException){Check(true,"original two-roles-per-kingdom limit still enforced");}
        await using var gateway=await Gateway.Open(protocol,socket);
        var login=await gateway.Request("ApiLoginReq",Login(credential),"ApiLoginAck");
        Check(login.F("Civilization") is int c && c==civ && login.F("Power") is long p && p==power.Read(account,character).Total,"restart LoginAck civilization and power");
        await Bootstrap(gateway,rules,credential,1_000_000+character,civ,character,data);
        await StoredState(data,rules,account,character,civ);
    }

    private static async Task Legacy(VersionedProtocolAdapter protocol,ScoutFeatureSocket socket,NativePowerStore power,LocalSdkCredentials credential,NpgsqlDataSource data)
    {
        await using var gateway=await Gateway.Open(protocol,socket);
        var account=long.Parse(credential.AppUid);
        var login=await gateway.Request("ApiLoginReq",Login(credential),"ApiLoginAck");
        var playerId=(long)login.F("PlayerId")!;var character=playerId-1_000_000;
        Check(login.F("Civilization") is 1 && login.F("Power") is long p && p==power.Read(account,character).Total,$"historical role {character}: LoginAck Rome and projected power");
        var info=await gateway.Collect("ApiPlayerInfoReq",new(){["PlayerId"]=playerId,["GsId"]=1,["ViewerId"]=playerId},"ApiPlayerInfoAck");
        Check(((Dictionary<string,object?>)info.Single(f=>f.ApiName=="ApiPlayerInfoAck").F("Player")!)["Civilization"] is 1,"historical PlayerInfo civilization");
        var heroes=await gateway.Collect("ApiHeroListReq",new(),"ApiHeroListAck");
        Check(heroes.Single(f=>f.ApiName=="ApiHeroListAck").F("Heros") is IEnumerable hs && hs.Cast<Dictionary<string,object?>>().Any(h=>h["HeroId"] is 14),"historical retained Hero14 roster");
        await gateway.Collect("ApiItemListReq",new(),"ApiItemListAck");
        var map=await gateway.Collect("ApiEnterWorldMapReq",new(),"ApiEnterWorldMapAck");
        var castle=(Dictionary<string,object?>)map.Single(f=>f.ApiName=="ApiEnterWorldMapAck").F("Castle")!;
        var pos=(Dictionary<string,object?>)((Dictionary<string,object?>)castle["Char"]!)["Pos"]!;
        // Shared world map (local-world-v1): castles never overlap, so only the first
        // historical castle keeps the default spawn; every castle is its registry position.
        var expected=(X:3465f,Y:5265f);
        if(LocalGatewayDispatcher.SharedWorldPositions)
        {
            await using var cmd=data.CreateCommand("SELECT x,y FROM world_objects WHERE kind='castle' AND owner_character_id=$1");
            cmd.Parameters.AddWithValue(character);await using var r=await cmd.ExecuteReaderAsync();
            Check(await r.ReadAsync(),"historical castle in the world registry");
            expected=((float)r.GetDouble(0),(float)r.GetDouble(1));
            if(character==1)Check(expected==(3465f,5265f),"historical character 1 keeps the default spawn");
        }
        Check(pos["X"] is float hx && hx==expected.X && pos["Y"] is float hy && hy==expected.Y && castle["Civilization"] is 1,"historical castle keeps its position");
        await gateway.Collect("ApiQuestListReq",new(),"ApiQuestListNtf");
        await gateway.Collect("ApiTechniqueReq",new(),"ApiTechniqueAck");
        await gateway.Request("ApiResourceReq",new(),"ApiResourceAck");
    }

    // The requests the original client sends after LoginAck before the city opens.
    private static async Task Bootstrap(Gateway gateway,NewCharacterRules rules,LocalSdkCredentials credential,long playerId,int civ,long character,NpgsqlDataSource data)
    {
        var fte=await gateway.Request("ApiGetValueReq",new(){["Id"]=playerId,["Key"]="FTE_STATE"},"ApiGetValueAck");
        var finished=fte.F("Value") is string text && text.Length>0 && JsonDocument.Parse(text).RootElement.GetProperty("finishTutorial").GetBoolean();
        Check(finished==(rules.FteSkip is not null),"FTE_STATE finished exactly when fte-skip is enabled");
        var info=await gateway.Collect("ApiPlayerInfoReq",new(){["PlayerId"]=playerId,["GsId"]=1,["ViewerId"]=playerId},"ApiPlayerInfoAck");
        var player=(Dictionary<string,object?>)info.Single(f=>f.ApiName=="ApiPlayerInfoAck").F("Player")!;
        Check(player["Civilization"] is int pc && pc==civ,"PlayerInfo civilization");
        var list=info.LastOrDefault(f=>f.ApiName=="ApiBuildingListNtf")?.F("List") as IEnumerable;
        var types=list?.Cast<Dictionary<string,object?>>().Select(b=>(int)b["Type"]!).Order().ToArray()??[];
        var expected=new[]{1}.Concat(rules.Buildings.Concat(rules.FteSkip?.Buildings??[]).Select(b=>b.Type)).ToList();
        // local-guard-tower-v1: with the host switch active (LocalGuardTower.Current, Program.cs) the login provisions the
        // level-1 Watchtower (type 8) when the start set has none, so it belongs to the expected city list.
        var guardTower=LocalGuardTower.Current is not null && !expected.Contains(LocalGuardTower.Type);
        if(guardTower)expected.Add(LocalGuardTower.Type);
        expected.Sort();
        Check(types.SequenceEqual(expected),"city building list = start set"+(guardTower?" + Watchtower 8 (local-guard-tower-v1)":"")+" ["+string.Join(",",types)+"]"+
            (types.SequenceEqual(expected)?"":" expected ["+string.Join(",",expected)+"]"));
        var heroes=await gateway.Collect("ApiHeroListReq",new(),"ApiHeroListAck");
        var heroId=rules.Civilizations[civ].HeroId;
        Check(heroes.Single(f=>f.ApiName=="ApiHeroListAck").F("Heros") is IEnumerable hs && hs.Cast<Dictionary<string,object?>>().Select(h=>h["HeroId"]).SequenceEqual(new object?[]{heroId}),$"hero list holds start commander {heroId}");
        await gateway.Collect("ApiItemListReq",new(),"ApiItemListAck");
        var resources=await gateway.Request("ApiResourceReq",new(),"ApiResourceAck");
        Check(resources.F("Res") is IEnumerable res && res.Cast<Dictionary<string,object?>>().Any(x=>x["Type"] is 1),"resource bootstrap");
        var units=await gateway.Request("ApiPlayerUnitsReq",new(),"ApiPlayerUnitsAck");
        Check(units.F("CastleUnits") is IEnumerable u && u.Cast<Dictionary<string,object?>>().Any(x=>x["UnitId"] is 1 && x["Count"] is long n && n==rules.Garrison[0].Count),"T1 garrison in castle");
        var map=await gateway.Collect("ApiEnterWorldMapReq",new(),"ApiEnterWorldMapAck");
        var castle=(Dictionary<string,object?>)map.Single(f=>f.ApiName=="ApiEnterWorldMapAck").F("Castle")!;
        var pos=(Dictionary<string,object?>)((Dictionary<string,object?>)castle["Char"]!)["Pos"]!;
        float sx,sy;
        await using(var cmd=data.CreateCommand("SELECT x,y FROM native_character_spawns WHERE character_id=$1"))
        {cmd.Parameters.AddWithValue(character);await using var r=await cmd.ExecuteReaderAsync();Check(await r.ReadAsync(),"spawn row stored");sx=r.GetFloat(0);sy=r.GetFloat(1);}
        // local-world-terrain-v2 (WorldCastlePlacement.EnsureCastle): the castle takes the spawn tile when it is free,
        // otherwise (terrain or another castle) the nearest free spot around it. The world registry row is the city.
        var castleAt=(X:sx,Y:sy);var at="own spawn";
        if(_placement is { } placement)
        {
            await using var db=await data.OpenConnectionAsync();
            var castleId=Rok.Persistence.WorldCharIds.Castle(character);
            var spawnCheck=Rok.Persistence.WorldCastlePlacement.Check(db,null,placement,sx,sy,castleId);
            if(rules.Spawn.WorldPlacement=="ring")
            {
                // WorldMapService.AssignedSpawn: "ring" ignores the spawn tile and uses the ring search (FindFree).
                var ring=Rok.Persistence.WorldCastlePlacement.FindFree(db,null,placement,castleId);
                Check(ring is not null,"ring placement: a free castle spot exists");
                castleAt=((float)ring!.Value.X,(float)ring.Value.Y);at=$"ring spot {castleAt.X},{castleAt.Y}";
            }
            else if(spawnCheck!=Rok.Persistence.WorldPlacementCheck.Free)
            {
                var near=Rok.Persistence.WorldCastlePlacement.FindNearestFree(db,null,placement,sx,sy,castleId);
                Check(near is not null,$"spawn {sx},{sy} not free ({spawnCheck}): a nearest free castle spot exists");
                castleAt=((float)near!.Value.X,(float)near.Value.Y);at=$"nearest free spot {castleAt.X},{castleAt.Y} (spawn {spawnCheck})";
            }
            var registry=Rok.Persistence.WorldObjectRegistry.Get(db,null,castleId);
            Check(registry is not null && (float)registry.X==castleAt.X && (float)registry.Y==castleAt.Y,$"world registry castle at {at}");
        }
        Check(castle["Civilization"] is int mc && mc==civ && pos["X"] is float x && x==castleAt.X && pos["Y"] is float y && y==castleAt.Y,
            $"world castle at {at}, spawn {sx},{sy} (map {pos.GetValueOrDefault("X")},{pos.GetValueOrDefault("Y")})");
        await gateway.Collect("ApiQuestListReq",new(),"ApiQuestListNtf");
        await gateway.Collect("ApiTechniqueReq",new(),"ApiTechniqueAck");
        await gateway.Collect("ApiGetBuildingListReq",new(),"ApiGetBuildingListAck");
        await gateway.Send("ApiLoginPhaseEndReq",new());
        // A failed handler closes the stream; a final request proves it is alive.
        await gateway.Request("ApiResourceReq",new(),"ApiResourceAck");
    }

    private static async Task StoredState(NpgsqlDataSource data,NewCharacterRules rules,long account,long character,int civ)
    {
        Check(await Scalar<string>(data,"SELECT phase FROM native_character_registrations WHERE character_id=$1",character)=="initialized","registration phase initialized");
        Check(await Scalar<string>(data,"SELECT rule_revision FROM character_initializations WHERE character_id=$1 AND account_id=$2",character,account)==rules.StateRevision,"initialization revision recorded");
        Check(await Scalar<int>(data,"SELECT hero_id FROM armies WHERE character_id=$1",character)==rules.Civilizations[civ].HeroId,"army led by the civilization start commander");
        Check(await Scalar<long>(data,"SELECT count(*) FROM native_hero_state WHERE character_id=$1",character)==1,"exactly one stored commander");
        Check(await Scalar<long>(data,"SELECT amount FROM resources WHERE character_id=$1 AND kind='food'",character)<=rules.Resources["food"],"start food stored");
        Check(await Scalar<long>(data,"SELECT count(*) FROM native_power_v105_state WHERE character_id=$1",character)==1,"power baseline stored");
        Check(await Scalar<string>(data,"SELECT value FROM character_values WHERE character_id=$1 AND key='NEW_CHARACTER_CIV_BUFF'",character) is { } buff && buff.Contains("\"civilization\":"+civ),"civilization buff record stored");
    }

    private static Dictionary<string,object?> Acc(LocalSdkCredentials c)=>new(){["AppUid"]=c.AppUid,["AppToken"]=c.Token,["AppId"]=c.AppId};
    private static Dictionary<string,object?> Login(LocalSdkCredentials c)=>new(){["Acc"]=Acc(c),["Udid"]="new-character-component",["PlayerId"]=0L,["ServerId"]=1};

    private static async Task<T> Scalar<T>(NpgsqlDataSource data,string sql,params object[] values)
    {
        await using var cmd=data.CreateCommand(sql);foreach(var v in values)cmd.Parameters.AddWithValue(v);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private sealed class Gateway:IAsyncDisposable
    {
        private readonly VersionedProtocolAdapter _protocol;private readonly TcpClient _client;private readonly NetworkStream _stream;
        private readonly CancellationTokenSource _stop;private readonly Task _server;private readonly byte[] _buffer=new byte[1<<22];private int _buffered;
        private Gateway(VersionedProtocolAdapter protocol,TcpClient client,Task server,CancellationTokenSource stop){_protocol=protocol;_client=client;_stream=client.GetStream();_server=server;_stop=stop;}
        public static async Task<Gateway> Open(VersionedProtocolAdapter protocol,ScoutFeatureSocket socket)
        {
            var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
            try
            {
                var client=new TcpClient();var accept=listener.AcceptTcpClientAsync();
                await client.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port);
                var server=await accept;var stop=new CancellationTokenSource();
                return new Gateway(protocol,client,Task.Run(async()=>{using(server)await socket.RunGatewayForComponentCheck(server,stop.Token);}),stop);
            }
            finally{listener.Stop();}
        }
        public async Task Send(string api,Dictionary<string,object?> fields)
        {
            byte[] frame;
            try{frame=_protocol.Frame(api,fields);}
            catch(Exception) when(fields.Count==0)
            {
                // Requests without a payload message: Api field1 + empty payload field2.
                using var body=new MemoryStream();body.WriteByte(8);
                for(var v=(uint)_protocol.ApiId(api);;v>>=7){if(v<0x80){body.WriteByte((byte)v);break;}body.WriteByte((byte)(v|0x80));}
                body.WriteByte(18);body.WriteByte(0);frame=NativeGatewayFraming.FrameBody(body.ToArray());
            }
            await _stream.WriteAsync(frame);
        }
        public async Task<VersionedProtocolAdapter.GatewayFrame> Request(string api,Dictionary<string,object?> fields,string reply)=>
            (await Collect(api,fields,reply)).Last(f=>f.ApiName==reply);
        // Sends one request and reads frames until the expected reply plus a short quiet period.
        public async Task<List<VersionedProtocolAdapter.GatewayFrame>> Collect(string api,Dictionary<string,object?> fields,string reply)
        {
            await Send(api,fields);var frames=new List<VersionedProtocolAdapter.GatewayFrame>();
            var deadline=DateTime.UtcNow.AddSeconds(15);var seen=false;
            while(true)
            {
                while(_buffered>0 && _protocol.TryDecodeFrame(_buffer.AsSpan(0,_buffered),out var frame,out var consumed))
                {
                    frames.Add(frame!);seen|=frame!.ApiName==reply;
                    _buffered-=consumed;Buffer.BlockCopy(_buffer,consumed,_buffer,0,_buffered);
                }
                if(!seen && DateTime.UtcNow>=deadline)throw new InvalidDataException("NEW_CHARACTER_CHECK_FAILED: no "+reply+" for "+api);
                using var wait=new CancellationTokenSource(seen?TimeSpan.FromMilliseconds(400):deadline-DateTime.UtcNow);
                int count;
                try{count=await _stream.ReadAsync(_buffer.AsMemory(_buffered),wait.Token);}
                catch(OperationCanceledException){if(seen)break;throw new InvalidDataException("NEW_CHARACTER_CHECK_FAILED: no "+reply+" for "+api+" (got "+string.Join(",",frames.Select(f=>f.ApiName))+")");}
                if(count==0)throw new InvalidDataException("NEW_CHARACTER_CHECK_FAILED: gateway closed after "+api+" (handler failure)");
                _buffered+=count;
            }
            Check(seen,api+" -> "+reply);return frames;
        }
        public async ValueTask DisposeAsync()
        {
            _client.Dispose();_stop.Cancel();
            try{await _server.WaitAsync(TimeSpan.FromSeconds(20));}catch(Exception error) when(error is OperationCanceledException or IOException or ObjectDisposedException){}
        }
    }
}
