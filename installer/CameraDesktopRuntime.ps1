$cameraDesktopRuntime = @{
    Name = 'windowsdesktop-runtime-win-x64.exe'
    Uri = 'https://dotnetcli.azureedge.net/dotnet/WindowsDesktop/8.0.34/windowsdesktop-runtime-8.0.34-win-x64.exe'
    Algorithm = 'SHA512'
    Hash = 'e5d9049668425fdf88029005b33b563cd4793d5afc6841c9b9e1622119a06466536a60cb09708e0b6d58457c1c0c49ac415decba47ec7a06ebdf828aff903f62'
}

function Assert-CameraRuntimeSignature([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -ne 'CN=.NET, O=Microsoft Corporation, L=Redmond, S=Washington, C=US') {
        throw 'Invalid Desktop Runtime signature（桌面运行时签名验证失败）。'
    }
}
