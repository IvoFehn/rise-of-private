using System.Text.Json;
using Rok.Skills;

public sealed partial class LocalGatewayDispatcher
{
    public bool HeroSkillsEnabled=>HeroProgressionEnabled && PendingProfile is null && store is INativeHeroSkills {HeroSkillsEnabled:true};
    public (byte[]? Denial,NativeHeroSkillTransactionResult? Result) ExecuteHeroSkill(VersionedProtocolAdapter.GatewayFrame request,string key)
    {
        if(!HeroSkillsEnabled)return(CommonReply(request,8),null);
        NativeHeroSkillRequest original;
        try
        {
            if(request.ApiId!=370 || !request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)return(CommonReply(request,4),null);
            original=NativeHeroSkillRequest.Restore(JsonSerializer.Serialize(request.Fields));
        }
        catch(Exception e) when(e is ArgumentException or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or OverflowException)
        {return(CommonReply(request,4),null);}
        try
        {
            var owner=(INativeHeroSkills)store;
            return(null,owner.ApplyHeroSkill(owner.PrepareHeroSkill(key,original)));
        }
        catch(NativeOwnedHeroNotFoundException){return(CommonReply(request,155),null);}
        catch(NativeHeroSkillInsufficientItemsException){return(CommonReply(request,121),null);}
        catch(NativeHeroSkillUnavailableException){return(CommonReply(request,8),null);}
        catch(NativeHeroSkillRevisionConflictException){return(CommonReply(request,4),null);}
        // Bounded test denials. Original skill error-code policy remains unknown.
        // Provenance, ownership and persistence faults terminate the session.
    }
    public byte[] HeroSkillSuccess(NativeHeroSkillTransactionResult result)
    {
        using var json=JsonDocument.Parse(result.DedicatedAckJson);var ack=json.RootElement;
        if(!ack.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(new[]{"Id","SkillId","Level"}.Order()) ||
            ack.GetProperty("Id").GetInt32()!=result.Hero.HeroId || ack.GetProperty("SkillId").GetInt32()!=1 ||
            ack.GetProperty("Level").GetInt32() is <2 or >5)
            throw new InvalidDataException("Committed original skill slot ACK differs");
        return protocol.Frame("ApiHeroUpgradeSkillAck",new Dictionary<string,object?>
            {["Id"]=ack.GetProperty("Id").GetInt32(),["SkillId"]=ack.GetProperty("SkillId").GetInt32(),["Level"]=ack.GetProperty("Level").GetInt32()});
    }
}
