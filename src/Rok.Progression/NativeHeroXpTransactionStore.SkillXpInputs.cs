using System.Collections.ObjectModel;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

public sealed partial class NativeHeroXpTransactionStore
{
    // Once skill histories are admitted, an XP journal must also prove its
    // actual predecessors. A valid projection alone cannot hide damage to an
    // earlier skill behind an XP boundary. Default historical mode is retained.
    [ThreadStatic] private static HashSet<(NpgsqlTransaction Tx,long Character,string Key)>? _activeSkillXp;
    private void VerifySkillEraXpInputs(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,NativeHeroDocument before,ReadOnlyCollection<NativeItemDocument> items,long heroRevision,long inventoryRevision)
    {
        var active=_activeSkillXp??=new();var token=(tx,character,key);
        if(!active.Add(token))throw new InvalidDataException("Cyclic skill-era XP provenance");
        try
        {
            var heroKey=S(Complete(Rows(db,tx,"SELECT operation_key FROM native_hero_operations WHERE character_id=$1 AND hero_id=$2 AND revision=$3",character,before.HeroId,heroRevision)),0);
            if(heroKey==key)throw new InvalidDataException("XP cannot be its own input hero");var hero=HeroEvent(db,tx,character,heroKey);
            if(hero.Document!=before || hero.Revision!=heroRevision)throw new InvalidDataException("XP input hero differs from its immutable predecessor");
            var latestKey=S(Complete(Rows(db,tx,"SELECT operation_key FROM native_item_operations WHERE character_id=$1 AND revision=$2",character,inventoryRevision)),0);
            if(latestKey==key || ItemEvent(db,tx,character,latestKey).Event.Revision!=inventoryRevision)throw new InvalidDataException("XP input inventory predecessor differs");
            foreach(var item in items)
            {
                var selector=JsonSerializer.Serialize(new[]{new{Id=item.Id}});
                var itemKey=S(Complete(Rows(db,tx,"SELECT operation_key FROM native_item_operations WHERE character_id=$1 AND revision<=$2 AND result_items @> $3::jsonb ORDER BY revision DESC LIMIT 1",character,inventoryRevision,selector)),0);
                if(itemKey==key || ItemEvent(db,tx,character,itemKey).Items.SingleOrDefault(x=>x.Id==item.Id)!=item)throw new InvalidDataException("XP input item differs from its latest immutable predecessor");
            }
        }
        finally{active.Remove(token);if(active.Count==0)_activeSkillXp=null;}
    }
}
