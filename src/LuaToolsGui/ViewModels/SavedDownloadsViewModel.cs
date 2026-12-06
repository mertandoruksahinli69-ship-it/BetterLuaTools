using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LuaToolsGui.Services;
using LuaToolsGui.Services.Downloads;
using Strings = LuaToolsGui.Resources.Strings;

namespace LuaToolsGui.ViewModels;

public sealed record SavedPackageRow(string Id, long AppId, string Title, string Details, string Status, bool CanInstall);
public partial class ProviderOperationRow(long appId, string title, string message, bool busy) : ObservableObject
{
    public long AppId { get; } = appId;
    public string Title { get; } = title;
    [ObservableProperty] private string _message = message;
    [ObservableProperty] private bool _busy = busy;
}

/// <summary>Settings' recovery view, backed by durable files and the live provider scheduler.</summary>
public partial class SavedDownloadsViewModel : ObservableObject
{
    private readonly DownloadedPackagesService _packages;
    private readonly WalftechService _walftech;
    private readonly SteamAppListCache _names;
    public ObservableCollection<SavedPackageRow> Packages { get; } = [];
    public ObservableCollection<ProviderOperationRow> Operations { get; } = [];
    [ObservableProperty] private string? _message;
    [ObservableProperty] private bool _isRecovering;
    public bool IsEmpty => Packages.Count == 0;
    public bool HasOperations => Operations.Count > 0;
    public string Folder => _packages.Root;
    public Action? RequestDownloadsPage { get; set; }
    internal Func<string, bool> OpenPath { get; set; } = SteamService.ShowInExplorer;

    public SavedDownloadsViewModel(DownloadedPackagesService packages, WalftechService walftech, SteamAppListCache names)
    {
        _packages = packages;
        _walftech = walftech;
        _names = names;
        _packages.Changed += OnChanged;
        _walftech.Changed += OnChanged;
        OnChanged();
    }

    private string Title(long id) => _names.GetName(id) ?? $"AppID {id}";

    [RelayCommand]
    public void Refresh() => RefreshCore(rescan: true);
    private void OnChanged() => RefreshCore(rescan: false);
    private void RefreshCore(bool rescan)
    {
        void Update()
        {
            try
            {
                var entries = _packages.Read(rescan);
                int index = 0;
                foreach (var package in entries)
                {
                    bool exists = _packages.FileAvailable(package);
                    bool busy = _walftech.GetState(package.AppId)?.Busy == true;
                    string status = !exists ? Strings.SavedDownloads_Missing : package.State switch
                    {
                        DownloadedPackagesService.PackageState.Installed => Strings.SavedDownloads_Installed,
                        DownloadedPackagesService.PackageState.Installing => Strings.Downloads_Status_Installing,
                        DownloadedPackagesService.PackageState.Invalid => Strings.Walftech_InvalidPackage,
                        _ => Strings.SavedDownloads_Ready
                    };
                    var row = new SavedPackageRow(package.Id, package.AppId, Title(package.AppId),
                        $"{package.Source} · {ByteFormat.Size(package.Length)} · {package.SavedAt.ToLocalTime():g}", status,
                        exists && !busy && package.State is DownloadedPackagesService.PackageState.Ready or DownloadedPackagesService.PackageState.Installed);
                    if (index >= Packages.Count) Packages.Add(row);
                    else if (Packages[index] != row) Packages[index] = row;
                    index++;
                }
                while (Packages.Count > index) Packages.RemoveAt(Packages.Count - 1);
                var states = _walftech.GetStates().Where(s => !s.Installed).OrderByDescending(s => s.Busy).Take(12).ToArray();
                foreach (var removed in Operations.Where(row => !states.Any(s => s.AppId == row.AppId)).ToArray()) Operations.Remove(removed);
                for (int position = 0; position < states.Length; position++)
                {
                    var state = states[position];
                    var row = Operations.FirstOrDefault(row => row.AppId == state.AppId);
                    if (row is null) { row = new(state.AppId, Title(state.AppId), state.Message, state.Busy); Operations.Insert(position, row); }
                    else { row.Message = state.Message; row.Busy = state.Busy; if (Operations.IndexOf(row) != position) Operations.Move(Operations.IndexOf(row), position); }
                }
                OnPropertyChanged(nameof(IsEmpty));
                OnPropertyChanged(nameof(HasOperations));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { Message = Strings.SavedDownloads_Error; }
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess()) dispatcher.InvokeAsync(Update);
        else Update();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try { _packages.EnsureDirectory(); if (!OpenPath(Folder)) Message = Strings.SavedDownloads_Error; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = Strings.SavedDownloads_Error; }
    }

    [RelayCommand]
    private void OpenQueue() => RequestDownloadsPage?.Invoke();

    [RelayCommand]
    private void Cancel(ProviderOperationRow row) => _walftech.Cancel(row.AppId);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RetryDownload(long appId)
    {
        try
        {
            Message = Strings.Common_Loading;
            var state = await _walftech.RetryDownloadAsync(appId, forceOpenLuaPack:
                _packages.Read().FirstOrDefault(p => p.AppId == appId)?.Source == "OpenLuaPack");
            Message = state.Message;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { Message = Strings.SavedDownloads_RetryWaiting; }
        finally { Refresh(); }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task InstallSaved(SavedPackageRow row)
    {
        try
        {
            if (!row.CanInstall) return;
            Message = Strings.Downloads_Status_Installing;
            var result = await _walftech.InstallSavedAsync(row.Id);
            Message = result.Message;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException) { Message = Strings.SavedDownloads_Error; }
        finally { Refresh(); }
    }

    [RelayCommand]
    private async Task RecoverTemporary()
    {
        if (_walftech.HasActiveRequests) { Message = Strings.SavedDownloads_RetryWaiting; return; }
        IsRecovering = true;
        try
        {
            int recovered = await Task.Run(() => _packages.RecoverTemporaryAsync(CancellationToken.None));
            Message = string.Format(Strings.SavedDownloads_Recovered, recovered);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { Message = Strings.SavedDownloads_Error; }
        finally { IsRecovering = false; Refresh(); }
    }
}
