using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rok.TrainingV105;

// Authority is exact original bytes, not caller settings or a report Boolean.
public sealed class NativeTrainingCancellationPolicy
{
    public const string Revision="original-1.1.12.20-normal-t1-cancel-half-r1";
    private NativeTrainingCancellationPolicy() { }
    public static NativeTrainingCancellationPolicy LoadOriginal(string luaArchive,string commonArchive,string protocolSchema)
    {
        Check(File.ReadAllBytes(protocolSchema),"674bfaa9b7d7ace67fdf25e9c601ac5f7dfcacc7e4b372848b16bcb33d19edb6");
        Check(File.ReadAllBytes(luaArchive),"4a7d32169fdc513a3930a8afbf32e917c172504aedc1981087bdf9e045e0edff");
        using(var z=ZipFile.OpenRead(luaArchive))
        {
            Check(Member(z,"TrainingHandler.ls"),"ff314d61eba18df4eadff2d3b719485e2097691e4df541e7df28cd1335400cca");
            Check(Member(z,"UIObjectTrainTroops.ls"),"317008c30f87597e06f68677c355be729a769dfcc5c66e6978e25ceac3e2cb7e");
        }
        Check(File.ReadAllBytes(commonArchive),"e1e71c28e731ca66034f3fd8ca1a67d5dd5ec5a699e633ba72f5249280d20ec0");
        using(var z=ZipFile.OpenRead(commonArchive))
        {
            var index=Decode(Member(z,"common.idx"),212610,"eb8f90858afc1c641c0ac98cf6f270e80b8f00386401dc6c020bc7a1d7cda3b8");
            var en=Decode(Member(z,"common_en.bin"),546432,"8676d3a39450a8ae6ea84ea983976703c7f3c23e642b763d14f62a434df258fb");
            var de=Decode(Member(z,"common_de.bin"),639294,"c10b554a8f16c8e033c1add3397bd42dddfb929b8e949439692fd57acd10ae4b");
            if(index.Any(string.IsNullOrEmpty) || index.Distinct(StringComparer.Ordinal).Count()!=index.Length || index[162]!="STOP_TRAINING_DESCRIPTION")
                throw new InvalidDataException("Exact unique original common index required.");
            Check(Encoding.UTF8.GetBytes(en[162]),"35c194f4ad2fa5246bba72c36c4c2b8decb30105cf7e68c12159df927f4ac69b");
            Check(Encoding.UTF8.GetBytes(de[162]),"1b7f7881c2b63e50c4b456c0604b205bbddd9f1c2bab7ba3d0695d2c81bbeeb0");
        }
        using var schema=JsonDocument.Parse(File.ReadAllBytes(protocolSchema));var s=schema.RootElement;
        if(s.GetProperty("clientVersion").GetString()!="1.1.12.20" || s.GetProperty("sourceArchiveSha256").GetString()!="4a7d32169fdc513a3930a8afbf32e917c172504aedc1981087bdf9e045e0edff" ||
           s.GetProperty("apiIds").GetProperty("ApiTrainingCancelReq").GetInt32()!=306 || s.GetProperty("enums").GetProperty(".ErrorCode").GetProperty("OK").GetInt32()!=1)
            throw new InvalidDataException("Original cancellation306 descriptor required.");
        return new();
    }
    private static byte[] Member(ZipArchive z,string name)
    {
        var rows=z.Entries.Where(e=>e.FullName==name).ToArray();
        if(rows.Length!=1)throw new InvalidDataException("Unique original archive member required.");
        using var stream=rows[0].Open();using var output=new MemoryStream();stream.CopyTo(output);return output.ToArray();
    }
    private static void Check(byte[] bytes,string expected)
    {if(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()!=expected)throw new InvalidDataException("Original cancellation policy source drift.");}
    private static string[] Decode(byte[] raw,int length,string expected)
    {
        Check(raw,expected);if(raw.Length!=length)throw new InvalidDataException("Original common member length.");
        var decoded=raw.ToArray();for(var start=1;start<decoded.Length-16;start+=16)for(var i=0;i<16;i++)decoded[start+i]^=0xae;
        var count=System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(decoded);if(count!=11222)throw new InvalidDataException("Original common row count.");
        var text=new UTF8Encoding(false,true);var pos=2;var rows=new string[count];
        for(var i=0;i<count;i++)
        {
            if(pos>decoded.Length-2)throw new InvalidDataException("Truncated original common length.");
            var n=System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(decoded.AsSpan(pos,2));pos+=2;
            if(n>decoded.Length-pos)throw new InvalidDataException("Truncated original common value.");
            rows[i]=text.GetString(decoded,pos,n);pos+=n;
        }
        if(pos!=decoded.Length)throw new InvalidDataException("Unconsumed original common bytes.");return rows;
    }
    public bool TryRefund(TrainingJob job,long account,long character,string building,out long food,out long wood)
    {
        food=wood=0;
        if(job.Unit is not (1 or 2 or 3 or 4) || !NativeTrainingBuildingLimits.ReplayPending(job,account,character,building,job.Unit,job.Count).Success)return false;
        try
        {
            var terms=JsonSerializer.Deserialize<TrainingRule>(job.RuleJson)!;
            var consumedFood=checked(terms.Food*job.Count);var consumedWood=checked(terms.Wood*job.Count);
            if(consumedFood<=0 || consumedWood<=0 || consumedFood%2!=0 || consumedWood%2!=0)return false;
            food=consumedFood/2;wood=consumedWood/2;return true;
        }
        catch(Exception e) when(e is JsonException or NotSupportedException or OverflowException){return false;}
    }
}
