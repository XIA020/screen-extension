using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

internal static class P0Checks
{
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    private static void CheckPipe(string command, string output, string error, int exit, string name)
    {
        using (var child = Process.Start(PowerShellProcess.StartInfo(command)))
        {
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(10000) || !System.Threading.Tasks.Task.WaitAll(
                new System.Threading.Tasks.Task[] { stdout, stderr }, 1000))
                throw new InvalidOperationException("PowerShell fixture timed out");
            if (child.ExitCode != exit || stdout.Result.Replace("\r\n", "\n") != output.Replace("\r\n", "\n") || stderr.Result != error)
                throw new InvalidOperationException(string.Format("{0}: exit={1} stdout={2} stderr={3}", name,
                    child.ExitCode, stdout.Result, stderr.Result));
            Check(true, name);
        }
    }

    internal static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try { return Run(args); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }

    private static int Run(string[] args)
    {
        const string output = "找不到虚拟屏驱动";
        const string error = @"中文路径 C:\测试用户\配置";
        CheckPipe("Write-Host " + PowerShellProcess.Quote(output) + "; try { throw " +
            PowerShellProcess.Quote(error) + " } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 29 }",
            output + Environment.NewLine, error + Environment.NewLine, 29, "PowerShell stdout/stderr UTF-8 and exit status");
        CheckPipe("& " + PowerShellProcess.Quote(Path.Combine(args[0], "中文脚本 空 格.ps1")) +
            " -Value " + PowerShellProcess.Quote("{端点}") + "; exit $LASTEXITCODE",
            "{端点}" + Environment.NewLine, "", 10, "Windows PowerShell Unicode script path, arguments and script exit");
        Check(WindowsEnvironment.ArchitectureName(0x8664) == "x64" &&
            WindowsEnvironment.ArchitectureName(0xaa64) == "ARM64" &&
            WindowsEnvironment.ArchitectureName(0x014c) == "x86" &&
            WindowsEnvironment.ArchitectureName(0) == "unknown", "IsWow64Process2 native machine mapping");
        Check(WindowsEnvironment.Build() > 0 && WindowsEnvironment.NativeArchitecture() != "unknown",
            "native Windows APIs return real host information");

        var utf8 = new UTF8Encoding(false, true);
        var json = new JavaScriptSerializer();
        string log = Path.Combine(args[0], "敏感路径-私人用户名.log");
        string[] secrets = { "fixture-secret-password", "432167", "fixture-secret-private-key",
            "私人用户名", "8.8.8.8", "2001:4860:4860::8888", "fixture-basic-token" };
        File.WriteAllText(log, "Error: password=" + secrets[0] + " PIN=" + secrets[1] +
            " C:\\Users\\" + secrets[3] + " " + secrets[4] + " " + secrets[5] +
            " Authorization: Basic " + secrets[6] + "\r\n-----BEGIN PRIVATE KEY-----\r\n" +
            secrets[2] + "\r\n-----END PRIVATE KEY-----\r\n", utf8);
        string wire = utf8.GetString(utf8.GetBytes(json.Serialize(DiagnosticReport.Collect(log, args[0], true))));
        var report = json.Deserialize<Dictionary<string, object>>(wire);
        foreach (var key in new[] { "version", "build", "osBuild", "nativeArchitecture", "region",
            "codePages", "gpuAdapters", "display", "sunshineServices", "ports", "audio", "logs", "textEncoding" })
            if (!report.ContainsKey(key)) throw new InvalidOperationException("Missing field " + key);
        Check(wire.Contains("运行错误") && wire.Contains("\"encoding\":\"utf8\"") && !wire.StartsWith("\uFEFF", StringComparison.Ordinal),
            "diagnostic JSON fields, classified log and UTF-8");
        foreach (var secret in secrets)
            if (wire.Contains(secret)) throw new InvalidOperationException("Sensitive fixture was exported");
        Check(!wire.Contains("PRIVATE KEY") && !wire.Contains("Authorization") &&
            !wire.Contains(@"C:\\Users\\"), "diagnostic secret, path and address exclusion");
        return 0;
    }
}
