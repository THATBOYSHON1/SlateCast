using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using SlateCast.Shared.Models;

namespace SlateCast.Server.Web.Services;

public sealed class RoomState
{
    public required string RoomPin { get; set; }
    public required string HostConnectionId { get; init; }
    public required string HostName { get; init; }
    public required string PresetId { get; set; }
    public bool RequireApproval { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public ConcurrentDictionary<string, ViewerInfoDto> ViewersById { get; } = new();
    public ConcurrentDictionary<string, string> ViewerIdByConnectionId { get; } = new();
}

/// <summary>
/// Thread-safe in-memory registry for active rooms and viewers.
/// Zero video bytes ever pass through this registry.
/// </summary>
public sealed partial class RoomRegistry
{
    private readonly ConcurrentDictionary<string, RoomState> _roomsByPin = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _hostPinByConnection = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _viewerPinByConnection = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^\d{6}$")]
    private static partial Regex PinRegex();

    public static bool IsValidPin(string? pin) => !string.IsNullOrWhiteSpace(pin) && PinRegex().IsMatch(pin);

    public RoomCreateResponse CreateRoom(string hostConnectionId, RoomCreateRequest request)
    {
        if (!IsValidPin(request.RoomPin))
        {
            return new RoomCreateResponse(false, request.RoomPin, "Room PIN must be exactly 6 digits.");
        }

        // Clean up any previous room owned by this host connection.
        if (_hostPinByConnection.TryRemove(hostConnectionId, out var oldPin))
        {
            _roomsByPin.TryRemove(oldPin, out _);
        }

        var room = new RoomState
        {
            RoomPin = request.RoomPin,
            HostConnectionId = hostConnectionId,
            HostName = string.IsNullOrWhiteSpace(request.HostName) ? "Windows Host" : request.HostName.Trim(),
            PresetId = request.PresetId,
            RequireApproval = request.RequireApproval
        };

        if (!_roomsByPin.TryAdd(request.RoomPin, room))
        {
            return new RoomCreateResponse(false, request.RoomPin, "Room PIN is already in use. Rotate and retry.");
        }

        _hostPinByConnection[hostConnectionId] = request.RoomPin;
        return new RoomCreateResponse(true, request.RoomPin);
    }

    public RoomCreateResponse RotatePin(string hostConnectionId, string currentPin, string newPin)
    {
        if (!IsValidPin(newPin))
        {
            return new RoomCreateResponse(false, newPin, "New PIN must be exactly 6 digits.");
        }

        if (!_roomsByPin.TryGetValue(currentPin, out var room) || room.HostConnectionId != hostConnectionId)
        {
            return new RoomCreateResponse(false, currentPin, "Active room not found for this host.");
        }

        if (currentPin == newPin)
        {
            return new RoomCreateResponse(true, newPin);
        }

        if (!_roomsByPin.TryAdd(newPin, room))
        {
            return new RoomCreateResponse(false, newPin, "Generated PIN collided with an active room.");
        }

        room.RoomPin = newPin;
        _roomsByPin.TryRemove(currentPin, out _);
        _hostPinByConnection[hostConnectionId] = newPin;

        foreach (var connId in room.ViewerIdByConnectionId.Keys)
        {
            _viewerPinByConnection[connId] = newPin;
        }

        return new RoomCreateResponse(true, newPin);
    }

    public bool TryGetRoom(string pin, out RoomState? room) =>
        _roomsByPin.TryGetValue(pin, out room);

    public (RoomState? Room, ViewerInfoDto? Viewer, string? Error) AddViewer(string connectionId, JoinRoomRequest request)
    {
        if (!IsValidPin(request.RoomPin))
        {
            return (null, null, "Enter a valid 6-digit PIN.");
        }

        if (!_roomsByPin.TryGetValue(request.RoomPin, out var room))
        {
            return (null, null, "No active broadcast matches that PIN.");
        }

        var viewerId = Guid.NewGuid().ToString("N")[..10];
        var label = string.IsNullOrWhiteSpace(request.DeviceLabel)
            ? SummarizeDevice(request.UserAgent)
            : request.DeviceLabel.Trim();

        var viewer = new ViewerInfoDto(
            ViewerId: viewerId,
            ConnectionId: connectionId,
            DeviceLabel: label,
            BrowserSummary: SummarizeBrowser(request.UserAgent),
            Status: room.RequireApproval ? ViewerStatus.PendingApproval : ViewerStatus.Connecting,
            IcePath: IcePathKind.Unknown,
            JoinedAt: DateTimeOffset.UtcNow);

        room.ViewersById[viewerId] = viewer;
        room.ViewerIdByConnectionId[connectionId] = viewerId;
        _viewerPinByConnection[connectionId] = room.RoomPin;

        return (room, viewer, null);
    }

    public ViewerInfoDto? UpdateViewerStatus(string pin, string viewerId, ViewerStatus status)
    {
        if (!_roomsByPin.TryGetValue(pin, out var room)) return null;
        if (!room.ViewersById.TryGetValue(viewerId, out var viewer)) return null;
        var updated = viewer with { Status = status };
        room.ViewersById[viewerId] = updated;
        return updated;
    }

    public ViewerInfoDto? RemoveViewerById(string pin, string viewerId)
    {
        if (!_roomsByPin.TryGetValue(pin, out var room)) return null;
        if (!room.ViewersById.TryRemove(viewerId, out var viewer)) return null;
        room.ViewerIdByConnectionId.TryRemove(viewer.ConnectionId, out _);
        _viewerPinByConnection.TryRemove(viewer.ConnectionId, out _);
        return viewer;
    }

    public (bool WasHost, RoomState? RemovedRoom, ViewerInfoDto? RemovedViewer, RoomState? ViewerRoom) HandleDisconnect(string connectionId)
    {
        if (_hostPinByConnection.TryRemove(connectionId, out var hostPin))
        {
            if (_roomsByPin.TryRemove(hostPin, out var room))
            {
                foreach (var viewerConn in room.ViewerIdByConnectionId.Keys)
                {
                    _viewerPinByConnection.TryRemove(viewerConn, out _);
                }

                return (true, room, null, null);
            }
        }

        if (_viewerPinByConnection.TryRemove(connectionId, out var viewerPin) &&
            _roomsByPin.TryGetValue(viewerPin, out var vRoom) &&
            vRoom.ViewerIdByConnectionId.TryRemove(connectionId, out var viewerId) &&
            vRoom.ViewersById.TryRemove(viewerId, out var viewer))
        {
            return (false, null, viewer, vRoom);
        }

        return (false, null, null, null);
    }

    public int ActiveRoomCount => _roomsByPin.Count;

    public int ConnectedViewerCount => _roomsByPin.Values.Sum(r => r.ViewersById.Count);

    public static string SummarizeDevice(string? ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return "Unknown Device";
        if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone";
        if (ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "iPad";
        if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "Android";
        if (ua.Contains("Macintosh", StringComparison.OrdinalIgnoreCase)) return "macOS";
        if (ua.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return "Windows";
        if (ua.Contains("Linux", StringComparison.OrdinalIgnoreCase)) return "Linux";
        return "Web Client";
    }

    public static string SummarizeBrowser(string? ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return "Browser";
        if (ua.Contains("Edg/", StringComparison.OrdinalIgnoreCase)) return "Edge";
        if (ua.Contains("CriOS/", StringComparison.OrdinalIgnoreCase) || ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase)) return "Chrome";
        if (ua.Contains("FxiOS/", StringComparison.OrdinalIgnoreCase) || ua.Contains("Firefox/", StringComparison.OrdinalIgnoreCase)) return "Firefox";
        if (ua.Contains("Safari/", StringComparison.OrdinalIgnoreCase)) return "Safari";
        return "Browser";
    }
}
