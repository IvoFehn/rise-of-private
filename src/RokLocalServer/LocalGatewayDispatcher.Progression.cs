using System.Text.Json;
using Rok.Progression;
using Rok.Persistence;

public sealed partial class LocalGatewayDispatcher
{
    public bool HeroProgressionEnabled=>PendingProfile is null && store is INativeHeroProgression {HeroProgressionEnabled:true};
    public bool TalentRootEnabled=>HeroProgressionEnabled && ((INativeHeroProgression)store).TalentRootEnabled;
    public bool TalentUpgradeEnabled=>HeroProgressionEnabled && (((INativeHeroProgression)store).NormalTalentEnabled || TalentRootEnabled);
    public bool TalentPageActionsEnabled=>HeroProgressionEnabled && ProgressionOwner().TalentPageActionsEnabled;
    public (byte[]? Denial,NativeTalentPageTransactionResult? Result) ExecuteTalentPage(VersionedProtocolAdapter.GatewayFrame request,string key)
    {
        if(!TalentPageActionsEnabled)return(CommonReply(request,8),null);
        NativeTalentPageCommand original;
        try
        {
            if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)return(CommonReply(request,4),null);
            original=NativeTalentPageCommand.Restore(request.ApiId,JsonSerializer.Serialize(request.Fields));
        }
        catch(Exception e) when(e is ArgumentException or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or OverflowException)
        {return(CommonReply(request,4),null);}
        try{return(null,ProgressionOwner().ApplyTalentPage(key,original));}
        catch(NativeOwnedHeroNotFoundException){return(CommonReply(request,155),null);}
        catch(NativeTalentPageInsufficientItemsException){return(CommonReply(request,121),null);}
        // ApiForbid is the bounded test profile denial. The original server's
        // gem-insufficiency and unsupported-branch policy remains unaccepted.
        catch(NativeTalentPageInsufficientGemsException){return(CommonReply(request,8),null);}
        catch(NativeTalentPageUnavailableException){return(CommonReply(request,8),null);}
        catch(NativeTalentUnavailableException){return(CommonReply(request,8),null);}
        catch(NativeTalentPageRevisionConflictException){return(CommonReply(request,4),null);}
    }
    public (byte[]? Denial,NativeTalentAllocationResult? Result) ExecuteTalentUpgrade(VersionedProtocolAdapter.GatewayFrame request,string key)
    {
        if(!HeroProgressionEnabled || !((INativeHeroProgression)store).NormalTalentEnabled)return ExecuteTalentRoot(request,key);
        NativeNormalTalentRequest original;
        try
        {
            if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)return(CommonReply(request,4),null);
            original=NativeNormalTalentRequest.Restore(JsonSerializer.Serialize(request.Fields));
        }
        catch(Exception e) when(e is ArgumentException or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or OverflowException)
        {return(CommonReply(request,4),null);}
        try{return(null,((INativeHeroProgression)store).UpgradeNormalTalent(key,original));}
        catch(NativeOwnedHeroNotFoundException){return(CommonReply(request,155),null);}
        catch(NativeTalentInsufficientPointsException){return(CommonReply(request,8),null);}
        catch(NativeTalentUnavailableException){return(CommonReply(request,8),null);}
        catch(NativeTalentRevisionConflictException){return(CommonReply(request,4),null);}
    }
    public (byte[] Bytes,NativeProgressionCursor Cursor) ProgressionBootstrap(bool itemList)
    {
        var owned=ProgressionOwner();var snapshot=owned.ProgressionBootstrap();
        _=store.Army(store.LoginNative(NativeNickname).AccountId);
        var bytes=itemList?protocol.Frame("ApiItemListAck",((INativeItemInventory)store).ItemProtocolList(snapshot.Inventory.Items))
            :HeroListReply(snapshot.Heroes.Select(h=>owned.HeroProgressionFields(h.Document)).ToArray());
        return(bytes,snapshot.Cursor);
    }
    public (byte[]? Bytes,NativeProgressionCursor Cursor) ProgressionProgress(NativeProgressionCursor cursor)
    {
        var page=ProgressionOwner().ProgressionEventsAfter(cursor);
        if(page.Events.Count==0)return(null,cursor);
        using var output=new MemoryStream();
        foreach(var e in page.Events)
        {
            if(e.Hero is not null)
                output.Write(protocol.Frame("ApiHeroUpdateNtf",ProgressionOwner().HeroProgressionFields(e.Hero.Hero)));
            if(e.Items is not null)
                output.Write(protocol.Frame("ApiItemUpdateNtf",((INativeItemInventory)store).ItemProtocolList(e.Items.Items)));
            if(e.Page is { Payment.GemCost: >0 } paid)
                output.Write(protocol.Frame("ApiResourceNtf",ProgressionOwner().PageGemResourceFields(paid)));
        }
        return(output.ToArray(),page.After);
    }
    public (byte[]? Denial,NativeHeroXpTransactionResult? Result) ExecuteHeroXp(VersionedProtocolAdapter.GatewayFrame request,string internalKey)
    {
        if(!HeroProgressionEnabled)return(CommonReply(request,8),null);
        NativeHeroXpRequest original;
        try
        {
            if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)
                return(CommonReply(request,4),null);
            original=NativeHeroXpRequest.Restore(JsonSerializer.Serialize(request.Fields));
            if(original.Items.Any(item=>!ProgressionOwner().IsOriginalHeroXpItem(item.Id)))return(CommonReply(request,4),null);
        }
        catch(Exception e) when(e is ArgumentException or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or OverflowException)
        {return(CommonReply(request,4),null);}
        try
        {
            var owned=ProgressionOwner();var command=owned.PrepareHeroXp(internalKey,original);
            return(null,owned.ApplyHeroXp(command));
        }
        catch(NativeOwnedHeroNotFoundException){return(CommonReply(request,155),null);}
        catch(NativeHeroXpInsufficientItemsException){return(CommonReply(request,121),null);}
        catch(NativeHeroXpUnavailableException){return(CommonReply(request,8),null);}
        catch(NativeRetainedHistoryUnavailableException){return(CommonReply(request,8),null);}
        catch(NativeHeroXpRevisionConflictException){return(CommonReply(request,4),null);}
        catch(ArgumentOutOfRangeException){return(CommonReply(request,4),null);}
        // Corrupt persistence or ownership faults are not converted to a success
        // or a harmless input error. The socket handler terminates that session.
    }
    public byte[] HeroXpSuccess(VersionedProtocolAdapter.GatewayFrame request)=>CommonReply(request,SuccessCode);
    public (byte[]? Denial,NativeTalentAllocationResult? Result) ExecuteTalentRoot(VersionedProtocolAdapter.GatewayFrame request,string key)
    {
        if(!TalentRootEnabled)return(CommonReply(request,8),null);
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null ||
            request.Fields.Keys.Order().SequenceEqual(new[]{"Id","PageIdx","TalentId"}.Order()) is false ||
            request.Fields.GetValueOrDefault("Id") is not int hero ||
            request.Fields.GetValueOrDefault("TalentId") is not int talent ||
            request.Fields.GetValueOrDefault("PageIdx") is not int page)
            return(CommonReply(request,4),null);
        try{return(null,((INativeHeroProgression)store).AllocateTalentRoot(key,hero,talent,page));}
        catch(NativeOwnedHeroNotFoundException){return(CommonReply(request,155),null);}
        catch(NativeTalentInsufficientPointsException){return(CommonReply(request,8),null);}
        catch(NativeTalentUnavailableException){return(CommonReply(request,8),null);}
        catch(NativeTalentRevisionConflictException){return(CommonReply(request,4),null);}
        // Database/provenance failures terminate this socket instead of forging OK.
    }
    private INativeHeroProgression ProgressionOwner()=>HeroProgressionEnabled?(INativeHeroProgression)store:throw new InvalidOperationException("Owned progression required");
}
