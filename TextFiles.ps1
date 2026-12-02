# Windows PowerShell loads script source with BOM. Product data uses UTF-8 without BOM.
$script:TabletUtf8 = [Text.UTF8Encoding]::new($false, $true)

function Read-TabletText([string]$Path, [int]$LegacyCodePage = [Text.Encoding]::Default.CodePage) {
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $stream = [IO.FileStream]::new($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
    try {
        $buffer = [IO.MemoryStream]::new()
        try {
            $stream.CopyTo($buffer)
            $bytes = $buffer.ToArray()
        } finally { $buffer.Dispose() }
    } finally { $stream.Dispose() }
    $encoding = $script:TabletUtf8
    $offset = 0
    $kind = 'utf8'
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191) {
        $offset = 3
        $kind = 'utf8-bom'
    } elseif ($bytes.Length -ge 2 -and
        (($bytes[0] -eq 255 -and $bytes[1] -eq 254) -or ($bytes[0] -eq 254 -and $bytes[1] -eq 255))) {
        $encoding = [Text.UnicodeEncoding]::new(($bytes[0] -eq 254), $false, $true)
        $offset = 2
        $kind = 'utf16'
    } elseif ($bytes.Length -ge 6 -and $bytes.Length % 2 -eq 0) {
        # Historical UTF-16 files without a BOM can be identified when their first
        # three characters are ASCII (for example, a config key or a log timestamp).
        foreach ($even in 0,1) {
            $odd = 1 - $even
            if ($bytes[$even] -gt 0 -and $bytes[$even] -lt 128 -and
                $bytes[$even + 2] -gt 0 -and $bytes[$even + 2] -lt 128 -and
                $bytes[$even + 4] -gt 0 -and $bytes[$even + 4] -lt 128 -and
                $bytes[$odd] -eq 0 -and $bytes[$odd + 2] -eq 0 -and $bytes[$odd + 4] -eq 0) {
                $encoding = [Text.UnicodeEncoding]::new(($even -eq 1), $false, $true)
                $kind = 'utf16-no-bom'
                break
            }
        }
    }
    try {
        $value = $encoding.GetString($bytes, $offset, $bytes.Length - $offset)
    } catch [Text.DecoderFallbackException] {
        if ($kind -ne 'utf8' -or $LegacyCodePage -eq 65001) { throw }
        $encoding = [Text.Encoding]::GetEncoding($LegacyCodePage,
            [Text.EncoderFallback]::ExceptionFallback, [Text.DecoderFallback]::ExceptionFallback)
        $value = $encoding.GetString($bytes)
        $kind = "ansi-$LegacyCodePage"
    }
    [pscustomobject]@{ Text = $value; Encoding = $kind; Bytes = $bytes }
}

function Get-TabletText([string]$Path) {
    (Read-TabletText $Path).Text
}

function Write-TabletText {
    param([Parameter(Mandatory, Position=0)][string]$Path,
        [Parameter(Mandatory, Position=1, ValueFromPipeline)][AllowEmptyString()][string]$Text)
    process { [IO.File]::WriteAllText($Path, $Text, $script:TabletUtf8) }
}

function Write-TabletConfig([string]$Path, [string[]]$Lines, $Original) {
    $temporary = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllLines($temporary, $Lines, $script:TabletUtf8)
        if ($Original) {
            $backup = [NullString]::Value
            if ($Original.Encoding -ne 'utf8') {
                $stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ')
                $backup = "$Path.$stamp.bak"
            }
            [IO.File]::Replace($temporary, $Path, $backup)
        } else {
            [IO.File]::Move($temporary, $Path)
        }
    } finally {
        [IO.File]::Delete($temporary)
    }
}
