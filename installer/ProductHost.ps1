function Get-ProductService {
    if ($isolatedBase) { return (Read-StandinState).productService }
    Get-CimInstance Win32_Service -Filter "Name='$script:ProductServiceName'"
}

function Set-ProductServiceState([ValidateSet('Create','Start','Stop','Delete')][string]$Action) {
    $current = Get-ProductService
    if ($current -and (Get-ServiceExecutablePath $current.PathName) -ne $productServiceExe) {
        throw '产品服务名称已被其他程序占用。'
    }
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state) { $state = [pscustomobject]@{} }
        if ($Action -eq 'Start' -and $state.faultInjection.ProductStartFail) { throw '模拟产品串流服务启动失败。' }
        $value = switch ($Action) {
            Create { [pscustomobject]@{ Name=$script:ProductServiceName; PathName=('"'+$productServiceExe+'"'); State='Stopped' } }
            Start { $current.State = 'Running'; $current }
            Stop { if ($current) { $current.State = 'Stopped'; $current } }
            Delete { $null }
        }
        $state | Add-Member productService $value -Force -MemberType NoteProperty
        Write-StandinState $state
        Add-StandinHistory ('{0}:{1}' -f $Action,$script:ProductServiceName)
        return
    }
    switch ($Action) {
        Create {
            if (!$current) {
                $parameters = @{ Name=$script:ProductServiceName; BinaryPathName=('"'+$productServiceExe+'"'); StartupType='Automatic'
                    DisplayName='屏幕扩展串流服务'; Description='运行屏幕扩展专属串流宿主。' }
                $null = New-Service @parameters
                $null = Invoke-Installer "$env:SystemRoot\System32\sc.exe" "failure $script:ProductServiceName reset= 86400 actions= restart/5000/restart/15000/none/0"
            }
        }
        Start { Start-Service -Name $script:ProductServiceName }
        Stop { if ($current -and $current.State -ne 'Stopped') { Stop-Service -Name $script:ProductServiceName } }
        Delete { if ($current) { $null = Invoke-Installer "$env:SystemRoot\System32\sc.exe" "delete $script:ProductServiceName" } }
    }
}

function Test-OwnedLegacyService($Service, $Profile) {
    if (!$Service -or !$Profile.sunshineConfig -or !$Profile.primaryDisplayId -or
        !(Test-Path -LiteralPath (Join-Path $app 'pairing-secret') -PathType Leaf)) { return $false }
    $exe = Get-ServiceExecutablePath $Service.PathName
    $legacyConfig = Join-Path $sunshine 'config\sunshine.conf'
    if ($exe -eq (Join-Path $sunshine 'tools\sunshinesvc.exe')) { return $Profile.sunshineConfig -eq $legacyConfig }
    return $exe -eq (Join-Path $productRoot 'tools\sunshinesvc.exe') -and
        $Profile.sunshineConfig -in $legacyConfig,(Join-Path $productRoot 'config\sunshine.conf') -and
        (Test-MigratedHostService $exe $app)
}

function Remove-OwnedLegacyService($Legacy) {
    $current = Get-SunshineServiceInfo
    if (!$current -or $current.PathName -ne $Legacy.PathName -or $current.State -ne 'Stopped') {
        throw '旧受管服务的归属或状态发生变化，停止迁移。'
    }
    if ($isolatedBase) {
        $state = Read-StandinState
        $state.service.Exists = $false
        Write-StandinState $state
        Add-StandinHistory 'Delete-owned-legacy-service'
    } else {
        $null = Invoke-Installer "$env:SystemRoot\System32\sc.exe" 'delete SunshineService'
    }
}

function Restore-LegacyService($Legacy) {
    $current = Get-SunshineServiceInfo
    if ($current -and $current.PathName -ne $Legacy.PathName) { throw '其他 Sunshine 占用了旧服务名，已停止回滚。' }
    if (!$current) {
        if ($isolatedBase) {
            $state = Read-StandinState
            $state | Add-Member service ([pscustomobject]@{ Exists=$true; PathName=$Legacy.PathName; Status='Stopped' }) -Force -MemberType NoteProperty
            Write-StandinState $state
        } else {
            $startup = switch ($Legacy.StartMode) { 'Auto' {'Automatic'} 'Disabled' {'Disabled'} default {'Manual'} }
            $parameters = @{Name='SunshineService';BinaryPathName=$Legacy.PathName;StartupType=$startup}
            if ($Legacy.DisplayName) { $parameters.DisplayName = $Legacy.DisplayName }
            if ($Legacy.Description) { $parameters.Description = $Legacy.Description }
            $null = New-Service @parameters
            if ($Legacy.DelayedAutoStart) {
                $null = Invoke-Installer "$env:SystemRoot\System32\sc.exe" 'config SunshineService start= delayed-auto'
            }
        }
    }
    if ($Legacy.State -eq 'Running') { Start-TargetService }
}

function Copy-LegacyIdentityBackup([string]$Destination) {
    $oldConfig = Join-Path $sunshine 'config'
    Assert-RegularPath $sunshine
    Assert-RegularPath $oldConfig
    if (!(Test-Path -LiteralPath $oldConfig -PathType Container)) { throw '旧受管配置目录缺失。' }
    $pending = [Collections.Generic.Queue[string]]::new()
    $pending.Enqueue($oldConfig)
    while ($pending.Count) {
        $parent = $pending.Dequeue()
        foreach ($entry in (Get-ChildItem -LiteralPath $parent -Force)) {
            Assert-RegularPath $entry.FullName
            if ($entry.PSIsContainer) { $pending.Enqueue($entry.FullName) }
        }
    }
    if (!$isolatedBase) {
        $acl = [Security.AccessControl.DirectorySecurity]::new()
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($sid in 'S-1-5-18','S-1-5-32-544') {
            $identity = [Security.Principal.SecurityIdentifier]::new($sid)
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
                $identity,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
        }
        $null = [IO.Directory]::CreateDirectory($Destination,$acl)
        Get-ChildItem -LiteralPath $oldConfig -Force | Copy-Item -Destination $Destination -Recurse -Force
    } else { Copy-Item -LiteralPath $oldConfig -Destination $Destination -Recurse -Force }
}

function Copy-ProductIdentity([string]$LegacyConfig, [string]$Destination) {
    Assert-RegularPath $LegacyConfig
    $oldDirectory = Split-Path $LegacyConfig
    $options = @{}
    $settings = @((Get-TabletText $LegacyConfig) -split '\r?\n')
    foreach ($line in $settings) {
        if ($line -match '^\s*(cert|pkey|file_state|credentials_file|file_apps)\s*=\s*(.+?)\s*$') { $options[$Matches[1]] = $Matches[2] }
    }
    $defaults = [ordered]@{ cert='credentials\cacert.pem'; pkey='credentials\cakey.pem'; file_state='sunshine_state.json'; file_apps='apps.json' }
    $prefix = [IO.Path]::GetFullPath((Join-Path $sunshine 'config')).TrimEnd('\') + '\'
    foreach ($key in @($defaults.Keys) + @('credentials_file')) {
        $default = if ($key -eq 'credentials_file') { $defaults.file_state } else { $defaults[$key] }
        $source = Resolve-SunshinePathSetting $oldDirectory $options[$key] $default
        if ($key -eq 'credentials_file' -and (!$options[$key] -or $source -eq (Resolve-SunshinePathSetting $oldDirectory $options.file_state $default))) { continue }
        if (!$source.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) { throw '旧串流身份在受管配置目录之外。' }
        for ($item = $source; $item -and $item.StartsWith($prefix.TrimEnd('\'),[StringComparison]::OrdinalIgnoreCase); $item = Split-Path $item) { Assert-RegularPath $item }
        if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw "旧串流身份缺少 $key，已保留旧服务。" }
        $relative = if ($key -eq 'credentials_file') { 'credentials\http-state.json' } else { $default }
        Copy-Item -LiteralPath $source -Destination (Join-Path $Destination $relative) -Force
    }
    $settings | Where-Object { $_ -notmatch '^\s*(port|bind_address|sunshine_name|cert|pkey|file_state|credentials_file|file_apps|log_path|live_audio_source_switch|upnp|system_tray|gamepad_driver|locale|install_steam_audio_drivers)\s*=' }
}

function Set-ProductFirewallRules($Plan, [switch]$Remove) {
    $program = Join-Path $productRoot 'sunshine.exe'
    $rules = @(foreach ($mode in 'Primary','Secondary') {
        foreach ($protocol in 'TCP','UDP') {
            @{Name="TabletDisplay-Product-$mode-$protocol"; Program=$program; Protocol=$protocol; Ports=(Get-StreamPorts $Plan.$mode $protocol)}
        }
    })
    $rules += @{Name='TabletDisplay-Product-Companion'; Program=(Join-Path $app 'CameraPreview.exe'); Protocol='TCP'; Ports=@([string]$Plan.Companion)}
    foreach ($rule in $rules) {
        if ($isolatedBase) {
            $paths = (Read-StandinState).firewallRules | Where-Object Name -eq $rule.Name | ForEach-Object Program
        } else {
            $paths = Get-NetFirewallRule -Name $rule.Name -ErrorAction SilentlyContinue |
                Get-NetFirewallApplicationFilter | ForEach-Object Program
        }
        if ($paths | Where-Object { $_ -ne $rule.Program }) {
            if (!$Remove) { throw "同名防火墙规则由其他程序使用：$($rule.Name)" }
            continue
        }
        if ($Remove) { Remove-FirewallRulesByName @($rule.Name) } else { Set-InboundFirewallRule @rule }
    }
}

function Wait-ProductHost([int]$Port, [string]$Certificate) {
    if ($isolatedBase) { return }
    for ($attempt = 0; $attempt -lt 35; $attempt++) {
        try {
            $request = [Net.WebRequest]::Create("http://127.0.0.1:$Port/serverinfo")
            $request.Proxy = $null
            $request.Timeout = 1000
            $reply = $request.GetResponse()
            try {
                if ($reply.StatusCode -eq [Net.HttpStatusCode]::OK -and (Test-Path -LiteralPath $Certificate)) {
                    $owners = @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue |
                        Select-Object -ExpandProperty OwningProcess -Unique)
                    foreach ($ownerId in $owners) {
                        $process = Get-CimInstance Win32_Process -Filter "ProcessId=$ownerId"
                        if ($process.ExecutablePath -eq (Join-Path $productRoot 'sunshine.exe')) { return }
                    }
                }
            } finally { $reply.Dispose() }
        } catch [Net.WebException] {}
        Start-Sleep -Milliseconds 500
    }
    throw '独立串流服务健康检查失败。'
}

function Resolve-MttAdapterInstance([string]$PrimaryTarget) {
    $adapters = @(Get-PnpDevice -PresentOnly -Class Display -ErrorAction Stop |
        Where-Object { $_.InstanceId -match '^ROOT\\MTTVDD\\[0-9A-F]{4}$' })
    if ($PrimaryTarget -match '^[0-9A-F]{16}:\d+$') {
        try {
            if (!('TabletDisplay.DisplayPaths' -as [type])) {
                Add-Type -Path (Join-Path $app 'DisplayPaths.cs')
            }
            $PrimaryTarget = [TabletDisplay.DisplayPaths]::MttTargetDevicePath($PrimaryTarget)
        }
        catch { $PrimaryTarget = $null }
    }
    if ($PrimaryTarget -match '^\\\\\?\\(DISPLAY#[^#]+#[^#]+)#\{[0-9a-f-]+\}$') {
        $monitor = $Matches[1].Replace('#','\')
        $seen = @{}
        while ($monitor -and !$seen.ContainsKey($monitor)) {
            $seen[$monitor] = $true
            if ($monitor -in $adapters.InstanceId) { return $monitor }
            $parent = @(Get-PnpDeviceProperty -InstanceId $monitor -KeyName DEVPKEY_Device_Parent -ErrorAction SilentlyContinue)
            if ($parent.Count -ne 1) { break }
            $monitor = [string]$parent[0].Data
        }
    }
    if ($adapters.Count -eq 1 -and $adapters[0].Status -eq 'OK') { return $adapters[0].InstanceId }
    Write-Warning '无法唯一确定绑定的 MttVDD 适配器，跳过更新唤醒计划任务和停用适配器。'
}

function Disable-IdleMttAdapter([string]$AdapterInstanceId) {
    if ($isolatedBase -or $AdapterInstanceId -notmatch '^ROOT\\MTTVDD\\[0-9A-F]{4}$') { return $false }
    $exit = Invoke-Installer "$env:SystemRoot\System32\pnputil.exe" ('/disable-device "{0}"' -f $AdapterInstanceId) @(0, 3010)
    return ($exit -eq 0 -or $exit -eq 3010)
}

function Invoke-PostProbeVirtualDisplayCleanup(
    [scriptblock]$CleanupAction = { [TabletDisplay.DisplayPaths]::RemoveOrphanedTargets($null, { $false }, $null, $null) },
    [scriptblock]$DisableAdapterAction = { param($instanceId) Disable-IdleMttAdapter $instanceId },
    [string]$AdapterInstanceId = $postProbeMttAdapter) {
    try {
        $removed = & $CleanupAction
        if ($removed -gt 0) {
            Write-Host "已自动关闭安装探测期间临时点亮的虚拟扩展屏（$removed 个）。"
        }
    } catch {
        Write-Warning "安装探测完成后未能自动关闭临时虚拟扩展屏：$($_.Exception.Message)"
    }
    if ($AdapterInstanceId -and $DisableAdapterAction) {
        try {
            $null = & $DisableAdapterAction $AdapterInstanceId
        } catch {
            Write-Warning "安装探测完成后未能停用空闲虚拟显卡：$($_.Exception.Message)"
        }
    }
}

function Invoke-ProductHostInstall($Plan, $Platform, $Legacy, $PreviousProfile, [scriptblock]$RegisterDisplayTasks) {
    if (Get-Command Write-SetupProgress -ErrorAction SilentlyContinue) {
        Write-SetupProgress 50 '正在配置独立串流服务与安全凭据…'
    }
    $profileFile = Join-Path $app 'managed.json'
    $configDir = Join-Path $productRoot 'config'
    $configFile = Join-Path $configDir 'sunshine.conf'
    $certificate = Join-Path $configDir 'credentials\cacert.pem'
    $journal = Join-Path $app 'product-host-migration.json'
    $profileBytes = if (Test-Path -LiteralPath $profileFile) { [Convert]::ToBase64String([IO.File]::ReadAllBytes($profileFile)) }
    $prior = Get-ProductService
    $wasRunning = $prior -and $prior.State -eq 'Running'
    $priorConfig = if (Test-Path -LiteralPath $configFile) { [IO.File]::ReadAllBytes($configFile) }
    $restart = !$prior -or [int]$PreviousProfile.primaryPort -ne $Plan.Primary -or $PreviousProfile.supportLevel -ne $Platform
    $secret = Join-Path $app 'pairing-secret'
    $secretExisted = Test-Path -LiteralPath $secret
    $oldSecret = if ($secretExisted) { [IO.File]::ReadAllBytes($secret) }
    $generateSecret = !$secretExisted -or (!$Legacy -and !$prior -and !(Test-Path -LiteralPath (Join-Path $configDir 'sunshine_state.json')))
    $backup = $null
    $legacyIdentityBackup = $null
    $touched = $false
    $firewallTouched = $false
    $profileChanged = $false
    $record = $null
    try {
        if ($Legacy) {
            if ($Legacy.StartName -and $Legacy.StartName -ne 'LocalSystem') { throw '旧受管串流使用自定义账户。' }
            if (Test-Path -LiteralPath $journal) { throw '存在待核对的产品宿主迁移备份。' }
            if (Test-Path -LiteralPath $configDir) {
                $backup = Join-Path $productRoot ('config.before-isolation-' + [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ'))
            }
            $legacyIdentityBackup = Join-Path $productRoot ('identity.before-isolation-' + [guid]::NewGuid().ToString('N'))
            $record = @{ Legacy=$Legacy | Select-Object PathName,State,StartMode,DisplayName,Description,DelayedAutoStart;
                Profile=$profileBytes; Phase='pending'; LegacyConfigBackup=$backup; LegacyIdentityBackup=$legacyIdentityBackup }
            Write-TabletText $journal ($record | ConvertTo-Json -Compress)
            if ($Legacy.State -ne 'Stopped') { Stop-TargetService }
            Copy-LegacyIdentityBackup $legacyIdentityBackup
            if ($backup) { [IO.Directory]::Move($configDir, $backup) }
        } elseif ($prior -and $restart) {
            Set-ProductServiceState Stop
            $touched = $true
        }
        $null = New-Item -ItemType Directory -Path (Split-Path $certificate) -Force
        $settings = @()
        if ($Legacy) {
            $legacyConfig = if ($backup -and $PreviousProfile.sunshineConfig -eq $configFile) { Join-Path $backup 'sunshine.conf' } else { $PreviousProfile.sunshineConfig }
            $settings = @(Copy-ProductIdentity $legacyConfig $configDir)
        } elseif ($prior -and $priorConfig) {
            $settings = @((Get-TabletText $configFile) -split '\r?\n' | Where-Object { $_ -notmatch '^\s*(port|live_audio_source_switch)\s*=' })
        } elseif (!(Test-Path -LiteralPath (Join-Path $configDir 'apps.json'))) {
            Write-TabletText (Join-Path $configDir 'apps.json') '{"env":{},"apps":[{"name":"Desktop","image-path":"desktop.png"}]}'
        }
        $settings += "port = $($Plan.Primary)", ('live_audio_source_switch = ' + $(if ($Platform -eq 'full') { 'enabled' } else { 'disabled' }))
        if (!$prior -or $Legacy) {
            $httpState = if (Test-Path -LiteralPath (Join-Path $configDir 'credentials\http-state.json')) { 'credentials\http-state.json' } else { 'sunshine_state.json' }
            $settings += "cert = $certificate", "pkey = $(Join-Path $configDir 'credentials\cakey.pem')",
                "file_state = $(Join-Path $configDir 'sunshine_state.json')", "credentials_file = $(Join-Path $configDir $httpState)",
                "file_apps = $(Join-Path $configDir 'apps.json')", "log_path = $(Join-Path $configDir 'sunshine.log')",
                'locale = zh','origin_web_ui_allowed = pc','upnp = disabled','system_tray = disabled',
                'gamepad_driver = none','install_steam_audio_drivers = disabled','sunshine_name = TabletDisplay'
        }
        if ($restart -or $Legacy) {
            $original = if (Test-Path -LiteralPath $configFile) { Read-TabletText $configFile }
            Write-TabletConfig $configFile $settings $original
        }
        if ($generateSecret) {
            $password = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
            $encoded = [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($password),$null,'CurrentUser')
            if (!$isolatedBase) { $null = Invoke-Installer (Join-Path $productRoot 'sunshine.exe') ('"{0}" --creds tabletdisplay {1}' -f $configFile,$password) }
            Write-TabletText $secret ([Convert]::ToBase64String($encoded))
        }
        if (!$prior) { $touched = $true; Set-ProductServiceState Create }
        if ($restart -or !$wasRunning) { $touched = $true; Set-ProductServiceState Start }
        $displayId = $PreviousProfile.primaryDisplayId
        $primaryTarget = $PreviousProfile.primaryTarget
        $probedVirtualDisplay = $false
        if (!$displayId) {
            if ($isolatedBase) {
                $displayId = '{11111111-2222-3333-4444-555555555555}'
                $primaryTarget = 'IsolatedPrimaryTarget'
            } else {
                if (Get-Command Write-SetupProgress -ErrorAction SilentlyContinue) {
                    Write-SetupProgress 60 '正在探测并绑定虚拟显示输出…'
                }
                $display = [TabletDisplay.MonitorProbe]::FindExtendedVirtualDisplay('MttVDD')
                $primaryTarget = [TabletDisplay.DisplayPaths]::VirtualTarget($display, $true)
                $lastLogError = $null
                for ($attempt = 0; $attempt -lt 35 -and !$displayId; $attempt++) {
                    try {
                        $displayId = Find-DisplayId (Join-Path $configDir 'sunshine.log') $display
                        $lastLogError = $null
                    } catch [IO.IOException] {
                        $lastLogError = $_.Exception.Message
                    }
                    if (!$displayId) { Start-Sleep -Seconds 1 }
                }
                if (!$displayId -or !$primaryTarget) {
                    if ($lastLogError) { throw "读取串流宿主日志超时：$lastLogError" }
                    throw '串流宿主未识别到虚拟副屏。'
                }
                Set-ProductServiceState Stop
                [IO.File]::AppendAllText($configFile, 'output_name = ' + $displayId + [Environment]::NewLine, $script:TabletUtf8)
                Set-ProductServiceState Start
                $probedVirtualDisplay = $true
            }
        }
        if ($restart -or !$wasRunning -or $probedVirtualDisplay) {
            if (Get-Command Write-SetupProgress -ErrorAction SilentlyContinue) {
                Write-SetupProgress 70 '正在等待串流服务健康检查通过…'
            }
            Wait-ProductHost $Plan.Primary $certificate
        }
        if (Get-Command Write-SetupProgress -ErrorAction SilentlyContinue) {
            Write-SetupProgress 80 '正在配置防火墙规则并写入运行配置…'
        }
        $firewallTouched = $true
        Set-ProductFirewallRules $Plan
        $profile = @{sunshineConfig=$configFile; sunshineCertificate=$certificate; primaryDisplayId=$displayId; primaryTarget=$primaryTarget
            primaryPort=[string]$Plan.Primary; secondaryPort=[string]$Plan.Secondary; serviceName=$script:ProductServiceName
            supportLevel=$Platform; isolationMode=$Plan.Isolation }
        # Only an adapter with both tasks registered can be put on standby.
        $postProbeMttAdapter = if ($RegisterDisplayTasks) { & $RegisterDisplayTasks $primaryTarget }
        if ($RegisterDisplayTasks) { $profile.mttTasksReady = if ($postProbeMttAdapter) { '1' } else { '0' } }
        $profileChanged = $true
        Write-TabletText $profileFile ($profile | ConvertTo-Json -Compress)
        if ($Legacy) {
            Remove-OwnedLegacyService $Legacy
            $record.Phase = 'committed'
            Write-TabletText $journal ($record | ConvertTo-Json -Compress)
        }
        if ($probedVirtualDisplay -and !$isolatedBase) { Invoke-PostProbeVirtualDisplayCleanup }
    } catch {
        $failure = $_
        if ($touched) {
            Set-ProductServiceState Stop
            if (!$prior) { Set-ProductServiceState Delete }
        }
        if ($firewallTouched) {
            if ($prior) { Set-ProductFirewallRules (Get-ProductPortNumbers ([int]$PreviousProfile.primaryPort)) }
            else { Set-ProductFirewallRules $Plan -Remove }
        }
        if ($profileChanged) { Restore-OriginalProfileFile $profileFile $profileBytes $null }
        if ($backup -and (Test-Path -LiteralPath $backup)) {
            if (Test-Path -LiteralPath $configDir) { [IO.Directory]::Move($configDir,(Join-Path $productRoot ('config.failed-' + [guid]::NewGuid().ToString('N')))) }
            [IO.Directory]::Move($backup,$configDir)
        } elseif ($priorConfig) { [IO.File]::WriteAllBytes($configFile,[byte[]]$priorConfig) }
        if ($wasRunning -and $touched) { Set-ProductServiceState Start }
        if ($generateSecret) {
            if ($secretExisted) { [IO.File]::WriteAllBytes($secret,[byte[]]$oldSecret) }
            elseif (Test-Path -LiteralPath $secret) { [IO.File]::Delete($secret) }
        }
        if ($record) {
            Restore-LegacyService $Legacy
            if (Test-Path -LiteralPath $journal) { [IO.File]::Delete($journal) }
        }
        throw $failure
    }
}

function Invoke-ProductHostRollback {
    $journal = Join-Path $app 'product-host-migration.json'
    $record = Get-TabletText $journal | ConvertFrom-Json
    $legacy = Get-SunshineServiceInfo
    if ($legacy -and $legacy.PathName -ne $record.Legacy.PathName) { throw '其他 Sunshine 正在使用旧服务名，无法回滚。' }
    Set-ProductServiceState Stop
    Set-ProductServiceState Delete
    Set-ProductFirewallRules (Get-ProductPortNumbers 48989) -Remove
    if ($record.LegacyConfigBackup -and (Test-Path -LiteralPath $record.LegacyConfigBackup)) {
        $config = Join-Path $productRoot 'config'
        if (Test-Path -LiteralPath $config) { [IO.Directory]::Move($config, (Join-Path $productRoot ('config.rolled-back-' + [guid]::NewGuid().ToString('N')))) }
        [IO.Directory]::Move($record.LegacyConfigBackup, $config)
    }
    $original = Join-Path $sunshine 'config'
    if ($record.LegacyIdentityBackup -and !(Test-Path -LiteralPath $original)) {
        Assert-RegularPath $record.LegacyIdentityBackup
        Copy-Item -LiteralPath $record.LegacyIdentityBackup -Destination $original -Recurse
    }
    Restore-OriginalProfileFile (Join-Path $app 'managed.json') $record.Profile $null
    Restore-LegacyService $record.Legacy
    [IO.File]::Move($journal, (Join-Path $app ('product-host-rollback-' + [guid]::NewGuid().ToString('N') + '.json')))
}
