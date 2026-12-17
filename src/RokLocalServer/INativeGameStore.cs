// The legacy AccountId property on CityState identifies a city. PostgreSQL
// implementations bind that key to one owned character, never to a nickname.
public interface INativeGameStore
{
    long PlayerId { get; }
    string AppUid { get; }
    CityState Login(string nickname);
    CityState LoginNative(string nickname);
    CityState? City(string cityKey);
    NativeArmy Army(string cityKey);
    object[] StarterBuildings(string cityKey);
    ActionResult UpgradeNativeCityHall(string cityKey);
    bool SaveTutorialState(string cityKey,string value);
    string TutorialState(string cityKey);
    NativeFarm? Farm(string cityKey);
    NativeFarmResult CreateFarm(string cityKey,int x,int y,bool instant);
    NativeFarmResult ReapFarm(string cityKey);
    NativeFarm? CompleteFarm(string cityKey);
    NativeWorldMarch? WorldMarch(string cityKey);
    NativeWorldMarchResult DispatchWorldMarch(string cityKey,int count,float x,float y);
}
