using Npgsql;

// feature/fresh-start: a server on an empty database (scripts/New-EmptyDatabase.ps1)
// has no retained roles. Existing databases keep their exact previous behaviour.
public static class FreshStart
{
    // Only the given (account,character) pairs whose character row exists. An existing
    // character with a different owner is still passed on (and refused by the caller).
    public static (long Account,long Character)[] ExistingActors(string connection,IEnumerable<(long Account,long Character)> actors)
    {
        var wanted=actors.ToArray();
        using var db=new NpgsqlConnection(connection);db.Open();
        using var cmd=new NpgsqlCommand("SELECT id FROM characters WHERE id=ANY($1)",db);
        cmd.Parameters.AddWithValue(wanted.Select(a=>a.Character).ToArray());
        var present=new HashSet<long>();
        using(var reader=cmd.ExecuteReader())while(reader.Read())present.Add(reader.GetInt64(0));
        return wanted.Where(a=>present.Contains(a.Character)).ToArray();
    }
}

// DI default store when no fixed SDK role exists. Every gateway session is bound to the
// actor of its own validated token (NativeDispatcherDirectory); an unbound call refuses.
public sealed class FreshStartNoActorStore : INativeGameStore
{
    private static UnauthorizedAccessException Refuse()=>new("No fixed role; sign in with a local account");
    public long PlayerId=>0;
    public string AppUid=>"0";
    public CityState Login(string nickname)=>throw Refuse();
    public CityState LoginNative(string nickname)=>throw Refuse();
    public CityState? City(string cityKey)=>throw Refuse();
    public NativeArmy Army(string cityKey)=>throw Refuse();
    public object[] StarterBuildings(string cityKey)=>throw Refuse();
    public ActionResult UpgradeNativeCityHall(string cityKey)=>throw Refuse();
    public bool SaveTutorialState(string cityKey,string value)=>throw Refuse();
    public string TutorialState(string cityKey)=>throw Refuse();
    public NativeFarm? Farm(string cityKey)=>throw Refuse();
    public NativeFarmResult CreateFarm(string cityKey,int x,int y,bool instant)=>throw Refuse();
    public NativeFarmResult ReapFarm(string cityKey)=>throw Refuse();
    public NativeFarm? CompleteFarm(string cityKey)=>throw Refuse();
    public NativeWorldMarch? WorldMarch(string cityKey)=>throw Refuse();
    public NativeWorldMarchResult DispatchWorldMarch(string cityKey,int count,float x,float y)=>throw Refuse();
}
