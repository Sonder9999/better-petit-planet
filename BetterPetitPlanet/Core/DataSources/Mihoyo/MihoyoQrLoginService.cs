using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Core.DataSources.Mihoyo;

public enum MihoyoQrLoginState
{
    Created,
    Scanned,
    Confirmed,
    Expired,
    Error
}

public sealed record MihoyoQrPollResult(
    MihoyoQrLoginState State,
    string? Message = null);

public sealed record MihoyoQrLoginCompletionResult(
    bool Success,
    string? SavedCookiePath = null,
    int CookieCount = 0,
    string? Nickname = null,
    string? GameUid = null,
    string? RegionName = null,
    string? ErrorMessage = null);

public sealed class MihoyoQrLoginSession : IDisposable
{
    internal HttpClient HttpClient { get; }
    internal Dictionary<string, string> CapturedCookies { get; } = new(StringComparer.Ordinal);

    public string QrUrl { get; }
    public string Ticket { get; }
    public string DeviceId { get; }
    public string DeviceFp { get; }

    internal MihoyoQrLoginSession(
        HttpClient httpClient,
        string qrUrl,
        string ticket,
        string deviceId,
        string deviceFp)
    {
        HttpClient = httpClient;
        QrUrl = qrUrl;
        Ticket = ticket;
        DeviceId = deviceId;
        DeviceFp = deviceFp;
    }

    internal string BuildCookieHeader()
    {
        return string.Join("; ", CapturedCookies
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .Select(kv => $"{kv.Key}={kv.Value}"));
    }

    public void Dispose()
    {
        HttpClient.Dispose();
    }
}

public interface IMihoyoQrLoginService
{
    Task<MihoyoQrLoginSession> CreateSessionAsync(CancellationToken ct = default);
    Task<MihoyoQrPollResult> PollStatusAsync(MihoyoQrLoginSession session, CancellationToken ct = default);
    Task<MihoyoQrLoginCompletionResult> CompleteLoginAsync(MihoyoQrLoginSession session, CancellationToken ct = default);
}

public interface IMihoyoQrLoginLauncher
{
    Task<bool> ShowQrLoginDialogAsync();
}

/// <summary>
/// 好星友市集（act.mihoyo.com）米游社官方网页端扫码登录客户端：
/// 1. POST passport-api.mihoyo.com/account/ma-cn-passport/web/createQRLogin
/// 2. 轮询 POST passport-api.mihoyo.com/account/ma-cn-passport/web/queryQRLoginStatus（确认后通过 Set-Cookie 下发 cookie_token_v2 / ltoken_v2 等）
/// 3. GET passport-api.mihoyo.com/binding/api/getUserGameRolesByCookieToken?game_biz=hyg_cn
/// 4. POST api-takumi.mihoyo.com/common/badge/v1/login/account（绑定角色并下发 e_hyg_token）
/// 5. 将完整 Cookie 写入相对路径 data/mihoyo_cookies.json
/// </summary>
public sealed class MihoyoQrLoginService : IMihoyoQrLoginService
{
    private const string PassportHost = "https://passport-api.mihoyo.com";
    private const string PublicDataHost = "https://public-data-api.mihoyo.com";
    private const string PassportAppId = "ea8815t10hz4";
    private const string PassportClientType = "4";
    private const string PassportSdkVersion = "2.60.0";
    private const string PassportOrigin = "https://user.mihoyo.com";
    private const string PassportReferer = "https://user.mihoyo.com/";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IMihoyoCookieStore _cookieStore;
    private readonly MihoyoMarketOptions _options;
    private readonly ILogger<MihoyoQrLoginService>? _logger;

    public MihoyoQrLoginService(
        IMihoyoCookieStore cookieStore,
        MihoyoMarketOptions options,
        ILogger<MihoyoQrLoginService>? logger = null)
    {
        _cookieStore = cookieStore ?? throw new ArgumentNullException(nameof(cookieStore));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;
    }

    public async Task<MihoyoQrLoginSession> CreateSessionAsync(CancellationToken ct = default)
    {
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        var httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        try
        {
            string deviceId = Guid.NewGuid().ToString("D");
            string deviceFp = await TryFetchDeviceFpAsync(httpClient, deviceId, ct).ConfigureAwait(false);

            using var req = CreatePassportPostRequest(
                $"{PassportHost}/account/ma-cn-passport/web/createQRLogin",
                "{}",
                deviceId,
                deviceFp);

            using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"获取登录二维码失败: HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})");
            }

            var envelope = JsonSerializer.Deserialize<ApiEnvelope<CreateQrLoginData>>(body, JsonOptions);
            if (envelope is null || envelope.Retcode != 0 || envelope.Data is null ||
                string.IsNullOrWhiteSpace(envelope.Data.Url) || string.IsNullOrWhiteSpace(envelope.Data.Ticket))
            {
                string err = envelope?.Message ?? "返回数据无效";
                throw new InvalidOperationException($"获取登录二维码失败: {err} (retcode={envelope?.Retcode})");
            }

            var session = new MihoyoQrLoginSession(
                httpClient,
                envelope.Data.Url,
                envelope.Data.Ticket,
                deviceId,
                deviceFp);

            ExtractSetCookies(resp, session.CapturedCookies);
            _logger?.LogInformation("已创建米游社扫码登录会话（device_id={DeviceId}）", deviceId);
            return session;
        }
        catch
        {
            httpClient.Dispose();
            throw;
        }
    }

    public async Task<MihoyoQrPollResult> PollStatusAsync(MihoyoQrLoginSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        string payload = JsonSerializer.Serialize(new { ticket = session.Ticket });
        using var req = CreatePassportPostRequest(
            $"{PassportHost}/account/ma-cn-passport/web/queryQRLoginStatus",
            payload,
            session.DeviceId,
            session.DeviceFp);

        string cookieHeader = session.BuildCookieHeader();
        if (!string.IsNullOrWhiteSpace(cookieHeader))
        {
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }

        using var resp = await session.HttpClient.SendAsync(req, ct).ConfigureAwait(false);
        ExtractSetCookies(resp, session.CapturedCookies);

        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return new MihoyoQrPollResult(MihoyoQrLoginState.Error, $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})");
        }

        var envelope = JsonSerializer.Deserialize<ApiEnvelope<QueryQrStatusData>>(body, JsonOptions);
        if (envelope is null)
        {
            return new MihoyoQrPollResult(MihoyoQrLoginState.Error, "二维码状态返回为空");
        }

        if (envelope.Retcode != 0)
        {
            bool expired = envelope.Retcode is -106 or -3501
                || (!string.IsNullOrWhiteSpace(envelope.Message) &&
                    (envelope.Message.Contains("过期", StringComparison.OrdinalIgnoreCase)
                     || envelope.Message.Contains("expired", StringComparison.OrdinalIgnoreCase)));
            return new MihoyoQrPollResult(
                expired ? MihoyoQrLoginState.Expired : MihoyoQrLoginState.Error,
                string.IsNullOrWhiteSpace(envelope.Message) ? $"错误码 {envelope.Retcode}" : envelope.Message);
        }

        string status = envelope.Data?.Status ?? string.Empty;
        if (status.Equals("Confirmed", StringComparison.OrdinalIgnoreCase))
        {
            _logger?.LogInformation("米游社扫码登录已确认，已捕获 {Count} 个登录 Cookie 字段", session.CapturedCookies.Count);
            return new MihoyoQrPollResult(MihoyoQrLoginState.Confirmed, "扫码确认成功");
        }

        if (status.Equals("Scanned", StringComparison.OrdinalIgnoreCase))
        {
            return new MihoyoQrPollResult(MihoyoQrLoginState.Scanned, "已扫码，请在手机上确认登录");
        }

        if (status.Equals("Created", StringComparison.OrdinalIgnoreCase))
        {
            return new MihoyoQrPollResult(MihoyoQrLoginState.Created, "等待扫码");
        }

        return new MihoyoQrPollResult(MihoyoQrLoginState.Expired, $"二维码状态异常: {status}");
    }

    public async Task<MihoyoQrLoginCompletionResult> CompleteLoginAsync(MihoyoQrLoginSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (session.CapturedCookies.Count == 0)
        {
            return new MihoyoQrLoginCompletionResult(
                false,
                ErrorMessage: "扫码已确认，但未收到米游社登录 Cookie，请重试。");
        }

        string gameBiz = string.IsNullOrWhiteSpace(_options.GameBiz) ? "hyg_cn" : _options.GameBiz.Trim();
        string lang = string.IsNullOrWhiteSpace(_options.Lang) ? "zh-cn" : _options.Lang.Trim();
        string apiBase = _options.ApiBaseUrl.TrimEnd('/');

        string? nickname = null;
        string? gameUid = null;
        string? regionName = null;

        try
        {
            // Step 3: 获取星布谷地角色列表
            string rolesUrl = $"{PassportHost}/binding/api/getUserGameRolesByCookieToken?game_biz={Uri.EscapeDataString(gameBiz)}";
            using (var rolesReq = CreateActRequest(HttpMethod.Get, rolesUrl, session.BuildCookieHeader()))
            using (var rolesResp = await session.HttpClient.SendAsync(rolesReq, ct).ConfigureAwait(false))
            {
                ExtractSetCookies(rolesResp, session.CapturedCookies);
                string rolesBody = await rolesResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var rolesEnv = JsonSerializer.Deserialize<ApiEnvelope<GameRoleListData>>(rolesBody, JsonOptions);
                var roles = rolesEnv?.Data?.List;

                var role = roles?.FirstOrDefault(r => r.IsChosen) ?? roles?.FirstOrDefault();
                if (role is not null && !string.IsNullOrWhiteSpace(role.GameUid))
                {
                    nickname = role.Nickname;
                    gameUid = role.GameUid;
                    regionName = role.RegionName;

                    // Step 4: 绑定活动角色，换取 e_hyg_token
                    string loginAccountUrl = $"{apiBase}/common/badge/v1/login/account";
                    string loginBody = JsonSerializer.Serialize(new
                    {
                        game_biz = gameBiz,
                        lang = lang,
                        region = string.IsNullOrWhiteSpace(role.Region) ? "prod_gf_cn" : role.Region,
                        uid = role.GameUid
                    });

                    using var bindReq = CreateActRequest(HttpMethod.Post, loginAccountUrl, session.BuildCookieHeader(), loginBody);
                    using var bindResp = await session.HttpClient.SendAsync(bindReq, ct).ConfigureAwait(false);
                    ExtractSetCookies(bindResp, session.CapturedCookies);
                    string bindText = await bindResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var bindEnv = JsonSerializer.Deserialize<ApiEnvelope<JsonElement>>(bindText, JsonOptions);
                    if (bindEnv is not null && bindEnv.Retcode != 0)
                    {
                        _logger?.LogWarning("绑定星布谷地角色返回 retcode={Retcode}, message={Message}", bindEnv.Retcode, bindEnv.Message);
                    }
                }
                else
                {
                    _logger?.LogWarning("未查询到 game_biz={GameBiz} 的游戏角色，仍将保存已获取的通行证 Cookie", gameBiz);
                }
            }

            if (!session.CapturedCookies.ContainsKey("DEVICEFP") && !string.IsNullOrWhiteSpace(session.DeviceFp))
            {
                session.CapturedCookies["DEVICEFP"] = session.DeviceFp;
            }

            if (!session.CapturedCookies.ContainsKey("_MHYUUID") && !string.IsNullOrWhiteSpace(session.DeviceId))
            {
                session.CapturedCookies["_MHYUUID"] = session.DeviceId;
            }

            // Step 5: 持久化到 data/mihoyo_cookies.json
            string savedPath = await _cookieStore.SaveCookiesAsync(session.CapturedCookies, ct).ConfigureAwait(false);
            _logger?.LogInformation(
                "好星友市集扫码登录完成，已保存 {Count} 项 Cookie 到 {Path}（UID={Uid}, 昵称={Nickname}）",
                session.CapturedCookies.Count,
                savedPath,
                gameUid ?? "-",
                nickname ?? "-");

            return new MihoyoQrLoginCompletionResult(
                true,
                SavedCookiePath: savedPath,
                CookieCount: session.CapturedCookies.Count,
                Nickname: nickname,
                GameUid: gameUid,
                RegionName: regionName);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "扫码登录后绑定角色或保存 Cookie 失败");
            return new MihoyoQrLoginCompletionResult(
                false,
                ErrorMessage: $"登录收尾失败: {ex.Message}");
        }
    }

    private async Task<string> TryFetchDeviceFpAsync(HttpClient client, string deviceId, CancellationToken ct)
    {
        string fallbackFp = GenerateFallbackDeviceFp();
        try
        {
            string seedId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            string seedTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            string extFields = JsonSerializer.Serialize(new
            {
                userAgent = _options.UserAgent,
                browserLanguage = "zh-CN",
                browserPlat = "Win32",
                browserTimeZone = "Asia/Shanghai",
                screenRatio = "1.5"
            });

            string payload = JsonSerializer.Serialize(new
            {
                device_id = deviceId,
                seed_id = seedId,
                seed_time = seedTime,
                platform = PassportClientType,
                device_fp = fallbackFp,
                app_name = string.IsNullOrWhiteSpace(_options.GameBiz) ? "hyg_cn" : _options.GameBiz.Trim(),
                ext_fields = extFields
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{PublicDataHost}/device-fp/api/getFp");
            req.Headers.TryAddWithoutValidation("Origin", PassportOrigin);
            req.Headers.TryAddWithoutValidation("Referer", PassportReferer);
            req.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return fallbackFp;
            }

            string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var env = JsonSerializer.Deserialize<ApiEnvelope<DeviceFpData>>(text, JsonOptions);
            if (env?.Retcode == 0 && !string.IsNullOrWhiteSpace(env.Data?.DeviceFp))
            {
                return env.Data.DeviceFp;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "获取 device_fp 失败，回退本地随机指纹");
        }

        return fallbackFp;
    }

    private HttpRequestMessage CreatePassportPostRequest(
        string url,
        string jsonBody,
        string deviceId,
        string deviceFp)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Origin", PassportOrigin);
        req.Headers.TryAddWithoutValidation("Referer", PassportReferer);
        req.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
        req.Headers.TryAddWithoutValidation("x-rpc-app_id", PassportAppId);
        req.Headers.TryAddWithoutValidation("x-rpc-client_type", PassportClientType);
        req.Headers.TryAddWithoutValidation("x-rpc-device_id", deviceId);
        req.Headers.TryAddWithoutValidation("x-rpc-device_fp", deviceFp);
        req.Headers.TryAddWithoutValidation("x-rpc-device_name", "Chrome");
        req.Headers.TryAddWithoutValidation("x-rpc-device_model", "Chrome%20131.0.0.0");
        req.Headers.TryAddWithoutValidation("x-rpc-sdk_version", PassportSdkVersion);
        req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        return req;
    }

    private HttpRequestMessage CreateActRequest(
        HttpMethod method,
        string url,
        string cookieHeader,
        string? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Origin", _options.Origin);
        req.Headers.TryAddWithoutValidation("Referer", _options.Referer);
        req.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
        if (!string.IsNullOrWhiteSpace(cookieHeader))
        {
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }

        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return req;
    }

    internal static void ExtractSetCookies(HttpResponseMessage response, IDictionary<string, string> target)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders))
        {
            return;
        }

        foreach (string header in setCookieHeaders)
        {
            if (string.IsNullOrWhiteSpace(header))
            {
                continue;
            }

            string[] parts = header.Split(';');
            if (parts.Length == 0)
            {
                continue;
            }

            string pair = parts[0].Trim();
            int eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string name = pair[..eq].Trim();
            string value = pair[(eq + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            bool isDeleted = string.IsNullOrEmpty(value)
                || parts.Skip(1).Any(p => p.Trim().Equals("Max-Age=0", StringComparison.OrdinalIgnoreCase));
            if (isDeleted)
            {
                target.Remove(name);
            }
            else
            {
                target[name] = value;
            }
        }
    }

    private static string GenerateFallbackDeviceFp()
    {
        string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant()[..9];
        return "38d8" + suffix;
    }

    private sealed class ApiEnvelope<T>
    {
        [JsonPropertyName("retcode")]
        public int Retcode { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("data")]
        public T? Data { get; set; }
    }

    private sealed class DeviceFpData
    {
        [JsonPropertyName("device_fp")]
        public string? DeviceFp { get; set; }
    }

    private sealed class CreateQrLoginData
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("ticket")]
        public string? Ticket { get; set; }
    }

    private sealed class QueryQrStatusData
    {
        [JsonPropertyName("status")]
        public string? Status { get; set; }
    }

    private sealed class GameRoleListData
    {
        [JsonPropertyName("list")]
        public List<GameRoleItem>? List { get; set; }
    }

    private sealed class GameRoleItem
    {
        [JsonPropertyName("game_biz")]
        public string? GameBiz { get; set; }

        [JsonPropertyName("region")]
        public string? Region { get; set; }

        [JsonPropertyName("game_uid")]
        public string? GameUid { get; set; }

        [JsonPropertyName("nickname")]
        public string? Nickname { get; set; }

        [JsonPropertyName("region_name")]
        public string? RegionName { get; set; }

        [JsonPropertyName("is_chosen")]
        public bool IsChosen { get; set; }
    }
}
