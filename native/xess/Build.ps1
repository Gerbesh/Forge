[CmdletBinding()]
param([Parameter(Mandatory)][string]$Sdk,
      [string]$Output, [string]$VulkanHeaders, [string]$SpirvCompiler = 'dxc.exe')
$ErrorActionPreference = 'Stop'
if (!$Output) {
    $Output = Join-Path $PSScriptRoot $(if ($VulkanHeaders) { '../../.work/xess-vulkan' } else { '../../.work/xess' })
}
if ($VulkanHeaders) {
    $vk = (Resolve-Path -LiteralPath (Join-Path $VulkanHeaders 'include')).Path
    $compiler = (Get-Command $SpirvCompiler -CommandType Application -ErrorAction Stop).Source
}
$root = (Resolve-Path -LiteralPath $Sdk).Path
$headers = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../renderer')).Path
$runtime = Join-Path $root 'bin/libxess.dll'
$signature = Get-AuthenticodeSignature -LiteralPath $runtime
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )CN=Intel Corporation(,|$)') {
    throw 'Expected a signed release runtime from Intel.'
}
$vswhere = Join-Path $([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'MSVC x64 build tools not found.' }
& (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
New-Item -ItemType Directory -Force -Path $Output | Out-Null
Push-Location -LiteralPath $Output
try {
    if ($VulkanHeaders) {
        $shader = Join-Path $PSScriptRoot 'vulkan_linear.hlsl'
        $flags = @('-spirv', '-fspv-target-env=vulkan1.2', '-T', 'cs_6_2', '-E', 'main', '-O3', '-WX')
        & $compiler @flags -D INPUT_PASS -Fh prepare_vk.h -Vn kPrepare $shader
        if ($LASTEXITCODE) { throw 'Input SPIR-V conversion shader failed. Use DXC with SPIR-V support.' }
        & $compiler @flags -Fh resolve_vk.h -Vn kResolve $shader
        if ($LASTEXITCODE) { throw 'Output SPIR-V conversion shader failed.' }
        $file = 'ForgeXessVulkan.dll'
        & cl.exe /nologo /std:c++17 /O2 /W4 /WX /EHsc /MT /LD "/I$headers" /I. "/external:I$root/inc" "/external:I$vk" /external:W0 (Join-Path $PSScriptRoot 'vulkan.cpp') /link /INCREMENTAL:NO "/OUT:$file"
        if ($LASTEXITCODE) { throw 'Vulkan XeSS module build failed.' }
    } else {
        $file = 'ForgeXess.dll'
        $shader = Join-Path $PSScriptRoot '../reconstruction/linear.hlsl'
        & dxc.exe -T cs_6_0 -E main -D INPUT_PASS -O3 -WX -Ges -Qstrip_debug -Qstrip_reflect -Fh prepare.h -Vn kPrepare $shader
        if ($LASTEXITCODE) { throw 'Input conversion shader failed.' }
        & dxc.exe -T cs_6_0 -E main -O3 -WX -Ges -Qstrip_debug -Qstrip_reflect -Fh resolve.h -Vn kResolve $shader
        if ($LASTEXITCODE) { throw 'Output conversion shader failed.' }
        & dxc.exe -T cs_6_0 -E main -O3 -WX -Ges -Qstrip_debug -Qstrip_reflect -Fh uncover_cs.h -Vn kUncover (Join-Path $PSScriptRoot '../reconstruction/uncover.hlsl')
        if ($LASTEXITCODE) { throw 'Coverage shader build failed.' }
        & cl.exe /nologo /std:c++17 /O2 /W4 /WX /EHsc /MT /LD "/I$headers" /I. "/external:I$root/inc" /external:W0 (Join-Path $PSScriptRoot 'xess.cpp') /link /INCREMENTAL:NO /OUT:ForgeXess.dll
        if ($LASTEXITCODE) { throw 'XeSS module build failed.' }
    }
    Copy-Item -LiteralPath $runtime -Destination './libxess.dll' -Force
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE.txt') -Destination './XeSS-LICENSE.txt' -Force
    (Get-Item -LiteralPath $file).FullName
}
finally { Pop-Location }
