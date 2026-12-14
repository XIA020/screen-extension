#Requires -Version 5.1
param([Parameter(Mandatory)][string]$Setup)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$Setup = (Resolve-Path -LiteralPath $Setup).Path
$artifacts = Join-Path $PSScriptRoot 'artifacts'
$box = (New-Item -ItemType Directory -Path (Join-Path $artifacts ('p1-check-' + [guid]::NewGuid().ToString('N'))) -Force).FullName
$env:TEMP = $env:TMP = $box
. (Join-Path $root 'TextFiles.ps1')
. (Join-Path $root 'installer\HostPorts.ps1')
. (Join-Path $root 'installer\Preflight.ps1')
function Confirm([bool]$Condition, [string]$Name) {
    if (!$Condition) { throw "FAIL $Name" }
    "PASS $Name"
}
Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
$assembly = [Reflection.Assembly]::LoadFile($Setup)
$payload = Join-Path $box 'payload'
$archive = [IO.Compression.ZipArchive]::new($assembly.GetManifestResourceStream('payload.zip'))
try { [IO.Compression.ZipFileExtensions]::ExtractToDirectory($archive,$payload) }
finally { $archive.Dispose() }
Confirm (!(Get-ChildItem -LiteralPath $payload -Recurse -Filter '*.msi') -and
    (Test-Path -LiteralPath (Join-Path $payload 'app\TabletDisplayHostService.exe')) -and
    (Test-Path -LiteralPath (Join-Path $payload 'app\卸载屏幕扩展.exe'))) 'payload contains standalone product service, standalone uninstaller and no MSI'
$manifest = [xml](Get-TabletText (Join-Path $root 'installer\panel.manifest'))
Confirm ($manifest.SelectSingleNode("//*[local-name()='dpiAwareness']").InnerText -eq 'PerMonitorV2,PerMonitor' -and
    $manifest.SelectSingleNode("//*[local-name()='dpiAware']").InnerText -eq 'true/pm') 'manifest declares PMv2 and older fallback'
$ports = Select-ProductPorts @(@{Port=48996;Protocol='TCP';Path='C:\Unrelated\app.exe'},@{Port=47989;Protocol='TCP';Path='C:\Sunshine\sunshine.exe'}) 'C:\Product\sunshine.exe' 'C:\Product\CameraPreview.exe' $null
Confirm ($ports.Primary -eq 50989 -and $ports.Secondary -eq 51089 -and $ports.Companion -eq 50996) 'coexistence ignores legacy listener and moves complete occupied product group'
$all = @(48996,50996,52996 | ForEach-Object { @{Port=$_;Protocol='TCP';Path='C:\Unrelated\app.exe'} })
Confirm (!(Select-ProductPorts $all 'C:\Product\sunshine.exe' 'C:\Product\CameraPreview.exe' $null)) 'preflight exhausts all product port groups before blocking'
Confirm ((Get-PlatformSupport x64 26100).Level -eq 'full' -and (Get-PlatformSupport x64 22631).Level -eq 'basic') 'PowerShell gates Windows 11 audio by build'
Confirm ((Get-PlatformSupport x64 18362).Level -eq 'blocked' -and (Get-PlatformSupport x64 18362 $true).Level -eq 'experimental-basic' -and
    (Get-PlatformSupport x64 19040).Level -eq 'blocked' -and (Get-PlatformSupport x64 19041 $true).Level -eq 'basic' -and
    (Get-PlatformSupport x64 17763 $true).Level -eq 'blocked') 'PowerShell explicit Win10 admission floor'
Confirm ((Get-PlatformSupport ARM64 26100 $true).Level -eq 'blocked' -and (Get-PlatformSupport x86 26100 $true).Level -eq 'blocked') 'PowerShell gates physical architecture before OS'

$installer = Join-Path $payload 'Install.ps1'
function Run-Installer([string]$Target, [int]$Code, [string[]]$Options) {
    $old = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $output = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $installer -IsolatedRoot $Target @Options 2>&1
        $exit = $LASTEXITCODE
        if ($exit -ne $Code) { throw "Expected installer exit $Code, got $exit. $output" }
        return $output
    } finally { $ErrorActionPreference = $old }
}
function Write-State($Target,$State) { Write-TabletText (Join-Path $Target 'standin-state.json') ($State | ConvertTo-Json -Depth 8) }
function Read-State($Target) { Get-TabletText (Join-Path $Target 'standin-state.json') | ConvertFrom-Json }
function Prepare-Legacy($Target,[bool]$Fail) {
    $app = Join-Path $Target 'ProgramFiles\TabletDisplay'
    $legacy = Join-Path $Target 'ProgramFiles\TabletDisplaySunshine'
    $config = Join-Path $legacy 'config'
    $null = New-Item -ItemType Directory -Path $app,(Join-Path $config 'credentials') -Force
    foreach ($name in 'CameraPreview.exe','ControlPanel.html','launch.ps1') {
        Copy-Item -LiteralPath (Join-Path $payload "app\$name") -Destination $app
    }
    $profile = @{sunshineConfig=(Join-Path $config 'sunshine.conf');primaryDisplayId='{11111111-2222-3333-4444-555555555555}';primaryTarget='virtual-test'}
    Write-TabletText (Join-Path $app 'managed.json') ($profile | ConvertTo-Json -Compress)
    Write-TabletText (Join-Path $app 'pairing-secret') 'historic-opaque-credential'
    Write-TabletText $profile.sunshineConfig "port = 47989
output_name = $($profile.primaryDisplayId)
adapter_name = 测试显卡"
    foreach ($file in 'credentials\cacert.pem','credentials\cakey.pem','sunshine_state.json','apps.json') {
        Write-TabletText (Join-Path $config $file) ('identity-'+$file)
    }
    $service = @{Exists=$true; PathName=('"'+(Join-Path $legacy 'tools\sunshinesvc.exe')+'"'); Status='Running'}
    Write-State $Target @{osBuild=22631; service=$service; faultInjection=@{ProductStartFail=$Fail};history=@();firewallRules=@()}
    return @{ App=$app; Config=$config; Service=$service }
}

$clean = (New-Item -ItemType Directory -Path (Join-Path $box 'coexist')).FullName
$foreign = @{Exists=$true;PathName='"C:\Program Files\Sunshine\tools\sunshinesvc.exe"';Status='Running'}
$foreignRule = @{Name='Sunshine-TCP';Program='C:\Program Files\Sunshine\sunshine.exe'}
Write-State $clean @{osBuild=19045;service=$foreign;firewallRules=@($foreignRule)
    listeners=@(@{Port=47989;Protocol='TCP';Path=$foreignRule.Program},@{Port=48998;Protocol='TCP';Path='C:\Other\app.exe'})}
$original = Read-State $clean
foreach ($build in 19041,19045) {
    $original.osBuild = $build
    Write-State $clean $original
    $preflight = (Run-Installer $clean 0 @('-PreflightOnly')) -join [Environment]::NewLine | ConvertFrom-Json
    Confirm ($preflight.Isolation -eq 'coexist' -and $preflight.Ports.Primary -eq 50989 -and $preflight.Support -eq 'basic' -and
        $preflight.Problems.Count -eq 0 -and $preflight.PlatformMessage -match '已关闭声音跟随与 VB-CABLE 自动安装' -and
        (Format-InstallPreflight $preflight) -match 'SignPath Foundation' -and !(Read-State $clean).productService) "Win10 $build defaults to basic with driver prompt and read-only port checks"
}
$legacyPlatform = New-Item -ItemType Directory -Path (Join-Path $box 'platform')
Write-State $legacyPlatform.FullName @{osBuild=18362}
$blocked = (Run-Installer $legacyPlatform.FullName 1 @('-PreflightOnly')) -join [Environment]::NewLine | ConvertFrom-Json
$experimental = (Run-Installer $legacyPlatform.FullName 0 @('-PreflightOnly','-AllowExperimentalWin10')) -join [Environment]::NewLine | ConvertFrom-Json
Confirm ($blocked.Support -eq 'blocked' -and $experimental.Support -eq 'experimental-basic' -and
    @((Format-InstallPreflight $blocked) -split [regex]::Escape([Environment]::NewLine) | Where-Object { $_ -eq $blocked.PlatformMessage }).Count -eq 1) 'Win10 1903 shows a single refusal and requires the experimental switch'
foreach ($architecture in 'x86','ARM64') {
    Write-State $legacyPlatform.FullName @{osBuild=26100;architecture=$architecture}
    $blocked = (Run-Installer $legacyPlatform.FullName 1 @('-PreflightOnly','-AllowExperimentalWin10')) -join [Environment]::NewLine | ConvertFrom-Json
    Confirm ($blocked.Support -eq 'blocked' -and $blocked.PlatformMessage -like "原生架构为 $architecture。虚拟显示驱动仅支持原生 x64*") "native $architecture rejected with intact Chinese"
}
$installOut = @(Run-Installer $clean 0 @())
$installed = Get-TabletText (Join-Path $clean 'ProgramFiles\TabletDisplay\managed.json') | ConvertFrom-Json
$state = Read-State $clean
$uninstallerPath = Join-Path $clean 'ProgramFiles\TabletDisplay\卸载屏幕扩展.exe'
$regEntry = $state.registry.'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay'
Confirm ((Test-Path -LiteralPath $uninstallerPath -PathType Leaf) -and
    $regEntry.UninstallString -eq ('"{0}"' -f $uninstallerPath) -and
    $regEntry.QuietUninstallString -eq ('"{0}" --quiet' -f $uninstallerPath) -and
    @($installOut | Where-Object { $_ -like 'TD_PROGRESS:*' }).Count -ge 4) 'install deploys standalone uninstaller, registers it and emits structured progress'
Confirm ($state.productService.Name -eq 'TabletDisplayHostService' -and $state.service.PathName -eq $foreign.PathName -and
    $state.service.Status -eq 'Running' -and $installed.primaryPort -eq 50989 -and $installed.secondaryPort -eq 51089 -and
    (Get-TabletText $installed.sunshineConfig) -match 'live_audio_source_switch = disabled' -and
    !($state.history -match 'Start-Service:SunshineService|Stop-Service:SunshineService|msiexec|VBCable')) 'independent basic install avoids VB-CABLE and leaves foreign service running'
$null = Run-Installer $clean 0 @()
$state = Read-State $clean
Confirm ($state.productService.State -eq 'Running' -and $state.service.Status -eq 'Running' -and
    @($state.history -match '^Create:TabletDisplayHostService$').Count -eq 1) 'reinstall restarts product service without recreating it or touching third-party service'
$cleanConfig = Join-Path $clean 'ProgramFiles\TabletDisplay\live-audio-host\config'
$null = New-Item -ItemType Directory -Path (Join-Path $cleanConfig 'credentials') -Force
foreach ($logName in 'sunshine.log','sunshine.log.1','sunshine.log.2','sunshine.log.3','service.log','service.log.1') {
    Write-TabletText (Join-Path $cleanConfig $logName) "rotated-$logName"
}
foreach ($assetName in 'sunshine_state.json','apps.json','credentials\cacert.pem','credentials\cakey.pem') {
    Write-TabletText (Join-Path $cleanConfig $assetName) "preserved-$assetName"
}
$null = Run-Installer $clean 0 @('-Uninstall')
$state = Read-State $clean
Confirm (!$state.productService -and $state.service.PathName -eq $foreign.PathName -and
    $state.service.Status -eq 'Running' -and $state.firewallRules.Count -eq 1 -and $state.firewallRules[0].Name -eq $foreignRule.Name) 'owned uninstall preserves foreign Sunshine service and firewall'
$remainingLogs = @('sunshine.log','sunshine.log.1','sunshine.log.2','sunshine.log.3','service.log','service.log.1' |
    Where-Object { Test-Path -LiteralPath (Join-Path $cleanConfig $_) })
$preservedAssets = @('sunshine_state.json','apps.json','credentials\cacert.pem','credentials\cakey.pem' |
    Where-Object { Test-Path -LiteralPath (Join-Path $cleanConfig $_) })
Confirm ($remainingLogs.Count -eq 6 -and $preservedAssets.Count -eq 4) 'uninstall preserves unverified logs and pairing assets'

$lockedLog = Join-Path $box 'locked-sunshine.log'
$expectedDisplayId = '{3387ee28-65b6-5e03-9eab-7b64e67637f1}'
$logPayload = [Text.Encoding]::UTF8.GetBytes('{"device_id": "' + $expectedDisplayId + '", "display_name": "\\\\.\\DISPLAY5"}' + [Environment]::NewLine)
$installerAst = [System.Management.Automation.Language.Parser]::ParseFile($installer, [ref]$null, [ref]$null)
$findDisplayDef = $installerAst.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Find-DisplayId' }, $true)
if (!$findDisplayDef) { throw 'Find-DisplayId definition not found' }
Invoke-Expression $findDisplayDef.Extent.Text
foreach ($writerShare in [IO.FileShare]::ReadWrite, [IO.FileShare]::Read) {
    $writer = [IO.FileStream]::new($lockedLog, [IO.FileMode]::Create, [IO.FileAccess]::Write, $writerShare)
    try {
        $writer.Write($logPayload, 0, $logPayload.Length)
        $writer.Flush()
        $lockedRead = Read-TabletText $lockedLog
        $extractedId = Find-DisplayId $lockedLog '\\.\DISPLAY5'
        Confirm ($lockedRead.Text.Contains($expectedDisplayId) -and $extractedId -eq $expectedDisplayId) "Read-TabletText and Find-DisplayId succeed under active write lock ($writerShare)"
    } finally {
        $writer.Dispose()
    }
}

$freshFail = (New-Item -ItemType Directory -Path (Join-Path $box 'fresh-fail')).FullName
Write-State $freshFail @{osBuild=26100; faultInjection=@{ProductStartFail=$true}; history=@(); firewallRules=@()}
$null = Run-Installer $freshFail 1 @()
$freshState = Read-State $freshFail
Confirm (!$freshState.productService -and !(Test-Path -LiteralPath (Join-Path $freshFail 'ProgramFiles\TabletDisplay'))) 'fresh install rollback cleans orphan product directory'

# Problem D: Custom install directory install + registry InstallLocation + purge + protected path rejection
$customIso = (New-Item -ItemType Directory -Path (Join-Path $box 'custom-dir-test')).FullName
$customAppDir = Join-Path $customIso 'CustomApps\MyTabletDisplay'
Write-State $customIso @{osBuild=22631; history=@(); firewallRules=@()}
$customOut = Run-Installer $customIso 0 @('-InstallDir', $customAppDir)
$customState = Read-State $customIso
$customReg = $customState.registry.'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay'
Confirm ((Test-Path -LiteralPath (Join-Path $customAppDir 'managed.json') -PathType Leaf) -and
    (Test-Path -LiteralPath (Join-Path $customAppDir '卸载屏幕扩展.exe') -PathType Leaf) -and
    $customReg.InstallLocation -eq $customAppDir -and
    $customReg.UninstallString -eq ('"{0}"' -f (Join-Path $customAppDir '卸载屏幕扩展.exe'))) 'custom InstallDir installs cleanly and registers InstallLocation + standalone uninstaller'
$null = Run-Installer $customIso 0 @('-Uninstall', '-Purge', '-ConfirmPurge', '-InstallDir', $customAppDir)
$customStateAfter = Read-State $customIso
Confirm (!$customStateAfter.productService -and !(Test-Path -LiteralPath $customAppDir)) 'custom InstallDir purge removes files and directory cleanly'
$null = Run-Installer $customIso 1 @('-InstallDir', $customIso)
Confirm ($true) 'InstallDir rejects isolated root itself'

# Problem A: CleanupPath includes conflicting path on Win32 sharing violation
if (!('TabletDisplayCleanupPath' -as [type])) { Add-Type -Path (Join-Path $root 'installer\CleanupPath.cs') }
$lockedTestFile = Join-Path $box 'locked-cleanup-target.txt'
Write-TabletText $lockedTestFile 'lock-me'
$exclusiveStream = [IO.FileStream]::new($lockedTestFile, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
$caughtSharingWithPath = $false
try {
    try {
        $null = [TabletDisplayCleanupPath]::Check($lockedTestFile, $false, $true)
    } catch {
        if ($_.Exception.Message -like "*$lockedTestFile*") { $caughtSharingWithPath = $true }
    }
} finally {
    $exclusiveStream.Dispose()
}
Confirm $caughtSharingWithPath 'CleanupPath sharing violation exception includes conflicting path after retry'

# Problem A (Round 4): DELETE_PENDING directory held by Explorer (FILE_SHARE_DELETE) must not fail Test-PathAlive
$purgeAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'installer\Purge.ps1'), [ref]$null, [ref]$null)
$testPathAliveDef = $purgeAst.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Test-PathAlive' }, $true)
if (!$testPathAliveDef) { throw 'Test-PathAlive definition not found' }
Invoke-Expression $testPathAliveDef.Extent.Text
# Exercise the real enumeration branches with an in-memory PnP provider.
& {
    $isolatedBase = $null
    $cableAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'installer\VBCableOneClick.ps1'), [ref]$null, [ref]$null)
    foreach ($name in 'Get-CableDevices','Test-ExclusiveInf') {
        $ast = if ($name -eq 'Get-CableDevices') { $cableAst } else { $purgeAst }
        $definition = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
        Invoke-Expression $definition.Extent.Text
    }
    function Get-PnpDevice {
        [CmdletBinding()]
        param([string]$Class,[switch]$PresentOnly)
        if ($Class -eq 'Media') {
            if ($PSBoundParameters.ContainsKey('PresentOnly') -and !$PresentOnly) { throw 'Explicit false filters out present devices' }
            if (!$PresentOnly) { [pscustomobject]@{InstanceId='ROOT\MEDIA\0001'} }
            [pscustomobject]@{InstanceId='ROOT\MEDIA\0000'}
            return
        }
        foreach ($id in 1..101) { [pscustomobject]@{InstanceId="device-$id"} }
    }
    $batchSizes = [Collections.Generic.List[int]]::new()
    $mode = 'retry'
    function Get-PnpDeviceProperty {
        [CmdletBinding()]
        param([string[]]$InstanceId,[string]$KeyName)
        if ($KeyName -eq 'DEVPKEY_Device_HardwareIds') {
            return [pscustomobject]@{Data=@('VBAudioVACWDM')}
        }
        $batchSizes.Add($InstanceId.Count)
        foreach ($id in $InstanceId) {
            if ($id -eq 'device-101' -and ($batchSizes.Count -eq 3 -or $mode -eq 'incomplete')) { continue }
            $inf = if ($id -eq 'device-1') { 'oem9.inf' } else { 'oem10.inf' }
            [pscustomobject]@{InstanceId=$id;Data=$inf}
        }
    }
    Confirm (@(Get-CableDevices -All).Count -eq 2 -and @(Get-CableDevices).Count -eq 1) 'VB-CABLE all includes online and offline devices'
    Confirm ((Test-ExclusiveInf 'oem9.inf' 'device-1') -and ($batchSizes -join ',') -eq '50,50,1,50,50,1') 'INF property batches of 50 and transient mismatch retry'
    $batchSizes.Clear()
    $mode = 'incomplete'
    Confirm (!(Test-ExclusiveInf 'oem9.inf' 'device-1') -and $batchSizes.Count -eq 9) 'persistent incomplete enumeration preserves INF'
}

$pendingDir = (New-Item -ItemType Directory -Path (Join-Path $box 'explorer-delete-pending') -Force).FullName
if (!('ExplorerDirHolder' -as [type])) {
    Add-Type -TypeDefinition 'using System; using System.IO; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles; public static class ExplorerDirHolder { [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern SafeFileHandle CreateFile(string p, uint a, FileShare s, IntPtr sec, FileMode m, uint f, IntPtr t); }'
}
$dirHandle = [ExplorerDirHolder]::CreateFile($pendingDir, 0x00100001, [IO.FileShare]'ReadWrite,Delete', [IntPtr]::Zero, [IO.FileMode]::Open, 0x02000000, [IntPtr]::Zero)
try {
    $marked = [TabletDisplayCleanupPath]::Check($pendingDir, $true, $true)
    $aliveWhilePending = Test-PathAlive $pendingDir
    Confirm ($marked -and !$aliveWhilePending) 'Test-PathAlive treats DELETE_PENDING directory held by Explorer as cleanly removed without Access is denied'
} finally {
    $dirHandle.Dispose()
}

# Problem B: Invoke-PostProbeVirtualDisplayCleanup runs both CCD cleanup and idle MttVDD adapter disable
$productHostAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'installer\ProductHost.ps1'), [ref]$null, [ref]$null)
$postProbeDef = $productHostAst.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-PostProbeVirtualDisplayCleanup' }, $true)
if (!$postProbeDef) { throw 'Invoke-PostProbeVirtualDisplayCleanup definition not found' }
Invoke-Expression $postProbeDef.Extent.Text
$postProbeOrder = [Collections.Generic.List[string]]::new()
& {
    $installAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $payload 'Install.ps1'), [ref]$null, [ref]$null)
    $definitions = foreach ($name in 'Resolve-MttAdapterInstance','Assert-SecondDisplayTaskOwnership','Install-SecondDisplayTasks') {
        $ast = if ($name -eq 'Resolve-MttAdapterInstance') { $productHostAst } else { $installAst }
        $definition = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
        if (!$definition) { throw "Missing function $name" }
        $definition.Extent.Text
    }
    $bindingFixture = Join-Path $box 'DisplayTaskBinding.ps1'
    $definitions | Set-Content -LiteralPath $bindingFixture -Encoding UTF8
    . $bindingFixture
    $app = Join-Path $box 'custom-app'
    $isolatedBase = $null
    $existingManagedDir = $null
    $writes = [Collections.Generic.List[object]]::new()
    $registeredTasks = @{
        'TabletDisplay-SecondDisplay-Enable' = @{Actions=@(@{Execute='"C:\Old\VirtualAdapterTask.exe"'})}
        'TabletDisplay-SecondDisplay-Disable' = @{Actions=@(@{Execute='C:\Old\VirtualAdapterTask.exe'})}
    }
    function Get-PnpDevice {
        param([switch]$PresentOnly,[string]$Class)
        @{InstanceId='ROOT\MTTVDD\0000';Status='OK'}
        @{InstanceId='ROOT\MTTVDD\0001';Status='OK'}
    }
    function Get-PnpDeviceProperty {
        param($InstanceId,$KeyName)
        if ($InstanceId -eq 'DISPLAY\MTT1337\TEST&UID256' -and $KeyName -eq 'DEVPKEY_Device_Parent') {
            @{Data='ROOT\MTTVDD\0001'}
        }
    }
    function Get-ScheduledTask { param($TaskName,$TaskPath) if ($registeredTasks.ContainsKey($TaskName)) { $registeredTasks[$TaskName] } }
    function New-ScheduledTaskPrincipal { param($UserId,$LogonType,$RunLevel) @{} }
    function New-ScheduledTaskAction { param($Execute,$Argument) @{Execute=$Execute;Argument=$Argument} }
    function Register-ScheduledTask { param($TaskName,$TaskPath,$Action,$Principal,[switch]$Force) $writes.Add($Action) }
    function Copy-Item { param($LiteralPath,$Destination,[switch]$Force) }
    function Assert-RegularPath {}
    $target = '\\?\DISPLAY#MTT1337#TEST&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}'
    $adapter = Install-SecondDisplayTasks -PrimaryTarget $target
    Confirm ($adapter -eq 'ROOT\MTTVDD\0001' -and $writes.Count -eq 2 -and
        $writes[0].Execute -eq (Join-Path $app 'VirtualAdapterTask.exe') -and
        $writes[1].Execute -eq $writes[0].Execute -and $writes[0].Argument -eq 'enable "ROOT\MTTVDD\0001"' -and
        $writes[1].Argument -eq 'disable "ROOT\MTTVDD\0001"') 'bound monitor selects second MttVDD and safely takes over both old helper tasks'

    Invoke-PostProbeVirtualDisplayCleanup -AdapterInstanceId $adapter -CleanupAction {
        $postProbeOrder.Add('ccd'); return 2
    } -DisableAdapterAction { param($id) $postProbeOrder.Add($id); return $true }
    Confirm (($postProbeOrder -join ',') -eq 'ccd,ROOT\MTTVDD\0001') 'post-probe cleanup disables only the instance registered by the installer'

    $writes.Clear()
    $postProbeOrder.Clear()
    $messages = @(Install-SecondDisplayTasks -PrimaryTarget 'unknown-target' 3>&1)
    Confirm ($messages.Count -eq 1 -and $messages[0] -is [Management.Automation.WarningRecord] -and
        $writes.Count -eq 0) 'ambiguous MttVDD emits a warning and leaves tasks alone'
    Invoke-PostProbeVirtualDisplayCleanup -AdapterInstanceId $null -CleanupAction {
        $postProbeOrder.Add('ccd'); return 1
    } -DisableAdapterAction { $postProbeOrder.Add('disable-adapter') }
    Confirm (($postProbeOrder -join ',') -eq 'ccd') 'ambiguous MttVDD still detaches orphan paths and skips adapter disable'

    $registeredTasks['TabletDisplay-SecondDisplay-Disable'].Actions[0].Execute = 'C:\ThirdParty.exe'
    $blocked = $false
    try { $null = Install-SecondDisplayTasks -PrimaryTarget $target }
    catch { $blocked = $_.Exception.Message -match 'TabletDisplay-SecondDisplay-Disable' }
    Confirm ($blocked -and $writes.Count -eq 0) 'third-party scheduled task blocks both replacements'
}

foreach ($fail in $false,$true) {
    $target = Join-Path $box "legacy-$fail"
    $fixture = Prepare-Legacy $target $fail
    $profile = Join-Path $fixture.App 'managed.json'
    $originalHash = (Get-FileHash -LiteralPath $profile).Hash
    if ($fail) {
        $null = Run-Installer $target 1 @()
        $state = Read-State $target
        Confirm (!$state.productService -and $state.service.Exists -and $state.service.Status -eq 'Running' -and
            (Get-FileHash -LiteralPath $profile).Hash -eq $originalHash) 'injected product start failure restores legacy service and profile'
    } else {
        $null = Run-Installer $target 0 @()
        $state = Read-State $target
        $profileValue = Get-TabletText $profile | ConvertFrom-Json
        $new = Split-Path $profileValue.sunshineConfig
        foreach ($file in 'credentials\cacert.pem','credentials\cakey.pem','sunshine_state.json','apps.json') {
            Confirm ((Get-FileHash -LiteralPath (Join-Path $fixture.Config $file)).Hash -eq
                (Get-FileHash -LiteralPath (Join-Path $new $file)).Hash) "owned migration preserves $file byte for byte"
        }
        Confirm (!$state.service.Exists -and $state.productService.State -eq 'Running' -and
            $profileValue.primaryTarget -eq 'virtual-test' -and (Get-TabletText $profileValue.sunshineConfig) -match 'adapter_name = 测试显卡') 'migration retains screen and GPU selection, then removes only owned obsolete service'
        $null = Run-Installer $target 0 @('-RollbackManagedHost')
        $state = Read-State $target
        Confirm (!$state.productService -and $state.service.Exists -and $state.service.Status -eq 'Running' -and
            (Get-FileHash -LiteralPath $profile).Hash -eq $originalHash) 'manual rollback restores legacy service and original profile'
    }
}

$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$files = 'AppVersion.cs','PowerShellProcess.cs','WindowsEnvironment.cs','DiagnosticReport.cs','DiagnosticUploader.cs','ReleaseUpdateManager.cs',
    'CameraPreview.cs','CameraAddonManager.cs','MicAddonManager.cs','MicReturnSession.cs','ControlPanel.cs','ScreenArrangement.cs','MonitorProbe.cs','DisplayPaths.cs',
    'NearbyDevices.cs','AudioFollowDisplay.cs','LiveAudioHostClient.cs','installer\AudioDefaultEndpoints.cs' | ForEach-Object { Join-Path $root $_ }
$libs = 'System.Drawing','System.Windows.Forms','System.Management','System.Web','System.Web.Extensions','System.Security',
    'System.IO.Compression','System.IO.Compression.FileSystem' | ForEach-Object { "/r:$_.dll" }
$exe = Join-Path $box 'P1Checks.exe'
& $compiler /nologo /warnaserror /codepage:65001 /utf8output /target:exe /platform:x64 /main:P1Checks "/out:$exe" @libs @files (Join-Path $PSScriptRoot 'P1Checks.cs')
if ($LASTEXITCODE) { throw 'P1 fixture compile failed' }
& $exe $box
if ($LASTEXITCODE) { throw 'P1 fixture failed' }
