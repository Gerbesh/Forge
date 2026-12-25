using System.Text.Json;

namespace Forge;

internal static partial class Diagnostics
{
    // One invocation owns one operator-selected game, never a project path from a report.
    // Open a fresh timeline for every row, sharing only the game's immutable resources.
    internal static object Batch(Project project, Stream input)
    {
        const int limit=8*1024*1024;
        using var buffer=new MemoryStream();
        var chunk=new byte[32768];
        int n;
        while((n=input.Read(chunk))!=0)
        {
            if(buffer.Length+n>limit) throw new InvalidDataException("Batch exceeds 8 MiB");
            buffer.Write(chunk,0,n);
        }
        buffer.Position=0;
        using var data=JsonDocument.Parse(buffer,new JsonDocumentOptions {AllowDuplicateProperties=false,MaxDepth=12});
        var list=data.RootElement;
        if(list.ValueKind!=JsonValueKind.Array || list.GetArrayLength() is <1 or >256)
            throw new InvalidDataException("Expected 1..256 reports");
        string Evaluate(JsonElement element)
        {
            try
            {
                var packet=element.Deserialize<Packet>(CaseFormat);
                if(packet is not {Schema:1,Inputs:{Length:<=4096}} || packet.Project!=project.Id ||
                   packet.Hz!=project.Hz || packet.Navigation!=project.Design.Navigation ||
                   packet.Tick is <0 or >10_000_000 || !Digest(packet.Hash) || !Digest(packet.Contract) ||
                   packet.Inputs.Any(e=>e==null || e.At>10_000_000 || string.IsNullOrEmpty(e.Action))) return "rejected";
                if(packet.Contract!=project.Contract) return "different_build";
                return Reproduce(project,packet)==packet.Hash ? "reproduced" : "different_world";
            }
            catch(Exception e) when (e is InvalidDataException or ArgumentException or JsonException or InvalidOperationException)
            {
                return "rejected";
            }
        }
        return new {results=list.EnumerateArray().Select(Evaluate).ToArray(),sent=false};
    }
}
