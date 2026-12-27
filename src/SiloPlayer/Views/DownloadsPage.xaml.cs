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
    private readonly Dictionary<string, CancellationTokenSource> _activeSaves = [];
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
        foreach (var cancellation in _activeSaves.Values) cancellation.Cancel();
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

        // Only a preparing entry changes on its own, and only a page on screen needs to know.
        if (_shown != null && ViewModel.HasPreparing)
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
            activeSave.Cancel();
            return;
        }

        var dl = ViewModel.Downloads.FirstOrDefault(d => d.Id == downloadId);
        if (dl == null) return;

        using var cancellation = new CancellationTokenSource();
        _activeSaves.Add(downloadId, cancellation);
        ShowRow(dl);
        ViewModel.ErrorMessage = null;
        var toast = App.Services.GetRequiredService<Services.ToastService>();
        var apiClient = App.Services.GetRequiredService<SiloApiClient>();
        var context = apiClient.CaptureContext();
        var viewer = apiClient.CaptureIdentityContext();
        var reporting = Task.CompletedTask;
        string? selectedPath = null;
        void EnsureCurrentContext()
        {
            if (!apiClient.IsCurrentContext(context)) cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        }

        try
        {
            var downloadPath = DownloadsApi.GetDownloadFilePath(downloadId);
            var httpClient = App.Services.GetRequiredService<HttpClient>();
            string suggestedName;
            long? contentLength;
            // Probe the delivered file without holding a GET open during the picker.
            using (var metadataRequest = apiClient.CreateAuthenticatedRequest(HttpMethod.Head, downloadPath))
            using (var metadata = await httpClient.SendAsync(metadataRequest,
                HttpCompletionOption.ResponseHeadersRead, cancellation.Token))
            {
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
            if (dl.Status != "completed") reporting = ViewModel.ReportStatusAsync(dl, "downloading", revision, viewer);

            // Download the file from the server
            using var request = apiClient.CreateAuthenticatedRequest(HttpMethod.Get, downloadPath);
            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
            EnsureCurrentContext();
            await DownloadFileTransfer.SaveAsync(response, file.Path, cancellation.Token, EnsureCurrentContext, contentLength);
            toast.Success("Download saved to disk.");
            await reporting;
            await ViewModel.ReportStatusAsync(dl, "completed", revision, viewer);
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
            await ResolveConflictAsync(downloadId, DownloadFileTransfer.GetEmptyDestinationNotice(selectedPath), viewer, cancellation.Token);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = DownloadFileTransfer.GetSaveErrorMessage(ex)
                + DownloadFileTransfer.GetEmptyDestinationNotice(selectedPath);
            toast.Error(ViewModel.ErrorMessage);
        }
        finally
        {
            _activeSaves.Remove(downloadId);
            ShowRow(dl);
            QueueViewUpdate();
        }
    }

    // The file route refuses with 409 when the server cleaned up its prepared copy, and when the entry
    // can no longer be served. A HEAD answer has no body, so asking to prepare tells them apart.
    private async Task ResolveConflictAsync(string downloadId, string notice, ApiIdentityContext viewer, CancellationToken ct)
    {
        var toast = App.Services.GetRequiredService<Services.ToastService>();
        if (ViewModel.CanPrepareAgain)
        {
            try
            {
                var entry = await ViewModel.PrepareAgainAsync(downloadId, ct);
                if (entry.Status == "preparing")
                {
                    toast.Info("The server removed its prepared copy and is preparing the file again. Save it when it is ready." + notice);
                    await RefreshAsync(page: false);
                    return;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (ApiException ex) when (ex.StatusCode == 429)
            {
                toast.Error(DownloadFileTransfer.LimitMessage + notice);
                return;
            }
            catch (ApiException ex) when (ex.StatusCode == 501)
            {
                toast.Error("The server can no longer prepare this quality. Remove the download and request it again." + notice);
                return;
            }
            catch (Exception) { /* Refused like the file itself. */ }
        }
        if (!App.Services.GetRequiredService<SiloApiClient>().IsCurrentIdentityContext(viewer)) return;
        toast.Error("This download can no longer be saved. It was revoked or is no longer available." + notice);
        await RefreshAsync(page: false);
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
        await ViewModel.DeleteDownloadCommand.ExecuteAsync(downloadId);
        if (ViewModel.ErrorMessage is { } error)
            App.Services.GetRequiredService<Services.ToastService>().Error(error);
    }

    private static string FormatDate(string value)
    {
        // A calendar date (an episode's air date) has no time zone to move it.
        if (value.Length == 10 && DateOnly.TryParseExact(value, "yyyy-MM-dd", out var day))
            return DateTimeDisplay.FormatDate(new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0))), medium: true);
        return DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var instant)
            ? DateTimeDisplay.FormatDate(instant.ToLocalTime(), medium: true) : value;
    }
}
