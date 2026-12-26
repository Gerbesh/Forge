// Offline process double. No network, child processes, store SDK or accounts.
using System.Text.Json;

var mode = Environment.GetEnvironmentVariable("FORGE_STORE_TEST");
if (mode == null || Environment.GetEnvironmentVariable("FORGE_SIGNING_KEY_FILE") != null) return 7;
File.AppendAllText("invocations.jsonl", JsonSerializer.Serialize(args) + "\n");
Console.Error.WriteLine("private-tool-output");
if (mode == "exit") return 11;
bool approved = mode == "approved";
bool auth = Environment.GetEnvironmentVariable("BUTLER_API_KEY") != null;
if (args is ["+login", "local_fixture", "+run_app_build", var vdf, "+quit"])
{
    if (auth || !File.Exists(vdf) || !vdf.EndsWith(approved || mode == "unconfirmed" ? "app_build_1000.vdf" : "app_preview_1000.vdf"))
        return 2;
    if (mode == "failure") Console.WriteLine("ERROR! build failed");
    else if (approved) Console.WriteLine("Successfully finished AppID 1000 build (BuildID 41)");
    else if (mode == "preview")
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(vdf)!, "../output/preview.txt"), "fixture");
    return 0;
}
if (args is ["validate", "--json", "--platform=windows", "--arch=amd64", var identity, var dir] && identity.StartsWith("--identity="))
{
    if (auth || !File.Exists(Path.Combine(dir, ".itch.toml"))) return 3;
    Console.WriteLine("Validating .itch.toml ForgePlayer.exe");
    return 0;
}
if (args is ["push", "--json", "--userversion", var version, var path, "forge-local/demo-check:windows-beta", ..])
{
    bool dryRun = args.Contains("--dry-run");
    if (dryRun ? auth || !args.Any(a => a.StartsWith("--identity=")) : !auth || !approved) return 4;
    if (!File.ReadAllText(Path.Combine(path, "game.toml")).Contains($"version = \"{version}\"")) return 5;
    int count = Directory.GetFiles(path, "*", SearchOption.AllDirectories).Length;
    if (mode == "omit") count--;
    Console.WriteLine($"Would push ({count} files, 12 dirs, 0 symlinks)");
    if (mode == "malformed") Console.WriteLine("private-tool-output");
    else Console.WriteLine(JsonSerializer.Serialize(new { type = "result",
        value = new { channel = "windows-beta", dryRun, buildId = dryRun ? 0 : 42 } }));
    return 0;
}
return 6;
