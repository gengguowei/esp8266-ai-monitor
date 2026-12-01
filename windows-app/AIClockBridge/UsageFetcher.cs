using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIClockBridge;

// Quota from credentials already on this machine. No extra login:
//   Grok:    %USERPROFILE%\.grok\auth.json, then the CLI billing endpoint
//            (one included-credit percentage, weekly or monthly)
//   Codex:   %USERPROFILE%\.codex\auth.json, then
//            https://chatgpt.com/backend-api/wham/usage
//   Gemini:  Windows Credential Manager "gemini:antigravity", then
//            Cloud Code retrieveUserQuotaSummary / retrieveUserQuota
// Tokens never leave this machine except toward their own vendor's API.

class ProviderUsage
{
    public double? PrimaryPct;     // 5h window used %
    public int? PrimaryResetMin;   // minutes until it resets
    public DateTimeOffset? PrimaryResetAt;
    public double? WeeklyPct;      // 7d / weekly window used %, or Grok's single credit window
    public int? WeeklyResetMin;
    public DateTimeOffset? WeeklyResetAt;
    public string Period;          // Grok: "week" or "month". Null for Codex/Gemini.
    public string Error;
    public DateTime? FetchedAt;
    public bool RateLimited;
    public int? RetryAfterSeconds;
    public bool AuthenticationError;
    public bool FromCache;

    public static int? RemainingMinutes(DateTimeOffset? resetAt, DateTimeOffset now) =>
        resetAt.HasValue ? Math.Max(0, (int)Math.Ceiling((resetAt.Value - now).TotalMinutes)) : null;

    public int? RemainingPrimaryMinutes(DateTimeOffset now) =>
        PrimaryResetAt.HasValue ? RemainingMinutes(PrimaryResetAt, now) : PrimaryResetMin;

    public int? RemainingWeeklyMinutes(DateTimeOffset now) =>
        WeeklyResetAt.HasValue ? RemainingMinutes(WeeklyResetAt, now) : WeeklyResetMin;
}

sealed class UsageFetcher
{
    // Rebuildable: a proxy client toggled while we run would otherwise strand
    // every quota request until the process restarts. See ResilientHttpClient.
    static readonly ResilientHttpClient Http = new("usage", TimeSpan.FromSeconds(20));

    readonly object _lock = new();
    ProviderUsage _claude = new();
    ProviderUsage _codex = new();
    ProviderUsage _gemini = new();
    System.Windows.Forms.Timer _timer;
    bool _fetching;
    readonly Gate _claudeGate = new();
    readonly Gate _codexGate = new();
    readonly Gate _geminiGate = new();
    string _grokAuthError;
    string _codexAuthError;
    string _geminiAuthError;

    // Two cadences:
    //  - NetworkFetchInterval: automatic cadence for the vendor endpoints.
    //  - MinFetchInterval: hard floor under *any* network fetch, user-initiated
    //    ones included, so opening the tray menu repeatedly cannot hammer them.
    static readonly TimeSpan NetworkFetchInterval = TimeSpan.FromSeconds(120);
    static readonly TimeSpan MinFetchInterval = TimeSpan.FromSeconds(60);
    static readonly TimeSpan RateLimitBackoff = TimeSpan.FromSeconds(300);
    /// Ceiling on a honoured Retry-After. chatgpt.com has answered with headers
    /// measured in hours; obeying one literally took a provider off the air for
    /// the rest of the session, with nothing in the UI to say so.
    static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(900);

    /// One provider's network throttle.
    ///
    /// These used to be a single pair of fields shared by both vendors, so a 429
    /// from chatgpt.com - which can carry a Retry-After of hours - also blocked
    /// the Claude OAuth fetch for that entire window. Claude then dropped to the
    /// Desktop cache and stayed there: re-logging in did not help, and neither
    /// did the tray's "刷新", because the block had nothing to do with
    /// credentials and userInitiated only bypasses the *cadence*, not the floor.
    /// One vendor's rate limit may only ever slow that vendor down.
    sealed class Gate
    {
        public DateTime NextAllowed = DateTime.MinValue;    // hard floor + 429 backoff
        public DateTime NextScheduled = DateTime.MinValue;  // automatic cadence

        public bool Due(DateTime now, bool userInitiated) =>
            now >= NextAllowed && (userInitiated || now >= NextScheduled);

        /// <param name="result">
        /// The provider's own raw response. It must be the network result, not
        /// whatever ended up on screen: once the Desktop cache stands in for a
        /// failed Claude fetch, the displayed reading carries no RateLimited
        /// flag, so a Claude 429 read off it was silently ignored.
        /// </param>
        public void Advance(DateTime now, ProviderUsage result)
        {
            var backoff = result is { RateLimited: true }
                ? TimeSpan.FromSeconds(Math.Clamp(result.RetryAfterSeconds ?? 0,
                    (int)RateLimitBackoff.TotalSeconds, (int)MaxBackoff.TotalSeconds))
                : MinFetchInterval;
            NextAllowed = now + backoff;
            // A 429 backoff longer than the normal cadence wins.
            NextScheduled = now
                + (backoff > NetworkFetchInterval ? backoff : NetworkFetchInterval);
        }
    }

    // Persisted last-good quota, so a cold start that lands inside a vendor's
    // 429 window shows the previous percentages instead of a blank until the
    // first successful fetch (which Merge() then keeps rolling).
    const string ClaudeCacheKey = "usage_cache_grok";
    const string CodexCacheKey = "usage_cache_codex";
    const string GeminiCacheKey = "usage_cache_gemini";
    static readonly double CacheMaxAgeSec = 24 * 3600;

    public ProviderUsage Claude { get { lock (_lock) return _claude; } }
    public ProviderUsage Codex { get { lock (_lock) return _codex; } }
    public ProviderUsage Gemini { get { lock (_lock) return _gemini; } }

    /// The CLI/IDE OAuth credential failure that is keeping each live source
    /// down, or null. Only a successful fetch clears it, so a 429 in between
    /// does not end the episode.
    public string GrokAuthError { get { lock (_lock) return _grokAuthError; } }
    public string CodexAuthError { get { lock (_lock) return _codexAuthError; } }
    public string GeminiAuthError { get { lock (_lock) return _geminiAuthError; } }

    internal static readonly TimeSpan AuthNoticeInterval = TimeSpan.FromHours(24);

    /// Notify only while the failure actually leaves the user without a quota.
    internal static bool AuthNoticeDue(string authError, ProviderUsage shown,
                                       DateTime now, DateTime? lastNoticeAt) =>
        authError != null
        && !HasNumbers(shown)
        && (lastNoticeAt == null || now - lastNoticeAt.Value >= AuthNoticeInterval);

    /// Raised on the UI thread after either provider updates.
    public Action OnUpdate { get; set; }

    System.Threading.SynchronizationContext _ui;

    public UsageFetcher()
    {
        var c = LoadCache(ClaudeCacheKey);
        if (c != null) _claude = c;
        var x = LoadCache(CodexCacheKey);
        if (x != null) _codex = x;
        var g = LoadCache(GeminiCacheKey);
        if (g != null) _gemini = g;
    }

    /// Pass null to tick at NetworkFetchInterval (the default).
    public void StartAutoRefresh(int? intervalSeconds = null)
    {
        var interval = intervalSeconds ?? (int)NetworkFetchInterval.TotalSeconds;
        _ui = System.Threading.SynchronizationContext.Current;
        Refresh();
        _timer = new System.Windows.Forms.Timer { Interval = interval * 1000 };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    /// <param name="userInitiated">
    /// True when a person asked for this (tray menu opened, "刷新" clicked).
    /// Such a pass skips the automatic cadence and is held only by the hard
    /// floor.
    /// </param>
    public void Refresh(bool userInitiated = false)
    {
        bool doClaude, doCodex, doGemini;
        lock (_lock)
        {
            if (_fetching) return;
            var now = DateTime.UtcNow;
            doClaude = _claudeGate.Due(now, userInitiated);
            doCodex = _codexGate.Due(now, userInitiated);
            doGemini = _geminiGate.Due(now, userInitiated);
            if (!doClaude && !doCodex && !doGemini) return;
            _fetching = true;
        }

        Task.Run(async () =>
        {
            try
            {
                var grokTask = doClaude ? SafeFetch("grok", FetchGrok) : Task.FromResult<ProviderUsage>(null);
                var codexTask = doCodex ? SafeFetch("codex", FetchCodex) : Task.FromResult<ProviderUsage>(null);
                var geminiTask = doGemini ? SafeFetch("gemini", FetchGemini) : Task.FromResult<ProviderUsage>(null);
                await Task.WhenAll(grokTask, codexTask, geminiTask);

                var claude = grokTask.Result;
                var codex = codexTask.Result;
                var gemini = geminiTask.Result;

                if (claude == null && codex == null && gemini == null) return;

                ProviderUsage mergedClaude, mergedCodex, mergedGemini;
                lock (_lock)
                {
                    // Keep the last good numbers when a refresh only produced a
                    // transient error (network hiccup / 429) - stale quota beats no quota.
                    if (claude != null)
                    {
                        _claude = Merge(_claude, claude);
                        if (HasNumbers(claude)) _grokAuthError = null;
                        else if (claude.AuthenticationError) _grokAuthError = claude.Error;
                    }
                    if (codex != null)
                    {
                        _codex = Merge(_codex, codex);
                        if (HasNumbers(codex)) _codexAuthError = null;
                        else if (codex.AuthenticationError) _codexAuthError = codex.Error;
                    }
                    if (gemini != null)
                    {
                        _gemini = Merge(_gemini, gemini);
                        if (HasNumbers(gemini)) _geminiAuthError = null;
                        else if (gemini.AuthenticationError) _geminiAuthError = gemini.Error;
                    }
                    mergedClaude = _claude;
                    mergedCodex = _codex;
                    mergedGemini = _gemini;
                    var gateNow = DateTime.UtcNow;
                    if (doClaude) _claudeGate.Advance(gateNow, claude);
                    if (doCodex) _codexGate.Advance(gateNow, codex);
                    if (doGemini) _geminiGate.Advance(gateNow, gemini);
                }
                // Only a successful response with numbers may advance the persisted
                // cache age. Re-saving merged stale data or empty 200 responses
                // would make an old value look freshly fetched forever.
                if (HasNumbers(claude) && claude.FetchedAt.HasValue)
                    SaveCache(mergedClaude, ClaudeCacheKey);
                if (HasNumbers(codex) && codex.FetchedAt.HasValue)
                    SaveCache(mergedCodex, CodexCacheKey);
                if (HasNumbers(gemini) && gemini.FetchedAt.HasValue)
                    SaveCache(mergedGemini, GeminiCacheKey);
                if (claude?.Error != null) Log.Write($"[usage] grok: {claude.Error}");
                else if (claude?.WeeklyPct != null)
                    Log.Write($"[usage] grok: {claude.WeeklyPct:0.#}% {claude.Period}");
                if (codex?.Error != null) Log.Write($"[usage] codex: {codex.Error}");
                if (gemini?.Error != null) Log.Write($"[usage] gemini: {gemini.Error}");
                else if (gemini != null && (gemini.PrimaryPct != null || gemini.WeeklyPct != null))
                    Log.Write($"[usage] gemini: 5h {gemini.PrimaryPct:0.#}% week {gemini.WeeklyPct:0.#}%");
                if (_ui != null) _ui.Post(_ => OnUpdate?.Invoke(), null);
                else OnUpdate?.Invoke();
            }
            finally
            {
                lock (_lock) _fetching = false;
            }
        });
    }

    static async Task<ProviderUsage> SafeFetch(string name, Func<Task<ProviderUsage>> fn)
    {
        try
        {
            return await fn();
        }
        catch (Exception ex)
        {
            Log.Write($"[usage] {name}: unexpected error: {ex}");
            return new ProviderUsage { Error = $"{name} 用量刷新异常：{ex.Message}" };
        }
    }

    internal static bool HasNumbers(ProviderUsage u) =>
        u != null && (u.PrimaryPct.HasValue || u.WeeklyPct.HasValue);

    // MARK: - last-good cache (Settings store under %APPDATA%)

    /// Persist absolute reset instants (not minute countdowns), so a value
    /// reloaded later still resolves to a correct remaining time.
    static void SaveCache(ProviderUsage u, string key)
    {
        if ((u.PrimaryPct == null && u.WeeklyPct == null) || !u.FetchedAt.HasValue) return;
        var fetchedAt = new DateTimeOffset(u.FetchedAt.Value.ToUniversalTime()).ToUnixTimeSeconds();
        var dict = new Dictionary<string, double> { ["at"] = fetchedAt };
        if (u.PrimaryPct.HasValue) dict["pPct"] = u.PrimaryPct.Value;
        if (u.PrimaryResetAt.HasValue)
            dict["pResetAt"] = u.PrimaryResetAt.Value.ToUnixTimeSeconds();
        else if (u.PrimaryResetMin.HasValue)
            dict["pResetAt"] = fetchedAt + u.PrimaryResetMin.Value * 60.0;
        if (u.WeeklyPct.HasValue) dict["wPct"] = u.WeeklyPct.Value;
        if (u.WeeklyResetAt.HasValue)
            dict["wResetAt"] = u.WeeklyResetAt.Value.ToUnixTimeSeconds();
        else if (u.WeeklyResetMin.HasValue)
            dict["wResetAt"] = fetchedAt + u.WeeklyResetMin.Value * 60.0;
        if (u.Period == "month") dict["period"] = 2;
        else if (u.Period == "week") dict["period"] = 1;
        try { Settings.Set(key, JsonSerializer.Serialize(dict)); }
        catch { /* best effort */ }
    }

    static ProviderUsage LoadCache(string key)
    {
        var raw = Settings.Get(key);
        if (string.IsNullOrEmpty(raw)) return null;
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, double>>(raw);
            if (dict == null) return null;
            var nowOffset = DateTimeOffset.UtcNow;
            var now = nowOffset.ToUnixTimeSeconds();
            var at = dict.TryGetValue("at", out var a) ? a : 0;
            if (now - at >= CacheMaxAgeSec) return null;   // drop stale cache
            var u = new ProviderUsage { FromCache = true };
            if (dict.TryGetValue("pPct", out var pp)) u.PrimaryPct = pp;
            if (dict.TryGetValue("wPct", out var wp)) u.WeeklyPct = wp;
            if (u.PrimaryPct == null && u.WeeklyPct == null) return null;
            if (dict.TryGetValue("pResetAt", out var pr))
            {
                u.PrimaryResetAt = DateTimeOffset.FromUnixTimeSeconds((long)pr);
                u.PrimaryResetMin = ProviderUsage.RemainingMinutes(u.PrimaryResetAt, nowOffset);
            }
            if (dict.TryGetValue("wResetAt", out var wr))
            {
                u.WeeklyResetAt = DateTimeOffset.FromUnixTimeSeconds((long)wr);
                u.WeeklyResetMin = ProviderUsage.RemainingMinutes(u.WeeklyResetAt, nowOffset);
            }
            if (dict.TryGetValue("period", out var period))
                u.Period = period >= 2 ? "month" : "week";
            u.FetchedAt = DateTimeOffset.FromUnixTimeSeconds((long)at).UtcDateTime;
            return u;
        }
        catch { return null; }
    }

    internal static ProviderUsage Merge(ProviderUsage old, ProviderUsage fresh)
    {
        if (!fresh.AuthenticationError && !HasNumbers(fresh) && HasNumbers(old))
        {
            return new ProviderUsage
            {
                PrimaryPct = old.PrimaryPct,
                PrimaryResetMin = old.PrimaryResetMin,
                PrimaryResetAt = old.PrimaryResetAt,
                WeeklyPct = old.WeeklyPct,
                WeeklyResetMin = old.WeeklyResetMin,
                WeeklyResetAt = old.WeeklyResetAt,
                Period = old.Period,
                FetchedAt = old.FetchedAt,
                FromCache = true,
                Error = fresh.Error,
                RateLimited = fresh.RateLimited,
                RetryAfterSeconds = fresh.RetryAfterSeconds,
            };
        }
        return fresh;
    }

    // MARK: - Grok (cli-chat-proxy.grok.com billing)

    static Task<ProviderUsage> FetchGrok()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok", "auth.json");
        return FetchGrok(Http.Client, path, Http.ReportTransportFailure, Http.ReportSuccess);
    }

    internal static async Task<ProviderUsage> FetchGrok(
        HttpClient http, string path,
        Action<string> onTransportFailure = null, Action onSuccess = null)
    {
        var usage = new ProviderUsage();
        var auth = GrokUsage.ReadAuth(path, DateTimeOffset.UtcNow);
        var refreshed = false;
        if (auth.NeedsRefresh)
        {
            Log.Write("[usage] grok: access token expired, refreshing");
            auth = await GrokUsage.Refresh(http, auth, path);
            if (auth.TransportError) onTransportFailure?.Invoke(auth.Error);
            else if (auth.Error == null) onSuccess?.Invoke();
            refreshed = auth.Error == null;
        }
        if (auth.Error != null)
        {
            usage.Error = auth.Error;
            usage.AuthenticationError = auth.AuthenticationError;
            return usage;
        }
        using var req = BillingRequest(auth);

        string body;
        int code;
        try
        {
            using var resp = await http.SendAsync(req);
            code = (int)resp.StatusCode;
            body = await resp.Content.ReadAsStringAsync();
            if (code == 429) usage.RetryAfterSeconds = RetryAfterSeconds(resp);
            onSuccess?.Invoke();
        }
        catch (Exception ex)
        {
            onTransportFailure?.Invoke(ex.Message);
            usage.Error = "Grok 用量请求失败：" + ex.Message;
            return usage;
        }
        if ((code == 401 || code == 403) && GrokUsage.CanRefresh(auth) && !refreshed)
        {
            Log.Write("[usage] grok: billing rejected the access token, refreshing");
            auth = await GrokUsage.Refresh(http, auth, path);
            if (auth.TransportError) onTransportFailure?.Invoke(auth.Error);
            else if (auth.Error == null) onSuccess?.Invoke();
            if (auth.Error != null)
            {
                usage.Error = auth.Error;
                usage.AuthenticationError = auth.AuthenticationError;
                return usage;
            }
            using var retryReq = BillingRequest(auth);
            try
            {
                using var retry = await http.SendAsync(retryReq);
                code = (int)retry.StatusCode;
                body = await retry.Content.ReadAsStringAsync();
                usage.RetryAfterSeconds = code == 429 ? RetryAfterSeconds(retry) : null;
                onSuccess?.Invoke();
            }
            catch (Exception ex)
            {
                onTransportFailure?.Invoke(ex.Message);
                usage.Error = "Grok 用量请求失败：" + ex.Message;
                return usage;
            }
        }
        if (code == 401 || code == 403)
        {
            usage.Error = GrokUsage.ExpiredMessage;
            usage.AuthenticationError = true;
            return usage;
        }
        if (code == 429)
        {
            usage.Error = "Grok 用量接口限流";
            usage.RateLimited = true;
            return usage;
        }
        if (code < 200 || code >= 300)
        {
            usage.Error = "Grok 用量请求失败：HTTP " + code;
            return usage;
        }
        return GrokUsage.Parse(body, DateTimeOffset.UtcNow);

        static HttpRequestMessage BillingRequest(GrokUsage.Credential credential)
        {
            var message = new HttpRequestMessage(HttpMethod.Get, GrokUsage.BillingUrl);
            message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + credential.AccessToken);
            message.Headers.TryAddWithoutValidation("X-XAI-Token-Auth", "xai-grok-cli");
            if (!string.IsNullOrEmpty(credential.UserId))
                message.Headers.TryAddWithoutValidation("x-userid", credential.UserId);
            message.Headers.TryAddWithoutValidation("x-grok-client-version", GrokUsage.ClientVersion);
            message.Headers.TryAddWithoutValidation("Accept", "application/json");
            return message;
        }
    }

    static int? RetryAfterSeconds(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is TimeSpan delta)
            return Math.Max(0, (int)Math.Ceiling(delta.TotalSeconds));
        if (retry?.Date is DateTimeOffset date)
            return Math.Max(0, (int)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds));
        return null;
    }

    // MARK: - Gemini (Antigravity Cloud Code quota)

    static Task<ProviderUsage> FetchGemini() =>
        FetchGemini(Http.Client, GeminiUsage.ReadCredential, Http.ReportTransportFailure, Http.ReportSuccess);

    internal static async Task<ProviderUsage> FetchGemini(
        HttpClient http, Func<GeminiUsage.Credential> readCredential,
        Action<string> onTransportFailure = null, Action onSuccess = null)
    {
        var stored = readCredential();
        if (stored.Error != null)
            return new ProviderUsage { Error = stored.Error, AuthenticationError = stored.AuthenticationError };

        var auth = await GeminiUsage.EnsureAccess(http, stored, forceRefresh: false);
        if (auth.TransportError) onTransportFailure?.Invoke(auth.Error);
        else if (auth.Error == null && auth.RefreshedNetwork) onSuccess?.Invoke();
        if (auth.Error != null)
            return new ProviderUsage { Error = auth.Error, AuthenticationError = auth.AuthenticationError };

        var activeRefresh = auth.RefreshToken ?? stored.RefreshToken;
        var retriedAuth = auth.RefreshedNetwork;
        while (true)
        {
            string project;
            try
            {
                var proj = await GeminiUsage.LoadProject(http, auth.AccessToken, activeRefresh);
                onSuccess?.Invoke();
                if ((proj.Status == 401 || proj.Status == 403) && !retriedAuth)
                {
                    auth = await ForceRefreshGemini(stored, activeRefresh);
                    if (auth.Error != null)
                        return new ProviderUsage { Error = auth.Error, AuthenticationError = auth.AuthenticationError };
                    activeRefresh = auth.RefreshToken ?? activeRefresh;
                    retriedAuth = true;
                    continue;
                }
                var projFail = QuotaHttpFailure(proj.Status, proj.RetryAfterSeconds);
                if (projFail != null)
                {
                    if (projFail.AuthenticationError) GeminiUsage.InvalidateCache(activeRefresh);
                    return projFail;
                }
                project = string.IsNullOrEmpty(proj.Project) ? GeminiUsage.FallbackProject : proj.Project;
            }
            catch (Exception ex)
            {
                onTransportFailure?.Invoke(ex.Message);
                project = GeminiUsage.FallbackProject;
            }

            var bodyJson = "{\"project\":" + JsonSerializer.Serialize(project) + "}";
            GeminiUsage.HttpBody summary;
            try
            {
                summary = await GeminiUsage.Post(http, auth.AccessToken, GeminiUsage.SummaryUrl, bodyJson);
                onSuccess?.Invoke();
            }
            catch (Exception ex)
            {
                onTransportFailure?.Invoke(ex.Message);
                return new ProviderUsage { Error = "Gemini 用量请求失败：" + ex.Message };
            }
            if ((summary.Status == 401 || summary.Status == 403) && !retriedAuth)
            {
                auth = await ForceRefreshGemini(stored, activeRefresh);
                if (auth.Error != null)
                    return new ProviderUsage { Error = auth.Error, AuthenticationError = auth.AuthenticationError };
                activeRefresh = auth.RefreshToken ?? activeRefresh;
                retriedAuth = true;
                continue;
            }
            var rejected = QuotaHttpFailure(summary.Status, summary.RetryAfterSeconds);
            if (rejected != null)
            {
                if (rejected.AuthenticationError) GeminiUsage.InvalidateCache(activeRefresh);
                return rejected;
            }

            var parsed = summary.Ok
                ? GeminiUsage.ParseSummary(summary.Body, DateTimeOffset.UtcNow)
                : new ProviderUsage { Error = "Gemini 用量请求失败：HTTP " + summary.Status };
            if (HasNumbers(parsed)) return parsed;

            GeminiUsage.HttpBody models;
            try
            {
                models = await GeminiUsage.Post(http, auth.AccessToken, GeminiUsage.ModelsUrl, bodyJson);
                onSuccess?.Invoke();
            }
            catch (Exception ex)
            {
                onTransportFailure?.Invoke(ex.Message);
                return new ProviderUsage { Error = parsed.Error ?? ("Gemini 用量请求失败：" + ex.Message) };
            }
            if ((models.Status == 401 || models.Status == 403) && !retriedAuth)
            {
                auth = await ForceRefreshGemini(stored, activeRefresh);
                if (auth.Error != null)
                    return new ProviderUsage { Error = auth.Error, AuthenticationError = auth.AuthenticationError };
                activeRefresh = auth.RefreshToken ?? activeRefresh;
                retriedAuth = true;
                continue;
            }
            rejected = QuotaHttpFailure(models.Status, models.RetryAfterSeconds);
            if (rejected != null)
            {
                if (rejected.AuthenticationError) GeminiUsage.InvalidateCache(activeRefresh);
                return rejected;
            }
            if (!models.Ok)
            {
                var err = parsed.Error != null
                    ? $"{parsed.Error}；兜底：HTTP {models.Status}"
                    : "Gemini 用量请求失败：HTTP " + models.Status;
                return new ProviderUsage { Error = err };
            }
            var fromModels = GeminiUsage.ParseModels(models.Body, DateTimeOffset.UtcNow);
            if (HasNumbers(fromModels)) return fromModels;
            if (fromModels.Error != null && parsed.Error != null && fromModels.Error != parsed.Error)
                fromModels.Error = $"{parsed.Error}；兜底：{fromModels.Error}";
            return fromModels.Error != null ? fromModels : parsed;
        }

        async Task<GeminiUsage.Credential> ForceRefreshGemini(GeminiUsage.Credential cred, string cacheKey)
        {
            Log.Write("[usage] gemini: token rejected, invalidating cache and refreshing");
            GeminiUsage.InvalidateCache(cacheKey);
            var refreshed = await GeminiUsage.EnsureAccess(http, cred, forceRefresh: true);
            if (refreshed.TransportError) onTransportFailure?.Invoke(refreshed.Error);
            else if (refreshed.Error == null && refreshed.RefreshedNetwork) onSuccess?.Invoke();
            return refreshed;
        }
    }

    static ProviderUsage QuotaHttpFailure(int status, int? retryAfterSeconds = null)
    {
        if (status == 429)
            return new ProviderUsage { Error = "Gemini 用量接口限流", RateLimited = true, RetryAfterSeconds = retryAfterSeconds };
        if (status == 401 || status == 403)
            return new ProviderUsage
            {
                Error = GeminiUsage.ExpiredMessage,
                AuthenticationError = true,
            };
        return null;
    }

    // MARK: - Codex (chatgpt.com/backend-api/wham/usage)

    static Task<ProviderUsage> FetchCodex()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json");
        return FetchCodex(Http.Client, path, Http.ReportTransportFailure, Http.ReportSuccess);
    }

    internal static async Task<ProviderUsage> FetchCodex(
        HttpClient http, string authPath,
        Action<string> onTransportFailure = null, Action onSuccess = null)
    {
        var usage = new ProviderUsage();
        var auth = CodexUsage.ReadAuth(authPath);
        if (auth.Error != null)
        {
            usage.Error = auth.Error;
            usage.AuthenticationError = auth.AuthenticationError;
            return usage;
        }

        using var req = UsageRequest(auth);
        string body;
        int code;
        try
        {
            using var resp = await http.SendAsync(req);
            code = (int)resp.StatusCode;
            body = await resp.Content.ReadAsStringAsync();
            if (code == 429) usage.RetryAfterSeconds = RetryAfterSeconds(resp);
            onSuccess?.Invoke();
        }
        catch (Exception ex)
        {
            onTransportFailure?.Invoke(ex.Message);
            usage.Error = $"Codex 用量请求失败：{ex.Message}";
            return usage;
        }

        if ((code == 401 || code == 403) && CodexUsage.CanRefresh(auth))
        {
            Log.Write("[usage] codex: usage rejected access token, refreshing");
            auth = await CodexUsage.Refresh(http, auth, authPath);
            if (auth.TransportError) onTransportFailure?.Invoke(auth.Error);
            else if (auth.Error == null) onSuccess?.Invoke();
            if (auth.Error != null)
            {
                usage.Error = auth.Error;
                usage.AuthenticationError = auth.AuthenticationError;
                return usage;
            }
            using var retryReq = UsageRequest(auth);
            try
            {
                using var retry = await http.SendAsync(retryReq);
                code = (int)retry.StatusCode;
                body = await retry.Content.ReadAsStringAsync();
                usage.RetryAfterSeconds = code == 429 ? RetryAfterSeconds(retry) : null;
                onSuccess?.Invoke();
            }
            catch (Exception ex)
            {
                onTransportFailure?.Invoke(ex.Message);
                usage.Error = $"Codex 用量请求失败：{ex.Message}";
                return usage;
            }
        }

        if (code == 429)
        {
            usage.Error = "Codex 用量接口限流";
            usage.RateLimited = true;
            return usage;
        }
        if (code == 401 || code == 403)
        {
            usage.Error = CodexUsage.ExpiredMessage;
            usage.AuthenticationError = true;
            return usage;
        }
        if (code < 200 || code > 299)
        {
            usage.Error = $"Codex 用量接口 HTTP {code}";
            return usage;
        }
        return ParseCodex(body, DateTimeOffset.UtcNow);

        static HttpRequestMessage UsageRequest(CodexUsage.Credential credential)
        {
            var message = new HttpRequestMessage(HttpMethod.Get, CodexUsage.UsageUrl);
            message.Headers.TryAddWithoutValidation("Authorization", $"Bearer {credential.AccessToken}");
            message.Headers.TryAddWithoutValidation("Accept", "application/json");
            message.Headers.TryAddWithoutValidation("User-Agent", "AIClockBridge");
            if (!string.IsNullOrEmpty(credential.AccountId))
                message.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", credential.AccountId);
            return message;
        }
    }

    internal static ProviderUsage ParseCodex(string body, DateTimeOffset now)
    {
        var usage = new ProviderUsage();
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("rate_limit", out var rateLimit))
            {
                usage.Error = "Codex 用量响应解析失败";
                return usage;
            }
            // Codex dropped the 5h window (2026-07): primary_window now carries
            // the weekly (604800s) limit and secondary_window is null. Classify
            // each window by its advertised length instead of trusting the slot.
            foreach (var (slot, fallbackSec) in new[]
                     { ("primary_window", 5.0 * 3600), ("secondary_window", 7.0 * 86400) })
            {
                if (!rateLimit.TryGetProperty(slot, out var w)
                    || w.ValueKind != JsonValueKind.Object) continue;
                var pct = NumberOrNull(w, "used_percent");
                var reset = NumberOrNull(w, "reset_at");
                DateTimeOffset? resetAt = reset.HasValue
                    ? DateTimeOffset.FromUnixTimeSeconds((long)reset.Value) : null;
                var resetMin = ProviderUsage.RemainingMinutes(resetAt, now);
                var windowSec = NumberOrNull(w, "limit_window_seconds") ?? fallbackSec;
                if (windowSec >= 2 * 86400)
                {
                    if (!usage.WeeklyPct.HasValue)
                    {
                        usage.WeeklyPct = pct;
                        usage.WeeklyResetAt = resetAt;
                        usage.WeeklyResetMin = resetMin;
                    }
                }
                else if (!usage.PrimaryPct.HasValue)
                {
                    usage.PrimaryPct = pct;
                    usage.PrimaryResetAt = resetAt;
                    usage.PrimaryResetMin = resetMin;
                }
            }
            if (!HasNumbers(usage))
                usage.Error = "Codex 用量响应里没有额度";
            else
                usage.FetchedAt = now.UtcDateTime;
        }
        catch
        {
            usage.Error = "Codex 用量响应解析失败";
        }
        return usage;
    }

    // MARK: - helpers

    static double? NumberOrNull(JsonElement obj, string key)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.Number)
            return v.GetDouble();
        return null;
    }
}

static class CodexUsage
{
    public const string UsageUrl = "https://chatgpt.com/backend-api/wham/usage";
    public const string TokenUrl = "https://auth.openai.com/oauth/token";
    public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    public const string MissingMessage = "未找到 Codex 登录凭据 (~/.codex/auth.json)";
    public const string ExpiredMessage = "Codex 凭据过期，运行 codex 重新登录";

    public sealed class Credential
    {
        public string AccessToken;
        public string RefreshToken;
        public string AccountId;
        public string IdToken;
        public string Error;
        public bool AuthenticationError;
        public bool TransportError;
    }

    public static Credential ReadAuth(string path)
    {
        var result = new Credential();
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            result.Error = MissingMessage;
            result.AuthenticationError = true;
            return result;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("tokens", out var tokens)
                || tokens.ValueKind != JsonValueKind.Object
                || !tokens.TryGetProperty("access_token", out var accessEl)
                || accessEl.ValueKind != JsonValueKind.String)
            {
                result.Error = MissingMessage;
                result.AuthenticationError = true;
                return result;
            }
            var access = accessEl.GetString();
            if (string.IsNullOrEmpty(access))
            {
                result.Error = MissingMessage;
                result.AuthenticationError = true;
                return result;
            }
            result.AccessToken = access;
            result.RefreshToken = Str(tokens, "refresh_token");
            result.IdToken = Str(tokens, "id_token");
            result.AccountId = Str(tokens, "account_id") ?? AccountIdFromJwt(result.IdToken);
            return result;
        }
        catch
        {
            result.Error = MissingMessage;
            result.AuthenticationError = true;
            return result;
        }
    }

    public static bool CanRefresh(Credential auth) =>
        auth != null && !string.IsNullOrEmpty(auth.RefreshToken);

    public static async Task<Credential> Refresh(HttpClient http, Credential current, string path)
    {
        // Guard against single-use refresh-token reuse when the Codex CLI rotated
        // auth.json concurrently on disk.
        var latest = ReadAuth(path);
        if (latest.Error == null && !string.IsNullOrEmpty(latest.AccessToken)
            && latest.AccessToken != current.AccessToken)
            return latest;

        var result = new Credential();
        if (!CanRefresh(current))
        {
            result.Error = ExpiredMessage;
            result.AuthenticationError = true;
            return result;
        }

        var payload = JsonSerializer.Serialize(new
        {
            client_id = ClientId,
            grant_type = "refresh_token",
            refresh_token = current.RefreshToken,
            scope = "openid profile email",
        });

        string body;
        int code;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, TokenUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await http.SendAsync(req);
            code = (int)resp.StatusCode;
            body = await resp.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            result.Error = "Codex 登录刷新失败：" + ex.Message;
            result.TransportError = true;
            return result;
        }

        if (code < 200 || code >= 300)
        {
            var rejected = IsRejectedOAuthError(body);
            result.Error = rejected ? ExpiredMessage : "Codex 登录刷新失败：HTTP " + code;
            result.AuthenticationError = rejected;
            return result;
        }

        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException)
        {
            result.Error = "Codex 登录刷新响应不是 JSON";
            return result;
        }
        using (doc)
        {
            var access = Str(doc.RootElement, "access_token");
            if (string.IsNullOrEmpty(access))
            {
                result.Error = ExpiredMessage;
                result.AuthenticationError = true;
                return result;
            }
            var refresh = Str(doc.RootElement, "refresh_token") ?? current.RefreshToken;
            var idToken = Str(doc.RootElement, "id_token") ?? current.IdToken;
            try
            {
                WriteTokens(path, current.RefreshToken, access, refresh, idToken);
            }
            catch (Exception ex)
            {
                Log.Write($"[usage] codex: 无法写回 auth.json（{ex.Message}），本次继续使用新令牌");
            }
            result.AccessToken = access;
            result.RefreshToken = refresh;
            result.IdToken = idToken;
            result.AccountId = current.AccountId ?? AccountIdFromJwt(idToken);
            return result;
        }
    }

    public static void WriteTokens(string path, string previousRefresh, string accessToken,
                                   string refreshToken, string idToken)
    {
        var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new InvalidDataException("auth.json 不是对象");
        if (root["tokens"] is not JsonObject tokens)
            throw new InvalidDataException("auth.json 缺少 tokens");
        if ((string)tokens["refresh_token"] != previousRefresh)
            return; // another process already rotated auth.json
        tokens["access_token"] = accessToken;
        tokens["refresh_token"] = refreshToken;
        if (!string.IsNullOrEmpty(idToken)) tokens["id_token"] = idToken;
        root["last_refresh"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("o");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, true);
    }

    static bool IsRejectedOAuthError(string body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            string code = null;
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) code = err.GetString();
                else if (err.ValueKind == JsonValueKind.Object) code = Str(err, "code") ?? Str(err, "error");
            }
            code ??= Str(doc.RootElement, "code");
            return code is "invalid_grant" or "refresh_token_reused"
                or "refresh_token_expired" or "refresh_token_invalidated";
        }
        catch
        {
            return false;
        }
    }

    static string Str(JsonElement obj, string key)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.String)
            return v.GetString();
        return null;
    }

    /// auth.json without a top-level account_id keeps it inside the id_token
    /// JWT claims (https://api.openai.com/auth -> chatgpt_account_id).
    static string AccountIdFromJwt(string jwt)
    {
        if (string.IsNullOrEmpty(jwt)) return null;
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;
        var b64 = parts[1].Replace('-', '+').Replace('_', '/');
        while (b64.Length % 4 != 0) b64 += "=";
        try
        {
            using var doc = JsonDocument.Parse(Convert.FromBase64String(b64));
            if (doc.RootElement.TryGetProperty("https://api.openai.com/auth", out var auth)
                && auth.TryGetProperty("chatgpt_account_id", out var id)
                && id.ValueKind == JsonValueKind.String)
                return id.GetString();
        }
        catch
        {
            // malformed JWT
        }
        return null;
    }
}
