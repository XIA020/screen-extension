. (Join-Path $PSScriptRoot 'CameraDesktopRuntime.ps1')
$cameraComPath = 'virtual-camera\Source\VCamNetSampleSource.comhost.dll'
$cameraHostPath = 'virtual-camera\Host\bin\Release\net8.0-windows\TabletCameraHost.exe'
$cameraComKey = 'HKLM:\SOFTWARE\Classes\CLSID\{ccdbb60f-f432-4c95-854f-2f3925d0d832}\InprocServer32'

function Assert-CameraRegularPath([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        $item = Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Reparse point rejected（禁止使用重解析路径） $current"
        }
        $current = [IO.Path]::GetDirectoryName($current)
    }
}

function Invoke-CameraCom([string]$Dll, [switch]$Unregister) {
    Assert-CameraRegularPath $Dll
    $registered = Get-Item -LiteralPath $cameraComKey -ErrorAction SilentlyContinue
    if ($registered -and $registered.GetValue('') -ne $Dll) {
        if ($Unregister) { return }
        throw 'COM registration conflict（另一个安装目录已注册虚拟摄像头）。'
    }
    if ($Unregister -and !$registered) { return }
    $verb = if ($Unregister) { '/u /s' } else { '/s' }
    $process = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\regsvr32.exe') -ArgumentList "$verb ""$Dll""" -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "COM command failed（摄像头注册或注销失败） $($process.ExitCode)" }
}

function Install-CameraDesktopRuntime([string]$Staging) {
    $desktop = Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App'
    if (Get-ChildItem -LiteralPath $desktop -Directory -Filter '8.0.*' -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '^8\.0\.\d+$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'System.Windows.Forms.dll') -PathType Leaf) }) { return }
    $runtime = Join-Path $Staging $cameraDesktopRuntime.Name
    Invoke-WebRequest -UseBasicParsing -Uri $cameraDesktopRuntime.Uri -OutFile $runtime -TimeoutSec 120
    if ((Get-FileHash -LiteralPath $runtime -Algorithm SHA512).Hash -ne $cameraDesktopRuntime.Hash) {
        throw 'Desktop Runtime checksum mismatch（桌面运行时 SHA-512 不匹配）。'
    }
    Assert-CameraRuntimeSignature $runtime
    $process = Start-Process -FilePath $runtime -ArgumentList '/install /quiet /norestart' -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -eq 3010) { throw 'Restart required（桌面运行时要求重启，请重启后重试）。' }
    if ($process.ExitCode -ne 0) { throw "Desktop Runtime setup failed（桌面运行时安装失败） $($process.ExitCode)" }
}

function Expand-VerifiedCameraArchive([string]$Archive, [string]$Sha256, [string]$Stage, [version]$PanelVersion) {
    Assert-CameraRegularPath $Archive
    if ($Sha256 -notmatch '\A[0-9a-fA-F]{64}\z') { throw 'Invalid archive checksum（摄像头压缩包校验值无效）。' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Add-Type -AssemblyName System.IO.Compression
    $stream = [IO.File]::Open($Archive, 'Open', 'Read', 'Read')
    try {
        if ($stream.Length -gt 64MB -or (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $Sha256) {
            throw 'Archive checksum mismatch（摄像头压缩包大小或 SHA-256 不匹配）。'
        }
        $stream.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($stream, 'Read', $true)
        try {
            $entries = @{}
            $total = 0L
            foreach ($entry in $zip.Entries) {
                $name = $entry.FullName.Replace('\','/')
                $total += $entry.Length
                if ($entries.Count -ge 256 -or $total -gt 128MB -or $entries.ContainsKey($name)) {
                    throw 'Invalid ZIP contents（摄像头压缩包包含重复条目或超出大小限制）。'
                }
                $entries[$name] = $entry
            }
            $manifestEntry = $entries['virtual-camera-addon-manifest.json']
            if (!$manifestEntry -or $manifestEntry.Length -gt 64KB) { throw 'Manifest missing（摄像头组件清单缺失或超出大小限制）。' }
            $reader = [IO.StreamReader]::new($manifestEntry.Open())
            try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
            $lower = [version]$manifest.minPanelVersion
            $upper = [version]$manifest.maxPanelVersion
            $legacyContract = [version]'0.2.0'
            $compatible = $lower -and $upper -and (
                ($lower -le $PanelVersion -and $PanelVersion -le $upper) -or
                ($PanelVersion.Major -eq 0 -and $PanelVersion.Minor -eq 3 -and
                    $lower -le $legacyContract -and $legacyContract -le $upper))
            if ($manifest.schemaVersion -ne 1 -or $manifest.architecture -cne 'win-x64' -or !$compatible) {
                throw 'Incompatible camera add-on（摄像头组件与控制台版本或架构不兼容）。'
            }
            $version = [version]$manifest.version
            if (!$version -or @($manifest.files).Count -ne $entries.Count - 1) {
                throw 'Invalid manifest（摄像头组件版本或文件清单无效）。'
            }
            $verified = @{}
            foreach ($file in $manifest.files) {
                $name = [string]$file.path
                if ($name -cnotmatch '\Avirtual-camera/(?:LICENSE|(?:Host/bin/Release/net8\.0-windows|Source)/[A-Za-z0-9_][A-Za-z0-9_.-]*[A-Za-z0-9_-])\z' -or
                    $name -match '/(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|$)' -or
                    $verified.ContainsKey($name) -or !$entries.ContainsKey($name) -or $file.sha256 -notmatch '\A[0-9a-fA-F]{64}\z') {
                    throw "Invalid manifest path or checksum（摄像头文件路径或哈希无效） $name"
                }
                $destination = Join-Path $Stage ($name.Replace('/','\'))
                $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[$name], $destination)
                if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $file.sha256) {
                    throw "Component checksum mismatch（摄像头组件文件 SHA-256 不匹配） $name"
                }
                $verified[$name] = $true
            }
            foreach ($required in $cameraHostPath,$cameraComPath,'virtual-camera\LICENSE') {
                if (!$verified.ContainsKey($required.Replace('\','/'))) { throw "Component missing（摄像头组件缺少必要文件） $required" }
            }
            return $version.ToString()
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
}

function Open-CameraAddonLock([string]$Target) {
    Assert-CameraRegularPath $Target
    $lockPath = Join-Path $Target 'virtual-camera-addon.lock'
    Assert-CameraRegularPath $lockPath
    return [IO.FileStream]::new($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite,
        [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
}

function Install-CameraAddon([string]$Target, [string]$Archive, [string]$Sha256, [scriptblock]$Register, [scriptblock]$Unregister, [scriptblock]$Runtime, [string]$Source, [string]$PanelVersion) {
    Assert-CameraRegularPath $Target
    if (!$PanelVersion) {
        $panel = Join-Path $Target 'CameraPreview.exe'
        Assert-CameraRegularPath $panel
        if (Test-Path -LiteralPath $panel -PathType Leaf) {
            $PanelVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($panel).ProductVersion
        }
    }
    if ($PanelVersion -cmatch '\A0\.4\.[12](?:-beta\.[1-9][0-9]*)?\z') { $PanelVersion = '0.4.0' }
    $parsedVersion = $null
    if ($PanelVersion -notmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z' -or
        ![version]::TryParse($PanelVersion, [ref]$parsedVersion)) {
        throw 'Invalid panel version（无法确认控制台版本，已拒绝安装摄像头组件）。'
    }
    $lock = Open-CameraAddonLock $Target
    $directory = Join-Path $Target 'virtual-camera'
    $receipt = Join-Path $Target 'virtual-camera-addon.json'
    $stage = Join-Path $Target ('.camera-addon-' + [guid]::NewGuid().ToString('N'))
    $deployed = $false
    try {
        Assert-CameraRegularPath $directory
        Assert-CameraRegularPath $receipt
        if ((Test-Path -LiteralPath $directory) -or (Test-Path -LiteralPath $receipt)) {
            throw 'Existing camera files detected（已检测到摄像头文件，请先检查现有安装）。'
        }
        $null = New-Item -ItemType Directory -Path $stage
        $version = Expand-VerifiedCameraArchive $Archive $Sha256 $stage $parsedVersion
        & $Runtime $stage
        $stagedReceipt = Join-Path $stage 'virtual-camera-addon.json'
        @{
            version = $version
            source = $Source
            sha256 = $Sha256.ToUpperInvariant()
            owner = 'XIA020/screen-extension'
            installedAtUtc = [DateTime]::UtcNow.ToString('o')
        } | ConvertTo-Json | ForEach-Object { [IO.File]::WriteAllText($stagedReceipt, $_, [Text.UTF8Encoding]::new($false)) }
        [IO.Directory]::Move((Join-Path $stage 'virtual-camera'), $directory)
        $deployed = $true
        & $Register (Join-Path $Target $cameraComPath)
        [IO.File]::Move($stagedReceipt, $receipt)
    } catch {
        $failure = $_
        if ($deployed) {
            try { & $Unregister (Join-Path $Target $cameraComPath) }
            finally { Remove-Item -LiteralPath $directory -Recurse -Force }
        }
        throw $failure
    } finally {
        try {
            if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
        } finally { $lock.Dispose() }
    }
}

function Remove-CameraAddon([string]$Target, [scriptblock]$Unregister) {
    if (!(Test-Path -LiteralPath $Target -PathType Container)) { return }
    $lock = Open-CameraAddonLock $Target
    try {
        $directory = Join-Path $Target 'virtual-camera'
        $receipt = Join-Path $Target 'virtual-camera-addon.json'
        $dll = Join-Path $Target $cameraComPath
        Assert-CameraRegularPath $directory
        Assert-CameraRegularPath $dll
        Assert-CameraRegularPath $receipt
        if (Test-Path -LiteralPath $directory -PathType Container) {
            foreach ($item in Get-ChildItem -LiteralPath $directory -Recurse -Force) {
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw "Reparse point rejected（禁止使用重解析路径） $($item.FullName)"
                }
            }
        }
        if (Test-Path -LiteralPath $dll -PathType Leaf) {
            $hostExe = Join-Path $Target $cameraHostPath
            if (!$isolatedBase) {
                Get-Process -Name TabletCameraHost -ErrorAction SilentlyContinue |
                    Where-Object { $_.Path -eq $hostExe } | Stop-Process -Force
            }
            & $Unregister $dll
        }
        if (Test-Path -LiteralPath $directory -PathType Container) { Remove-Item -LiteralPath $directory -Recurse -Force }
        if (Test-Path -LiteralPath $receipt -PathType Leaf) { Remove-Item -LiteralPath $receipt -Force }
    } finally { $lock.Dispose() }
}
