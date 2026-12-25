#if !PLAYER
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Forge;

// Opt-in, local, same-user bridge. Only the typed game actions in Host are reachable.
internal sealed class Bridge : IDisposable
{
    readonly CancellationTokenSource stop = new();
    static string Key(string project, string name) => "forge-" + Wire.Digest(Encoding.UTF8.GetBytes(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)).ToUpperInvariant() + "\n" + name))[..32];
    internal Bridge(string project, string name, Control ui, Func<Args, object> run)
    {
        var key = Key(project, name); var token = stop.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(key, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(token);
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                    budget.CancelAfter(30000);
                    using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
                    using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true);
                    string reply;
                    try
                    {
                        string text = await reader.ReadLineAsync(budget.Token) ?? throw new IOException();
                        if (text.Length > 16384) throw new InvalidDataException("Request too large");
                        var a = new Args(JsonSerializer.Deserialize<string[]>(text)!);
                        if (a.Op is not ("inspect" or "actions" or "context" or "command" or "capture" or "snapshot" or "simulate" or "fork" or "switch" or "branches" or "replay" or "design" or "reload" or "compare")) throw new ArgumentException("Command unavailable for live control");
                        object result = await ui.InvokeAsync(() => run(a), budget.Token);
                        reply = Wire.Text(new { data = result });
                    }
                    catch (Exception ex) { reply = Wire.Text(new { error = ex.Message }); }
                    await writer.WriteLineAsync(reply.AsMemory(), budget.Token); await writer.FlushAsync(budget.Token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (IOException) { }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { return; }
            }
        });
    }
    public void Dispose() => stop.Cancel();
    internal static int Client(string project, string name, string[] args, bool mcp)
    {
        object Send(string[] argv)
        {
            using var pipe = new NamedPipeClientStream(".", Key(project, name), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            pipe.Connect(2000);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
            writer.WriteLine(Wire.Text(argv));
            var reply = JsonSerializer.Deserialize<JsonElement>(reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(35)).GetAwaiter().GetResult() ?? throw new IOException("Session closed"));
            if (reply.TryGetProperty("error", out var e)) throw new InvalidOperationException(e.GetString());
            return reply.GetProperty("data");
        }
        if (!mcp) return Program.Print(Send(args));
        var actions = ((JsonElement)Send(["actions"])).Deserialize<ActionSpec[]>(Wire.Json)!;
        return new Mcp(actions).Run(Send);
    }
}
#endif
