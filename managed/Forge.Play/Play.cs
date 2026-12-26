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
            var args = new Args(["play", ..argv]);
            args.Expect(1, "locale", "width", "height");
            WindowPlayer.Validate(args);
            using var project = new Project(Project.Home, Preferences.From(args));
            using var build = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Project.Home, "build.json")));
            var info = build.RootElement;
            if (info.GetProperty("contract").GetString() != project.Contract ||
                info.GetProperty("project").GetString() != project.Id || info.GetProperty("development").GetBoolean())
                throw new InvalidDataException("Game files do not match this build.");
            string data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create);
            if (!Path.IsPathFullyQualified(data)) throw new IOException("Missing local profile directory");
            string state = Path.Combine(data, "Forge", "games", Check.Id(project.Id), project.Contract);
            Directory.CreateDirectory(state);
            using var writer = new FileStream(Path.Combine(state, "writer.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            string file = Path.Combine(state, "session.json");
            using var session = new Session(project.Create, project.Contract, "main", project.Hz, project.Seed, file);
            project.Design.Validate(session.Game);
            Console.WriteLine(Wire.Text(WindowPlayer.Run(project, session, new Host(project, session, state, file), args)));
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Wire.Text(new { ok = false, error = e.Message, type = e.GetType().Name }));
            return 1;
        }
    }
}
