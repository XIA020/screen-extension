#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Destination,
    [version]$ComponentVersion = '0.1.0',
    [version]$MinimumPanelVersion = '0.4.1'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $PSScriptRoot 'MicAddon.ps1')

$versionSource = [IO.File]::ReadAllText((Join-Path $root 'AppVersion.cs'), [Text.Encoding]::UTF8)
$match = [regex]::Match($versionSource, 'internal const string Number = "([0-9]+\.[0-9]+\.[0-9]+)(?:-[^"]+)?";')
if (!$match.Success) { throw 'Invalid AppVersion（无法读取控制台版本）。' }
$maximumPanelVersion = [version]$match.Groups[1].Value
if ($MinimumPanelVersion -gt $maximumPanelVersion) { throw 'Invalid panel version range（控制台兼容版本范围无效）。' }

$output = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination))
if (Test-Path -LiteralPath $output) { throw 'Output exists（请选择新的麦克风插件输出目录）。' }

$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$staging = "$output.$([Guid]::NewGuid().ToString('N')).staging"
$content = Join-Path $staging 'content'
$null = New-Item -ItemType Directory -Path $content -Force

try {
    $dllPath = Join-Path $content 'TabletDisplay.MicAddon.dll'
    & $compiler /nologo /codepage:65001 /utf8output /warnaserror /target:library /platform:x64 /optimize+ "/out:$dllPath" (Join-Path $root 'virtual-mic\WasapiMicOutput.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Virtual microphone add-on build failed（麦克风插件 DLL 编译失败）。' }

    Copy-Item -LiteralPath (Join-Path $root 'virtual-mic\LICENSE') -Destination (Join-Path $content 'LICENSE')

    $files = @(Get-ChildItem -LiteralPath $content -File | Sort-Object Name | ForEach-Object {
        @{
            path = $_.Name
            sha256 = (Get-MicFileSha256 $_.FullName)
        }
    })

    $manifest = [ordered]@{
        id = 'tablet-display-virtual-mic'
        schemaVersion = 1
        arch = 'x64'
        version = $ComponentVersion.ToString()
        minPanelVersion = $MinimumPanelVersion.ToString()
        maxPanelVersion = $maximumPanelVersion.ToString()
        abiVersion = 1
        wireVersion = 1
        files = $files
    }
    [IO.File]::WriteAllText((Join-Path $content 'manifest.json'), ($manifest | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $name = 'TabletDisplay-VirtualMic-win-x64.zip'
    $archive = Join-Path $staging $name
    [IO.Compression.ZipFile]::CreateFromDirectory($content, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
    $sha256 = Get-MicFileSha256 $archive
    "$sha256  $name" | Set-Content -LiteralPath (Join-Path $staging 'SHA256SUMS.txt') -Encoding ASCII
    Remove-Item -LiteralPath $content -Recurse -Force
    [IO.Directory]::Move($staging, $output)
    Join-Path $output $name
} finally {
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
}
