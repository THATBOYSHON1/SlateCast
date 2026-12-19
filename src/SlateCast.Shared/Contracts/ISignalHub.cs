using SlateCast.Shared.Models;

namespace SlateCast.Shared.Contracts;

public static class HubPaths
{
    public const string Signal = "/hub/signal";
    public const string Health = "/health";
    public const string IceConfig = "/api/ice-config";
}

/// <summary>
/// Server-to-client callbacks invoked by SignalHub.
/// </summary>
public interface ISignalHubClient
{
    Task ViewerJoinRequested(ViewerInfoDto viewer);
    Task ViewerApproved(string viewerId, string hostConnectionId);
    Task ViewerRejected(string reason);
    Task ViewerKicked(string reason);
    Task ViewerLeft(string viewerId, string connectionId);
    Task HostDisconnected(string reason);
    Task ReceiveOffer(string fromConnectionId, SdpPayload payload);
    Task ReceiveAnswer(string fromConnectionId, SdpPayload payload);
    Task ReceiveIceCandidate(string fromConnectionId, IceCandidatePayload payload);
    Task ReceiveTelemetry(TelemetrySnapshot snapshot);
    Task RoomPinRotated(string newRoomPin);
    Task ReceiveRemoteCommand(string viewerId, RemoteCommandDto command);
    Task RemotePermissionChanged(bool allowed);
}

/// <summary>
/// Client-to-server methods exposed by SignalHub.
/// </summary>
public interface ISignalHubServer
{
    Task<RoomCreateResponse> CreateRoom(RoomCreateRequest request);
    Task<RoomCreateResponse> RotatePin(string currentPin, string newPin);
    Task<JoinRoomResponse> JoinRoom(JoinRoomRequest request);
    Task ApproveViewer(string roomPin, string viewerId);
    Task RejectViewer(string roomPin, string viewerId, string reason);
    Task KickViewer(string roomPin, string viewerId, string reason);
    Task SendOffer(SdpPayload payload);
    Task SendAnswer(SdpPayload payload);
    Task SendIceCandidate(IceCandidatePayload payload);
    Task ReportTelemetry(string roomPin, TelemetrySnapshot snapshot);
    Task SendRemoteCommand(RemoteCommandDto command);
    Task SetRemoteAllowed(string roomPin, string viewerId, bool allowed);
    Task LeaveRoom(string roomPin);
}
