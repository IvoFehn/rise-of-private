// local-hero-march-state-v1 (docs/local-rules/hero-march-state.md): the original client offers only commanders
// whose HeroInfo.State is HeroStateHome (HeroHandler:IsHeroInHome, UIObjectSendTroopsMain). A commander on an
// active march is HeroStateMove; the connection pushes ApiHeroUpdateNtf when a march leaves or settles home.
public sealed partial class LocalMarchService
{
    public const int HeroStateHome=1,HeroStateMove=3;
    public IReadOnlySet<int> BusyHeroIds(long character)=>Read(db=>BusyHeroes(db,null,character));
    // Commanders of own marches that left or settled home in these events; the connection sends their full
    // documents (retained + overlay, as ApiHeroListAck), so commanders without an overlay document change too.
    public IReadOnlySet<int> HeroStateIds(long character,IReadOnlyList<LocalMarchEvent> events)
    {
        var ids=new HashSet<int>();
        foreach(var e in events)
            if(e.Kind is "dispatch" or "home" && e.MarchId>0 && Get(e.MarchId) is { } m && m.Character==character)
                foreach(var h in m.Heroes)ids.Add(h.HeroId);
        return ids;
    }
    // Login/hero list: retained and overlay documents carry the derived state.
    public static void ApplyHeroStates(IReadOnlySet<int> busy,IEnumerable<Dictionary<string,object?>> heroes)
    {
        foreach(var hero in heroes)
        {
            var id=Convert.ToInt32(hero["HeroId"]);
            if(busy.Contains(id))hero["State"]=HeroStateMove;
            else if(hero.GetValueOrDefault("State") is int s && s==HeroStateMove)hero["State"]=HeroStateHome;
        }
    }
}
