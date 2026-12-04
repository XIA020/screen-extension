#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Destination,
    [version]$ComponentVersion = '0.2.0',
    [version]$MinimumPanelVersion = '0.2.0'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$versionSource = [IO.File]::ReadAllText((Join-Path $root 'AppVersion.cs'), [Text.Encoding]::UTF8)
$match = [regex]::Match($versionSource, 'internal const string CameraCompatibilityNumber = "([0-9]+\.[0-9]+\.[0-9]+)";')
if (!$match.Success) { throw 'Invalid AppVersion（无法读取控制台版本）。' }
$maximumPanelVersion = [version]$match.Groups[1].Value
if ($MinimumPanelVersion -gt $maximumPanelVersion) { throw 'Invalid panel version range（控制台兼容版本范围无效）。' }
$output = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination))
if (Test-Path -LiteralPath $output) { throw 'Output exists（请选择新的组件输出目录）。' }

& dotnet build (Join-Path $root 'virtual-camera\Host\TabletCameraHost.csproj') -c Release --nologo -p:PlatformTarget=x64
if ($LASTEXITCODE) { throw 'Virtual camera build failed（虚拟摄像头组件编译失败）。' }

$staging = "$output.$([Guid]::NewGuid().ToString('N')).staging"
$content = Join-Path $staging 'content'
$null = New-Item -ItemType Directory -Path $content
try {
    foreach ($component in 'Host','Source') {
        $source = Join-Path $root "virtual-camera\$component\bin\Release\net8.0-windows"
        $target = if ($component -eq 'Host') { 'Host\bin\Release\net8.0-windows' } else { 'Source' }
        $target = Join-Path $content "virtual-camera\$target"
        $null = New-Item -ItemType Directory -Path $target -Force
        Get-ChildItem -LiteralPath $source -File | Where-Object Extension -ne '.pdb' | Copy-Item -Destination $target
    }
    Copy-Item -LiteralPath (Join-Path $root 'virtual-camera\LICENSE') -Destination (Join-Path $content 'virtual-camera')
    foreach ($file in 'Host\bin\Release\net8.0-windows\TabletCameraHost.exe','Source\VCamNetSampleSource.comhost.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $content "virtual-camera\$file") -PathType Leaf)) {
            throw "Camera binary missing（摄像头组件缺少二进制文件） $file"
        }
    }
    $files = @(Get-ChildItem -LiteralPath $content -Recurse -File | Sort-Object FullName | ForEach-Object {
        @{
            path = $_.FullName.Substring($content.Length + 1).Replace('\','/')
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
    })
    $manifest = @{
        schemaVersion = 1
        version = $ComponentVersion.ToString()
        minPanelVersion = $MinimumPanelVersion.ToString()
        maxPanelVersion = $maximumPanelVersion.ToString()
        architecture = 'win-x64'
        files = $files
    }
    [IO.File]::WriteAllText((Join-Path $content 'virtual-camera-addon-manifest.json'), ($manifest | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $name = 'TabletDisplay-VirtualCamera-win-x64.zip'
    $archive = Join-Path $staging $name
    [IO.Compression.ZipFile]::CreateFromDirectory($content,$archive,[IO.Compression.CompressionLevel]::Optimal,$false)
    $sha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    "$sha256  $name" | Set-Content -LiteralPath (Join-Path $staging 'SHA256SUMS.txt') -Encoding ASCII
    Remove-Item -LiteralPath $content -Recurse -Force
    [IO.Directory]::Move($staging,$output)
    Join-Path $output $name
} finally {
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
}
