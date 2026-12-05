using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class PanelHttpChecks
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Key = "local-http-fixture";

    private static void Main()
    {
        int port;
        var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        try { port = ((IPEndPoint)portProbe.LocalEndpoint).Port; }
        finally { portProbe.Stop(); }

        string authority = "127.0.0.1:" + port;
        string url = "http://" + authority + "/";
        // Skip the tray, timers, and managed display setup. Exercise the real HTTP dispatcher.
        var panel = (ControlPanel)FormatterServices.GetUninitializedObject(typeof(ControlPanel));
        typeof(ControlPanel).GetField("panelAuthority", Members).SetValue(panel, authority);
        typeof(ControlPanel).GetField("token", Members).SetValue(panel, Key);
        var respond = (Action<HttpListenerContext, long>)Delegate.CreateDelegate(
            typeof(Action<HttpListenerContext, long>), panel, typeof(ControlPanel).GetMethod("Respond", Members));
        using (var listener = new HttpListener())
        {
            listener.Prefixes.Add(url);
            listener.Start();
            Action<string, string, int, string, string> check = (route, method, status, code, message) =>
                Check(listener, respond, url + route, method, status, code, message);
            string connect = "devices/connect?key=" + Key + "&id=";
            check("devices/connect?key=stale&id=ignored", "POST", 403, "session_expired", "系统托盘");
            check(connect + "bad-id", "POST", 400, "invalid_request", "请求参数");
            check("missing?key=" + Key, "GET", 404, "not_found", "没有找到");
            Guid id = Guid.NewGuid();
            ControlPanel.DisplayProcessFixture = start => start.FileName =
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "missing-" + Guid.NewGuid().ToString("N") + ".exe");
            var prepare = typeof(ControlPanel).GetMethod("ExecuteDisplayScript", BindingFlags.Static | BindingFlags.NonPublic);
            panel.ConnectFixture = _ => {
                try { prepare.Invoke(null, new object[] { "launch.ps1", "-PrepareDisplay" }); }
                catch (TargetInvocationException error) { throw error.InnerException; }
                throw new InvalidOperationException("Fixture executable unexpectedly ran.");
            };
            check(connect + id, "POST", 500, "internal_error", "无法启动显示准备程序");
            ControlPanel.DisplayProcessFixture = null;
            panel.ConnectFixture = _ => { throw new Exception("private-fixture-detail"); };
            check(connect + id, "POST", 500, "internal_error", "处理请求时出错");

            string pair = "pair?key=" + Key;
            panel.PairingFixture = () => Tuple.Create(200, "application/json", "");
            check(pair, "GET", 502, "pairing_upstream_invalid", "有效的配对结果");
            panel.PairingFixture = () => Tuple.Create(200, "text/html", "<html>private-fixture-detail</html>");
            check(pair, "GET", 502, "pairing_upstream_invalid", "有效的配对结果");
            panel.PairingFixture = () => Tuple.Create(401, "application/json", "");
            check(pair, "GET", 502, "pairing_auth_required", "配对授权");
            panel.PairingFixture = () => Tuple.Create(401, "application/json", "{\"status\":false}");
            check(pair, "GET", 401, "pairing_auth_required", "配对授权");
            panel.PairingFixture = () => Tuple.Create(503, "application/json", "");
            check(pair, "GET", 502, "pairing_upstream_invalid", "有效的配对结果");
            panel.PairingFixture = () => Tuple.Create(200, "application/json", "{\"pairings\":[]}");
            check(pair, "GET", 200, null, null);

            var nearby = new NearbyDevices();
            var found = (Dictionary<Guid, NearbyDevices.Device>)typeof(NearbyDevices).GetField("found", Members).GetValue(nearby);
            found.Add(id, new NearbyDevices.Device { id = id.ToString("D"), Address = IPAddress.Loopback, LocalAddress = IPAddress.Loopback });
            // A bound UDP peer accepts datagrams and deliberately sends no answer.
            using (var silentDevice = new UdpClient(AddressFamily.InterNetwork))
            {
                silentDevice.ExclusiveAddressUse = true;
                int discoveryPort = (int)typeof(NearbyDevices).GetField("Port", BindingFlags.Static | BindingFlags.NonPublic).GetRawConstantValue();
                silentDevice.Client.Bind(new IPEndPoint(IPAddress.Loopback, discoveryPort));
                panel.ConnectFixture = device => nearby.Connect(device, slot => false, slot => false, slot => Guid.NewGuid());
                check(connect + id, "POST", 409, "device_action_conflict", "设备暂时无法接收连接");
                if (silentDevice.Available == 0) throw new Exception("The UDP fixture did not receive a probe.");
            }
        }
    }

    private static void Check(HttpListener listener, Action<HttpListenerContext, long> respond,
        string url, string method, int status, string code, string message)
    {
        Task handler = Task.Factory.StartNew(() => respond(listener.GetContext(), 0));
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Proxy = null;
        request.Method = method;
        request.Timeout = 15000;
        if (method == "POST") request.ContentLength = 0;
        HttpWebResponse response;
        try { response = (HttpWebResponse)request.GetResponse(); }
        catch (WebException error)
        {
            response = error.Response as HttpWebResponse;
            if (response == null) throw;
        }
        using (response)
        using (var reader = new StreamReader(response.GetResponseStream(), new UTF8Encoding(false, true)))
        {
            string body = reader.ReadToEnd();
            var json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(body);
            if ((int)response.StatusCode != status || response.ContentType != "application/json; charset=utf-8" ||
                body.Contains("private-fixture-detail") || (code == null ? !json.ContainsKey("pairings") :
                    (string)json["code"] != code || !((string)json["error"]).Contains(message)))
                throw new Exception("Unexpected HTTP response for " + status + " " + code);
        }
        handler.GetAwaiter().GetResult();
        Console.WriteLine("PASS HTTP " + status + " " + (message ?? "pairings"));
    }
}
