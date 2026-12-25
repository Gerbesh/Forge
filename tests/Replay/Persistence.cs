using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge;

internal static partial class Program
{
    static void Persistence(string directory, Sample[] expected)
    {
        string file = Path.Combine(directory, "recording.json");
        using (var writer = Start())
        {
            Queue(writer);
            writer.Advance(17);
            writer.Snapshot("stride");
            writer.Advance(ForkTick - 17);
            writer.Snapshot("blocked");
            writer.Save(file);
        }

        // A fresh process must load the recording, advance the pending inputs and save.
        // The parent subsequently verifies every historical tick by both replay paths.
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--resume");
        start.ArgumentList.Add(file);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Child process failed to start.");
        var errors = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(20_000))
        {
            child.Kill();
            child.WaitForExit();
            throw new TimeoutException("Child process did not finish replay.");
        }
        Check(child.ExitCode == 0, $"Resume failed in process {child.Id}: {errors.GetAwaiter().GetResult()}");

        using var loaded = Start(file);
        Check(Observe(loaded.Game) == expected[End] && loaded.Head().GetProperty("pending").GetInt32() == 0,
            "Child process failed to persist the final state.");
        foreach (bool cold in new[] { false, true })
        {
            var replay = new Sample[End + 1];
            for (int tick = 0; tick <= End; tick++) replay[tick] = Observe(loaded.Read("A", tick, cold: cold));
            Compare(expected, replay, cold ? "cold replay" : "snapshot replay");
        }

        byte[] intact = File.ReadAllBytes(file);
        var bad = Path.Combine(directory, "corrupt.json");
        foreach (string field in new[] { "contract", "world", "data" })
        {
            var envelope = JsonNode.Parse(intact)!;
            envelope[field] = "changed";
            File.WriteAllBytes(bad, JsonSerializer.SerializeToUtf8Bytes(envelope));
            Reject<InvalidDataException>(() => { using var invalid = Start(bad); });
        }
        Reject<InvalidDataException>(() => loaded.Game.Restore("null"u8.ToArray()));
        Check(File.ReadAllBytes(file).SequenceEqual(intact) && Observe(loaded.Game) == expected[End],
            "Corrupt input damaged a good save or live world.");
    }

    static void Resume(string file)
    {
        using var session = Start(file);
        Check(session.Game.Tick == ForkTick && session.Head().GetProperty("pending").GetInt32() == 4,
            "Pending queue lost on reload.");
        Check(session.Submit(new("clear"), "open", at: 60).GetProperty("duplicate").GetBoolean(),
            "Pending input ran twice.");
        session.Advance(130 - ForkTick);
        session.Snapshot("second-order");
        session.Advance(174 - 130);
        session.Snapshot("return-blocked");
        session.Advance(End - 174);
        Check(session.Rejection is null && session.Game.Score == 2, "Cross-process replay rejected an input.");
        session.Save(file);
    }

    static void Branches(string directory, Sample[] expected)
    {
        string file = Path.Combine(directory, "fork.json");
        using var original = Start();
        Queue(original);
        original.Advance(ForkTick);
        original.Snapshot("gate");
        original.Fork("B", point: "gate");
        original.Submit(new("move", -4, 0), "detour", at: DetourTick);
        original.Save(file);

        // The SDK allows a single writer per session. Both workers read the same file
        // and advance independent sessions. No worker mutates the other's timeline.
        Sample[] a = [], b = [];
        Parallel.Invoke(() => a = Run("A"), () => b = Run("B"));
        Compare(expected, a, "parallel A");
        Compare(Run("B"), b, "parallel B");
        Compare(Run("A"), a, "sequential A after B");
        Check(Difference(a, b) == DetourTick && a[360].Score == 2 && b[360].Score == 1
            && a[^1].Score == 2 && b[^1].Score == 2,
            "Branches diverged before the reroute or failed to take different routes.");
        Check(original.Game.Tick == ForkTick && Observe(original.Game) == expected[ForkTick],
            "A worker mutated its source snapshot.");

        Sample[] Run(string branch)
        {
            using var worker = Start(file);
            worker.Switch(branch);
            var trace = new Sample[End + 1];
            for (int tick = 0; tick < ForkTick; tick++) trace[tick] = Observe(worker.Read(branch, tick));
            trace[ForkTick] = Observe(worker.Game);
            for (int tick = ForkTick + 1; tick <= End; tick++)
            {
                worker.Advance(1);
                trace[tick] = Observe(worker.Game);
            }
            Check(worker.Rejection is null && Observe(worker.Read(branch, cold: true)) == trace[^1],
                $"Cold replay lost branch {branch}.");
            return trace;
        }
    }
}
