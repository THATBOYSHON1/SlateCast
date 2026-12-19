using System.Net.Http;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using SlateCast.Shared.Contracts;
using SlateCast.Shared.Models;

namespace SlateCast.Host.Wpf.Services;

/// <summary>
/// Host-side SignalR signaling client. Works identically against Azure Container Apps or Local LAN mode.
/// </summary>
public sealed class HostSignalingClient : IAsyncDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private HubConnection? _connection;

    public bool IsConnected => _connection?.State == HubConnectionState.Connected;

    public event Action<ViewerInfoDto>? ViewerJoinRequested;
    public event Action<string, string>? ViewerLeft;
    public event Action<string, SdpPayload>? AnswerReceived;
    public event Action<string, IceCandidatePayload>? IceCandidateReceived;
    public event Action<string>? ConnectionStateChanged;
    public event Action<string, RemoteCommandDto>? RemoteCommandReceived;

    public async Task<IceConfigDto> FetchIceConfigAsync(string baseUrl, string? roomPin = null, CancellationToken ct = default)
    {
        try
        {
            var query = !string.IsNullOrWhiteSpace(roomPin) ? $"?room={Uri.EscapeDataString(roomPin)}" : "";
            var url = $"{baseUrl.TrimEnd('/')}{HubPaths.IceConfig}{query}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-SlateCast-Host", "1");
            using var res = await _http.SendAsync(req, ct);
            if (res.IsSuccessStatusCode)
            {
                var cfg = await res.Content.ReadFromJsonAsync<IceConfigDto>(cancellationToken: ct);
                if (cfg is not null && cfg.IceServers.Count > 0) return cfg;
            }
        }
        catch
        {
            // Fall back to default Cloudflare STUN
        }

        return new IceConfigDto(
            [new IceServerEntry(["stun:stun.cloudflare.com:3478"])],
            false,
            "stun:stun.cloudflare.com:3478");
    }

    public async Task<bool> CheckHealthAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            var url = $"{baseUrl.TrimEnd('/')}{HubPaths.Health}";
            using var res = await _http.GetAsync(url, ct);
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task ConnectAsync(string baseUrl, CancellationToken ct = default)
    {
        await DisconnectAsync();

        var hubUrl = $"{baseUrl.TrimEnd('/')}{HubPaths.Signal}";
        _connection = new HubConnectionBuilder()
            .WithUrl(hubUrl)
            .WithAutomaticReconnect([TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5)])
            .Build();

        _connection.On<ViewerInfoDto>(nameof(ISignalHubClient.ViewerJoinRequested),
            v => ViewerJoinRequested?.Invoke(v));
        _connection.On<string, string>(nameof(ISignalHubClient.ViewerLeft),
            (viewerId, connId) => ViewerLeft?.Invoke(viewerId, connId));
        _connection.On<string, SdpPayload>(nameof(ISignalHubClient.ReceiveAnswer),
            (fromConnId, payload) => AnswerReceived?.Invoke(fromConnId, payload));
        _connection.On<string, IceCandidatePayload>(nameof(ISignalHubClient.ReceiveIceCandidate),
            (fromConnId, payload) => IceCandidateReceived?.Invoke(fromConnId, payload));
        _connection.On<string, RemoteCommandDto>(nameof(ISignalHubClient.ReceiveRemoteCommand),
            (viewerId, cmd) => RemoteCommandReceived?.Invoke(viewerId, cmd));

        _connection.Reconnecting += _ => { ConnectionStateChanged?.Invoke("RECONNECTING"); return Task.CompletedTask; };
        _connection.Reconnected += _ => { ConnectionStateChanged?.Invoke("ONLINE"); return Task.CompletedTask; };
        _connection.Closed += _ => { ConnectionStateChanged?.Invoke("OFFLINE"); return Task.CompletedTask; };

        await _connection.StartAsync(ct);
        ConnectionStateChanged?.Invoke("ONLINE");
    }

    public async Task<RoomCreateResponse> CreateRoomAsync(string pin, string hostName, string presetId, bool requireApproval)
    {
        if (_connection is null) return new RoomCreateResponse(false, pin, "Not connected.");
        return await _connection.InvokeAsync<RoomCreateResponse>(
            nameof(ISignalHubServer.CreateRoom),
            new RoomCreateRequest(pin, hostName, presetId, requireApproval));
    }

    public async Task<RoomCreateResponse> RotatePinAsync(string currentPin, string newPin)
    {
        if (_connection is null) return new RoomCreateResponse(false, currentPin, "Not connected.");
        return await _connection.InvokeAsync<RoomCreateResponse>(
            nameof(ISignalHubServer.RotatePin), currentPin, newPin);
    }

    public async Task ApproveViewerAsync(string pin, string viewerId)
    {
        if (_connection is null) return;
        await _connection.InvokeAsync(nameof(ISignalHubServer.ApproveViewer), pin, viewerId);
    }

    public async Task RejectViewerAsync(string pin, string viewerId, string reason)
    {
        if (_connection is null) return;
        await _connection.InvokeAsync(nameof(ISignalHubServer.RejectViewer), pin, viewerId, reason);
    }

    public async Task KickViewerAsync(string pin, string viewerId, string reason)
    {
        if (_connection is null) return;
        await _connection.InvokeAsync(nameof(ISignalHubServer.KickViewer), pin, viewerId, reason);
    }

    public async Task SendOfferAsync(SdpPayload payload)
    {
        if (_connection is null) return;
        await _connection.InvokeAsync(nameof(ISignalHubServer.SendOffer), payload);
    }

    public async Task SendIceCandidateAsync(IceCandidatePayload payload)
    {
        if (_connection is null) return;
        await _connection.InvokeAsync(nameof(ISignalHubServer.SendIceCandidate), payload);
    }

    public async Task ReportTelemetryAsync(string pin, TelemetrySnapshot snapshot)
    {
        var conn = _connection;
        if (conn is null || conn.State != HubConnectionState.Connected) return;
        try
        {
            await conn.InvokeAsync(nameof(ISignalHubServer.ReportTelemetry), pin, snapshot);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // Normal during disconnect / teardown
        }
    }

    public async Task SetRemoteAllowedAsync(string pin, string viewerId, bool allowed)
    {
        var conn = _connection;
        if (conn is null || conn.State != HubConnectionState.Connected) return;
        try
        {
            await conn.InvokeAsync(nameof(ISignalHubServer.SetRemoteAllowed), pin, viewerId, allowed);
        }
        catch { }
    }

    public async Task DisconnectAsync()
    {
        if (_connection is not null)
        {
            try
            {
                await _connection.StopAsync();
                await _connection.DisposeAsync();
            }
            catch
            {
                // ignore teardown errors
            }
            _connection = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _http.Dispose();
    }
}
