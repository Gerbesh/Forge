using Forge.Telemetry;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

static void Require(bool ok, string detail)
{
    if (!ok) throw new Exception(detail);
}

static void Reject(Action action)
{
    try { action(); }
    catch (InvalidDataException) { return; }
    throw new Exception("Invalid report or scope was accepted");
}

static void Exercise(Collector c)
{
    c.Command(true);
    c.Command(false);
    c.Restart();
    foreach (var time in new[] {0, 1, 4, 8, 16, 33, 50, 100})
    {
        c.Render(TimeSpan.FromMilliseconds(time));
        c.Step(TimeSpan.FromMilliseconds(time));
        c.Step(TimeSpan.FromMilliseconds(time + 1) - TimeSpan.FromTicks(1));
    }
}

var sink = new TestSink();
var off = new Collector("depot", "0.4.0");
Exercise(off);
Require(!off.Active && !off.Finish(sink) && sink.Last == null, "Default-on telemetry");
var canceled = new Collector("depot", "0.4.0", Metrics.All);
Exercise(canceled);
canceled.Discard();
Exercise(canceled);
Require(!canceled.Finish(sink) && sink.Calls == 0, "Withdrawal did not discard all counters");
foreach (var selection in new[] { Metrics.Gameplay, Metrics.Performance, Metrics.All })
{
    var c = new Collector("depot", "0.4.0", selection);
    Exercise(c);
    Require(c.Finish(sink) && !c.Active && !c.Finish(sink), "Unexpected duplicate delivery");
    var report = sink.Last!;
    Require((report.Gameplay != null) == selection.HasFlag(Metrics.Gameplay), "Gameplay consent");
    Require((report.Performance != null) == selection.HasFlag(Metrics.Performance), "Performance consent");
    if (report.Gameplay is { } g) Require(g == new Gameplay(16, 1, 1, 1), "Wrong gameplay counters");
    if (report.Performance is { } p)
    {
        Require(p.Render == new Histogram(1,1,1,1,1,1,1,1), "Render bin boundaries");
        Require(p.Step == new Histogram(2,2,2,2,2,2,2,2), "Step bin boundaries");
    }
    Require(Report.Read(report.Encode()) == report, "Round trip");
}
Require(sink.Calls == 3, "Unexpected sink invocation");
var full = sink.Last!;
var small = full.Select(Metrics.Performance);
Reject(() => small.Select(Metrics.All));
Reject(() => full.Merge(small));
Reject(() => full.Merge(full with { Version = "0.5.0" }));
Reject(() => full.Merge(full with { Game = "other" }));
Reject(() => (full with { Sessions = 0 }).Encode());
Reject(() => (full with { Gameplay = full.Gameplay! with { Steps = 15 } }).Validate());
Reject(() => (small with { Performance = new Performance(default, new Histogram(-1,0,0,0,0,0,0,0)) }).Validate());
Reject(() => full.Select(Metrics.None));
Reject(() => (full with { Game = "local/path" }).Encode());
Reject(() => Report.Read(new byte[8193]));
var bytes = full.Encode();
string str = Encoding.UTF8.GetString(bytes);
Reject(() => Report.Read(Encoding.UTF8.GetBytes(str.Replace("\"schema\":1", "\"schema\":1,\"schema\":1"))));
foreach (var name in new[] { "count", "token", "session", "world", "inputs", "user", "command", "versionId" })
{
    var value = JsonNode.Parse(bytes)!;
    value["performance"]!["step"]![name] = "not-allowed";
    Reject(() => Report.Read(Encoding.UTF8.GetBytes(value.ToJsonString())));
}
var partial = JsonNode.Parse(bytes)!;
partial["performance"]!["render"]!.AsObject().Remove("below1");
Reject(() => Report.Read(Encoding.UTF8.GetBytes(partial.ToJsonString())));
var failed = new Collector("depot", "0.4.0", Metrics.All);
try { failed.Finish(new FailingSink()); throw new Exception("Adapter failure hidden"); }
catch (IOException) { }
Require(!failed.Active && !failed.Finish(sink), "Unexpected retry");

Report merged = full;
for (int i = 1; i < 8192; i++) merged = merged.Merge(full);
Require(merged.Sessions == 8192 && merged.Gameplay?.Steps == 16*8192 &&
        merged.Performance?.Render.AtLeast100 == 8192, "Aggregation lost counters");
var hot = new Collector("depot", "0.4.0", Metrics.All);
static void Observe(Collector c)
{
    long before = Stopwatch.GetTimestamp();
    c.Step(Stopwatch.GetElapsedTime(before));
    c.Command(true);
    c.Render(TimeSpan.FromTicks(44));
}
for (int i = 0; i < 10000; i++) Observe(hot);
long start = Stopwatch.GetTimestamp();
long allocated = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 1_000_000; i++) Observe(hot);
long heap = GC.GetAllocatedBytesForCurrentThread() - allocated;
double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
Require(heap == 0, "Unexpected allocations during observation");
hot.Finish(sink);
Require(sink.Last?.Gameplay?.Steps == 1_010_000, "Lost steps");
Console.WriteLine(JsonSerializer.Serialize(new { consent = true, merged.Sessions,
    observationLoops = 1_000_000, allocatedBytes = heap, elapsedMs = elapsed }));

sealed class TestSink : ITelemetrySink
{
    internal int Calls;
    internal Report? Last;
    public void Write(Report report) { Last = report; Calls++; }
}

sealed class FailingSink : ITelemetrySink
{
    public void Write(Report report) => throw new IOException("Synthetic failure");
}
