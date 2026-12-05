#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$lab = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot ('artifacts\panel-http-' + [Guid]::NewGuid().ToString('N'))) -Force).FullName
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$exe = Join-Path $lab 'PanelHttpChecks.exe'
$files = 'AppVersion.cs','PowerShellProcess.cs','WindowsEnvironment.cs','DiagnosticReport.cs','DiagnosticUploader.cs','ReleaseUpdateManager.cs','CameraPreview.cs','CameraAddonManager.cs','MicAddonManager.cs','MicReturnSession.cs','ControlPanel.cs','ScreenArrangement.cs','MonitorProbe.cs','DisplayPaths.cs','NearbyDevices.cs','AudioFollowDisplay.cs','LiveAudioHostClient.cs','installer/AudioDefaultEndpoints.cs','stage2b/PanelHttpChecks.cs' |
    ForEach-Object { Join-Path $root $_ }
$refs = 'System.Drawing.dll','System.Management.dll','System.Windows.Forms.dll','System.Security.dll','System.Web.dll','System.Web.Extensions.dll','System.IO.Compression.dll','System.IO.Compression.FileSystem.dll' |
    ForEach-Object { "/r:$_" }
& $csc /nologo /codepage:65001 /utf8output /warnaserror /define:PANEL_HTTP_CHECKS /target:exe /platform:x64 /main:PanelHttpChecks "/out:$exe" @refs @files
if ($LASTEXITCODE) { throw 'Panel HTTP fixture compilation failed' }
& $exe
if ($LASTEXITCODE) { throw 'Panel HTTP checks failed' }
