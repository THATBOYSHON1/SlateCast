using System.IO;

namespace SlateCast.Host.Wpf.Services;

/// <summary>
/// Optional, completely decoupled Token Lab snapshot OCR hook.
/// Checks for D:\Users\Shon\Documents\AI\TOKENLAB_API_KEY.env at runtime (read-only).
/// Never copies secrets into the repository and has zero coupling to the video/WebRTC pipeline.
/// </summary>
public sealed class TokenLabSnapshotService
{
    public const string EnvFilePath = @"D:\Users\Shon\Documents\AI\TOKENLAB_API_KEY.env";

    public bool IsAvailable => File.Exists(EnvFilePath);

    public string StatusSummary => IsAvailable
        ? "Token Lab env detected (ready)"
        : "TOKENLAB_API_KEY.env absent (disabled)";

    public Task<string> GrabFrameOcrStubAsync(byte[]? pngBytes, CancellationToken ct = default)
    {
        if (!IsAvailable)
        {
            return Task.FromResult("Disabled: TOKENLAB_API_KEY.env not found.");
        }

        if (pngBytes is null || pngBytes.Length == 0)
        {
            return Task.FromResult("No preview frame captured yet.");
        }

        // Intentionally keeps key read-only & outside video loop.
        // Future OCR endpoint POST can be wired here without touching capture/WebRTC.
        return Task.FromResult($"Captured {pngBytes.Length / 1024} KB snapshot (OCR hook ready).");
    }
}
