#Requires -Version 5.1
param(
    [string]$Addon = (Join-Path $PSScriptRoot 'artifacts\addon'),
    [string]$Payload = (Join-Path $PSScriptRoot 'artifacts\verified-payload'),
    [string]$Setup = (Join-Path $PSScriptRoot 'artifacts\TabletDisplay-Stage2A-Verified-Setup.exe')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$lab = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot ("artifacts\check-" + [guid]::NewGuid().ToString('N')))).FullName
$env:TEMP = $env:TMP = $lab
$installer = Join-Path (Resolve-Path -LiteralPath $Payload) 'Install.ps1'
$archive = Join-Path (Resolve-Path -LiteralPath $Addon) 'TabletDisplay-VirtualCamera-win-x64.zip'
$sums = Join-Path $Addon 'SHA256SUMS.txt'
$beforeHosts = @(Get-Process TabletCameraHost -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id | Sort-Object)
$setup = (Resolve-Path -LiteralPath $Setup).Path

function Check($ok, [string]$label) {
    if (!$ok) { throw "FAIL $label" }
    "PASS $label"
}

function Run-Installer([string]$Box, [string[]]$Arguments = @(), [int]$ExpectedExit = 0) {
    $ErrorActionPreference = 'Continue'
    $output = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer -IsolatedRoot $Box @Arguments 2>&1
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    $output | Out-File (Join-Path $Box 'installer.log') -Append -Encoding UTF8
    if ($code -ne $ExpectedExit) { throw "Installer returned $code. Expected $ExpectedExit. $output" }
}

function Read-State([string]$Box) {
    Get-Content -LiteralPath (Join-Path $Box 'standin-state.json') -Raw | ConvertFrom-Json
}

function Write-State([string]$Box, $State) {
    $State | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $Box 'standin-state.json') -Encoding UTF8
}

function Hashes([string]$Directory) {
    (Get-ChildItem -LiteralPath $Directory -Recurse -File | Sort-Object FullName | Get-FileHash |
        ForEach-Object { "$($_.Path) $($_.Hash)" }) -join [Environment]::NewLine
}

$sha = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
Check (@(Get-Content -LiteralPath $sums | Where-Object { $_ -eq "$sha  TabletDisplay-VirtualCamera-win-x64.zip" }).Count -eq 1) 'real ZIP checksum matches SHA256SUMS'
Check (!(Test-Path -LiteralPath (Join-Path $Payload 'app\virtual-camera')) -and
    !(Test-Path -LiteralPath (Join-Path $Payload 'windowsdesktop-runtime-win-x64.exe')) -and
    (Test-Path -LiteralPath (Join-Path $Payload 'app\CameraPreview.exe'))) 'extracted main setup contains console and omits camera and runtime'
foreach ($file in 'installer/Stage-Dependencies.ps1','installer/Build-Setup.ps1','installer/Build-VirtualCameraAddon.ps1','installer/Install.ps1',
        'installer/CameraAddon.ps1','installer/CameraDesktopRuntime.ps1','installer/Install-VirtualCameraAddon.ps1','stage1/Check.ps1','stage1/Measure.ps1','stage2a/Check.ps1') {
    $tokens = $null
    $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root $file), [ref]$tokens, [ref]$errors)
    Check ($errors.Count -eq 0) "PowerShell AST $file"
}
$html = [IO.File]::ReadAllText((Join-Path $root 'ControlPanel.html'))
$scripts = [regex]::Matches($html, '(?is)<script\b[^>]*>(.*?)</script>')
Check ($scripts.Count -gt 0) 'inline console JavaScript exists'
for ($i = 0; $i -lt $scripts.Count; $i++) {
    $inline = Join-Path $lab "inline-$i.js"
    [IO.File]::WriteAllText($inline, $scripts[$i].Groups[1].Value)
    & node --check $inline
    Check ($LASTEXITCODE -eq 0) "node --check ControlPanel.html script $i"
}
& node --check (Join-Path $PSScriptRoot 'release-fixture.js')
Check ($LASTEXITCODE -eq 0) 'node --check release-fixture.js'

$sources = 'AppVersion.cs','PowerShellProcess.cs','WindowsEnvironment.cs','DiagnosticReport.cs','DiagnosticUploader.cs','ReleaseUpdateManager.cs','CameraPreview.cs','CameraAddonManager.cs','MicAddonManager.cs','MicReturnSession.cs','ControlPanel.cs','ScreenArrangement.cs','MonitorProbe.cs','DisplayPaths.cs','NearbyDevices.cs',
    'AudioFollowDisplay.cs','LiveAudioHostClient.cs','installer\AudioDefaultEndpoints.cs' | ForEach-Object { Join-Path $root $_ }
$references = '/r:System.Drawing.dll','/r:System.Management.dll','/r:System.Windows.Forms.dll','/r:System.Security.dll','/r:System.Web.dll','/r:System.Web.Extensions.dll',
    '/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll'
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /codepage:65001 /warnaserror /target:winexe /platform:x64 "/out:$lab\CameraPreview.exe" @references @sources
Check ($LASTEXITCODE -eq 0) 'csc /warnaserror CameraPreview.exe'

$apiSocket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$apiSocket.Start()
$apiPort = $apiSocket.LocalEndpoint.Port
$apiFixture = Join-Path $lab 'ControlPanel.Fixture.cs'
$panel = Join-Path $root 'ControlPanel.cs'
$source = [IO.File]::ReadAllText($panel)
if ([regex]::Matches($source,'127\.0\.0\.1:47998').Count -ne 2) { throw 'Update fixture port substitutions.' }
[IO.File]::WriteAllText($apiFixture, $source.Replace('127.0.0.1:47998', "127.0.0.1:$apiPort"))
$fixtureSources = @($sources | Where-Object { $_ -ne $panel }) + $apiFixture + (Join-Path $PSScriptRoot 'CameraAddonChecks.cs')
$testExe = Join-Path $lab 'CameraAddonChecks.exe'
try {
    & $csc /nologo /codepage:65001 /warnaserror /target:exe /platform:x64 /main:CameraAddonChecks "/out:$testExe" @references @fixtureSources
    Check ($LASTEXITCODE -eq 0) 'compile real control routes with isolated port'
} finally { $apiSocket.Stop() }

$portFile = Join-Path $lab 'release.port'
$fixtureJs = Join-Path $PSScriptRoot 'release-fixture.js'
$fixtureArgs = '"{0}" "{1}" "{2}" "{3}"' -f $fixtureJs,$portFile,$archive,(Resolve-Path -LiteralPath $sums).Path
$server = Start-Process -FilePath node.exe -ArgumentList $fixtureArgs -WindowStyle Hidden -PassThru
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while (!(Test-Path -LiteralPath $portFile)) {
        if ($server.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'Loopback release fixture failed to start.' }
        Start-Sleep -Milliseconds 20
    }
    & $testExe $lab $installer (Get-Content -LiteralPath $portFile -Raw) $apiPort
    if ($LASTEXITCODE) { throw "CameraAddonChecks failed ($LASTEXITCODE)." }
} finally { if (!$server.HasExited) { Stop-Process -Id $server.Id } }

$appRelative = 'ProgramFiles\TabletDisplay'
$legacyCamera = 'virtual-camera\Source\VCamNetSampleSource.comhost.dll'
$hostCamera = 'virtual-camera\Host\bin\Release\net8.0-windows\TabletCameraHost.exe'
$receipt = 'virtual-camera-addon.json'
$installed = Join-Path $lab "redirect\$appRelative"
$record = Get-Content -LiteralPath (Join-Path $installed $receipt) -Raw | ConvertFrom-Json
Check ($record.owner -eq 'XIA020/screen-extension' -and $record.source -eq 'loopback-fixture' -and
    $record.sha256 -eq $sha -and $record.version -eq '0.2.0' -and [DateTime]::Parse($record.installedAtUtc)) 'ownership receipt records archive, version, source and timestamp'
Check ((Read-State (Join-Path $lab 'redirect')).comRegistrations -contains (Join-Path $installed $legacyCamera)) 'isolated install registers camera COM with stand-in'

$fresh = Join-Path $lab 'fresh'
$freshApp = Join-Path $fresh $appRelative
$original = Join-Path $fresh 'ProgramFiles\TabletDisplaySunshine'
$config = Join-Path $original 'config'
$null = New-Item -ItemType Directory -Path (Join-Path $config 'credentials') -Force
'cert-fixture' | Set-Content -LiteralPath (Join-Path $config 'credentials\cacert.pem')
'key-fixture' | Set-Content -LiteralPath (Join-Path $config 'credentials\cakey.pem')
'{"apps":[]}' | Set-Content -LiteralPath (Join-Path $config 'apps.json')
'{"root":{"named_devices":[]}}' | Set-Content -LiteralPath (Join-Path $config 'sunshine_state.json')
Write-State $fresh @{
    firewallRules = @()
    processes = @()
    defaultAudioEndpoints = @('RenderConsole','RenderMedia','RenderCommunications','CaptureConsole','CaptureMedia','CaptureCommunications')
    faultInjection = @{}
}
Run-Installer $fresh @('-InstallerSource',$setup)
$state = Read-State $fresh
Check ((Test-Path -LiteralPath (Join-Path $freshApp 'CameraPreview.exe')) -and
    !(Test-Path -LiteralPath (Join-Path $freshApp 'virtual-camera')) -and !$state.comRegistrations -and
    !($state.history -match 'regsvr32|desktop-runtime|Register-Com')) 'clean isolated install keeps console and performs no .NET or camera COM installation'

foreach ($branch in 'managed','prototype') {
    $box = Join-Path $lab $branch
    $app = if ($branch -eq 'managed') { Join-Path $box $appRelative } else { Join-Path $box 'Projects\TabletDisplayLauncher' }
    $sun = if ($branch -eq 'managed') { Join-Path $box 'ProgramFiles\TabletDisplaySunshine' } else { Join-Path $box 'Sunshine2' }
    $cfg = Join-Path $sun 'config'
    $dll = Join-Path $app $legacyCamera
    $hostExe = Join-Path $app $hostCamera
    $null = New-Item -ItemType Directory -Path (Split-Path $dll),(Split-Path $hostExe),$cfg,(Join-Path $sun 'tools') -Force
    foreach ($name in 'CameraPreview.exe','ControlPanel.html','launch.ps1','pairing-secret','user-config.txt') {
        "legacy-$name" | Set-Content -LiteralPath (Join-Path $app $name)
    }
    'legacy-com-bytes' | Set-Content -LiteralPath $dll
    'legacy-camera-host-bytes' | Set-Content -LiteralPath $hostExe
    'sunshine-fixture' | Set-Content -LiteralPath (Join-Path $sun 'sunshine.exe')
    'port = 48989' | Set-Content -LiteralPath (Join-Path $cfg 'sunshine.conf')
    $profile = if ($branch -eq 'managed') { 'managed.json' } else { 'existing-sunshine.json' }
    @{sunshineConfig = Join-Path $cfg 'sunshine.conf'} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $app $profile)
    Write-State $box @{
        service = @{Exists=$true; PathName='"{0}"' -f (Join-Path $sun 'tools\sunshinesvc.exe'); Status='Running'}
        firewallRules = @()
        comRegistrations = @($dll)
        processes = @()
        defaultAudioEndpoints = @('RenderConsole','RenderMedia','RenderCommunications','CaptureConsole','CaptureMedia','CaptureCommunications')
        faultInjection = @{}
    }
    $before = Hashes (Join-Path $app 'virtual-camera')
    Run-Installer $box @('-InstallerSource',$setup,'-LegacyFixture')
    $after = Read-State $box
    Check ((Hashes (Join-Path $app 'virtual-camera')) -eq $before -and $after.comRegistrations -contains $dll -and
        !($after.history -match 'Unregister-Com') -and (Test-Path -LiteralPath (Join-Path $app 'Install-VirtualCameraAddon.ps1'))) "$branch upgrade preserves legacy camera bytes and COM"
}

'paired-fixture' | Set-Content -LiteralPath (Join-Path $freshApp 'pairing-secret')
'user-config-fixture' | Set-Content -LiteralPath (Join-Path $freshApp 'user-config.txt')
$pairHash = (Get-FileHash -LiteralPath (Join-Path $freshApp 'pairing-secret')).Hash
$userHash = (Get-FileHash -LiteralPath (Join-Path $freshApp 'user-config.txt')).Hash
Run-Installer $fresh @('-InstallVirtualCameraAddon','-AddonArchive',$archive,'-ExpectedSha256',$sha)
Run-Installer $fresh @('-Uninstall')
$state = Read-State $fresh
Check (!(Test-Path -LiteralPath (Join-Path $freshApp 'virtual-camera')) -and !(Test-Path -LiteralPath (Join-Path $freshApp $receipt)) -and
    !$state.comRegistrations -and ($state.history -match '^Unregister-Com:') -and
    (Get-FileHash -LiteralPath (Join-Path $freshApp 'pairing-secret')).Hash -eq $pairHash -and
    (Get-FileHash -LiteralPath (Join-Path $freshApp 'user-config.txt')).Hash -eq $userHash) 'full isolated uninstall unregisters and removes addon while retaining pairing and user configuration'

. (Join-Path $root 'installer\CameraAddon.ps1')
$rollbackApp = Join-Path $lab 'rollback-app'
$null = New-Item -ItemType Directory -Path $rollbackApp
$registrationMarker = Join-Path $rollbackApp 'fixture-registration'
$panelProductVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($setup).ProductVersion
$compatibilityVersion = if ($panelProductVersion -match '^0\.4\.[12](?:-beta\.[1-9][0-9]*)?$') { '0.4.0' } else { $panelProductVersion }
try {
    Install-CameraAddon $rollbackApp $archive $sha {
        param($dll)
        if (!(Test-Path -LiteralPath $dll -PathType Leaf)) { throw 'COM DLL not deployed to its final path' }
        $dll | Set-Content -LiteralPath $registrationMarker
        throw 'Injected registration failure'
    } {
        Remove-Item -LiteralPath $registrationMarker
    } {} 'rollback-fixture' -PanelVersion $panelProductVersion
    throw 'Expected installation failure'
} catch {
    Check ($_.Exception.Message -eq 'Injected registration failure') 'registration failure propagated'
}
Check (!(Get-ChildItem -LiteralPath $rollbackApp -Force)) 'failed registration rolls back COM stand-in and every staged file'

$tamperedManifestArchive = Join-Path $lab 'manifest-tampered.zip'
Copy-Item -LiteralPath $archive -Destination $tamperedManifestArchive
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($tamperedManifestArchive, 'Update')
try {
    $entry = $zip.GetEntry('virtual-camera-addon-manifest.json')
    $reader = [IO.StreamReader]::new($entry.Open())
    try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    Check ($manifest.minPanelVersion -eq '0.2.0' -and
        $manifest.maxPanelVersion -eq $compatibilityVersion) 'component manifest spans 0.2.0 through the deployed panel version'
    $originalManifestHash = $manifest.files[0].sha256
    $manifest.files[0].sha256 = '0' * 64
    $entry.Delete()
    $writer = [IO.StreamWriter]::new($zip.CreateEntry('virtual-camera-addon-manifest.json').Open())
    try { $writer.Write(($manifest | ConvertTo-Json -Depth 5)) } finally { $writer.Dispose() }
} finally { $zip.Dispose() }
$manifestSha = (Get-FileHash -LiteralPath $tamperedManifestArchive).Hash
try {
    Install-CameraAddon $rollbackApp $tamperedManifestArchive $manifestSha { throw 'Unexpected registration' } {} { throw 'Unexpected runtime installation' } 'manifest-fixture' -PanelVersion $panelProductVersion
    throw 'Expected manifest rejection'
} catch {
    Check ($_.Exception.Message -match 'Component checksum mismatch') 'inner file checksum enforced independently of valid ZIP SHA-256'
}
Check (!(Get-ChildItem -LiteralPath $rollbackApp -Force)) 'manifest rejection leaves no partial files'

foreach ($invalid in $null,'0.3.0-rc.1') {
    try {
        Install-CameraAddon $rollbackApp $archive $sha { throw 'Unexpected registration' } {} { throw 'Unexpected runtime installation' } 'version-fixture' -PanelVersion $invalid
        throw 'Expected version rejection'
    } catch {
        Check ($_.Exception.Message -match '^Invalid panel version') 'missing or invalid panel version fails closed'
    }
}
Check (!(Get-ChildItem -LiteralPath $rollbackApp -Force)) 'unknown panel version leaves no partial files'

$zip = [IO.Compression.ZipFile]::Open($tamperedManifestArchive, 'Update')
try {
    $manifest.maxPanelVersion = '0.2.0'
    $manifest.files[0].sha256 = $originalManifestHash
    $zip.GetEntry('virtual-camera-addon-manifest.json').Delete()
    $writer = [IO.StreamWriter]::new($zip.CreateEntry('virtual-camera-addon-manifest.json').Open())
    try { $writer.Write(($manifest | ConvertTo-Json -Depth 5)) } finally { $writer.Dispose() }
} finally { $zip.Dispose() }
$legacySha = (Get-FileHash -LiteralPath $tamperedManifestArchive).Hash
$legacyStage = Join-Path $lab 'legacy-stage'
$null = New-Item -ItemType Directory -Path $legacyStage
Check ((Expand-VerifiedCameraArchive $tamperedManifestArchive $legacySha $legacyStage ([version]'0.3.0')) -eq '0.2.0') '0.3 panel accepts legacy 0.2.0-only camera archive'

$redirectedApp = Join-Path $lab 'linked-app'
$null = New-Item -ItemType Junction -Path $redirectedApp -Target $rollbackApp
try {
    try {
        Install-CameraAddon $redirectedApp $archive $sha { throw 'Unexpected registration' } {} {} 'path-fixture'
        throw 'Expected reparse rejection'
    } catch {
        Check ($_.Exception.Message -match 'Reparse point rejected') 'target reparse point rejected'
    }
    Check (!(Get-ChildItem -LiteralPath $rollbackApp -Force)) 'reparse target left untouched'
} finally { [IO.Directory]::Delete($redirectedApp) }

$afterHosts = @(Get-Process TabletCameraHost -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id | Sort-Object)
Check (($beforeHosts -join ',') -eq ($afterHosts -join ',')) 'isolated suite leaves local camera host processes undisturbed'
"Artifacts: $lab"
