using Npgsql;
using Rok.Progression;

namespace Rok.Skills;

public sealed partial class NativeHeroSkillTransactionStore
{
    bool INativeSkillProgressionHistory.IsBoundTo(NativeHeroXpTransactionStore legacy)=>ReferenceEquals(_legacy,legacy);
    NativeSkillHistoryPair INativeSkillProgressionHistory.VerifySkillPair(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key)
    {
        var actual=new NpgsqlConnectionStringBuilder(db.ConnectionString);var configured=new NpgsqlConnectionStringBuilder(_data.ConnectionString);
        if(tx.Connection!=db || actual.Host!=configured.Host || actual.Port!=configured.Port || actual.Database!=configured.Database || actual.Username!=configured.Username)throw new UnauthorizedAccessException("Skill witness must use its configured owned database/transaction");
        Schemas(db,tx,true);var account=Scalar(db,tx,"SELECT account_id FROM characters WHERE id=$1",character) as long? ??throw new UnauthorizedAccessException("Skill character absent");Own(db,tx,account,character,false);
        var r=Load(db,tx,account,character,key,"stored").Result;
        return new(new(r.ItemEventId,r.ItemRevision,Array.AsReadOnly(new[]{r.Item}),key,r.CommittedMs),new(r.HeroEventId,r.HeroRevision,r.Hero,key,NativeHeroSkillRules.Source,r.CommittedMs));
    }
    NativeProgressionBootstrap INativeSkillProgressionHistory.ReadSkillCombinedBootstrap(long account,long character)=>ReadCombinedBootstrap(account,character);
    NativeProgressionDeliveryBatch INativeSkillProgressionHistory.ReadSkillCombinedDelivery(long account,long character,NativeProgressionCursor cursor,int limit)
    {
        var page=ReadCombinedDeliveryAfter(account,character,cursor,limit);
        return new(page.Before,page.After,Array.AsReadOnly(page.Events.Select(e=>new NativeProgressionDeliveryEvent(e.OperationKey,e.CreatedMs,e.Items,e.Hero,e.Xp,e.Page)).ToArray()));
    }
}
