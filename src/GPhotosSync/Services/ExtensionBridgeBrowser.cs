using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using GPhotosSync.Data;

namespace GPhotosSync.Services;

/// <summary>
/// Komunikuje s rozšířením Google Photos Sync Bridge v běžném prohlížeči uživatele (Chrome, Edge, Brave)
/// přes lokální WebSocket (ws://127.0.0.1:47821/ws). Nepoužívá ladicí port (CDP) ani skrytý profil.
/// </summary>
public sealed class ExtensionBridgeBrowser : IDisposable
{
    public const int BridgePort = 47821;
    private const string Prefix = "http://127.0.0.1:47821/";

    private readonly string _downloadFolder;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private int _nextId;

    private HttpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private Task? _acceptTask;
    private WebSocket? _ws;
    private string _currentUrl = string.Empty;
    private bool _serverStarted;
    private bool _disposed;

    public string CurrentUrl => Volatile.Read(ref _currentUrl);
    public string BrowserVersion { get; private set; } = string.Empty;
    public bool IsConnected => _ws?.State == WebSocketState.Open;

    public event Action<CdpDownloadBeginInfo>? DownloadWillBegin;
    public event Action<CdpDownloadProgressInfo>? DownloadProgress;

    public ExtensionBridgeBrowser(string downloadFolder)
    {
        _downloadFolder = downloadFolder;
    }

    public static void OpenDefaultBrowser(string url)
    {
        var psi = new ProcessStartInfo(url)
        {
            UseShellExecute = true
        };
        Process.Start(psi);
    }

    public void StartServer()
    {
        if (_serverStarted || _disposed) return;
        _serverStarted = true;
        Directory.CreateDirectory(_downloadFolder);

        _listener = new HttpListener();
        _listener.Prefixes.Add(Prefix);
        _listener.Start();

        _serverCts = new CancellationTokenSource();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_serverCts.Token));
        Logger.Info($"Lokální most pro rozšíření prohlížeče spuštěn na ws://127.0.0.1:{BridgePort}/ws.");
    }

    public async Task EnsureConnectedAsync(CancellationToken ct = default)
    {
        StartServer();
        if (IsConnected) return;

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!IsConnected && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(250, ct);
        }

        if (!IsConnected)
        {
            throw new InvalidOperationException(
                "Rozšíření Google Photos Sync Bridge není připojeno. Ujistěte se, že běží váš výchozí prohlížeč s nainstalovaným rozšířením.");
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch when (ct.IsCancellationRequested || _disposed)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Extension bridge accept error: {ex.Message}");
                await Task.Delay(500, ct);
                continue;
            }

            if (!ctx.Request.IsWebSocketRequest ||
                !string.Equals(ctx.Request.Url?.AbsolutePath, "/ws", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            var origin = ctx.Request.Headers["Origin"] ?? "";
            if (!string.IsNullOrEmpty(origin) &&
                !origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) &&
                !origin.StartsWith("extension://", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 403;
                ctx.Response.Close();
                continue;
            }

            HttpListenerWebSocketContext wsCtx;
            try
            {
                wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Extension bridge WebSocket upgrade failed: {ex.Message}");
                continue;
            }

            await ReplaceClientAsync(wsCtx.WebSocket, ct);
        }
    }

    private async Task ReplaceClientAsync(WebSocket newWs, CancellationToken ct)
    {
        var oldWs = Interlocked.Exchange(ref _ws, newWs);
        if (oldWs != null)
        {
            try
            {
                await oldWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "Replaced", CancellationToken.None);
            }
            catch { }
            oldWs.Dispose();
        }

        FailAllPending(new IOException("Spojení s rozšířením bylo nahrazeno."));
        _ = Task.Run(() => ReceiveLoopAsync(newWs, ct), ct);
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    private async Task ReceiveLoopAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();

        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buffer, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    ms.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

                var json = Encoding.UTF8.GetString(ms.ToArray());
                HandleIncomingMessage(json);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Debug($"Extension bridge receive ended: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_ws, ws))
            {
                _ws = null;
                FailAllPending(new IOException("Rozšíření prohlížeče se odpojilo."));
                Logger.Info("Rozšíření Google Photos Sync Bridge se odpojilo.");
            }
            try { ws.Dispose(); } catch { }
        }
    }

    private void HandleIncomingMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tp) ? tp.GetString() : null;

            if (type == "hello")
            {
                var ver = root.TryGetProperty("version", out var vp) ? vp.GetString() ?? "" : "";
                var ua = root.TryGetProperty("userAgent", out var uap) ? uap.GetString() ?? "" : "";
                BrowserVersion = $"ext/{ver} ({ua})";
                Logger.Info($"Rozšíření Google Photos Sync Bridge připojeno ({BrowserVersion}).");
                return;
            }

            if (type == "keepalive")
            {
                return;
            }

            if (type == "response")
            {
                if (!root.TryGetProperty("id", out var idProp) || !idProp.TryGetInt32(out var id))
                    return;

                if (!_pending.TryRemove(id, out var tcs))
                    return;

                bool ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
                if (ok)
                {
                    var result = root.TryGetProperty("result", out var rp) ? rp.Clone() : default;
                    tcs.TrySetResult(result);
                }
                else
                {
                    var err = root.TryGetProperty("error", out var ep) ? ep.GetString() ?? "Unknown error" : "Unknown error";
                    tcs.TrySetException(new InvalidOperationException(err));
                }
                return;
            }

            if (type == "event")
            {
                var ev = root.TryGetProperty("event", out var evProp) ? evProp.GetString() : null;
                var data = root.TryGetProperty("data", out var dp) ? dp.Clone() : default;
                if (ev == "downloadBegin")
                {
                    var guid = data.TryGetProperty("guid", out var gp) ? gp.GetString() ?? "" : "";
                    var url = data.TryGetProperty("url", out var up) ? up.GetString() ?? "" : "";
                    var fn = data.TryGetProperty("suggestedFilename", out var fnp) ? fnp.GetString() ?? "" : "";
                    DownloadWillBegin?.Invoke(new CdpDownloadBeginInfo(guid, url, Path.GetFileName(fn)));
                }
                else if (ev == "downloadProgress")
                {
                    var guid = data.TryGetProperty("guid", out var gp) ? gp.GetString() ?? "" : "";
                    var state = data.TryGetProperty("state", out var sp) ? sp.GetString() ?? "" : "";
                    var rec = data.TryGetProperty("receivedBytes", out var rp) ? rp.GetDouble() : 0;
                    var tot = data.TryGetProperty("totalBytes", out var totp) ? totp.GetDouble() : 0;
                    var filename = data.TryGetProperty("filename", out var fnp) ? fnp.GetString() ?? "" : "";

                    if (string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(filename))
                    {
                        _ = Task.Run(() => MoveCompletedDownloadAndNotifyAsync(guid, state, rec, tot, filename));
                    }
                    else
                    {
                        DownloadProgress?.Invoke(new CdpDownloadProgressInfo(guid, state, rec, tot));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Extension bridge invalid message: {ex.Message}");
        }
    }

    private async Task MoveCompletedDownloadAndNotifyAsync(string guid, string state, double rec, double tot, string sourceFilePath)
    {
        try
        {
            Directory.CreateDirectory(_downloadFolder);
            var targetPath = Path.Combine(_downloadFolder, guid);

            for (int attempt = 0; attempt < 15; attempt++)
            {
                if (!File.Exists(sourceFilePath))
                {
                    await Task.Delay(200);
                    continue;
                }
                try
                {
                    if (File.Exists(targetPath)) File.Delete(targetPath);
                    File.Move(sourceFilePath, targetPath);
                    break;
                }
                catch (IOException)
                {
                    await Task.Delay(250);
                }
            }

            try
            {
                await SendCommandAsync("eraseDownload", new { guid });
            }
            catch { }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Nelze přesunout stažený soubor '{sourceFilePath}': {ex.Message}");
        }

        DownloadProgress?.Invoke(new CdpDownloadProgressInfo(guid, state, rec, tot));
    }

    public async Task<JsonElement> SendCommandAsync(string cmd, object? paramsObj = null, CancellationToken ct = default)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open)
        {
            throw new InvalidOperationException("Rozšíření Google Photos Sync Bridge není připojeno.");
        }

        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var payload = JsonSerializer.Serialize(new
        {
            id,
            cmd,
            @params = paramsObj ?? new { }
        });
        var bytes = Encoding.UTF8.GetBytes(payload);

        try
        {
            await _sendLock.WaitAsync(ct);
            try
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
            finally
            {
                _sendLock.Release();
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            return await tcs.Task.WaitAsync(timeoutCts.Token);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    public async Task<bool> NavigateAndWaitForLoadAsync(string url, int timeoutMs = 12000)
    {
        var res = await SendCommandAsync("navigate", new { url, timeoutMs });
        if (res.ValueKind == JsonValueKind.Object)
        {
            if (res.TryGetProperty("url", out var up))
            {
                Volatile.Write(ref _currentUrl, up.GetString() ?? "");
            }
            return res.TryGetProperty("ok", out var okp) && okp.GetBoolean();
        }
        return false;
    }

    public async Task<JsonElement> CallActionAsync(string actionName, object? args = null, CancellationToken ct = default)
    {
        var res = await SendCommandAsync("action", new { name = actionName, args = args ?? new { } }, ct);
        if (res.ValueKind == JsonValueKind.Object)
        {
            if (res.TryGetProperty("url", out var up))
            {
                var u = up.GetString();
                if (!string.IsNullOrEmpty(u)) Volatile.Write(ref _currentUrl, u);
            }
            if (res.TryGetProperty("data", out var dp))
            {
                if (dp.ValueKind == JsonValueKind.Object && dp.TryGetProperty("__error", out var errProp))
                {
                    throw new InvalidOperationException($"Chyba akce rozšíření '{actionName}': {errProp.GetString()}");
                }
                return dp;
            }
        }
        return default;
    }

    public async Task<List<CdpCookieInfo>> GetCookiesAsync(params string[] urls)
    {
        var list = new List<CdpCookieInfo>();
        var res = await SendCommandAsync("getCookies", new { urls });
        if (res.ValueKind == JsonValueKind.Object &&
            res.TryGetProperty("cookies", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in arr.EnumerateArray())
            {
                var name = c.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                var domain = c.TryGetProperty("domain", out var dp) ? dp.GetString() ?? "" : "";
                var isSession = c.TryGetProperty("isSession", out var sp) && sp.GetBoolean();
                double unix = c.TryGetProperty("expiresUnix", out var ep) ? ep.GetDouble() : 0;
                var expires = (!isSession && unix > 0)
                    ? DateTimeOffset.FromUnixTimeSeconds((long)unix).UtcDateTime
                    : DateTime.MinValue;
                list.Add(new CdpCookieInfo(name, domain, expires, isSession));
            }
        }
        return list;
    }

    public Task SetDownloadTrackingAsync(bool enabled)
        => SendCommandAsync("setDownloadTracking", new { enabled });

    public async Task<string> StartDirectDownloadAsync(string url)
    {
        var res = await SendCommandAsync("downloadUrl", new { url });
        return res.ValueKind == JsonValueKind.Object && res.TryGetProperty("guid", out var gp)
            ? gp.GetString() ?? ""
            : "";
    }

    public Task CancelDownloadAsync(string guid)
        => SendCommandAsync("cancelDownload", new { guid });

    public Task ShutdownAsync() => Task.CompletedTask;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _serverCts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        try { _ws?.Dispose(); } catch { }
        _sendLock.Dispose();
        _serverCts?.Dispose();
    }
}
