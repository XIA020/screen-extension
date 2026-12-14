#Requires -Version 5.1
param(
    [string]$Setup = (Join-Path $PSScriptRoot 'artifacts\verified\TabletDisplay-Setup.exe'),
    [string]$OldPanel = (Join-Path $PSScriptRoot '..\stage2a\artifacts\verified-payload\app\CameraPreview.exe')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$lab = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot ('artifacts\check-' + [Guid]::NewGuid().ToString('N'))) -Force).FullName
$env:TEMP = $env:TMP = $lab
$setupPath = (Resolve-Path -LiteralPath $Setup).Path
$oldPanelPath = (Resolve-Path -LiteralPath $OldPanel).Path
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

function Confirm($Condition, [string]$Label) {
    if (!$Condition) { throw "FAIL $Label" }
    "PASS $Label"
}

$scripts = @(git -C $root ls-files --cached --others --exclude-standard -- '*.ps1' | Sort-Object -Unique)
foreach ($file in $scripts) {
    $parseErrors = $null
    $tokens = $null
    $null = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root $file), [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count) { throw "$file AST: $parseErrors" }
}
Confirm ($scripts.Count -gt 0) "PowerShell AST $($scripts.Count) scripts"
$html = [IO.File]::ReadAllText((Join-Path $root 'ControlPanel.html'))
$inline = [regex]::Matches($html, '(?is)<script\b[^>]*>(.*?)</script>')
Confirm ($inline.Count -gt 0) 'ControlPanel.html contains inline JavaScript'
for ($i = 0; $i -lt $inline.Count; $i++) {
    $path = Join-Path $lab "inline-$i.js"
    [IO.File]::WriteAllText($path,$inline[$i].Groups[1].Value)
    & node --check $path
    Confirm ($LASTEXITCODE -eq 0) "node --check ControlPanel.html script $i"
}
$fixture = Join-Path $lab 'release-fixture.js'
$fixtureSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'release-fixture.js'))
[IO.File]::WriteAllText($fixture, $fixtureSource.Replace('v0.4.4','v0.4.5').Replace('v0.4.3','v0.4.4').Replace('v0.4.2','v0.4.3'))
& node --check $fixture
Confirm ($LASTEXITCODE -eq 0) 'node --check release-fixture.js'
$uiCheck = Join-Path $PSScriptRoot 'check-ui.js'
& node --check $uiCheck
Confirm ($LASTEXITCODE -eq 0) 'node --check check-ui.js'
& node $uiCheck (Join-Path $root 'ControlPanel.html')
if ($LASTEXITCODE) { throw 'Offline UI checks failed.' }

$files = 'AppVersion.cs','PowerShellProcess.cs','WindowsEnvironment.cs','DiagnosticReport.cs','DiagnosticUploader.cs','ReleaseUpdateManager.cs','CameraPreview.cs','CameraAddonManager.cs','MicAddonManager.cs','MicReturnSession.cs','ControlPanel.cs',
    'ScreenArrangement.cs','MonitorProbe.cs','DisplayPaths.cs','NearbyDevices.cs','AudioFollowDisplay.cs',
    'LiveAudioHostClient.cs','installer\AudioDefaultEndpoints.cs' | ForEach-Object { Join-Path $root $_ }
$refs = '/r:System.Drawing.dll','/r:System.Management.dll','/r:System.Windows.Forms.dll','/r:System.Security.dll','/r:System.Web.dll',
    '/r:System.Web.Extensions.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll'
& $csc /nologo /codepage:65001 /warnaserror /target:winexe /platform:x64 "/out:$lab\CameraPreview.exe" @refs @files
Confirm ($LASTEXITCODE -eq 0) 'csc /warnaserror CameraPreview.exe'
$stubSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'InstallerStub.cs'))
$stub = Join-Path $lab 'InstallerStub.cs'
[IO.File]::WriteAllText($stub, $stubSource.Replace('0.4.3','0.4.4'))
& $csc /nologo /codepage:65001 /warnaserror /target:exe /platform:anycpu "/out:$lab\InstallerStub.exe" $stub
Confirm ($LASTEXITCODE -eq 0) 'compile AnyCPU unsigned update fixture'

$apiSocket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$apiSocket.Start()
try {
    $apiPort = $apiSocket.LocalEndpoint.Port
    $panel = Join-Path $root 'ControlPanel.cs'
    $fixturePanel = Join-Path $lab 'ControlPanel.Fixture.cs'
    $source = [IO.File]::ReadAllText($panel)
    if ([regex]::Matches($source,'127\.0\.0\.1:47998').Count -ne 2) { throw 'Update fixture port substitutions.' }
    $cleanup = 'if (!Monitor.TryEnter(connectLifecycle)) return -1;'
    if ([regex]::Matches($source, [regex]::Escape($cleanup)).Count -ne 1) { throw 'Orphan cleanup fixture substitution.' }
    $source = $source.Replace($cleanup, 'if (ReleaseUpdateChecks.IsOrphanFixture) return ReleaseUpdateChecks.RemoveFixtureOrphans(); ' + $cleanup)
    [IO.File]::WriteAllText($fixturePanel, $source.Replace('127.0.0.1:47998', "127.0.0.1:$apiPort"))
    $sources = @($files | Where-Object { $_ -ne $panel }) + $fixturePanel + (Join-Path $PSScriptRoot 'ReleaseUpdateChecks.cs')
    & $csc /nologo /codepage:65001 /warnaserror /target:exe /platform:x64 /main:ReleaseUpdateChecks "/out:$lab\ReleaseUpdateChecks.exe" @refs @sources
    Confirm ($LASTEXITCODE -eq 0) 'compile production HTTP routes against private fixture port'
} finally { $apiSocket.Stop() }

$portFile = Join-Path $lab 'release.port'
$argsForNode = '"{0}" "{1}" "{2}"' -f $fixture,$portFile,(Join-Path $lab 'InstallerStub.exe')
$server = Start-Process node.exe -ArgumentList $argsForNode -WindowStyle Hidden -PassThru
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while (!(Test-Path -LiteralPath $portFile)) {
        if ($server.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'Loopback release fixture failed to start.' }
        Start-Sleep -Milliseconds 20
    }
    $routeResults = & "$lab\ReleaseUpdateChecks.exe" $lab (Get-Content -LiteralPath $portFile -Raw) $apiPort
    $routeExit = $LASTEXITCODE
    $routeResults | Where-Object { $_ -notlike 'STATE_VERSION *' }
    if ($routeExit) { throw "ReleaseUpdateChecks failed ($routeExit)." }
    Confirm ($routeResults -ccontains 'STATE_VERSION 0.4.3') 'GET /state returns version 0.4.3'
} finally { if (!$server.HasExited) { Stop-Process -Id $server.Id } }

# Read the real setup resource without starting the elevated setup entry point.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$assembly = [Reflection.Assembly]::LoadFile($setupPath)
$archive = [IO.Compression.ZipArchive]::new($assembly.GetManifestResourceStream('payload.zip'))
$payload = Join-Path $lab 'payload'
try { [IO.Compression.ZipFileExtensions]::ExtractToDirectory($archive,$payload) } finally { $archive.Dispose() }
$extractedPanel = Join-Path $payload 'app\CameraPreview.exe'
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($extractedPanel).ProductVersion
$setupVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($setupPath).ProductVersion
Confirm ($version -eq '0.4.3' -and $version -eq $setupVersion -and $version -eq [Diagnostics.FileVersionInfo]::GetVersionInfo("$lab\CameraPreview.exe").ProductVersion) "one embedded version $version"
Confirm (!(Test-Path -LiteralPath (Join-Path $payload 'app\virtual-camera')) -and
    !(Get-ChildItem -LiteralPath $payload -Recurse -File -Filter '*windowsdesktop-runtime*')) 'default setup omits camera component and .NET desktop runtime'
$setupHash = (Get-FileHash -LiteralPath $setupPath).Hash
"SETUP $((Get-Item -LiteralPath $setupPath).Length) bytes SHA-256 $setupHash"

$installer = Join-Path $payload 'Install.ps1'
$installerAst = [Management.Automation.Language.Parser]::ParseFile($installer, [ref]$null, [ref]$null)
$linkHelper = $installerAst.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Initialize-UnicodeShellLink'
}, $true)
. ([scriptblock]::Create($linkHelper.Extent.Text))
Initialize-UnicodeShellLink
$regKey = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay'
function Run-Upgrade([string]$Box, [int]$ExpectedExit) {
    $ErrorActionPreference = 'Continue'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer -IsolatedRoot $Box -LegacyFixture -InstallerSource $setupPath -ReleaseUpdate 2>&1 |
        Out-File -LiteralPath (Join-Path $Box 'install-output.txt') -Append -Encoding UTF8
    if ($LASTEXITCODE -ne $ExpectedExit) {
        throw "Unexpected installer exit $LASTEXITCODE for $Box. See install-output.txt."
    }
}

foreach ($branch in 'managed','prototype','migrated') {
    $box = Join-Path $lab $branch
    $app = if ($branch -eq 'managed') { Join-Path $box 'ProgramFiles\TabletDisplay' } else { Join-Path $box 'Projects\TabletDisplayLauncher' }
    $sun = if ($branch -eq 'managed') { Join-Path $box 'ProgramFiles\TabletDisplaySunshine' } else { Join-Path $box 'Sunshine2' }
    $cfg = Join-Path $sun 'config\sunshine.conf'
    $normalService = Join-Path $sun 'tools\sunshinesvc.exe'
    $cameraHost = Join-Path $app 'virtual-camera\Host\bin\Release\net8.0-windows\TabletCameraHost.exe'
    $cameraCom = Join-Path $app 'virtual-camera\Source\VCamNetSampleSource.comhost.dll'
    $null = New-Item -ItemType Directory -Path (Split-Path $cameraHost),(Split-Path $cameraCom),(Split-Path $normalService),(Split-Path $cfg) -Force
    Copy-Item -LiteralPath $oldPanelPath -Destination (Join-Path $app 'CameraPreview.exe')
    foreach ($name in 'ControlPanel.html','launch.ps1','pairing-secret','device-names.json','audio-follow.json','user-data.txt','virtual-camera-addon.json') {
        "legacy-$name" | Set-Content -LiteralPath (Join-Path $app $name)
    }
    'fixture host bytes' | Set-Content -LiteralPath $cameraHost
    'fixture COM bytes' | Set-Content -LiteralPath $cameraCom
    'fixture sunshine bytes' | Set-Content -LiteralPath (Join-Path $sun 'sunshine.exe')
    'port = 48989' | Set-Content -LiteralPath $cfg
    $profile = if ($branch -eq 'managed') { 'managed.json' } else { 'existing-sunshine.json' }
    @{sunshineConfig=$cfg; userSetting='retain'} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $app $profile)
    $service = $normalService
    if ($branch -ne 'prototype') {
        @{
            originalServicePathName=$normalService; originalSunshineRoot=$sun; intent='migrate'; phase='verified'
            branch=$(if ($branch -eq 'managed') { 'managed' } else { 'local-prototype' })
        } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $app 'host-migration-journal.json')
        if ($branch -eq 'migrated') {
            Copy-Item -LiteralPath (Join-Path $payload 'app\live-audio-host') -Destination $app -Recurse
            $service = Join-Path $app 'live-audio-host\tools\sunshinesvc.exe'
        }
    }
    $preserved = @($cfg,$cameraHost,$cameraCom) + @(
        'pairing-secret','device-names.json','audio-follow.json','user-data.txt','virtual-camera-addon.json',$profile |
            ForEach-Object { Join-Path $app $_ })
    if ($branch -ne 'prototype') { $preserved += Join-Path $app 'host-migration-journal.json' }
    $before = @(Get-FileHash -LiteralPath $preserved)
    $standin = Join-Path $box 'standin-state.json'
    $oldState = @{
        service=@{ Exists=$true; PathName='"{0}"' -f $service; Status='Running' }
        firewallRules=@(); comRegistrations=@($cameraCom); processes=@(); activeStream=$true
        registry=@{ $regKey=@{ InstallLocation=$app; DisplayVersion='0.2.0' } }
    }
    $oldState | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $standin -Encoding UTF8
    if ($branch -eq 'managed') {
        $panelPath = Join-Path $app 'CameraPreview.exe'
        'unversioned console fixture' | Set-Content -LiteralPath $panelPath
        $unknownHash = (Get-FileHash -LiteralPath $panelPath).Hash
        $oldState.activeStream = $false
        $oldState.registry[$regKey].DisplayVersion = '999999999999.0.0'
        $oldState | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $standin -Encoding UTF8
        Run-Upgrade $box 1
        Confirm ((Get-FileHash -LiteralPath $panelPath).Hash -eq $unknownHash -and
            (Get-Content -LiteralPath (Join-Path $box 'install-output.txt') -Raw) -match 'Installed version cannot be verified') 'online update rejects unversioned console and unparseable registry before replacement'
        $oldState.registry[$regKey].DisplayVersion = '0.2.0'
        $oldState.activeStream = $true
        $oldState | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $standin -Encoding UTF8

        Copy-Item -LiteralPath (Join-Path $payload 'app\launch.cmd') -Destination $app
        $fixtureDesktop = Join-Path $box 'Desktop'
        $null = New-Item -ItemType Directory -Path $fixtureDesktop
        $desktopLink = Join-Path $fixtureDesktop '屏幕扩展控制台.lnk'
        [TabletDisplay.UnicodeShellLink]::Write($desktopLink, (Join-Path $app 'launch.cmd'), '', $app, $panelPath)
    }
    $oldHash = (Get-FileHash -LiteralPath (Join-Path $app 'CameraPreview.exe')).Hash
    Run-Upgrade $box 1
    $blocked = Get-Content -LiteralPath $standin -Raw | ConvertFrom-Json
    Confirm ($blocked.registry.$regKey.DisplayVersion -eq '0.2.0' -and
        (Get-FileHash -LiteralPath (Join-Path $app 'CameraPreview.exe')).Hash -eq $oldHash -and
        (Get-Content -LiteralPath (Join-Path $box 'install-output.txt') -Raw) -match 'Active stream detected') "$branch elevated guard rejects a newly active stream before replacement"

    $oldState.activeStream = $false
    $oldState | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $standin -Encoding UTF8
    Run-Upgrade $box 11
    if ($branch -eq 'managed') {
        $link = [TabletDisplay.UnicodeShellLink]::Read($desktopLink)
        Confirm ($link.TargetPath -eq $panelPath -and $link.Arguments -eq '--launch' -and
            $link.WorkingDirectory -eq $app -and $link.IconLocation -eq "$panelPath,0") 'owned desktop shortcut migrates during managed update using registry version fallback'
    }
    $after = Get-Content -LiteralPath $standin -Raw | ConvertFrom-Json
    $changed = @($before | Where-Object { (Get-FileHash -LiteralPath $_.Path).Hash -ne $_.Hash })
    Confirm ($changed.Count -eq 0) "$branch preserves $($before.Count) pairing/configuration/user/camera/journal files byte for byte"
    Confirm ($after.service.PathName -eq $oldState.service.PathName -and $after.service.Status -eq 'Running' -and
        $after.comRegistrations -contains $cameraCom) "$branch preserves Sunshine service mode and camera registration"
    foreach ($asset in 'TextFiles.ps1','build-info.txt') {
        $sourceAsset = Join-Path $payload ('app\' + $asset)
        Confirm ((Get-FileHash -LiteralPath (Join-Path $app $asset)).Hash -eq
            (Get-FileHash -LiteralPath $sourceAsset).Hash) "$branch installs new payload $asset"
    }
    Confirm ($after.registry.$regKey.DisplayVersion -eq $version -and
        (Get-FileHash -LiteralPath (Join-Path $app 'CameraPreview.exe')).Hash -eq (Get-FileHash -LiteralPath $extractedPanel).Hash -and
        (Get-FileHash -LiteralPath (Join-Path $app 'TabletDisplay-Setup.exe')).Hash -eq $setupHash) "$branch upgrades binaries and display version to $version"
    Run-Upgrade $box 1
    Confirm ((Get-Content -LiteralPath (Join-Path $box 'install-output.txt') -Raw) -match 'Update version is not newer') "$branch rejects reinstall of the same release"
}
"Artifacts: $lab"
