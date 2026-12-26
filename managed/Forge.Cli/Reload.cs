namespace Forge;

internal sealed partial class Host
{
    string? undoRoot;
    Preferences? undoSettings;
    ProjectGraph.Binding? binding, undoBinding;
    public void PinCatalog() => binding = new ProjectGraph.Binding(Root, pinCode:true);
    internal ProjectGraph.SourceBook Source(IGame game,string key) =>
        (binding ?? new ProjectGraph.Binding(Root, pinCode:true)).Code(game,s.Branch,key,p.Contract,binding!=null);
    string Frozen(Project project) => Path.Combine(state, "versions", project.Contract);

    void Freeze(Project current)
    {
        string dir = Frozen(current);
        if (Directory.Exists(dir)) return;
        // Freeze the installed binaries and data while they still match the active world.
        string staging = dir + "-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        File.Copy(current.Module, Path.Combine(staging, "Game.dll"));
        File.Copy(Path.Combine(current.Root, "game.toml"), Path.Combine(staging, "game.toml"));
        foreach (var area in Project.ContentFolders)
            if (Directory.Exists(Path.Combine(current.Root, area)))
                Project.Copy(Path.Combine(current.Root, area), Path.Combine(staging, area));
        using var frozen = new Project(staging, current.Design.Overrides);
        if (frozen.Contract != current.Contract) throw new IOException("Project changed while copying the runtime revision");
        Directory.Move(staging, dir);
    }
    public void PrepareInteractive()
    {
        p.Design.Validate(s.Game);
        Freeze(p);
        PinCatalog();
        Save();
    }

    public object Reload(Preferences prefs, bool undo, bool fromSource)
    {
        if (undo && undoRoot == null) throw new InvalidOperationException("No previous content revision");
        var root = undo ? undoRoot! : fromSource ? Root : Frozen(p);
        if (undo) prefs = undoSettings!;
        var before = p;
        string? backup = null;
        Project? next = null;
        try
        {
            next = new Project(root, prefs);
            if (next.Id != before.Id || next.Seed != s.Seed || next.Hz != s.Hz)
                throw new InvalidDataException("A change of game ID, clock or seed requires a new session");
            bool changed = next.Contract != p.Contract;
            var nextBinding = undo ? undoBinding : fromSource ? new ProjectGraph.Binding(Root, pinCode:true) : binding;
            // Editing a GLB alone does not change the installed contract until reimport.
            if (fromSource && !undo && (Directory.Exists(Path.Combine(Root, "entities")) ||
                Directory.Exists(Path.Combine(Frozen(before), "entities"))))
                nextBinding!.Validate();
            if (changed)
            {
                Freeze(next);
                Save();
                string dir = Frozen(before);
                using var previous = new Project(dir, before.Design.Overrides);
                if (previous.Contract != before.Contract) throw new InvalidDataException("The saved project revision has been modified");
                backup = Path.Combine(dir, ".forge", "sessions", s.Name, "session.json");
                Wire.Atomic(backup, File.ReadAllBytes(file));
            }
            s.Rebind(next.Create, next.Contract, game =>
            {
                next.Design.Validate(game);
                if (!game.Actions.Select(a => (a.Id, a.TakesCell, a.TakesPath)).SequenceEqual(s.Game.Actions.Select(a => (a.Id, a.TakesCell, a.TakesPath))))
                    throw new InvalidDataException("Changing registered commands requires a new session");
                var v = new View { Design = next.Design };
                v.Render(game, 1920, 1080, game.Info.Actor);
                if (v.Triangles == 0) throw new InvalidDataException("Empty preview");
            }, file);
            if (changed)
            {
                undoRoot = Frozen(before);
                undoSettings = before.Design.Overrides;
                undoBinding = binding;
            }
            binding = nextBinding;
            p = next;
            before.Dispose();
            return new { ok = true, changed, previous = before.Contract, contract = p.Contract, backup, design = p.Design.Report, world = s.Report() };
        }
        catch { next?.Dispose(); throw; }
    }

    object Compare(string left, string right)
    {
        object Report(string branch)
        {
            var game = s.Read(branch);
            return new { branch, tick = game.Tick, hash = game.Hash(), score = game.Score, status = game.Status, world = game.Inspect(0) };
        }
        var a = s.Read(left);
        var b = s.Read(right);
        long end = Math.Min(a.Tick, b.Tick);
        // Journal comparison is exact even if the worlds have converged again.
        var tracks = s.Dump().GetProperty("tracks");
        var logA = tracks.GetProperty(left).GetProperty("log").EnumerateArray().ToArray();
        var logB = tracks.GetProperty(right).GetProperty("log").EnumerateArray().ToArray();
        int n = 0;
        while (n < logA.Length && n < logB.Length &&
            logA[n].GetProperty("at").GetInt64() == logB[n].GetProperty("at").GetInt64() &&
            logA[n].GetProperty("input").GetRawText() == logB[n].GetProperty("input").GetRawText()) n++;
        object? Next(System.Text.Json.JsonElement[] log) => n >= log.Length ? null : log[n];
        return new
        {
            left = Report(left),
            right = Report(right),
            commonInputs = n,
            nextLeft = Next(logA),
            nextRight = Next(logB),
            commonTick = end,
            equalAtCommonTick = s.Read(left, end).Hash() == s.Read(right, end).Hash()
        };
    }
}
