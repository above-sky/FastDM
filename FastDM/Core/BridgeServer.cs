using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FastDM.Models;

namespace FastDM.Core;

public sealed record BrowserDownloadRequest(
    string Url,
    string? FileName,
    Dictionary<string, string> ExtraHeaders);

public sealed record BrowserTaskActionRequest(
    string Action,
    string? TaskId,
    bool DeleteFiles);

public sealed record BridgeActionResult(
    int StatusCode,
    object Payload);

public sealed class BridgeServer : IDisposable
{
    public const int DefaultMaxRequestBodyBytes = 1024 * 1024; // 1 MB

    private readonly Func<BrowserDownloadRequest, object> _onDownload;
    private readonly Func<object> _onPing;
    private readonly Func<string?>? _tokenProvider;
    private readonly Func<object>? _configProvider;
    private readonly Func<string, bool>? _isSiteBlocked;
    private readonly Func<object>? _tasksProvider;
    private readonly Func<BrowserTaskActionRequest, Task<BridgeActionResult>>? _onTaskAction;
    private readonly Func<string?, string?, byte[]?>? _iconProvider;
    private readonly int _maxRequestBodyBytes;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public int Port { get; private set; }
    public bool IsRunning => _listener?.IsListening == true;

    public BridgeServer(
        Func<BrowserDownloadRequest, object> onDownload,
        Func<object> onPing,
        Func<string?>? tokenProvider = null,
        Func<object>? configProvider = null,
        Func<string, bool>? isSiteBlocked = null,
        int maxRequestBodyBytes = DefaultMaxRequestBodyBytes,
        Func<object>? tasksProvider = null,
        Func<BrowserTaskActionRequest, Task<BridgeActionResult>>? onTaskAction = null,
        Func<string?, string?, byte[]?>? iconProvider = null)
    {
        _onDownload = onDownload;
        _onPing = onPing;
        _tokenProvider = tokenProvider;
        _configProvider = configProvider;
        _isSiteBlocked = isSiteBlocked;
        _tasksProvider = tasksProvider;
        _onTaskAction = onTaskAction;
        _iconProvider = iconProvider;
        _maxRequestBodyBytes = Math.Max(1024, maxRequestBodyBytes);
    }

    public void Start(int port)
    {
        Stop();
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        Port = port;
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        _listener = listener;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => ListenLoopAsync(listener, _cts.Token));
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            _listener?.Stop();
            _listener?.Close();
        }
        catch
        {
            // 忽略关闭异常
        }
        finally
        {
            _listener = null;
            _cts?.Dispose();
            _cts = null;
            _loopTask = null;
        }
    }

    private async Task ListenLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync();
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(ctx), CancellationToken.None);
        }
    }

    public static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
            return true; // 无 Origin 的本机 CLI/测试工具放行
        var o = origin.Trim();
        return o.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
               o.StartsWith("edge-extension://", StringComparison.OrdinalIgnoreCase) ||
               o.StartsWith("extension://", StringComparison.OrdinalIgnoreCase) ||
               o.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAuthorizedToken(HttpListenerRequest req)
    {
        var expected = _tokenProvider?.Invoke()?.Trim();
        if (string.IsNullOrEmpty(expected))
            return true;

        var provided = req.Headers["X-FastDM-Token"]?.Trim() ?? string.Empty;
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return expectedBytes.Length == providedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            var origin = req.Headers["Origin"];
            if (!IsAllowedOrigin(origin))
            {
                await WriteJsonAsync(resp, 403, new { ok = false, error = "拒绝来自普通网页的跨站访问" });
                return;
            }

            if (!string.IsNullOrWhiteSpace(origin))
            {
                resp.Headers["Access-Control-Allow-Origin"] = origin;
                resp.Headers["Vary"] = "Origin";
            }
            resp.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            resp.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-FastDM-Token";

            if (req.HttpMethod == "OPTIONS")
            {
                await WriteJsonAsync(resp, 200, new { ok = true });
                return;
            }

            if (!IsAuthorizedToken(req))
            {
                await WriteJsonAsync(resp, 401, new { ok = false, error = "Bridge Token 校验失败" });
                return;
            }

            var path = req.Url?.AbsolutePath ?? "/";
            if (req.HttpMethod == "GET" && path == "/api/ping")
            {
                await WriteJsonAsync(resp, 200, _onPing());
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/config")
            {
                var cfg = _configProvider?.Invoke() ?? new { blockedSites = Array.Empty<string>(), bypassKey = "Alt" };
                await WriteJsonAsync(resp, 200, new { ok = true, config = cfg });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/icon")
            {
                var taskId = req.QueryString["taskId"];
                var fileName = req.QueryString["fileName"] ?? req.QueryString["ext"];
                var png = _iconProvider?.Invoke(taskId, fileName)
                          ?? FileIconService.GetIconPngBytes(fileName, null);
                if (png is null || png.Length == 0)
                {
                    await WriteJsonAsync(resp, 404, new { ok = false, error = "未找到文件图标" });
                    return;
                }

                resp.StatusCode = 200;
                resp.ContentType = "image/png";
                resp.Headers["Cache-Control"] = "public, max-age=3600";
                resp.ContentLength64 = png.Length;
                await resp.OutputStream.WriteAsync(png);
                resp.Close();
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/tasks")
            {
                var tasksPayload = _tasksProvider?.Invoke() ?? new
                {
                    ok = true,
                    active = 0,
                    queued = 0,
                    completed = 0,
                    pausedOrError = 0,
                    totalCount = 0,
                    totalSpeedBytesPerSec = 0d,
                    tasks = Array.Empty<object>()
                };
                await WriteJsonAsync(resp, 200, tasksPayload);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/tasks/action")
            {
                if (req.ContentLength64 > _maxRequestBodyBytes)
                {
                    await WriteJsonAsync(resp, 413, new { ok = false, error = "请求体超过大小限制" });
                    return;
                }

                var (body, tooLarge) = await ReadBoundedBodyAsync(req.InputStream, _maxRequestBodyBytes);
                if (tooLarge)
                {
                    await WriteJsonAsync(resp, 413, new { ok = false, error = "请求体超过大小限制" });
                    return;
                }

                if (_onTaskAction is null)
                {
                    await WriteJsonAsync(resp, 501, new { ok = false, error = "未启用任务控制接口" });
                    return;
                }

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    await WriteJsonAsync(resp, 400, new { ok = false, error = "请求体必须是 JSON 对象" });
                    return;
                }

                var action = root.TryGetProperty("action", out var aProp) && aProp.ValueKind == JsonValueKind.String
                    ? aProp.GetString()?.Trim().ToLowerInvariant()
                    : null;
                if (string.IsNullOrWhiteSpace(action))
                {
                    await WriteJsonAsync(resp, 400, new { ok = false, error = "缺少 action 参数" });
                    return;
                }

                var taskId = root.TryGetProperty("taskId", out var idProp) && idProp.ValueKind == JsonValueKind.String
                    ? idProp.GetString()?.Trim()
                    : null;
                bool deleteFiles = root.TryGetProperty("deleteFiles", out var dfProp) && dfProp.ValueKind == JsonValueKind.True;

                var actionResult = await _onTaskAction(new BrowserTaskActionRequest(action, taskId, deleteFiles));
                await WriteJsonAsync(resp, actionResult.StatusCode, actionResult.Payload);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/download")
            {
                if (req.ContentLength64 > _maxRequestBodyBytes)
                {
                    await WriteJsonAsync(resp, 413, new { ok = false, error = "请求体超过大小限制" });
                    return;
                }

                var (body, tooLarge) = await ReadBoundedBodyAsync(req.InputStream, _maxRequestBodyBytes);
                if (tooLarge)
                {
                    await WriteJsonAsync(resp, 413, new { ok = false, error = "请求体超过大小限制" });
                    return;
                }

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;

                var url = root.TryGetProperty("url", out var uProp) ? uProp.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(url) ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    await WriteJsonAsync(resp, 400, new { ok = false, error = "仅支持 http/https 下载链接" });
                    return;
                }

                if (_isSiteBlocked?.Invoke(url) == true)
                {
                    await WriteJsonAsync(resp, 200, new { ok = false, blocked = true, error = "该网站已在 FastDM 屏蔽列表中" });
                    return;
                }

                var filename = root.TryGetProperty("filename", out var fProp) ? fProp.GetString()?.Trim() : null;
                var headers = new Dictionary<string, string>();
                if (root.TryGetProperty("cookies", out var cProp) && !string.IsNullOrWhiteSpace(cProp.GetString()))
                    headers["Cookie"] = cProp.GetString()!;
                if (root.TryGetProperty("referrer", out var rProp) && !string.IsNullOrWhiteSpace(rProp.GetString()))
                    headers["Referer"] = rProp.GetString()!;
                if (root.TryGetProperty("user_agent", out var uaProp) && !string.IsNullOrWhiteSpace(uaProp.GetString()))
                    headers["User-Agent"] = uaProp.GetString()!;

                var result = _onDownload(new BrowserDownloadRequest(url, filename, headers));
                await WriteJsonAsync(resp, 200, result);
                return;
            }

            await WriteJsonAsync(resp, 404, new { ok = false, error = "not found" });
        }
        catch (JsonException)
        {
            try
            {
                await WriteJsonAsync(resp, 400, new { ok = false, error = "无效的 JSON 请求体" });
            }
            catch
            {
                // 忽略写入失败
            }
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(resp, 500, new { ok = false, error = ex.Message });
            }
            catch
            {
                // 忽略写入失败
            }
        }
    }

    private static async Task<(string Body, bool TooLarge)> ReadBoundedBodyAsync(Stream stream, int maxBytes)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[Math.Min(8192, maxBytes + 1)];
        int total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                return (string.Empty, true);

            ms.Write(buffer, 0, read);
        }

        return (Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), false);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.Close();
    }

    public static object BuildTasksSnapshot(DownloadManager manager)
    {
        var snapshot = manager.SnapshotTasks();
        int active = 0;
        int queued = 0;
        int completed = 0;
        int pausedOrError = 0;
        double totalSpeed = 0;

        var items = new List<object>(snapshot.Count);
        foreach (var t in snapshot)
        {
            switch (t.Status)
            {
                case DownloadStatus.Downloading:
                case DownloadStatus.Connecting:
                case DownloadStatus.Reconnecting:
                    active++;
                    if (t.SpeedBytesPerSec > 0)
                        totalSpeed += t.SpeedBytesPerSec;
                    break;
                case DownloadStatus.Queued:
                    queued++;
                    break;
                case DownloadStatus.Completed:
                    completed++;
                    break;
                case DownloadStatus.Paused:
                case DownloadStatus.Error:
                    pausedOrError++;
                    break;
            }

            bool fileExists = t.Status == DownloadStatus.Completed && File.Exists(t.FullPath);
            items.Add(new
            {
                id = t.Id,
                fileName = string.IsNullOrWhiteSpace(t.FileName) ? DownloadEngine.ExtractFileName(t.Url) : t.FileName,
                url = t.Url,
                saveDirectory = t.SaveDirectory,
                fullPath = t.FullPath,
                status = t.Status.ToString(),
                statusText = t.StatusDisplay,
                statusMessage = t.StatusMessage,
                totalSize = t.TotalSize,
                downloadedBytes = t.DownloadedBytes,
                progress = Math.Round(t.ProgressPercent, 1),
                speedBytesPerSec = t.Status is DownloadStatus.Downloading or DownloadStatus.Reconnecting ? t.SpeedBytesPerSec : 0d,
                etaSeconds = t.Status == DownloadStatus.Downloading ? t.EtaSeconds : null,
                completedDurationSeconds = t.CompletedDurationSeconds,
                completedAverageSpeedBytesPerSec = t.CompletedAverageSpeedBytesPerSec,
                fileExists,
                createdAt = t.CreatedAt.ToString("O")
            });
        }

        return new
        {
            ok = true,
            active,
            queued,
            completed,
            pausedOrError,
            totalCount = snapshot.Count,
            totalSpeedBytesPerSec = totalSpeed,
            tasks = items
        };
    }

    public static async Task<BridgeActionResult> ExecuteTaskActionAsync(
        DownloadManager manager,
        BrowserTaskActionRequest request,
        Func<DownloadTaskItem, Task<BridgeActionResult>>? onOpenFile = null,
        Func<DownloadTaskItem, Task<BridgeActionResult>>? onOpenFolder = null,
        Func<DownloadTaskItem, Task<BridgeActionResult>>? onShowPopup = null,
        Func<Task<BridgeActionResult>>? onOpenMain = null,
        Func<Task<BridgeActionResult>>? onNewDownload = null,
        Action? onTasksMutated = null)
    {
        var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        switch (action)
        {
            case "open_main":
                return onOpenMain is not null
                    ? await onOpenMain()
                    : new BridgeActionResult(501, new { ok = false, error = "当前环境不支持打开主界面" });

            case "new_download":
                return onNewDownload is not null
                    ? await onNewDownload()
                    : new BridgeActionResult(501, new { ok = false, error = "当前环境不支持打开新建窗口" });

            case "pause_all":
                manager.PauseAll();
                onTasksMutated?.Invoke();
                return new BridgeActionResult(200, new { ok = true, action });

            case "resume_all":
            {
                var toResume = manager.SnapshotTasks()
                    .Where(t => t.Status is DownloadStatus.Paused or DownloadStatus.Error)
                    .ToList();
                foreach (var t in toResume)
                    manager.StartOrQueueTask(t);
                onTasksMutated?.Invoke();
                return new BridgeActionResult(200, new { ok = true, action, count = toResume.Count });
            }

            case "clear_completed":
            {
                var completedTasks = manager.SnapshotTasks()
                    .Where(t => t.Status == DownloadStatus.Completed)
                    .ToList();
                foreach (var t in completedTasks)
                    await manager.DeleteTaskAsync(t, deleteFiles: false);
                onTasksMutated?.Invoke();
                return new BridgeActionResult(200, new { ok = true, action, count = completedTasks.Count });
            }
        }

        if (action is not ("pause" or "resume" or "restart" or "delete" or "open_file" or "open_folder" or "show_popup"))
            return new BridgeActionResult(400, new { ok = false, error = $"不支持的操作：{action}" });

        if (string.IsNullOrWhiteSpace(request.TaskId))
            return new BridgeActionResult(400, new { ok = false, error = "缺少 taskId 参数" });

        var task = manager.SnapshotTasks()
            .FirstOrDefault(t => string.Equals(t.Id, request.TaskId, StringComparison.Ordinal));
        if (task is null)
            return new BridgeActionResult(404, new { ok = false, error = "未找到对应下载任务" });

        switch (action)
        {
            case "pause":
                manager.PauseTask(task);
                onTasksMutated?.Invoke();
                return new BridgeActionResult(200, new { ok = true, action, taskId = task.Id });

            case "resume":
                manager.StartOrQueueTask(task);
                onTasksMutated?.Invoke();
                return new BridgeActionResult(200, new { ok = true, action, taskId = task.Id });

            case "restart":
                await manager.RestartTaskAsync(task);
                onTasksMutated?.Invoke();
                return new BridgeActionResult(200, new { ok = true, action, taskId = task.Id });

            case "delete":
                await manager.DeleteTaskAsync(task, deleteFiles: request.DeleteFiles);
                onTasksMutated?.Invoke();
                return new BridgeActionResult(200, new { ok = true, action, taskId = task.Id, deleteFiles = request.DeleteFiles });

            case "open_file":
                return onOpenFile is not null
                    ? await onOpenFile(task)
                    : new BridgeActionResult(501, new { ok = false, error = "当前环境不支持打开文件" });

            case "open_folder":
                return onOpenFolder is not null
                    ? await onOpenFolder(task)
                    : new BridgeActionResult(501, new { ok = false, error = "当前环境不支持打开文件夹" });

            case "show_popup":
                return onShowPopup is not null
                    ? await onShowPopup(task)
                    : new BridgeActionResult(501, new { ok = false, error = "当前环境不支持打开独立进度窗口" });

            default:
                return new BridgeActionResult(400, new { ok = false, error = $"不支持的操作：{action}" });
        }
    }

    public void Dispose() => Stop();
}
