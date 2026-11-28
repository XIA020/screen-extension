$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$artifact = Join-Path $PSScriptRoot 'artifacts'
$null = New-Item -ItemType Directory -Path $artifact -Force
foreach ($name in 'launch.ps1','Start-SecondDisplay.ps1','installer/Install.ps1') {
    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root $name), [ref] $tokens, [ref] $errors)
    if ($errors.Count) { throw ($errors | Out-String) }
    "PASS PowerShell AST $name"
}
$html = [IO.File]::ReadAllText((Join-Path $root 'ControlPanel.html'))
$scripts = [regex]::Matches($html, '(?is)<script\b[^>]*>(.*?)</script>')
if (!$scripts.Count) { throw 'No inline scripts found' }
for ($i = 0; $i -lt $scripts.Count; $i++) {
    $script = Join-Path $artifact "inline-$i.js"
    [IO.File]::WriteAllText($script, $scripts[$i].Groups[1].Value)
    & node --check $script
    if ($LASTEXITCODE) { throw 'node --check failed' }
    "PASS ControlPanel.html inline script $i"
}

$conditions = $ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.IfStatementAst] -and
        $node.Extent.Text -match '^if \(.*-LiteralPath \$shortcut' -and
        ($node.Extent.Text.Contains('$link.Arguments') -or $node.Extent.Text.Contains('$resolvedTarget.StartsWith'))
}, $true)
if ($conditions.Count -ne 2) { throw 'Expected the real creation and cleanup statements' }
$create = [scriptblock]::Create(($conditions | Where-Object { $_.Extent.Text.Contains('$link.Arguments') }).Extent.Text)
$cleanup = [scriptblock]::Create(($conditions | Where-Object { $_.Extent.Text.Contains('$resolvedTarget.StartsWith') }).Extent.Text)

# Execute only the shortcut statements, with the actual COM path and a fixture desktop.
$isolatedBase = $null
$app = Join-Path $artifact 'fixture-installed-app'
$desktop = Join-Path $artifact 'fixture-desktop'
$fullApp = $app.TrimEnd('\') + '\'
$shortcut = Join-Path $desktop 'Fixture Console.lnk'
$null = New-Item -ItemType Directory -Path $app,$desktop -Force
if (Test-Path -LiteralPath $shortcut) { Remove-Item -LiteralPath $shortcut -Force }
& $create
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut($shortcut)
$expected = Join-Path $app 'CameraPreview.exe'
if ($link.TargetPath -ne $expected -or $link.Arguments -ne '--launch' -or $link.WorkingDirectory -ne $app -or
    $link.IconLocation -ne "$expected,0") { throw 'Incorrect saved console shortcut' }
'PASS COM shortcut persists target, arguments, work directory and icon'
& $cleanup
if (Test-Path -LiteralPath $shortcut) { throw 'Owned shortcut survived cleanup' }
'PASS cleanup removes new shortcut'

$link = $shell.CreateShortcut($shortcut)
$link.TargetPath = Join-Path $app 'launch.cmd'
$link.Save()
& $cleanup
if (Test-Path -LiteralPath $shortcut) { throw 'Legacy shortcut survived cleanup' }
'PASS cleanup removes legacy shortcut'

$link = $shell.CreateShortcut($shortcut)
$link.TargetPath = Join-Path $artifact 'unowned.exe'
$link.Save()
& $create
& $cleanup
if (!(Test-Path -LiteralPath $shortcut) -or $shell.CreateShortcut($shortcut).TargetPath -ne (Join-Path $artifact 'unowned.exe')) {
    throw 'Foreign shortcut was replaced or removed'
}
'PASS creation and cleanup preserve foreign shortcut'

foreach ($name in 'Assert-RegularPath','Update-OwnedLegacyShortcut') {
    $definition = $ast.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
}
$migrationPath = Join-Path $desktop '屏幕扩展控制台.lnk'
$externalDirectory = Join-Path $artifact 'fixture-external'
$null = New-Item -ItemType Directory -Path $externalDirectory -Force
$externalTarget = Join-Path $externalDirectory 'launch.cmd'
'rem fixture' | Set-Content -LiteralPath $externalTarget -Encoding ASCII
$link = $shell.CreateShortcut($migrationPath)
$link.TargetPath = $externalTarget
$link.Save()
$hash = (Get-FileHash -LiteralPath $migrationPath).Hash
Update-OwnedLegacyShortcut $app $desktop
if ((Get-FileHash -LiteralPath $migrationPath).Hash -ne $hash) { throw 'Foreign launch.cmd shortcut was modified' }
'PASS migration preserves external launch.cmd shortcut byte for byte'

$redirectedDesktop = Join-Path $artifact ('fixture-desktop-link-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Junction -Path $redirectedDesktop -Target $desktop
try {
    $link = $shell.CreateShortcut($migrationPath)
    $link.TargetPath = Join-Path $app 'launch.cmd'
    $link.Save()
    $hash = (Get-FileHash -LiteralPath $migrationPath).Hash
    Update-OwnedLegacyShortcut $app $redirectedDesktop
    if ((Get-FileHash -LiteralPath $migrationPath).Hash -ne $hash) { throw 'Shortcut under reparse desktop was modified' }
    'PASS migration skips shortcut under reparse desktop'
} finally { [IO.Directory]::Delete($redirectedDesktop) }
