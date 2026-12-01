using System.Collections.Concurrent;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIClockBridge;

// Gemini quota for an Antigravity login. The IDE stores the OAuth session in
// Windows Credential Manager under "gemini:antigravity". The access token lasts
// about an hour; the refresh token is what keeps the login alive. Quota comes
// from the same Cloud Code endpoints Antigravity calls. The token is sent only
// to Google.
static class GeminiUsage
{
    public const string TokenUrl = "https://oauth2.googleapis.com/token";
    public const string LoadUrl = "https://cloudcode-pa.googleapis.com/v1internal:loadCodeAssist";
    public const string SummaryUrl = "https://daily-cloudcode-pa.googleapis.com/v1internal:retrieveUserQuotaSummary";
    public const string ModelsUrl = "https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuota";
    public const string ClientIdSettingKey = "gemini_oauth_client_id";
    public const string ClientSecretSettingKey = "gemini_oauth_client_secret";
    public const string ClientIdEnvVar = "GEMINI_OAUTH_CLIENT_ID";
    public const string ClientSecretEnvVar = "GEMINI_OAUTH_CLIENT_SECRET";
    public const string CredentialTarget = "gemini:antigravity";
    public const string FallbackProject = "aicode-consumers";
    public const string MissingMessage = "未找到 Gemini 登录（Antigravity），请先在 Antigravity 里登录";
    public const string ExpiredMessage = "Gemini 登录已过期，请在 Antigravity 里重新登录";
    public const string MissingClientConfigMessage = "未配置 Gemini OAuth 客户端参数，请在 settings.json 设置 gemini_oauth_client_id / gemini_oauth_client_secret";

    const string Metadata = "{\"ideType\":\"IDE_UNSPECIFIED\",\"platform\":\"PLATFORM_UNSPECIFIED\",\"pluginType\":\"GEMINI\"}";
    // An older CLI user agent omits the Gemini group. The hub agent used by
    // Antigravity 2.34 returns Gemini Models (5h + weekly) for a Pro login.
    const string UserAgent = "antigravity/hub/2.34.0 windows/amd64";

    static readonly object _cacheLock = new();
    static Credential _live;
    static readonly ConcurrentDictionary<string, string> _projectCache = new();

    public sealed class Credential
    {
        public string AccessToken;
        public string RefreshToken;
        public string ClientId;
        public string ClientSecret;
        public DateTimeOffset? ExpiresAt;
        public string Error;
        public bool AuthenticationError;
        public bool TransportError;
        public bool RefreshedNetwork;
    }

    public static (string ClientId, string ClientSecret) ResolveOAuthClient(Credential stored = null)
    {
        var id = !string.IsNullOrWhiteSpace(stored?.ClientId) ? stored.ClientId
            : Environment.GetEnvironmentVariable(ClientIdEnvVar);
        if (string.IsNullOrWhiteSpace(id)) id = Settings.Get(ClientIdSettingKey);
        var secret = !string.IsNullOrWhiteSpace(stored?.ClientSecret) ? stored.ClientSecret
            : Environment.GetEnvironmentVariable(ClientSecretEnvVar);
        if (string.IsNullOrWhiteSpace(secret)) secret = Settings.Get(ClientSecretSettingKey);
        return (id?.Trim(), secret?.Trim());
    }

    public static void InvalidateCache(string refreshToken = null)
    {
        lock (_cacheLock) _live = null;
        if (string.IsNullOrEmpty(refreshToken)) _projectCache.Clear();
        else _projectCache.TryRemove(refreshToken, out _);
    }

    public static Credential ReadCredential()
    {
        var result = new Credential();
        if (!CredStore.Read(CredentialTarget, out var json))
        {
            result.Error = MissingMessage;
            result.AuthenticationError = true;
            return result;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("token", out var token)
                || token.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("凭据里没有 token");
            result.RefreshToken = Str(token, "refresh_token");
            result.AccessToken = Str(token, "access_token");
            result.ClientId = Str(token, "client_id") ?? Str(doc.RootElement, "client_id");
            result.ClientSecret = Str(token, "client_secret") ?? Str(doc.RootElement, "client_secret");
            result.ExpiresAt = When(token, "expiry");
            if (string.IsNullOrEmpty(result.RefreshToken))
            {
                result.Error = ExpiredMessage;
                result.AuthenticationError = true;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            result.Error = "无法读取 Gemini 登录：" + ex.Message;
            result.AuthenticationError = true;
        }
        return result;
    }

    /// Returns a credential with a usable access token. A still-valid token
    /// from the last refresh in this process or from Credential Manager is reused
    /// unless forceRefresh is set (e.g. after a 401/403).
    public static async Task<Credential> EnsureAccess(HttpClient http, Credential stored, bool forceRefresh = false)
    {
        if (stored?.Error != null) return stored;
        var now = DateTimeOffset.UtcNow;
        if (!forceRefresh)
        {
            lock (_cacheLock)
            {
                if (_live != null
                    && _live.RefreshToken == stored.RefreshToken
                    && _live.ExpiresAt.HasValue
                    && _live.ExpiresAt.Value > now.AddSeconds(90)
                    && !string.IsNullOrEmpty(_live.AccessToken))
                    return _live;
            }
            if (!string.IsNullOrEmpty(stored.AccessToken)
                && stored.ExpiresAt.HasValue
                && stored.ExpiresAt.Value > now.AddSeconds(90))
                return stored;
        }

        var (clientId, clientSecret) = ResolveOAuthClient(stored);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            return new Credential { Error = MissingClientConfigMessage, AuthenticationError = true };

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = stored.RefreshToken,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
        };
        string body;
        int code;
        try
        {
            using var resp = await http.PostAsync(TokenUrl, new FormUrlEncodedContent(form));
            code = (int)resp.StatusCode;
            body = await resp.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            return new Credential { Error = "Gemini 登录刷新失败：" + ex.Message, TransportError = true };
        }
        if (code < 200 || code >= 300)
        {
            var rejected = false;
            try
            {
                using var err = JsonDocument.Parse(body);
                var oauth = Str(err.RootElement, "error");
                rejected = oauth == "invalid_grant";
            }
            catch { /* non-JSON error page */ }
            return new Credential
            {
                Error = rejected ? ExpiredMessage : "Gemini 登录刷新失败：HTTP " + code,
                AuthenticationError = rejected,
            };
        }

        JsonDocument tokens;
        try { tokens = JsonDocument.Parse(body); }
        catch (JsonException)
        {
            return new Credential { Error = "Gemini 登录刷新响应不是 JSON" };
        }
        using (tokens)
        {
            var access = Str(tokens.RootElement, "access_token");
            if (string.IsNullOrEmpty(access))
                return new Credential { Error = ExpiredMessage, AuthenticationError = true };
            var refresh = Str(tokens.RootElement, "refresh_token") ?? stored.RefreshToken;
            var expiresIn = 3600;
            if (tokens.RootElement.TryGetProperty("expires_in", out var seconds)
                && seconds.ValueKind == JsonValueKind.Number
                && seconds.TryGetInt32(out var parsed) && parsed > 0)
                expiresIn = parsed;
            var live = new Credential
            {
                AccessToken = access,
                RefreshToken = refresh,
                ClientId = clientId,
                ClientSecret = clientSecret,
                ExpiresAt = now.AddSeconds(expiresIn),
                RefreshedNetwork = true,
            };
            if (refresh != stored.RefreshToken)
            {
                try { CredStore.WriteRefresh(CredentialTarget, stored.RefreshToken, refresh, access, live.ExpiresAt.Value, expiresIn); }
                catch (Exception ex)
                {
                    Log.Write($"[usage] gemini: 写回凭据失败（{ex.Message}），本次继续使用新令牌");
                }
            }
            lock (_cacheLock) _live = live;
            return live;
        }
    }

    public struct HttpBody
    {
        public int Status;
        public string Body;
        public int? RetryAfterSeconds;
        public bool Ok => Status >= 200 && Status < 300;
    }

    public struct ProjectResult
    {
        public string Project;
        public int Status;
        public int? RetryAfterSeconds;
        public bool Ok => Status >= 200 && Status < 300;
    }

    public static async Task<ProjectResult> LoadProject(HttpClient http, string accessToken, string refreshToken = null)
    {
        if (!string.IsNullOrEmpty(refreshToken) && _projectCache.TryGetValue(refreshToken, out var cached))
            return new ProjectResult { Project = cached, Status = 200 };
        var reply = await Post(http, accessToken, LoadUrl,
            "{\"metadata\":" + Metadata + "}");
        if (reply.Status is 401 or 403 or 429)
            return new ProjectResult { Status = reply.Status, RetryAfterSeconds = reply.RetryAfterSeconds };
        var project = FallbackProject;
        if (reply.Ok && !string.IsNullOrEmpty(reply.Body))
        {
            try
            {
                using var doc = JsonDocument.Parse(reply.Body);
                var found = Str(doc.RootElement, "cloudaicompanionProject");
                if (!string.IsNullOrEmpty(found)) project = found;
            }
            catch (JsonException)
            {
                // use fallback project
            }
            if (!string.IsNullOrEmpty(refreshToken))
                _projectCache[refreshToken] = project;
        }
        return new ProjectResult { Project = project, Status = reply.Status };
    }

    public static async Task<HttpBody> Post(HttpClient http, string accessToken, string url, string json)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Client-Metadata", Metadata);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        var status = (int)resp.StatusCode;
        int? retryAfter = null;
        if (status == 429)
        {
            var retry = resp.Headers.RetryAfter;
            if (retry?.Delta is TimeSpan delta)
                retryAfter = Math.Max(0, (int)Math.Ceiling(delta.TotalSeconds));
            else if (retry?.Date is DateTimeOffset date)
                retryAfter = Math.Max(0, (int)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds));
        }
        return new HttpBody { Status = status, Body = await resp.Content.ReadAsStringAsync(), RetryAfterSeconds = retryAfter };
    }

    /// Gemini group from retrieveUserQuotaSummary: 5h and weekly windows.
    public static ProviderUsage ParseSummary(string json, DateTimeOffset now)
    {
        var usage = new ProviderUsage();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch
        {
            usage.Error = "Gemini 用量响应不是 JSON";
            return usage;
        }
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("groups", out var groups)
                || groups.ValueKind != JsonValueKind.Array)
            {
                usage.Error = "Gemini 用量响应里没有额度";
                return usage;
            }
            foreach (var group in groups.EnumerateArray())
            {
                if (!group.TryGetProperty("buckets", out var buckets)
                    || buckets.ValueKind != JsonValueKind.Array) continue;
                foreach (var bucket in buckets.EnumerateArray())
                {
                    var id = Str(bucket, "bucketId");
                    if (!string.Equals(id, "gemini-5h", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(id, "gemini-weekly", StringComparison.OrdinalIgnoreCase)) continue;
                    ApplyBucket(usage, bucket, now);
                }
            }
        }
        if (usage.PrimaryPct == null && usage.WeeklyPct == null)
            usage.Error = "Gemini 用量响应里没有 Gemini 额度";
        else
            usage.FetchedAt = now.UtcDateTime;
        return usage;
    }

    /// Per-model fallback. These buckets share the 5-hour window; a reset more
    /// than eight hours out is treated as the weekly window.
    public static ProviderUsage ParseModels(string json, DateTimeOffset now)
    {
        var usage = new ProviderUsage();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch
        {
            usage.Error = "Gemini 用量响应不是 JSON";
            return usage;
        }
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("buckets", out var buckets)
                || buckets.ValueKind != JsonValueKind.Array)
            {
                usage.Error = "Gemini 用量响应里没有额度";
                return usage;
            }
            double? fiveUsed = null;
            int? fiveReset = null;
            DateTimeOffset? fiveResetAt = null;
            double? weekUsed = null;
            int? weekReset = null;
            DateTimeOffset? weekResetAt = null;
            foreach (var bucket in buckets.EnumerateArray())
            {
                var model = Str(bucket, "modelId") ?? "";
                if (!model.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)) continue;
                var fraction = Num(bucket, "remainingFraction");
                if (fraction == null) continue;
                var resetAt = ParseIso(Str(bucket, "resetTime"));
                var reset = ProviderUsage.RemainingMinutes(resetAt, now);
                var used = Math.Clamp((1 - fraction.Value) * 100, 0, 100);
                if (reset.HasValue && reset.Value > 8 * 60)
                {
                    if (weekUsed == null || used > weekUsed)
                    {
                        weekUsed = used;
                        weekReset = reset;
                        weekResetAt = resetAt;
                    }
                }
                else if (fiveUsed == null || used > fiveUsed)
                {
                    fiveUsed = used;
                    fiveReset = reset;
                    fiveResetAt = resetAt;
                }
            }
            usage.PrimaryPct = fiveUsed;
            usage.PrimaryResetMin = fiveReset;
            usage.PrimaryResetAt = fiveResetAt;
            usage.WeeklyPct = weekUsed;
            usage.WeeklyResetMin = weekReset;
            usage.WeeklyResetAt = weekResetAt;
        }
        if (usage.PrimaryPct == null && usage.WeeklyPct == null)
            usage.Error = "Gemini 用量响应里没有 Gemini 额度";
        else
            usage.FetchedAt = now.UtcDateTime;
        return usage;
    }

    static void ApplyBucket(ProviderUsage usage, JsonElement bucket, DateTimeOffset now)
    {
        var id = Str(bucket, "bucketId") ?? "";
        var fraction = Num(bucket, "remainingFraction");
        if (fraction == null) return;
        var used = Math.Clamp((1 - fraction.Value) * 100, 0, 100);
        var resetAt = ParseIso(Str(bucket, "resetTime"));
        var reset = ProviderUsage.RemainingMinutes(resetAt, now);
        var weekly = string.Equals(id, "gemini-weekly", StringComparison.OrdinalIgnoreCase);
        if (weekly)
        {
            usage.WeeklyPct = used;
            usage.WeeklyResetMin = reset;
            usage.WeeklyResetAt = resetAt;
        }
        else
        {
            usage.PrimaryPct = used;
            usage.PrimaryResetMin = reset;
            usage.PrimaryResetAt = resetAt;
        }
    }

    static DateTimeOffset? ParseIso(string iso)
    {
        if (string.IsNullOrEmpty(iso)) return null;
        if (DateTimeOffset.TryParse(iso, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t))
            return t;
        return null;
    }

    static string Str(JsonElement obj, string key)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.String)
            return v.GetString();
        return null;
    }

    static double? Num(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n)) return n;
        return null;
    }

    static DateTimeOffset? When(JsonElement obj, string key)
    {
        var text = Str(obj, key);
        if (string.IsNullOrEmpty(text)) return null;
        if (DateTimeOffset.TryParse(text, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t))
            return t;
        return null;
    }

    static class CredStore
    {
        const uint Generic = 1;

        public static bool Read(string target, out string json)
        {
            json = null;
            if (!CredRead(target, Generic, 0, out var ptr)) return false;
            try
            {
                var cred = Marshal.PtrToStructure<NativeCredential>(ptr);
                if (cred.CredentialBlobSize == 0 || cred.CredentialBlob == IntPtr.Zero) return false;
                var bytes = new byte[cred.CredentialBlobSize];
                Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
                json = Encoding.UTF8.GetString(bytes);
                return true;
            }
            finally { CredFree(ptr); }
        }

        public static void WriteRefresh(string target, string previousRefresh, string refresh,
                                         string access, DateTimeOffset expiresAt, int expiresIn)
        {
            if (!Read(target, out var json)) return;
            var root = JsonNode.Parse(json) as JsonObject;
            if (root?["token"] is not JsonObject token) return;
            if ((string)token["refresh_token"] != previousRefresh) return;
            token["refresh_token"] = refresh;
            token["access_token"] = access;
            token["expires_in"] = expiresIn;
            token["expiry"] = expiresAt.UtcDateTime.ToString("o");
            var blob = Encoding.UTF8.GetBytes(root.ToJsonString());
            var handle = Marshal.AllocHGlobal(blob.Length);
            try
            {
                Marshal.Copy(blob, 0, handle, blob.Length);
                var cred = new NativeCredential
                {
                    Type = Generic,
                    TargetName = target,
                    UserName = "antigravity",
                    Persist = 2,
                    CredentialBlobSize = (uint)blob.Length,
                    CredentialBlob = handle,
                };
                CredWrite(ref cred, 0);
            }
            finally { Marshal.FreeHGlobal(handle); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct NativeCredential
        {
            public uint Flags;
            public uint Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CredRead(string target, uint type, int reserved, out IntPtr credential);

        [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CredWrite(ref NativeCredential credential, uint flags);

        [DllImport("advapi32")]
        static extern void CredFree(IntPtr buffer);
    }
}
