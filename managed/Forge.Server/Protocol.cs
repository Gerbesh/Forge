using System.Buffers.Binary;
using System.Text.Json;
using Depot;

namespace Forge.Server;

internal sealed class RequestError(string code) : Exception(code);

internal static class Protocol
{
    public const int Limit = 4096, Seed = 42;
    public static async Task<byte[]> Read(Stream stream, CancellationToken token)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token);
        int length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (length is < 1 or > Limit) throw new InvalidDataException("Invalid frame length.");
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body, token);
        return body;
    }

    public static async Task Write(Stream stream, object reply, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, Wire.Json);
        if (bytes.Length > Limit) throw new InvalidDataException("Oversized response.");
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, bytes.Length);
        await stream.WriteAsync(prefix, token);
        await stream.WriteAsync(bytes, token);
    }

    public static JsonDocument Parse(byte[] body) =>
        JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 5, AllowDuplicateProperties = false });

    public static void Fields(this JsonElement request, params ReadOnlySpan<string> names)
    {
        if (request.ValueKind != JsonValueKind.Object) throw new RequestError("bad_request");
        foreach (var item in request.EnumerateObject())
            if (!names.Contains(item.Name)) throw new RequestError("bad_request");
    }

    public static string Text(this JsonElement request, string field)
    {
        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty(field, out var item)
            || item.ValueKind != JsonValueKind.String) throw new RequestError("bad_request");
        return item.GetString()!;
    }

    public static long Number(this JsonElement request, string field, long min = 0, long max = 10_000_000_000L)
    {
        if (!request.TryGetProperty(field, out var item) || item.ValueKind != JsonValueKind.Number
            || !item.TryGetInt64(out long value) || value < min || value > max) throw new RequestError("bad_request");
        return value;
    }

    public static Input Action(this JsonElement request)
    {
        string action = request.Text("action");
        if (action == "move")
            return new(action, (int)request.Number("x", -8, 8), (int)request.Number("z", -4, 4));
        if (action is not ("dispatch" or "block" or "clear")
            || request.TryGetProperty("x", out _) || request.TryGetProperty("z", out _))
            throw new RequestError("bad_action");
        return new(action);
    }

    // Independent replay uses the game directly. It never opens a listener or loads a recording from disk.
    public static object Offline(byte[] frame)
    {
        using var document = Parse(frame);
        var data = document.RootElement;
        data.Fields("tick", "commands");
        long end = data.Number("tick");
        if (!data.TryGetProperty("commands", out var commands) || commands.ValueKind != JsonValueKind.Array)
            throw new RequestError("bad_request");
        var world = World.Create(Seed);
        foreach (var row in commands.EnumerateArray())
        {
            row.Fields("at", "action", "x", "z");
            world.Step(row.Number("at", world.Tick, end));
            var input = row.Action();
            world.Command(input.Action, input.X, input.Z);
        }
        world.Step(end);
        return new { ok = true, world.Tick, world.Delivered, world.State, hash = world.Hash() };
    }
}
