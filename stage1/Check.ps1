param([string]$Sources = (Split-Path $PSScriptRoot), [string]$Variant = 'after')
$ErrorActionPreference = 'Stop'
$lab = Join-Path $PSScriptRoot ('artifacts\' + $Variant)
$null = New-Item -ItemType Directory -Path $lab -Force
$gitRoot = Split-Path (Split-Path (Get-Command git.exe).Source)
$openssl = Join-Path $gitRoot 'usr\bin\openssl.exe'
foreach ($id in 'a','b') {
    $stem = Join-Path $lab "fixture-$id"
    if (!(Test-Path -LiteralPath "$stem.key") -or !(Test-Path -LiteralPath "$stem.pem")) {
        $ErrorActionPreference = 'Continue'
        & $openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=stage1-fixture-$id" -keyout "$stem.key" -out "$stem.pem" 2>&1 | Out-File (Join-Path $lab "openssl-$id.log")
        $ErrorActionPreference = 'Stop'
        if ($LASTEXITCODE) { throw 'OpenSSL certificate generation failed' }
    }
}
$src = 'CameraPreview.cs','ControlPanel.cs','ScreenArrangement.cs','MonitorProbe.cs','DisplayPaths.cs','NearbyDevices.cs','AudioFollowDisplay.cs','LiveAudioHostClient.cs','installer\AudioDefaultEndpoints.cs' |
    ForEach-Object { Join-Path $Sources $_ }
$addonSource = Join-Path $Sources 'CameraAddonManager.cs'
if (Test-Path -LiteralPath $addonSource) { $src += $addonSource }
foreach ($name in 'AppVersion.cs','PowerShellProcess.cs','WindowsEnvironment.cs','DiagnosticReport.cs','DiagnosticUploader.cs','ReleaseUpdateManager.cs','MicAddonManager.cs','MicReturnSession.cs') {
    $candidate = Join-Path $Sources $name
    if (Test-Path -LiteralPath $candidate) { $src += $candidate }
}
$panelPath = Join-Path $Sources 'ControlPanel.cs'
$panel = [IO.File]::ReadAllText($panelPath)
$pattern = '(?m)(    private void Respond\(HttpListenerContext context[^\r\n]*\)\r?\n    \{)'
if ([regex]::Matches($panel, $pattern).Count -ne 1) { throw 'Could not locate dispatch fixture injection point' }
$panel = [regex]::Replace($panel, $pattern, ('$1' + "`n        if (Stage1Checks.HandleDispatchFixture(context)) return;"))
$shellStart = 'Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true });'
if (!$panel.Contains($shellStart)) { throw 'Could not locate browser fixture injection point' }
$panel = $panel.Replace($shellStart, 'Stage1Checks.OpenBrowserFixture(destination);')
$defines = @()
if ($Variant -eq 'after') {
    $defines += '/define:STAGE3E_FIXTURE'
    $panel = $panel.Replace('request.UserHostName != (panelAuthority ?? "127.0.0.1:47998")', '(!Stage1Checks.CleanupFixtureActive && request.UserHostName != (panelAuthority ?? "127.0.0.1:47998"))')
    # Isolate the scheduled script, topology and physical endpoint. Keep production
    # dispatch, idle cleanup, audio synchronization, scheduler and policy writes.
    $stubs = @{
        'private static string ReadSecondaryDisplay()' = 'if (Stage1Checks.CleanupFixtureActive) return "display-two";'
        'private bool LiveAudioFollowActive(int slot, string display)' = 'if (Stage1Checks.CleanupFixtureActive) return true;'
        'private bool IsSlotOccupied(int slot)' = 'if (Stage1Checks.CleanupFixtureActive) return false;'
        'private bool CanCleanIdleDisplay(int slot, string second, bool managed)' = 'if (Stage1Checks.CleanupFixtureActive) return true;'
        'private static DisplayScriptResult ExecuteDisplayScript(string scriptName, string arguments)' = 'if (Stage1Checks.CleanupFixtureActive) { Stage1Checks.SlowCleanupFixture(); return new DisplayScriptResult { status = false }; }'
    }
    foreach ($entry in $stubs.GetEnumerator()) {
        $stub = '([ ]{4}' + [regex]::Escape($entry.Key) + '\r?\n    \{)'
        if ([regex]::Matches($panel, $stub).Count -ne 1) { throw "Missing fixture method $($entry.Key)" }
        $panel = [regex]::Replace($panel, $stub, ('$1' + "`n        " + $entry.Value))
    }
    $audioSource = Join-Path $Sources 'AudioFollowDisplay.cs'
    $audioFixture = Join-Path $lab 'AudioFollowDisplay.Fixture.cs'
    $audio = [IO.File]::ReadAllText($audioSource)
    $guard = 'if (!EndpointReady(bound))'
    if (!$audio.Contains($guard)) { throw 'Missing audio endpoint guard' }
    [IO.File]::WriteAllText($audioFixture, $audio.Replace($guard, 'if (!Stage1Checks.CleanupFixtureActive && !EndpointReady(bound))'))
    $src = @($src | Where-Object { $_ -ne $audioSource }) + $audioFixture
}
$fixturePanel = Join-Path $lab 'ControlPanel.DispatchFixture.cs'
[IO.File]::WriteAllText($fixturePanel, $panel)
$src = @($src | Where-Object { $_ -ne $panelPath }) + $fixturePanel
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$exe = Join-Path $lab 'Stage1Checks.exe'
& $csc @defines /nologo /codepage:65001 /warnaserror /target:exe /platform:x64 /main:Stage1Checks "/out:$exe" /r:System.Drawing.dll /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Security.dll /r:System.Web.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll @src (Join-Path $PSScriptRoot 'Stage1Checks.cs')
if ($LASTEXITCODE) { throw 'csc checks compilation failed' }
& $exe $lab (Join-Path $PSScriptRoot 'tls-fixture.js') $Variant
if ($LASTEXITCODE) { throw 'Stage1Checks failed' }

if ($Variant -eq 'after') {
    $tokens = $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $Sources 'Start-SecondDisplay.ps1'), [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw ($errors | Out-String) }
    $adapter = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Set-SecondAdapter' }, $true)
    if (!$adapter) { throw 'Missing Set-SecondAdapter' }
    Add-Type 'namespace TabletDisplay { public static class DisplayPaths { public static int AvailableMttCount() { return 1; } } }'
    & {
        . ([scriptblock]::Create($adapter.Extent.Text))
        $script:taskStarted = $false
        $script:taskPolls = 0
        $baseline = [datetime]'2026-11-29T03:00:00'
        function Get-ScheduledTask($TaskName, $TaskPath) {
            [pscustomobject]@{ TaskName = $TaskName; TaskPath = '\'; State = 'Ready' }
        }
        function Start-ScheduledTask($InputObject) { $script:taskStarted = $true }
        function Get-ScheduledTaskInfo($InputObject) {
            if ($script:taskStarted) { $script:taskPolls++ }
            $lastRun = if ($script:taskPolls -ge 2) { $baseline.AddSeconds(1) } else { $baseline }
            [pscustomobject]@{ LastRunTime = $lastRun; LastTaskResult = 1167 }
        }
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $message = try { Set-SecondAdapter $false; '' } catch { $_.Exception.Message }
        $watch.Stop()
        if ($message -notmatch 'did not disable \(1167\)' -or $script:taskPolls -ne 4 -or $watch.ElapsedMilliseconds -ge 2000) {
            throw "Expected confirmed task failure after a stale sample. Elapsed $($watch.ElapsedMilliseconds) ms, polls $script:taskPolls, result $message"
        }
        "PASS Set-SecondAdapter ignores stale 1167 and confirms new 1167 in $($watch.ElapsedMilliseconds) ms"
    }
}
