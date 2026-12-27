[CmdletBinding()]
param([Parameter(Mandatory)][string]$Sdk,
      [switch]$RayReconstruction,
      [string]$VulkanHeaders,
      [string]$Output = (Join-Path $PSScriptRoot '../../.work/dlss'))
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Sdk).Path
$headers = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../renderer')).Path
$lib = Join-Path $root 'lib/Windows_x86_64/x64/nvsdk_ngx_s.lib'
$runtime = Join-Path $root 'lib/Windows_x86_64/rel/nvngx_dlss.dll'
$options = @('/MT')
if ($VulkanHeaders) {
    if ($RayReconstruction) { throw 'Ray Reconstruction requires the DX12 build.' }
    $vk = (Resolve-Path -LiteralPath (Join-Path $VulkanHeaders 'include')).Path
    if (!(Test-Path -LiteralPath "$vk/vulkan/vulkan.h")) { throw 'Vulkan-Headers include directory not found.' }
    $runtime = Join-Path $root 'bin/x64/nvngx_dlss.dll'
    $root = Join-Path $root 'external/ngx-sdk'
    $lib = Join-Path $root 'lib/Windows_x86_64/nvsdk_ngx_d.lib'
} elseif ($RayReconstruction) {
    # The Streamline distribution includes both NGX headers and the release
    # dynamic-CRT import library. The plug-in talks directly to NGX.
    $runtime = @('nvngx_dlss.dll', 'nvngx_dlssd.dll') | ForEach-Object { Join-Path $root "bin/x64/$_" }
    $root = Join-Path $root 'external/ngx-sdk'
    $lib = Join-Path $root 'lib/Windows_x86_64/nvsdk_ngx_d.lib'
    $options = @('/MD','/DFORGE_RAY_RECONSTRUCTION')
}
foreach ($dll in $runtime) {
    $signature = Get-AuthenticodeSignature -LiteralPath $dll
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )CN=NVIDIA Corporation(,|$)') {
        throw 'Expected signed release runtimes from NVIDIA.'
    }
}
$vswhere = Join-Path $([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'MSVC x64 build tools not found.' }
& (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
New-Item -ItemType Directory -Force -Path $Output | Out-Null
Push-Location -LiteralPath $Output
try {
    if ($VulkanHeaders) {
        & cl.exe /nologo /std:c++17 /O2 /W4 /WX /EHsc /MD /LD "/I$headers" "/external:I$vk" "/external:I$root/include" /external:W0 (Join-Path $PSScriptRoot 'vulkan.cpp') $lib advapi32.lib user32.lib /link /INCREMENTAL:NO /OUT:ForgeDlssVulkan.dll
        if ($LASTEXITCODE) { throw 'Vulkan DLSS module build failed.' }
        Copy-Item -LiteralPath $runtime -Destination . -Force
        (Get-Item -LiteralPath './ForgeDlssVulkan.dll').FullName
        return
    }
    & dxc.exe -T cs_6_0 -E main -O3 -WX -Ges -Qstrip_debug -Qstrip_reflect -Fh uncover_cs.h -Vn kUncover (Join-Path $PSScriptRoot '../reconstruction/uncover.hlsl')
    if ($LASTEXITCODE) { throw 'Coverage shader build failed.' }
    & cl.exe /nologo /I. /std:c++17 /O2 /W4 /WX /EHsc @options /LD "/I$headers" "/external:I$root/include" /external:W0 (Join-Path $PSScriptRoot 'dlss.cpp') $lib advapi32.lib user32.lib /link /INCREMENTAL:NO /OUT:ForgeDlss.dll
    if ($LASTEXITCODE) { throw 'DLSS module build failed.' }
    Copy-Item -LiteralPath $runtime -Destination . -Force
    (Get-Item -LiteralPath './ForgeDlss.dll').FullName
}
finally { Pop-Location }
