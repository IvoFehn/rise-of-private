using System.Security.Cryptography;
using System.Text.Json;

namespace Rok.Progression;

// Original API121 carries absolute Resource.Value. This is a partial update
// for Gem5 only; ownership, durable payment and native runtime admission are
// required separately by its caller.
public sealed class NativeGemResourceNotification
{
    public const string SchemaSha256="c428aaed6bd8723c42b2924ba35c4d788647ba1fad071a8bd42e800e27fc4627";
    public const string ReceiverContractSha256="011e2074ac685bb14ab24d36aa16627d55ef0ac9c808d619bb79e69f7570d882";
    private readonly string _schemaPath;
    private readonly string _contractPath;
    public NativeGemResourceNotification(string schemaPath,string contractPath)
    {
        _schemaPath=Path.GetFullPath(schemaPath);_contractPath=Path.GetFullPath(contractPath);CheckPins();
        using var schema=JsonDocument.Parse(File.ReadAllBytes(_schemaPath));var s=schema.RootElement;
        if(s.GetProperty("clientVersion").GetString()!="1.1.12.20" || s.GetProperty("apiIds").GetProperty("ApiResourceNtf").GetInt32()!=121 ||
            s.GetProperty("apiMessages").GetProperty("ApiResourceNtf").GetString()!="ResourceNtf" || s.GetProperty("enums").GetProperty(".ResType").GetProperty("Gem").GetInt32()!=5)
            throw new InvalidDataException("Original API121/Gem5 required");
        var messages=s.GetProperty("messages");
        CheckFields(messages.GetProperty("Resource"),new[]{("Type",1,".ResType","required"),("Value",2,"int64","required")});
        CheckFields(messages.GetProperty("ResourceNtf"),new[]{("Res",1,".Resource","repeated")});
        using var contract=JsonDocument.Parse(File.ReadAllBytes(_contractPath));var c=contract.RootElement;
        if(!c.GetProperty("verified").GetBoolean() || !c.GetProperty("staticOnly").GetBoolean() || !c.GetProperty("exactOriginalResourceReceiverContractAccepted").GetBoolean() ||
            !c.GetProperty("resourceValuesAreAbsolute").GetBoolean() || !c.GetProperty("partialGemUpdatePreservesOtherResources").GetBoolean() || c.GetProperty("nativeResourceNotificationAccepted").GetBoolean())
            throw new InvalidDataException("Bounded original receiver contract required");
    }
    public Dictionary<string,object?> Project(long gems)
    {
        CheckPins();if(gems<0)throw new ArgumentOutOfRangeException(nameof(gems),"Owned committed absolute nonnegative balance required");
        return new(){["Res"]=new[]{new Dictionary<string,object?>{["Type"]=5,["Value"]=gems}}};
    }
    private void CheckPins()
    {
        if(Hash(_schemaPath)!=SchemaSha256 || Hash(_contractPath)!=ReceiverContractSha256)throw new InvalidDataException("Original resource schema/receiver evidence changed");
    }
    private static string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static void CheckFields(JsonElement actual,(string Name,int Number,string Type,string Label)[] expected)
    {
        var fields=actual.EnumerateArray().Select(x=>(RequiredString(x,"name"),x.GetProperty("number").GetInt32(),RequiredString(x,"type"),RequiredString(x,"label"))).ToArray();
        if(!fields.SequenceEqual(expected))throw new InvalidDataException("Exact original resource fields required");
    }
    private static string RequiredString(JsonElement field,string name)=>field.GetProperty(name).GetString()??throw new InvalidDataException("Original resource field metadata cannot be null");
}
