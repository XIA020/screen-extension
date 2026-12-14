<#
.SYNOPSIS
    屏幕扩展发版自动化实测验收脚本（PowerShell 5.1 + ADB，零交互，运行 < 1 分钟）。
    规范见 docs/ACCEPTANCE_SPEC.md：两层结构（核心基线层 + 增量回归层），只增不改。
.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\verify_release.ps1
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\verify_release.ps1 -ExpectedVersion 0.4.2 -ExpectedAndroidVersion 12.12 -IncludeRecoveryTest
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\verify_release.ps1 -Mode UninstallVerify -UninstallType Full
#>
[CmdletBinding()]
param(
    [ValidateSet('Runtime', 'UninstallVerify')]
    [string]$Mode = 'Runtime',
    [ValidateSet('Normal', 'Full')]
    [string]$UninstallType = 'Full',
    [string]$ExpectedVersion = '0.4.2',
    [string]$ExpectedAndroidVersion = '12.12',
    [switch]$IncludeRecoveryTest
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$script:AppDir = Join-Path $env:ProgramFiles 'TabletDisplay'
try {
    $regInstallLoc = (Get-ItemProperty -LiteralPath 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay' -Name 'InstallLocation' -ErrorAction SilentlyContinue).InstallLocation
    if ($regInstallLoc -and [IO.Path]::IsPathRooted($regInstallLoc)) {
        $script:AppDir = [IO.Path]::GetFullPath($regInstallLoc).TrimEnd('\')
    }
} catch {}
$script:DataDir = Join-Path $env:ProgramData 'TabletDisplay'
$script:HostDir = Join-Path $script:AppDir 'live-audio-host'
$script:ConfigDir = Join-Path $script:HostDir 'config'
$script:ServiceName = 'TabletDisplayHostService'
$script:AndroidPkg = 'com.tabletdisplay.viewer'
$script:ManagedInfo = $null
$script:PrimaryPort = 48989
$script:BlockerFails = 0
$script:NonBlockerFails = 0
$script:PassCount = 0
$script:SkipCount = 0

function Write-CheckResult {
    param(
        [ValidateSet('PASS', 'FAIL', 'SKIP')][string]$Status,
        [string]$Name,
        [string]$Reason = '',
        [bool]$Blocker = $true,
        [string[]]$Context = @()
    )
    $tag = if ($Blocker) { '阻塞' } else { '非阻塞' }
    if ($Status -eq 'PASS') {
        $script:PassCount++
        Write-Host ("[PASS] {0}" -f $Name) -ForegroundColor Green
        return
    }
    if ($Status -eq 'SKIP') {
        $script:SkipCount++
        Write-Host ("[SKIP] {0} — {1}" -f $Name, $Reason) -ForegroundColor Yellow
        return
    }
    if ($Blocker) { $script:BlockerFails++ } else { $script:NonBlockerFails++ }
    Write-Host ("[FAIL] [{0}] {1} — {2}" -f $tag, $Name, $Reason) -ForegroundColor Red
    if ($Context -and $Context.Count -gt 0) {
        $Context | Select-Object -First 20 | ForEach-Object { Write-Host ("       {0}" -f $_) -ForegroundColor DarkGray }
    }
}

function Get-ManagedProfile {
    $path = Join-Path $script:AppDir 'managed.json'
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        try {
            $script:ManagedInfo = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($script:ManagedInfo.primaryPort) { $script:PrimaryPort = [int]$script:ManagedInfo.primaryPort }
        } catch { }
    }
}

function Invoke-Adb {
    param([string[]]$ArgsList)
    $adb = Get-Command adb.exe -ErrorAction SilentlyContinue
    if (-not $adb) { return $null }
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & $adb.Source @ArgsList 2>&1
        return [pscustomobject]@{ Code = $LASTEXITCODE; Lines = @($out | ForEach-Object { "$_" }) }
    } finally {
        $ErrorActionPreference = $prev
    }
}

# ==============================================================================
# 第一层：核心基线层（长期稳定，非架构变动不改）
# ==============================================================================

function Test-BaselineHostService {
    $svc = Get-Service -Name $script:ServiceName -ErrorAction SilentlyContinue
    if (-not $svc -or $svc.Status -ne 'Running') {
        $st = if ($svc) { $svc.Status } else { 'NotInstalled' }
        Write-CheckResult 'FAIL' '核心基线-宿主服务与进程' "服务 $($script:ServiceName) 状态异常: $st" $true
        return
    }
    $procs = @(Get-CimInstance Win32_Process -Filter "Name='sunshine.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($script:HostDir, [StringComparison]::OrdinalIgnoreCase) })
    if ($procs.Count -lt 1) {
        Write-CheckResult 'FAIL' '核心基线-宿主服务与进程' "未在 $($script:HostDir) 找到运行中的 sunshine.exe" $true
        return
    }
    Write-CheckResult 'PASS' '核心基线-宿主服务与进程'
}

function Test-BaselinePortListening {
    $panelPort = $script:PrimaryPort + 9
    $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty LocalPort)
    $missing = @($script:PrimaryPort, $panelPort | Where-Object { $listeners -notcontains $_ })
    if ($missing.Count -gt 0) {
        $ctx = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
            Where-Object { $_.LocalPort -ge 47980 -and $_.LocalPort -le 53100 } |
            ForEach-Object { "TCP $($_.LocalAddress):$($_.LocalPort) PID=$($_.OwningProcess)" })
        $reason = if ($missing.Count -eq 1 -and $missing[0] -eq $panelPort) {
            "缺少控制台端口 $panelPort（控制台未启动时不监听，请先打开桌面「屏幕扩展控制台」再运行验收）"
        } else {
            "缺少监听端口: " + ($missing -join ', ')
        }
        Write-CheckResult 'FAIL' '核心基线-主路与控制台端口监听' $reason $true $ctx
        return
    }
    Write-CheckResult 'PASS' '核心基线-主路与控制台端口监听'
}

function Test-BaselineVirtualDisplay {
    $devs = @(Get-PnpDevice -PresentOnly -Class Display -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -like 'ROOT\MTTVDD\*' })
    $ready = @($devs | Where-Object {
        if ($_.Status -eq 'OK') { return $true }
        $prob = (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_ProblemCode' -ErrorAction SilentlyContinue).Data
        return ($prob -eq 22)
    })
    if ($ready.Count -lt 1) {
        $ctx = @($devs | ForEach-Object { "$($_.InstanceId) Status=$($_.Status) FriendlyName=$($_.FriendlyName)" })
        Write-CheckResult 'FAIL' '核心基线-MttVDD虚拟显示设备' '未检测到就绪或闲置待机的 ROOT\MTTVDD\* 显示设备' $true $ctx
        return
    }
    Write-CheckResult 'PASS' '核心基线-MttVDD虚拟显示设备'
}

function Test-BaselineConfigAndVersion {
    $conf = Join-Path $script:ConfigDir 'sunshine.conf'
    if (-not (Test-Path -LiteralPath $conf -PathType Leaf)) {
        Write-CheckResult 'FAIL' '核心基线-配置编码与真实构建版本' "缺少 $conf" $true
        return
    }
    $bytes = [IO.File]::ReadAllBytes($conf)
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        Write-CheckResult 'FAIL' '核心基线-配置编码与真实构建版本' 'sunshine.conf 含有 UTF-8 BOM（应为无 BOM）' $true
        return
    }
    $panelExe = Join-Path $script:AppDir 'CameraPreview.exe'
    $ver = if (Test-Path -LiteralPath $panelExe) { (Get-Item -LiteralPath $panelExe).VersionInfo.ProductVersion } else { '' }
    if (-not $ver -or ($ExpectedVersion -and -not $ver.StartsWith($ExpectedVersion))) {
        Write-CheckResult 'FAIL' '核心基线-配置编码与真实构建版本' "CameraPreview.exe 版本不符: 实测='$ver' 预期='$ExpectedVersion'" $true
        return
    }
    Write-CheckResult 'PASS' '核心基线-配置编码与真实构建版本'
}

function Test-BaselineAdbAndClient {
    $res = Invoke-Adb @('devices')
    if (-not $res) { Write-CheckResult 'SKIP' '核心基线-ADB客户端版本与崩溃检查' '本机未找到 adb.exe'; return }
    $serials = @($res.Lines | Where-Object { $_ -match '^(\S+)\s+device$' } | ForEach-Object { $Matches[1] })
    if ($serials.Count -lt 1) { Write-CheckResult 'SKIP' '核心基线-ADB客户端版本与崩溃检查' '当前无在线 ADB 设备'; return }
    foreach ($s in $serials) {
        $dump = Invoke-Adb @('-s', $s, 'shell', 'dumpsys', 'package', $script:AndroidPkg)
        $verLine = ($dump.Lines | Select-String 'versionName=' | Select-Object -First 1).ToString().Trim()
        if (-not $verLine -or ($ExpectedAndroidVersion -and $verLine -notlike "*$ExpectedAndroidVersion*")) {
            Write-CheckResult 'FAIL' '核心基线-ADB客户端版本与崩溃检查' "设备 $s 版本不符: '$verLine' (预期 $ExpectedAndroidVersion)" $true
            return
        }
        $crash = Invoke-Adb @('-s', $s, 'logcat', '-d', '-t', '200', '-s', 'AndroidRuntime:E')
        $hits = @($crash.Lines | Where-Object { $_ -match $script:AndroidPkg })
        if ($hits.Count -gt 0) {
            Write-CheckResult 'FAIL' '核心基线-ADB客户端版本与崩溃检查' "设备 $s logcat 发现本应用崩溃记录" $true $hits
            return
        }
    }
    Write-CheckResult 'PASS' '核心基线-ADB客户端版本与崩溃检查'
}

function Test-BaselineForceKillRecovery {
    if (-not $IncludeRecoveryTest) {
        Write-CheckResult 'SKIP' '核心基线-异常强杀自动恢复' '默认跳过以防中断生产串流（加 -IncludeRecoveryTest 启用）'
        return
    }
    $target = Get-CimInstance Win32_Process -Filter "Name='sunshine.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($script:HostDir, [StringComparison]::OrdinalIgnoreCase) } |
        Select-Object -First 1
    if (-not $target) { Write-CheckResult 'FAIL' '核心基线-异常强杀自动恢复' '强杀前未找到宿主 sunshine.exe' $true; return }
    Stop-Process -Id $target.ProcessId -Force -ErrorAction SilentlyContinue
    $recovered = $false
    for ($i = 0; $i -lt 10; $i++) {
        Start-Sleep -Seconds 1
        $now = @(Get-CimInstance Win32_Process -Filter "Name='sunshine.exe'" -ErrorAction SilentlyContinue |
            Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($script:HostDir, [StringComparison]::OrdinalIgnoreCase) -and $_.ProcessId -ne $target.ProcessId })
        if ($now.Count -ge 1) { $recovered = $true; break }
    }
    if (-not $recovered) { Write-CheckResult 'FAIL' '核心基线-异常强杀自动恢复' '强杀后 10 秒内未由宿主服务拉起新进程' $true; return }
    Write-CheckResult 'PASS' '核心基线-异常强杀自动恢复'
}

# ==============================================================================
# 第二层：增量回归层（只增不改，每项 10~20 行独立函数）
# ==============================================================================

function Test-RegMttPipeReady {
    $pipeExists = [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\MTTVirtualDisplayPipe'
    $installLog = Get-ChildItem -Path $script:DataDir -Filter 'install*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    $timeoutHits = if ($installLog) { @(Select-String -LiteralPath $installLog.FullName -Pattern 'MTTVirtualDisplayPipe.*Timeout|Connect.*Timeout' -ErrorAction SilentlyContinue | ForEach-Object { $_.Line }) } else { @() }
    if (-not $pipeExists -and $timeoutHits.Count -gt 0) {
        Write-CheckResult 'FAIL' '回归-v0.4.2-MTT管道就绪与超时修复' 'MTTVirtualDisplayPipe 不存在且安装日志存在未恢复连接超时' $true $timeoutHits
        return
    }
    Write-CheckResult 'PASS' '回归-v0.4.2-MTT管道就绪与超时修复'
}

function Test-RegUpgradePreservation {
    $required = @(
        (Join-Path $script:AppDir 'managed.json'),
        (Join-Path $script:ConfigDir 'sunshine.conf'),
        (Join-Path $script:ConfigDir 'sunshine_state.json')
    )
    $missing = @($required | Where-Object { -not (Test-Path -LiteralPath $_ -PathType Leaf) })
    if ($missing.Count -gt 0) {
        Write-CheckResult 'FAIL' '回归-v0.4.2-升级保留配对与配置资产' ('缺少关键持久化文件: ' + ($missing -join ', ')) $true
        return
    }
    Write-CheckResult 'PASS' '回归-v0.4.2-升级保留配对与配置资产'
}

function Test-RegDualDisplayIsolation {
    $secondPort = $script:PrimaryPort + 100
    $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty LocalPort)
    if ($listeners -notcontains $secondPort) {
        Write-CheckResult 'SKIP' '回归-v0.4.2-双路独立端口隔离' "第二路端口 $secondPort 当前未活跃（仅单路或待机）"
        return
    }
    if ($listeners -notcontains $script:PrimaryPort) {
        Write-CheckResult 'FAIL' '回归-v0.4.2-双路独立端口隔离' "第二路($secondPort)活跃但主路($($script:PrimaryPort))已丢失" $true
        return
    }
    Write-CheckResult 'PASS' '回归-v0.4.2-双路独立端口隔离'
}

function Test-RegAudioFollowPrereq {
    $build = [Environment]::OSVersion.Version.Build
    $vb = @(Get-PnpDevice -Class Media -PresentOnly -ErrorAction SilentlyContinue | Where-Object { $_.FriendlyName -like '*VB-Audio*Virtual Cable*' -and $_.Status -eq 'OK' })
    if ($build -ge 26100 -and $vb.Count -lt 1) {
        Write-CheckResult 'FAIL' '回归-v0.4.2-声音跟随平台与VB-CABLE分支' "Win11 24H2+(Build $build) 完整模式下未检测到正常 VB-CABLE 设备" $false
        return
    }
    Write-CheckResult 'PASS' '回归-v0.4.2-声音跟随平台与VB-CABLE分支'
}

function Test-RegUninstallCleanliness {
    $svc = Get-Service -Name $script:ServiceName -ErrorAction SilentlyContinue
    $tasks = @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -like 'TabletDisplay*' })
    $fw = @(Get-NetFirewallRule -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like 'TabletDisplay*' -or $_.DisplayName -like '*屏幕扩展*' })
    $leftover = @()
    if ($svc) { $leftover += "残留服务: $($svc.Name) ($($svc.Status))" }
    if ($tasks.Count -gt 0) { $leftover += ($tasks | ForEach-Object { "残留计划任务: $($_.TaskName)" }) }
    if ($fw.Count -gt 0) { $leftover += ($fw | ForEach-Object { "残留防火墙规则: $($_.DisplayName)" }) }
    if ($UninstallType -eq 'Full' -and (Test-Path -LiteralPath $script:ConfigDir)) {
        $leftover += "彻底卸载后仍残留配置/配对目录: $($script:ConfigDir)"
    }
    if ($leftover.Count -gt 0) {
        Write-CheckResult 'FAIL' "回归-v0.4.2-卸载清理($UninstallType)" '检测到未清理干净的受管残留项' $true $leftover
        return
    }
    Write-CheckResult 'PASS' "回归-v0.4.2-卸载清理($UninstallType)"
}

# ==============================================================================
# 执行入口
# ==============================================================================

$sw = [Diagnostics.Stopwatch]::StartNew()
Write-Host ("=== 屏幕扩展自动化验收 [Mode={0}, Target=v{1} / Android {2}] ===" -f $Mode, $ExpectedVersion, $ExpectedAndroidVersion) -ForegroundColor Cyan

if ($Mode -eq 'Runtime') {
    Get-ManagedProfile
    Test-BaselineHostService
    Test-BaselinePortListening
    Test-BaselineVirtualDisplay
    Test-BaselineConfigAndVersion
    Test-BaselineAdbAndClient
    Test-BaselineForceKillRecovery
    Test-RegMttPipeReady
    Test-RegUpgradePreservation
    Test-RegDualDisplayIsolation
    Test-RegAudioFollowPrereq
} elseif ($Mode -eq 'UninstallVerify') {
    Test-RegUninstallCleanliness
}

$sw.Stop()
Write-Host ("--- 完成 ({0:N1}s): PASS={1}, SKIP={2}, 阻塞FAIL={3}, 非阻塞FAIL={4} ---" -f $sw.Elapsed.TotalSeconds, $script:PassCount, $script:SkipCount, $script:BlockerFails, $script:NonBlockerFails) -ForegroundColor Cyan

if ($script:BlockerFails -gt 0) { exit 1 }
exit 0
