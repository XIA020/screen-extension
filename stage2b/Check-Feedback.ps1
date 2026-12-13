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
$purge = @('-Uninstall','-Purge','-ConfirmPurge')
foreach ($case in 'clean','retain','restart','failure','forged','junction','occupied','shared','legacy','prototype') {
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
        Run-Case 11 @('-ReleaseUpdate','-InstallerSource',$Setup)
        Confirm ((Get-FileHash "$target\existing-sunshine.json").Hash -eq $profileHash) 'prototype profile byte-identical'
        Confirm ((Get-FileHash "$target\CameraPreview.exe").Hash -eq (Get-FileHash "$payload\app\CameraPreview.exe").Hash -and
            (Get-FileHash $cfg).Hash -eq $before -and !(Test-Path $app)) 'production prototype upgraded without config changes'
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
        $audio | Add-Member vbcableDevices @(@{InstanceId='ROOT\MEDIA\0000';HardwareIds=@('VBAudioVACWDM')})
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
        Confirm (!(Test-Path $secondary)) 'secondary credentials and capture removed'
        $after = Read-State
        Confirm (!(Test-Path $app) -and !(Test-Path $temp) -and !$after.productService -and !$after.cleanupRecord -and !$after.firewallRules) 'fresh purge postconditions'
        Run-Case 0 $purge
        continue
    }
    $null = New-Item -ItemType Directory -Path $app -Force
    'pair' | Set-Content "$app\pairing-secret"
    $id = 'ROOT\MTTVDD\0000'
    $device = @{InstanceId=$id;DriverInf='oem17.inf';FirstInstallDate='2026-12-13'}
    $owned = @{deviceId=$id;package='oem17.inf';hash=('A'*64);firstInstall=$device.FirstInstallDate}
    $state = @{boot='1';displayDevices=@($device);displayPackages=@('oem17.inf');driverHashes=@{'oem17.inf'=('A'*64)}
        cleanupRecord=@{schema=1;display=$owned;restartBoot=$null;localUser='standin'}}
    switch ($case) {
        retain { $state.cleanupRecord.display=$null; 'keep' | Set-Content "$app\unknown.txt" }
        restart { $state.faultInjection=@{PurgeDriverExit=3010} }
        failure { $state.faultInjection=@{PurgeDriverExit=5} }
        shared {
            $state.displayDevices += @{InstanceId='ROOT\MTTVDD\0001';DriverInf='oem17.inf';FirstInstallDate='other'}
            $state.firewallRules=@(@{Name='TabletDisplay-Product-Companion';Program='C:\ThirdParty.exe'})
            $state.scheduledTasks=@(@{TaskName='TabletDisplay-SecondDisplay-Enable';Execute='C:\ThirdParty.exe'})
        }
        legacy {
            $state.Remove('cleanupRecord')
            $state.registry=@{'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay'=@{
                InstallLocation=$app; UninstallString=('"'+$app+'\TabletDisplay-Setup.exe" --uninstall')
            }}
        }
        forged { $owned.hash='B'*64 }
        junction {
            $outside = New-Item -ItemType Directory -Path "$box\outside"
            'keep' | Set-Content "$outside\file"
            $null = New-Item -ItemType Junction -Path "$app\live-audio-host" -Target $outside.FullName
        }
    }
    Save $state
    switch ($case) {
        {$_ -in 'retain','forged'} {
            Run-Case 13 $purge
            Confirm ((Read-State).displayDevices.Count -eq 1 -and ($case -ne 'retain' -or (Test-Path "$app\unknown.txt"))) 'unknown ownership retained'
        }
        shared {
            Run-Case 13 $purge
            $after = Read-State
            Confirm ($after.firewallRules.Count -eq 1 -and $after.scheduledTasks.Count -eq 1 -and
                $after.displayDevices.Count -eq 2 -and $after.displayPackages.Count -eq 1) 'shared driver and unrelated integrations kept'
        }
        legacy {
            Run-Case 13 $purge
            Confirm (!(Test-Path $app) -and (Read-State).displayDevices.Count -eq 1) 'legacy registration identifies files only'
        }
        junction { Run-Case 1 $purge; Confirm (Test-Path "$outside\file") 'junction target preserved' }
        default {
            if ($case -eq 'occupied') {
                $lock = [IO.File]::OpenRead("$app\pairing-secret")
                try { Run-Case 1 $purge } finally { $lock.Dispose() }
            }
            if ($case -eq 'restart') { Run-Case 3010 $purge; Run-Case 3010 $purge }
            if ($case -eq 'failure') { Run-Case 1 $purge }
            $state = Read-State
            $state.boot='2'
            if ($state.faultInjection) { $state.faultInjection.PurgeDriverExit=0 }
            Save $state
            Run-Case 0 $purge
            $after = Read-State
            Confirm (!$after.displayDevices -and !$after.displayPackages -and !$after.cleanupRecord) 'retry removes owned device and package'
        }
    }
}
