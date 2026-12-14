$script:cleanupKey = 'HKLM:\Software\TabletDisplayCleanupV1'
$script:cleanupRemainders = [Collections.Generic.List[string]]::new()

$ownershipModule = Join-Path $PSScriptRoot 'app\AddonOwnership.ps1'
if (!(Test-Path $ownershipModule)) { $ownershipModule = Join-Path $PSScriptRoot 'AddonOwnership.ps1' }
. $ownershipModule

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
        schema = 1; settingsHash = $null; settingsCanonicalHash = $null; freshApp = $FreshApp; freshLogs = $FreshLogs; localUser = $user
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

function Get-MttDevices([switch]$PresentOnly) {
    if ($isolatedBase) {
        $devices = @((Read-StandinState).displayDevices | Where-Object { $_ })
        if ($PresentOnly) {
            return @($devices | Where-Object { !($_.PSObject.Properties['Present'] -and $null -ne $_.Present -and !$_.Present) })
        }
        return $devices
    }
    $pnpArgs = @{ Class = 'Display'; ErrorAction = 'Stop' }
    if ($PresentOnly) { $pnpArgs.PresentOnly = $true }
    try { $devices = @(Get-PnpDevice @pnpArgs) }
    catch {
        if ($_.CategoryInfo.Category -eq 'ObjectNotFound') { return }
        throw
    }
    $devices | Where-Object {
        $ids = Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_HardwareIds' -ErrorAction SilentlyContinue
        $ids.Data -contains 'Root\MttVDD'
    }
}

function Test-ExclusiveInf([string]$Package,[string]$Instance) {
    if ($isolatedBase) {
        $state = Read-StandinState
        $all = @($state.displayDevices) + @($state.vbcableDevices) + @($state.otherDevices)
        $users = @($all | Where-Object { $_ -and $_.DriverInf -eq $Package } | ForEach-Object InstanceId)
    } else {
        # Include absent devices and other classes. A failed enumeration must abort removal.
        for ($attempt = 0; $attempt -lt 3; $attempt++) {
            $all = @(Get-PnpDevice -ErrorAction Stop | ForEach-Object InstanceId)
            if (!$all.Count) { return $false }
            $bindings = @(
                for ($offset = 0; $offset -lt $all.Count; $offset += 50) {
                    $end = [Math]::Min($offset + 49, $all.Count - 1)
                    $chunk = $all[$offset..$end]
                    Get-PnpDeviceProperty -InstanceId $chunk -KeyName 'DEVPKEY_Device_DriverInfPath' -ErrorAction Stop
                }
            )
            if ($bindings.Count -eq $all.Count) { break }
            if ($attempt -lt 2) { Start-Sleep -Milliseconds 250 }
        }
        if ($bindings.Count -ne $all.Count) { return $false }
        $users = @($bindings | Where-Object Data -eq $Package | ForEach-Object InstanceId)
    }
    if (!$Instance) { return !$users.Count }
    return $users.Count -eq 1 -and $users[0] -eq $Instance
}

function Save-DriverOwnership([string]$Kind, $Device, [string[]]$NewPackages, [string]$SourceHash) {
    $record = Read-CleanupRecord
    if (!$record -or !$Device) { return }
    $installed = Get-CableFirstInstall $Device
    $package = Get-DeviceInf $Device
    if (!$installed -or $SourceHash -notmatch '\A[a-f0-9]{64}\z' -or $NewPackages.Count -ne 1 -or
        !$package -or $package -notin $NewPackages -or (Get-DriverInfHash $package) -ne $SourceHash -or
        !(Test-ExclusiveInf $package $Device.InstanceId)) { return }
    $record.$Kind = [pscustomobject]@{ deviceId = $Device.InstanceId; firstInstall = $installed; package = $package; hash = $SourceHash; evidence = 'new-exclusive-v2' }
    Write-CleanupRecord $record
}

function Resolve-DisplayInstall {
    $record = Read-CleanupRecord
    $pending = $record.pendingDisplay
    if (!$pending) { return }
    if ($record.restartBoot -and $record.restartBoot -eq (Get-CableBoot)) { exit 3010 }
    $infHash = (Get-FileHash -LiteralPath (Join-Path $driver 'MttVDD.inf')).Hash
    if ($pending.hash -ne $infHash) { throw 'TD_MTT_SOURCE（请使用原安装包恢复显示驱动事务）。' }
    for ($poll=0; $poll -lt 20; $poll++) {
        if ($isolatedBase -and $poll -lt (Read-StandinState).faultInjection.MttDelay) { continue }
        $created = Get-MttDevices | Where-Object InstanceId -eq $pending.id | Select-Object -First 1
        if ($created -and (Get-CableFirstInstall $created) -and (Get-DeviceInf $created)) {
            $added = @(Get-MttPackages | Where-Object { $_ -notin $pending.before })
            if ($added.Count -or (Get-DeviceInf $created) -in $pending.before) {
                if ([DateTimeOffset]::Parse((Get-CableFirstInstall $created)) -ge [DateTimeOffset]::Parse($pending.started)) {
                    Save-DriverOwnership display $created $added $infHash
                }
                $record = Read-CleanupRecord
                $record.pendingDisplay = $null
                $record.restartBoot = $null
                Write-CleanupRecord $record
                if (!$record.display) { Write-Warning 'TD_RETAINED:无法证明显示设备及包独占，卸载时将保留。' }
                return
            }
        }
        if (!$isolatedBase) { Start-Sleep -Milliseconds 500 }
    }
    throw 'TD_MTT_ENUMERATION（显示设备尚未完成枚举，已保存安装记录，请稍后重试）。'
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
    if ($owned.evidence -ne 'new-exclusive-v2' -or !$owned.package -or !$owned.firstInstall -or (!$isDisplay -and $owned.deviceId -notmatch '^ROOT\\MEDIA\\[0-9]+$') -or
        ($owned.package -and ($owned.package -notmatch '^oem\d+\.inf$' -or $owned.hash -notmatch '^[a-f0-9]{64}$')) -or
        ($device -and $owned.package -and (Get-DeviceInf $device) -ne $owned.package) -or
        $owned.deviceId -notmatch '^[A-Z0-9_&\\.\-]+$' -or ($isDisplay -and $owned.deviceId -notlike 'ROOT\MTTVDD\*') -or
        ($device -and (Get-CableFirstInstall $device) -ne $owned.firstInstall)) {
        $script:cleanupRemainders.Add("$label 设备身份已变化，请在设备管理器核对")
        return
    }
    $currentHash = Get-DriverInfHash $owned.package
    $packages = @(if ($isDisplay) { Get-MttPackages } else { Get-CablePackages })
    if (($device -or $currentHash) -and ($currentHash -ne $owned.hash -or $owned.package -notin $packages -or
        !(Test-ExclusiveInf $owned.package $device.InstanceId))) {
        $script:cleanupRemainders.Add("$label 驱动包共用或已变化")
        return
    }
    if ($device) {
        $latest = @(if ($isDisplay) { Get-MttDevices } else { Get-CableDevices -All }) | Where-Object InstanceId -eq $owned.deviceId
        if (!$latest -or (Get-CableFirstInstall $latest) -ne $owned.firstInstall -or
            (Get-DeviceInf $latest) -ne $owned.package -or (Get-DriverInfHash $owned.package) -ne $owned.hash -or
            !(Test-ExclusiveInf $owned.package $owned.deviceId)) {
            $script:cleanupRemainders.Add("$label 删除前复验失败")
            return
        }
        Invoke-PurgeDriverCommand '/remove-device' $owned.deviceId $Record $Kind
        $stillPresent = @(if ($isDisplay) { Get-MttDevices } else { Get-CableDevices -All }) | Where-Object InstanceId -EQ $owned.deviceId
        if ($stillPresent) { throw 'TD_CLEANUP_DRIVER（设备仍存在，请重启 Windows 后重试彻底卸载）。' }
    }
    if ($owned.package) {
        $hash = Get-DriverInfHash $owned.package
        if ($hash -and ($hash -ne $owned.hash -or !(Test-ExclusiveInf $owned.package ''))) {
            $script:cleanupRemainders.Add("$label 驱动包身份已变化，请在设备管理器核对")
            return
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

function Test-PathAlive([string]$Path) {
    try {
        return [bool](Test-Path -LiteralPath $Path -ErrorAction Stop)
    } catch {
        $base = $_.Exception.GetBaseException()
        if ($_.Exception -is [UnauthorizedAccessException] -or $base -is [UnauthorizedAccessException]) {
            # Directory marked DELETE_PENDING while Explorer still holds a read/watch handle;
            # Windows deletes it automatically once the handle closes.
            return $false
        }
        throw
    }
}

function Remove-PurgePath([string]$Path, [switch]$EmptyDirectory, [switch]$TolerateInUse) {
    if ($EmptyDirectory) {
        if (![TabletDisplayCleanupPath]::Check($Path, $true, $false)) { return }
        if (Get-ChildItem -LiteralPath $Path -Force | Select-Object -First 1) { return }
        try {
            $null = [TabletDisplayCleanupPath]::Check($Path, $true, $true)
        } catch {
            $base = $_.Exception.GetBaseException()
            if ($TolerateInUse -and $base -is [ComponentModel.Win32Exception] -and $base.NativeErrorCode -in 5, 32, 33) { return }
            throw
        }
        return
    }
    $null = [TabletDisplayCleanupPath]::Check($Path, $false, $true)
}

function Save-InstalledFile($Record,[string]$Name,[string]$Path) {
    if ([IO.File]::Exists($Path)) {
        $Record | Add-Member $Name (Get-FileHash -LiteralPath $Path).Hash -Force
    }
}

function Save-AppInventory([bool]$Fresh) {
    $rec = Read-CleanupRecord
    if (!$rec) { return }
    if ($Fresh) {
        Save-InstalledFile $rec secretHash (Join-Path $app 'pairing-secret')
        Save-InstalledFile $rec appsHash (Join-Path $productRoot 'config\apps.json')
        Save-InstalledFile $rec configHash (Join-Path $productRoot 'config\sunshine.conf')
    }
    Save-InstalledFile $rec toolHash (Join-Path $PSScriptRoot 'VirtualAdapterTask.exe')
    Save-InstalledFile $rec profileHash (Join-Path $app 'managed.json')
    if ($InstallerSource) { Save-InstalledFile $rec setupHash $InstallerSource }
    Write-CleanupRecord $rec
}

function Remove-VerifiedFile([string]$Path,[string]$Digest) {
    if (!(Test-Path -LiteralPath $Path)) { return }
    if ($Digest -notmatch '\A[a-f0-9]{64}\z' -or (Test-Path -LiteralPath $Path -PathType Container) -or
        ![TabletDisplayCleanupPath]::Check($Path,$false,$true,$Digest)) {
        $script:cleanupRemainders.Add("无可信散列或内容已变化 $Path")
    }
}

function Remove-PurgeRuntimeFile([string]$Path) {
    if (!(Test-Path -LiteralPath $Path)) { return }
    if (Test-Path -LiteralPath $Path -PathType Container) {
        $script:cleanupRemainders.Add("预期文件实为目录 $Path")
        return
    }
    if (![TabletDisplayCleanupPath]::Check($Path, $false, $true)) {
        $script:cleanupRemainders.Add("无法安全清理运行态文件 $Path")
    }
}

function Remove-PurgeRuntimeFiles([string]$Root, [string[]]$Names) {
    if (![TabletDisplayCleanupPath]::Check($Root, $true, $false)) { return }
    foreach ($name in $Names) { Remove-PurgeRuntimeFile (Join-Path $Root $name) }
}

function Remove-PurgeLogs([string]$Root) {
    if (![TabletDisplayCleanupPath]::Check($Root, $true, $false)) { return }
    foreach ($entry in Get-ChildItem -LiteralPath $Root -Force) {
        if ($entry.Name -match '^(?:sunshine(?:-install)?|service|reconnect|installer-status)\.log(?:\.\d+|\.previous)?$') {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'TD_CLEANUP_PATH（检测到目录联接或链接，已停止）。'
            }
            Remove-PurgeRuntimeFile $entry.FullName
        }
    }
}

function Remove-PurgeCredentials([string]$CredentialsDir) {
    if (![TabletDisplayCleanupPath]::Check($CredentialsDir, $true, $false)) { return }
    Remove-PurgeRuntimeFiles $CredentialsDir @('cacert.pem','cakey.pem','http-state.json','sunshine_state.json')
    Remove-PurgePath $CredentialsDir -EmptyDirectory
}

function Remove-SecondaryData([string]$Root) {
    if (![TabletDisplayCleanupPath]::Check($Root, $true, $false)) { return }
    $capture = Join-Path $Root 'audio-capture'
    $targets = @($Root)
    if (Test-Path -LiteralPath $capture) {
        if ([TabletDisplayCleanupPath]::Check($capture, $true, $false)) {
            $targets += $capture
            foreach ($dir in Get-ChildItem -LiteralPath $capture -Directory -Force) {
                if ($dir.Name -match '^primary-identity-[a-f0-9]{32}$') {
                    if ([TabletDisplayCleanupPath]::Check($dir.FullName, $true, $false)) { $targets += $dir.FullName }
                }
            }
        }
    }
    Remove-PurgeRuntimeFiles $Root @('runtime.json','capture-target.json')
    foreach ($target in ($targets | Sort-Object Length -Descending)) {
        Remove-PurgeRuntimeFiles $target @('certificate.pem','certificate-key.pem','state.json','sunshine.conf','pairing-secret','apps.json')
        Remove-PurgeLogs $target
        Remove-PurgePath $target -EmptyDirectory
    }
}

function Remove-PurgeLocalData([string]$LocalDir) {
    if (![TabletDisplayCleanupPath]::Check($LocalDir, $true, $false)) { return }
    Remove-PurgeRuntimeFiles $LocalDir @(
        'audio-follow.json','mic-addon-settings.json','mic-tls-identity.dpapi',
        'primary-target','existing-pairing-access','device-names.json',
        'device-slots.json','mic-return.log','reconnect.log'
    )
    foreach ($entry in Get-ChildItem -LiteralPath $LocalDir -File -Force) {
        if ($entry.Name -match '^panel-(?:key|heartbeat)-\d+$' -and
            !($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-PurgeRuntimeFile $entry.FullName
        }
    }
    Remove-SecondaryData (Join-Path $LocalDir 'second-display')
    Remove-PurgePath $LocalDir -EmptyDirectory
}

function Get-VddSettingsHash([byte[]]$Bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($Bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
}

function Get-VddSettingsCanonicalHash([byte[]]$Bytes) {
    $utf8 = [Text.UTF8Encoding]::new($false, $true)
    try { $xml = $utf8.GetString($Bytes) }
    catch [Text.DecoderFallbackException] { return }

    # Preserve every byte outside the generated declaration and monitor count.
    $declaration = '\A(\uFEFF?)<\?xml version=([''"])1\.0\2 encoding=([''"])(?i:utf-8)\3\?>(?=\r?\n)'
    if ($xml -cnotmatch $declaration) { return }
    $xml = [regex]::Replace($xml, $declaration, '$1<?xml version="1.0" encoding="UTF-8"?>')
    $count = '\A(\uFEFF?<\?xml version="1\.0" encoding="UTF-8"\?>\r?\n<vdd_settings>\s*<monitors>\s*<count>)[0-9]+(</count>\s*</monitors>)'
    if ($xml -cnotmatch $count) { return }
    $xml = [regex]::Replace($xml, $count, '$1*$2')
    return Get-VddSettingsHash ($utf8.GetBytes($xml))
}

function Invoke-AppPurge {
    $emitProgress = {
        param([int]$Pct, [string]$Msg)
        if (Get-Command Write-SetupProgress -ErrorAction SilentlyContinue) { Write-SetupProgress $Pct $Msg }
    }
    & $emitProgress 5 '正在校验安装目录与卸载权限…'
    if (!('TabletDisplayCleanupPath' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'CleanupPath.cs') }
    $record = Read-CleanupRecord
    $hadRecord = [bool]$record
    if ($record.restartBoot -and $record.restartBoot -eq (Get-CableBoot)) { return 3010 }
    if ($record.pendingDisplay) { Resolve-DisplayInstall; $record = Read-CleanupRecord }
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
    $registered = if (Get-Command Test-OwnedUninstallRegistration -ErrorAction SilentlyContinue) {
        Test-OwnedUninstallRegistration $registration $app
    } else {
        $registration.InstallLocation -eq $app -and $registration.UninstallString -eq ('"{0}" --uninstall' -f $setupPath)
    }
    $known = $record -or $serviceOwned -or $registered
    $trustedRuntimePurge = $hadRecord -or $serviceOwned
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
        & $emitProgress 15 '正在停止后台串流服务与控制台进程…'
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
        if (!$isolatedBase) { Start-Sleep -Milliseconds 300 }
        & $emitProgress 30 '正在移除可选插件、防火墙规则与计划任务…'
        Set-ProductFirewallRules (Get-ProductPortNumbers 48989) -Remove
        Remove-PurgeIntegrations
        & $emitProgress 45 '正在清理程序文件与运行态配置…'
        if ($appExists) { Remove-PurgeAppFiles -TrustedRuntime:$trustedRuntimePurge }
        & $emitProgress 60 '正在清理当前用户缓存、日志与配对数据…'
        if ($user -and (!$record.localUser -or $user -eq $record.localUser)) {
            if ($trustedRuntimePurge) {
                Remove-PurgeLocalData $local
                Remove-PurgeDownloads
            }
            if (Test-Path -LiteralPath $local) { $script:cleanupRemainders.Add('当前用户的 TabletDisplay 目录中无法识别的文件') }
        } else { $script:cleanupRemainders.Add('原桌面账户的配对、缓存和下载暂存；请登录原账户后重试') }
        if ($trustedRuntimePurge) { Remove-PurgeLogs $logs }
        Remove-PurgePath $logs -EmptyDirectory
        if (Test-Path -LiteralPath $logs) { $script:cleanupRemainders.Add('ProgramData\TabletDisplay 中无法识别的文件') }
        # Run driver removal before removing the last entry point. Preserve drivers while a legacy host may use them.
        & $emitProgress 75 '正在卸载本软件独占安装的虚拟声卡与虚拟显示驱动…'
        if (!$legacy) {
            Invoke-CableWithLock {
                param($ignored)
                Remove-PurgeDriver 'cable' $record
            } $app
            Remove-PurgeDriver 'display' $record
        } else { $script:cleanupRemainders.Add('虚拟显示和音频驱动；现有 Sunshine 可能仍在使用') }
        & $emitProgress 90 '正在清理系统卸载注册表与安装目录…'
        $setup = Join-Path $app 'TabletDisplay-Setup.exe'
        if ((Get-Command Test-OwnedUninstallRegistration -ErrorAction SilentlyContinue) -and (Test-OwnedUninstallRegistration $registration $app)) {
            Remove-AppUninstallRegistration
            if ((Get-AppUninstallRegistration).InstallLocation -eq $app) { throw 'TD_CLEANUP_REGISTRY（卸载注册表仍存在）。' }
        } elseif ($registration.InstallLocation -eq $app -and $registration.UninstallString -eq ('"{0}" --uninstall' -f $setup)) {
            Remove-AppUninstallRegistration
            if ((Get-AppUninstallRegistration).InstallLocation -eq $app) { throw 'TD_CLEANUP_REGISTRY（卸载注册表仍存在）。' }
        } elseif ($registration) { $script:cleanupRemainders.Add('卸载注册表中的未知或旧版条目') }
        Remove-VerifiedFile $setup $record.setupHash
        Remove-PurgePath $app -EmptyDirectory -TolerateInUse
        if (Test-PathAlive $app) {
            if (!(Get-ChildItem -LiteralPath $app -Force -ErrorAction SilentlyContinue | Select-Object -First 1)) {
                $script:cleanupRemainders.Add("安装目录 $app 已清空但正被资源管理器等窗口占用，关闭该目录窗口后即可删除")
            } else {
                $script:cleanupRemainders.Add("$app 中的未知文件或迁移备份")
            }
        }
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
    if ($record.settingsHash -and !$legacy -and !@(Get-MttDevices).Count -and !@(Get-MttPackages).Count) {
        if ([TabletDisplayCleanupPath]::Check($driverConfig,$false,$false)) {
            $bytes = [IO.File]::ReadAllBytes($driverConfig)
            $currentHash = Get-VddSettingsHash $bytes
            if ($currentHash -eq $record.settingsHash) {
                Remove-VerifiedFile $driverConfig $record.settingsHash
            } else {
                $canonical = $record.settingsCanonicalHash
                if (!$canonical) {
                    $reference = Join-Path $driver 'vdd_settings.xml'
                    if ([TabletDisplayCleanupPath]::Check($reference,$false,$false)) {
                        $referenceBytes = [IO.File]::ReadAllBytes($reference)
                        $referenceMatches = (Get-VddSettingsHash $referenceBytes) -eq $record.settingsHash
                        if (!$referenceMatches) {
                            $refUtf8 = [Text.UTF8Encoding]::new($false)
                            $refText = $refUtf8.GetString($referenceBytes)
                            $refCount2 = [regex]::Replace($refText, '(<monitors>\s*<count>)[0-9]+(</count>\s*</monitors>)', '${1}2${2}', 1)
                            $referenceMatches = (Get-VddSettingsHash ($refUtf8.GetBytes($refCount2))) -eq $record.settingsHash
                        }
                        if ($referenceMatches) {
                            $canonical = Get-VddSettingsCanonicalHash $referenceBytes
                        }
                    }
                }
                if ($canonical -and (Get-VddSettingsCanonicalHash $bytes) -eq $canonical) {
                    Remove-VerifiedFile $driverConfig $currentHash
                }
            }
        }
        if (!(Test-Path -LiteralPath $driverConfig)) {
            $record.settingsHash = $null
            $record | Add-Member -NotePropertyName settingsCanonicalHash -NotePropertyValue $null -Force
            Write-CleanupRecord $record
            Remove-PurgePath (Split-Path $driverConfig) -EmptyDirectory
        }
    }
    if (Test-Path -LiteralPath $driverConfig) { $script:cleanupRemainders.Add('系统卷 VirtualDisplayDriver 设置；该目录可能由其他程序使用') }
    if ($script:cleanupRemainders.Count) {
        if ($record -and !$record.display -and !$record.cable -and !$record.settingsHash -and
            !(Test-PathAlive $app) -and $user -and $user -eq $record.localUser) {
            Clear-CleanupRecord
        } elseif ($record) { $script:cleanupRemainders.Add('管理员归属记录（供重试使用）') }
        foreach ($entry in ($script:cleanupRemainders | Select-Object -Unique)) { Write-Host "TD_RETAINED:$entry" }
        Write-Host "TD_RETAINED:$manual"
        return 13
    }
    if ($record) { Clear-CleanupRecord }
    & $emitProgress 100 '彻底卸载已完成'
    return 0
}

function Assert-PurgeTree([string]$Root) {
    if (![TabletDisplayCleanupPath]::Check($Root,$true,$false)) { return }
    foreach ($entry in Get-ChildItem -LiteralPath $Root -Force) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'TD_CLEANUP_PATH（检测到目录联接或链接，已停止）。' }
        if (!$entry.PSIsContainer) { $null = [TabletDisplayCleanupPath]::Check($entry.FullName,$false,$false) }
        Assert-CleanupWriterAcl $entry.FullName
        if ($entry.PSIsContainer) { Assert-PurgeTree $entry.FullName }
    }
}

function Remove-PurgeDownloads {
    $temp = if ($isolatedBase) { Join-Path $isolatedBase 'Temp' } else { [IO.Path]::GetTempPath().TrimEnd('\') }
    if (![TabletDisplayCleanupPath]::Check($temp,$true,$false)) { return }
    foreach ($dir in Get-ChildItem -LiteralPath $temp -Directory -Force -Filter 'TabletDisplay-*') {
        if ($dir.Name -notmatch '^TabletDisplay-(Update|Camera|MicAddon)-[a-f0-9]{32}$') { continue }
        if (![TabletDisplayCleanupPath]::Check($dir.FullName,$true,$false)) { continue }
        $names = switch ($Matches[1]) {
            Update { @('TabletDisplay-Setup.exe','TabletDisplay-Setup-win-x64.exe','SHA256SUMS.txt') }
            Camera { @('TabletDisplay-VirtualCamera-win-x64.zip') }
            MicAddon { @('TabletDisplay-VirtualMic-win-x64.zip') }
        }
        Remove-PurgeRuntimeFiles $dir.FullName $names
        Remove-PurgePath $dir.FullName -EmptyDirectory
        if (Test-Path -LiteralPath $dir.FullName) { $script:cleanupRemainders.Add('临时下载目录中的未知文件') }
    }
}

function Remove-PurgeAppFiles([switch]$TrustedRuntime) {
    $source = Join-Path $PSScriptRoot 'app'
    $rec = Read-CleanupRecord
    foreach ($file in Get-ChildItem -LiteralPath $source -File -Force) {
        Remove-VerifiedFile (Join-Path $app $file.Name) (Get-FileHash -LiteralPath $file.FullName).Hash
    }
    if ($Purge -and $TrustedRuntime) {
        Remove-PurgeRuntimeFiles $app @(
            'managed.json','pairing-secret','vb-cable-device.json','existing-sunshine.json',
            'device-names.json','audio-follow.json','device-slots.json',
            'virtual-camera-addon.lock','virtual-mic-addon.lock'
        )
    } else {
        Remove-VerifiedFile (Join-Path $app 'managed.json') $rec.profileHash
    }
    Remove-VerifiedFile (Join-Path $app 'VirtualAdapterTask.exe') $rec.toolHash
    if ($Purge) {
        $config = Join-Path $productRoot 'config'
        if ($TrustedRuntime) {
            Remove-PurgeRuntimeFiles $config @('sunshine.conf','sunshine_state.json','apps.json')
            Remove-PurgeLogs $config
            Remove-PurgeCredentials (Join-Path $config 'credentials')
        } else {
            Remove-VerifiedFile (Join-Path $app 'pairing-secret') $rec.secretHash
            Remove-VerifiedFile (Join-Path $app 'vb-cable-device.json') $rec.cableReceiptHash
            Remove-VerifiedFile (Join-Path $config 'sunshine.conf') $rec.configHash
            Remove-VerifiedFile (Join-Path $config 'apps.json') $rec.appsHash
            if ($rec.freshApp) { Remove-PurgePath (Join-Path $config 'credentials') -EmptyDirectory }
        }
        Remove-PurgePath $config -EmptyDirectory
    }
    $hostSource = Join-Path $source 'live-audio-host'
    foreach ($entry in (Get-CapturePayload $source | Sort-Object { $_.FullName.Length } -Descending)) {
        $target = Join-Path $productRoot $entry.FullName.Substring($hostSource.Length + 1)
        if ($entry.PSIsContainer) { Remove-PurgePath $target -EmptyDirectory }
        else { Remove-VerifiedFile $target (Get-FileHash -LiteralPath $entry.FullName).Hash }
    }
    Remove-PurgePath $productRoot -EmptyDirectory
}

function Assert-PrototypeUpdateTarget {
    if ((Get-ProductService) -or (Get-AppUninstallRegistration)) {
        throw 'TD_UPDATE_CONFLICT（另有受管安装，请分别核对两个安装目录）。'
    }
    if (Test-Path -LiteralPath $app) {
        $items = @(Get-ChildItem -LiteralPath $app -Force)
        if ($items.Count -ne 1 -or $items[0].Name -ne 'VirtualAdapterTask.exe' -or $items[0].PSIsContainer -or
            ($items[0].Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'TD_UPDATE_CONFLICT（存在其他安装或未知文件，已停止）。'
        }
    }
    throw 'TD_UPDATE_PROTOTYPE（旧原型请退出控制台，用普通用户运行新版随附的 Update-Prototype.ps1。请勿提权或修改目录权限）。'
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
    try { return [bool](Confirm-AddonInventory $app $Name) }
    catch { $script:cleanupRemainders.Add("$Name 插件无法核实，保留文件和注册信息。$_"); return $false }
}
