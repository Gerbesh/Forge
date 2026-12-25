using System.Runtime.Loader;

if (args.Length != 1) throw new ArgumentException("Run check.ps1 with a local simulation build.");
string source = Path.GetFullPath(args[0]);
string profile = Path.Combine(AppContext.BaseDirectory, "test-profile", Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("HEALIT_SAVE_ROOT", profile);
Environment.SetEnvironmentVariable("HEALIT_SETTINGS_PATH", Path.Combine(profile, "settings.cfg"));
// The simulation and its JSON validator ship together in the console runner's build.
AssemblyLoadContext.Default.Resolving += (context, name) =>
    name.Name is "HealIt.Simulation" or "HealIt.Domain" or "HealIt.Content"
        or "JsonSchema.Net" or "JsonPointer.Net" or "Json.More" or "Humanizer"
        ? context.LoadFromAssemblyPath(Path.Combine(source, name.Name + ".dll")) : null;
Comparison.Run();
