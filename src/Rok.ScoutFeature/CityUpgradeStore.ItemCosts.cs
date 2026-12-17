using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Inventory;

namespace Rok.CityUpgradeV286;

// Own rule local-building-items-v1 (docs/local-rules/building-items.md): building upgrade rows
// whose only special cost is one original item (building_Building ItemType1 x ItemCnt1), e.g.
// City Hall 25 and every Level 25 row (item 110), Castle 17 (item 109), Watchtower 8 (item 145),
// Formation 46 (item 60019). Admitted only with buildings.admitItemCostRows.
// - Normal upgrade: the full item count must be owned (non-expiring stack), otherwise
//   "insufficient-upgrade-items" (ApiCommAck GsItemCntLimit 121, "Du hast nicht genügend Gegenstände").
// - Instant upgrade (Seckill): owned items up to the count are consumed, the shortfall is paid
//   in gems at shop_shop RealPrice per item, exactly as UIObjectUpgradeBuilding.SetResUIObjs
//   (proto 15) adds (ItemCnt1 - owned) * ShopHandler.GetCurrentPrice(ItemType1) to instGem.
// - The items are taken in the SAME transaction as resources, building state and job through
//   the shared inventory continuation (kind local-building-items-v1); the job terms carry
//   "itemCost" with the operation key, so every item change is bound to its upgrade job.
// - A running upgrade that consumed items cannot be cancelled (no item refund rule known).
public sealed partial class CityUpgradeStore
{
    public const string BuildingItemKind="local-building-items-v1";
    public const string BuildingItemRevision="local-building-items-v1";

    internal sealed record ItemCostPlan(int ItemId,long Required,long Owned,long Consumed,long Shortfall,long UnitGems,long Gems,string OperationKey);
    public sealed record BuildingItemTerms(string Revision,string BuildingId,int Type,int ToLevel,int ItemId,long Required,long Consumed);

    // Row item cost or null. A half-filled pair (one of ItemType1/ItemCnt1 zero) is not an item cost.
    internal static (int ItemId,long Count)? RowItemCost(Dictionary<string,JsonElement> row)
        =>row["ItemType1"].GetInt64()>0 && row["ItemCnt1"].GetInt64()>0?((int)row["ItemType1"].GetInt64(),row["ItemCnt1"].GetInt64()):null;

    // Special fields other than the item pair stay refused; an item pair only with the own rule and an inventory.
    private bool SpecialUpgradeRefused(Dictionary<string,JsonElement> row)
    {
        if(N(row,"Enable")!=1 || new[]{"LostLand","TimeLimit","Crystal","Amber","Gem","NeedBagItem"}.Any(k=>N(row,k)!=0))return true;
        if(N(row,"ItemType1")==0 && N(row,"ItemCnt1")==0)return false;
        return RowItemCost(row) is null || LocalGameRules.Current is not {AdmitItemCostRows:true} || _speedups is null;
    }

    // Reads the owned stack inside the caller's transaction; returns the plan or a refusal reason.
    private (ItemCostPlan? Plan,string? Denial) PlanItemCost(NpgsqlConnection db,NpgsqlTransaction tx,long character,string building,int toLevel,
        (int ItemId,long Count) cost,bool instant,long now)
    {
        long owned=0;
        using(var c=Cmd(db,tx,"SELECT item_count,expire_raw FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,cost.ItemId))
        using(var r=c.ExecuteReader())
            if(r.Read())
            {
                if(!r.IsDBNull(1))return(null,"upgrade-item-expiry-unknown");
                owned=r.GetInt64(0);
            }
        if(owned<0)throw new InvalidDataException("Negative owned item stack");
        if(owned<cost.Count && !instant)return(null,"insufficient-upgrade-items");
        var consumed=Math.Min(owned,cost.Count);var shortfall=cost.Count-consumed;
        long unit=0;
        if(shortfall>0)
        {
            if(LocalShopRules.ItemShop?.Find(cost.ItemId) is not {UnitGems:>0} quote)return(null,"unpriced-upgrade-item");
            unit=quote.UnitGems;
        }
        var key="building-item:"+NativeItemDocumentCodec.Hash(building)[..16]+":"+toLevel.ToString(CultureInfo.InvariantCulture)+":"+now.ToString(CultureInfo.InvariantCulture);
        return(new(cost.ItemId,cost.Count,owned,consumed,shortfall,unit,checked(shortfall*unit),key),null);
    }

    private static string WithItemTerms(string terms,ItemCostPlan plan)
    {
        var node=JsonNode.Parse(terms)!.AsObject();
        node["itemCost"]=new JsonObject
        {
            ["revision"]=BuildingItemRevision,["itemId"]=plan.ItemId,["required"]=plan.Required,["owned"]=plan.Owned,
            ["consumed"]=plan.Consumed,["shortfall"]=plan.Shortfall,["unitGems"]=plan.UnitGems,["gems"]=plan.Gems,
            ["operationKey"]=plan.OperationKey
        };
        return node.ToJsonString();
    }

    // Captured item terms must match the original row; rows without item cost carry none.
    internal static void ValidateItemTerms(Dictionary<string,JsonElement> row,JsonElement terms)
    {
        var cost=RowItemCost(row);
        var has=terms.TryGetProperty("itemCost",out var item);
        if(cost is null){if(has)throw new InvalidDataException("Item terms on a row without item cost");return;}
        if(!has)throw new InvalidDataException("Item-cost row without captured item terms");
        long L(string k)=>item.GetProperty(k).GetInt64();
        if(item.GetProperty("revision").GetString()!=BuildingItemRevision || L("itemId")!=cost.Value.ItemId || L("required")!=cost.Value.Count ||
           L("consumed")<0 || L("shortfall")<0 || L("consumed")+L("shortfall")!=L("required") || L("consumed")>L("owned") ||
           L("gems")!=checked(L("shortfall")*L("unitGems")) || L("shortfall")>0 && !terms.TryGetProperty("instant",out _) ||
           !System.Text.RegularExpressions.Regex.IsMatch(item.GetProperty("operationKey").GetString()??"","^building-item:[0-9a-f]{16}:[0-9]{1,2}:[0-9]{1,15}$"))
            throw new InvalidDataException("Captured item cost changed");
    }

    // True when the captured terms consumed owned items (the job is bound to an inventory change).
    public static bool ConsumedItems(string terms)
    {
        using var doc=JsonDocument.Parse(terms);
        return doc.RootElement.TryGetProperty("itemCost",out var item) && item.GetProperty("consumed").GetInt64()>0;
    }

    private NativeItemContinuationCommand ItemCommand(long account,long character,long revision,long now,string building,int type,int toLevel,ItemCostPlan plan)
        =>_speedups!.Inventory.Command(account,character,plan.OperationKey,revision,now,BuildingItemKind,
            [new NativeItemCountChange(plan.ItemId,plan.Owned,checked(plan.Owned-plan.Consumed))],
            JsonSerializer.SerializeToElement(new BuildingItemTerms(BuildingItemRevision,building,type,toLevel,plan.ItemId,plan.Required,plan.Consumed)));
}
