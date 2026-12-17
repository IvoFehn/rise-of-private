using Npgsql;

// Own rule local-emoji-v1 (docs/local-rules/emoji.md): equipped map-emote slots per character and
// EmojiType (six entries, 0 = empty). A character without a stored row uses the configured default slots;
// the first equip/unequip stores the full row. Own additive table, created idempotently on first use.
public sealed partial class PostgresNativeGameStore
{
    private static readonly HashSet<string> EmojiSchemas=new();
    private static readonly object EmojiSchemaGate=new();

    private void EnsureEmojiSchema()
    {
        var id=_data.ConnectionString;
        lock(EmojiSchemaGate)
        {
            if(EmojiSchemas.Contains(id))return;
            using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
            Execute(db,tx,"SELECT pg_advisory_xact_lock(hashtext('local_emoji_slots'))");
            Execute(db,tx,"""
                CREATE TABLE IF NOT EXISTS local_emoji_slots(
                  character_id bigint NOT NULL REFERENCES characters(id),
                  emoji_type integer NOT NULL,
                  slots integer[] NOT NULL,
                  updated_ms bigint NOT NULL,
                  PRIMARY KEY(character_id,emoji_type))
                """);
            tx.Commit();EmojiSchemas.Add(id);
        }
    }

    public int[] EmojiSlots(int type,int[] defaults)
    {
        EnsureEmojiSchema();
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT slots FROM local_emoji_slots WHERE character_id=$1 AND emoji_type=$2",_character,type) is int[] stored
            ? LocalEmojiCatalog.Normalize(type,stored) : LocalEmojiCatalog.Normalize(type,defaults);
    }

    // Reads the current slots under the character lock, applies 'change' and stores the result when Code==0.
    public (int Code,int[] Before,int[] After) ChangeEmojiSlots(int type,int[] defaults,Func<int[],(int Code,int[] Slots)> change)
    {
        EnsureEmojiSchema();
        return WithLock((db,tx)=>
        {
            var before=Scalar(db,tx,"SELECT slots FROM local_emoji_slots WHERE character_id=$1 AND emoji_type=$2",_character,type) is int[] stored
                ? LocalEmojiCatalog.Normalize(type,stored) : LocalEmojiCatalog.Normalize(type,defaults);
            var (code,after)=change(before);
            if(code!=0)return(code,before,before);
            Execute(db,tx,"""
                INSERT INTO local_emoji_slots VALUES($1,$2,$3,$4)
                ON CONFLICT(character_id,emoji_type) DO UPDATE SET slots=excluded.slots,updated_ms=excluded.updated_ms
                """,_character,type,after,Now);
            return(0,before,after);
        });
    }
}
