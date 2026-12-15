#Requires -Version 5.1
param([Parameter(Mandatory)][string]$Setup,[Parameter(Mandatory)][string]$OldPanel)
$ErrorActionPreference = 'Stop'
$lab = (New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot ('artifacts\feedback-' + [guid]::NewGuid().ToString('N')))).FullName
$env:TEMP = $env:TMP = $lab
$Setup = (Resolve-Path $Setup).Path
$payload = Join-Path $lab 'payload'
Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipArchive]::new([Reflection.Assembly]::LoadFile($Setup).GetManifestResourceStream('payload.zip'))
try { [IO.Compression.ZipFileExtensions]::ExtractToDirectory($archive,$payload) } finally { $archive.Dispose() }
"LAB $lab"
function Confirm($condition,$name) { if (!$condition) { throw "FAIL $name" }; "PASS $name" }
function Save($state) { $state | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $statePath -Encoding UTF8 }
function Read-State { Get-Content -LiteralPath $statePath -Raw -Encoding UTF8 | ConvertFrom-Json }
function Run-Case([int]$expected,[string[]]$options) {
    $trace = Join-Path $box 'trace.log'
    $ErrorActionPreference = 'Continue'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$payload\Install.ps1" -IsolatedRoot $box @options 2>&1 | Out-File $trace -Encoding utf8 -Append
    if ($LASTEXITCODE -ne $expected) { Get-Content $trace -Tail 18; throw "FAIL $box exit $LASTEXITCODE expected $expected" }
    "PASS $(Split-Path $box -Leaf) $options exit $expected"
}
. "$payload\MttTargets.ps1"
$script:attempts = 0
Initialize-MttTargets { if ($script:attempts -ge 2) { 2 } else { 0 } } { $script:attempts++; throw [TimeoutException]::new() } {}
Confirm ($script:attempts -eq 2) 'late enumeration'
$script:attempts = 0
try { Initialize-MttTargets {0} { $script:attempts++; throw [TimeoutException]::new() } {}; throw 'missing failure' }
catch { Confirm ($script:attempts -eq 3 -and $_ -match 'TD_MTT_PIPE_UNAVAILABLE') 'bounded pipe retry' }
try { Initialize-MttTargets {1} {} {}; throw 'missing failure' }
catch { Confirm ($_ -match 'TD_MTT_TARGETS_MISSING') 'missing target' }
$script:fallbackCount = 1
$script:fallbackRan = $false
Initialize-MttTargets { $script:fallbackCount } { throw [TimeoutException]::new() } {} -MaxAttempts 2 -Fallback { $script:fallbackRan = $true; $script:fallbackCount = 2 }
Confirm ($script:fallbackRan -and $script:fallbackCount -eq 2) 'pipe timeout recovers via config/adapter fallback'
try { Initialize-MttTargets {1} { throw [TimeoutException]::new() } {} -MaxAttempts 2 -Fallback {} -Detail { 'targets=1,dev=1,state=Error:52' }; throw 'missing detail failure' }
catch { Confirm ($_ -match 'TD_MTT_PIPE_UNAVAILABLE' -and $_ -match 'state=Error:52') 'pipe unavailable includes sanitized device detail' }
$purge = @('-Uninstall','-Purge','-ConfirmPurge')
foreach ($case in 'clean','upgradePurge','upgradePurgeRetain','upgradePurgeLink','ghostDisplay','retain','restart','failure','forged','junction','occupied','shared','legacy','prototype','ordinary','replaced','mismatch','late','audio','vddRewrite','vddLegacyRecord','vddUnknownFile','vddUserEdit','vddOptionsEdit','foreignClass','hardlink','orphan','abnormal') {
    $box = (New-Item -ItemType Directory -Path (Join-Path $lab $case)).FullName
    $statePath = Join-Path $box 'standin-state.json'
    $app = Join-Path $box 'ProgramFiles\TabletDisplay'
    if ($case -eq 'prototype') {
        $target = Join-Path $box 'Projects\TabletDisplayLauncher'
        $null = New-Item -ItemType Directory -Path "$target\live-audio-host\config" -Force
        $oldHost = Join-Path (Split-Path $OldPanel) 'live-audio-host'
        if (!(Test-Path $oldHost)) { $oldHost = "$payload\app\live-audio-host" }
        Copy-Item "$oldHost\*" "$target\live-audio-host" -Recurse
        "OLD PANEL $([Diagnostics.FileVersionInfo]::GetVersionInfo((Resolve-Path $OldPanel).Path).ProductVersion)"
        Copy-Item $OldPanel "$target\CameraPreview.exe"
        'old' | Set-Content "$target\ControlPanel.html","$target\launch.ps1"
        $cfg = "$target\live-audio-host\config\sunshine.conf"
        'port = 48989' | Set-Content $cfg
        @{sunshineConfig=$cfg} | ConvertTo-Json | Set-Content "$target\existing-sunshine.json"
        $before = (Get-FileHash $cfg).Hash
        $profileHash = (Get-FileHash "$target\existing-sunshine.json").Hash
        Save @{service=@{Exists=$true;Status='Running';PathName=('"'+$target+'\live-audio-host\tools\sunshinesvc.exe"')}}
        Run-Case 1 @('-ReleaseUpdate','-InstallerSource',$Setup)
        @{branch='local-prototype';phase='verified';intent='migrate';originalServicePathName="$box\original\tools\sunshinesvc.exe";originalSunshineRoot="$box\original"} |
            ConvertTo-Json | Set-Content "$target\host-migration-journal.json"
        $link = New-Item -ItemType Junction -Path "$target\untrusted" -Target $payload
        Run-Case 1 @('-ReleaseUpdate','-InstallerSource',$Setup)
        Confirm ((Get-FileHash "$target\CameraPreview.exe").Hash -eq (Get-FileHash $OldPanel).Hash) 'linked prototype refuses elevation'
        [IO.Directory]::Delete($link.FullName)
        $null = New-Item -ItemType Directory -Path $app -Force
        'helper' | Set-Content "$app\VirtualAdapterTask.exe"
        'pair' | Set-Content "$target\pairing-secret"
        Run-Case 1 @('-ReleaseUpdate','-InstallerSource',$Setup)
        . "$payload\app\AddonOwnership.ps1"
        . "$PSScriptRoot\..\installer\Update-Prototype.ps1" -Setup $Setup
        foreach ($path in $target,(Split-Path $target)) {
            $acl = Get-Acl -LiteralPath $path
            $writable = @($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {
                $_.IdentityReference.Value -eq 'S-1-5-11' -and ($_.FileSystemRights -band 2) -and $_.AccessControlType -eq 'Allow'
            })
            Confirm ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -match '-500$' -and $writable.Count) 'real inherited RID 500 and authenticated user write'
            try { Assert-CleanupWriterAcl $path; throw 'ACL accepted' } catch { Confirm ($_ -match 'TD_CLEANUP_ACL') 'real ACL rejected' }
        }
        $savedIsolatedBase = $isolatedBase
        $isolatedBase = $null
        try {
            Assert-CleanupWriterAcl 'HKLM:\Software\Microsoft'
            Confirm $true 'real non-isolated registry ACL accepted'
            try {
                Assert-CleanupWriterAcl 'HKLM:\Software\TabletDisplayNonExistentProbe_NoWrite'
                throw 'missing registry key accepted'
            } catch {
                Confirm ($_ -notmatch '^missing registry key accepted$') 'real non-isolated missing registry key rejected'
            }
        } finally {
            $isolatedBase = $savedIsolatedBase
        }
        $svc = (Read-State).service.PathName
        $digest = (Get-FileHash $Setup).Hash
        function Update-Panel($approve) { Invoke-PrototypePanel $target $app $svc $false $Setup $digest $approve }
        Confirm ((Update-Panel { $false }) -eq 1223) 'cancel before mutation'
        'other' | Set-Content "$app\managed.json"
        try { Update-Panel { $true }; throw 'dual accepted' } catch { Confirm ($_ -match 'TD_UPDATE_CONFLICT') 'dual install rejected' }
        [IO.File]::Delete("$app\managed.json")
        $lock = [IO.File]::OpenRead("$target\CameraPreview.exe")
        try { Update-Panel { $true }; throw 'locked update accepted' }
        catch { Confirm ($_ -match 'Replace' -and (Get-Content "$target\ControlPanel.html") -eq 'old') 'second file failure restores first' }
        finally { $lock.Dispose() }
        Confirm ((Update-Panel { $true }) -eq 11) 'prototype panel transaction'
        Confirm ((Get-FileHash "$target\existing-sunshine.json").Hash -eq $profileHash -and
            (Get-FileHash "$target\CameraPreview.exe").Hash -eq (Get-FileHash "$payload\app\CameraPreview.exe").Hash -and
            (Get-FileHash $cfg).Hash -eq $before -and (Get-Content "$app\VirtualAdapterTask.exe") -eq 'helper' -and
            (Get-Content "$target\pairing-secret") -eq 'pair' -and (Read-State).service.PathName -eq $svc) 'prototype profile pairing service and helper untouched'
        continue
    }
    if ($case -eq 'clean') {
        Save @{osBuild=26100;defaultAudioEndpoints=@('a','b','c','d','e','')}
        Run-Case 12 @('-InstallerSource',$Setup)
        Confirm ((Read-State).productService.State -eq 'Running' -and (Select-String -Quiet "$box\trace.log" -Pattern 'TD_AUDIO_SKIP_DEFAULTS')) 'audio protection leaves console ready'
        Run-Case 1223 @('-Uninstall','-Purge')
        Confirm (Test-Path "$app\pairing-secret") 'cancel preserves pairing'
        $temp = Join-Path $box ('Temp\TabletDisplay-Update-' + [guid]::NewGuid().ToString('N'))
        $null = New-Item -ItemType Directory -Path $temp -Force
        'download' | Set-Content "$temp\TabletDisplay-Setup.exe"
        $audio = Read-State
        $audio | Add-Member vbcableDevices @(@{InstanceId='ROOT\MEDIA\0000';Status='OK';HardwareIds=@('VBAudioVACWDM')})
        Save $audio
        Run-Case 0 @('-InstallerSource',$Setup)
        Confirm ((Read-State).vbcableDevices.Count -eq 1) 'existing audio device bypasses unnecessary protection skip'
        $audio = Read-State
        $audio.vbcableDevices = @()
        Save $audio
        $secondary = "$box\LocalAppData\TabletDisplay\second-display"
        $null = New-Item -ItemType Directory -Path "$secondary\audio-capture" -Force
        'fixture' | Set-Content "$secondary\state.json","$secondary\audio-capture\sunshine.conf"
        Run-Case 0 $purge
        Confirm (!(Test-Path "$box\LocalAppData\TabletDisplay") -and !(Test-Path $temp)) 'whitelisted secondary data and downloads removed'
        Confirm (!(Test-Path $app) -and !(Read-State).productService -and !(Read-State).firewallRules -and
            (Select-String -Quiet "$box\trace.log" -Pattern '^TD_PROGRESS:100:彻底卸载已完成$')) 'clean app files, standalone uninstaller and integrations removed with progress'
        continue
    }
    if ($case -in 'upgradePurge','upgradePurgeRetain','upgradePurgeLink') {
        Save @{boot='1';osBuild=26100;simulateDisplay=$false}
        $install = @('-InstallerSource',$Setup)
        Run-Case 0 $install
        # Simulate upgrading from 0.4.1 (no cleanupRecord, older panel & VirtualAdapterTask.exe, no standalone uninstaller, legacy UninstallString)
        Copy-Item $OldPanel "$app\CameraPreview.exe" -Force
        'old-041-tool' | Set-Content "$app\VirtualAdapterTask.exe"
        Remove-Item -LiteralPath "$app\卸载屏幕扩展.exe" -Force -ErrorAction SilentlyContinue
        $pre = Read-State
        $pre.cleanupRecord = $null
        if ($pre.registry -and $pre.registry.'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay') {
            $pre.registry.'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay'.UninstallString = ('"{0}" --uninstall' -f "$app\TabletDisplay-Setup.exe")
        }
        Save $pre
        Run-Case 0 $install
        $upgraded = Read-State
        Confirm ($upgraded.cleanupRecord -and !$upgraded.cleanupRecord.freshApp -and
            (Test-Path -LiteralPath "$app\卸载屏幕扩展.exe" -PathType Leaf) -and
            $upgraded.registry.'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay'.UninstallString -eq ('"{0}"' -f "$app\卸载屏幕扩展.exe")) '0.4.1 upgrade records non-fresh cleanup ownership and installs standalone uninstaller'
        # Populate whitelisted runtime product assets across app, config, logs, LocalAppData, and Temp downloads
        $cfgDir = "$app\live-audio-host\config"
        $null = New-Item -ItemType Directory -Path "$cfgDir\credentials","$box\ProgramData\TabletDisplay","$box\LocalAppData\TabletDisplay\second-display\audio-capture" -Force
        'runtime' | Set-Content "$app\pairing-secret","$app\vb-cable-device.json","$app\device-names.json","$app\audio-follow.json","$app\device-slots.json","$app\existing-sunshine.json"
        'runtime' | Set-Content "$cfgDir\sunshine.conf","$cfgDir\apps.json","$cfgDir\sunshine_state.json","$cfgDir\sunshine.log","$cfgDir\sunshine.log.1","$cfgDir\service.log","$cfgDir\service.log.1"
        'cert' | Set-Content "$cfgDir\credentials\cacert.pem","$cfgDir\credentials\cakey.pem","$cfgDir\credentials\http-state.json"
        'log' | Set-Content "$box\ProgramData\TabletDisplay\sunshine.log","$box\ProgramData\TabletDisplay\service.log"
        'local' | Set-Content "$box\LocalAppData\TabletDisplay\audio-follow.json","$box\LocalAppData\TabletDisplay\device-names.json","$box\LocalAppData\TabletDisplay\device-slots.json","$box\LocalAppData\TabletDisplay\primary-target","$box\LocalAppData\TabletDisplay\reconnect.log"
        'sec' | Set-Content "$box\LocalAppData\TabletDisplay\second-display\state.json","$box\LocalAppData\TabletDisplay\second-display\audio-capture\sunshine.conf","$box\LocalAppData\TabletDisplay\second-display\audio-capture\certificate-key.pem"
        $dlDir = Join-Path $box ('Temp\TabletDisplay-Update-' + [guid]::NewGuid().ToString('N'))
        $null = New-Item -ItemType Directory -Path $dlDir -Force
        'dl' | Set-Content "$dlDir\TabletDisplay-Setup.exe","$dlDir\SHA256SUMS.txt"
        if ($case -eq 'upgradePurge') {
            Run-Case 0 $purge
            Confirm (!(Test-Path $app) -and !(Test-Path "$box\LocalAppData\TabletDisplay") -and
                !(Test-Path "$box\ProgramData\TabletDisplay") -and !(Test-Path $dlDir) -and
                !(Read-State).productService -and !(Read-State).cleanupRecord) 'upgraded runtime assets fully purged with exit 0'
        } elseif ($case -eq 'upgradePurgeRetain') {
            'user' | Set-Content "$app\user-note.txt","$box\LocalAppData\TabletDisplay\user-custom.txt","$dlDir\user-extra.txt"
            'replaced-bin' | Set-Content "$app\CameraPreview.exe","$app\VirtualAdapterTask.exe"
            Run-Case 13 $purge
            Confirm ((Select-String -Quiet "$box\trace.log" -Pattern 'TD_RETAINED:') -and
                (Get-Content "$app\user-note.txt") -eq 'user' -and
                (Get-Content "$box\LocalAppData\TabletDisplay\user-custom.txt") -eq 'user' -and
                (Get-Content "$dlDir\user-extra.txt") -eq 'user' -and
                (Get-Content "$app\CameraPreview.exe") -eq 'replaced-bin' -and
                (Get-Content "$app\VirtualAdapterTask.exe") -eq 'replaced-bin' -and
                !(Test-Path "$app\pairing-secret") -and !(Test-Path "$cfgDir\credentials\cakey.pem") -and
                !(Test-Path "$cfgDir\sunshine.log.1") -and !(Test-Path "$box\LocalAppData\TabletDisplay\device-names.json")) 'upgraded purge retains unknown files and replaced binaries while cleaning runtime assets'
        } else {
            $outside = (New-Item -ItemType Directory -Path "$box\outside" -Force).FullName
            'keep-secret' | Set-Content "$outside\secret.txt"
            [IO.File]::Delete("$cfgDir\sunshine.log")
            $null = New-Item -ItemType HardLink -Path "$cfgDir\sunshine.log" -Target "$outside\secret.txt"
            Run-Case 1 $purge
            Confirm ((Get-Content "$outside\secret.txt") -eq 'keep-secret') 'upgraded purge blocks hardlink on runtime log'
            [IO.File]::Delete("$cfgDir\sunshine.log")
            Remove-Item "$box\LocalAppData\TabletDisplay\second-display" -Recurse -Force
            $null = New-Item -ItemType Junction -Path "$box\LocalAppData\TabletDisplay\second-display" -Target $outside
            Run-Case 1 $purge
            Confirm ((Get-Content "$outside\secret.txt") -eq 'keep-secret') 'upgraded purge blocks junction on local runtime directory'
        }
        continue
    }
    if ($case -eq 'ghostDisplay') {
        $ghost = @{InstanceId='ROOT\MTTVDD\0009';DriverInf='oem9.inf';FirstInstallDate='2025-01-01T00:00:00Z';Present=$false}
        Save @{boot='1';osBuild=26100;simulateDisplay=$true;displayDevices=@($ghost);displayPackages=@('oem9.inf');driverHashes=@{'oem9.inf'=('C'*64)};faultInjection=@{MttDelay=2;MttRestart=$false;MttMismatch=$false;PurgeDriverExit=0}}
        Run-Case 0 @('-InstallerSource',$Setup)
        $afterInstall = Read-State
        Confirm (@($afterInstall.history -match '^InstallDisplay:ROOT\\MTTVDD\\0000$').Count -eq 1 -and
            $afterInstall.cleanupRecord.display.deviceId -eq 'ROOT\MTTVDD\0000' -and
            $afterInstall.cleanupRecord.display.package -eq 'oem17.inf' -and
            $afterInstall.cleanupRecord.display.evidence -eq 'new-exclusive-v2' -and
            $afterInstall.displayDevices.Count -eq 2) 'ghost non-present MttVDD does not skip driver install and enrolls new exclusive device'
        Run-Case 13 $purge
        $afterPurge = Read-State
        Confirm ($afterPurge.displayDevices.Count -eq 1 -and $afterPurge.displayDevices[0].InstanceId -eq 'ROOT\MTTVDD\0009' -and
            $afterPurge.displayPackages.Count -eq 1 -and $afterPurge.displayPackages[0] -eq 'oem9.inf' -and
            (Select-String -Quiet "$box\trace.log" -Pattern 'TD_RETAINED:')) 'purge removes owned MttVDD while preserving non-present ghost device and package'
        continue
    }
    if ($case -eq 'legacy') {
        $null = New-Item -ItemType Directory -Path $app -Force
        'pair' | Set-Content "$app\pairing-secret","$app\CameraPreview.exe","$app\TabletDisplay-Setup.exe"
        Save @{registry=@{'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay'=@{
            InstallLocation=$app; UninstallString=('"'+$app+'\TabletDisplay-Setup.exe" --uninstall')
        }}}
        Run-Case 13 $purge
        Confirm (@(Get-ChildItem $app).Count -eq 3) 'legacy registration alone cannot authorize file deletion'
        continue
    }
    $fault = @{MttDelay=3;MttRestart=($case -eq 'restart');MttMismatch=($case -eq 'mismatch');PurgeDriverExit=0}
    if ($case -eq 'late') { $fault.MttDelay=30 }
    $state = @{boot='1';osBuild=26100;simulateDisplay=$true;faultInjection=$fault}
    if ($case -eq 'audio') { $state.defaultAudioEndpoints=@('a','b','c','d','e','f') }
    if ($case -eq 'abnormal') { $state.vbcableDevices=@(@{HardwareIds=@('VBAudioVACWDM');Status='Error'}) }
    Save $state
    $install = @('-InstallerSource',$Setup)
    if ($case -eq 'restart' -or $case -eq 'late') {
        if ($case -eq 'restart') { Run-Case 3010 $install; Run-Case 3010 $install; Run-Case 3010 $purge }
        else { Run-Case 1 $install }
        $state = Read-State
        Confirm ($state.cleanupRecord.pendingDisplay.id -and !$state.cleanupRecord.display) 'pending only before evidence'
        $state.boot='2'
        $state.faultInjection.MttDelay=2
        Save $state
    }
    if ($case -eq 'abnormal') { Run-Case 21 $install; continue }
    Run-Case 0 $install
    $state = Read-State
    if ($case -eq 'mismatch') {
        Confirm (!$state.cleanupRecord.display) 'wrong INF never enrolled'
        Run-Case 13 $purge
        Confirm ((Read-State).displayDevices.Count -eq 1) 'mismatched INF retains device'
        continue
    }
    Confirm ($state.cleanupRecord.display.package -eq 'oem17.inf' -and @($state.history -match '^InstallDisplay:').Count -eq 1) 'install enrolled exact new device once'
    switch ($case) {
        {$_ -in 'vddRewrite','vddLegacyRecord','vddUnknownFile','vddUserEdit','vddOptionsEdit'} {
            $config = "$box\SystemDrive\VirtualDisplayDriver\vdd_settings.xml"
            Confirm ($state.cleanupRecord.settingsCanonicalHash -match '^[A-F0-9]{64}$') 'install records canonical VDD hash'
            if ($case -eq 'vddLegacyRecord') {
                $state.cleanupRecord.PSObject.Properties.Remove('settingsCanonicalHash')
                Save $state
            }
            $xml = [IO.File]::ReadAllText($config).Replace("<?xml version='1.0' encoding='utf-8'?>", '<?xml version="1.0" encoding="UTF-8"?>').Replace('<count>1</count>', '<count>2</count>')
            if ($case -eq 'vddUserEdit') { $xml = $xml.Replace('<width>800</width>', '<width>801</width>') }
            if ($case -eq 'vddOptionsEdit') { $xml = $xml.Replace('<options>', '<options><!-- user setting -->') }
            [IO.File]::WriteAllText($config, $xml, [Text.UTF8Encoding]::new($false))
            $rewrittenHash = (Get-FileHash -LiteralPath $config).Hash
            if ($case -notin 'vddUserEdit','vddOptionsEdit') {
                Confirm ($rewrittenHash -eq '2E148E80DA9C8CE4B3CBE46B110C3CDE8D426E90E202BE7362A2F32AC13DB14A') 'driver rewrite matches VM file bytes'
            }
            $local = "$box\LocalAppData\TabletDisplay"
            $null = New-Item -ItemType Directory -Path $local,"$box\ProgramData\TabletDisplay" -Force
            'runtime' | Set-Content "$local\panel-key-1","$local\panel-heartbeat-1","$box\ProgramData\TabletDisplay\service.log.previous"
            if ($case -eq 'vddUnknownFile') { 'backup' | Set-Content "$local\backup.txt" }
            if ($case -in 'vddRewrite','vddLegacyRecord') { Run-Case 0 $purge } else { Run-Case 13 $purge }
            Confirm (!(Test-Path "$local\panel-key-1") -and !(Test-Path "$local\panel-heartbeat-1") -and
                !(Test-Path "$box\ProgramData\TabletDisplay\service.log.previous")) 'panel files and previous log removed'
            if ($case -in 'vddUserEdit','vddOptionsEdit') {
                Confirm ((Get-FileHash -LiteralPath $config).Hash -eq $rewrittenHash -and
                    (Read-State).cleanupRecord.settingsHash) 'user-edited VDD settings and ownership retained'
            } else {
                Confirm (!(Test-Path (Split-Path $config)) -and !(Read-State).cleanupRecord) 'VDD directory and ownership record removed'
                Confirm (!(Select-String -Quiet -LiteralPath "$box\trace.log" -SimpleMatch -Pattern '管理员归属记录（供重试使用）')) 'no stale ownership report'
            }
            if ($case -eq 'vddUnknownFile') {
                Confirm ((Get-Content "$local\backup.txt") -eq 'backup') 'unknown local file preserved'
            }
        }
        orphan { 'orphan' | Set-Content "$app\vb-cable-device.json"; Run-Case 21 $install }
        audio {
            Confirm ($state.cleanupRecord.cable.package -eq 'oem45.inf') 'cable installed and enrolled'
            Run-Case 0 $purge
            Confirm (!(Read-State).vbcableDevices -and !(Read-State).vbcablePackages) 'owned cable cleanup'
        }
        {$_ -in 'ordinary','replaced'} {
            $null = New-Item -ItemType Directory "$app\virtual-mic","$app\virtual-camera","$app\launch.cmd.new"
            'keep' | Set-Content "$app\CameraPreview.exe","$app\virtual-mic\mine","$app\virtual-camera\mine","$app\launch.cmd.new\mine"
            [IO.File]::Delete("$app\launch.cmd")
            [IO.Directory]::Move("$app\launch.cmd.new","$app\launch.cmd")
            @{owner='XIA020/screen-extension';sha256=('A'*64)} | ConvertTo-Json | Set-Content "$app\virtual-mic-addon.json","$app\virtual-camera-addon.json"
            Run-Case 1 @('-UninstallVirtualCameraAddon')
            Run-Case 1 @('-UninstallVirtualMicAddon')
            if ($case -eq 'ordinary') { Run-Case 13 @('-Uninstall') } else { Run-Case 13 $purge }
            foreach ($file in 'CameraPreview.exe','virtual-mic\mine','virtual-camera\mine','launch.cmd\mine') {
                Confirm ((Get-Content "$app\$file") -eq 'keep') "preserve $file"
            }
        }
        {$_ -in 'retain','forged','shared','foreignClass'} {
            if ($case -eq 'retain') { $state.cleanupRecord.display=$null }
            if ($case -eq 'forged') { $state.cleanupRecord.display.hash='B'*64 }
            $other = @{InstanceId='ROOT\OTHER\0001';DriverInf='oem17.inf';FirstInstallDate='other'}
            if ($case -eq 'shared') { $state.displayDevices += $other }
            if ($case -eq 'foreignClass') { $state | Add-Member otherDevices @($other) }
            $state.firewallRules += @{Name='TabletDisplay-Product-Companion';Program='C:\ThirdParty.exe'}
            $state | Add-Member scheduledTasks @(@{TaskName='TabletDisplay-SecondDisplay-Enable';Execute='C:\ThirdParty.exe'}) -Force
            Save $state
            Run-Case 13 $purge
            $after = Read-State
            Confirm ($after.displayDevices.Count -eq $state.displayDevices.Count -and $after.displayPackages.Count -eq 1 -and
                $after.scheduledTasks.Count -eq 1 -and 'C:\ThirdParty.exe' -in $after.firewallRules.Program) 'unproven or shared device and third party retained'
        }
        {$_ -in 'hardlink','junction'} {
            $outside = New-Item -ItemType Directory -Path "$box\outside"
            'keep' | Set-Content "$outside\file"
            if ($case -eq 'junction') { $null = New-Item -ItemType Junction -Path "$app\link" -Target $outside.FullName }
            else { $null = New-Item -ItemType HardLink -Path "$app\link" -Target "$outside\file" }
            Run-Case 1 $purge
            Run-Case 1 @('-Uninstall')
            Confirm (Test-Path "$outside\file") 'link target preserved'
        }
        default {
            if ($case -eq 'occupied') {
                $lock = [IO.File]::OpenRead("$app\pairing-secret")
                try { Run-Case 1 $purge } finally { $lock.Dispose() }
            }
            if ($case -eq 'restart') { $state.faultInjection.PurgeDriverExit=3010; Save $state; Run-Case 3010 $purge; Run-Case 3010 $purge }
            if ($case -eq 'failure') { $state.faultInjection.PurgeDriverExit=5; Save $state; Run-Case 1 $purge }
            $state = Read-State
            $state.boot='3'
            $state.faultInjection.PurgeDriverExit=0
            Save $state
            Run-Case 0 $purge
            $after = Read-State
            Confirm (!$after.displayDevices -and !$after.displayPackages -and !$after.cleanupRecord) 'retry removes owned device and package'
            Run-Case 0 $purge
        }
    }
}
