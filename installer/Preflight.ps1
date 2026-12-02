function Get-PlatformSupport([string]$Architecture, [int]$Build) {
    if ($Architecture -ne 'x64') {
        return @{ Level = 'blocked'; Message = "原生架构为 $Architecture。虚拟显示驱动仅支持原生 x64，请使用 x64 Windows 11 电脑。" }
    }
    if ($Build -lt 22000) {
        return @{ Level = 'blocked'; Message = '当前系统低于 Windows 11 安装门槛。Windows 10 x64 暂未开放安装，请升级至 Windows 11。' }
    }
    if ($Build -lt 26100) {
        return @{ Level = 'basic'; Message = '支持基础屏幕扩展。声音跟随自动关闭，升级至 Windows 11 24H2 或更新版本可启用。' }
    }
    return @{ Level = 'full'; Message = '支持屏幕扩展与声音跟随。声音跟随还需要可用的 VB-CABLE。' }
}

function Get-PortConflicts($Listeners, [string[]]$AllowedPrograms, [int[]]$Ports) {
    foreach ($listener in $Listeners) {
        if ($listener.Port -in $Ports -and (!$listener.Path -or $listener.Path -notin $AllowedPrograms)) { $listener }
    }
}

function Get-InstallPreflight($Service, [bool]$ServiceAllowed, [string[]]$OwnedPrograms,
    [bool]$Secondary, [string[]]$PrimaryPrograms = @()) {
    if (!('WindowsEnvironment' -as [type])) {
        $nativeSource = Join-Path $PSScriptRoot 'WindowsEnvironment.cs'
        if (!(Test-Path -LiteralPath $nativeSource -PathType Leaf)) { $nativeSource = Join-Path (Split-Path $PSScriptRoot) 'WindowsEnvironment.cs' }
        Add-Type -TypeDefinition (Get-TabletText $nativeSource)
    }
    $architecture = [WindowsEnvironment]::NativeArchitecture()
    $build = [WindowsEnvironment]::Build()
    $support = Get-PlatformSupport $architecture $build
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

    if ($Service -and !$ServiceAllowed) {
        $problems.Add('发现无关的 SunshineService。请保留现有实例，待支持独立共存后再安装。')
    }
    $aliasService = Get-Service SunshineSvc -ErrorAction SilentlyContinue
    if ($aliasService -or (!$Service -and (Test-AnySunshineServicePresent))) {
        $problems.Add('发现未能识别归属的 Sunshine 服务。请先确认现有实例。')
    }

    $processes = @{}
    try {
        foreach ($process in (Get-CimInstance Win32_Process -Property ProcessId,Name,ExecutablePath)) {
            $processes[[int]$process.ProcessId] = $process
            if ($process.Name -eq 'sunshine.exe') {
                if (!$process.ExecutablePath) {
                    $problems.Add("无法识别 Sunshine 进程归属（PID $($process.ProcessId)）。请用管理员权限复核。")
                } elseif ($process.ExecutablePath -notin ($OwnedPrograms + $PrimaryPrograms)) {
                    $problems.Add("发现外部 Sunshine 进程（PID $($process.ProcessId)）。请退出该实例后重试。")
                }
            }
        }
        # Empty listener sets are valid. The provider query avoids cmdlet no-match errors.
        $ports = @(47984,47989,48010,49984,49989,50010,47996)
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
        foreach ($conflict in (Get-PortConflicts $listeners $OwnedPrograms $ports)) {
            if ($Secondary -and $conflict.Port -in 47984,47989,48010 -and $conflict.Path -and $conflict.Path -in $PrimaryPrograms) { continue }
            $problems.Add("$($conflict.Protocol) 端口 $($conflict.Port) 被 $($conflict.Name)（PID $($conflict.ProcessId)）占用。请释放端口后重试。")
        }
    } catch {
        $problems.Add('无法完成进程和端口占用检查。请以管理员身份重试并检查 Windows 网络管理服务。')
    }

    $gpus = try { @(Get-CimInstance Win32_VideoController | Select-Object -ExpandProperty Name) } catch {
        $warnings.Add('无法读取显卡列表。')
    }
    [pscustomobject]@{ Architecture = $architecture; OsBuild = $build; Support = $support.Level
        PlatformMessage = $support.Message; Administrator = $admin
        DesktopAccountConfirmed = [bool]($desktopSid -and $desktopSid -eq $identity.User.Value)
        SunshineService = if ($Service) { [string]$Service.State } else { 'not-found' };
        GpuAdapters = @($gpus | Where-Object { $_ }); Problems = $problems.ToArray(); Warnings = $warnings.ToArray() }
}

function Format-InstallPreflight($Result) {
    $gpu = if ($Result.GpuAdapters.Count) { $Result.GpuAdapters -join '、' } else { '未发现' }
    $lines = @("Windows Build $($Result.OsBuild) · 原生 $($Result.Architecture)", $Result.PlatformMessage, "显卡：$gpu")
    if ($Result.Problems.Count) { $lines += $Result.Problems } else { $lines += '权限、串流服务与端口检查已通过。' }
    $lines += $Result.Warnings
    return $lines -join [Environment]::NewLine
}
