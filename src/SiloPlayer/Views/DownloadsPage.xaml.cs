using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Downloads;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

public sealed partial class DownloadsPage : Page
{
    // The server refreshes preparation values at most this often (docs/downloads-api.md section 5).
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    public DownloadsViewModel ViewModel { get; }
    private bool _viewUpdateQueued;
    private sealed class ActiveSave(DownloadsPage page, CancellationTokenSource cancellation, ApiRequestContext authority)
    {
        public DownloadsPage Page { get; set; } = page;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public ApiRequestContext Authority { get; } = authority;
    }
    private readonly Dictionary<string, ActiveSave> _activeSaves = [];
    private Frame? _host;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _poll;
    private CancellationTokenSource? _shown;
    private EventChannelClient? _events;
    private IDisposable? _eventSubscription;

    public DownloadsPage()
    {
        ViewModel = App.Services.GetRequiredService<DownloadsViewModel>();
        this.InitializeComponent();
        SiloPlayer.Services.AppLocalization.Register(this, () => { ViewModel.RefreshLocalization(); ShowRows(); });
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;

        DownloadsList.ItemsSource = ViewModel.Downloads;
        ViewModel.Downloads.CollectionChanged += (_, _) => QueueViewUpdate();
        ViewModel.PropertyChanged += (_, _) => QueueViewUpdate();
        ViewModel.EntryChanged += entry => { ShowRow(entry); QueueViewUpdate(); };
        _poll = DispatcherQueue.CreateTimer();
        _poll.Interval = PollInterval;
        _poll.IsRepeating = false;
        _poll.Tick += async (_, _) => await RefreshAsync(page: false);
        Unloaded += Page_Unloaded;
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        // Content that is moved gets Unloaded after Loaded; it has not left.
        if (IsLoaded) return;
        // Reconnect catch-up remounts this page. Keep the transfer and its Cancel button together.
        foreach (var (id, save) in _activeSaves.ToArray())
        {
            if (_host?.Content is DownloadsPage next && next != this && next.ViewModel.SaveAuthority == save.Authority
                && next._activeSaves.TryAdd(id, save))
            {
                _activeSaves.Remove(id);
                save.Page = next;
                next.ShowRows();
            }
            else save.Cancellation.Cancel();
        }
        _host = null;
        _poll.Stop();
        _shown?.Cancel();
        _shown = null;
        if (_events != null) _events.EventReceived -= OnServerEvent;
        _eventSubscription?.Dispose();
        _events = null;
        _eventSubscription = null;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_shown != null) return;
        _host = Frame;
        _shown = new CancellationTokenSource();
        _events = App.Services.GetService<EventChannelClient>();
        if (_events != null)
        {
            _events.EventReceived += OnServerEvent;
            _eventSubscription = _events.Subscribe("user_state");
        }
        QueueViewUpdate();
        await RefreshAsync(page: true);
    }

    // The server says a prepared file became ready or failed; the registry holds the rest.
    private void OnServerEvent(string channel, string eventName, System.Text.Json.JsonElement data)
    {
        if (channel != "user_state" || eventName != "download") return;
        DispatcherQueue.TryEnqueue(async () => await RefreshAsync(page: false));
    }

    private async Task RefreshAsync(bool page)
    {
        if (_shown is not { } shown) return;
        _poll.Stop();
        await ViewModel.RefreshAsync(page, shown.Token);
        if (!ReferenceEquals(_shown, shown)) return;
        if (page && ViewModel.Downloads.Count > 0 && ViewModel.ErrorMessage is { } error)
            App.Services.GetService<Services.ToastService>()?.Error(error);
        UpdateView();
    }

    private void QueueViewUpdate()
    {
        if (_viewUpdateQueued) return;
        _viewUpdateQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _viewUpdateQueued = false;
            UpdateView();
        });
    }

    private void UpdateView()
    {
        var count = ViewModel.Downloads.Count;
        var loading = ViewModel.IsLoading;
        var error = count == 0 && !loading ? ViewModel.ErrorMessage : null;

        Placeholders.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = error ?? "";
        ErrorText.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Visibility = count == 0 && !loading && error == null && ViewModel.HasLoaded
            ? Visibility.Visible : Visibility.Collapsed;

        CountPanel.Opacity = count > 0 ? 1 : 0;
        if (count > 0)
        {
            MediaItemCardActions.BindText(ItemCountText, "Text", element => element.Text = count.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture));
            ItemCountLabel.Text = count == 1 ? "file" : "files";
        }

        // Idle pages get one retry for a failed catalog read, not a permanent poll.
        if (_shown != null && (ViewModel.HasPreparing || ViewModel.NeedsTitleRetry))
        {
            if (!_poll.IsRunning) _poll.Start();
        }
        else _poll.Stop();
    }

    private void DownloadsList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not DownloadRow row) return;
        if (args.InRecycleQueue)
        {
            row.Clear();
            return;
        }
        if (args.Item is Download entry) Show(row, args.ItemContainer, entry);
        args.Handled = true;
    }

    private void ShowRows()
    {
        foreach (var entry in ViewModel.Downloads) ShowRow(entry);
    }

    private void ShowRow(Download entry)
    {
        if (DownloadsList.ContainerFromItem(entry) is ListViewItem { ContentTemplateRoot: DownloadRow row } container)
            Show(row, container, entry);
    }

    private void Show(DownloadRow row, DependencyObject container, Download entry)
    {
        var titles = ViewModel.TitlesFor(entry);
        var saving = _activeSaves.ContainsKey(entry.Id);
        var text = DownloadPresentation.Row(entry, titles.Card, titles.Series, titles.Read, saving, FormatDate);
        row.SaveRequested -= SaveRequested;
        row.SaveRequested += SaveRequested;
        row.RemoveRequested -= RemoveRequested;
        row.RemoveRequested += RemoveRequested;
        row.Show(entry.Id, entry.Status, saving, text);
        AutomationProperties.SetName(container, string.Join(", ", new[] { text.Title, text.Subtitle, text.Status, text.Detail }.Where(part => part.Length > 0)));
    }

    private async void SaveRequested(string downloadId)
    {
        if (_activeSaves.TryGetValue(downloadId, out var activeSave))
        {
            activeSave.Cancellation.Cancel();
            return;
        }

        var dl = ViewModel.Downloads.FirstOrDefault(d => d.Id == downloadId);
        if (dl == null || !ViewModel.IsCurrentOwner) return;

        using var cancellation = new CancellationTokenSource();
        var save = new ActiveSave(this, cancellation, ViewModel.SaveAuthority);
        _activeSaves.Add(downloadId, save);
        ShowRow(dl);
        ViewModel.ErrorMessage = null;
        var toast = App.Services.GetRequiredService<Services.ToastService>();
        var apiClient = App.Services.GetRequiredService<SiloApiClient>();
        var viewer = apiClient.CaptureIdentityContext();
        Task? completion = null;
        string? selectedPath = null;
        void EnsureCurrentContext()
        {
            if (ViewModel.SaveAuthority != save.Authority) cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        }

        try
        {
            var downloadPath = DownloadsApi.GetDownloadFilePath(downloadId);
            var httpClient = App.Services.GetRequiredService<HttpClient>();
            string suggestedName;
            long? contentLength;
            // Probe the delivered file without holding a GET open during the picker.
            using var metadataRequest = apiClient.CreateAuthenticatedRequest(HttpMethod.Head, downloadPath);
            EnsureCurrentContext();
            using (var metadata = await httpClient.SendAsync(metadataRequest,
                HttpCompletionOption.ResponseHeadersRead, cancellation.Token))
            {
                EnsureCurrentContext();
                DownloadFileTransfer.EnsureSuccessfulResponse(metadata);
                suggestedName = DownloadFileTransfer.GetSuggestedFileName(metadata.Content.Headers);
                contentLength = metadata.Content.Headers.ContentLength;
            }
            EnsureCurrentContext();
            var picker = CreateDownloadPicker(suggestedName);

            // Initialize the picker with the window handle (required for WinUI 3)
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance!);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSaveFileAsync();
            if (file == null) return; // User cancelled
            selectedPath = file.Path;
            EnsureCurrentContext();

            // The bytes about to be read are this revision's; a finished entry already has its file.
            var revision = dl.Revision;

            // Download the file from the server
            using var request = apiClient.CreateAuthenticatedRequest(HttpMethod.Get, downloadPath);
            EnsureCurrentContext();
            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
            EnsureCurrentContext();
            var reporting = ViewModel.ReportStartedAsync(dl, revision, viewer, response);
            await DownloadFileTransfer.SaveAsync(response, file.Path, cancellation.Token, EnsureCurrentContext, contentLength);
            completion = ViewModel.ReportStatusAsync(dl, "completed", revision, viewer, after: reporting);
            toast.Success("Download saved to disk.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            toast.Info("Save canceled. No completed download was saved."
                + DownloadFileTransfer.GetEmptyDestinationNotice(selectedPath));
        }
        catch (DownloadCleanupException ex) when (ex.WasCanceled)
        {
            toast.Warning($"Save canceled. Remove the incomplete file: {ex.PartialPath}"
                + DownloadFileTransfer.GetEmptyDestinationNotice(selectedPath));
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            if (!cancellation.IsCancellationRequested && ViewModel.SaveAuthority == save.Authority)
                await save.Page.ResolveConflictAsync(downloadId, DownloadFileTransfer.GetEmptyDestinationNotice(selectedPath), save.Authority, cancellation.Token);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = DownloadFileTransfer.GetSaveErrorMessage(ex)
                + DownloadFileTransfer.GetEmptyDestinationNotice(selectedPath);
            toast.Error(ViewModel.ErrorMessage);
        }
        finally
        {
            save.Page._activeSaves.Remove(downloadId);
            if (save.Page == this) ShowRow(dl);
            else save.Page.ShowRows();
            save.Page.QueueViewUpdate();
        }

        // Status delivery is not part of the cancellable file transfer.
        if (completion != null) await completion;
        if (save.Page != this && save.Page.ViewModel.SaveAuthority == save.Authority)
            await save.Page.RefreshAsync(page: false);
    }

    // The file route refuses with 409 when the server cleaned up its prepared copy, and when the entry
    // can no longer be served. A HEAD answer has no body, so asking to prepare tells them apart.
    private async Task ResolveConflictAsync(string downloadId, string notice, ApiRequestContext authority, CancellationToken ct)
    {
        var result = await ViewModel.ResolveConflictAsync(downloadId, ct);
        if (ct.IsCancellationRequested || ViewModel.SaveAuthority != authority) return;
        var toast = App.Services.GetRequiredService<Services.ToastService>();
        if (result.Error) toast.Error(result.Message + notice);
        else toast.Info(result.Message + notice);
    }

    private static Windows.Storage.Pickers.FileSavePicker CreateDownloadPicker(string suggestedName)
    {
        var suggestion = DownloadFileTransfer.GetSaveFileSuggestion(suggestedName, "download");
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = suggestion.FileName };
        picker.FileTypeChoices.Add("Media File", [suggestion.Extension]);
        return picker;
    }

    private async void RemoveRequested(string downloadId)
    {
        await ViewModel.DeleteDownloadAsync(downloadId, CancellationToken.None);
        if (ViewModel.ErrorMessage is { } error)
            App.Services.GetRequiredService<Services.ToastService>().Error(error);
    }

    private static string FormatDate(string value)
    {
        // A calendar date (an episode's air date) has no time zone to move it.
        if (value.Length == 10) return DateTimeDisplay.EpisodeAirDate("air_date", value) ?? value;
        return DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var instant)
            ? DateTimeDisplay.FormatDate(instant.ToLocalTime(), medium: true) : value;
    }
}
