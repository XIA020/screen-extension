$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$addTypeCheck = @'
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -ne 5 -or $PSVersionTable.PSVersion.Minor -ne 1) {
    throw 'Expected Windows PowerShell 5.1'
}
$root = '__ROOT__'
Add-Type -Path (Join-Path $root 'DisplayPaths.cs')
Add-Type -Path (Join-Path $root 'installer/AudioDefaultEndpoints.cs')
if (!('TabletDisplay.DisplayPaths' -as [type]) -or !('AudioDefaultEndpoints' -as [type])) {
    throw 'Expected both installer types to load'
}
'Both installer types loaded'
'@.Replace('__ROOT__', $root.Replace("'", "''"))
$encodedCheck = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($addTypeCheck))
try {
    $ErrorActionPreference = 'Continue'
    $checkOutput = @(& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand $encodedCheck 2>&1)
    $checkExit = $LASTEXITCODE
} finally {
    $ErrorActionPreference = 'Stop'
}
if ($checkExit -ne 0 -or $checkOutput.Count -ne 1 -or $checkOutput[0] -cne 'Both installer types loaded') {
    throw "Sequential Add-Type check failed (exit $checkExit): $checkOutput"
}
'PASS Windows PowerShell 5.1 loads both installer types in one clean process with no errors'

. (Join-Path $root 'TextFiles.ps1')
$artifact = Join-Path $PSScriptRoot 'artifacts'
$null = New-Item -ItemType Directory -Path $artifact -Force
foreach ($name in 'launch.ps1','Start-SecondDisplay.ps1','installer/ProductHost.ps1','installer/Install.ps1') {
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

foreach ($name in 'Assert-RegularPath','Initialize-UnicodeShellLink','Get-DesktopShortcutTarget',
    'New-DesktopShortcut','Update-OwnedLegacyShortcut','Remove-OwnedDesktopShortcut') {
    $definition = $ast.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
}
$isolatedBase = $null
$box = Join-Path $artifact ('shortcut-' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $box 'ProgramFiles\TabletDisplay'
$desktop = Join-Path $box 'Desktop'
$shortcut = Join-Path $desktop '屏幕扩展控制台.lnk'
$legacy = Join-Path $app 'launch.cmd'
$panel = Join-Path $app 'CameraPreview.exe'
$null = New-Item -ItemType Directory -Path $app,$desktop -Force
'rem fixture' | Set-Content -LiteralPath $legacy -Encoding ASCII
'fixture' | Set-Content -LiteralPath $panel -Encoding ASCII
Initialize-UnicodeShellLink

function Assert-PanelShortcut {
    $link = [TabletDisplay.UnicodeShellLink]::Read($shortcut)
    if ($link.TargetPath -ne $panel -or $link.Arguments -ne '--launch' -or
        $link.WorkingDirectory -ne $app -or $link.IconLocation -ne "$panel,0") {
        throw 'Incorrect saved console shortcut'
    }
}

New-DesktopShortcut $app $desktop
Assert-PanelShortcut
'PASS Unicode creation persists target, arguments, work directory and icon'
Remove-OwnedDesktopShortcut $desktop ($app + '\')
if (Test-Path -LiteralPath $shortcut) { throw 'Fresh shortcut survived cleanup' }
'PASS cleanup removes a freshly created shortcut'

[TabletDisplay.UnicodeShellLink]::Write($shortcut, $legacy, '', $app, $legacy)
if ([TabletDisplay.UnicodeShellLink]::Read($shortcut).TargetPath -ne $legacy) { throw 'Incorrect legacy fixture target' }
$hash = (Get-FileHash -LiteralPath $shortcut).Hash
$redirectedDesktop = Join-Path $box 'redirected-desktop'
$null = New-Item -ItemType Junction -Path $redirectedDesktop -Target $desktop
try {
    Update-OwnedLegacyShortcut $app $redirectedDesktop
    if ((Get-FileHash -LiteralPath $shortcut).Hash -ne $hash) { throw 'Shortcut under reparse desktop was modified' }
    'PASS migration skips shortcut under reparse desktop'
} finally { [IO.Directory]::Delete($redirectedDesktop) }

Update-OwnedLegacyShortcut $app $desktop
Assert-PanelShortcut
'PASS Unicode migration replaces the Chinese legacy link in place and persists all four fields'

function Invoke-FixtureUninstall {
    $previousTemp = $env:TEMP
    $previousTmp = $env:TMP
    try {
        $env:TEMP = $env:TMP = $artifact
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'installer/Install.ps1') -IsolatedRoot $box -Uninstall
        if ($LASTEXITCODE) { throw "Fixture uninstall failed: $LASTEXITCODE" }
    } finally {
        $env:TEMP = $previousTemp
        $env:TMP = $previousTmp
    }
}
Invoke-FixtureUninstall
if (Test-Path -LiteralPath $shortcut) { throw 'Migrated shortcut survived uninstall' }
'PASS isolated uninstall removes the owned migrated Unicode shortcut'

$externalDirectory = Join-Path $box '外部程序'
$null = New-Item -ItemType Directory -Path $externalDirectory -Force
$externalTarget = Join-Path $externalDirectory 'launch.cmd'
'rem fixture' | Set-Content -LiteralPath $externalTarget -Encoding ASCII
[TabletDisplay.UnicodeShellLink]::Write($shortcut, $externalTarget, '', $externalDirectory, $externalTarget)
$hash = (Get-FileHash -LiteralPath $shortcut).Hash
New-DesktopShortcut $app $desktop
Update-OwnedLegacyShortcut $app $desktop
Invoke-FixtureUninstall
if ((Get-FileHash -LiteralPath $shortcut).Hash -ne $hash) { throw 'External shortcut was modified' }
'PASS creation, migration and isolated uninstall preserve an external Unicode shortcut byte for byte'

$isolatedBase = $box
Remove-Item -LiteralPath $shortcut -Force
$null = New-Item -ItemType Directory -Path $app -Force
$legacy | Set-Content -LiteralPath $shortcut -Encoding UTF8
Update-OwnedLegacyShortcut $app $desktop
if ((Get-Content -LiteralPath $shortcut -Raw -Encoding UTF8).Trim() -ne $panel) {
    throw 'Isolated text shortcut failed to migrate'
}
Invoke-FixtureUninstall
if (Test-Path -LiteralPath $shortcut) { throw 'Isolated text shortcut survived uninstall' }
'PASS isolated text shortcut still migrates and is removed on uninstall'

if (!('TabletDisplay.DisplayPaths' -as [type])) {
    Add-Type -Path (Join-Path $root 'DisplayPaths.cs')
}
$removeMethod = [TabletDisplay.DisplayPaths].GetMethod('RemoveOrphanedTargets', [Reflection.BindingFlags]'Public,Static')
if (!$removeMethod -or $removeMethod.GetParameters().Count -ne 4) {
    throw 'DisplayPaths.RemoveOrphanedTargets must be public static with 4 parameters'
}
$noopRemoved = [TabletDisplay.DisplayPaths]::RemoveOrphanedTargets($null, { $true }, $null, $null)
if ($noopRemoved -ne 0) {
    throw "Expected protected RemoveOrphanedTargets call to return 0, got $noopRemoved"
}
'PASS DisplayPaths.RemoveOrphanedTargets is public static and accepts PowerShell ScriptBlock with null recovery'

$productHostPath = Join-Path $root 'installer\ProductHost.ps1'
$phTokens = $null
$phErrors = $null
$phAst = [Management.Automation.Language.Parser]::ParseFile($productHostPath, [ref]$phTokens, [ref]$phErrors)
if ($phErrors.Count) { throw ($phErrors | Out-String) }
$cleanupFn = $phAst.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-PostProbeVirtualDisplayCleanup'
}, $true)
$installFn = $phAst.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-ProductHostInstall'
}, $true)
if (!$cleanupFn -or !$installFn) { throw 'Missing post-probe virtual display cleanup functions in ProductHost.ps1' }
if ($cleanupFn.Extent.Text -notmatch '\[TabletDisplay\.DisplayPaths\]::RemoveOrphanedTargets\(\$null,\s*\{\s*\$false\s*\},\s*\$null,\s*\$null\)') {
    throw 'Invoke-PostProbeVirtualDisplayCleanup must invoke DisplayPaths.RemoveOrphanedTargets($null, { $false }, $null, $null)'
}
if ($installFn.Extent.Text -notmatch '\$probedVirtualDisplay\s*=\s*\$true' -or
    $installFn.Extent.Text -notmatch 'Wait-ProductHost' -or
    $installFn.Extent.Text -notmatch 'if\s*\(\$probedVirtualDisplay\s*-and\s*!\$isolatedBase\)\s*\{\s*Invoke-PostProbeVirtualDisplayCleanup\s*\}') {
    throw 'Invoke-ProductHostInstall must run post-probe virtual display cleanup only after first probe in non-isolated mode'
}
& {
    . $productHostPath
    $warnings = @(Invoke-PostProbeVirtualDisplayCleanup { throw 'simulated display cleanup failure' } 3>&1)
    if (!$warnings.Count -or ($warnings -join ' ') -notmatch 'simulated display cleanup failure') {
        throw 'Invoke-PostProbeVirtualDisplayCleanup did not absorb failure with warning'
    }
}
'PASS ProductHost.ps1 post-probe virtual display cleanup syntax, gating, and non-throwing catch verified'
