#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Destination,
    [Parameter(Mandatory)]
    [string]$LiveHostRuntime,
    [string]$Cache,
    [string]$VerifiedSetup,
    [string]$VerifiedSetupSha256
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if (Test-Path -LiteralPath $destinationPath) { throw 'Output exists（请选择新的安装包输出路径）。' }
$workspace = Join-Path ([IO.Path]::GetTempPath()) ('TabletDisplay-Build-' + [guid]::NewGuid().ToString('N'))
$payload = Join-Path $workspace 'payload'
$null = New-Item -ItemType Directory -Path $workspace
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$iconArgument = '/win32icon:' + (Join-Path $root 'ScreenExtension.ico')
try {
    $stageArgs = @{ Destination = $payload; LiveHostRuntime = $LiveHostRuntime }
    if ($Cache) { $stageArgs['Cache'] = $Cache }
    if ($VerifiedSetup -or $VerifiedSetupSha256) {
        $stageArgs['VerifiedSetup'] = $VerifiedSetup
        $stageArgs['VerifiedSetupSha256'] = $VerifiedSetupSha256
    }
    & (Join-Path $PSScriptRoot 'Stage-Dependencies.ps1') @stageArgs
    $app = Join-Path $payload 'app'
    $null = New-Item -ItemType Directory -Path $app -Force
    foreach ($name in 'launch.ps1','launch.cmd','MonitorProbe.cs','ControlPanel.html','Start-SecondDisplay.ps1','DisplayPaths.cs','ScreenArrangement.cs','TextFiles.ps1') {
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination $app
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'AddonOwnership.ps1'),(Join-Path $PSScriptRoot 'CleanupPath.cs'),(Join-Path $PSScriptRoot 'CameraAddon.ps1'),(Join-Path $PSScriptRoot 'CameraDesktopRuntime.ps1'),(Join-Path $PSScriptRoot 'Install-VirtualCameraAddon.ps1'),(Join-Path $PSScriptRoot 'MicAddon.ps1'),(Join-Path $PSScriptRoot 'Install-VirtualMicAddon.ps1') -Destination $app
    $installationFiles = 'Install.ps1','VirtualDisplayDevice.cs','AudioDefaultEndpoints.cs','VBCableOneClick.ps1','MttTargets.ps1','Purge.ps1','CleanupPath.cs','Preflight.ps1','HostPorts.ps1','ProductHost.ps1' | ForEach-Object { Join-Path $PSScriptRoot $_ }
    Copy-Item -LiteralPath $installationFiles -Destination $payload
    Copy-Item -LiteralPath (Join-Path $root 'WindowsEnvironment.cs'),(Join-Path $root 'TextFiles.ps1') -Destination $payload
    $commit = 'unknown'
    $gitCommand = Get-Command git.exe -ErrorAction SilentlyContinue
    if ($gitCommand) {
        $revision = & $gitCommand.Source -C $root rev-parse --short=12 HEAD 2>$null
        if (!$LASTEXITCODE -and $revision -match '^[a-f0-9]{12}$') {
            $commit = $revision
            if (@(& $gitCommand.Source -C $root status --porcelain).Count -gt 0) { $commit += '-dirty' }
        }
    }
    [IO.File]::WriteAllLines((Join-Path $app 'build-info.txt'), @($commit, [DateTime]::UtcNow.ToString('o')), [Text.UTF8Encoding]::new($false))
    $panelSources = 'AppVersion.cs','PowerShellProcess.cs','WindowsEnvironment.cs','DiagnosticReport.cs','DiagnosticUploader.cs','ReleaseUpdateManager.cs','CameraPreview.cs','CameraAddonManager.cs','MicAddonManager.cs','MicReturnSession.cs','ControlPanel.cs','ScreenArrangement.cs','MonitorProbe.cs','DisplayPaths.cs','NearbyDevices.cs','AudioFollowDisplay.cs','LiveAudioHostClient.cs' |
        ForEach-Object { Join-Path $root $_ }
    $panelSources += Join-Path $PSScriptRoot 'AudioDefaultEndpoints.cs'
    $panelManifest = '/win32manifest:' + (Join-Path $PSScriptRoot 'panel.manifest')
    $panelArgs = '/nologo','/codepage:65001','/utf8output','/warnaserror','/target:winexe','/platform:x64',$iconArgument,$panelManifest,"/out:$app\CameraPreview.exe",
        '/r:System.Drawing.dll','/r:System.Management.dll','/r:System.Windows.Forms.dll','/r:System.Security.dll','/r:System.Web.dll','/r:System.Web.Extensions.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll'
    & $compiler @panelArgs @panelSources
    if ($LASTEXITCODE) { throw 'Control panel build failed（控制面板编译失败）。' }

    & $compiler /nologo /codepage:65001 /utf8output /warnaserror /target:winexe /platform:x64 "/out:$payload\VirtualAdapterTask.exe" (Join-Path $root 'AppVersion.cs') (Join-Path $PSScriptRoot 'VirtualAdapterTask.cs')
    if ($LASTEXITCODE) { throw 'Virtual adapter task helper build failed' }

    $productService = Join-Path $app 'TabletDisplayHostService.exe'
    & $compiler /nologo /codepage:65001 /utf8output /warnaserror /target:winexe /platform:x64 "/out:$productService" /r:System.ServiceProcess.dll (Join-Path $root 'AppVersion.cs') (Join-Path $PSScriptRoot 'TabletDisplayHostService.cs')
    if ($LASTEXITCODE) { throw 'Product host service build failed（产品串流服务编译失败）。' }

    $manifest = '/win32manifest:' + (Join-Path $PSScriptRoot 'setup.manifest')
    $uninstaller = Join-Path $app '卸载屏幕扩展.exe'
    & $compiler /nologo /codepage:65001 /utf8output /warnaserror /target:winexe /platform:x64 $manifest $iconArgument "/out:$uninstaller" /r:System.Windows.Forms.dll (Join-Path $root 'AppVersion.cs') (Join-Path $PSScriptRoot 'UninstallLauncher.cs')
    if ($LASTEXITCODE) { throw 'Uninstaller launcher build failed（独立卸载程序编译失败）。' }

    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ThirdParty.md') -Destination $app
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = Join-Path $workspace 'payload.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($payload,$zip,[IO.Compression.CompressionLevel]::Optimal,$false)
    $built = Join-Path $workspace 'TabletDisplay-Setup.exe'
    $setupArgs = '/nologo','/codepage:65001','/utf8output','/warnaserror','/target:winexe','/platform:x64',$manifest,$iconArgument,"/out:$built","/resource:$zip,payload.zip",
        '/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll','/r:System.Web.Extensions.dll'
    & $compiler @setupArgs (Join-Path $root 'AppVersion.cs') (Join-Path $PSScriptRoot 'Setup.cs') (Join-Path $root 'PowerShellProcess.cs')
    if ($LASTEXITCODE) { throw 'Installer build failed（安装包编译失败）。' }
    [IO.File]::Copy($built,$destinationPath,$false)
    $helper = Join-Path (Split-Path $destinationPath) 'Update-Prototype.ps1'
    if (!(Test-Path $helper)) { Copy-Item (Join-Path $PSScriptRoot 'Update-Prototype.ps1') $helper }
    Write-Output $destinationPath
} finally {
    $ownedDirectory = (Get-Item -LiteralPath $workspace).FullName
    $tempRoot = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\') + '\'
    if ($ownedDirectory.StartsWith($tempRoot,[StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($ownedDirectory).StartsWith('TabletDisplay-Build-')) {
        Remove-Item -LiteralPath $ownedDirectory -Recurse -Force
    }
}
