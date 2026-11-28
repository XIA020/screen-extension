using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using System.Web.Script.Serialization;

internal static class CameraAddonChecks
{
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Key = "fixture";
    private static int installCalls;
    private static string lab, script, fixtureBase, apiBase;

    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException("FAIL " + label);
        Console.WriteLine("PASS " + label);
    }

    private static CameraAddonManager Manager(string mode, Action<string, string> install)
    {
        string box = Path.Combine(lab, mode);
        string app = Path.Combine(box, @"ProgramFiles\TabletDisplay");
        Directory.CreateDirectory(app);
        return new CameraAddonManager(app, new Uri(fixtureBase + "/" + mode + "/releases"), lab, install);
    }

    private static object Read(Uri uri, string method, HttpStatusCode expected)
    {
        var request = (HttpWebRequest)WebRequest.Create(uri);
        request.Proxy = null;
        request.Timeout = 5000;
        request.Method = method;
        if (method == "POST") request.ContentLength = 0;
        HttpWebResponse response;
        try { response = (HttpWebResponse)request.GetResponse(); }
        catch (WebException error)
        {
            if (error.Response == null) throw;
            response = (HttpWebResponse)error.Response;
        }
        using (response)
        using (var reader = new StreamReader(response.GetResponseStream()))
        {
            if (response.StatusCode != expected)
                throw new InvalidOperationException("Unexpected status: " + response.StatusCode + " " + uri);
            string body = reader.ReadToEnd();
            return body.Length == 0 ? null : Json.DeserializeObject(body);
        }
    }

    private static Dictionary<string, object> Describe(CameraAddonManager manager)
    {
        return Json.Deserialize<Dictionary<string, object>>(Json.Serialize(manager.Describe()));
    }

    private static Dictionary<string, object> Wait(CameraAddonManager manager)
    {
        var deadline = Stopwatch.StartNew();
        do
        {
            var state = Describe(manager);
            if (!(bool)state["busy"])
            {
                Check(Directory.GetDirectories(lab, "TabletDisplay-Camera-*").Length == 0, "download temporary directory cleaned");
                return state;
            }
            Thread.Sleep(30);
        } while (deadline.ElapsedMilliseconds < 15000);
        throw new TimeoutException("Camera installer did not settle.");
    }

    private static void VerifyFailure(string mode, string state, string message)
    {
        int before = installCalls;
        var manager = Manager(mode, (archive, hash) => Interlocked.Increment(ref installCalls));
        manager.BeginInstall();
        var result = Wait(manager);
        Check((string)result["state"] == state && ((string)result["message"]).Contains(message) &&
            !manager.Ready && installCalls == before, mode + " reports " + state + " and never calls installer");
    }

    private static void InstallWithStandin(string archive, string hash)
    {
        Interlocked.Increment(ref installCalls);
        var target = Path.Combine(lab, @"redirect\ProgramFiles\TabletDisplay");
        Directory.CreateDirectory(target);
        File.Copy(Path.Combine(lab, "CameraPreview.exe"), Path.Combine(target, "CameraPreview.exe"));
        var start = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + script +
            "\" -IsolatedRoot \"" + Path.Combine(lab, "redirect") +
            "\" -InstallVirtualCameraAddon -AddonArchive \"" + archive + "\" -ExpectedSha256 " + hash);
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        using (var process = Process.Start(start))
        {
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidOperationException("Isolated installer exit " + process.ExitCode);
        }
    }

    private static void CheckLocalApi(CameraAddonManager manager, string port)
    {
        using (var server = new HttpListener())
        {
            apiBase = "http://127.0.0.1:" + port;
            server.Prefixes.Add(apiBase + "/");
            server.Start();
            var owner = (CameraPreview)FormatterServices.GetUninitializedObject(typeof(CameraPreview));
            typeof(CameraPreview).GetProperty("CameraAddon", Private).SetValue(owner, manager, null);
            var panel = (ControlPanel)FormatterServices.GetUninitializedObject(typeof(ControlPanel));
            typeof(ControlPanel).GetField("server", Private).SetValue(panel, server);
            typeof(ControlPanel).GetField("owner", Private).SetValue(panel, owner);
            typeof(ControlPanel).GetField("token", Private).SetValue(panel, Key);
            var listener = new Thread(() => typeof(ControlPanel).GetMethod("Listen", Private).Invoke(panel, null));
            listener.IsBackground = true;
            listener.Start();
            try
            {
                const string status = "/camera-addon";
                Read(new Uri(apiBase + status), "GET", HttpStatusCode.Forbidden);
                Read(new Uri(apiBase + status + "/install"), "POST", HttpStatusCode.Forbidden);
                var initial = (Dictionary<string, object>)Read(new Uri(apiBase + status + "?key=" + Key), "GET", HttpStatusCode.OK);
                Check((string)initial["state"] == "not-installed" && !manager.Ready && installCalls == 0,
                    "authorized API starts not-installed and refuses unauthorized install");
                Check((string)((Dictionary<string, object>)Json.DeserializeObject(Json.Serialize(manager.Describe())))["state"] ==
                    "not-installed", "initial status has no installation side effect");
                Read(new Uri(apiBase + status + "/install?key=" + Key), "POST", HttpStatusCode.Accepted);
                Read(new Uri(apiBase + status + "/install?key=" + Key), "POST", HttpStatusCode.Accepted);
                var result = Wait(manager);
                Check((string)result["state"] == "installed" && (string)result["installation"] == "addon" &&
                    manager.Ready && installCalls == 1, "stable release redirect, download, checksum, isolated install and live readiness");
            }
            finally { server.Close(); listener.Join(2000); }
        }
    }

    private static int Main(string[] args)
    {
        try
        {
            lab = args[0];
            script = args[1];
            fixtureBase = "http://127.0.0.1:" + args[2];
            CheckLocalApi(Manager("redirect", InstallWithStandin), args[3]);
            VerifyFailure("preview-tag", "unavailable", "暂无兼容");
            VerifyFailure("no-release", "unavailable", "暂无兼容");
            VerifyFailure("http-error", "unavailable", "暂时无法访问");
            VerifyFailure("tampered", "error", "SHA-256 不匹配");
            VerifyFailure("missing-line", "error", "校验和缺失");
            VerifyFailure("missing-asset", "error", "SHA256SUMS.txt");
            VerifyFailure("foreign", "error", "不属于授权");
            var hits = (object[])Read(new Uri(fixtureBase + "/hits"), "GET", HttpStatusCode.OK);
            Check(Array.IndexOf(hits, "/no-release/archive") < 0 && Array.IndexOf(hits, "/no-release/sums") < 0,
                "draft and prerelease assets never requested");
            Check(Array.IndexOf(hits, "/preview-tag/archive") < 0 && Array.IndexOf(hits, "/preview-tag/sums") < 0,
                "RC, beta and missing release tags never request assets");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var offlineUri = new Uri("http://" + listener.LocalEndpoint + "/releases");
            listener.Stop();
            var offline = new CameraAddonManager(lab, offlineUri, lab, (a, h) => { throw new Exception("unexpected install"); });
            offline.BeginInstall();
            var offlineState = Wait(offline);
            Check((string)offlineState["state"] == "unavailable" && ((string)offlineState["message"]).Contains("离线"),
                "offline connection reports unavailable");
            var cancelled = Manager("cancelled", (a, h) => { throw new Win32Exception(1223); });
            cancelled.BeginInstall();
            var cancelledState = Wait(cancelled);
            Check((string)cancelledState["state"] == "error" && ((string)cancelledState["message"]).Contains("取消管理员授权"),
                "cancelled elevation reports retryable error");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
