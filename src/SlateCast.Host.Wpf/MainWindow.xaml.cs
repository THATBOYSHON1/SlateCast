using System.Windows;
using System.Windows.Controls;
using SlateCast.Host.Wpf.ViewModels;

namespace SlateCast.Host.Wpf;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;
        Closed += (_, _) => _vm.Dispose();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnRefreshSourcesClick(object sender, RoutedEventArgs e) =>
        _vm.RefreshSources();

    private async void OnBroadcastClick(object sender, RoutedEventArgs e) =>
        await _vm.ToggleBroadcastAsync();

    private void OnCopyLinkClick(object sender, RoutedEventArgs e) =>
        _vm.CopyPairingLink();

    private async void OnRotatePinClick(object sender, RoutedEventArgs e) =>
        await _vm.RotatePinAsync();

    private void OnTogglePreviewPauseClick(object sender, RoutedEventArgs e) =>
        _vm.IsPreviewPaused = !_vm.IsPreviewPaused;

    private void OnToggleSettingsClick(object sender, RoutedEventArgs e) =>
        _vm.IsSettingsOpen = !_vm.IsSettingsOpen;

    private async void OnGrabOcrClick(object sender, RoutedEventArgs e) =>
        await _vm.GrabSnapshotOcrAsync();

    private async void OnApproveViewerClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ViewerRowItem item })
        {
            await _vm.ApproveViewerAsync(item);
        }
    }

    private async void OnKickViewerClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ViewerRowItem item })
        {
            await _vm.KickViewerAsync(item);
        }
    }
}
