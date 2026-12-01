using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIClockBridge;

// Grok Build quota. The CLI stores an OIDC session in %USERPROFILE%\.grok\auth.json
// after `grok login`. The same session calls the CLI's own billing endpoint
// (cli-chat-proxy.grok.com/v1/billing?format=credits). That response is one
// included-credit percentage plus the current weekly or monthly period — there
// is no separate 5-hour window. The token is sent only to that host.
static class GrokUsage
{
    public const string BillingUrl = "https://cli-chat-proxy.grok.com/v1/billing?format=credits";
    public const string ClientVersion = "1.0.77";
    public const string MissingMessage = "未找到 Grok 登录（~/.grok/auth.json），请运行 grok login";
    public const string ExpiredMessage = "Grok 登录已过期，请运行 grok login";

    static readonly ConcurrentDictionary<string, string> _tokenEndpoints = new(StringComparer.OrdinalIgnoreCase);

    public sealed class Credential
    {
        public string AccessToken;
        public string UserId;
        public string RefreshToken;
        public string ClientId;
        public string Issuer;
        public string PrincipalType;
        public string PrincipalId;
        public string EntryName;
        public bool NeedsRefresh;
        public string Error;
        public bool AuthenticationError;
        public bool TransportError;
    }

    public static Credential ReadAuth(string path, DateTimeOffset now)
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
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("auth.json 不是对象");
            Credential bestRefreshable = null;
            Credential firstExpired = null;
            foreach (var entry in doc.RootElement.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                var token = Str(entry.Value, "key");
                if (string.IsNullOrEmpty(token)) continue;
                var cand = new Credential
                {
                    EntryName = entry.Name,
                    AccessToken = token,
                    UserId = Str(entry.Value, "user_id") ?? "",
                    RefreshToken = Str(entry.Value, "refresh_token"),
                    ClientId = Str(entry.Value, "oidc_client_id"),
                    Issuer = Str(entry.Value, "oidc_issuer"),
                    PrincipalType = Str(entry.Value, "principal_type"),
                    PrincipalId = Str(entry.Value, "principal_id"),
                };
                var expires = When(entry.Value, "expires_at");
                var actuallyExpired = expires.HasValue && expires.Value <= now;
                var shouldRefresh = expires.HasValue && expires.Value <= now.AddSeconds(90);
                if (shouldRefresh && CanRefresh(cand))
                {
                    // The access token lasts about six hours. The refresh token
                    // is what `grok` itself exchanges; a browser login is only
                    // required when that exchange is rejected.
                    cand.NeedsRefresh = true;
                    bestRefreshable ??= cand;
                    continue;
                }
                if (actuallyExpired)
                {
                    cand.Error = ExpiredMessage;
                    cand.AuthenticationError = true;
                    firstExpired ??= cand;
                    continue;
                }
                return cand;
            }
            if (bestRefreshable != null) return bestRefreshable;
            if (firstExpired != null) return firstExpired;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or JsonException or InvalidDataException)
        {
            result.Error = "无法读取 Grok 登录：" + ex.Message;
            result.AuthenticationError = true;
            return result;
        }
        result.Error = MissingMessage;
        result.AuthenticationError = true;
        return result;
    }

    public static bool CanRefresh(Credential auth) =>
        auth != null
        && !string.IsNullOrEmpty(auth.RefreshToken)
        && !string.IsNullOrEmpty(auth.ClientId)
        && !string.IsNullOrEmpty(auth.Issuer);

    /// Exchanges the refresh token and writes the new access token back to auth.json.
    /// A rejected refresh token is the only case that asks the user to log in again.
    public static async Task<Credential> Refresh(HttpClient http, Credential current, string path)
    {
        var result = new Credential();
        if (!CanRefresh(current))
        {
            result.Error = ExpiredMessage;
            result.AuthenticationError = true;
            return result;
        }
        var issuerKey = current.Issuer.TrimEnd('/');
        if (!_tokenEndpoints.TryGetValue(issuerKey, out var endpoint))
        {
            endpoint = issuerKey + "/oauth2/token";
            try
            {
                using var discovery = await http.GetAsync(issuerKey + "/.well-known/openid-configuration");
                if (discovery.IsSuccessStatusCode)
                {
                    using var meta = JsonDocument.Parse(await discovery.Content.ReadAsStringAsync());
                    var advertised = Str(meta.RootElement, "token_endpoint");
                    if (!string.IsNullOrEmpty(advertised)) endpoint = advertised;
                }
            }
            catch
            {
                // The well-known document is an optimization. The token URL above is the one auth.x.ai publishes.
            }
            _tokenEndpoints[issuerKey] = endpoint;
        }

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = current.RefreshToken,
            ["client_id"] = current.ClientId,
        };
        if (!string.IsNullOrEmpty(current.PrincipalType)) form["principal_type"] = current.PrincipalType;
        if (!string.IsNullOrEmpty(current.PrincipalId)) form["principal_id"] = current.PrincipalId;

        string body;
        int code;
        try
        {
            using var resp = await http.PostAsync(endpoint, new FormUrlEncodedContent(form));
            code = (int)resp.StatusCode;
            body = await resp.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            result.Error = "Grok 登录刷新失败：" + ex.Message;
            result.TransportError = true;
            return result;
        }
        if (code < 200 || code >= 300)
        {
            var rejected = false;
            try
            {
                using var err = JsonDocument.Parse(body);
                var oauth = Str(err.RootElement, "error");
                rejected = oauth == "invalid_grant" || oauth == "invalid_client";
            }
            catch { /* non-JSON error page */ }
            result.Error = rejected ? ExpiredMessage : "Grok 登录刷新失败：HTTP " + code;
            result.AuthenticationError = rejected;
            return result;
        }

        JsonDocument tokens;
        try { tokens = JsonDocument.Parse(body); }
        catch (JsonException)
        {
            result.Error = "Grok 登录刷新响应不是 JSON";
            return result;
        }
        using (tokens)
        {
            var access = Str(tokens.RootElement, "access_token");
            if (string.IsNullOrEmpty(access))
            {
                result.Error = ExpiredMessage;
                result.AuthenticationError = true;
                return result;
            }
            var refresh = Str(tokens.RootElement, "refresh_token") ?? current.RefreshToken;
            var expiresIn = 3600;
            if (tokens.RootElement.TryGetProperty("expires_in", out var seconds)
                && seconds.ValueKind == JsonValueKind.Number
                && seconds.TryGetInt32(out var parsed) && parsed > 0)
                expiresIn = parsed;
            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            try { WriteTokens(path, current.EntryName, access, refresh, expiresAt); }
            catch (Exception ex)
            {
                Log.Write($"[usage] grok: 无法写回 auth.json（{ex.Message}），本次继续使用新令牌");
            }

            result.AccessToken = access;
            result.UserId = current.UserId;
            result.RefreshToken = refresh;
            result.ClientId = current.ClientId;
            result.Issuer = current.Issuer;
            result.PrincipalType = current.PrincipalType;
            result.PrincipalId = current.PrincipalId;
            result.EntryName = current.EntryName;
            return result;
        }
    }

    public static void WriteTokens(string path, string entryName, string accessToken, string refreshToken, DateTimeOffset expiresAt)
    {
        var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new InvalidDataException("auth.json 不是对象");
        if (root[entryName] is not JsonObject entry)
            throw new InvalidDataException("auth.json 缺少登录条目");
        entry["key"] = accessToken;
        entry["refresh_token"] = refreshToken;
        entry["expires_at"] = expiresAt.UtcDateTime.ToString("o");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, true);
    }

    /// Maps a billing body onto the weekly slot of ProviderUsage. PrimaryPct
    /// stays empty: Grok has a single credit window, and the screen collapses
    /// to one column when the 5h number is absent.
    public static ProviderUsage Parse(string json, DateTimeOffset now)
    {
        var usage = new ProviderUsage();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch
        {
            usage.Error = "Grok 用量响应不是 JSON";
            return usage;
        }
        using (doc)
        {
            var root = doc.RootElement;
            var config = root;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("config", out var nested)
                && nested.ValueKind == JsonValueKind.Object)
                config = nested;
            if (config.ValueKind != JsonValueKind.Object)
            {
                usage.Error = "Grok 用量响应不是 JSON";
                return usage;
            }

            var usedMonthlyLimitFallback = false;
            var pct = Num(config, "creditUsagePercent") ?? Num(config, "credit_usage_percent");
            if (pct == null)
            {
                var limit = Cent(config, "monthlyLimit") ?? Cent(config, "monthly_limit");
                var used = Cent(config, "used");
                if (limit is > 0 && used != null)
                {
                    pct = 100.0 * used.Value / limit.Value;
                    usedMonthlyLimitFallback = true;
                }
            }
            if (pct == null)
            {
                usage.Error = "Grok 用量响应里没有额度百分比";
                return usage;
            }

            var periodObj = Obj(config, "currentPeriod") ?? Obj(config, "current_period");
            var periodType = periodObj == null ? null : Str(periodObj.Value, "type");
            var end = periodObj == null ? null : Str(periodObj.Value, "end");
            end ??= Str(config, "billingPeriodEnd") ?? Str(config, "billing_period_end");
            var monthly = periodType != null
                ? periodType.Contains("MONTH", StringComparison.OrdinalIgnoreCase)
                : usedMonthlyLimitFallback;
            var resetAt = ParseIso(end);

            usage.Period = monthly ? "month" : "week";
            usage.WeeklyPct = Math.Clamp(pct.Value, 0, 100);
            usage.WeeklyResetAt = resetAt;
            usage.WeeklyResetMin = ProviderUsage.RemainingMinutes(resetAt, now);
            usage.FetchedAt = now.UtcDateTime;
            return usage;
        }
    }

    static DateTimeOffset? ParseIso(string iso)
    {
        if (string.IsNullOrEmpty(iso)) return null;
        if (DateTimeOffset.TryParse(iso, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t))
            return t;
        return null;
    }

    static JsonElement? Obj(JsonElement obj, string key)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.Object)
            return v;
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

    static double? Cent(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n)) return n;
        if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("val", out var inner)
            && inner.ValueKind == JsonValueKind.Number && inner.TryGetDouble(out var c))
            return c;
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
}
