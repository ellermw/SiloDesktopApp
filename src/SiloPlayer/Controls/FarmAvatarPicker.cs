using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Converters;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Views.Dialogs;
using Windows.Foundation;

namespace SiloPlayer.Controls;

/// <summary>
/// The preset avatars of both profile editors (official <c>ProfileEditorDialog</c>, #6220): the five farm categories over a grid of
/// round pictures the server serves. The picker only draws what it is told and reports which icon was pressed; the editor holds the
/// selection, because a pending upload and a stored one decide what a press means.
/// </summary>
internal sealed partial class FarmAvatarPicker
{
    /// <summary>The largest picture a tile shows, and the room its selection ring takes around it.</summary>
    private const double Picture = 80, Ring = 4, TileMaximum = Picture + 2 * Ring;
    private static readonly UrlToImageSourceConverter Images = new();

    private readonly SiloApiClient _client;
    private readonly ApiIdentityContext _owner;
    private IReadOnlyList<FarmAvatarCategory> _catalog = FarmAvatars.Categories;
    private CancellationTokenSource? _read;
    private bool _catalogReady, _renewed;
    private string? _language;
    private string? _categoryChoice;
    private readonly TextBlock _title = new() { FontSize = 14, LineHeight = 20, FontWeight = FontWeights.Medium };
    private readonly TextBlock _hint = new() { FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap };
    private readonly WrapPanel _categories = new() { HorizontalSpacing = 8, VerticalSpacing = 8 };
    private readonly Grid _tiles = new() { ColumnSpacing = 4, RowSpacing = 4 };
    private readonly List<Action> _paint = [];
    private FarmAvatarCategory _category;
    private string _selected;
    private bool _pendingUpload;
    private (string CategoryId, FarmAvatar Avatar)? _retained;

    internal StackPanel Root { get; } = new() { Name = "FarmAvatarPicker", Spacing = 12 };
    /// <summary>The icon the editor wants chosen was pressed (again, or for the first time).</summary>
    internal event Action<FarmAvatar>? Pressed;
    internal event Action? CatalogChanged;
    internal FarmAvatar? Find(string id) => Choice(id)?.Avatar;

    private (string CategoryId, FarmAvatar Avatar)? Choice(string id)
    {
        if (id.Length == 0) return null;
        foreach (var group in _catalog)
            if (group.Avatars.FirstOrDefault(candidate => candidate.Id == id) is { } icon) return (group.Id, icon);
        return _retained?.Avatar.Id == id ? _retained : null;
    }

    /// <param name="client">The signed-in server, which serves the pictures.</param>
    /// <param name="selected">The chosen icon id, or "" for none; its category is shown first.</param>
    /// <param name="previous">The administrator's draft may outlive its form.</param>
    internal FarmAvatarPicker(SiloApiClient client, string selected, FarmAvatarPicker? previous = null)
    {
        _client = client;
        _owner = client.CaptureIdentityContext();
        _selected = selected;
        if (previous != null && previous._owner == _owner && FarmAvatars.Find(selected) == null)
            _retained = previous.Choice(selected);
        _category = FarmAvatars.CategoryOf(selected) ?? RetainedCategory() ?? FarmAvatars.Categories[0];
        _title.Foreground = Brush("PrimaryTextBrush");
        _hint.Foreground = Brush("SecondaryTextBrush");
        var heading = new StackPanel { Spacing = 4, Children = { _title, _hint } };
        Root.Children.Add(heading);
        Root.Children.Add(_categories);
        Root.Children.Add(_tiles);
        Root.Loaded += (_, _) => Refresh();
        Root.Unloaded += (_, _) =>
        {
            if (Root.IsLoaded) return;
            _read?.Cancel();
            _read = null;
            _catalogReady = false;
            _language = null;
        };
        Root.SizeChanged += (_, _) => Reflow();
        BuildCategories();
        Refresh();
        AppLocalization.Register(Root, Refresh);
    }

    private void BuildCategories()
    {
        _categories.Children.Clear();
        foreach (var category in _catalog)
        {
            var button = new PillButton { Tag = category.Id, Height = 32, MinHeight = 32, MinWidth = 0, Padding = new(12, 0, 12, 0), FontSize = 14, CornerRadius = new(10) };
            AutomationProperties.SetAutomationId(button, "FarmCategory_" + category.Id);
            button.Click += (_, _) =>
            {
                _categoryChoice = category.Id;
                if (_category.Id == category.Id) return;
                _category = category;
                PaintCategories();
                BuildTiles();
            };
            _categories.Children.Add(button);
        }
    }

    // A profile can already carry a signed picture while discovery is pending. Never substitute
    // a bundled public URL for it, or start a public download before discovery settles.
    internal static string? PreviewUrl(FarmAvatarPicker? picker, string server, string id, FarmAvatar? chosen, string? stored)
    {
        if (chosen?.SignedPath != null) return chosen.Url(server);
        if (id.Length == 0) return stored;
        if (Uri.TryCreate(stored, UriKind.Absolute, out var picture) && FarmAvatars.SignedPresetId(picture, server) == id)
            return stored;
        return picker is { _catalogReady: false } ? null : chosen?.Url(server) ?? stored;
    }

    /// <summary>
    /// The preview circle of both editors, as the web's avatar draws it: the initials stay until the picture has opened, and
    /// stay if it cannot be had.
    /// </summary>
    internal static async void ShowPreview(Ellipse circle, ImageSource? source, UIElement initials, FarmAvatarPicker? picker = null)
    {
        if (!ReferenceEquals((circle.Fill as ImageBrush)?.ImageSource, source))
            circle.Fill = source == null ? null : new ImageBrush { ImageSource = source, Stretch = Stretch.UniformToFill };
        Draw(picture: false);
        if (source == null) return;
        // A chosen file's picture is already open and reports no outcome.
        var catalog = picker?._catalog;
        if (UrlToImageSourceConverter.GetLoadOutcome(source) is { } outcome && !await outcome)
        {
            if (ReferenceEquals((circle.Fill as ImageBrush)?.ImageSource, source)) picker?.RenewIfRejected(source, catalog!);
            return;
        }
        // Another picture may have taken its place meanwhile.
        if (ReferenceEquals((circle.Fill as ImageBrush)?.ImageSource, source)) Draw(picture: true);

        void Draw(bool picture)
        {
            circle.Visibility = picture ? Visibility.Visible : Visibility.Collapsed;
            initials.Visibility = picture ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>Marks the chosen icon ("" for none) and shows the hint only while no upload is shown.</summary>
    internal void Show(string selected, bool hint, bool pendingUpload = false)
    {
        _selected = selected;
        _pendingUpload = pendingUpload;
        _hint.Visibility = hint ? Visibility.Visible : Visibility.Collapsed;
        if (_retained is { } retained && retained.Avatar.Id != selected) SetCatalog(_catalog);
        foreach (var paint in _paint) paint();
    }

    /// <summary>Reads the interface language again.</summary>
    internal void Refresh()
    {
        if (Root.IsLoaded && _language == AppStrings.Language)
        {
            Reflow();
            return;
        }
        _title.Text = AppStrings.Get("web.profiles.editor.presets", fallback: "Preset avatars");
        const string hint = "Select an avatar or leave it blank to show initials.";
        var text = AppStrings.Get("web.profiles.editor.presetsHint", fallback: hint);
        // A catalog imported before official #6220 still describes the generated avatars.
        _hint.Text = text.Contains("DiceBear", StringComparison.Ordinal) ? hint : text;
        AutomationProperties.SetName(_categories, _title.Text);
        if (Root.IsLoaded)
        {
            _language = AppStrings.Language;
            _read?.Cancel();
            _catalogReady = _renewed = false;
            SetCatalog(FarmAvatars.Categories);
            CatalogChanged?.Invoke();
            _ = LoadCatalogAsync(_language);
            return;
        }
        PaintCategories();
        BuildTiles();
    }

    private void RenewIfRejected(ImageSource source, IReadOnlyList<FarmAvatarCategory> catalog)
    {
        // All tiles and the preview settle on the UI thread. Claim the one retry before starting
        // the read, so simultaneous rejections and a rejected replacement cannot start a loop.
        if (!_catalogReady || _renewed || !ReferenceEquals(catalog, _catalog) || !Root.IsLoaded ||
            _language == null || _language != AppStrings.Language || !_client.IsCurrentIdentityContext(_owner) ||
            !UrlToImageSourceConverter.WasPresetRejected(source)) return;
        _renewed = true;
        _ = LoadCatalogAsync(_language, refresh: true);
    }

    private async Task LoadCatalogAsync(string language, bool refresh = false)
    {
        using var read = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _read = read;
        bool current;
        IReadOnlyList<FarmAvatarCategory> catalog;
        try { catalog = await _client.GetAvatarCatalogAsync(_owner, language, read.Token, refresh); }
        catch (Exception error) when (error is ApiException or HttpRequestException or OperationCanceledException
            or System.Text.Json.JsonException or IOException or InvalidOperationException)
        {
            // Older servers with farm avatars do not have the optional catalog.
            catalog = FarmAvatars.Categories;
        }
        finally
        {
            current = _read == read;
            if (current) _read = null;
        }
        if (!current || !Root.IsLoaded || _language != language || !_client.IsCurrentIdentityContext(_owner) ||
            (refresh && ReferenceEquals(catalog, FarmAvatars.Categories))) return;
        _catalogReady = true;
        SetCatalog(catalog);
        CatalogChanged?.Invoke();
    }

    private FarmAvatarCategory? RetainedCategory() => _retained is { } retained
        ? _catalog.FirstOrDefault(group => group.Id == retained.CategoryId) ?? _catalog[0] : null;

    private void SetCatalog(IReadOnlyList<FarmAvatarCategory> catalog)
    {
        // Both the language fallback and the eventual response can interrupt keyboard navigation.
        var focused = Root.IsLoaded ? Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Root.XamlRoot) as Control : null;
        var parent = focused?.Parent as Panel;
        var focusId = parent == _tiles || parent == _categories ? focused?.Tag as string : null;
        var focusState = focused?.FocusState == FocusState.Keyboard ? FocusState.Keyboard : FocusState.Programmatic;

        // Keep only the previously validated choice outside the inventory, never a guessed preset.
        var choice = Choice(_selected);
        _catalog = catalog;
        var selectedGroup = catalog.FirstOrDefault(group => group.Avatars.Any(icon => icon.Id == _selected));
        _retained = selectedGroup == null ? choice : null;
        if (parent == _tiles)
            _categoryChoice = catalog.FirstOrDefault(group => group.Avatars.Any(icon => icon.Id == focusId))?.Id ?? _category.Id;
        _category = catalog.FirstOrDefault(group => group.Id == _categoryChoice)
            ?? selectedGroup ?? RetainedCategory() ?? catalog[0];
        BuildCategories();
        PaintCategories();
        BuildTiles();
        if (focusId != null)
        {
            var buttons = parent!.Children.OfType<Control>();
            var target = buttons.FirstOrDefault(button => Equals(button.Tag, focusId))
                ?? buttons.FirstOrDefault(button => Equals(button.Tag, parent == _tiles ? _selected : _category.Id))
                ?? buttons.First();
            Root.UpdateLayout();
            target.Focus(focusState);
        }
    }

    private void PaintCategories()
    {
        foreach (var button in _categories.Children.OfType<PillButton>())
        {
            var category = _catalog.First(candidate => candidate.Id == (string)button.Tag);
            var chosen = category.Id == _category.Id;
            button.Style = (Style)Application.Current.Resources[chosen ? "AccentButtonStyle" : "OutlineButtonStyle"];
            button.Content = category.Label;
            AutomationProperties.SetName(button, category.Label);
            button.Pressed = chosen;
        }
    }

    private void BuildTiles()
    {
        _paint.Clear();
        _tiles.Children.Clear();
        AutomationProperties.SetName(_tiles, _category.Label);
        foreach (var avatar in _category.Avatars) _tiles.Children.Add(Tile(avatar));
        if (_retained is { } retained && _category == RetainedCategory()) _tiles.Children.Add(Tile(retained.Avatar));
        Reflow(force: true);
    }

    private ToggleButton Tile(FarmAvatar avatar)
    {
        var label = avatar.Label;
        var backdrop = new Ellipse { Margin = new(Ring), Fill = Brush("MutedBrush") };
        // Shown only when the picture cannot be had: the tile then reads like the web's broken image, its label, and still selects.
        var fallback = new TextBlock
        {
            Text = label, FontSize = 11, LineHeight = 14, Margin = new(Ring + 6), MaxLines = 3, Visibility = Visibility.Collapsed,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.WrapWholeWords, TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("PrimaryTextBrush"),
        };
        var source = _catalogReady || avatar.SignedPath != null
            ? Images.Convert(avatar.Url(_owner.BaseUrl)!, typeof(ImageSource), Picture, "") as ImageSource : null;
        var picture = new Ellipse { Margin = new(Ring), Fill = new ImageBrush { ImageSource = source, Stretch = Stretch.UniformToFill } };
        var ring = new Ellipse { Stroke = Brush("AccentMarkBrush"), StrokeThickness = 2 };
        var badge = new Border
        {
            Width = 20, Height = 20, CornerRadius = new(10), Background = Brush("AccentBrush"), Margin = new(0, 0, Ring, Ring),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Child = new FontIcon { Glyph = "", FontSize = 12, Foreground = Brush("AccentForegroundBrush") },
        };
        var face = new SquarePanel(TileMaximum) { Children = { backdrop, fallback, picture, ring, badge } };
        var tile = new ToggleButton
        {
            Tag = avatar.Id, Content = face, Template = TileTemplate.Value, UseSystemFocusVisuals = true, CornerRadius = new(TileMaximum / 2),
            Padding = new(0), MinWidth = 0, MinHeight = 0, BorderThickness = new(0), HorizontalAlignment = HorizontalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(tile, "FarmAvatar_" + avatar.Id);
        AutomationProperties.SetName(tile, label);
        ToolTipService.SetToolTip(tile, label);
        var hovered = false;
        void Paint()
        {
            var chosen = !_pendingUpload && _selected == avatar.Id;
            tile.IsChecked = chosen;
            ring.Opacity = chosen ? 1 : hovered ? 0.5 : 0;
            badge.Visibility = chosen ? Visibility.Visible : Visibility.Collapsed;
        }
        tile.PointerEntered += (_, _) => { hovered = true; Paint(); };
        tile.PointerExited += (_, _) => { hovered = false; Paint(); };
        // A press (pointer, keyboard or a screen reader's Toggle, which raises no Click) flips the button by itself; the editor
        // decides what is chosen, so put that back first. A change that already matches the choice is our own painting.
        void Toggled()
        {
            if (tile.IsChecked == true == (!_pendingUpload && _selected == avatar.Id)) return;
            Paint();
            Pressed?.Invoke(avatar);
        }
        tile.Checked += (_, _) => Toggled();
        tile.Unchecked += (_, _) => Toggled();
        _paint.Add(Paint);
        Paint();
        _ = SettleAsync(source, tile, backdrop, fallback);
        return tile;
    }

    private async Task SettleAsync(ImageSource? source, ToggleButton tile, UIElement backdrop, UIElement fallback)
    {
        var catalog = _catalog;
        var outcome = UrlToImageSourceConverter.GetLoadOutcome(source);
        if (outcome != null && await outcome) backdrop.Visibility = Visibility.Collapsed;
        else
        {
            fallback.Visibility = Visibility.Visible;
            if (source != null && tile.Parent == _tiles) RenewIfRejected(source, catalog);
        }
    }

    /// <summary>Four columns, eight from the official <c>sm</c> width on.</summary>
    private void Reflow() => Reflow(force: false);

    private void Reflow(bool force)
    {
        var columns = (Root.XamlRoot?.Size.Width ?? 1024) >= 640 ? 8 : 4;
        if (!force && _tiles.ColumnDefinitions.Count == columns) return;
        _tiles.ColumnDefinitions.Clear();
        _tiles.RowDefinitions.Clear();
        for (var column = 0; column < columns; column++) _tiles.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (var row = 0; row * columns < _tiles.Children.Count; row++) _tiles.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (var index = 0; index < _tiles.Children.Count; index++)
        {
            Grid.SetColumn((FrameworkElement)_tiles.Children[index], index % columns);
            Grid.SetRow((FrameworkElement)_tiles.Children[index], index / columns);
        }
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    // Only the tile's own drawing: the stock ToggleButton paints a filled rectangle behind a checked one.
    private static readonly Lazy<ControlTemplate> TileTemplate = new(() => (ControlTemplate)XamlReader.Load("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="ToggleButton">
          <Grid Background="Transparent" CornerRadius="{TemplateBinding CornerRadius}">
            <ContentPresenter Content="{TemplateBinding Content}" />
          </Grid>
        </ControlTemplate>
        """));

    /// <summary>A square as wide as its column, up to <paramref name="maximum"/>.</summary>
    private sealed partial class SquarePanel(double maximum) : Panel
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            var side = Math.Min(maximum, availableSize.Width);
            foreach (var child in Children) child.Measure(new Size(side, side));
            return new Size(side, side);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var side = Math.Min(maximum, Math.Min(finalSize.Width, finalSize.Height));
            var square = new Rect((finalSize.Width - side) / 2, (finalSize.Height - side) / 2, side, side);
            foreach (var child in Children) child.Arrange(square);
            return finalSize;
        }
    }
}
