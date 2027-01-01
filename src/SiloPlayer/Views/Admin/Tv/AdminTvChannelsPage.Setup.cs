using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The ways to add channels, and what stands in place of an empty lineup (WebUI <c>useChannelSetup.tsx</c>, <c>SetupChoices.tsx</c>,
/// <c>NewChannelDialog.tsx</c>). Without a separate editor, the page can build a virtual channel by genre.
/// </summary>
public sealed partial class AdminTvChannelsPage
{
    private const string NewChannel = "/admin/live/channels/new", ImportSource = "/admin/live/sources?add=tuner";
    /// <summary>From this width the two choices of an empty lineup stand beside each other.</summary>
    private const double TwoChoicesFrom = 672;

    private enum SetupStep { None, Choose, Preset, Create }

    private static readonly (string Preset, string Icon)[] FromLibrary =
        [("series", "tv"), ("genre", "tag"), ("decade", "calendar-range"), ("person", "user"), ("studio", "building-2"), ("library", "shuffle")];
    private static readonly (string Preset, string Icon)[] FromCollections = [("collection", "layers"), ("list", "list-video")];

    private readonly StackPanel _empty = new() { Padding = new(4, 32, 4, 32), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Grid _emptyChoices = new() { ColumnSpacing = 12, RowSpacing = 12, MaxWidth = 768, Margin = new(0, 24, 0, 0) };
    private SetupStep _setup;
    private string? _emptyKey;
    private bool _emptyWide = true;

    /// <summary>The templates say what a channel starts with. A new channel's page takes that only with the section for what it plays: until it is there, the genre question makes the channel.</summary>
    private bool CanBuild => CanOpen(NewChannel) && App.Services.GetService<IAdminTvScheduleSectionFactory>() != null;
    private bool CanImport => _controller?.HasLivePart == true && CanOpen("/admin/live/sources") && CanOpen(ImportSource);
    private static IAdminTvGenreChannels? Genres => App.Services.GetService<IAdminTvGenreChannels>();

    private void BuildEmpty()
    {
        var mark = AdminTvChannelsUi.Decorative(AdminTvChannelsUi.Icon("tv", 32, AdminTvChannelsUi.Muted));
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.Children.Add(mark);
        var title = AdminTvChannelsUi.Named(AdminTvChannelsUi.Text(Text.T("setup.empty"), 18), "TvChannelsEmpty");
        title.FontWeight = FontWeights.SemiBold;
        title.LineHeight = 28;
        title.Margin = new(0, 12, 0, 0);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        var help = AdminTvChannelsUi.Text(Text.T("setup.emptyHelp"), muted: true);
        help.MaxWidth = 448;
        help.Margin = new(0, 4, 0, 0);
        foreach (var text in new[] { title, help })
        {
            text.TextAlignment = TextAlignment.Center;
            text.HorizontalAlignment = HorizontalAlignment.Center;
            _empty.Children.Add(text);
        }
        _empty.Children.Add(_emptyChoices);
    }

    private void DrawEmpty()
    {
        var key = CanBuild + "\n" + CanImport + "\n" + _emptyWide;
        if (_emptyKey == key) return;
        _emptyKey = key;
        _emptyChoices.Children.Clear();
        _emptyChoices.ColumnDefinitions.Clear();
        _emptyChoices.RowDefinitions.Clear();
        var choices = SetupChoices("TvChannelsEmpty");
        for (var at = 0; at < choices.Count; at++)
        {
            if (_emptyWide) { _emptyChoices.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); Grid.SetColumn(choices[at], at); }
            else { _emptyChoices.RowDefinitions.Add(new() { Height = GridLength.Auto }); Grid.SetRow(choices[at], at); }
            _emptyChoices.Children.Add(choices[at]);
        }
        if (_emptyWide && choices.Count == 1) _emptyChoices.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
    }

    private void LayOutEmpty(double width)
    {
        if (width >= TwoChoicesFrom == _emptyWide) return;
        _emptyWide = !_emptyWide;
        if (_empty.Visibility == Visibility.Visible) DrawEmpty();
    }

    private void AskSetup(SetupStep step)
    {
        if (!_active) return;
        _setup = step;
        HoldNews();
        OnChanged(AdminTvListChange.Dialogs);
    }

    private void CloseSetup() => _setup = SetupStep.None;

    private List<Button> SetupChoices(string id)
    {
        var choices = new List<Button>();
        choices.Add(Choice("setup.build", "library-big", 0x93C5FD, 0x60A5FA, id + "Build", () => AskSetup(CanBuild ? SetupStep.Preset : SetupStep.Create)));
        if (CanImport) choices.Add(Choice("setup.import", "radio-tower", 0x6EE7B7, 0x34D399, id + "Import", () => LeaveFor(ImportSource)));
        return choices;

        static Button Choice(string key, string icon, uint ink, uint ground, string id, Action press)
        {
            static Windows.UI.Color Rgb(uint value) => Windows.UI.Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
            var row = new Grid { ColumnSpacing = 12 };
            foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) row.ColumnDefinitions.Add(new() { Width = width });
            row.Children.Add(IconSquare(icon, 40, 20, AdminTvChannelsUi.RadiusXl, Ui.Solid(Rgb(ink)), Ui.Solid(Rgb(ground), .15)));
            var help = AdminTvChannelsUi.Text(Text.T(key + "Help"), 12, muted: true);
            help.LineHeight = 19.5;
            var title = AdminTvChannelsUi.Text(Text.T(key));
            title.FontWeight = FontWeights.SemiBold;
            var texts = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { title, help } };
            Grid.SetColumn(texts, 1);
            row.Children.Add(texts);
            var arrow = AdminTvChannelsUi.Icon("chevron-right", 16, AdminTvChannelsUi.Muted);
            Grid.SetColumn(arrow, 2);
            row.Children.Add(arrow);
            return Card(row, id, title.Text, help.Text, press, 16);
        }
    }

    private static Border IconSquare(string icon, double size, double iconSize, double radius, Microsoft.UI.Xaml.Media.Brush ink, Microsoft.UI.Xaml.Media.Brush ground)
    {
        var mark = AdminTvChannelsUi.Icon(icon, iconSize, ink);
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        return AdminTvChannelsUi.Decorative(new Border { Child = mark, Width = size, Height = size, CornerRadius = new(radius), Background = ground, VerticalAlignment = VerticalAlignment.Center });
    }

    /// <summary>A card that is one button.</summary>
    private static Button Card(FrameworkElement content, string id, string name, string help, Action press, double padding)
    {
        var card = new Button { Style = (Style)Application.Current.Resources["OutlineButtonStyle"], Content = content };
        card.MinHeight = 0;
        card.Padding = new(padding);
        card.CornerRadius = new(AdminTvChannelsUi.Radius2Xl);
        card.FontWeight = FontWeights.Normal;
        card.HorizontalAlignment = HorizontalAlignment.Stretch;
        card.VerticalAlignment = VerticalAlignment.Stretch;
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetHelpText(card, help);
        card.Click += (_, _) => press();
        return AdminTvChannelsUi.Named(card, id, name);
    }

    /// <summary>Goes on to another page once the dialog is gone.</summary>
    private void LeaveFor(string href)
    {
        CloseSetup();
        CloseDialog();
        DispatcherQueue.TryEnqueue(() => Open(href));
    }

    private async Task MakeGenresAsync()
    {
        CloseSetup();
        CloseDialog();
        // Two dialogs cannot be open at once: the one before has to be gone.
        await _dialogGone;
        if (!_active || _controller is not { Owner: { IsCurrent: true } owner } controller || Genres is not { } genres) return;
        if (await genres.ShowAsync(this, owner) is { } warnings && _active && ReferenceEquals(controller, _controller)
            && owner.IsCurrent && ReferenceEquals(owner, controller.Owner)) controller.ChannelsMade(warnings);
    }

    // --- How would you like to add channels? ---------------------------------------------------

    private OpenDialog SetupDialog()
    {
        var content = new StackPanel { Spacing = 12 };
        var choices = SetupChoices("TvChannelsSetup");
        foreach (var choice in choices) content.Children.Add(choice);
        if (Genres != null)
        {
            var genre = AdminTvChannelsUi.Action(Text.T("builder.bulk.title"), "TvChannelsSetupGenres", "layout-grid", "GhostButtonStyle", 36);
            genre.HorizontalAlignment = HorizontalAlignment.Left;
            genre.Click += (_, _) => _ = MakeGenresAsync();
            content.Children.Add(genre);
        }
        var cancel = CancelButton("TvChannelsSetupCancel", () => AskSetup(SetupStep.None));
        content.Children.Add(Footer(null, cancel));
        var dialog = NewDialog(Text.T("setup.choice"), content, 512, "TvChannelsSetupDialog");
        dialog.Opened += (_, _) => (choices.FirstOrDefault() ?? cancel).Focus(FocusState.Programmatic);
        return new() { Question = Question.Setup, Dialog = dialog, Follow = () => { }, Refuse = () => { CloseSetup(); return true; } };
    }

    // --- New virtual channel --------------------------------------------------------------------

    private OpenDialog CreateDialog(AdminTvChannelsController controller)
    {
        var name = SearchInput(Text.T("collections.field.name"), "TvChannelsCreateName");
        var genre = SearchInput(Text.T("builder.preset.genre"), "TvChannelsCreateGenre");
        var problem = Problem("TvChannelsCreateError");
        var cancel = CancelButton("TvChannelsCreateCancel", () => AskSetup(SetupStep.None));
        var submit = AdminTvChannelsUi.Action(Text.T("setup.create"), "TvChannelsCreateSubmit", style: "AccentButtonStyle", height: 36);
        Button? blank = null;
        if (CanOpen(NewChannel))
        {
            blank = AdminTvChannelsUi.Action(Text.T("builder.preset.blank"), "TvChannelsCreateBlank", style: "GhostButtonStyle", height: 36);
            blank.HorizontalAlignment = HorizontalAlignment.Left;
            blank.Click += (_, _) => LeaveFor(NewChannel);
        }
        var content = new StackPanel { Spacing = 12, Children =
        {
            AdminTvChannelsUi.Text(Text.T("setup.genreHelp"), muted: true),
            Field(Text.T("collections.field.name"), name), Field(Text.T("builder.preset.genre"), genre), problem, Footer(blank, cancel, submit),
        } };
        var dialog = NewDialog(Text.T("builder.preset.title"), content, 512, "TvChannelsCreateDialog");
        dialog.Opened += (_, _) => name.Focus(FocusState.Programmatic);
        void Follow()
        {
            cancel.IsEnabled = name.IsEnabled = genre.IsEnabled = !controller.Working;
            if (blank != null) blank.IsEnabled = !controller.Working;
            submit.IsEnabled = !controller.Working && !string.IsNullOrWhiteSpace(name.Text) && !string.IsNullOrWhiteSpace(genre.Text);
        }
        name.TextChanged += (_, _) => Follow();
        genre.TextChanged += (_, _) => Follow();
        submit.Click += async (_, _) =>
        {
            if (controller.Working) return;
            SayProblem(problem, null);
            var made = await controller.CreateGenreChannelAsync(name.Text, genre.Text);
            if (!ReferenceEquals(_dialog?.Dialog, dialog)) return;
            if (made) AskSetup(SetupStep.None);
            else SayProblem(problem, controller.Error);
        };
        return new() { Question = Question.Create, Dialog = dialog, Follow = Follow,
            Refuse = () => { if (controller.Working) return false; CloseSetup(); return true; } };
    }

    private OpenDialog PresetDialog()
    {
        var window = XamlRoot?.Size.Width ?? 1440;
        var columns = window >= 1024 ? 3 : window >= 640 ? 2 : 1;
        var groups = new StackPanel { Spacing = 20, Padding = new(0, 0, 4, 0) };
        Button? first = null;
        void Group(string heading, IReadOnlyList<Button> cards, double maxWidth = double.PositiveInfinity)
        {
            var title = AdminTvChannelsUi.Text(Core.Localization.AppStrings.Uppercase(Text.T(heading)), 12, muted: true);
            title.FontWeight = FontWeights.SemiBold;
            title.CharacterSpacing = 50;
            AutomationProperties.SetName(title, Text.T(heading));
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
            var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
            for (var at = 0; at < columns; at++) grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            for (var at = 0; at < (cards.Count + columns - 1) / columns; at++) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var at = 0; at < cards.Count; at++)
            {
                Grid.SetColumn(cards[at], at % columns);
                Grid.SetRow(cards[at], at / columns);
                grid.Children.Add(cards[at]);
            }
            groups.Children.Add(new StackPanel { Spacing = 10, Children = { title, grid } });
            first ??= cards[0];
        }
        Button Preset((string Preset, string Icon) card) => PresetCard("builder.preset." + card.Preset, "builder.preset." + card.Preset + "Help", card.Icon, card.Preset,
            () => LeaveFor(NewChannel + "?preset=" + card.Preset));
        Group("builder.preset.fromCatalog", [.. FromLibrary.Select(Preset)]);
        Group("builder.preset.fromCollections", [.. FromCollections.Select(Preset)]);
        if (Genres != null) Group("builder.preset.several", [PresetCard("builder.bulk.title", "builder.preset.bulkHelp", "layout-grid", "bulk", () => _ = MakeGenresAsync())]);

        var scroll = new ScrollViewer
        {
            Content = groups, MaxHeight = Math.Max(160, (XamlRoot?.Size.Height ?? 900) - 300), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var cancel = CancelButton("TvChannelsPresetCancel", () => AskSetup(SetupStep.None));
        var blank = AdminTvChannelsUi.Action(Text.T("builder.preset.blank"), "TvChannelsPresetBlank", style: "AccentButtonStyle", height: 36);
        blank.Click += (_, _) => LeaveFor(NewChannel);
        var content = new StackPanel { Spacing = 16, Children = { AdminTvChannelsUi.Text(Text.T("builder.preset.description"), muted: true), scroll, Footer(null, cancel, blank) } };
        var dialog = NewDialog(Text.T("builder.preset.title"), content, 1000, "TvChannelsPresetDialog");
        dialog.Resources["ContentDialogMaxHeight"] = Math.Max(320, (XamlRoot?.Size.Height ?? 900) - 32);
        dialog.CornerRadius = new(AdminTvChannelsUi.Radius2Xl);
        dialog.Opened += (_, _) => first?.Focus(FocusState.Programmatic);
        return new() { Question = Question.Preset, Dialog = dialog, Follow = () => { }, Refuse = () => { CloseSetup(); return true; } };
    }

    private static Button PresetCard(string title, string help, string icon, string preset, Action press)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var mark = IconSquare(icon, 36, 18, AdminTvChannelsUi.RadiusLg, AdminTvChannelsUi.Ink, Ui.Brush("SecondaryBackgroundBrush"));
        mark.VerticalAlignment = VerticalAlignment.Top;
        row.Children.Add(mark);
        var name = AdminTvChannelsUi.Text(Text.T(title));
        name.FontWeight = FontWeights.SemiBold;
        var sentence = AdminTvChannelsUi.Text(Text.T(help), 13, muted: true);
        sentence.LineHeight = 17.875;
        var texts = new StackPanel { Spacing = 2, Children = { name, sentence } };
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);
        var card = Card(row, "TvChannelsPreset_" + preset, name.Text, sentence.Text, press, 14);
        card.MinHeight = 72;
        card.VerticalContentAlignment = VerticalAlignment.Top;
        return card;
    }
}
