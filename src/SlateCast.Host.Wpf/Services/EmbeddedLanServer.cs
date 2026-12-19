using System.Collections.Concurrent;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SlateCast.Shared.Contracts;
using SlateCast.Shared.Models;

namespace SlateCast.Host.Wpf.Services;

/// <summary>
/// Embedded lightweight ASP.NET Core Kestrel server hosted inside SlateCast.Host.Wpf for
/// true zero-cloud Local Wi-Fi Direct mode on port 5088 (serves /hub/signal, /health,
/// /api/ice-config, and the exact same wwwroot/ PWA viewer).
/// </summary>
public sealed partial class EmbeddedLanServer : IAsyncDisposable
{
    private WebApplication? _app;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _pairedTvPinByCode = new(StringComparer.OrdinalIgnoreCase);

    public Media.HlsStreamService? HlsService { get; set; }
    public bool IsRunning { get; private set; }
    public int ActivePort { get; private set; } = 5088;
    public string StatusText { get; private set; } = "STOPPED";
    public string? LastError { get; private set; }

    public bool AuthorizeTvCode(string code, string roomPin)
    {
        var clean = (code ?? "").Trim().ToUpperInvariant();
        if (clean.Length != 4) return false;
        _pairedTvPinByCode[clean] = roomPin;
        return true;
    }

    public async Task<bool> StartAsync(int port = 5088, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (IsRunning && ActivePort == port) return true;
            await StopInternalAsync();

            var wwwroot = ResolveWwwRoot();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                WebRootPath = wwwroot
            });

            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

            builder.Services.AddSingleton<LanRoomRegistry>();
            builder.Services.AddSignalR(opts =>
            {
                opts.MaximumReceiveMessageSize = 128 * 1024;
            });
            builder.Services.AddCors(opts => opts.AddDefaultPolicy(p =>
                p.AllowAnyHeader().AllowAnyMethod().SetIsOriginAllowed(_ => true).AllowCredentials()));

            var app = builder.Build();
            app.UseCors();

            if (Directory.Exists(wwwroot))
            {
                var fp = new PhysicalFileProvider(wwwroot);
                app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fp });
                app.UseStaticFiles(new StaticFileOptions { FileProvider = fp });
            }

            app.MapGet(HubPaths.Health, (LanRoomRegistry reg) =>
                Results.Ok(new HealthStatusDto(
                    Service: "SlateCast.LAN.Host",
                    Status: "ok",
                    ActiveRooms: reg.ActiveRoomCount,
                    ConnectedViewers: reg.ConnectedViewerCount,
                    TurnConfigured: false,
                    UtcNow: DateTimeOffset.UtcNow)));

            app.MapGet(HubPaths.IceConfig, () =>
                Results.Ok(new IceConfigDto(
                    [new IceServerEntry(["stun:stun.cloudflare.com:3478"])],
                    false,
                    "stun:stun.cloudflare.com:3478")));

            // ---- Smart TV / PS4 In-Memory HLS Endpoints (Zero SSD Writes) ----
            app.MapGet("/hls/stream.m3u8", (HttpContext ctx) =>
            {
                ctx.Response.Headers.CacheControl = "no-store, no-cache";
                ctx.Response.Headers.AccessControlAllowOrigin = "*";
                if (HlsService is null || !HlsService.IsEnabled)
                    return Results.NotFound("HLS stream is not enabled.");
                return Results.Text(HlsService.BuildPlaylist(), "application/vnd.apple.mpegurl");
            });

            app.MapGet("/hls/seg_{seq:long}.ts", (long seq, HttpContext ctx) =>
            {
                ctx.Response.Headers.CacheControl = "no-store, no-cache";
                ctx.Response.Headers.AccessControlAllowOrigin = "*";
                var data = HlsService?.GetSegment(seq);
                if (data is null) return Results.NotFound();
                return Results.File(data, "video/mp2t");
            });

            // ---- 4-Character TV Pairing Endpoints ----
            app.MapGet("/api/tv/status", (string? code, HttpContext ctx) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                var clean = (code ?? "").Trim().ToUpperInvariant();
                if (clean.Length != 4)
                    return Results.Ok(new TvPairStatusDto(clean, false));

                var paired = _pairedTvPinByCode.TryGetValue(clean, out var pin);
                var hlsReady = HlsService is { IsEnabled: true, HasPlaylist: true };
                return Results.Ok(new TvPairStatusDto(
                    Code: clean,
                    Paired: paired,
                    RoomPin: paired ? pin : null,
                    HlsReady: hlsReady,
                    HlsUrl: hlsReady ? "/hls/stream.m3u8" : null));
            });

            app.MapGet("/tv", async ctx =>
            {
                var tvPath = Path.Combine(wwwroot, "tv.html");
                if (File.Exists(tvPath))
                {
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    ctx.Response.Headers.CacheControl = "no-cache";
                    await ctx.Response.SendFileAsync(tvPath);
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                }
            });

            app.MapHub<LanSignalHub>(HubPaths.Signal);

            if (Directory.Exists(wwwroot))
            {
                var indexPath = Path.Combine(wwwroot, "index.html");
                app.MapFallback(async ctx =>
                {
                    if (File.Exists(indexPath))
                    {
                        ctx.Response.ContentType = "text/html; charset=utf-8";
                        await ctx.Response.SendFileAsync(indexPath);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                    }
                });
            }

            await app.StartAsync(ct);

            _app = app;
            ActivePort = port;
            IsRunning = true;
            LastError = null;
            StatusText = $"RUNNING (:{port})";
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            IsRunning = false;
            StatusText = $"ERROR: {ex.Message}";
            return false;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        if (_app is not null)
        {
            try
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }
            catch
            {
                // ignore shutdown exceptions
            }
            _app = null;
        }
        IsRunning = false;
        StatusText = "STOPPED";
    }

    private static string ResolveWwwRoot()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "SlateCast.Server.Web", "wwwroot")),
            @"D:\Users\Shon\Projects\SlateCast\src\SlateCast.Server.Web\wwwroot"
        };
        return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifecycleLock.Dispose();
    }

    // ---- Lightweight in-process SignalR room store & hub ----
    public sealed class LanRoomState
    {
        public required string RoomPin { get; set; }
        public required string HostConnectionId { get; init; }
        public bool RequireApproval { get; set; }
        public ConcurrentDictionary<string, ViewerInfoDto> ViewersById { get; } = new();
        public ConcurrentDictionary<string, string> ViewerIdByConn { get; } = new();
    }

    public sealed partial class LanRoomRegistry
    {
        private readonly ConcurrentDictionary<string, LanRoomState> _rooms = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _hostPin = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _viewerPin = new(StringComparer.Ordinal);

        [GeneratedRegex(@"^\d{6}$")]
        private static partial Regex PinRegex();

        public int ActiveRoomCount => _rooms.Count;
        public int ConnectedViewerCount => _rooms.Values.Sum(r => r.ViewersById.Count);

        public RoomCreateResponse CreateRoom(string hostConnId, RoomCreateRequest req)
        {
            if (!PinRegex().IsMatch(req.RoomPin ?? ""))
                return new RoomCreateResponse(false, req.RoomPin ?? "", "PIN must be 6 digits.");

            if (_hostPin.TryRemove(hostConnId, out var old))
                _rooms.TryRemove(old, out _);

            var room = new LanRoomState
            {
                RoomPin = req.RoomPin!,
                HostConnectionId = hostConnId,
                RequireApproval = req.RequireApproval
            };
            _rooms[req.RoomPin!] = room;
            _hostPin[hostConnId] = req.RoomPin!;
            return new RoomCreateResponse(true, req.RoomPin!);
        }

        public RoomCreateResponse RotatePin(string hostConnId, string oldPin, string newPin)
        {
            if (!PinRegex().IsMatch(newPin ?? ""))
                return new RoomCreateResponse(false, oldPin, "Invalid new PIN.");
            if (!_rooms.TryGetValue(oldPin, out var room) || room.HostConnectionId != hostConnId)
                return new RoomCreateResponse(false, oldPin, "Room not found.");

            room.RoomPin = newPin!;
            _rooms.TryRemove(oldPin, out _);
            _rooms[newPin!] = room;
            _hostPin[hostConnId] = newPin!;
            foreach (var c in room.ViewerIdByConn.Keys) _viewerPin[c] = newPin!;
            return new RoomCreateResponse(true, newPin!);
        }

        public bool TryGetRoom(string pin, out LanRoomState? room) => _rooms.TryGetValue(pin, out room);

        public (LanRoomState? Room, ViewerInfoDto? Viewer, string? Error) AddViewer(string connId, JoinRoomRequest req)
        {
            if (!_rooms.TryGetValue(req.RoomPin ?? "", out var room))
                return (null, null, "No active LAN broadcast matches that PIN.");

            var viewerId = Guid.NewGuid().ToString("N")[..10];
            var ua = req.UserAgent ?? "";
            var device = ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ? "iPhone"
                : ua.Contains("iPad", StringComparison.OrdinalIgnoreCase) ? "iPad"
                : ua.Contains("Android", StringComparison.OrdinalIgnoreCase) ? "Android"
                : ua.Contains("Windows", StringComparison.OrdinalIgnoreCase) ? "Windows"
                : "LAN Device";
            var browser = ua.Contains("Edg/", StringComparison.OrdinalIgnoreCase) ? "Edge"
                : ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) ? "Chrome"
                : ua.Contains("Safari/", StringComparison.OrdinalIgnoreCase) ? "Safari"
                : "Browser";

            var viewer = new ViewerInfoDto(
                viewerId, connId, device, browser,
                room.RequireApproval ? ViewerStatus.PendingApproval : ViewerStatus.Connecting,
                IcePathKind.Host, DateTimeOffset.UtcNow);

            room.ViewersById[viewerId] = viewer;
            room.ViewerIdByConn[connId] = viewerId;
            _viewerPin[connId] = room.RoomPin;
            return (room, viewer, null);
        }

        public ViewerInfoDto? RemoveViewer(string pin, string viewerId)
        {
            if (!_rooms.TryGetValue(pin, out var room)) return null;
            if (!room.ViewersById.TryRemove(viewerId, out var v)) return null;
            room.ViewerIdByConn.TryRemove(v.ConnectionId, out _);
            _viewerPin.TryRemove(v.ConnectionId, out _);
            return v;
        }

        public (bool WasHost, LanRoomState? Room, ViewerInfoDto? Viewer) Disconnect(string connId)
        {
            if (_hostPin.TryRemove(connId, out var hPin) && _rooms.TryRemove(hPin, out var hRoom))
            {
                foreach (var c in hRoom.ViewerIdByConn.Keys) _viewerPin.TryRemove(c, out _);
                return (true, hRoom, null);
            }
            if (_viewerPin.TryRemove(connId, out var vPin) &&
                _rooms.TryGetValue(vPin, out var vRoom) &&
                vRoom.ViewerIdByConn.TryRemove(connId, out var vId) &&
                vRoom.ViewersById.TryRemove(vId, out var v))
            {
                return (false, vRoom, v);
            }
            return (false, null, null);
        }
    }

    public sealed class LanSignalHub(LanRoomRegistry registry) : Hub<ISignalHubClient>, ISignalHubServer
    {
        public Task<RoomCreateResponse> CreateRoom(RoomCreateRequest request) =>
            Task.FromResult(registry.CreateRoom(Context.ConnectionId, request));

        public async Task<RoomCreateResponse> RotatePin(string currentPin, string newPin)
        {
            var res = registry.RotatePin(Context.ConnectionId, currentPin, newPin);
            if (res.Success && registry.TryGetRoom(res.RoomPin, out var room) && room is not null)
            {
                foreach (var c in room.ViewerIdByConn.Keys)
                    await Clients.Client(c).RoomPinRotated(res.RoomPin);
            }
            return res;
        }

        public async Task<JoinRoomResponse> JoinRoom(JoinRoomRequest request)
        {
            var (room, viewer, err) = registry.AddViewer(Context.ConnectionId, request);
            if (room is null || viewer is null) return new JoinRoomResponse(false, Error: err);

            await Clients.Client(room.HostConnectionId).ViewerJoinRequested(viewer);
            if (!room.RequireApproval)
                await Clients.Client(viewer.ConnectionId).ViewerApproved(viewer.ViewerId, room.HostConnectionId);

            return new JoinRoomResponse(true, viewer.ViewerId, room.RequireApproval);
        }

        public async Task ApproveViewer(string roomPin, string viewerId)
        {
            if (registry.TryGetRoom(roomPin, out var room) && room is not null &&
                room.ViewersById.TryGetValue(viewerId, out var v))
            {
                await Clients.Client(v.ConnectionId).ViewerApproved(v.ViewerId, room.HostConnectionId);
            }
        }

        public async Task RejectViewer(string roomPin, string viewerId, string reason)
        {
            var removed = registry.RemoveViewer(roomPin, viewerId);
            if (removed is not null)
                await Clients.Client(removed.ConnectionId).ViewerRejected(reason);
        }

        public async Task KickViewer(string roomPin, string viewerId, string reason)
        {
            var removed = registry.RemoveViewer(roomPin, viewerId);
            if (removed is not null && registry.TryGetRoom(roomPin, out var room) && room is not null)
            {
                await Clients.Client(removed.ConnectionId).ViewerKicked(reason);
                await Clients.Client(room.HostConnectionId).ViewerLeft(removed.ViewerId, removed.ConnectionId);
            }
        }

        public Task SendOffer(SdpPayload payload) =>
            Clients.Client(payload.TargetConnectionId).ReceiveOffer(Context.ConnectionId, payload);

        public Task SendAnswer(SdpPayload payload) =>
            Clients.Client(payload.TargetConnectionId).ReceiveAnswer(Context.ConnectionId, payload);

        public Task SendIceCandidate(IceCandidatePayload payload) =>
            Clients.Client(payload.TargetConnectionId).ReceiveIceCandidate(Context.ConnectionId, payload);

        public async Task ReportTelemetry(string roomPin, TelemetrySnapshot snapshot)
        {
            if (registry.TryGetRoom(roomPin, out var room) && room is not null)
            {
                foreach (var c in room.ViewerIdByConn.Keys)
                    await Clients.Client(c).ReceiveTelemetry(snapshot);
            }
        }

        public async Task SendRemoteCommand(RemoteCommandDto command)
        {
            if (!registry.TryGetRoom(command.RoomPin, out var room) || room is null) return;
            if (!room.ViewerIdByConn.TryGetValue(Context.ConnectionId, out var viewerId)) return;
            await Clients.Client(room.HostConnectionId).ReceiveRemoteCommand(viewerId, command);
        }

        public async Task SetRemoteAllowed(string roomPin, string viewerId, bool allowed)
        {
            if (registry.TryGetRoom(roomPin, out var room) && room is not null &&
                room.ViewersById.TryGetValue(viewerId, out var v))
            {
                await Clients.Client(v.ConnectionId).RemotePermissionChanged(allowed);
            }
        }

        public Task LeaveRoom(string roomPin) => HandleDisconnectAsync();

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            await HandleDisconnectAsync();
            await base.OnDisconnectedAsync(exception);
        }

        private async Task HandleDisconnectAsync()
        {
            var (wasHost, room, viewer) = registry.Disconnect(Context.ConnectionId);
            if (wasHost && room is not null)
            {
                foreach (var c in room.ViewerIdByConn.Keys)
                    await Clients.Client(c).HostDisconnected("Host ended the LAN broadcast.");
            }
            else if (viewer is not null && room is not null)
            {
                await Clients.Client(room.HostConnectionId).ViewerLeft(viewer.ViewerId, viewer.ConnectionId);
            }
        }
    }
}
