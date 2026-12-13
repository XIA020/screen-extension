$script:cleanupKey = 'HKLM:\Software\TabletDisplayCleanupV1'
$script:cleanupRemainders = [Collections.Generic.List[string]]::new()

function Assert-CleanupWriterAcl([string]$Path) {
    if ($isolatedBase) { return }
    $acl = Get-Acl -LiteralPath $Path
    $trusted = @('S-1-5-18','S-1-5-32-544','S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted) {
        throw 'TD_CLEANUP_ACL（无法验证安装目录或注册表的管理员归属）。'
    }
    $mask = if ($Path.StartsWith('HKLM:', [StringComparison]::OrdinalIgnoreCase)) { 0xD0026 } else { 0xD0156 }
    foreach ($entry in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        $rights = if ($entry -is [Security.AccessControl.RegistryAccessRule]) { $entry.RegistryRights } else { $entry.FileSystemRights }
        if ($entry.AccessControlType -eq 'Allow' -and !($entry.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and
            ([int]$rights -band $mask) -and $entry.IdentityReference.Value -notin $trusted) {
            throw 'TD_CLEANUP_ACL（安装归属记录或目录允许非管理员写入，已停止清理）。'
        }
    }
}

function Read-CleanupRecord {
    if ($isolatedBase) {
        $record = (Read-StandinState).cleanupRecord
        if ($record -and $record.schema -ne 1) { throw 'TD_CLEANUP_RECORD（归属记录无效）。' }
        return $record
    }
    if (Test-Path -LiteralPath $script:cleanupKey) {
        Assert-CleanupWriterAcl $script:cleanupKey
        $raw = Get-ItemPropertyValue -LiteralPath $script:cleanupKey -Name 'Record'
        $record = $raw | ConvertFrom-Json
        if ($record.schema -ne 1) { throw 'TD_CLEANUP_RECORD（无法识别安装归属记录）。' }
        return $record
    }
}

function Write-CleanupRecord($Record) {
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state) { $state = [pscustomobject]@{} }
        $state | Add-Member -NotePropertyName cleanupRecord -NotePropertyValue $Record -Force
        Write-StandinState $state
        return
    }
    if (!(Test-Path -LiteralPath $script:cleanupKey)) { $null = New-Item -Path $script:cleanupKey }
    Assert-CleanupWriterAcl $script:cleanupKey
    Set-ItemProperty -LiteralPath $script:cleanupKey -Name 'Record' -Value ($Record | ConvertTo-Json -Depth 6 -Compress)
}

function Start-CleanupRecord([bool]$FreshApp, [bool]$FreshLogs) {
    if (Read-CleanupRecord) { return }
    $user = if ($isolatedBase) { 'standin' } else { Get-InteractiveAudioUser }
    Write-CleanupRecord ([pscustomobject]@{
        schema = 1; settingsHash = $null; freshApp = $FreshApp; freshLogs = $FreshLogs; localUser = $user
        display = $null; cable = $null; restartBoot = $null
    })
}

function Get-DriverInfHash([string]$Package) {
    if ($Package -notmatch '^oem\d+\.inf$') { return }
    if ($isolatedBase) { return (Read-StandinState).driverHashes.$Package }
    $path = Join-Path $env:SystemRoot "INF\$Package"
    if ([IO.File]::Exists($path)) { return (Get-FileHash -LiteralPath $path).Hash }
}

function Get-DeviceInf($Device) {
    if ($isolatedBase) { return $Device.DriverInf }
    $property = Get-PnpDeviceProperty -InstanceId $Device.InstanceId -KeyName 'DEVPKEY_Device_DriverInfPath' -ErrorAction SilentlyContinue
    $property.Data
}

function Get-MttDevices {
    if ($isolatedBase) { (Read-StandinState).displayDevices | Where-Object { $_ }; return }
    try { $devices = @(Get-PnpDevice -Class Display -ErrorAction Stop) }
    catch {
        if ($_.CategoryInfo.Category -eq 'ObjectNotFound') { return }
        throw
    }
    $devices | Where-Object {
        $ids = Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_HardwareIds' -ErrorAction SilentlyContinue
        $ids.Data -contains 'Root\MttVDD'
    }
}

function Save-DriverOwnership([string]$Kind, $Device, [string[]]$NewPackages, [string]$SourceHash) {
    $record = Read-CleanupRecord
    if (!$record -or !$Device) { return }
    $installed = Get-CableFirstInstall $Device
    if (!$installed) { return }
    $package = Get-DeviceInf $Device
    $hash = Get-DriverInfHash $package
    if (!$package -or $package -notin $NewPackages -or !$hash -or ($SourceHash -and $SourceHash -ne $hash)) {
        $package = $hash = $null
    }
    $record.$Kind = [pscustomobject]@{ deviceId = $Device.InstanceId; firstInstall = $installed; package = $package; hash = $hash }
    Write-CleanupRecord $record
}

function Remove-PurgeDriver([string]$Kind, $Record) {
    $isDisplay = $Kind -eq 'display'
    $owned = $Record.$Kind
    $label = if ($isDisplay) { 'MTT 虚拟显示' } else { 'VB-CABLE 虚拟声卡' }
    $devices = @(if ($isDisplay) { Get-MttDevices } else { Get-CableDevices -All })
    $device = $devices | Where-Object InstanceId -EQ $owned.deviceId | Select-Object -First 1
    if ($devices.Count -gt [int][bool]$device) { $script:cleanupRemainders.Add("$label 的原有、共用或未知设备及驱动包") }
    if (!$owned) {
        $packages = @(if ($isDisplay) { Get-MttPackages } else { Get-CablePackages })
        if (!$devices.Count -and $packages.Count) { $script:cleanupRemainders.Add("$label 的未知归属驱动包") }
        return
    }
    if (!$owned.firstInstall -or (!$isDisplay -and $owned.deviceId -notmatch '^ROOT\\MEDIA\\[0-9]+$') -or
        ($owned.package -and ($owned.package -notmatch '^oem\d+\.inf$' -or $owned.hash -notmatch '^[a-f0-9]{64}$')) -or
        ($device -and $owned.package -and (Get-DeviceInf $device) -ne $owned.package) -or
        $owned.deviceId -notmatch '^[A-Z0-9_&\\.\-]+$' -or ($isDisplay -and $owned.deviceId -notlike 'ROOT\MTTVDD\*') -or
        ($device -and (Get-CableFirstInstall $device) -ne $owned.firstInstall)) {
        $script:cleanupRemainders.Add("$label 设备身份已变化，请在设备管理器核对")
        return
    }
    if ($owned.package -and ((Get-DriverInfHash $owned.package) -ne $owned.hash -and $device -or
        ($devices | Where-Object { $_.InstanceId -ne $owned.deviceId -and (Get-DeviceInf $_) -eq $owned.package }))) {
        $script:cleanupRemainders.Add("$label 驱动包共用或已变化")
        return
    }
    if ($device) {
        Invoke-PurgeDriverCommand '/remove-device' $owned.deviceId $Record $Kind
        $stillPresent = @(if ($isDisplay) { Get-MttDevices } else { Get-CableDevices -All }) | Where-Object InstanceId -EQ $owned.deviceId
        if ($stillPresent) { throw 'TD_CLEANUP_DRIVER（设备仍存在，请重启 Windows 后重试彻底卸载）。' }
    }
    if ($owned.package) {
        $hash = Get-DriverInfHash $owned.package
        if ($hash -and $hash -ne $owned.hash) {
            $script:cleanupRemainders.Add("$label 驱动包身份已变化，请在设备管理器核对")
        } elseif ($hash) {
            # No /force or /uninstall. Windows must reject the removal while another device uses it.
            Invoke-PurgeDriverCommand '/delete-driver' $owned.package $Record $Kind
            if (Get-DriverInfHash $owned.package) { throw 'TD_CLEANUP_DRIVER（驱动包仍存在，请核对占用状态后重试）。' }
        }
    } else {
        $packages = @(if ($isDisplay) { Get-MttPackages } else { Get-CablePackages })
        if ($packages.Count) { $script:cleanupRemainders.Add("$label 的原有或未知归属驱动包") }
    }
    $Record.$Kind = $null
    Write-CleanupRecord $Record
}

function Get-MttPackages {
    if ($isolatedBase) { (Read-StandinState).displayPackages | Where-Object { $_ }; return }
    Get-WindowsDriver -Online -ErrorAction Stop | Where-Object {
        [IO.Path]::GetFileName($_.OriginalFileName) -ieq 'MttVDD.inf' -and $_.Driver -match '^oem\d+\.inf$'
    } | ForEach-Object Driver
}

function Invoke-PurgeDriverCommand([string]$Verb, [string]$Id, $Record, [string]$Kind) {
    if ($isolatedBase) {
        $state = Read-StandinState
        $code = if (!(($state.history) -contains "CleanupRestart:$Id")) { [int]$state.faultInjection.PurgeDriverExit }
        if (!$code -or $code -eq 3010) {
            $devices = if ($Kind -eq 'display') { 'displayDevices' } else { 'vbcableDevices' }
            $packages = if ($Kind -eq 'display') { 'displayPackages' } else { 'vbcablePackages' }
            if ($Verb -eq '/remove-device') { $state.$devices = @($state.$devices | Where-Object InstanceId -NE $Id) }
            else {
                $state.$packages = @($state.$packages | Where-Object { $_ -ne $Id })
                $state.driverHashes.PSObject.Properties.Remove($Id)
            }
            Write-StandinState $state
        }
        Add-StandinHistory "PurgeDriver:$Verb $Id"
    } else {
        & "$env:SystemRoot\System32\pnputil.exe" $Verb $Id | Out-Host
        $code = $LASTEXITCODE
    }
    if ($code -in 3010,1641) {
        $Record.restartBoot = Get-CableBoot
        Write-CleanupRecord $Record
        Add-StandinHistory "CleanupRestart:$Id"
        throw 'TD_CLEANUP_RESTART（请重启 Windows，再选一次彻底卸载以完成检查）。'
    }
    if ($code) { throw "TD_CLEANUP_DRIVER（Windows 拒绝处理设备或驱动包，退出码 $code。请核对设备占用后重试）。" }
}

function Remove-PurgePath([string]$Path, [switch]$EmptyDirectory) {
    if ($EmptyDirectory) {
        if (![TabletDisplayCleanupPath]::Check($Path, $true, $false)) { return }
        if (Get-ChildItem -LiteralPath $Path -Force | Select-Object -First 1) { return }
        $null = [TabletDisplayCleanupPath]::Check($Path, $true, $true)
        return
    }
    $null = [TabletDisplayCleanupPath]::Check($Path, $false, $true)
}

function Remove-PurgeFiles([string]$Root, [string[]]$Names) {
    foreach ($name in $Names) { Remove-PurgePath (Join-Path $Root $name) }
}

function Remove-PurgeLogs([string]$Root) {
    if (![TabletDisplayCleanupPath]::Check($Root, $true, $false)) { return }
    foreach ($entry in Get-ChildItem -LiteralPath $Root -Force -File) {
        if ($entry.Name -match '^(?:sunshine(?:-install)?|service|reconnect|installer-status)\.log(?:\.\d+)?$') {
            Remove-PurgePath $entry.FullName
        }
    }
}

function Invoke-AppPurge {
    Add-Type -Path (Join-Path $PSScriptRoot 'CleanupPath.cs')
    $record = Read-CleanupRecord
    if ($record.restartBoot -and $record.restartBoot -eq (Get-CableBoot)) { return 3010 }
    $appExists = [TabletDisplayCleanupPath]::Check($app, $true, $false)
    if ($appExists) { Assert-CleanupWriterAcl $app }
    $registration = Get-AppUninstallRegistration
    $manual = '如已确认不再使用，请在设备管理器或原安装程序中处理；目录中的自有备份可先导出再人工删除。'
    $service = Get-ProductService
    $serviceOwned = $service -and $service.PathName -in @(('"'+$productServiceExe+'"'),$productServiceExe)
    $legacy = Get-SunshineServiceInfo
    $legacyExe = if ($legacy) { Get-ServiceExecutablePath $legacy.PathName }
    $legacyUsesApp = $legacyExe -and $legacyExe.StartsWith($app + '\', [StringComparison]::OrdinalIgnoreCase)
    $setupPath = Join-Path $app 'TabletDisplay-Setup.exe'
    $registered = $registration.InstallLocation -eq $app -and $registration.UninstallString -eq ('"{0}" --uninstall' -f $setupPath)
    $known = $record -or $serviceOwned -or $registered
    if (!$known -and $registration) { $script:cleanupRemainders.Add('无法核实的卸载注册表条目') }
    if (!$known -and $service) { $script:cleanupRemainders.Add('同名服务 TabletDisplayHostService') }
    if ($legacy -and !$legacyUsesApp) { $script:cleanupRemainders.Add('原有 Sunshine 服务与其配置；请使用其自己的卸载入口') }
    if (Test-Path -LiteralPath $sunshine) { $script:cleanupRemainders.Add('旧版串流组件 TabletDisplaySunshine 及配对；请先备份并核对原 Sunshine 安装') }
    if (Test-Path -LiteralPath (Get-CableJournal)) {
        throw 'TD_CLEANUP_AUDIO_PENDING（请先使用原桌面账户重新运行安装程序，完成待恢复的虚拟声卡事务）。'
    }
    if ($known -and !$legacyUsesApp) {
        if (!$record) {
            Start-CleanupRecord $false $false
            $record = Read-CleanupRecord
        }
        if ($appExists) { Assert-PurgeTree $app }
        if ($service -and !$serviceOwned -and (Get-ServiceExecutablePath $service.PathName).StartsWith($app + '\',[StringComparison]::OrdinalIgnoreCase)) {
            throw 'TD_CLEANUP_SERVICE（同名服务仍引用产品目录，请核对服务路径）。'
        }
        if ($serviceOwned) {
            Set-ProductServiceState Stop
            Set-ProductServiceState Delete
            if (Get-ProductService) { return 3010 }
        } elseif ($service) { $script:cleanupRemainders.Add('同名第三方服务 TabletDisplayHostService') }
        Stop-ProcessesAtPaths -ProcessName 'CameraPreview.exe' -ExactPaths @((Join-Path $app 'CameraPreview.exe'))
        $local = if ($isolatedBase) { Join-Path $isolatedBase 'LocalAppData\TabletDisplay' } else {
            Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'TabletDisplay'
        }
        $user = if ($isolatedBase) { 'standin' } else { Get-InteractiveAudioUser }
        Stop-ProcessesAtPaths -ProcessName 'sunshine.exe' -ExactPaths @(
            (Join-Path $productRoot 'sunshine.exe'),(Join-Path $app 'audio-capture-host\sunshine.exe')
        )
        Set-ProductFirewallRules (Get-ProductPortNumbers 48989) -Remove
        Remove-PurgeIntegrations
        if ($appExists) { Remove-PurgeAppFiles }
        if ($user -and (!$record.localUser -or $user -eq $record.localUser)) {
            Remove-PurgeFiles $local @('audio-follow.json','mic-addon-settings.json','mic-tls-identity.dpapi','primary-target','existing-pairing-access','device-names.json','device-slots.json','mic-return.log','reconnect.log')
            # Known, product-specific roots for generated secondary identity and staged downloads.
            Remove-SecondaryData (Join-Path $local 'second-display')
            Remove-PurgeDownloads
            Remove-PurgePath $local -EmptyDirectory
            if (Test-Path -LiteralPath $local) { $script:cleanupRemainders.Add('当前用户的 TabletDisplay 目录中无法识别的文件') }
        } else { $script:cleanupRemainders.Add('原桌面账户的配对、缓存和下载暂存；请登录原账户后重试') }
        Remove-PurgeLogs $logs
        Remove-PurgePath $logs -EmptyDirectory
        if (Test-Path -LiteralPath $logs) { $script:cleanupRemainders.Add('ProgramData\TabletDisplay 中无法识别的文件') }
        # Run driver removal before removing the last entry point. Preserve drivers while a legacy host may use them.
        if (!$legacy) {
            Invoke-CableWithLock {
                param($ignored)
                Remove-PurgeDriver 'cable' $record
            } $app
            Remove-PurgeDriver 'display' $record
        } else { $script:cleanupRemainders.Add('虚拟显示和音频驱动；现有 Sunshine 可能仍在使用') }
        $setup = Join-Path $app 'TabletDisplay-Setup.exe'
        if ($registration.InstallLocation -eq $app -and $registration.UninstallString -eq ('"{0}" --uninstall' -f $setup)) {
            Remove-AppUninstallRegistration
            if ((Get-AppUninstallRegistration).InstallLocation -eq $app) { throw 'TD_CLEANUP_REGISTRY（卸载注册表仍存在）。' }
        } elseif ($registration) { $script:cleanupRemainders.Add('卸载注册表中的未知或旧版条目') }
        Remove-PurgePath $setup
        Remove-PurgePath $app -EmptyDirectory
        if (Test-Path -LiteralPath $app) { $script:cleanupRemainders.Add('Program Files\TabletDisplay 中的未知文件或迁移备份') }
    } elseif ($legacyUsesApp -or $appExists) {
        $script:cleanupRemainders.Add('旧版或未知安装仍引用产品目录；请先从旧版安装程序卸载并核对共用依赖')
    } else {
        # A repeated purge can still report shared drivers after the application has gone.
        if (@(Get-MttDevices).Count -or @(Get-MttPackages).Count) { $script:cleanupRemainders.Add('原有或未知归属的 MTT 驱动') }
        if (@(Get-CableDevices -All).Count -or @(Get-CablePackages).Count) { $script:cleanupRemainders.Add('原有或未知归属的 VB-CABLE 驱动') }
    }
    if ($known -and (Test-Path -LiteralPath (Split-Path -Parent (Get-CableJournal)))) {
        Remove-PurgePath (Split-Path -Parent (Get-CableJournal)) -EmptyDirectory
    }
    if ($record.settingsHash -and !$legacy -and !@(Get-MttDevices).Count -and !@(Get-MttPackages).Count -and
        [TabletDisplayCleanupPath]::Check($driverConfig,$false,$false) -and (Get-FileHash -LiteralPath $driverConfig).Hash -eq $record.settingsHash) {
        Remove-PurgePath $driverConfig
        Remove-PurgePath (Split-Path $driverConfig) -EmptyDirectory
    }
    if (Test-Path -LiteralPath $driverConfig) { $script:cleanupRemainders.Add('系统卷 VirtualDisplayDriver 设置；该目录可能由其他程序使用') }
    if ($script:cleanupRemainders.Count) {
        if ($record -and !$record.display -and !$record.cable -and !$record.settingsHash -and
            !(Test-Path -LiteralPath $app) -and $user -and $user -eq $record.localUser) {
            Clear-CleanupRecord
        } elseif ($record) { $script:cleanupRemainders.Add('管理员归属记录（供重试使用）') }
        foreach ($entry in ($script:cleanupRemainders | Select-Object -Unique)) { Write-Host "TD_RETAINED:$entry" }
        Write-Host "TD_RETAINED:$manual"
        return 13
    }
    if ($record) { Clear-CleanupRecord }
    return 0
}

function Assert-PurgeTree([string]$Root) {
    if (![TabletDisplayCleanupPath]::Check($Root,$true,$false)) { return }
    foreach ($entry in Get-ChildItem -LiteralPath $Root -Force) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'TD_CLEANUP_PATH（检测到目录联接或链接，已停止）。' }
        Assert-CleanupWriterAcl $entry.FullName
        if ($entry.PSIsContainer) { Assert-PurgeTree $entry.FullName }
    }
}

function Remove-PurgeDownloads {
    $temp = if ($isolatedBase) { Join-Path $isolatedBase 'Temp' } else { [IO.Path]::GetTempPath().TrimEnd('\') }
    if (![TabletDisplayCleanupPath]::Check($temp,$true,$false)) { return }
    foreach ($dir in Get-ChildItem -LiteralPath $temp -Directory -Force -Filter 'TabletDisplay-*') {
        if ($dir.Name -notmatch '^TabletDisplay-(Update|Camera|MicAddon)-[a-f0-9]{32}$') { continue }
        $names = switch ($Matches[1]) {
            Update { 'TabletDisplay-Setup.exe','TabletDisplay-Setup-win-x64.exe','SHA256SUMS.txt' }
            Camera { 'TabletDisplay-VirtualCamera-win-x64.zip' }
            MicAddon { 'TabletDisplay-VirtualMic-win-x64.zip' }
        }
        Remove-PurgeFiles $dir.FullName $names
        Remove-PurgePath $dir.FullName -EmptyDirectory
        if (Test-Path -LiteralPath $dir.FullName) { $script:cleanupRemainders.Add('临时下载目录中的未知文件') }
    }
}

function Remove-PurgeAppFiles {
    $source = Join-Path $PSScriptRoot 'app'
    foreach ($file in Get-ChildItem -LiteralPath $source -File -Force) {
        Remove-PurgePath (Join-Path $app $file.Name)
    }
    Remove-PurgeFiles $app @('managed.json','pairing-secret','vb-cable-device.json','VirtualAdapterTask.exe',
        'virtual-camera-addon.lock','virtual-mic-addon.lock')
    $config = Join-Path $productRoot 'config'
    Remove-PurgeFiles $config @('sunshine.conf','sunshine_state.json','apps.json','credentials\http-state.json',
        'credentials\cacert.pem','credentials\cakey.pem')
    Remove-PurgeLogs $config
    Remove-PurgePath (Join-Path $config 'credentials') -EmptyDirectory
    Remove-PurgePath $config -EmptyDirectory
    $hostSource = Join-Path $source 'live-audio-host'
    foreach ($entry in (Get-CapturePayload $source | Sort-Object { $_.FullName.Length } -Descending)) {
        $target = Join-Path $productRoot $entry.FullName.Substring($hostSource.Length + 1)
        if ($entry.PSIsContainer) { Remove-PurgePath $target -EmptyDirectory }
        elseif ([TabletDisplayCleanupPath]::Check($target,$false,$false) -and
            (Get-FileHash -LiteralPath $target).Hash -eq (Get-FileHash -LiteralPath $entry.FullName).Hash) {
            Remove-PurgePath $target
        }
    }
    Remove-PurgePath $productRoot -EmptyDirectory
}

function Assert-PrototypeUpgrade([string]$Target) {
    Add-Type -Path (Join-Path $PSScriptRoot 'CleanupPath.cs')
    $failure = 'TD_UPDATE_PROTOTYPE（旧原型身份或目录权限不足。请备份配置，核对管理员目录权限和串流服务后再更新）。'
    if ((Test-Path -LiteralPath $app) -or (Get-AppUninstallRegistration)) { throw $failure }
    if (![TabletDisplayCleanupPath]::Check($Target,$true,$false)) { throw $failure }
    Assert-CleanupWriterAcl (Split-Path $Target)
    Assert-CleanupWriterAcl $Target
    Assert-PurgeTree $Target
    foreach ($name in 'existing-sunshine.json','host-migration-journal.json','CameraPreview.exe','live-audio-host\tools\sunshinesvc.exe') {
        if (![TabletDisplayCleanupPath]::Check((Join-Path $Target $name),$false,$false)) { throw $failure }
    }
    $journal = Get-HostMigrationJournal $Target
    $profile = Get-TabletText (Join-Path $Target 'existing-sunshine.json') | ConvertFrom-Json
    $config = [string]$profile.sunshineConfig
    if (!$journal.originalSunshineRoot -or $journal.originalSunshineRoot -notmatch '^[a-z]:\\' -or
        (Get-ServiceExecutablePath $journal.originalServicePathName) -ne (Join-Path $journal.originalSunshineRoot 'tools\sunshinesvc.exe') -or
        $journal.branch -ne 'local-prototype' -or $journal.phase -ne 'verified' -or $journal.intent -ne 'migrate' -or
        !$journal.originalServicePathName -or !$config -or $config -notin (Join-Path $Target 'live-audio-host\config\sunshine.conf'),
        (Join-Path $journal.originalSunshineRoot 'config\sunshine.conf') -or
        ![TabletDisplayCleanupPath]::Check($config,$false,$false)) { throw $failure }
}


function Clear-CleanupRecord {
    if ($isolatedBase) { Write-CleanupRecord $null; return }
    Assert-CleanupWriterAcl $script:cleanupKey
    Remove-ItemProperty -LiteralPath $script:cleanupKey -Name Record
    $key = Get-Item -LiteralPath $script:cleanupKey
    if (!$key.ValueCount -and !$key.SubKeyCount) { Remove-Item -LiteralPath $script:cleanupKey }
}

function Test-PurgeAddon([string]$Name) {
    $path = Join-Path $app $Name
    $receipt = Join-Path $app "$Name-addon.json"
    if (!(Test-Path -LiteralPath $path) -and !(Test-Path -LiteralPath $receipt)) { return $false }
    if ([TabletDisplayCleanupPath]::Check($receipt,$false,$false)) {
        $info = Get-TabletText $receipt | ConvertFrom-Json
        if ($info.owner -eq 'XIA020/screen-extension' -and $info.sha256 -match '^[a-f0-9]{64}$') { return $true }
    }
    $script:cleanupRemainders.Add("$Name 缺少可信的插件安装记录")
    return $false
}

function Remove-SecondaryData([string]$Root) {
    if (![TabletDisplayCleanupPath]::Check($Root,$true,$false)) { return }
    $capture = Join-Path $Root 'audio-capture'
    $targets = @($Root)
    if ([TabletDisplayCleanupPath]::Check($capture,$true,$false)) {
        $targets += $capture
        foreach ($dir in Get-ChildItem -LiteralPath $capture -Directory -Force) {
            if ($dir.Name -match '^primary-identity-[a-f0-9]{32}$') { $targets += $dir.FullName }
        }
    }
    Remove-PurgeFiles $Root @('runtime.json','capture-target.json')
    foreach ($target in ($targets | Sort-Object Length -Descending)) {
        Remove-PurgeFiles $target @('certificate.pem','certificate-key.pem','state.json','sunshine.conf','pairing-secret','apps.json')
        Remove-PurgeLogs $target
        Remove-PurgePath $target -EmptyDirectory
    }
}
