using System.Globalization;
using Npgsql;
using Rok.CharacterInitialization;
using Rok.Persistence;
using Rok.PowerV131;

public sealed record NativeCharacterInitResult(bool Success,string Code,CharacterInitialization? State,NativeSpawn? Spawn);

// WP3: ApiCivilizationInitReq(18) for a role awaiting its civilization. One
// transaction writes the own start state (new-character-v1, optional
// fte-skip), the original start commander, a distinct spawn tile and the
// power baseline. Repeating the request after success replays the state.
public sealed class NativeCharacterInitializer(string connection,NewCharacterRules rules,NativeHeroStateStore heroes,
    OwnedRoleSelectionStore selections,NativePowerStore power,int kingdom,ILogger<NativeCharacterInitializer>? logger=null) : IAsyncDisposable
{
    private readonly CharacterInitializationStore _store=new(connection);
    private readonly NpgsqlDataSource _data=NpgsqlDataSource.Create(connection);
    public NewCharacterRules Rules=>rules;

    public void InitializeSchema()
    {
        _store.InitializeSchema().GetAwaiter().GetResult();
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        NativeCharacterSpawns.Initialize(db,tx);tx.Commit();
    }

    public NativeCharacterInitResult Initialize(INativeGameStore? actor,VersionedProtocolAdapter.GatewayFrame request)
    {
        if(actor is not PostgresNativeGameStore postgres || !long.TryParse(actor.AppUid,NumberStyles.None,CultureInfo.InvariantCulture,out var account))
            return new(false,"no-owned-postgres-role",null,null);
        // Original CivilizationChoose_Info admits exactly ids 1..15.
        if(request.Fields?.GetValueOrDefault("Civilization") is not int civilization || civilization is <1 or >15 || !rules.Civilizations.ContainsKey(civilization))
            return new(false,"invalid-civilization",null,null);
        var character=checked(postgres.PlayerId-1_000_000);
        var profile=postgres.Profile;
        if(!profile.AwaitingCivilization || profile.KingdomId!=kingdom)return new(false,"role-not-awaiting-civilization",null,null);
        var selection=selections.Read(account).GetAwaiter().GetResult();
        if(selection is null || selection.CharacterId!=character || selection.KingdomId!=kingdom)return new(false,"role-not-selected",null,null);
        var state=rules.Build(civilization);
        var grid=new NativeSpawnGrid(rules.Spawn.TileSize,rules.Spawn.DefaultX,rules.Spawn.DefaultY,rules.Spawn.Border,rules.Revision);
        NativeSpawn? spawn=null;
        try
        {
            var result=_store.Complete(account,kingdom,character,selection.Revision,state,default,(db,tx)=>
            {
                var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                // Tutorial farm production starts at initialization, not at epoch.
                using(var farm=new NpgsqlCommand("UPDATE buildings SET build_end_ms=$2,updated_ms=$2 WHERE character_id=$1 AND id=$3",db,tx))
                {farm.Parameters.AddWithValue(character);farm.Parameters.AddWithValue(now);farm.Parameters.AddWithValue(NewCharacterRules.FarmId);farm.ExecuteNonQuery();}
                heroes.WriteInitialSnapshot(db,tx,account,character,"new-character-v1:start-hero",rules.HeroDocument(civilization),0);
                spawn=NativeCharacterSpawns.Assign(db,tx,character,kingdom,grid);
                power.ObserveNewCharacter(db,tx,account,character);
            }).GetAwaiter().GetResult();
            if(!result.Created)
            {
                using var db=_data.OpenConnection();spawn=NativeCharacterSpawns.Read(db,null,character);
            }
            logger?.LogInformation("Native character initialized: civilization={Civilization} revision={Revision} created={Created}",result.Civilization,result.RuleRevision,result.Created);
            return new(true,result.Created?"initialized":"replayed",result,spawn);
        }
        catch(Exception error) when(error is InvalidOperationException or UnauthorizedAccessException or ArgumentException or NativeHeroRevisionConflictException or NotSupportedException or InvalidDataException or PostgresException)
        {
            // Nothing was committed; the role stays awaiting its civilization.
            logger?.LogWarning("Native character initialization rejected: {ErrorType}",error.GetType().Name);
            return new(false,"initialization-rejected:"+error.GetType().Name,null,null);
        }
    }

    public async ValueTask DisposeAsync(){await _store.DisposeAsync();await _data.DisposeAsync();}
}
