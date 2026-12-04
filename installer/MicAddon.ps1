#Requires -Version 5.1

$script:MicAddonId = 'tablet-display-virtual-mic'
$script:MicAddonDllName = 'TabletDisplay.MicAddon.dll'
$script:MicAddonManifestName = 'manifest.json'
$script:MicAddonLicenseName = 'LICENSE'
$script:MicAddonReceiptName = 'virtual-mic-addon.json'
$script:MicAddonExpectedAbiVersion = 1
$script:MicAddonExpectedWireVersion = 1

function Get-MicFileSha256([string]$Path) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        return Get-MicStreamSha256 $stream
    } finally {
        $stream.Dispose()
    }
}

function Get-MicStreamSha256([IO.Stream]$Stream) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = $sha.ComputeHash($Stream)
        return ([BitConverter]::ToString($bytes) -replace '-', '').ToUpperInvariant()
    } finally {
        $sha.Dispose()
    }
}

function Assert-MicRegularPath([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        $item = Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Reparse point rejected（禁止使用重解析路径） $current"
        }
        $current = [IO.Path]::GetDirectoryName($current)
    }
}

function Assert-MicSafeEntryName([string]$Name) {
    if ([string]::IsNullOrWhiteSpace($Name)) {
        throw 'Invalid archive entry（压缩包条目名称为空）。'
    }
    if ($Name.Contains('\') -or $Name.StartsWith('/') -or $Name.Contains('..') -or $Name.Contains(':')) {
        throw "Path traversal rejected（禁止目录穿越条目） $Name"
    }
    if ($Name -cnotmatch '\A(?:manifest\.json|TabletDisplay\.MicAddon\.dll|LICENSE)\z') {
        throw "Unexpected archive entry rejected（禁止包含额外或脚本/驱动文件） $Name"
    }
}

function Expand-VerifiedMicArchive([string]$Archive, [string]$Sha256, [string]$Stage, [version]$PanelVersion) {
    Assert-MicRegularPath $Archive
    Assert-MicRegularPath $Stage
    if ($Sha256 -notmatch '\A[0-9a-fA-F]{64}\z') {
        throw 'Invalid archive checksum（麦克风插件压缩包校验值无效）。'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Add-Type -AssemblyName System.IO.Compression
    $stream = [IO.File]::Open($Archive, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -gt 16MB -or (Get-MicStreamSha256 $stream) -ne $Sha256.ToUpperInvariant()) {
            throw 'Archive checksum mismatch（麦克风插件压缩包大小或 SHA-256 不匹配）。'
        }
        $stream.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            $entries = @{}
            $totalUncompressed = 0L
            foreach ($entry in $zip.Entries) {
                $rawName = $entry.FullName
                if ($rawName.Contains('\') -or $rawName.StartsWith('/') -or $rawName.Contains('..') -or $rawName.Contains(':')) {
                    throw "Path traversal rejected（禁止目录穿越条目） $rawName"
                }
                if ($rawName.EndsWith('/')) {
                    throw "Unexpected directory entry rejected（禁止包含额外目录） $rawName"
                }
                $totalUncompressed += $entry.Length
                if ($entries.Count -ge 32 -or $totalUncompressed -gt 32MB -or $entries.ContainsKey($rawName)) {
                    throw 'Invalid ZIP contents（麦克风插件压缩包包含重复条目或超出大小限制）。'
                }
                Assert-MicSafeEntryName $rawName
                $entries[$rawName] = $entry
            }

            $manifestEntry = $entries[$script:MicAddonManifestName]
            if (!$manifestEntry -or $manifestEntry.Length -gt 64KB) {
                throw 'Manifest missing（麦克风插件清单缺失或超出大小限制）。'
            }
            $reader = [IO.StreamReader]::new($manifestEntry.Open(), [Text.Encoding]::UTF8)
            try { $manifestRaw = $reader.ReadToEnd() } finally { $reader.Dispose() }
            $manifest = $manifestRaw | ConvertFrom-Json

            $lower = $null
            $upper = $null
            $version = $null
            if ($manifest.schemaVersion -ne 1 -or
                $manifest.id -cne $script:MicAddonId -or
                $manifest.arch -cne 'x64' -or
                $manifest.abiVersion -ne $script:MicAddonExpectedAbiVersion -or
                $manifest.wireVersion -ne $script:MicAddonExpectedWireVersion -or
                ![version]::TryParse([string]$manifest.version, [ref]$version) -or
                ![version]::TryParse([string]$manifest.minPanelVersion, [ref]$lower) -or
                ![version]::TryParse([string]$manifest.maxPanelVersion, [ref]$upper) -or
                $lower -gt $upper -or
                $PanelVersion -lt $lower -or
                $PanelVersion -gt $upper) {
                throw 'Incompatible mic add-on（麦克风插件与当前控制台版本、架构或 ABI 不兼容）。'
            }

            $listedFiles = @($manifest.files)
            if ($listedFiles.Count -ne ($entries.Count - 1)) {
                throw 'Invalid manifest（麦克风插件文件清单与压缩包条目不一致）。'
            }

            $contentDir = Join-Path $Stage 'virtual-mic'
            $null = [IO.Directory]::CreateDirectory($contentDir)
            [IO.File]::WriteAllText((Join-Path $contentDir $script:MicAddonManifestName), $manifestRaw, [Text.UTF8Encoding]::new($false))

            $verified = @{}
            foreach ($file in $listedFiles) {
                $name = [string]$file.path
                Assert-MicSafeEntryName $name
                if ($name -ceq $script:MicAddonManifestName -or
                    $verified.ContainsKey($name) -or
                    !$entries.ContainsKey($name) -or
                    [string]$file.sha256 -notmatch '\A[0-9a-fA-F]{64}\z') {
                    throw "Invalid manifest path or checksum（麦克风插件文件路径或哈希无效） $name"
                }
                $destination = Join-Path $contentDir $name
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[$name], $destination, $false)
                if ((Get-MicFileSha256 $destination) -ne ([string]$file.sha256).ToUpperInvariant()) {
                    throw "Component checksum mismatch（麦克风插件文件 SHA-256 不匹配） $name"
                }
                $verified[$name] = $true
            }

            foreach ($required in $script:MicAddonDllName, $script:MicAddonLicenseName) {
                if (!$verified.ContainsKey($required)) {
                    throw "Component missing（麦克风插件缺少必要文件） $required"
                }
            }

            return $version.ToString()
        } finally {
            $zip.Dispose()
        }
    } finally {
        $stream.Dispose()
    }
}

function Open-MicAddonLock([string]$Target) {
    Assert-MicRegularPath $Target
    $lockPath = Join-Path $Target 'virtual-mic-addon.lock'
    Assert-MicRegularPath $lockPath
    return [IO.FileStream]::new($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite,
        [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
}

function Install-MicAddon(
    [string]$Target,
    [string]$Archive,
    [string]$Sha256,
    [string]$Source,
    [string]$PanelVersion,
    [scriptblock]$OnBeforeSwap = $null,
    [scriptblock]$OnAfterSwap = $null
) {
    Assert-MicRegularPath $Target
    if (!$PanelVersion) {
        $panel = Join-Path $Target 'CameraPreview.exe'
        Assert-MicRegularPath $panel
        if (Test-Path -LiteralPath $panel -PathType Leaf) {
            $PanelVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($panel).ProductVersion
        }
    }
    $normalizedPanel = if ($PanelVersion) { ($PanelVersion -split '-')[0] } else { $null }
    $parsedVersion = $null
    if (!$normalizedPanel -or $normalizedPanel -notmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z' -or
        ![version]::TryParse($normalizedPanel, [ref]$parsedVersion)) {
        throw 'Invalid panel version（无法确认控制台版本，已拒绝安装麦克风插件）。'
    }

    $lock = Open-MicAddonLock $Target
    $directory = Join-Path $Target 'virtual-mic'
    $receipt = Join-Path $Target $script:MicAddonReceiptName
    $stage = Join-Path $Target ('.mic-addon-' + [guid]::NewGuid().ToString('N'))
    $backupDir = Join-Path $Target ('.mic-addon-prev-' + [guid]::NewGuid().ToString('N'))
    $backupReceipt = Join-Path $Target ('.mic-addon-prev-receipt-' + [guid]::NewGuid().ToString('N'))
    $hadPreviousDir = $false
    $hadPreviousReceipt = $false
    $swapped = $false

    try {
        Assert-MicRegularPath $directory
        Assert-MicRegularPath $receipt
        $null = New-Item -ItemType Directory -Path $stage
        $version = Expand-VerifiedMicArchive $Archive $Sha256 $stage $parsedVersion
        $stagedReceipt = Join-Path $stage $script:MicAddonReceiptName
        @{
            id = $script:MicAddonId
            version = $version
            source = $Source
            sha256 = $Sha256.ToUpperInvariant()
            abiVersion = $script:MicAddonExpectedAbiVersion
            wireVersion = $script:MicAddonExpectedWireVersion
            owner = 'XIA020/screen-extension'
            installedAtUtc = [DateTime]::UtcNow.ToString('o')
        } | ConvertTo-Json | ForEach-Object { [IO.File]::WriteAllText($stagedReceipt, $_, [Text.UTF8Encoding]::new($false)) }

        if ($OnBeforeSwap) { & $OnBeforeSwap $stage }

        if (Test-Path -LiteralPath $directory) {
            [IO.Directory]::Move($directory, $backupDir)
            $hadPreviousDir = $true
        }
        if (Test-Path -LiteralPath $receipt) {
            [IO.File]::Move($receipt, $backupReceipt)
            $hadPreviousReceipt = $true
        }

        [IO.Directory]::Move((Join-Path $stage 'virtual-mic'), $directory)
        [IO.File]::Move($stagedReceipt, $receipt)
        $swapped = $true

        if ($OnAfterSwap) { & $OnAfterSwap $directory $receipt }

        if ($hadPreviousDir -and (Test-Path -LiteralPath $backupDir)) {
            Remove-Item -LiteralPath $backupDir -Recurse -Force
        }
        if ($hadPreviousReceipt -and (Test-Path -LiteralPath $backupReceipt)) {
            Remove-Item -LiteralPath $backupReceipt -Force
        }
        return $version
    } catch {
        $failure = $_
        if ($swapped) {
            if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction SilentlyContinue }
            if (Test-Path -LiteralPath $receipt) { Remove-Item -LiteralPath $receipt -Force -ErrorAction SilentlyContinue }
        }
        if ($hadPreviousDir -and (Test-Path -LiteralPath $backupDir) -and !(Test-Path -LiteralPath $directory)) {
            [IO.Directory]::Move($backupDir, $directory)
        }
        if ($hadPreviousReceipt -and (Test-Path -LiteralPath $backupReceipt) -and !(Test-Path -LiteralPath $receipt)) {
            [IO.File]::Move($backupReceipt, $receipt)
        }
        throw $failure
    } finally {
        try {
            if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue }
        } finally {
            $lock.Dispose()
        }
    }
}

function Remove-MicAddon([string]$Target, [string]$UserDataDirectory = $null) {
    if (!(Test-Path -LiteralPath $Target -PathType Container)) { return }
    $lock = Open-MicAddonLock $Target
    try {
        $directory = Join-Path $Target 'virtual-mic'
        $receipt = Join-Path $Target $script:MicAddonReceiptName
        Assert-MicRegularPath $directory
        Assert-MicRegularPath $receipt
        if (Test-Path -LiteralPath $directory -PathType Container) {
            foreach ($item in Get-ChildItem -LiteralPath $directory -Recurse -Force) {
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw "Reparse point rejected（禁止使用重解析路径） $($item.FullName)"
                }
            }
            Remove-Item -LiteralPath $directory -Recurse -Force
        }
        if (Test-Path -LiteralPath $receipt -PathType Leaf) {
            Remove-Item -LiteralPath $receipt -Force
        }
        if (![string]::IsNullOrWhiteSpace($UserDataDirectory) -and (Test-Path -LiteralPath $UserDataDirectory -PathType Container)) {
            Assert-MicRegularPath $UserDataDirectory
            foreach ($userFile in 'mic-addon-settings.json', 'mic-tls-identity.dpapi') {
                $full = Join-Path $UserDataDirectory $userFile
                if (Test-Path -LiteralPath $full -PathType Leaf) {
                    Assert-MicRegularPath $full
                    Remove-Item -LiteralPath $full -Force
                }
            }
        }
    } finally {
        $lock.Dispose()
    }
}

function Find-LocalOfficialSteamMicDriver([string]$OverrideDirectory = $null) {
    $candidates = @()
    if (![string]::IsNullOrWhiteSpace($OverrideDirectory)) {
        $candidates += $OverrideDirectory
    } else {
        $commonX86 = [Environment]::GetFolderPath('CommonProgramFilesX86')
        if ($commonX86) {
            $candidates += Join-Path $commonX86 'Steam\drivers\Windows10\x64'
        }
    }
    foreach ($dir in $candidates) {
        $inf = Join-Path $dir 'SteamStreamingMicrophone.inf'
        $sys = Join-Path $dir 'SteamStreamingMicrophone.sys'
        $cat = Join-Path $dir 'steamstreamingmicrophone.cat'
        if ((Test-Path -LiteralPath $inf -PathType Leaf) -and
            (Test-Path -LiteralPath $sys -PathType Leaf) -and
            (Test-Path -LiteralPath $cat -PathType Leaf)) {
            $sig = Get-AuthenticodeSignature -LiteralPath $cat
            $subject = if ($sig.SignerCertificate) { [string]$sig.SignerCertificate.Subject } else { '' }
            $verified = ($sig.Status -eq 'Valid') -and ($subject -match 'Valve|Microsoft Windows Hardware Compatibility')
            return [pscustomobject]@{
                Found = $true
                Directory = $dir
                InfPath = $inf
                CatPath = $cat
                SignatureVerified = $verified
                Signer = $subject
            }
        }
    }
    return [pscustomobject]@{
        Found = $false
        Directory = $null
        InfPath = $null
        CatPath = $null
        SignatureVerified = $false
        Signer = $null
    }
}

function Get-MicDriverProvisioningPlan([bool]$HasIndependentVirtualMic, [string]$OverrideSteamDir = $null) {
    if ($HasIndependentVirtualMic) {
        return [pscustomobject]@{
            Action = 'ready'
            Message = '已检测到可用的独立虚拟麦克风驱动，无需额外安装驱动。'
            LocalSteamDriver = $null
            OfficialLinks = @()
        }
    }
    $localSteam = Find-LocalOfficialSteamMicDriver $OverrideSteamDir
    if ($localSteam.Found -and $localSteam.SignatureVerified) {
        return [pscustomobject]@{
            Action = 'install-local-steam-driver'
            Message = '检测到本机官方 Steam 客户端自带的 WHQL 签名虚拟麦克风驱动，可选择由系统 pnputil 安装（零第三方再分发）。'
            LocalSteamDriver = $localSteam
            OfficialLinks = @(
                @{ Name = 'VB-Audio Cable A+B 官方页面'; Url = 'https://vb-audio.com/Cable/' }
            )
        }
    }
    return [pscustomobject]@{
        Action = 'open-official-guide'
        Message = '未检测到独立虚拟麦克风驱动。请从官方渠道安装独立 VB-Audio Cable A+B 或 Steam 客户端（标准 VB-CABLE 保留给声音跟随，插件不打包未授权驱动文件）。'
        LocalSteamDriver = $localSteam
        OfficialLinks = @(
            @{ Name = 'VB-Audio Cable A+B 官方页面'; Url = 'https://vb-audio.com/Cable/' },
            @{ Name = 'Steam 官方客户端'; Url = 'https://store.steampowered.com/' }
        )
    }
}

function Invoke-LocalSteamMicDriverInstall([string]$InfPath, [scriptblock]$RunPnpUtil = $null) {
    Assert-MicRegularPath $InfPath
    $dir = Split-Path -LiteralPath $InfPath -Parent
    $checked = Find-LocalOfficialSteamMicDriver $dir
    if (!$checked.Found -or !$checked.SignatureVerified) {
        throw 'Steam driver signature verification failed（本机 Steam 虚拟麦克风驱动签名校验未通过，已中止安装）。'
    }
    if ($RunPnpUtil) {
        return & $RunPnpUtil $InfPath
    }
    $pnputil = Join-Path $env:SystemRoot 'System32\pnputil.exe'
    $proc = Start-Process -FilePath $pnputil -ArgumentList "/add-driver `"$InfPath`" /install" -Wait -PassThru -WindowStyle Hidden
    if ($proc.ExitCode -ne 0 -and $proc.ExitCode -ne 3010) {
        throw "pnputil failed（驱动安装失败，退出码 $($proc.ExitCode)）。"
    }
    return $proc.ExitCode
}
