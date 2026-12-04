param([string]$Sources = (Split-Path $PSScriptRoot), [string]$Variant = 'after')
$ErrorActionPreference = 'Stop'
$lab = Join-Path $PSScriptRoot ('artifacts\measure-' + $Variant)
$null = New-Item -ItemType Directory -Path $lab -Force
Set-Location $Sources
$src = 'CameraPreview.cs','ControlPanel.cs','ScreenArrangement.cs','MonitorProbe.cs','DisplayPaths.cs','NearbyDevices.cs','AudioFollowDisplay.cs','LiveAudioHostClient.cs','installer\AudioDefaultEndpoints.cs'
if (Test-Path -LiteralPath (Join-Path $Sources 'CameraAddonManager.cs')) { $src += 'CameraAddonManager.cs' }
foreach ($name in 'AppVersion.cs','PowerShellProcess.cs','WindowsEnvironment.cs','DiagnosticReport.cs','DiagnosticUploader.cs','ReleaseUpdateManager.cs','MicAddonManager.cs','MicReturnSession.cs') {
    $candidate = Join-Path $Sources $name
    if (Test-Path -LiteralPath $candidate) { $src += $name }
}
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$exe = Join-Path $lab 'CameraPreview.exe'
& $csc /nologo /codepage:65001 /warnaserror /target:winexe /platform:x64 "/out:$exe" /r:System.Drawing.dll /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Security.dll /r:System.Web.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll @src
if ($LASTEXITCODE) { throw 'csc failed' }
$asm = [Reflection.Assembly]::LoadFile($exe)
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$type = $asm.GetType('AudioFollowDisplay', $true)
function Measure-Step($Name, [scriptblock]$Action) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    & $Action
    '{0}: {1:F2} ms' -f $Name, $watch.Elapsed.TotalMilliseconds
}
Measure-Step 'Audio ReadApplications first' { $null = $type.GetMethod('ReadApplications',$flags).Invoke($null,@()) }
1..5 | ForEach-Object { Measure-Step 'Audio ReadApplications warm' { $null = $type.GetMethod('ReadApplications',$flags).Invoke($null,@()) } }
Measure-Step 'Audio FindEndpoint first' { $null = $type.GetMethod('FindEndpoint',$flags).Invoke($null,@()) }
Measure-Step 'Audio FindEndpoint six' { 1..6 | ForEach-Object { $null = $type.GetMethod('FindEndpoint',$flags).Invoke($null,@()) } }
$fixture = Join-Path $lab 'hash-fixture.bin'
$stream = [IO.File]::Create($fixture)
try { $stream.SetLength(72MB) } finally { $stream.Dispose() }
Measure-Step '72 MiB fixture SHA256' { $null = Get-FileHash -LiteralPath $fixture }
Measure-Step 'PowerShell child no-op' { & powershell.exe -NoProfile -NonInteractive -Command 'exit 0' }
Measure-Step 'PowerShell child with MonitorProbe' { & powershell.exe -NoProfile -NonInteractive -Command "Add-Type -Path MonitorProbe.cs" }
