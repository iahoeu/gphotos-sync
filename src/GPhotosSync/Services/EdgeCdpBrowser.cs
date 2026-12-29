using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GPhotosSync.Data;

namespace GPhotosSync.Services;

public sealed record CdpDownloadBeginInfo(string Guid, string Url, string SuggestedFilename);
public sealed record CdpDownloadProgressInfo(string Guid, string State, double ReceivedBytes, double TotalBytes);
public sealed record CdpCookieInfo(string Name, string Domain, DateTime Expires, bool IsSession);

/// <summary>
/// Řídí samostatnou instanci Microsoft Edge (msedge.exe) přes Chrome DevTools Protocol (CDP)
/// nad vyhrazenou složkou profilu. Přihlášení uživatele probíhá v obyčejném viditelném okně Edge
/// bez ladicího portu; synchronizace pak běží na pozadí mimo obrazovku se stejným profilem.
/// </summary>
public sealed class EdgeCdpBrowser : IDisposable
{
    private readonly string _profileFolder;
    private readonly string _downloadFolder;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pendingCommands = new();
    private int _nextCommandId;

    private Process? _edgeProcess;
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private int _debugPort;
    private string? _mainFrameId;
    private string _mainLoaderId = string.Empty;
    private string _currentUrl = string.Empty;
    private bool _diagnosticVisible;
    private bool _disposed;

    private readonly object _navLock = new();
    private TaskCompletionSource<bool>? _activeNavigationTcs;
    private string _navPreLoaderId = string.Empty;
    private string? _navExpectedLoaderId;
    private bool _navCommitted;

    public string CurrentUrl => Volatile.Read(ref _currentUrl);
    public string BrowserVersion { get; private set; } = string.Empty;
    public bool IsConnected => _ws?.State == WebSocketState.Open && _edgeProcess is { HasExited: false };

    public event Action<CdpDownloadBeginInfo>? DownloadWillBegin;
    public event Action<CdpDownloadProgressInfo>? DownloadProgress;

    public EdgeCdpBrowser(string profileFolder, string downloadFolder)
    {
        _profileFolder = profileFolder;
        _downloadFolder = downloadFolder;
    }

    public static string FindEdgeExecutable()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Edge\Application\msedge.exe")
        };

        foreach (var path in candidates)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return path;
        }

        throw new InvalidOperationException(
            "Microsoft Edge (msedge.exe) nebyl nalezen. Nainstalujte prosím Microsoft Edge a spusťte aplikaci znovu.");
    }

    public async Task EnsureConnectedAsync(CancellationToken ct = default)
    {
        if (IsConnected) return;

        await _connectLock.WaitAsync(ct);
        try
        {
            if (IsConnected) return;
            await ShutdownAsync();

            Directory.CreateDirectory(_profileFolder);
            Directory.CreateDirectory(_downloadFolder);
            EnsureEdgeDownloadPopupDisabled(_profileFolder);

            var edgeExe = FindEdgeExecutable();
            _debugPort = FindFreeTcpPort();
            _diagnosticVisible = false;

            var args = string.Join(" ", new[]
            {
                $"--user-data-dir=\"{_profileFolder}\"",
                $"--remote-debugging-port={_debugPort}",
                "--no-first-run",
                "--no-default-browser-check",
                "--disable-session-crashed-bubble",
                "--noerrdialogs",
                "--disable-background-timer-throttling",
                "--disable-backgrounding-occluded-windows",
                "--disable-renderer-backgrounding",
                "--disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling",
                "--mute-audio",
                "--window-position=-32000,-32000",
                "--window-size=1280,900",
                "about:blank"
            });

            var psi = new ProcessStartInfo(edgeExe, args)
            {
                UseShellExecute = false
            };

            _edgeProcess = Process.Start(psi)
                ?? throw new InvalidOperationException("Nepodařilo se spustit proces Microsoft Edge.");

            // Okamžitě na pozadí hlídat okno Edge a skrýt jeho tlačítko v liště (zůstává mimo obrazovku)
            _ = HideProcessWindowsFromTaskbarAsync(_edgeProcess);

            var wsUrl = await WaitForPageWebSocketUrlAsync(_edgeProcess, _debugPort, TimeSpan.FromSeconds(20), ct);
            _ws = new ClientWebSocket();
            await _ws.ConnectAsync(new Uri(wsUrl), ct);

            _receiveCts = new CancellationTokenSource();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_ws, _receiveCts.Token));

            // Zjistit verzi Edge pro diagnostiku v logu
            try
            {
                var verRes = await SendCommandAsync("Browser.getVersion", null, ct);
                if (verRes.TryGetProperty("product", out var prod))
                    BrowserVersion = prod.GetString() ?? "";
            }
            catch { }

            await SendCommandAsync("Page.enable", null, ct);
            await SendCommandAsync("Runtime.enable", null, ct);
            await SendCommandAsync("Network.enable", null, ct);

            try
            {
                var ft = await SendCommandAsync("Page.getFrameTree", null, ct);
                if (ft.TryGetProperty("frameTree", out var tree) &&
                    tree.TryGetProperty("frame", out var frame) &&
                    frame.TryGetProperty("id", out var idProp))
                {
                    _mainFrameId = idProp.GetString();
                    if (frame.TryGetProperty("loaderId", out var lp))
                        _mainLoaderId = lp.GetString() ?? "";
                    if (frame.TryGetProperty("url", out var urlProp))
                        Volatile.Write(ref _currentUrl, urlProp.GetString() ?? "");
                }
            }
            catch { }

            // Stahování přesměrovat do vyhrazené složky mimo sledovanou složku fotek a pojmenovat podle GUID
            await SendCommandAsync("Browser.setDownloadBehavior", new
            {
                behavior = "allowAndName",
                downloadPath = _downloadFolder,
                eventsEnabled = true
            }, ct);

            // Emulovat fokus stránky i když okno běží mimo obrazovku (WS_EX_NOACTIVATE), aby fungovaly klávesové zkratky (Shift+D)
            try
            {
                await SendCommandAsync("Emulation.setFocusEmulationEnabled", new { enabled = true }, ct);
            }
            catch { }

            // Zajistit, aby Google Photos považovalo stránku za viditelnou i mimo obrazovku
            await SendCommandAsync("Page.addScriptToEvaluateOnNewDocument", new
            {
                source = @"
                    try {
                        Object.defineProperty(document, 'visibilityState', { get: () => 'visible', configurable: true });
                        Object.defineProperty(document, 'hidden', { get: () => false, configurable: true });
                        Object.defineProperty(document, 'webkitVisibilityState', { get: () => 'visible', configurable: true });
                        Object.defineProperty(document, 'webkitHidden', { get: () => false, configurable: true });
                    } catch (e) {}
                "
            }, ct);

            Logger.Info($"Microsoft Edge inicializován přes CDP ({(string.IsNullOrEmpty(BrowserVersion) ? "neznámá verze" : BrowserVersion)}).");
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public Process StartInteractiveLoginEdge(string loginUrl)
    {
        Directory.CreateDirectory(_profileFolder);
        EnsureEdgeDownloadPopupDisabled(_profileFolder);
        var edgeExe = FindEdgeExecutable();

        var args = string.Join(" ", new[]
        {
            $"--user-data-dir=\"{_profileFolder}\"",
            "--no-first-run",
            "--no-default-browser-check",
            $"\"{loginUrl}\""
        });

        var psi = new ProcessStartInfo(edgeExe, args)
        {
            UseShellExecute = false
        };

        return Process.Start(psi)
            ?? throw new InvalidOperationException("Nepodařilo se otevřít přihlašovací okno Microsoft Edge.");
    }

    public static async Task CloseInteractiveEdgeAsync(Process? process, TimeSpan timeout)
    {
        if (process == null) return;
        try
        {
            if (process.HasExited) return;

            try { process.CloseMainWindow(); } catch { }

            var deadline = DateTime.UtcNow + timeout;
            while (!process.HasExited && DateTime.UtcNow < deadline)
            {
                await Task.Delay(150);
            }

            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { process.WaitForExit(3000); } catch { }
            }
        }
        catch { }
    }

    public async Task<bool> NavigateAndWaitForLoadAsync(string url, int timeoutMs, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_navLock)
        {
            _activeNavigationTcs?.TrySetResult(false);
            _activeNavigationTcs = tcs;
            _navPreLoaderId = _mainLoaderId;
            _navExpectedLoaderId = null;
            _navCommitted = false;
        }

        try
        {
            var navRes = await SendCommandAsync("Page.navigate", new { url }, ct);
            if (navRes.TryGetProperty("errorText", out var errProp) && !string.IsNullOrWhiteSpace(errProp.GetString()))
            {
                Logger.Warn($"Navigace na '{url}' selhala: {errProp.GetString()}");
                return false;
            }

            if (!navRes.TryGetProperty("loaderId", out var loaderProp) || string.IsNullOrEmpty(loaderProp.GetString()))
            {
                // Navigace v rámci stejného dokumentu (např. změna hash) nevyvolá Page.loadEventFired
                await RefreshCurrentUrlAsync();
                return true;
            }

            var expectedLoaderId = loaderProp.GetString()!;
            lock (_navLock)
            {
                _navExpectedLoaderId = expectedLoaderId;
                if (_mainLoaderId == expectedLoaderId)
                    _navCommitted = true;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, timeoutCts.Token));
            if (completed != tcs.Task)
            {
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                Logger.Warn($"Navigace na '{url}' překročila časový limit ({timeoutMs} ms).");
                return false;
            }

            // Aktualizovat URL přímo z dokumentu (pro případ rychlého přesměrování)
            await RefreshCurrentUrlAsync();
            return await tcs.Task;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Navigace na '{url}' selhala: {ex.Message}");
            return false;
        }
        finally
        {
            lock (_navLock)
            {
                if (ReferenceEquals(_activeNavigationTcs, tcs))
                    _activeNavigationTcs = null;
            }
        }
    }

    /// <summary>
    /// Spustí JS výraz a vrátí JSON řetězec se stejným formátem jako CoreWebView2.ExecuteScriptAsync
    /// (např. "true", "null", "\"text\"").
    /// </summary>
    public async Task<string> ExecuteScriptAsync(string script, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);

        var res = await SendCommandAsync("Runtime.evaluate", new
        {
            expression = script,
            returnByValue = true,
            awaitPromise = false
        }, ct);

        if (res.TryGetProperty("exceptionDetails", out var exDet))
        {
            var exText = exDet.TryGetProperty("text", out var tp) ? tp.GetString() : "JS výjimka";
            Logger.Debug($"ExecuteScriptAsync výjimka: {exText}");
            return "null";
        }

        if (res.TryGetProperty("result", out var resultObj) &&
            resultObj.TryGetProperty("value", out var valueProp))
        {
            return valueProp.GetRawText();
        }

        return "null";
    }

    public async Task<string> RefreshCurrentUrlAsync()
    {
        try
        {
            if (!IsConnected) return CurrentUrl;
            var res = await SendCommandAsync("Runtime.evaluate", new
            {
                expression = "location.href",
                returnByValue = true,
                awaitPromise = false
            });
            if (res.TryGetProperty("result", out var resultObj) &&
                resultObj.TryGetProperty("value", out var valueProp) &&
                valueProp.ValueKind == JsonValueKind.String)
            {
                var u = valueProp.GetString() ?? "";
                if (!string.IsNullOrEmpty(u))
                    Volatile.Write(ref _currentUrl, u);
            }
        }
        catch { }
        return CurrentUrl;
    }

    public async Task CallDevToolsMethodAsync(string method, string parametersJson, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        object? parsed = null;
        if (!string.IsNullOrWhiteSpace(parametersJson))
        {
            parsed = JsonSerializer.Deserialize<JsonElement>(parametersJson);
        }
        await SendCommandAsync(method, parsed, ct);
    }

    public async Task CancelDownloadAsync(string guid)
    {
        try
        {
            if (IsConnected)
                await SendCommandAsync("Browser.cancelDownload", new { guid });
        }
        catch { }
    }

    public async Task<List<CdpCookieInfo>> GetCookiesAsync(params string[] urls)
    {
        var list = new List<CdpCookieInfo>();
        await EnsureConnectedAsync();

        var res = await SendCommandAsync("Network.getCookies", new { urls });
        if (!res.TryGetProperty("cookies", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var c in arr.EnumerateArray())
        {
            var name = c.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var domain = c.TryGetProperty("domain", out var d) ? d.GetString() ?? "" : "";
            var isSession = c.TryGetProperty("session", out var s) && s.GetBoolean();
            double expiresUnix = c.TryGetProperty("expires", out var e) ? e.GetDouble() : -1;

            DateTime expiresUtc = DateTime.MinValue;
            if (!isSession && expiresUnix > 0)
            {
                try
                {
                    expiresUtc = DateTimeOffset.FromUnixTimeSeconds((long)expiresUnix).UtcDateTime;
                }
                catch { isSession = true; }
            }
            else
            {
                isSession = true;
            }

            list.Add(new CdpCookieInfo(name, domain, expiresUtc, isSession));
        }

        return list;
    }

    public void ShowDiagnosticWindow()
    {
        _diagnosticVisible = true;
        if (_edgeProcess == null || _edgeProcess.HasExited) return;

        var hwnds = FindTopLevelWindowsForProcess(_edgeProcess.Id);
        int width = 1150;
        int height = 800;
        int left = Math.Max(40, ((Screen.PrimaryScreen?.WorkingArea.Width ?? 1400) - width) / 2);
        int top = Math.Max(40, ((Screen.PrimaryScreen?.WorkingArea.Height ?? 900) - height) / 2);

        foreach (var hwnd in hwnds)
        {
            var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            exStyle = (exStyle & ~(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) | WS_EX_APPWINDOW;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
            SetWindowPos(hwnd, IntPtr.Zero, left, top, width, height, SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
            ShowWindow(hwnd, SW_RESTORE);
            SetForegroundWindow(hwnd);
        }
    }

    public async Task ShutdownAsync()
    {
        // Pokusit se o čisté ukončení přes CDP Browser.close, aby se cookies bezpečně zapsaly na disk
        var ws = _ws;
        var proc = _edgeProcess;
        _ws = null;
        _edgeProcess = null;

        if (ws != null && ws.State == WebSocketState.Open && proc is { HasExited: false })
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var payload = JsonSerializer.SerializeToUtf8Bytes(new { id = Interlocked.Increment(ref _nextCommandId), method = "Browser.close" });
                await ws.SendAsync(payload, WebSocketMessageType.Text, true, closeCts.Token);
            }
            catch { }
        }

        try { _receiveCts?.Cancel(); } catch { }
        try { ws?.Dispose(); } catch { }
        _receiveCts?.Dispose();
        _receiveCts = null;

        foreach (var kv in _pendingCommands)
        {
            if (_pendingCommands.TryRemove(kv.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        lock (_navLock)
        {
            _activeNavigationTcs?.TrySetResult(false);
            _activeNavigationTcs = null;
        }

        if (proc != null)
        {
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(4);
                while (!proc.HasExited && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(100);
                }
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    try { proc.WaitForExit(3000); } catch { }
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            ShutdownAsync().GetAwaiter().GetResult();
        }
        catch { }
        _connectLock.Dispose();
        _sendLock.Dispose();
    }

    private async Task<JsonElement> SendCommandAsync(string method, object? parameters, CancellationToken ct = default)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open)
            throw new InvalidOperationException("Spojení s Microsoft Edge (CDP) není aktivní.");

        int id = Interlocked.Increment(ref _nextCommandId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCommands[id] = tcs;

        try
        {
            var msgObj = parameters != null
                ? (object)new { id, method, @params = parameters }
                : new { id, method };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(msgObj);

            await _sendLock.WaitAsync(ct);
            try
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _sendLock.Release();
            }

            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            return await tcs.Task;
        }
        finally
        {
            _pendingCommands.TryRemove(id, out _);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (ms.Length == 0) continue;

                using var doc = JsonDocument.Parse(ms.GetBuffer().AsMemory(0, (int)ms.Length));
                var root = doc.RootElement;

                if (root.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out int id))
                {
                    if (_pendingCommands.TryRemove(id, out var tcs))
                    {
                        if (root.TryGetProperty("error", out var errProp))
                        {
                            var msg = errProp.TryGetProperty("message", out var mp) ? mp.GetString() : errProp.GetRawText();
                            tcs.TrySetException(new InvalidOperationException($"CDP chyba: {msg}"));
                        }
                        else if (root.TryGetProperty("result", out var resProp))
                        {
                            tcs.TrySetResult(resProp.Clone());
                        }
                        else
                        {
                            tcs.TrySetResult(default);
                        }
                    }
                    continue;
                }

                if (root.TryGetProperty("method", out var methodProp))
                {
                    var method = methodProp.GetString();
                    var p = root.TryGetProperty("params", out var pp) ? pp : default;
                    HandleEvent(method, p);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Debug($"CDP spojení bylo ukončeno: {ex.Message}");
        }
        finally
        {
            foreach (var kv in _pendingCommands)
            {
                if (_pendingCommands.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(new InvalidOperationException("Spojení s Microsoft Edge bylo ukončeno."));
            }
            lock (_navLock)
            {
                _activeNavigationTcs?.TrySetResult(false);
                _activeNavigationTcs = null;
            }
        }
    }

    private void HandleEvent(string? method, JsonElement p)
    {
        if (string.IsNullOrEmpty(method)) return;

        switch (method)
        {
            case "Page.frameNavigated":
                if (p.TryGetProperty("frame", out var frame))
                {
                    bool isMain = !frame.TryGetProperty("parentId", out var pid) || string.IsNullOrEmpty(pid.GetString());
                    if (isMain)
                    {
                        var newLoaderId = frame.TryGetProperty("loaderId", out var lp) ? lp.GetString() ?? "" : "";
                        if (frame.TryGetProperty("id", out var fid)) _mainFrameId = fid.GetString();
                        if (frame.TryGetProperty("url", out var urlProp))
                            Volatile.Write(ref _currentUrl, urlProp.GetString() ?? "");

                        lock (_navLock)
                        {
                            _mainLoaderId = newLoaderId;
                            if (_activeNavigationTcs != null && !string.IsNullOrEmpty(newLoaderId) &&
                                (newLoaderId == _navExpectedLoaderId || newLoaderId != _navPreLoaderId))
                            {
                                _navCommitted = true;
                            }
                        }
                    }
                }
                break;

            case "Page.navigatedWithinDocument":
                if (p.TryGetProperty("frameId", out var spaFid) &&
                    (string.IsNullOrEmpty(_mainFrameId) || spaFid.GetString() == _mainFrameId) &&
                    p.TryGetProperty("url", out var spaUrl))
                {
                    Volatile.Write(ref _currentUrl, spaUrl.GetString() ?? "");
                }
                break;

            case "Page.loadEventFired":
                lock (_navLock)
                {
                    // Ignorovat opožděný loadEventFired z předchozí stránky před commitnutím nové navigace
                    if (_navCommitted)
                        _activeNavigationTcs?.TrySetResult(true);
                }
                break;

            case "Browser.downloadWillBegin":
                {
                    var guid = p.TryGetProperty("guid", out var g) ? g.GetString() ?? "" : "";
                    var url = p.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                    var suggested = p.TryGetProperty("suggestedFilename", out var fn) ? fn.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(guid))
                        DownloadWillBegin?.Invoke(new CdpDownloadBeginInfo(guid, url, suggested));
                }
                break;

            case "Browser.downloadProgress":
                {
                    var guid = p.TryGetProperty("guid", out var g) ? g.GetString() ?? "" : "";
                    var state = p.TryGetProperty("state", out var s) ? s.GetString() ?? "" : "";
                    var received = p.TryGetProperty("receivedBytes", out var rb) ? rb.GetDouble() : 0;
                    var total = p.TryGetProperty("totalBytes", out var tb) ? tb.GetDouble() : 0;
                    if (!string.IsNullOrEmpty(guid))
                        DownloadProgress?.Invoke(new CdpDownloadProgressInfo(guid, state, received, total));
                }
                break;
        }
    }

    private static int FindFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// Vypne v profilu Edge automatické vyskakovací okno „Stažené soubory“ (odpovídá volbě
    /// edge://settings/downloads -> „Zobrazit nabídku stažených souborů po zahájení stahování“).
    /// Ostatní klíče v souboru Preferences zůstanou zachovány.
    /// </summary>
    public static void EnsureEdgeDownloadPopupDisabled(string profileFolder)
    {
        try
        {
            var defaultDir = Path.Combine(profileFolder, "Default");
            Directory.CreateDirectory(defaultDir);
            var prefsPath = Path.Combine(defaultDir, "Preferences");

            JsonObject root;
            if (File.Exists(prefsPath))
            {
                var existing = File.ReadAllText(prefsPath, Encoding.UTF8);
                root = JsonNode.Parse(existing) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            if (root["browser"] is not JsonObject browserObj)
            {
                browserObj = new JsonObject();
                root["browser"] = browserObj;
            }

            var current = browserObj["show_hub_popup_on_download_start"];
            if (current != null && current.GetValueKind() == JsonValueKind.False)
                return;

            browserObj["show_hub_popup_on_download_start"] = false;
            var tempPath = prefsPath + ".tmp";
            File.WriteAllText(tempPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), new UTF8Encoding(false));
            File.Move(tempPath, prefsPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Logger.Debug($"Nelze upravit Preferences Edge pro vypnutí okna stažených souborů: {ex.Message}");
        }
    }

    private static async Task<string> WaitForPageWebSocketUrlAsync(Process edgeProcess, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (edgeProcess.HasExited)
            {
                throw new InvalidOperationException(
                    $"Microsoft Edge skončil dříve, než otevřel ladicí port {port} (profil pravděpodobně drží jiné otevřené okno Edge – zavřete ho a zkuste to znovu).");
            }
            try
            {
                var json = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct);
                using var doc = JsonDocument.Parse(json);
                foreach (var target in doc.RootElement.EnumerateArray())
                {
                    var type = target.TryGetProperty("type", out var t) ? t.GetString() : "";
                    var wsUrl = target.TryGetProperty("webSocketDebuggerUrl", out var ws) ? ws.GetString() : "";
                    if (type == "page" && !string.IsNullOrWhiteSpace(wsUrl))
                        return wsUrl;
                }
            }
            catch { }

            await Task.Delay(150, ct);
        }

        throw new TimeoutException($"Nepodařilo se připojit k ladicímu portu Microsoft Edge (port {port}).");
    }

    private async Task HideProcessWindowsFromTaskbarAsync(Process process)
    {
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            bool foundAny = false;
            while (!process.HasExited && !_diagnosticVisible && DateTime.UtcNow < deadline)
            {
                var hwnds = FindTopLevelWindowsForProcess(process.Id);
                foreach (var hwnd in hwnds)
                {
                    var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                    if ((exStyle & WS_EX_TOOLWINDOW) == 0 || (exStyle & WS_EX_APPWINDOW) != 0)
                    {
                        exStyle = (exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~WS_EX_APPWINDOW;
                        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
                        SetWindowPos(hwnd, IntPtr.Zero, -32000, -32000, 1280, 900,
                            SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
                    }
                    foundAny = true;
                }

                await Task.Delay(foundAny ? 250 : 50);
            }
        }
        catch { }
    }

    private static List<IntPtr> FindTopLevelWindowsForProcess(int pid)
    {
        var result = new List<IntPtr>();
        var sb = new StringBuilder(64);
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint wPid);
            if (wPid == pid && IsWindowVisible(hwnd))
            {
                sb.Clear();
                GetClassName(hwnd, sb, sb.Capacity);
                if (sb.ToString() == "Chrome_WidgetWin_1")
                    result.Add(hwnd);
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_APPWINDOW = 0x00040000L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int SW_RESTORE = 9;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
