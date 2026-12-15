#Requires -Version 5.1
param([Parameter(Mandatory)][string]$Setup,[Parameter(Mandatory)][string]$Sha256,[Alias('ExpectedVersion')][string]$Version='0.4.3')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$lab = (New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot ('artifacts\updater-' + [guid]::NewGuid().ToString('N')))).FullName
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$path = (Resolve-Path $Setup).Path
$csc = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
foreach ($tag in 'v0.3.0','v0.4.1') {
    $files = @('ReleaseUpdateManager.cs','AppVersion.cs')
    if ($tag -eq 'v0.4.1') { $files += 'WindowsEnvironment.cs','PowerShellProcess.cs' }
    $sources = foreach ($file in $files) {
        $source = Join-Path $lab "$tag-$file"
        git -C $root show ($tag + ':' + $file) | Set-Content -LiteralPath $source -Encoding UTF8
        if ($LASTEXITCODE) { throw "Missing $tag $file" }
        $source
    }
    $dll = Join-Path $lab "$tag.dll"
    & $csc /nologo /codepage:65001 /target:library /r:System.Web.Extensions.dll /r:System.Web.dll /r:System.Management.dll /r:System.Windows.Forms.dll "/out:$dll" @sources
    if ($LASTEXITCODE) { throw "Compile $tag" }
    $type = [Reflection.Assembly]::LoadFile($dll).GetType('ReleaseUpdateManager',$true)
    $name = 'TabletDisplay-Setup.exe'
    $hash = $type.GetMethod('ReadHash',[Reflection.BindingFlags]'Static,NonPublic').Invoke($null,@("$Sha256  $name",$name))
    $stream = [IO.File]::OpenRead($path)
    try {
        if ((Get-FileHash -InputStream $stream).Hash -ne $hash) { throw 'SHA256 mismatch' }
        $expected = if ($tag -eq 'v0.3.0') { [version]$Version } else { "v$Version" }
        $signed = $type.GetMethod('VerifyPackage',[Reflection.BindingFlags]'Static,NonPublic').Invoke($null,@($stream,$path,$expected))
        $type.GetMethod('VerifySignature',[Reflection.BindingFlags]'Static,NonPublic').Invoke($null,@($path,$signed))
        "PASS $tag original ReadHash, SHA256 $hash, VerifyPackage $Version, VerifySignature embedded=$signed"
    } finally { $stream.Dispose() }
}
