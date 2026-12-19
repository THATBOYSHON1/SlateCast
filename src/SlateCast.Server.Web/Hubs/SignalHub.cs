using Microsoft.AspNetCore.SignalR;
using SlateCast.Server.Web.Services;
using SlateCast.Shared.Contracts;
using SlateCast.Shared.Models;

namespace SlateCast.Server.Web.Hubs;

public sealed class SignalHub(RoomRegistry registry, ILogger<SignalHub> logger) : Hub<ISignalHubClient>, ISignalHubServer
{
    public Task<RoomCreateResponse> CreateRoom(RoomCreateRequest request)
    {
        var response = registry.CreateRoom(Context.ConnectionId, request);
        if (response.Success)
        {
            logger.LogInformation("Room {Pin} created by host {ConnectionId}", response.RoomPin, Context.ConnectionId);
        }
        return Task.FromResult(response);
    }

    public async Task<RoomCreateResponse> RotatePin(string currentPin, string newPin)
    {
        var response = registry.RotatePin(Context.ConnectionId, currentPin, newPin);
        if (response.Success && registry.TryGetRoom(response.RoomPin, out var room) && room is not null)
        {
            foreach (var viewerConnId in room.ViewerIdByConnectionId.Keys)
            {
                await Clients.Client(viewerConnId).RoomPinRotated(response.RoomPin);
            }
            logger.LogInformation("Room PIN rotated {OldPin} -> {NewPin}", currentPin, newPin);
        }
        return response;
    }

    public async Task<JoinRoomResponse> JoinRoom(JoinRoomRequest request)
    {
        var (room, viewer, error) = registry.AddViewer(Context.ConnectionId, request);
        if (room is null || viewer is null)
        {
            return new JoinRoomResponse(false, Error: error ?? "Unable to join room.");
        }

        await Clients.Client(room.HostConnectionId).ViewerJoinRequested(viewer);

        if (!room.RequireApproval)
        {
            await Clients.Client(viewer.ConnectionId).ViewerApproved(viewer.ViewerId, room.HostConnectionId);
        }

        logger.LogInformation("Viewer {ViewerId} ({Device}/{Browser}) joined room {Pin} (approval={RequireApproval})",
            viewer.ViewerId, viewer.DeviceLabel, viewer.BrowserSummary, room.RoomPin, room.RequireApproval);

        return new JoinRoomResponse(true, viewer.ViewerId, room.RequireApproval);
    }

    public async Task ApproveViewer(string roomPin, string viewerId)
    {
        if (!registry.TryGetRoom(roomPin, out var room) || room is null || room.HostConnectionId != Context.ConnectionId)
        {
            return;
        }

        var updated = registry.UpdateViewerStatus(roomPin, viewerId, ViewerStatus.Connecting);
        if (updated is not null)
        {
            await Clients.Client(updated.ConnectionId).ViewerApproved(updated.ViewerId, room.HostConnectionId);
        }
    }

    public async Task RejectViewer(string roomPin, string viewerId, string reason)
    {
        if (!registry.TryGetRoom(roomPin, out var room) || room is null || room.HostConnectionId != Context.ConnectionId)
        {
            return;
        }

        var removed = registry.RemoveViewerById(roomPin, viewerId);
        if (removed is not null)
        {
            await Clients.Client(removed.ConnectionId).ViewerRejected(
                string.IsNullOrWhiteSpace(reason) ? "Connection declined by host." : reason);
        }
    }

    public async Task KickViewer(string roomPin, string viewerId, string reason)
    {
        if (!registry.TryGetRoom(roomPin, out var room) || room is null || room.HostConnectionId != Context.ConnectionId)
        {
            return;
        }

        var removed = registry.RemoveViewerById(roomPin, viewerId);
        if (removed is not null)
        {
            await Clients.Client(removed.ConnectionId).ViewerKicked(
                string.IsNullOrWhiteSpace(reason) ? "Disconnected by host." : reason);
            await Clients.Client(room.HostConnectionId).ViewerLeft(removed.ViewerId, removed.ConnectionId);
        }
    }

    public async Task SendOffer(SdpPayload payload)
    {
        if (string.IsNullOrWhiteSpace(payload.TargetConnectionId)) return;
        await Clients.Client(payload.TargetConnectionId).ReceiveOffer(Context.ConnectionId, payload);
    }

    public async Task SendAnswer(SdpPayload payload)
    {
        if (string.IsNullOrWhiteSpace(payload.TargetConnectionId)) return;
        await Clients.Client(payload.TargetConnectionId).ReceiveAnswer(Context.ConnectionId, payload);
    }

    public async Task SendIceCandidate(IceCandidatePayload payload)
    {
        if (string.IsNullOrWhiteSpace(payload.TargetConnectionId)) return;
        await Clients.Client(payload.TargetConnectionId).ReceiveIceCandidate(Context.ConnectionId, payload);
    }

    public async Task ReportTelemetry(string roomPin, TelemetrySnapshot snapshot)
    {
        if (!registry.TryGetRoom(roomPin, out var room) || room is null || room.HostConnectionId != Context.ConnectionId)
        {
            return;
        }

        foreach (var viewerConnId in room.ViewerIdByConnectionId.Keys)
        {
            await Clients.Client(viewerConnId).ReceiveTelemetry(snapshot);
        }
    }

    public async Task SendRemoteCommand(RemoteCommandDto command)
    {
        if (!registry.TryGetRoom(command.RoomPin, out var room) || room is null) return;
        if (!room.ViewerIdByConnectionId.TryGetValue(Context.ConnectionId, out var viewerId)) return;
        await Clients.Client(room.HostConnectionId).ReceiveRemoteCommand(viewerId, command);
    }

    public async Task SetRemoteAllowed(string roomPin, string viewerId, bool allowed)
    {
        if (!registry.TryGetRoom(roomPin, out var room) || room is null || room.HostConnectionId != Context.ConnectionId)
            return;
        if (room.ViewersById.TryGetValue(viewerId, out var viewer))
        {
            await Clients.Client(viewer.ConnectionId).RemotePermissionChanged(allowed);
        }
    }

    public async Task LeaveRoom(string roomPin)
    {
        await HandleDisconnectInternal(Context.ConnectionId);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await HandleDisconnectInternal(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    private async Task HandleDisconnectInternal(string connectionId)
    {
        var (wasHost, removedRoom, removedViewer, viewerRoom) = registry.HandleDisconnect(connectionId);

        if (wasHost && removedRoom is not null)
        {
            foreach (var viewerConnId in removedRoom.ViewerIdByConnectionId.Keys)
            {
                await Clients.Client(viewerConnId).HostDisconnected("Host ended the broadcast.");
            }
            logger.LogInformation("Host disconnected; room {Pin} closed", removedRoom.RoomPin);
        }
        else if (removedViewer is not null && viewerRoom is not null)
        {
            await Clients.Client(viewerRoom.HostConnectionId).ViewerLeft(removedViewer.ViewerId, removedViewer.ConnectionId);
            logger.LogInformation("Viewer {ViewerId} left room {Pin}", removedViewer.ViewerId, viewerRoom.RoomPin);
        }
    }
}
