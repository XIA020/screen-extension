using System;
using System.Diagnostics;
using System.IO;
using System.Text;

internal static class PowerShellProcess
{
    internal const string Utf8Prelude = "$ProgressPreference='SilentlyContinue';$ErrorActionPreference='Stop';[Console]::InputEncoding=[Console]::OutputEncoding=$OutputEncoding=[Text.UTF8Encoding]::new($false);";
    internal static string Quote(string value) { return "'" + value.Replace("'", "''") + "'"; }

    internal static ProcessStartInfo StartInfo(string command)
    {
        // Keep PowerShell's informational records off stderr, including Write-Host.
        // Fatal script errors are written using Console.Error by the caller.
        return new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = "-NoLogo -NoProfile -NonInteractive -OutputFormat Text -ExecutionPolicy Bypass -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(Utf8Prelude + "& { " + command + " } 3>&1 4>&1 5>&1 6>&1")),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
    }
}
