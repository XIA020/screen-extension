using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

public sealed class DiagnosticUploadRequest
{
    public DiagnosticUploadRequest(string app, string version, string channel, string payloadJson,
        string note = null, string contact = null)
    {
        App = app;
        Version = version;
        Channel = channel;
        PayloadJson = payloadJson;
        Note = note;
        Contact = contact;
    }

    public string App { get; private set; }
    public string Version { get; private set; }
    public string Channel { get; private set; }
    public string PayloadJson { get; private set; }
    public string Note { get; private set; }
    public string Contact { get; private set; }
}

public sealed class DiagnosticUploadPreview
{
    internal DiagnosticUploadPreview(string json, int count, string errorCode, string message)
    {
        Json = json;
        Utf8ByteCount = count;
        ErrorCode = errorCode;
        Message = message;
    }

    public bool IsValid { get { return ErrorCode == null; } }
    public string Json { get; private set; }
    public int Utf8ByteCount { get; private set; }
    public string ErrorCode { get; private set; }
    public string Message { get; private set; }
}

public sealed class DiagnosticUploadResult
{
    internal DiagnosticUploadResult(string errorCode, string message, int? statusCode = null,
        int? retryAfterSeconds = null, string code = null, DateTimeOffset? receivedAt = null,
        DateTimeOffset? expiresAt = null)
    {
        ErrorCode = errorCode;
        Message = message;
        StatusCode = statusCode;
        RetryAfterSeconds = retryAfterSeconds;
        Code = code;
        ReceivedAt = receivedAt;
        ExpiresAt = expiresAt;
    }

    public bool Success { get { return ErrorCode == null; } }
    public string ErrorCode { get; private set; }
    public string Message { get; private set; }
    public int? StatusCode { get; private set; }
    public int? RetryAfterSeconds { get; private set; }
    public string Code { get; private set; }
    public DateTimeOffset? ReceivedAt { get; private set; }
    public DateTimeOffset? ExpiresAt { get; private set; }
}

public sealed class DiagnosticUploader
{
    public const string DefaultEndpoint = "https://dl.xcbkyd.top/api/diagnostics/upload";
    public const int MaxRequestBytes = 65536;

    private const string UploadPath = "/api/diagnostics/upload";
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Regex AppPattern = new Regex(@"\A[a-z0-9-]{2,32}\z");
    private static readonly Regex VersionPattern = new Regex(@"\A[0-9]+\.[0-9]+\.[0-9]+(-[a-z0-9.-]+)?\z");
    private static readonly Regex CodePattern = new Regex(@"\A[A-Z]{2,4}-[23456789ABCDEFGHJKLMNPQRSTUVWXYZ]{6}\z");

    private readonly Uri endpoint;
    private readonly int timeoutMs;
    private readonly bool loopback;

    public DiagnosticUploader(string endpoint = DefaultEndpoint, int timeoutSeconds = 15)
        : this(endpoint, timeoutSeconds, false)
    {
    }

    public static DiagnosticUploader CreateForLoopbackTests(string endpoint, int timeoutSeconds = 15)
    {
        return new DiagnosticUploader(endpoint, timeoutSeconds, true);
    }

    private DiagnosticUploader(string address, int timeoutSeconds, bool loopback)
    {
        if (timeoutSeconds < 3 || timeoutSeconds > 30)
            throw new ArgumentOutOfRangeException("timeoutSeconds", "上传超时必须在 3 至 30 秒之间。");

        Uri uri;
        string authority = loopback ? @"(?i:http)://127\.0\.0\.1:[0-9]{1,5}" :
            @"(?i:https://dl\.xcbkyd\.top)(?::443)?";
        // Compare the raw address as well as the parsed URI to reject normalized paths,
        // credentials and empty query or fragment delimiters.
        if (address == null || !Regex.IsMatch(address, @"\A" + authority + UploadPath + @"\z") ||
            !Uri.TryCreate(address, UriKind.Absolute, out uri) || uri.AbsolutePath != UploadPath ||
            (loopback ? uri.Port < 1 : uri.Port != 443))
            throw new ArgumentException("诊断上传地址不符合允许的协议、主机、端口或路径。", "address");

        endpoint = uri;
        timeoutMs = timeoutSeconds * 1000;
        this.loopback = loopback;
    }

    public DiagnosticUploadPreview BuildPreviewJson(DiagnosticUploadRequest request)
    {
        if (request == null || !AppPattern.IsMatch(request.App ?? ""))
            return Invalid("应用标识必须是 2 至 32 位小写字母、数字或连字符。");
        if (string.IsNullOrEmpty(request.Version) || request.Version.Length > 32 ||
            !VersionPattern.IsMatch(request.Version))
            return Invalid("版本号必须符合 x.y.z 格式，可带小写预发布后缀，最多 32 字符。");
        if (request.Channel != "stable" && request.Channel != "beta")
            return Invalid("发布渠道必须是 stable 或 beta。");

        string note = (request.Note ?? "").Trim();
        string contact = (request.Contact ?? "").Trim();
        if (note.Length > 500)
            return Invalid("问题说明最多 500 字符。");
        if (contact.Length > 120)
            return Invalid("联系方式最多 120 字符。");

        string payload = (request.PayloadJson ?? "").Trim(' ', '\t', '\r', '\n');
        var envelope = new Dictionary<string, object>
        {
            { "schemaVersion", 1 }, { "app", request.App }, { "version", request.Version },
            { "channel", request.Channel }, { "note", note }, { "contact", contact }
        };
        string metadata = new JavaScriptSerializer().Serialize(envelope);
        string prefix = metadata.Substring(0, metadata.Length - 1) + ",\"payload\":";
        int count;
        try { count = Utf8.GetByteCount(prefix) + Utf8.GetByteCount(payload) + 1; }
        catch (EncoderFallbackException) { return Invalid("诊断请求包含无法编码为 UTF-8 的字符。"); }
        if (count > MaxRequestBytes)
            return new DiagnosticUploadPreview(null, count, "payload_too_large", "请求超过 65,536 字节，请缩减诊断内容。");
        if (!new JsonSyntax(payload).IsObject(true))
            return Invalid("脱敏诊断数据必须是合法的非空 JSON 对象。");
        return new DiagnosticUploadPreview(prefix + payload + "}", count, null, null);
    }

    public DiagnosticUploadResult Upload(DiagnosticUploadRequest request)
    {
        DiagnosticUploadPreview preview = BuildPreviewJson(request);
        if (!preview.IsValid)
            return new DiagnosticUploadResult(preview.ErrorCode, preview.Message);

        byte[] body = Utf8.GetBytes(preview.Json);
        var http = (HttpWebRequest)WebRequest.Create(endpoint);
        http.Method = "POST";
        http.AllowAutoRedirect = false;
        http.ContentType = "application/json; charset=utf-8";
        http.Accept = "application/json";
        http.UserAgent = request.App + "/" + request.Version;
        http.ContentLength = body.Length;
        http.Timeout = timeoutMs;
        if (loopback)
            http.Proxy = null;

        int timedOut = 0;
        using (var timer = new Timer(delegate
        {
            Interlocked.Exchange(ref timedOut, 1);
            http.Abort();
        }, null, timeoutMs, Timeout.Infinite))
        {
            try
            {
                using (Stream stream = http.GetRequestStream())
                    stream.Write(body, 0, body.Length);
                using (var response = (HttpWebResponse)http.GetResponse())
                    return ParseUntilDeadline(response, ref timedOut);
            }
            catch (WebException error)
            {
                using (var response = error.Response as HttpWebResponse)
                {
                    if (response != null)
                        return ParseUntilDeadline(response, ref timedOut);
                }
                if (error.Status == WebExceptionStatus.Timeout || Interlocked.CompareExchange(ref timedOut, 0, 0) != 0)
                    return TimeoutResult();
                if (error.Status == WebExceptionStatus.TrustFailure ||
                    error.Status == WebExceptionStatus.SecureChannelFailure)
                    return new DiagnosticUploadResult("tls_error", "上传服务器的 TLS 安全连接无法建立。");
                return new DiagnosticUploadResult("network_error", "无法连接诊断上传服务，请检查网络后重试。");
            }
            catch (IOException)
            {
                return Interlocked.CompareExchange(ref timedOut, 0, 0) != 0 ? TimeoutResult() :
                    new DiagnosticUploadResult("network_error", "诊断上传连接中断，请稍后重试。");
            }
        }
    }

    private static DiagnosticUploadResult ParseUntilDeadline(HttpWebResponse response, ref int timedOut)
    {
        var result = ParseResponse(response);
        return Interlocked.CompareExchange(ref timedOut, 0, 0) != 0 ? TimeoutResult() : result;
    }

    private static DiagnosticUploadResult ParseResponse(HttpWebResponse response)
    {
        int status = (int)response.StatusCode;
        if (status >= 300 && status < 400)
            return new DiagnosticUploadResult("redirect_blocked", "诊断上传服务返回重定向，已拒绝跳转。", status);
        switch (status)
        {
            case 400: return new DiagnosticUploadResult("invalid_payload", "服务端拒绝了诊断请求，请检查预览内容。", status);
            case 403:
            case 503: return new DiagnosticUploadResult("disabled", "服务端暂未开放诊断上传。", status);
            case 413: return new DiagnosticUploadResult("payload_too_large", "诊断数据超过服务端大小限制。", status);
            case 415: return new DiagnosticUploadResult("unsupported_media_type", "服务端不支持此诊断请求格式。", status);
            case 429:
                int? retry = ParseRetryHeader(response.Headers["Retry-After"]);
                if (retry == null)
                {
                    object value;
                    var fields = ReadFields(response);
                    if (fields != null && fields.TryGetValue("retryAfterSeconds", out value) &&
                        value is int && (int)value >= 0)
                        retry = (int)value;
                }
                return new DiagnosticUploadResult("rate_limited", "上传过于频繁，请稍后重试。", status, retry);
            case 200:
            case 201:
                var result = ReadFields(response);
                object ok, schema, code;
                if (result != null && result.TryGetValue("ok", out ok) && true.Equals(ok) &&
                    result.TryGetValue("schemaVersion", out schema) && 1.Equals(schema) &&
                    result.TryGetValue("code", out code) && code is string && CodePattern.IsMatch((string)code))
                    return new DiagnosticUploadResult(null, "诊断已上传。", status, code: (string)code,
                        receivedAt: ParseDate(result, "receivedAt"), expiresAt: ParseDate(result, "expiresAt"));
                return new DiagnosticUploadResult("invalid_response", "诊断上传服务返回了无效的确认信息。", status);
            default:
                return new DiagnosticUploadResult("http_error", "诊断上传失败，HTTP 状态码 " + status + "。", status);
        }
    }

    private static Dictionary<string, object> ReadFields(HttpWebResponse response)
    {
        try
        {
            using (Stream stream = response.GetResponseStream())
            using (var buffer = new MemoryStream())
            {
                if (stream == null)
                    return null;
                var block = new byte[4096];
                int read;
                while ((read = stream.Read(block, 0, block.Length)) != 0)
                {
                    if (buffer.Length + read > MaxRequestBytes)
                        return null;
                    buffer.Write(block, 0, read);
                }
                string json = Utf8.GetString(buffer.ToArray());
                return new JsonSyntax(json).IsObject(false) ?
                    new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json) : null;
            }
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (OverflowException) { return null; }
        catch (IOException) { return null; }
    }

    private static int? ParseRetryHeader(string header)
    {
        int seconds;
        if (int.TryParse(header, NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
            return seconds;
        DateTimeOffset date;
        if (!DateTimeOffset.TryParseExact(header, "r", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out date))
            return null;
        return (int)Math.Min(int.MaxValue, Math.Max(0, Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds)));
    }

    private static DateTimeOffset? ParseDate(Dictionary<string, object> fields, string key)
    {
        object raw;
        DateTimeOffset date;
        if (fields.TryGetValue(key, out raw) && DateTimeOffset.TryParse(raw as string,
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date))
            return date.ToUniversalTime();
        return null;
    }

    private static DiagnosticUploadPreview Invalid(string message)
    {
        return new DiagnosticUploadPreview(null, 0, "invalid_payload", message);
    }

    private static DiagnosticUploadResult TimeoutResult()
    {
        return new DiagnosticUploadResult("timeout", "诊断上传超时，请稍后重试。");
    }

    // JavaScriptSerializer accepts JavaScript syntax beyond JSON. Validate tokens separately
    // and keep the original payload text to preserve numeric precision and inner formatting.
    private sealed class JsonSyntax
    {
        private static readonly Regex Tokens = new Regex(
            @"\G[ \t\r\n]*(?:""(?:[^""\\\x00-\x1f]|\\(?:[""\\/bfnrt]|u[0-9a-fA-F]{4}))*""|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?|true|false|null|[{}\[\]:,])");
        private readonly string json;
        private int next;
        private char token;

        internal JsonSyntax(string json) { this.json = json; }

        internal bool IsObject(bool requireMembers)
        {
            Advance();
            if (token != '{')
                return false;
            Advance();
            if (requireMembers && token == '}')
                return false;
            if (!ReadContainers())
                return false;
            for (; next < json.Length; next++)
                if (" \t\r\n".IndexOf(json[next]) < 0)
                    return false;
            return token == '\0';
        }

        private void Advance()
        {
            Match match = Tokens.Match(json, next);
            token = '\0';
            if (!match.Success)
                return;
            token = json[next];
            while (" \t\r\n".IndexOf(token) >= 0)
                token = json[++next];
            next = match.Index + match.Length;
        }

        private bool ReadContainers()
        {
            var endings = new Stack<char>();
            endings.Push('}');
            bool first = true;
            while (endings.Count != 0)
            {
                if (!first || token != endings.Peek())
                {
                    if (endings.Peek() == '}')
                    {
                        if (token != '"')
                            return false;
                        Advance();
                        if (token != ':')
                            return false;
                        Advance();
                    }
                    if (token == '{' || token == '[')
                    {
                        endings.Push(token == '{' ? '}' : ']');
                        Advance();
                        first = true;
                        continue;
                    }
                    if (token == '\0' || token == '}' || token == ']' || token == ':' || token == ',')
                        return false;
                    Advance();
                }

                // Closing a container also completes its value in the parent.
                while (endings.Count != 0 && token == endings.Peek())
                {
                    endings.Pop();
                    Advance();
                }
                if (endings.Count != 0)
                {
                    if (token != ',')
                        return false;
                    Advance();
                    first = false;
                }
            }
            return true;
        }
    }
}
