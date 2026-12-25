param(
    [Parameter(Mandatory)][string]$HealBin,
    [string]$ForgeCore = (Join-Path $PSScriptRoot '..\..\native\core\target\release\forge_core.dll')
)
$ErrorActionPreference = 'Stop'
$HealBin = (Resolve-Path -LiteralPath $HealBin).Path
$ForgeCore = (Resolve-Path -LiteralPath $ForgeCore).Path
foreach ($file in 'HealIt.Simulation.dll','HealIt.Content.dll','HealIt.Domain.dll','JsonSchema.Net.dll','JsonPointer.Net.dll','Json.More.dll','Humanizer.dll') {
    if (-not (Test-Path -LiteralPath (Join-Path $HealBin $file) -PathType Leaf)) { throw "Missing $file" }
}
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$work = Join-Path $root ('.work\heal\' + [guid]::NewGuid().ToString('N'))
$packages = New-Item -ItemType Directory -Path (Join-Path $work 'empty-source') -Force
Push-Location -LiteralPath $work
try {
    dotnet build (Join-Path $PSScriptRoot 'HealCheck.csproj') -c Release --artifacts-path $work --source $packages.FullName "-p:HealBin=$HealBin" "-p:ForgeCore=$ForgeCore" -p:NuGetAudit=false --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw "Adapter build failed ($LASTEXITCODE)" }
    dotnet (Join-Path $work 'bin\HealCheck\release\HealCheck.dll') $HealBin
    if ($LASTEXITCODE -ne 0) { throw "Simulation check failed ($LASTEXITCODE)" }
}
finally { Pop-Location }
