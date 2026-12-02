param([string]$Sources = (Split-Path $PSScriptRoot), [string]$Variant = 'after')
$ErrorActionPreference = 'Stop'
$lab = Join-Path $PSScriptRoot ('artifacts\startup-' + $Variant)
$null = New-Item -ItemType Directory -Path $lab -Force
$nonce = [Guid]::NewGuid().ToString('N')
$portFile = Join-Path $lab "$nonce.port"
$serverJs = Join-Path $lab 'serverinfo.js'
@"
const http = require('node:http'), fs = require('node:fs');
const server = http.createServer((req,res) => {
    if (req.url !== '/serverinfo') { res.writeHead(404); res.end(); return; }
    res.end('<root><state>SUNSHINE_SERVER_BUSY</state></root>');
});
server.listen(0, '127.0.0.1', () => fs.writeFileSync(process.argv[2], String(server.address().port)));
"@ | Set-Content -Encoding ASCII $serverJs
$server = Start-Process node.exe -WindowStyle Hidden -PassThru -ArgumentList "`"$serverJs`" `"$portFile`""
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while (!(Test-Path -LiteralPath $portFile)) {
        if ($server.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'Fixture server did not start' }
        Start-Sleep -Milliseconds 15
    }
    $config = Join-Path $lab 'fixture-sunshine.conf'
    'port = ' + (Get-Content -LiteralPath $portFile) | Set-Content -LiteralPath $config -Encoding ASCII
    @{sunshineConfig = $config} | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $lab 'managed.json') -Encoding UTF8
    Copy-Item (Join-Path $Sources 'MonitorProbe.cs') $lab -Force

    $launch = Get-Content (Join-Path $Sources 'launch.ps1') -Raw -Encoding UTF8
    $parseErrors = $null
    $tokens = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseInput($launch, [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count) { throw 'Could not parse launch fixture source' }
    $hotspot = $ast.Find({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Start-MobileHotspot'}, $true)
    if (!$hotspot) { throw 'Fixture hotspot function not found' }
    $launch = $launch.Replace($hotspot.Extent.Text, 'function Start-MobileHotspot { Get-HotspotAddress }')
    $stubs = 'function Get-Service { param($Name) if ($Name -ne ''SunshineService'') { throw ''Unexpected service lookup'' }; @{Status=''Running''} }',
        'function Start-Process { throw ''Starting an external process is forbidden in this fixture'' }',
        'Set-StrictMode -Version Latest'
    $launch = $launch.Replace('Set-StrictMode -Version Latest', ($stubs -join "`n"))
    $launch = $launch.Replace('Local\TabletDisplayLauncher', 'Local\Stage1Launcher-' + $nonce)
    if ($Variant -eq 'before') {
        $launch = $launch.Replace("    `$step = '移动热点'", "    `$phaseClock = [Diagnostics.Stopwatch]::StartNew()`n    `$step = '移动热点'")
        $launch = $launch.Replace("    `$step = 'Sunshine'", "    Write-Host ('      网络检查 {0} ms' -f `$phaseClock.ElapsedMilliseconds)`n    `$phaseClock.Restart()`n    `$step = 'Sunshine'")
        $launch = $launch.Replace("    `$step = '虚拟屏幕'", "    Write-Host ('      串流组件检查 {0} ms' -f `$phaseClock.ElapsedMilliseconds)`n    `$phaseClock.Restart()`n    `$step = '虚拟屏幕'")
        $oldCompile = "    Add-Type -Path (Join-Path `$PSScriptRoot 'MonitorProbe.cs')"
        $launch = [regex]::Replace($launch, '(?m)^' + [regex]::Escape($oldCompile) + '(?=\r?$)', (
            $oldCompile + "`n    Write-Host ('      虚拟屏阶段 {0} ms' -f `$phaseClock.ElapsedMilliseconds)"))
        if (!$launch.Contains('虚拟屏阶段')) { throw 'Missing baseline display timer' }
    }
    $textModule = Join-Path $Sources 'TextFiles.ps1'
    if (Test-Path -LiteralPath $textModule) { Copy-Item -LiteralPath $textModule -Destination $lab }
    $fixtureLaunch = Join-Path $lab 'launch.ps1'
    Set-Content -LiteralPath $fixtureLaunch -Value $launch -Encoding UTF8
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    & powershell.exe -NoProfile -NonInteractive -File $fixtureLaunch -Desktop -PanelReady |
        ForEach-Object { $_ -replace '已就绪，电脑地址 .+$', '已就绪，电脑地址已隐藏' }
    if ($LASTEXITCODE) { throw 'Fixture launch failed' }
    "launch.ps1 fixture process wall: $($elapsed.ElapsedMilliseconds) ms"

    $recovery = Get-Content (Join-Path $Sources 'Start-SecondDisplay.ps1') -Raw -Encoding UTF8
    $recovery = $recovery.Replace(
        'Join-Path ([Environment]::GetFolderPath(''LocalApplicationData'')) ''TabletDisplay\second-display''',
        'Join-Path $PSScriptRoot ''fixture-second-display''')
    $recovery = $recovery.Replace('Local\TabletDisplaySecondDisplay', 'Local\Stage1Recovery-' + $nonce)
    if (!$recovery.Contains("Join-Path `$PSScriptRoot 'fixture-second-display'") -or
        $recovery.Contains('Local\TabletDisplaySecondDisplay')) { throw 'Recovery fixture isolation failed' }
    if ($Variant -eq 'before') {
        $fixtureRecovery = Join-Path $lab 'Start-SecondDisplay.ps1'
        Set-Content -LiteralPath $fixtureRecovery -Value $recovery -Encoding UTF8
        $elapsed.Restart()
        & powershell.exe -NoProfile -NonInteractive -File $fixtureRecovery -RecoverPrimaryIdentity
        if ($LASTEXITCODE) { throw 'Fixture recovery failed' }
        "Empty recovery child wall: $($elapsed.ElapsedMilliseconds) ms"
    }
} finally {
    if (!$server.HasExited) { $server.Kill() }
    $server.WaitForExit()
    $server.Dispose()
}
