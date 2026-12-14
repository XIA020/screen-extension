#Requires -Version 5.1
param([string]$Setup,[string]$Sha256)
$ErrorActionPreference = 'Stop'

function Assert-PrototypeFile($Path) {
    for ($p=$Path; $p; $p=[IO.Path]::GetDirectoryName($p)) {
        if ([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint) {
            throw 'TD_UPDATE_LINK（路径含链接，已停止）。'
        }
    }
    if (![IO.File]::Exists($Path)) { throw "TD_UPDATE_FILE（缺少文件） $Path" }
}

function Invoke-PrototypePanel($Target,$ManagedRoot,$ServicePath,$HasProduct,$Package,$Digest,[scriptblock]$Approve) {
    $expected = Join-Path $Target 'live-audio-host\tools\sunshinesvc.exe'
    if ($HasProduct -or $ServicePath -notin $expected,('"'+$expected+'"')) {
        throw 'TD_UPDATE_CONFLICT（服务不匹配或另有受管安装）。'
    }
    if (Test-Path -LiteralPath $ManagedRoot) {
        $items = @(Get-ChildItem -LiteralPath $ManagedRoot -Force)
        if ($items.Count -ne 1 -or $items[0].Name -ne 'VirtualAdapterTask.exe') {
            throw 'TD_UPDATE_CONFLICT（发现另一安装或未知目录）。'
        }
        Assert-PrototypeFile $items[0].FullName
    }
    foreach ($name in 'existing-sunshine.json','host-migration-journal.json','CameraPreview.exe','ControlPanel.html') {
        Assert-PrototypeFile (Join-Path $Target $name)
    }
    Assert-PrototypeFile $expected
    $journal = Get-Content -LiteralPath "$Target\host-migration-journal.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $profile = Get-Content -LiteralPath "$Target\existing-sunshine.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($journal.branch -ne 'local-prototype' -or $journal.phase -ne 'verified' -or $journal.intent -ne 'migrate' -or
        $journal.originalSunshineRoot -notmatch '^[a-z]:\\' -or
        ([string]$journal.originalServicePathName).Trim('"') -ne (Join-Path $journal.originalSunshineRoot 'tools\sunshinesvc.exe') -or
        $profile.sunshineConfig -notin "$Target\live-audio-host\config\sunshine.conf","$($journal.originalSunshineRoot)\config\sunshine.conf") {
        throw 'TD_UPDATE_PROFILE（原型迁移或配置记录不匹配）。'
    }
    Assert-PrototypeFile $profile.sunshineConfig
    $bytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Package).Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','') }
    finally { $sha.Dispose() }
    if ($actual -ne $Digest) { throw 'TD_UPDATE_HASH（安装包与可信散列不符）。' }
    if (!(& $Approve)) { return 1223 }
    Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
    if (!$script:prototypeAssemblies) { $script:prototypeAssemblies = @{} }
    if (!$script:prototypeAssemblies.ContainsKey($actual)) {
        $script:prototypeAssemblies[$actual] = [Reflection.Assembly]::ReflectionOnlyLoad($bytes)
    }
    $assembly = $script:prototypeAssemblies[$actual]
    $zip = [IO.Compression.ZipArchive]::new($assembly.GetManifestResourceStream('payload.zip'))
    $backup = Join-Path $Target ('.panel-backup-' + [guid]::NewGuid().ToString('N'))
    $done = @()
    try {
        $null = New-Item -ItemType Directory -Path $backup
        foreach ($name in 'ControlPanel.html','CameraPreview.exe') {
            $entry = @($zip.Entries | Where-Object { $_.FullName.Replace('\','/') -eq "app/$name" })
            if ($entry.Count -ne 1) { throw 'TD_UPDATE_PAYLOAD（面板载荷不完整）。' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry[0],"$backup\$name.new")
            Assert-PrototypeFile "$Target\$name"
            [IO.File]::Replace("$backup\$name.new","$Target\$name","$backup\$name")
            $done += $name
        }
        Write-Host "已更新控制台，原文件位于 $backup"
        return 11
    } catch {
        foreach ($name in $done) {
            [IO.File]::Replace("$backup\$name","$Target\$name","$backup\$name.failed")
        }
        throw
    } finally { $zip.Dispose() }
}

if ($MyInvocation.InvocationName -eq '.') { return }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or ![Environment]::Is64BitProcess) {
    throw 'TD_UPDATE_USER（请使用未提权的普通用户和 64 位 Windows PowerShell）。'
}
if (Get-Process -Name CameraPreview -ErrorAction SilentlyContinue) { throw 'TD_UPDATE_BUSY（请先退出控制台）。' }
$svc = Get-CimInstance Win32_Service -Filter "Name='SunshineService'"
$dual = (Get-CimInstance Win32_Service -Filter "Name='TabletDisplayHostService'") -or
    (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay')
$result = Invoke-PrototypePanel 'D:\Projects\TabletDisplayLauncher' (Join-Path $env:ProgramFiles 'TabletDisplay') $svc.PathName $dual $Setup $Sha256 {
    (Read-Host '请断开串流并备份。仅替换旧原型控制台和网页，输入 YES 继续') -ceq 'YES'
}
exit $result
