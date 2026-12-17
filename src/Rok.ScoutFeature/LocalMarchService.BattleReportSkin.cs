// Own rule local-battle-report-skin-v1 (core-100, docs/local-rules/items.md "Kampfbericht-Skin"): the battle-report skin
// (skin_Battlereport, category battlereport of local-city-skins-v2) is shown by client 1.1.12.20 only through
// ApiLiveBattleReportNtf (1015){CharId, EvaluationId, SkinId}: NetCallbacks -> MapUIMgr.ShowBroadcastInfo (fn 44) checks the
// Tactical view level, WorldMapHandler.GetChar(CharId).captain (a march with commanders), the skin config and the
// "broadcast_<resName>" asset, then MapUIBroadcast shows the banner with both commanders, the evaluation text
// (battlereport_Evaluation.EvaluationText by ID) and the player name over the march (WorldMgr.FindObjForId(CharId)).
// Own rule: after a battle WON by a march whose owner has a battle-report skin equipped, 1015 goes to every view of the
// battle position (same audience as AttackNtf) with CharId = the winning march, EvaluationId = the battlereport_Evaluation row
// of the kill points of that battle (Type 1 single march, 2 rally; KillPointsLow < points <= KillPointsHigh; points = killed
// enemy units, own rule) and SkinId = the equipped skin. Without an equipped skin nothing is sent.
public sealed partial class LocalMarchService
{
    // battlereport_Evaluation (1.1.12.20): (ID, Type, KillPointsLow, KillPointsHigh).
    internal static readonly (int Id,int Type,long Low,long High)[] BattleReportEvaluations=
    [
        (1,1,100_000,1_000_000_000),(2,1,35_000,100_000),(3,1,10_000,35_000),(4,1,500,10_000),(5,1,0,500),
        (6,2,5_000_000,1_000_000_000),(7,2,1_750_000,5_000_000),(8,2,800_000,1_750_000),(9,2,400_000,800_000),(10,2,0,400_000)
    ];
    internal static int BattleReportEvaluation(int type,long killPoints)
    {
        foreach(var e in BattleReportEvaluations)
            if(e.Type==type && killPoints>e.Low && killPoints<=e.High)return e.Id;
        return BattleReportEvaluations.Where(e=>e.Type==type).OrderBy(e=>e.Low).First().Id; // 0 points: lowest row
    }
    // Test hook (component checks) and log text of the last broadcast.
    internal Func<long,int>? BattleReportSkinOf{get;set;}
    private int EquippedBattleReportSkin(long character)=>BattleReportSkinOf?.Invoke(character)
        ??LocalCitySkinStore.Current?.EquippedSkinId(character,LocalSkinCategories.BattleReport)??0;
    internal byte[]? BattleReportFrame(long character,long marchId,int type,long killPoints)
    {
        if(character<=0 || marchId<=0)return null;
        var skin=EquippedBattleReportSkin(character);
        if(skin<=0)return null;
        var evaluation=BattleReportEvaluation(type,killPoints);
        _logger?.LogInformation("Battle report skin broadcast: character {Character}, march {March}, skin {Skin}, evaluation {Evaluation} ({Points} kill points)",
            character,marchId,skin,evaluation,killPoints);
        return _protocol.Frame("ApiLiveBattleReportNtf",new Dictionary<string,object?>{["CharId"]=marchId,["EvaluationId"]=evaluation,["SkinId"]=skin});
    }
}
