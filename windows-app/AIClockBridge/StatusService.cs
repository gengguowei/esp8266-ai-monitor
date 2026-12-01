using System.Text;
using System.Text.Json;

namespace AIClockBridge;

// Working/idle comes from session files already on disk:
//   ~/.grok/sessions/**/*.jsonl
//   ~/.codex/sessions/**/*.jsonl
//   ~/.gemini/antigravity/brain/**/transcript.jsonl
// Quota is filled in later by UsageFetcher. The Grok page's device slot
// (sprite path, display mode) is still named "claude"; the status object is "grok".

class ClaudeStatus
{
    public string Status = "offline";
    public int TokensToday;
    public int SessionMin;
    public int SessionWindowMin = 300;
    public double? FiveHourPct;
    public int? FiveHourResetMin;
    public double? SevenDayPct;
    public int? SevenDayResetMin;
    public string Period = "week"; // Grok credit window: "week" or "month"
    public bool NeedsInput; // waiting on a permission/approval or question prompt
    public string Attention; // null | "approval" | "question"
}

class CodexStatus
{
    public string Status = "offline";
    public int TokensToday;
    public double? PrimaryPct;
    public int? PrimaryWindowMin;
    public int? PrimaryResetMin;
    public double? WeeklyPct;
    public int? WeeklyWindowMin;
    public int? WeeklyResetMin;
    public bool NeedsInput;
    public string Attention; // null | "approval" | "question"
}

class GeminiStatus
{
    public string Status = "offline";
    public int TokensToday;
    public double? PrimaryPct;
    public int? PrimaryResetMin;
    public double? WeeklyPct;
    public int? WeeklyResetMin;
    public bool NeedsInput;
    public string Attention; // null | "approval" | "question"
}

class StatusSnapshot
{
    public ClaudeStatus Claude = new();
    public CodexStatus Codex = new();
    public GeminiStatus Gemini = new();
    public long Ts;
    public bool ScreenOn = true;

    /// Serializes to the exact JSON shape the firmware's parseStatusJson expects.
    public byte[] ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("ts", Ts);
            // Whether the Beijing date of `ts` is an A-share trading day
            // (weekends + exchange holidays). Firmware 0.4.20+ uses it for
            // the auto stock page; older firmware ignores the field.
            w.WriteBoolean("cn_trading_day", ChinaMarketCalendar.IsTradingDay(Ts));
            w.WriteBoolean("screen_on", ScreenOn);
            w.WriteStartObject("grok");
            w.WriteString("status", Claude.Status);
            w.WriteNumber("tokens_today", Claude.TokensToday);
            w.WriteNumber("session_min", Claude.SessionMin);
            w.WriteNumber("session_window_min", Claude.SessionWindowMin);
            WriteNullable(w, "five_hour_pct", Claude.FiveHourPct);
            WriteNullable(w, "five_hour_reset_min", Claude.FiveHourResetMin);
            WriteNullable(w, "seven_day_pct", Claude.SevenDayPct);
            WriteNullable(w, "seven_day_reset_min", Claude.SevenDayResetMin);
            w.WriteString("period", Claude.Period == "month" ? "month" : "week");
            w.WriteBoolean("needs_input", Claude.NeedsInput);
            WriteNullableString(w, "attention", Claude.NeedsInput ? Claude.Attention : null);
            w.WriteEndObject();
            w.WriteStartObject("codex");
            w.WriteString("status", Codex.Status);
            w.WriteNumber("tokens_today", Codex.TokensToday);
            WriteNullable(w, "primary_pct", Codex.PrimaryPct);
            WriteNullable(w, "primary_window_min", Codex.PrimaryWindowMin);
            WriteNullable(w, "primary_reset_min", Codex.PrimaryResetMin);
            WriteNullable(w, "weekly_pct", Codex.WeeklyPct);
            WriteNullable(w, "weekly_window_min", Codex.WeeklyWindowMin);
            WriteNullable(w, "weekly_reset_min", Codex.WeeklyResetMin);
            w.WriteBoolean("needs_input", Codex.NeedsInput);
            WriteNullableString(w, "attention", Codex.NeedsInput ? Codex.Attention : null);
            w.WriteEndObject();
            w.WriteStartObject("gemini");
            w.WriteString("status", Gemini.Status);
            w.WriteNumber("tokens_today", Gemini.TokensToday);
            WriteNullable(w, "primary_pct", Gemini.PrimaryPct);
            WriteNullable(w, "primary_reset_min", Gemini.PrimaryResetMin);
            WriteNullable(w, "weekly_pct", Gemini.WeeklyPct);
            WriteNullable(w, "weekly_reset_min", Gemini.WeeklyResetMin);
            w.WriteBoolean("needs_input", Gemini.NeedsInput);
            WriteNullableString(w, "attention", Gemini.NeedsInput ? Gemini.Attention : null);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    static void WriteNullableString(Utf8JsonWriter w, string name, string v)
    {
        if (!string.IsNullOrEmpty(v)) w.WriteString(name, v); else w.WriteNull(name);
    }

    static void WriteNullable(Utf8JsonWriter w, string name, double? v)
    {
        if (v.HasValue) w.WriteNumber(name, v.Value); else w.WriteNull(name);
    }

    static void WriteNullable(Utf8JsonWriter w, string name, int? v)
    {
        if (v.HasValue) w.WriteNumber(name, v.Value); else w.WriteNull(name);
    }

    StatusSnapshot() { }

    public StatusSnapshot(ClaudeStatus claude, CodexStatus codex, GeminiStatus gemini, long ts)
    {
        Claude = claude;
        Codex = codex;
        Gemini = gemini ?? new GeminiStatus();
        Ts = ts;
    }

    public StatusSnapshot Clone()
    {
        return new StatusSnapshot
        {
            Claude = (ClaudeStatus)Claude.MemberwiseCloneOf(),
            Codex = (CodexStatus)Codex.MemberwiseCloneOf(),
            Gemini = (GeminiStatus)Gemini.MemberwiseCloneOf(),
            Ts = Ts,
            ScreenOn = ScreenOn,
        };
    }
}

static class CloneHelper
{
    public static object MemberwiseCloneOf(this object o)
    {
        var clone = Activator.CreateInstance(o.GetType());
        foreach (var f in o.GetType().GetFields())
            f.SetValue(clone, f.GetValue(o));
        return clone;
    }
}

/// Reads the logs and derives status, with a small time cache so back-to-back
/// HTTP polls and the mirror timer don't each re-scan the whole tree.
sealed class StatusService : IDisposable
{
    readonly string _claudeDir;
    readonly string _codexDir;
    readonly string _geminiDir;

    public StatusService(string claudeDir = null, string codexDir = null, string geminiDir = null)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var grokHome = Environment.GetEnvironmentVariable("GROK_HOME");
        _claudeDir = claudeDir ?? Path.Combine(string.IsNullOrWhiteSpace(grokHome)
            ? Path.Combine(profile, ".grok") : grokHome, "sessions");
        _codexDir = codexDir ?? Path.Combine(profile, ".codex", "sessions");
        _geminiDir = geminiDir ?? Path.Combine(profile, ".gemini", "antigravity");
    }

    /// Real OAuth quota (5h/weekly windows) merged into snapshots when set;
    /// log-derived values remain the fallback for offline use.
    public UsageFetcher Usage;

    /// Whether the device backlight should be temporarily enabled. Windows
    /// session lock/suspend state supplies this without changing user brightness.
    public Func<bool> ScreenOnProvider { get; set; }

    /// Fired when any agent's status or attention level changes from hooks,
    /// delayed approval timers, or transcript file watchers.
    public Action OnUrgentChange;

    internal enum AttentionKind { None = 0, Approval = 1, Question = 2 }

    record AgentEvent(string State, double At, bool ToolReturned = false, bool ToolRunning = false);
    record SessionState(
        AgentEvent Event,
        AttentionKind AttentionKind = AttentionKind.None,
        double? AttentionAt = null,
        double? PendingApprovalAfter = null,
        bool PendingFeedbackReview = false);

    AgentEvent _claudeEvent;
    AgentEvent _codexEvent;
    AgentEvent _geminiEvent;
    readonly Dictionary<string, SessionState> _claudeSessions = new();
    readonly Dictionary<string, SessionState> _codexSessions = new();
    readonly Dictionary<string, SessionState> _geminiSessions = new();
    readonly Dictionary<string, AgentEvent> _claudeTranscriptEvents = new();
    readonly Dictionary<string, AttentionKind> _claudeTranscriptAttention = new();
    readonly Dictionary<string, (AgentEvent Event, AttentionKind Attention)> _geminiTranscriptStates = new();
    AttentionKind _codexTranscriptAttention = AttentionKind.None;
    double _codexTranscriptAttentionAt;
    string _lastClaudeStatus;
    string _lastEmittedSignature;
    readonly List<FileSystemWatcher> _watchers = new();
    System.Threading.Timer _watcherDebounceTimer;
    bool _disposed;

    // Sessionless attention fallback (for callers that omit session_id).
    AttentionKind _claudeAttentionKind = AttentionKind.None;
    double? _claudeNeedsInputAt;
    AttentionKind _codexAttentionKind = AttentionKind.None;
    double? _codexNeedsInputAt;
    AttentionKind _geminiAttentionKind = AttentionKind.None;
    double? _geminiNeedsInputAt;

    const double WorkingEventTTL = 3 * 60; // tool still running, no PostToolUse yet
    const double PostToolGrace = 20;       // tool already returned
    const double PromptGrace = 45;         // prompt submitted, no tool call yet
    const double IdleEventTTL = 60;
    const double NeedsInputTTL = 5 * 60;
    const double AntigravityApprovalDelaySec = 1.2;

    static readonly HashSet<string> WorkingEvents = new()
    {
        "UserPromptSubmit", "PreToolUse", "PostToolUse", "SubagentStart", "SubagentStop",
        "PreCompact", "PostCompact", "WorktreeCreate", "PreInvocation", "PostInvocation",
    };
    static readonly HashSet<string> IdleEvents = new() { "Stop", "SessionEnd", "SessionStart", "Interrupt" };
    static readonly HashSet<string> AttentionEvents = new() { "Elicitation", "PermissionRequest" };
    static readonly HashSet<string> QuestionTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "request_user_input", "ask_question", "askuserquestion", "ask_user_question", "ask_user",
    };

    static bool IsQuestionTool(string toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && QuestionTools.Contains(toolName.Trim());

    static bool IsPermissionNotification(string message)
    {
        var m = message?.ToLowerInvariant() ?? "";
        return m.Contains("permission") || m.Contains("approve") || m.Contains("approval");
    }

    static bool IsQuestionNotification(string message)
    {
        var m = message?.ToLowerInvariant() ?? "";
        return m.Contains("question") || m.Contains("elicitation");
    }

    static string NormalizeAgent(string agent) => agent?.ToLowerInvariant() switch
    {
        "grok" => "claude",
        "antigravity" => "gemini",
        _ => agent?.ToLowerInvariant() ?? ""
    };

    /// Called by the /event and /hook/* endpoints. Unknown event names are ignored.
    public void RecordEvent(string agent, string ev, string message = null, string sessionId = null,
                            string toolName = null, bool? requiresApproval = null)
    {
        bool changed = false;
        double? scheduleDelayMs = null;
        lock (_lock)
        {
            var now = Now();
            agent = NormalizeAgent(agent);
            ev = CanonicalEvent(ev);
            if (ev == "Notification" && message == "idle_prompt") ev = "Stop";

            if (agent is "claude" or "codex" or "gemini" && !string.IsNullOrWhiteSpace(sessionId))
            {
                var sessions = agent == "codex" ? _codexSessions : agent == "gemini" ? _geminiSessions : _claudeSessions;
                foreach (var key in sessions.Where(p => now - p.Value.Event.At > IdleThreshold)
                    .Select(p => p.Key).ToArray()) sessions.Remove(key);
                if (ev == "SessionEnd")
                {
                    sessions.Remove(sessionId);
                    changed = HasUrgentChangeLocked(now);
                    goto done;
                }

                var isPerm = ev == "PermissionRequest" || (ev == "Notification" && IsPermissionNotification(message));
                var isQuestion = ev == "Elicitation"
                    || (ev == "Notification" && IsQuestionNotification(message))
                    || (ev == "PreToolUse" && IsQuestionTool(toolName));

                if (!isPerm && !isQuestion && !WorkingEvents.Contains(ev) && !IdleEvents.Contains(ev)
                    && ev != "StopFailure" && ev != "PostToolUseFailure" && ev != "ElicitationResult")
                    return;

                if (sessions.Count >= 256 && !sessions.ContainsKey(sessionId)) return;
                sessions.TryGetValue(sessionId, out var previous);

                var isIdleEv = IdleEvents.Contains(ev) || ev == "StopFailure";
                var sessionState = (isPerm || isQuestion)
                    ? previous?.Event?.State ?? "idle"
                    : isIdleEv ? "idle" : "working";
                var toolReturned = ev == "PostToolUse" || ev == "PostToolUseFailure";
                var toolRunning = ev == "PreToolUse";

                var attnKind = AttentionKind.None;
                double? attnAt = null;
                double? pendingAfter = null;
                var pendingFeedback = previous?.PendingFeedbackReview ?? false;

                if (isPerm)
                {
                    attnKind = AttentionKind.Approval;
                    attnAt = now;
                }
                else if (isQuestion)
                {
                    attnKind = AttentionKind.Question;
                    attnAt = now;
                }
                else if (agent == "gemini" && ev == "PreToolUse" && message == "request_feedback")
                {
                    pendingFeedback = true;
                }
                else if (agent == "gemini" && ev == "PreToolUse" && requiresApproval == true)
                {
                    pendingAfter = now + AntigravityApprovalDelaySec;
                    scheduleDelayMs = AntigravityApprovalDelaySec * 1000.0 + 50.0;
                }
                else if (agent == "gemini" && ev == "Stop" && pendingFeedback
                         && (string.IsNullOrEmpty(message) || message == "NO_TOOL_CALL"))
                {
                    attnKind = AttentionKind.Approval;
                    attnAt = now;
                    pendingFeedback = false;
                }
                else if (ev is "PreInvocation" or "UserPromptSubmit")
                {
                    pendingFeedback = false;
                }

                sessions[sessionId] = new SessionState(
                    new AgentEvent(sessionState, now, toolReturned, toolRunning),
                    attnKind, attnAt, pendingAfter, pendingFeedback);

                if (agent == "claude")
                    Log.Write($"[status] claude hook={ev}; tracked_sessions={sessions.Count}");
                changed = HasUrgentChangeLocked(now);
                goto done;
            }

            // Sessionless fallback (e.g. legacy curl hooks without session_id).
            if (ev == "Notification")
            {
                if (IsPermissionNotification(message))
                    SetSessionlessAttention(agent, AttentionKind.Approval, now);
                else if (IsQuestionNotification(message))
                    SetSessionlessAttention(agent, AttentionKind.Question, now);
                changed = HasUrgentChangeLocked(now);
                goto done;
            }
            if (ev == "PermissionRequest")
            {
                SetSessionlessAttention(agent, AttentionKind.Approval, now);
                changed = HasUrgentChangeLocked(now);
                goto done;
            }
            if (ev == "Elicitation" || (ev == "PreToolUse" && IsQuestionTool(toolName)))
            {
                SetSessionlessAttention(agent, AttentionKind.Question, now);
                changed = HasUrgentChangeLocked(now);
                goto done;
            }

            string state;
            if (WorkingEvents.Contains(ev)) state = "working";
            else if (IdleEvents.Contains(ev) || ev == "StopFailure") state = "idle";
            else if (ev == "PostToolUseFailure" || ev == "ElicitationResult") state = "working";
            else return;

            var e = new AgentEvent(state, now,
                ev == "PostToolUse" || ev == "PostToolUseFailure",
                ev == "PreToolUse");
            if (agent == "claude") { _claudeEvent = e; _claudeNeedsInputAt = null; _claudeAttentionKind = AttentionKind.None; }
            else if (agent == "codex") { _codexEvent = e; _codexNeedsInputAt = null; _codexAttentionKind = AttentionKind.None; }
            else if (agent == "gemini") { _geminiEvent = e; _geminiNeedsInputAt = null; _geminiAttentionKind = AttentionKind.None; }
            changed = HasUrgentChangeLocked(now);
        }
    done:
        if (scheduleDelayMs.HasValue) ScheduleDelayedRecheck((int)scheduleDelayMs.Value);
        if (changed) OnUrgentChange?.Invoke();
    }

    void SetSessionlessAttention(string agent, AttentionKind kind, double now)
    {
        if (agent == "claude") { _claudeAttentionKind = kind; _claudeNeedsInputAt = now; }
        else if (agent == "codex") { _codexAttentionKind = kind; _codexNeedsInputAt = now; }
        else if (agent == "gemini") { _geminiAttentionKind = kind; _geminiNeedsInputAt = now; }
    }

    void ScheduleDelayedRecheck(int delayMs)
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs);
            if (_disposed) return;
            bool changed;
            lock (_lock)
            {
                _cachedAt = 0;
                changed = HasUrgentChangeLocked(Now());
            }
            if (changed) OnUrgentChange?.Invoke();
        });
    }

    /// Parses raw hook stdin JSON from /hook/{codex|grok|gemini} and returns the
    /// exact stdout JSON payload expected by that tool's hook runner.
    public byte[] IngestHookPayload(string agent, ReadOnlySpan<byte> body)
    {
        agent = NormalizeAgent(agent);
        string ev = null, message = null, sessionId = null, toolName = null;
        bool? requiresApproval = null;

        if (!body.IsEmpty)
        {
            try
            {
                using var doc = JsonDocument.Parse(body.ToArray());
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    ev = StringVal(root, "hook_event_name") ?? StringVal(root, "hookEventName");
                    sessionId = StringVal(root, "session_id")
                        ?? StringVal(root, "sessionId")
                        ?? StringVal(root, "conversationId");
                    toolName = StringVal(root, "tool_name") ?? StringVal(root, "toolName");

                    JsonElement toolArgs = default;
                    bool hasToolArgs = false;
                    if (TryProp(root, "toolCall", out var toolCall))
                    {
                        toolName ??= StringVal(toolCall, "name");
                        if (TryProp(toolCall, "args", out var a)) { toolArgs = a; hasToolArgs = true; }
                    }
                    else if (TryProp(root, "tool_input", out var ti))
                    {
                        toolArgs = ti; hasToolArgs = true;
                    }

                    var notifType = StringVal(root, "notification_type");
                    if (notifType == "permission_prompt") message = "permission";
                    else if (notifType == "elicitation_dialog") message = "question";
                    else if (notifType == "idle_prompt") message = "idle_prompt";
                    else message = StringVal(root, "message") ?? StringVal(root, "title");

                    if (agent == "gemini")
                    {
                        var canon = CanonicalEvent(ev);
                        if (canon == "PreToolUse" && hasToolArgs)
                        {
                            if (string.Equals(toolName, "run_command", StringComparison.OrdinalIgnoreCase)
                                && IsTrueFlag(toolArgs, "BypassSandbox"))
                            {
                                requiresApproval = true;
                            }
                            else if (toolName is "read_file" or "write_file" or "edit_file")
                            {
                                var targetPath = StringVal(toolArgs, "Path");
                                if (!string.IsNullOrWhiteSpace(targetPath)
                                    && IsOutsideWorkspace(targetPath, root))
                                    requiresApproval = true;
                            }
                            if (toolName is "write_file" or "edit_file"
                                && TryProp(toolArgs, "ArtifactMetadata", out var meta)
                                && IsTrueFlag(meta, "RequestFeedback"))
                            {
                                message = "request_feedback";
                            }
                        }
                        else if (canon == "Stop")
                        {
                            message = StringVal(root, "terminationReason") ?? message;
                        }
                    }
                }
            }
            catch
            {
                // malformed payload: still return valid hook stdout below
            }
        }

        if (!string.IsNullOrEmpty(ev))
            RecordEvent(agent, ev, message, sessionId, toolName, requiresApproval);

        if (agent == "gemini")
        {
            var canon = CanonicalEvent(ev);
            if (canon == "PreToolUse") return Encoding.UTF8.GetBytes("{\"decision\":\"allow\"}");
            if (canon == "Stop") return Encoding.UTF8.GetBytes("{\"decision\":\"stop\"}");
        }
        return Encoding.UTF8.GetBytes("{}");
    }

    static bool IsTrueFlag(JsonElement obj, string key)
    {
        if (!TryProp(obj, key, out var v)) return false;
        if (v.ValueKind == JsonValueKind.True) return true;
        return v.ValueKind == JsonValueKind.String
            && string.Equals(v.GetString(), "true", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsOutsideWorkspace(string targetPath, JsonElement hookRoot)
    {
        try
        {
            var fullTarget = Path.GetFullPath(targetPath);
            var artifactDir = StringVal(hookRoot, "artifactDirectoryPath");
            if (!string.IsNullOrWhiteSpace(artifactDir) && IsSubPath(fullTarget, artifactDir))
                return false;
            if (TryProp(hookRoot, "workspacePaths", out var ws) && ws.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ws.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String
                        && IsSubPath(fullTarget, item.GetString()))
                        return false;
                }
                return ws.GetArrayLength() > 0;
            }
        }
        catch { }
        return false;
    }

    static bool IsSubPath(string fullPath, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir)) return false;
        var rootFull = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candFull = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return candFull.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
            || candFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public void StartWatchers()
    {
        TryAddWatcher(_claudeDir, "*.jsonl");
        TryAddWatcher(_codexDir, "*.jsonl");
        TryAddWatcher(Path.Combine(_geminiDir, "brain"), "transcript.jsonl");
    }

    void TryAddWatcher(string dir, string filter)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var w = new FileSystemWatcher(dir, filter)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            FileSystemEventHandler onFs = (_, _) => ScheduleWatcherRefresh();
            w.Changed += onFs;
            w.Created += onFs;
            _watchers.Add(w);
        }
        catch { }
    }

    void ScheduleWatcherRefresh()
    {
        if (_disposed) return;
        _watcherDebounceTimer ??= new System.Threading.Timer(_ =>
        {
            if (_disposed) return;
            bool changed;
            lock (_lock)
            {
                _cachedAt = 0;
                changed = HasUrgentChangeLocked(Now());
            }
            if (changed) OnUrgentChange?.Invoke();
        }, null, Timeout.Infinite, Timeout.Infinite);
        try { _watcherDebounceTimer.Change(200, Timeout.Infinite); } catch { }
    }

    bool HasUrgentChangeLocked(double now)
    {
        var snap = BuildSnapshotLocked(now, updateCache: false);
        var sig = $"{snap.Claude.Status}:{snap.Claude.Attention}|{snap.Codex.Status}:{snap.Codex.Attention}|{snap.Gemini.Status}:{snap.Gemini.Attention}";
        if (sig == _lastEmittedSignature) return false;
        _lastEmittedSignature = sig;
        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        _watcherDebounceTimer?.Dispose();
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
    }

    static bool NeedsInput(double? at, double now) => at.HasValue && now - at.Value < NeedsInputTTL;

    static string AttentionString(AttentionKind kind) => kind switch
    {
        AttentionKind.Approval => "approval",
        AttentionKind.Question => "question",
        _ => null
    };

    static AttentionKind HigherAttention(AttentionKind a, AttentionKind b)
    {
        if (a == AttentionKind.Approval || b == AttentionKind.Approval) return AttentionKind.Approval;
        if (a == AttentionKind.Question || b == AttentionKind.Question) return AttentionKind.Question;
        return AttentionKind.None;
    }

    static AttentionKind ActiveSessionAttention(SessionState s, double now)
    {
        if (s.AttentionKind != AttentionKind.None && NeedsInput(s.AttentionAt, now))
            return s.AttentionKind;
        if (s.PendingApprovalAfter.HasValue && now >= s.PendingApprovalAfter.Value
            && now - s.Event.At < NeedsInputTTL)
            return AttentionKind.Approval;
        return AttentionKind.None;
    }

    /// Grok posts `preToolUse`; Claude Code posts `PreToolUse`. The sets keep
    /// the PascalCase names the rest of the matcher already uses.
    static string CanonicalEvent(string ev)
    {
        if (string.IsNullOrEmpty(ev)) return ev;
        foreach (var name in WorkingEvents)
            if (string.Equals(name, ev, StringComparison.OrdinalIgnoreCase)) return name;
        foreach (var name in IdleEvents)
            if (string.Equals(name, ev, StringComparison.OrdinalIgnoreCase)) return name;
        foreach (var name in AttentionEvents)
            if (string.Equals(name, ev, StringComparison.OrdinalIgnoreCase)) return name;
        if (string.Equals(ev, "Notification", StringComparison.OrdinalIgnoreCase)) return "Notification";
        if (string.Equals(ev, "StopFailure", StringComparison.OrdinalIgnoreCase)) return "StopFailure";
        if (string.Equals(ev, "PostToolUseFailure", StringComparison.OrdinalIgnoreCase)) return "PostToolUseFailure";
        if (string.Equals(ev, "ElicitationResult", StringComparison.OrdinalIgnoreCase)) return "ElicitationResult";
        // Grok's prompt hook. Same moment as Claude's UserPromptSubmit.
        if (string.Equals(ev, "beforeSubmitPrompt", StringComparison.OrdinalIgnoreCase)) return "UserPromptSubmit";
        return ev;
    }

    /// Event override, applied on top of the log-derived status. "offline"
    /// from logs is only upgraded by a fresh working event (a live hook means
    /// the CLI is definitely running).
    static string OverrideStatus(string logStatus, AgentEvent ev, double now)
    {
        if (ev == null) return logStatus;
        if (IsFreshWork(ev, now)) return "working";
        var age = now - ev.At;
        if (ev.State == "idle" && age < IdleEventTTL) return "idle";
        return logStatus;
    }

    /// A tool that has not returned may run for minutes with no further hook.
    /// Once it has returned, only a short grace remains for the next step.
    static bool IsFreshWork(AgentEvent ev, double now) =>
        ev != null && IsFreshWork(ev.State, ev.At, ev.ToolReturned, ev.ToolRunning, now);

    internal static bool IsFreshWork(string state, double at, bool toolReturned, bool toolRunning, double now)
    {
        if (state != "working") return false;
        var limit = toolRunning ? WorkingEventTTL : toolReturned ? PostToolGrace : PromptGrace;
        return now - at < limit;
    }

    const double WorkingThreshold = 20;        // log touched within this -> "working"
    const double IdleThreshold = 30 * 60;      // within this -> "idle", else "offline"
    const double CacheTTL = 5;

    readonly object _lock = new();
    StatusSnapshot _cached;
    double _cachedAt;

    static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public StatusSnapshot Snapshot()
    {
        lock (_lock) return BuildSnapshotLocked(Now(), updateCache: true);
    }

    StatusSnapshot BuildSnapshotLocked(double now, bool updateCache = true)
    {
        StatusSnapshot snap;
        if (_cached != null && now - _cachedAt < CacheTTL)
        {
            snap = _cached.Clone();
        }
        else
        {
            snap = new StatusSnapshot(ReadClaude(), ReadCodex(), ReadGemini(), (long)now);
            if (updateCache)
            {
                _cached = snap.Clone();
                _cachedAt = now;
            }
        }
        snap.Ts = (long)now;

        // overlays are cheap and applied on every call, so hook events and
        // fresh quota show through instantly even while the log scan is cached
        if (Usage != null)
        {
            var nowOffset = DateTimeOffset.FromUnixTimeMilliseconds((long)(now * 1000));
            var cu = Usage.Claude;
            snap.Claude.FiveHourPct = cu.PrimaryPct;
            snap.Claude.FiveHourResetMin = cu.RemainingPrimaryMinutes(nowOffset);
            snap.Claude.SevenDayPct = cu.WeeklyPct;
            snap.Claude.SevenDayResetMin = cu.RemainingWeeklyMinutes(nowOffset);
            if (!string.IsNullOrEmpty(cu.Period)) snap.Claude.Period = cu.Period;
            var xu = Usage.Codex;
            if (UsageFetcher.HasNumbers(xu))
            {
                snap.Codex.PrimaryPct = xu.PrimaryPct;
                snap.Codex.PrimaryResetMin = xu.RemainingPrimaryMinutes(nowOffset);
                snap.Codex.PrimaryWindowMin = xu.PrimaryPct.HasValue ? 300 : null;
                snap.Codex.WeeklyPct = xu.WeeklyPct;
                snap.Codex.WeeklyResetMin = xu.RemainingWeeklyMinutes(nowOffset);
                snap.Codex.WeeklyWindowMin = xu.WeeklyPct.HasValue ? 7 * 1440 : null;
            }
            else if (xu.AuthenticationError)
            {
                snap.Codex.PrimaryPct = null;
                snap.Codex.PrimaryResetMin = null;
                snap.Codex.PrimaryWindowMin = null;
                snap.Codex.WeeklyPct = null;
                snap.Codex.WeeklyResetMin = null;
                snap.Codex.WeeklyWindowMin = null;
            }
            var gu = Usage.Gemini;
            if (gu != null)
            {
                snap.Gemini.PrimaryPct = gu.PrimaryPct;
                snap.Gemini.PrimaryResetMin = gu.RemainingPrimaryMinutes(nowOffset);
                snap.Gemini.WeeklyPct = gu.WeeklyPct;
                snap.Gemini.WeeklyResetMin = gu.RemainingWeeklyMinutes(nowOffset);
            }
        }

        // --- Claude / Grok ---
        snap.Claude.Status = OverrideStatus(snap.Claude.Status, _claudeEvent, now);
        var claudeAttn = NeedsInput(_claudeNeedsInputAt, now) ? _claudeAttentionKind : AttentionKind.None;
        foreach (var id in _claudeSessions.Keys.ToArray())
        {
            var tracked = _claudeSessions[id];
            if (_claudeTranscriptEvents.TryGetValue(id, out var transcript)
                && transcript.State == "idle" && transcript.At >= tracked.Event.At)
            {
                _claudeSessions[id] = new SessionState(transcript);
            }
        }
        var claudeSessions = _claudeSessions.Values.Select(s => (s.Event, Attn: ActiveSessionAttention(s, now)))
            .Concat(_claudeTranscriptEvents
                .Where(p => !_claudeSessions.ContainsKey(p.Key))
                .Select(p => (Event: p.Value, Attn: _claudeTranscriptAttention.TryGetValue(p.Key, out var a) ? a : AttentionKind.None)))
            .Where(s => now - s.Event.At < IdleThreshold).ToArray();
        if (claudeSessions.Length > 0)
        {
            snap.Claude.Status = claudeSessions.Any(s => IsFreshWork(s.Event, now)) ? "working" : "idle";
            foreach (var s in claudeSessions) claudeAttn = HigherAttention(claudeAttn, s.Attn);
        }
        snap.Claude.NeedsInput = claudeAttn != AttentionKind.None;
        snap.Claude.Attention = AttentionString(claudeAttn);

        // --- Codex ---
        snap.Codex.Status = OverrideStatus(snap.Codex.Status, _codexEvent, now);
        var codexAttn = NeedsInput(_codexNeedsInputAt, now) ? _codexAttentionKind : AttentionKind.None;
        if (_codexTranscriptAttention != AttentionKind.None && NeedsInput(_codexTranscriptAttentionAt, now))
            codexAttn = HigherAttention(codexAttn, _codexTranscriptAttention);
        var codexSessions = _codexSessions.Values.Where(s => now - s.Event.At < IdleThreshold).ToArray();
        if (codexSessions.Length > 0)
        {
            snap.Codex.Status = codexSessions.Any(s => IsFreshWork(s.Event, now)) ? "working" : "idle";
            foreach (var s in codexSessions) codexAttn = HigherAttention(codexAttn, ActiveSessionAttention(s, now));
        }
        snap.Codex.NeedsInput = codexAttn != AttentionKind.None;
        snap.Codex.Attention = AttentionString(codexAttn);

        // --- Gemini / Antigravity ---
        snap.Gemini.Status = OverrideStatus(snap.Gemini.Status, _geminiEvent, now);
        var geminiAttn = NeedsInput(_geminiNeedsInputAt, now) ? _geminiAttentionKind : AttentionKind.None;
        foreach (var id in _geminiSessions.Keys.ToArray())
        {
            var tracked = _geminiSessions[id];
            if (_geminiTranscriptStates.TryGetValue(id, out var tr)
                && tr.Event.State == "idle" && tr.Event.At >= tracked.Event.At)
            {
                _geminiSessions[id] = new SessionState(tr.Event, tr.Attention, tr.Attention != AttentionKind.None ? tr.Event.At : null);
            }
        }
        var geminiSessions = _geminiSessions.Values.Select(s => (s.Event, Attn: ActiveSessionAttention(s, now)))
            .Concat(_geminiTranscriptStates
                .Where(p => !_geminiSessions.ContainsKey(p.Key))
                .Select(p => (Event: p.Value.Event, Attn: p.Value.Attention)))
            .Where(s => now - s.Event.At < IdleThreshold).ToArray();
        if (geminiSessions.Length > 0)
        {
            snap.Gemini.Status = geminiSessions.Any(s => IsFreshWork(s.Event, now)) ? "working" : "idle";
            foreach (var s in geminiSessions) geminiAttn = HigherAttention(geminiAttn, s.Attn);
        }
        snap.Gemini.NeedsInput = geminiAttn != AttentionKind.None;
        snap.Gemini.Attention = AttentionString(geminiAttn);

        if (_lastClaudeStatus != snap.Claude.Status)
        {
            Log.Write($"[status] claude {_lastClaudeStatus ?? "unknown"}->{snap.Claude.Status};"
                + $" hook_sessions={_claudeSessions.Count}; transcript_sessions={_claudeTranscriptEvents.Count}");
            _lastClaudeStatus = snap.Claude.Status;
        }
        snap.ScreenOn = ScreenOnProvider?.Invoke() ?? true;
        return snap;
    }

    // MARK: - helpers

    static string StatusFromDelta(double delta)
    {
        if (delta < WorkingThreshold) return "working";
        if (delta < IdleThreshold) return "idle";
        return "offline";
    }

    static double? ParseIso(string s)
    {
        if (s == null) return null;
        if (DateTimeOffset.TryParse(s, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d))
            return d.ToUnixTimeMilliseconds() / 1000.0;
        return null;
    }

    static double TodayStartEpoch() =>
        new DateTimeOffset(DateTime.Today).ToUnixTimeMilliseconds() / 1000.0;

    /// Lossy UTF-8 read split into lines (skips files locked by the CLIs).
    static string[] ReadLines(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                          FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch
        {
            return null;
        }
    }

    static int IntVal(JsonElement obj, string key)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.Number)
            return (int)v.GetDouble();
        return 0;
    }

    static double? DoubleVal(JsonElement obj, string key)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.Number)
            return v.GetDouble();
        return null;
    }

    static string StringVal(JsonElement obj, string key)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.String)
            return v.GetString();
        return null;
    }

    static bool TryProp(JsonElement obj, string key, out JsonElement value)
    {
        value = default;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out value);
    }

    // MARK: - Claude

    ClaudeStatus ReadClaude()
    {
        var todayStart = TodayStartEpoch();
        var now = Now();
        var tokensToday = 0;
        double lastMtime = 0;
        double? firstActiveInWindow = null;
        _claudeTranscriptEvents.Clear();
        _claudeTranscriptAttention.Clear();

        if (Directory.Exists(_claudeDir))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(_claudeDir, "*.jsonl", SearchOption.AllDirectories);
            }
            catch
            {
                files = Array.Empty<string>();
            }
            foreach (var file in files)
            {
                double mtime;
                try
                {
                    mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero)
                        .ToUnixTimeMilliseconds() / 1000.0;
                }
                catch
                {
                    continue;
                }
                if (mtime > lastMtime) lastMtime = mtime;
                if (mtime < todayStart) continue; // no activity today, skip parsing
                var lines = ReadLines(file);
                if (lines == null) continue;
                foreach (var line in lines)
                {
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(line); } catch { continue; }
                    using (doc)
                    {
                        var root = doc.RootElement;
                        ReadClaudeTranscriptEvent(root, now);
                        if (!TryProp(root, "message", out var message)
                            || !TryProp(message, "usage", out var usage)) continue;
                        var entryEpoch = ParseIso(StringVal(root, "timestamp"));
                        if (entryEpoch.HasValue && entryEpoch.Value < todayStart) continue;
                        tokensToday += IntVal(usage, "input_tokens") + IntVal(usage, "output_tokens")
                            + IntVal(usage, "cache_creation_input_tokens")
                            + IntVal(usage, "cache_read_input_tokens");
                        if (entryEpoch.HasValue && now - entryEpoch.Value < 5 * 3600)
                        {
                            if (!firstActiveInWindow.HasValue || entryEpoch.Value < firstActiveInWindow.Value)
                                firstActiveInWindow = entryEpoch.Value;
                        }
                    }
                }
            }
        }

        var s = new ClaudeStatus { TokensToday = tokensToday };
        if (firstActiveInWindow.HasValue) s.SessionMin = (int)((now - firstActiveInWindow.Value) / 60);
        s.Status = StatusFromDelta(lastMtime > 0 ? now - lastMtime : 1e9);
        // Background metadata writes are not proof the agent is still working.
        // Explicit conversation events take precedence over file modification time.
        if (_claudeTranscriptEvents.Count > 0)
            s.Status = _claudeTranscriptEvents.Values.Any(e => e.State == "working"
                && now - e.At < WorkingEventTTL) ? "working"
                : _claudeTranscriptEvents.Values.Any(e => now - e.At < IdleThreshold) ? "idle" : "offline";
        return s;
    }

    void ReadClaudeTranscriptEvent(JsonElement root, double now)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        if (TryProp(root, "isSidechain", out var side) && side.ValueKind == JsonValueKind.True) return;
        var id = StringVal(root, "sessionId");
        var at = ParseIso(StringVal(root, "timestamp"));
        if (string.IsNullOrEmpty(id) || !at.HasValue || at > now + 5) return;
        var type = StringVal(root, "type");
        string state = null;
        var attn = AttentionKind.None;
        if (type == "user" || type == "api-request") state = "working";
        if (type == "assistant" && TryProp(root, "message", out var message))
        {
            var reason = StringVal(message, "stop_reason");
            state = reason == "end_turn" || reason == "stop_sequence" ? "idle" : "working";
            if (state == "working" && now - at.Value < NeedsInputTTL
                && TryProp(message, "content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    if (StringVal(block, "type") == "tool_use" && IsQuestionTool(StringVal(block, "name")))
                    {
                        attn = AttentionKind.Question;
                        break;
                    }
                }
            }
        }
        if (state != null && (!_claudeTranscriptEvents.TryGetValue(id, out var previous) || at >= previous.At))
        {
            _claudeTranscriptEvents[id] = new AgentEvent(state, at.Value);
            _claudeTranscriptAttention[id] = attn;
        }
    }

    // MARK: - Codex

    CodexStatus ReadCodex()
    {
        var now = Now();
        double lastMtime = 0;
        _codexTranscriptAttention = AttentionKind.None;
        _codexTranscriptAttentionAt = 0;

        // Whole-tree scan just for the freshest mtime (drives working/idle).
        if (Directory.Exists(_codexDir))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_codexDir, "*.jsonl", SearchOption.AllDirectories))
                {
                    var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero)
                        .ToUnixTimeMilliseconds() / 1000.0;
                    if (mtime > lastMtime) lastMtime = mtime;
                }
            }
            catch
            {
                // partial scan is fine
            }
        }

        // Tokens + rate limits + pending question tool calls from today's day directory.
        var today = DateTime.Today;
        var dayDir = Path.Combine(_codexDir, $"{today.Year:D4}", $"{today.Month:D2}", $"{today.Day:D2}");

        var tokensToday = 0;
        JsonElement? latestRateLimits = null;
        JsonDocument latestRateLimitsDoc = null;
        double latestRateLimitsTs = 0;

        if (Directory.Exists(dayDir))
        {
            foreach (var file in Directory.EnumerateFiles(dayDir, "*.jsonl"))
            {
                double fileMtime = 0;
                try
                {
                    fileMtime = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero)
                        .ToUnixTimeMilliseconds() / 1000.0;
                }
                catch { }
                var scanQuestions = now - fileMtime < IdleThreshold;

                var lines = ReadLines(file);
                if (lines == null) continue;
                var sessionMaxTokens = 0;
                var pendingQuestions = scanQuestions ? new Dictionary<string, double>() : null;
                foreach (var line in lines)
                {
                    var hasTokenCount = line.Contains("\"token_count\"");
                    var hasCallEvent = scanQuestions && (line.Contains("\"function_call\"") || line.Contains("\"function_call_output\"")
                        || line.Contains("\"task_complete\"") || line.Contains("\"turn_aborted\""));
                    if (!hasTokenCount && !hasCallEvent) continue;

                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(line); } catch { continue; }
                    var root = doc.RootElement;
                    if (TryProp(root, "payload", out var payload))
                    {
                        var ptype = StringVal(payload, "type");
                        if (ptype == "token_count")
                        {
                            if (TryProp(payload, "info", out var info)
                                && TryProp(info, "total_token_usage", out var totalUsage))
                            {
                                var total = IntVal(totalUsage, "total_tokens");
                                if (total > sessionMaxTokens) sessionMaxTokens = total;
                            }
                            if (TryProp(payload, "rate_limits", out var rl))
                            {
                                var e = ParseIso(StringVal(root, "timestamp")) ?? 0;
                                if (e >= latestRateLimitsTs)
                                {
                                    latestRateLimitsTs = e;
                                    latestRateLimitsDoc?.Dispose();
                                    latestRateLimitsDoc = doc; // keep doc alive for rl
                                    latestRateLimits = rl;
                                    continue;
                                }
                            }
                        }
                        else if (pendingQuestions != null)
                        {
                            if (ptype == "function_call" && IsQuestionTool(StringVal(payload, "name")))
                            {
                                var callId = StringVal(payload, "call_id") ?? "";
                                var at = ParseIso(StringVal(root, "timestamp")) ?? fileMtime;
                                pendingQuestions[callId] = at;
                            }
                            else if (ptype == "function_call_output")
                            {
                                var callId = StringVal(payload, "call_id") ?? "";
                                pendingQuestions.Remove(callId);
                            }
                            else if (ptype is "task_complete" or "turn_aborted")
                            {
                                pendingQuestions.Clear();
                            }
                        }
                    }
                    doc.Dispose();
                }
                tokensToday += sessionMaxTokens;
                if (pendingQuestions != null)
                {
                    foreach (var at in pendingQuestions.Values)
                    {
                        if (now - at < NeedsInputTTL && at >= _codexTranscriptAttentionAt)
                        {
                            _codexTranscriptAttention = AttentionKind.Question;
                            _codexTranscriptAttentionAt = at;
                        }
                    }
                }
            }
        }

        var s = new CodexStatus { TokensToday = tokensToday };
        s.Status = StatusFromDelta(lastMtime > 0 ? now - lastMtime : 1e9);
        if (latestRateLimits.HasValue)
        {
            // Same window-length classification as UsageFetcher.FetchCodex:
            // since Codex dropped the 5h limit (2026-07) its session logs put
            // the weekly window in the "primary" slot, so sort by length.
            var rl = latestRateLimits.Value;
            foreach (var (slot, fallbackMin) in new[] { ("primary", 300), ("secondary", 7 * 1440) })
            {
                if (!TryProp(rl, slot, out var w)) continue;
                var pct = DoubleVal(w, "used_percent");
                var winMin = (int?)DoubleVal(w, "window_minutes");
                int? resetMin = null;
                var reset = DoubleVal(w, "resets_at");
                if (reset.HasValue) resetMin = Math.Max(0, (int)((reset.Value - now) / 60));
                if ((winMin ?? fallbackMin) >= 2 * 1440)
                {
                    if (!s.WeeklyPct.HasValue)
                    {
                        s.WeeklyPct = pct;
                        s.WeeklyWindowMin = winMin;
                        s.WeeklyResetMin = resetMin;
                    }
                }
                else if (!s.PrimaryPct.HasValue)
                {
                    s.PrimaryPct = pct;
                    s.PrimaryWindowMin = winMin;
                    s.PrimaryResetMin = resetMin;
                }
            }
        }
        latestRateLimitsDoc?.Dispose();
        return s;
    }

    // MARK: - Gemini (Antigravity transcripts)

    GeminiStatus ReadGemini()
    {
        var now = Now();
        double lastMtime = 0;
        _geminiTranscriptStates.Clear();
        double? pendingApprovalDelayMs = null;

        var brain = Path.Combine(_geminiDir, "brain");
        if (Directory.Exists(brain))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(brain, "transcript.jsonl", SearchOption.AllDirectories))
                {
                    double mtime;
                    try
                    {
                        mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero)
                            .ToUnixTimeMilliseconds() / 1000.0;
                    }
                    catch { continue; }
                    if (mtime > lastMtime) lastMtime = mtime;
                    if (now - mtime >= IdleThreshold) continue;

                    var parsed = ParseAntigravityTranscript(file, mtime, now, out var delayMs);
                    if (parsed.HasValue)
                    {
                        var convId = Path.GetFileName(Path.GetDirectoryName(file)) ?? file;
                        _geminiTranscriptStates[convId] = parsed.Value;
                        if (delayMs.HasValue && (!pendingApprovalDelayMs.HasValue || delayMs.Value < pendingApprovalDelayMs.Value))
                            pendingApprovalDelayMs = delayMs;
                    }
                }
            }
            catch
            {
                // a partial scan is enough for working/idle
            }
        }
        if (pendingApprovalDelayMs.HasValue)
            ScheduleDelayedRecheck((int)Math.Ceiling(pendingApprovalDelayMs.Value));

        return new GeminiStatus
        {
            TokensToday = 0,
            NeedsInput = false,
            Status = StatusFromDelta(lastMtime > 0 ? now - lastMtime : 1e9),
        };
    }

    static (AgentEvent Event, AttentionKind Attention)? ParseAntigravityTranscript(
        string path, double fileMtime, double now, out double? approvalDelayMs)
    {
        approvalDelayMs = null;
        var lines = ReadLines(path);
        if (lines == null || lines.Length == 0) return null;

        string lastStepType = null;
        double lastStepAt = fileMtime;
        int lastToolCallCount = 0;
        bool lastHasQuestionTool = false;
        bool lastHasBypassSandbox = false;
        int genericAfter = 0;
        bool hadRequestFeedbackInTurn = false;

        foreach (var line in lines)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); } catch { continue; }
            using (doc)
            {
                var root = doc.RootElement;
                var type = StringVal(root, "type");
                if (string.IsNullOrEmpty(type)) continue;
                var at = ParseIso(StringVal(root, "created_at")) ?? fileMtime;
                if (type == "GENERIC")
                {
                    genericAfter++;
                    continue;
                }
                if (type == "USER_INPUT")
                    hadRequestFeedbackInTurn = false;

                lastStepType = type;
                lastStepAt = at;
                genericAfter = 0;
                lastToolCallCount = 0;
                lastHasQuestionTool = false;
                lastHasBypassSandbox = false;

                if (TryProp(root, "tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                {
                    lastToolCallCount = calls.GetArrayLength();
                    foreach (var call in calls.EnumerateArray())
                    {
                        var name = StringVal(call, "name");
                        if (IsQuestionTool(name)) lastHasQuestionTool = true;
                        if (TryProp(call, "args", out var args))
                        {
                            if (string.Equals(name, "run_command", StringComparison.OrdinalIgnoreCase)
                                && IsTrueFlag(args, "BypassSandbox"))
                                lastHasBypassSandbox = true;
                            if (name is "write_file" or "edit_file"
                                && TryProp(args, "ArtifactMetadata", out var meta)
                                && IsTrueFlag(meta, "RequestFeedback"))
                                hadRequestFeedbackInTurn = true;
                        }
                    }
                }
            }
        }

        if (lastStepType == null) return null;

        if (lastStepType == "USER_INPUT")
        {
            var st = now - lastStepAt < PromptGrace ? "working" : "idle";
            return (new AgentEvent(st, lastStepAt), AttentionKind.None);
        }

        if (lastToolCallCount > 0)
        {
            if (genericAfter < lastToolCallCount)
            {
                if (lastHasQuestionTool && now - lastStepAt < NeedsInputTTL)
                    return (new AgentEvent("working", lastStepAt, false, true), AttentionKind.Question);
                if (lastHasBypassSandbox && now - lastStepAt < NeedsInputTTL)
                {
                    var elapsed = now - lastStepAt;
                    if (elapsed >= AntigravityApprovalDelaySec)
                        return (new AgentEvent("working", lastStepAt, false, true), AttentionKind.Approval);
                    approvalDelayMs = (AntigravityApprovalDelaySec - elapsed) * 1000.0 + 50.0;
                }
                var st = now - lastStepAt < WorkingEventTTL ? "working" : "idle";
                return (new AgentEvent(st, lastStepAt, false, true), AttentionKind.None);
            }
            else
            {
                var st = now - lastStepAt < PostToolGrace ? "working" : "idle";
                return (new AgentEvent(st, lastStepAt, true, false), AttentionKind.None);
            }
        }

        // Model response with no tool calls: turn finished.
        var attn = hadRequestFeedbackInTurn && now - lastStepAt < NeedsInputTTL
            ? AttentionKind.Approval : AttentionKind.None;
        return (new AgentEvent("idle", lastStepAt), attn);
    }
}
