#if !PLAYER
using System.Diagnostics;
using System.Security.Cryptography;

namespace Forge;

internal static partial class Delivery
{
    static string? SessionHash(string root, string? profile)
    {
        if (profile == null) return null;
        string path = InstalledProfile.SessionFile(root, profile);
        return File.Exists(path) ? Describe(path, "play.json").Sha256 : null;
    }

    static void CheckPlayer(string versions, string id, string slot, string contract, string side)
    {
        string player = Path.Combine(VersionPath(versions, id), "player");
        var start = new ProcessStartInfo(Path.Combine(player, "ForgePlayer.exe"))
        {
            WorkingDirectory = player, UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "--check-transfer", slot, contract }
        };
        start.Environment.Remove("FORGE_SIGNING_KEY_FILE");
        string scratch = InstalledProfile.DirectoryFor(Path.GetDirectoryName(versions)!, slot);
        foreach (var name in new[] { "TEMP", "TMP", "APPDATA", "LOCALAPPDATA", "USERPROFILE", "HOME" })
            start.Environment[name] = scratch;
        start.Environment["FORGE_QA_SILENT"] = "1";
        using var child = Process.Start(start) ?? throw new IOException("Cannot start the transfer check");
        if (!child.WaitForExit(120000))
        {
            child.Kill(entireProcessTree: true);
            child.WaitForExit();
            throw new TimeoutException("Timed out checking the " + side + " recording");
        }
        Require(child.ExitCode == 0, $"The {side} player rejected the recording");
    }

    static InstallationState Activate(string root, string versions, InstallationState? state,
                                      string id, Identity app, ECDsa key, bool migrate)
    {
        string? backup = state?.Profile;
        string? hash = SessionHash(root, backup);
        if (hash != null)
        {
            Require(migrate, "A session exists. Use --migrate-saves player to run both trusted players offline");
            Require(OperatingSystem.IsWindows(), "Windows is required to replay player saves");
        }
        string slot = Guid.NewGuid().ToString("N");
        string folder = Subdir(Subdir(root, "profiles"), slot);
        if (hash != null)
        {
            var current = Installed(versions, state!.Current, app, key, true);
            string input = InstalledProfile.SessionFile(root, slot);
            string old = InstalledProfile.SessionFile(root, backup!);
            File.Copy(old, input);
            try
            {
                Require(SessionHash(root, slot) == hash, "Could not back up the active session");
                CheckPlayer(versions, state.Current, slot, current.Contract, "current");
                Require(SessionHash(root, slot) == hash, "Source replay changed its input");
                CheckPlayer(versions, id, slot, current.Contract, "new");
                var before = Describe(Path.Combine(folder, "before.json"), "proof");
                var after = Describe(Path.Combine(folder, "after.json"), "proof");
                Require(before.Size > 0 && before == after, "Branch or snapshot diverged across versions");
                Require(SessionHash(root, backup) == hash && SessionHash(root, slot) == hash, "Session changed during replay");
                string result = Path.Combine(folder, "migrated.json");
                NoLink(result);
                File.Move(result, input, true);
            }
            catch
            {
                File.Delete(input);
                throw;
            }
            finally
            {
                foreach (string name in new[] { "before.json", "after.json", "migrated.json" })
                    File.Delete(Path.Combine(folder, name));
            }
        }
        return new(id, state?.Current, id, slot, backup, hash);
    }
}
#endif
