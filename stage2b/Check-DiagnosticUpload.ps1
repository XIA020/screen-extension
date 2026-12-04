#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$lab = (New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot ('artifacts\diagnostic-upload-' + [Guid]::NewGuid().ToString('N')))).FullName
$exe = Join-Path $lab 'DiagnosticUploadChecks.exe'
try {
    & $csc /nologo /codepage:65001 /warnaserror /target:exe /platform:x64 "/out:$exe" /r:System.Web.Extensions.dll (Join-Path $root 'DiagnosticUploader.cs') (Join-Path $PSScriptRoot 'DiagnosticUploadChecks.cs')
    if ($LASTEXITCODE) { throw "DiagnosticUploadChecks compilation failed ($LASTEXITCODE)." }
    & $exe
    if ($LASTEXITCODE) { throw "DiagnosticUploadChecks failed ($LASTEXITCODE)." }
} finally {
    Remove-Item -LiteralPath $exe -ErrorAction SilentlyContinue
}
