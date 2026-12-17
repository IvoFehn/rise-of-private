using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace Rok.Persistence;

// Own local rule local-world-v1 (docs/local-rules/world-core.md): one persistent
// register of every world-map object with stable CharId ranges, a 180-unit grid
// index, per-object revisions and an append-only change log for fan-out.
public enum WorldObjectKind { Castle, March, Resource, Npc, Scout }

public static class WorldCharIds
{
    // Existing contracts: PlayerId=1_000_000+characters.id; the castle uses the
    // same id (verified single-player flow). Scouts keep local-scout-gameplay-v1.
    public const long PlayerBase=1_000_000;
    public const long MaxCharacterId=1_000_000_000;
    public const long ResourceBase=1_000_000_000_000;
    public const long NpcBase=2_000_000_000_000;
    public const long MarchBase=3_000_000_000_000;
    public const long RangeSize=1_000_000_000_000;
    public const long ScoutBase=8_000_000_000_000;
    public const int ScoutSlots=16;
    public static long Castle(long characterId)=>characterId is >0 and <=MaxCharacterId?PlayerBase+characterId:throw new ArgumentOutOfRangeException(nameof(characterId));
    public static long CharacterOfCastle(long charId)=>KindOf(charId)==WorldObjectKind.Castle?charId-PlayerBase:throw new ArgumentOutOfRangeException(nameof(charId));
    public static long Scout(long characterId,int slot)=>characterId is >0 and <=MaxCharacterId && slot is >=1 and <=ScoutSlots
        ?ScoutBase+characterId*ScoutSlots+slot:throw new ArgumentOutOfRangeException(nameof(slot));
    public static long Sequenced(WorldObjectKind kind,long n)=>n is >0 and <RangeSize?kind switch
    {
        WorldObjectKind.Resource=>ResourceBase+n,WorldObjectKind.Npc=>NpcBase+n,WorldObjectKind.March=>MarchBase+n,
        _=>throw new ArgumentException("Kind has no sequenced id range")
    }:throw new ArgumentOutOfRangeException(nameof(n));
    public static WorldObjectKind? KindOf(long charId)=>charId switch
    {
        >PlayerBase and <=PlayerBase+MaxCharacterId=>WorldObjectKind.Castle,
        >=ResourceBase and <ResourceBase+RangeSize=>WorldObjectKind.Resource,
        >=NpcBase and <NpcBase+RangeSize=>WorldObjectKind.Npc,
        >=MarchBase and <MarchBase+RangeSize=>WorldObjectKind.March,
        >ScoutBase and <=ScoutBase+MaxCharacterId*ScoutSlots+ScoutSlots when (charId-ScoutBase)%ScoutSlots!=0=>WorldObjectKind.Scout,
        _=>null
    };
    public static string Name(WorldObjectKind kind)=>kind switch
    {
        WorldObjectKind.Castle=>"castle",WorldObjectKind.March=>"march",WorldObjectKind.Resource=>"resource",
        WorldObjectKind.Npc=>"npc",WorldObjectKind.Scout=>"scout",_=>throw new ArgumentOutOfRangeException(nameof(kind))
    };
    public static WorldObjectKind Parse(string name)=>name switch
    {
        "castle"=>WorldObjectKind.Castle,"march"=>WorldObjectKind.March,"resource"=>WorldObjectKind.Resource,
        "npc"=>WorldObjectKind.Npc,"scout"=>WorldObjectKind.Scout,_=>throw new InvalidDataException("Unknown world object kind")
    };
}

public static class WorldGrid
{
    // Original client geometry: 7200 units per axis (40 x 180-unit tiles).
    public const int Extent=7200;
    public const int CellSize=180;
    public const int Cells=Extent/CellSize;
    public static bool Inside(double x,double y)=>double.IsFinite(x) && double.IsFinite(y) && x>=0 && x<Extent && y>=0 && y<Extent;
    public static int Cell(double v)=>Math.Clamp((int)Math.Floor(v/CellSize),0,Cells-1);
}

public readonly record struct WorldRect(double MinX,double MinY,double MaxX,double MaxY)
{
    public bool Contains(double x,double y)=>x>=MinX && x<=MaxX && y>=MinY && y<=MaxY;
    public static WorldRect Around(double x,double y,double half)=>new(Math.Max(0,x-half),Math.Max(0,y-half),
        Math.Min(WorldGrid.Extent,x+half),Math.Min(WorldGrid.Extent,y+half));
}

public sealed record WorldObject(long CharId,WorldObjectKind Kind,long? OwnerCharacterId,double X,double Y,float Radius,
    long Revision,string PayloadJson,long CreatedMs,long UpdatedMs)
{
    // local-realms-v1 (WorldRealms): map instance; 0 = shared, always 0 while realms are off.
    public int Realm {get;init;}
}
public sealed record WorldObjectEvent(long Id,long CharId,WorldObjectKind Kind,bool Removed,long Revision,double X,double Y,long CreatedMs);
public sealed class WorldObjectRevisionConflictException():Exception("World object revision changed");

// Small stable API for later workers (marches, resource fields, barbarians,
// placement). Every mutation writes the object row and one change event in the
// SAME transaction; static overloads join a caller's transaction.
public sealed class WorldObjectRegistry:IDisposable
{
    public const int SchemaRevision=2001;
    public const long SchemaLock=726522001;
    public static string MigrationSql {get;}=ReadMigration();
    public static string MigrationChecksum {get;}=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(MigrationSql))).ToLowerInvariant();
    private readonly NpgsqlDataSource _data;
    private const string BaseColumns="char_id,kind,owner_character_id,x,y,radius,revision,payload::text,created_ms,updated_ms";
    private static string Columns=>WorldRealms.Enabled?BaseColumns+",realm":BaseColumns;

    public WorldObjectRegistry(string connection)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(c.Password))throw new ArgumentException("Authenticated loopback world storage required");
        _data=NpgsqlDataSource.Create(c.ToString());
    }
    public void Dispose()=>_data.Dispose();
    public NpgsqlConnection Open()=>_data.OpenConnection();

    // Additive and idempotent. Deliberately NOT recorded in schema_revisions: that
    // table is part of the retained inventory history and must stay unchanged.
    public void Initialize(){Run((db,tx)=>{InitializeSchema(db,tx);return 0;});}
    public static void InitializeSchema(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",SchemaLock);
        if(Scalar(db,tx,"SELECT to_regclass('world_registry_revisions') IS NOT NULL") is true)
        {
            var old=Scalar(db,tx,"SELECT checksum FROM world_registry_revisions WHERE revision=$1",SchemaRevision) as string;
            if(old!=MigrationChecksum)throw new InvalidOperationException("World registry schema differs; explicit migration required");
            return;
        }
        Exec(db,tx,MigrationSql);
        Exec(db,tx,"INSERT INTO world_registry_revisions VALUES($1,$2,$3)",SchemaRevision,MigrationChecksum,NowMs());
    }
    public static bool Installed(NpgsqlConnection db,NpgsqlTransaction? tx)=>
        Scalar(db,tx,"SELECT to_regclass('world_registry_revisions') IS NOT NULL") is true &&
        Scalar(db,tx,"SELECT checksum FROM world_registry_revisions WHERE revision=$1",SchemaRevision) as string==MigrationChecksum;

    public WorldObject Create(WorldObjectKind kind,long? owner,double x,double y,float radius,string payloadJson,long? charId=null)
        =>Run((db,tx)=>Create(db,tx,kind,owner,x,y,radius,payloadJson,charId));
    public WorldObject Move(long charId,double x,double y,long? expectedRevision=null)=>Run((db,tx)=>Move(db,tx,charId,x,y,expectedRevision));
    public WorldObject UpdatePayload(long charId,string payloadJson,long? expectedRevision=null)=>Run((db,tx)=>UpdatePayload(db,tx,charId,payloadJson,expectedRevision));
    public WorldObject Touch(long charId)=>Run((db,tx)=>Touch(db,tx,charId));
    public bool Remove(long charId,long? expectedRevision=null)=>Run((db,tx)=>Remove(db,tx,charId,expectedRevision));
    public WorldObject? Get(long charId)=>Read(db=>Get(db,null,charId));
    public IReadOnlyList<WorldObject> GetMany(IEnumerable<long> ids)=>Read(db=>GetMany(db,null,ids));
    public IReadOnlyList<WorldObject> Query(WorldRect rect,params WorldObjectKind[] kinds)=>Read(db=>Query(db,null,rect,kinds));
    public IReadOnlyList<WorldObject> All(WorldObjectKind kind)=>Read(db=>All(db,null,kind));
    public IReadOnlyList<WorldObjectEvent> EventsAfter(long cursor,int limit=256)=>Read(db=>EventsAfter(db,null,cursor,limit));
    public long Watermark()=>Read(db=>(long)Scalar(db,null,"SELECT coalesce(max(id),0)::bigint FROM world_object_events")!);

    public static WorldObject Create(NpgsqlConnection db,NpgsqlTransaction tx,WorldObjectKind kind,long? owner,double x,double y,float radius,string payloadJson,long? charId=null)
    {
        RequirePosition(x,y);if(!float.IsFinite(radius) || radius<0)throw new ArgumentOutOfRangeException(nameof(radius));
        var payload=CanonicalPayload(payloadJson);
        long id;
        if(kind==WorldObjectKind.Castle)
        {
            id=WorldCharIds.Castle(owner??throw new ArgumentException("Castle owner required"));
            if(charId is not null && charId!=id)throw new ArgumentException("Castle id is derived from its owner");
        }
        else if(kind==WorldObjectKind.Scout)
            id=charId is { } scout && WorldCharIds.KindOf(scout)==WorldObjectKind.Scout?scout:throw new ArgumentException("Explicit scout id required");
        else if(charId is { } explicitId)
            id=WorldCharIds.KindOf(explicitId)==kind?explicitId:throw new ArgumentException("Explicit id outside the kind range");
        else id=WorldCharIds.Sequenced(kind,(long)Scalar(db,tx,"SELECT nextval($1::regclass)","world_object_"+WorldCharIds.Name(kind)+"_seq")!);
        if(owner is { } o && Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1)",o) is not true)throw new ArgumentException("Unknown owner character");
        var now=NowMs();var revision=NextRevision(db,tx);
        using(var c=Cmd(db,tx,"INSERT INTO world_objects VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10::jsonb,$11,$11) ON CONFLICT DO NOTHING",
            id,WorldCharIds.Name(kind),(object?)owner??DBNull.Value,x,y,WorldGrid.Cell(x),WorldGrid.Cell(y),radius,revision,payload,now))
            if(c.ExecuteNonQuery()!=1)throw new InvalidOperationException("World object already exists");
        // local-realms-v1: an owned object lives in its owner's current realm.
        if(WorldRealms.Enabled && owner is { } realmOwner)
            Exec(db,tx,"UPDATE world_objects SET realm=$2 WHERE char_id=$1",id,WorldRealms.Of(db,tx,realmOwner));
        Event(db,tx,id,kind,"upsert",revision,x,y,now);
        return Get(db,tx,id)!;
    }
    public static WorldObject Move(NpgsqlConnection db,NpgsqlTransaction tx,long charId,double x,double y,long? expectedRevision=null)
    {
        RequirePosition(x,y);
        return Mutate(db,tx,charId,expectedRevision,"x=$3,y=$4,cell_x=$5,cell_y=$6",x,y,WorldGrid.Cell(x),WorldGrid.Cell(y));
    }
    public static WorldObject UpdatePayload(NpgsqlConnection db,NpgsqlTransaction tx,long charId,string payloadJson,long? expectedRevision=null)
        =>Mutate(db,tx,charId,expectedRevision,"payload=$3::jsonb",CanonicalPayload(payloadJson));
    public static WorldObject Touch(NpgsqlConnection db,NpgsqlTransaction tx,long charId)=>Mutate(db,tx,charId,null,null);
    // local-realms-v1: moves an object into another realm at a new position (one change event).
    public static WorldObject MoveToRealm(NpgsqlConnection db,NpgsqlTransaction tx,long charId,int realm,double x,double y,long? expectedRevision=null)
    {
        if(!WorldRealms.Enabled)throw new InvalidOperationException("Realms are not enabled");
        RequirePosition(x,y);
        return Mutate(db,tx,charId,expectedRevision,"x=$3,y=$4,cell_x=$5,cell_y=$6,realm=$7",x,y,WorldGrid.Cell(x),WorldGrid.Cell(y),realm);
    }
    public static bool Remove(NpgsqlConnection db,NpgsqlTransaction tx,long charId,long? expectedRevision=null)
    {
        var old=Lock(db,tx,charId);if(old is null)return false;
        if(expectedRevision is { } e && e!=old.Revision)throw new WorldObjectRevisionConflictException();
        var revision=NextRevision(db,tx);
        Exec(db,tx,"DELETE FROM world_objects WHERE char_id=$1",charId);
        Event(db,tx,charId,old.Kind,"remove",revision,old.X,old.Y,NowMs());
        return true;
    }
    public static WorldObject? Get(NpgsqlConnection db,NpgsqlTransaction? tx,long charId)=>Rows(db,tx,"SELECT "+Columns+" FROM world_objects WHERE char_id=$1",charId).SingleOrDefault();
    public static IReadOnlyList<WorldObject> GetMany(NpgsqlConnection db,NpgsqlTransaction? tx,IEnumerable<long> ids)
        =>Rows(db,tx,"SELECT "+Columns+" FROM world_objects WHERE char_id=ANY($1) ORDER BY char_id",ids.Distinct().ToArray());
    public static IReadOnlyList<WorldObject> All(NpgsqlConnection db,NpgsqlTransaction? tx,WorldObjectKind kind)
        =>Rows(db,tx,"SELECT "+Columns+" FROM world_objects WHERE kind=$1 ORDER BY char_id",WorldCharIds.Name(kind));
    // Grid index narrows by cell, then the exact rectangle filters positions.
    public static IReadOnlyList<WorldObject> Query(NpgsqlConnection db,NpgsqlTransaction? tx,WorldRect rect,params WorldObjectKind[] kinds)
    {
        var names=(kinds.Length==0?Enum.GetValues<WorldObjectKind>():kinds).Select(WorldCharIds.Name).ToArray();
        return Rows(db,tx,"SELECT "+Columns+" FROM world_objects WHERE cell_x BETWEEN $1 AND $2 AND cell_y BETWEEN $3 AND $4 AND x BETWEEN $5 AND $6 AND y BETWEEN $7 AND $8 AND kind=ANY($9) ORDER BY char_id",
            WorldGrid.Cell(rect.MinX),WorldGrid.Cell(rect.MaxX),WorldGrid.Cell(rect.MinY),WorldGrid.Cell(rect.MaxY),rect.MinX,rect.MaxX,rect.MinY,rect.MaxY,names);
    }
    public static IReadOnlyList<WorldObjectEvent> EventsAfter(NpgsqlConnection db,NpgsqlTransaction? tx,long cursor,int limit=256)
    {
        if(cursor<0 || limit is <1 or >4096)throw new ArgumentOutOfRangeException(nameof(limit));
        using var c=Cmd(db,tx,"SELECT id,char_id,kind,change,revision,x,y,created_ms FROM world_object_events WHERE id>$1 ORDER BY id LIMIT $2",cursor,limit);
        using var r=c.ExecuteReader();var list=new List<WorldObjectEvent>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),WorldCharIds.Parse(r.GetString(2)),r.GetString(3)=="remove",r.GetInt64(4),r.GetDouble(5),r.GetDouble(6),r.GetInt64(7)));
        return list;
    }

    private static WorldObject Mutate(NpgsqlConnection db,NpgsqlTransaction tx,long charId,long? expectedRevision,string? set,params object[] values)
    {
        var old=Lock(db,tx,charId)??throw new KeyNotFoundException("World object absent");
        if(expectedRevision is { } e && e!=old.Revision)throw new WorldObjectRevisionConflictException();
        var revision=NextRevision(db,tx);var now=NowMs();
        Exec(db,tx,"UPDATE world_objects SET "+(set is null?"":set+",")+"revision=$1,updated_ms=$2 WHERE char_id=$"+(values.Length+3),
            [revision,now,..values,charId]);
        var row=Get(db,tx,charId)!;
        Event(db,tx,charId,row.Kind,"upsert",revision,row.X,row.Y,now);
        return row;
    }
    private static WorldObject? Lock(NpgsqlConnection db,NpgsqlTransaction tx,long charId)=>Rows(db,tx,"SELECT "+Columns+" FROM world_objects WHERE char_id=$1 FOR UPDATE",charId).SingleOrDefault();
    private static long NextRevision(NpgsqlConnection db,NpgsqlTransaction tx)=>(long)Scalar(db,tx,"SELECT nextval('world_object_revision_seq')")!;
    private static void Event(NpgsqlConnection db,NpgsqlTransaction tx,long id,WorldObjectKind kind,string change,long revision,double x,double y,long now)
        =>Exec(db,tx,"INSERT INTO world_object_events(char_id,kind,change,revision,x,y,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7)",id,WorldCharIds.Name(kind),change,revision,x,y,now);
    private static void RequirePosition(double x,double y){if(!WorldGrid.Inside(x,y))throw new ArgumentOutOfRangeException(nameof(x),"Position outside the world");}
    public static string CanonicalPayload(string json)
    {
        using var doc=JsonDocument.Parse(string.IsNullOrWhiteSpace(json)?"{}":json);
        if(doc.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("World payload must be a JSON object");
        return doc.RootElement.GetRawText();
    }
    public static long NowMs()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private T Run<T>(Func<NpgsqlConnection,NpgsqlTransaction,T> action)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var result=action(db,tx);tx.Commit();return result;
    }
    private T Read<T>(Func<NpgsqlConnection,T> action){using var db=_data.OpenConnection();return action(db);}
    private static IReadOnlyList<WorldObject> Rows(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {
        using var c=Cmd(db,tx,sql,args);using var r=c.ExecuteReader();var list=new List<WorldObject>();
        while(r.Read())list.Add(new(r.GetInt64(0),WorldCharIds.Parse(r.GetString(1)),r.IsDBNull(2)?null:r.GetInt64(2),r.GetDouble(3),r.GetDouble(4),
            r.GetFloat(5),r.GetInt64(6),r.GetString(7),r.GetInt64(8),r.GetInt64(9)){Realm=r.FieldCount>10?r.GetInt32(10):0});
        return list;
    }
    public static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v??DBNull.Value);return c;}
    public static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] args){using var c=Cmd(db,tx,sql,args);return c.ExecuteScalar();}
    public static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] args){using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static string ReadMigration()
    {
        using var stream=typeof(WorldObjectRegistry).Assembly.GetManifestResourceStream("Rok.Persistence.Migrations.2001_world_objects.sql")
            ??throw new InvalidOperationException("Missing world registry migration");
        using var reader=new StreamReader(stream);return reader.ReadToEnd();
    }
}
