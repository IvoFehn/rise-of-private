// Reconstructed from the retained own Hall4 progression DLL; fresh native acceptance required.
using Npgsql;
namespace Rok.Progression;
public sealed partial class NativeHeroXpTransactionStore
{
    private NativeQuestRewardStore? _questRewards;
    private readonly Action<NpgsqlConnection,NpgsqlTransaction,long,long,string,string,string,string>? _powerObserver;
    private readonly Action<NpgsqlConnection,NpgsqlTransaction,long,long,string,string,string,string>? _talentPowerObserver;
    public void BindQuestRewards(NativeQuestRewardStore rewards)
    {
        if (!rewards.IsBoundTo(this) || _questRewards is not null && _questRewards != rewards)
            throw new InvalidOperationException("Quest reward history must share this exact progression instance");
        _questRewards=rewards;
    }
}
