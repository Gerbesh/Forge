namespace Forge;

internal static partial class Diagnostics
{
    internal static bool IsLocalReport(string path)
    {
        string name = Path.GetFileName(path);
        return name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".dmp.part", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".crash.json", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".telemetry.json", StringComparison.OrdinalIgnoreCase) ||
               ((name.Contains(".crash.json.", StringComparison.OrdinalIgnoreCase) ||
                 name.Contains(".telemetry.json.", StringComparison.OrdinalIgnoreCase)) &&
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }
}
