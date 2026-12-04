using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class DiagnosticUploadChecks
{
    private const string Path = "/api/diagnostics/upload";
    private const string Success = "{\"ok\":true,\"schemaVersion\":1,\"code\":\"SE-7K4M9Q\",\"receivedAt\":\"2026-12-04T06:15:00Z\",\"expiresAt\":\"2027-01-03T06:15:00Z\"}";
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static int passed;

    private static DiagnosticUploadRequest Request(string payload = "{\"显示器\":[1,true,null,{}]}",
        string app = "screen-extension", string version = "0.4.2", string channel = "stable",
        string note = "  屏幕闪烁  ", string contact = "  群昵称  ")
    {
        return new DiagnosticUploadRequest(app, version, channel, payload, note, contact);
    }

    private static void Check(bool result, string label)
    {
        if (!result)
            throw new InvalidOperationException("FAIL " + label);
        passed++;
        Console.WriteLine("PASS " + label);
    }

    private static void Rejected(Action factory, string label)
    {
        try { factory(); }
        catch (ArgumentException) { Check(true, label); return; }
        Check(false, label);
    }

    private static int Main()
    {
        try
        {
            CheckPreview();
            CheckEndpoints();
            CheckSuccess();
            CheckErrors();
            Console.WriteLine("TOTAL " + passed + " PASS");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void CheckPreview()
    {
        var uploader = new DiagnosticUploader();
        var valid = uploader.BuildPreviewJson(Request());
        Check(valid.IsValid && valid.Utf8ByteCount == Utf8.GetByteCount(valid.Json), "preview measures UTF-8 bytes");
        string prefix = "{\"x\":\"";
        const string suffix = "\"}";
        var empty = uploader.BuildPreviewJson(Request(prefix + suffix));
        int padding = DiagnosticUploader.MaxRequestBytes - empty.Utf8ByteCount;
        var exact = uploader.BuildPreviewJson(Request(prefix + "中" + new string('x', padding - 3) + suffix));
        var excess = Request(prefix + "中" + new string('x', padding - 2) + suffix);
        Check(exact.IsValid && exact.Utf8ByteCount == 65536, "exactly 65536 bytes accepted");
        Check(uploader.BuildPreviewJson(excess).Utf8ByteCount == 65537 &&
            uploader.Upload(excess).ErrorCode == "payload_too_large", "65537 UTF-8 bytes rejected locally");
        Check(uploader.Upload(Request(prefix + new string('x', 65536) + suffix)).ErrorCode == "payload_too_large",
            "oversized raw payload rejected locally");

        foreach (string payload in new[] { null, "", "{}", "[]", "null", "\"{}\",", "{a:1}", "{'a':1}",
            "{\"a\":01}", "{\"a\":NaN}", "{\"a\":[1,]}", "{\"a\":1,}", "{\"a\":1}{}", "{\"a\":1}x",
            "{\"a\":\"\\q\"}", "{\"a\":\"\u0001\"}" })
            Check(uploader.Upload(Request(payload)).ErrorCode == "invalid_payload", "reject payload " + (payload ?? "<null>"));

        Check(uploader.Upload(Request(app: "A?")).ErrorCode == "invalid_payload", "invalid app");
        Check(uploader.Upload(Request(app: new string('a', 33))).ErrorCode == "invalid_payload", "app length");
        Check(uploader.Upload(Request(version: "0.4")).ErrorCode == "invalid_payload", "invalid version");
        Check(uploader.Upload(Request(version: "1.2.3-" + new string('a', 27))).ErrorCode == "invalid_payload", "version length");
        Check(uploader.Upload(Request(channel: "Stable")).ErrorCode == "invalid_payload", "invalid channel");
        Check(uploader.Upload(Request(note: new string('中', 501))).ErrorCode == "invalid_payload", "note length");
        Check(uploader.Upload(Request(contact: new string('中', 121))).ErrorCode == "invalid_payload", "contact length");
        Check(uploader.BuildPreviewJson(Request(version: "1.2.3-beta.1", channel: "beta",
            note: " " + new string('中', 500) + " ", contact: new string('中', 120))).IsValid, "trim and inclusive field limits");
        Check(uploader.BuildPreviewJson(Request("{\"x\":" + new string('[', 500) +
            "1e999" + new string(']', 500) + "}")).IsValid, "deep JSON and legal large numbers keep original syntax");
    }

    private static void CheckEndpoints()
    {
        foreach (var address in new[] { "http://dl.xcbkyd.top" + Path, "https://other.example" + Path,
            "https://dl.xcbkyd.top:444" + Path, "https://dl.xcbkyd.top/other",
            DiagnosticUploader.DefaultEndpoint + "?x=1", DiagnosticUploader.DefaultEndpoint + "?",
            DiagnosticUploader.DefaultEndpoint + "#", "https://dl.xcbkyd.top/x/../api/diagnostics/upload",
            "https://dl.xcbkyd.top@other.example" + Path, "http://127.0.0.1:12345" + Path })
            Rejected(() => new DiagnosticUploader(address), "reject production endpoint " + address);
        Check(new DiagnosticUploader("https://DL.XCBKYD.TOP:443" + Path) != null, "explicit HTTPS port 443 accepted");
        Rejected(() => DiagnosticUploader.CreateForLoopbackTests("http://localhost:12345" + Path), "test endpoint must use literal 127.0.0.1");
        Rejected(() => DiagnosticUploader.CreateForLoopbackTests("http://127.0.0.1" + Path), "test endpoint requires explicit port");
        Rejected(() => new DiagnosticUploader(timeoutSeconds: 2), "minimum timeout");
        Rejected(() => new DiagnosticUploader(timeoutSeconds: 31), "maximum timeout");
    }

    private static void CheckSuccess()
    {
        using (var server = new Loopback())
        {
            var uploader = DiagnosticUploader.CreateForLoopbackTests(server.Endpoint);
            var request = Request();
            var preview = uploader.BuildPreviewJson(request);
            Task exchange = server.Serve(201, Success, captured: delegate(HttpListenerRequest incoming, byte[] bytes)
            {
                Check(incoming.HttpMethod == "POST" && incoming.RawUrl == Path, "POST exact path");
                Check(incoming.ContentType == "application/json; charset=utf-8", "Content-Type");
                Check(incoming.Headers["Accept"] == "application/json", "Accept");
                Check(incoming.UserAgent == "screen-extension/0.4.2", "User-Agent");
                Check(bytes.SequenceEqual(Utf8.GetBytes(preview.Json)) &&
                    bytes.Length == preview.Utf8ByteCount && bytes[0] == '{', "preview equals wire bytes, no BOM");
                var body = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Utf8.GetString(bytes));
                Check(body.Count == 7 && 1.Equals(body["schemaVersion"]) &&
                    "screen-extension".Equals(body["app"]) && "0.4.2".Equals(body["version"]) &&
                    "stable".Equals(body["channel"]) && "屏幕闪烁".Equals(body["note"]) &&
                    "群昵称".Equals(body["contact"]), "all v1 envelope fields and trimmed Unicode values");
                var payload = body["payload"] as Dictionary<string, object>;
                Check(payload != null && payload.ContainsKey("显示器"), "payload is an embedded object");
            });
            var result = uploader.Upload(request);
            exchange.GetAwaiter().GetResult();
            Check(result.Success && result.StatusCode == 201 && result.Code == "SE-7K4M9Q", "201 diagnostic code");
            Check(result.ReceivedAt == new DateTimeOffset(2026, 12, 4, 6, 15, 0, TimeSpan.Zero) &&
                result.ExpiresAt == new DateTimeOffset(2027, 1, 3, 6, 15, 0, TimeSpan.Zero), "parse both server timestamps");
        }
        var compatible = Respond(200, Success.Replace("2027-01-03T06:15:00Z", "unknown"));
        Check(compatible.Success && compatible.StatusCode == 200 && compatible.ReceivedAt.HasValue &&
            compatible.ExpiresAt == null, "200 compatibility and tolerant timestamps");
    }

    private static void CheckErrors()
    {
        foreach (var pair in new Dictionary<int, string>
        {
            { 400, "invalid_payload" }, { 403, "disabled" }, { 503, "disabled" },
            { 413, "payload_too_large" }, { 415, "unsupported_media_type" }, { 500, "http_error" }
        })
        {
            var result = Respond(pair.Key, "<broken>");
            Check(!result.Success && result.ErrorCode == pair.Value && result.StatusCode == pair.Key &&
                !string.IsNullOrEmpty(result.Message), "HTTP " + pair.Key + " => " + pair.Value);
        }

        foreach (int status in new[] { 301, 302 })
        {
            using (var target = new Loopback())
            {
                var seen = target.Pending();
                var result = Respond(status, "", location: target.Endpoint);
                Check(result.ErrorCode == "redirect_blocked" && result.StatusCode == status &&
                    !seen.AsyncWaitHandle.WaitOne(150), "HTTP " + status + " refused without following Location");
            }
        }
        var rate = Respond(429, "{\"retryAfterSeconds\":23}", retry: "17");
        Check(rate.ErrorCode == "rate_limited" && rate.RetryAfterSeconds == 17, "429 Retry-After delta takes precedence");
        var dated = Respond(429, "{}", retry: DateTimeOffset.UtcNow.AddSeconds(30).ToString("r", CultureInfo.InvariantCulture));
        Check(dated.RetryAfterSeconds >= 25 && dated.RetryAfterSeconds <= 30, "429 Retry-After HTTP date");
        Check(Respond(429, "{\"retryAfterSeconds\":23}", retry: "invalid").RetryAfterSeconds == 23,
            "429 JSON fallback");
        Check(Respond(429, "{").RetryAfterSeconds == null, "429 malformed body retains rate-limit result");
        Check(Respond(201, "{").ErrorCode == "invalid_response", "malformed success JSON");
        Check(Respond(201, Success.Replace("7K4M9Q", "0K4M9Q")).ErrorCode == "invalid_response", "invalid diagnostic code");
        Check(Respond(201, Success.Replace("true", "false")).ErrorCode == "invalid_response", "reject ok=false");
        Check(Respond(201, Success.Replace("schemaVersion\":1", "schemaVersion\":2")).ErrorCode == "invalid_response", "reject wrong schema version");
        using (var server = new Loopback())
        {
            var accepted = server.Pending();
            var watch = Stopwatch.StartNew();
            var result = DiagnosticUploader.CreateForLoopbackTests(server.Endpoint, 3).Upload(Request());
            Check(accepted.IsCompleted && result.ErrorCode == "timeout" && watch.ElapsedMilliseconds < 6000,
                "loopback accepts request but never responds: structured timeout");
            server.ClosePending(accepted);
        }
        using (var server = new Loopback())
        {
            var accepted = server.Pending();
            var uploader = DiagnosticUploader.CreateForLoopbackTests(server.Endpoint, 3);
            var upload = Task.Run(() => uploader.Upload(Request()));
            Check(accepted.AsyncWaitHandle.WaitOne(2000), "loopback receives body-timeout request");
            using (var response = server.Accept(accepted).Response)
            {
                response.StatusCode = 201;
                response.ContentLength64 = 128;
                response.OutputStream.WriteByte((byte)'{');
                response.OutputStream.Flush();
                Check(upload.GetAwaiter().GetResult().ErrorCode == "timeout", "stalled response body shares upload deadline");
                response.Abort();
            }
        }
        int unusedPort = Loopback.GetPort();
        Check(DiagnosticUploader.CreateForLoopbackTests("http://127.0.0.1:" + unusedPort + Path, 3)
            .Upload(Request()).ErrorCode == "network_error", "connection refused returns structured network error");
    }

    private static DiagnosticUploadResult Respond(int status, string body, string retry = null, string location = null)
    {
        using (var server = new Loopback())
        {
            var exchange = server.Serve(status, body, retry, location);
            var result = DiagnosticUploader.CreateForLoopbackTests(server.Endpoint).Upload(Request());
            exchange.GetAwaiter().GetResult();
            return result;
        }
    }

    private sealed class Loopback : IDisposable
    {
        private readonly HttpListener listener = new HttpListener();

        internal Loopback()
        {
            int port = GetPort();
            Endpoint = "http://127.0.0.1:" + port + Path;
            listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
            listener.Start();
        }

        internal string Endpoint { get; private set; }

        internal static int GetPort()
        {
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            try { return ((IPEndPoint)socket.LocalEndpoint).Port; }
            finally { socket.Stop(); }
        }

        internal IAsyncResult Pending() { return listener.BeginGetContext(null, null); }

        internal HttpListenerContext Accept(IAsyncResult pending) { return listener.EndGetContext(pending); }

        internal void ClosePending(IAsyncResult pending) { Accept(pending).Response.Abort(); }

        internal Task Serve(int status, string body, string retry = null, string location = null,
            Action<HttpListenerRequest, byte[]> captured = null)
        {
            return Task.Run(delegate
            {
                var context = listener.GetContext();
                using (var response = context.Response)
                using (var bytes = new MemoryStream())
                {
                    context.Request.InputStream.CopyTo(bytes);
                    if (captured != null)
                        captured(context.Request, bytes.ToArray());
                    response.StatusCode = status;
                    response.ContentType = "application/json; charset=utf-8";
                    if (retry != null)
                        response.Headers["Retry-After"] = retry;
                    if (location != null)
                        response.RedirectLocation = location;
                    byte[] reply = Utf8.GetBytes(body);
                    response.ContentLength64 = reply.Length;
                    response.OutputStream.Write(reply, 0, reply.Length);
                }
            });
        }

        public void Dispose() { listener.Close(); }
    }
}
