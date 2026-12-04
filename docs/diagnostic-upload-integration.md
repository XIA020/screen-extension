# 脱敏诊断手动上传接入指南

`DiagnosticUploader.cs` 接收应用已经脱敏的 JSON 对象。它负责协议校验、预览和显式发送。调用方负责选择脱敏字段、展示预览和取得用户确认。

## 协议 v1

生产请求为 `POST https://dl.xcbkyd.top/api/diagnostics/upload`，仅接受 HTTPS 443、指定主机和精确路径。请求禁用重定向，默认超时 15 秒，允许配置 3–30 秒。

| 请求头 | 值 |
| --- | --- |
| `Content-Type` | `application/json; charset=utf-8` |
| `Accept` | `application/json` |
| `User-Agent` | `<app>/<version>` |

| 请求字段 | 类型 | 校验 |
| --- | --- | --- |
| `schemaVersion` | 整数 | 固定为 `1` |
| `app` | 字符串 | `^[a-z0-9-]{2,32}$` |
| `version` | 字符串 | `^[0-9]+\.[0-9]+\.[0-9]+(-[a-z0-9.-]+)?$`，最多 32 字符 |
| `channel` | 字符串 | `stable` 或 `beta` |
| `note` | 字符串 | 可空，去除首尾空白后最多 500 字符 |
| `contact` | 字符串 | 可空，去除首尾空白后最多 120 字符 |
| `payload` | 对象 | 合法、至少包含一个成员的嵌套 JSON 对象 |

整包按 UTF-8 无 BOM 编码，最多 65,536 字节。留空的 `note` 和 `contact` 发送为空字符串。

| 成功响应字段 | 类型 | 解析 |
| --- | --- | --- |
| `ok` | 布尔值 | 必须为 `true` |
| `schemaVersion` | 整数 | 必须为 `1` |
| `code` | 字符串 | `^[A-Z]{2,4}-[23456789ABCDEFGHJKLMNPQRSTUVWXYZ]{6}$` |
| `receivedAt` | 时间字符串 | 解析为 UTC（协调世界时），缺失或格式错误时为空 |
| `expiresAt` | 时间字符串 | 解析为 UTC（协调世界时），缺失或格式错误时为空 |

成功状态为 201，兼容 200。错误结果提供中文 `Message`、`ErrorCode` 和可用的 `StatusCode`。429 优先采用 `Retry-After` 的秒数或 HTTP 日期，再尝试 JSON `retryAfterSeconds`。

| 情况 | `ErrorCode` |
| --- | --- |
| 3xx | `redirect_blocked` |
| 400 | `invalid_payload` |
| 403、503 | `disabled` |
| 413 | `payload_too_large` |
| 415 | `unsupported_media_type` |
| 429 | `rate_limited`，等待秒数见 `RetryAfterSeconds` |
| 其他 HTTP 错误 | `http_error` |
| 成功响应 JSON 或确认字段错误 | `invalid_response` |
| 超时、TLS 失败、其他网络失败 | `timeout`、`tls_error`、`network_error` |

## 屏幕扩展 v0.4.1 接入

在 `ControlPanel.cs` 的编译源文件清单中加入模块。新增两个本地 POST 路由并沿用控制台的 Host、Origin 和访问密钥检查。第一个路由复用现有 `/diagnostics` 的收集与序列化逻辑，在服务端保存本次不可变请求，向页面返回短期单次票据与预览。第二个路由消费绑定当前会话的票据，并把同步上传放在后台请求工作线程中。下面的路由胶水使用伪代码表示现有路由适配、诊断采集和票据存取，实际接入时按控制台实现替换这些调用。

```csharp
var uploader = new DiagnosticUploader();

// POST /diagnostics/upload-preview
var request = new DiagnosticUploadRequest("screen-extension", appVersion, channel,
    CollectRedactedDiagnosticJson(), input.Note, input.Contact);
var preview = uploader.BuildPreviewJson(request);
ReplyJson(preview.IsValid
    ? new { preview, ticket = SaveSingleUseTicket(session, request) }
    : new { preview, ticket = (string)null });

// POST /diagnostics/upload
var approved = ConsumeSingleUseTicket(session, input.Ticket);
if (approved == null) { ReplyExpiredTicket(); return; }
ReplyJson(uploader.Upload(approved));
```

在 `ControlPanel.html` 增加备注、联系方式、预览和确认上传控件。用 `textContent` 把原样 JSON 放进 `<pre>`，并展示字节数。下面的 `postLocal` 沿用控制台同源访问密钥，`showPreviewAndWaitForClick` 仅在点击「确认上传」时返回真。预览打开后若修改字段，撤销旧确认并重新生成预览。发送期间禁用上传按钮，允许用户取消预览。

```javascript
previewButton.onclick = async () => {
  const { preview, ticket } = await postLocal('/diagnostics/upload-preview',
    { note: noteInput.value, contact: contactInput.value });
  if (!preview.IsValid) return showMessage(preview.Message);
  if (!await showPreviewAndWaitForClick(preview.Json, preview.Utf8ByteCount)) return;
  const result = await postLocal('/diagnostics/upload', { ticket });
  showMessage(result.Success ? result.Code : result.Message);
};
```

页面初始化、诊断导出、定时任务和重试流程均无需调用上传路由。按用户主动操作生成一次预览，确认后发送同一份诊断和联系方式。

## 复制到其他 C# 工具

1. 复制 `DiagnosticUploader.cs`。本仓库采用 .NET Framework 4.x 桌面运行时和 C# 5 编译器，编译参数为 `/codepage:65001 /warnaserror /r:System.Web.Extensions.dll`，无需 NuGet。
2. 设置项目自己的应用标识，例如 `icon-deck`、`status-bar-timer` 或 `sticky-notes`。使用实际应用版本和发布渠道，并传入项目自己的脱敏诊断对象。
3. 使用 `BuildPreviewJson` 展示完整请求，收到明确确认后再调用 `Upload`。生产使用 `new DiagnosticUploader()`。回环单测使用 `CreateForLoopbackTests` 与字面地址 `http://127.0.0.1:<port>/api/diagnostics/upload`。
4. 运行 `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File stage2b/Check-DiagnosticUpload.ps1` 验证协议。
