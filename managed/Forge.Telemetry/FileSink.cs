namespace Forge.Telemetry;

/// <summary>Commit a new local report without replacing an earlier one or exposing partial content.</summary>
public sealed class FileSink(string path) : ITelemetrySink
{
    public void Write(Report report)
    {
        if (!path.EndsWith(".telemetry.json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a new .telemetry.json file");
        byte[] bytes = report.Encode();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream) stream.Write(bytes);
            File.Move(temp, path);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}
