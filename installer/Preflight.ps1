function Get-PlatformSupport([string]$Architecture, [int]$Build, [bool]$AllowExperimentalWin10 = $false) {
    if ($Architecture -ne 'x64') {
        return @{ Level = 'blocked'; Message = "原生架构为 $Architecture。虚拟显示驱动仅支持原生 x64，请使用 Windows 10 2004 或更新版本的 x64 电脑。" }
    }
    if ($Build -ge 18362 -and $Build -lt 19041 -and $AllowExperimentalWin10) {
        return @{ Level = 'experimental-basic'; Message = 'Windows 10 实验准入已启用。仅提供基础扩展屏，关闭 VB-CABLE 自动安装与声音跟随，移动热点取决于网卡、驱动与策略。' }
    }
    if ($Build -lt 19041) {
        $message = '请升级至 Windows 10 2004 或更新版本后安装。'
        if ($Build -ge 18362) { $message += '如需试用，可用 --allow-experimental-win10 启动安装程序。' }
        return @{ Level = 'blocked'; Message = $message }
    }
    if ($Build -lt 22000) {
        return @{ Level = 'basic'; Message = 'Windows 10 基础模式。已关闭声音跟随与 VB-CABLE 自动安装。声音跟随需要 Windows 11 24H2 或更新版本；移动热点取决于网卡驱动与策略。' }
    }
    if ($Build -lt 26100) {
        return @{ Level = 'basic'; Message = 'Windows 11 基础模式。已关闭声音跟随与 VB-CABLE 自动安装。声音跟随需要 Windows 11 24H2 或更新版本。' }
    }
    return @{ Level = 'full'; Message = '支持屏幕扩展与声音跟随。声音跟随还需要可用的 VB-CABLE。' }
}

function Get-MttVddInstallHint {
    '首次安装虚拟显示驱动（MttVDD）时，若 Windows 安全中心提示发布者为 SignPath Foundation，点击「安装」即可继续。'
}

function Get-PortConflicts($Listeners, [string[]]$AllowedPrograms, [int[]]$Ports) {
    foreach ($listener in $Listeners) {
        if ($listener.Port -in $Ports -and (!$listener.Path -or $listener.Path -notin $AllowedPrograms)) { $listener }
    }
}

function Get-InstallPreflight($Service, [bool]$ServiceAllowed, [string[]]$OwnedPrograms,
    [bool]$Secondary, [string[]]$PrimaryPrograms = @(), $InstalledProfile, [bool]$AllowExperimentalWin10) {
    if (!('WindowsEnvironment' -as [type])) {
        $nativeSource = Join-Path $PSScriptRoot 'WindowsEnvironment.cs'
        if (!(Test-Path -LiteralPath $nativeSource -PathType Leaf)) { $nativeSource = Join-Path (Split-Path $PSScriptRoot) 'WindowsEnvironment.cs' }
        Add-Type -TypeDefinition (Get-TabletText $nativeSource)
    }
    $architecture = [WindowsEnvironment]::NativeArchitecture()
    $build = [WindowsEnvironment]::Build()
    $support = Get-PlatformSupport $architecture $build $AllowExperimentalWin10
    $problems = New-Object 'System.Collections.Generic.List[string]'
    $warnings = New-Object 'System.Collections.Generic.List[string]'
    if ($support.Level -eq 'blocked') { $problems.Add($support.Message) }

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $admin = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (!$admin) { $problems.Add('当前会话没有管理员权限。请用当前桌面账户以管理员身份运行安装程序。') }
    try {
        $session = (Get-Process -Id $PID).SessionId
        $shell = Get-CimInstance Win32_Process -Filter "Name='explorer.exe' AND SessionId=$session" | Select-Object -First 1
        $desktopSid = if ($shell) { (Invoke-CimMethod -InputObject $shell -MethodName GetOwnerSid).Sid }
    } catch { $desktopSid = $null }
    if (!$desktopSid -or $desktopSid -ne $identity.User.Value) {
        $warnings.Add('未能确认安装账户与桌面账户一致。跨账户提权可能导致配对凭据（DPAPI）和桌面快捷方式归属其他账户，请优先使用当前桌面账户提权。')
    }

    $coexist = ($Service -and !$ServiceAllowed) -or (Get-Service SunshineSvc -ErrorAction SilentlyContinue)
    $processes = @{}
    $plan = $null
    try {
        foreach ($process in (Get-CimInstance Win32_Process -Property ProcessId,Name,ExecutablePath)) {
            $processes[[int]$process.ProcessId] = $process
            if ($process.Name -eq 'sunshine.exe' -and
                (!$process.ExecutablePath -or $process.ExecutablePath -notin ($OwnedPrograms + $PrimaryPrograms))) { $coexist = $true }
        }
        # Empty listener sets are valid. The provider query avoids cmdlet no-match errors.
        $ports = @($script:PrimaryBases | ForEach-Object {
            $group = Get-ProductPortNumbers $_
            $group.Companion; $group.Camera; $group.Panel
            Get-StreamPorts $group.Primary TCP; Get-StreamPorts $group.Secondary TCP
            Get-StreamPorts $group.Primary UDP; Get-StreamPorts $group.Secondary UDP
        }) | Sort-Object -Unique
        $filter = ($ports | ForEach-Object { "LocalPort=$_" }) -join ' OR '
        $listeners = foreach ($entry in @(
            Get-CimInstance -Namespace root/StandardCimv2 -ClassName MSFT_NetTCPConnection -Filter "State=2 AND ($filter)"
            Get-CimInstance -Namespace root/StandardCimv2 -ClassName MSFT_NetUDPEndpoint -Filter $filter
        )) {
            $owner = $processes[[int]$entry.OwningProcess]
            [pscustomobject]@{ Port = [int]$entry.LocalPort; ProcessId = $entry.OwningProcess
                Name = if ($owner) { $owner.Name } else { '未知进程' }
                Path = if ($owner) { $owner.ExecutablePath };
                Protocol = if ($entry.CimClass.CimClassName -eq 'MSFT_NetTCPConnection') { 'TCP' } else { 'UDP' } }
        }
        $plan = Select-ProductPorts $listeners ($OwnedPrograms | Where-Object { $_ -like '*\live-audio-host\sunshine.exe' } | Select-Object -First 1) ($OwnedPrograms | Where-Object { $_ -like '*\CameraPreview.exe' } | Select-Object -First 1) $InstalledProfile
        if (!$plan) { $problems.Add('所有产品专属端口组均有占用。请释放一组端口后重试。') }
    } catch {
        $problems.Add('无法完成进程和端口占用检查。请以管理员身份重试并检查 Windows 网络管理服务。')
    }

    if ($support.Level -ne 'blocked') { $warnings.Add((Get-MttVddInstallHint)) }
    if ($coexist) { $warnings.Add('已检测到其他 Sunshine，将启用隔离模式共存。现有 Sunshine 服务和配置会保留。') }
    $iddCx = if ($build -ge 22000) { '1.6+' } elseif ($build -ge 19041) { '1.5' } elseif ($build -ge 18362) { '1.4' }
    $iddCxFile = Join-Path $env:SystemRoot 'System32\drivers\UMDF\IddCx.dll'
    $iddCxFileVersion = if (Test-Path -LiteralPath $iddCxFile) { [string][Diagnostics.FileVersionInfo]::GetVersionInfo($iddCxFile).FileVersion } else { $null }
    $gpus = try { @(Get-CimInstance Win32_VideoController | Select-Object -ExpandProperty Name) } catch {
        $warnings.Add('无法读取显卡列表。')
    }
    [pscustomobject]@{ Architecture = $architecture; OsBuild = $build; Support = $support.Level
        PlatformMessage = $support.Message; Administrator = $admin
        DesktopAccountConfirmed = [bool]($desktopSid -and $desktopSid -eq $identity.User.Value)
        SunshineService = if ($Service) { [string]$Service.State } else { 'not-found' };
        Isolation = $(if ($coexist) { "coexist" } else { "dedicated" }); Ports = $plan; IddCxPlatform = $iddCx; IddCxFileVersion = $iddCxFileVersion;
        GpuAdapters = @($gpus | Where-Object { $_ }); Problems = $problems.ToArray(); Warnings = $warnings.ToArray() }
}

function Format-InstallPreflight($Result) {
    $gpu = if ($Result.GpuAdapters.Count) { $Result.GpuAdapters -join '、' } else { '未发现' }
    $lines = @("Windows Build $($Result.OsBuild) · 原生 $($Result.Architecture)", "显卡：$gpu")
    if ($Result.PlatformMessage -and $Result.PlatformMessage -notin $Result.Problems) { $lines += $Result.PlatformMessage }
    if ($Result.Problems.Count) { $lines += $Result.Problems } else { $lines += '权限、串流服务与端口检查已通过。' }
    if ($Result.Ports) { $lines += "隔离端口：主路 $($Result.Ports.Primary)，副路 $($Result.Ports.Secondary)，伴随通道 $($Result.Ports.Companion)。" }
    $lines += $Result.Warnings
    return $lines -join [Environment]::NewLine
}
