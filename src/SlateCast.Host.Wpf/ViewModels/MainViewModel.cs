using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SlateCast.Host.Wpf.Capture;
using SlateCast.Host.Wpf.Media;
using SlateCast.Host.Wpf.Services;
using SlateCast.Shared.Models;
using SlateCast.Shared.Presets;
using Application = System.Windows.Application;
using Clipboard = System.Windows.Clipboard;

namespace SlateCast.Host.Wpf.ViewModels;

public sealed class ViewerRowItem : INotifyPropertyChanged
{
    private ViewerStatus _status;
    private IcePathKind _icePath;
    private bool _allowRemote;

    public required string ViewerId { get; init; }
    public required string ConnectionId { get; init; }
    public required string DeviceLabel { get; init; }
    public required string BrowserSummary { get; init; }

    public ViewerStatus Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsPending)); OnPropertyChanged(nameof(IsActive)); }
    }

    public IcePathKind IcePath
    {
        get => _icePath;
        set { _icePath = value; OnPropertyChanged(); OnPropertyChanged(nameof(PathLabel)); }
    }

    public bool AllowRemote
    {
        get => _allowRemote;
        set { _allowRemote = value; OnPropertyChanged(); }
    }

    public bool IsPending => Status == ViewerStatus.PendingApproval;
    public bool IsActive => Status != ViewerStatus.PendingApproval;
    public string PathLabel => IcePath switch
    {
        IcePathKind.Relay => "RELAY",
        IcePathKind.Srflx => "P2P/SRFLX",
        IcePathKind.Host => "P2P/LAN",
        _ => "WAIT"
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly DxgiCaptureService _dxgiCapture = new();
    private readonly WgcCaptureService _wgcCapture = new();
    private ICaptureSource _activeCapture;
    private readonly H264EncoderService _encoder = new();
    private readonly HlsStreamService _hls = new();
    private readonly AudioCaptureService _audio = new();
    private readonly HostSignalingClient _signaling = new();
    private readonly EmbeddedLanServer _lanServer = new();
    private readonly PrivacyEngineService _privacy = new();
    private readonly CouchRemoteService _remote = new();
    private readonly WebRtcHostService _webrtc;
    private readonly TokenLabSnapshotService _tokenLab = new();
    private readonly SlateCastSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _statsTimer;

    private nint _hostHwnd;
    private CaptureSourceItem? _selectedSource;
    private EncodingPreset _selectedPreset;
    private NetworkAdapterInfo? _selectedAdapter;
    private AudioOutputDeviceItem? _selectedAudioDevice;
    private string _roomPin = PinAndQrService.GeneratePin();
    private DrawingImage? _qrImage;
    private DrawingImage? _lanQrImage;
    private WriteableBitmap? _previewBitmap;
    private bool _isBroadcasting;
    private bool _isCurtainActive;
    private bool _isAutoCurtainTriggered;
    private bool _requireApproval;
    private string _serverHealthText = "CHECKING";
    private bool _isServerOnline;
    private string _statusMessage = "Standby — ready to broadcast.";
    private string _elapsedText = "00:00:00";
    private string _firewallStatus = "CHECKING...";
    private string _lanServerStatus = "STOPPED";
    private string _newExcludedProcess = "";
    private string _newAutoCurtainKeyword = "";
    private string _tvPairCodeInput = "";
    private bool _tvHlsEnabled;
    private string _tvPairStatus = "Enter 4-char code shown on TV/PS4";
    private bool _isCropMode;
    private bool _cropAspectLock16x9 = true;
    private double _cropX;
    private double _cropY;
    private double _cropW = 1.0;
    private double _cropH = 1.0;
    private double _appliedCropX;
    private double _appliedCropY;
    private double _appliedCropW = 1.0;
    private double _appliedCropH = 1.0;
    private bool _isTargetMinimizedWarning;
    private DateTimeOffset? _broadcastStartedAt;

    private int _frameCountWindow;
    private int _encodedCountWindow;
    private long _bytesSentWindow;
    private int _droppedFrames;
    private int _lastWidth;
    private int _lastHeight;
    private string _telemetryFps = "--";
    private string _telemetryBitrate = "--";
    private string _telemetryEncoder = "x264";
    private string _telemetryRtt = "--";
    private string _telemetryIcePath = "IDLE";
    private string _telemetryDropped = "0";
    private string _audioLevelText = "-60 dB";
    private double _audioLevelPercent;
    private DateTimeOffset _lastPreviewUpdate = DateTimeOffset.MinValue;

    public ObservableCollection<CaptureSourceItem> Sources { get; } = [];
    public ObservableCollection<ViewerRowItem> Viewers { get; } = [];
    public ObservableCollection<NetworkAdapterInfo> LanAdapters { get; } = [];
    public ObservableCollection<AudioOutputDeviceItem> AudioDevices { get; } = [];
    public ObservableCollection<string> ExcludedProcesses { get; } = [];
    public ObservableCollection<string> AutoCurtainKeywords { get; } = [];
    public IReadOnlyList<string> EncoderOptions { get; } = ["Auto", "AMF", "QSV", "x264"];

    public MainViewModel()
    {
        _dispatcher = Application.Current.Dispatcher;
        _settings = SettingsService.Load();
        _selectedPreset = EncodingPreset.FromId(_settings.LastPresetId);
        _encoder.EncoderPreference = _settings.EncoderPreference;
        _audio.IsMuted = _settings.AudioMuted;

        foreach (var p in _settings.ExcludedProcesses) ExcludedProcesses.Add(p);
        foreach (var k in _settings.AutoCurtainKeywords) AutoCurtainKeywords.Add(k);

        _webrtc = new WebRtcHostService(_signaling, _encoder);
        _lanServer.HlsService = _hls;

        _signaling.RemoteCommandReceived += OnRemoteCommandReceived;
        _webrtc.RemoteCommandReceived += OnRemoteCommandReceived;

        _activeCapture = _dxgiCapture;
        _dxgiCapture.ClientAreaCrop = _settings.ClientAreaCrop;
        _dxgiCapture.TopCropPixels = _settings.TopCropPixels;
        _dxgiCapture.FramePostProcessor = PostProcessCapturedFrame;
        _dxgiCapture.FrameCaptured += OnFrameCaptured;
        _dxgiCapture.CaptureError += (_, msg) =>
        {
            LogDiag("DXGI", msg);
            _dispatcher.Invoke(() => StatusMessage = msg);
        };

        _wgcCapture.FramePostProcessor = PostProcessCapturedFrame;
        _wgcCapture.FrameCaptured += OnFrameCaptured;
        _wgcCapture.CaptureError += (_, msg) =>
        {
            LogDiag("WGC", msg);
            _dispatcher.Invoke(() => StatusMessage = msg);
        };

        _audio.OpusFrameEncoded += (pkt, dur) =>
        {
            if (IsBroadcasting && !(IsCurtainEffective && MuteAudioOnCurtain))
            {
                _webrtc.PushAudioFrame(pkt, dur);
                Interlocked.Add(ref _bytesSentWindow, pkt.Length);
            }
        };
        _audio.LevelChanged += db =>
        {
            var pct = Math.Clamp((db + 60.0) / 60.0 * 100.0, 0.0, 100.0);
            _dispatcher.BeginInvoke(() =>
            {
                AudioLevelDbText = IsAudioMuted ? "MUTED" : $"{db:0} dB";
                AudioLevelPercent = IsAudioMuted ? 0 : pct;
            }, DispatcherPriority.Background);
        };

        _signaling.ViewerJoinRequested += OnViewerJoinRequested;
        _signaling.ViewerLeft += OnViewerLeft;
        _signaling.AnswerReceived += (fromConn, payload) => _webrtc.HandleAnswer(fromConn, payload);
        _signaling.IceCandidateReceived += (fromConn, payload) => _webrtc.HandleIceCandidate(fromConn, payload);
        _signaling.ConnectionStateChanged += state => _dispatcher.Invoke(() =>
        {
            IsServerOnline = state == "ONLINE";
            ServerHealthText = state;
        });

        _webrtc.PeerIcePathChanged += (viewerId, path) => _dispatcher.Invoke(() =>
        {
            var row = Viewers.FirstOrDefault(v => v.ViewerId == viewerId);
            if (row is not null)
            {
                row.Status = ViewerStatus.Connected;
                row.IcePath = path;
            }
            TelemetryIcePath = path.ToString().ToUpperInvariant();
        });

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += OnStatsTick;
        _statsTimer.Start();

        RefreshSources();
        RefreshLanAdapters();
        RefreshAudioDevices();
        UpdateQrCode();
        _ = ProbeFirewallAsync();
        _ = ApplyServerModeSideEffectsAsync();
    }

    public void AttachHostWindow(nint hwnd)
    {
        _hostHwnd = hwnd;
        _privacy.HideSelfFromCapture(_hostHwnd, HideSlateCastSelf);
    }

    private void SaveSettings()
    {
        _settings.ExcludedProcesses = [.. ExcludedProcesses];
        _settings.AutoCurtainKeywords = [.. AutoCurtainKeywords];
        SettingsService.Save(_settings);
    }

    // ---- Endpoint / Server Mode ----
    public string AzureServerUrl
    {
        get => _settings.AzureServerUrl;
        set { _settings.AzureServerUrl = value.Trim(); OnPropertyChanged(); OnPropertyChanged(nameof(ActiveEndpointUrl)); SaveSettings(); UpdateQrCode(); }
    }

    public int LanPort
    {
        get => _settings.LanPort;
        set { _settings.LanPort = Math.Clamp(value, 1024, 65535); OnPropertyChanged(); OnPropertyChanged(nameof(LanBaseUrl)); OnPropertyChanged(nameof(ActiveEndpointUrl)); SaveSettings(); UpdateQrCode(); }
    }

    public NetworkAdapterInfo? SelectedAdapter
    {
        get => _selectedAdapter;
        set
        {
            _selectedAdapter = value;
            _settings.PreferredLanAdapter = value?.Name ?? "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(LanBaseUrl));
            OnPropertyChanged(nameof(ActiveEndpointUrl));
            SaveSettings();
            UpdateQrCode();
        }
    }

    public string LanBaseUrl => $"http://{SelectedAdapter?.IpAddress ?? "127.0.0.1"}:{LanPort}";
    public string ActiveEndpointUrl => ServerMode == ServerMode.CloudAzure ? AzureServerUrl : LanBaseUrl;
    public string LanPairingUrl => $"{LanBaseUrl}/?room={RoomPin}";
    public string PairingUrl => $"{ActiveEndpointUrl.TrimEnd('/')}/?room={RoomPin}";
    public string ModeBadgeText => ServerMode == ServerMode.CloudAzure ? "AZURE" : "LAN";

    public ServerMode ServerMode
    {
        get => _settings.ServerMode;
        set
        {
            if (_settings.ServerMode == value) return;
            _settings.ServerMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCloudMode));
            OnPropertyChanged(nameof(IsLanMode));
            OnPropertyChanged(nameof(ModeBadgeText));
            OnPropertyChanged(nameof(ActiveEndpointUrl));
            SaveSettings();
            UpdateQrCode();
            _ = ApplyServerModeSideEffectsAsync();
        }
    }

    public bool IsCloudMode { get => ServerMode == ServerMode.CloudAzure; set { if (value) ServerMode = ServerMode.CloudAzure; } }
    public bool IsLanMode { get => ServerMode == ServerMode.LocalLan; set { if (value) ServerMode = ServerMode.LocalLan; } }

    public string LanServerStatus { get => _lanServerStatus; private set { _lanServerStatus = value; OnPropertyChanged(); } }
    public string FirewallStatus { get => _firewallStatus; private set { _firewallStatus = value; OnPropertyChanged(); } }

    // ---- Source / Crop / Preset / Encoder ----
    public CaptureSourceItem? SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (_selectedSource?.Id == value?.Id) return;
            _selectedSource = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SourceBadgeText));
            OnPropertyChanged(nameof(IsWindowSourceSelected));
            // Live source switching without disconnecting viewers!
            if (IsBroadcasting && _selectedSource is not null)
            {
                StartActiveCapture(_selectedSource, SelectedPreset.Fps);
                _encoder.ForceKeyFrame();
                StatusMessage = $"Switched source -> {_selectedSource.DisplayName}";
            }
        }
    }

    public bool IsWindowSourceSelected => SelectedSource?.Kind == CaptureSourceKind.Window;
    public string SourceBadgeText => SelectedSource?.Kind == CaptureSourceKind.Window ? "WGC Window" : "Monitor";

    public bool IsTargetMinimizedWarning
    {
        get => _isTargetMinimizedWarning;
        private set { _isTargetMinimizedWarning = value; OnPropertyChanged(); }
    }

    public bool IsCropMode
    {
        get => _isCropMode;
        set { _isCropMode = value; OnPropertyChanged(); }
    }

    public bool CropAspectLock16x9
    {
        get => _cropAspectLock16x9;
        set { _cropAspectLock16x9 = value; OnPropertyChanged(); }
    }

    public double CropX { get => _cropX; set { _cropX = Math.Clamp(value, 0, 0.95); OnPropertyChanged(); } }
    public double CropY { get => _cropY; set { _cropY = Math.Clamp(value, 0, 0.95); OnPropertyChanged(); } }
    public double CropW { get => _cropW; set { _cropW = Math.Clamp(value, 0.05, 1.0 - _cropX); OnPropertyChanged(); } }
    public double CropH { get => _cropH; set { _cropH = Math.Clamp(value, 0.05, 1.0 - _cropY); OnPropertyChanged(); } }

    public bool IsCropped => _appliedCropX > 0.005 || _appliedCropY > 0.005 || _appliedCropW < 0.995 || _appliedCropH < 0.995;

    public void CommitCropRect()
    {
        _appliedCropX = _cropX;
        _appliedCropY = _cropY;
        _appliedCropW = _cropW;
        _appliedCropH = _cropH;
        OnPropertyChanged(nameof(IsCropped));
        _encoder.ForceKeyFrame();
        StatusMessage = IsCropped
            ? $"Crop applied: {(_appliedCropW * 100):0}% × {(_appliedCropH * 100):0}%"
            : "Crop reset to full frame.";
    }

    public void ApplyYouTubeFitCrop()
    {
        CropX = 0.01;
        CropY = 0.14;
        CropW = 0.72;
        CropH = 0.72;
        CommitCropRect();
        IsCropMode = true;
    }

    public void ResetCropFull()
    {
        CropX = 0;
        CropY = 0;
        CropW = 1.0;
        CropH = 1.0;
        CommitCropRect();
        IsCropMode = false;
    }

    public void TuckWindowBehind()
    {
        if (SelectedSource?.Kind == CaptureSourceKind.Window && SelectedSource.WindowHandle != 0)
        {
            var ok = WgcCaptureService.TuckWindowBehind(SelectedSource.WindowHandle);
            IsTargetMinimizedWarning = false;
            StatusMessage = ok
                ? "Target window tucked behind other windows (still streaming)."
                : "Could not tuck target window.";
        }
    }

    private void StartActiveCapture(CaptureSourceItem source, int fps)
    {
        _dxgiCapture.Stop();
        _wgcCapture.Stop();

        if (source.Kind == CaptureSourceKind.Window)
        {
            _activeCapture = _wgcCapture;
            _wgcCapture.Start(source, fps);
        }
        else
        {
            _activeCapture = _dxgiCapture;
            _dxgiCapture.Start(source, fps);
        }
    }

    public bool ClientAreaCrop
    {
        get => _settings.ClientAreaCrop;
        set { _settings.ClientAreaCrop = value; _dxgiCapture.ClientAreaCrop = value; OnPropertyChanged(); SaveSettings(); }
    }

    public int TopCropPixels
    {
        get => _settings.TopCropPixels;
        set { _settings.TopCropPixels = Math.Clamp(value, 0, 160); _dxgiCapture.TopCropPixels = _settings.TopCropPixels; OnPropertyChanged(); SaveSettings(); }
    }

    public EncodingPreset SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            _selectedPreset = value;
            _settings.LastPresetId = value.Id;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsPreset720p30));
            OnPropertyChanged(nameof(IsPreset1080p30));
            OnPropertyChanged(nameof(IsPreset720p60));
            OnPropertyChanged(nameof(IsPreset540p24));
            SaveSettings();
        }
    }

    public bool IsPreset720p30 { get => SelectedPreset.Id == "720p30"; set { if (value) SelectedPreset = EncodingPreset.P720_30; } }
    public bool IsPreset1080p30 { get => SelectedPreset.Id == "1080p30"; set { if (value) SelectedPreset = EncodingPreset.P1080_30; } }
    public bool IsPreset720p60 { get => SelectedPreset.Id == "720p60"; set { if (value) SelectedPreset = EncodingPreset.P720_60; } }
    public bool IsPreset540p24 { get => SelectedPreset.Id == "540p24"; set { if (value) SelectedPreset = EncodingPreset.P540_24; } }

    public string EncoderPreference
    {
        get => _settings.EncoderPreference;
        set { _settings.EncoderPreference = value; _encoder.EncoderPreference = value; OnPropertyChanged(); SaveSettings(); }
    }

    // ---- Audio ----
    public bool AudioEnabled
    {
        get => _settings.AudioEnabled;
        set { _settings.AudioEnabled = value; OnPropertyChanged(); SaveSettings(); }
    }

    public bool IsAudioMuted
    {
        get => _settings.AudioMuted;
        set { _settings.AudioMuted = value; _audio.IsMuted = value; OnPropertyChanged(); OnPropertyChanged(nameof(AudioMuteLabel)); SaveSettings(); }
    }

    public string AudioMuteLabel => IsAudioMuted ? "UNMUTE" : "MUTE";

    public AudioOutputDeviceItem? SelectedAudioDevice
    {
        get => _selectedAudioDevice;
        set
        {
            _selectedAudioDevice = value;
            _settings.AudioDeviceId = value?.Id ?? "";
            OnPropertyChanged();
            SaveSettings();
            if (IsBroadcasting && AudioEnabled) _audio.Start(value?.Id);
        }
    }

    public string AudioLevelDbText { get => _audioLevelText; private set { _audioLevelText = value; OnPropertyChanged(); } }
    public double AudioLevelPercent { get => _audioLevelPercent; private set { _audioLevelPercent = value; OnPropertyChanged(); } }

    // ---- Privacy ----
    public bool HideSlateCastSelf
    {
        get => _settings.HideSlateCastSelf;
        set { _settings.HideSlateCastSelf = value; _privacy.HideSelfFromCapture(_hostHwnd, value); OnPropertyChanged(); SaveSettings(); }
    }

    public bool MaskTaskbar
    {
        get => _settings.MaskTaskbar;
        set { _settings.MaskTaskbar = value; OnPropertyChanged(); SaveSettings(); }
    }

    public bool AutoCurtainEnabled
    {
        get => _settings.AutoCurtainEnabled;
        set { _settings.AutoCurtainEnabled = value; OnPropertyChanged(); SaveSettings(); }
    }

    public bool MuteAudioOnCurtain
    {
        get => _settings.MuteAudioOnCurtain;
        set { _settings.MuteAudioOnCurtain = value; OnPropertyChanged(); SaveSettings(); }
    }

    public bool IsCurtainActive
    {
        get => _isCurtainActive;
        set { _isCurtainActive = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsCurtainEffective)); OnPropertyChanged(nameof(CurtainButtonLabel)); }
    }

    public bool IsCurtainEffective => _isCurtainActive || _isAutoCurtainTriggered;
    public string CurtainButtonLabel => IsCurtainActive ? "RESUME STREAM (CTRL+SHIFT+P)" : "PRIVACY CURTAIN (CTRL+SHIFT+P)";

    public string NewExcludedProcess { get => _newExcludedProcess; set { _newExcludedProcess = value; OnPropertyChanged(); } }
    public string NewAutoCurtainKeyword { get => _newAutoCurtainKeyword; set { _newAutoCurtainKeyword = value; OnPropertyChanged(); } }

    // ---- Smart TV / PS4 HLS & Pairing ----
    public bool TvHlsEnabled
    {
        get => _tvHlsEnabled;
        set
        {
            _tvHlsEnabled = value;
            _hls.IsEnabled = value;
            OnPropertyChanged();
            StatusMessage = value ? "In-memory LAN HLS enabled (/hls/stream.m3u8)." : "LAN HLS disabled.";
        }
    }

    public string TvPairCodeInput
    {
        get => _tvPairCodeInput;
        set { _tvPairCodeInput = (value ?? "").Trim().ToUpperInvariant(); OnPropertyChanged(); }
    }

    public string TvPairStatus { get => _tvPairStatus; private set { _tvPairStatus = value; OnPropertyChanged(); } }
    public string TvPageUrl => $"{LanBaseUrl}/tv";

    public void PairTvCode()
    {
        if (TvPairCodeInput.Length != 4)
        {
            TvPairStatus = "Code must be 4 characters (e.g. K7M2).";
            return;
        }
        if (!TvHlsEnabled) TvHlsEnabled = true;
        var ok = _lanServer.AuthorizeTvCode(TvPairCodeInput, RoomPin);
        TvPairStatus = ok ? $"Authorized TV/PS4 code {TvPairCodeInput}!" : "Invalid TV pairing code.";
        StatusMessage = TvPairStatus;
    }

    public async Task ToggleViewerRemoteAsync(ViewerRowItem viewer, bool allowed)
    {
        viewer.AllowRemote = allowed;
        await _signaling.SetRemoteAllowedAsync(RoomPin, viewer.ViewerId, allowed);
        StatusMessage = allowed ? $"Remote control ENABLED for {viewer.DeviceLabel}." : $"Remote control LOCKED for {viewer.DeviceLabel}.";
    }

    public async Task KillAllRemoteControlAsync()
    {
        _remote.GlobalKillActive = true;
        foreach (var v in Viewers)
        {
            v.AllowRemote = false;
            await _signaling.SetRemoteAllowedAsync(RoomPin, v.ViewerId, false);
        }
        _remote.GlobalKillActive = false;
        StatusMessage = "All remote control permissions revoked.";
    }

    private void OnRemoteCommandReceived(string viewerId, RemoteCommandDto cmd)
    {
        var viewer = Viewers.FirstOrDefault(v => v.ViewerId == viewerId);
        if (viewer is null || !viewer.AllowRemote) return;

        var targetHwnd = SelectedSource?.Kind == CaptureSourceKind.Window ? SelectedSource.WindowHandle : 0;
        _remote.Execute(cmd, action => _dispatcher.BeginInvoke(() =>
        {
            switch (action)
            {
                case "toggle_curtain": TogglePrivacyCurtain(); break;
                case "preset_1080p30": SelectedPreset = EncodingPreset.P1080_30; break;
                case "preset_720p30": SelectedPreset = EncodingPreset.P720_30; break;
                case "preset_720p60": SelectedPreset = EncodingPreset.P720_60; break;
                case "preset_540p24": SelectedPreset = EncodingPreset.P540_24; break;
            }
        }), targetHwnd);
    }

    // ---- General / Tray / Token Lab ----
    public bool MinimizeToTray { get => _settings.MinimizeToTray; set { _settings.MinimizeToTray = value; OnPropertyChanged(); SaveSettings(); } }
    public bool IsPreviewPaused { get => _settings.PausePreview; set { _settings.PausePreview = value; OnPropertyChanged(); OnPropertyChanged(nameof(PreviewToggleLabel)); SaveSettings(); } }
    public bool AutoApproveLanViewers { get => _settings.AutoApproveLanViewers; set { _settings.AutoApproveLanViewers = value; OnPropertyChanged(); SaveSettings(); } }
    public string PreviewToggleLabel => IsPreviewPaused ? "RESUME PREVIEW" : "PAUSE PREVIEW";
    public bool IsOcrAvailable => _tokenLab.IsAvailable;
    public string OcrTooltip => _tokenLab.StatusSummary;
    public string OcrStatusText => _tokenLab.IsAvailable ? "ENV DETECTED (READY)" : "ENV ABSENT (DISABLED)";

    public string RoomPin
    {
        get => _roomPin;
        set { _roomPin = value; OnPropertyChanged(); OnPropertyChanged(nameof(FormattedPin)); OnPropertyChanged(nameof(PairingUrl)); OnPropertyChanged(nameof(LanPairingUrl)); }
    }
    public string FormattedPin => PinAndQrService.FormatPinSpaced(RoomPin);
    public DrawingImage? QrImage { get => _qrImage; private set { _qrImage = value; OnPropertyChanged(); } }
    public DrawingImage? LanQrImage { get => _lanQrImage; private set { _lanQrImage = value; OnPropertyChanged(); } }
    public WriteableBitmap? PreviewBitmap { get => _previewBitmap; private set { _previewBitmap = value; OnPropertyChanged(); } }

    public bool IsBroadcasting
    {
        get => _isBroadcasting;
        private set { _isBroadcasting = value; OnPropertyChanged(); OnPropertyChanged(nameof(SessionStateText)); OnPropertyChanged(nameof(BroadcastButtonText)); }
    }
    public string SessionStateText => IsCurtainEffective ? "CURTAIN ACTIVE" : IsBroadcasting ? $"LIVE  {ElapsedText}" : "STANDBY";
    public string BroadcastButtonText => IsBroadcasting ? "STOP BROADCAST" : "START BROADCAST";

    public bool RequireApproval { get => _requireApproval; set { _requireApproval = value; OnPropertyChanged(); } }
    public string ServerHealthText { get => _serverHealthText; private set { _serverHealthText = value; OnPropertyChanged(); } }
    public bool IsServerOnline { get => _isServerOnline; private set { _isServerOnline = value; OnPropertyChanged(); } }
    public string StatusMessage { get => _statusMessage; private set { _statusMessage = value; OnPropertyChanged(); } }
    public string ElapsedText { get => _elapsedText; private set { _elapsedText = value; OnPropertyChanged(); OnPropertyChanged(nameof(SessionStateText)); } }

    public string TelemetryFps { get => _telemetryFps; private set { _telemetryFps = value; OnPropertyChanged(); } }
    public string TelemetryBitrate { get => _telemetryBitrate; private set { _telemetryBitrate = value; OnPropertyChanged(); } }
    public string TelemetryEncoder { get => _telemetryEncoder; private set { _telemetryEncoder = value; OnPropertyChanged(); } }
    public string TelemetryRtt { get => _telemetryRtt; private set { _telemetryRtt = value; OnPropertyChanged(); } }
    public string TelemetryIcePath { get => _telemetryIcePath; private set { _telemetryIcePath = value; OnPropertyChanged(); } }
    public string TelemetryDropped { get => _telemetryDropped; private set { _telemetryDropped = value; OnPropertyChanged(); } }

    public void RefreshSources()
    {
        var previousId = SelectedSource?.Id;
        Sources.Clear();
        foreach (var item in CaptureEnumerator.EnumerateSources()) Sources.Add(item);
        _selectedSource = Sources.FirstOrDefault(s => s.Id == previousId) ?? Sources.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedSource));
    }

    public void RefreshLanAdapters()
    {
        LanAdapters.Clear();
        foreach (var adapter in NetworkAdapterService.GetLanAdapters()) LanAdapters.Add(adapter);
        _selectedAdapter = NetworkAdapterService.PickPreferredAdapter(_settings.PreferredLanAdapter);
        OnPropertyChanged(nameof(SelectedAdapter));
        OnPropertyChanged(nameof(LanBaseUrl));
        UpdateQrCode();
    }

    public void RefreshAudioDevices()
    {
        AudioDevices.Clear();
        foreach (var dev in AudioCaptureService.EnumerateOutputDevices()) AudioDevices.Add(dev);
        _selectedAudioDevice = AudioDevices.FirstOrDefault(d => d.Id == _settings.AudioDeviceId) ?? AudioDevices.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedAudioDevice));
    }

    public void ResetAzureUrl()
    {
        AzureServerUrl = SettingsService.ResolveDefaultAzureUrl();
        StatusMessage = "Reset Azure URL to default endpoint.";
        _ = ProbeHealthAsync();
    }

    public void AddExcludedProcess()
    {
        var v = NewExcludedProcess.Trim();
        if (string.IsNullOrWhiteSpace(v) || ExcludedProcesses.Any(x => x.Equals(v, StringComparison.OrdinalIgnoreCase))) return;
        ExcludedProcesses.Add(v);
        NewExcludedProcess = "";
        SaveSettings();
    }

    public void RemoveExcludedProcess(string name)
    {
        ExcludedProcesses.Remove(name);
        SaveSettings();
    }

    public void AddAutoCurtainKeyword()
    {
        var v = NewAutoCurtainKeyword.Trim();
        if (string.IsNullOrWhiteSpace(v) || AutoCurtainKeywords.Any(x => x.Equals(v, StringComparison.OrdinalIgnoreCase))) return;
        AutoCurtainKeywords.Add(v);
        NewAutoCurtainKeyword = "";
        SaveSettings();
    }

    public void RemoveAutoCurtainKeyword(string keyword)
    {
        AutoCurtainKeywords.Remove(keyword);
        SaveSettings();
    }

    public void TogglePrivacyCurtain()
    {
        IsCurtainActive = !IsCurtainActive;
        _encoder.ForceKeyFrame();
        StatusMessage = IsCurtainActive ? "Privacy curtain ACTIVE (stream paused)." : "Privacy curtain OFF (live).";
    }

    public void UpdateQrCode()
    {
        try { QrImage = PinAndQrService.CreateVectorQr(PairingUrl); } catch { QrImage = null; }
        try { LanQrImage = PinAndQrService.CreateVectorQr(LanPairingUrl); } catch { LanQrImage = null; }
    }

    public async Task ProbeFirewallAsync()
    {
        var result = await Task.Run(() => NetworkAdapterService.CheckFirewallRuleStatus(LanPort));
        FirewallStatus = result;
    }

    private async Task ApplyServerModeSideEffectsAsync()
    {
        if (ServerMode == ServerMode.LocalLan)
        {
            LanServerStatus = "STARTING...";
            var started = await _lanServer.StartAsync(LanPort);
            LanServerStatus = _lanServer.StatusText;
            if (!started)
            {
                IsServerOnline = false;
                ServerHealthText = "LAN ERROR";
                StatusMessage = _lanServer.LastError ?? "Failed to start embedded LAN server.";
                return;
            }
        }
        else
        {
            await _lanServer.StopAsync();
            LanServerStatus = "STOPPED";
        }
        await ProbeHealthAsync();
    }

    public async Task ProbeHealthAsync()
    {
        ServerHealthText = "CHECKING";
        var ok = await _signaling.CheckHealthAsync(ActiveEndpointUrl);
        IsServerOnline = ok;
        ServerHealthText = ok ? "ONLINE" : "UNREACHABLE";
    }

    public async Task ToggleBroadcastAsync()
    {
        if (IsBroadcasting) await StopBroadcastAsync();
        else await StartBroadcastAsync();
    }

    public async Task StartBroadcastAsync()
    {
        if (SelectedSource is null)
        {
            StatusMessage = "Select a display or window source first.";
            return;
        }

        if (ServerMode == ServerMode.LocalLan && !_lanServer.IsRunning)
        {
            await ApplyServerModeSideEffectsAsync();
        }

        _encoder.EncoderPreference = EncoderPreference;
        _encoder.EnsureInitialized();
        TelemetryEncoder = _encoder.ActiveEncoderShortName;

        _droppedFrames = 0;
        _frameCountWindow = 0;
        _encodedCountWindow = 0;
        _bytesSentWindow = 0;

        var effectiveApproval = ServerMode == ServerMode.LocalLan && AutoApproveLanViewers ? false : RequireApproval;

        try
        {
            await _signaling.ConnectAsync(ActiveEndpointUrl);
            var createRes = await _signaling.CreateRoomAsync(RoomPin, Environment.MachineName, SelectedPreset.Id, effectiveApproval);
            if (!createRes.Success)
            {
                StatusMessage = $"Room creation failed: {createRes.Error}";
                await _signaling.DisconnectAsync();
                return;
            }
            var iceCfg = await _signaling.FetchIceConfigAsync(ActiveEndpointUrl, RoomPin);
            _webrtc.SetIceConfig(iceCfg);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Signaling unavailable ({ex.Message}). Running local preview only.";
        }

        if (AudioEnabled)
        {
            _audio.IsMuted = IsAudioMuted;
            _audio.Start(SelectedAudioDevice?.Id);
        }

        StartActiveCapture(SelectedSource, SelectedPreset.Fps);
        _broadcastStartedAt = DateTimeOffset.UtcNow;
        IsBroadcasting = true;
        TelemetryIcePath = _signaling.IsConnected ? "READY" : "LOCAL";
        StatusMessage = $"Live {SelectedPreset.ShortLabel} · {_encoder.ActiveEncoderShortName} · {(AudioEnabled ? "OPUS 48k" : "No Audio")}";
        UpdateQrCode();
    }

    public async Task StopBroadcastAsync()
    {
        _dxgiCapture.Stop();
        _wgcCapture.Stop();
        _audio.Stop();
        _webrtc.CloseAll();
        await _signaling.DisconnectAsync();
        Viewers.Clear();
        IsBroadcasting = false;
        _broadcastStartedAt = null;
        ElapsedText = "00:00:00";
        TelemetryFps = "--";
        TelemetryBitrate = "--";
        TelemetryRtt = "--";
        TelemetryIcePath = "IDLE";
        StatusMessage = "Broadcast stopped.";
    }

    public async Task RotatePinAsync()
    {
        var oldPin = RoomPin;
        var newPin = PinAndQrService.GeneratePin();
        if (IsBroadcasting && _signaling.IsConnected)
        {
            var res = await _signaling.RotatePinAsync(oldPin, newPin);
            if (!res.Success) { StatusMessage = $"PIN rotation failed: {res.Error}"; return; }
        }
        RoomPin = newPin;
        UpdateQrCode();
        StatusMessage = $"Session PIN rotated to {FormattedPin}.";
    }

    public void CopyPairingLink(bool lan = false)
    {
        try
        {
            Clipboard.SetText(lan ? LanPairingUrl : PairingUrl);
            StatusMessage = lan ? "LAN pairing URL copied." : "Pairing URL copied to clipboard.";
        }
        catch
        {
            StatusMessage = "Unable to access clipboard.";
        }
    }

    public async Task ApproveViewerAsync(ViewerRowItem viewer)
    {
        viewer.Status = ViewerStatus.Connecting;
        await _signaling.ApproveViewerAsync(RoomPin, viewer.ViewerId);
        await _webrtc.CreateOfferForViewerAsync(RoomPin, viewer.ViewerId, viewer.ConnectionId, SelectedPreset);
    }

    public async Task KickViewerAsync(ViewerRowItem viewer)
    {
        _webrtc.RemovePeerByViewerId(viewer.ViewerId);
        await _signaling.KickViewerAsync(RoomPin, viewer.ViewerId, "Disconnected by host.");
        Viewers.Remove(viewer);
    }

    public async Task GrabSnapshotOcrAsync()
    {
        if (!_tokenLab.IsAvailable) return;
        byte[]? pngBytes = null;
        if (PreviewBitmap is not null)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(PreviewBitmap));
                using var ms = new MemoryStream();
                enc.Save(ms);
                pngBytes = ms.ToArray();
            });
        }
        StatusMessage = await _tokenLab.GrabFrameOcrStubAsync(pngBytes);
    }

    private byte[]? PostProcessCapturedFrame(byte[] bgra, int w, int h, int monitorLeft, int monitorTop)
    {
        if (AutoCurtainEnabled)
        {
            var auto = _privacy.ShouldTriggerAutoCurtain(ExcludedProcesses, AutoCurtainKeywords);
            if (auto != _isAutoCurtainTriggered)
            {
                _isAutoCurtainTriggered = auto;
                _dispatcher.BeginInvoke(() =>
                {
                    OnPropertyChanged(nameof(IsCurtainEffective));
                    OnPropertyChanged(nameof(SessionStateText));
                });
            }
        }
        else if (_isAutoCurtainTriggered)
        {
            _isAutoCurtainTriggered = false;
        }

        if (IsCurtainEffective)
        {
            return _privacy.GetCurtainFrame(w, h);
        }

        if (SelectedSource?.Kind == CaptureSourceKind.Display)
        {
            _privacy.ApplyMonitorRedactions(bgra, w, h, monitorLeft, monitorTop, MaskTaskbar, ExcludedProcesses);
        }

        return bgra;
    }

    private void OnViewerJoinRequested(ViewerInfoDto viewer)
    {
        _dispatcher.Invoke(async () =>
        {
            var row = new ViewerRowItem
            {
                ViewerId = viewer.ViewerId,
                ConnectionId = viewer.ConnectionId,
                DeviceLabel = viewer.DeviceLabel,
                BrowserSummary = viewer.BrowserSummary,
                Status = viewer.Status,
                IcePath = viewer.IcePath
            };
            Viewers.Add(row);

            var effectiveApproval = ServerMode == ServerMode.LocalLan && AutoApproveLanViewers ? false : RequireApproval;
            if (!effectiveApproval)
            {
                await _webrtc.CreateOfferForViewerAsync(RoomPin, viewer.ViewerId, viewer.ConnectionId, SelectedPreset);
                StatusMessage = $"Viewer joined: {viewer.DeviceLabel} ({viewer.BrowserSummary})";
            }
        });
    }

    private void OnViewerLeft(string viewerId, string connId)
    {
        _dispatcher.Invoke(() =>
        {
            _webrtc.RemovePeerByViewerId(viewerId);
            var row = Viewers.FirstOrDefault(v => v.ViewerId == viewerId);
            if (row is not null) Viewers.Remove(row);
        });
    }

    private void OnFrameCaptured(object? sender, CapturedFrameEventArgs e)
    {
        Interlocked.Increment(ref _frameCountWindow);
        var frameData = e.BgraData;
        var frameW = e.Width;
        var frameH = e.Height;
        var frameStride = e.Stride;

        // Apply normalized interactive crop BEFORE encoding so WebRTC AND LAN HLS match 100%
        if (IsCropped && frameW > 4 && frameH > 4)
        {
            var cx = Math.Clamp((int)Math.Round(_appliedCropX * frameW), 0, frameW - 2) & ~1;
            var cy = Math.Clamp((int)Math.Round(_appliedCropY * frameH), 0, frameH - 2) & ~1;
            var cw = Math.Clamp((int)Math.Round(_appliedCropW * frameW), 2, frameW - cx) & ~1;
            var ch = Math.Clamp((int)Math.Round(_appliedCropH * frameH), 2, frameH - cy) & ~1;
            var cropped = new byte[cw * ch * 4];
            var srcRow = frameW * 4;
            var dstRow = cw * 4;
            for (var r = 0; r < ch; r++)
            {
                Buffer.BlockCopy(frameData, (cy + r) * srcRow + cx * 4, cropped, r * dstRow, dstRow);
            }
            frameData = cropped;
            frameW = cw;
            frameH = ch;
            frameStride = dstRow;
        }

        _lastWidth = frameW;
        _lastHeight = frameH;

        byte[]? encodedForStats = null;
        if (_webrtc.ActivePeerCount > 0)
        {
            var sentBytes = _webrtc.PushVideoFrame(frameData, frameW, frameH, SelectedPreset);
            if (sentBytes > 0)
            {
                Interlocked.Increment(ref _encodedCountWindow);
                Interlocked.Add(ref _bytesSentWindow, sentBytes);
                encodedForStats = [];
            }
        }

        // Feed in-memory HLS ring buffer for TV/PS4 when enabled (uses cropped frame!)
        if (_hls.IsEnabled && _encoder.IsNativeFfmpegReady)
        {
            var hlsFrame = _encoder.EncodeFrame(frameData, frameW, frameH, SelectedPreset, false);
            if (hlsFrame is not null && hlsFrame.Length > 0)
            {
                _hls.PushH264Frame(hlsFrame, SelectedPreset.Fps);
                if (encodedForStats is null)
                {
                    Interlocked.Increment(ref _encodedCountWindow);
                    Interlocked.Add(ref _bytesSentWindow, hlsFrame.Length);
                }
            }
        }

        if (IsPreviewPaused) return;

        var now = DateTimeOffset.UtcNow;
        if ((now - _lastPreviewUpdate).TotalMilliseconds < 50) return;
        _lastPreviewUpdate = now;

        // Show FULL uncropped frame in preview when Crop Mode is active so user can drag handles
        var previewSrc = IsCropMode ? e.BgraData : frameData;
        var pw = IsCropMode ? e.Width : frameW;
        var ph = IsCropMode ? e.Height : frameH;
        var pStride = IsCropMode ? e.Stride : frameStride;

        var copy = new byte[previewSrc.Length];
        Buffer.BlockCopy(previewSrc, 0, copy, 0, previewSrc.Length);

        _dispatcher.BeginInvoke(() =>
        {
            IsTargetMinimizedWarning = _activeCapture == _wgcCapture && _wgcCapture.IsTargetMinimized;
            if (PreviewBitmap is null || PreviewBitmap.PixelWidth != pw || PreviewBitmap.PixelHeight != ph)
            {
                PreviewBitmap = new WriteableBitmap(pw, ph, 96, 96, PixelFormats.Bgra32, null);
            }
            PreviewBitmap.WritePixels(new Int32Rect(0, 0, pw, ph), copy, pStride, 0);
        }, DispatcherPriority.Render);
    }

    private async void OnStatsTick(object? sender, EventArgs e)
    {
        if (!IsBroadcasting || _broadcastStartedAt is null) return;

        ElapsedText = (DateTimeOffset.UtcNow - _broadcastStartedAt.Value).ToString(@"hh\:mm\:ss");

        var capFps = Interlocked.Exchange(ref _frameCountWindow, 0);
        var encFps = Interlocked.Exchange(ref _encodedCountWindow, 0);
        var bytes = Interlocked.Exchange(ref _bytesSentWindow, 0);
        var kbps = bytes * 8.0 / 1000.0;
        var displayFps = _webrtc.ActivePeerCount > 0 ? encFps : capFps;

        TelemetryFps = displayFps.ToString();
        TelemetryBitrate = kbps >= 1000 ? $"{kbps / 1000.0:0.00} Mbps" : $"{kbps:0} kbps";
        TelemetryEncoder = _encoder.ActiveEncoderShortName;
        TelemetryRtt = _webrtc.ActivePeerCount > 0 ? "~18ms" : "--";
        TelemetryDropped = _droppedFrames.ToString();

        if (_signaling.IsConnected)
        {
            try
            {
                await _signaling.ReportTelemetryAsync(RoomPin, new TelemetrySnapshot(
                    Fps: displayFps,
                    BitrateKbps: kbps,
                    RttMs: 0,
                    IcePath: ServerMode == ServerMode.LocalLan ? IcePathKind.Host : IcePathKind.Srflx,
                    DroppedFrames: _droppedFrames,
                    Width: _lastWidth,
                    Height: _lastHeight,
                    Timestamp: DateTimeOffset.UtcNow));
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                // Normal during broadcast stop / disconnect
            }
        }
    }

    private static void LogDiag(string tag, string msg)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "slatecast-crash.log"),
                $"[{DateTimeOffset.Now:O}] [{tag}] {msg}\n");
        }
        catch { }
    }

    public void Dispose()
    {
        _statsTimer.Stop();
        _dxgiCapture.Dispose();
        _wgcCapture.Dispose();
        _audio.Dispose();
        _webrtc.Dispose();
        _encoder.Dispose();
        _ = _lanServer.DisposeAsync();
        _ = _signaling.DisposeAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
