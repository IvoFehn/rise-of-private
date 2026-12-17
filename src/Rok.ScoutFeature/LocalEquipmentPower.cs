using Npgsql;

namespace Rok.PowerV131;

// Own rule local-equipment-v1: power of EQUIPPED equipment only, as the original
// client hero power view sums it (equipment_equipment.Power, or equipment_talent.Power
// for a special talent, plus equipment_Awakebuff.Power of every awakened level).
public sealed partial class NativePowerStore
{
    public LocalEquipmentRules? Equipment {get;set;}
    private long ProjectEquipment(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalEquipmentRules rules,IReadOnlyCollection<int> heroes)
    {
        using(var exists=new NpgsqlCommand("SELECT to_regclass('public.local_equipment_items') IS NOT NULL",db,tx))
            if(exists.ExecuteScalar() is not true)return 0;
        long total=0;
        using var cmd=new NpgsqlCommand("SELECT cfg_id,talent_tree,awake_level,hero_id FROM local_equipment_items WHERE character_id=$1 AND hero_id IS NOT NULL ORDER BY equip_id",db,tx);
        cmd.Parameters.AddWithValue(character);using var reader=cmd.ExecuteReader();
        while(reader.Read())
        {
            if(!heroes.Contains(reader.GetInt32(3)))throw new InvalidDataException("Equipment worn by an unowned commander");
            total=checked(total+rules.Power(reader.GetInt32(0),reader.GetInt32(1),reader.GetInt32(2)));
        }
        return total;
    }
}
