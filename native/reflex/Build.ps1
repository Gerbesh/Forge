[CmdletBinding()]
param([Parameter(Mandatory)][string]$Sdk,
      [string]$Output = (Join-Path $PSScriptRoot '../../.work/reflex'))
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Sdk).Path
$headers = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../renderer')).Path
$lib = Join-Path $root 'amd64/nvapi64.lib'
foreach ($file in @('nvapi.h','License.txt','amd64/nvapi64.lib')) {
    if (!(Test-Path -LiteralPath (Join-Path $root $file) -PathType Leaf)) { throw "Missing NVAPI file $file" }
}
$vswhere = Join-Path $([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'MSVC x64 build tools not found.' }
& (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
New-Item -ItemType Directory -Force -Path $Output | Out-Null
Push-Location -LiteralPath $Output
try {
    & cl.exe /nologo /std:c++17 /O2 /W4 /WX /EHsc /MT /LD "/I$headers" "/external:I$root" /external:W0 (Join-Path $PSScriptRoot 'reflex.cpp') $lib user32.lib /link /INCREMENTAL:NO /OUT:ForgeReflex.dll
    if ($LASTEXITCODE) { throw 'Reflex module build failed.' }
    Copy-Item -LiteralPath (Join-Path $root 'License.txt') -Destination './NVAPI-License.txt' -Force
    (Get-Item -LiteralPath './ForgeReflex.dll').FullName
}
finally { Pop-Location }
