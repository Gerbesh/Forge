using System.Text;
using System.Text.Json;

namespace Forge.Impact;

/// <summary>Separate source-only endpoint. The caller chooses one root at startup, before reading stdin.</summary>
internal static class ImpactServer
{
    const string Current="2026-07-28", Prefix="io.modelcontextprotocol/";
    static readonly string[] Legacy=["2025-11-25","2025-06-18","2025-03-26","2024-11-05"];
    static readonly JsonSerializerOptions Wire=new(JsonSerializerDefaults.Web);
    static readonly object Server=new {name="forge-impact",version="0.4.0"};
    static readonly object Caps=new {tools=new {listChanged=false}};
    static readonly object Tool=new
    {
        name="forge_impact",
        description="Show affected game entities, C# dependency paths, tests and coverage gaps. Use context for a compact entity summary.",
        annotations=new {readOnlyHint=true,openWorldHint=false},
        inputSchema=new {
            type="object",additionalProperties=false,required=new[]{"kind","value"},
            properties=new {
                kind=new {type="string",@enum=new[]{"file","entity","context"}},
                value=new {type="string",minLength=1,maxLength=512},
                expectedVersion=new {type="string",pattern="^[0-9A-F]{64}$"}
            }
        }
    };
    public static int Run(Func<string,string,object> query)
    {
        Console.InputEncoding=new UTF8Encoding(false);
        Console.OutputEncoding=new UTF8Encoding(false);
        bool ready=false;
        while(Console.ReadLine() is { } line)
        {
            object? id=null;
            void Emit(object answer)=>Console.WriteLine(JsonSerializer.Serialize(answer,Wire));
            void Reply(object result)=>Emit(new {jsonrpc="2.0",id,result});
            void Error(int code,string message)=>Emit(new {jsonrpc="2.0",id,error=new {code,message}});
            try
            {
                if (line.Length>32768) { Error(-32600,"Request too large"); continue; }
                using var doc=JsonDocument.Parse(line,new JsonDocumentOptions {MaxDepth=20,AllowDuplicateProperties=false});
                var msg=doc.RootElement;
                if(msg.ValueKind!=JsonValueKind.Object || !msg.TryGetProperty("jsonrpc",out var rpc) ||
                    rpc.ValueKind!=JsonValueKind.String || rpc.GetString()!="2.0" ||
                    !msg.TryGetProperty("method",out var method) || method.ValueKind!=JsonValueKind.String)
                {
                    Error(-32600,"Invalid request");
                    continue;
                }
                if (!msg.TryGetProperty("id",out var request)) continue;
                if (request.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                {
                    Error(-32600,"Invalid id");
                    continue;
                }
                id=request.Clone();
                var p=msg.TryGetProperty("params",out var props)?props:JsonSerializer.SerializeToElement(new {});
                if(p.ValueKind!=JsonValueKind.Object) throw new ArgumentException("Expected parameters");
                string? version=null;
                if(p.TryGetProperty("_meta",out var meta) && meta.ValueKind==JsonValueKind.Object &&
                    meta.TryGetProperty(Prefix+"protocolVersion",out _))
                    version=Text(meta,Prefix+"protocolVersion");
                if(version!=null && version!=Current) { Error(-32022,"Unsupported protocol version"); continue; }
                switch(method.GetString())
                {
                    case "ping": Reply(new {resultType="complete"}); break;
                    case "initialize":
                        string offered=Text(p,"protocolVersion");
                        Reply(new {protocolVersion=Legacy.Contains(offered)?offered:Legacy[0],capabilities=Caps,serverInfo=Server});
                        ready=true;
                        break;
                    case "server/discover":
                        Reply(new {resultType="complete",supportedVersions=Legacy.Prepend(Current),capabilities=Caps,
                            _meta=new Dictionary<string,object>{{Prefix+"serverInfo",Server}}});
                        break;
                    case "tools/list":
                    case "tools/call":
                        if(!ready && version==null) { Error(-32600,"Initialize first"); break; }
                        if(method.GetString()=="tools/list") Reply(new {resultType="complete",tools=new[]{Tool}});
                        else Reply(Call(p,query));
                        break;
                    default: Error(-32601,"Unknown method"); break;
                }
            }
            catch(JsonException){Error(-32700,"Invalid JSON");}
            catch(ArgumentException ex){Error(-32602,ex.Message);}
        }
        return 0;
    }

    static string Text(JsonElement obj,string key) =>
        obj.TryGetProperty(key,out var s) && s.ValueKind==JsonValueKind.String && s.GetString() is {Length:>0} value
            ? value : throw new ArgumentException("Expected "+key);

    static object Call(JsonElement p,Func<string,string,object> query)
    {
        if(Text(p,"name")!="forge_impact" || !p.TryGetProperty("arguments",out var a) || a.ValueKind!=JsonValueKind.Object ||
           a.EnumerateObject().Any(x=>x.Name is not ("kind" or "value" or "expectedVersion")))
            throw new ArgumentException("Expected forge_impact with kind, value and optional expectedVersion");
        var kind=Text(a,"kind");
        if(kind is not ("file" or "entity" or "context"))throw new ArgumentException("Expected file, entity or context");
        var value=Text(a,"value");
        var expected=a.TryGetProperty("expectedVersion",out _)?Text(a,"expectedVersion"):null;
        if(expected!=null && (expected.Length!=64 || !expected.All(char.IsAsciiHexDigitUpper)))
            throw new ArgumentException("Invalid expectedVersion");
        try
        {
            var result=JsonSerializer.SerializeToElement(query(kind,value),Wire);
            if(expected!=null && result.GetProperty("version").GetString()!=expected)
                throw new InvalidDataException("Stale project version. Refresh the source context.");
            return new {resultType="complete",isError=false,structuredContent=result,
                content=new[]{new {type="text",text=result.GetRawText()}}};
        }
        catch(Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or JsonException)
        {
            return new {resultType="complete",isError=true,content=new[]{new {type="text",text=ex.Message}},
                structuredContent=new {testSelection="runFullSuite",error=ex.Message}};
        }
    }
}
