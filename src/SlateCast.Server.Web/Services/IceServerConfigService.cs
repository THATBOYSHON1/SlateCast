using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SlateCast.Shared.Models;

namespace SlateCast.Server.Web.Services;

/// <summary>
/// Builds WebRTC ICE server configuration with Cloudflare Realtime ephemeral TURN support,
/// static TURN fallback, STUN fallback, and lightweight per-IP rate limiting to protect quota.
/// </summary>
public sealed class IceServerConfigService
{
    public const string DefaultStunUrl = "stun:stun.cloudflare.com:3478";
    private const int DefaultTtlSeconds = 43200;
    private const int MaxMintsPerIpPerMinute = 10;

    private readonly ILogger<IceServerConfigService> _logger;
    private readonly IHostEnvironment _env;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(6) };

    private readonly string _stunUrl;
    private readonly string? _cfTurnKeyId;
    private readonly string? _cfTurnApiToken;
    private readonly int _cfTurnTtlSeconds;
    private readonly string? _staticTurnUrl;
    private readonly string? _staticTurnUsername;
    private readonly string? _staticTurnCredential;

    // Simple per-IP sliding window rate limiter for TURN credential minting
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _ipRequests = new();
    private readonly ConcurrentDictionary<string, (IceConfigDto Config, DateTimeOffset ExpiresAt)> _cachedByRoom = new();

    public IceServerConfigService(IConfiguration configuration, IHostEnvironment env, ILogger<IceServerConfigService> logger)
    {
        _env = env;
        _logger = logger;

        var localEnv = env.IsDevelopment() ? TryLoadLocalDevTurnEnv(env.ContentRootPath) : new Dictionary<string, string>();

        _stunUrl = FirstNonEmpty(
            configuration["STUN_URL"],
            configuration["IceServers:StunUrl"]) ?? DefaultStunUrl;

        _cfTurnKeyId = FirstNonEmpty(
            configuration["CF_TURN_KEY_ID"],
            localEnv.GetValueOrDefault("CF_TURN_KEY_ID"));

        _cfTurnApiToken = FirstNonEmpty(
            configuration["CF_TURN_API_TOKEN"],
            localEnv.GetValueOrDefault("CF_TURN_API_TOKEN"));

        var ttlRaw = FirstNonEmpty(
            configuration["CF_TURN_TTL_SECONDS"],
            localEnv.GetValueOrDefault("CF_TURN_TTL_SECONDS"));
        _cfTurnTtlSeconds = int.TryParse(ttlRaw, out var parsedTtl) && parsedTtl is >= 60 and <= 86400
            ? parsedTtl
            : DefaultTtlSeconds;

        _staticTurnUrl = FirstNonEmpty(
            configuration["TURN_URL"],
            configuration["IceServers:TurnUrl"]);

        _staticTurnUsername = FirstNonEmpty(
            configuration["TURN_USERNAME"],
            configuration["IceServers:TurnUsername"]);

        _staticTurnCredential = FirstNonEmpty(
            configuration["TURN_CREDENTIAL"],
            configuration["IceServers:TurnCredential"]);
    }

    public bool HasCloudflareTurnConfigured =>
        !string.IsNullOrWhiteSpace(_cfTurnKeyId) && !string.IsNullOrWhiteSpace(_cfTurnApiToken);

    public bool HasTurnConfigured =>
        HasCloudflareTurnConfigured || !string.IsNullOrWhiteSpace(_staticTurnUrl);

    public IceConfigDto GetStunOnlyConfig() =>
        new([new IceServerEntry([_stunUrl])], false, _stunUrl);

    public async Task<(IceConfigDto Config, bool RateLimited)> GetConfigAsync(
        string? roomPin,
        string clientIp,
        bool isAuthorizedSession,
        CancellationToken ct = default)
    {
        // Always allow STUN fallback when TURN is not configured
        if (!HasTurnConfigured)
        {
            return (GetStunOnlyConfig(), false);
        }

        // Quota protection: only mint TURN credentials for an active room or authorized host session
        if (!isAuthorizedSession)
        {
            return (GetStunOnlyConfig(), false);
        }

        // Check short-lived room cache first to avoid minting on every page refresh
        if (!string.IsNullOrWhiteSpace(roomPin) &&
            _cachedByRoom.TryGetValue(roomPin, out var cached) &&
            cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return (cached.Config, false);
        }

        // Per-IP rate limit
        if (!TryConsumeIpQuota(clientIp))
        {
            _logger.LogWarning("TURN mint rate limit hit for client {ClientIp}", clientIp);
            return (GetStunOnlyConfig(), true);
        }

        if (HasCloudflareTurnConfigured)
        {
            var cfConfig = await MintCloudflareTurnAsync(ct);
            if (cfConfig is not null)
            {
                if (!string.IsNullOrWhiteSpace(roomPin))
                {
                    _cachedByRoom[roomPin] = (cfConfig, DateTimeOffset.UtcNow.AddMinutes(5));
                }
                return (cfConfig, false);
            }
        }

        if (!string.IsNullOrWhiteSpace(_staticTurnUrl))
        {
            var urls = _staticTurnUrl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var list = new List<IceServerEntry>
            {
                new([_stunUrl]),
                new(urls, _staticTurnUsername, _staticTurnCredential)
            };
            return (new IceConfigDto(list, true, _stunUrl), false);
        }

        return (GetStunOnlyConfig(), false);
    }

    private async Task<IceConfigDto?> MintCloudflareTurnAsync(CancellationToken ct)
    {
        try
        {
            var endpoint = $"https://rtc.live.cloudflare.com/v1/turn/keys/{_cfTurnKeyId}/credentials/generate-ice-servers";
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _cfTurnApiToken);
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { ttl = _cfTurnTtlSeconds }),
                Encoding.UTF8,
                "application/json");

            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("Cloudflare TURN mint returned HTTP {StatusCode}", (int)res.StatusCode);
                return null;
            }

            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("iceServers", out var iceProp))
            {
                return null;
            }

            var servers = new List<IceServerEntry>();

            // Normalize: Cloudflare may return iceServers as a single object OR an array.
            if (iceProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in iceProp.EnumerateArray())
                {
                    var entry = ParseIceEntry(item);
                    if (entry is not null) servers.Add(entry);
                }
            }
            else if (iceProp.ValueKind == JsonValueKind.Object)
            {
                var entry = ParseIceEntry(iceProp);
                if (entry is not null) servers.Add(entry);
            }

            if (servers.Count == 0)
            {
                return null;
            }

            return new IceConfigDto(servers, true, _stunUrl);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Cloudflare TURN mint failed: {Message}", ex.Message);
            return null;
        }
    }

    private static IceServerEntry? ParseIceEntry(JsonElement item)
    {
        var urls = new List<string>();
        if (item.TryGetProperty("urls", out var urlsProp))
        {
            if (urlsProp.ValueKind == JsonValueKind.String)
            {
                var s = urlsProp.GetString();
                if (!string.IsNullOrWhiteSpace(s)) urls.Add(s);
            }
            else if (urlsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in urlsProp.EnumerateArray())
                {
                    var s = u.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) urls.Add(s);
                }
            }
        }

        if (urls.Count == 0) return null;

        var username = item.TryGetProperty("username", out var un) ? un.GetString() : null;
        var credential = item.TryGetProperty("credential", out var cr) ? cr.GetString() : null;
        return new IceServerEntry([.. urls], username, credential);
    }

    private bool TryConsumeIpQuota(string clientIp)
    {
        var now = DateTimeOffset.UtcNow;
        var queue = _ipRequests.GetOrAdd(clientIp, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.Count > 0 && (now - queue.Peek()).TotalSeconds > 60)
            {
                queue.Dequeue();
            }

            if (queue.Count >= MaxMintsPerIpPerMinute)
            {
                return false;
            }

            queue.Enqueue(now);
            return true;
        }
    }

    private static Dictionary<string, string> TryLoadLocalDevTurnEnv(string contentRoot)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new[]
        {
            Path.GetFullPath(Path.Combine(contentRoot, "..", "..", "infra", "azure", "slatecast-turn.local.env")),
            Path.Combine(contentRoot, "slatecast-turn.local.env")
        };

        var file = candidates.FirstOrDefault(File.Exists);
        if (file is null) return dict;

        foreach (var rawLine in File.ReadAllLines(file))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            var key = line[..idx].Trim();
            var value = line[(idx + 1)..].Trim().Trim('"').Trim('\'');
            if (!string.IsNullOrEmpty(value))
            {
                dict[key] = value;
            }
        }

        return dict;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}
