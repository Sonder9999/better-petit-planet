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
using BetterPetitPlanet.Integrations.Market;

namespace BetterPetitPlanet.Integrations.Mihoyo;

public enum MihoyoQRLoginState
{
    Created,
    Scanned,
    Confirmed,
    Expired,
    Error
}

public sealed record MihoyoQRPollResult(
    MihoyoQRLoginState State,
    string? Message = null);

public sealed record MihoyoQRLoginCompletionResult(
    bool Success,
    string? SavedCookiePath = null,
    int CookieCount = 0,
    string? Nickname = null,
    string? GameUid = null,
    string? RegionName = null,
    string? ErrorMessage = null);

public sealed class MihoyoQRLoginSession : IDisposable
{
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal Dictionary<string, string> CapturedCookies { get; } = new(StringComparer.Ordinal);
    internal MihoyoQRLoginState State { get; set; } = MihoyoQRLoginState.Created;
    private int _disposed;

    [JsonIgnore]
    public string QRURL { get; }
    internal string Ticket { get; }
    internal string DeviceId { get; }
    internal string DeviceFp { get; }

    internal MihoyoQRLoginSession(string QRURL, string ticket, string deviceId, string deviceFp)
    {
        this.QRURL = QRURL;
        Ticket = ticket;
        DeviceId = deviceId;
        DeviceFp = deviceFp;
    }

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal string BuildCookieHeader() =>
        string.Join("; ", CapturedCookies.Select(cookie => $"{cookie.Key}={cookie.Value}"));

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        if (Gate.Wait(0))
        {
            try { CapturedCookies.Clear(); }
            finally { Gate.Release(); }
        }
    }
}

public interface IMihoyoQRLoginService
{
    Task<MihoyoQRLoginSession> CreateSessionAsync(CancellationToken ct = default);
    Task<MihoyoQRPollResult> PollStatusAsync(MihoyoQRLoginSession session, CancellationToken ct = default);
    Task<MihoyoQRLoginCompletionResult> CompleteLoginAsync(MihoyoQRLoginSession session, CancellationToken ct = default);
}

public interface IMihoyoQRLoginLauncher
{
    Task<bool> ShowQRLoginDialogAsync();
}

/// <summary>
/// 好星友市集（act.mihoyo.com）米游社官方网页端扫码登录客户端：
/// 1. POST passport-api.mihoyo.com/account/ma-cn-passport/web/createQRLogin
/// 2. 轮询 POST passport-api.mihoyo.com/account/ma-cn-passport/web/queryQRLoginStatus（确认后通过 Set-Cookie 下发 cookie_token_v2 / ltoken_v2 等）
/// 3. GET passport-api.mihoyo.com/binding/api/getUserGameRolesByCookieToken?game_biz=hyg_cn
/// 4. POST api-takumi.mihoyo.com/common/badge/v1/login/account（绑定角色并下发 e_hyg_token）
/// 5. 将完整 Cookie 写入相对路径 data/mihoyo_cookies.json
/// </summary>
public sealed class MihoyoQRLoginService : IMihoyoQRLoginService
{
    private const string PassportHost = "https://passport-api.mihoyo.com";
    private const string PublicDataHost = "https://public-data-api.mihoyo.com";
    private const string PassportAppId = "ea8815t10hz4";
    private const string PassportClientType = "4";
    private const string PassportSdkVersion = "2.60.0";
    private const string PassportOrigin = "https://user.mihoyo.com";
    private const string PassportReferer = "https://user.mihoyo.com/";

    private static readonly JsonSerializerOptions JSONOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _HTTPClient;
    private readonly IMihoyoCookieStore _cookieStore;
    private readonly MihoyoMarketOptions _options;
    private readonly ILogger<MihoyoQRLoginService>? _logger;

    public MihoyoQRLoginService(IMihoyoCookieStore cookieStore, MihoyoMarketOptions options, HttpClient client,
        ILogger<MihoyoQRLoginService>? logger = null)
    {
        _cookieStore = cookieStore;
        _options = options;
        _HTTPClient = client;
        _logger = logger;
    }

    public async Task<MihoyoQRLoginSession> CreateSessionAsync(CancellationToken ct = default)
    {
        if (!_options.IsSupported)
            throw new InvalidOperationException("Market.UnsupportedRegion");
        try
        {
            string deviceId = Guid.NewGuid().ToString("D");
            string deviceFp = await TryFetchDeviceFpAsync(_HTTPClient, deviceId, ct).ConfigureAwait(false);
            using var request = CreatePassportPostRequest(
                $"{PassportHost}/account/ma-cn-passport/web/createQRLogin", "{}", deviceId, deviceFp);
            using var response = await _HTTPClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("Market.QRCreateFailed");
            var envelope = await ReadAsync<CreateQRLoginData>(response, ct).ConfigureAwait(false);
            if (envelope?.Retcode != 0 || envelope.Data is not { } data || string.IsNullOrWhiteSpace(data.Ticket) ||
                !Uri.TryCreate(data.URL, UriKind.Absolute, out var QRURL) || !MihoyoMarketOptions.IsMihoyoURL(QRURL))
                throw new InvalidDataException("Market.QRCreateFailed");

            var session = new MihoyoQRLoginSession(QRURL.AbsoluteUri, data.Ticket, deviceId, deviceFp);
            ExtractSetCookies(response, session.CapturedCookies);
            return session;
        }
        catch (Exception error) when (!ct.IsCancellationRequested && IsRequestFailure(error))
        {
            _logger?.LogWarning("Market.QRCreateFailed ErrorType={ErrorType}", error.GetType().Name);
            throw new InvalidOperationException("Market.QRCreateFailed");
        }
    }

    public async Task<MihoyoQRPollResult> PollStatusAsync(MihoyoQRLoginSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await session.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            if (session.State is MihoyoQRLoginState.Confirmed or MihoyoQRLoginState.Expired)
                return new(session.State);

            string payload = JsonSerializer.Serialize(new { ticket = session.Ticket });
            using var request = CreatePassportPostRequest(
                $"{PassportHost}/account/ma-cn-passport/web/queryQRLoginStatus", payload, session.DeviceId, session.DeviceFp);
            request.Headers.TryAddWithoutValidation("Cookie", session.BuildCookieHeader());

            using var response = await _HTTPClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new(MihoyoQRLoginState.Error, "Market.QRPollFailed");

            var envelope = await ReadAsync<QueryQRStatusData>(response, ct).ConfigureAwait(false);
            if (envelope?.Retcode != 0)
            {
                if (envelope?.Retcode is -106 or -3501)
                    return new(session.State = MihoyoQRLoginState.Expired);
                return new(MihoyoQRLoginState.Error, "Market.QRPollFailed");
            }

            session.State = envelope.Data?.Status?.ToLowerInvariant() switch
            {
                "confirmed" => MihoyoQRLoginState.Confirmed,
                "scanned" => MihoyoQRLoginState.Scanned,
                "created" => MihoyoQRLoginState.Created,
                "expired" => MihoyoQRLoginState.Expired,
                _ => MihoyoQRLoginState.Error
            };
            if (session.State != MihoyoQRLoginState.Error)
                ExtractSetCookies(response, session.CapturedCookies);
            return new(session.State, session.State == MihoyoQRLoginState.Error ? "Market.QRPollFailed" : null);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && IsRequestFailure(error))
        {
            _logger?.LogWarning("Market.QRPollFailed ErrorType={ErrorType}", error.GetType().Name);
            return new(MihoyoQRLoginState.Error, "Market.QRPollFailed");
        }
        finally
        {
            if (session.IsDisposed)
                session.CapturedCookies.Clear();
            session.Gate.Release();
        }
    }

    public async Task<MihoyoQRLoginCompletionResult> CompleteLoginAsync(
        MihoyoQRLoginSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await session.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            if (session.State != MihoyoQRLoginState.Confirmed || !CookieParseResult.HasAuthentication(session.CapturedCookies))
                return new(false, ErrorMessage: "Market.QRNotConfirmed");
            string gameBiz = _options.GameBiz;
            string rolesURL = $"{PassportHost}/binding/api/getUserGameRolesByCookieToken?game_biz={Uri.EscapeDataString(gameBiz)}";
            using var rolesRequest = _options.CreateRequest(HttpMethod.Get, rolesURL, session.BuildCookieHeader());
            using var rolesResponse = await _HTTPClient.SendAsync(rolesRequest, ct).ConfigureAwait(false);
            GameRoleItem? role = null;
            if (rolesResponse.IsSuccessStatusCode)
            {
                var response = await ReadAsync<GameRoleListData>(rolesResponse, ct).ConfigureAwait(false);
                if (response?.Retcode == 0)
                {
                    ExtractSetCookies(rolesResponse, session.CapturedCookies);
                    role = response.Data?.List?.Where(item => item.GameBiz is null || item.GameBiz == gameBiz)
                        .OrderByDescending(item => item.IsChosen).FirstOrDefault();
                }
            }

            if (role is not null && !string.IsNullOrWhiteSpace(role.GameUid))
            {
                string loginURL = $"{_options.APIBaseURL.TrimEnd('/')}/common/badge/v1/login/account";
                string body = JsonSerializer.Serialize(new
                {
                    game_biz = gameBiz,
                    lang = _options.Lang,
                    region = string.IsNullOrWhiteSpace(role.Region) ? "prod_gf_cn" : role.Region,
                    uid = role.GameUid
                });
                using var bindRequest = _options.CreateRequest(HttpMethod.Post, loginURL, session.BuildCookieHeader(), body);
                using var bindResponse = await _HTTPClient.SendAsync(bindRequest, ct).ConfigureAwait(false);
                if (bindResponse.IsSuccessStatusCode)
                {
                    var result = await ReadAsync<JsonElement>(bindResponse, ct).ConfigureAwait(false);
                    if (result?.Retcode == 0)
                        ExtractSetCookies(bindResponse, session.CapturedCookies);
                }
            }

            session.CapturedCookies.TryAdd("DEVICEFP", session.DeviceFp);
            session.CapturedCookies.TryAdd("_MHYUUID", session.DeviceId);
            int count = session.CapturedCookies.Count;
            ObjectDisposedException.ThrowIf(session.IsDisposed, session);
            string file = await _cookieStore.SaveCookiesAsync(session.CapturedCookies, ct).ConfigureAwait(false);
            session.CapturedCookies.Clear();
            return new(true, file, count, role?.Nickname, role?.GameUid, role?.RegionName);
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            (IsRequestFailure(error) || error is UnauthorizedAccessException or InvalidOperationException))
        {
            _logger?.LogWarning("Market.QRCompleteFailed ErrorType={ErrorType}", error.GetType().Name);
            return new(false, ErrorMessage: "Market.QRCompleteFailed");
        }
        finally
        {
            if (session.IsDisposed)
                session.CapturedCookies.Clear();
            session.Gate.Release();
        }
    }

    private static async Task<APIEnvelope<T>?> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct) =>
        JsonSerializer.Deserialize<APIEnvelope<T>>(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), JSONOptions);

    private static bool IsRequestFailure(Exception error) =>
        error is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException;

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
            var env = JsonSerializer.Deserialize<APIEnvelope<DeviceFpData>>(text, JSONOptions);
            if (env?.Retcode == 0 && !string.IsNullOrWhiteSpace(env.Data?.DeviceFp))
            {
                return env.Data.DeviceFp;
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested && IsRequestFailure(error))
        {
            _logger?.LogDebug("Market.DeviceFingerprintUnavailable ErrorType={ErrorType}", error.GetType().Name);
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
            if (!MarketCookieParser.IsValidPair(name, value))
            {
                continue;
            }

            var domain = parts.Skip(1).Select(part => part.Trim())
                .FirstOrDefault(part => part.StartsWith("Domain=", StringComparison.OrdinalIgnoreCase));
            if (domain is not null && !MarketCookieParser.IsPublisherHost(domain["Domain=".Length..].TrimStart('.'), "mihoyo.com"))
                continue;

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

    private sealed class APIEnvelope<T>
    {
        [JsonRequired, JsonPropertyName("retcode")]
        public int Retcode { get; set; }

        [JsonPropertyName("data")]
        public T? Data { get; set; }
    }

    private sealed class DeviceFpData
    {
        [JsonPropertyName("device_fp")]
        public string? DeviceFp { get; set; }
    }

    private sealed class CreateQRLoginData
    {
        [JsonPropertyName("url")]
        public string? URL { get; set; }

        [JsonPropertyName("ticket")]
        public string? Ticket { get; set; }
    }

    private sealed class QueryQRStatusData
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
