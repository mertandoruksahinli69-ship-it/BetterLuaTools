using System.Windows.Controls;
using System.Windows.Input;
using LuaToolsGui.ViewModels;
using LuaToolsGui.Services;

namespace LuaToolsGui.Views;

public partial class DownloadView : UserControl
{
    public DownloadView(DownloadViewModel viewModel, WalftechService walftech)
    {
        InitializeComponent();
        DataContext = viewModel;
        walftech.ImportPackage = async (path, ct) =>
        {
            while (await Dispatcher.InvokeAsync(() => viewModel.Drop.IsConfirming || viewModel.Drop.IsImporting))
                await Task.Delay(200, ct);
            ct.ThrowIfCancellationRequested();
            try
            {
                await Dispatcher.InvokeAsync(() => viewModel.Drop.HandleDropAsync(new[] { path })).Task.Unwrap();
                if (await Dispatcher.InvokeAsync(() => viewModel.Drop.IsConfirming))
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (System.Windows.Application.Current.MainWindow is MainWindow main)
                        { main.NavigateToAdd(); main.RestoreFromTray(); }
                    });
                while (await Dispatcher.InvokeAsync(() => viewModel.Drop.IsConfirming || viewModel.Drop.IsImporting))
                    await Task.Delay(200, ct);
                return await Dispatcher.InvokeAsync(() => viewModel.Drop.LastImportSucceeded);
            }
            catch (OperationCanceledException)
            {
                if (await Dispatcher.InvokeAsync(() => viewModel.Drop.IsConfirming))
                    await Dispatcher.InvokeAsync(() => viewModel.Drop.CancelOverwriteCommand.ExecuteAsync(null)).Task.Unwrap();
                throw;
            }
        };
        viewModel.RequestWalftechDownload = async appId =>
        {
            viewModel.CancelWalftechDownload = () => walftech.Cancel(appId);
            try { await walftech.DownloadAsync(appId, status => Dispatcher.Invoke(() => viewModel.DownloadImportStatus = status)); }
            finally { viewModel.CancelWalftechDownload = null; }
        };
        viewModel.RequestLocalAdd = async appId =>
        {
            var state = await walftech.DownloadLocalAsync(appId,
                status => Dispatcher.Invoke(() => viewModel.DownloadImportStatus = status));
            await Dispatcher.InvokeAsync(() => viewModel.DownloadImportStatus = state.Message);
        };
        // Warm the featured strips in the background (best-effort; no-op if already loaded).
        _ = viewModel.LoadFeaturedAsync();
        // Pull the latest FastFetch value each time the view appears (it's also toggleable in Settings).
        Loaded += (_, _) => viewModel.SyncFastFetch();
    }

    /// <summary>The featured strips scroll horizontally, but they're nested inside the page's vertical
    /// ScrollViewer, so a normal mouse wheel would bubble up and scroll the page instead. Translate the
    /// vertical wheel delta into horizontal scroll while the pointer is over a strip, and mark it handled
    /// so the outer ScrollViewer doesn't also move.</summary>
    private void FeaturedStrip_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
        e.Handled = true;
    }
}
