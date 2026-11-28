#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Install')][string]$AddonArchive,
    [Parameter(Mandatory, ParameterSetName = 'Install')][string]$ExpectedSha256,
    [Parameter(ParameterSetName = 'Install')][switch]$FromOfficialRelease,
    [Parameter(ParameterSetName = 'Install')][ValidateNotNullOrEmpty()][string]$PanelVersion,
    [Parameter(Mandatory, ParameterSetName = 'Uninstall')][switch]$Uninstall
)
$ErrorActionPreference = 'Stop'
$isolatedBase = $null
try {
    $target = [IO.Path]::GetFullPath($PSScriptRoot)
    if (![Environment]::Is64BitProcess -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64' -or
        [Environment]::OSVersion.Version.Build -lt 22000 -or
        $target -notin (Join-Path $env:ProgramFiles 'TabletDisplay'),'D:\Projects\TabletDisplayLauncher') {
        throw 'Unsupported installation location or platform（虚拟摄像头要求 Windows 11 x64 和受支持的控制台安装目录）。'
    }
    . (Join-Path $PSScriptRoot 'CameraAddon.ps1')
    $unregister = { param($dll) Invoke-CameraCom $dll -Unregister }
    if ($Uninstall) {
        Remove-CameraAddon $target $unregister
    } else {
        $register = { param($dll) Invoke-CameraCom $dll }
        $runtime = { param($stage) Install-CameraDesktopRuntime $stage }
        $source = if ($FromOfficialRelease) { 'https://api.github.com/repos/XIA020/screen-extension/releases' } else { 'local-archive' }
        Install-CameraAddon $target $AddonArchive $ExpectedSha256 $register $unregister $runtime $source -PanelVersion $PanelVersion
    }
    exit 0
} catch {
    Write-Error -ErrorRecord $_ -ErrorAction Continue
    if ($_.Exception.Message.StartsWith('Restart required')) { exit 3010 }
    exit 1
}
