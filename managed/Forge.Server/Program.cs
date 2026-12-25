using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Depot;

namespace Forge.Server;

internal static class Program
{
    const int MaxClients = 8;
    private sealed record Request(long Client, byte[] Data, TaskCompletionSource<(object Value, bool Stop)> Reply);

    static int Main(string[] args)
    {
        try
        {
            if (args is ["--replay"])
            {
                var frame = Protocol.Read(Console.OpenStandardInput(), CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine(Wire.Text(Protocol.Offline(frame)));
                return 0;
            }
            int port = 0;
            bool manual = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--manual") manual = true;
                else if (args[i] == "--port" && ++i < args.Length
                    && int.TryParse(args[i], out port) && port is >= 0 and <= 65535) continue;
                else throw new ArgumentException("Expected [--manual] [--port N] or --replay.");
            }
            Run(port, manual);
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidOperationException
            or RequestError or JsonException or SocketException or InvalidDataException)
        {
            Console.Error.WriteLine($"Forge.Server: {e.GetType().Name}. See managed/Forge.Server/README.md.");
            return 1;
        }
    }

    static void Run(int port, bool manual)
    {
        using var authority = new Authority(manual);
        using var stop = new CancellationTokenSource();
        using var requests = new BlockingCollection<Request>(MaxClients);
        using var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        listener.Start(MaxClients);
        Console.WriteLine(Wire.Text(authority.Bootstrap(((IPEndPoint)listener.LocalEndpoint).Port)));
        var clients = Serve(listener, requests, stop);
        var clock = Stopwatch.StartNew();
        long previous = 0;
        try
        {
            // Socket tasks never touch the world. One thread applies inputs in arrival order.
            while (!stop.IsCancellationRequested && !clients.IsCompleted)
            {
                requests.TryTake(out var request, 20);
                long now = clock.ElapsedMilliseconds * World.TicksPerSecond / 1000;
                authority.Elapse(now - previous);
                previous = now;
                if (request is null) continue;
                var response = authority.Process(request.Client, request.Data);
                request.Reply.TrySetResult((response, authority.Stopping));
                if (authority.Stopping)
                {
                    // Finish the controller's acknowledgement before cancelling the other clients.
                    stop.Token.WaitHandle.WaitOne(3500);
                    break;
                }
            }
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            clients.GetAwaiter().GetResult();
        }
    }

    static async Task Serve(TcpListener listener, BlockingCollection<Request> requests, CancellationTokenSource stop)
    {
        var clients = new List<Task>();
        long id = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                clients.RemoveAll(task => task.IsCompletedSuccessfully);
                if (clients.Count >= MaxClients) { client.Dispose(); continue; }
                clients.Add(Handle(client, ++id, requests, stop));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(clients);
        }
    }

    static async Task Handle(TcpClient client, long id, BlockingCollection<Request> requests, CancellationTokenSource stop)
    {
        using (client)
        try
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            while (!stop.IsCancellationRequested)
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                budget.CancelAfter(30_000);
                var data = await Protocol.Read(stream, budget.Token);
                var request = new Request(id, data, new(TaskCreationOptions.RunContinuationsAsynchronously));
                if (!requests.TryAdd(request)) break;
                var result = await request.Reply.Task.WaitAsync(stop.Token);
                try
                {
                    budget.CancelAfter(3000);
                    await Protocol.Write(stream, result.Value, budget.Token);
                }
                finally { if (result.Stop) stop.Cancel(); }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException
            or InvalidDataException or InvalidOperationException)
        {
            // A disconnect, timed-out frame or bad length terminates only this transport.
        }
    }
}
