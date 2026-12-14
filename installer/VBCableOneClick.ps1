# This helper runs inside Install.ps1 and uses its existing stand-in state.
function Get-CableDevices([switch]$All) {
    if ($isolatedBase) {
        $state = Read-StandinState
        if ($state.vbcableDevices) { $state.vbcableDevices | Where-Object { 'VBAudioVACWDM' -in $_.HardwareIds } }
        return
    }
    try {
        $pnpArgs = @{ Class = 'Media'; ErrorAction = 'Stop' }
        if (!$All) { $pnpArgs.PresentOnly = $true }
        $media = @(Get-PnpDevice @pnpArgs)
    } catch {
        if ($_.CategoryInfo.Category -eq 'ObjectNotFound' -or $_.FullyQualifiedErrorId -like 'CmdletizationQuery_NotFound*') { return }
        throw
    }
    $media | Where-Object {
        $hardware = Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_HardwareIds' -ErrorAction SilentlyContinue
        'VBAudioVACWDM' -in $hardware.Data
    }
}

function Get-CableFirstInstall($Device) {
    if ($isolatedBase) { return [string]$Device.FirstInstallDate }
    $property = Get-PnpDeviceProperty -InstanceId $Device.InstanceId -KeyName 'DEVPKEY_Device_FirstInstallDate' -ErrorAction SilentlyContinue
    $value = $property.Data
    if ($value -is [DateTime]) { return $value.ToUniversalTime().ToString('o') }
    if ($value -is [long] -or $value -is [ulong]) {
        try { return [DateTime]::FromFileTimeUtc([long]$value).ToString('o') } catch { return }
    }
    $date = [DateTimeOffset]::MinValue
    if ($value -is [string] -and $value -match '^\d{4}-\d{2}-\d{2}T' -and
        [DateTimeOffset]::TryParse($value, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$date)) { return $date.UtcDateTime.ToString('o') }
}

function Get-InteractiveAudioUser {
    # UAC with the same account keeps its SID and desktop session. An elevated
    # process running under another account cannot protect the desktop user's defaults.
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    if ($session -eq 0) { return }
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    foreach ($shell in Get-CimInstance Win32_Process -Filter "Name='explorer.exe' AND SessionId=$session") {
        $owner = Invoke-CimMethod -InputObject $shell -MethodName GetOwnerSid
        if ($owner.ReturnValue -eq 0 -and $owner.Sid -eq $sid) { return $sid }
    }
}

function Invoke-CableWithLock([scriptblock]$Operation, [string]$Target) {
    if ($isolatedBase) {
        & $Operation $Target
        return
    }
    $mutex = [Threading.Mutex]::new($false, 'Global\TabletDisplay-VBCable')
    $locked = $false
    try {
        try { $locked = $mutex.WaitOne(30000) }
        catch [Threading.AbandonedMutexException] { $locked = $true }
        if (!$locked) { throw 'Concurrent VB-CABLE operation（另一个 VB-CABLE 操作尚未结束）。' }
        & $Operation $Target
    } finally {
        if ($locked) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}


function Write-CableRecord([string]$Path, $Record) {
    Assert-RegularPath $Path
    $staged = "$Path.new"
    Assert-RegularPath $staged
    $Record | ConvertTo-Json -Depth 5 -Compress | Write-TabletText $staged
    if ([IO.File]::Exists($Path)) { [IO.File]::Replace($staged, $Path, [NullString]::Value) }
    else { [IO.File]::Move($staged, $Path) }
}

function Get-CablePackages {
    if ($isolatedBase) { (Read-StandinState).vbcablePackages | Where-Object { $_ }; return }
    Get-WindowsDriver -Online -ErrorAction Stop | Where-Object {
        [IO.Path]::GetFileName($_.OriginalFileName) -ieq 'vbMmeCable64_win10.inf' -and
        $_.Driver -match '^oem\d+\.inf$'
    } | ForEach-Object { $_.Driver }
}

function Get-CableEndpoints($Transaction, $Devices) {
    if ($Devices.Count -ne 1) { return }
    $installed = Get-CableFirstInstall $Devices[0]
    if (!$installed -or (!$isolatedBase -and
        [DateTimeOffset]::Parse($installed) -lt [DateTimeOffset]::Parse($Transaction.started))) { return }
    $endpoints = if ($isolatedBase) {
        foreach ($entry in (Read-StandinState).activeEndpoints) {
            [AudioDefaultEndpoints+Endpoint]::new($entry.Id, $entry.Flow, $entry.Adapter, $entry.Description)
        }
    } else { [AudioDefaultEndpoints]::ActiveEndpoints() }
    $endpoints | Where-Object {
        [AudioDefaultEndpoints]::IsCable($_) -and $_.Id -notin $Transaction.baselineEndpointIds
    }
}

function Restore-CableDefaults($Defaults, $CableEndpoints) {
    if ($isolatedBase) {
        $state = Read-StandinState
        for ($index = 0; $index -lt 6; $index++) {
            $flow = [int][Math]::Floor($index / 3)
            if ($CableEndpoints | Where-Object { $_.Flow -eq $flow -and $_.Id -eq $state.defaultAudioEndpoints[$index] }) {
                $state.defaultAudioEndpoints[$index] = $Defaults[$index]
            }
        }
        Write-StandinState $state
        return
    }
    [AudioDefaultEndpoints]::RestoreCableDefaults([string[]]$Defaults, [AudioDefaultEndpoints+Endpoint[]]$CableEndpoints)
}

function Get-CableBoot {
    if ($isolatedBase) { return [string](Read-StandinState).boot }
    return (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString('o')
}

function Add-StandinCable($State) {
    $State | Add-Member vbcableDevices @([pscustomobject]@{
        InstanceId = 'ROOT\MEDIA\0000'; HardwareIds = @('VBAudioVACWDM')
        FirstInstallDate = [DateTimeOffset]::UtcNow.ToString('o'); Status = 'OK'; DriverInf = 'oem45.inf'
    }) -Force
    $State | Add-Member vbcablePackages @('oem45.inf') -Force
    if (!$State.driverHashes) { $State | Add-Member driverHashes ([pscustomobject]@{}) -Force }
    $State.driverHashes | Add-Member 'oem45.inf' ('C'*64) -Force
    $adapter = 'VB-Audio Virtual Cable'
    $State | Add-Member activeEndpoints @(
        @{ Id = 'CableRender'; Flow = 0; Adapter = $adapter; Description = 'CABLE In 16 Ch' }
        @{ Id = 'CableSpeakers'; Flow = 0; Adapter = $adapter; Description = 'Speakers' }
        @{ Id = 'CableCapture'; Flow = 1; Adapter = $adapter; Description = 'CABLE Output' }
        @{ Id = 'OtherRender'; Flow = 0; Adapter = 'Unrelated Audio'; Description = 'CABLE Input' }
    ) -Force
    $State.defaultAudioEndpoints = @('CableRender','CableSpeakers','CableRender','CableCapture','CableCapture','CableCapture')
    if ($State.faultInjection.CableUnrelatedDefault) { $State.defaultAudioEndpoints[0] = 'OtherRender' }
    if ($State.faultInjection.CableUserChange) { $State.defaultAudioEndpoints[1] = 'User-changed' }
    Write-StandinState $State
}

function Invoke-CableVendor([string]$Vendor, [string]$Directory) {
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state.faultInjection.CableDelay -and !$state.faultInjection.CableNoDevice) { Add-StandinCable $state }
        return [int]$state.faultInjection.CableExit
    }
    $process = Start-Process -FilePath $Vendor -ArgumentList '-i','-h' -WorkingDirectory $Directory -PassThru
    try { $process.WaitForExit(); return $process.ExitCode }
    finally { $process.Dispose() }
}

function Wait-CablePoll([int]$Attempt) {
    if (!$isolatedBase) { Start-Sleep -Milliseconds 500; return }
    $state = Read-StandinState
    if ($Attempt + 1 -eq $state.faultInjection.CableDelay) { Add-StandinCable $state }
}

function Undo-CableInstall($Transaction) {
    $devices = @(Get-CableDevices)
    $packages = @(Get-CablePackages | Where-Object { $_ -notin $Transaction.packages })
    if ($devices.Count -gt 1 -or $packages.Count -gt 1) {
        throw 'Ambiguous VB-CABLE ownership（多个候选设备或驱动包，已保留现场）。'
    }
    foreach ($device in $devices) {
        $installed = Get-CableFirstInstall $device
        if (!$installed -or (!$isolatedBase -and [DateTimeOffset]::Parse($installed) -lt [DateTimeOffset]::Parse($Transaction.started))) {
            throw 'Unverified VB-CABLE ownership（无法验证待回滚的驱动归属）。'
        }
        if ($isolatedBase) {
            $state = Read-StandinState
            if ($state.faultInjection.CableRollbackFail) { throw 'Simulated driver removal failure' }
            $state.vbcableDevices = @()
            Write-StandinState $state
        } else {
            if ($device.InstanceId -notmatch '^[a-zA-Z0-9_&\\.-]+$') { throw 'Invalid VB-CABLE device ID（驱动设备标识无效）。' }
            & "$env:SystemRoot\System32\pnputil.exe" /remove-device $device.InstanceId | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "VB-CABLE removal exit $LASTEXITCODE（驱动设备清理失败）。" }
        }
    }
    foreach ($package in $packages) {
        if ($isolatedBase) {
            $state = Read-StandinState
            $state.vbcablePackages = @($state.vbcablePackages | Where-Object { $_ -ne $package })
            Write-StandinState $state
        } else {
            & "$env:SystemRoot\System32\pnputil.exe" /delete-driver $package | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "VB-CABLE package removal exit $LASTEXITCODE（驱动包清理失败）。" }
        }
    }
    if (@(Get-CableDevices).Count -or @(Get-CablePackages | Where-Object { $_ -notin $Transaction.packages }).Count) {
        throw 'VB-CABLE rollback not verified（无法复核驱动回滚）。'
    }
}

function Invoke-CableInstall([string]$Target) {
    try { Invoke-CableWithLock { param($path) Install-Cable $path } $Target }
    catch {
        Write-Warning "VB-CABLE transaction incomplete（虚拟声卡事务未完成，请以同一桌面账户重试）：$_"
        21
    }
}

function Get-CableJournal {
    $protectedRoot = if ($isolatedBase) { Join-Path $isolatedBase 'ProgramFiles' } else { $env:ProgramFiles }
    $directory = Join-Path $protectedRoot 'TabletDisplayAudioInstall'
    Assert-RegularPath $directory
    Join-Path $directory 'vb-cable-transaction.json'
}

function Remove-OwnedCable([string]$Target) {
    Invoke-CableWithLock {
        param($path)
        if (Test-Path -LiteralPath (Get-CableJournal)) {
            throw 'Pending VB-CABLE transaction（请用原桌面账户处理待恢复的虚拟声卡事务，再卸载）。'
        }
        Uninstall-Cable $path
    } $Target
}

function Get-ExistingCableResult($Receipt) {
    $devices = @(Get-CableDevices -All)
    if (!$devices.Count -and !(Test-Path -LiteralPath $Receipt)) { return }
    if ($devices.Count -eq 1 -and $devices[0].Status -eq 'OK' -and @(Get-CableDevices).Count -eq 1) {
        if (!(Test-Path -LiteralPath $Receipt)) { return 0 }
        $info = Get-TabletText $Receipt | ConvertFrom-Json
        if ($info.firstInstall -and $info.deviceId -eq $devices[0].InstanceId -and
            $info.firstInstall -eq (Get-CableFirstInstall $devices[0])) { return 0 }
    }
    Write-Warning 'TD_AUDIO_DEVICE（设备异常、数量不唯一或安装记录不匹配，请核对设备管理器）。'
    return 21
}

function Install-Cable([string]$Target) {
    if (!$isolatedBase -and ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64' -or
        [Environment]::OSVersion.Version.Build -lt 26100)) { return 0 }
    $receipt = Join-Path $Target 'vb-cable-device.json'
    $journal = Get-CableJournal
    Assert-RegularPath $receipt
    Assert-RegularPath $journal
    $hasJournal = Test-Path -LiteralPath $journal -PathType Leaf
    # No endpoint changes are needed for a device that is already present.
    if (!$hasJournal) {
        $existing = Get-ExistingCableResult $receipt
        if ($null -ne $existing) { return $existing }
    }
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state -or !$state.PSObject.Properties['defaultAudioEndpoints']) { return 0 }
        $audioUser = if ($state.audioUser) { $state.audioUser } else { 'standin' }
    } else {
        $audioUser = Get-InteractiveAudioUser
        if (!$audioUser) {
            Write-Warning '请使用同一桌面账户提权，才能保护该账户的默认音频设备。'
            if ($hasJournal) { return 21 }
            Write-Host 'TD_AUDIO_SKIP_ACCOUNT'
            return 12
        }
    }
    Add-Type -Path (Join-Path $PSScriptRoot 'AudioDefaultEndpoints.cs')
    $boot = Get-CableBoot
    if ($hasJournal) {
        $transaction = Get-TabletText $journal | ConvertFrom-Json
        if ($transaction.user -ne $audioUser -or $transaction.target -ne $Target -or
            @($transaction.defaults).Count -ne 6 -or $transaction.phase -notin 'Installing','Restart','Rollback') {
            throw 'VB-CABLE recovery requires original account and target（请使用原桌面账户和安装目标恢复虚拟声卡）。'
        }
        if ($transaction.phase -eq 'Restart' -and $transaction.boot -eq $boot) {
            Restore-CableDefaults $transaction.defaults @(Get-CableEndpoints $transaction @(Get-CableDevices))
            return 3010
        }
    } else {
        $existing = Get-ExistingCableResult $receipt
        if ($null -ne $existing) { return $existing }
        # Devices can briefly disappear while Windows starts audio services.
        for ($sampleIndex = 0; $sampleIndex -lt 3; $sampleIndex++) {
            $defaults = if ($isolatedBase) { $state.defaultAudioEndpoints } else { [AudioDefaultEndpoints]::Read() }
            if ($isolatedBase -or (@($defaults).Count -eq 6 -and !@($defaults | Where-Object { [string]::IsNullOrWhiteSpace($_) }).Count)) { break }
            Start-Sleep -Milliseconds 400
        }
        if (@($defaults).Count -ne 6 -or @($defaults | Where-Object { [string]::IsNullOrWhiteSpace($_) }).Count) {
            Write-Warning '存在无默认端点的音频角色，已跳过 VB-CABLE 自动安装以保留系统设置。'
            Write-Host 'TD_AUDIO_SKIP_DEFAULTS'
            return 12
        }
        $archive = Join-Path $PSScriptRoot 'VBCABLE_Driver_Pack45.zip'
        $temp = Join-Path $PSScriptRoot ('vb-cable-' + [guid]::NewGuid().ToString('N'))
        try {
            if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne
                'B950E39F01AF1D04EA623C8F6D8EB9B6EA5C477C637295FABF20631C85116BFB' -or
                ($isolatedBase -and $state.faultInjection.CableBadSignature)) {
                throw 'VB-CABLE payload verification failed（虚拟声卡载荷验证失败）。'
            }
            $vendor = Join-Path $temp 'VBCABLE_Setup_x64.exe'
            if (!$isolatedBase) {
                Add-Type -AssemblyName System.IO.Compression.FileSystem
                [IO.Compression.ZipFile]::ExtractToDirectory($archive, $temp)
                foreach ($component in $vendor,(Join-Path $temp 'vbaudio_cable64_win10.cat')) {
                    if ((Get-AuthenticodeSignature -LiteralPath $component).Status -ne 'Valid') {
                        throw 'Invalid VB-CABLE signature（VB-CABLE 供应商签名校验失败）。'
                    }
                }
            }
            if (@(Get-CableDevices -All).Count) { return 21 }
            $transaction = [pscustomobject]@{ user = $audioUser; target = $Target; boot = $boot
                started = [DateTimeOffset]::UtcNow.AddSeconds(-1).ToString('o'); phase = 'Installing'
                infHash = $(if ($isolatedBase) { 'C'*64 } else { (Get-FileHash -LiteralPath (Join-Path $temp 'vbMmeCable64_win10.inf')).Hash })
                defaults = @($defaults); packages = @(Get-CablePackages)
                baselineEndpointIds = @(if (!$isolatedBase) { [AudioDefaultEndpoints]::ActiveEndpoints() | ForEach-Object Id }) }
            $null = New-Item -ItemType Directory -Path (Split-Path -Parent $journal) -Force
            Write-CableRecord $journal $transaction
            $vendorCode = Invoke-CableVendor $vendor $temp
            Write-Host "VB-CABLE vendor exit: $vendorCode"
            if ($vendorCode -in 3010,1641) { $transaction.phase = 'Restart' }
            elseif ($vendorCode -ne 0) { $transaction.phase = 'Rollback' }
            Write-CableRecord $journal $transaction
            if ($transaction.phase -eq 'Restart') {
                Restore-CableDefaults $transaction.defaults @(Get-CableEndpoints $transaction @(Get-CableDevices))
                return 3010
            }
        } catch {
            Write-Warning "$_"
            if (!(Test-Path -LiteralPath $journal)) { return 20 }
            if ($transaction.phase -eq 'Restart') { throw }
            $transaction.phase = 'Rollback'
            Write-CableRecord $journal $transaction
        }
    }

    $stable = 0
    $previousSample = $null
    if ($transaction.phase -ne 'Rollback') {
        try {
            for ($attempt = 0; $attempt -lt 40; $attempt++) {
                $devices = @(Get-CableDevices)
                $endpoints = @(Get-CableEndpoints $transaction $devices)
                Restore-CableDefaults $transaction.defaults $endpoints
                $firstInstall = if ($devices.Count -eq 1) { Get-CableFirstInstall $devices[0] }
                if ($devices.Count -eq 1 -and $devices[0].Status -eq 'OK' -and
                    @($endpoints | Where-Object Flow -eq 0).Count -gt 0 -and
                    @($endpoints | Where-Object Flow -eq 1).Count -gt 0) {
                    $sample = $devices[0].InstanceId, $firstInstall, (@($endpoints | ForEach-Object Id | Sort-Object) -join '|') -join '|'
                    if ($sample -ne $previousSample) {
                        $stable = 0
                        $previousSample = $sample
                        foreach ($endpoint in $endpoints) {
                            Write-Host "VB-CABLE endpoint: flow=$($endpoint.Flow) id=$($endpoint.Id) adapter=$($endpoint.Adapter) description=$($endpoint.Description)"
                        }
                    }
                    $stable++
                    if ($stable -ge 5) {
                        Write-CableRecord $receipt @{ deviceId = $devices[0].InstanceId; firstInstall = $firstInstall }
                        if ($transaction.infHash -and $firstInstall -and [DateTimeOffset]::Parse($firstInstall) -ge [DateTimeOffset]::Parse($transaction.started)) {
                            Save-DriverOwnership cable $devices[0] @(Get-CablePackages | Where-Object { $_ -notin $transaction.packages }) $transaction.infHash
                        }
                        $rec = Read-CleanupRecord
                        if ($rec) {
                            Save-InstalledFile $rec cableReceiptHash $receipt
                            Write-CleanupRecord $rec
                        }
                        Remove-Item -LiteralPath $journal -Force
                        Add-StandinHistory 'VBCable-SixDefaultsVerified'
                        return 0
                    }
                } else { $stable = 0 }
                Wait-CablePoll $attempt
            }
        } catch {
            if (Test-Path -LiteralPath $receipt) { throw }
            Write-Warning "$_"
        }
    }
    $transaction.phase = 'Rollback'
    Write-CableRecord $journal $transaction
    $seenEndpoints = @()
    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        $seenEndpoints = @($seenEndpoints + @(Get-CableEndpoints $transaction @(Get-CableDevices)) | Sort-Object Flow,Id -Unique)
        try { Restore-CableDefaults $transaction.defaults $seenEndpoints }
        catch { Write-Warning "$_" }
        Wait-CablePoll $attempt
    }
    Undo-CableInstall $transaction
    Restore-CableDefaults $transaction.defaults $seenEndpoints
    Remove-Item -LiteralPath $journal -Force
    Write-Warning 'VB-CABLE 安装未完成，已清理本次驱动变更。'
    return 20
}

function Uninstall-Cable([string]$Target) {
    $receipt = Join-Path $Target 'vb-cable-device.json'
    Assert-RegularPath $receipt
    if (!(Test-Path -LiteralPath $receipt -PathType Leaf)) { return }
    $rec = Read-CleanupRecord
    if (!$rec.cable -or !$rec.cableReceiptHash -or (Get-FileHash -LiteralPath $receipt).Hash -ne $rec.cableReceiptHash) {
        $script:cleanupRemainders.Add('VB-CABLE 设备或收据缺少可核实的安装证据')
        return
    }
    Remove-PurgeDriver cable $rec
    if (!$rec.cable) { Remove-VerifiedFile $receipt $rec.cableReceiptHash }
}
