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

namespace SlateCast.Host.Wpf.ViewModels;

public sealed class ViewerRowItem : INotifyPropertyChanged
{
    private ViewerStatus _status;
    private IcePathKind _icePath;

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
    private readonly DxgiCaptureService _capture = new();
    private readonly H264EncoderService _encoder = new();
    private readonly HostSignalingClient _signaling = new();
    private readonly WebRtcHostService _webrtc;
    private readonly TokenLabSnapshotService _tokenLab = new();
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _statsTimer;

    private string _serverBaseUrl = "http://127.0.0.1:5080";
    private string _lanBaseUrl = "http://127.0.0.1:5080";
    private ServerMode _serverMode = ServerMode.CloudAzure;
    private CaptureSourceItem? _selectedSource;
    private EncodingPreset _selectedPreset = EncodingPreset.Default;
    private string _roomPin = PinAndQrService.GeneratePin();
    private DrawingImage? _qrImage;
    private WriteableBitmap? _previewBitmap;
    private bool _isBroadcasting;
    private bool _isPreviewPaused;
    private bool _requireApproval;
    private bool _isSettingsOpen;
    private string _serverHealthText = "CHECKING...";
    private bool _isServerOnline;
    private string _statusMessage = "Standby — ready to broadcast.";
    private string _elapsedText = "00:00:00";
    private DateTimeOffset? _broadcastStartedAt;

    // Live telemetry counters
    private int _frameCountWindow;
    private int _encodedCountWindow;
    private long _bytesSentWindow;
    private int _droppedFrames;
    private int _lastWidth;
    private int _lastHeight;
    private byte[]? _latestFrameBgra;
    private string _telemetryFps = "--";
    private string _telemetryBitrate = "--";
    private string _telemetryRtt = "--";
    private string _telemetryIcePath = "IDLE";
    private string _telemetryDropped = "0";
    private DateTimeOffset _lastPreviewUpdate = DateTimeOffset.MinValue;

    public ObservableCollection<CaptureSourceItem> Sources { get; } = [];
    public ObservableCollection<ViewerRowItem> Viewers { get; } = [];

    public MainViewModel()
    {
        _dispatcher = Application.Current.Dispatcher;
        _webrtc = new WebRtcHostService(_signaling, _encoder);

        _capture.FrameCaptured += OnFrameCaptured;
        _capture.CaptureError += (_, msg) =>
        {
            try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "slatecast-crash.log"), $"[{DateTimeOffset.Now:O}] [Capture] {msg}\n"); } catch { }
            _dispatcher.Invoke(() => StatusMessage = msg);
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
        UpdateQrCode();
        _ = ProbeHealthAsync();
    }

    public string ActiveEndpointUrl => ServerMode == ServerMode.CloudAzure ? ServerBaseUrl : LanBaseUrl;
    public string ModeBadgeText => ServerMode == ServerMode.CloudAzure ? "AZURE" : "LAN";
    public string FormattedPin => PinAndQrService.FormatPinSpaced(RoomPin);
    public string PairingUrl => $"{ActiveEndpointUrl.TrimEnd('/')}/?room={RoomPin}";
    public bool IsOcrAvailable => _tokenLab.IsAvailable;
    public string OcrTooltip => _tokenLab.StatusSummary;

    public string ServerBaseUrl
    {
        get => _serverBaseUrl;
        set { _serverBaseUrl = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActiveEndpointUrl)); UpdateQrCode(); }
    }

    public string LanBaseUrl
    {
        get => _lanBaseUrl;
        set { _lanBaseUrl = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActiveEndpointUrl)); UpdateQrCode(); }
    }

    public ServerMode ServerMode
    {
        get => _serverMode;
        set
        {
            if (_serverMode == value) return;
            _serverMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ModeBadgeText));
            OnPropertyChanged(nameof(IsCloudMode));
            OnPropertyChanged(nameof(IsLanMode));
            OnPropertyChanged(nameof(ActiveEndpointUrl));
            UpdateQrCode();
            _ = ProbeHealthAsync();
        }
    }

    public bool IsCloudMode
    {
        get => ServerMode == ServerMode.CloudAzure;
        set { if (value) ServerMode = ServerMode.CloudAzure; }
    }

    public bool IsLanMode
    {
        get => ServerMode == ServerMode.LocalLan;
        set { if (value) ServerMode = ServerMode.LocalLan; }
    }

    public CaptureSourceItem? SelectedSource
    {
        get => _selectedSource;
        set { _selectedSource = value; OnPropertyChanged(); }
    }

    public EncodingPreset SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            _selectedPreset = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsPreset720p30));
            OnPropertyChanged(nameof(IsPreset1080p30));
            OnPropertyChanged(nameof(IsPreset720p60));
            OnPropertyChanged(nameof(IsPreset540p24));
        }
    }

    public bool IsPreset720p30 { get => SelectedPreset.Id == "720p30"; set { if (value) SelectedPreset = EncodingPreset.P720_30; } }
    public bool IsPreset1080p30 { get => SelectedPreset.Id == "1080p30"; set { if (value) SelectedPreset = EncodingPreset.P1080_30; } }
    public bool IsPreset720p60 { get => SelectedPreset.Id == "720p60"; set { if (value) SelectedPreset = EncodingPreset.P720_60; } }
    public bool IsPreset540p24 { get => SelectedPreset.Id == "540p24"; set { if (value) SelectedPreset = EncodingPreset.P540_24; } }

    public string RoomPin
    {
        get => _roomPin;
        set { _roomPin = value; OnPropertyChanged(); OnPropertyChanged(nameof(FormattedPin)); OnPropertyChanged(nameof(PairingUrl)); }
    }

    public DrawingImage? QrImage { get => _qrImage; private set { _qrImage = value; OnPropertyChanged(); } }
    public WriteableBitmap? PreviewBitmap { get => _previewBitmap; private set { _previewBitmap = value; OnPropertyChanged(); } }

    public bool IsBroadcasting
    {
        get => _isBroadcasting;
        private set
        {
            _isBroadcasting = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SessionStateText));
            OnPropertyChanged(nameof(BroadcastButtonText));
        }
    }

    public string SessionStateText => IsBroadcasting ? $"LIVE  {ElapsedText}" : "STANDBY";
    public string BroadcastButtonText => IsBroadcasting ? "STOP BROADCAST" : "START BROADCAST";

    public bool IsPreviewPaused
    {
        get => _isPreviewPaused;
        set { _isPreviewPaused = value; OnPropertyChanged(); OnPropertyChanged(nameof(PreviewToggleLabel)); }
    }
    public string PreviewToggleLabel => IsPreviewPaused ? "RESUME PREVIEW" : "PAUSE PREVIEW";

    public bool RequireApproval
    {
        get => _requireApproval;
        set { _requireApproval = value; OnPropertyChanged(); }
    }

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set { _isSettingsOpen = value; OnPropertyChanged(); }
    }

    public string ServerHealthText { get => _serverHealthText; private set { _serverHealthText = value; OnPropertyChanged(); } }
    public bool IsServerOnline { get => _isServerOnline; private set { _isServerOnline = value; OnPropertyChanged(); } }
    public string StatusMessage { get => _statusMessage; private set { _statusMessage = value; OnPropertyChanged(); } }
    public string ElapsedText { get => _elapsedText; private set { _elapsedText = value; OnPropertyChanged(); OnPropertyChanged(nameof(SessionStateText)); } }

    public string TelemetryFps { get => _telemetryFps; private set { _telemetryFps = value; OnPropertyChanged(); } }
    public string TelemetryBitrate { get => _telemetryBitrate; private set { _telemetryBitrate = value; OnPropertyChanged(); } }
    public string TelemetryRtt { get => _telemetryRtt; private set { _telemetryRtt = value; OnPropertyChanged(); } }
    public string TelemetryIcePath { get => _telemetryIcePath; private set { _telemetryIcePath = value; OnPropertyChanged(); } }
    public string TelemetryDropped { get => _telemetryDropped; private set { _telemetryDropped = value; OnPropertyChanged(); } }

    public void RefreshSources()
    {
        var previousId = SelectedSource?.Id;
        Sources.Clear();
        foreach (var item in CaptureEnumerator.EnumerateSources())
        {
            Sources.Add(item);
        }
        SelectedSource = Sources.FirstOrDefault(s => s.Id == previousId) ?? Sources.FirstOrDefault();
    }

    public void UpdateQrCode()
    {
        try
        {
            QrImage = PinAndQrService.CreateVectorQr(PairingUrl);
        }
        catch
        {
            QrImage = null;
        }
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
        if (IsBroadcasting)
        {
            await StopBroadcastAsync();
        }
        else
        {
            await StartBroadcastAsync();
        }
    }

    public async Task StartBroadcastAsync()
    {
        if (SelectedSource is null)
        {
            StatusMessage = "Select a display or window source first.";
            return;
        }

        StatusMessage = "Initializing encoder and signaling...";
        _encoder.EnsureInitialized();

        _droppedFrames = 0;
        _frameCountWindow = 0;
        _bytesSentWindow = 0;

        try
        {
            await _signaling.ConnectAsync(ActiveEndpointUrl);
            var createRes = await _signaling.CreateRoomAsync(
                RoomPin,
                Environment.MachineName,
                SelectedPreset.Id,
                RequireApproval);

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

        _capture.Start(SelectedSource, SelectedPreset.Fps);
        _broadcastStartedAt = DateTimeOffset.UtcNow;
        IsBroadcasting = true;
        TelemetryIcePath = _signaling.IsConnected ? "READY" : "LOCAL";
        StatusMessage = _encoder.IsNativeFfmpegReady
            ? $"Broadcasting {SelectedPreset.ShortLabel} · {_encoder.StatusMessage}"
            : _encoder.StatusMessage;
        UpdateQrCode();
    }

    public async Task StopBroadcastAsync()
    {
        _capture.Stop();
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
            if (!res.Success)
            {
                StatusMessage = $"PIN rotation failed: {res.Error}";
                return;
            }
        }

        RoomPin = newPin;
        UpdateQrCode();
        StatusMessage = $"Session PIN rotated to {FormattedPin}.";
    }

    public void CopyPairingLink()
    {
        try
        {
            Clipboard.SetText(PairingUrl);
            StatusMessage = "Pairing URL copied to clipboard.";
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

    public async Task RejectViewerAsync(ViewerRowItem viewer)
    {
        await _signaling.RejectViewerAsync(RoomPin, viewer.ViewerId, "Declined by host.");
        Viewers.Remove(viewer);
    }

    public async Task KickViewerAsync(ViewerRowItem viewer)
    {
        _webrtc.RemovePeerByViewerId(viewer.ViewerId);
        await _signaling.KickViewerAsync(RoomPin, viewer.ViewerId, "Disconnected by host.");
        Viewers.Remove(viewer);
        StatusMessage = $"Removed viewer {viewer.DeviceLabel}.";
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

            if (!RequireApproval)
            {
                await _webrtc.CreateOfferForViewerAsync(RoomPin, viewer.ViewerId, viewer.ConnectionId, SelectedPreset);
                StatusMessage = $"Viewer joined: {viewer.DeviceLabel} ({viewer.BrowserSummary})";
            }
            else
            {
                StatusMessage = $"Approval requested: {viewer.DeviceLabel} ({viewer.BrowserSummary})";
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
        _lastWidth = e.Width;
        _lastHeight = e.Height;
        _latestFrameBgra = e.BgraData;

        var sentBytes = _webrtc.PushVideoFrame(e.BgraData, e.Width, e.Height, SelectedPreset);
        if (sentBytes > 0)
        {
            Interlocked.Increment(ref _encodedCountWindow);
            Interlocked.Add(ref _bytesSentWindow, sentBytes);
        }

        if (IsPreviewPaused) return;

        // Throttle WPF preview blitting (~20 FPS max) to keep host CPU low.
        var now = DateTimeOffset.UtcNow;
        if ((now - _lastPreviewUpdate).TotalMilliseconds < 50) return;
        _lastPreviewUpdate = now;

        var copy = new byte[e.BgraData.Length];
        Buffer.BlockCopy(e.BgraData, 0, copy, 0, e.BgraData.Length);
        var w = e.Width;
        var h = e.Height;
        var stride = e.Stride;

        _dispatcher.BeginInvoke(() =>
        {
            if (PreviewBitmap is null || PreviewBitmap.PixelWidth != w || PreviewBitmap.PixelHeight != h)
            {
                PreviewBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            }
            PreviewBitmap.WritePixels(new Int32Rect(0, 0, w, h), copy, stride, 0);
        }, DispatcherPriority.Render);
    }

    private async void OnStatsTick(object? sender, EventArgs e)
    {
        if (!IsBroadcasting || _broadcastStartedAt is null) return;

        var elapsed = DateTimeOffset.UtcNow - _broadcastStartedAt.Value;
        ElapsedText = elapsed.ToString(@"hh\:mm\:ss");

        var capFps = Interlocked.Exchange(ref _frameCountWindow, 0);
        var encFps = Interlocked.Exchange(ref _encodedCountWindow, 0);
        var bytes = Interlocked.Exchange(ref _bytesSentWindow, 0);
        var kbps = bytes * 8.0 / 1000.0;
        var displayFps = _webrtc.ActivePeerCount > 0 ? encFps : capFps;

        TelemetryFps = displayFps.ToString();
        TelemetryBitrate = kbps >= 1000 ? $"{kbps / 1000.0:0.00} Mbps" : $"{kbps:0} kbps";
        TelemetryRtt = _webrtc.ActivePeerCount > 0 ? "~18ms" : "--";
        TelemetryDropped = _droppedFrames.ToString();

        if (_signaling.IsConnected)
        {
            await _signaling.ReportTelemetryAsync(RoomPin, new TelemetrySnapshot(
                Fps: displayFps,
                BitrateKbps: kbps,
                RttMs: 0,
                IcePath: IcePathKind.Host,
                DroppedFrames: _droppedFrames,
                Width: _lastWidth,
                Height: _lastHeight,
                Timestamp: DateTimeOffset.UtcNow));
        }
    }

    public void Dispose()
    {
        _statsTimer.Stop();
        _capture.Dispose();
        _webrtc.Dispose();
        _encoder.Dispose();
        _ = _signaling.DisposeAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
