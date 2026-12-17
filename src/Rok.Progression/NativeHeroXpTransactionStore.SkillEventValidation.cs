using System.Data;
using Npgsql;

namespace Rok.Progression;

public sealed partial class NativeHeroXpTransactionStore
{
    // Mixed page/normal/skill ancestry shares immutable predecessors. Reuse
    // only completed witnesses in this physical SQL transaction, with the same
    // fixed snapshot or actor lock used by the accepted XP cache.
    private T CachedSkillHistoryEvent<T>(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,
        Func<SkillValidationContext,Dictionary<(long Character,string Key),T>> results,
        Func<SkillValidationContext,HashSet<(long Character,string Key)>> active,Func<T> validate)
    {
        if(_skillHistory is null)return validate();
        var context=SkillValidation(db,tx);
        if(tx.IsolationLevel is not (IsolationLevel.RepeatableRead or IsolationLevel.Serializable) && !context.LockedActors.Contains(character))return validate();
        var token=(character,key);var done=results(context);
        if(done.TryGetValue(token,out var old))return old;
        var stack=active(context);
        if(!stack.Add(token))throw new InvalidDataException("Cyclic mixed progression witness history");
        try{var result=validate();done.Add(token,result);return result;}
        finally{stack.Remove(token);}
    }
}
