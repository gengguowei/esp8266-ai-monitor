using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIClockBridge;

/// One-click & startup-refreshed hook installer for Codex CLI, Grok CLI,
/// and Antigravity. Forwarded payloads contain only lifecycle metadata and
/// never block or deny user operations:
///   - Codex:       ~/.codex/hooks.json + ~/.codex/config.toml ([features] hooks = true)
///   - Grok:        ~/.grok/hooks/aiclock.json
///   - Antigravity: ~/.gemini/config/hooks.json ("aiclock-bridge" bundle)
static class AgentHooks
{
    public const string ScriptFileName = "aiclock-hook.cmd";
    public const string AntigravityBundleName = "aiclock-bridge";

    static readonly JsonDocumentOptions JsonOptions =
        new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    static readonly JsonSerializerOptions WriteJsonOptions = new() { WriteIndented = true };

    static readonly string[] CodexMatcherEvents = { "PreToolUse", "PostToolUse", "PermissionRequest" };
    static readonly string[] CodexFlatEvents = { "SessionStart", "SessionEnd", "UserPromptSubmit", "Stop" };

    static readonly string[] GrokMatcherEvents = { "PreToolUse", "PostToolUse", "PostToolUseFailure", "PermissionRequest" };
    static readonly string[] GrokFlatEvents =
    {
        "Notification", "Elicitation", "ElicitationResult",
        "UserPromptSubmit", "SessionStart", "SessionEnd", "Stop", "StopFailure",
    };

    static readonly string[] AntigravityMatcherEvents = { "PreToolUse", "PostToolUse" };
    static readonly string[] AntigravityFlatEvents = { "SessionStart", "PreInvocation", "PostInvocation", "Stop" };

    public static string BuildForwarderScript(int port = 8765) =>
        "@echo off\r\n"
        + "if /i \"%1\"==\"gemini\" (\r\n"
        + $"  curl.exe -sf -m 1 -X POST -H Content-Type:application/json --data-binary @- http://127.0.0.1:{port}/hook/gemini 2>NUL\r\n"
        + "  if errorlevel 1 (\r\n"
        + "    if /i \"%2\"==\"PreToolUse\" (echo {\"decision\":\"allow\"}) else if /i \"%2\"==\"Stop\" (echo {\"decision\":\"stop\"}) else (echo {})\r\n"
        + "  )\r\n"
        + "  exit /b 0\r\n"
        + ")\r\n"
        + $"curl.exe -sf -m 1 -X POST -H Content-Type:application/json --data-binary @- http://127.0.0.1:{port}/hook/%1 >NUL 2>&1\r\n"
        + "exit /b 0\r\n";

    public static string ScriptPath(string appDataDir = null)
    {
        var root = string.IsNullOrWhiteSpace(appDataDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : appDataDir;
        return Path.Combine(root, "AIClockBridge", ScriptFileName);
    }

    // Codex on Windows invokes command hooks via PowerShell, where a bare quoted
    // path string is echoed instead of executed. Calling via `cmd.exe /d /c`
    // avoids PowerShell's bare-string bug and works in both PowerShell and cmd.
    internal static string CodexCommand(string scriptPath, bool useAppDataEnv = false) =>
        useAppDataEnv
            ? "cmd.exe /d /c call \"%APPDATA%\\AIClockBridge\\" + ScriptFileName + "\" codex"
            : $"cmd.exe /d /c call \"{scriptPath}\" codex";

    internal static string GrokCommand(string scriptPath) => $"\"{scriptPath}\" grok";

    internal static string AntigravityCommand(string scriptPath, string eventName) =>
        $"\"{scriptPath}\" gemini {eventName}";

    public sealed class InstallReport
    {
        public string ScriptPath;
        public string CodexHooksPath;
        public string CodexConfigPath;
        public string GrokHooksPath;
        public string AntigravityHooksPath;
    }

    public static InstallReport InstallAll(string userProfile = null, string appDataDir = null, int port = 8765)
    {
        var profile = string.IsNullOrWhiteSpace(userProfile)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfile;
        var useAppDataEnv = string.IsNullOrWhiteSpace(appDataDir);
        var scriptPath = ScriptPath(appDataDir);

        Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
        WriteAtomic(scriptPath, BuildForwarderScript(port), backup: false);

        var codexDir = Path.Combine(profile, ".codex");
        var codexHooksPath = Path.Combine(codexDir, "hooks.json");
        var codexConfigPath = Path.Combine(codexDir, "config.toml");
        InstallCodexHooks(codexHooksPath, CodexCommand(scriptPath, useAppDataEnv));
        EnsureCodexHooksFeature(codexConfigPath);

        var grokHooksPath = Path.Combine(profile, ".grok", "hooks", "aiclock.json");
        InstallGrokHooks(grokHooksPath, GrokCommand(scriptPath));

        var agyHooksPath = Path.Combine(profile, ".gemini", "config", "hooks.json");
        InstallAntigravityHooks(agyHooksPath, scriptPath);

        return new InstallReport
        {
            ScriptPath = scriptPath,
            CodexHooksPath = codexHooksPath,
            CodexConfigPath = codexConfigPath,
            GrokHooksPath = grokHooksPath,
            AntigravityHooksPath = agyHooksPath,
        };
    }

    public static bool IsAllInstalled(string userProfile = null, string appDataDir = null)
    {
        var profile = string.IsNullOrWhiteSpace(userProfile)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfile;
        var scriptPath = ScriptPath(appDataDir);
        if (!File.Exists(scriptPath)) return false;

        var codexHooksPath = Path.Combine(profile, ".codex", "hooks.json");
        var codexConfigPath = Path.Combine(profile, ".codex", "config.toml");
        var grokHooksPath = Path.Combine(profile, ".grok", "hooks", "aiclock.json");
        var agyHooksPath = Path.Combine(profile, ".gemini", "config", "hooks.json");

        return HasRegisteredHooksJson(codexHooksPath, CodexMatcherEvents, CodexFlatEvents)
            && HasCodexFeatureEnabled(codexConfigPath)
            && HasRegisteredHooksJson(grokHooksPath, GrokMatcherEvents, GrokFlatEvents)
            && HasRegisteredAntigravityHooks(agyHooksPath);
    }

    public static void RefreshIfInstalled(int port = 8765)
    {
        try
        {
            var scriptPath = ScriptPath();
            if (!File.Exists(scriptPath)) return;
            var desired = BuildForwarderScript(port);
            if (File.ReadAllText(scriptPath) == desired) return;
            WriteAtomic(scriptPath, desired, backup: false);
            Log.Write($"[hooks] updated {scriptPath}");
        }
        catch (Exception ex)
        {
            Log.Write($"[hooks] refresh failed: {ex.Message}");
        }
    }

    static void InstallCodexHooks(string path, string command)
    {
        var root = ReadJsonObject(path, "Codex hooks.json");
        if (root["hooks"] == null) root["hooks"] = new JsonObject();
        if (root["hooks"] is not JsonObject hooks)
            throw new InvalidDataException("Codex hooks.json 的 hooks 字段不是对象");

        foreach (var ev in CodexMatcherEvents)
            UpsertHookEntry(hooks, ev, matcher: ".*", command, timeout: 3);
        foreach (var ev in CodexFlatEvents)
            UpsertHookEntry(hooks, ev, matcher: null, command, timeout: 3);

        WriteAtomic(path, root.ToJsonString(WriteJsonOptions), backup: true);
    }

    static void InstallGrokHooks(string path, string command)
    {
        var root = ReadJsonObject(path, "Grok hooks aiclock.json");
        if (root["hooks"] == null) root["hooks"] = new JsonObject();
        if (root["hooks"] is not JsonObject hooks)
            throw new InvalidDataException("Grok hooks 的 hooks 字段不是对象");

        foreach (var ev in GrokMatcherEvents)
            UpsertHookEntry(hooks, ev, matcher: ".*", command, timeout: 3);
        foreach (var ev in GrokFlatEvents)
            UpsertHookEntry(hooks, ev, matcher: null, command, timeout: 3);

        WriteAtomic(path, root.ToJsonString(WriteJsonOptions), backup: true);
    }

    static void InstallAntigravityHooks(string path, string scriptPath)
    {
        var root = ReadJsonObject(path, "Antigravity hooks.json");
        var bundle = new JsonObject();
        foreach (var ev in AntigravityMatcherEvents)
        {
            bundle[ev] = new JsonArray(new JsonObject
            {
                ["matcher"] = "*",
                ["hooks"] = new JsonArray(new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = AntigravityCommand(scriptPath, ev),
                    ["timeout"] = 5,
                }),
            });
        }
        foreach (var ev in AntigravityFlatEvents)
        {
            bundle[ev] = new JsonArray(new JsonObject
            {
                ["type"] = "command",
                ["command"] = AntigravityCommand(scriptPath, ev),
                ["timeout"] = 5,
            });
        }
        root[AntigravityBundleName] = bundle;
        WriteAtomic(path, root.ToJsonString(WriteJsonOptions), backup: true);
    }

    static void EnsureCodexHooksFeature(string path)
    {
        var content = File.Exists(path) ? File.ReadAllText(path) : "";
        var updated = MergeCodexFeaturesToml(content);
        if (updated == content && File.Exists(path)) return;
        WriteAtomic(path, updated, backup: true);
    }

    internal static string MergeCodexFeaturesToml(string toml)
    {
        var nl = toml.Contains("\r\n") ? "\r\n" : "\n";
        var lines = string.IsNullOrEmpty(toml)
            ? new List<string>()
            : toml.Replace("\r\n", "\n").Split('\n').ToList();

        var featuresIdx = -1;
        var sectionEnd = lines.Count;
        var hooksLineIdx = -1;

        for (int i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (featuresIdx >= 0) { sectionEnd = i; break; }
                if (string.Equals(trimmed, "[features]", StringComparison.OrdinalIgnoreCase))
                    featuresIdx = i;
            }
            else if (featuresIdx >= 0)
            {
                var eq = trimmed.IndexOf('=');
                if (eq > 0 && trimmed[..eq].Trim().Equals("hooks", StringComparison.OrdinalIgnoreCase))
                    hooksLineIdx = i;
            }
        }

        if (hooksLineIdx >= 0)
        {
            lines[hooksLineIdx] = "hooks = true";
        }
        else if (featuresIdx >= 0)
        {
            lines.Insert(featuresIdx + 1, "hooks = true");
        }
        else
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
                lines.Add("");
            lines.Add("[features]");
            lines.Add("hooks = true");
        }

        var joined = string.Join(nl, lines);
        return joined.EndsWith(nl) ? joined : joined + nl;
    }

    static bool HasCodexFeatureEnabled(string path)
    {
        if (!File.Exists(path)) return false;
        bool inFeatures = false;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inFeatures = string.Equals(line, "[features]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inFeatures) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            if (line[..eq].Trim().Equals("hooks", StringComparison.OrdinalIgnoreCase))
            {
                var val = line[(eq + 1)..].Split('#')[0].Trim();
                return string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }

    static bool HasRegisteredHooksJson(string path, string[] matcherEvents, string[] flatEvents)
    {
        if (!File.Exists(path)) return false;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: JsonOptions) as JsonObject;
            if (root?["hooks"] is not JsonObject hooks) return false;
            foreach (var ev in matcherEvents.Concat(flatEvents))
            {
                if (hooks[ev] is not JsonArray entries) return false;
                var found = entries.OfType<JsonObject>().Any(entry =>
                    entry["hooks"] is JsonArray handlers && handlers.OfType<JsonObject>().Any(IsOurHandler));
                if (!found) return false;
            }
            return true;
        }
        catch { return false; }
    }

    static bool HasRegisteredAntigravityHooks(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: JsonOptions) as JsonObject;
            if (root?[AntigravityBundleName] is not JsonObject bundle) return false;
            foreach (var ev in AntigravityMatcherEvents)
            {
                if (bundle[ev] is not JsonArray entries) return false;
                if (!entries.OfType<JsonObject>().Any(e =>
                    e["hooks"] is JsonArray handlers && handlers.OfType<JsonObject>().Any(IsOurHandler)))
                    return false;
            }
            foreach (var ev in AntigravityFlatEvents)
            {
                if (bundle[ev] is not JsonArray handlers) return false;
                if (!handlers.OfType<JsonObject>().Any(IsOurHandler)) return false;
            }
            return true;
        }
        catch { return false; }
    }

    static bool IsOurHandler(JsonObject h) =>
        h["command"]?.ToString()?.Contains(ScriptFileName, StringComparison.OrdinalIgnoreCase) == true;

    static void UpsertHookEntry(JsonObject hooks, string ev, string matcher, string command, int timeout)
    {
        if (hooks[ev] == null) hooks[ev] = new JsonArray();
        if (hooks[ev] is not JsonArray entries)
            throw new InvalidDataException($"{ev} hooks 格式无效");

        foreach (var entry in entries.OfType<JsonObject>())
        {
            if (entry["hooks"] is not JsonArray handlers) continue;
            foreach (var h in handlers.OfType<JsonObject>())
            {
                if (!IsOurHandler(h)) continue;
                h["type"] = "command";
                h["command"] = command;
                h["timeout"] = timeout;
                if (matcher != null) entry["matcher"] = matcher;
                return;
            }
        }

        var newEntry = new JsonObject();
        if (matcher != null) newEntry["matcher"] = matcher;
        newEntry["hooks"] = new JsonArray(new JsonObject
        {
            ["type"] = "command",
            ["command"] = command,
            ["timeout"] = timeout,
        });
        entries.Add(newEntry);
    }

    static JsonObject ReadJsonObject(string path, string label)
    {
        if (!File.Exists(path)) return new JsonObject();
        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        return JsonNode.Parse(text, documentOptions: JsonOptions) as JsonObject
            ?? throw new InvalidDataException($"{label} 不是有效的 JSON 对象");
    }

    static void WriteAtomic(string path, string content, bool backup)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var original = File.Exists(path) ? File.ReadAllText(path) : null;
        if (original == content) return;
        if (backup && original != null)
            File.Copy(path, path + ".aiclock-" + Guid.NewGuid().ToString("N") + ".bak");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
