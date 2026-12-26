using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Forge;

// An installed game has no command dispatcher, project selection or SDK compiler.
internal static class Play
{
    static int Main(string[] argv)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            bool prepare = argv is ["--prepare-save"];
            var args = prepare ? new Args("play") : new Args(["play", ..argv]);
            if (args.Has("import-save")) args.Expect(1, "import-save");
            else
            {
                args.Expect(1, "locale", "width", "height", "sound", "slow-frames");
                WindowPlayer.Validate(args);
            }
            using var project = new Project(Project.Home, Preferences.From(args));
            using var build = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Project.Home, "build.json")));
            var info = build.RootElement;
            if (info.GetProperty("contract").GetString() != project.Contract ||
                info.GetProperty("project").GetString() != project.Id || info.GetProperty("development").GetBoolean())
                throw new InvalidDataException("Game files do not match this build.");
            using var profile = new GameProfile(project.Id, project.Contract);
            if (prepare || args.Has("import-save"))
            {
                Console.WriteLine(Wire.Text(prepare ? profile.Prepare(project) : profile.Import(project, args.Get("import-save")!)));
                return 0;
            }
            string file = profile.Recording;
            using var session = new Session(project.Create, project.Contract, "main", project.Hz, project.Seed, file);
            project.Design.Validate(session.Game);
            Console.WriteLine(Wire.Text(WindowPlayer.Run(project, session, new Host(project, session, profile.DirectoryPath, file), args)));
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Wire.Text(new { ok = false, error = e.Message, type = e.GetType().Name }));
            return 1;
        }
    }
}
