#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Destination,
    [string]$Cache = (Join-Path ([IO.Path]::GetTempPath()) 'TabletDisplay-InstallerReview'),
    [Parameter(Mandatory)]
    [string]$LiveHostRuntime
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$expectedLiveHostExeHash = '3C36DF6214CB5A7C055A2BCC7AC954762DF4849DB8041357A026BF22B5BBA814'
$expectedLiveHostPatchHash = '86211F2626BDE5E5BBB235616C0EA5C269D6DDB4875E8CE5A2CF4B57CCC2116B'
$cableAsset = @{
    Name = 'VBCABLE_Driver_Pack45.zip'
    Uri = 'https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip'
    Hash = 'B950E39F01AF1D04EA623C8F6D8EB9B6EA5C477C637295FABF20631C85116BFB'
}
$assets = @(
    @{
        Name = 'Sunshine-Windows-AMD64-installer.msi'
        Release = 'https://github.com/LizardByte/Sunshine/releases/download/v2026.914.233613'
        Hash = '1D7FED8BEECD5889DC7FF14CF9F42D6D38F37C3066C13C6C2A5F4E91847E0CCF'
    },
    @{
        Name = 'VDD.Control.25.7.23.zip'
        Release = 'https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/25.7.23'
        Hash = 'A701F2272E9FCF382849B24F913C6DD07597B3B1116525F2E90182F019609154'
    },
    @{
        Name = 'windowsdesktop-runtime-win-x64.exe'
        Uri = 'https://dotnetcli.azureedge.net/dotnet/WindowsDesktop/8.0.34/windowsdesktop-runtime-8.0.34-win-x64.exe'
        Algorithm = 'SHA512'
        Hash = 'e5d9049668425fdf88029005b33b563cd4793d5afc6841c9b9e1622119a06466536a60cb09708e0b6d58457c1c0c49ac415decba47ec7a06ebdf828aff903f62'
    }
)

function Get-VerifiedAsset($Asset) {
    $path = Join-Path $Cache $Asset.Name
    $algorithm = if ($Asset.Algorithm) { $Asset.Algorithm } else { 'SHA256' }
    $uri = if ($Asset.Uri) { $Asset.Uri } else { "$($Asset.Release)/$($Asset.Name)" }
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        if ((Get-FileHash -LiteralPath $path -Algorithm $algorithm).Hash -eq $Asset.Hash) {
            return $path
        }
    }
    $temporary = "$path.$([Guid]::NewGuid().ToString('N')).download"
    try {
        Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $temporary -TimeoutSec 120
        if ((Get-FileHash -LiteralPath $temporary -Algorithm $algorithm).Hash -ne $Asset.Hash) {
            throw "Checksum mismatch（文件校验值不匹配）: $($Asset.Name)"
        }
        Move-Item -LiteralPath $temporary -Destination $path -Force
        return $path
    } finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force }
    }
}

function Confirm-Signature([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid') {
        throw "Invalid signature（签名验证失败）: $Path [$($signature.Status)]"
    }
}

$liveHostRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LiveHostRuntime)
foreach ($req in 'sunshine.exe','tools\sunshinesvc.exe','tools\audio-info.exe','tools\dxgi-info.exe','assets\desktop.png','LICENSE','source\SOURCE-NOTICE.md','source\live-audio-host-integration-cae70da.patch') {
    if (!(Test-Path -LiteralPath (Join-Path $liveHostRoot $req) -PathType Leaf)) {
        throw "Live host runtime incomplete（同串流宿主运行时缺少文件）: $req"
    }
}
if ((Get-FileHash -LiteralPath (Join-Path $liveHostRoot 'sunshine.exe') -Algorithm SHA256).Hash -ne $expectedLiveHostExeHash) {
    throw 'Live host binary SHA-256 mismatch（同串流主程序哈希不匹配）。'
}
$patchPath = Join-Path $liveHostRoot 'source\live-audio-host-integration-cae70da.patch'
if ((Get-FileHash -LiteralPath $patchPath -Algorithm SHA256).Hash -ne $expectedLiveHostPatchHash) {
    throw 'Live host corresponding source patch SHA-256 mismatch（同串流源码补丁哈希不匹配）。'
}
$patchBytes = [IO.File]::ReadAllBytes($patchPath)
if ($patchBytes.Length -lt 4 -or
    ($patchBytes[0] -eq 0xFF -and $patchBytes[1] -eq 0xFE) -or
    ($patchBytes[0] -eq 0xFE -and $patchBytes[1] -eq 0xFF) -or
    ($patchBytes[0] -eq 0xEF -and $patchBytes[1] -eq 0xBB -and $patchBytes[2] -eq 0xBF)) {
    throw 'Live host source patch must be UTF-8 without BOM（同串流源码补丁必须为无 BOM UTF-8 编码）。'
}
$strictUtf8 = New-Object System.Text.UTF8Encoding($false, $true)
try { [void]$strictUtf8.GetString($patchBytes) } catch {
    throw 'Live host source patch is not valid UTF-8（同串流源码补丁不是有效的 UTF-8 文本）。'
}

$null = New-Item -ItemType Directory -Path $Cache -Force
$msi = Get-VerifiedAsset $assets[0]
$archive = Get-VerifiedAsset $assets[1]
$runtime = Get-VerifiedAsset $assets[2]
$cable = Get-VerifiedAsset $cableAsset
Confirm-Signature $msi
Confirm-Signature $runtime

$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
if (Test-Path -LiteralPath $output) {
    throw "Destination already exists（请为本次构建指定新的输出目录）: $output"
}
$working = "$output.$([Guid]::NewGuid().ToString('N')).staging"
$driver = Join-Path $working 'VirtualDisplayDriver'
$null = New-Item -ItemType Directory -Path $driver -Force
try {
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        # The upstream folder is called x86, but this INF declares NTamd64.
        foreach ($name in 'MttVDD.inf', 'MttVDD.dll', 'mttvdd.cat', 'vdd_settings.xml') {
            $entry = $zip.GetEntry("SignedDrivers/x86/VDD/$name")
            if ($null -eq $entry) { throw "Missing driver file（缺少驱动文件）: $name" }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $driver $name))
        }
    } finally {
        $zip.Dispose()
    }
    $liveApp = Join-Path $working 'app'
    $liveDest = Join-Path $liveApp 'live-audio-host'
    $null = New-Item -ItemType Directory -Path $liveDest -Force
    Get-ChildItem -LiteralPath $liveHostRoot -Force | Where-Object { $_.Name -ne 'config' } | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $liveDest -Recurse
    }
    Confirm-Signature (Join-Path $driver 'mttvdd.cat')
    Copy-Item -LiteralPath $msi,$runtime,$cable -Destination $working
    [IO.Directory]::Move($working, $output)
    Write-Output "安装组件已准备：$output"
} finally {
    if (Test-Path -LiteralPath $working) {
        $ownedDirectory = (Get-Item -LiteralPath $working).FullName
        if ($ownedDirectory -eq [IO.Path]::GetFullPath($working) -and $ownedDirectory.EndsWith('.staging')) {
            Remove-Item -LiteralPath $ownedDirectory -Recurse -Force
        }
    }
}
