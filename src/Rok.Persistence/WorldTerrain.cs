using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Rok.Persistence;

// Own rule local-world-terrain-v2 (docs/local-rules/world-core.md "Geländemaske"): blocked terrain of the home map,
// rasterized read-only from the original client map assets (MASS_Data/StreamingAssets, never copied into Git):
//   ez_data_map.lb   TextAsset <MapType>_map_data: 40 x 40 tiles of 180 units, each with the hash of its tile asset.
//   ez_data_tiles.lb TextAsset tile_<hash>: placed ground items of the tile (item index, tile-local x/z, rotation, scale).
//   ez_data_other.lb TextAsset ezRes_ground_items: item table (mesh name, local bounding box).
// Every placed item whose mesh is a mountain, lake, river (not a bridge) or canyon blocks the cells (6 units = one
// client map tile) whose centre lies inside its rotated and scaled bounding box. The original server collision map is
// unknown; the box is a conservative footprint. Witnesses: chf-scout-001 castle 2 (3465,5313) and endgame-015
// (X:1029 Y:312 = 6174,1872) stood on mountains in the client and are blocked; castle 1 (3465,5265) stays free.
public sealed class WorldTerrainMask
{
    public const double Cell=6;
    public const int Size=1200; // 7200 / 6
    public const string Revision="local-world-terrain-v2";
    private readonly bool[] _blocked;
    public IReadOnlyList<string> MapTypes {get;}
    public int BlockedCells {get;}
    public int Placements {get;}
    public WorldTerrainMask(bool[] blocked,IReadOnlyList<string> mapTypes,int placements)
    {
        if(blocked.Length!=Size*Size)throw new InvalidDataException("Terrain mask size mismatch");
        _blocked=blocked;MapTypes=mapTypes;Placements=placements;BlockedCells=blocked.Count(b=>b);
    }
    public bool BlockedCell(int i,int j)=>i<0 || j<0 || i>=Size || j>=Size || _blocked[j*Size+i];
    public bool BlockedAt(double x,double y)=>!WorldGrid.Inside(x,y) || BlockedCell((int)Math.Floor(x/Cell),(int)Math.Floor(y/Cell));
    // True when no blocked cell centre lies within 'clearance' units of the point (and the point's own cell is free).
    public bool Clear(double x,double y,double clearance)
    {
        if(BlockedAt(x,y))return false;
        var r=Math.Max(0,clearance);
        int i0=(int)Math.Floor((x-r)/Cell),i1=(int)Math.Floor((x+r)/Cell),j0=(int)Math.Floor((y-r)/Cell),j1=(int)Math.Floor((y+r)/Cell);
        for(var j=j0;j<=j1;j++)
            for(var i=i0;i<=i1;i++)
            {
                var dx=(i+0.5)*Cell-x;var dy=(j+0.5)*Cell-y;
                if(dx*dx+dy*dy<=r*r && BlockedCell(i,j))return false;
            }
        return true;
    }

    private static readonly ConcurrentDictionary<string,WorldTerrainMask> Cache=new(StringComparer.OrdinalIgnoreCase);
    // Default client folder: ROK_RETAINED_CLIENT_ROOT/MASS_Data/StreamingAssets (read-only).
    public static string ClientAssets(string? clientRoot=null)
    {
        var root=clientRoot??Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT");
        if(string.IsNullOrWhiteSpace(root))
            throw new InvalidDataException("worldMap.placement.terrain needs the original client (ROK_RETAINED_CLIENT_ROOT or terrain.clientRoot)");
        var dir=Path.Combine(root,"MASS_Data","StreamingAssets");
        if(!File.Exists(Path.Combine(dir,"ez_data_map.lb")))throw new InvalidDataException("Client map assets not found: "+dir);
        return dir;
    }
    public static WorldTerrainMask FromClient(string streamingAssets,IReadOnlyList<string> mapTypes)
    {
        if(mapTypes.Count==0)throw new InvalidDataException("Terrain needs at least one map type");
        var key=Path.GetFullPath(streamingAssets)+"|"+string.Join(",",mapTypes);
        return Cache.GetOrAdd(key,_=>Build(streamingAssets,mapTypes));
    }
    private static WorldTerrainMask Build(string dir,IReadOnlyList<string> mapTypes)
    {
        var mapCab=UnityBundle.ReadCabinet(Path.Combine(dir,"ez_data_map.lb"));
        var tileCab=UnityBundle.ReadCabinet(Path.Combine(dir,"ez_data_tiles.lb"));
        var otherCab=UnityBundle.ReadCabinet(Path.Combine(dir,"ez_data_other.lb"));
        var items=GroundItems.Parse(UnityBundle.TextAsset(otherCab,"ezRes_ground_items"));
        var tiles=UnityBundle.EzAssets(tileCab);
        var blocked=new bool[Size*Size];var placements=0;
        var parsedTiles=new Dictionary<uint,List<TileObject>>();
        foreach(var mapType in mapTypes)
        {
            var map=UnityBundle.TextAsset(mapCab,mapType+"_map_data");
            const int first=54,record=25;
            if(map.Length<first+1600*record)throw new InvalidDataException("Map data too short: "+mapType);
            for(var n=0;n<1600;n++)
            {
                var at=first+n*record;
                var hash=BinaryPrimitives.ReadUInt32LittleEndian(map.AsSpan(at));
                int tx=BinaryPrimitives.ReadUInt16LittleEndian(map.AsSpan(at+4)),ty=BinaryPrimitives.ReadUInt16LittleEndian(map.AsSpan(at+6));
                if(tx!=n%40 || ty!=n/40)throw new InvalidDataException("Unexpected map tile order in "+mapType);
                if(!parsedTiles.TryGetValue(hash,out var objects))
                {
                    if(!tiles.TryGetValue("tile_"+hash,out var tile))throw new InvalidDataException("Tile asset missing: tile_"+hash);
                    parsedTiles[hash]=objects=TileObjects(tile,items.Count);
                }
                foreach(var o in objects)
                {
                    var item=items[o.Item];
                    if(!item.Blocking)continue;
                    placements++;
                    Rasterize(blocked,tx*180+90+o.X,ty*180+90+o.Z,o.RotationDeg,o.ScaleX,o.ScaleZ,item);
                }
            }
        }
        return new WorldTerrainMask(blocked,mapTypes.ToArray(),placements);
    }
    private static void Rasterize(bool[] blocked,double cx,double cz,double rotationDeg,double sx,double sz,GroundItem item)
    {
        if(Math.Abs(sx)<1e-3 || Math.Abs(sz)<1e-3)return;
        var reach=Math.Sqrt(Math.Pow(Math.Max(Math.Abs(item.MinX),Math.Abs(item.MaxX))*Math.Abs(sx),2)+Math.Pow(Math.Max(Math.Abs(item.MinZ),Math.Abs(item.MaxZ))*Math.Abs(sz),2));
        var t=rotationDeg*Math.PI/180;var c=Math.Cos(t);var s=Math.Sin(t);
        int i0=Math.Max(0,(int)Math.Floor((cx-reach)/Cell)),i1=Math.Min(Size-1,(int)Math.Floor((cx+reach)/Cell));
        int j0=Math.Max(0,(int)Math.Floor((cz-reach)/Cell)),j1=Math.Min(Size-1,(int)Math.Floor((cz+reach)/Cell));
        for(var j=j0;j<=j1;j++)
            for(var i=i0;i<=i1;i++)
            {
                var dx=(i+0.5)*Cell-cx;var dz=(j+0.5)*Cell-cz;
                var lx=(dx*c-dz*s)/sx;var lz=(dx*s+dz*c)/sz;
                if(lx>=item.MinX && lx<=item.MaxX && lz>=item.MinZ && lz<=item.MaxZ)blocked[j*Size+i]=true;
            }
    }

    private readonly record struct TileObject(int Item,double X,double Z,double RotationDeg,double ScaleX,double ScaleZ);
    // Placed objects: 24-byte records (u16 item, u16 layer, u16 flags, half x, half y, half z, u16, half rotY, u16,
    // half scale x/y/z) directly after the tile header; the list is the longest run of valid records near the start.
    private static List<TileObject> TileObjects(byte[] tile,int itemCount)
    {
        bool Valid(int p,out TileObject o)
        {
            o=default;
            if(p+24>tile.Length)return false;
            int item=BinaryPrimitives.ReadUInt16LittleEndian(tile.AsSpan(p)),layer=BinaryPrimitives.ReadUInt16LittleEndian(tile.AsSpan(p+2));
            double H(int at)=>(double)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(tile.AsSpan(p+at)));
            double x=H(6),z=H(10),rot=H(14),sx=H(18),sz=H(22);
            if(item>=itemCount || layer>64 || !(x>-200 && x<200) || !(z>-200 && z<200) || !(Math.Abs(sx)>0.01 && Math.Abs(sx)<100) || !double.IsFinite(rot) || !double.IsFinite(sz))return false;
            o=new(item,x,z,rot,sx,sz);return true;
        }
        int bestStart=0,bestCount=0;
        for(var start=0;start<Math.Min(600,tile.Length);start++)
        {
            var n=0;
            while(Valid(start+24*n,out _))n++;
            if(n>bestCount){bestCount=n;bestStart=start;}
        }
        var list=new List<TileObject>(bestCount);
        for(var k=0;k<bestCount;k++){Valid(bestStart+24*k,out var o);list.Add(o);}
        return list;
    }

    private sealed record GroundItem(string Mesh,double MinX,double MinZ,double MaxX,double MaxZ,bool Blocking);
    private static class GroundItems
    {
        // Header: item count (u32 @38), string pool offset (u64 @54); 58-byte records from 70:
        // u32 type, u16 index, u16, u32, f32 bounds min x/y/z max x/y/z (@12), 6 bytes, u64 mesh name ref (@42), u64.
        public static List<GroundItem> Parse(byte[] b)
        {
            var count=BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(38));
            var pool=(int)BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(54));
            if(count<=0 || pool<=70 || pool>=b.Length)throw new InvalidDataException("Unexpected ground item table header");
            var names=new List<(int Start,int End,string Name)>();
            for(var p=pool;p<b.Length;)
            {
                if(!NameChar(b[p])){p++;continue;}
                var e=p;while(e<b.Length && NameChar(b[e]))e++;
                if(e-p>=8 && Encoding.ASCII.GetString(b,e-5,5)==".umsh")names.Add((p,e,Encoding.ASCII.GetString(b,p,e-p)));
                p=e;
            }
            string NameAt(long reference)
            {
                var at=reference-2;
                var lo=0;var hi=names.Count-1;
                while(lo<=hi){var mid=(lo+hi)/2;if(names[mid].Start<=at)lo=mid+1;else hi=mid-1;}
                return hi>=0 && at<names[hi].End?names[hi].Name:"";
            }
            var list=new List<GroundItem>(count);var unresolved=0;
            for(var k=0;k<count;k++)
            {
                var p=70+58*k;
                if(p+58>pool)break;
                if(BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p+4))!=(k&0xffff))throw new InvalidDataException("Unexpected ground item order at "+k);
                float F(int at)=>BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(p+12+4*at));
                var mesh=NameAt(BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(p+42)));
                if(mesh.Length==0)unresolved++;
                list.Add(new(mesh,F(0),F(2),F(3),F(5),Blocks(mesh)));
            }
            if(list.Count<count-1 || unresolved>count/100)throw new InvalidDataException($"Ground item table not understood ({list.Count}/{count}, unresolved {unresolved})");
            return list;
        }
        private static bool NameChar(byte c)=>c is >=(byte)'a' and <=(byte)'z' or >=(byte)'A' and <=(byte)'Z' or >=(byte)'0' and <=(byte)'9' or (byte)'_' or (byte)'.' or (byte)'-';
        private static bool Blocks(string mesh)=>(mesh.StartsWith("mountain_",StringComparison.Ordinal) || mesh.StartsWith("lake_",StringComparison.Ordinal) ||
            mesh.StartsWith("river_",StringComparison.Ordinal) || mesh.StartsWith("canyon_",StringComparison.Ordinal)) && !mesh.Contains("bridge",StringComparison.Ordinal);
    }
}

// Minimal reader for the client's UnityFS asset bundles (Unity 2022.3, LZ4/LZ4HC or uncompressed blocks) and the
// TextAssets in them whose content starts with the client's "ezfastbin" header.
public static class UnityBundle
{
    private static readonly byte[] EzMagic=[0x0e,0,0,0,(byte)'e',(byte)'z',(byte)'f',(byte)'a',(byte)'s',(byte)'t',(byte)'b',(byte)'i',(byte)'n',0];
    public static byte[] ReadCabinet(string path)
    {
        var d=File.ReadAllBytes(path);var p=0;
        string CStr(){var e=Array.IndexOf(d,(byte)0,p);var s=Encoding.ASCII.GetString(d,p,e-p);p=e+1;return s;}
        if(CStr()!="UnityFS")throw new InvalidDataException("Not a UnityFS bundle: "+path);
        var version=BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p));p+=4;CStr();CStr();
        p+=8;var compressedInfo=(int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p));var infoSize=(int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p+4));
        var flags=BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p+8));p+=12;
        if((flags&0x80)!=0)throw new InvalidDataException("Bundle block info at the end is not supported");
        if(version>=7)p=(p+15)&~15;
        var info=Decompress(d.AsSpan(p,compressedInfo),infoSize,(int)(flags&0x3f));p+=compressedInfo;
        if((flags&0x200)!=0)p=(p+15)&~15;
        var q=16;var blocks=BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(q));q+=4;
        using var data=new MemoryStream();
        for(var k=0;k<blocks;k++)
        {
            var size=(int)BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(q));var packed=(int)BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(q+4));
            var blockFlags=BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(q+8));q+=10;
            data.Write(Decompress(d.AsSpan(p,packed),size,blockFlags&0x3f));p+=packed;
        }
        var all=data.ToArray();
        var nodes=BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(q));q+=4;
        for(var k=0;k<nodes;k++)
        {
            var offset=BinaryPrimitives.ReadInt64BigEndian(info.AsSpan(q));var size=BinaryPrimitives.ReadInt64BigEndian(info.AsSpan(q+8));q+=20;
            var e=Array.IndexOf(info,(byte)0,q);var name=Encoding.ASCII.GetString(info,q,e-q);q=e+1;
            if(!name.EndsWith(".resS",StringComparison.Ordinal) && !name.EndsWith(".resource",StringComparison.Ordinal))return all.AsSpan((int)offset,(int)size).ToArray();
        }
        throw new InvalidDataException("No serialized file in bundle: "+path);
    }
    private static byte[] Decompress(ReadOnlySpan<byte> src,int size,int mode)=>mode switch
    {
        0=>src[..size].ToArray(),
        2 or 3=>Lz4Block(src,size),
        _=>throw new InvalidDataException("Unsupported bundle compression "+mode)
    };
    private static byte[] Lz4Block(ReadOnlySpan<byte> src,int size)
    {
        var dst=new byte[size];int i=0,o=0;
        while(i<src.Length)
        {
            var token=src[i++];var literal=token>>4;
            if(literal==15){byte b;do{b=src[i++];literal+=b;}while(b==255);}
            src.Slice(i,literal).CopyTo(dst.AsSpan(o));i+=literal;o+=literal;
            if(i>=src.Length)break;
            var offset=src[i]|src[i+1]<<8;i+=2;
            var match=token&15;
            if(match==15){byte b;do{b=src[i++];match+=b;}while(b==255);}
            match+=4;
            for(var k=0;k<match;k++,o++)dst[o]=dst[o-offset];
        }
        if(o!=size)throw new InvalidDataException("LZ4 size mismatch");
        return dst;
    }
    // The content of the TextAsset 'name' (m_Name, aligned, m_Script length + bytes) that starts with the ezfastbin header.
    public static byte[] TextAsset(byte[] cab,string name)
    {
        var key=Encoding.ASCII.GetBytes(name);var span=cab.AsSpan();var from=0;
        while(true)
        {
            var hit=span[from..].IndexOf(key);
            if(hit<0)throw new InvalidDataException("Client text asset not found: "+name);
            var i=from+hit;from=i+1;
            if(i<4 || BinaryPrimitives.ReadInt32LittleEndian(span[(i-4)..])!=key.Length)continue;
            for(var pad=0;pad<4;pad++)
            {
                var j=i+key.Length+pad;
                if(j+4+EzMagic.Length>cab.Length)break;
                var size=BinaryPrimitives.ReadInt32LittleEndian(span[j..]);
                if(size>EzMagic.Length && j+4+size<=cab.Length && span.Slice(j+4,EzMagic.Length).SequenceEqual(EzMagic))return span.Slice(j+4,size).ToArray();
            }
        }
    }
    // All ezfastbin TextAssets of a serialized file by name.
    public static Dictionary<string,byte[]> EzAssets(byte[] cab)
    {
        var result=new Dictionary<string,byte[]>(StringComparer.Ordinal);var span=cab.AsSpan();var from=0;
        while(true)
        {
            var hit=span[from..].IndexOf(EzMagic);
            if(hit<0)return result;
            var start=from+hit;from=start+1;
            if(start<8)continue;
            var size=BinaryPrimitives.ReadInt32LittleEndian(span[(start-4)..]);
            if(size<EzMagic.Length || start+size>cab.Length)continue;
            for(var pad=0;pad<4;pad++)
            {
                var end=start-4-pad;string? name=null;
                for(var len=1;len<=200 && end-len-4>=0;len++)
                {
                    if(BinaryPrimitives.ReadInt32LittleEndian(span[(end-len-4)..])!=len)continue;
                    var candidate=span.Slice(end-len,len);
                    if(candidate.ToArray().All(c=>c is >=0x21 and <0x7f)){name=Encoding.ASCII.GetString(candidate);break;}
                }
                if(name is not null){result.TryAdd(name,span.Slice(start,size).ToArray());break;}
            }
        }
    }
}

// Own rule local-world-terrain-npc-v1: server-spawned home-map objects that must not stand on blocked terrain.
public enum WorldTerrainObject { Barbarian, Resource, Fort, Flag, Fortress }
// Terrain clearance per object kind (world units; 6 = one client map tile). Smaller than the castle clearance (24): the
// objects are smaller than a city (map radius barbarian/field 1-3, fort 6, alliance flag 6, fortress 12).
public sealed record WorldObjectTerrainClearance(double Barbarian,double Resource,double Fort,double Flag,double Fortress)
{
    public static WorldObjectTerrainClearance Default {get;}=new(6,6,12,6,12);
    public double For(WorldTerrainObject kind)=>kind switch
    {
        WorldTerrainObject.Barbarian=>Barbarian,WorldTerrainObject.Resource=>Resource,WorldTerrainObject.Fort=>Fort,
        WorldTerrainObject.Flag=>Flag,WorldTerrainObject.Fortress=>Fortress,_=>throw new ArgumentOutOfRangeException(nameof(kind))
    };
    public static WorldObjectTerrainClearance FromJson(JsonElement e)
    {
        var d=Default;
        if(e.ValueKind!=JsonValueKind.Object)return d;
        double D(string name,double fallback)=>e.TryGetProperty(name,out var v)?v.GetDouble():fallback;
        var c=new WorldObjectTerrainClearance(D("barbarian",d.Barbarian),D("resource",d.Resource),D("fort",d.Fort),D("flag",d.Flag),D("fortress",d.Fortress));
        if(new[]{c.Barbarian,c.Resource,c.Fort,c.Flag,c.Fortress}.Any(v=>!double.IsFinite(v) || v<0 || v>60))
            throw new InvalidDataException("Invalid worldMap.placement.terrain.objectClearance");
        return c;
    }
}

// worldMap.placement.terrain: { "mapTypes": [...], "clearance": 12, "objectClearance": {...}, "clientRoot": optional }.
public sealed record WorldTerrainSettings(IReadOnlyList<string> MapTypes,double Clearance,string? ClientRoot)
{
    public WorldObjectTerrainClearance ObjectClearance {get;init;}=WorldObjectTerrainClearance.Default;
    public static WorldTerrainSettings? FromJson(JsonElement e)
    {
        if(e.ValueKind!=JsonValueKind.Object)return null;
        if(e.TryGetProperty("enabled",out var on) && !on.GetBoolean())return null;
        var maps=e.TryGetProperty("mapTypes",out var m)?m.EnumerateArray().Select(x=>x.GetString()??"").ToArray():["Sever_Map_G1_1_v2"];
        var clearance=e.TryGetProperty("clearance",out var c)?c.GetDouble():12;
        if(maps.Length==0 || maps.Any(x=>!System.Text.RegularExpressions.Regex.IsMatch(x,"^[A-Za-z0-9_]{1,64}$")) || !double.IsFinite(clearance) || clearance<0 || clearance>60)
            throw new InvalidDataException("Invalid worldMap.placement.terrain");
        var objects=e.TryGetProperty("objectClearance",out var o)?WorldObjectTerrainClearance.FromJson(o):WorldObjectTerrainClearance.Default;
        return new(maps,clearance,e.TryGetProperty("clientRoot",out var r)?r.GetString():null){ObjectClearance=objects};
    }
    public WorldTerrainMask Load()=>WorldTerrainMask.FromClient(WorldTerrainMask.ClientAssets(ClientRoot),MapTypes);
}
