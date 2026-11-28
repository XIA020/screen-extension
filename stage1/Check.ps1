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
foreach ($name in 'AppVersion.cs','ReleaseUpdateManager.cs') {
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
$fixturePanel = Join-Path $lab 'ControlPanel.DispatchFixture.cs'
[IO.File]::WriteAllText($fixturePanel, $panel)
$src = @($src | Where-Object { $_ -ne $panelPath }) + $fixturePanel
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$exe = Join-Path $lab 'Stage1Checks.exe'
& $csc /nologo /warnaserror /target:exe /platform:x64 /main:Stage1Checks "/out:$exe" /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Security.dll /r:System.Web.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll @src (Join-Path $PSScriptRoot 'Stage1Checks.cs')
if ($LASTEXITCODE) { throw 'csc checks compilation failed' }
& $exe $lab (Join-Path $PSScriptRoot 'tls-fixture.js') $Variant
if ($LASTEXITCODE) { throw 'Stage1Checks failed' }
