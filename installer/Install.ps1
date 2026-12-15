#Requires -Version 5.1
param(
    [switch]$PreflightOnly,
    [switch]$AllowExperimentalWin10,
    [switch]$LegacyFixture,
    [switch]$ShowPreflightWindow,
    [switch]$PrepareSecondDisplay,
    [switch]$Uninstall,
    [switch]$Purge,
    [switch]$ConfirmPurge,
    [switch]$ReleaseUpdate,
    [switch]$MigrateIndependentSunshine,
    [switch]$RollbackIndependentSunshine,
    [switch]$RollbackManagedHost,
    [string]$InstallerSource,
    [string]$InstallDir,
    [string]$IsolatedRoot,
    [switch]$InstallVirtualCameraAddon,
    [switch]$UninstallVirtualCameraAddon,
    [switch]$InstallVirtualMicAddon,
    [switch]$UninstallVirtualMicAddon,
    [string]$AddonArchive,
    [string]$ExpectedSha256
)
$ErrorActionPreference = 'Stop'
if ($Purge -and !$ConfirmPurge) { exit 1223 }
if (($ConfirmPurge -and !$Purge) -or ($Purge -and (!$Uninstall -or
    @($PSBoundParameters.Keys | Where-Object { $_ -notin 'Uninstall','Purge','ConfirmPurge','IsolatedRoot','InstallDir' }).Count))) { exit 2 }
. (Join-Path $PSScriptRoot 'Purge.ps1')
$textModule = Join-Path $PSScriptRoot 'TextFiles.ps1'
if (!(Test-Path -LiteralPath $textModule -PathType Leaf)) { $textModule = Join-Path (Split-Path $PSScriptRoot) 'TextFiles.ps1' }
. $textModule
. (Join-Path $PSScriptRoot 'HostPorts.ps1')
. (Join-Path $PSScriptRoot 'Preflight.ps1')
. (Join-Path $PSScriptRoot 'ProductHost.ps1')
. (Join-Path $PSScriptRoot 'MttTargets.ps1')
if ($LegacyFixture -and !$IsolatedRoot) { throw '旧行为替身只允许在隔离根目录使用。' }
Add-Type -AssemblyName System.Security

function Write-SetupProgress([int]$Percent, [string]$Message) {
    if ($PreflightOnly) { return }
    if ($Percent -lt 0) { $Percent = 0 }
    if ($Percent -gt 100) { $Percent = 100 }
    Write-Host ("TD_PROGRESS:{0}:{1}" -f $Percent, $Message)
}

function Test-OwnedUninstallRegistration($Registration, [string]$AppDir) {
    if (!$Registration -or $Registration.InstallLocation -ne $AppDir) { return $false }
    $legacyCmd = '"{0}" --uninstall' -f (Join-Path $AppDir 'TabletDisplay-Setup.exe')
    $standaloneExe = Join-Path $AppDir '卸载屏幕扩展.exe'
    $standaloneCmd = '"{0}"' -f $standaloneExe
    $standaloneArgCmd = '"{0}" --uninstall' -f $standaloneExe
    $standalonePurgeCmd = '"{0}" --purge' -f $standaloneExe
    return $Registration.UninstallString -in @($legacyCmd, $standaloneCmd, $standaloneArgCmd, $standalonePurgeCmd)
}

function Assert-ExecutionContext([string]$Root) {
    if (![string]::IsNullOrWhiteSpace($Root)) {
        $fullRoot = [IO.Path]::GetFullPath($Root)
        $tempPrefix = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
        $dTempPrefix = 'D:\Temp\'
        if (!$fullRoot.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase) -and
            !$fullRoot.StartsWith($dTempPrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'IsolatedRoot must be under Temp or D:\Temp（隔离替身目录必须位于临时目录或 D:\Temp 下）。'
        }
        return $fullRoot
    }
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Administrator privileges required（需要管理员权限运行安装程序）。'
    }
    return $null
}

if (($PreflightOnly -and ($LegacyFixture -or $Uninstall -or $RollbackIndependentSunshine -or $RollbackManagedHost -or
        $InstallVirtualCameraAddon -or $UninstallVirtualCameraAddon -or $InstallVirtualMicAddon -or $UninstallVirtualMicAddon -or $AddonArchive -or $ExpectedSha256)) -or
    ($PrepareSecondDisplay -and $Uninstall) -or
    ($ReleaseUpdate -and ($PrepareSecondDisplay -or $Uninstall -or $MigrateIndependentSunshine -or
        $RollbackIndependentSunshine -or $RollbackManagedHost -or $InstallVirtualCameraAddon -or
        $UninstallVirtualCameraAddon -or $InstallVirtualMicAddon -or $UninstallVirtualMicAddon -or !$InstallerSource))) {
    throw 'Conflicting installer options（安装参数冲突）。'
}
function Assert-SafeInstallDirectory([string]$Path, [string]$IsolatedRootBase) {
    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw 'Invalid install directory（安装目录不能为空）。'
    }
    if (![IO.Path]::IsPathRooted($Path)) {
        throw "Invalid install directory（安装目录必须为本地绝对路径：$Path）。"
    }
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $root = [IO.Path]::GetPathRoot($full)
    if ($root.Length -ne 3 -or $root[1] -ne ':' -or $root[2] -ne '\') {
        throw "Invalid install directory（安装目录必须位于本地磁盘：$Path）。"
    }
    $fullSlash = $full + '\'
    if ($IsolatedRootBase) {
        $isoPrefix = [IO.Path]::GetFullPath($IsolatedRootBase).TrimEnd('\') + '\'
        if (!$fullSlash.StartsWith($isoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Invalid install directory（隔离测试安装目录必须位于隔离根目录下：$Path）。"
        }
        if ($fullSlash -eq $isoPrefix) {
            throw "Invalid install directory（不能直接使用隔离根目录作为安装路径：$Path）。"
        }
        return $full
    }
    $forbiddenPaths = @(
        $root,
        $env:SystemRoot,
        (Join-Path $env:SystemRoot 'System32'),
        $env:ProgramFiles,
        ${env:ProgramFiles(x86)},
        $env:ProgramData,
        $env:UserProfile,
        [Environment]::GetFolderPath('DesktopDirectory'),
        [IO.Path]::GetTempPath()
    ) | Where-Object { ![string]::IsNullOrWhiteSpace($_) } | ForEach-Object { [IO.Path]::GetFullPath($_).TrimEnd('\') + '\' }
    if ($forbiddenPaths -contains $fullSlash) {
        throw "Refusing to install to protected system path（禁止将系统目录或磁盘根目录作为安装路径：$Path）。"
    }
    $winDir = [IO.Path]::GetFullPath($env:SystemRoot).TrimEnd('\') + '\'
    if ($fullSlash.StartsWith($winDir, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to install inside Windows directory（禁止安装到 Windows 系统目录内：$Path）。"
    }
    return $full
}

function Resolve-ExistingManagedInstallDir([string]$IsolatedRootBase) {
    if ($IsolatedRootBase) { return $null }
    try {
        $regKey = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay'
        if (Test-Path -LiteralPath $regKey) {
            $loc = (Get-ItemProperty -LiteralPath $regKey -Name 'InstallLocation' -ErrorAction SilentlyContinue).InstallLocation
            if (![string]::IsNullOrWhiteSpace($loc) -and [IO.Path]::IsPathRooted($loc)) {
                $full = [IO.Path]::GetFullPath($loc).TrimEnd('\')
                if ((Test-Path -LiteralPath (Join-Path $full 'managed.json') -PathType Leaf) -or
                    (Test-Path -LiteralPath (Join-Path $full 'TabletDisplayHostService.exe') -PathType Leaf) -or
                    (Test-Path -LiteralPath (Join-Path $full 'CameraPreview.exe') -PathType Leaf)) {
                    return $full
                }
            }
        }
    } catch {}
    try {
        $svc = Get-CimInstance Win32_Service -Filter "Name='TabletDisplayHostService'" -ErrorAction SilentlyContinue
        if ($svc -and $svc.PathName) {
            $exe = $svc.PathName.Trim().Trim('"')
            if ($exe -and [IO.Path]::IsPathRooted($exe) -and [IO.Path]::GetFileName($exe) -ieq 'TabletDisplayHostService.exe') {
                $dir = Split-Path -Parent $exe
                if ($dir -and (Test-Path -LiteralPath $dir -PathType Container)) {
                    return [IO.Path]::GetFullPath($dir).TrimEnd('\')
                }
            }
        }
    } catch {}
    return $null
}

$isolatedBase = if ($IsolatedRoot -or $Uninstall -or $RollbackIndependentSunshine -or $RollbackManagedHost) {
    Assert-ExecutionContext $IsolatedRoot
}
$defaultAppDir = if ($isolatedBase) { Join-Path $isolatedBase 'ProgramFiles\TabletDisplay' } else { Join-Path $env:ProgramFiles 'TabletDisplay' }
$existingManagedDir = Resolve-ExistingManagedInstallDir $isolatedBase
$app = if (![string]::IsNullOrWhiteSpace($InstallDir)) {
    $validatedDir = Assert-SafeInstallDirectory $InstallDir $isolatedBase
    if ($existingManagedDir -and !$Uninstall -and !$Purge -and !$PreflightOnly -and !$RollbackManagedHost -and !$RollbackIndependentSunshine -and
        ![string]::Equals($validatedDir, $existingManagedDir, [StringComparison]::OrdinalIgnoreCase)) {
        throw "检测到已有受管安装（$existingManagedDir），升级必须保持在原安装目录。"
    }
    $validatedDir
} elseif ($existingManagedDir) {
    $existingManagedDir
} else {
    $defaultAppDir
}
$sunshine = if ($isolatedBase) { Join-Path $isolatedBase 'ProgramFiles\TabletDisplaySunshine' } else { Join-Path $env:ProgramFiles 'TabletDisplaySunshine' }
$productRoot = Join-Path $app 'live-audio-host'
$productServiceExe = Join-Path $app 'TabletDisplayHostService.exe'
$driver = Join-Path $PSScriptRoot 'VirtualDisplayDriver'
$logs = if ($isolatedBase) { Join-Path $isolatedBase 'ProgramData\TabletDisplay' } else { Join-Path $env:ProgramData 'TabletDisplay' }
$desktop = if ($isolatedBase) { Join-Path $isolatedBase 'Desktop' } else { [Environment]::GetFolderPath('DesktopDirectory') }
$driverConfig = if ($isolatedBase) { Join-Path $isolatedBase 'SystemDrive\VirtualDisplayDriver\vdd_settings.xml' } else { Join-Path $env:SystemDrive 'VirtualDisplayDriver\vdd_settings.xml' }
$localPrototypeDir = if ($isolatedBase) { Join-Path $isolatedBase 'Projects\TabletDisplayLauncher' } else { $app }
$localPrototypeService = if ($isolatedBase) { Join-Path $isolatedBase 'Sunshine2\tools\sunshinesvc.exe' } else { $null }
$standinStatePath = if ($isolatedBase) { Join-Path $isolatedBase 'standin-state.json' } else { $null }
. (Join-Path $PSScriptRoot 'VBCableOneClick.ps1')
$cameraModule = Join-Path $PSScriptRoot 'app\CameraAddon.ps1'
if (!(Test-Path -LiteralPath $cameraModule -PathType Leaf)) { $cameraModule = Join-Path $PSScriptRoot 'CameraAddon.ps1' }
if (Test-Path -LiteralPath $cameraModule -PathType Leaf) { . $cameraModule }
$micModule = Join-Path $PSScriptRoot 'app\MicAddon.ps1'
if (!(Test-Path -LiteralPath $micModule -PathType Leaf)) { $micModule = Join-Path $PSScriptRoot 'MicAddon.ps1' }
if (Test-Path -LiteralPath $micModule -PathType Leaf) { . $micModule }

function Read-StandinState {
    if ($standinStatePath -and (Test-Path -LiteralPath $standinStatePath -PathType Leaf)) {
        return Get-TabletText $standinStatePath | ConvertFrom-Json
    }
    return $null
}

function Write-StandinState($State) {
    if ($standinStatePath -and $null -ne $State) {
        $State | ConvertTo-Json -Depth 8 | Write-TabletText $standinStatePath
    }
}

function Add-StandinHistory([string]$Entry) {
    if (!$isolatedBase) { return }
    $state = Read-StandinState
    if (!$state) { $state = [pscustomobject]@{} }
    $history = New-Object 'System.Collections.Generic.List[string]'
    if ($state.history) {
        foreach ($item in @($state.history)) { $history.Add([string]$item) }
    }
    $history.Add($Entry)
    $state | Add-Member -NotePropertyName history -NotePropertyValue $history.ToArray() -Force
    Write-StandinState $state
}

function Get-ServiceExecutablePath([string]$PathName) {
    if ([string]::IsNullOrWhiteSpace($PathName)) { return '' }
    $trimmed = $PathName.Trim()
    if ($trimmed.StartsWith('"')) {
        $parts = $trimmed.Split('"')
        if ($parts.Length -ge 2) { return $parts[1] }
    }
    $exeIndex = $trimmed.IndexOf('.exe', [StringComparison]::OrdinalIgnoreCase)
    if ($exeIndex -ge 0) {
        return $trimmed.Substring(0, $exeIndex + 4)
    }
    return $trimmed
}

function Get-SunshineServiceInfo {
    if ($isolatedBase) {
        $state = Read-StandinState
        if ($state -and $state.service -and $state.service.Exists) {
            return [pscustomobject]@{
                Name = 'SunshineService'
                PathName = [string]$state.service.PathName
                State = [string]$state.service.Status
            }
        }
        return $null
    }
    return Get-CimInstance Win32_Service -Filter "Name='SunshineService'"
}

function Test-LocalPrototype([string]$ServiceExecutable) {
    if (!$localPrototypeService -or [string]::IsNullOrWhiteSpace($ServiceExecutable)) { return $false }
    return ([IO.Path]::GetFullPath($ServiceExecutable) -eq [IO.Path]::GetFullPath($localPrototypeService)) -and
        (Test-Path -LiteralPath (Join-Path $localPrototypeDir 'existing-sunshine.json') -PathType Leaf)
}

function Test-AnySunshineServicePresent {
    if ($isolatedBase) {
        $state = Read-StandinState
        return [bool](($state -and $state.service -and $state.service.Exists) -or
            ($state -and $state.legacyService -and $state.legacyService.Exists))
    }
    return [bool]((Get-Service SunshineService -ErrorAction SilentlyContinue) -or
        (Get-Service SunshineSvc -ErrorAction SilentlyContinue))
}

function Test-SunshineProcessRunning {
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state -or !$state.processes) { return $false }
        return @($state.processes | Where-Object { $_.Name -ieq 'sunshine.exe' -or $_.Name -ieq 'sunshine' }).Count -gt 0
    }
    return [bool](Get-Process sunshine -ErrorAction SilentlyContinue)
}

function Stop-TargetService {
    if ($isolatedBase) {
        $state = Read-StandinState
        if ($state -and $state.service -and $state.service.Exists) {
            $state.service.Status = 'Stopped'
            Write-StandinState $state
        }
        Add-StandinHistory 'Stop-Service:SunshineService'
        return
    }
    Stop-Service SunshineService
}

function Start-TargetService {
    if ($isolatedBase) {
        $state = Read-StandinState
        if ($state -and $state.faultInjection -and $state.faultInjection.FailAt -eq 'ServiceStart') {
            throw 'Simulated SunshineService start failure（模拟串流服务启动失败）。'
        }
        if ($state -and $state.service -and $state.service.Exists) {
            $state.service.Status = 'Running'
            Write-StandinState $state
        }
        Add-StandinHistory 'Start-Service:SunshineService'
        return
    }
    Start-Service SunshineService
}

function Set-TargetServiceBinPath([string]$BinPath) {
    if ([string]::IsNullOrWhiteSpace($BinPath)) {
        throw 'Empty service binary path（服务启动路径为空）。'
    }
    if ($isolatedBase) {
        $state = Read-StandinState
        if ($state -and $state.faultInjection -and $state.faultInjection.FailAt -eq 'MigrationServiceBinPath') {
            throw 'Simulated SunshineService binPath update failure（模拟服务路径更新失败）。'
        }
        if ($state -and $state.service -and $state.service.Exists) {
            $state.service.PathName = $BinPath
            Write-StandinState $state
        }
        Add-StandinHistory "Set-ServiceBinPath:$BinPath"
        return
    }
    $null = Invoke-Installer "$env:SystemRoot\System32\sc.exe" ('config SunshineService binPath= "{0}"' -f ($BinPath.Replace('"', '\"')))
}

function Stop-ProcessesAtPaths([string]$ProcessName, [string[]]$ExactPaths, [string[]]$DirectoryPrefixes = @()) {
    $normalizedExact = @($ExactPaths | Where-Object { ![string]::IsNullOrWhiteSpace($_) } | ForEach-Object { [IO.Path]::GetFullPath($_) })
    $normalizedPrefixes = @($DirectoryPrefixes | Where-Object { ![string]::IsNullOrWhiteSpace($_) } | ForEach-Object {
        [IO.Path]::GetFullPath($_).TrimEnd('\') + '\'
    })
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state -or !$state.processes) { return }
        $remaining = New-Object 'System.Collections.Generic.List[object]'
        foreach ($proc in @($state.processes)) {
            $procPath = if ($proc.ExecutablePath) { [IO.Path]::GetFullPath([string]$proc.ExecutablePath) } else { '' }
            $nameMatches = ($proc.Name -ieq $ProcessName) -or ($proc.Name -ieq [IO.Path]::GetFileNameWithoutExtension($ProcessName))
            $pathMatches = $false
            if ($nameMatches -and $procPath) {
                if ($normalizedExact -contains $procPath) { $pathMatches = $true }
                foreach ($prefix in $normalizedPrefixes) {
                    if ($procPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { $pathMatches = $true }
                }
            }
            if ($pathMatches) {
                Add-StandinHistory "Stop-Process:$ProcessName`:$procPath"
            } else {
                $remaining.Add($proc)
            }
        }
        $state.processes = $remaining.ToArray()
        Write-StandinState $state
        return
    }
    Get-CimInstance Win32_Process -Filter "Name='$ProcessName'" | ForEach-Object {
        $procPath = if ($_.ExecutablePath) { [IO.Path]::GetFullPath($_.ExecutablePath) } else { '' }
        $matchesTarget = $false
        if ($procPath) {
            if ($normalizedExact -contains $procPath) { $matchesTarget = $true }
            foreach ($prefix in $normalizedPrefixes) {
                if ($procPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { $matchesTarget = $true }
            }
        }
        if ($matchesTarget) {
            $runningProc = Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue
            if ($runningProc -and $runningProc.Path) {
                $livePath = [IO.Path]::GetFullPath($runningProc.Path)
                $liveMatches = ($normalizedExact -contains $livePath)
                foreach ($prefix in $normalizedPrefixes) {
                    if ($livePath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { $liveMatches = $true }
                }
                if ($liveMatches) {
                    Stop-Process -InputObject $runningProc
                    if (!$runningProc.WaitForExit(5000)) {
                        throw "The process $ProcessName did not exit（$ProcessName 未退出，请退出后重新运行安装包）。"
                    }
                }
            }
        }
    }
}

function Set-InboundFirewallRule([string]$Name, [string]$Program, [string]$Protocol, [string[]]$Ports, [switch]$OnlyIfMissing) {
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state) { $state = [pscustomobject]@{} }
        $rules = New-Object 'System.Collections.Generic.List[object]'
        $exists = $false
        if ($state.firewallRules) {
            foreach ($r in @($state.firewallRules)) {
                if ($r.Name -eq $Name) {
                    $exists = $true
                    if ($OnlyIfMissing) { $rules.Add($r) }
                } else {
                    $rules.Add($r)
                }
            }
        }
        if (!$OnlyIfMissing -or !$exists) {
            $rules.Add([pscustomobject]@{
                Name = $Name
                DisplayName = $Name
                Direction = 'Inbound'
                Action = 'Allow'
                Program = $Program
                Protocol = $Protocol
                LocalPort = @($Ports)
                RemoteAddress = 'LocalSubnet'
            })
        }
        $state | Add-Member -NotePropertyName firewallRules -NotePropertyValue $rules.ToArray() -Force
        Write-StandinState $state
        Add-StandinHistory "Set-FirewallRule:$Name"
        return
    }
    $existingRule = Get-NetFirewallRule -Name $Name -ErrorAction SilentlyContinue
    if ($OnlyIfMissing -and $existingRule) { return }
    if ($existingRule) { $existingRule | Remove-NetFirewallRule }
    $null = New-NetFirewallRule -Name $Name -DisplayName $Name -Direction Inbound -Action Allow `
        -Program $Program -Protocol $Protocol -LocalPort $Ports -RemoteAddress LocalSubnet
}

function Remove-BroadSunshineFirewallRules([string]$Executable) {
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state -or !$state.firewallRules) { return }
        $state.firewallRules = @($state.firewallRules | Where-Object {
            !($_.DisplayName -eq 'Sunshine' -and $_.Program -eq $Executable)
        })
        Write-StandinState $state
        return
    }
    $sunshineRules = Get-NetFirewallApplicationFilter -Program $Executable -ErrorAction SilentlyContinue |
        Get-NetFirewallRule | Where-Object DisplayName -eq 'Sunshine'
    foreach ($rule in $sunshineRules) { Remove-NetFirewallRule -Name $rule.Name }
}

function Remove-FirewallRulesByName([string[]]$Names) {
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state -or !$state.firewallRules) { return }
        $state.firewallRules = @($state.firewallRules | Where-Object { $_.Name -notin $Names })
        Write-StandinState $state
        Add-StandinHistory "Remove-FirewallRules:$($Names -join ',')"
        return
    }
    foreach ($name in $Names) {
        Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    }
}

function Remove-ScheduledTasksByName([string[]]$TaskNames) {
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state -or !$state.scheduledTasks) { return }
        $state.scheduledTasks = @($state.scheduledTasks | Where-Object { $_.TaskName -notin $TaskNames })
        Write-StandinState $state
        Add-StandinHistory "Remove-ScheduledTasks:$($TaskNames -join ',')"
        return
    }
    foreach ($taskName in $TaskNames) {
        Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false
    }
}

function Unregister-CameraCom([string]$DllPath) {
    if (!(Test-Path -LiteralPath $DllPath -PathType Leaf)) { return }
    if ($isolatedBase) {
        $state = Read-StandinState
        if ($state -and $state.comRegistrations) {
            $state.comRegistrations = @($state.comRegistrations | Where-Object { $_ -ne $DllPath })
            Write-StandinState $state
        }
        Add-StandinHistory "Unregister-Com:$DllPath"
        return
    }
    Invoke-CameraCom $DllPath -Unregister
}

$uninstallKeyPath = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay'

function Set-AppUninstallRegistration([string]$AppDir) {
    $setupExe = Join-Path $AppDir 'TabletDisplay-Setup.exe'
    $uninstallerExe = Join-Path $AppDir '卸载屏幕扩展.exe'
    $cameraExe = Join-Path $AppDir 'CameraPreview.exe'
    $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($cameraExe)
    $Version = $versionInfo.ProductVersion
    if (!(ConvertTo-ReleasePanelVersion $Version)) {
        throw 'Missing application version（控制台载荷缺少有效的应用版本）。'
    }
    $useStandaloneUninstaller = Test-Path -LiteralPath $uninstallerExe -PathType Leaf
    $uninstallCmd = if ($useStandaloneUninstaller) { '"{0}"' -f $uninstallerExe } else { '"{0}" --uninstall' -f $setupExe }
    $quietUninstallCmd = if ($useStandaloneUninstaller) { '"{0}" --quiet' -f $uninstallerExe } else { '"{0}" --uninstall --quiet' -f $setupExe }
    $icon = '"{0}",0' -f $cameraExe

    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state) { $state = [pscustomobject]@{} }
        if (!$state.registry) {
            $state | Add-Member -NotePropertyName registry -NotePropertyValue ([pscustomobject]@{}) -Force
        }
        $regObj = [pscustomobject]@{
            DisplayName = '屏幕扩展'
            DisplayVersion = $Version
            Publisher = 'TabletDisplay'
            InstallLocation = $AppDir
            DisplayIcon = $icon
            UninstallString = $uninstallCmd
            QuietUninstallString = $quietUninstallCmd
            NoModify = 1
            NoRepair = 1
            EstimatedSize = 50000
        }
        $state.registry | Add-Member -NotePropertyName "HKLM:\$uninstallKeyPath" -NotePropertyValue $regObj -Force
        Write-StandinState $state
        Add-StandinHistory "Register-Uninstall:$uninstallKeyPath"
        return
    }

    $regPath = "HKLM:\$uninstallKeyPath"
    if (!(Test-Path -LiteralPath $regPath)) {
        $null = New-Item -Path $regPath -Force
    }
    Set-ItemProperty -Path $regPath -Name 'DisplayName' -Value '屏幕扩展' -Type String
    Set-ItemProperty -Path $regPath -Name 'DisplayVersion' -Value $Version -Type String
    Set-ItemProperty -Path $regPath -Name 'Publisher' -Value 'TabletDisplay' -Type String
    Set-ItemProperty -Path $regPath -Name 'InstallLocation' -Value $AppDir -Type String
    Set-ItemProperty -Path $regPath -Name 'DisplayIcon' -Value $icon -Type String
    Set-ItemProperty -Path $regPath -Name 'UninstallString' -Value $uninstallCmd -Type String
    Set-ItemProperty -Path $regPath -Name 'QuietUninstallString' -Value $quietUninstallCmd -Type String
    Set-ItemProperty -Path $regPath -Name 'NoModify' -Value 1 -Type DWord
    Set-ItemProperty -Path $regPath -Name 'NoRepair' -Value 1 -Type DWord
    Set-ItemProperty -Path $regPath -Name 'EstimatedSize' -Value 50000 -Type DWord
}

function Get-AppUninstallRegistration {
    if ($isolatedBase) {
        $state = Read-StandinState
        $regProp = "HKLM:\$uninstallKeyPath"
        if ($state -and $state.registry -and $state.registry.PSObject.Properties[$regProp]) {
            return ($state.registry.$regProp | ConvertTo-Json -Depth 6 | ConvertFrom-Json)
        }
        return $null
    }

    $regPath = "HKLM:\$uninstallKeyPath"
    if (!(Test-Path -LiteralPath $regPath)) { return $null }
    $props = Get-ItemProperty -LiteralPath $regPath
    $snapshot = @{}
    foreach ($name in 'DisplayName','DisplayVersion','Publisher','InstallLocation','DisplayIcon','UninstallString','QuietUninstallString','NoModify','NoRepair','EstimatedSize') {
        if ($null -ne $props.PSObject.Properties[$name]) {
            $snapshot[$name] = $props.$name
        }
    }
    return [pscustomobject]$snapshot
}

function Restore-AppUninstallRegistration($Previous) {
    if ($null -eq $Previous) {
        Remove-AppUninstallRegistration
        return
    }
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state) { $state = [pscustomobject]@{} }
        if (!$state.registry) {
            $state | Add-Member -NotePropertyName registry -NotePropertyValue ([pscustomobject]@{}) -Force
        }
        $state.registry | Add-Member -NotePropertyName "HKLM:\$uninstallKeyPath" -NotePropertyValue $Previous -Force
        Write-StandinState $state
        Add-StandinHistory "Restore-Uninstall:$uninstallKeyPath"
        return
    }

    $regPath = "HKLM:\$uninstallKeyPath"
    if (!(Test-Path -LiteralPath $regPath)) {
        $null = New-Item -Path $regPath -Force
    }
    foreach ($name in 'DisplayName','DisplayVersion','Publisher','InstallLocation','DisplayIcon','UninstallString','QuietUninstallString') {
        if ($null -ne $Previous.PSObject.Properties[$name]) {
            Set-ItemProperty -Path $regPath -Name $name -Value ([string]$Previous.$name) -Type String
        } else {
            Remove-ItemProperty -Path $regPath -Name $name -ErrorAction SilentlyContinue
        }
    }
    foreach ($name in 'NoModify','NoRepair','EstimatedSize') {
        if ($null -ne $Previous.PSObject.Properties[$name]) {
            Set-ItemProperty -Path $regPath -Name $name -Value ([int]$Previous.$name) -Type DWord
        } else {
            Remove-ItemProperty -Path $regPath -Name $name -ErrorAction SilentlyContinue
        }
    }
}

function Remove-AppUninstallRegistration {
    if ($isolatedBase) {
        $state = Read-StandinState
        if ($state -and $state.registry) {
            $regProp = "HKLM:\$uninstallKeyPath"
            if ($state.registry.PSObject.Properties[$regProp]) {
                $state.registry.PSObject.Properties.Remove($regProp)
                Write-StandinState $state
            }
        }
        Add-StandinHistory "Unregister-Uninstall:$uninstallKeyPath"
        return
    }

    $regPath = "HKLM:\$uninstallKeyPath"
    if (Test-Path -LiteralPath $regPath) {
        Remove-Item -Path $regPath -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Initialize-UnicodeShellLink {
    if ('TabletDisplay.UnicodeShellLink' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace TabletDisplay
{
    public sealed class UnicodeShellLink
    {
        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            // Keep the native vtable order, including methods we do not call.
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, IntPtr findData, uint flags);
            void GetIDList(out IntPtr idList);
            void SetIDList(IntPtr idList);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder description, int size);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int size);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int size);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
            void GetHotkey(out short hotkey);
            void SetHotkey(short hotkey);
            void GetShowCmd(out int showCommand);
            void SetShowCmd(int showCommand);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
            void Resolve(IntPtr window, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
        }

        private static readonly Type LinkType =
            Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));

        public string TargetPath { get; private set; }
        public string Arguments { get; private set; }
        public string WorkingDirectory { get; private set; }
        public string IconLocation { get; private set; }

        public static UnicodeShellLink Read(string path)
        {
            var link = (IShellLinkW)Activator.CreateInstance(LinkType);
            try
            {
                ((IPersistFile)link).Load(path, 0); // STGM_READ
                var target = new StringBuilder(32768);
                var arguments = new StringBuilder(32768);
                var directory = new StringBuilder(32768);
                var icon = new StringBuilder(32768);
                int index;
                link.GetPath(target, target.Capacity, IntPtr.Zero, 4); // SLGP_RAWPATH
                link.GetArguments(arguments, arguments.Capacity);
                link.GetWorkingDirectory(directory, directory.Capacity);
                link.GetIconLocation(icon, icon.Capacity, out index);
                return new UnicodeShellLink
                {
                    TargetPath = target.ToString(),
                    Arguments = arguments.ToString(),
                    WorkingDirectory = directory.ToString(),
                    IconLocation = icon.Length == 0 ? "" : icon.ToString() + "," + index
                };
            }
            finally { Marshal.ReleaseComObject(link); }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(int wEventId, uint uFlags, string dwItem1, string dwItem2);

        public static void NotifyDesktopChanged(string desktopPath, string itemPath, bool created)
        {
            const int SHCNE_CREATE = 0x00000002;
            const int SHCNE_DELETE = 0x00000004;
            const int SHCNE_UPDATEDIR = 0x00001000;
            const uint SHCNF_PATHW = 0x0005;
            const uint SHCNF_FLUSH = 0x1000;
            if (!string.IsNullOrEmpty(itemPath))
                SHChangeNotify(created ? SHCNE_CREATE : SHCNE_DELETE, SHCNF_PATHW | SHCNF_FLUSH, itemPath, null);
            if (!string.IsNullOrEmpty(desktopPath))
                SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSH, desktopPath, null);
        }

        public static void Write(string path, string target, string arguments, string directory, string icon)
        {
            var link = (IShellLinkW)Activator.CreateInstance(LinkType);
            try
            {
                var file = (IPersistFile)link;
                if (System.IO.File.Exists(path)) file.Load(path, 0);
                link.SetPath(target);
                link.SetArguments(arguments);
                link.SetWorkingDirectory(directory);
                link.SetIconLocation(icon, 0);
                file.Save(path, true);
            }
            finally { Marshal.ReleaseComObject(link); }
        }
    }
}
'@
}

function Get-DesktopShortcutTarget([string]$Path) {
    Initialize-UnicodeShellLink
    try {
        return [TabletDisplay.UnicodeShellLink]::Read($Path).TargetPath
    } catch {
        if ($isolatedBase) {
            try { return (Get-TabletText $Path).Trim() } catch {}
        }
    }
}

function Remove-OwnedDesktopShortcut([string]$DesktopPath, [string]$FullApp) {
    $shortcut = Join-Path $DesktopPath '屏幕扩展控制台.lnk'
    if (!(Test-Path -LiteralPath $shortcut -PathType Leaf)) { return }
    try {
        Assert-RegularPath $shortcut
        $targetPath = Get-DesktopShortcutTarget $shortcut
        if ($targetPath -and [IO.Path]::IsPathRooted($targetPath) -and
            [IO.Path]::GetFullPath($targetPath).StartsWith($FullApp, [StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -LiteralPath $shortcut -Force -ErrorAction SilentlyContinue
            if (!$isolatedBase) {
                Initialize-UnicodeShellLink
                [TabletDisplay.UnicodeShellLink]::NotifyDesktopChanged($DesktopPath, $shortcut, $false)
            }
        }
    } catch {}
}

function New-DesktopShortcut([string]$Target, [string]$DesktopPath) {
    $shortcut = Join-Path $DesktopPath '屏幕扩展控制台.lnk'
    if (Test-Path -LiteralPath $shortcut) { return }
    $null = New-Item -ItemType Directory -Path $DesktopPath -Force
    $panelTarget = Join-Path $Target 'CameraPreview.exe'
    $temporaryLink = Join-Path $DesktopPath ('TabletDisplay-' + [guid]::NewGuid().ToString('N') + '.lnk')
    try {
        if ($isolatedBase) {
            Write-TabletText $temporaryLink $panelTarget
        } else {
            Initialize-UnicodeShellLink
            [TabletDisplay.UnicodeShellLink]::Write($temporaryLink, $panelTarget, '--launch', $Target, $panelTarget)
        }
        [IO.File]::Move($temporaryLink, $shortcut)
        if (!$isolatedBase) {
            Initialize-UnicodeShellLink
            [TabletDisplay.UnicodeShellLink]::NotifyDesktopChanged($DesktopPath, $shortcut, $true)
        }
    } finally {
        [IO.File]::Delete($temporaryLink)
    }
}

function Assert-SafeAppDirectory([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw 'Invalid application path for uninstall（卸载路径为空，拒绝执行）。'
    }
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\') + '\'
    $forbiddenPaths = @(
        [IO.Path]::GetPathRoot($Path),
        $env:SystemRoot,
        (Join-Path $env:SystemRoot 'System32'),
        $env:ProgramFiles,
        ${env:ProgramFiles(x86)},
        $env:UserProfile
    ) | Where-Object { ![string]::IsNullOrWhiteSpace($_) } | ForEach-Object { [IO.Path]::GetFullPath($_).TrimEnd('\') + '\' }

    if ($forbiddenPaths -contains $full) {
        throw "Refusing to uninstall from protected system path（禁止在受保护路径卸载：$Path）。"
    }

    Assert-RegularPath $Path
    return $full
}

function Remove-FreshInstallDirectory([string]$Path, [string]$LogsPath, [bool]$LogsCreated) {
    if (!(Test-Path -LiteralPath $Path)) { return }
    try {
        $null = Assert-SafeAppDirectory $Path
        Stop-ProcessesAtPaths -ProcessName 'CameraPreview.exe' -ExactPaths @((Join-Path $Path 'CameraPreview.exe'))
        Stop-ProcessesAtPaths -ProcessName 'sunshine.exe' -ExactPaths @(
            (Join-Path $Path 'live-audio-host\sunshine.exe'),
            (Join-Path $Path 'audio-capture-host\sunshine.exe')
        )
        Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue
        if ($LogsCreated -and $LogsPath -and (Test-Path -LiteralPath $LogsPath -PathType Container)) {
            Assert-RegularPath $LogsPath
            if (!(Get-ChildItem -LiteralPath $LogsPath -Force -ErrorAction SilentlyContinue | Select-Object -First 1)) {
                Remove-Item -LiteralPath $LogsPath -Force -ErrorAction SilentlyContinue
            }
        }
    } catch {}
}

function Invoke-AppUninstall {
    # 1. 验证 app 路径合法性（拒绝误删外部或不明归属路径）
    $fullApp = Assert-SafeAppDirectory $app
    Add-Type -Path (Join-Path $PSScriptRoot 'CleanupPath.cs')
    Assert-PurgeTree $app
    $registration = Get-AppUninstallRegistration

    # 2. 终止应用归属的运行进程（若已执行宿主迁移，先可逆回滚至原 SunshineService）
    if ((Get-ProductService) -and (Get-ServiceExecutablePath (Get-ProductService).PathName) -eq $productServiceExe) {
        Set-ProductServiceState Stop
        Set-ProductServiceState Delete
        Set-ProductFirewallRules (Get-ProductPortNumbers 48989) -Remove
    }
    if (($LegacyFixture -or !(Test-Path -LiteralPath (Join-Path $app 'product-host-migration.json'))) -and
        (Test-Path -LiteralPath (Join-Path $app 'host-migration-journal.json') -PathType Leaf)) {
        $legacy = Get-SunshineServiceInfo
        if ($legacy -and (Test-MigratedHostService (Get-ServiceExecutablePath $legacy.PathName) $app)) {
            Invoke-RollbackHostMigration $app
        }
    }
    Stop-ProcessesAtPaths -ProcessName 'CameraPreview.exe' -ExactPaths @((Join-Path $app 'CameraPreview.exe'))
    Stop-ProcessesAtPaths -ProcessName 'sunshine.exe' -ExactPaths @(
        (Join-Path $app 'live-audio-host\sunshine.exe'),
        (Join-Path $app 'audio-capture-host\sunshine.exe')
    )
    Stop-ProcessesAtPaths -ProcessName 'sunshine.exe' -DirectoryPrefixes @((Join-Path $app 'second-display'))

    Remove-OwnedCable $app

    Remove-PurgeIntegrations $fullApp
    # 7. 清理注册表卸载入口
    if (Test-OwnedUninstallRegistration $registration $app) {
        Remove-AppUninstallRegistration
    } elseif ($registration) { $script:cleanupRemainders.Add('未知卸载注册信息') }
    Remove-OrdinaryFiles
    foreach ($entry in $script:cleanupRemainders) { Write-Host "TD_RETAINED:$entry" }
    if ($script:cleanupRemainders.Count) { exit 13 }
}

function Remove-PurgeIntegrations([string]$FullApp) {
    # 3. 注销虚拟摄像头 COM 并移除可选麦克风插件（保留第三方驱动与声音跟随）
    if (Test-PurgeAddon 'virtual-camera') { Remove-CameraAddon $app ${function:Unregister-CameraCom} }
    if ((Get-Command Remove-MicAddon -ErrorAction SilentlyContinue) -and (Test-PurgeAddon 'virtual-mic')) { Remove-MicAddon $app }

    # 4. 清理本项目创建的防火墙规则
    $ownedLegacyPrograms = @((Join-Path $app 'CameraPreview.exe'), (Join-Path $sunshine 'sunshine.exe'),
        (Join-Path $productRoot 'sunshine.exe'))
    foreach ($name in 'TabletDisplay-Sunshine-TCP','TabletDisplay-Sunshine-UDP',
        'TabletDisplay-Companion','TabletDisplay-Second-TCP','TabletDisplay-Second-UDP') {
        if ($isolatedBase) {
            $programs = @((Read-StandinState).firewallRules | Where-Object Name -eq $name | ForEach-Object Program)
        } else {
            $programs = @(Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue |
                Get-NetFirewallApplicationFilter | ForEach-Object Program)
        }
        if ($programs.Count -and !($programs | Where-Object { $_ -notin $ownedLegacyPrograms })) {
            Remove-FirewallRulesByName @($name)
        }
    }

    foreach ($rule in (Get-CaptureRules $app)) { Remove-OwnedCaptureRule $rule }
    if ($Purge) {
        foreach ($rule in (Get-LivePrimaryHostRules $app 48989)) { Remove-OwnedCaptureRule $rule }
        $remaining = if ($isolatedBase) { (Read-StandinState).firewallRules } else {
            Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object Name -Like 'TabletDisplay-*'
        }
        foreach ($rule in $remaining) {
            if ($rule.Name -like 'TabletDisplay-*') { $script:cleanupRemainders.Add("防火墙规则 $($rule.Name)，请核对绑定程序") }
        }
    }

    # 5. 清理本项目创建的计划任务
    $tool = Join-Path $app 'VirtualAdapterTask.exe'
    foreach ($name in 'TabletDisplay-SecondDisplay-Enable','TabletDisplay-SecondDisplay-Disable') {
        if ($isolatedBase) {
            $matches = @((Read-StandinState).scheduledTasks | Where-Object TaskName -eq $name)
            if (($matches.Count -eq 1 -and $matches[0].Execute -eq $tool)) { Remove-ScheduledTasksByName @($name) }
            elseif ($matches.Count) { $script:cleanupRemainders.Add("未知计划任务 $name") }
        }
        else {
            $tasks = @(Get-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction SilentlyContinue)
            if ($tasks.Count -eq 1 -and @($tasks[0].Actions).Count -eq 1 -and
                ([string]$tasks[0].Actions[0].Execute).Trim('"') -eq $tool) {
                $tasks[0] | Unregister-ScheduledTask -Confirm:$false
            } elseif ($Purge -and $tasks.Count) { $script:cleanupRemainders.Add("同名计划任务 $name") }
        }
    }

    # 6. 清理桌面快捷方式（严格核验归属）
    if ($Purge) {
        $link = Join-Path $desktop '屏幕扩展控制台.lnk'
        if ([TabletDisplayCleanupPath]::Check($link,$false,$false)) {
            if ((Get-DesktopShortcutTarget $link) -eq (Join-Path $app 'CameraPreview.exe')) {
                $null = Remove-PurgePath $link
                if (!$isolatedBase) {
                    Initialize-UnicodeShellLink
                    [TabletDisplay.UnicodeShellLink]::NotifyDesktopChanged($desktop, $link, $false)
                }
            }
            else { $script:cleanupRemainders.Add('同名快捷方式') }
        }
    } else { Remove-OwnedDesktopShortcut $desktop $fullApp }

}
function Remove-OrdinaryFiles {
    if (!(Test-Path -LiteralPath $app -PathType Container)) { return }
    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'app')) { Remove-PurgeAppFiles }
    Remove-VerifiedFile (Join-Path $app 'TabletDisplay-Setup.exe') (Read-CleanupRecord).setupHash
    foreach ($item in Get-ChildItem -LiteralPath $app -Force) {
        Write-Host "TD_RETAINED:$($item.FullName)"
    }
    Remove-PurgePath $app -EmptyDirectory
}

function Invoke-Installer([string]$File, [string]$Arguments, [int[]]$Allowed = @(0)) {
    if ($isolatedBase) {
        Add-StandinHistory "Invoke-Installer:$File $Arguments"
        return 0
    }
    # MSI/sc/driver tools can emit localized OEM text. Use their exit codes and
    # the MSI's own log, without decoding native output as PowerShell text.
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -notin $Allowed) {
        throw "Installer failed（安装命令失败） $([IO.Path]::GetFileName($File))，退出码 $($process.ExitCode)。"
    }
    return $process.ExitCode
}

function Find-DisplayId([string]$Log, [string]$Display) {
    if (!(Test-Path -LiteralPath $Log)) { return }
    $contents = Get-TabletText $Log
    if (!$contents) { return }
    $name = [regex]::Escape((ConvertTo-Json -InputObject $Display -Compress))
    $matches = [regex]::Matches($contents, '"device_id"\s*:\s*"(?<id>\{[0-9a-fA-F-]{36}\})"\s*,\s*"display_name"\s*:\s*' + $name)
    if ($matches.Count) { return ([guid]$matches[$matches.Count - 1].Groups['id'].Value).ToString('B') }
}

function Get-SunshineHttpPort([string]$ConfigPath) {
    if (![string]::IsNullOrWhiteSpace($ConfigPath) -and (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) {
        try {
            $lines = @((Get-TabletText $ConfigPath) -split "\r?\n")
            for ($i = 0; $i -lt $lines.Length; $i++) {
                $line = if ($i -eq 0) { $lines[$i].TrimStart([char]0xFEFF) } else { $lines[$i] }
                if ($line -match '^\s*port\s*=\s*(\d+)\s*$') {
                    $parsed = [int]$matches[1]
                    if ($parsed -ge 1024 -and $parsed -le 65535) { return $parsed }
                }
            }
        } catch {}
    }
    return 47989
}

function Enable-SecondDisplayPorts([string]$Executable, [switch]$ForceUpdate) {
    $rules = @(
        @{Protocol = 'TCP'; Ports = '49984','49989','50010'},
        @{Protocol = 'UDP'; Ports = '49998','49999','50000','50002','50010'}
    )
    foreach ($rule in $rules) {
        $name = 'TabletDisplay-Second-' + $rule.Protocol
        Set-InboundFirewallRule -Name $name -Program $Executable -Protocol $rule.Protocol -Ports $rule.Ports -OnlyIfMissing:(!$ForceUpdate)
    }
}

function Assert-SecondDisplayTaskOwnership([string]$TaskName, [object[]]$Registered, [string]$Tool) {
    if (!$Registered.Count) { return }
    $actions = @($Registered[0].Actions)
    $execute = if ($actions.Count -eq 1) { ([string]$actions[0].Execute).Trim('"') }
    if ($Registered.Count -ne 1 -or !$execute -or
        [IO.Path]::GetFileName($execute) -ine 'VirtualAdapterTask.exe' -or
        ($existingManagedDir -and $existingManagedDir -ine (Split-Path -Parent $Tool))) {
        throw "同名计划任务由其他程序使用：$TaskName"
    }
}

function Install-SecondDisplayTasks([string]$PrimaryTarget) {
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state) { $state = [pscustomobject]@{} }
        $tasks = New-Object 'System.Collections.Generic.List[object]'
        if ($state.scheduledTasks) {
            foreach ($t in @($state.scheduledTasks)) { $tasks.Add($t) }
        }
        foreach ($verb in 'Enable','Disable') {
            $tasks.Add([pscustomobject]@{
                TaskName = "TabletDisplay-SecondDisplay-$verb"
                Action = "VirtualAdapterTask.exe $($verb.ToLowerInvariant())"
            })
        }
        $state | Add-Member -NotePropertyName scheduledTasks -NotePropertyValue $tasks.ToArray() -Force
        Write-StandinState $state
        Add-StandinHistory 'Install-SecondDisplayTasks'
        return
    }
    $adapter = Resolve-MttAdapterInstance $PrimaryTarget
    if (!$adapter) { return }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $principal = New-ScheduledTaskPrincipal -UserId $identity -LogonType Interactive -RunLevel Highest
    $tool = Join-Path $app 'VirtualAdapterTask.exe'
    $previous = @{}
    foreach ($verb in 'Enable','Disable') {
        $taskName = "TabletDisplay-SecondDisplay-$verb"
        $registered = @(Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue)
        Assert-SecondDisplayTaskOwnership $taskName $registered $tool
        if ($registered.Count) { $previous[$taskName] = $registered[0] }
    }
    Assert-RegularPath $app
    $null = New-Item -Path $app -ItemType Directory -Force
    Assert-RegularPath $tool
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'VirtualAdapterTask.exe') -Destination $tool -Force
    $updated = @()
    try {
        foreach ($verb in 'Enable','Disable') {
            $taskName = "TabletDisplay-SecondDisplay-$verb"
            $action = New-ScheduledTaskAction -Execute $tool -Argument ('{0} "{1}"' -f $verb.ToLowerInvariant(), $adapter)
            $null = Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Principal $principal -Force -ErrorAction Stop
            $updated += $taskName
        }
    } catch {
        foreach ($taskName in $updated) {
            try {
                if ($previous.ContainsKey($taskName)) {
                    $null = Register-ScheduledTask -TaskName $taskName -TaskPath '\' -InputObject $previous[$taskName] -Force -ErrorAction Stop
                } else {
                    Unregister-ScheduledTask -TaskName $taskName -TaskPath '\' -Confirm:$false -ErrorAction Stop
                }
            } catch {
                Write-Warning "未能恢复计划任务 ${taskName}：$($_.Exception.Message)"
            }
        }
        throw
    }
    return $adapter
}

function Add-WideDisplayMode([string]$ConfigPath) {
    if (!(Test-Path -LiteralPath $ConfigPath -PathType Leaf)) { return }
    $xml = New-Object System.Xml.XmlDocument
    $xml.PreserveWhitespace = $true
    $xml.Load($ConfigPath)
    $resolutions = $xml.SelectSingleNode('/vdd_settings/resolutions')
    if (!$resolutions -or $resolutions.SelectSingleNode('resolution[width="2200" and height="1000"]')) { return }
    $entry = $xml.CreateElement('resolution')
    foreach ($field in 'width','height','refresh_rate') {
        $node = $xml.CreateElement($field)
        $node.InnerText = @{width='2200';height='1000';refresh_rate='60'}[$field]
        $null = $entry.AppendChild($node)
    }
    $null = $resolutions.AppendChild($entry)
    $stage = $ConfigPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        $xml.Save($stage)
        [IO.File]::Replace($stage,$ConfigPath,($ConfigPath + '.before-widescreen'))
    } finally {
        if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Force }
    }
}

$script:LiveHostExeHash = '3C36DF6214CB5A7C055A2BCC7AC954762DF4849DB8041357A026BF22B5BBA814'
$script:LiveHostPatchHash = '86211F2626BDE5E5BBB235616C0EA5C269D6DDB4875E8CE5A2CF4B57CCC2116B'

function Get-CaptureRules([string]$Target) {
    $program = Join-Path $Target 'live-audio-host\sunshine.exe'
    @{ Name = 'TabletDisplay-LiveCapture-TCP'; Program = $program; Protocol = 'TCP'; Ports = '49984','49989','50010' }
    @{ Name = 'TabletDisplay-LiveCapture-UDP'; Program = $program; Protocol = 'UDP'; Ports = '49998','49999','50000','50002','50010' }
}

function Get-LivePrimaryHostRules([string]$Target, [int]$BasePort) {
    $program = Join-Path $Target 'live-audio-host\sunshine.exe'
    $tcpPorts = @(
        [string]($BasePort - 5),
        [string]$BasePort,
        [string]($BasePort + 21)
    )
    $udpPorts = @(
        [string]($BasePort + 9),
        [string]($BasePort + 10),
        [string]($BasePort + 11),
        [string]($BasePort + 13),
        [string]($BasePort + 21)
    )
    @{ Name = 'TabletDisplay-LiveAudioHost-TCP'; Program = $program; Protocol = 'TCP'; Ports = $tcpPorts }
    @{ Name = 'TabletDisplay-LiveAudioHost-UDP'; Program = $program; Protocol = 'UDP'; Ports = $udpPorts }
}

function Get-CaptureRuleMatches($Rule) {
    if ($isolatedBase) {
        $settings = Read-StandinState
        foreach ($r in @($settings.firewallRules | Where-Object Name -eq $Rule.Name)) {
            $r.Program -eq $Rule.Program -and $r.Direction -eq 'Inbound' -and $r.Action -eq 'Allow' -and
                $r.Protocol -eq $Rule.Protocol -and $r.RemoteAddress -eq 'LocalSubnet' -and
                ($r.LocalPort -join ',') -eq ($Rule.Ports -join ',')
        }
        return
    }
    foreach ($r in @(Get-NetFirewallRule -PolicyStore PersistentStore -Name $Rule.Name -ErrorAction SilentlyContinue)) {
        $network = $r | Get-NetFirewallAddressFilter
        $ports = $r | Get-NetFirewallPortFilter
        $program = $r | Get-NetFirewallApplicationFilter
        $program.Program -eq $Rule.Program -and $r.Direction -eq 'Inbound' -and $r.Action -eq 'Allow' -and
            $r.Enabled -eq 'True' -and $ports.Protocol -eq $Rule.Protocol -and
            ($network.RemoteAddress -join ',') -eq 'LocalSubnet' -and
            (($ports.LocalPort | Sort-Object) -join ',') -eq (($Rule.Ports | Sort-Object) -join ',')
    }
}

function Remove-OwnedCaptureRule($Rule) {
    $matches = @(Get-CaptureRuleMatches $Rule)
    if ($matches.Count -eq 1 -and $matches[0]) { Remove-FirewallRulesByName @($Rule.Name) }
}

function Assert-RegularPath([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        $item = Get-Item -LiteralPath $Path -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Unexpected link（安装路径含有重解析点）: $Path"
        }
    }
}

function Get-CapturePayload([string]$Source) {
    $hostRoot = Join-Path $Source 'live-audio-host'
    Assert-RegularPath $hostRoot
    foreach ($name in 'sunshine.exe','tools\sunshinesvc.exe','tools\audio-info.exe','tools\dxgi-info.exe','assets\desktop.png','LICENSE','source\SOURCE-NOTICE.md','source\live-audio-host-integration-cae70da.patch') {
        if (!(Test-Path -LiteralPath (Join-Path $hostRoot $name) -PathType Leaf)) {
            throw "Live audio host payload incomplete（同串流宿主载荷不完整）: $name"
        }
    }
    if ((Get-FileHash -LiteralPath (Join-Path $hostRoot 'sunshine.exe')).Hash -ne $script:LiveHostExeHash) {
        throw 'Live audio host hash mismatch（同串流主程序校验失败）。'
    }
    if ((Get-FileHash -LiteralPath (Join-Path $hostRoot 'source\live-audio-host-integration-cae70da.patch')).Hash -ne $script:LiveHostPatchHash) {
        throw 'Live audio host source patch hash mismatch（同串流对应源码补丁校验失败）。'
    }
    $entries = @(Get-ChildItem -LiteralPath $hostRoot -Force -Recurse)
    if ($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) {
        throw 'Live audio host payload contains a link（同串流宿主载荷含有链接）。'
    }
    return $entries
}

function Remove-CapturePayload([string]$Target, [string]$Source) {
    $hostRoot = Join-Path $Target 'live-audio-host'
    if (!(Test-Path -LiteralPath $hostRoot -PathType Container)) { return }
    Assert-RegularPath $hostRoot
    $sourceRoot = Join-Path $Source 'live-audio-host'
    $entries = @(Get-CapturePayload $Source)
    $safeDirs = @{ '' = $true }
    foreach ($entry in ($entries | Sort-Object { $_.FullName.Length })) {
        $relative = $entry.FullName.Substring($sourceRoot.Length + 1)
        $parent = [IO.Path]::GetDirectoryName($relative)
        if (!$safeDirs[$parent]) { continue }
        $destination = Join-Path $hostRoot $relative
        if (!(Test-Path -LiteralPath $destination)) { continue }
        $item = Get-Item -LiteralPath $destination -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        if ($entry.PSIsContainer) {
            if ($item.PSIsContainer) { $safeDirs[$relative] = $true }
        } elseif (!$item.PSIsContainer -and (Get-FileHash -LiteralPath $destination).Hash -eq
            (Get-FileHash -LiteralPath $entry.FullName).Hash) {
            [IO.File]::Delete($destination)
        }
    }
    foreach ($dir in ($safeDirs.Keys | Sort-Object Length -Descending)) {
        $path = if ($dir) { Join-Path $hostRoot $dir } else { $hostRoot }
        if ((Test-Path -LiteralPath $path) -and !(Get-ChildItem -LiteralPath $path -Force | Select-Object -First 1)) { [IO.Directory]::Delete($path) }
    }
}

function Get-HostMigrationJournal([string]$Target) {
    $journalPath = Join-Path $Target 'host-migration-journal.json'
    Assert-RegularPath $journalPath
    if (!(Test-Path -LiteralPath $journalPath -PathType Leaf)) { return $null }
    return (Get-TabletText $journalPath | ConvertFrom-Json)
}

function Write-HostMigrationJournal([string]$Target, $JournalObj) {
    $journalPath = Join-Path $Target 'host-migration-journal.json'
    Assert-RegularPath $journalPath
    $JournalObj.updatedAtUtc = [DateTime]::UtcNow.ToString('o')
    $json = $JournalObj | ConvertTo-Json -Depth 8
    $nonce = [guid]::NewGuid().ToString('N')
    $tmp = "$journalPath.$nonce.tmp"
    $bak = "$journalPath.$nonce.bak"
    try {
        [IO.File]::WriteAllText($tmp, $json, [Text.UTF8Encoding]::new($false))
        if (Test-Path -LiteralPath $journalPath -PathType Leaf) {
            [IO.File]::Replace($tmp, $journalPath, $bak)
        } else {
            [IO.File]::Move($tmp, $journalPath)
        }
    } finally {
        if (Test-Path -LiteralPath $tmp -PathType Leaf) {
            Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
        }
        if (Test-Path -LiteralPath $bak -PathType Leaf) {
            Remove-Item -LiteralPath $bak -Force -ErrorAction SilentlyContinue
        }
    }
}

function Get-PinnedCertSha256([string]$CertPath) {
    if ([string]::IsNullOrWhiteSpace($CertPath) -or !(Test-Path -LiteralPath $CertPath -PathType Leaf)) {
        return $null
    }
    $raw = [IO.File]::ReadAllBytes($CertPath)
    if ($raw.Length -eq 0 -or $raw.Length -gt 131072) { return $null }
    $ascii = [Text.Encoding]::ASCII.GetString($raw)
    $cert = $null
    try {
        if ($ascii.Contains('-----BEGIN CERTIFICATE-----')) {
            $start = $ascii.IndexOf('-----BEGIN CERTIFICATE-----', [StringComparison]::Ordinal)
            $end = $ascii.IndexOf('-----END CERTIFICATE-----', $start, [StringComparison]::Ordinal)
            if ($end -lt 0) { return $null }
            $b64 = $ascii.Substring($start + 27, $end - $start - 27) -replace '[\r\n\s]', ''
            $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(,[Convert]::FromBase64String($b64))
        } else {
            $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(,$raw)
        }
        $sha = [Security.Cryptography.SHA256]::Create()
        try { return $sha.ComputeHash($cert.GetRawCertData()) } finally { $sha.Dispose() }
    } finally {
        if ($cert) { $cert.Dispose() }
    }
}

function Test-ByteArrayFixedTimeEquals([byte[]]$Left, [byte[]]$Right) {
    if ($null -eq $Left -or $null -eq $Right -or $Left.Length -ne $Right.Length) { return $false }
    $diff = 0
    for ($i = 0; $i -lt $Left.Length; $i++) { $diff = $diff -bor ($Left[$i] -bxor $Right[$i]) }
    return ($diff -eq 0)
}

function Test-StagedLiveHostFunctional([int]$HttpPort, [string]$CertPath, [string]$Target, [string]$Branch) {
    $probeHttpPort = $HttpPort
    $probeHttpsPort = $HttpPort + 1
    $probeCertPath = $CertPath
    $authHeader = $null
    $maxAttempts = 30
    $delayMs = 1000

    if ($isolatedBase) {
        $st = Read-StandinState
        if (!$st -or !$st.functionalProbe -or !$st.functionalProbe.Enabled) {
            return [pscustomobject]@{
                serverInfoOk = $true
                liveAudioApiOk = $true
                liveAudioApiStatus = 0
                liveAudioApiKind = 'standin-skipped'
                certPinMatched = $true
                verifiedAtUtc = [DateTime]::UtcNow.ToString('o')
            }
        }
        $probeHttpPort = [int]$st.functionalProbe.HttpPort
        $probeHttpsPort = [int]$st.functionalProbe.HttpsPort
        if ($st.functionalProbe.CertPath) { $probeCertPath = [string]$st.functionalProbe.CertPath }
        if ($st.functionalProbe.AuthHeader) { $authHeader = [string]$st.functionalProbe.AuthHeader }
        $maxAttempts = if ($st.functionalProbe.MaxAttempts) { [int]$st.functionalProbe.MaxAttempts } else { 3 }
        $delayMs = 200
    } elseif ($Branch -eq 'managed') {
        $secretPath = Join-Path $Target 'pairing-secret'
        if (Test-Path -LiteralPath $secretPath -PathType Leaf) {
            try {
                $enc = [Convert]::FromBase64String((Get-TabletText $secretPath).Trim())
                $plain = [Security.Cryptography.ProtectedData]::Unprotect($enc, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
                $pw = [Text.Encoding]::UTF8.GetString($plain)
                $authHeader = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("tabletdisplay:$pw"))
            } catch {}
        }
    }

    # 1. Verify /serverinfo responds 200 with valid Sunshine XML identity
    $serverInfoOk = $false
    for ($attempt = 0; $attempt -lt $maxAttempts; $attempt++) {
        $req = [Net.HttpWebRequest]::Create("http://127.0.0.1:$probeHttpPort/serverinfo")
        $req.Proxy = $null
        $req.AllowAutoRedirect = $false
        $req.KeepAlive = $false
        $req.Timeout = 1000
        $req.ReadWriteTimeout = 1000
        try {
            $resp = [Net.HttpWebResponse]$req.GetResponse()
            try {
                if ([int]$resp.StatusCode -eq 200) {
                    $reader = New-Object IO.StreamReader($resp.GetResponseStream(), [Text.Encoding]::UTF8)
                    try { $xmlBody = $reader.ReadToEnd() } finally { $reader.Dispose() }
                    if ($xmlBody -match '<root\b' -and $xmlBody -match '<uniqueid>') {
                        $serverInfoOk = $true
                        break
                    }
                }
            } finally { $resp.Dispose() }
        } catch {}
        Start-Sleep -Milliseconds $delayMs
    }
    if (!$serverInfoOk) {
        throw 'Migrated SunshineService /serverinfo health check failed（迁移后的同串流服务未在预期时间内返回有效 /serverinfo）。'
    }

    # 2. Functional TLS-pinned loopback HTTPS probe on /api/session/audio-source
    $expectedHash = Get-PinnedCertSha256 $probeCertPath
    if ($null -eq $expectedHash) {
        throw "Pinned host TLS certificate unreadable for functional verification（无法读取原宿主 TLS 证书以核验迁移后服务）: $probeCertPath"
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $lastError = 'No HTTPS response'
    for ($attempt = 0; $attempt -lt $maxAttempts; $attempt++) {
        $pinResult = @{ Mismatch = $false; Checked = $false }
        $uri = [Uri]("https://127.0.0.1:$probeHttpsPort/api/session/audio-source")
        $httpsReq = [Net.HttpWebRequest]::Create($uri)
        $httpsReq.Proxy = $null
        $httpsReq.AllowAutoRedirect = $false
        $httpsReq.KeepAlive = $false
        $httpsReq.Method = 'GET'
        $httpsReq.Timeout = 1500
        $httpsReq.ReadWriteTimeout = 1500
        $httpsReq.ServerCertificateValidationCallback = {
            param($senderObj, $actualCert, $chain, $sslErrors)
            $pinResult.Checked = $true
            if ($null -eq $actualCert) { $pinResult.Mismatch = $true; return $false }
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $actualHash = $sha.ComputeHash($actualCert.GetRawCertData()) } finally { $sha.Dispose() }
            $matched = Test-ByteArrayFixedTimeEquals $expectedHash $actualHash
            if (!$matched) { $pinResult.Mismatch = $true }
            return $matched
        }
        if ($authHeader) {
            $httpsReq.Headers['Authorization'] = $authHeader
        }

        $statusCode = 0
        $body = ''
        $networkError = $false
        try {
            $httpsResp = [Net.HttpWebResponse]$httpsReq.GetResponse()
            try {
                $statusCode = [int]$httpsResp.StatusCode
                $reader = New-Object IO.StreamReader($httpsResp.GetResponseStream(), [Text.Encoding]::UTF8)
                try { $body = $reader.ReadToEnd() } finally { $reader.Dispose() }
            } finally { $httpsResp.Dispose() }
        } catch [Net.WebException] {
            $wex = $_.Exception
            if ($pinResult.Mismatch -or $wex.Status -eq [Net.WebExceptionStatus]::TrustFailure) {
                if ($wex.Response) { $wex.Response.Dispose() }
                throw 'Migrated SunshineService TLS certificate mismatch（迁移后的服务 TLS 证书指纹与原宿主不一致，拒绝提交）。'
            }
            $httpErrResp = $wex.Response -as [Net.HttpWebResponse]
            if ($null -ne $httpErrResp) {
                try {
                    $statusCode = [int]$httpErrResp.StatusCode
                    $errStream = $httpErrResp.GetResponseStream()
                    if ($errStream) {
                        $reader = New-Object IO.StreamReader($errStream, [Text.Encoding]::UTF8)
                        try { $body = $reader.ReadToEnd() } finally { $reader.Dispose() }
                    }
                } finally { $httpErrResp.Dispose() }
            } else {
                $networkError = $true
                $lastError = $wex.Message
            }
        } catch {
            $networkError = $true
            $lastError = $_.Exception.Message
        }

        if ($networkError) {
            Start-Sleep -Milliseconds $delayMs
            continue
        }

        if ($statusCode -eq 404) {
            throw 'Migrated SunshineService returned HTTP 404 on /api/session/audio-source（迁移后服务仍返回 404，疑似旧版二进制仍在运行）。'
        }
        if ($statusCode -eq 401) {
            if ($authHeader) {
                throw 'Migrated SunshineService rejected managed credentials with HTTP 401（托管凭据校验返回 401，迁移验证失败）。'
            }
            return [pscustomobject]@{
                serverInfoOk = $true
                liveAudioApiOk = $true
                liveAudioApiStatus = 401
                liveAudioApiKind = 'auth-required-verified'
                certPinMatched = $true
                verifiedAtUtc = [DateTime]::UtcNow.ToString('o')
            }
        }
        if ($statusCode -eq 200) {
            $parsed = $null
            try { $parsed = $body | ConvertFrom-Json } catch {}
            if ($null -eq $parsed -or $parsed.ok -ne $true -or $parsed.live_audio_source_switch_config -ne $true) {
                throw 'Migrated SunshineService did not report live_audio_source_switch_config=true（迁移后服务未确认启用同串流实时切换）。'
            }
            return [pscustomobject]@{
                serverInfoOk = $true
                liveAudioApiOk = $true
                liveAudioApiStatus = 200
                liveAudioApiKind = 'live-verified'
                certPinMatched = $true
                verifiedAtUtc = [DateTime]::UtcNow.ToString('o')
            }
        }
        throw "Migrated SunshineService /api/session/audio-source returned unexpected HTTP $statusCode（同串流控制接口返回异常状态码 $statusCode）。"
    }
    throw "Migrated SunshineService HTTPS functional verification timed out（迁移后服务 HTTPS 功能验证超时）: $lastError"
}

function Test-MigratedHostService([string]$ServiceExecutable, [string]$Target) {
    if ([string]::IsNullOrWhiteSpace($ServiceExecutable)) { return $false }
    $stagedServiceExe = [IO.Path]::GetFullPath((Join-Path $Target 'live-audio-host\tools\sunshinesvc.exe'))
    if ([IO.Path]::GetFullPath($ServiceExecutable) -ne $stagedServiceExe) { return $false }
    $journal = Get-HostMigrationJournal $Target
    return ($null -ne $journal -and ![string]::IsNullOrWhiteSpace([string]$journal.originalServicePathName))
}

function Resolve-SunshinePathSetting([string]$ConfigDir, [string]$Value, [string]$DefaultRelative) {
    $raw = if ([string]::IsNullOrWhiteSpace($Value)) { $DefaultRelative } else { $Value.Trim().Trim('"') }
    if ([IO.Path]::IsPathRooted($raw)) { return [IO.Path]::GetFullPath($raw) }
    return [IO.Path]::GetFullPath((Join-Path $ConfigDir $raw))
}

function New-StagedSunshineConfig([string]$OriginalRoot, [string]$StagedRoot) {
    Assert-RegularPath $OriginalRoot
    Assert-RegularPath $StagedRoot
    $origConfigDir = Join-Path $OriginalRoot 'config'
    $origConfigFile = Join-Path $origConfigDir 'sunshine.conf'
    Assert-RegularPath $origConfigDir
    Assert-RegularPath $origConfigFile

    $options = @{}
    $preservedLines = New-Object 'System.Collections.Generic.List[string]'
    if (Test-Path -LiteralPath $origConfigFile -PathType Leaf) {
        $origLines = @((Get-TabletText $origConfigFile) -split "\r?\n")
        for ($i = 0; $i -lt $origLines.Length; $i++) {
            $line = if ($i -eq 0) { $origLines[$i].TrimStart([char]0xFEFF) } else { $origLines[$i] }
            if ($line -match '^\s*(cert|pkey|file_state|credentials_file|file_apps|log_path|live_audio_source_switch|port)\s*=\s*(.+?)\s*$') {
                $key = $matches[1]
                $val = $matches[2]
                $options[$key] = $val
                if ($key -eq 'port') { $preservedLines.Add($line) }
            } else {
                $preservedLines.Add($line)
            }
        }
    }

    $port = Get-SunshineHttpPort $origConfigFile
    $certPath = Resolve-SunshinePathSetting $origConfigDir $options['cert'] 'credentials\cacert.pem'
    $pkeyPath = Resolve-SunshinePathSetting $origConfigDir $options['pkey'] 'credentials\cakey.pem'
    $statePath = Resolve-SunshinePathSetting $origConfigDir $options['file_state'] 'sunshine_state.json'
    $credsPath = if ($options.ContainsKey('credentials_file')) {
        Resolve-SunshinePathSetting $origConfigDir $options['credentials_file'] 'sunshine_state.json'
    } else { $statePath }
    $appsPath = Resolve-SunshinePathSetting $origConfigDir $options['file_apps'] 'apps.json'

    foreach ($requiredAsset in @($certPath, $pkeyPath, $statePath)) {
        Assert-RegularPath $requiredAsset
        if (!$isolatedBase -and !(Test-Path -LiteralPath $requiredAsset -PathType Leaf)) {
            throw "Original Sunshine identity file missing（原有 Sunshine 配对或证书文件缺失，拒绝迁移）: $requiredAsset"
        }
    }

    $stagedConfigDir = Join-Path $StagedRoot 'config'
    $null = New-Item -ItemType Directory -Path $stagedConfigDir -Force
    $stagedConfigFile = Join-Path $stagedConfigDir 'sunshine.conf'
    $stagedLogFile = Join-Path $stagedConfigDir 'sunshine.log'
    $outputLines = New-Object 'System.Collections.Generic.List[string]'
    foreach ($l in $preservedLines) { $outputLines.Add($l) }
    $outputLines.Add("cert = $certPath")
    $outputLines.Add("pkey = $pkeyPath")
    $outputLines.Add("file_state = $statePath")
    $outputLines.Add("credentials_file = $credsPath")
    $outputLines.Add("file_apps = $appsPath")
    $outputLines.Add("log_path = $stagedLogFile")
    $outputLines.Add('live_audio_source_switch = enabled')

    [IO.File]::WriteAllLines($stagedConfigFile, $outputLines.ToArray(), [Text.UTF8Encoding]::new($false))
    return @{
        Port = $port
        ConfigPath = $stagedConfigFile
        LogPath = $stagedLogFile
        CertPath = $certPath
        PkeyPath = $pkeyPath
        StatePath = $statePath
        AppsPath = $appsPath
    }
}

function Restore-OriginalProfileFile([string]$ProfilePath, [object]$OriginalBase64, [object]$OriginalContent) {
    if ([string]::IsNullOrWhiteSpace($ProfilePath)) { return }
    Assert-RegularPath $ProfilePath
    if ($null -ne $OriginalBase64) {
        [IO.File]::WriteAllBytes($ProfilePath, [Convert]::FromBase64String([string]$OriginalBase64))
    } elseif ($null -ne $OriginalContent) {
        [IO.File]::WriteAllText($ProfilePath, [string]$OriginalContent, [Text.UTF8Encoding]::new($false))
    }
}

function Invoke-StagedHostMigration([string]$Target, [string]$OriginalRoot, [string]$ProfileFile, [string]$Branch) {
    Assert-RegularPath $Target
    Assert-RegularPath $OriginalRoot
    Assert-RegularPath $ProfileFile
    $stagedRoot = Join-Path $Target 'live-audio-host'
    $stagedServiceExe = Join-Path $stagedRoot 'tools\sunshinesvc.exe'
    $stagedSunshineExe = Join-Path $stagedRoot 'sunshine.exe'
    Assert-RegularPath $stagedRoot
    if (!(Test-Path -LiteralPath $stagedServiceExe -PathType Leaf) -or !(Test-Path -LiteralPath $stagedSunshineExe -PathType Leaf)) {
        throw 'Staged live-audio-host missing（未找到已暂存的同串流宿主组件）。'
    }
    if ((Get-FileHash -LiteralPath $stagedSunshineExe).Hash -ne $script:LiveHostExeHash) {
        throw 'Staged live-audio-host hash mismatch（暂存同串流主程序校验失败）。'
    }

    $currentService = Get-SunshineServiceInfo
    if (!$currentService) {
        throw 'SunshineService missing（未找到 SunshineService 服务）。'
    }

    $existingJournal = Get-HostMigrationJournal $Target
    $hasExistingJournal = ($null -ne $existingJournal) -and
        ![string]::IsNullOrWhiteSpace([string]$existingJournal.originalServicePathName) -and
        ![string]::IsNullOrWhiteSpace([string]$existingJournal.originalSunshineRoot)
    if ($hasExistingJournal -and $existingJournal.branch -and [string]$existingJournal.branch -ne $Branch) {
        throw "Host migration journal branch mismatch（宿主迁移日志分支不匹配：$($existingJournal.branch) != $Branch）。"
    }

    $currentSvcExeFull = [IO.Path]::GetFullPath((Get-ServiceExecutablePath $currentService.PathName))
    $stagedSvcExeFull = [IO.Path]::GetFullPath($stagedServiceExe)
    $servicePointsToStaged = ($currentSvcExeFull -eq $stagedSvcExeFull)
    $wasAlreadyVerified = $hasExistingJournal -and $servicePointsToStaged -and
        ([string]$existingJournal.intent -eq 'migrate') -and ([string]$existingJournal.phase -eq 'verified')
    $resumingInterrupted = $hasExistingJournal -and !$wasAlreadyVerified

    # Always preserve original baseline & originalServiceWasRunning from existing journal across abrupt interruptions!
    $origRootResolved = if ($hasExistingJournal) { [string]$existingJournal.originalSunshineRoot } else { [IO.Path]::GetFullPath($OriginalRoot) }
    $origServicePathName = if ($hasExistingJournal) { [string]$existingJournal.originalServicePathName } else { [string]$currentService.PathName }
    $origWasRunning = if ($hasExistingJournal) { [bool]$existingJournal.originalServiceWasRunning } else { ($currentService.State -eq 'Running') }
    $originalProfileBase64 = if ($hasExistingJournal) {
        if ($existingJournal.PSObject.Properties['originalProfileBase64'] -and $null -ne $existingJournal.originalProfileBase64) {
            [string]$existingJournal.originalProfileBase64
        } else { $null }
    } elseif (Test-Path -LiteralPath $ProfileFile -PathType Leaf) {
        [Convert]::ToBase64String([IO.File]::ReadAllBytes($ProfileFile))
    } else { $null }
    $originalProfileRaw = if ($hasExistingJournal) {
        if ($existingJournal.PSObject.Properties['originalProfileContent'] -and $null -ne $existingJournal.originalProfileContent) {
            [string]$existingJournal.originalProfileContent
        } else { $null }
    } elseif (Test-Path -LiteralPath $ProfileFile -PathType Leaf) {
        (Get-TabletText $ProfileFile)
    } else { $null }
    $shouldBeRunning = $origWasRunning -or ($currentService.State -eq 'Running') -or ($Branch -eq 'managed')
    $migratedAtUtc = if ($hasExistingJournal -and $existingJournal.migratedAtUtc) { [string]$existingJournal.migratedAtUtc } else { [DateTime]::UtcNow.ToString('o') }

    $stagedCfg = New-StagedSunshineConfig $origRootResolved $stagedRoot
    $hostRules = @(Get-LivePrimaryHostRules $Target $stagedCfg.Port)
    $rulesToAdd = @()
    foreach ($rule in $hostRules) {
        $matches = @(Get-CaptureRuleMatches $rule)
        if ($matches.Count -eq 0) { $rulesToAdd += $rule }
        elseif ($matches.Count -ne 1 -or !$matches[0]) {
            throw "Live host firewall rule conflict（同串流主服务防火墙规则冲突）: $($rule.Name)"
        }
    }

    $journalPath = Join-Path $Target 'host-migration-journal.json'
    $stagedBinPath = '"{0}"' -f $stagedServiceExe
    $journalObj = [pscustomobject]@{
        version = 2
        intent = 'migrate'
        phase = 'prepared'
        branch = $Branch
        migratedAtUtc = $migratedAtUtc
        updatedAtUtc = [DateTime]::UtcNow.ToString('o')
        originalServicePathName = $origServicePathName
        originalServiceWasRunning = $origWasRunning
        originalSunshineRoot = $origRootResolved
        originalProfilePath = $ProfileFile
        originalProfileContent = $originalProfileRaw
        originalProfileBase64 = $originalProfileBase64
        stagedHostRoot = $stagedRoot
        stagedServicePathName = $stagedBinPath
        stagedConfigPath = $stagedCfg.ConfigPath
        stagedLogPath = $stagedCfg.LogPath
        port = $stagedCfg.Port
        firewallRules = @($hostRules | ForEach-Object { $_.Name })
        verification = $null
    }

    $addedRules = New-Object 'System.Collections.Generic.List[object]'
    $serviceSwitched = $servicePointsToStaged
    $profileUpdated = $false
    $journalWritten = $hasExistingJournal
    $rollbackFlag = if ($Branch -eq 'managed') { '--rollback-managed-host' } else { '--rollback-independent-sunshine' }
    try {
        Assert-UpgradeStep 'MigrationBeforeWrite'
        Write-HostMigrationJournal $Target $journalObj
        $journalWritten = $true

        foreach ($rule in $rulesToAdd) {
            Assert-UpgradeStep "MigrationRule:$($rule.Protocol)"
            $addedRules.Add($rule)
            Set-InboundFirewallRule -Name $rule.Name -Program $rule.Program -Protocol $rule.Protocol -Ports $rule.Ports -OnlyIfMissing
        }
        $journalObj.phase = 'rules-configured'
        Write-HostMigrationJournal $Target $journalObj

        $liveSvcBeforeStop = Get-SunshineServiceInfo
        if ($liveSvcBeforeStop -and $liveSvcBeforeStop.State -eq 'Running') {
            Stop-TargetService
        }
        $journalObj.phase = 'service-stopped'
        Write-HostMigrationJournal $Target $journalObj
        Assert-UpgradeStep 'MigrationAfterServiceStop'

        Assert-UpgradeStep 'MigrationBeforeServiceConfig'
        Set-TargetServiceBinPath $stagedBinPath
        $serviceSwitched = $true
        $journalObj.phase = 'service-retargeted'
        Write-HostMigrationJournal $Target $journalObj
        Assert-UpgradeStep 'MigrationAfterServiceRetarget'

        if (Test-Path -LiteralPath $ProfileFile -PathType Leaf) {
            $profileObj = Get-TabletText $ProfileFile | ConvertFrom-Json
            $profileObj | Add-Member -NotePropertyName sunshineConfig -NotePropertyValue $stagedCfg.ConfigPath -Force
            $profileObj | Add-Member -NotePropertyName sunshineLog -NotePropertyValue $stagedCfg.LogPath -Force
            $profileObj | Add-Member -NotePropertyName liveAudioMigrated -NotePropertyValue $true -Force
            $profileObj | ConvertTo-Json -Compress | Write-TabletText $ProfileFile
            $profileUpdated = $true
        }
        $journalObj.phase = 'profile-updated'
        Write-HostMigrationJournal $Target $journalObj
        Assert-UpgradeStep 'MigrationAfterProfileUpdate'

        Assert-UpgradeStep 'MigrationServiceStart'
        if ($shouldBeRunning) {
            Start-TargetService
            $journalObj.phase = 'service-started'
            Write-HostMigrationJournal $Target $journalObj
            Assert-UpgradeStep 'MigrationAfterServiceStart'
        }

        Assert-UpgradeStep 'MigrationHealthCheck'
        if ($shouldBeRunning) {
            $verification = Test-StagedLiveHostFunctional -HttpPort $stagedCfg.Port -CertPath $stagedCfg.CertPath -Target $Target -Branch $Branch
            $journalObj.verification = $verification
        }
        $journalObj.phase = 'verified'
        Write-HostMigrationJournal $Target $journalObj
        Add-StandinHistory "HostMigration:Succeeded:$Branch"
    } catch {
        $migrationFailure = $_
        try {
            if ($wasAlreadyVerified) {
                $curAfterErr = Get-SunshineServiceInfo
                if ($curAfterErr -and $curAfterErr.State -eq 'Running') { try { Stop-TargetService } catch {} }
                Set-TargetServiceBinPath $stagedBinPath
                if ($shouldBeRunning) { Start-TargetService }
                $journalObj.phase = 'verified'
                Write-HostMigrationJournal $Target $journalObj
                Add-StandinHistory "HostMigration:PreservedVerified:$Branch"
            } else {
                if ($journalWritten) {
                    $journalObj.intent = 'rollback'
                    $journalObj.phase = 'rolling-back'
                    Write-HostMigrationJournal $Target $journalObj
                }
                $curAfterErr = Get-SunshineServiceInfo
                if ($curAfterErr -and $curAfterErr.State -eq 'Running') {
                    try { Stop-TargetService } catch {}
                }
                if ($serviceSwitched -or $resumingInterrupted) {
                    Set-TargetServiceBinPath $origServicePathName
                }
                if (($profileUpdated -or $resumingInterrupted) -and ($null -ne $originalProfileBase64 -or $null -ne $originalProfileRaw)) {
                    Restore-OriginalProfileFile -ProfilePath $ProfileFile -OriginalBase64 $originalProfileBase64 -OriginalContent $originalProfileRaw
                }
                $rulesToRemove = if ($resumingInterrupted) { $hostRules } else { $addedRules }
                foreach ($r in $rulesToRemove) {
                    try { Remove-OwnedCaptureRule $r } catch {}
                }
                if (Test-Path -LiteralPath $stagedCfg.ConfigPath -PathType Leaf) {
                    Remove-Item -LiteralPath $stagedCfg.ConfigPath -Force -ErrorAction SilentlyContinue
                }
                if ($origWasRunning) {
                    Start-TargetService
                }
                if ($journalWritten -and (Test-Path -LiteralPath $journalPath -PathType Leaf)) {
                    Remove-Item -LiteralPath $journalPath -Force -ErrorAction SilentlyContinue
                }
                Add-StandinHistory "HostMigration:RolledBack:$Branch"
            }
        } catch {
            throw ("Host migration rollback incomplete（宿主迁移回滚未完整完成，请运行安装程序 {0} 或手动执行 sc.exe config SunshineService binPath= {1} 恢复）: {2} | Cause: {3}" -f
                $rollbackFlag, $origServicePathName, $_, $migrationFailure)
        }
        throw $migrationFailure
    }
}

function Invoke-RollbackHostMigration([string]$Target) {
    $journalPath = Join-Path $Target 'host-migration-journal.json'
    $journal = Get-HostMigrationJournal $Target
    if ($null -eq $journal) {
        throw "No host migration journal found（未找到可回滚的宿主迁移记录）: $Target"
    }
    if ([string]::IsNullOrWhiteSpace([string]$journal.originalServicePathName)) {
        throw "Host migration journal missing originalServicePathName（宿主迁移日志缺少原服务路径，无法安全回滚）: $journalPath"
    }

    # Persist rollback intent atomically BEFORE mutating service so an interrupted rollback can be retried idempotently.
    $journal | Add-Member -NotePropertyName intent -NotePropertyValue 'rollback' -Force
    $journal | Add-Member -NotePropertyName phase -NotePropertyValue 'rolling-back' -Force
    $journal | Add-Member -NotePropertyName updatedAtUtc -NotePropertyValue ([DateTime]::UtcNow.ToString('o')) -Force
    Write-HostMigrationJournal $Target $journal

    $currentService = Get-SunshineServiceInfo
    $currentlyRunning = $currentService -and ($currentService.State -eq 'Running')
    $shouldRestartOriginal = $currentlyRunning -or [bool]$journal.originalServiceWasRunning
    if ($currentlyRunning) { Stop-TargetService }
    Assert-UpgradeStep 'RollbackAfterServiceStop'

    Set-TargetServiceBinPath ([string]$journal.originalServicePathName)
    Assert-UpgradeStep 'RollbackAfterServiceRetarget'

    $hasOrigB64 = $journal.PSObject.Properties['originalProfileBase64'] -and ($null -ne $journal.originalProfileBase64)
    $hasOrigTxt = $journal.PSObject.Properties['originalProfileContent'] -and ($null -ne $journal.originalProfileContent)
    if ($journal.originalProfilePath -and ($hasOrigB64 -or $hasOrigTxt)) {
        Restore-OriginalProfileFile -ProfilePath ([string]$journal.originalProfilePath) `
            -OriginalBase64 $(if ($hasOrigB64) { $journal.originalProfileBase64 } else { $null }) `
            -OriginalContent $(if ($hasOrigTxt) { $journal.originalProfileContent } else { $null })
    }
    $port = if ($journal.port) { [int]$journal.port } else { 47989 }
    foreach ($rule in (Get-LivePrimaryHostRules $Target $port)) {
        Remove-OwnedCaptureRule $rule
    }
    if ($journal.stagedConfigPath -and (Test-Path -LiteralPath ([string]$journal.stagedConfigPath) -PathType Leaf)) {
        Remove-Item -LiteralPath ([string]$journal.stagedConfigPath) -Force -ErrorAction SilentlyContinue
    }
    Assert-UpgradeStep 'RollbackBeforeServiceStart'
    if ($shouldRestartOriginal) {
        Start-TargetService
    }
    Remove-Item -LiteralPath $journalPath -Force -ErrorAction SilentlyContinue
    Add-StandinHistory "HostMigration:ExplicitRollback:$($journal.branch)"
}

function Assert-UpgradeStep([string]$Step) {
    if ($isolatedBase) {
        $st = Read-StandinState
        if ($st -and $st.faultInjection) {
            if ($st.faultInjection.AbortAt -eq $Step) {
                Add-StandinHistory "AbruptAbort:$Step"
                [Environment]::Exit(99)
            }
            if ($st.faultInjection.FailAt -eq $Step) {
                throw "Simulated upgrade failure（模拟覆盖升级失败）: $Step"
            }
        }
    }
}

function Assert-ReleaseUpdateIdle([string]$Target, [switch]$Force) {
    if (!$ReleaseUpdate -and !$Force) { return }
    if ($isolatedBase) {
        if ((Read-StandinState).activeStream) {
            throw 'Active stream detected（串流正在进行，请结束串流后重试安装）。'
        }
        return
    }
    $basePorts = @()
    foreach ($name in 'managed.json','existing-sunshine.json') {
        $profilePath = Join-Path $Target $name
        if (Test-Path -LiteralPath $profilePath -PathType Leaf) {
            $profile = Get-TabletText $profilePath | ConvertFrom-Json
            if ($profile.secondaryPort) { $basePorts += [int]$profile.secondaryPort } else { $basePorts += 49989 }
            if ($profile.sunshineConfig -and (Test-Path -LiteralPath $profile.sunshineConfig -PathType Leaf) -and
                ((Get-TabletText $profile.sunshineConfig) -match '(?m)^\s*port\s*=\s*(\d+)\s*(?:#.*)?$')) {
                $basePorts += [int]$Matches[1]
            }
        }
    }
    $ports = @($basePorts | ForEach-Object { ($_ + 9)..($_ + 11) })
    $network = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties()
    $udp = $network.GetActiveUdpListeners()
    $viewers = $network.GetActiveTcpConnections() | Where-Object {
        $_.LocalEndPoint.Port -in @(47996,48996,50996,52996) -and $_.State -eq [Net.NetworkInformation.TcpState]::Established
    }
    if ($viewers -or @($udp | Where-Object { $_.Port -in $ports }).Count) {
        throw 'Active stream detected（串流正在进行，请结束串流后重试安装）。'
    }
}

function Update-OwnedLegacyShortcut([string]$Target, [string]$DesktopPath) {
    if (!$DesktopPath) { return }
    $shortcutPath = Join-Path $DesktopPath '屏幕扩展控制台.lnk'
    if (!(Test-Path -LiteralPath $shortcutPath -PathType Leaf)) { return }
    $legacyTarget = Join-Path $Target 'launch.cmd'
    $panelTarget = Join-Path $Target 'CameraPreview.exe'
    try {
        foreach ($path in $shortcutPath,$legacyTarget,$panelTarget) {
            for ($parent = [IO.Path]::GetFullPath($path); $parent; $parent = [IO.Path]::GetDirectoryName($parent)) {
                Assert-RegularPath $parent
            }
        }
        $ownedTargets = @($legacyTarget, $panelTarget)
        if ((Get-DesktopShortcutTarget $shortcutPath) -notin $ownedTargets) { return }
    } catch { return }

    $temporaryLink = Join-Path $DesktopPath ('TabletDisplay-' + [guid]::NewGuid().ToString('N') + '.lnk')
    try {
        $originalHash = (Get-FileHash -LiteralPath $shortcutPath).Hash
        [IO.File]::Copy($shortcutPath, $temporaryLink)
        try {
            $existingLink = [TabletDisplay.UnicodeShellLink]::Read($temporaryLink)
            $currentTarget = $existingLink.TargetPath
            if ($currentTarget -eq $panelTarget -and $existingLink.Arguments -eq '--launch' -and
                $existingLink.WorkingDirectory -eq $Target -and $existingLink.IconLocation -eq "$panelTarget,0") { return }
        } catch {
            if (!$isolatedBase) { return }
            $currentTarget = (Get-TabletText $temporaryLink).Trim()
            if ($currentTarget -notin $ownedTargets) { return }
            Write-TabletText $temporaryLink $panelTarget
            $currentTarget = $null
        }
        if ($null -ne $currentTarget) {
            if ($currentTarget -notin $ownedTargets) { return }
            [TabletDisplay.UnicodeShellLink]::Write($temporaryLink, $panelTarget, '--launch', $Target, $panelTarget)
        }
        Assert-RegularPath $shortcutPath
        if ((Get-FileHash -LiteralPath $shortcutPath).Hash -ne $originalHash) { return }
        [IO.File]::Replace($temporaryLink, $shortcutPath, [NullString]::Value)
    } finally {
        if ([IO.File]::Exists($temporaryLink)) { [IO.File]::Delete($temporaryLink) }
    }
}

function ConvertTo-ReleasePanelVersion([string]$Text) {
    if ($Text -cmatch '\A((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))(?:-beta\.([1-9][0-9]*))?\z') {
        $number = $Matches[1]
        $revision = [int]::MaxValue
        if ($Matches[2]) {
            if (![int]::TryParse($Matches[2], [ref]$revision) -or $revision -eq [int]::MaxValue) { return }
        }
        $parsed = $null
        if ([version]::TryParse("$number.$revision", [ref]$parsed)) { return $parsed }
    }
}

function Update-ExistingPanel([string]$Target, [string]$Source, [switch]$RegisterUninstall, [switch]$MigrateDesktopShortcut) {
    $required = 'CameraPreview.exe','ControlPanel.html','launch.ps1'
    $files = $required + @(
        'Start-SecondDisplay.ps1',
        'DisplayPaths.cs',
        'ScreenArrangement.cs',
        'MonitorProbe.cs',
        'launch.cmd',
        'ThirdParty.md'
    )
    Assert-RegularPath $Target
    Assert-RegularPath $Source
    if (Test-Path -LiteralPath (Join-Path $Source 'Install-VirtualCameraAddon.ps1') -PathType Leaf) {
        $files += 'CameraAddon.ps1','CameraDesktopRuntime.ps1','Install-VirtualCameraAddon.ps1'
    }
    $newPayloadFiles = @(@('TextFiles.ps1','build-info.txt','TabletDisplayHostService.exe','卸载屏幕扩展.exe','AddonOwnership.ps1','CleanupPath.cs','MicAddon.ps1','Install-VirtualMicAddon.ps1') | Where-Object {
        Test-Path -LiteralPath (Join-Path $Source $_) -PathType Leaf
    })
    $files += $newPayloadFiles
    $sources = @{}
    foreach ($name in $files) {
        $destination = Join-Path $Target $name
        Assert-RegularPath $destination
        if ($name -in $newPayloadFiles -and !(Test-Path -LiteralPath $destination)) {
            $sources[$name] = Join-Path $Source $name
        } elseif ((Test-Path -LiteralPath $destination) -or $name -in $required) {
            if (!(Test-Path -LiteralPath $destination -PathType Leaf)) {
                throw "Existing panel file missing or invalid（待升级控制台文件缺失或无效）: $name [$Target]"
            }
        }
        $sources[$name] = Join-Path $Source $name
    }
    $files = @($files | Where-Object { $sources.ContainsKey($_) })
    if ($RegisterUninstall -and $InstallerSource) {
        Assert-RegularPath (Join-Path $Target 'TabletDisplay-Setup.exe')
        $files += 'TabletDisplay-Setup.exe'
        $sources['TabletDisplay-Setup.exe'] = $InstallerSource
    }
    $toolSource = Join-Path (Split-Path $Source -Parent) 'VirtualAdapterTask.exe'
    if ($RegisterUninstall -and (Test-Path -LiteralPath $toolSource -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $Target 'VirtualAdapterTask.exe') -PathType Leaf)) {
        Assert-RegularPath (Join-Path $Target 'VirtualAdapterTask.exe')
        $files += 'VirtualAdapterTask.exe'
        $sources['VirtualAdapterTask.exe'] = $toolSource
    }
    foreach ($name in $files) {
        Assert-RegularPath $sources[$name]
        if (!(Test-Path -LiteralPath $sources[$name] -PathType Leaf)) {
            throw "Source panel file missing（载荷中的控制台文件缺失）: $name"
        }
    }

    $sourceHost = Join-Path $Source 'live-audio-host'
    $installedHost = Join-Path $Target 'live-audio-host'
    $captureFiles = @(Get-CapturePayload $Source)
    Assert-RegularPath $installedHost
    $hostExists = Test-Path -LiteralPath $installedHost
    if ($hostExists) {
        if (!(Test-Path -LiteralPath $installedHost -PathType Container)) { throw 'Live audio host path conflict（同串流宿主路径冲突）。' }
        foreach ($entry in ($captureFiles | Sort-Object { $_.FullName.Length })) {
            $dst = Join-Path $installedHost $entry.FullName.Substring($sourceHost.Length + 1)
            Assert-RegularPath $dst
            $kind = if ($entry.PSIsContainer) { 'Container' } else { 'Leaf' }
            if (!(Test-Path -LiteralPath $dst -PathType $kind) -or (!$entry.PSIsContainer -and
                (Get-FileHash -LiteralPath $dst).Hash -ne (Get-FileHash -LiteralPath $entry.FullName).Hash)) {
                throw 'Existing live audio host differs（现有同串流宿主组件与当前载荷不一致）。'
            }
        }
    }

    $newRules = @()
    foreach ($rule in (Get-CaptureRules $Target)) {
        $matches = @(Get-CaptureRuleMatches $rule)
        if ($matches.Count -eq 0) { $newRules += $rule }
        elseif ($matches.Count -ne 1 -or !$matches[0]) {
            throw "Firewall rule conflict（防火墙规则归属或范围冲突）: $($rule.Name)"
        }
    }

    $previousUninstallReg = if ($RegisterUninstall) { Get-AppUninstallRegistration } else { $null }
    if ($ReleaseUpdate) {
        if ($previousUninstallReg.InstallLocation -and $previousUninstallReg.InstallLocation -ne $Target) {
            throw 'Existing uninstall registration belongs to another installation（检测到另一份安装，无法安全更新）。'
        }
        $installedVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $Target 'CameraPreview.exe')).ProductVersion
        $installedVersion = ConvertTo-ReleasePanelVersion $installedVersion
        if (!$installedVersion) { $installedVersion = ConvertTo-ReleasePanelVersion $previousUninstallReg.DisplayVersion }
        if (!$installedVersion) {
            throw 'Installed version cannot be verified（无法确认已安装版本，请手工运行 Setup.exe 覆盖升级）。'
        }
        $payloadVersion = ConvertTo-ReleasePanelVersion ([Diagnostics.FileVersionInfo]::GetVersionInfo($sources['CameraPreview.exe']).ProductVersion)
        if (!$payloadVersion -or $payloadVersion -le $installedVersion) {
            throw 'Update version is not newer（安装包版本无效或低于、等于已安装版本）。'
        }
    }

    $backup = Join-Path $Target ('panel-update-' + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $backup
    $changes = New-Object 'System.Collections.Generic.List[object]'
    $attemptedRules = New-Object 'System.Collections.Generic.List[object]'
    $addedHost = $false
    $keepBackup = $false
    $uninstallRegModified = $false
    try {
        foreach ($name in $files) {
            $staged = Join-Path $backup "$name.new"
            Copy-Item -LiteralPath $sources[$name] -Destination $staged
            Clear-CopiedReadOnly $staged
        }
        if (!$hostExists) {
            Copy-Item -LiteralPath $sourceHost -Destination $backup -Recurse
            Get-ChildItem -LiteralPath (Join-Path $backup 'live-audio-host') -Recurse -File -Force |
                ForEach-Object { Clear-CopiedReadOnly $_.FullName }
        }
        Assert-ReleaseUpdateIdle $Target
        Stop-ProcessesAtPaths -ProcessName 'CameraPreview.exe' -ExactPaths @((Join-Path $Target 'CameraPreview.exe'))
        if (!$hostExists) {
            [IO.Directory]::Move((Join-Path $backup 'live-audio-host'), $installedHost)
            $addedHost = $true
        }
        foreach ($name in $files) {
            Assert-UpgradeStep "PanelUpdate:$name"
            $dst = Join-Path $Target $name
            $staged = Join-Path $backup "$name.new"
            $old = Join-Path $backup "$name.old"
            $replace = Test-Path -LiteralPath $dst -PathType Leaf
            $originalAttributes = if ($replace) { [IO.File]::GetAttributes($dst) }
            $change = @{ Name = $name; Replaced = $replace; OriginalAttributes = $originalAttributes; Applied = $false }
            $changes.Add($change)
            try {
                if ($replace) {
                    Clear-CopiedReadOnly $dst
                    [IO.File]::Replace($staged, $dst, $old)
                } else { [IO.File]::Move($staged, $dst) }
                $change.Applied = $true
            } catch {
                $cause = $_.Exception.GetBaseException()
                $sourceAttributes = [IO.File]::GetAttributes($sources[$name])
                throw ("Panel update failed（控制台文件更新失败） destination='{0}' source='{1}' sourceAttributes={2} originalDestinationAttributes={3} HRESULT=0x{4:X8}: {5}" -f
                    $dst, $sources[$name], $sourceAttributes, $originalAttributes, $cause.HResult, $cause.Message)
            }
        }
        foreach ($rule in $newRules) {
            Assert-UpgradeStep "CaptureRule:$($rule.Protocol)"
            $attemptedRules.Add($rule)
            Set-InboundFirewallRule -Name $rule.Name -Program $rule.Program -Protocol $rule.Protocol -Ports $rule.Ports -OnlyIfMissing
            $matches = @(Get-CaptureRuleMatches $rule)
            if ($matches.Count -ne 1 -or !$matches[0]) { throw 'Capture firewall provisioning failed（仅捕获防火墙规则创建失败）。' }
        }
        if ($RegisterUninstall) {
            $uninstallRegModified = $true
            Set-AppUninstallRegistration $Target
        }
        Assert-UpgradeStep 'PanelUpdatePost'
        if ($MigrateDesktopShortcut) { Update-OwnedLegacyShortcut $Target $desktop }
    } catch {
        $failure = $_
        if ($uninstallRegModified) {
            try { Restore-AppUninstallRegistration $previousUninstallReg } catch { $keepBackup = $true }
        }
        foreach ($rule in $attemptedRules) {
            try {
                Remove-OwnedCaptureRule $rule
                $remainingMatches = @(Get-CaptureRuleMatches $rule)
                if ($remainingMatches.Count -gt 0) { $keepBackup = $true }
            } catch { $keepBackup = $true }
        }
        for ($i = $changes.Count - 1; $i -ge 0; $i--) {
            $change = $changes[$i]
            $name = $change.Name
            $dst = Join-Path $Target $name
            try {
                if ($isolatedBase -and (Read-StandinState).faultInjection.RollbackFail -in @($name, 'All')) {
                    throw 'Simulated rollback failure（模拟回滚失败）。'
                }
                if ($change.Replaced) {
                    $original = Join-Path $backup "$name.old"
                    if ([IO.File]::Exists($original)) {
                        if ([IO.File]::Exists($dst)) {
                            Clear-CopiedReadOnly $dst
                            [IO.File]::Replace($original, $dst, (Join-Path $backup "$name.failed"))
                        } else { [IO.File]::Move($original, $dst) }
                    } elseif ($change.Applied -or ![IO.File]::Exists($dst)) {
                        throw "Original panel file unavailable（无法找到原控制台文件）: $dst"
                    }
                    [IO.File]::SetAttributes($dst, $change.OriginalAttributes)
                } elseif ($change.Applied) { [IO.File]::Delete($dst) }
            } catch { $keepBackup = $true }
        }
        if ($addedHost) {
            try { [IO.Directory]::Move($installedHost, (Join-Path $backup 'live-audio-host')) }
            catch { $keepBackup = $true }
        }
        if ($keepBackup) { throw "Upgrade rollback incomplete（覆盖升级回滚未完整完成）。备份位于 $backup。$failure" }
        throw $failure
    } finally {
        if (!$keepBackup) { Remove-Item -LiteralPath $backup -Recurse -Force }
    }
}

function Clear-CopiedReadOnly([string]$Path) {
    $attributes = [IO.File]::GetAttributes($Path)
    if ($attributes -band [IO.FileAttributes]::ReadOnly) {
        [IO.File]::SetAttributes($Path, ($attributes -band (-bnot [IO.FileAttributes]::ReadOnly)))
    }
}

# ----------------- 执行入口 -----------------

function Set-VddMonitorCount([string]$ConfigPath, [int]$MinCount = 2) {
    if (!(Test-Path -LiteralPath $ConfigPath -PathType Leaf)) { return $false }
    $utf8 = [Text.UTF8Encoding]::new($false, $true)
    $rawBytes = [IO.File]::ReadAllBytes($ConfigPath)
    $hasBom = $rawBytes.Length -ge 3 -and $rawBytes[0] -eq 0xEF -and $rawBytes[1] -eq 0xBB -and $rawBytes[2] -eq 0xBF
    $text = try { [Text.Encoding]::UTF8.GetString($rawBytes, $(if ($hasBom) { 3 } else { 0 }), $rawBytes.Length - $(if ($hasBom) { 3 } else { 0 })) } catch { return $false }
    $pattern = '(<monitors>\s*<count>)([0-9]+)(</count>\s*</monitors>)'
    $match = [regex]::Match($text, $pattern)
    if (!$match.Success) { return $false }
    $current = 0
    if (![int]::TryParse($match.Groups[2].Value, [ref]$current) -or $current -ge $MinCount) { return $false }
    $updated = [regex]::Replace($text, $pattern, ('${1}' + $MinCount + '${3}'), 1)
    $outEncoding = [Text.UTF8Encoding]::new($hasBom)
    $stage = $ConfigPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllText($stage, $updated, $outEncoding)
        [IO.File]::Replace($stage, $ConfigPath, [NullString]::Value)
        return $true
    } finally {
        if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Force -ErrorAction SilentlyContinue }
    }
}

function Get-MttDeviceProblemCode([string]$InstanceId) {
    try {
        $prop = Get-PnpDeviceProperty -InstanceId $InstanceId -KeyName 'DEVPKEY_Device_ProblemCode' -ErrorAction SilentlyContinue
        if ($prop -and $null -ne $prop.Data) { return [int]$prop.Data }
    } catch {}
    return -1
}

function Get-MttDiagnosticsSummary {
    try {
        [TabletDisplay.DisplayPaths]::InvalidateAvailableCache()
        $mttCount = [TabletDisplay.DisplayPaths]::AvailableMttCount()
        $devs = @(Get-PnpDevice -PresentOnly -Class Display -ErrorAction SilentlyContinue |
            Where-Object { $_.InstanceId -like 'ROOT\MTTVDD\*' })
        if (!$devs.Count) { return "targets=$mttCount,dev=0" }
        $parts = foreach ($d in $devs) {
            $prob = Get-MttDeviceProblemCode $d.InstanceId
            "$($d.Status):$prob"
        }
        return "targets=$mttCount,dev=$($devs.Count),state=$($parts -join ';')"
    } catch {
        return ''
    }
}

function Initialize-ProductDisplay {
    if (!$isolatedBase) {
        Add-Type -Path (Join-Path $PSScriptRoot 'app\MonitorProbe.cs')
        Add-Type -Path (Join-Path $PSScriptRoot 'VirtualDisplayDevice.cs')
    }
    Write-SetupProgress 16 '正在安装并配置虚拟显示驱动…'
    Write-Host '正在安装虚拟显示驱动…'
    if (!(Test-Path -LiteralPath $driverConfig)) {
        $null = New-Item -ItemType Directory -Path (Split-Path $driverConfig) -Force
        if (Test-Path -LiteralPath (Join-Path $driver 'vdd_settings.xml')) {
            Copy-Item -LiteralPath (Join-Path $driver 'vdd_settings.xml') -Destination $driverConfig
            $null = Set-VddMonitorCount $driverConfig 2
            $rec = Read-CleanupRecord
            if ($rec) {
                $settingsBytes = [IO.File]::ReadAllBytes($driverConfig)
                $rec.settingsHash = Get-VddSettingsHash $settingsBytes
                $rec | Add-Member -NotePropertyName settingsCanonicalHash -NotePropertyValue (Get-VddSettingsCanonicalHash $settingsBytes) -Force
                Write-CleanupRecord $rec
            }
        }
    }
    Resolve-DisplayInstall
    if (!@(Get-MttDevices -PresentOnly).Count) {
        $rec = Read-CleanupRecord
        if (!$rec) { throw 'TD_MTT_RECORD（无法保存驱动归属，已停止）。' }
        $before = @(Get-MttPackages)
        $inf = Join-Path $driver 'MttVDD.inf'
        $hash = (Get-FileHash -LiteralPath $inf).Hash
        $started = [DateTimeOffset]::UtcNow.AddSeconds(-1).ToString('o')
        $instance = ''
        if ($isolatedBase) {
            $state = Read-StandinState
            $instance = 'ROOT\MTTVDD\0000'
            $existingDevices = @($state.displayDevices | Where-Object { $_ })
            $state | Add-Member displayDevices (@($existingDevices) + @(@{InstanceId=$instance;DriverInf='oem17.inf';FirstInstallDate=$started;Present=$true})) -Force
            $state | Add-Member displayPackages @($before + 'oem17.inf') -Force
            $hashes = @{}
            if ($state.driverHashes) {
                foreach ($prop in $state.driverHashes.PSObject.Properties) { $hashes[$prop.Name] = $prop.Value }
            }
            $hashes['oem17.inf'] = if ($state.faultInjection.MttMismatch) { 'F'*64 } else { $hash }
            $state | Add-Member driverHashes $hashes -Force
            $restart = $state.faultInjection.MttRestart
            Write-StandinState $state
            Add-StandinHistory "InstallDisplay:$instance"
        } else { $restart = [VirtualDisplayDevice]::Install($inf, [ref]$instance) }
        $rec | Add-Member pendingDisplay ([pscustomobject]@{id=$instance;before=$before;hash=$hash;started=$started}) -Force
        if ($restart) { $rec.restartBoot = Get-CableBoot }
        Write-CleanupRecord $rec
        if ($restart) { Write-Host 'TD_MTT_RESTART'; exit 3010 }
        Resolve-DisplayInstall
    }
    if (!$isolatedBase) {
        $existingMtt = @(Get-PnpDevice -PresentOnly -Class Display -ErrorAction SilentlyContinue |
            Where-Object { $_.InstanceId -like 'ROOT\MTTVDD\*' })
        foreach ($mttDev in $existingMtt) {
            $prob = Get-MttDeviceProblemCode $mttDev.InstanceId
            if ($prob -eq 14) {
                $rec = Read-CleanupRecord
                if ($rec) {
                    $rec.restartBoot = Get-CableBoot
                    Write-CleanupRecord $rec
                }
                Write-Host 'TD_MTT_RESTART'
                exit 3010
            }
        }
        if ($existingMtt.Count -eq 1 -and $existingMtt[0].Status -ne 'OK') {
            $null = Invoke-Installer "$env:SystemRoot\System32\pnputil.exe" ('/enable-device "{0}"' -f $existingMtt[0].InstanceId) @(0, 3010)
            Start-Sleep -Milliseconds 1000
        } elseif ($existingMtt.Count -gt 1) {
            foreach ($mttDev in $existingMtt) {
                if ($mttDev.Status -ne 'OK' -and (Get-MttDeviceProblemCode $mttDev.InstanceId) -eq 22) {
                    $null = Invoke-Installer "$env:SystemRoot\System32\pnputil.exe" ('/enable-device "{0}"' -f $mttDev.InstanceId) @(0, 3010)
                    Start-Sleep -Milliseconds 600
                }
            }
        }
        Write-SetupProgress 28 '正在等待虚拟显示器就绪…'
        Add-Type -Path (Join-Path $PSScriptRoot 'app\DisplayPaths.cs')
        Initialize-MttTargets {
            [TabletDisplay.DisplayPaths]::InvalidateAvailableCache()
            [TabletDisplay.DisplayPaths]::AvailableMttCount()
        } {
            # Windows can enumerate the device before its UMDF pipe starts.
            $pipe = [IO.Pipes.NamedPipeClientStream]::new('.','MTTVirtualDisplayPipe',[IO.Pipes.PipeDirection]::Out)
            try {
                $pipe.Connect(2500)
                $command = [Text.Encoding]::Unicode.GetBytes('SETDISPLAYCOUNT 2' + [char]0)
                $pipe.Write($command,0,$command.Length)
            } finally { $pipe.Dispose() }
        } -MaxAttempts 5 -Fallback {
            $updated = Set-VddMonitorCount $driverConfig 2
            $singleMtt = @(Get-PnpDevice -PresentOnly -Class Display -ErrorAction SilentlyContinue |
                Where-Object { $_.InstanceId -like 'ROOT\MTTVDD\*' })
            if ($singleMtt.Count -eq 1) {
                if ($updated -or $singleMtt[0].Status -ne 'OK') {
                    $null = Invoke-Installer "$env:SystemRoot\System32\pnputil.exe" ('/disable-device "{0}"' -f $singleMtt[0].InstanceId) @(0, 3010)
                    Start-Sleep -Milliseconds 600
                    $null = Invoke-Installer "$env:SystemRoot\System32\pnputil.exe" ('/enable-device "{0}"' -f $singleMtt[0].InstanceId) @(0, 3010)
                    Start-Sleep -Milliseconds 1000
                }
            }
        } -Detail { Get-MttDiagnosticsSummary }
        $display = $null
        for ($attempt = 0; $attempt -lt 20; $attempt++) {
            $display = [TabletDisplay.MonitorProbe]::FindExtendedVirtualDisplay('MttVDD')
            if ($display) { break }
            if ($attempt -eq 2) { $null = Invoke-Installer "$env:SystemRoot\System32\DisplaySwitch.exe" '/extend' }
            Start-Sleep -Milliseconds 500
        }
        if (!$display) { throw 'Virtual display unavailable（Windows 未识别到虚拟扩展屏）。' }
    }
}

if ($InstallVirtualMicAddon -or $UninstallVirtualMicAddon) {
    if (!$isolatedBase -or $PrepareSecondDisplay -or $Uninstall -or $MigrateIndependentSunshine -or
        $RollbackIndependentSunshine -or $RollbackManagedHost -or $InstallVirtualCameraAddon -or $UninstallVirtualCameraAddon -or
        $InstallVirtualMicAddon -eq $UninstallVirtualMicAddon -or
        ($InstallVirtualMicAddon -and (!$AddonArchive -or !$ExpectedSha256)) -or
        ($UninstallVirtualMicAddon -and ($AddonArchive -or $ExpectedSha256))) {
        throw 'Invalid mic add-on options（此入口仅用于隔离测试，实机请使用安装目录的 Install-VirtualMicAddon.ps1）。'
    }
    if ($InstallVirtualMicAddon) {
        $null = Install-MicAddon $app $AddonArchive $ExpectedSha256 'loopback-fixture'
    } else {
        Remove-MicAddon $app
    }
    exit 0
}

if ($InstallVirtualCameraAddon -or $UninstallVirtualCameraAddon -or $AddonArchive -or $ExpectedSha256) {
    if (!$isolatedBase -or $PrepareSecondDisplay -or $Uninstall -or $MigrateIndependentSunshine -or
        $RollbackIndependentSunshine -or $RollbackManagedHost -or
        $InstallVirtualCameraAddon -eq $UninstallVirtualCameraAddon -or
        ($InstallVirtualCameraAddon -and (!$AddonArchive -or !$ExpectedSha256)) -or
        ($UninstallVirtualCameraAddon -and ($AddonArchive -or $ExpectedSha256))) {
        throw 'Invalid camera add-on options（此入口仅用于隔离测试，实机请使用安装目录的 Install-VirtualCameraAddon.ps1）。'
    }
    if ($InstallVirtualCameraAddon) {
        Install-CameraAddon $app $AddonArchive $ExpectedSha256 {
            param($dll)
            $state = Read-StandinState
            if (!$state) { $state = [pscustomobject]@{} }
            $state | Add-Member comRegistrations (@($state.comRegistrations | Where-Object { $_ }) + $dll) -Force -MemberType NoteProperty
            Write-StandinState $state
            Add-StandinHistory "Register-Com:$dll"
        } ${function:Unregister-CameraCom} {} 'loopback-fixture'
    } else {
        Remove-CameraAddon $app ${function:Unregister-CameraCom}
    }
    exit 0
}

if ($RollbackIndependentSunshine) {
    Assert-RegularPath $localPrototypeDir
    Invoke-RollbackHostMigration $localPrototypeDir
    exit 0
}

if ($RollbackManagedHost) {
    Assert-RegularPath $app
    if (Test-Path -LiteralPath (Join-Path $app 'product-host-migration.json')) { Invoke-ProductHostRollback }
    else { Invoke-RollbackHostMigration $app }
    exit 0
}

if ($Purge) {
    try {
        $result = Invoke-AppPurge
        exit ([int]$result)
    } catch {
        if ($_.Exception.Message -match 'TD_CLEANUP_RESTART') { exit 3010 }
        throw
    }
}
if ($Uninstall) {
    $uninstallService = Get-SunshineServiceInfo
    $uninstallExe = if ($uninstallService) { Get-ServiceExecutablePath $uninstallService.PathName } else { '' }
    $localMigrated = $LegacyFixture -and (Test-MigratedHostService $uninstallExe $localPrototypeDir)
    if ($uninstallService -and ($localMigrated -or (Test-LocalPrototype $uninstallExe))) {
        Assert-RegularPath $localPrototypeDir
        if (Test-Path -LiteralPath (Join-Path $localPrototypeDir 'host-migration-journal.json') -PathType Leaf) {
            Invoke-RollbackHostMigration $localPrototypeDir
        }
        Assert-RegularPath (Join-Path $localPrototypeDir 'live-audio-host')
        Stop-ProcessesAtPaths -ProcessName 'sunshine.exe' -ExactPaths @(
            (Join-Path $localPrototypeDir 'live-audio-host\sunshine.exe'),
            (Join-Path $localPrototypeDir 'audio-capture-host\sunshine.exe')
        )
        foreach ($rule in (Get-CaptureRules $localPrototypeDir)) { Remove-OwnedCaptureRule $rule }
        Remove-OwnedCable $localPrototypeDir
        Remove-CameraAddon $localPrototypeDir ${function:Unregister-CameraCom}
        if (Get-Command Remove-MicAddon -ErrorAction SilentlyContinue) { Remove-MicAddon $localPrototypeDir }
        Remove-CapturePayload $localPrototypeDir (Join-Path $PSScriptRoot 'app')
        $registration = Get-AppUninstallRegistration
        if ($registration.InstallLocation -eq $localPrototypeDir) { Remove-AppUninstallRegistration }
        exit 0
    }
    Invoke-AppUninstall
    exit 0
}

if (!$LegacyFixture) {
    Assert-RegularPath $app
    Assert-RegularPath $productRoot
    Assert-RegularPath (Join-Path $productRoot 'config')
    $profileFile = Join-Path $app 'managed.json'
    Assert-RegularPath $profileFile
    $profile = if (Test-Path -LiteralPath $profileFile) { Get-TabletText $profileFile | ConvertFrom-Json }
    $legacy = Get-SunshineServiceInfo
    $ownedLegacy = Test-OwnedLegacyService $legacy $profile
    $product = Get-ProductService
    $knownProduct = $product -and (Get-ServiceExecutablePath $product.PathName) -eq $productServiceExe
    if ($ReleaseUpdate -and $legacy) {
        $prototype = if ($isolatedBase) { $localPrototypeDir } else { 'D:\Projects\TabletDisplayLauncher' }
        $expectedService = Join-Path $prototype 'live-audio-host\tools\sunshinesvc.exe'
        if ((Get-ServiceExecutablePath $legacy.PathName) -eq $expectedService) { Assert-PrototypeUpdateTarget }
    }
    if ($ReleaseUpdate -and $knownProduct) {
        if (!(Test-Path -LiteralPath $profileFile -PathType Leaf) -or !(Test-Path -LiteralPath $productServiceExe -PathType Leaf)) {
            throw 'TD_UPDATE_INCOMPLETE（受管安装不完整）。'
        }
        Add-Type -Path (Join-Path $PSScriptRoot 'CleanupPath.cs')
        Assert-CleanupWriterAcl $app
        Assert-PurgeTree $app
    }
    $ownedPrograms = @()
    if ($knownProduct -or $ownedLegacy) {
        $ownedPrograms = @((Join-Path $productRoot 'sunshine.exe'),(Join-Path $app 'CameraPreview.exe'))
        if ($ownedLegacy) { $ownedPrograms += Join-Path $sunshine 'sunshine.exe' }
    }
    Write-SetupProgress 5 '正在执行安装前环境体检…'
    if ($isolatedBase) {
        $standin = Read-StandinState
        $plan = Select-ProductPorts $standin.listeners (Join-Path $productRoot 'sunshine.exe') (Join-Path $app 'CameraPreview.exe') $profile
        $build = if ($standin.osBuild) { [int]$standin.osBuild } else { 26100 }
        $architecture = if ($standin.architecture) { [string]$standin.architecture } else { 'x64' }
        $platform = Get-PlatformSupport $architecture $build ([bool]$AllowExperimentalWin10)
        $report = [pscustomobject]@{ Ports=$plan; Support=$platform.Level; Problems=@(); Isolation='dedicated'
            OsBuild=$build; Architecture=$architecture; PlatformMessage=$platform.Message; GpuAdapters=@(); Warnings=@() }
        if ($legacy -and !$ownedLegacy) { $report.Isolation = 'coexist' }
        if ($platform.Level -eq 'blocked') { $report.Problems += $platform.Message }
        else { $report.Warnings += Get-MttVddInstallHint }
        if (!$plan) { $report.Problems += '产品专属端口不可用。' }
    } else { $report = Get-InstallPreflight $legacy $ownedLegacy $ownedPrograms $false @() $profile ([bool]$AllowExperimentalWin10) }
    if ($product -and !$knownProduct) { $report.Problems += '产品服务名称已被其他程序占用。' }
    $report | Add-Member -NotePropertyName DefaultInstallDir -NotePropertyValue $defaultAppDir -Force
    $report | Add-Member -NotePropertyName ExistingInstallDir -NotePropertyValue $(if ($existingManagedDir -or $knownProduct -or $ownedLegacy) { $app } else { $null }) -Force
    $report | Add-Member -NotePropertyName SummaryText -NotePropertyValue (Format-InstallPreflight $report) -Force
    Write-Output ($report | ConvertTo-Json -Depth 5)
    if ($ShowPreflightWindow) {
        Write-Host 'TD_PROGRESS_HIDE'
        Add-Type -AssemblyName System.Windows.Forms
        $buttons = if ($PreflightOnly -or $report.Problems.Count) { 'OK' } else { 'OKCancel' }
        $icon = if ($report.Problems.Count) { 'Warning' } else { 'Information' }
        $answer = [Windows.Forms.MessageBox]::Show((Format-InstallPreflight $report), ("屏幕扩展安装前体检 v" + [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $PSScriptRoot 'app\CameraPreview.exe')).ProductVersion), $buttons, $icon)
        if ($answer -eq 'Cancel') { exit 1223 }
        if ($report.Problems.Count) { if ($PreflightOnly) { exit 1 } else { exit 3 } }
    }
    if ($PreflightOnly) { if ($report.Problems.Count) { exit 1 } else { exit 0 } }
    if ($report.Problems.Count) { throw ($report.Problems -join [Environment]::NewLine) }
    Write-SetupProgress 10 '安装前体检已通过，开始部署…'
    if ($PrepareSecondDisplay -or $MigrateIndependentSunshine) { throw '独立安装支持与其他 Sunshine 共存，请使用普通安装入口。' }
    if ($ReleaseUpdate -and !$knownProduct -and !$ownedLegacy) { throw '找不到可原地更新的受管安装。' }
    $freshInstall = !$knownProduct -and !$ownedLegacy -and !(Test-Path -LiteralPath $profileFile) -and
        !(Test-Path -LiteralPath $app) -and !(Test-Path -LiteralPath $sunshine)
    $freshLogsCreated = $freshInstall -and !(Test-Path -LiteralPath $logs)
    $freshAppCreated = $false
    $taskRegistration = @{ Created = $false }
    $shortcutCreated = $false
    $uninstallRegistered = $false
    # Do not enroll an unrelated pre-existing directory into the ownership record.
    if ($freshInstall -or $knownProduct -or $ownedLegacy -or !(Test-Path -LiteralPath $app)) {
        Start-CleanupRecord $freshInstall $freshLogsCreated
    }
    $resumeProduct = $knownProduct -and $product.State -eq 'Running'
    try {
        if ($knownProduct -or $ownedLegacy) {
            Write-SetupProgress 22 '正在停止后台服务并准备升级…'
            Assert-ReleaseUpdateIdle $app -Force
            if ($resumeProduct) { Set-ProductServiceState Stop }
            Write-SetupProgress 35 '正在更新控制台与程序文件…'
            try { Update-ExistingPanel $app (Join-Path $PSScriptRoot 'app') -RegisterUninstall -MigrateDesktopShortcut }
            catch {
                if ($resumeProduct) { Set-ProductServiceState Start }
                throw
            }
        } else {
            if (!$isolatedBase -or $standin.simulateDisplay) { Initialize-ProductDisplay }
            Write-SetupProgress 42 '正在部署程序文件与串流宿主…'
            [void]@(Get-CapturePayload (Join-Path $PSScriptRoot 'app'))
            $null = New-Item -ItemType Directory -Path $app,$logs -Force
            if ($freshInstall) { $freshAppCreated = $true }
            Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'app') -Force | Copy-Item -Destination $app -Recurse -Force
            if ($InstallerSource -and (Test-Path -LiteralPath $InstallerSource)) {
                Copy-Item -LiteralPath $InstallerSource -Destination (Join-Path $app 'TabletDisplay-Setup.exe') -Force
            }
        }
        $report.Ports | Add-Member Isolation $report.Isolation -Force
        $registerDisplayTasks = if (!$isolatedBase) {
            {
                param($target)
                $adapter = Install-SecondDisplayTasks -PrimaryTarget $target
                $taskRegistration.Created = [bool]$adapter
                return $adapter
            }
        }
        Invoke-ProductHostInstall $report.Ports $report.Support $(if ($ownedLegacy) { $legacy }) `
            $(if ($knownProduct -or $ownedLegacy) { $profile }) -RegisterDisplayTasks $registerDisplayTasks
        Write-SetupProgress 82 '正在注册计划任务、桌面快捷方式与卸载入口…'
        New-DesktopShortcut $app $desktop
        $shortcutCreated = $true
        Set-AppUninstallRegistration $app
        $uninstallRegistered = $true
        Save-AppInventory $freshInstall
    } catch {
        $currentProduct = Get-ProductService
        if ($resumeProduct -and $currentProduct -and $currentProduct.State -ne 'Running') {
            try { Set-ProductServiceState Start } catch {}
        }
        if ($freshAppCreated -and !$uninstallRegistered) {
            try {
                if ($currentProduct -and (Get-ServiceExecutablePath $currentProduct.PathName) -eq $productServiceExe) {
                    Set-ProductServiceState Stop
                    Set-ProductServiceState Delete
                    Set-ProductFirewallRules $report.Ports -Remove
                }
            } catch {}
            if ($taskRegistration.Created) {
                $tool = Join-Path $app 'VirtualAdapterTask.exe'
                foreach ($taskName in 'TabletDisplay-SecondDisplay-Enable','TabletDisplay-SecondDisplay-Disable') {
                    try {
                        $tasks = @(Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue)
                        if ($tasks.Count -eq 1 -and @($tasks[0].Actions).Count -eq 1 -and
                            ([string]$tasks[0].Actions[0].Execute).Trim('"') -eq $tool) {
                            $tasks[0] | Unregister-ScheduledTask -Confirm:$false
                        }
                    } catch {}
                }
            }
            if ($shortcutCreated) {
                try { Remove-OwnedDesktopShortcut $desktop ([IO.Path]::GetFullPath($app).TrimEnd('\') + '\') } catch {}
            }
            Remove-FreshInstallDirectory $app $logs $freshLogsCreated
        }
        throw
    }
    if ($ReleaseUpdate) {
        Write-SetupProgress 100 '更新已完成'
        exit 11
    }
    if ($report.Support -eq 'full') {
        Write-SetupProgress 88 '正在检查并配置虚拟声卡（VB-CABLE）…'
        $cableResult = Invoke-CableInstall $app
        if ($cableResult) { exit $cableResult }
    }
    Write-SetupProgress 100 '安装已完成'
    exit 0
}

$service = Get-SunshineServiceInfo
$rawServiceExe = if ($service) { Get-ServiceExecutablePath $service.PathName } else { '' }
$serviceExe = if ([string]::IsNullOrWhiteSpace($rawServiceExe)) { '' } else { [IO.Path]::GetFullPath($rawServiceExe) }
$managedServiceExe = [IO.Path]::GetFullPath((Join-Path $sunshine 'tools\sunshinesvc.exe'))
$managedMigrated = $service -and (Test-MigratedHostService $serviceExe $app)
$localMigrated = $service -and (Test-MigratedHostService $serviceExe $localPrototypeDir)
$existing = $service -and ($serviceExe -ne $managedServiceExe) -and !$managedMigrated
$localUpgrade = $existing -and ($localMigrated -or (Test-LocalPrototype $serviceExe))
if ($MigrateIndependentSunshine -and !$localUpgrade) {
    throw 'Refusing independent Sunshine migration（仅允许对已验证的独立 Sunshine + Parsec 宿主执行分阶段可逆迁移，拒绝覆盖无关安装）。'
}
if ($localUpgrade) { $PrepareSecondDisplay = $true }
if ($PrepareSecondDisplay -and !$existing) {
    throw 'No separate streaming service（此选项用于已经配置第一副屏的电脑）'
}
if (!$PrepareSecondDisplay -and ($existing -or (!$service -and (Test-AnySunshineServicePresent)))) {
    throw 'Existing Sunshine found（检测到现有 Sunshine 服务。为避免覆盖无关安装，请勿直接安装；已验证宿主请使用分阶段迁移）。'
}

if ($ReleaseUpdate -and !$localUpgrade -and (!$service -or $existing -or
    !(Test-Path -LiteralPath (Join-Path $app 'managed.json') -PathType Leaf) -or
    !(Test-Path -LiteralPath (Join-Path $app 'pairing-secret') -PathType Leaf))) {
    throw 'Existing installation not found（找不到可原地更新的安装）。'
}
if (!$PrepareSecondDisplay -and !$ReleaseUpdate) { $null = New-Item -ItemType Directory -Path $app,$logs -Force }

# 覆盖升级路径
$hasManagedMarker = Test-Path -LiteralPath (Join-Path $app 'managed.json') -PathType Leaf
$hasPairingSecret = Test-Path -LiteralPath (Join-Path $app 'pairing-secret') -PathType Leaf
if (!$PrepareSecondDisplay -and $service -and !$existing -and $hasManagedMarker -and $hasPairingSecret) {
    Write-Host "Upgrade target: $app; branch: managed; service: $serviceExe"
    Update-ExistingPanel $app (Join-Path $PSScriptRoot 'app') -RegisterUninstall -MigrateDesktopShortcut
    if ($ReleaseUpdate) { exit 11 }
    $managedSunshineExe = Join-Path $sunshine 'sunshine.exe'
    if (Test-Path -LiteralPath $managedSunshineExe -PathType Leaf) {
        Enable-SecondDisplayPorts $managedSunshineExe -ForceUpdate
        Remove-BroadSunshineFirewallRules $managedSunshineExe
    }
    Invoke-StagedHostMigration -Target $app -OriginalRoot $sunshine -ProfileFile (Join-Path $app 'managed.json') -Branch 'managed'
    $cableResult = Invoke-CableInstall $app
    if ($cableResult) { exit $cableResult }
exit 0
    exit 11
}

if ($service -and !$existing) {
    $hasAnyCorePanel = ($hasManagedMarker) -or
        (Test-Path -LiteralPath (Join-Path $app 'CameraPreview.exe')) -or
        (Test-Path -LiteralPath (Join-Path $app 'ControlPanel.html')) -or
        (Test-Path -LiteralPath (Join-Path $app 'launch.ps1'))
    if ($hasAnyCorePanel) {
        throw "Managed install markers missing（托管安装标记缺失，无法安全升级）[$app]。"
    }
}

if ($PrepareSecondDisplay) {
    $existingRoot = if ($localMigrated) {
        [string](Get-HostMigrationJournal $localPrototypeDir).originalSunshineRoot
    } else {
        Split-Path -Parent (Split-Path -Parent $service.PathName.Trim('"'))
    }
    $existingExe = Join-Path $existingRoot 'sunshine.exe'
    if (!$isolatedBase -and !(Test-Path -LiteralPath $existingExe -PathType Leaf)) { throw 'Sunshine not found（未找到现有串流组件）' }
    if ($localUpgrade) {
        $pendingLocalJournal = Get-HostMigrationJournal $localPrototypeDir
        if (!$MigrateIndependentSunshine -and !$localMigrated -and $null -ne $pendingLocalJournal) {
            throw 'Interrupted independent Sunshine migration journal detected（检测到未完成的独立宿主迁移记录；请使用 -MigrateIndependentSunshine 续接完成，或使用 -RollbackIndependentSunshine 回滚至原服务）。'
        }
        Write-Host "Upgrade target: $localPrototypeDir; branch: local-prototype; service: $serviceExe; migrate: $([bool]($MigrateIndependentSunshine -or $localMigrated))"
        Update-ExistingPanel $localPrototypeDir (Join-Path $PSScriptRoot 'app') -RegisterUninstall:$ReleaseUpdate
        if ($ReleaseUpdate) { exit 11 }
        if (Test-Path -LiteralPath $driverConfig -PathType Leaf) { Add-WideDisplayMode $driverConfig }
        $prototypeProfile = Join-Path $localPrototypeDir 'existing-sunshine.json'
        $prototypeTarget = if (Test-Path -LiteralPath $prototypeProfile -PathType Leaf) {
            (Get-TabletText $prototypeProfile | ConvertFrom-Json).primaryTarget
        }
        $null = Install-SecondDisplayTasks -PrimaryTarget $prototypeTarget
        Enable-SecondDisplayPorts $existingExe
        if ($MigrateIndependentSunshine -or $localMigrated) {
            Invoke-StagedHostMigration -Target $localPrototypeDir -OriginalRoot $existingRoot `
                -ProfileFile (Join-Path $localPrototypeDir 'existing-sunshine.json') -Branch 'local-prototype'
        }
        $cableResult = Invoke-CableInstall $localPrototypeDir
        if ($cableResult) { exit $cableResult }
exit 0
        exit 11
    }
    Enable-SecondDisplayPorts $existingExe
    exit 10
}

throw '该旧版入口仅用于兼容测试。'
