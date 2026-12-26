#if !PLAYER
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Forge;

internal static partial class Delivery
{
    static object RunStoreTool(Args args, string store, StoreFiles generated, string stage, Manifest manifest, int files)
    {
        string target = generated.Target;
        string mode = Need(args, "mode");
        Require(mode is "preview" or "upload", "Expected --mode preview or upload");
        bool upload = mode == "upload";
        Require(upload ? args.Get("confirm") == target : !args.Has("confirm"),
                "Only upload requires --confirm matching the exact store target");
        string tool = Need(args, "tool");
        Require(Path.IsPathFullyQualified(tool) && File.Exists(tool), "Specify an absolute store tool path");
        NoLink(tool);
        string name = store == "itch" ? "butler" : "steamcmd";
        Require(Path.GetFileName(tool).Equals(OperatingSystem.IsWindows() ? name + ".exe" : name,
                StringComparison.OrdinalIgnoreCase), "Expected " + name + " executable");
        if (store == "itch")
        {
            // Validate and enumerate with no token even before an approved upload.
            string content = Path.Combine(stage, "content");
            string identity = "--identity=" + Path.Combine(stage, Guid.NewGuid().ToString("N"));
            string check = InvokeStore(tool, false, "validate", "--json", "--platform=windows", "--arch=amd64", identity, content);
            Require(check.Contains("ForgePlayer.exe") && check.Contains(".itch.toml"), "butler did not validate the launcher");
            string[] push = ["push", "--json", "--userversion", manifest.Version, content, target];
            string preview = InvokeStore(tool, false, [.. push, "--dry-run", identity]);
            Require(preview.Contains($"({files} files,") && preview.Contains("0 symlinks)"),
                    "butler did not include every release file");
            var channel = target.Split(':')[1];
            ButlerResult(preview, channel, true);
            if (upload) CheckStage(stage, manifest, generated);
            long buildId = upload ? ButlerResult(InvokeStore(tool, true, push), channel, false) : 0;
            return new { mode, validated = true, dryRun = !upload, buildId };
        }

        string user = Environment.GetEnvironmentVariable("FORGE_STEAM_BUILD_USER") ?? "";
        Require(user.Length is > 0 and <= 64 && user.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'),
                "SteamCMD needs a configured FORGE_STEAM_BUILD_USER");
        string app = target.Split('/')[0];
        string script = Path.Combine(stage, "scripts", $"app_{(upload ? "build" : "preview")}_{app}.vdf");
        string directory = Path.Combine(stage, "output");
        var previous = Directory.GetFiles(directory).ToDictionary(f => f, File.GetLastWriteTimeUtc);
        string output = InvokeStore(tool, false, "+login", user, "+run_app_build", script, "+quit");
        Require(!Regex.IsMatch(output, @"(?i)\b(error|failed|failure)\b"), "Check SteamCMD build logs before retrying");
        var id = Regex.Match(output, $@"(?i)Successfully finished AppID {app} build \(BuildID (\d+)\)");
        Require(!upload || id.Success, "No confirmed Steam BuildID. Check Steamworks before retrying");
        Require(upload || Directory.EnumerateFiles(directory).Any(f =>
                    !previous.TryGetValue(f, out var time) || time != File.GetLastWriteTimeUtc(f)),
                "SteamCMD did not generate preview output");
        // The build logs and manifest still need operator review.
        return new { mode, buildId = id.Success ? id.Groups[1].Value : null,
                     output = directory, reviewRequired = true };
    }

    static long ButlerResult(string log, string channel, bool preview)
    {
        const string error = "Unexpected butler result. Check the channel before retrying";
        try
        {
            string last = log.TrimEnd().Split('\n')[^1];
            using var doc = JsonDocument.Parse(last);
            var root = doc.RootElement;
            var value = root.GetProperty("value");
            long id = value.GetProperty("buildId").GetInt64();
            Require(root.GetProperty("type").GetString() == "result" &&
                    value.GetProperty("channel").GetString() == channel &&
                    value.GetProperty("dryRun").GetBoolean() == preview &&
                    (preview ? id == 0 : id > 0), error);
            return id;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException(error);
        }
    }

    // These are user-selected, trusted executables. Never execute a command from
    // project configuration. Do not copy tool output or credentials into CLI JSON.
    static string InvokeStore(string tool, bool itchAuth, params string[] args)
    {
        var info = new ProcessStartInfo(tool) {
            WorkingDirectory = Path.GetDirectoryName(tool)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        info.Environment.Remove("FORGE_SIGNING_KEY_FILE");
        info.Environment.Remove("FORGE_STEAM_BUILD_USER");
        if (!itchAuth) info.Environment.Remove("BUTLER_API_KEY");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Cannot start store tool");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(45));
        try
        {
            Task.WhenAll(process.WaitForExitAsync(), output, errors).WaitAsync(timeout.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            throw new TimeoutException("Store tool timed out. Check the store before retrying");
        }
        Require(process.ExitCode == 0, $"Store tool failed ({process.ExitCode}). Check the store before retrying");
        return output.Result;
    }
}
#endif
