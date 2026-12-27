[CmdletBinding()]
param([Parameter(Mandatory)][string]$Sdk,
      [switch]$RayReconstruction,
      [switch]$Check,
      [string]$Output = (Join-Path $PSScriptRoot '../../.work/streamline'))
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Sdk).Path
$headers = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../renderer')).Path
$modules = 'sl.interposer', 'sl.common', 'sl.pcl', 'sl.reflex', 'sl.dlss_g', 'nvngx_dlssg', 'sl.dlss', 'nvngx_dlss'
$defines = @()
if ($RayReconstruction) {
    $defines += '/DFORGE_RAY_RECONSTRUCTION'
    $modules += 'sl.dlss_d', 'nvngx_dlssd'
}
$files = foreach ($module in $modules) {
    $file = Join-Path $root "bin/x64/$module.dll"
    $signature = Get-AuthenticodeSignature -LiteralPath $file
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )CN=NVIDIA Corporation(,|$)') {
        throw "Expected a signed release runtime from NVIDIA for $module."
    }
    $file
}
$vswhere = Join-Path $([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'MSVC x64 build tools not found.' }
& (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
New-Item -ItemType Directory -Force -Path $Output | Out-Null
Push-Location -LiteralPath $Output
try {
    & cl.exe /nologo /std:c++17 /O2 /W4 /WX /EHsc /MD @defines /LD "/I$headers" "/external:I$root/include" /external:W0 (Join-Path $PSScriptRoot 'streamline.cpp') dxgi.lib wintrust.lib crypt32.lib user32.lib advapi32.lib version.lib /link /INCREMENTAL:NO /OUT:ForgeStreamline.dll
    if ($LASTEXITCODE) { throw 'Streamline module build failed.' }
    if ($Check) {
        $test = Join-Path $PSScriptRoot '../../tests/streamline_pressure.cpp'
        & cl.exe /nologo /std:c++17 /O2 /W4 /WX /EHsc /MD @defines "/I$headers" "/external:I$root/include" /external:W0 $test dxgi.lib wintrust.lib crypt32.lib user32.lib advapi32.lib version.lib /link /INCREMENTAL:NO /OUT:streamline_pressure.exe
        if ($LASTEXITCODE) { throw 'Streamline pressure test build failed.' }
        & ./streamline_pressure.exe
        if ($LASTEXITCODE) { throw 'Streamline pressure test failed.' }
    }
    Copy-Item -LiteralPath $files -Destination '.' -Force
    (Get-Item -LiteralPath './ForgeStreamline.dll').FullName
}
finally { Pop-Location }
