# Windows. Run in a child PowerShell process. Uses only previously imported game
# assets and a local NuGet cache. Does not launch Godot or alter the source tree.
param([Parameter(Mandatory)][string]$HealRoot)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $HealRoot).Path
$work = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\.work\heal-frame'))
$project = Join-Path $work 'project'
if (Test-Path -LiteralPath $project) { throw "Copy already exists at $project" }
if (!(Test-Path -LiteralPath "$source\HealIt.csproj") -or
    !(Test-Path -LiteralPath "$source\.godot\imported")) { throw 'Expected an imported Heal it project' }

# Only the game, schema inputs and the two QA helpers. Never traverse the whole checkout.
New-Item -ItemType Directory -Path "$project\game\tests","$project\v04\fixtures","$project\v04\schemas" | Out-Null
Copy-Item -LiteralPath "$source\project.godot","$source\default_bus_layout.tres","$source\Directory.Build.props",
    "$source\global.json","$source\HealIt.csproj" -Destination $project
Get-ChildItem -LiteralPath "$source\game" -File -Attributes !ReparsePoint |
    Where-Object Extension -In '.cs','.uid','.tscn','.gd','.gdshader','.tres' |
    Copy-Item -Destination "$project\game"
Copy-Item -LiteralPath "$source\game\tests\qa_window.gd","$source\game\tests\run_godot.py" -Destination "$project\game\tests"
Copy-Item -LiteralPath "$source\v04\fixtures\balance.v0.4.json" -Destination "$project\v04\fixtures"
foreach ($schema in 'content_catalog','mod_manifest','disease_definition') {
    Copy-Item -LiteralPath "$source\v04\schemas\$schema.schema.json" -Destination "$project\v04\schemas"
}
foreach ($tree in 'game\assets','game\content','game\domain','game\locale','game\persistence',
                     'game\platform','game\simulation','ui','.godot\imported') {
    $from = Get-Item -LiteralPath "$source\$tree"
    if ($from.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link at $tree" }
    robocopy $from.FullName "$project\$tree" /E /XJ /R:0 /W:0 /NP /NFL /NDL /NJH /NJS /XD .git .qa .godot .codegraph bin obj __pycache__ .history /XF *.log *.tmp *.bak *.pdb *.blend *.blend1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copy failed at $tree" }
}
Copy-Item -LiteralPath "$source\.godot\global_script_class_cache.cfg","$source\.godot\uid_cache.bin",
    "$source\.godot\.gdignore" -Destination "$project\.godot"

# Remove the early user:// renderer override before the game can read its settings.
$config = Join-Path $project 'project.godot'
$text = [IO.File]::ReadAllText($config).Replace('config/name="Heal it"', 'config/name="ForgeFrameIsolatedQA"')
$text = $text.Replace('config/project_settings_override="user://renderer.cfg"', 'config/project_settings_override=""')
if ($text.Contains('user://') -or !$text.Contains('config/name="ForgeFrameIsolatedQA"')) {
    throw 'Check the storage settings of this project version'
}
[IO.File]::WriteAllText($config, $text, [Text.UTF8Encoding]::new($false))

Set-Location -LiteralPath $project
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_HOME = Join-Path $work 'dotnet-home'
if (!$env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = Join-Path $env:USERPROFILE '.nuget\packages' }
dotnet build HealIt.csproj -p:NuGetAudit=false "-p:RestoreSources=$env:NUGET_PACKAGES" --nologo
if ($LASTEXITCODE -ne 0) { throw 'Offline build failed' }
New-Item -Path "$project\.forge-copy" -ItemType File | Out-Null
