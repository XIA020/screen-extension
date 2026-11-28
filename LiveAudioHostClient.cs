using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Web.Script.Serialization;

namespace TabletDisplay
{
    internal enum LiveHostProbeKind
    {
        Ok,
        LegacyHost,
        LegacyConfigDisabled,
        AuthRequired,
        UnverifiedHost,
        Forbidden,
        Unreachable,
        ProtocolError
    }

    internal enum SessionBindOutcome
    {
        Bound,
        NotFound,
        Ambiguous,
        LegacySession,
        AudioInactive
    }

    internal sealed class LiveHostEndpoint
    {
        public int Slot;
        public int BasePort;
        public int HttpsPort { get { return BasePort + 1; } }
        public string CertificatePath;
        public string Authorization;
    }

    internal sealed class LiveAudioSessionInfo
    {
        public long SessionId;
        public string ClientName;
        public string UniqueId;
        public string PeerAddress;
        public string State;
        public bool LiveSwitchEnabled;
        public bool AudioActive;
        public string Mode;
        public string ActiveMode;
        public string ActiveSink;
        public long SwitchGeneration;
        public long EncoderInstanceId;
        public long FramesCaptured;
        public long FramesEncoded;
    }

    internal sealed class LiveHostQueryResult
    {
        public LiveHostProbeKind Kind;
        public int HttpStatus;
        public bool LiveSwitchConfigured;
        public List<LiveAudioSessionInfo> Sessions = new List<LiveAudioSessionInfo>();
        public string Error;
    }

    internal sealed class SessionBindResult
    {
        public SessionBindOutcome Outcome;
        public LiveAudioSessionInfo Session;
        public string Diagnostic;
    }

    internal sealed class LiveAudioSwitchResult
    {
        public bool Ok;
        public int HttpStatus;
        public LiveHostProbeKind ErrorKind;
        public long SessionId;
        public string Mode;
        public string ActiveMode;
        public string ActiveSink;
        public long SwitchGeneration;
        public string Error;
    }

    internal interface ILiveAudioHostClient
    {
        LiveHostQueryResult QuerySessions(LiveHostEndpoint endpoint);
        LiveAudioSwitchResult SwitchSource(LiveHostEndpoint endpoint, long sessionId, string mode, string sink);
    }

    internal sealed class LiveAudioHostClient : ILiveAudioHostClient
    {
        private const int QueryTimeoutMs = 2500;
        private const int SwitchTimeoutMs = 4500;

        internal static byte[] ComputeCertSha256(X509Certificate certificate)
        {
            if (certificate == null) return null;
            using (var sha = SHA256.Create())
                return sha.ComputeHash(certificate.GetRawCertData());
        }

        internal static bool FixedTimeEquals(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int diff = 0;
            for (int i = 0; i < left.Length; i++) diff |= left[i] ^ right[i];
            return diff == 0;
        }

        internal static X509Certificate2 LoadPinnedCertificate(string certificatePath)
        {
            if (string.IsNullOrWhiteSpace(certificatePath) || !File.Exists(certificatePath))
                return null;
            try
            {
                byte[] raw = File.ReadAllBytes(certificatePath);
                if (raw.Length == 0 || raw.Length > 131072) return null;
                string text = Encoding.ASCII.GetString(raw);
                if (text.IndexOf("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal) >= 0)
                {
                    int start = text.IndexOf("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal);
                    int end = text.IndexOf("-----END CERTIFICATE-----", start, StringComparison.Ordinal);
                    if (end < 0) return null;
                    string inner = text.Substring(start + "-----BEGIN CERTIFICATE-----".Length,
                        end - start - "-----BEGIN CERTIFICATE-----".Length)
                        .Replace("\r", "").Replace("\n", "").Replace(" ", "").Trim();
                    return new X509Certificate2(Convert.FromBase64String(inner));
                }
                return new X509Certificate2(raw);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (FormatException) { return null; }
            catch (CryptographicException) { return null; }
        }

        private sealed class CertificatePin
        {
            internal DateTime Modified, Created;
            internal long Length;
            internal byte[] Hash;

            internal bool Validate(object sender, X509Certificate actual, X509Chain chain, SslPolicyErrors errors)
            {
                return FixedTimeEquals(Hash, ComputeCertSha256(actual));
            }
        }

        private readonly object pinLock = new object();
        private readonly Dictionary<string, CertificatePin> pins = new Dictionary<string, CertificatePin>();

        private CertificatePin ReadCertificatePin(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            lock (pinLock)
            {
                try
                {
                    var file = new FileInfo(path);
                    if (!file.Exists)
                    {
                        pins.Remove(path);
                        return null;
                    }
                    DateTime modified = file.LastWriteTimeUtc, created = file.CreationTimeUtc;
                    long length = file.Length;
                    CertificatePin cached;
                    if (pins.TryGetValue(path, out cached) && cached.Modified == modified &&
                        cached.Created == created && cached.Length == length)
                        return cached;
                    pins.Remove(path);
                    using (var certificate = LoadPinnedCertificate(path))
                    {
                        var hash = ComputeCertSha256(certificate);
                        file.Refresh();
                        if (hash == null || !file.Exists || file.LastWriteTimeUtc != modified ||
                            file.CreationTimeUtc != created || file.Length != length)
                            return null;
                        var pin = new CertificatePin {
                            Modified = modified, Created = created, Length = length, Hash = hash
                        };
                        pins[path] = pin;
                        return pin;
                    }
                }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
            }
        }

        internal static IPAddress NormalizeAddress(IPAddress address)
        {
            if (address == null) return null;
            if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
            return address;
        }

        internal static IPAddress ParseNormalizedAddress(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string trimmed = text.Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
                trimmed = trimmed.Substring(1, trimmed.Length - 2);
            IPAddress parsed;
            if (!IPAddress.TryParse(trimmed, out parsed)) return null;
            return NormalizeAddress(parsed);
        }

        private static string NormalizeIdToken(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            return value.Trim().Replace("-", "").ToLowerInvariant();
        }

        internal static SessionBindResult BindSession(
            IEnumerable<LiveAudioSessionInfo> sessions,
            string deviceId,
            string deviceName,
            IPAddress controlPeerAddress)
        {
            var list = (sessions ?? Enumerable.Empty<LiveAudioSessionInfo>())
                .Where(s => s != null && s.SessionId > 0 &&
                    (string.Equals(s.State, "running", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(s.State, "starting", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (list.Count == 0)
            {
                return new SessionBindResult
                {
                    Outcome = SessionBindOutcome.NotFound,
                    Diagnostic = "未检测到活跃串流会话。"
                };
            }

            var expectedPeer = NormalizeAddress(controlPeerAddress);
            List<LiveAudioSessionInfo> candidates;
            if (expectedPeer != null)
            {
                candidates = list.Where(s =>
                {
                    var peer = ParseNormalizedAddress(s.PeerAddress);
                    return peer != null && peer.Equals(expectedPeer);
                }).ToList();
                if (candidates.Count == 0)
                {
                    return new SessionBindResult
                    {
                        Outcome = SessionBindOutcome.NotFound,
                        Diagnostic = "未找到与当前控制连接地址匹配的活跃串流会话。"
                    };
                }
            }
            else
            {
                // Fail closed if peer address is unavailable and multiple sessions exist.
                if (list.Count > 1)
                {
                    return new SessionBindResult
                    {
                        Outcome = SessionBindOutcome.Ambiguous,
                        Diagnostic = "存在多个活跃串流会话且无法核验设备地址，已拒绝操作。"
                    };
                }
                candidates = list;
            }

            if (candidates.Count > 1)
            {
                string normDeviceId = NormalizeIdToken(deviceId);
                var byUniqueId = string.IsNullOrEmpty(normDeviceId)
                    ? new List<LiveAudioSessionInfo>()
                    : candidates.Where(s => NormalizeIdToken(s.UniqueId) == normDeviceId).ToList();
                if (byUniqueId.Count == 1)
                {
                    candidates = byUniqueId;
                }
                else
                {
                    var byName = string.IsNullOrWhiteSpace(deviceName)
                        ? new List<LiveAudioSessionInfo>()
                        : candidates.Where(s => string.Equals((s.ClientName ?? "").Trim(), deviceName.Trim(),
                            StringComparison.OrdinalIgnoreCase)).ToList();
                    if (byName.Count == 1)
                        candidates = byName;
                    else
                    {
                        return new SessionBindResult
                        {
                            Outcome = SessionBindOutcome.Ambiguous,
                            Diagnostic = "同一地址存在多个活跃串流会话，无法唯一绑定目标设备。"
                        };
                    }
                }
            }

            var chosen = candidates[0];
            if (!chosen.LiveSwitchEnabled)
            {
                return new SessionBindResult
                {
                    Outcome = SessionBindOutcome.LegacySession,
                    Session = chosen,
                    Diagnostic = "当前串流会话未启用同串流实时音源切换（传统会话）。"
                };
            }
            if (!chosen.AudioActive)
            {
                return new SessionBindResult
                {
                    Outcome = SessionBindOutcome.AudioInactive,
                    Session = chosen,
                    Diagnostic = "当前串流会话音频通道尚未就绪。"
                };
            }
            return new SessionBindResult
            {
                Outcome = SessionBindOutcome.Bound,
                Session = chosen
            };
        }

        private static bool IsValidLoopbackPort(int port)
        {
            return port >= 1025 && port <= 65535;
        }

        private sealed class RawHttpsReply
        {
            public bool CertificateMismatch;
            public bool NetworkError;
            public int StatusCode;
            public string Body;
            public string Error;
        }

        private RawHttpsReply SendLoopbackHttps(
            LiveHostEndpoint endpoint,
            string method,
            string path,
            string jsonBody,
            int timeoutMs)
        {
            if (endpoint == null || !IsValidLoopbackPort(endpoint.HttpsPort))
                return new RawHttpsReply { NetworkError = true, Error = "串流服务本地端口无效。" };

            var pin = ReadCertificatePin(endpoint.CertificatePath);
            if (pin == null)
                return new RawHttpsReply { CertificateMismatch = true, Error = "无法读取或核验主串流 TLS 证书。" };


            var uri = new Uri("https://127.0.0.1:" + endpoint.HttpsPort + path, UriKind.Absolute);
            if (!uri.IsLoopback || !string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal))
                return new RawHttpsReply { NetworkError = true, Error = "仅允许本机回环地址访问。" };

            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            // A socket authenticated with a previous pin cannot serve a request for a new pin.
            request.ConnectionGroupName = "TabletDisplay.LiveAudio." + Convert.ToBase64String(pin.Hash);
            request.KeepAlive = true;
            request.ServicePoint.Expect100Continue = false;
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;
            request.Method = method;
            request.ServerCertificateValidationCallback = pin.Validate;
            if (!string.IsNullOrEmpty(endpoint.Authorization))
                request.Headers[HttpRequestHeader.Authorization] = endpoint.Authorization;

            try
            {
                if (jsonBody != null)
                {
                    request.ContentType = "application/json";
                    byte[] payload = Encoding.UTF8.GetBytes(jsonBody);
                    request.ContentLength = payload.Length;
                    using (var stream = request.GetRequestStream())
                        stream.Write(payload, 0, payload.Length);
                }

                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    return new RawHttpsReply
                    {
                        StatusCode = (int)response.StatusCode,
                        Body = reader.ReadToEnd()
                    };
                }
            }
            catch (WebException ex)
            {
                if (ex.Status == WebExceptionStatus.TrustFailure)
                {
                    if (ex.Response != null) ex.Response.Dispose();
                    return new RawHttpsReply
                    {
                        CertificateMismatch = true,
                        Error = "主串流 TLS 证书指纹不匹配，已拒绝通信。"
                    };
                }
                var httpResponse = ex.Response as HttpWebResponse;
                if (httpResponse != null)
                {
                    using (httpResponse)
                    {
                        string responseBody = "";
                        try
                        {
                            var stream = httpResponse.GetResponseStream();
                            if (stream != null)
                            {
                                using (var reader = new StreamReader(stream, Encoding.UTF8))
                                    responseBody = reader.ReadToEnd();
                            }
                        }
                        catch (IOException) { }
                        return new RawHttpsReply
                        {
                            StatusCode = (int)httpResponse.StatusCode,
                            Body = responseBody,
                            Error = ex.Message
                        };
                    }
                }
                return new RawHttpsReply
                {
                    NetworkError = true,
                    Error = ex.Status == WebExceptionStatus.Timeout
                        ? "请求主串流本地控制接口超时。"
                        : "无法连接到主串流本地控制接口。"
                };
            }
            catch (IOException ex)
            {
                return new RawHttpsReply { NetworkError = true, Error = ex.Message };
            }
        }

        private static bool TryGetBool(Dictionary<string, object> map, string key, out bool value)
        {
            object raw;
            if (map != null && map.TryGetValue(key, out raw) && raw is bool)
            {
                value = (bool)raw;
                return true;
            }
            value = false;
            return false;
        }

        private static long GetLong(Dictionary<string, object> map, string key)
        {
            object raw;
            if (map == null || !map.TryGetValue(key, out raw) || raw == null) return 0;
            if (raw is int) return (int)raw;
            if (raw is long) return (long)raw;
            if (raw is decimal) return (long)(decimal)raw;
            long parsed;
            return long.TryParse(raw.ToString(), out parsed) ? parsed : 0;
        }

        private static string GetString(Dictionary<string, object> map, string key)
        {
            object raw;
            if (map == null || !map.TryGetValue(key, out raw) || raw == null) return "";
            return raw as string ?? raw.ToString();
        }

        private static Dictionary<string, object> ParseJsonObject(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                return new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object>;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        private static LiveAudioSessionInfo ParseSession(Dictionary<string, object> item)
        {
            if (item == null) return null;
            bool liveEnabled, audioActive;
            TryGetBool(item, "live_switch_enabled", out liveEnabled);
            TryGetBool(item, "audio_active", out audioActive);
            return new LiveAudioSessionInfo
            {
                SessionId = GetLong(item, "session_id"),
                ClientName = GetString(item, "client_name"),
                UniqueId = GetString(item, "unique_id"),
                PeerAddress = GetString(item, "peer_address"),
                State = GetString(item, "state"),
                LiveSwitchEnabled = liveEnabled,
                AudioActive = audioActive,
                Mode = GetString(item, "mode"),
                ActiveMode = GetString(item, "active_mode"),
                ActiveSink = GetString(item, "active_sink"),
                SwitchGeneration = GetLong(item, "switch_generation"),
                EncoderInstanceId = GetLong(item, "encoder_instance_id"),
                FramesCaptured = GetLong(item, "frames_captured"),
                FramesEncoded = GetLong(item, "frames_encoded")
            };
        }

        public LiveHostQueryResult QuerySessions(LiveHostEndpoint endpoint)
        {
            if (endpoint == null)
                return new LiveHostQueryResult { Kind = LiveHostProbeKind.Unreachable, Error = "未配置主串流接口。" };

            // Even if Authorization is empty, probe TLS-pinned /api/session/audio-source:
            // Legacy Sunshine returns 404 without auth; upgraded Sunshine returns 401.
            var reply = SendLoopbackHttps(endpoint, "GET", "/api/session/audio-source", null, QueryTimeoutMs);
            if (reply.CertificateMismatch)
                return new LiveHostQueryResult { Kind = LiveHostProbeKind.UnverifiedHost, Error = reply.Error };
            if (reply.NetworkError)
                return new LiveHostQueryResult { Kind = LiveHostProbeKind.Unreachable, Error = reply.Error };
            if (reply.StatusCode == 404)
                return new LiveHostQueryResult { Kind = LiveHostProbeKind.LegacyHost, HttpStatus = 404, Error = "当前主串流版本不支持同串流实时音源切换接口。" };
            if (reply.StatusCode == 401)
                return new LiveHostQueryResult { Kind = LiveHostProbeKind.AuthRequired, HttpStatus = 401, Error = "主串流需要 Sunshine 账号密码授权才能启用同串流实时音源切换。" };
            if (reply.StatusCode == 403)
                return new LiveHostQueryResult { Kind = LiveHostProbeKind.Forbidden, HttpStatus = 403, Error = "主串流拒绝了本地控制访问。" };
            if (reply.StatusCode != 200)
                return new LiveHostQueryResult { Kind = LiveHostProbeKind.ProtocolError, HttpStatus = reply.StatusCode, Error = "主串流返回异常状态码 " + reply.StatusCode + "。" };

            var json = ParseJsonObject(reply.Body);
            bool ok, liveConfigured;
            if (json == null || !TryGetBool(json, "ok", out ok) || !ok)
                return new LiveHostQueryResult { Kind = LiveHostProbeKind.ProtocolError, HttpStatus = 200, Error = "主串流返回了无法解析的会话状态。" };

            TryGetBool(json, "live_audio_source_switch_config", out liveConfigured);
            var result = new LiveHostQueryResult
            {
                Kind = liveConfigured ? LiveHostProbeKind.Ok : LiveHostProbeKind.LegacyConfigDisabled,
                HttpStatus = 200,
                LiveSwitchConfigured = liveConfigured
            };

            object rawSessions;
            if (json.TryGetValue("sessions", out rawSessions))
            {
                var array = rawSessions as object[];
                if (array != null)
                {
                    foreach (var entry in array)
                    {
                        var parsed = ParseSession(entry as Dictionary<string, object>);
                        if (parsed != null && parsed.SessionId > 0)
                            result.Sessions.Add(parsed);
                    }
                }
            }
            return result;
        }

        public LiveAudioSwitchResult SwitchSource(LiveHostEndpoint endpoint, long sessionId, string mode, string sink)
        {
            if (sessionId <= 0)
                return new LiveAudioSwitchResult { Ok = false, ErrorKind = LiveHostProbeKind.ProtocolError, Error = "无效的串流会话编号。" };
            if (mode != "both" && mode != "host" && mode != "follow")
                return new LiveAudioSwitchResult { Ok = false, ErrorKind = LiveHostProbeKind.ProtocolError, Error = "无效的声音模式。" };
            if (endpoint == null || string.IsNullOrEmpty(endpoint.Authorization))
                return new LiveAudioSwitchResult { Ok = false, HttpStatus = 401, ErrorKind = LiveHostProbeKind.AuthRequired, Error = "尚未完成 Sunshine 账号授权。" };

            var payload = new Dictionary<string, object>
            {
                { "session_id", sessionId },
                { "mode", mode }
            };
            if (mode == "follow")
            {
                if (string.IsNullOrWhiteSpace(sink))
                    return new LiveAudioSwitchResult { Ok = false, ErrorKind = LiveHostProbeKind.ProtocolError, Error = "声音跟随模式需要有效的专用音频端点。" };
                payload["sink"] = sink;
            }
            string jsonBody = new JavaScriptSerializer().Serialize(payload);
            var reply = SendLoopbackHttps(endpoint, "POST", "/api/session/audio-source", jsonBody, SwitchTimeoutMs);
            if (reply.CertificateMismatch)
                return new LiveAudioSwitchResult { Ok = false, ErrorKind = LiveHostProbeKind.UnverifiedHost, SessionId = sessionId, Error = reply.Error };
            if (reply.NetworkError)
                return new LiveAudioSwitchResult { Ok = false, ErrorKind = LiveHostProbeKind.Unreachable, SessionId = sessionId, Error = reply.Error };

            var json = ParseJsonObject(reply.Body);
            string serverError = GetString(json, "error");
            var result = new LiveAudioSwitchResult
            {
                Ok = false,
                HttpStatus = reply.StatusCode,
                SessionId = sessionId,
                Mode = GetString(json, "mode"),
                ActiveMode = GetString(json, "active_mode"),
                ActiveSink = GetString(json, "active_sink"),
                SwitchGeneration = GetLong(json, "switch_generation"),
                Error = string.IsNullOrEmpty(serverError) ? reply.Error : serverError
            };

            if (reply.StatusCode == 404)
            {
                result.ErrorKind = json != null ? LiveHostProbeKind.ProtocolError : LiveHostProbeKind.LegacyHost;
                if (string.IsNullOrEmpty(result.Error)) result.Error = "活跃串流会话已结束或主机不支持实时切换。";
                return result;
            }
            if (reply.StatusCode == 401)
            {
                result.ErrorKind = LiveHostProbeKind.AuthRequired;
                result.Error = "Sunshine 账号授权无效或已失效，请重新验证。";
                return result;
            }
            if (reply.StatusCode == 403)
            {
                result.ErrorKind = LiveHostProbeKind.Forbidden;
                result.Error = "主串流拒绝了本地回环控制请求。";
                return result;
            }

            bool ok;
            if (reply.StatusCode == 200 && json != null && TryGetBool(json, "ok", out ok) && ok)
            {
                if (GetLong(json, "session_id") != sessionId)
                {
                    result.ErrorKind = LiveHostProbeKind.ProtocolError;
                    result.Error = "主串流返回的会话编号已变化。";
                    return result;
                }
                result.Ok = true;
                result.ErrorKind = LiveHostProbeKind.Ok;
                result.Error = null;
                return result;
            }

            result.ErrorKind = LiveHostProbeKind.ProtocolError;
            if (string.IsNullOrEmpty(result.Error))
                result.Error = "主串流切换音源失败（HTTP " + reply.StatusCode + "）。";
            return result;
        }
    }
}
