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
Check(legacy.WeeklyPct == 25 && legacy.Period == "week" && legacy.WeeklyResetMin == null,
    "legacy used/limit derives a percent");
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
var authDir = Directory.CreateTempSubdirectory("aiclock-grok-auth-").FullName;
try
{
    var authPath = Path.Combine(authDir, "auth.json");
    var past = now.AddHours(-1).ToString("o");
    File.WriteAllText(authPath, "{\"https://auth.x.ai::client\":{\"key\":\"access\",\"refresh_token\":\"refresh\",\"oidc_client_id\":\"client\",\"oidc_issuer\":\"https://auth.x.ai\",\"expires_at\":\"" + past + "\"}}");
    var refreshable = GrokUsage.ReadAuth(authPath, now);
    Check(refreshable.Error == null && refreshable.NeedsRefresh && refreshable.ClientId == "client",
        "expired access token with a refresh token is refreshed, not a new login");
    File.WriteAllText(authPath, "{\"https://auth.x.ai::client\":{\"key\":\"access\",\"expires_at\":\"" + past + "\"}}");
    Check(GrokUsage.ReadAuth(authPath, now).Error == GrokUsage.ExpiredMessage,
        "expired access token without a refresh token asks for login");
}
finally { Directory.Delete(authDir, true); }
var stale = new ProviderUsage
{
    PrimaryPct = 50, WeeklyPct = 25, DesktopCache = true, FetchedAt = now.AddMinutes(-40),
};
Check(stale.DesktopStale, "a desktop-flagged reading older than the window is stale");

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
Set("_lock", new object()); Set("_claude", stale); Set("_codex", new ProviderUsage());
service.Usage = fetcher;
using var status = JsonDocument.Parse(service.Snapshot().ToJson());
Check(status.RootElement.GetProperty("grok").GetProperty("five_hour_pct").ValueKind == JsonValueKind.Null,
    "expired desktop percentage withheld from firmware");
Set("_claude", zero);
Check(service.Snapshot().Claude.SevenDayPct == 0 && service.Snapshot().Claude.FiveHourPct == null
      && service.Snapshot().Claude.Period == "week", "fresh zero credit percent forwarded to firmware");

// Poll cadences must stay split: the Desktop cache is a local file and is read
// every minute, while network fetches keep the slower interval they had when
// the timer itself ran at 120s. Collapsing these back into one constant would
// silently double the Codex / Claude-OAuth request rate.
TimeSpan Interval(string name) => (TimeSpan)typeof(UsageFetcher)
    .GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
Check(Interval("DesktopPollInterval") == TimeSpan.FromMinutes(1), "desktop cache re-read every minute");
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
var freshCache = new ProviderUsage { PrimaryPct = 50, WeeklyPct = 50, DesktopCache = true, FetchedAt = now };
var staleCache = new ProviderUsage { PrimaryPct = 50, DesktopCache = true, FetchedAt = now.AddHours(-2) };
var bareError = new ProviderUsage { Error = authErr };
Check(!UsageFetcher.ClaudeAuthNoticeDue(null, apiErr, now, null), "no auth error, no notice");
Check(!UsageFetcher.ClaudeAuthNoticeDue(authErr, freshCache, now, null),
    "a fresh cached reading still covers the quota, so a dead login is not nagged");
Check(UsageFetcher.ClaudeAuthNoticeDue(authErr, staleCache, now, null),
    "dead login plus stale cache notifies");
Check(UsageFetcher.ClaudeAuthNoticeDue(authErr, bareError, now, null),
    "dead login with no cached percentage notifies");
Check(!UsageFetcher.ClaudeAuthNoticeDue(authErr, staleCache, now, now.AddHours(-23)),
    "notice is not repeated within a day");
Check(UsageFetcher.ClaudeAuthNoticeDue(authErr, staleCache, now, now.AddHours(-24)),
    "a persisting failure is re-announced daily");
TimeSpan Span(string name) => (TimeSpan)typeof(UsageFetcher)
    .GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
Check(Span("ApiTrustWindow") > Span("NetworkFetchInterval"),
    "the trust window outlasts one network cadence, or the cache would clobber live data");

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

if (!args.Contains("--claude-only")) await BilibiliTests.Run(Check, args);
Console.WriteLine($"PASS: {checks} checks");
if (args.Contains("--claude-status"))
{
    var actualStatus = new StatusService().Snapshot().Claude;
    Console.WriteLine(JsonSerializer.Serialize(new { ClaudeStatus = actualStatus.Status,
        NeedsInput = actualStatus.NeedsInput }));
}
