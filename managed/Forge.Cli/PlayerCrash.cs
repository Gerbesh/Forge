#if PLAYER
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Forge;

internal static partial class Diagnostics
{
    static string? directory;
    static bool includeInputs, includeDump;
    static int captured;

    internal static void ConfigurePlayer(ref string[] args)
    {
        bool headless = args.Contains("--headless");
        if (headless && !args.Contains("--smoke")) throw new ArgumentException("Expected --smoke with --headless");
        if (!args.Contains("--diagnostics"))
        {
            if (args.Contains("--inputs") || args.Contains("--minidump"))
                throw new ArgumentException("Expected --diagnostics DIRECTORY");
            if (headless) args = ["--smoke", "--headless"];
            return;
        }
        var options = new Args(args.Where(x => x is not ("--smoke" or "--headless" or "--minidump")).ToArray());
        options.Expect(0, "diagnostics", "inputs");
        var root = options.Get("diagnostics")!;
        if (!Path.IsPathFullyQualified(root) ||
            root.Length < 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
            new DriveInfo(root[..1]).DriveType != DriveType.Fixed)
            throw new ArgumentException("Expected an absolute local path for diagnostics");
        for (var folder = new DirectoryInfo(root); folder != null; folder = folder.Parent)
            if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Expected an existing diagnostics directory without links");
        includeInputs = options.Has("inputs");
        includeDump = args.Contains("--minidump");
        directory = root;
        args = headless ? ["--smoke", "--headless"] : args.Contains("--smoke") ? ["--smoke"] : [];
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception error) CaptureFailure(error, "background");
        };
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
    }

    internal static void StepPlayer(Project project, Session session)
    {
        try { session.Advance(1); }
        catch (Exception ex) { CaptureFailure(ex, "step", project, session); throw; }
    }

    // Only the simulation thread can read the timeline, after rollback and
    // before disposal. The report must never mask the game's original failure.
    internal static void CaptureFailure(Exception error, string phase, Project? project = null,
                                        Session? session = null, Input? attempted = null)
    {
        if (directory == null || Interlocked.Exchange(ref captured, 1) != 0) return;
        string stem = Path.Combine(directory, "forge-" + Guid.NewGuid().ToString("N"));
        try
        {
            var report = new Crash(1, phase, DescribeFault(error, out _), project?.Version, project?.Seed, null, null);
            if (project != null && session != null)
            {
                try
                {
                    long tick = session.Game.Tick;
                    var state = new Packet(1, project.Id, project.Contract, project.Hz, project.Design.Navigation,
                        tick, session.Game.Hash(), null);
                    report = report with { Recording = state };
                    if (includeInputs && tick <= CrashTicks)
                    {
                        var log = Journal(session, CrashEvents);
                        var attempt = attempted == null ? null : RecordedEvent(session, attempted, tick, tick);
                        if (log.All(e => e.At <= CrashTicks))
                            report = report with { Recording = state with { Inputs = log }, Attempt = attempt };
                    }
                }
                catch (Exception) { /* A damaged game may not support inspection. */ }
            }
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(report, CrashFormat);
            if (data.Length > CrashBytes && report.Recording is { } packet)
                data = JsonSerializer.SerializeToUtf8Bytes(report with {
                    Recording = packet with { Inputs = null }, Attempt = null }, CrashFormat);
            Wire.Atomic(stem + ".crash.json", data);
        }
        catch (Exception) { /* Diagnostics are best effort. */ }
        if (!includeDump) return;
        try
        {
            // Serialize DbgHelp use on a dedicated thread, not the faulting stack.
            var writer = new Thread(() => WriteLocalDump(stem)) { IsBackground = true };
            writer.Start();
            writer.Join(TimeSpan.FromSeconds(10));
        }
        catch (Exception) { }
    }

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    [DllImport("dbghelp.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool MiniDumpWriteDump(IntPtr process, int pid, SafeFileHandle output, uint flags,
                                         IntPtr exception, IntPtr streams, IntPtr callback);

    // Only this player, never a caller-selected process. The file may contain
    // private stack data, so it remains separate from the review/export format.
    static void WriteLocalDump(string stem)
    {
        const uint filterModulePaths = 0x80, withoutOptionalData = 0x400, ignoreInaccessible = 0x20000;
        string partial = stem + ".dmp.part";
        try
        {
            using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!MiniDumpWriteDump(GetCurrentProcess(), Environment.ProcessId, file.SafeFileHandle,
                    filterModulePaths | withoutOptionalData | ignoreInaccessible, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero))
                    return;
            }
            File.Move(partial, stem + ".dmp");
        }
        catch (Exception) { }
        finally { try { File.Delete(partial); } catch (Exception) { } }
    }
}
#endif
