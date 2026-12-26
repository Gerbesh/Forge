# Forge

Forge is a game engine with a Rust core, a C ABI, a C# game SDK and a wgpu renderer. Each game owns its world. Forge schedules inputs, records decisions and lets you replay a scene from a checkpoint or take a different branch.

![Line 8 at the ferry terminal](line-pier.png)

## Run a game from source

Install Python 3.11 or later, the [.NET SDK specified by the project](../global.json), Rust with Cargo and a native C toolchain. On Windows use MSVC and the Windows SDK. The first build fetches dependencies. Only open projects you trust. A source project can run build tasks and C# code.

```sh
git clone https://github.com/Gerbesh/Forge.git
cd Forge
python -B tools/build_runner.py
dotnet out/runner/Forge.Runner.dll create my_depot --sample depot
dotnet out/runner/Forge.Runner.dll scenario delivery --project my_depot --session first --locale en
dotnet out/runner/Forge.Runner.dll replay --project my_depot --session first --locale en
```

Use `python3` if necessary. The delivery takes one courier through a blocked warehouse. The scenario clears the passage on tick 48. Expect a score of 1 after 120 ticks and `matchesHead: true` on replay. The named session is saved inside the project. Give each new scenario run a fresh session name.

Try `fork detour --tick 47`, then `simulate --ticks 73` and `compare A detour` with the same project and session. The original courier finishes the job while the second one waits for the crate to move.

The terminal host runs on Windows, Linux and macOS. To take a PNG with a compatible wgpu adapter, run

```sh
dotnet out/runner/Forge.Runner.dll capture --project my_depot --session first --width 1920 --height 1080
```

Read `frame` and the sample coordinates under `pixels["7"]` from the JSON response. Run `inspect pixel X Y --frame ID` with the same project and session to identify the courier in that exact frame. For MCP over stdio use `dotnet` with the absolute DLL path, `mcp --project PATH --session agent1`. The host offers 14 tools. Each writer needs a separate session.

## Play with the Windows interface

From PowerShell in the repository root, run

```powershell
.\forge.cmd run --project samples/line --locale en
```

Press **D** to depart, **X** at the market and **G** at the park. You should get 26 passengers to the ferry. Reverse the two decisions and 19 make it. Stop at both and the boat leaves before you arrive. The three other samples are `depot`, `cleanup` and `orbit`.

In a kit built from this checkout, open `Studio\Compare.cmd` and press **F8** to see how the blocked courier plans a route. Click a declaration or use Tab. Scroll through the code with the arrow keys and press Home to return to the declaration. Esc returns to the paused game. F8 also opens the highlighted object in an F6 selection. The viewer reads a snapshot and cannot modify your files. From a project with source files, `forge context 7 --code 1 --project samples/depot` returns the corresponding excerpt.

Studio and the standalone windowed players target Windows x64. To make a local kit with all four games, use `python -B tools/bundle.py --name Forge-local`. Build outputs live under `out` and are excluded from Git. The optional Heal it adapters require a separate installation. The four samples work independently.

## Verification

Run `python -B tests/check_platform.py` for the core and local server. After building Runner, use `python -B tests/runner_test.py` for the five scenarios, `--render` for optional image checks, and `python -B tests/support_case.py` to locate a dropped input in a synthetic upgrade. The fixture contains no player data. Local support exports are never uploaded automatically.

[Source guide in Russian](../README.md) · [Roadmap](../ROADMAP.md) · [MIT license](../LICENSE)
