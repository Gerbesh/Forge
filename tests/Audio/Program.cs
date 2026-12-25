using Depot;
using Forge;

// Every instance has a fake sink. This program never opens the audio device.
static void Check(bool ok, string error)
{
    if (!ok) throw new InvalidOperationException(error);
}
var game = new Warehouse();
game.Start(42);
var received = new List<string>();
var samplesByName = new Dictionary<string, short[]>();
float lastPan = 0;
bool Capture(string name, float pan, short[] pcm)
{
    Check(pcm.Length is > 0 and < 12000 && pcm.Length % 2 == 0, "Invalid stereo cue");
    long balance = 0, volume = 0;
    for (int i = 0; i < pcm.Length; i += 2)
    {
        int left = Math.Abs((int)pcm[i]), right = Math.Abs((int)pcm[i+1]);
        volume += left + right;
        balance += right - left;
    }
    Check(volume > 0 && Math.Sign(balance) == Math.Sign(pan), "Silent or reversed channels");
    lastPan = pan;
    received.Add(name);
    samplesByName.TryAdd(name, pcm);
    return true;
}
Environment.SetEnvironmentVariable("FORGE_QA_SILENT", "0");
using (var muted = new GameAudio(Capture))
{
    muted.Enabled = true;
    muted.Observe(game, "main", false);
    game.Apply(new("dispatch"));
    muted.Observe(game, "main", true);
    Check(!muted.Enabled && received.Count == 0, "QA silence was bypassed");
}
Environment.SetEnvironmentVariable("FORGE_QA_SILENT", null);
game.Start(42);
using var audio = new GameAudio(Capture);
void Observe(params string[] expected)
{
    var before = game.Hash();
    audio.Observe(game, "main", true);
    Check(received.SequenceEqual(expected), $"Got [{string.Join(',', received)}], expected [{string.Join(',', expected)}]");
    Check(game.Hash() == before, "Audio changed the simulation");
    received.Clear();
}
Check(audio.Enabled, "Expected sound by default");
Observe();
game.Apply(new("dispatch"));
Observe("Dispatched");
Check(lastPan == -0.75f, "Dispatch should sound from the pickup point");
Observe();
game.Step(40);
Observe("Blocked");
Check(lastPan == -0.125f, "Obstruction should sound from the courier at the gate");
game.Step(85);
Observe();
game.Apply(new("clear"));
Observe("CrateMoved");
Check(lastPan == -0.375f, "Crate should sound from its new position");
game.Apply(new("clear"));
Observe();
game.Step(200);
Observe("Delivered");
Check(lastPan == 0.75f, "Delivery should sound from the receiving point");
game.Apply(new("dispatch"));
game.Step(500);
Observe("Dispatched", "Collected", "Delivered");
Check(samplesByName.Count == 5 && samplesByName.Values.Select(s => s.Length).Distinct().Count() == 5,
    "Expected five different cues");

// Identical tick, same order, a full ring of decisions and multiple repeated positions.
for (int i = 0; i < 80; i++)
{
    game.Apply(new("move", i % 2 == 0 ? 2 : -2, 1));
    Observe("CrateMoved");
    Check(lastPan == (i % 2 == 0 ? 0.25f : -0.25f), "Crate pan did not follow X");
    Observe();
}
audio.Enabled = false;
game.Apply(new("block"));
Observe();
audio.Enabled = true;
Observe();
Environment.SetEnvironmentVariable("FORGE_QA_SILENT", "1");
Check(!audio.Enabled, "QA silence was not applied to an existing player");
game.Apply(new("clear"));
Observe();
Environment.SetEnvironmentVariable("FORGE_QA_SILENT", null);
Observe();
game.Apply(new("block"));
Observe("CrateMoved");
game.Apply(new("clear"));
audio.Observe(game, "main", false);
Observe();
game.Apply(new("block"));
audio.Observe(game, "other", true);
Observe();
game.Start(42);
game.Apply(new("dispatch"));
Observe();
var replacement = new Warehouse();
replacement.Start(42);
replacement.Apply(new("clear"));
audio.Observe(replacement, "main", true);
Observe();
int attempts = 0;
using var missing = new GameAudio((_, _, _) => { attempts++; return false; });
missing.Observe(game, "main", false);
game.Step(40);
missing.Observe(game, "main", true);
missing.Observe(game, "main", true);
Check(!missing.Enabled && attempts == 1, "Missing device did not fall back to silence");
audio.Dispose();
game.Apply(new("clear"));
Observe();
Console.WriteLine("OK: five stereo cues, deduplication, pause, rewind, branches, QA mute, missing device, disposal.");
