using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forge.Telemetry;

[Flags]
public enum Metrics { None = 0, Gameplay = 1, Performance = 2, All = Gameplay | Performance }

/// <summary>Receives one immutable aggregate. No session, game, event log or profile is exposed.</summary>
public interface ITelemetrySink
{
    void Write(Report report);
}

public sealed record Gameplay(long Steps, long Accepted, long Rejected, long Restarts);

// Wall time in milliseconds. Lower edges inclusive, upper edges exclusive.
[method: JsonConstructor]
public readonly record struct Histogram(long Below1, long From1To4, long From4To8, long From8To16,
                                        long From16To33, long From33To50, long From50To100, long AtLeast100)
{
    public long Total() => checked(Below1 + From1To4 + From4To8 + From8To16 + From16To33 + From33To50 + From50To100 + AtLeast100);

    internal Histogram Add(Histogram h) =>
        new(Below1 + h.Below1, From1To4 + h.From1To4, From4To8 + h.From4To8, From8To16 + h.From8To16,
            From16To33 + h.From16To33, From33To50 + h.From33To50, From50To100 + h.From50To100, AtLeast100 + h.AtLeast100);

    internal bool Valid => Report.Counter(Below1) && Report.Counter(From1To4) && Report.Counter(From4To8) &&
        Report.Counter(From8To16) && Report.Counter(From16To33) && Report.Counter(From33To50) &&
        Report.Counter(From50To100) && Report.Counter(AtLeast100) && Report.Counter(Total());
}

public sealed record Performance(Histogram Step, Histogram Render);

/// <summary>Closed, versioned schema. A null group was not selected, never infer zero from it.</summary>
public sealed record Report(int Schema, string Game, string Version, long Sessions, Gameplay? Gameplay, Performance? Performance)
{
    const int MaxBytes = 8192;
    static readonly JsonSerializerOptions Format = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 5
    };

    internal static bool Counter(long n) => n is >= 0 and <= 1_000_000_000_000L;

    internal static void Identity(string game, string version)
    {
        if (game is not { Length: > 0 and <= 96 } ||
            game.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            !System.Version.TryParse(version, out var v) || v.Build < 0 || v.Revision >= 0 || v.ToString() != version)
            throw new InvalidDataException("Expected a game ID and numeric X.Y.Z version");
    }

    public void Validate()
    {
        Identity(Game, Version);
        if (Schema != 1 || Sessions is < 1 or > 1_000_000_000 || Gameplay == null && Performance == null ||
            Gameplay is { } g && (!Counter(g.Steps) || !Counter(g.Accepted) || !Counter(g.Rejected) || !Counter(g.Restarts)) ||
            Performance is { } p && (!p.Step.Valid || !p.Render.Valid || Gameplay != null && p.Step.Total() != Gameplay.Steps))
            throw new InvalidDataException("Invalid aggregate or inconsistent step counts");
    }

    public static Report Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaxBytes) throw new InvalidDataException("Expected 1..8192 bytes");
        Report report;
        try { report = JsonSerializer.Deserialize<Report>(bytes, Format) ?? throw new JsonException(); }
        catch (JsonException) { throw new InvalidDataException("Invalid telemetry JSON or unexpected fields"); }
        report.Validate();
        return report;
    }

    public static Report ReadFile(string path)
    {
        if (!path.EndsWith(".telemetry.json", StringComparison.OrdinalIgnoreCase) ||
            File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Expected a .telemetry.json file without links");
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > MaxBytes) throw new InvalidDataException("Expected 1..8192 bytes");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return Read(data);
    }

    public byte[] Encode()
    {
        Validate();
        return JsonSerializer.SerializeToUtf8Bytes(this, Format);
    }

    public Report Select(Metrics selection)
    {
        Validate();
        if (selection == Metrics.None || (selection & ~Metrics.All) != 0 ||
            (selection & Metrics.Gameplay) != 0 && Gameplay == null ||
            (selection & Metrics.Performance) != 0 && Performance == null)
            throw new InvalidDataException("Requested metrics were not collected");
        return this with { Gameplay = (selection & Metrics.Gameplay) != 0 ? Gameplay : null,
                           Performance = (selection & Metrics.Performance) != 0 ? Performance : null };
    }

    public Report Merge(Report other)
    {
        Validate();
        other.Validate();
        if (Game != other.Game || Version != other.Version || (Gameplay == null) != (other.Gameplay == null) ||
            (Performance == null) != (other.Performance == null))
            throw new InvalidDataException("Reports require matching game, version and selected groups");
        var combined = this with {
            Sessions = Sessions + other.Sessions,
            Gameplay = Gameplay is {} g && other.Gameplay is {} h ? new Gameplay(
                g.Steps + h.Steps, g.Accepted + h.Accepted, g.Rejected + h.Rejected, g.Restarts + h.Restarts) : null,
            Performance = Performance is {} p && other.Performance is {} q ? new Performance(
                p.Step.Add(q.Step), p.Render.Add(q.Render)) : null
        };
        combined.Validate();
        return combined;
    }
}
