using SiloPlayer.Controls;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Downloads;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

public sealed partial class DownloadsPage : Page
{
    public DownloadsViewModel ViewModel { get; }
    private bool _downloadBuildQueued;
    private readonly Dictionary<string, CancellationTokenSource> _activeSaves = [];

    public DownloadsPage()
    {
        ViewModel = App.Services.GetRequiredService<DownloadsViewModel>();
        this.InitializeComponent();
        SiloPlayer.Services.AppLocalization.Register(this, ViewModel.RefreshLocalization);
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;

        ViewModel.Downloads.CollectionChanged += (_, _) => QueueDownloadBuild();
        Unloaded += (_, _) =>
        {
            foreach (var cancellation in _activeSaves.Values) cancellation.Cancel();
        };
    }

    private void QueueDownloadBuild()
    {
        if (_downloadBuildQueued) return;
        _downloadBuildQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _downloadBuildQueued = false;
            BuildDownloadRows();
            UpdateCounts();
        });
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.LoadDownloadsCommand.ExecuteAsync(null);
        QueueDownloadBuild();
    }

    private void UpdateCounts()
    {
        int count = ViewModel.Downloads.Count;
        bool hasItems = count > 0 && !ViewModel.IsLoading;

        EmptyState.Visibility = count == 0 && !ViewModel.IsLoading
            ? Visibility.Visible : Visibility.Collapsed;

        CountPanel.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;

        if (hasItems)
        {
            MediaItemCardActions.BindText(ItemCountText, "Text", element => element.Text = count.ToString(SiloPlayer.Core.Localization.AppStrings.FormatCulture));
            ItemCountLabel.Text = count == 1 ? "file" : "files";
        }
    }

    private void BuildDownloadRows()
    {
        DownloadsList.Children.Clear();

        foreach (var dl in ViewModel.Downloads)
        {
            var row = CreateDownloadRow(dl);
            DownloadsList.Children.Add(row);
        }
    }

    private Border CreateDownloadRow(Download dl)
    {
        // Outer card
        var card = new Border
        {
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundBrush"],
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 12),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });

        // File icon
        var fileIcon = new FontIcon
        {
            Glyph = "\uE8A5", // Document
            FontSize = 20,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        Grid.SetColumn(fileIcon, 0);
        grid.Children.Add(fileIcon);

        // Info column
        var infoPanel = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };

        // File name
        infoPanel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(dl.EpisodeId) ? dl.ContentId : dl.EpisodeId,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });

        // Status + size + date row
        var metaPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        // Status badge
        var statusColor = dl.Status switch
        {
            "ready" => (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextBrush"],
            "pending" or "processing" => (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"],
            // Official: text-destructive-label on bg-destructive/10 (the plain red is under 4.5:1 on its own tint).
            "failed" => (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ErrorLabelBrush"],
            _ => (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SecondaryTextBrush"]
        };

        var statusBadge = new Border
        {
            Background = dl.Status switch
            {
                "ready" => (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTint15Brush"],
                "failed" => (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ErrorTintBrush"],
                _ when statusColor is Microsoft.UI.Xaml.Media.SolidColorBrush solid => new Microsoft.UI.Xaml.Media.SolidColorBrush(solid.Color) { Opacity = 0.15 },
                _ => statusColor,
            },
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Child = new TextBlock
            {
                Text = dl.Status.ToUpperInvariant(),
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = statusColor
            }
        };
        metaPanel.Children.Add(statusBadge);

        // File size
        if (dl.FileSize > 0)
        {
            metaPanel.Children.Add(new TextBlock
            {
                Text = FormatFileSize(dl.FileSize),
                FontSize = 12,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TertiaryTextBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        metaPanel.Children.Add(new TextBlock
        {
            Text = $"{FormatDownloadQuality(dl.EffectiveQuality)} · {FormatDeliveryFormat(dl.DeliveryFormat)}",
            FontSize = 12,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TertiaryTextBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        });

        // Date
        if (!string.IsNullOrEmpty(dl.CreatedAt))
        {
            metaPanel.Children.Add(new TextBlock
            {
                Text = FormatDate(dl.CreatedAt),
                FontSize = 12,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TertiaryTextBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        infoPanel.Children.Add(metaPanel);
        if (dl.FileSize > 0 && dl.BytesSent > 0 && dl.BytesSent < dl.FileSize)
            infoPanel.Children.Add(new ProgressBar { Minimum = 0, Maximum = dl.FileSize, Value = dl.BytesSent, Height = 3 });
        Grid.SetColumn(infoPanel, 1);
        grid.Children.Add(infoPanel);

        // Actions
        var actionsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };

        // Save to Disk button (only for ready downloads)
        if (dl.Status == "ready")
        {
            var saveButton = new Button
            {
                Style = (Style)Application.Current.Resources["SecondaryButtonStyle"],
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(6),
                Tag = dl.Id
            };
            var saveContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            saveContent.Children.Add(new FontIcon
            {
                Glyph = "\uE896", // Save
                FontSize = 14,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PrimaryTextBrush"]
            });
            saveContent.Children.Add(new TextBlock { Text = "Save to Disk", VerticalAlignment = VerticalAlignment.Center });
            saveButton.Content = _activeSaves.ContainsKey(dl.Id) ? "Cancel save" : saveContent;
            saveButton.Click += SaveButton_Click;
            actionsPanel.Children.Add(saveButton);
        }

        // Delete button
        var deleteButton = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(8, 8, 8, 8),
            CornerRadius = new CornerRadius(6),
            Tag = dl.Id,
            IsEnabled = !_activeSaves.ContainsKey(dl.Id),
            Content = new FontIcon
            {
                Glyph = "\uE74D", // Delete
                FontSize = 14,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ErrorBrush"]
            }
        };
        deleteButton.Click += DeleteButton_Click;
        actionsPanel.Children.Add(deleteButton);

        Grid.SetColumn(actionsPanel, 2);
        grid.Children.Add(actionsPanel);

        card.Child = grid;
        return card;
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string downloadId) return;
        if (_activeSaves.TryGetValue(downloadId, out var activeSave))
        {
            activeSave.Cancel();
            return;
        }

        var dl = ViewModel.Downloads.FirstOrDefault(d => d.Id == downloadId);
        if (dl == null) return;

        using var cancellation = new CancellationTokenSource();
        _activeSaves.Add(downloadId, cancellation);
        QueueDownloadBuild();
        ViewModel.ErrorMessage = null;
        var toast = App.Services.GetRequiredService<Services.ToastService>();
        var apiClient = App.Services.GetRequiredService<SiloApiClient>();
        var context = apiClient.CaptureContext();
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

            // Download the file from the server
            using var request = apiClient.CreateAuthenticatedRequest(HttpMethod.Get, downloadPath);
            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
            EnsureCurrentContext();
            await DownloadFileTransfer.SaveAsync(response, file.Path, cancellation.Token, EnsureCurrentContext, contentLength);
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
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = DownloadFileTransfer.GetSaveErrorMessage(ex)
                + DownloadFileTransfer.GetEmptyDestinationNotice(selectedPath);
            toast.Error(ViewModel.ErrorMessage);
        }
        finally
        {
            _activeSaves.Remove(downloadId);
            QueueDownloadBuild();
        }
    }

    private static Windows.Storage.Pickers.FileSavePicker CreateDownloadPicker(string suggestedName)
    {
        var suggestion = DownloadFileTransfer.GetSaveFileSuggestion(suggestedName, "download");
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = suggestion.FileName };
        picker.FileTypeChoices.Add("Media File", [suggestion.Extension]);
        return picker;
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string downloadId)
        {
            await ViewModel.DeleteDownloadCommand.ExecuteAsync(downloadId);
            if (ViewModel.ErrorMessage is { } error)
                App.Services.GetRequiredService<Services.ToastService>().Error(error);
        }
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes >= 1_073_741_824) return $"{bytes / 1_073_741_824.0:F1} GB";
        if (bytes >= 1_048_576) return $"{bytes / 1_048_576.0:F1} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    private static string FormatDate(string dateStr)
    {
        if (DateTime.TryParse(dateStr, out var dt))
            return DateTimeDisplay.FormatDate(new DateTimeOffset(dt), medium: true);
        return dateStr;
    }

    private static string FormatDownloadQuality(string value)
        => string.IsNullOrWhiteSpace(value) || value == "original"
            ? "Original"
            : value.EndsWith("mbps", StringComparison.OrdinalIgnoreCase)
                ? value[..^4] + " Mbps"
                : value;

    private static string FormatDeliveryFormat(string value)
        => string.IsNullOrWhiteSpace(value)
            ? "Original"
            : char.ToUpperInvariant(value[0]) + value[1..];
}
