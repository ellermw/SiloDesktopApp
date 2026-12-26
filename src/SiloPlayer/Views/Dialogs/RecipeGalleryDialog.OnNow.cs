using System.Globalization;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services.HomeOnNow;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views.Dialogs;

/// <summary>What the On Now row form holds when it is saved.</summary>
public sealed record HomeOnNowForm(string Title, HomeOnNowSource Source, int ItemLimit);

// The On Now kind of the Add row gallery and its form (official OnNowSourcePicker and RowForm).
public static partial class RecipeGalleryDialog
{
    private static string OnNowName => HomeOnNowText.T("web.home.rows.kinds.tvOnNow", "On Now");

    /// <summary>
    /// The catalog with the On Now kind. On Now rows are not sections, so the server's catalog never names it. A copy:
    /// the catalog read is shared.
    /// </summary>
    public static RecipeCatalogResponse WithOnNowKind(RecipeCatalogResponse catalog)
    {
        var categories = catalog.Categories.ToDictionary(category => category.Key, category => category.Value);
        categories[HomeOnNowEditRow.Kind] =
        [
            new RecipeDefinition
            {
                Type = HomeOnNowEditRow.Kind, Category = HomeOnNowEditRow.Kind,
                Presets =
                [
                    new GalleryPreset
                    {
                        Key = HomeOnNowEditRow.Kind, DisplayName = OnNowName, DisplayNameKey = "home.recipe.tvOnNow.name", Icon = "\U0001F4FA",
                        DescriptionShort = "What\u2019s on now in Live from your favorites, a collection or a group.",
                        DescriptionShortKey = "home.recipe.tvOnNow.description",
                    },
                ],
            },
        ];
        return new RecipeCatalogResponse { Categories = categories, AllowAdminOnlyRecipes = catalog.AllowAdminOnlyRecipes };
    }

    /// <summary>The source a saved form's config names.</summary>
    public static HomeOnNowSource OnNowSourceOf(IReadOnlyDictionary<string, object> config)
    {
        string? Value(string key) => config.TryGetValue(key, out var value) ? value as string : null;
        return HomeOnNowSource.From(Value("source"), Value("collection_id"), Value("group"));
    }

    /// <summary>Edit row on one of the profile's own On Now rows.</summary>
    public static async Task<HomeOnNowForm?> ShowOnNowEditorAsync(XamlRoot xamlRoot, HomeOnNowEditRow row)
    {
        var form = new OnNowFields(row.Title, row.Source, row.ItemLimit);
        var root = new StackPanel { Spacing = 14 };
        root.Children.Add(new TextBlock
        {
            Text = CollectionText.Get("web.home.addRow.editDescriptionProfile", "Changes apply only to this profile."),
            FontSize = 13, Foreground = ResourceBrush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap,
        });
        form.AddTo(root);
        var saved = await HomeRowDialog.ShowAsync(xamlRoot, () => CollectionText.Get("web.home.addRow.editRow", "Edit row"), root,
            () => CollectionText.Get("web.home.addRow.save", "Save"), form.Problem, saveButton: form.Guard);
        return saved ? form.Result : null;
    }

    private static async Task<ConfigurationDialogResult> ShowOnNowConfigurationAsync(XamlRoot xamlRoot, RecipeChoice choice, string pageLabel)
    {
        var form = new OnNowFields("", new HomeOnNowSource(HomeOnNowSource.Favorites), 20);
        using var backCancellation = new CancellationTokenSource();
        var backRequested = false;
        var root = new StackPanel { Spacing = 14 };
        var header = new Grid { Padding = new Thickness(0, 0, 0, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = $"{choice.Preset.Icon} {choice.Preset.DisplayNameText}", FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
        });
        var back = new Button { Content = "\u2190 " + CollectionText.Get("web.home.addRow.allRows", "All rows"), Style = ResourceStyle("GhostButtonStyle"), FontSize = 12 };
        back.Click += (_, _) => { backRequested = true; backCancellation.Cancel(); };
        Grid.SetColumn(back, 1);
        header.Children.Add(back);
        root.Children.Add(header);
        root.Children.Add(new TextBlock { Text = "Step 2 of 2 \u00b7 " + CollectionText.Get("web.home.addRow.footerPickStep", "New rows go to the bottom of this page", ("page", pageLabel)), FontSize = 13, Foreground = ResourceBrush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap });
        form.AddTo(root);

        var result = await HomeRowDialog.ShowAsync(xamlRoot, () => choice.Preset.DisplayNameText, root,
            () => CollectionText.Get("web.home.addRow.addRow", "Add row"), form.Problem, backCancellation.Token, form.Guard);
        if (backRequested) return new ConfigurationDialogResult(true, null);
        if (!result) return new ConfigurationDialogResult(false, null);
        var value = form.Result;
        var config = new Dictionary<string, object> { ["source"] = value.Source.Kind };
        if (value.Source.CollectionId != null) config["collection_id"] = value.Source.CollectionId;
        if (value.Source.Group != null) config["group"] = value.Source.Group;
        return new ConfigurationDialogResult(false, new RecipeConfigurationResult(HomeOnNowEditRow.Kind, value.Title, value.ItemLimit, false, config));
    }

    /// <summary>The preview, the channels, the name and the number of channels; never the hero.</summary>
    private sealed class OnNowFields
    {
        private readonly TextBox _title;
        private readonly NumberBox _limit;
        private readonly HomeOnNowSourcePicker _source;
        private Button? _save;

        internal OnNowFields(string title, HomeOnNowSource source, int limit)
        {
            _title = CollectionText.KeyedHeader(new TextBox { Header = "Row name", Text = title, PlaceholderText = OnNowName, MaxLength = 200 }, "web.home.addRow.form.rowName");
            _limit = new NumberBox
            {
                Name = "HomeOnNowLimit",
                Header = HomeOnNowText.T("web.home.addRow.more.channelLimit", "Number of channels"),
                Description = HomeOnNowText.T("web.home.addRow.more.channelLimitHint", "The most channels the row shows, up to 50.",
                    ("most", HomeOnNowSource.MostShown.ToString(CultureInfo.InvariantCulture))),
                Minimum = 1, Maximum = HomeOnNowSource.MostShown,
                Value = Math.Clamp(limit <= 0 ? 20 : limit, 1, HomeOnNowSource.MostShown),
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            };
            _source = new HomeOnNowSourcePicker(source, Sync);
        }

        internal HomeOnNowForm Result => new(
            _title.Text.Trim(), _source.Source,
            double.IsNaN(_limit.Value) ? 20 : (int)_limit.Value);

        // The official form's Save stays off until the source names what it needs.
        internal void Guard(Button save)
        {
            _save = save;
            Sync();
        }

        private void Sync()
        {
            if (_save != null) _save.IsEnabled = _source.Source.Complete;
        }

        internal string? Problem() => _source.Source.Complete ? null
            : _source.Source.Kind == HomeOnNowSource.Collection ? HomeOnNowText.T("web.home.rows.onNow.pickCollection", "TV collection")
            : HomeOnNowText.T("web.home.rows.onNow.pickGroup", "Group");

        internal void AddTo(StackPanel root)
        {
            var heading = new TextBlock { Text = string.IsNullOrWhiteSpace(_title.Text) ? OnNowName : _title.Text, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            _title.TextChanged += (_, _) => heading.Text = string.IsNullOrWhiteSpace(_title.Text) ? OnNowName : _title.Text;
            var body = new Grid { ColumnSpacing = 12 };
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            body.ColumnDefinitions.Add(new ColumnDefinition());
            body.Children.Add(new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(12), Background = ResourceBrush("SurfaceBrush"), Child = WebUiIcon.Create("tv", 20) });
            var copy = new TextBlock
            {
                Name = "HomeRowPreviewMessage",
                Text = HomeOnNowText.T("web.home.rows.draft.onNowPreview", "This row shows what\u2019s playing on the selected channels, like On Now in Live."),
                FontSize = 14, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = ResourceBrush("SecondaryTextBrush"),
            };
            Grid.SetColumn(copy, 1);
            body.Children.Add(copy);
            var preview = new StackPanel { Spacing = 12, Children = { heading, body } };
            root.Children.Add(new Border { Name = "HomeRowProfilePreview", Child = preview, Padding = new Thickness(18, 16, 18, 16), CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), BorderBrush = ResourceBrush("BorderBrush") });
            root.Children.Add(_source);
            root.Children.Add(_title);
            root.Children.Add(CollectionText.KeyedHeader(new Expander
            {
                Header = "More options", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = _limit,
            }, "web.home.addRow.more.title"));
        }
    }
}
