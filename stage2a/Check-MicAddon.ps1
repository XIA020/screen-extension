#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$lab = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot ('artifacts\mic-check-' + [Guid]::NewGuid().ToString('N'))) -Force).FullName
$env:TEMP = $env:TMP = $lab
$passCount = 0

function Check([bool]$Condition, [string]$Label) {
    if (!$Condition) { throw "FAIL $Label" }
    $script:passCount++
    "PASS $Label"
}

try {
    # 1. PowerShell AST checks for all mic add-on scripts
    foreach ($file in 'installer/MicAddon.ps1','installer/Install-VirtualMicAddon.ps1','installer/Build-MicAddon.ps1','installer/Build-Setup.ps1','installer/Install.ps1','installer/HostPorts.ps1','stage2a/Check-MicAddon.ps1') {
        $tokens = $null
        $errors = $null
        $null = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root $file), [ref]$tokens, [ref]$errors)
        Check ($errors.Count -eq 0) "PowerShell AST $file"
    }

    # 2. Inline ControlPanel.html JS syntax + offline UI check
    $html = [IO.File]::ReadAllText((Join-Path $root 'ControlPanel.html'))
    $scripts = [regex]::Matches($html, '(?is)<script\b[^>]*>(.*?)</script>')
    Check ($scripts.Count -gt 0) 'ControlPanel.html inline script present'
    for ($i = 0; $i -lt $scripts.Count; $i++) {
        $jsPath = Join-Path $lab "inline-$i.js"
        [IO.File]::WriteAllText($jsPath, $scripts[$i].Groups[1].Value)
        & node --check $jsPath
        Check ($LASTEXITCODE -eq 0) "node --check ControlPanel.html script $i"
    }
    & node (Join-Path $root 'stage2b\check-ui.js') (Join-Path $root 'ControlPanel.html')
    Check ($LASTEXITCODE -eq 0) 'stage2b/check-ui.js offline UI checks (including mic toolbar)'

    # 3. Build candidate mic add-on ZIP via Build-MicAddon.ps1
    $builtDir = Join-Path $lab 'built-mic-addon'
    $archive = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $root 'installer\Build-MicAddon.ps1') -Destination $builtDir
    Check ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $archive -PathType Leaf)) 'Build-MicAddon.ps1 compiles DLL (/warnaserror) and builds candidate ZIP'

    . (Join-Path $root 'installer\MicAddon.ps1')
    $sha = Get-MicFileSha256 $archive
    $sumsPath = Join-Path $builtDir 'SHA256SUMS.txt'
    $sumsLines = @(Get-Content -LiteralPath $sumsPath)
    Check (($sumsLines -contains "$sha  TabletDisplay-VirtualMic-win-x64.zip")) 'candidate ZIP SHA-256 matches SHA256SUMS.txt'

    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $entryNames = @($zip.Entries | ForEach-Object { $_.FullName } | Sort-Object)
        Check (($entryNames -join ',') -eq 'LICENSE,manifest.json,TabletDisplay.MicAddon.dll') 'candidate ZIP contains strictly LICENSE, manifest.json, TabletDisplay.MicAddon.dll (no drivers or scripts)'
    } finally { $zip.Dispose() }

    # 4. Stand-in install, upgrade rollback, bad archives, path traversal, reparse point, uninstall
    $standinApp = (New-Item -ItemType Directory -Path (Join-Path $lab 'standin-app')).FullName
    $standinUserData = (New-Item -ItemType Directory -Path (Join-Path $lab 'standin-userdata')).FullName
    'keep-pair' | Set-Content -LiteralPath (Join-Path $standinApp 'pairing-secret')
    'keep-follow' | Set-Content -LiteralPath (Join-Path $standinUserData 'audio-follow.json')
    '{"GainDb":3}' | Set-Content -LiteralPath (Join-Path $standinUserData 'mic-addon-settings.json')
    'fake-tls-key' | Set-Content -LiteralPath (Join-Path $standinUserData 'mic-tls-identity.dpapi')

    $installedVer = Install-MicAddon $standinApp $archive $sha 'offline-fixture' '0.4.1'
    Check ($installedVer -eq '0.1.0' -and
        (Test-Path -LiteralPath (Join-Path $standinApp 'virtual-mic\TabletDisplay.MicAddon.dll') -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $standinApp 'virtual-mic\manifest.json') -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $standinApp 'virtual-mic-addon.json') -PathType Leaf)) 'stand-in fresh install deploys DLL, manifest, LICENSE and receipt'

    $dllHashBeforeUpgrade = Get-MicFileSha256 (Join-Path $standinApp 'virtual-mic\TabletDisplay.MicAddon.dll')
    $receiptBeforeUpgrade = Get-MicFileSha256 (Join-Path $standinApp 'virtual-mic-addon.json')

    # Upgrade failure rollback restores previous version byte-for-byte
    $rollbackTriggered = $false
    try {
        $null = Install-MicAddon $standinApp $archive $sha 'upgrade-rollback-fixture' '0.4.1' $null {
            param($dir, $rcpt)
            throw 'Injected post-swap failure'
        }
    } catch {
        $rollbackTriggered = $_.Exception.Message -eq 'Injected post-swap failure'
    }
    Check ($rollbackTriggered -and
        (Get-MicFileSha256 (Join-Path $standinApp 'virtual-mic\TabletDisplay.MicAddon.dll')) -eq $dllHashBeforeUpgrade -and
        (Get-MicFileSha256 (Join-Path $standinApp 'virtual-mic-addon.json')) -eq $receiptBeforeUpgrade) 'failed upgrade rolls back to previous add-on byte-for-byte'

    # Unknown files and changed binaries invalidate the complete add-on inventory.
    $extra = Join-Path $standinApp 'virtual-mic\extra.txt'
    'keep' | Set-Content $extra
    try { Remove-MicAddon $standinApp; throw 'unexpected removal' }
    catch { Check ($_ -match 'TD_RETAINED' -and (Test-Path $extra)) 'unknown file retained' }
    [IO.File]::Delete($extra)
    $binary = Join-Path $standinApp 'virtual-mic\TabletDisplay.MicAddon.dll'
    $bytes = [IO.File]::ReadAllBytes($binary)
    'replacement' | Set-Content $binary
    try { Remove-MicAddon $standinApp; throw 'unexpected removal' }
    catch { Check ($_ -match 'TD_RETAINED' -and (Get-Content $binary) -eq 'replacement') 'replaced DLL retained' }
    [IO.File]::WriteAllBytes($binary,$bytes)
    Remove-MicAddon $standinApp $standinUserData
    Check (!(Test-Path -LiteralPath (Join-Path $standinApp 'virtual-mic')) -and
        !(Test-Path -LiteralPath (Join-Path $standinApp 'virtual-mic-addon.json')) -and
        (Test-Path -LiteralPath (Join-Path $standinUserData 'mic-addon-settings.json')) -and
        (Test-Path -LiteralPath (Join-Path $standinUserData 'mic-tls-identity.dpapi')) -and
        (Test-Path -LiteralPath (Join-Path $standinApp 'pairing-secret')) -and
        (Test-Path -LiteralPath (Join-Path $standinUserData 'audio-follow.json'))) 'uninstall removes only verified add-on and retains user files'

    # Bad ZIP SHA-256 rejected
    $badShaRejected = $false
    try { $null = Install-MicAddon $standinApp $archive ('0' * 64) 'bad-sha' '0.4.1' }
    catch { $badShaRejected = $_.Exception.Message -match 'Archive checksum mismatch' }
    Check ($badShaRejected -and !(Test-Path -LiteralPath (Join-Path $standinApp 'virtual-mic'))) 'outer ZIP SHA-256 mismatch rejected cleanly'

    # Tampered inner DLL hash rejected even with valid outer ZIP SHA-256
    $tamperedZip = Join-Path $lab 'tampered-inner.zip'
    Copy-Item -LiteralPath $archive -Destination $tamperedZip
    $z = [IO.Compression.ZipFile]::Open($tamperedZip, 'Update')
    try {
        $mEntry = $z.GetEntry('manifest.json')
        $r = [IO.StreamReader]::new($mEntry.Open(), [Text.Encoding]::UTF8)
        try { $m = $r.ReadToEnd() | ConvertFrom-Json } finally { $r.Dispose() }
        $m.files[0].sha256 = 'A' * 64
        $mEntry.Delete()
        $w = [IO.StreamWriter]::new($z.CreateEntry('manifest.json').Open(), [Text.UTF8Encoding]::new($false))
        try { $w.Write(($m | ConvertTo-Json -Depth 5)) } finally { $w.Dispose() }
    } finally { $z.Dispose() }
    $tamperedSha = Get-MicFileSha256 $tamperedZip
    $innerRejected = $false
    try { $null = Install-MicAddon $standinApp $tamperedZip $tamperedSha 'tampered-inner' '0.4.1' }
    catch { $innerRejected = $_.Exception.Message -match 'Component checksum mismatch' }
    Check ($innerRejected -and !(Test-Path -LiteralPath (Join-Path $standinApp 'virtual-mic'))) 'inner file SHA-256 tampering rejected with no partial files'

    # Path traversal rejected
    $traversalZip = Join-Path $lab 'traversal.zip'
    Copy-Item -LiteralPath $archive -Destination $traversalZip
    $z = [IO.Compression.ZipFile]::Open($traversalZip, 'Update')
    try {
        $w = [IO.StreamWriter]::new($z.CreateEntry('../escape.txt').Open())
        try { $w.Write('bad') } finally { $w.Dispose() }
    } finally { $z.Dispose() }
    $traversalRejected = $false
    try { $null = Install-MicAddon $standinApp $traversalZip (Get-MicFileSha256 $traversalZip) 'traversal' '0.4.1' }
    catch { $traversalRejected = $_.Exception.Message -match 'Path traversal rejected' }
    Check $traversalRejected 'path traversal entry in ZIP rejected'

    # Forbidden script/driver file in ZIP rejected
    $scriptZip = Join-Path $lab 'extra-script.zip'
    Copy-Item -LiteralPath $archive -Destination $scriptZip
    $z = [IO.Compression.ZipFile]::Open($scriptZip, 'Update')
    try {
        $w = [IO.StreamWriter]::new($z.CreateEntry('SteamStreamingMicrophone.sys').Open())
        try { $w.Write('forbidden-driver') } finally { $w.Dispose() }
    } finally { $z.Dispose() }
    $extraRejected = $false
    try { $null = Install-MicAddon $standinApp $scriptZip (Get-MicFileSha256 $scriptZip) 'extra-driver' '0.4.1' }
    catch { $extraRejected = $_.Exception.Message -match 'Unexpected archive entry rejected' }
    Check $extraRejected 'unauthorized driver/script binary in ZIP rejected'

    # Incompatible panel version rejected
    $incompatRejected = $false
    try { $null = Install-MicAddon $standinApp $archive $sha 'version-mismatch' '0.3.0' }
    catch { $incompatRejected = $_.Exception.Message -match 'Incompatible mic add-on' }
    Check $incompatRejected 'incompatible older panel version 0.3.0 rejected'

    # Reparse point (junction) target rejected
    $junctionTarget = (New-Item -ItemType Directory -Path (Join-Path $lab 'junction-real')).FullName
    $junctionPath = Join-Path $lab 'junction-link'
    $null = New-Item -ItemType Junction -Path $junctionPath -Target $junctionTarget
    try {
        $reparseRejected = $false
        try { $null = Install-MicAddon $junctionPath $archive $sha 'reparse' '0.4.1' }
        catch { $reparseRejected = $_.Exception.Message -match 'Reparse point rejected' }
        Check ($reparseRejected -and !(Get-ChildItem -LiteralPath $junctionTarget -Force)) 'reparse point target rejected without touching real directory'
    } finally {
        [IO.Directory]::Delete($junctionPath)
    }

    # Driver provisioning plan check (ready vs missing official guidance)
    $planReady = Get-MicDriverProvisioningPlan -HasIndependentVirtualMic $true
    $planMissing = Get-MicDriverProvisioningPlan -HasIndependentVirtualMic $false -OverrideSteamDir (Join-Path $lab 'no-steam-here')
    Check ($planReady.Action -eq 'ready' -and $planMissing.Action -eq 'open-official-guide' -and
        $planMissing.OfficialLinks.Count -ge 2) 'compliant driver provisioning plan handles ready and missing-driver guidance'

    # 5. Compile & run C# offline unit + TLS + HTTP + diagnostics checks
    $installedDll = Join-Path $lab 'extracted-dll\TabletDisplay.MicAddon.dll'
    $null = New-Item -ItemType Directory -Path (Split-Path $installedDll) -Force
    $z = [IO.Compression.ZipFile]::OpenRead($archive)
    try { [IO.Compression.ZipFileExtensions]::ExtractToFile($z.GetEntry('TabletDisplay.MicAddon.dll'), $installedDll, $true) }
    finally { $z.Dispose() }

    $csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $apiSocket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $apiSocket.Start()
    $apiPort = $apiSocket.LocalEndpoint.Port
    try {
        $panelPath = Join-Path $root 'ControlPanel.cs'
        $panelFixture = Join-Path $lab 'ControlPanel.MicFixture.cs'
        $panelSource = [IO.File]::ReadAllText($panelPath)
        if ([regex]::Matches($panelSource, '127\.0\.0\.1:47998').Count -ne 2) { throw 'Expected 2 fixture port substitutions in ControlPanel.cs' }
        [IO.File]::WriteAllText($panelFixture, $panelSource.Replace('127.0.0.1:47998', "127.0.0.1:$apiPort"))

        $sources = @('AppVersion.cs','PowerShellProcess.cs','WindowsEnvironment.cs','DiagnosticReport.cs','DiagnosticUploader.cs',
            'ReleaseUpdateManager.cs','CameraPreview.cs','CameraAddonManager.cs','MicAddonManager.cs','MicReturnSession.cs',
            'ScreenArrangement.cs','MonitorProbe.cs','DisplayPaths.cs','NearbyDevices.cs','AudioFollowDisplay.cs',
            'LiveAudioHostClient.cs','installer\AudioDefaultEndpoints.cs' | ForEach-Object { Join-Path $root $_ }) +
            $panelFixture + (Join-Path $PSScriptRoot 'MicAddonChecks.cs')
        $refs = '/r:System.Drawing.dll','/r:System.Management.dll','/r:System.Windows.Forms.dll','/r:System.Security.dll',
            '/r:System.Web.dll','/r:System.Web.Extensions.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll'
        $checkExe = Join-Path $lab 'MicAddonChecks.exe'
        & $csc /nologo /codepage:65001 /utf8output /warnaserror /define:PANEL_HTTP_CHECKS /target:exe /platform:x64 /main:MicAddonChecks "/out:$checkExe" @refs @sources
        Check ($LASTEXITCODE -eq 0) 'compile MicAddonChecks.exe (/warnaserror /codepage:65001)'
    } finally { $apiSocket.Stop() }

    & $checkExe $lab $installedDll $apiPort
    if ($LASTEXITCODE -ne 0) { throw "MicAddonChecks.exe failed with exit code $LASTEXITCODE" }

    # 6. Android MicReturnTest offline bytecode compilation & execution
    $androidJar = 'D:\Android\platforms\android-34\android.jar'
    $javac = Get-Command javac.exe -ErrorAction SilentlyContinue
    if ($javac -and (Test-Path -LiteralPath $androidJar -PathType Leaf)) {
        $javaOut = (New-Item -ItemType Directory -Path (Join-Path $lab 'android-classes')).FullName
        & $javac.Source --release 11 -encoding UTF-8 -cp $androidJar -sourcepath (Join-Path $root 'tablet-client\app\src\main\java') -d $javaOut `
            (Join-Path $root 'tablet-client\app\src\main\java\com\limelight\CameraReturn.java') `
            (Join-Path $root 'tablet-client\app\src\main\java\com\limelight\MicReturn.java') `
            (Join-Path $root 'tablet-client\app\src\test\java\com\limelight\MicReturnTest.java')
        Check ($LASTEXITCODE -eq 0) 'javac --release 11 compiles CameraReturn, MicReturn, MicReturnTest'
        & java -cp "$javaOut;$androidJar" com.limelight.MicReturnTest
        Check ($LASTEXITCODE -eq 0) 'Android MicReturnTest unit suite executes offline'
    }

    "MIC_ADDON_PS_CHECKS_TOTAL $passCount PASS"
} finally {
    $owned = [IO.Path]::GetFullPath($lab)
    if ($owned.StartsWith([IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'artifacts')) + '\mic-check-', [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $owned -Recurse -Force -ErrorAction SilentlyContinue
    }
}
