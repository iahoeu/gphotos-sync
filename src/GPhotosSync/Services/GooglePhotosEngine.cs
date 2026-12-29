using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GPhotosSync.Data;

namespace GPhotosSync.Services;

public class DiscoveredMediaItem
{
    public string MediaKey { get; set; } = string.Empty;
    public string PhotoUrl { get; set; } = string.Empty;
    public string AriaLabel { get; set; } = string.Empty;
    public bool IsVideo { get; set; }
    public DateTime? EstimatedDate { get; set; }
    public bool DiscoveredFromRecentlyAdded { get; set; }

    /// <summary>
    /// Stáhnout bez ohledu na časový limit (např. fotky vrácené po zrušení hromadného mazání).
    /// </summary>
    public bool ForceDownload { get; set; }
}

/// <summary>
/// Výsledek pokusu o přesun do koše. NotAttempted = na koš se vůbec nekliklo (lze bezpečně opakovat);
/// NoTrashButton = detail fotky je načtený, ale Google Photos nenabízí tlačítko koše;
/// Unconfirmed = kliknuto, ale výsledek nejde ověřit (NEOPAKOVAT – mohlo by to znovu smazat fotku obnovenou z koše).
/// </summary>
public enum TrashOutcome
{
    Trashed,
    NotAttempted,
    Unconfirmed,
    NoTrashButton
}

public enum TimelineScanDecision
{
    Continue,
    KnownBoundaryReached,
    PossibleEnd
}

/// <summary>
/// Čistá (testovatelná) logika rozhodování při posouvání časové osy: kolik kroků zbývá, kdy je dosažena
/// vrstva již známých položek a kdy může jít o konec knihovny. Kroky potřebné k dosažení místa, kde skončil
/// minulý sken, se nepočítají do limitu dávky (mají vlastní strop).
/// </summary>
public sealed class TimelineScanProgress
{
    public const int DefaultMaxResumeSeekSteps = 600;

    private readonly int _maxScanSteps;
    private readonly int _maxResumeSeekSteps;
    private readonly bool _scanAllHistory;
    private readonly int _minStepsBeforeEarlyStop;
    private int _consecutiveStepsWithoutNewItems;
    private int _consecutiveStepsAllKnownOrOlder;

    public TimelineScanProgress(int maxScanSteps, bool scanAllHistory, bool hasResumeKey, int maxResumeSeekSteps = DefaultMaxResumeSeekSteps)
    {
        _maxScanSteps = Math.Max(1, maxScanSteps);
        _maxResumeSeekSteps = Math.Max(0, maxResumeSeekSteps);
        _scanAllHistory = scanAllHistory;
        _minStepsBeforeEarlyStop = scanAllHistory ? 10 : 3;
        PassedResumeKey = !hasResumeKey;
    }

    public bool PassedResumeKey { get; private set; }
    public int ScanSteps { get; private set; }
    public int TotalSteps { get; private set; }

    public bool CanContinue => ScanSteps < _maxScanSteps && TotalSteps < _maxScanSteps + _maxResumeSeekSteps;
    public bool ShouldScroll => CanContinue;
    public bool ShouldGiveUpWithoutConfirmedEnd => _consecutiveStepsWithoutNewItems >= 8;

    public void MarkResumeKeyReached() => PassedResumeKey = true;

    public TimelineScanDecision RecordStep(int newlyAddedItems, int newUnseenCandidates)
    {
        TotalSteps++;
        if (PassedResumeKey)
            ScanSteps++;

        if (newlyAddedItems == 0)
        {
            _consecutiveStepsWithoutNewItems++;
        }
        else
        {
            _consecutiveStepsWithoutNewItems = 0;
            if (!_scanAllHistory && PassedResumeKey && newUnseenCandidates == 0)
                _consecutiveStepsAllKnownOrOlder++;
            else
                _consecutiveStepsAllKnownOrOlder = 0;
        }

        if (!_scanAllHistory && PassedResumeKey && ScanSteps >= _minStepsBeforeEarlyStop && _consecutiveStepsAllKnownOrOlder >= 2)
            return TimelineScanDecision.KnownBoundaryReached;

        if (TotalSteps >= _minStepsBeforeEarlyStop && _consecutiveStepsWithoutNewItems >= 4)
            return TimelineScanDecision.PossibleEnd;

        return TimelineScanDecision.Continue;
    }
}

public class TimelineScanResult
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public List<DiscoveredMediaItem> Items { get; set; } = [];
    public bool ReachedTargetBoundary { get; set; } = false;
    public string? LastScannedMediaKey { get; set; }
    public DateTime? OldestScannedDate { get; set; }

    /// <summary>
    /// Místo, kde skončil minulý sken, nebylo v limitu posunu dosaženo -> hlubší část knihovny se nekontroluje.
    /// </summary>
    public bool ResumeKeyNotReached { get; set; }
}

public class AccountCheckResult
{
    public bool IsLoggedIn { get; set; }
    public bool IsAccountVerifiedForDelete { get; set; }
    public bool IsNavigationError { get; set; }
    public bool WasSilentlyRefreshed { get; set; }
    public string? DetectedEmail { get; set; }
    public string? ErrorMessage { get; set; }
    public string? DeleteBlockedReason { get; set; }
}

public class DownloadResult
{
    public bool Success { get; set; }
    public bool SkippedVideo { get; set; }
    public string LocalFileName { get; set; } = string.Empty;
    /// <summary>Název souboru, jak ho poslal Google (před případným doplněním _1, _2…).</summary>
    public string OriginalFileName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string FileHash { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public DateTime? TakenAt { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Skrytý WinForms host používaný pouze jako ISynchronizeInvoke pro bezpečné doručování událostí
/// FileSystemWatcher a časovačů na UI vlákno (bez okna a bez WebView2).
/// </summary>
internal sealed class UiSyncHostForm : Form
{
    public UiSyncHostForm()
    {
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        Size = new Size(1, 1);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        Opacity = 0;
    }

    protected override bool ShowWithoutActivation => true;
}

public class GooglePhotosEngine : IDisposable
{
    public const string PhotosHomeUrl = "https://photos.google.com/";
    public const string SilentServiceLoginUrl = "https://accounts.google.com/ServiceLogin?service=lh2&passive=true&continue=https%3A%2F%2Fphotos.google.com%2F";
    private static readonly TimeSpan SilentKeepAliveInterval = TimeSpan.FromHours(6);

    private readonly UiSyncHostForm _hostForm;
    private readonly ExtensionBridgeBrowser _browser;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private bool _isKnownLoggedIn;
    private string? _lastVerifiedEmail;
    private string? _manuallyConfirmedSessionEmail;
    private DateTime _lastSilentKeepAliveUtc = DateTime.MinValue;
    private string _lastSilentRefreshFailure = "";
    private bool _loginCookiesLogged;
    private bool _logoutDiagnosticsLogged;

    public string? LastVerifiedEmail => _lastVerifiedEmail;

    /// <summary>
    /// Bod 8 (Doplněk): Uloží ruční potvrzení e-mailu účtu Google uživatelem pro aktuální přihlášenou relaci,
    /// pokud Google Photos e-mail v DOMu přímo nevystavuje. Při odhlášení nebo změně relace se automaticky ruší.
    /// </summary>
    public void ConfirmCurrentSessionAccountEmail(string confirmedEmail)
    {
        if (!string.IsNullOrWhiteSpace(confirmedEmail))
        {
            _manuallyConfirmedSessionEmail = confirmedEmail.Trim();
            _lastVerifiedEmail = _manuallyConfirmedSessionEmail;
        }
    }

    public void ClearConfirmedSessionAccountEmail()
    {
        _manuallyConfirmedSessionEmail = null;
        Interlocked.Increment(ref _accountSessionVersion);
    }

    /// <summary>
    /// Zvyšuje se pokaždé, když mohl uživatel v prohlížeči změnit účet (přihlašovací okno, zobrazený prohlížeč).
    /// Rozběhnutá dávka mazání se při změně zastaví.
    /// </summary>
    public int AccountSessionVersion => Volatile.Read(ref _accountSessionVersion);
    private int _accountSessionVersion;

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".avi", ".mkv", ".3gp", ".webm", ".mts", ".m2ts"
    };

    private static readonly Dictionary<string, int> CzechMonths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["leden"] = 1, ["ledna"] = 1, ["led"] = 1, ["jan"] = 1, ["january"] = 1,
        ["únor"] = 2, ["února"] = 2, ["unor"] = 2, ["unora"] = 2, ["úno"] = 2, ["feb"] = 2, ["february"] = 2,
        ["březen"] = 3, ["března"] = 3, ["brezen"] = 3, ["brezna"] = 3, ["bře"] = 3, ["mar"] = 3, ["march"] = 3,
        ["duben"] = 4, ["dubna"] = 4, ["dub"] = 4, ["apr"] = 4, ["april"] = 4,
        ["květen"] = 5, ["května"] = 5, ["kveten"] = 5, ["kvetna"] = 5, ["kvě"] = 5, ["may"] = 5,
        ["červen"] = 6, ["června"] = 6, ["cerven"] = 6, ["cervna"] = 6, ["čvn"] = 6, ["jun"] = 6, ["june"] = 6,
        ["červenec"] = 7, ["července"] = 7, ["cervenec"] = 7, ["cervence"] = 7, ["čvc"] = 7, ["jul"] = 7, ["july"] = 7,
        ["srpen"] = 8, ["srpna"] = 8, ["srp"] = 8, ["aug"] = 8, ["august"] = 8,
        ["září"] = 9, ["zari"] = 9, ["zář"] = 9, ["sep"] = 9, ["sept"] = 9, ["september"] = 9,
        ["říjen"] = 10, ["října"] = 10, ["rijen"] = 10, ["rijna"] = 10, ["říj"] = 10, ["oct"] = 10, ["october"] = 10,
        ["listopad"] = 11, ["listopadu"] = 11, ["lis"] = 11, ["nov"] = 11, ["november"] = 11,
        ["prosinec"] = 12, ["prosince"] = 12, ["pro"] = 12, ["dec"] = 12, ["december"] = 12
    };

    public bool IsKnownLoggedIn
    {
        get => _isKnownLoggedIn;
        set => _isKnownLoggedIn = value;
    }

    /// <summary>
    /// P3-16: Synchronizační objekt UI vlákna pro FileSystemWatcher a časovače.
    /// </summary>
    public ISynchronizeInvoke UiSyncObject => _hostForm;

    public void InvokeOnUiThread(Action action)
    {
        if (_hostForm.IsDisposed) return;
        if (_hostForm.InvokeRequired)
        {
            try { _hostForm.BeginInvoke(action); } catch { }
        }
        else
        {
            action();
        }
    }

    public GooglePhotosEngine()
    {
        _hostForm = new UiSyncHostForm();
        var _ = _hostForm.Handle;
        _browser = new ExtensionBridgeBrowser(AppConfig.TempDownloadsFolder);
        _browser.StartServer();
    }

    public void ShowDiagnosticBrowserWindow()
    {
        _manuallyConfirmedSessionEmail = null;
        Interlocked.Increment(ref _accountSessionVersion);
        try
        {
            ExtensionBridgeBrowser.OpenDefaultBrowser(PhotosHomeUrl);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Nelze otevřít výchozí prohlížeč: {ex.Message}");
        }
    }

    /// <summary>
    /// Čistě ukončí Edge běžící na pozadí, aby se uvolnil zámek profilu pro normální přihlašovací okno Edge.
    /// </summary>
    public async Task PrepareForInteractiveLoginAsync()
    {
        await _operationLock.WaitAsync();
        try
        {
            await _browser.ShutdownAsync();
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public void OpenDefaultBrowserForLogin(string loginUrl)
    {
        ExtensionBridgeBrowser.OpenDefaultBrowser(loginUrl);
    }

    public bool IsExtensionConnected => _browser.IsConnected;

    public async Task EnsureInitializedAsync()
    {
        await _browser.EnsureConnectedAsync();
    }

    public async Task<bool> CheckLoggedInAsync(string? expectedEmail = null)
    {
        var res = await CheckLoginAndAccountAsync(expectedEmail);
        return res.IsLoggedIn;
    }

    /// <summary>
    /// P1-8 & Bod 8 (Doplněk): Přísná kontrola přihlášení a shody Google účtu s automatickou tichou obnovou relace.
    /// - Dílčí relace na photos.google.com (cookie OSID) vyprší zhruba po 7 dnech, i když hlavní přihlášení
    ///   na accounts.google.com stále platí. Pokud je stránka přesměrována na /about nebo vyžaduje přihlášení,
    ///   aplikace nejprve provede tichý průchod přes accounts.google.com (ServiceLogin?passive=true), který
    ///   relaci bez zásahu uživatele obnoví.
    /// - Mazání (IsAccountVerifiedForDelete) je povolené VÝHRADNĚ tehdy, když je vyplněn ExpectedGoogleAccountEmail
    ///   a podařilo se jej ověřit ze stránky (nebo jej uživatel pro tuto aktivní relaci výslovně potvrdil).
    /// </summary>
    public async Task<AccountCheckResult> CheckLoginAndAccountAsync(string? expectedEmail = null)
    {
        await _operationLock.WaitAsync();
        try
        {
            await EnsureInitializedAsync();

            // Pravidelné tiché oživení relace (každých 6 hodin), aby nevypršely rotační cookies (*PSIDTS, OSID)
            if (_isKnownLoggedIn && DateTime.UtcNow - _lastSilentKeepAliveUtc >= SilentKeepAliveInterval)
            {
                Logger.Debug("Provádím preventivní tiché oživení přihlašovací relace Google...");
                await NavigateAndWaitForDomAsync(SilentServiceLoginUrl, 12000);
                _lastSilentKeepAliveUtc = DateTime.UtcNow;
            }

            var currentUrl = _browser.CurrentUrl;
            if (!currentUrl.StartsWith(PhotosHomeUrl, StringComparison.OrdinalIgnoreCase) || IsLoginOrMarketingUrl(currentUrl))
            {
                bool navOk = await NavigateAndWaitForDomAsync(PhotosHomeUrl, 12000);
                if (!navOk)
                {
                    _isKnownLoggedIn = false;
                    // Při chybě sítě/navigace nemazat _manuallyConfirmedSessionEmail (nejde o odhlášení účtu)
                    return new AccountCheckResult
                    {
                        IsLoggedIn = false,
                        IsAccountVerifiedForDelete = false,
                        IsNavigationError = true,
                        ErrorMessage = "Nepodařilo se načíst stránku Google Photos (navigace selhala nebo vypršel časový limit)."
                    };
                }
            }
            else
            {
                bool navOk = await NavigateAndWaitForDomAsync(PhotosHomeUrl, 12000);
                if (!navOk)
                {
                    _isKnownLoggedIn = false;
                    return new AccountCheckResult
                    {
                        IsLoggedIn = false,
                        IsAccountVerifiedForDelete = false,
                        IsNavigationError = true,
                        ErrorMessage = "Nepodařilo se načíst stránku Google Photos (navigace selhala nebo vypršel časový limit)."
                    };
                }
            }

            var initialProbe = await ProbePhotosLoginWithWaitAsync(expectedEmail, maxAttempts: 6);
            if (initialProbe.IsLoggedIn || initialProbe.IsAccountMismatch)
            {
                if (initialProbe.IsLoggedIn && _lastSilentKeepAliveUtc == DateTime.MinValue)
                {
                    _lastSilentKeepAliveUtc = DateTime.UtcNow;
                }
                if (initialProbe.IsLoggedIn) await LogLoginCookiesOnceAsync();
                return initialProbe.Result;
            }

            // Dílčí relace na photos.google.com vypršela (např. po 7 dnech přesměrování na /about) ->
            // zkusit tiché obnovení přes hlavní relaci accounts.google.com (ServiceLogin?passive=true)
            bool refreshed = await TrySilentSessionRefreshCoreAsync(expectedEmail);
            if (refreshed)
            {
                var afterRefreshProbe = await ProbePhotosLoginWithWaitAsync(expectedEmail, maxAttempts: 6);
                if (afterRefreshProbe.IsLoggedIn || afterRefreshProbe.IsAccountMismatch)
                {
                    if (afterRefreshProbe.IsLoggedIn)
                    {
                        _lastSilentKeepAliveUtc = DateTime.UtcNow;
                        afterRefreshProbe.Result.WasSilentlyRefreshed = true;
                        Logger.Info("Přihlašovací relace Google Photos byla automaticky tiše obnovena přes účet Google.");
                        await LogLoginCookiesOnceAsync();
                    }
                    return afterRefreshProbe.Result;
                }
            }

            if (!_logoutDiagnosticsLogged)
            {
                _logoutDiagnosticsLogged = true;
                _loginCookiesLogged = false;
                var reason = refreshed
                    ? "tichá obnova doběhla, ale stránka Google Photos se stále hlásí jako nepřihlášená"
                    : _lastSilentRefreshFailure;
                Logger.Warn($"Diagnostika odhlášení: tichá obnova relace neuspěla ({reason}); URL: {StripUrlQuery(_browser.CurrentUrl)}; cookies: {await GetAuthCookieSummaryAsync()}");
            }

            _isKnownLoggedIn = false;
            _manuallyConfirmedSessionEmail = null;
            return new AccountCheckResult
            {
                IsLoggedIn = false,
                IsAccountVerifiedForDelete = false,
                ErrorMessage = "Uživatel není přihlášen ke Google Photos."
            };
        }
        catch (Exception ex)
        {
            Logger.Warn($"Kontrola přihlášení selhala: {ex.Message}");
            _isKnownLoggedIn = false;
            return new AccountCheckResult
            {
                IsLoggedIn = false,
                IsAccountVerifiedForDelete = false,
                IsNavigationError = true,
                ErrorMessage = $"Chyba při ověřování přihlášení: {ex.Message}"
            };
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>
    /// Jednou po každém (znovu)přihlášení zapíše do protokolu platnost přihlašovacích cookies Google,
    /// aby šlo dohledat, která z nich stojí za pravidelným odhlášením.
    /// </summary>
    private async Task LogLoginCookiesOnceAsync()
    {
        _logoutDiagnosticsLogged = false;
        if (_loginCookiesLogged) return;
        _loginCookiesLogged = true;
        Logger.Info($"Přihlášení ke Google Photos ověřeno; platnost cookies: {await GetAuthCookieSummaryAsync()}");
    }

    private async Task<string> GetAuthCookieSummaryAsync()
    {
        try
        {
            var all = (await _browser.GetCookiesAsync("https://accounts.google.com/", PhotosHomeUrl))
                .Select(c => (c.Name, c.Domain, c.Expires, c.IsSession))
                .ToList();
            return FormatCookieExpirySummary(all);
        }
        catch (Exception ex)
        {
            return $"nelze načíst ({ex.Message})";
        }
    }

    /// <summary>
    /// Přehled cookies (jen název, doména a konec platnosti, nikdy hodnota), seřazený od nejdříve končící.
    /// </summary>
    public static string FormatCookieExpirySummary(IEnumerable<(string Name, string Domain, DateTime Expires, bool IsSession)> cookies)
    {
        var parts = cookies
            .GroupBy(c => (c.Name, c.Domain))
            .Select(g => g.First())
            .OrderBy(c => c.IsSession ? DateTime.MinValue : c.Expires)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => $"{c.Name}@{c.Domain}={(c.IsSession ? "relace" : c.Expires.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))}")
            .ToList();
        return parts.Count == 0 ? "žádné" : string.Join(", ", parts);
    }

    public static string StripUrlQuery(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        int i = url.IndexOfAny(new[] { '?', '#' });
        return i < 0 ? url : url[..i];
    }

    private async Task<(bool IsLoggedIn, bool IsAccountMismatch, AccountCheckResult Result)> ProbePhotosLoginWithWaitAsync(
        string? expectedEmail,
        int maxAttempts)
    {
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            await Task.Delay(700);
            var url = _browser.CurrentUrl;

            if (IsLoginOrMarketingUrl(url))
            {
                // Pokud prohlížeč zrovna prochází přes accounts.google.com během automatického přesměrování,
                // neukončovat kontrolu v prvním kroku a počkat na dokončení přesměrování.
                if (ShouldKeepWaitingForAuthRedirect(url, attempt, maxRedirectWaitAttempts: 4))
                {
                    continue;
                }

                break;
            }

            var (isLogged, hasExplicitSignInBtn, email) = await EvaluatePhotosDomLoginStateAsync();
            if (hasExplicitSignInBtn && !isLogged)
            {
                break;
            }

            if (isLogged)
            {
                var cleanExpected = expectedEmail?.Trim() ?? "";

                if (!string.IsNullOrWhiteSpace(email))
                {
                    _lastVerifiedEmail = email;

                    if (!string.IsNullOrWhiteSpace(cleanExpected) &&
                        !string.Equals(
                            SyncEngine.NormalizeGoogleEmail(cleanExpected),
                            SyncEngine.NormalizeGoogleEmail(email),
                            StringComparison.Ordinal))
                    {
                        _isKnownLoggedIn = false;
                        _manuallyConfirmedSessionEmail = null;
                        var mismatchMsg = $"Přihlášený účet Google ({email}) neodpovídá dříve nastavenému účtu ({cleanExpected}). Synchronizace a mazání byly zastaveny.";
                        Logger.Error(mismatchMsg);
                        return (false, true, new AccountCheckResult
                        {
                            IsLoggedIn = false,
                            IsAccountVerifiedForDelete = false,
                            DetectedEmail = email,
                            ErrorMessage = mismatchMsg
                        });
                    }

                    _isKnownLoggedIn = true;
                    bool verifiedForDelete = !string.IsNullOrWhiteSpace(cleanExpected) &&
                                             string.Equals(
                                                 SyncEngine.NormalizeGoogleEmail(cleanExpected),
                                                 SyncEngine.NormalizeGoogleEmail(email),
                                                 StringComparison.Ordinal);

                    return (true, false, new AccountCheckResult
                    {
                        IsLoggedIn = true,
                        IsAccountVerifiedForDelete = verifiedForDelete,
                        DetectedEmail = email,
                        DeleteBlockedReason = verifiedForDelete ? null : "E-mail účtu Google zatím nebyl uložen v konfiguraci."
                    });
                }

                // E-mail se ze stránky nepodařilo vyčíst (Bod 8 + Doplněk):
                _isKnownLoggedIn = true;

                bool isManuallyConfirmedForExpected =
                    !string.IsNullOrWhiteSpace(cleanExpected) &&
                    !string.IsNullOrWhiteSpace(_manuallyConfirmedSessionEmail) &&
                    string.Equals(
                        SyncEngine.NormalizeGoogleEmail(cleanExpected),
                        SyncEngine.NormalizeGoogleEmail(_manuallyConfirmedSessionEmail),
                        StringComparison.Ordinal);

                return (true, false, new AccountCheckResult
                {
                    IsLoggedIn = true,
                    IsAccountVerifiedForDelete = isManuallyConfirmedForExpected,
                    DetectedEmail = isManuallyConfirmedForExpected ? cleanExpected : null,
                    DeleteBlockedReason = isManuallyConfirmedForExpected
                        ? null
                        : string.IsNullOrWhiteSpace(cleanExpected)
                            ? "Mazání v cloudu je vypnuté: není nastaven a potvrzen e-mail účtu Google (potvrďte účet v menu u ikony v liště)."
                            : $"Mazání v cloudu je pozastaveno: ze stránky Google Photos se nepodařilo automaticky ověřit e-mail účtu '{cleanExpected}'. Potvrďte účet v menu u ikony v liště."
                });
            }
        }

        return (false, false, new AccountCheckResult
        {
            IsLoggedIn = false,
            IsAccountVerifiedForDelete = false,
            ErrorMessage = "Uživatel není přihlášen ke Google Photos."
        });
    }

    private async Task<(bool IsLoggedIn, bool HasExplicitSignInBtn, string Email)> EvaluatePhotosDomLoginStateAsync()
    {
        var el = await _browser.CallActionAsync("probeLogin");
        if (el.ValueKind == JsonValueKind.Object)
        {
            bool isLogged = el.TryGetProperty("loggedIn", out var lp) && lp.GetBoolean();
            bool hasSignInBtn = el.TryGetProperty("hasSignInBtn", out var sb) && sb.GetBoolean();
            string email = el.TryGetProperty("email", out var em) ? (em.GetString() ?? "").Trim() : "";
            return (isLogged, hasSignInBtn, email);
        }

        return (false, false, string.Empty);
    }

    /// <summary>
    /// Pokusí se tiše obnovit relaci Google Photos přes hlavní relaci účtu Google (accounts.google.com).
    /// Pokud Google zobrazí rozcestník AccountChooser s již přihlášeným účtem (bez pole pro heslo),
    /// automaticky vybere odpovídající přihlášený účet.
    /// </summary>
    private async Task<bool> TrySilentSessionRefreshCoreAsync(string? expectedEmail, CancellationToken ct = default)
    {
        try
        {
            Logger.Debug("Zkouším tichou obnovu relace Google Photos přes accounts.google.com (ServiceLogin passive=true)...");
            await NavigateAndWaitForDomAsync(SilentServiceLoginUrl, 12000);

            bool accountTileClicked = false;
            var normalizedExpected = SyncEngine.NormalizeGoogleEmail(expectedEmail);

            for (int step = 0; step < 10; step++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(750, ct);

                var url = _browser.CurrentUrl;
                if (url.StartsWith(PhotosHomeUrl, StringComparison.OrdinalIgnoreCase) && !IsLoginOrMarketingUrl(url))
                {
                    return true;
                }

                if (IsGoogleAccountAuthRedirectUrl(url))
                {
                    var chooserEl = await _browser.CallActionAsync("chooserDetect");
                    if (chooserEl.ValueKind == JsonValueKind.Object)
                    {
                        var state = chooserEl.TryGetProperty("state", out var sp) ? sp.GetString() ?? "" : "";
                        if (state is "REQUIRES_PASSWORD" or "REQUIRES_IDENTIFIER")
                        {
                            Logger.Debug($"Tichá obnova relace vyžaduje ruční přihlášení uživatele ({state}).");
                            _lastSilentRefreshFailure = $"Google vyžaduje ruční přihlášení ({state})";
                            return false;
                        }

                        if (!accountTileClicked &&
                            state == "ACCOUNT_CHOOSER" &&
                            chooserEl.TryGetProperty("accounts", out var accountsElem) &&
                            accountsElem.ValueKind == JsonValueKind.Array)
                        {
                            var candidates = new List<(string Email, string Text)>();
                            foreach (var acc in accountsElem.EnumerateArray())
                            {
                                var em = acc.TryGetProperty("email", out var ep) ? ep.GetString() ?? "" : "";
                                var tx = acc.TryGetProperty("text", out var tp) ? tp.GetString() ?? "" : "";
                                if (!string.IsNullOrWhiteSpace(em))
                                {
                                    candidates.Add((em, tx));
                                }
                            }

                            var targetEmail = SelectSignedInAccountFromChooser(candidates, expectedEmail);
                            if (!string.IsNullOrWhiteSpace(targetEmail))
                            {
                                accountTileClicked = true;
                                await _browser.CallActionAsync("chooserClick", new { email = targetEmail });
                                Logger.Debug($"V rozcestníku účtů Google automaticky vybrán přihlášený účet '{targetEmail}'.");
                            }
                            else
                            {
                                _lastSilentRefreshFailure = $"v rozcestníku účtů Google není použitelný přihlášený účet ({string.Join("; ", candidates.Select(c => c.Text))})";
                                return false;
                            }
                        }
                    }
                    continue;
                }

                if (url.Contains("/about", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("workspace.google.com", StringComparison.OrdinalIgnoreCase))
                {
                    // Přesměrováno na marketingovou stránku Google Photos -> hlavní relace na accounts.google.com není aktivní
                    _lastSilentRefreshFailure = "Google přesměroval na úvodní stránku pro nepřihlášené (hlavní relace účtu Google není aktivní)";
                    return false;
                }
            }

            var finalUrl = _browser.CurrentUrl;
            if (!finalUrl.StartsWith(PhotosHomeUrl, StringComparison.OrdinalIgnoreCase) || IsLoginOrMarketingUrl(finalUrl))
            {
                bool navBackOk = await NavigateAndWaitForDomAsync(PhotosHomeUrl, 12000);
                if (!navBackOk)
                {
                    _lastSilentRefreshFailure = "návrat na Google Photos selhal (navigace)";
                    return false;
                }
                finalUrl = _browser.CurrentUrl;
            }

            _lastSilentRefreshFailure = $"přesměrování skončilo na {StripUrlQuery(finalUrl)}";
            return finalUrl.StartsWith(PhotosHomeUrl, StringComparison.OrdinalIgnoreCase) && !IsLoginOrMarketingUrl(finalUrl);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Debug($"Tichá obnova relace se nezdařila: {ex.Message}");
            _lastSilentRefreshFailure = $"chyba: {ex.Message}";
            return false;
        }
    }

    public static bool IsGoogleAccountAuthRedirectUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return url.StartsWith("https://accounts.google.com", StringComparison.OrdinalIgnoreCase) ||
               url.StartsWith("https://accounts.youtube.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldKeepWaitingForAuthRedirect(string? url, int attemptIndex, int maxRedirectWaitAttempts = 4)
    {
        if (attemptIndex < 0 || attemptIndex >= maxRedirectWaitAttempts)
            return false;

        return IsGoogleAccountAuthRedirectUrl(url);
    }

    public static bool IsSignedOutAccountTileText(string? tileText)
    {
        if (string.IsNullOrWhiteSpace(tileText))
            return false;

        return Regex.IsMatch(
            tileText,
            @"\b(Odhlášeno|Odhlášen|Signed\s+out|Session\s+expired|Relace\s+vypršela|Ověřte\s+svou\s+totožnost|Verify\s+it's\s+you|Verify\s+it\u2019s\s+you)\b",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Čistá testovatelná logika výběru přihlášeného účtu v Google AccountChooseru:
    /// - Nikdy nevybere účet označený jako „Odhlášeno“ / „Signed out“.
    /// - Pokud je zadán expectedEmail, vybere výhradně účet, který mu po normalizaci odpovídá.
    /// - Pokud expectedEmail není zadán, vybere účet pouze tehdy, když je v seznamu právě jeden přihlášený účet.
    /// </summary>
    public static string? SelectSignedInAccountFromChooser(
        IReadOnlyList<(string Email, string TileText)> candidates,
        string? expectedEmail)
    {
        if (candidates == null || candidates.Count == 0)
            return null;

        var signedIn = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.Email) && !IsSignedOutAccountTileText(c.TileText))
            .ToList();

        if (signedIn.Count == 0)
            return null;

        var normExpected = SyncEngine.NormalizeGoogleEmail(expectedEmail);
        if (!string.IsNullOrWhiteSpace(normExpected))
        {
            var match = signedIn.FirstOrDefault(c =>
                string.Equals(SyncEngine.NormalizeGoogleEmail(c.Email), normExpected, StringComparison.Ordinal));
            return string.IsNullOrWhiteSpace(match.Email) ? null : match.Email;
        }

        return signedIn.Count == 1 ? signedIn[0].Email : null;
    }

    public static bool IsLoginOrMarketingUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return true;
        return url.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("/about", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("/signin", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("/ServiceLogin", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("workspace.google.com", StringComparison.OrdinalIgnoreCase) ||
               !url.StartsWith("https://photos.google.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Bod 10b (Doplněk): Skenuje pohled „Nedávno přidané“ (https://photos.google.com/search/_tra_),
    /// který řadí položky podle data nahrání do Google Photos (nikoliv podle EXIF data pořízení),
    /// takže spolehlivě zachytí i nově nahrané fotky se starým datem pořízení.
    /// </summary>
    public async Task<TimelineScanResult> ScanRecentlyAddedAsync(
        Func<string, bool> isAlreadyKnownMediaKey,
        int maxScrollStepsLimit = 15,
        CancellationToken ct = default)
    {
        await _operationLock.WaitAsync(ct);
        try
        {
            await EnsureInitializedAsync();
            const string recentlyAddedUrl = "https://photos.google.com/search/_tra_";
            Logger.Debug($"Kontroluji pohled 'Nedávno přidané' ({recentlyAddedUrl})...");

            bool navOk = await NavigateAndWaitForDomAsync(recentlyAddedUrl, 15000);
            if (!navOk)
            {
                return new TimelineScanResult
                {
                    Success = false,
                    ReachedTargetBoundary = false,
                    ErrorMessage = "Nepodařilo se načíst pohled 'Nedávno přidané' (_tra_)."
                };
            }

            var currentUrl = _browser.CurrentUrl;
            if (IsLoginOrMarketingUrl(currentUrl))
            {
                if (await TrySilentSessionRefreshCoreAsync(_lastVerifiedEmail, ct))
                {
                    await NavigateAndWaitForDomAsync(recentlyAddedUrl, 15000);
                    currentUrl = _browser.CurrentUrl;
                }
            }

            if (IsLoginOrMarketingUrl(currentUrl) ||
                !currentUrl.Contains("/search/", StringComparison.OrdinalIgnoreCase))
            {
                return new TimelineScanResult
                {
                    Success = false,
                    ReachedTargetBoundary = false,
                    ErrorMessage = $"Adresa pohledu 'Nedávno přidané' nebyla ověřena (aktuální URL: {currentUrl})."
                };
            }

            await WakeUpVirtualizedGridAsync();

            int domAnchorCount = await WaitForPhotoAnchorsAsync(maxWaitSteps: 10, ct);
            if (domAnchorCount == 0)
            {
                return new TimelineScanResult
                {
                    Success = false,
                    ReachedTargetBoundary = false,
                    ErrorMessage = "Pohled 'Nedávno přidané' (_tra_) neobsahuje žádné odkazy na fotky."
                };
            }

            var itemsById = new Dictionary<string, DiscoveredMediaItem>(StringComparer.Ordinal);
            int consecutiveStepsAllKnown = 0;
            int consecutiveStepsNoNew = 0;
            bool reachedBoundary = false;
            string? lastKey = null;

            for (int step = 0; step < maxScrollStepsLimit; step++)
            {
                ct.ThrowIfCancellationRequested();

                var extracted = await ExtractPhotoAnchorsFromDomAsync();
                int newlyAddedInStep = 0;
                int unseenInStep = 0;

                foreach (var (key, label, dateHint, isVid) in extracted)
                {
                    if (string.IsNullOrEmpty(key) || itemsById.ContainsKey(key))
                        continue;

                    var estimatedDate = ParseDateFromAriaLabel(label) ?? ParseDateFromAriaLabel(dateHint);
                    itemsById[key] = new DiscoveredMediaItem
                    {
                        MediaKey = key,
                        PhotoUrl = $"https://photos.google.com/photo/{key}",
                        AriaLabel = !string.IsNullOrWhiteSpace(label) ? label : dateHint,
                        IsVideo = isVid,
                        EstimatedDate = estimatedDate,
                        DiscoveredFromRecentlyAdded = true
                    };
                    lastKey = key;
                    newlyAddedInStep++;

                    if (!isAlreadyKnownMediaKey(key))
                    {
                        unseenInStep++;
                    }
                }

                if (newlyAddedInStep == 0)
                {
                    consecutiveStepsNoNew++;
                }
                else
                {
                    consecutiveStepsNoNew = 0;
                    if (unseenInStep == 0)
                        consecutiveStepsAllKnown++;
                    else
                        consecutiveStepsAllKnown = 0;
                }

                if (step + 1 >= 2 && consecutiveStepsAllKnown >= 2)
                {
                    reachedBoundary = true;
                    break;
                }

                if (step + 1 >= 3 && consecutiveStepsNoNew >= 4)
                {
                    reachedBoundary = await VerifyTrueEndOfTimelineAsync(ct);
                    break;
                }

                if (step < maxScrollStepsLimit - 1)
                {
                    await ScrollTimelineStepAsync(ct);
                }
            }

            return new TimelineScanResult
            {
                Success = true,
                Items = itemsById.Values.ToList(),
                ReachedTargetBoundary = reachedBoundary,
                LastScannedMediaKey = lastKey
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Skenování pohledu 'Nedávno přidané' selhalo: {ex.Message}");
            return new TimelineScanResult
            {
                Success = false,
                ReachedTargetBoundary = false,
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>
    /// P1-7, P1-9 & Bod 10: Skenuje časovou osu Google Photos, rozlišuje selhání skenu od prázdné knihovny,
    /// umí navázat na předchozí nedokončený sken (resumeAfterMediaKey) a konec knihovny ověřuje v DOMu.
    /// </summary>
    public async Task<TimelineScanResult> ScanTimelineAsync(
        Func<string, bool>? isAlreadyKnownMediaKey = null,
        DateTime? cutoffDate = null,
        bool scanAllHistory = false,
        int maxScrollStepsLimit = 60,
        string? resumeAfterMediaKey = null,
        CancellationToken ct = default)
    {
        await _operationLock.WaitAsync(ct);
        try
        {
            await EnsureInitializedAsync();
            var itemsById = new Dictionary<string, DiscoveredMediaItem>(StringComparer.Ordinal);

            Logger.Debug("Otevírám časovou osu Google Photos (https://photos.google.com/)...");
            bool navOk = await NavigateAndWaitForDomAsync("https://photos.google.com/", 18000);
            if (!navOk)
            {
                return new TimelineScanResult
                {
                    Success = false,
                    ReachedTargetBoundary = false,
                    ErrorMessage = "Nepodařilo se načíst časovou osu Google Photos (navigace selhala nebo vypršel čas)."
                };
            }

            var currentUrl = _browser.CurrentUrl;
            if (IsLoginOrMarketingUrl(currentUrl))
            {
                if (await TrySilentSessionRefreshCoreAsync(_lastVerifiedEmail, ct))
                {
                    await NavigateAndWaitForDomAsync(PhotosHomeUrl, 18000);
                    currentUrl = _browser.CurrentUrl;
                }
            }

            if (IsLoginOrMarketingUrl(currentUrl))
            {
                _isKnownLoggedIn = false;
                _manuallyConfirmedSessionEmail = null;
                return new TimelineScanResult
                {
                    Success = false,
                    ReachedTargetBoundary = false,
                    ErrorMessage = "Přihlášení ke Google Photos vypršelo."
                };
            }

            await WakeUpVirtualizedGridAsync();

            int domAnchorCount = await WaitForPhotoAnchorsAsync(maxWaitSteps: 15, ct);
            currentUrl = _browser.CurrentUrl;
            Logger.Debug($"Stránka Google Photos načtena ({currentUrl}), počáteční počet DOM odkazů: {domAnchorCount}.");

            if (domAnchorCount == 0)
            {
                // P1-7: Rozlišit prázdnou knihovnu od selhání načtení DOM
                var emptyEl = await _browser.CallActionAsync("checkEmptyLibrary");
                var emptyLibraryCheck = (emptyEl.ValueKind == JsonValueKind.True) ? "true" : "false";

                if (emptyLibraryCheck == "true")
                {
                    Logger.Info("Knihovna Google Photos je prázdná (ověřeno).");
                    return new TimelineScanResult
                    {
                        Success = true,
                        Items = [],
                        ReachedTargetBoundary = true
                    };
                }

                return new TimelineScanResult
                {
                    Success = false,
                    ReachedTargetBoundary = false,
                    ErrorMessage = "Časová osa Google Photos se nevykreslila (0 nalezených fotek a nejde o prázdnou knihovnu)."
                };
            }

            bool reachedBoundary = false;
            string? lastScannedKey = null;
            DateTime? oldestScannedDate = null;

            var progress = new TimelineScanProgress(maxScrollStepsLimit, scanAllHistory, hasResumeKey: !string.IsNullOrWhiteSpace(resumeAfterMediaKey));
            var maxResumeSeekDuration = TimeSpan.FromMinutes(5);
            var seekStopwatch = System.Diagnostics.Stopwatch.StartNew();

            while (progress.CanContinue)
            {
                // Posun k místu minulého skenu drží zámek prohlížeče (blokuje mazání i stahování) -> omezit i časem
                if (!progress.PassedResumeKey && seekStopwatch.Elapsed > maxResumeSeekDuration)
                    break;

                ct.ThrowIfCancellationRequested();

                var extracted = await ExtractPhotoAnchorsFromDomAsync();
                int newlyAddedInStep = 0;
                int newUnseenCandidateCountInStep = 0;

                foreach (var (key, label, dateHint, isVid) in extracted)
                {
                    if (string.IsNullOrEmpty(key))
                        continue;

                    if (!progress.PassedResumeKey && string.Equals(key, resumeAfterMediaKey, StringComparison.Ordinal))
                    {
                        progress.MarkResumeKeyReached();
                    }

                    if (itemsById.ContainsKey(key))
                        continue;

                    var estimatedDate = ParseDateFromAriaLabel(label) ?? ParseDateFromAriaLabel(dateHint);
                    if (estimatedDate.HasValue && (!oldestScannedDate.HasValue || estimatedDate.Value < oldestScannedDate.Value))
                    {
                        oldestScannedDate = estimatedDate.Value;
                    }

                    itemsById[key] = new DiscoveredMediaItem
                    {
                        MediaKey = key,
                        PhotoUrl = $"https://photos.google.com/photo/{key}",
                        AriaLabel = !string.IsNullOrWhiteSpace(label) ? label : dateHint,
                        IsVideo = isVid,
                        EstimatedDate = estimatedDate
                    };

                    lastScannedKey = key;
                    newlyAddedInStep++;

                    bool isAlreadyKnown = isAlreadyKnownMediaKey != null && isAlreadyKnownMediaKey(key);
                    bool isOlderThanCutoff = cutoffDate.HasValue &&
                                             estimatedDate.HasValue &&
                                             estimatedDate.Value.Date < cutoffDate.Value.Date;

                    if (!isAlreadyKnown && !isOlderThanCutoff)
                    {
                        newUnseenCandidateCountInStep++;
                    }
                }

                var decision = progress.RecordStep(newlyAddedInStep, newUnseenCandidateCountInStep);
                Logger.Debug($"Skenování časové osy (krok {progress.TotalSteps}{(progress.PassedResumeKey ? "" : ", posun k místu minulého skenu")}): doposud nalezeno {itemsById.Count} položek (+{newlyAddedInStep} v tomto kroku).");

                // P1-9: v běžném režimu (po překonání případného resume bodu) souvislá vrstva již známých/starších položek
                if (decision == TimelineScanDecision.KnownBoundaryReached)
                {
                    reachedBoundary = true;
                    break;
                }

                // Bod 10: nepřibývají položky -> ověřit skutečný konec knihovny v DOMu
                if (decision == TimelineScanDecision.PossibleEnd)
                {
                    if (await VerifyTrueEndOfTimelineAsync(ct))
                    {
                        reachedBoundary = true;
                        break;
                    }

                    if (progress.ShouldGiveUpWithoutConfirmedEnd)
                    {
                        Logger.Warn("Skenování časové osy se zastavilo bez potvrzení konce knihovny (síť nebo DOM stále načítá) – bude pokračovat v dalším cyklu.");
                        reachedBoundary = false;
                        break;
                    }
                }

                if (progress.ShouldScroll)
                {
                    await ScrollTimelineStepAsync(ct);
                }
            }

            if (!progress.PassedResumeKey && !reachedBoundary)
            {
                Logger.Warn("Místo, kde skončil minulý sken časové osy, se nepodařilo v limitu dosáhnout – další cyklus naváže od nejhlubší dosažené položky.");
            }

            if (itemsById.Count == 0)
            {
                return new TimelineScanResult
                {
                    Success = false,
                    ReachedTargetBoundary = false,
                    ErrorMessage = "Nepodařilo se přečíst žádné položky z časové osy Google Photos."
                };
            }

            return new TimelineScanResult
            {
                Success = true,
                Items = itemsById.Values.ToList(),
                ReachedTargetBoundary = reachedBoundary,
                LastScannedMediaKey = lastScannedKey,
                OldestScannedDate = oldestScannedDate,
                ResumeKeyNotReached = !progress.PassedResumeKey && !reachedBoundary
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Error($"Chyba při čtení časové osy Google Photos: {ex.Message}");
            return new TimelineScanResult
            {
                Success = false,
                ReachedTargetBoundary = false,
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task WakeUpVirtualizedGridAsync()
    {
        await _browser.CallActionAsync("wakeGrid");
    }

    private async Task<int> WaitForPhotoAnchorsAsync(int maxWaitSteps, CancellationToken ct)
    {
        int domAnchorCount = 0;
        for (int wait = 0; wait < maxWaitSteps; wait++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(600, ct);

            var countEl = await _browser.CallActionAsync("countAnchors");
            if (countEl.ValueKind == JsonValueKind.Number && countEl.TryGetInt32(out domAnchorCount) && domAnchorCount > 0)
            {
                break;
            }

            if (wait == 4 || wait == 8)
            {
                await _browser.CallActionAsync("nudgeScroll");
            }
        }
        return domAnchorCount;
    }

    private async Task<List<(string Key, string Label, string DateHint, bool IsVid)>> ExtractPhotoAnchorsFromDomAsync()
    {
        var list = new List<(string Key, string Label, string DateHint, bool IsVid)>();
        var arr = await _browser.CallActionAsync("extractAnchors");
        if (arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var elem in arr.EnumerateArray())
            {
                var key = elem.TryGetProperty("key", out var kp) ? kp.GetString() ?? "" : "";
                var label = elem.TryGetProperty("label", out var lp) ? lp.GetString() ?? "" : "";
                var dateHint = elem.TryGetProperty("dateHint", out var dh) ? dh.GetString() ?? "" : "";
                var isVid = elem.TryGetProperty("isVid", out var vp) && vp.GetBoolean();
                list.Add((key, label, dateHint, isVid));
            }
        }
        return list;
    }

    private async Task ScrollTimelineStepAsync(CancellationToken ct)
    {
        await _browser.CallActionAsync("scrollDown", ct: ct);
        await Task.Delay(1000, ct);
    }

    /// <summary>
    /// Bod 10: Ověří v DOMu, že jsme skutečně na konci knihovny (žádný aktivní načítací spinner,
    /// posuvník hlavního kontejneru dosáhl spodního okraje a po dalším pokusu o posun se scrollHeight nemění).
    /// </summary>
    private async Task<bool> VerifyTrueEndOfTimelineAsync(CancellationToken ct)
    {
        var currentUrl = _browser.CurrentUrl;
        if (IsLoginOrMarketingUrl(currentUrl))
            return false;

        var doc1 = await _browser.CallActionAsync("checkEndOfTimelineState", ct: ct);
        if (doc1.ValueKind != JsonValueKind.Object)
            return false;

        if ((doc1.TryGetProperty("hasActiveSpinner", out var hs1) && hs1.GetBoolean()) ||
            !(doc1.TryGetProperty("reachedBottom", out var rb1) && rb1.GetBoolean()))
        {
            return false;
        }

        long height1 = doc1.TryGetProperty("maxScrollHeight", out var mh1) ? mh1.GetInt64() : 0;
        string lastHref1 = doc1.TryGetProperty("lastHref", out var lh1) ? lh1.GetString() ?? "" : "";

        await ScrollTimelineStepAsync(ct);
        await Task.Delay(500, ct);

        var doc2 = await _browser.CallActionAsync("checkEndOfTimelineState", ct: ct);
        if (doc2.ValueKind != JsonValueKind.Object)
            return false;

        if ((doc2.TryGetProperty("hasActiveSpinner", out var hs2) && hs2.GetBoolean()) ||
            !(doc2.TryGetProperty("reachedBottom", out var rb2) && rb2.GetBoolean()))
        {
            return false;
        }

        long height2 = doc2.TryGetProperty("maxScrollHeight", out var mh2) ? mh2.GetInt64() : 0;
        string lastHref2 = doc2.TryGetProperty("lastHref", out var lh2) ? lh2.GetString() ?? "" : "";

        return height2 == height1 && string.Equals(lastHref1, lastHref2, StringComparison.Ordinal);
    }

    public async Task<DownloadResult> DownloadMediaAsync(
        DiscoveredMediaItem item,
        string targetFolder,
        bool allowVideos,
        CancellationToken ct = default)
    {
        await _operationLock.WaitAsync(ct);
        string? activeDownloadGuid = null;
        string? activeDownloadRawPath = null;
        try
        {
            await EnsureInitializedAsync();

            if (!Directory.Exists(targetFolder))
            {
                return new DownloadResult
                {
                    Success = false,
                    ErrorMessage = $"Cílová složka '{targetFolder}' neexistuje."
                };
            }

            Directory.CreateDirectory(AppConfig.TempDownloadsFolder);

            var tcsDownload = new TaskCompletionSource<DownloadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var downloadSync = new object();
            bool downloadStarted = false;
            string? trackedGuid = null;
            string trackedOriginalName = string.Empty;
            string trackedRawPath = string.Empty;

            void OnDownloadWillBegin(CdpDownloadBeginInfo info)
            {
                bool shouldCancelExtra = false;
                bool shouldCancelVideo = false;
                string origName;

                lock (downloadSync)
                {
                    // P1-10: Pokud už jedno stahování pro tuto položku běží, všechna další okamžitě zrušíme
                    if (downloadStarted || tcsDownload.Task.IsCompleted)
                    {
                        shouldCancelExtra = true;
                        origName = string.Empty;
                    }
                    else
                    {
                        downloadStarted = true;
                        trackedGuid = info.Guid;
                        activeDownloadGuid = info.Guid;

                        origName = Path.GetFileName(info.SuggestedFilename);
                        if (string.IsNullOrWhiteSpace(origName))
                        {
                            var defaultExt = item.IsVideo ? ".mp4" : ".jpg";
                            origName = $"{item.MediaKey[..Math.Min(12, item.MediaKey.Length)]}{defaultExt}";
                        }

                        var ext = Path.GetExtension(origName);
                        if (!allowVideos && (item.IsVideo || VideoExtensions.Contains(ext)))
                        {
                            shouldCancelVideo = true;
                        }
                        else
                        {
                            trackedOriginalName = origName;
                            trackedRawPath = Path.Combine(AppConfig.TempDownloadsFolder, info.Guid);
                            activeDownloadRawPath = trackedRawPath;
                        }
                    }
                }

                if (shouldCancelExtra)
                {
                    _ = _browser.CancelDownloadAsync(info.Guid);
                    return;
                }

                if (shouldCancelVideo)
                {
                    _ = _browser.CancelDownloadAsync(info.Guid);
                    tcsDownload.TrySetResult(new DownloadResult
                    {
                        Success = false,
                        SkippedVideo = true,
                        LocalFileName = origName
                    });
                }
            }

            void OnDownloadProgress(CdpDownloadProgressInfo info)
            {
                string rawPath;
                string origName;
                lock (downloadSync)
                {
                    if (trackedGuid == null || !string.Equals(trackedGuid, info.Guid, StringComparison.Ordinal))
                        return;
                    rawPath = trackedRawPath;
                    origName = trackedOriginalName;
                }

                if (string.Equals(info.State, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    tcsDownload.TrySetResult(new DownloadResult
                    {
                        Success = true,
                        LocalFileName = origName,
                        FullPath = rawPath
                    });
                }
                else if (string.Equals(info.State, "canceled", StringComparison.OrdinalIgnoreCase))
                {
                    CleanupTempFile(rawPath);
                    tcsDownload.TrySetResult(new DownloadResult
                    {
                        Success = false,
                        ErrorMessage = "Stahování bylo přerušeno prohlížečem."
                    });
                }
            }

            _browser.DownloadWillBegin += OnDownloadWillBegin;
            _browser.DownloadProgress += OnDownloadProgress;
            try { await _browser.SetDownloadTrackingAsync(true); } catch { }
            try
            {
                Logger.Debug($"Otevírám detail položky pro stažení: {item.PhotoUrl}");
                bool navOk = await NavigateAndWaitForDomAsync(item.PhotoUrl, 15000);
                if (!navOk)
                {
                    return new DownloadResult
                    {
                        Success = false,
                        ErrorMessage = $"Nepodařilo se načíst detail položky '{item.MediaKey}'."
                    };
                }

                await Task.Delay(1500, ct);

                var currentUrl = _browser.CurrentUrl;
                if (IsLoginOrMarketingUrl(currentUrl))
                {
                    if (await TrySilentSessionRefreshCoreAsync(_lastVerifiedEmail, ct))
                    {
                        await NavigateAndWaitForDomAsync(item.PhotoUrl, 15000);
                        await Task.Delay(1500, ct);
                        currentUrl = _browser.CurrentUrl;
                    }
                }

                if (!IsExactPhotoDetailUrl(currentUrl, item.MediaKey))
                {
                    return new DownloadResult
                    {
                        Success = false,
                        ErrorMessage = $"Otevřená adresa '{currentUrl}' neodpovídá požadované položce '{item.MediaKey}'."
                    };
                }

                // Method 1: Trigger Shift+D via CDP + JS KeyboardEvent
                await DispatchShiftDAsync();

                var startCheck1 = await Task.WhenAny(tcsDownload.Task, Task.Delay(3000, ct));
                bool isStarted;
                lock (downloadSync) { isStarted = downloadStarted; }

                if (startCheck1 != tcsDownload.Task && !isStarted)
                {
                    // Method 2: Click 'More options' (three dots) -> 'Download / Stáhnout' in Google Photos UI
                    Logger.Info($"Zkouším stahování přes menu 'Další možnosti -> Stáhnout' pro {item.MediaKey}...");
                    bool menuClicked = await TriggerDownloadFromUiMenuAsync();
                    if (!menuClicked)
                    {
                        Logger.Warn($"Menu 'Další možnosti -> Stáhnout' nebylo u položky '{item.MediaKey}' nalezeno.");
                    }
                }

                var startCheck2 = await Task.WhenAny(tcsDownload.Task, Task.Delay(3500, ct));
                lock (downloadSync) { isStarted = downloadStarted; }

                if (startCheck2 != tcsDownload.Task && !isStarted)
                {
                    // Method 3: Direct googleusercontent.com download link extraction
                    Logger.Info($"Zkouším přímý stahovací odkaz pro {item.MediaKey}...");
                    bool directTriggered = await TriggerDirectGoogleUserContentDownloadAsync(item.IsVideo);
                    if (!directTriggered)
                    {
                        Logger.Warn($"Přímý stahovací odkaz nebyl u položky '{item.MediaKey}' nalezen.");
                    }

                    // P3-22: Počkat krátce na zahájení stahování z 3. metody; pokud vůbec nezačne, nečekat 10 minut
                    await Task.WhenAny(tcsDownload.Task, Task.Delay(4000, ct));
                    lock (downloadSync) { isStarted = downloadStarted; }

                    if (!isStarted && !tcsDownload.Task.IsCompleted)
                    {
                        Logger.Warn($"Diagnostika stahování '{item.MediaKey}': {await CaptureDownloadDiagnosticsAsync()}");
                        return new DownloadResult
                        {
                            Success = false,
                            ErrorMessage = "Nepodařilo se spustit stahování položky v rozhraní Google Photos (ovládací prvky pro stažení nebyly nalezeny)."
                        };
                    }
                }

                // Wait for download completion (up to 10 minutes for large videos)
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(10));

                Task completedTask;
                try
                {
                    completedTask = await Task.WhenAny(
                        tcsDownload.Task,
                        Task.Delay(Timeout.Infinite, timeoutCts.Token));
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    completedTask = Task.CompletedTask;
                }

                if (completedTask != tcsDownload.Task)
                {
                    if (!string.IsNullOrEmpty(activeDownloadGuid))
                        await _browser.CancelDownloadAsync(activeDownloadGuid);
                    CleanupTempFile(activeDownloadRawPath);
                    ct.ThrowIfCancellationRequested();

                    return new DownloadResult
                    {
                        Success = false,
                        ErrorMessage = "Časový limit stahování vypršel."
                    };
                }

                var res = await tcsDownload.Task;
                if (!res.Success || res.SkippedVideo)
                {
                    CleanupTempFile(res.FullPath);
                    CleanupTempFile(activeDownloadRawPath);
                    return res;
                }

                // P1-11 & Bod 11: Ověřit, že stažený soubor odpovídá očekávanému typu a při chybě uklidit dočasný soubor
                var validation = ExifService.ValidateDownloadedMediaFile(res.FullPath, res.LocalFileName, item.IsVideo);
                if (!validation.IsValid)
                {
                    CleanupTempFile(res.FullPath);
                    CleanupTempFile(activeDownloadRawPath);
                    return new DownloadResult
                    {
                        Success = false,
                        ErrorMessage = validation.ErrorMessage
                    };
                }

                // Move completed file into targetFolder (bezpečně i přes různé disky)
                var finalPath = GetUniqueFilePath(targetFolder, res.LocalFileName);
                MoveFileSafely(res.FullPath, finalPath);

                var takenAt = ExifService.ApplyCaptureTimestampToFile(finalPath, item.EstimatedDate);
                var fileInfo = new FileInfo(finalPath);
                var fileHash = ExifService.ComputeFastFileHash(finalPath);

                return new DownloadResult
                {
                    Success = true,
                    LocalFileName = Path.GetFileName(finalPath),
                    OriginalFileName = res.LocalFileName,
                    FullPath = finalPath,
                    FileHash = fileHash,
                    FileSize = fileInfo.Length,
                    TakenAt = takenAt
                };
            }
            finally
            {
                try { await _browser.SetDownloadTrackingAsync(false); } catch { }
                _browser.DownloadWillBegin -= OnDownloadWillBegin;
                _browser.DownloadProgress -= OnDownloadProgress;
            }
        }
        catch (OperationCanceledException)
        {
            if (!string.IsNullOrEmpty(activeDownloadGuid))
                _ = _browser.CancelDownloadAsync(activeDownloadGuid);
            CleanupTempFile(activeDownloadRawPath);
            throw;
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(activeDownloadGuid))
                _ = _browser.CancelDownloadAsync(activeDownloadGuid);
            CleanupTempFile(activeDownloadRawPath);
            return new DownloadResult
            {
                Success = false,
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>
    /// P0-4, P1-5, P1-6 & Bod 9: Obousměrná synchronizace – přesune fotku/video s daným MediaKey do koše v Google Photos.
    /// Před kliknutím přísně ověří navigaci, shodu URL/MediaKey a aktivní prohlížeč fotky.
    /// Úspěch smazání NIKDY nebere z pouhého opuštění URL: vyžaduje buď explicitní toast „Přesunuto do koše“,
    /// nebo následné ověření nedostupnosti položky při novém načtení její URL.
    /// </summary>
    public async Task<TrashOutcome> MoveToTrashAsync(string mediaKey, string photoUrl, CancellationToken ct = default)
    {
        bool trashClicked = false;
        if (string.IsNullOrWhiteSpace(mediaKey) || mediaKey.Length < 15)
        {
            Logger.Error("Nelze přesunout položku do koše: chybí platný identifikátor MediaKey.");
            return trashClicked ? TrashOutcome.Unconfirmed : TrashOutcome.NotAttempted;
        }

        await _operationLock.WaitAsync(ct);
        try
        {
            await EnsureInitializedAsync();
            var targetUrl = $"https://photos.google.com/photo/{mediaKey}";

            Logger.Debug($"Obousměrná synchronizace: Otevírám položku '{mediaKey}' pro přesun do koše...");

            bool navOk = await NavigateAndWaitForDomAsync(targetUrl, 15000);
            if (!navOk)
            {
                Logger.Error($"Mazání zastaveno: navigace na detail položky '{mediaKey}' selhala nebo vypršel časový limit.");
                return trashClicked ? TrashOutcome.Unconfirmed : TrashOutcome.NotAttempted;
            }

            await Task.Delay(1500, ct);

            var currentUrl = _browser.CurrentUrl;
            if (IsLoginOrMarketingUrl(currentUrl))
            {
                if (await TrySilentSessionRefreshCoreAsync(_lastVerifiedEmail, ct))
                {
                    await NavigateAndWaitForDomAsync(targetUrl, 15000);
                    await Task.Delay(1500, ct);
                    currentUrl = _browser.CurrentUrl;
                }
            }

            if (IsLoginOrMarketingUrl(currentUrl))
            {
                _isKnownLoggedIn = false;
                _manuallyConfirmedSessionEmail = null;
                Logger.Error($"Mazání zastaveno: uživatel není přihlášen ke Google Photos (URL: {currentUrl}).");
                return trashClicked ? TrashOutcome.Unconfirmed : TrashOutcome.NotAttempted;
            }

            if (!IsExactPhotoDetailUrl(currentUrl, mediaKey))
            {
                Logger.Error($"Mazání zastaveno: otevřená URL '{currentUrl}' neodpovídá položce '{mediaKey}'.");
                return trashClicked ? TrashOutcome.Unconfirmed : TrashOutcome.NotAttempted;
            }

            // P1-6: Přesná kontrola, zda položka již nebyla smazána dříve (bez falešné shody '404' v textu)
            if (await CheckIfPhotoAlreadyDeletedInDomAsync(mediaKey))
            {
                Logger.Info($"Položka '{mediaKey}' již v Google Photos neexistuje (ověřená chybová stránka).");
                return TrashOutcome.Trashed;
            }

            if (await IsPhotoInTrashAsync(mediaKey))
            {
                Logger.Info($"Položka '{mediaKey}' už leží v koši Google Photos – znovu se nemaže.");
                return TrashOutcome.Trashed;
            }

            // P0-4: Ověřit, že je na stránce vykreslen detail správné fotky a kliknout na tlačítko koše v horní liště
            var safeMediaKeyJson = JsonSerializer.Serialize(mediaKey);
            var trashClickEl = await _browser.CallActionAsync("clickTrash", new { mediaKey }, ct);
            var trashClickStatus = trashClickEl.ValueKind == JsonValueKind.String ? trashClickEl.GetString() ?? "" : "";

            if (trashClickStatus == "ERR_NO_TRASH_BUTTON")
            {
                // Počkat krátce pro případ, že se horní lišta detailu fotky ještě dokreslovala
                await Task.Delay(1200, ct);
                trashClickEl = await _browser.CallActionAsync("clickTrash", new { mediaKey }, ct);
                trashClickStatus = trashClickEl.ValueKind == JsonValueKind.String ? trashClickEl.GetString() ?? "" : "";
            }

            if (trashClickStatus != "CLICKED")
            {
                Logger.Error($"Mazání položky '{mediaKey}' zastaveno – nepodařilo se bezpečně kliknout na ikonu koše ({trashClickStatus}).");
                Logger.Warn($"Diagnostika mazání '{mediaKey}' ({trashClickStatus}): {await CaptureTrashDiagnosticsAsync()}");
                if (trashClicked)
                    return TrashOutcome.Unconfirmed;
                return trashClickStatus == "ERR_NO_TRASH_BUTTON" ? TrashOutcome.NoTrashButton : TrashOutcome.NotAttempted;
            }

            trashClicked = true;
            await Task.Delay(800, ct);

            // 2. P0-4 & P1-5: Najít a potvrdit výhradně modální potvrzovací dialog přesunu do koše (žádný Enter naslepo!)
            // U účtů, které ještě neodklikly změnu politiky koše (60 -> 30 dní), Google Photos zobrazuje dialog
            // „Na obnovení položek z koše teď máte 30 dní...“ s tlačítkem „Rozumím, pokračovat“ („Got it, continue“).
            bool dialogConfirmed = false;
            bool policyDialogConfirmed = false;
            int noDialogAfterPolicyCount = 0;

            for (int attempt = 0; attempt < 8; attempt++)
            {
                var confirmEl = await _browser.CallActionAsync("confirmTrash", new { mediaKey }, ct);
                var confirmStatus = confirmEl.ValueKind == JsonValueKind.String ? confirmEl.GetString() ?? "" : "";

                if (confirmStatus == "CONFIRMED")
                {
                    dialogConfirmed = true;
                    break;
                }
                if (confirmStatus == "CONFIRMED_POLICY")
                {
                    dialogConfirmed = true;
                    policyDialogConfirmed = true;
                    noDialogAfterPolicyCount = 0;
                    Logger.Info($"Potvrzen informační dialog koše Google Photos ('Rozumím, pokračovat') u položky '{mediaKey}'.");
                    await Task.Delay(700, ct);
                    continue;
                }
                if (confirmStatus.StartsWith("ERR_", StringComparison.Ordinal))
                {
                    // Např. Google Photos přesunulo fotku do koše rovnou bez dialogu a přešlo na další -> ověřit výsledek
                    if (!dialogConfirmed)
                    {
                        Logger.Warn($"Potvrzovací dialog pro '{mediaKey}' se nezobrazil ({confirmStatus}) – ověřuji výsledek.");
                    }
                    break;
                }
                if (policyDialogConfirmed && confirmStatus == "WAITING_NO_DIALOG")
                {
                    noDialogAfterPolicyCount++;
                    if (noDialogAfterPolicyCount >= 2)
                        break;
                }

                await Task.Delay(450, ct);
            }

            if (!dialogConfirmed)
            {
                Logger.Warn($"Potvrzovací dialog pro '{mediaKey}' nebyl nalezen – ověřuji, zda Google Photos fotku přesto přesunulo do koše.");
            }

            var afterClickSnapshot = await CaptureTrashDiagnosticsAsync();

            // 3. Bod 9: Ověřit skutečný výsledek přesunu do koše.
            // Pouhé opuštění URL NENÍ důkazem smazání! Vyžadujeme buď toast „Přesunuto do koše“,
            // nebo následné ověření nedostupnosti položky při novém načtení její URL.
            bool retriedTrashAfterPolicyDialog = false;
            for (int verifyAttempt = 0; verifyAttempt < 10; verifyAttempt++)
            {
                await Task.Delay(500, ct);

                var postUrl = _browser.CurrentUrl;
                if (IsLoginOrMarketingUrl(postUrl))
                {
                    _isKnownLoggedIn = false;
                    _manuallyConfirmedSessionEmail = null;
                    Logger.Error($"Mazání položky '{mediaKey}' selhalo: prohlížeč byl přesměrován na přihlašovací stránku ({postUrl}).");
                    return trashClicked ? TrashOutcome.Unconfirmed : TrashOutcome.NotAttempted;
                }

                var verifyEl = await _browser.CallActionAsync("verifyTrash", new { mediaKey }, ct);
                if (verifyEl.ValueKind == JsonValueKind.Object)
                {
                    bool urlChangedAway = verifyEl.TryGetProperty("urlChangedAway", out var uc) && uc.GetBoolean();
                    bool hasTrashToast = verifyEl.TryGetProperty("hasTrashToast", out var ht) && ht.GetBoolean();
                    bool hasErrorToast = verifyEl.TryGetProperty("hasErrorToast", out var he) && he.GetBoolean();

                    if (hasErrorToast)
                    {
                        Logger.Error($"Google Photos ohlásilo chybu při přesouvání položky '{mediaKey}' do koše.");
                        return trashClicked ? TrashOutcome.Unconfirmed : TrashOutcome.NotAttempted;
                    }

                    if (hasTrashToast)
                    {
                        Logger.Info($"Položka '{mediaKey}' byla ověřeně přesunuta do koše v Google Photos (potvrzeno hláškou 'Přesunuto do koše').");
                        return TrashOutcome.Trashed;
                    }

                    if (urlChangedAway)
                    {
                        break;
                    }

                    if (policyDialogConfirmed && !retriedTrashAfterPolicyDialog && verifyAttempt >= 2)
                    {
                        retriedTrashAfterPolicyDialog = true;
                        var retryClickEl = await _browser.CallActionAsync("clickTrash", new { mediaKey }, ct);
                        var retryClickStatus = retryClickEl.ValueKind == JsonValueKind.String ? retryClickEl.GetString() ?? "" : "";
                        if (retryClickStatus == "CLICKED")
                        {
                            Logger.Info($"Po odkliknutí informačního dialogu o 30 dnech opakuji kliknutí na koš pro '{mediaKey}'.");
                            await Task.Delay(600, ct);
                            for (int subAttempt = 0; subAttempt < 5; subAttempt++)
                            {
                                var subConfirmEl = await _browser.CallActionAsync("subConfirmTrash", ct: ct);
                                var subConfirmStatus = subConfirmEl.ValueKind == JsonValueKind.String ? subConfirmEl.GetString() ?? "" : "";
                                if (subConfirmStatus == "CONFIRMED")
                                    break;
                                await Task.Delay(400, ct);
                            }
                        }
                    }
                }
            }

            // Bod 9: Znovu načíst detail mazané fotky a ověřit, že je skutečně nedostupná (404 / smazaná)
            if (await NavigateAndWaitForDomAsync(targetUrl, 10000))
            {
                await Task.Delay(1000, ct);
                var verifyUrl = _browser.CurrentUrl;
                if (!IsLoginOrMarketingUrl(verifyUrl) && await IsPhotoInTrashAsync(mediaKey))
                {
                    Logger.Info($"Položka '{mediaKey}' byla ověřeně přesunuta do koše (detail fotky nabízí obnovení z koše).");
                    return TrashOutcome.Trashed;
                }

                if (!IsLoginOrMarketingUrl(verifyUrl) && await CheckIfPhotoAlreadyDeletedInDomAsync(mediaKey))
                {
                    Logger.Info($"Položka '{mediaKey}' byla ověřeně přesunuta do koše (při opětovném načtení již neexistuje).");
                    return TrashOutcome.Trashed;
                }
            }

            Logger.Error($"Nepodařilo se potvrdit, že položka '{mediaKey}' byla skutečně přesunuta do koše. Mazání se z bezpečnostních důvodů NEOPAKUJE – zkontrolujte koš v Google Photos.");
            Logger.Warn($"Diagnostika mazání '{mediaKey}' – po potvrzení: {afterClickSnapshot}");
            Logger.Warn($"Diagnostika mazání '{mediaKey}' – po novém načtení detailu: {await CaptureTrashDiagnosticsAsync()}");
            return trashClicked ? TrashOutcome.Unconfirmed : TrashOutcome.NotAttempted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Error($"Chyba při přesouvání položky '{mediaKey}' do koše Google Photos: {ex.Message}");
            return trashClicked ? TrashOutcome.Unconfirmed : TrashOutcome.NotAttempted;
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>
    /// Diagnostický snímek stránky pro ladění ověření mazání (adresa, titulek, hlášky, popisky tlačítek).
    /// Neobsahuje obsah fotek ani osobní údaje kromě textů ovládacích prvků.
    /// </summary>
    private async Task<string> CaptureTrashDiagnosticsAsync()
    {
        try
        {
            var el = await _browser.CallActionAsync("captureTrashDiagnostics");
            return el.ValueKind == JsonValueKind.Object ? el.GetRawText() : "";
        }
        catch (Exception ex)
        {
            return $"(snímek se nepodařilo pořídit: {ex.Message})";
        }
    }

    /// <summary>
    /// Potvrzovací tlačítko v dialogu mazání Google Photos – buď standardní „Přesunout do koše“ / „Smazat“,
    /// nebo informační dialog o 30denní lhůtě v koši s tlačítkem „Rozumím, pokračovat“ („Got it, continue“).
    /// </summary>
    public static bool IsTrashDialogConfirmButtonText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var normalized = Regex.Replace(text, @"\s+", " ").Trim();
        return Regex.IsMatch(normalized,
            @"^(Přesunout do koše|Smazat|Move to trash|Move to bin|Delete|Rozumím,\s*pokračovat|Rozumím|Pokračovat|Got it,\s*continue|Got it|Continue)$",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Text, podle kterého Google Photos označuje položku v koši. Ověřeno na VM: detail fotky v koši
    /// ukazuje ovládací prvek „Zbývá 30 dnů, než bude položka trvale smazána“; anglicky obdobně „… days left …“.
    /// </summary>
    public static bool IsTrashIndicatorText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        return Regex.IsMatch(text,
            @"Zbývá\s+\d+\s+(dn|den)|trvale smazán|(\d+\s+days?\s+(left|remaining|until))|permanently deleted|(^|\s)(Obnovit|Restore)(\s|$)",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Je otevřený detail fotky v koši? (adresa /trash/ nebo popisek ovládacího prvku „Zbývá N dnů, než bude
    /// položka trvale smazána“, případně tlačítko „Obnovit“).
    /// </summary>
    private async Task<bool> IsPhotoInTrashAsync(string mediaKey)
    {
        try
        {
            var currentUrl = _browser.CurrentUrl;
            if (!currentUrl.Contains(mediaKey, StringComparison.Ordinal))
                return false;

            var el = await _browser.CallActionAsync("getTrashState");
            if (el.ValueKind != JsonValueKind.Object)
                return false;

            if (el.TryGetProperty("inTrashPath", out var itp) && itp.GetBoolean())
                return true;

            if (!el.TryGetProperty("labels", out var labelsProp) || labelsProp.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var label in labelsProp.EnumerateArray())
            {
                if (IsTrashIndicatorText(label.GetString()))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsExactPhotoDetailUrl(string? currentUrl, string mediaKey)
    {
        if (string.IsNullOrWhiteSpace(currentUrl) || string.IsNullOrWhiteSpace(mediaKey))
            return false;

        if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "photos.google.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return path.EndsWith($"/photo/{mediaKey}", StringComparison.Ordinal);
    }

    /// <summary>
    /// P1-6: Čistá testovatelná logika pro rozlišení skutečné chybové stránky Google Photos od běžné fotky
    /// (nikdy nehledá samotné číslo '404' v celém textu stránky, kde může být v názvu souboru IMG_0404.JPG).
    /// </summary>
    public static bool IsPhotoUnavailablePage(
        string? currentUrl,
        string mediaKey,
        string? pageTitle,
        string? headingText,
        bool hasActivePhotoViewerOrDeleteButton)
    {
        if (hasActivePhotoViewerOrDeleteButton)
            return false;

        if (!IsExactPhotoDetailUrl(currentUrl, mediaKey))
            return false;

        var title = (pageTitle ?? "").Trim();
        var heading = (headingText ?? "").Trim();

        if (Regex.IsMatch(title, @"Error\s+404\b|Chyba\s+404\b|Not\s+Found", RegexOptions.IgnoreCase))
            return true;

        if (Regex.IsMatch(heading, @"Can't access photo|Nelze získat přístup k fotce|Položka nebyla nalezena|404\.\s*That’s an error|404\.\s*That's an error", RegexOptions.IgnoreCase))
            return true;

        return false;
    }

    private async Task<bool> CheckIfPhotoAlreadyDeletedInDomAsync(string mediaKey)
    {
        var el = await _browser.CallActionAsync("checkPhotoUnavailable");
        if (el.ValueKind != JsonValueKind.Object)
            return false;

        var url = el.TryGetProperty("url", out var up) ? up.GetString() : null;
        var title = el.TryGetProperty("title", out var tp) ? tp.GetString() : null;
        var headings = el.TryGetProperty("headings", out var hp) ? hp.GetString() : null;
        var hasViewer = el.TryGetProperty("hasViewerOrDelete", out var vp) && vp.GetBoolean();

        return IsPhotoUnavailablePage(url, mediaKey, title, headings, hasViewer);
    }

    private async Task DispatchShiftDAsync()
    {
        try
        {
            await _browser.CallActionAsync("triggerShiftD");
        }
        catch (Exception ex)
        {
            Logger.Warn($"Nelze odeslat zkratku Shift+D: {ex.Message}");
        }
    }

    private async Task<bool> TriggerDownloadFromUiMenuAsync()
    {
        try
        {
            var openEl = await _browser.CallActionAsync("openMoreMenu");
            if (openEl.ValueKind != JsonValueKind.True)
                return false;

            await Task.Delay(600);

            var clickEl = await _browser.CallActionAsync("clickDownloadMenuItem");
            return clickEl.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Chyba při pokusu o stažení přes menu UI: {ex.Message}");
            return false;
        }
    }

    private async Task<string> CaptureDownloadDiagnosticsAsync()
    {
        try
        {
            var el = await _browser.CallActionAsync("captureDownloadDiagnostics");
            return el.ValueKind == JsonValueKind.Object ? el.GetRawText() : "";
        }
        catch (Exception ex)
        {
            return $"(nelze pořídit: {ex.Message})";
        }
    }

    private async Task<bool> TriggerDirectGoogleUserContentDownloadAsync(bool isVideo)
    {
        try
        {
            var el = await _browser.CallActionAsync("getDirectDownloadUrl", new { isVideo });
            var directUrl = el.ValueKind == JsonValueKind.String ? el.GetString() : null;
            if (!string.IsNullOrWhiteSpace(directUrl) && directUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                await _browser.StartDirectDownloadAsync(directUrl);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Nelze spustit přímé stažení: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> NavigateAndWaitForDomAsync(string url, int timeoutMs)
    {
        return await _browser.NavigateAndWaitForLoadAsync(url, timeoutMs);
    }

    /// <summary>
    /// P3-17: Parsuje datum z popisku Google Photos (česky i anglicky).
    /// Pokud v popisku chybí rok a odvozené datum v letošním roce by leželo v budoucnosti, použije předchozí rok.
    /// </summary>
    public static DateTime? ParseDateFromAriaLabel(string? label, DateTime? referenceToday = null)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;

        var today = (referenceToday ?? DateTime.Today).Date;
        var trimmed = label.Trim();

        if (Regex.IsMatch(trimmed, @"\b(dnes|today)\b", RegexOptions.IgnoreCase))
            return today;
        if (Regex.IsMatch(trimmed, @"\b(včera|vcera|yesterday)\b", RegexOptions.IgnoreCase))
            return today.AddDays(-1);

        // 1. Try numeric Czech format: "19. 10. 2026" or "19. 10."
        var czNumMatch = Regex.Match(trimmed, @"(?<d>\d{1,2})\.\s*(?<m>\d{1,2})\.(\s*(?<y>20\d{2}))?");
        if (czNumMatch.Success &&
            int.TryParse(czNumMatch.Groups["m"].Value, out int mNum) && mNum is >= 1 and <= 12 &&
            int.TryParse(czNumMatch.Groups["d"].Value, out int dNum) && dNum is >= 1 and <= 31)
        {
            bool hasExplicitYear = czNumMatch.Groups["y"].Success && int.TryParse(czNumMatch.Groups["y"].Value, out _);
            int yNum = hasExplicitYear ? int.Parse(czNumMatch.Groups["y"].Value) : today.Year;
            var dt = TryConstructDateWithRollover(yNum, mNum, dNum, hasExplicitYear, today);
            if (dt.HasValue) return dt.Value;
        }

        // 2. Try Day + word month format: "19. října 2026", "19. října", "19 Oct 2026", "19 Oct"
        var czWordMatch = Regex.Match(trimmed, @"\b(?<d>\d{1,2})\.?\s+(?<month>[a-zA-ZáčďéěíňóřšťúůýžÁČĎÉĚÍŇÓŘŠŤÚŮÝŽ]+)(?:[,\s]+(?<y>20\d{2}))?\b");
        if (czWordMatch.Success &&
            int.TryParse(czWordMatch.Groups["d"].Value, out int dWord) && dWord is >= 1 and <= 31)
        {
            var mName = czWordMatch.Groups["month"].Value;
            if (CzechMonths.TryGetValue(mName, out int mWord))
            {
                bool hasExplicitYear = czWordMatch.Groups["y"].Success && int.TryParse(czWordMatch.Groups["y"].Value, out _);
                int yWord = hasExplicitYear ? int.Parse(czWordMatch.Groups["y"].Value) : today.Year;
                var dt = TryConstructDateWithRollover(yWord, mWord, dWord, hasExplicitYear, today);
                if (dt.HasValue) return dt.Value;
            }
        }

        // 2b. Try English Month + Day (+ optional Year) format: "Oct 16, 2026" or "Oct 16"
        var enWordMatch = Regex.Match(trimmed, @"\b(?<month>[a-zA-Z]{3,9})\s+(?<d>\d{1,2})(?:[,\s]+(?<y>20\d{2}))?\b");
        if (enWordMatch.Success &&
            int.TryParse(enWordMatch.Groups["d"].Value, out int dEn) && dEn is >= 1 and <= 31)
        {
            var mName = enWordMatch.Groups["month"].Value;
            if (CzechMonths.TryGetValue(mName, out int mEn))
            {
                bool hasExplicitYear = enWordMatch.Groups["y"].Success && int.TryParse(enWordMatch.Groups["y"].Value, out _);
                int yEn = hasExplicitYear ? int.Parse(enWordMatch.Groups["y"].Value) : today.Year;
                var dt = TryConstructDateWithRollover(yEn, mEn, dEn, hasExplicitYear, today);
                if (dt.HasValue) return dt.Value;
            }
        }

        // 3. Try English / International formats inside aria-label: e.g. "Oct 19, 2026", "19 Oct 2026", "Dec 28"
        var parts = trimmed.Split(['-', '–', '—', ',', ':'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        CultureInfo[] cultures = [new("cs-CZ"), CultureInfo.InvariantCulture, new("en-US"), new("en-GB")];

        for (int i = 0; i < parts.Length; i++)
        {
            var candidate = parts[i];
            bool hasYearInCandidate = Regex.IsMatch(candidate, @"\b(19|20)\d{2}\b");
            if (i + 1 < parts.Length && Regex.IsMatch(parts[i + 1], @"^\d{4}"))
            {
                candidate = $"{parts[i]}, {parts[i + 1]}";
                hasYearInCandidate = true;
            }

            foreach (var culture in cultures)
            {
                if (DateTime.TryParse(candidate, culture, DateTimeStyles.AllowWhiteSpaces, out var parsed) &&
                    parsed.Year >= 1995 && parsed.Year <= today.Year + 1)
                {
                    if (!hasYearInCandidate)
                    {
                        var adjusted = TryConstructDateWithRollover(today.Year, parsed.Month, parsed.Day, hasExplicitYear: false, today);
                        if (adjusted.HasValue) return adjusted.Value;
                    }
                    return parsed.Date;
                }
            }
        }

        return null;
    }

    private static DateTime? TryConstructDateWithRollover(int year, int month, int day, bool hasExplicitYear, DateTime referenceToday)
    {
        try
        {
            var dt = new DateTime(year, month, day);
            if (!hasExplicitYear && dt.Date > referenceToday.Date.AddDays(1))
            {
                dt = dt.AddYears(-1);
            }
            return dt;
        }
        catch
        {
            // Např. 29. února v nepřestupném roce -> zkusit předchozí rok, pokud nebyl rok explicitně zadán
            if (!hasExplicitYear)
            {
                try { return new DateTime(year - 1, month, day); } catch { }
            }
            return null;
        }
    }

    private static string GetUniqueFilePath(string folder, string fileName)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            fileName = fileName.Replace(c, '_');
        }

        var fullPath = Path.Combine(folder, fileName);
        if (!File.Exists(fullPath)) return fullPath;

        var nameNoExt = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        int counter = 1;
        while (true)
        {
            var candidate = Path.Combine(folder, $"{nameNoExt}_{counter}{ext}");
            if (!File.Exists(candidate)) return candidate;
            counter++;
        }
    }

    private static void CleanupTempFile(string? tempPath)
    {
        if (string.IsNullOrEmpty(tempPath)) return;
        try
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
        catch
        {
            // Ignore
        }
    }

    private static void MoveFileSafely(string sourcePath, string destPath)
    {
        try
        {
            File.Move(sourcePath, destPath, overwrite: true);
        }
        catch (IOException)
        {
            // Přes různé disky (např. %LocalAppData% na C: -> fotky na D:)
            File.Copy(sourcePath, destPath, overwrite: true);
            CleanupTempFile(sourcePath);
        }
    }

    public void Dispose()
    {
        try
        {
            _browser.Dispose();
            _hostForm.Dispose();
            _operationLock.Dispose();
        }
        catch
        {
            // Ignore
        }
    }
}
