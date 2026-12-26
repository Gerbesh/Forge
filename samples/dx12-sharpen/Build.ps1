[CmdletBinding()]
param([switch]$Test)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$out = Join-Path $root '.work/dx12-sharpen'
$headers = Join-Path $root 'native/renderer'
$vswhere = Join-Path $([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'MSVC x64 build tools not found.' }
& (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation

New-Item -ItemType Directory -Force -Path $out | Out-Null
Push-Location -LiteralPath $out
try {
    & dxc.exe -T cs_6_0 -E sharpen -O3 -WX -Ges -Qstrip_debug -Qstrip_reflect -Fh sharpen_dxil.h -Vn kSharpen (Join-Path $PSScriptRoot 'sharpen.hlsl')
    if ($LASTEXITCODE -ne 0) { throw 'DXC failed.' }
    & cl.exe /nologo /std:c++17 /permissive- /O2 /W4 /WX /EHsc /MT /LD "/I$headers" "/I$out" (Join-Path $PSScriptRoot 'sharpen.cpp') /link /Brepro /INCREMENTAL:NO /OUT:ForgeSharpen.dll
    if ($LASTEXITCODE -ne 0) { throw 'DLL build failed.' }
    (Get-Item -LiteralPath './ForgeSharpen.dll').FullName
    if ($Test) {
        & cl.exe /nologo /std:c++17 /permissive- /O2 /W4 /WX /EHsc /MT "/I$headers" (Join-Path $PSScriptRoot 'check.cpp') /link /INCREMENTAL:NO sharpen.lib dxgi.lib d3d12.lib
        if ($LASTEXITCODE -ne 0) { throw 'Test build failed.' }
        & ./check.exe
        if ($LASTEXITCODE -ne 0) { throw 'DX12 check failed.' }
    }
}
finally {
    Pop-Location
}
