[CmdletBinding()]
param([Parameter(Mandatory)][string]$Sdk,
      [string]$Output = (Join-Path $PSScriptRoot '../../.work/dlss'))
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Sdk).Path
$headers = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../renderer')).Path
$lib = Join-Path $root 'lib/Windows_x86_64/x64/nvsdk_ngx_s.lib'
$runtime = Join-Path $root 'lib/Windows_x86_64/rel/nvngx_dlss.dll'
$signature = Get-AuthenticodeSignature -LiteralPath $runtime
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )CN=NVIDIA Corporation(,|$)') {
    throw 'Expected a signed release runtime from NVIDIA.'
}
$vswhere = Join-Path $([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'MSVC x64 build tools not found.' }
& (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
New-Item -ItemType Directory -Force -Path $Output | Out-Null
Push-Location -LiteralPath $Output
try {
    & cl.exe /nologo /std:c++17 /O2 /W4 /WX /EHsc /MT /LD "/I$headers" "/external:I$root/include" /external:W0 (Join-Path $PSScriptRoot 'dlss.cpp') $lib advapi32.lib user32.lib /link /INCREMENTAL:NO /OUT:ForgeDlss.dll
    if ($LASTEXITCODE) { throw 'DLSS module build failed.' }
    Copy-Item -LiteralPath $runtime -Destination './nvngx_dlss.dll' -Force
    (Get-Item -LiteralPath './ForgeDlss.dll').FullName
}
finally { Pop-Location }
