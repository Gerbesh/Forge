[CmdletBinding()]
param([Parameter(Mandatory)][string]$Sdk,
      [string]$Output,
      [switch]$Interpolation,
      [switch]$FullRange)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $Sdk 'Kits/FidelityFX')).Path
$headers = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../renderer')).Path
$modules = @('amd_fidelityfx_loader_dx12.dll','amd_fidelityfx_upscaler_dx12.dll')
$defines = @()
if ($FullRange) { $defines += '/DFORGE_FSR_FULL_RANGE' }
if ($Interpolation) {
    $defines += '/DFORGE_INTERPOLATION'
    $modules += 'amd_fidelityfx_framegeneration_dx12.dll'
    if (!$Output) { $Output = Join-Path $PSScriptRoot '../../.work/fsr-interpolation' }
}
if (!$Output) { $Output = Join-Path $PSScriptRoot '../../.work/fsr' }
foreach ($name in $modules) {
    $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $root "signedbin/$name")
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )CN=Advanced Micro Devices(,|$)') {
        throw "Expected a signed release runtime from AMD in $name"
    }
}
$vswhere = Join-Path $([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'MSVC x64 build tools not found.' }
& (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
New-Item -ItemType Directory -Force -Path $Output | Out-Null
Push-Location -LiteralPath $Output
try {
    $shader = Join-Path $PSScriptRoot '../reconstruction/linear.hlsl'
    & dxc.exe -T cs_6_0 -E main -D INPUT_PASS -D DEPTH_PASS -O3 -WX -Ges -Qstrip_debug -Qstrip_reflect -Fh prepare.h -Vn kPrepare $shader
    if ($LASTEXITCODE) { throw 'Input conversion shader failed.' }
    & dxc.exe -T cs_6_0 -E main -O3 -WX -Ges -Qstrip_debug -Qstrip_reflect -Fh resolve.h -Vn kResolve $shader
    if ($LASTEXITCODE) { throw 'Output conversion shader failed.' }
    if ($Interpolation) {
        & dxc.exe -T cs_6_0 -E main -D INPUT_PASS -D DEPTH_PASS -D MOTION_ONLY -O3 -WX -Ges -Qstrip_debug -Qstrip_reflect -Fh flow.h -Vn kFlow $shader
        if ($LASTEXITCODE) { throw 'Motion conversion shader failed.' }
    }
    & cl.exe /nologo @defines /std:c++17 /O2 /W4 /WX /EHsc /MT /LD "/I$headers" /I. "/external:I$root" /external:W0 (Join-Path $PSScriptRoot 'fsr.cpp') /link /INCREMENTAL:NO /OUT:ForgeFsr.dll
    if ($LASTEXITCODE) { throw 'FSR module build failed.' }
    foreach ($name in $modules) {
        Copy-Item -LiteralPath (Join-Path $root "signedbin/$name") -Destination . -Force
    }
    Copy-Item -LiteralPath (Join-Path $root 'docs/license.md') -Destination './FSR-LICENSE.md' -Force
    (Get-Item -LiteralPath './ForgeFsr.dll').FullName
}
finally { Pop-Location }
