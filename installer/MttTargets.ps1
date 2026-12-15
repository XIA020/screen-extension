function Initialize-MttTargets(
    [scriptblock]$Count,
    [scriptblock]$Request,
    [scriptblock]$Pause = { Start-Sleep -Milliseconds 350 },
    [int]$MaxAttempts = 3,
    [scriptblock]$Fallback = $null,
    [scriptblock]$Detail = $null
) {
    if ($MaxAttempts -lt 1) { $MaxAttempts = 1 }
    for ($attempt = 0; $attempt -lt $MaxAttempts; $attempt++) {
        if ((& $Count) -ge 2) { return }
        try {
            & $Request
        } catch {
            $cause = $_.Exception.GetBaseException()
            if ($cause -isnot [TimeoutException] -and $cause -isnot [IO.IOException]) { throw }
            & $Pause
            continue
        }
        for ($poll = 0; $poll -lt 20; $poll++) {
            if ((& $Count) -ge 2) { return }
            & $Pause
        }
        if ((& $Count) -ge 2) { return }
        $suffix = ''
        if ($Detail) {
            try { $d = & $Detail; if ($d) { $suffix = " [$d]" } } catch {}
        }
        throw "TD_MTT_TARGETS_MISSING（驱动已接收请求，但 Windows 未枚举第二块虚拟屏。请重启 Windows，再运行安装程序。）$suffix。"
    }
    if ((& $Count) -ge 2) { return }
    if ($Fallback) {
        & $Fallback
        for ($poll = 0; $poll -lt 20; $poll++) {
            if ((& $Count) -ge 2) { return }
            & $Pause
        }
        if ((& $Count) -ge 2) { return }
    }
    $suffix = ''
    if ($Detail) {
        try { $d = & $Detail; if ($d) { $suffix = " [$d]" } } catch {}
    }
    throw "TD_MTT_PIPE_UNAVAILABLE（多次连接虚拟显示驱动通信管道超时或中断。请重启 Windows 后重跑安装包，若仍失败请反馈此错误码。）$suffix。"
}
