using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using SlateCast.Host.Wpf.ViewModels;
using Button = System.Windows.Controls.Button;
using Forms = System.Windows.Forms;

namespace SlateCast.Host.Wpf;

public partial class MainWindow : Window
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID_CURTAIN = 9001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint VK_P = 0x50;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    private readonly MainViewModel _vm;
    private Forms.NotifyIcon? _trayIcon;
    private bool _isExplicitExit;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        SourceInitialized += OnSourceInitialized;
        StateChanged += OnWindowStateChanged;
        Closing += OnWindowClosing;
        Closed += (_, _) => Cleanup();
        SetupTrayIcon();
    }

    private void SetupTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Restore SlateCast", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Start / Stop Broadcast", null, async (_, _) => await Dispatcher.InvokeAsync(() => _vm.ToggleBroadcastAsync()));
        menu.Items.Add("Toggle Privacy Curtain", null, (_, _) => Dispatcher.Invoke(() => _vm.TogglePrivacyCurtain()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) =>
        {
            _isExplicitExit = true;
            Dispatcher.Invoke(Close);
        });

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "SlateCast",
            Icon = System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = false
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    private void RestoreFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            if (_trayIcon is not null) _trayIcon.Visible = false;
        });
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _vm.MinimizeToTray && _trayIcon is not null)
        {
            Hide();
            _trayIcon.Visible = true;
        }
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isExplicitExit && _vm.MinimizeToTray && _trayIcon is not null && IsVisible)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.Visible = true;
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        _vm.AttachHostWindow(hwnd);

        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);
        _ = RegisterHotKey(hwnd, HOTKEY_ID_CURTAIN, MOD_CONTROL | MOD_SHIFT, VK_P);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID_CURTAIN)
        {
            _vm.TogglePrivacyCurtain();
            handled = true;
        }
        return 0;
    }

    private void Cleanup()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            UnregisterHotKey(hwnd, HOTKEY_ID_CURTAIN);
        }
        catch { }

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _vm.Dispose();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnCloseClick(object sender, RoutedEventArgs e) { _isExplicitExit = true; Close(); }

    private void OnRefreshSourcesClick(object sender, RoutedEventArgs e) => _vm.RefreshSources();
    private void OnRefreshAdaptersClick(object sender, RoutedEventArgs e) => _vm.RefreshLanAdapters();
    private async void OnRecheckFirewallClick(object sender, RoutedEventArgs e) => await _vm.ProbeFirewallAsync();
    private async void OnBroadcastClick(object sender, RoutedEventArgs e) => await _vm.ToggleBroadcastAsync();
    private void OnCopyLinkClick(object sender, RoutedEventArgs e) => _vm.CopyPairingLink(false);
    private void OnCopyLanLinkClick(object sender, RoutedEventArgs e) => _vm.CopyPairingLink(true);
    private async void OnRotatePinClick(object sender, RoutedEventArgs e) => await _vm.RotatePinAsync();
    private void OnTogglePreviewPauseClick(object sender, RoutedEventArgs e) => _vm.IsPreviewPaused = !_vm.IsPreviewPaused;
    private void OnToggleCurtainClick(object sender, RoutedEventArgs e) => _vm.TogglePrivacyCurtain();
    private void OnToggleAudioMuteClick(object sender, RoutedEventArgs e) => _vm.IsAudioMuted = !_vm.IsAudioMuted;
    private void OnResetAzureUrlClick(object sender, RoutedEventArgs e) => _vm.ResetAzureUrl();
    private async void OnGrabOcrClick(object sender, RoutedEventArgs e) => await _vm.GrabSnapshotOcrAsync();

    private void OnAddExcludedProcessClick(object sender, RoutedEventArgs e) => _vm.AddExcludedProcess();
    private void OnRemoveExcludedProcessClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name }) _vm.RemoveExcludedProcess(name);
    }

    private void OnAddKeywordClick(object sender, RoutedEventArgs e) => _vm.AddAutoCurtainKeyword();
    private void OnRemoveKeywordClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string kw }) _vm.RemoveAutoCurtainKeyword(kw);
    }

    private async void OnApproveViewerClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ViewerRowItem item }) await _vm.ApproveViewerAsync(item);
    }

    private async void OnKickViewerClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ViewerRowItem item }) await _vm.KickViewerAsync(item);
    }

    private async void OnViewerRemoteToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.CheckBox { Tag: ViewerRowItem item } cb)
        {
            await _vm.ToggleViewerRemoteAsync(item, cb.IsChecked == true);
        }
    }

    private async void OnKillRemoteClick(object sender, RoutedEventArgs e) => await _vm.KillAllRemoteControlAsync();

    private void OnPairTvCodeClick(object sender, RoutedEventArgs e) => _vm.PairTvCode();

    // ---- Interactive Crop Box & Tuck Behind Handlers ----
    private bool _isDraggingCrop;
    private System.Windows.Point _cropDragStart;

    private void OnToggleCropModeClick(object sender, RoutedEventArgs e)
    {
        _vm.IsCropMode = !_vm.IsCropMode;
        UpdateCropOverlayVisual();
    }

    private void OnYouTubeFitCropClick(object sender, RoutedEventArgs e)
    {
        _vm.ApplyYouTubeFitCrop();
        UpdateCropOverlayVisual();
    }

    private void OnResetCropClick(object sender, RoutedEventArgs e)
    {
        _vm.ResetCropFull();
        UpdateCropOverlayVisual();
    }

    private void OnTuckBehindClick(object sender, RoutedEventArgs e) => _vm.TuckWindowBehind();

    private void OnPreviewStageSizeChanged(object sender, SizeChangedEventArgs e) => UpdateCropOverlayVisual();

    private void OnCropCanvasMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_vm.IsCropMode || CropCanvas.ActualWidth <= 0 || CropCanvas.ActualHeight <= 0) return;
        _isDraggingCrop = true;
        _cropDragStart = e.GetPosition(CropCanvas);
        CropCanvas.CaptureMouse();
    }

    private void OnCropCanvasMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDraggingCrop || CropCanvas.ActualWidth <= 0 || CropCanvas.ActualHeight <= 0) return;
        var cur = e.GetPosition(CropCanvas);
        var x = Math.Clamp(Math.Min(_cropDragStart.X, cur.X), 0, CropCanvas.ActualWidth);
        var y = Math.Clamp(Math.Min(_cropDragStart.Y, cur.Y), 0, CropCanvas.ActualHeight);
        var w = Math.Max(20, Math.Min(Math.Abs(cur.X - _cropDragStart.X), CropCanvas.ActualWidth - x));
        var h = Math.Max(20, Math.Min(Math.Abs(cur.Y - _cropDragStart.Y), CropCanvas.ActualHeight - y));

        if (_vm.CropAspectLock16x9)
        {
            h = Math.Min(w * 9.0 / 16.0, CropCanvas.ActualHeight - y);
            w = Math.Min(h * 16.0 / 9.0, CropCanvas.ActualWidth - x);
        }

        _vm.CropX = x / CropCanvas.ActualWidth;
        _vm.CropY = y / CropCanvas.ActualHeight;
        _vm.CropW = w / CropCanvas.ActualWidth;
        _vm.CropH = h / CropCanvas.ActualHeight;
        UpdateCropOverlayVisual();
    }

    private void OnCropCanvasMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_isDraggingCrop) return;
        _isDraggingCrop = false;
        CropCanvas.ReleaseMouseCapture();
        _vm.CommitCropRect();
    }

    private void UpdateCropOverlayVisual()
    {
        if (CropCanvas is null || CropSelectionRect is null) return;
        var cw = CropCanvas.ActualWidth;
        var ch = CropCanvas.ActualHeight;
        if (cw <= 0 || ch <= 0) return;

        var left = _vm.CropX * cw;
        var top = _vm.CropY * ch;
        var width = Math.Max(4, _vm.CropW * cw);
        var height = Math.Max(4, _vm.CropH * ch);

        System.Windows.Controls.Canvas.SetLeft(CropSelectionRect, left);
        System.Windows.Controls.Canvas.SetTop(CropSelectionRect, top);
        CropSelectionRect.Width = width;
        CropSelectionRect.Height = height;
    }
}
