using System.IO;
using System.Text.Json;
using SlateCast.Shared.Models;

namespace SlateCast.Host.Wpf.Services;

public sealed class SlateCastSettings
{
    public const string DefaultAzureUrl = "https://ca-slatecast-signal.orangecliff-3570df77.eastus2.azurecontainerapps.io";

    public string AzureServerUrl { get; set; } = DefaultAzureUrl;
    public ServerMode ServerMode { get; set; } = ServerMode.CloudAzure;
    public int LanPort { get; set; } = 5088;
    public string PreferredLanAdapter { get; set; } = "";
    public string LastPresetId { get; set; } = "720p30";
    public string EncoderPreference { get; set; } = "Auto"; // Auto | AMF | QSV | x264
    public bool AudioEnabled { get; set; } = true;
    public bool AudioMuted { get; set; }
    public string AudioDeviceId { get; set; } = "";
    public bool ClientAreaCrop { get; set; }
    public int TopCropPixels { get; set; }
    public bool HideSlateCastSelf { get; set; } = true;
    public bool MaskTaskbar { get; set; }
    public bool AutoCurtainEnabled { get; set; }
    public List<string> ExcludedProcesses { get; set; } = ["Discord", "1Password", "Bitwarden", "Signal"];
    public List<string> AutoCurtainKeywords { get; set; } = ["Password", "Bank", "Incognito", "InPrivate"];
    public bool MuteAudioOnCurtain { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool PausePreview { get; set; }
    public bool AutoApproveLanViewers { get; set; } = true;
}

/// <summary>
/// Persists user settings to %LocalAppData%\SlateCast\settings.json and pre-wires the Azure URL.
/// </summary>
public static class SettingsService
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SlateCast");
    public static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string ResolveDefaultAzureUrl()
    {
        // Check local deployment output json as fallback before returning built-in URL
        var candidates = new[]
        {
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "infra", "azure", "azure-slatecast.local.json")),
            @"D:\Users\Shon\Projects\SlateCast\infra\azure\azure-slatecast.local.json"
        };

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("url", out var urlProp))
                {
                    var url = urlProp.GetString();
                    if (!string.IsNullOrWhiteSpace(url)) return url.Trim();
                }
            }
            catch
            {
                // ignore malformed json
            }
        }

        return SlateCastSettings.DefaultAzureUrl;
    }

    public static SlateCastSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<SlateCastSettings>(File.ReadAllText(SettingsPath), JsonOpts);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.AzureServerUrl) ||
                        loaded.AzureServerUrl.Contains("127.0.0.1"))
                    {
                        loaded.AzureServerUrl = ResolveDefaultAzureUrl();
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // fall through to defaults
        }

        return new SlateCastSettings { AzureServerUrl = ResolveDefaultAzureUrl() };
    }

    public static void Save(SlateCastSettings settings)
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOpts));
        }
        catch
        {
            // ignore save errors
        }
    }
}
