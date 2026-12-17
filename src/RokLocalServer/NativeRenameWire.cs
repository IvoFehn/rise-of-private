// ApiRenameReq(901) / ApiPlayerCheckNameReq(923) for local-accounts-v1. The
// original UI resolves both through ApiCommAck (Api, Code); a successful rename
// also publishes ApiRenameNtf(902){PlayerId,Name}. Own rule: no item/gem cost.
public static class NativeRenameWire
{
    public static byte[] Reply(VersionedProtocolAdapter protocol,LocalAccountStore accounts,VersionedProtocolAdapter.GatewayFrame frame,
        PostgresNativeGameStore actor,out byte[]? broadcast)
    {
        broadcast=null;
        var name=frame.Fields?.GetValueOrDefault("Name") as string;
        var account=long.Parse(actor.AppUid,System.Globalization.CultureInfo.InvariantCulture);
        var character=checked(actor.PlayerId-1_000_000);
        if(frame.ApiName=="ApiPlayerCheckNameReq")
        {
            var code=accounts.Rules.CharacterNameCode(name);
            if(code==1 && accounts.CharacterNameTaken(actor.Profile.KingdomId,name!,character))code=1013;
            return Ack(protocol,frame.ApiId,code);
        }
        // GM renames are server-side only.
        if(frame.Fields?.GetValueOrDefault("ByGM") is true)return Ack(protocol,frame.ApiId,5);
        var result=accounts.Rename(account,character,name);
        if(result!=1)return Ack(protocol,frame.ApiId,result);
        broadcast=protocol.Frame("ApiRenameNtf",new Dictionary<string,object?>{["PlayerId"]=actor.PlayerId,["Name"]=name});
        return broadcast.Concat(Ack(protocol,frame.ApiId,1)).ToArray();
    }
    private static byte[] Ack(VersionedProtocolAdapter protocol,int api,int code)=>
        protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
}
