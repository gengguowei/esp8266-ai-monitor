using System.Reflection;
using System.Text.Json;
using AIClockBridge;

Log.ConsoleOnly = true;
var checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
    checks++;
}
var now = DateTime.UtcNow;
var end = now.AddDays(3).ToString("o");
var weekly = GrokUsage.Parse(
    "{\"config\":{\"creditUsagePercent\":42.5,\"currentPeriod\":{\"type\":\"USAGE_PERIOD_TYPE_WEEKLY\",\"end\":\""
    + end + "\"}}}", now);
Check(weekly.PrimaryPct == null && weekly.WeeklyPct == 42.5 && weekly.Period == "week",
    "grok credit percent fills the single weekly window");
Check(weekly.WeeklyResetMin is >= 3 * 24 * 60 - 1 and <= 3 * 24 * 60 + 1, "period end becomes reset minutes");
var monthly = GrokUsage.Parse(
    "{\"creditUsagePercent\":10,\"currentPeriod\":{\"type\":\"USAGE_PERIOD_TYPE_MONTHLY\",\"end\":\""
    + end + "\"}}", now);
Check(monthly.Period == "month" && monthly.WeeklyPct == 10, "monthly period is labeled month");
var legacy = GrokUsage.Parse("{\"config\":{\"monthlyLimit\":{\"val\":2000},\"used\":{\"val\":500}}}", now);
Check(legacy.WeeklyPct == 25 && legacy.Period == "month" && legacy.WeeklyResetMin == null,
    "legacy used/limit derives a monthly percent");
Check(GrokUsage.Parse("not-json", now).WeeklyPct == null, "non-json billing body has no percent");
Check(GrokUsage.Parse("{\"config\":{}}", now).Error != null, "missing percent is an error");
var zero = GrokUsage.Parse("{\"config\":{\"creditUsagePercent\":0,\"currentPeriod\":{\"type\":\"USAGE_PERIOD_TYPE_WEEKLY\"}}}", now);
Check(zero.WeeklyPct == 0, "a real zero percent is kept");
var geminiSummary = GeminiUsage.ParseSummary(
    "{\"groups\":[{\"displayName\":\"Gemini Models\",\"buckets\":["
    + "{\"bucketId\":\"gemini-5h\",\"window\":\"5h\",\"remainingFraction\":0.25,\"resetTime\":\"" + now.AddHours(2).ToString("o") + "\"},"
    + "{\"bucketId\":\"gemini-weekly\",\"window\":\"weekly\",\"remainingFraction\":0.75,\"resetTime\":\"" + end + "\"}"
    + "]}]}", now);
Check(geminiSummary.PrimaryPct == 75 && geminiSummary.WeeklyPct == 25
      && geminiSummary.PrimaryResetMin is >= 119 and <= 121, "gemini summary fills 5h and weekly");
var geminiModels = GeminiUsage.ParseModels(
    "{\"buckets\":["
    + "{\"modelId\":\"gemini-3-flash\",\"remainingFraction\":0.5,\"resetTime\":\"" + now.AddHours(4).ToString("o") + "\"},"
    + "{\"modelId\":\"claude-opus-5-5-high\",\"remainingFraction\":0,\"resetTime\":\"" + now.AddHours(1).ToString("o") + "\"}"
    + "]}", now);
Check(geminiModels.PrimaryPct == 50 && geminiModels.WeeklyPct == null, "gemini model buckets ignore other families");
Check(GeminiUsage.ParseSummary("{\"groups\":[]}", now).Error != null, "summary without a gemini group is an error");
var proSummary = GeminiUsage.ParseSummary(
    "{\"groups\":["
    + "{\"displayName\":\"Gemini Models\",\"buckets\":["
    + "{\"bucketId\":\"gemini-5h\",\"remainingFraction\":0.859,\"resetTime\":\"" + now.AddHours(2).ToString("o") + "\"},"
    + "{\"bucketId\":\"gemini-weekly\",\"remainingFraction\":0.96,\"resetTime\":\"" + end + "\"}]},"
    + "{\"displayName\":\"Gemini 4 Argon\",\"buckets\":["
    + "{\"bucketId\":\"gemini-argon-wtu-weekly\",\"remainingFraction\":1,\"resetTime\":\"" + end + "\"}]}"
    + "]}", now);
Check(proSummary.PrimaryPct > 14 && proSummary.PrimaryPct < 14.2
      && proSummary.WeeklyPct > 3.9 && proSummary.WeeklyPct < 4.1,
    "pro summary keeps Gemini Models and ignores the argon pool");
var caseSummary = GeminiUsage.ParseSummary(
    "{\"groups\":[{\"displayName\":\"Gemini Models\",\"buckets\":["
    + "{\"bucketId\":\"GEMINI-5H\",\"remainingFraction\":0.5,\"resetTime\":\"" + now.AddHours(1).ToString("o") + "\"},"
    + "{\"bucketId\":\"GEMINI-WEEKLY\",\"remainingFraction\":0.75,\"resetTime\":\"" + end + "\"}"
    + "]}]}", now);
Check(caseSummary.PrimaryPct == 50 && caseSummary.WeeklyPct == 25,
    "summary bucketId match is case-insensitive");
var noResetModel = GeminiUsage.ParseModels(
    "{\"buckets\":[{\"modelId\":\"gemini-3-flash\",\"remainingFraction\":0.4}]}", now);
Check(noResetModel.PrimaryPct > 59.9 && noResetModel.PrimaryPct < 60.1 && noResetModel.PrimaryResetMin == null,
    "model bucket without resetTime still reports percentage");
var authDir = Directory.CreateTempSubdirectory("aiclock-grok-auth-").FullName;
try
{
    var authPath = Path.Combine(authDir, "auth.json");
    var past = now.AddHours(-1).ToString("o");
    var future = now.AddHours(2).ToString("o");
    File.WriteAllText(authPath, "{\"https://auth.x.ai::client\":{\"key\":\"access\",\"refresh_token\":\"refresh\",\"oidc_client_id\":\"client\",\"oidc_issuer\":\"https://auth.x.ai\",\"expires_at\":\"" + past + "\"}}");
    var refreshable = GrokUsage.ReadAuth(authPath, now);
    Check(refreshable.Error == null && refreshable.NeedsRefresh && refreshable.ClientId == "client",
        "expired access token with a refresh token is refreshed, not a new login");
    File.WriteAllText(authPath, "{\"https://auth.x.ai::client\":{\"key\":\"access\",\"expires_at\":\"" + past + "\"}}");
    Check(GrokUsage.ReadAuth(authPath, now).Error == GrokUsage.ExpiredMessage,
        "expired access token without a refresh token asks for login");
    File.WriteAllText(authPath, "{\"https://auth.x.ai::client\":{\"key\":\"access\",\"refresh_token\":\"refresh\",\"oidc_client_id\":\"client\",\"oidc_issuer\":\"https://auth.x.ai\",\"expires_at\":\"" + now.AddSeconds(30).ToString("o") + "\"}}");
    Check(GrokUsage.ReadAuth(authPath, now).NeedsRefresh,
        "token expiring within 90s is proactively refreshed");
    File.WriteAllText(authPath,
        "{\"expired\":{\"key\":\"old\",\"expires_at\":\"" + past + "\"},"
        + "\"valid\":{\"key\":\"good\",\"expires_at\":\"" + future + "\"}}");
    var picked = GrokUsage.ReadAuth(authPath, now);
    Check(picked.Error == null && picked.AccessToken == "good",
        "multi-entry auth.json prefers valid entry over expired one");
}
finally { Directory.Delete(authDir, true); }
var cachedReading = new ProviderUsage
{
    PrimaryPct = 50, WeeklyPct = 25, FromCache = true, FetchedAt = now.AddMinutes(-40),
    WeeklyResetAt = now.AddMinutes(100),
};
Check(cachedReading.RemainingWeeklyMinutes(now.AddMinutes(30)) == 70,
    "live countdown decreases as time advances");

// No user log/config/network access: use absent test paths and skip auto-refresh.
var absent = Path.Combine(Path.GetTempPath(), "aiclock-test-" + Guid.NewGuid());
var service = new StatusService(absent, absent, absent);
service.RecordEvent("claude", "SessionStart", sessionId: "a");
Check(service.Snapshot().Claude.Status == "idle", "desktop session idle without logs");
service.RecordEvent("claude", "UserPromptSubmit", sessionId: "a");
service.RecordEvent("claude", "UserPromptSubmit", sessionId: "b");
service.RecordEvent("claude", "Stop", sessionId: "a");
Check(service.Snapshot().Claude.Status == "working", "one stop cannot hide other work");
service.RecordEvent("claude", "PermissionRequest", sessionId: "b");
Check(service.Snapshot().Claude.NeedsInput, "permission needs input");
service.RecordEvent("claude", "PostToolUse", sessionId: "b");
Check(!service.Snapshot().Claude.NeedsInput, "tool completion clears permission");
service.RecordEvent("claude", "Notification", "idle_prompt", "b");
Check(!service.Snapshot().Claude.NeedsInput, "idle notification is not permission");
service.RecordEvent("claude", "StopFailure", sessionId: "b");
Check(service.Snapshot().Claude.Status == "idle", "failed turn ends working");
service.RecordEvent("claude", "SessionEnd", sessionId: "a");
service.RecordEvent("claude", "SessionEnd", sessionId: "b");
Check(service.Snapshot().Claude.Status == "offline", "all sessions ended");
service.RecordEvent("codex", "PreToolUse");
Check(service.Snapshot().Codex.Status == "working", "legacy hooks remain supported");
var workNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
Check(StatusService.IsFreshWork("working", workNow, true, false, workNow + 5),
    "a tool that just returned is still working");
Check(!StatusService.IsFreshWork("working", workNow, true, false, workNow + 30),
    "a returned tool does not stay working");
Check(!StatusService.IsFreshWork("working", workNow, false, false, workNow + 60),
    "a prompt with no tool call does not stay working");
Check(StatusService.IsFreshWork("working", workNow, false, true, workNow + 120),
    "a tool that has not returned stays working");

// A completed transcript corrects a lost Stop, even if metadata touches the file.
var transcriptDir = Path.Combine(Path.GetTempPath(), "aiclock-status-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(transcriptDir);
try
{
    var completed = new StatusService(transcriptDir, absent, absent);
    completed.RecordEvent("claude", "PreToolUse", sessionId: "completed");
    Thread.Sleep(10);
    var record = JsonSerializer.Serialize(new { type = "assistant", sessionId = "completed",
        timestamp = DateTimeOffset.UtcNow.ToString("o"), message = new { stop_reason = "end_turn" } });
    File.WriteAllText(Path.Combine(transcriptDir, "session.jsonl"), record + "\n"
        + "{\"type\":\"metadata\"}\n");
    Check(completed.Snapshot().Claude.Status == "idle", "end_turn corrects lost Stop despite fresh mtime");
    completed.RecordEvent("claude", "UserPromptSubmit", sessionId: "other");
    Check(completed.Snapshot().Claude.Status == "working", "completed transcript cannot stop another active session");
    completed.RecordEvent("claude", "Stop", sessionId: "other");
    Check(completed.Snapshot().Claude.Status == "idle", "all idle sessions suppress recent log mtime");
    completed.RecordEvent("claude", "UserPromptSubmit", sessionId: "other");
    completed.RecordEvent("claude", "Notification", "idle_prompt", "other");
    Check(completed.Snapshot().Claude.Status == "idle", "native idle notification ends a missing Stop");
}
finally { Directory.Delete(transcriptDir, true); }

// Bypass constructor to avoid loading real persisted settings in this unit test.
var fetcher = (UsageFetcher)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(UsageFetcher));
void Set(string field, object value) => typeof(UsageFetcher).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fetcher, value);
Set("_lock", new object()); Set("_claude", cachedReading); Set("_codex", new ProviderUsage()); Set("_gemini", new ProviderUsage());
service.Usage = fetcher;
using var status = JsonDocument.Parse(service.Snapshot().ToJson());
Check(status.RootElement.GetProperty("grok").GetProperty("five_hour_pct").GetDouble() == 50,
    "cached percentage remains available for firmware");
Set("_claude", zero);
Check(service.Snapshot().Claude.SevenDayPct == 0 && service.Snapshot().Claude.FiveHourPct == null
      && service.Snapshot().Claude.Period == "week", "fresh zero credit percent forwarded to firmware");

// Codex live weekly-only must overwrite any stale 5h reading from session logs;
// Codex authentication error must clear old quota.
var codexDir = Path.Combine(Path.GetTempPath(), "aiclock-codex-" + Guid.NewGuid().ToString("N"));
var dayDir = Path.Combine(codexDir, $"{DateTime.Today.Year:D4}", $"{DateTime.Today.Month:D2}", $"{DateTime.Today.Day:D2}");
Directory.CreateDirectory(dayDir);
try
{
    var tokenCountLine = JsonSerializer.Serialize(new
    {
        timestamp = DateTimeOffset.UtcNow.ToString("o"),
        payload = new
        {
            type = "token_count",
            rate_limits = new
            {
                primary = new { used_percent = 33.0, window_minutes = 300, resets_at = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds() },
                secondary = new { used_percent = 12.0, window_minutes = 10080, resets_at = DateTimeOffset.UtcNow.AddDays(4).ToUnixTimeSeconds() },
            }
        }
    });
    File.WriteAllText(Path.Combine(dayDir, "session.jsonl"), tokenCountLine + "\n");
    var codexSvc = new StatusService(absent, codexDir, absent) { Usage = fetcher };
    Set("_codex", new ProviderUsage { WeeklyPct = 44, WeeklyResetAt = DateTimeOffset.UtcNow.AddDays(3), FetchedAt = DateTime.UtcNow });
    var codexSnap = codexSvc.Snapshot();
    Check(codexSnap.Codex.PrimaryPct == null && codexSnap.Codex.WeeklyPct == 44,
        "live weekly-only codex replaces stale log 5h window");
    Set("_codex", new ProviderUsage { Error = "expired", AuthenticationError = true });
    var codexAuthSnap = codexSvc.Snapshot();
    Check(codexAuthSnap.Codex.PrimaryPct == null && codexAuthSnap.Codex.WeeklyPct == null,
        "codex auth error clears stale session-log quota");
}
finally { Directory.Delete(codexDir, true); }

// Codex parsing & Merge behavior.
var codexParsed = UsageFetcher.ParseCodex(
    "{\"rate_limit\":{\"primary_window\":{\"used_percent\":18,\"limit_window_seconds\":604800,\"reset_at\":"
    + (DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds()) + "},\"secondary_window\":null}}", now);
Check(codexParsed.PrimaryPct == null && codexParsed.WeeklyPct == 18 && codexParsed.WeeklyResetAt.HasValue,
    "codex weekly-only response maps to WeeklyPct with ResetAt");
var codexEmpty = UsageFetcher.ParseCodex("{\"rate_limit\":{}}", now);
Check(codexEmpty.Error != null && !codexEmpty.FetchedAt.HasValue,
    "empty codex rate_limit returns error without FetchedAt");
var mergedTransient = UsageFetcher.Merge(
    new ProviderUsage { WeeklyPct = 20, WeeklyResetAt = now.AddHours(5), FetchedAt = now },
    new ProviderUsage { Error = "HTTP 429", RateLimited = true });
Check(mergedTransient.WeeklyPct == 20 && mergedTransient.FromCache && mergedTransient.WeeklyResetAt == now.AddHours(5),
    "transient error preserves old numbers, ResetAt, and FromCache");
var mergedAuth = UsageFetcher.Merge(
    new ProviderUsage { WeeklyPct = 20, FetchedAt = now },
    new ProviderUsage { Error = "expired", AuthenticationError = true });
Check(mergedAuth.WeeklyPct == null && mergedAuth.AuthenticationError,
    "authentication error clears old numbers");

// Gemini EnsureAccess reuses stored non-expired AccessToken without network.
var storedGemini = new GeminiUsage.Credential
{
    AccessToken = "stored-access",
    RefreshToken = "refresh-tok",
    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
};
var ensuredGemini = await GeminiUsage.EnsureAccess(new System.Net.Http.HttpClient(), storedGemini);
Check(ensuredGemini.AccessToken == "stored-access" && !ensuredGemini.RefreshedNetwork,
    "EnsureAccess reuses non-expired stored access token without network");

TimeSpan Interval(string name) => (TimeSpan)typeof(UsageFetcher)
    .GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
Check(Interval("NetworkFetchInterval") >= TimeSpan.FromSeconds(120), "auto network cadence not accelerated");
Check(Interval("MinFetchInterval") <= Interval("NetworkFetchInterval"),
    "manual refresh floor no slower than the auto cadence");
Check(Interval("RateLimitBackoff") > Interval("NetworkFetchInterval"), "429 backoff outlasts the normal cadence");

// Autostart: pure helpers only. The registry side is deliberately untested -
// this suite must not write to the user's HKCU.
Check(AutoStart.FormatCommand(@"C:\Program Files\AI\AIClockBridge.exe")
    == "\"C:\\Program Files\\AI\\AIClockBridge.exe\" --autostart",
    "run command is quoted and carries the autostart flag");
Check(AutoStart.ExtractExePath("\"C:\\a b\\x.exe\" --autostart") == @"C:\a b\x.exe",
    "quoted path with args");
Check(AutoStart.ExtractExePath(@"C:\a\x.exe --autostart") == @"C:\a\x.exe", "unquoted path with args");
Check(AutoStart.ExtractExePath(@"C:\a\x.exe") == @"C:\a\x.exe", "bare path");
Check(AutoStart.ExtractExePath("") == "" && AutoStart.ExtractExePath("   ") == "", "empty command");
Check(AutoStart.ExtractExePath(AutoStart.FormatCommand(@"C:\a b\x.exe")) == @"C:\a b\x.exe",
    "format and extract round-trip");
Check(AutoStart.SamePath(@"C:\A\X.EXE", @"c:\a\x.exe"), "path compare is case-insensitive");
Check(!AutoStart.SamePath(@"C:\AIClockBridge-0.4.13-Windows-x64\x.exe",
                          @"C:\AIClockBridge-0.4.14-Windows-x64\x.exe"),
    "a version bump counts as moved, so SelfHeal repoints");
Check(!AutoStart.SamePath("", @"C:\a\x.exe"), "empty path never matches");
Check(AutoStart.ApprovedByWindows(null) && AutoStart.ApprovedByWindows(Array.Empty<byte>()),
    "missing StartupApproved value means enabled");
Check(AutoStart.ApprovedByWindows(new byte[] { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }),
    "0x02 blob is enabled");
Check(!AutoStart.ApprovedByWindows(new byte[] { 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }),
    "0x03 blob means disabled in Task Manager");
Check(!AutoStart.ApprovedByWindows(new byte[] { 0x07, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }),
    "0x07 blob is disabled too");
Check(AutoStart.IsRegistrablePath(@"C:\a\AIClockBridge.exe"), "published exe is registrable");
Check(!AutoStart.IsRegistrablePath(@"C:\Program Files\dotnet\dotnet.exe"),
    "dotnet muxer refused - `dotnet run` must not register itself");
Check(!AutoStart.IsRegistrablePath("") && !AutoStart.IsRegistrablePath(@"C:\a\thing.dll"),
    "empty and non-exe paths refused");

// WinINET proxy parsing. The bug this guards: HttpClient caches the system
// proxy for the life of the process, so a proxy client toggled while the bridge
// runs strands every outbound request (Codex quota + stock quotes) until a
// restart. SystemProxy re-reads these values on each client rebuild.
Check(SystemProxy.ParseProxyServer("127.0.0.1:10809", "https") == "127.0.0.1:10809",
    "bare host:port applies to every scheme");
Check(SystemProxy.ParseProxyServer("http=127.0.0.1:1080;https=127.0.0.1:1081;socks=127.0.0.1:1082", "https")
      == "127.0.0.1:1081", "per-scheme list picks https");
Check(SystemProxy.ParseProxyServer("http=127.0.0.1:1080;socks=127.0.0.1:1082", "https") == "",
    "no https entry means no https proxy");
Check(SystemProxy.ParseProxyServer("HTTPS=127.0.0.1:1081", "https") == "127.0.0.1:1081",
    "scheme match is case-insensitive");
Check(SystemProxy.ParseProxyServer("", "https") == ""
      && SystemProxy.ParseProxyServer(null, "https") == "", "empty settings mean no proxy");
Check(SystemProxy.Normalize("127.0.0.1:10809") == "http://127.0.0.1:10809",
    "bare endpoint gets a scheme WebProxy can parse");
Check(SystemProxy.Normalize("http://127.0.0.1:10809") == "http://127.0.0.1:10809",
    "an endpoint that already has a scheme is left alone");

// CJK stock name strips over the serial link (so a USB-only device is not stuck
// showing bare codes just because it has no WiFi).
const int NameW = 156, NameH = 16, Strips = 3;
var stripBytes = NameW * 2 * NameH;
var namesBlob = new byte[1 + Strips * stripBytes];
namesBlob[0] = Strips;
new Random(7).NextBytes(namesBlob.AsSpan(1));
var frames = StockNameFrames.Build(namesBlob, 4, NameW, NameH);
Check(frames.Count == 1 + Strips * NameH, "one header plus one frame per pixel row");
Check(frames[0] == "#NAMES 4 3", "header carries the revision and strip count");
// The firmware splits on newline into char serialLine[1600] and drops anything
// longer, so this is a hard cross-boundary limit, not a style preference.
Check(frames.All(f => f.Length < 1500), "every frame fits the firmware's 1600-byte line buffer");
Check(frames.Skip(1).All(f => f.StartsWith("#NAMEROW 4 ")), "rows are tagged with the revision");
// A row must survive base64 exactly, or the strip renders as garbage pixels.
var firstRow = frames[1]["#NAMEROW 4 0 0 ".Length..];
var decoded = Convert.FromBase64String(firstRow);
Check(decoded.Length == NameW * 2, "a frame carries exactly one pixel row");
Check(decoded.SequenceEqual(namesBlob.Skip(1).Take(NameW * 2)), "pixel row round-trips through base64");
var lastRow = frames[^1];
Check(lastRow.StartsWith($"#NAMEROW 4 {Strips - 1} {NameH - 1} "), "last frame is the last row of the last strip");
Check(StockNameFrames.Build(new byte[] { 3, 0, 0 }, 1, NameW, NameH).Count == 0,
    "a truncated blob (render still in flight) produces nothing");
Check(StockNameFrames.Build(null, 1, NameW, NameH).Count == 0
      && StockNameFrames.Build(new byte[] { 0 }, 1, NameW, NameH).Count == 0,
    "no strips rendered means nothing to send");

var live = new ProviderUsage { PrimaryPct = 70, WeeklyPct = 70, FetchedAt = now };
var apiErr = new ProviderUsage { Error = "用量请求失败" };
Check(UsageFetcher.HasNumbers(live) && !UsageFetcher.HasNumbers(apiErr)
      && !UsageFetcher.HasNumbers(null), "a reading counts only when it carries a percentage");

// Credential notice: only while the user is actually left without a quota.
const string authErr = "Grok 登录已过期，请运行 grok login";
var cachedQuota = new ProviderUsage { PrimaryPct = 50, WeeklyPct = 50, FromCache = true, FetchedAt = now };
var bareError = new ProviderUsage { Error = authErr };
Check(!UsageFetcher.AuthNoticeDue(null, apiErr, now, null), "no auth error, no notice");
Check(!UsageFetcher.AuthNoticeDue(authErr, cachedQuota, now, null),
    "a cached reading still covers the quota, so a dead login is not nagged");
Check(UsageFetcher.AuthNoticeDue(authErr, bareError, now, null),
    "dead login with no cached percentage notifies");
Check(!UsageFetcher.AuthNoticeDue(authErr, bareError, now, now.AddHours(-23)),
    "notice is not repeated within a day");
Check(UsageFetcher.AuthNoticeDue(authErr, bareError, now, now.AddHours(-24)),
    "a persisting failure is re-announced daily");
TimeSpan Span(string name) => (TimeSpan)typeof(UsageFetcher)
    .GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

// Network gates are per provider. A shared pair let a chatgpt.com 429 - whose
// Retry-After can be hours - strand the Claude OAuth fetch on the Desktop cache
// for that whole window, with re-logging in and the tray's "刷新" both powerless
// to bring the live reading back.
var gateType = typeof(UsageFetcher).GetNestedType("Gate", BindingFlags.NonPublic)!;
object NewGate() => Activator.CreateInstance(gateType, nonPublic: true)!;
void GateAdvance(object g, DateTime at, ProviderUsage result) =>
    gateType.GetMethod("Advance")!.Invoke(g, new object[] { at, result });
bool GateDue(object g, DateTime at, bool userInitiated) =>
    (bool)gateType.GetMethod("Due")!.Invoke(g, new object[] { at, userInitiated })!;
DateTime GateNextAllowed(object g) => (DateTime)gateType.GetField("NextAllowed")!.GetValue(g)!;

var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
var throttled = new ProviderUsage { RateLimited = true, RetryAfterSeconds = 7200 };
var ok = new ProviderUsage { PrimaryPct = 10, FetchedAt = t0 };

var codexGate = NewGate();
var claudeGate = NewGate();
GateAdvance(codexGate, t0, throttled);
GateAdvance(claudeGate, t0, ok);
Check(GateDue(claudeGate, t0 + Span("MinFetchInterval"), userInitiated: true),
    "one vendor's 429 leaves the other vendor's gate alone");
Check(!GateDue(codexGate, t0 + Span("MinFetchInterval"), userInitiated: true),
    "the throttled vendor does stay held back");
Check(GateNextAllowed(codexGate) <= t0 + Span("MaxBackoff"),
    "an absurd Retry-After is capped, not obeyed for hours");
Check(GateNextAllowed(NewGate()) == DateTime.MinValue
      && GateDue(NewGate(), t0, userInitiated: false), "a fresh gate is open");

var plainLimit = NewGate();
GateAdvance(plainLimit, t0, new ProviderUsage { RateLimited = true });
Check(GateNextAllowed(plainLimit) == t0 + Span("RateLimitBackoff"),
    "a 429 with no Retry-After still backs off by the default");

// A-share trading days: the bridge owns the holiday table; the firmware owns
// the intraday windows. Dates from the 2026 SSE/SZSE closure notice.
bool Trading(int y, int m, int d) => ChinaMarketCalendar.IsTradingDay(new DateOnly(y, m, d));
Check(Trading(2026, 10, 9), "2026-10-09 Fri is a trading day");
Check(!Trading(2026, 10, 1) && !Trading(2026, 10, 2) && !Trading(2026, 10, 5)
      && !Trading(2026, 10, 6) && !Trading(2026, 10, 7), "National Day weekdays closed");
Check(Trading(2026, 10, 8), "reopens Thu 2026-10-08");
Check(!Trading(2026, 10, 10), "make-up working Saturday is still closed");
Check(!Trading(2026, 1, 1) && !Trading(2026, 1, 2) && Trading(2026, 1, 5), "New Year");
Check(new[] { 16, 17, 18, 19, 20, 23 }.All(d => !Trading(2026, 2, d)) && Trading(2026, 2, 24),
    "Spring Festival closes Feb 16-23, reopens Feb 24");
Check(!Trading(2026, 4, 6) && Trading(2026, 4, 7), "Qingming");
Check(!Trading(2026, 5, 1) && !Trading(2026, 5, 4) && !Trading(2026, 5, 5) && Trading(2026, 5, 6), "Labour Day");
Check(!Trading(2026, 6, 19) && Trading(2026, 6, 22), "Dragon Boat");
Check(!Trading(2026, 9, 25) && Trading(2026, 9, 28), "Mid-Autumn");
Check(ChinaMarketCalendar.HasYear(2026) && !ChinaMarketCalendar.HasYear(2099), "table coverage reported");
Check(Trading(2099, 1, 1) == (new DateOnly(2099, 1, 1).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)),
    "uncovered year falls back to the weekday rule");
// The date is Beijing's, not UTC's: 2026-10-07 16:30Z is already Oct 8 00:30 in Beijing.
var oct7utcEvening = new DateTimeOffset(2026, 10, 7, 16, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
Check(ChinaMarketCalendar.BeijingDate(oct7utcEvening) == new DateOnly(2026, 10, 8)
      && ChinaMarketCalendar.IsTradingDay(oct7utcEvening), "trading day uses the Beijing date");
var snapForDay = service.Snapshot();
snapForDay.Ts = new DateTimeOffset(2026, 10, 6, 2, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
using (var holidayJson = JsonDocument.Parse(snapForDay.ToJson()))
    Check(!holidayJson.RootElement.GetProperty("cn_trading_day").GetBoolean(), "/status reports a holiday");
snapForDay.Ts = new DateTimeOffset(2026, 10, 9, 2, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
using (var tradingJson = JsonDocument.Parse(snapForDay.ToJson()))
    Check(tradingJson.RootElement.GetProperty("cn_trading_day").GetBoolean(), "/status reports a trading day");

// End-to-end HTTP flow tests via MockHttpHandler (offline, temp auth files only).
var e2eDir = Directory.CreateTempSubdirectory("aiclock-e2e-").FullName;
try
{
    var okFuture = DateTimeOffset.UtcNow.AddHours(2).ToString("o");
    var periodEnd = DateTimeOffset.UtcNow.AddDays(3).ToString("o");
    static System.Net.Http.HttpResponseMessage JsonResp(System.Net.HttpStatusCode code, string json, int? retryAfterSec = null)
    {
        var r = new System.Net.Http.HttpResponseMessage(code)
        {
            Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        if (retryAfterSec.HasValue)
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSec.Value));
        return r;
    }

    // 1. Grok E2E: 401 -> OIDC discovery + refresh -> write auth.json -> retry 200;
    //    second refresh for same issuer skips discovery.
    var grokAuthPath = Path.Combine(e2eDir, "grok-auth.json");
    File.WriteAllText(grokAuthPath,
        "{\"entry\":{\"key\":\"old-tok\",\"refresh_token\":\"grok-ref\",\"oidc_client_id\":\"cid\",\"oidc_issuer\":\"https://grok-e2e.test\",\"expires_at\":\""
        + okFuture + "\"}}");
    var grokCalls = new List<string>();
    var grokHandler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        grokCalls.Add(url);
        if (url.EndsWith("/.well-known/openid-configuration"))
            return JsonResp(System.Net.HttpStatusCode.OK, "{\"token_endpoint\":\"https://grok-e2e.test/custom/token\"}");
        if (url == "https://grok-e2e.test/custom/token")
            return JsonResp(System.Net.HttpStatusCode.OK, "{\"access_token\":\"new-tok\",\"refresh_token\":\"grok-ref-2\",\"expires_in\":3600}");
        if (url == GrokUsage.BillingUrl)
        {
            var bearer = req.Headers.Authorization?.Parameter;
            return bearer == "new-tok"
                ? JsonResp(System.Net.HttpStatusCode.OK, "{\"config\":{\"creditUsagePercent\":37.5,\"currentPeriod\":{\"type\":\"USAGE_PERIOD_TYPE_WEEKLY\",\"end\":\"" + periodEnd + "\"}}}")
                : JsonResp(System.Net.HttpStatusCode.Unauthorized, "{\"error\":\"expired\"}");
        }
        throw new InvalidOperationException("Unexpected Grok URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(grokHandler))
    {
        var res = await UsageFetcher.FetchGrok(http, grokAuthPath);
        Check(res.Error == null && res.WeeklyPct == 37.5, "Grok E2E 401 refreshes token and succeeds on retry");
        Check(File.ReadAllText(grokAuthPath).Contains("new-tok"), "Grok E2E writes refreshed token back to auth.json");
        var discoCount1 = grokCalls.Count(u => u.Contains("openid-configuration"));
        Check(discoCount1 == 1, "Grok E2E queries discovery once");
        // Force another 401: discovery must now come from cache.
        File.WriteAllText(grokAuthPath,
            "{\"entry\":{\"key\":\"stale-tok\",\"refresh_token\":\"grok-ref-2\",\"oidc_client_id\":\"cid\",\"oidc_issuer\":\"https://grok-e2e.test\",\"expires_at\":\""
            + okFuture + "\"}}");
        var res2 = await UsageFetcher.FetchGrok(http, grokAuthPath);
        Check(res2.Error == null && grokCalls.Count(u => u.Contains("openid-configuration")) == 1,
            "Grok E2E caches OIDC token_endpoint across refreshes");
    }

    // Grok E2E: 401 -> refresh -> retry returns 429 with Retry-After, and retry transport throw.
    File.WriteAllText(grokAuthPath,
        "{\"entry\":{\"key\":\"old-tok\",\"refresh_token\":\"grok-ref\",\"oidc_client_id\":\"cid\",\"oidc_issuer\":\"https://grok-e2e.test\",\"expires_at\":\""
        + okFuture + "\"}}");
    var grok429Handler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        if (url == "https://grok-e2e.test/custom/token")
            return JsonResp(System.Net.HttpStatusCode.OK, "{\"access_token\":\"new-tok\",\"expires_in\":3600}");
        if (url == GrokUsage.BillingUrl)
            return req.Headers.Authorization?.Parameter == "new-tok"
                ? JsonResp(System.Net.HttpStatusCode.TooManyRequests, "{}", retryAfterSec: 420)
                : JsonResp(System.Net.HttpStatusCode.Unauthorized, "{}");
        throw new InvalidOperationException("Unexpected URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(grok429Handler))
    {
        var res = await UsageFetcher.FetchGrok(http, grokAuthPath);
        Check(res.RateLimited && res.RetryAfterSeconds == 420, "Grok E2E retry 429 preserves Retry-After");
    }

    var transportFailCount = 0;
    var grokThrowHandler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        if (url == "https://grok-e2e.test/custom/token")
            return JsonResp(System.Net.HttpStatusCode.OK, "{\"access_token\":\"new-tok\",\"expires_in\":3600}");
        if (url == GrokUsage.BillingUrl)
        {
            if (req.Headers.Authorization?.Parameter == "new-tok")
                throw new System.Net.Http.HttpRequestException("simulated drop");
            return JsonResp(System.Net.HttpStatusCode.Unauthorized, "{}");
        }
        throw new InvalidOperationException("Unexpected URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(grokThrowHandler))
    {
        var res = await UsageFetcher.FetchGrok(http, grokAuthPath, _ => transportFailCount++);
        Check(res.Error != null && transportFailCount == 1,
            "Grok E2E retry transport failure returns error and reports transport failure");
    }

    var grokBadJsonHandler = new MockHttpHandler(_ =>
        new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        { Content = new System.Net.Http.StringContent("<html>bad</html>") });
    using (var http = new System.Net.Http.HttpClient(grokBadJsonHandler))
    {
        var r = await GrokUsage.Refresh(http, new GrokUsage.Credential
        {
            RefreshToken = "r", ClientId = "c", Issuer = "https://grok-e2e.test"
        }, grokAuthPath);
        Check(r.Error != null && !r.AuthenticationError, "Grok Refresh handles non-JSON 200 without throwing");
    }

    // 2. Gemini E2E: project cache, 401 on SummaryUrl, 401 on LoadProject, 429 Retry-After, ModelsUrl fallback.
    GeminiUsage.InvalidateCache();
    GeminiUsage.Credential ReadStoredGemini(string access = "gem-access-1") => new()
    {
        AccessToken = access,
        RefreshToken = "gem-ref-e2e",
        ClientId = "test-client-id",
        ClientSecret = "test-client-secret",
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
    };
    var resolvedFromStored = GeminiUsage.ResolveOAuthClient(new GeminiUsage.Credential
    {
        ClientId = "stored-id",
        ClientSecret = "stored-sec",
    });
    Check(resolvedFromStored.ClientId == "stored-id" && resolvedFromStored.ClientSecret == "stored-sec",
        "ResolveOAuthClient prefers explicit credential values");
    var gemLoadCount = 0;
    var gemHappyHandler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        if (url == GeminiUsage.LoadUrl) { gemLoadCount++; return JsonResp(System.Net.HttpStatusCode.OK, "{\"cloudaicompanionProject\":\"proj-123\"}"); }
        if (url == GeminiUsage.SummaryUrl)
            return JsonResp(System.Net.HttpStatusCode.OK,
                "{\"groups\":[{\"displayName\":\"Gemini Models\",\"buckets\":[{\"bucketId\":\"gemini-5h\",\"remainingFraction\":0.8,\"resetTime\":\"" + okFuture + "\"}]}]}");
        throw new InvalidOperationException("Unexpected Gemini URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(gemHappyHandler))
    {
        var g1 = await UsageFetcher.FetchGemini(http, () => ReadStoredGemini());
        var g2 = await UsageFetcher.FetchGemini(http, () => ReadStoredGemini());
        Check(g1.PrimaryPct > 19.9 && g1.PrimaryPct < 20.1 && g2.PrimaryPct > 19.9, "Gemini E2E happy path parses quota");
        Check(gemLoadCount == 1, "Gemini E2E caches project across calls for same refresh token");
    }

    GeminiUsage.InvalidateCache();
    var gem401SummaryHandler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        var bearer = req.Headers.Authorization?.Parameter;
        if (url == GeminiUsage.TokenUrl)
            return JsonResp(System.Net.HttpStatusCode.OK, "{\"access_token\":\"gem-fresh\",\"expires_in\":3600}");
        if (url == GeminiUsage.LoadUrl)
            return JsonResp(System.Net.HttpStatusCode.OK, "{\"cloudaicompanionProject\":\"proj-123\"}");
        if (url == GeminiUsage.SummaryUrl)
            return bearer == "gem-fresh"
                ? JsonResp(System.Net.HttpStatusCode.OK, "{\"groups\":[{\"buckets\":[{\"bucketId\":\"gemini-weekly\",\"remainingFraction\":0.5,\"resetTime\":\"" + periodEnd + "\"}]}]}")
                : JsonResp(System.Net.HttpStatusCode.Unauthorized, "{}");
        throw new InvalidOperationException("Unexpected Gemini URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(gem401SummaryHandler))
    {
        var g = await UsageFetcher.FetchGemini(http, () => ReadStoredGemini("gem-stale"));
        Check(g.Error == null && g.WeeklyPct == 50, "Gemini E2E 401 on SummaryUrl refreshes token and succeeds");
    }

    GeminiUsage.InvalidateCache();
    var gem401ProjHandler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        var bearer = req.Headers.Authorization?.Parameter;
        if (url == GeminiUsage.TokenUrl)
            return JsonResp(System.Net.HttpStatusCode.OK, "{\"access_token\":\"gem-fresh-2\",\"expires_in\":3600}");
        if (url == GeminiUsage.LoadUrl)
            return bearer == "gem-fresh-2"
                ? JsonResp(System.Net.HttpStatusCode.OK, "{\"cloudaicompanionProject\":\"proj-ok\"}")
                : JsonResp(System.Net.HttpStatusCode.Unauthorized, "{}");
        if (url == GeminiUsage.SummaryUrl)
            return JsonResp(System.Net.HttpStatusCode.OK, "{\"groups\":[{\"buckets\":[{\"bucketId\":\"gemini-5h\",\"remainingFraction\":0.9,\"resetTime\":\"" + okFuture + "\"}]}]}");
        throw new InvalidOperationException("Unexpected Gemini URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(gem401ProjHandler))
    {
        var g = await UsageFetcher.FetchGemini(http, () => ReadStoredGemini("gem-stale"));
        Check(g.Error == null && g.PrimaryPct > 9.9 && g.PrimaryPct < 10.1,
            "Gemini E2E 401 on LoadProject refreshes token instead of swallowing");
    }

    GeminiUsage.InvalidateCache();
    var gem429Handler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        if (url == GeminiUsage.LoadUrl) return JsonResp(System.Net.HttpStatusCode.OK, "{}");
        if (url == GeminiUsage.SummaryUrl) return JsonResp(System.Net.HttpStatusCode.TooManyRequests, "{}", retryAfterSec: 180);
        throw new InvalidOperationException("Unexpected URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(gem429Handler))
    {
        var g = await UsageFetcher.FetchGemini(http, () => ReadStoredGemini());
        Check(g.RateLimited && g.RetryAfterSeconds == 180, "Gemini E2E 429 preserves Retry-After");
    }

    GeminiUsage.InvalidateCache();
    var gemFallbackErrHandler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        if (url == GeminiUsage.LoadUrl) return JsonResp(System.Net.HttpStatusCode.OK, "{}");
        if (url == GeminiUsage.SummaryUrl) return JsonResp(System.Net.HttpStatusCode.OK, "{\"groups\":[]}");
        if (url == GeminiUsage.ModelsUrl) return JsonResp(System.Net.HttpStatusCode.InternalServerError, "{}");
        throw new InvalidOperationException("Unexpected URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(gemFallbackErrHandler))
    {
        var g = await UsageFetcher.FetchGemini(http, () => ReadStoredGemini());
        Check(g.Error != null && g.Error.Contains("HTTP 500"), "Gemini E2E preserves fallback diagnostic error");
    }
    GeminiUsage.InvalidateCache();

    // 3. Codex E2E: 429 Retry-After, 401 refresh + atomic write, concurrent CLI update, rejected refresh_token_reused.
    var codexAuthPath = Path.Combine(e2eDir, "codex-auth.json");
    File.WriteAllText(codexAuthPath,
        "{\"auth_mode\":\"chatgpt\",\"tokens\":{\"access_token\":\"cx-old\",\"refresh_token\":\"cx-ref-1\",\"account_id\":\"acc-1\"}}");
    var codex429Handler = new MockHttpHandler(_ => JsonResp(System.Net.HttpStatusCode.TooManyRequests, "{}", retryAfterSec: 600));
    using (var http = new System.Net.Http.HttpClient(codex429Handler))
    {
        var c = await UsageFetcher.FetchCodex(http, codexAuthPath);
        Check(c.RateLimited && c.RetryAfterSeconds == 600, "Codex E2E 429 sets RateLimited and RetryAfterSeconds");
    }

    var resetUnix = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds();
    var codexRefreshHandler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        if (url == CodexUsage.TokenUrl)
            return JsonResp(System.Net.HttpStatusCode.OK,
                "{\"access_token\":\"cx-new\",\"refresh_token\":\"cx-ref-2\",\"id_token\":\"cx-id-2\"}");
        if (url == CodexUsage.UsageUrl)
        {
            return req.Headers.Authorization?.Parameter == "cx-new"
                ? JsonResp(System.Net.HttpStatusCode.OK, "{\"rate_limit\":{\"primary_window\":{\"used_percent\":22,\"limit_window_seconds\":604800,\"reset_at\":" + resetUnix + "}}}")
                : JsonResp(System.Net.HttpStatusCode.Unauthorized, "{}");
        }
        throw new InvalidOperationException("Unexpected Codex URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(codexRefreshHandler))
    {
        var c = await UsageFetcher.FetchCodex(http, codexAuthPath);
        Check(c.Error == null && c.WeeklyPct == 22, "Codex E2E 401 refreshes token and returns quota");
        var saved = File.ReadAllText(codexAuthPath);
        Check(saved.Contains("cx-new") && saved.Contains("cx-ref-2") && saved.Contains("last_refresh"),
            "Codex E2E writes rotated access_token, refresh_token, and last_refresh");
    }

    // Concurrent CLI rotation: disk auth.json changes before Refresh runs -> skips TokenUrl.
    File.WriteAllText(codexAuthPath,
        "{\"auth_mode\":\"chatgpt\",\"tokens\":{\"access_token\":\"cx-stale\",\"refresh_token\":\"cx-ref-2\",\"account_id\":\"acc-1\"}}");
    var tokenUrlCalled = false;
    var codexConcurrentHandler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        if (url == CodexUsage.TokenUrl) { tokenUrlCalled = true; throw new InvalidOperationException("Should not call TokenUrl"); }
        if (url == CodexUsage.UsageUrl)
        {
            if (req.Headers.Authorization?.Parameter == "cx-stale")
            {
                // Simulate Codex CLI rotating the file concurrently while our first request was in flight.
                File.WriteAllText(codexAuthPath,
                    "{\"auth_mode\":\"chatgpt\",\"tokens\":{\"access_token\":\"cx-cli-rotated\",\"refresh_token\":\"cx-ref-3\",\"account_id\":\"acc-1\"}}");
                return JsonResp(System.Net.HttpStatusCode.Unauthorized, "{}");
            }
            if (req.Headers.Authorization?.Parameter == "cx-cli-rotated")
                return JsonResp(System.Net.HttpStatusCode.OK, "{\"rate_limit\":{\"primary_window\":{\"used_percent\":15,\"limit_window_seconds\":604800,\"reset_at\":" + resetUnix + "}}}");
        }
        throw new InvalidOperationException("Unexpected Codex URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(codexConcurrentHandler))
    {
        var c = await UsageFetcher.FetchCodex(http, codexAuthPath);
        Check(c.Error == null && c.WeeklyPct == 15 && !tokenUrlCalled,
            "Codex E2E detects concurrent auth.json rotation and skips oauth/token");
    }

    var codexRejectedHandler = new MockHttpHandler(req =>
    {
        var url = req.RequestUri!.ToString();
        if (url == CodexUsage.TokenUrl)
            return JsonResp(System.Net.HttpStatusCode.Unauthorized, "{\"error\":{\"code\":\"refresh_token_reused\"}}");
        if (url == CodexUsage.UsageUrl)
            return JsonResp(System.Net.HttpStatusCode.Unauthorized, "{}");
        throw new InvalidOperationException("Unexpected URL: " + url);
    });
    using (var http = new System.Net.Http.HttpClient(codexRejectedHandler))
    {
        var c = await UsageFetcher.FetchCodex(http, codexAuthPath);
        Check(c.AuthenticationError && c.Error == CodexUsage.ExpiredMessage,
            "Codex E2E treats refresh_token_reused as AuthenticationError");
    }
}
finally { Directory.Delete(e2eDir, true); }

// Strong alert (approval vs question) state machine, /hook/* payload ingestion,
// transcript fallbacks, and AgentHooks installer tests (all offline in temp dirs).
var hookDir = Directory.CreateTempSubdirectory("aiclock-hooks-test-").FullName;
try
{
    var grokSess = Path.Combine(hookDir, "grok");
    var codexSess = Path.Combine(hookDir, "codex");
    var gemDir = Path.Combine(hookDir, "gemini");
    var svc = new StatusService(grokSess, codexSess, gemDir);
    var urgentCalls = 0;
    svc.OnUrgentChange = () => urgentCalls++;

    // 1. Codex hook ingestion: PermissionRequest -> approval, request_user_input -> question, PostToolUse -> clears.
    var cxPermOut = System.Text.Encoding.UTF8.GetString(svc.IngestHookPayload("codex",
        System.Text.Encoding.UTF8.GetBytes("{\"hook_event_name\":\"PermissionRequest\",\"session_id\":\"cx1\",\"tool_name\":\"Bash\"}")));
    Check(cxPermOut == "{}", "Codex PermissionRequest returns empty JSON");
    var s1 = svc.Snapshot();
    Check(s1.Codex.NeedsInput && s1.Codex.Attention == "approval", "Codex PermissionRequest sets approval attention");
    Check(urgentCalls >= 1, "Urgent callback fires on approval");

    svc.IngestHookPayload("codex",
        System.Text.Encoding.UTF8.GetBytes("{\"hook_event_name\":\"PreToolUse\",\"session_id\":\"cx2\",\"tool_name\":\"request_user_input\"}"));
    var s2 = svc.Snapshot();
    Check(s2.Codex.NeedsInput && s2.Codex.Attention == "approval", "Approval beats Question across concurrent Codex sessions");

    svc.IngestHookPayload("codex",
        System.Text.Encoding.UTF8.GetBytes("{\"hook_event_name\":\"PostToolUse\",\"session_id\":\"cx1\",\"tool_name\":\"Bash\"}"));
    var s3 = svc.Snapshot();
    Check(s3.Codex.NeedsInput && s3.Codex.Attention == "question", "Clearing approval leaves remaining question active");

    svc.IngestHookPayload("codex",
        System.Text.Encoding.UTF8.GetBytes("{\"hook_event_name\":\"PostToolUse\",\"session_id\":\"cx2\",\"tool_name\":\"request_user_input\"}"));
    Check(!svc.Snapshot().Codex.NeedsInput && svc.Snapshot().Codex.Attention == null,
        "Answering request_user_input clears Codex attention");

    // 2. Grok hook ingestion: AskUserQuestion -> question, Notification(permission_prompt) -> approval.
    svc.IngestHookPayload("grok",
        System.Text.Encoding.UTF8.GetBytes("{\"hook_event_name\":\"PreToolUse\",\"session_id\":\"gk1\",\"tool_name\":\"AskUserQuestion\"}"));
    Check(svc.Snapshot().Claude.Attention == "question", "Grok AskUserQuestion sets question");
    svc.IngestHookPayload("grok",
        System.Text.Encoding.UTF8.GetBytes("{\"hook_event_name\":\"Notification\",\"session_id\":\"gk1\",\"notification_type\":\"permission_prompt\"}"));
    Check(svc.Snapshot().Claude.Attention == "approval", "Grok permission_prompt sets approval");
    svc.IngestHookPayload("grok",
        System.Text.Encoding.UTF8.GetBytes("{\"hook_event_name\":\"PostToolUse\",\"session_id\":\"gk1\",\"tool_name\":\"Bash\"}"));
    Check(!svc.Snapshot().Claude.NeedsInput, "Grok PostToolUse clears approval");

    // 3. Antigravity hook ingestion: ask_question -> question + {"decision":"allow"},
    //    BypassSandbox delayed approval (1.2s), RequestFeedback + Stop -> approval + {"decision":"stop"}.
    var agyPreQ = System.Text.Encoding.UTF8.GetString(svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"PreToolUse\",\"conversationId\":\"ag1\",\"toolCall\":{\"name\":\"ask_question\",\"args\":{}}}")));
    Check(agyPreQ == "{\"decision\":\"allow\"}", "Antigravity PreToolUse always returns allow");
    Check(svc.Snapshot().Gemini.NeedsInput && svc.Snapshot().Gemini.Attention == "question",
        "Antigravity ask_question triggers question immediately");
    svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"PostToolUse\",\"conversationId\":\"ag1\",\"toolCall\":{\"name\":\"ask_question\",\"args\":{}}}"));
    Check(!svc.Snapshot().Gemini.NeedsInput, "Antigravity PostToolUse clears ask_question");

    // BypassSandbox: fast completion (<1.2s) must NOT trigger approval alert.
    svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"PreToolUse\",\"conversationId\":\"ag2\",\"toolCall\":{\"name\":\"run_command\",\"args\":{\"BypassSandbox\":true}}}"));
    Check(!svc.Snapshot().Gemini.NeedsInput, "BypassSandbox does not flash immediately before 1.2s");
    svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"PostToolUse\",\"conversationId\":\"ag2\",\"toolCall\":{\"name\":\"run_command\",\"args\":{}}}"));
    Check(!svc.Snapshot().Gemini.NeedsInput, "Fast BypassSandbox completion cancels delayed approval");

    // BypassSandbox stuck >1.2s -> promotes to approval; Stop clears it.
    svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"PreToolUse\",\"conversationId\":\"ag2\",\"toolCall\":{\"name\":\"run_command\",\"args\":{\"BypassSandbox\":true}}}"));
    Thread.Sleep(1350);
    Check(svc.Snapshot().Gemini.NeedsInput && svc.Snapshot().Gemini.Attention == "approval",
        "Stuck BypassSandbox promotes to approval after 1.2s");
    var agyStopOut = System.Text.Encoding.UTF8.GetString(svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"Stop\",\"conversationId\":\"ag2\",\"terminationReason\":\"USER_CANCELED\"}")));
    Check(agyStopOut == "{\"decision\":\"stop\"}", "Antigravity Stop returns decision=stop");
    Check(!svc.Snapshot().Gemini.NeedsInput, "Stop clears BypassSandbox approval");

    // RequestFeedback + Stop(NO_TOOL_CALL) -> approval; PreInvocation clears.
    svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"PreToolUse\",\"conversationId\":\"ag3\",\"toolCall\":{\"name\":\"write_file\",\"args\":{\"ArtifactMetadata\":{\"RequestFeedback\":true}}}}"));
    svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"PostToolUse\",\"conversationId\":\"ag3\",\"toolCall\":{\"name\":\"write_file\",\"args\":{}}}"));
    svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"Stop\",\"conversationId\":\"ag3\",\"terminationReason\":\"NO_TOOL_CALL\"}"));
    Check(svc.Snapshot().Gemini.NeedsInput && svc.Snapshot().Gemini.Attention == "approval",
        "RequestFeedback plan ending on NO_TOOL_CALL triggers approval");
    svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"PreInvocation\",\"conversationId\":\"ag3\"}"));
    Check(!svc.Snapshot().Gemini.NeedsInput, "PreInvocation clears feedback approval");

    // Verify JSON serialization carries attention field for all 3 slots.
    svc.IngestHookPayload("gemini",
        System.Text.Encoding.UTF8.GetBytes("{\"hookEventName\":\"PreToolUse\",\"conversationId\":\"ag4\",\"toolCall\":{\"name\":\"ask_question\",\"args\":{}}}"));
    using (var json = JsonDocument.Parse(svc.Snapshot().ToJson()))
    {
        var gem = json.RootElement.GetProperty("gemini");
        Check(gem.GetProperty("needs_input").GetBoolean() && gem.GetProperty("attention").GetString() == "question",
            "StatusSnapshot JSON serializes gemini attention=question");
    }

    // 4. Transcript .jsonl fallbacks (no hooks needed).
    var trBrain = Path.Combine(hookDir, "tr-gem", "brain", "conv-1");
    var trCodex = Path.Combine(hookDir, "tr-codex");
    var trCodexDay = Path.Combine(trCodex, $"{DateTime.Today.Year:D4}", $"{DateTime.Today.Month:D2}", $"{DateTime.Today.Day:D2}");
    var trGrok = Path.Combine(hookDir, "tr-grok");
    Directory.CreateDirectory(trBrain);
    Directory.CreateDirectory(trCodexDay);
    Directory.CreateDirectory(trGrok);

    var nowIso = DateTimeOffset.UtcNow.ToString("o");
    File.WriteAllText(Path.Combine(trBrain, "transcript.jsonl"),
        JsonSerializer.Serialize(new { type = "PLANNER_RESPONSE", created_at = nowIso, tool_calls = new[] { new { name = "ask_question", args = new { } } } }) + "\n");
    File.WriteAllText(Path.Combine(trCodexDay, "rollout.jsonl"),
        JsonSerializer.Serialize(new { timestamp = nowIso, payload = new { type = "function_call", name = "request_user_input", call_id = "call_q1" } }) + "\n");
    File.WriteAllText(Path.Combine(trGrok, "sess.jsonl"),
        JsonSerializer.Serialize(new { type = "assistant", sessionId = "gk_tr1", timestamp = nowIso, message = new { stop_reason = "tool_use", content = new[] { new { type = "tool_use", name = "AskUserQuestion" } } } }) + "\n");

    var trSvc = new StatusService(trGrok, trCodex, Path.Combine(hookDir, "tr-gem"));
    var trSnap = trSvc.Snapshot();
    Check(trSnap.Gemini.Attention == "question", "Antigravity transcript fallback detects pending ask_question");
    Check(trSnap.Codex.Attention == "question", "Codex transcript fallback detects pending request_user_input");
    Check(trSnap.Claude.Attention == "question", "Grok transcript fallback detects pending AskUserQuestion");

    // 5. AgentHooks.InstallAll + idempotency + .cmd execution under PowerShell & cmd.exe.
    var fakeProfile = Path.Combine(hookDir, "profile");
    var fakeAppData = Path.Combine(hookDir, "app data with spaces");
    Directory.CreateDirectory(Path.Combine(fakeProfile, ".codex"));
    Directory.CreateDirectory(Path.Combine(fakeProfile, ".gemini", "config"));
    File.WriteAllText(Path.Combine(fakeProfile, ".codex", "config.toml"), "model = \"gpt-5.5\"\n[features]\nfoo = true\n");
    File.WriteAllText(Path.Combine(fakeProfile, ".gemini", "config", "hooks.json"), "{\"other-plugin\":{\"Stop\":[{\"type\":\"command\",\"command\":\"echo ok\"}]}}");

    var report = AgentHooks.InstallAll(fakeProfile, fakeAppData, port: 59998);
    Check(File.Exists(report.ScriptPath), "aiclock-hook.cmd written");
    Check(AgentHooks.IsAllInstalled(fakeProfile, fakeAppData), "IsAllInstalled returns true after InstallAll");
    Check(File.ReadAllText(report.CodexConfigPath).Contains("hooks = true"), "Codex config.toml enables hooks feature");
    var agyJson = File.ReadAllText(report.AntigravityHooksPath);
    Check(agyJson.Contains("other-plugin") && agyJson.Contains(AgentHooks.AntigravityBundleName),
        "Antigravity hooks.json preserves sibling plugins");

    // Idempotency check
    var report2 = AgentHooks.InstallAll(fakeProfile, fakeAppData, port: 59998);
    Check(AgentHooks.IsAllInstalled(fakeProfile, fakeAppData), "InstallAll is idempotent");

    // Real execution of generated aiclock-hook.cmd via cmd.exe and powershell.exe
    string RunHookProc(string exe, string procArgs, string stdin)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe, procArgs)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardInput.Write(stdin);
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit(5000);
        Check(p.ExitCode == 0, $"{exe} {procArgs} exited 0 (got {p.ExitCode})");
        return stdout;
    }

    var cxCmdOut = RunHookProc("powershell.exe",
        $"-NoProfile -Command \"cmd.exe /d /c call '{report.ScriptPath}' codex\"",
        "{\"hook_event_name\":\"PermissionRequest\"}");
    Check(cxCmdOut == "", $"Codex hook wrapper emits empty stdout when bridge is offline (got '{cxCmdOut}')");

    var agyPreCmdOut = RunHookProc("cmd.exe",
        $"/c \"{report.ScriptPath}\" gemini PreToolUse",
        "{\"hookEventName\":\"PreToolUse\"}");
    Check(agyPreCmdOut == "{\"decision\":\"allow\"}", $"Antigravity PreToolUse fallback emits allow (got '{agyPreCmdOut}')");

    var agyStopCmdOut = RunHookProc("cmd.exe",
        $"/c \"{report.ScriptPath}\" gemini Stop",
        "{\"hookEventName\":\"Stop\"}");
    Check(agyStopCmdOut == "{\"decision\":\"stop\"}", $"Antigravity Stop fallback emits stop (got '{agyStopCmdOut}')");
}
finally { Directory.Delete(hookDir, true); }

if (!args.Contains("--claude-only")) await BilibiliTests.Run(Check, args);
Console.WriteLine($"PASS: {checks} checks");
if (args.Contains("--claude-status"))
{
    var actualStatus = new StatusService().Snapshot().Claude;
    Console.WriteLine(JsonSerializer.Serialize(new { ClaudeStatus = actualStatus.Status,
        NeedsInput = actualStatus.NeedsInput }));
}

sealed class MockHttpHandler : System.Net.Http.HttpMessageHandler
{
    readonly Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> _responder;
    public MockHttpHandler(Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> responder)
        => _responder = responder;
    protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
        System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(_responder(request));
}
