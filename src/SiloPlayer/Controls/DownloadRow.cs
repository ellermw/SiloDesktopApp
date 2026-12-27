using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Controls;

/// <summary>
/// One entry of the Downloads page. Every line has its room whether or not it has text, so a row is one
/// height from its first frame: titles, the status, progress and the buttons change inside it.
/// </summary>
public sealed partial class DownloadRow : UserControl
{
    internal const double RowHeight = 114;
    private readonly TextBlock _title = Line(14, "PrimaryTextBrush");
    private readonly TextBlock _subtitle = Line(12, "SecondaryTextBrush");
    private readonly TextBlock _meta = Line(12, "TertiaryTextBrush");
    private readonly TextBlock _detail = Line(12, "SecondaryTextBrush");
    private readonly TextBlock _statusText = new() { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Border _status;
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, MinHeight = 3, Height = 3, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed };
    private readonly Image _blur = new() { Stretch = Stretch.UniformToFill, FlowDirection = FlowDirection.LeftToRight };
    private readonly Image _art = new() { Stretch = Stretch.UniformToFill, FlowDirection = FlowDirection.LeftToRight };
    private readonly Grid _artLayer = new() { Opacity = 0 };
    private readonly TextBlock _saveText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _save;
    private readonly Button _remove;
    private readonly AdminPosterArtwork _poster;
    private ArtworkBindingOwner? _owner;
    private string? _thumbhash;
    private bool _binding;

    /// <summary>The Save button (or Cancel save) and the Delete button, with the entry's id.</summary>
    internal event Action<string>? SaveRequested;
    internal event Action<string>? RemoveRequested;
    private string _id = "";

    public DownloadRow()
    {
        _title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        _meta.VerticalAlignment = VerticalAlignment.Center;

        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });

        var picture = new Grid();
        picture.Children.Add(new FontIcon { Glyph = "\uE8B2", FontSize = 18, Foreground = Theme("TertiaryTextBrush") });
        picture.Children.Add(_blur);
        _artLayer.Children.Add(_art);
        picture.Children.Add(_artLayer);
        var poster = new Grid { Width = 60, Height = 90 };
        poster.Children.Add(new Border { CornerRadius = new CornerRadius(6), Background = Theme("SurfaceRaisedBrush"), Child = picture });
        grid.Children.Add(poster);

        var info = new Grid { RowSpacing = 2, Height = 90 };
        foreach (var height in new[] { 20d, 18, 24, 22 })
            info.RowDefinitions.Add(new RowDefinition { Height = new GridLength(height) });
        info.Children.Add(_title);
        Grid.SetRow(_subtitle, 1);
        info.Children.Add(_subtitle);

        var meta = new Grid { ColumnSpacing = 8 };
        meta.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        meta.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        // One width for every status, so the line beside it does not move when the status does.
        _status = new Border { MinWidth = 88, CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 2), VerticalAlignment = VerticalAlignment.Center, Child = _statusText };
        meta.Children.Add(_status);
        Grid.SetColumn(_meta, 1);
        meta.Children.Add(_meta);
        Grid.SetRow(meta, 2);
        info.Children.Add(meta);

        var detail = new Grid();
        _detail.VerticalAlignment = VerticalAlignment.Top;
        detail.Children.Add(_detail);
        detail.Children.Add(_progress);
        Grid.SetRow(detail, 3);
        info.Children.Add(detail);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var saveContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        saveContent.Children.Add(new FontIcon { Glyph = "\uE896", FontSize = 14 });
        saveContent.Children.Add(_saveText);
        _save = new Button
        {
            Style = (Style)Application.Current.Resources["SecondaryButtonStyle"],
            Width = 132, Padding = new Thickness(8), CornerRadius = new CornerRadius(6), Content = saveContent,
        };
        _save.Click += (_, _) => SaveRequested?.Invoke(_id);
        _remove = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Width = 36, Height = 36, MinWidth = 36, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 14, Foreground = Theme("ErrorBrush") },
        };
        _remove.Click += (_, _) => RemoveRequested?.Invoke(_id);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(_save);
        actions.Children.Add(_remove);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        Content = new Border
        {
            Height = RowHeight,
            Background = Theme("CardBackgroundBrush"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 12),
            Child = grid,
        };
        IsTabStop = false;

        _poster = new AdminPosterArtwork(poster, "download-poster", () => _owner?.IsCurrent == true,
            CancellationToken.None, 120, ShowArtwork);
    }

    public void Show(string id, string status, bool saving, DownloadRowText text)
    {
        var sameEntry = _id == id;
        _id = id;
        _title.Text = text.Title;
        _subtitle.Text = text.Subtitle;
        _meta.Text = text.Meta;
        _detail.Text = text.Detail;
        _progress.Value = text.Progress ?? 0;
        _progress.Visibility = text.Progress is null ? Visibility.Collapsed : Visibility.Visible;

        _statusText.Text = text.Status;
        var badgeStatus = saving ? "ready" : status;
        var tone = badgeStatus switch
        {
            "ready" => Theme("AccentTextBrush"),
            "completed" => Theme("SuccessLabelBrush"),
            "revoked" => Theme("WarningLabelBrush"),
            "failed" => (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ErrorLabelBrush"],
            _ => Theme("SecondaryTextBrush")
        };
        _statusText.Foreground = tone;
        _status.Background = badgeStatus switch
        {
            "ready" => Theme("AccentTint15Brush"),
            "failed" => (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ErrorTintBrush"],
            _ => tone is SolidColorBrush solid ? new SolidColorBrush(solid.Color) { Opacity = 0.14 } : null
        };

        _save.Visibility = text.CanSave || saving ? Visibility.Visible : Visibility.Collapsed;
        _saveText.Text = saving ? "Cancel save" : "Save to Disk";
        AutomationProperties.SetName(_save, saving ? $"Cancel saving {text.Title}" : $"Save {text.Title} to disk");
        _remove.IsEnabled = !saving;
        AutomationProperties.SetName(_remove, $"{text.RemoveLabel} {text.Title}");
        ToolTipService.SetToolTip(_remove, text.RemoveLabel);

        ShowPoster(sameEntry, text.PosterUrl, text.PosterThumbhash);
    }

    /// <summary>A recycled row drops its picture at once.</summary>
    internal void Clear()
    {
        _id = "";
        ShowPoster(false, null, null);
    }

    private void ShowPoster(bool sameEntry, string? url, string? thumbhash)
    {
        if (!sameEntry || thumbhash != _thumbhash)
        {
            _thumbhash = thumbhash;
            _blur.Source = null;
            if (!string.IsNullOrEmpty(thumbhash)) _ = ShowBlurAsync(thumbhash);
        }
        var client = App.Services.GetService<SiloApiClient>();
        _owner = ArtworkBindingOwner.Capture();
        _binding = true;
        _poster.SetUrl(client?.ResolveServerUrl(url));
        _binding = false;
    }

    private async Task ShowBlurAsync(string thumbhash)
    {
        var picture = ThumbhashBitmaps.TryGet(thumbhash, false, out var cached) ? cached : await ThumbhashBitmaps.GetAsync(thumbhash, false);
        if (_thumbhash == thumbhash) _blur.Source = picture;
    }

    // Artwork already decoded shows with the row; artwork that arrives later fades in over the blur.
    private void ShowArtwork(ImageSource? source)
    {
        _artLayer.OpacityTransition = source != null && !_binding && SystemMotion.AnimationsEnabled
            ? new ScalarTransition { Duration = ArtworkReveal.RevealDuration } : null;
        _art.Source = source;
        _artLayer.Opacity = source == null ? 0 : 1;
    }

    private static TextBlock Line(double size, string brush) => new()
    {
        FontSize = size, Foreground = Theme(brush), TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1, TextReadingOrder = TextReadingOrder.DetectFromContent,
    };

    private static Brush Theme(string key) => (Brush)Application.Current.Resources[key];
}
