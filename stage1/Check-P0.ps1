#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $root 'TextFiles.ps1')
. (Join-Path $root 'installer\Preflight.ps1')
$artifacts = Join-Path $PSScriptRoot 'artifacts'
$box = Join-Path $artifacts ('p0-check-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $box -Force

function Confirm([bool]$Condition, [string]$Name) {
    if (!$Condition) { throw "FAIL $Name" }
    "PASS $Name"
}

try {
    $case = @('cert = C:\测试用户\配置\证书.pem','audio_sink = 扬声器 测试','adapter_name = 中文显卡')
    $expect = ($case -join [Environment]::NewLine) + [Environment]::NewLine
    $path = Join-Path $box 'sunshine.conf'
    Write-TabletConfig $path $case $null
    $actual = Read-TabletText $path
    Confirm ($actual.Encoding -eq 'utf8' -and $actual.Text -ceq $expect -and
        [Convert]::ToBase64String($actual.Bytes) -ceq [Convert]::ToBase64String($script:TabletUtf8.GetBytes($expect))) 'sunshine.conf UTF-8/no BOM byte-exact round trip'

    foreach ($sample in @(
        @{ Name = 'ansi-936'; Encoding = [Text.Encoding]::GetEncoding(936); CodePage = 936 },
        @{ Name = 'utf16'; Encoding = [Text.Encoding]::Unicode; CodePage = 1252 },
        @{ Name = 'utf16-no-bom'; Encoding = [Text.UnicodeEncoding]::new($true, $false, $true); CodePage = 1252 },
        @{ Name = 'utf8-bom'; Encoding = [Text.Encoding]::UTF8; CodePage = 1252 }
    )) {
        $legacy = Join-Path $box ($sample.Name + '.conf')
        [byte[]]$bytes = $sample.Encoding.GetPreamble() + $sample.Encoding.GetBytes($expect)
        [IO.File]::WriteAllBytes($legacy, $bytes)
        $original = Read-TabletText $legacy $sample.CodePage
        Confirm ($original.Encoding -eq $sample.Name -and $original.Text -ceq $expect) "$($sample.Name) legacy decode"
        Write-TabletConfig $legacy $case $original
        $backup = @(Get-ChildItem -LiteralPath $box -Filter ($sample.Name + '.conf.*.bak'))
        Confirm ($backup.Count -eq 1 -and [Convert]::ToBase64String([IO.File]::ReadAllBytes($backup[0].FullName)) -ceq
            [Convert]::ToBase64String($bytes) -and (Read-TabletText $legacy).Encoding -eq 'utf8' -and
            (Get-TabletText $legacy) -ceq $expect) "$($sample.Name) backup and lossless migration"
    }

    Confirm ((Get-PlatformSupport 'x64' 19041).Level -eq 'basic' -and
        (Get-PlatformSupport 'x64' 19045).Level -eq 'basic') 'native x64 Win10 2004 and 22H2 basic'
    Confirm ((Get-PlatformSupport 'x64' 22000).Level -eq 'basic' -and (Get-PlatformSupport 'x64' 22631).Level -eq 'basic') 'Win11 21H2/23H2 basic'
    Confirm ((Get-PlatformSupport 'x64' 26100).Level -eq 'full') 'Win11 24H2 full'
    Confirm ((Get-PlatformSupport 'ARM64' 26100).Level -eq 'blocked') 'ARM64 host with emulated x64 process blocked'
    Confirm ((Get-PlatformSupport 'x86' 26100).Level -eq 'blocked') 'native x86 blocked'
    $listeners = @(
        @{ Port = 47989; Path = 'C:\Managed\sunshine.exe' },
        @{ Port = 47996; Path = 'C:\Other\app.exe' },
        @{ Port = 49984; Path = $null },
        @{ Port = 50011; Path = 'C:\Other\app.exe' }
    )
    $conflicts = @(Get-PortConflicts $listeners @('C:\Managed\sunshine.exe') @(47989,47996,49984))
    Confirm ($conflicts.Count -eq 2 -and $conflicts[0].Port -eq 47996 -and $conflicts[1].Port -eq 49984) 'foreign and unidentified port owners block'

    $tokens = $null
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'installer\Install.ps1'), [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw ($errors | Out-String) }
    foreach ($name in 'Assert-RegularPath','Initialize-UnicodeShellLink','Get-DesktopShortcutTarget','New-DesktopShortcut','Update-OwnedLegacyShortcut') {
        $definition = $ast.Find({
            param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
        }, $true)
        . ([scriptblock]::Create($definition.Extent.Text))
    }
    $app = Join-Path $box '应用 目录\控制台'
    $desktop = Join-Path $box 'OneDrive 模拟目录\桌面'
    $null = New-Item -ItemType Directory -Path $app,$desktop -Force
    $panel = Join-Path $app 'CameraPreview.exe'
    Write-TabletText $panel 'fixture'
    $shortcut = Join-Path $desktop '屏幕扩展控制台.lnk'
    $isolatedBase = $null
    New-DesktopShortcut $app $desktop
    $link = [TabletDisplay.UnicodeShellLink]::Read($shortcut)
    Confirm ($link.TargetPath -ceq $panel -and $link.WorkingDirectory -ceq $app -and
        $link.Arguments -ceq '--launch' -and $link.IconLocation -ceq "$panel,0") 'Unicode/space/redirected desktop shortcut round trip'
    [TabletDisplay.UnicodeShellLink]::Write($shortcut, $panel, '--wrong', $desktop, $panel)
    Update-OwnedLegacyShortcut $app $desktop
    $link = [TabletDisplay.UnicodeShellLink]::Read($shortcut)
    Confirm ($link.TargetPath -ceq $panel -and $link.Arguments -ceq '--launch' -and $link.WorkingDirectory -ceq $app) 'owned same-target shortcut repair'

    [IO.File]::WriteAllText((Join-Path $box '中文脚本 空 格.ps1'),
        'param([string]$Value); Write-Output $Value; exit 10', [Text.UTF8Encoding]::new($true))
    $compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $sources = 'AppVersion.cs','PowerShellProcess.cs','WindowsEnvironment.cs','DiagnosticReport.cs','DisplayPaths.cs',
        'AudioFollowDisplay.cs','ScreenArrangement.cs','MonitorProbe.cs','installer\AudioDefaultEndpoints.cs' | ForEach-Object { Join-Path $root $_ }
    $exe = Join-Path $box 'P0Checks.exe'
    $compileOptions = '/nologo','/codepage:65001','/utf8output','/warnaserror','/target:exe','/platform:x64',"/out:$exe",
        '/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Management.dll','/r:System.Web.Extensions.dll'
    & $compiler @compileOptions @sources (Join-Path $PSScriptRoot 'P0Checks.cs')
    if ($LASTEXITCODE) { throw 'P0Checks compile failed' }
    & $exe $box
    if ($LASTEXITCODE) { throw 'P0Checks failed' }
} finally {
    $ownedPath = [IO.Path]::GetFullPath($box)
    if ($ownedPath.StartsWith([IO.Path]::GetFullPath($artifacts) + '\p0-check-', [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $ownedPath -Recurse -Force
    }
}
