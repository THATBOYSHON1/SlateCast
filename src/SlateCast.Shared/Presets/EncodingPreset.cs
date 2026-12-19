namespace SlateCast.Shared.Presets;

/// <summary>
/// Hardware-conscious H.264 encoding presets tuned for mid-range quad-core CPUs and 4GB VRAM GPUs.
/// </summary>
public sealed record EncodingPreset(
    string Id,
    string Label,
    string ShortLabel,
    int Width,
    int Height,
    int Fps,
    int TargetBitrateKbps,
    int MaxBitrateKbps,
    string Profile)
{
    public static readonly EncodingPreset P720_30 = new(
        Id: "720p30",
        Label: "720p @ 30 FPS (2.5 Mbps)",
        ShortLabel: "720p30",
        Width: 1280,
        Height: 720,
        Fps: 30,
        TargetBitrateKbps: 2500,
        MaxBitrateKbps: 3000,
        Profile: "constrained_baseline");

    public static readonly EncodingPreset P1080_30 = new(
        Id: "1080p30",
        Label: "1080p @ 30 FPS (4.5 Mbps)",
        ShortLabel: "1080p30",
        Width: 1920,
        Height: 1080,
        Fps: 30,
        TargetBitrateKbps: 4500,
        MaxBitrateKbps: 5500,
        Profile: "main");

    public static readonly EncodingPreset P720_60 = new(
        Id: "720p60",
        Label: "720p @ 60 FPS (4.0 Mbps)",
        ShortLabel: "720p60",
        Width: 1280,
        Height: 720,
        Fps: 60,
        TargetBitrateKbps: 4000,
        MaxBitrateKbps: 4800,
        Profile: "constrained_baseline");

    public static readonly EncodingPreset P540_24 = new(
        Id: "540p24",
        Label: "Cellular 540p @ 24 FPS (1.2 Mbps)",
        ShortLabel: "540p",
        Width: 960,
        Height: 540,
        Fps: 24,
        TargetBitrateKbps: 1200,
        MaxBitrateKbps: 1500,
        Profile: "constrained_baseline");

    public static readonly IReadOnlyList<EncodingPreset> All =
    [
        P720_30,
        P1080_30,
        P720_60,
        P540_24
    ];

    public static EncodingPreset Default => P720_30;

    public static EncodingPreset FromId(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Default;
}
