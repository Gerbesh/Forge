using Forge.Telemetry;
using System.Security.Cryptography;
using System.Text.Json;

// Offline example of a consumer with no reference to the game, engine runtime or renderer.
if (args is not [var file, "--confirm", var fingerprint] ||
    file.EndsWith(".run.telemetry.json", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("Expected a reviewed export: FILE.telemetry.json --confirm DIGEST");
    return 2;
}
try
{
    var report = Report.ReadFile(file);
    if (Convert.ToHexString(SHA256.HashData(report.Encode())) != fingerprint)
        throw new InvalidDataException("Review this report before use");
    ITelemetrySink sink = new Insights();
    sink.Write(report);
    return 0;
}
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("The selected report could not be verified");
    return 1;
}

sealed class Insights : ITelemetrySink
{
    static double? Percent(long count, long total) => total == 0 ? null : Math.Round(100.0 * count / total, 2);

    // Report the interval of the 95th percentile, never an invented exact value.
    static string? P95(Histogram h)
    {
        if (h.Total() == 0) return null;
        long rank = (h.Total() * 95 + 99) / 100;
        if ((rank -= h.Below1) <= 0) return "[0,1)";
        if ((rank -= h.From1To4) <= 0) return "[1,4)";
        if ((rank -= h.From4To8) <= 0) return "[4,8)";
        if ((rank -= h.From8To16) <= 0) return "[8,16)";
        if ((rank -= h.From16To33) <= 0) return "[16,33)";
        if ((rank -= h.From33To50) <= 0) return "[33,50)";
        return rank <= h.From50To100 ? "[50,100)" : "[100,+inf)";
    }

    public void Write(Report report)
    {
        var g = report.Gameplay;
        var p = report.Performance;
        var summary = new {
            report.Game, report.Version, report.Sessions,
            gameplay = g == null ? null : new {
                g.Steps, g.Restarts, commands = g.Accepted + g.Rejected,
                rejectedPercent = Percent(g.Rejected, g.Accepted + g.Rejected)
            },
            performance = p == null ? null : new {
                steps = p.Step.Total(), renders = p.Render.Total(), stepP95Ms = P95(p.Step), renderP95Ms = P95(p.Render),
                renderAtLeast50MsPercent = Percent(p.Render.From50To100 + p.Render.AtLeast100, p.Render.Total())
            }
        };
        Console.WriteLine(JsonSerializer.Serialize(summary, JsonSerializerOptions.Web));
    }
}
