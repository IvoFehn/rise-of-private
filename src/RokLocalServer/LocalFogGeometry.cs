// Fog raster geometry of the original 1.1.12.20 client (read from FogMgr.ls / WorldMgr.ls bytecode).
// - WorldMgr proto 37 stores ApiEnterWorldMapAck.Width as worldMaxX and TerritoryGridWidth as
//   WorldMapData.TerritoryPerUnit.x.
// - FogMgr.RestoreMapSize (proto 6): MAP_SIZE = floor(worldMaxX / TerritoryPerUnit.x + 0.5).
//   FogMgr.HandleFogInfoNewNtf (proto 57) passes MAP_SIZE and the Unlocked bytes to
//   FogSystem.InitFogSystem; Width only replaces MAP_SIZE when ntf.ServerId differs from the own server.
// - Pos2Tile/Tile2Pos (protos 43/44) use the fixed 18-unit tile, independent of MAP_SIZE.
// With the server's TerritoryGridWidth 16 the client therefore expects a 450 x 450 raster
// (25313 bytes), not 7200/18 = 400. A 400 x 400 raster (20000 bytes) is read past its end as
// soon as a closed cell maps beyond bit 160000: the IndexOutOfRangeException in
// FogSystem.HasFogAt/InitFogSystem seen with a closed intro fog (client tests fresh-3/4).
// Cells with x or y >= WorldCells lie outside the 7200 world and are kept open.
// Bit layout (natively verified 2026-10-01): index = x * side + y, bit index % 8 of byte index / 8.
public static class LocalFogGeometry
{
    public const int WorldExtent=7200,TerritoryGrid=16,TileSize=18;
    public const int WorldCells=WorldExtent/TileSize; // 400 tiles inside the world
    public static int Side(int width=WorldExtent,int territoryGrid=TerritoryGrid)=>
        width>0 && territoryGrid>0?(int)Math.Floor(width/(double)territoryGrid+0.5):throw new ArgumentOutOfRangeException(nameof(width));
    public static int ClientSide=>Side();
    public static int Bytes(int side)=>checked(side*side+7)/8;
    public static int Index(int side,int x,int y)=>(uint)x<(uint)side && (uint)y<(uint)side?checked(x*side+y):throw new ArgumentOutOfRangeException(nameof(x));
    public static bool IsOpen(byte[] raster,int side,int x,int y){var i=Index(side,x,y);return (raster[i/8]&(1<<(i%8)))!=0;}
    public static void Set(byte[] raster,int side,int x,int y,bool open)
    {
        var i=Index(side,x,y);
        raster[i/8]=open?(byte)(raster[i/8]|(1<<(i%8))):(byte)(raster[i/8]&~(1<<(i%8)));
    }
    public static byte[] AllOpen(int side){var b=new byte[Bytes(side)];Array.Fill(b,byte.MaxValue);return b;}
    // Closed inside the world, open outside it (cells >= WorldCells) and in the unused padding bits.
    public static byte[] ClosedWorld(int side)
    {
        var b=AllOpen(side);
        var limit=Math.Min(side,WorldCells);
        for(var x=0;x<limit;x++)for(var y=0;y<limit;y++)Set(b,side,x,y,false);
        return b;
    }
    public static int Tile(double world)=>(int)Math.Floor(world/TileSize);
    // FogMgr.GetFadeGroupId (proto 52): the explore block of group size G containing tile t starts at floor(t/G)*G.
    public static int GroupStart(int tile,int groupSize)=>groupSize>0?(int)Math.Floor(tile/(double)groupSize)*groupSize:tile;
}
