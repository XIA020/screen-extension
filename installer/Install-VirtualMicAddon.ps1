#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Install')][string]$AddonArchive,
    [Parameter(Mandatory, ParameterSetName = 'Install')][string]$ExpectedSha256,
    [Parameter(ParameterSetName = 'Install')][switch]$FromOfficialRelease,
    [Parameter(ParameterSetName = 'Install')][ValidateNotNullOrEmpty()][string]$PanelVersion,
    [Parameter(ParameterSetName = 'Install')][switch]$InstallLocalSteamDriver,
    [Parameter(Mandatory, ParameterSetName = 'Uninstall')][switch]$Uninstall,
    [Parameter(ParameterSetName = 'Uninstall')][switch]$RemoveUserConfig,
    [Parameter(Mandatory, ParameterSetName = 'DriverCheck')][switch]$CheckDriver
)
$ErrorActionPreference = 'Stop'
try {
    $target = [IO.Path]::GetFullPath($PSScriptRoot)
    if (![Environment]::Is64BitProcess -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64' -or
        [Environment]::OSVersion.Version.Build -lt 19041 -or
        $target -notin (Join-Path $env:ProgramFiles 'TabletDisplay')) {
        throw 'Unsupported installation location or platform（麦克风插件仅支持原生 x64 Windows 10 2004+/Windows 11，请从受管安装目录运行）。'
    }
    . (Join-Path $PSScriptRoot 'MicAddon.ps1')

    if ($CheckDriver) {
        $plan = Get-MicDriverProvisioningPlan -HasIndependentVirtualMic $false
        $plan | ConvertTo-Json -Depth 5
        exit 0
    }

    if ($Uninstall) {
        $userData = if ($RemoveUserConfig) {
            Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'TabletDisplay'
        } else { $null }
        Remove-MicAddon $target $userData
    } else {
        $source = if ($FromOfficialRelease) { 'https://api.github.com/repos/XIA020/screen-extension/releases' } else { 'local-archive' }
        $version = Install-MicAddon $target $AddonArchive $ExpectedSha256 $source -PanelVersion $PanelVersion
        Write-Output "INSTALLED $version"
        if ($InstallLocalSteamDriver) {
            $plan = Get-MicDriverProvisioningPlan -HasIndependentVirtualMic $false
            if ($plan.Action -eq 'install-local-steam-driver') {
                $null = Invoke-LocalSteamMicDriverInstall $plan.LocalSteamDriver.InfPath
                Write-Output 'DRIVER_INSTALLED local-steam-whql'
            } else {
                Write-Output "DRIVER_GUIDANCE $($plan.Action): $($plan.Message)"
            }
        }
    }
    exit 0
} catch {
    Write-Error -ErrorRecord $_ -ErrorAction Continue
    exit 1
}
