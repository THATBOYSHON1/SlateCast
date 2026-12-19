namespace SlateCast.Shared.Models;

public enum ServerMode
{
    CloudAzure,
    LocalLan
}

public enum ViewerStatus
{
    PendingApproval,
    Connecting,
    Connected,
    Rejected,
    Kicked,
    Disconnected
}

public enum IcePathKind
{
    Unknown,
    Host,
    Srflx,
    Prflx,
    Relay
}

public sealed record IceServerEntry(
    string[] Urls,
    string? Username = null,
    string? Credential = null);

public sealed record IceConfigDto(
    IReadOnlyList<IceServerEntry> IceServers,
    bool HasTurnConfigured,
    string DefaultStun);

public sealed record RoomCreateRequest(
    string RoomPin,
    string HostName,
    string PresetId,
    bool RequireApproval);

public sealed record RoomCreateResponse(
    bool Success,
    string RoomPin,
    string? Error = null);

public sealed record JoinRoomRequest(
    string RoomPin,
    string DeviceLabel,
    string UserAgent);

public sealed record JoinRoomResponse(
    bool Success,
    string? ViewerId = null,
    bool PendingApproval = false,
    string? Error = null);

public sealed record ViewerInfoDto(
    string ViewerId,
    string ConnectionId,
    string DeviceLabel,
    string BrowserSummary,
    ViewerStatus Status,
    IcePathKind IcePath,
    DateTimeOffset JoinedAt);

public sealed record SdpPayload(
    string RoomPin,
    string TargetConnectionId,
    string Type,
    string Sdp);

public sealed record IceCandidatePayload(
    string RoomPin,
    string TargetConnectionId,
    string Candidate,
    string? SdpMid,
    int? SdpMLineIndex);

public sealed record TelemetrySnapshot(
    double Fps,
    double BitrateKbps,
    int RttMs,
    IcePathKind IcePath,
    int DroppedFrames,
    int Width,
    int Height,
    DateTimeOffset Timestamp);

public sealed record HealthStatusDto(
    string Service,
    string Status,
    int ActiveRooms,
    int ConnectedViewers,
    bool TurnConfigured,
    DateTimeOffset UtcNow);

public sealed record RemoteCommandDto(
    string RoomPin,
    string ViewerId,
    string Kind,      // "mouse_move" | "mouse_click" | "mouse_down" | "mouse_up" | "scroll" | "key" | "hotkey" | "text" | "media" | "open_url" | "clipboard" | "host_action"
    string? Action = null,
    double Dx = 0,
    double Dy = 0,
    string? Text = null);

public sealed record TvPairRequest(string Code);

public sealed record TvPairStatusDto(
    string Code,
    bool Paired,
    string? RoomPin = null,
    bool HlsReady = false,
    string? HlsUrl = null);
