using SiloPlayer.Helpers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Controls;

namespace SiloPlayer.Views.Dialogs;

/// <summary>
/// Native counterpart of the WebUI RecipeGalleryModal + RecipeConfigDrawer.
/// Profile-facing callers intentionally hide admin-only recipes and do not
/// expose the admin bulk-apply/enabled controls.
/// </summary>
public static partial class RecipeGalleryDialog
{
    private static readonly (string Key, string Label)[] CategoryLabels =
    [
        ("keep", "Keep watching"), ("new", "What's new"), ("popular", "Popular"),
        ("picked", "Picked for you"), ("moods", "Moods & themes"), ("collections", "Collections & smart rows"),
    ];
    private static string PickerGroup(string type) => type switch
    {
        "continue_watching" or "next_up" or "next_in_series" or "watchlist" or "favorites" or "requested_by_you" => "keep",
        "recently_added" or "recently_released" or "recently_requested" or SiloPlayer.Core.Services.HomeOnNow.HomeOnNowEditRow.Kind => "new",
        "trending_on_server" or "most_watched" or "trending_discover" or "profile_activity_feed" => "popular",
        "recommended_for_you" or "because_you_watched" or "similar_users_liked" or "taste_match" => "picked",
        "collection" or "collection_posters" or "custom_filter" => "collections", _ => "moods"
    };

    private static readonly (string Key, string Label, string Window, string Icon)[] SeasonalThemes =
    [
        ("valentines", "Valentine's Day", "Feb 7–14", "💝"),
        ("st_patricks", "St. Patrick's Day", "Mar 15–17", "🍀"),
        ("thanksgiving", "Thanksgiving", "Nov 22–30", "🦃"),
        ("christmas", "Christmas", "Dec 1–31", "🎄"),
        ("halloween", "Halloween", "All October", "🎃"),
        ("saturday_morning", "Saturday Morning Cartoons", "Saturday before 1pm", "📺"),
        ("family_movie_night", "Family Movie Night", "Fri & Sat from 5pm", "🍿"),
        ("summer_blockbuster", "Summer Blockbusters", "June – August", "🌴"),
    ];

    /// <summary>
    /// <paramref name="save"/> saves a section row while its form is still open (see <see cref="HomeRowDialog.ShowAsync"/>),
    /// so the caller then has nothing left to save. An On Now row is no section: its caller saves it from the result.
    /// </summary>
    public static async Task<RecipeConfigurationResult?> ShowAsync(
        XamlRoot xamlRoot,
        RecipeCatalogResponse catalog, string pageLabel = "Home", Func<bool>? isCurrent = null,
        Func<RecipeConfigurationResult, Task<string?>>? save = null)
    {
        while (true)
        {
            if (isCurrent?.Invoke() == false) return null;
            var choice = await ShowGalleryAsync(xamlRoot, catalog);
            if (choice is null || isCurrent?.Invoke() == false)
                return null;

            var configured = choice.Definition.Type == SiloPlayer.Core.Services.HomeOnNow.HomeOnNowEditRow.Kind
                ? await ShowOnNowConfigurationAsync(xamlRoot, choice, pageLabel)
                : await ShowConfigurationAsync(xamlRoot, choice, pageLabel, isCurrent, save);
            if (configured.BackToGallery)
                continue;
            return configured.Result;
        }
    }

    public static async Task<RecipeConfigurationResult?> ShowEditorAsync(
        XamlRoot xamlRoot,
        RecipeCatalogResponse catalog,
        SettingsSectionEntry? section, string pageLabel = "Home",
        Func<RecipeConfigurationResult, Task<string?>>? save = null)
    {
        var definitions = catalog.Categories
            .SelectMany(category => category.Value)
            .Where(definition => !definition.AdminOnly || catalog.AllowAdminOnlyRecipes)
            .GroupBy(definition => definition.Type, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var fallbackTypes = new (string Type, string Label)[]
        {
            ("recently_added", "Recently Added"),
            ("recently_released", "Recently Released"),
            ("genre", "Genre"),
            ("custom_filter", "Custom Filter"),
            ("random", "Random"),
            ("continue_watching", "Continue Watching"),
            ("recommended_for_you", "Recommended For You"),
            ("because_you_watched", "Because You Watched"),
            ("similar_users_liked", "Profiles Like You Enjoyed"),
            ("taste_match", "Top Picks Today"),
            ("next_in_series", "Next in Series"),
            ("watchlist", "Watchlist"),
            ("favorites", "Favorites"),
            ("collection", "Collection"),
        };
        var options = definitions.Values
            // Option labels are display text: the preset's translated name, or the type's interface label.
            .Select(definition => new SectionTypeOption(
                definition.Type,
                definition.Presets.FirstOrDefault()?.DisplayNameText ?? DisplaySectionTypeLabel(definition.Type),
                definition.Category))
            .Concat(fallbackTypes
                .Where(fallback => !definitions.ContainsKey(fallback.Type))
                .Select(fallback => new SectionTypeOption(fallback.Type, DisplaySectionTypeLabel(fallback.Type), "")))
            .Where(option => option.Type is not ("genre" or "admin_curated_list" or "award_winners" or "next_up"))
            .OrderBy(option => option.Category)
            .ThenBy(option => option.Label, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var selectedType = section?.SectionType ?? "recently_added";
        if (options.All(option => option.Type != selectedType))
            options.Insert(0, new SectionTypeOption(selectedType, DisplaySectionTypeLabel(selectedType), ""));
        var config = section?.Config is null
            ? new Dictionary<string, object>()
            : new Dictionary<string, object>(section.Config);
        // The name field holds saved text; only its header and placeholder are interface text.
        var title = CollectionText.KeyedHeader(new TextBox
        {
            Header = "Row name",
            Text = section?.Title ?? "",
            PlaceholderText = DisplaySectionTypeLabel(selectedType),
        }, "web.home.addRow.form.rowName");
        var itemLimit = new NumberBox
        {
            Header = CollectionText.Get("web.home.addRow.more.itemLimit", "Item Limit"),
            Minimum = 1,
            Maximum = 100,
            Value = section?.ItemLimit is > 0 ? section.ItemLimit : 20,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        };
        var featured = new ToggleSwitch { IsOn = section?.Featured ?? false };
        var featuredRow = new Grid
        {
            ColumnSpacing = 16,
            Padding = new Thickness(12),
            BorderBrush = ResourceBrush("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
        };
        featuredRow.ColumnDefinitions.Add(new ColumnDefinition());
        featuredRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var featuredCopy = new StackPanel { Spacing = 3 };
        featuredCopy.Children.Add(CollectionText.Keyed(new TextBlock { Text = "Hero banner", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.Medium }, "web.home.addRow.more.heroBanner"));
        featuredCopy.Children.Add(new TextBlock
        {
            Text = "Use this section as the hero banner on the home screen.",
            FontSize = 13,
            Foreground = ResourceBrush("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        featuredRow.Children.Add(featuredCopy);
        Grid.SetColumn(featured, 1);
        featuredRow.Children.Add(featured);

        var paramHost = new StackPanel { Spacing = 12 };
        var validation = new TextBlock
        {
            Foreground = ResourceBrush("WarningBrush"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        var buildGeneration = 0;
        async Task BuildParamsAsync(string type, bool reset)
        {
            var generation = ++buildGeneration;
            if (reset)
            {
                config.Clear();
                if (definitions.TryGetValue(type, out var selectedDefinition) &&
                    selectedDefinition.Presets.FirstOrDefault()?.DefaultParams is { } defaults)
                {
                    foreach (var pair in defaults) config[pair.Key] = pair.Value;
                }
            }
            paramHost.Children.Clear();
            validation.Visibility = Visibility.Collapsed;
            if (type is "genre" or "custom_filter")
                await BuildLegacyFilterFieldsAsync(config, paramHost, type == "genre");
            else
                await BuildParameterFieldsAsync(
                    definitions.GetValueOrDefault(type) ?? new RecipeDefinition { Type = type },
                    config,
                    paramHost,
                    validation);
            if (generation != buildGeneration) return;
        }

        FrameworkElement typeControl;
        FrameworkElement? moreOptions = null;
        // A row of collections shows every collection it lists and cannot be the hero, so it has no more options.
        void SyncMoreOptions() { if (moreOptions != null) moreOptions.Visibility = HomeRowCollections.Holds(selectedType) ? Visibility.Collapsed : Visibility.Visible; }
        var contentLocked = section is { IsCustom: false } && !string.IsNullOrEmpty(section.Id);
        var variantHost = new StackPanel();
        void RenderVariants()
        {
            variantHost.Children.Clear();
            if (contentLocked || !definitions.TryGetValue(selectedType, out var definition)) return;
            var variants = CreateVariantPicker(definition, config, title, () => BuildParamsAsync(selectedType, reset: false));
            if (variants != null) variantHost.Children.Add(variants);
        }
        // Official #4702: an existing row says whose it is, and a row the server manages says what it shows cannot change here.
        var editing = section != null && !string.IsNullOrEmpty(section.Id);
        var origin = HomeRowCollections.OriginOf(section?.IsCustom ?? true);
        if (contentLocked)
        {
            var lockedHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Label("Section Type"), RowOriginBadge.Create(origin) } }; // No catalog message names the row kind control; it stays English.
            typeControl = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    lockedHeader,
                    new Border
                    {
                        Background = ResourceBrush("SurfaceBrush"),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(12, 9, 12, 9),
                        Child = new TextBlock
                        {
                            Text = options.FirstOrDefault(option => option.Type == selectedType)?.Label ?? SectionTypeLabel(selectedType),
                            FontSize = 14,
                            Foreground = ResourceBrush("SecondaryTextBrush"),
                        },
                    },
                    new TextBlock { Name = "HomeRowServerNote", Text = HomeRowText.T("web.home.addRow.shows.serverNote"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = ResourceBrush("SecondaryTextBrush") },
                },
            };
        }
        else
        {
            var typeCombo = new ComboBox
            {
                Header = "Section Type", // No catalog message; English.
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            foreach (var option in options) typeCombo.Items.Add(option);
            typeCombo.SelectedItem = options.First(option => option.Type == selectedType);
            typeCombo.SelectionChanged += async (_, _) =>
            {
                if (typeCombo.SelectedItem is not SectionTypeOption option || option.Type == selectedType) return;
                selectedType = option.Type;
                title.PlaceholderText = option.Label;
                await BuildParamsAsync(selectedType, reset: true);
                RenderVariants(); SyncMoreOptions();
            };
            typeControl = typeCombo;
            if (editing)
            {
                // A row of this profile's own: tagged "Yours", beside the kind it may still change.
                var badge = RowOriginBadge.Create(origin); badge.VerticalAlignment = VerticalAlignment.Bottom; badge.Margin = new Thickness(0, 0, 0, 5);
                var withBadge = new Grid { ColumnSpacing = 8 };
                withBadge.ColumnDefinitions.Add(new ColumnDefinition()); withBadge.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                withBadge.Children.Add(typeCombo); Grid.SetColumn(badge, 1); withBadge.Children.Add(badge);
                typeControl = withBadge;
            }
        }

        await BuildParamsAsync(selectedType, reset: false);
        var parameterGuard = new ContentControl { Content = paramHost, IsEnabled = !contentLocked, IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var root = new StackPanel { Width = 500, Spacing = 14 };
        root.Children.Add(new TextBlock
        {
            Text = section is null ? "Pick what this row shows, then make it yours." : CollectionText.Get("web.home.addRow.editDescriptionProfile", "Changes apply only to this profile."),
            FontSize = 13,
            Foreground = ResourceBrush("SecondaryTextBrush"),
        });
        root.Children.Add(typeControl);
        root.Children.Add(CreateProfilePreview(title, selectedType, section != null, pageLabel));
        RenderVariants(); root.Children.Add(variantHost);
        root.Children.Add(title);
        root.Children.Add(new Border { Height = 1, Background = ResourceBrush("BorderBrush") });
        root.Children.Add(parameterGuard);
        root.Children.Add(validation);
        moreOptions = CollectionText.KeyedHeader(new Expander { Header = "More options", HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new StackPanel { Spacing = 12, Children = { itemLimit, featuredRow } } }, "web.home.addRow.more.title");
        SyncMoreOptions(); root.Children.Add(moreOptions);

        root.Width = double.NaN;
        RecipeConfigurationResult Result() => new(
            selectedType,
            // Saved: an empty name falls back to the English default, never the interface language.
            string.IsNullOrWhiteSpace(title.Text) ? SectionTypeLabel(selectedType) : title.Text.Trim(),
            double.IsNaN(itemLimit.Value) ? 20 : (int)itemLimit.Value,
            featured.IsOn && !HomeRowCollections.Holds(selectedType),
            new Dictionary<string, object>(config));
        if (!await HomeRowDialog.ShowAsync(xamlRoot, () => section is null ? CollectionText.Get("web.home.addRow.addRow", "Add row") : CollectionText.Get("web.home.addRow.editRow", "Edit row"), root,
            () => section is null ? CollectionText.Get("web.home.addRow.addRow", "Add row") : CollectionText.Get("web.home.addRow.save", "Save"), () =>
        {
            var definition = definitions.GetValueOrDefault(selectedType) ?? new RecipeDefinition { Type = selectedType };
            var message = Validate(definition, config);
            message ??= SeasonalEditorProblem(paramHost);
            message ??= CollectionsEditorProblem(paramHost);
            if (message == null && !FilterEditorsValid(paramHost)) message = "Check the highlighted filter values.";
            return message;
        }, submit: save == null ? null : () => save(Result()))) return null;
        return Result();
    }

    private static async Task<RecipeChoice?> ShowGalleryAsync(
        XamlRoot xamlRoot,
        RecipeCatalogResponse catalog)
    {
        var choices = catalog.Categories
            .SelectMany(category => category.Value)
            .Where(definition => definition.Type is not ("admin_curated_list" or "genre" or "award_winners" or "next_up")
                && (!definition.AdminOnly || catalog.AllowAdminOnlyRecipes) && (definition.Presets.Count > 0 || definition.Type == "custom_filter"))
            .Select(definition => new RecipeChoice(new RecipeDefinition { Type = definition.Type, Category = PickerGroup(definition.Type), Presets = definition.Presets,
                SupportsRotation = definition.SupportsRotation, AvoidDuplicates = definition.AvoidDuplicates },
                // English DisplayName is what a blank name saves; the keys only change what the card shows.
                definition.Presets.FirstOrDefault() ?? new GalleryPreset { DisplayName = "Smart row", DisplayNameKey = SmartRowKey("web.home.rows.kinds.customFilter"),
                    DescriptionShort = "Like a smart collection, but only a row. Pick titles with rules like genre and decade.", DescriptionShortKey = SmartRowKey("web.home.rows.kindSentences.customFilter") }))
            .ToList();

        RecipeChoice? selected = null;
        var activeCategory = "all";
        var search = CollectionText.KeyedPlaceholder(new TextBox
        {
            PlaceholderText = "Search, e.g. trending, 4K, Ghibli, Christmas",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        }, "web.home.addRow.searchRowsPlaceholder");
        AutomationProperties.SetName(search, "Search rows"); SiloPlayer.Services.Localized.SetName(search, "web.home.addRow.searchRows");
        var categoryBar = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        var cards = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        var empty = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 8,
            Padding = new Thickness(0, 38, 0, 38),
            Visibility = Visibility.Collapsed,
        };
        empty.Children.Add(new TextBlock { Text = "🔍", FontSize = 30, HorizontalAlignment = HorizontalAlignment.Center });
        var emptyText = new TextBlock
        {
            Foreground = ResourceBrush("SecondaryTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        empty.Children.Add(emptyText);
        var clearFilters = CollectionText.KeyedContent(new Button
        {
            Content = "Clear filters",
            HorizontalAlignment = HorizontalAlignment.Center,
            Style = ResourceStyle("GhostButtonStyle"),
        }, "web.library.browse.clearFilters");
        empty.Children.Add(clearFilters);

        var dialog = CreateDialog(xamlRoot, 1000);
        var header = new Grid { Padding = new Thickness(0, 0, 0, 12) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = "Add a row · Step 1 of 2", // No catalog message counts the steps; English.
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var close = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 13 },
            Style = ResourceStyle("GhostButtonStyle"),
            Padding = new Thickness(7),
        };
        AutomationProperties.SetName(close, "Close"); SiloPlayer.Services.Localized.SetName(close, "web.ui.close");
        close.Click += (_, _) => dialog.Hide();
        Grid.SetColumn(close, 1);
        header.Children.Add(close);

        int GalleryColumns() => xamlRoot.Size.Width < 640 ? 1 : xamlRoot.Size.Width < 900 ? 2 : 3;

        void RenderCards()
        {
            var columnCount = GalleryColumns();
            cards.ColumnDefinitions.Clear();
            for (var column = 0; column < columnCount; column++) cards.ColumnDefinitions.Add(new ColumnDefinition());
            cards.Children.Clear();
            cards.RowDefinitions.Clear();
            var query = search.Text.Trim();
            var filtered = choices
                .Where(choice => activeCategory == "all" || choice.Definition.Category == activeCategory)
                .Select(choice => (Choice: choice, Score: Score(query, choice.Preset)))
                .Where(entry => string.IsNullOrWhiteSpace(query) || entry.Score > 0)
                .OrderByDescending(entry => string.IsNullOrWhiteSpace(query) ? 0 : entry.Score)
                .Select(entry => entry.Choice)
                .ToList();

            empty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            emptyText.Text = query.Length > 0 ? CollectionText.Get("web.home.addRow.picker.noMatch", $"No rows match \"{query}\".", ("query", query)) : "No rows match this filter.";
            for (var index = 0; index < filtered.Count; index++)
            {
                if (index % columnCount == 0)
                    cards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var choice = filtered[index];
                var button = CreateRecipeCard(choice);
                button.Click += (_, _) =>
                {
                    selected = choice;
                    dialog.Hide();
                };
                Grid.SetColumn(button, index % columnCount);
                Grid.SetRow(button, index / columnCount);
                cards.Children.Add(button);
            }
        }

        void RenderCategories()
        {
            categoryBar.Children.Clear();
            var available = choices.Select(choice => choice.Definition.Category).ToHashSet(StringComparer.Ordinal);
            AddCategoryButton("all", CollectionText.Get("web.collections.templateGallery.allThemes", "All"));
            foreach (var (key, label) in CategoryLabels.Where(category => available.Contains(category.Key)))
                AddCategoryButton(key, CategoryLabel(key, label));

            void AddCategoryButton(string key, string label)
            {
                var chip = new ToggleButton
                {
                    Content = label,
                    IsChecked = activeCategory == key,
                    Padding = new Thickness(12, 5, 12, 5),
                    MinHeight = 30,
                };
                RoundedBadge.SetRadius(chip, 9999);
                chip.Click += (_, _) =>
                {
                    activeCategory = key;
                    RenderCategories();
                    RenderCards();
                };
                categoryBar.Children.Add(chip);
            }
        }

        search.TextChanged += (_, _) => RenderCards();
        clearFilters.Click += (_, _) =>
        {
            activeCategory = "all";
            search.Text = "";
            RenderCategories();
            RenderCards();
        };

        RenderCategories();
        RenderCards();

        var root = new StackPanel { Spacing = 16, Width = Math.Min(752, Math.Max(240, xamlRoot.Size.Width - 80)) };
        root.Children.Add(header);
        root.Children.Add(search);
        root.Children.Add(categoryBar);
        var cardHost = new StackPanel();
        cardHost.Children.Add(cards);
        cardHost.Children.Add(empty);
        root.Children.Add(SiloPlayer.Helpers.ScrollbarGutter.Reserve(new ScrollViewer
        {
            MaxHeight = 500,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = cardHost,
        }));
        dialog.Content = root;
        // A language change while the gallery is open redraws its chips and cards; the search text stays.
        CollectionText.Dialog(dialog, () => { RenderCategories(); RenderCards(); });
        void ResizeGallery(XamlRoot sender, XamlRootChangedEventArgs args)
        {
            root.Width = Math.Min(752, Math.Max(240, sender.Size.Width - 80));
            if (GalleryColumns() != cards.ColumnDefinitions.Count) RenderCards();
        }
        xamlRoot.Changed += ResizeGallery;
        try { await dialog.ShowAsync(); }
        finally { xamlRoot.Changed -= ResizeGallery; }
        return selected;
    }

    private static Button CreateRecipeCard(RecipeChoice choice)
    {
        var content = new StackPanel { Spacing = 5 };
        content.Children.Add(new TextBlock { Text = choice.Preset.Icon, FontSize = 19 });
        content.Children.Add(new TextBlock
        {
            // Display only; the row name field and the save keep the English DisplayName.
            Text = choice.Preset.DisplayNameText,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(new TextBlock
        {
            Text = choice.Preset.DescriptionShortText,
            FontSize = 12,
            Foreground = ResourceBrush("SecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
        });
        content.Children.Add(new TextBlock
        {
            Text = CategoryLabel(choice.Definition.Category, choice.Definition.Category.Replace('_', ' ')).ToUpper(System.Globalization.CultureInfo.GetCultureInfo(SiloPlayer.Core.Localization.AppStrings.Language)),
            FontSize = 10,
            CharacterSpacing = 80,
            Foreground = ResourceBrush("TertiaryTextBrush"),
        });
        var button = new Button
        {
            Content = content,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(12),
            MinHeight = 132,
            Background = ResourceBrush("SurfaceBrush"),
            BorderBrush = ResourceBrush("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
        };
        AutomationProperties.SetName(button, choice.Preset.DisplayNameText);
        return button;
    }

    private static async Task<ConfigurationDialogResult> ShowConfigurationAsync(
        XamlRoot xamlRoot,
        RecipeChoice choice, string pageLabel, Func<bool>? isCurrent, Func<RecipeConfigurationResult, Task<string?>>? save)
    {
        var config = new Dictionary<string, object>(choice.Preset.DefaultParams);
        // Saved data: the name starts as the preset's English name, whatever the interface language.
        // A row of collections starts as "Collections", its kind's own name (the WebUI's draftForPreset), not the preset's "A row of collections".
        var startName = HomeRowCollections.Holds(choice.Definition.Type) ? HomeRowCollections.DefaultRowName : choice.Preset.DisplayName;
        var title = CollectionText.KeyedHeader(new TextBox { Header = "Row name", Text = startName }, "web.home.addRow.form.rowName");
        var itemLimit = new NumberBox
        {
            Header = CollectionText.Get("web.home.addRow.more.itemLimit", "Item limit"),
            Minimum = 1,
            Maximum = 100,
            Value = 20,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        };
        var featured = CollectionText.KeyedHeader(new ToggleSwitch { Header = "Use as hero banner", IsOn = false }, "web.settings.homeScreen.useHero");
        var paramHost = new StackPanel { Spacing = 12 };
        var validation = new TextBlock
        {
            Foreground = ResourceBrush("WarningBrush"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        await BuildParameterFieldsAsync(choice.Definition, config, paramHost, validation);
        if (isCurrent?.Invoke() == false) return new ConfigurationDialogResult(false, null);

        using var backCancellation = new CancellationTokenSource();
        var root = new StackPanel { Spacing = 14 };
        var backRequested = false;
        var header = new Grid { Padding = new Thickness(0, 0, 0, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = $"{choice.Preset.Icon} {choice.Preset.DisplayNameText}",
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var back = new Button
        {
            Content = "← " + CollectionText.Get("web.home.addRow.allRows", "All rows"),
            Style = ResourceStyle("GhostButtonStyle"),
            FontSize = 12,
        };
        back.Click += (_, _) =>
        {
            backRequested = true;
            backCancellation.Cancel();
        };
        Grid.SetColumn(back, 1);
        header.Children.Add(back);
        root.Children.Add(header);
        root.Children.Add(new TextBlock { Text = "Step 2 of 2 · " + CollectionText.Get("web.home.addRow.footerPickStep", "New rows go to the bottom of this page", ("page", pageLabel)), FontSize = 13, Foreground = ResourceBrush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap });
        root.Children.Add(CreateProfilePreview(title, choice.Definition.Type, false, pageLabel));
        var variants = CreateVariantPicker(choice.Definition, config, title, async () =>
        { paramHost.Children.Clear(); await BuildParameterFieldsAsync(choice.Definition, config, paramHost, validation); });
        if (variants != null) root.Children.Add(variants);
        root.Children.Add(title);
        root.Children.Add(paramHost);
        root.Children.Add(validation);
        // A row of collections shows every collection it lists and cannot be the hero, so it has no more options.
        if (!HomeRowCollections.Holds(choice.Definition.Type))
            root.Children.Add(CollectionText.KeyedHeader(new Expander { Header = "More options", HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new StackPanel { Spacing = 12, Children = { itemLimit, featured } } }, "web.home.addRow.more.title"));

        RecipeConfigurationResult Result() => new(
            choice.Definition.Type,
            string.IsNullOrWhiteSpace(title.Text) ? startName : title.Text.Trim(),
            double.IsNaN(itemLimit.Value) ? 20 : (int)itemLimit.Value,
            featured.IsOn && !HomeRowCollections.Holds(choice.Definition.Type),
            new Dictionary<string, object>(config));
        var result = await HomeRowDialog.ShowAsync(xamlRoot, () => choice.Preset.DisplayNameText, root, () => CollectionText.Get("web.home.addRow.addRow", "Add row"), () =>
        {
            var error = Validate(choice.Definition, config);
            error ??= SeasonalEditorProblem(paramHost);
            error ??= CollectionsEditorProblem(paramHost);
            return error ?? (FilterEditorsValid(paramHost) ? null : "Check the highlighted filter values.");
        }, backCancellation.Token,
            // The way back to the gallery waits with the save button, so a row being saved cannot be added twice.
            button => button.IsEnabledChanged += (_, _) => back.IsEnabled = button.IsEnabled,
            save == null ? null : () => save(Result()));
        if (backRequested) return new ConfigurationDialogResult(true, null);
        if (!result) return new ConfigurationDialogResult(false, null);

        return new ConfigurationDialogResult(false, Result());
    }

    private static async Task BuildParameterFieldsAsync(
        RecipeDefinition definition,
        Dictionary<string, object> config,
        StackPanel host,
        TextBlock validation)
    {
        host.Tag = null;
        switch (definition.Type)
        {
            case "collection":
                await AddCollectionFieldAsync(config, host);
                break;
            case "collection_posters":
                await AddCollectionsRowFieldsAsync(config, host);
                break;
            case "continue_watching":
                if (StringValue(config, "continue_type") == "reading")
                { host.Children.Add(Hint("Continue reading (ebooks, beta)")); break; }
                AddCombo(host, "Continue type", [
                    new Option("watching", CollectionText.Get("web.home.rows.sections.watching", "Watching")), new Option("listening", CollectionText.Get("web.home.rows.sections.listening", "Listening"))],
                    StringValue(config, "continue_type", "watching"),
                    value => config["continue_type"] = value);
                break;
            case "recently_added":
            case "watchlist":
            case "favorites":
                await AddPersonalListFieldsAsync(config, host);
                break;
            case "seasonal_themed":
                if (!await AddSeasonalFieldsAsync(config, host)) return;
                break;
            case "trending_discover":
                // Both leaves filter_type unset; a stored value this version does not offer
                // stays untouched until the viewer picks another.
                AddCombo(host, CollectionText.Get("web.home.addRow.params.trendingShow", "Show"), [
                    new Option("", CollectionText.Get("web.collections.tmdbSources.mediaBoth", "Both")), new Option("movie", CollectionText.Get("web.home.addRow.params.mediaMovies", "Movies")), new Option("series", CollectionText.Get("web.home.addRow.params.mediaShows", "TV shows"))],
                    StringValue(config, "filter_type"),
                    value => SetOptional(config, "filter_type", value));
                break;
            case "returning_shows":
                AddPositiveInteger(host, config, "lookback_days", CollectionText.Get("web.home.addRow.params.lookBack", "Lookback window (days)"), "30",
                    CollectionText.Get("web.home.addRow.params.lookBackHint", "How far back a new season counts as “just arrived”."));
                break;
            case "short_watches":
                AddPositiveInteger(host, config, "max_minutes", CollectionText.Get("web.home.addRow.params.maxMinutes", "Maximum runtime (minutes)"), "95",
                    CollectionText.Get("web.home.addRow.params.maxMinutesHint", "Movies at or under this runtime qualify."));
                break;
            case "anniversaries":
                AddPositiveInteger(host, config, "milestone_years", CollectionText.Get("web.home.addRow.params.milestone", "Milestone (years)"), "5",
                    CollectionText.Get("web.home.addRow.params.milestoneHint", "Only anniversaries that are a multiple of this many years. Set 1 for every anniversary."));
                break;
            case "editorial_spotlight":
                AddEditorialFields(config, host);
                break;
            case "because_you_watched":
                AddOptionalText(host, config, "anchor_item_id", "Anchor item",
                    "Auto-pick latest watched (leave blank)", "Leave blank to auto-pick the most recent watch.");
                break;
            case "taste_match":
                AddOptionalText(host, config, "genre", CollectionText.Get("web.home.addRow.params.genre", "Genre (optional)"),
                    "Auto-pick your strongest genre (leave blank)",
                    CollectionText.Get("web.home.addRow.params.genreHint", "Leave blank to follow the profile's strongest taste automatically."));
                break;
            case "admin_curated_list":
                validation.Text = "This recipe is available only from the administrative section editor.";
                validation.Visibility = Visibility.Visible;
                break;
            case "custom_filter":
                await BuildLegacyFilterFieldsAsync(config, host, false);
                break;
        }
    }

    private static FrameworkElement? CreateVariantPicker(RecipeDefinition definition, Dictionary<string, object> config, TextBox title, Func<Task> rebuild)
    {
        var family = HomeRowVariants.Family(definition.Type);
        if (family == null
            || definition.Type == "continue_watching" && StringValue(config, "continue_type") == "reading") return null;
        var root = new StackPanel { Name = "HomeRowVariants", Spacing = 8 };
        root.Children.Add(Label(VariantFamilyLabel(definition.Type, family.Label)));
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        var group = Guid.NewGuid().ToString();
        var selectedKey = HomeRowVariants.Selected(definition.Type, config);
        // The name a variant writes into the row name is saved data: the preset's English name or the English option label.
        var selectedName = definition.Presets.FirstOrDefault(preset => preset.Key == selectedKey)?.DisplayName;
        var buttons = new List<RadioButton>();
        foreach (var option in family.Options)
        {
            var preset = definition.Presets.FirstOrDefault(preset => preset.Key == option.Key);
            var text = new StackPanel { Spacing = 3 };
            var shownLabel = VariantLabel(option);
            text.Children.Add(new TextBlock { Text = shownLabel, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
            var hint = VariantHint(option) ?? preset?.DescriptionShortText.TrimEnd('.');
            if (!string.IsNullOrEmpty(hint)) text.Children.Add(new TextBlock { Text = hint, FontSize = 12, Foreground = ResourceBrush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap });
            var button = new RadioButton { Content = text, Tag = option.Key, GroupName = group, IsChecked = option.Key == selectedKey,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                Padding = new Thickness(10), BorderThickness = new Thickness(1), BorderBrush = ResourceBrush("BorderBrush"), CornerRadius = new CornerRadius(12) };
            AutomationProperties.SetName(button, shownLabel);
            button.Checked += async (_, _) =>
            {
                if (option.Key == selectedKey) return;
                var follows = string.IsNullOrWhiteSpace(title.Text) || selectedName != null && title.Text == selectedName;
                HomeRowVariants.Apply(definition.Type, config, option.Key);
                selectedKey = option.Key; selectedName = preset?.DisplayName ?? option.Label;
                if (follows) title.Text = selectedName;
                foreach (var choiceButton in buttons) choiceButton.IsEnabled = false;
                try { await rebuild(); }
                finally { foreach (var choiceButton in buttons) choiceButton.IsEnabled = true; }
            };
            buttons.Add(button); grid.Children.Add(button);
        }
        void Resize(double width)
        {
            var columns = width < 560 ? family.Options.Length == 4 ? 2 : 1 : family.Options.Length is 2 or 3 or 4 ? family.Options.Length : 4;
            grid.ColumnDefinitions.Clear(); grid.RowDefinitions.Clear();
            for (var n = 0; n < columns; n++) grid.ColumnDefinitions.Add(new());
            for (var n = 0; n < (buttons.Count + columns - 1) / columns; n++) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var n = 0; n < buttons.Count; n++) { Grid.SetColumn(buttons[n], n % columns); Grid.SetRow(buttons[n], n / columns); }
        }
        root.SizeChanged += (_, args) => Resize(args.NewSize.Width);
        Resize(700); root.Children.Add(grid); return root;
    }

    private static FrameworkElement CreateProfilePreview(TextBox title, string type, bool editing, string pageLabel)
    {
        var root = new StackPanel { Spacing = 12 };
        string Untitled() => CollectionText.Get("web.home.addRow.preview.untitled", "Untitled row");
        var heading = new TextBlock { Text = string.IsNullOrWhiteSpace(title.Text) ? Untitled() : title.Text, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        title.TextChanged += (_, _) => heading.Text = string.IsNullOrWhiteSpace(title.Text) ? Untitled() : title.Text;
        root.Children.Add(heading);
        var body = new Grid { ColumnSpacing = 12 };
        body.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); body.ColumnDefinitions.Add(new());
        body.Children.Add(new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(12), Background = ResourceBrush("SurfaceBrush"), Child = type == "collection_posters" ? WebUiIcon.Navigation("layout-grid", 20, ResourceBrush("PrimaryTextBrush")) : WebUiIcon.Create(type == "collection" ? "folder" : "sparkles", 20) });
        var copy = new TextBlock { Name = "HomeRowPreviewMessage", Text = editing ? CollectionText.Get("web.home.addRow.previewAfterSave", $"You'll see your changes on {pageLabel} after you save.", ("page", pageLabel)) : CollectionText.Get("web.home.addRow.previewAfterAdd", $"You'll see it on {pageLabel} after you add it.", ("page", pageLabel)), FontSize = 14, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = ResourceBrush("SecondaryTextBrush") };
        Grid.SetColumn(copy, 1); body.Children.Add(copy); root.Children.Add(body);
        return new Border { Name = "HomeRowProfilePreview", Child = root, Padding = new Thickness(18, 16, 18, 16), CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), BorderBrush = ResourceBrush("BorderBrush") };
    }

    private static async Task BuildLegacyFilterFieldsAsync(
        Dictionary<string, object> config,
        StackPanel host,
        bool seedGenreRule)
    {
        Action? scopeChanged = null;
        AddCombo(host, CollectionText.Get("web.collections.rules.mediaScope", "Media Scope"), [
            new Option("", CollectionText.Get("web.collections.rules.mediaAll", "All Media")), new Option("movie", CollectionText.Get("web.collections.rules.mediaMovies", "Movies")),
            new Option("series", CollectionText.Get("web.collections.rules.mediaSeries", "Series")), new Option("episode", CollectionText.Get("web.collections.rules.mediaEpisodes", "Episodes")),
            new Option("audiobook", CollectionText.Get("web.collections.rules.mediaAudiobooks", "Audiobooks")), new Option("ebook", CollectionText.Get("web.collections.rules.mediaEbooks", "Ebooks")),
            new Option("manga", CollectionText.Get("web.collections.rules.mediaManga", "Manga"))],
            StringValue(config, "media_scope"),
            value => { SetOptional(config, "media_scope", value); scopeChanged?.Invoke(); });

        try
        {
            var libraries = await App.Services.GetRequiredService<CatalogApi>().GetLibrariesAsync();
            var checks = new StackPanel { Spacing = 4 };
            AddLibraryChoices(checks, libraries, config, "library_ids", () => scopeChanged?.Invoke());
            host.Children.Add(new Expander { Header = CollectionText.Get("web.home.addRow.libraries", "Libraries"), Content = checks });
        }
        catch
        {
            host.Children.Add(Hint("Libraries could not be loaded."));
        }

        var queryConfig = new Dictionary<string, object>(config) { ["library_ids"] = IntListValue(config, "library_ids") };
        var query = JsonSerializer.Deserialize<SiloPlayer.Core.Models.Collections.QueryDefinition>(JsonSerializer.Serialize(queryConfig), V2Json.Options) ?? new();
        if (query.Groups.Count == 0) query.Groups.Add(new() { Rules = seedGenreRule ? [new() { Field = "genre", Op = "is", Value = "" }] : [] });
        var editor = new QueryFilterEditor();
        var scopeGeneration = 0;
        async Task LoadScopeAsync()
        {
            var generation = ++scopeGeneration;
            var scope = StringValue(config, "media_scope");
            var selectedLibraries = IntListValue(config, "library_ids");
            int? libraryId = selectedLibraries.Count == 1 ? selectedLibraries[0] : null;
            CatalogFiltersResponse? filters = null;
            try { filters = await App.Services.GetRequiredService<CatalogApi>().GetFiltersAsync(libraryId, scope: scope); }
            catch { }
            if (generation == scopeGeneration) editor.Load(query, scope, libraryId, filters);
        }
        scopeChanged = () => _ = LoadScopeAsync();
        await LoadScopeAsync();
        void SaveQuery()
        {
            var snapshot = JsonSerializer.SerializeToElement(editor.Query, V2Json.Options);
            foreach (var key in new[] { "match", "groups", "sort" })
                if (snapshot.TryGetProperty(key, out var value)) config[key] = value.Clone();
        }
        editor.Changed += SaveQuery;
        var templates = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        foreach (var (label, field, value) in new[] { (CollectionText.Get("web.collections.displayFilters.watch.unwatched", "Unwatched"), "watched", (object)false), (CollectionText.Get("web.home.rows.kinds.favorites", "Favorites"), "favorited", (object)true), (CollectionText.Get("web.home.rows.kinds.recentlyAdded", "Recently added"), "added_at", (object)30) })
        {
            var button = new Button { Content = label };
            button.Click += (_, _) =>
            {
                if (query.Groups.Count == 0) query.Groups.Add(new());
                query.Groups[0].Rules.Add(new() { Field = field, Op = field == "added_at" ? "in_last" : "is", Value = value });
                editor.Load(query, StringValue(config, "media_scope"), IntListValue(config, "library_ids").Count == 1 ? IntListValue(config, "library_ids")[0] : null); SaveQuery();
            };
            templates.Children.Add(button);
        }
        host.Children.Add(Hint("Quick starts add a rule. Switching modes keeps every saved group and sort choice."));
        host.Children.Add(templates);
        host.Children.Add(editor);
        var sort = CreateCombo(CollectionText.Get("web.catalog.sort.sortBy", "Sort by"), new[] { "title", "year", "rating_imdb", "rating_tmdb", "added_at", "release_date", "runtime" }.Select(field => new Option(field, QueryRulesEditor.SortLabel(field, field switch { "title" => "Title", "year" => "Year", "rating_imdb" => "IMDb rating", "rating_tmdb" => "TMDb rating", "added_at" => "Date added", "release_date" => "Release date", "runtime" => "Runtime", _ => field }))).ToArray(), query.Sort?.Field ?? "added_at");
        var order = CreateCombo(CollectionText.Get("web.catalog.sort.direction", "Sort order"), [new Option("asc", CollectionText.Get("web.catalog.sort.ascending", "Ascending")), new Option("desc", CollectionText.Get("web.catalog.sort.descending", "Descending"))], query.Sort?.Order ?? "desc");
        var sorting = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed, Children = { sort, order } };
        if (query.Sort != null && !sort.Items.OfType<Option>().Any(option => option.Value == query.Sort.Field))
        { var retained = new Option(query.Sort.Field, query.Sort.Field); sort.Items.Add(retained); sort.SelectedItem = retained; }
        sort.SelectionChanged += (_, _) =>
        {
            if (sort.SelectedItem is not Option selected) return;
            query.Sort ??= new(); query.Sort.Field = selected.Value; query.Sort.Order = selected.Value == "title" ? "asc" : "desc";
            order.SelectedItem = order.Items.OfType<Option>().First(item => item.Value == query.Sort.Order); SaveQuery();
        };
        order.SelectionChanged += (_, _) => { if (order.SelectedItem is Option selected) { query.Sort ??= new(); query.Sort.Order = selected.Value; SaveQuery(); } };
        sorting.Visibility = Visibility.Visible;
        host.Children.Add(new Expander { Header = "Sort settings", Content = sorting, HorizontalAlignment = HorizontalAlignment.Stretch });
    }

    private static bool FilterEditorsValid(DependencyObject root)
    {
        if (root is QueryRulesEditor editor && !editor.IsValid || root is QueryFilterEditor filter && !filter.IsValid) return false;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (!FilterEditorsValid(VisualTreeHelper.GetChild(root, index))) return false;
        return true;
    }

    private static async Task AddCollectionFieldAsync(Dictionary<string, object> config, StackPanel host)
    {
        var combo = CollectionText.KeyedHeader(new ComboBox { Header = "Collection", Width = double.NaN, HorizontalAlignment = HorizontalAlignment.Stretch }, "web.home.addRow.collection.label");
        combo.Items.Add(new CollectionOption("", "Choose a collection…", "", ""));
        var userTask = Task.CompletedTask;
        try
        {
            var collectionsApi = App.Services.GetRequiredService<CollectionsApi>();
            var catalogApi = App.Services.GetRequiredService<CatalogApi>();
            async Task LoadUserCollectionsAsync()
            {
                try
                {
                    foreach (var collection in (await collectionsApi.GetCollectionsAsync()).Collections)
                        combo.Items.Add(new CollectionOption(collection.Id, collection.Name, "My Collections" /* no catalog group label with this wording; kept English */, "user"));
                }
                catch { host.Children.Add(Hint("My Collections could not be loaded. Close this panel and try again.")); }
            }
            userTask = LoadUserCollectionsAsync();
            var libraries = await catalogApi.GetLibrariesAsync();
            var libraryTasks = libraries.Select(async library =>
            {
                LibraryTabResponse? response = null;
                try { response = await catalogApi.GetLibraryCollectionsAsync(library.Id); }
                catch { host.Children.Add(Hint($"{library.Name} collections could not be loaded. Close this panel and try again.")); }
                return (Library: library, Response: response);
            }).ToArray();
            await Task.WhenAll(libraryTasks);
            await userTask;

            var libraryOptions = new Dictionary<string, CollectionOption>(StringComparer.Ordinal);
            foreach (var task in libraryTasks)
            {
                var (library, response) = await task;
                if (response == null) continue;
                // Grouped tab entries omit visibility; keep any explicit flat-list restriction.
                var hiddenIds = response.Collections.Where(collection => collection.Visibility != "visible")
                    .Select(collection => collection.Id).ToHashSet(StringComparer.Ordinal);
                var visibleCollections = response.Collections.Where(collection => collection.Visibility == "visible")
                    .Select(collection => (collection.Id, collection.Title))
                    .Concat(response.Groups.SelectMany(group => group.Collections)
                        .Concat(response.Ungrouped?.Collections ?? [])
                        .Where(collection => !hiddenIds.Contains(collection.Id))
                        .Select(collection => (collection.Id, collection.Title)))
                    .DistinctBy(collection => collection.Id, StringComparer.Ordinal);
                foreach (var collection in visibleCollections)
                {
                    if (libraryOptions.TryGetValue(collection.Id, out var existing))
                    {
                        existing.Group = $"{existing.Group}, {library.Name}";
                        if (existing.Libraries.All(shown => shown.Id != library.Id)) existing.Libraries.Add(new(library.Id, library.Name));
                        continue;
                    }
                    var option = new CollectionOption(collection.Id, collection.Title, library.Name, "library");
                    option.Libraries.Add(new(library.Id, library.Name));
                    libraryOptions[collection.Id] = option;
                    combo.Items.Add(option);
                }
            }
        }
        catch
        {
            host.Children.Add(Hint("Library collections could not be loaded. Close this panel and try again."));
        }
        finally { await userTask; }

        var filtering = false;
        var selectedId = StringValue(config, "user_collection_id");
        if (selectedId.Length == 0)
            selectedId = StringValue(config, "library_collection_id");
        combo.SelectedItem = combo.Items.OfType<CollectionOption>().FirstOrDefault(option => option.Id == selectedId) ?? combo.Items[0];
        combo.SelectionChanged += (_, _) =>
        {
            if (filtering) return;
            if (combo.SelectedItem is not CollectionOption option || option.Id.Length == 0)
            {
                config.Remove("library_collection_id");
                config.Remove("user_collection_id");
            }
            else if (option.Source == "user")
            {
                config["user_collection_id"] = option.Id;
                config.Remove("library_collection_id");
            }
            else
            {
                config["library_collection_id"] = option.Id;
                config.Remove("user_collection_id");
            }
        };
        var choices = combo.Items.OfType<CollectionOption>().ToList();
        var search = CollectionText.KeyedPlaceholder(new TextBox { PlaceholderText = "Search collection title or group" }, "web.home.addRow.collection.search");
        // Official #4471: when the collections come from more than one library, a library filter narrows the list to one library.
        var libraryFilter = new DropDownButton { Name = "HomeRowCollectionLibrary", MinHeight = 32, Padding = new Thickness(10, 0, 10, 0), FontSize = 13, MaxWidth = 192, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        var emptyStatus = new TextBlock { Name = "HomeRowCollectionEmpty", FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = ResourceBrush("SecondaryTextBrush"), Visibility = Visibility.Collapsed };
        var filters = new StackPanel { Spacing = 6, Children = { libraryFilter, emptyStatus } };
        int? pickedLibrary = null;
        void ApplyFilters()
        {
            filtering = true;
            var selected = combo.SelectedItem;
            var libraries = HomeRowCollections.LibrariesOf(choices.Select(choice => new HomeRowCollectionOption { Id = choice.Id, Libraries = choice.Libraries }));
            var library = HomeRowCollections.EffectiveLibrary(libraries, pickedLibrary);
            pickedLibrary = library;
            var matches = choices.Where(option => option.Id.Length > 0 && $"{option.Title} {option.Group}".Contains(search.Text, StringComparison.CurrentCultureIgnoreCase)
                && (library == null || option.Libraries.Any(entry => entry.Id == library))).ToList();
            combo.Items.Clear();
            foreach (var option in choices.Where(option => option.Id.Length == 0 || option.Id == (selected as CollectionOption)?.Id || matches.Contains(option))) combo.Items.Add(option);
            combo.SelectedItem = selected;
            filtering = false;
            libraryFilter.Visibility = libraries.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (libraries.Count > 1)
            {
                var shown = library is { } id ? libraries.First(entry => entry.Id == id).Name : HomeRowText.T("web.home.addRow.params.allLibraries");
                libraryFilter.Content = shown;
                AutomationProperties.SetName(libraryFilter, HomeRowText.T("web.home.addRow.collection.library") + ": " + shown);
                var menu = new MenuFlyout();
                void AddEntry(string label, int? target)
                {
                    var item = new MenuFlyoutItem { Text = label, Icon = library == target ? new FontIcon { Glyph = "" } : null };
                    item.Click += (_, _) => { pickedLibrary = target; ApplyFilters(); };
                    menu.Items.Add(item);
                }
                AddEntry(HomeRowText.T("web.home.addRow.params.allLibraries"), null);
                foreach (var entry in libraries) AddEntry(entry.Name, entry.Id);
                libraryFilter.Flyout = menu;
            }
            var noOptions = choices.Count(option => option.Id.Length > 0) == 0;
            // A failed read already printed its own hint above; it must not read as "no collections yet".
            var readFailed = host.Children.OfType<TextBlock>().Any();
            emptyStatus.Text = matches.Count == 0 && !(noOptions && readFailed) && (noOptions || search.Text.Length > 0 || library != null)
                ? HomeRowCollections.EmptyText(false, false, choices.Count(option => option.Id.Length > 0), search.Text, library != null) : "";
            emptyStatus.Visibility = emptyStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        search.TextChanged += (_, _) => ApplyFilters();
        host.Children.Add(search);
        host.Children.Add(filters);
        host.Children.Add(combo);
        ApplyFilters();
    }

    private static void AddLibraryChoices(StackPanel panel, IReadOnlyList<Library> libraries,
        Dictionary<string, object> config, string key, Action? scopeChanged = null)
    {
        var selected = IntListValue(config, key).ToHashSet();
        void Changed()
        {
            if (key == "filter_library_ids" && selected.Count == 0) config.Remove(key);
            else config[key] = key == "library_ids" ? selected.Order().ToList() : selected.ToList();
            scopeChanged?.Invoke();
        }
        if (libraries.Count == 0 && selected.Count > 0)
        {
            var all = new Button { Content = HomeRowText.T("web.home.addRow.params.allLibraries") };
            all.Click += (_, _) => { selected.Clear(); all.IsEnabled = false; Changed(); };
            panel.Children.Add(all);
            return;
        }
        LibrarySelection.AddUnavailable(panel, selected, libraries, Changed);
        foreach (var library in libraries)
        {
            var check = new CheckBox { Content = library.Name, IsChecked = selected.Contains(library.Id) };
            check.Checked += (_, _) => { selected.Add(library.Id); Changed(); };
            check.Unchecked += (_, _) => { selected.Remove(library.Id); Changed(); };
            panel.Children.Add(check);
        }
    }

    private static async Task AddPersonalListFieldsAsync(Dictionary<string, object> config, StackPanel host)
    {
        AddCombo(host, CollectionText.Get("web.home.addRow.params.mediaType", "Media type"), [
            new Option("", CollectionText.Get("web.collections.rules.mediaAll", "All Media")), new Option("movie", CollectionText.Get("web.home.addRow.params.mediaMovies", "Movies")),
            new Option("series", CollectionText.Get("web.home.addRow.params.mediaShows", "TV Shows")), new Option("audiobook", CollectionText.Get("web.home.addRow.params.mediaAudiobooks", "Audiobooks"))],
            StringValue(config, "filter_type"), value => SetOptional(config, "filter_type", value));

        try
        {
            var libraries = await App.Services.GetRequiredService<CatalogApi>().GetLibrariesAsync();
            var panel = new StackPanel { Spacing = 5 };
            panel.Children.Add(Label(CollectionText.Get("web.home.addRow.libraries", "Libraries")));
            AddLibraryChoices(panel, libraries, config, "filter_library_ids");
            host.Children.Add(new Expander { Header = CollectionText.Get("web.home.addRow.libraries", "Libraries"), Content = panel });
        }
        catch
        {
            host.Children.Add(Hint("Libraries could not be loaded."));
        }

        var sort = StringValue(config, "sort");
        var order = StringValue(config, "order", sort == "title" ? "asc" : "desc");
        AddCombo(host, CollectionText.Get("web.home.addRow.order", "Sort"), [
            new Option("", CollectionText.Get("web.home.addRow.params.orderList", "List order (default)")),
            new Option("added_at:desc", CollectionText.Get("web.home.addRow.params.orderAddedDesc", "Date added (newest first)")),
            new Option("added_at:asc", CollectionText.Get("web.home.addRow.params.orderAddedAsc", "Date added (oldest first)")),
            new Option("title:asc", CollectionText.Get("web.home.addRow.params.orderTitleAsc", "Title (A–Z)")), new Option("title:desc", CollectionText.Get("web.home.addRow.params.orderTitleDesc", "Title (Z–A)")),
            new Option("release_date:desc", CollectionText.Get("web.home.addRow.params.orderReleaseDesc", "Release date (newest first)")),
            new Option("release_date:asc", CollectionText.Get("web.home.addRow.params.orderReleaseAsc", "Release date (oldest first)")),
            new Option("rating_imdb:desc", CollectionText.Get("web.home.addRow.params.orderImdbDesc", "IMDb rating (highest first)")),
        ], sort.Length == 0 ? "" : $"{sort}:{order}", value =>
        {
            if (value.Length == 0)
            {
                config.Remove("sort");
                config.Remove("order");
                return;
            }
            var pieces = value.Split(':', 2);
            config["sort"] = pieces[0];
            config["order"] = pieces[1];
        });
    }

    private static void AddLegacySeasonalFields(Dictionary<string, object> config, StackPanel host)
    {
        host.Children.Add(Label("Holidays to celebrate"));
        var enabled = StringListValue(config, "enabled_themes").ToHashSet(StringComparer.Ordinal);
        if (enabled.Count == 0 && StringValue(config, "theme") is { Length: > 0 } legacy)
            enabled.Add(legacy);
        var titles = DictionaryValue(config, "theme_titles");
        var rows = new StackPanel { Spacing = 7 };

        void Commit()
        {
            config["enabled_themes"] = enabled.ToList();
            config["theme_titles"] = titles
                .Where(pair => enabled.Contains(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value?.ToString()))
                .ToDictionary(pair => pair.Key, pair => pair.Value?.ToString()!.Trim() ?? "");
            config["theme"] = "";
            config["mode"] = "";
        }

        foreach (var theme in SeasonalThemes)
        {
            var titleBox = new TextBox
            {
                PlaceholderText = $"Section title in season — defaults to \"{theme.Label}\"",
                Text = titles.TryGetValue(theme.Key, out var value) ? value?.ToString() ?? "" : "",
                Margin = new Thickness(28, 0, 0, 0),
                Visibility = enabled.Contains(theme.Key) ? Visibility.Visible : Visibility.Collapsed,
            };
            var check = new CheckBox
            {
                Content = $"{theme.Icon}  {CollectionText.Get("web.home.rows.variants.themes." + ThemeKey(theme.Key), theme.Label)}   {theme.Window}",
                IsChecked = enabled.Contains(theme.Key),
            };
            check.Checked += (_, _) => { enabled.Add(theme.Key); titleBox.Visibility = Visibility.Visible; Commit(); };
            check.Unchecked += (_, _) => { enabled.Remove(theme.Key); titleBox.Visibility = Visibility.Collapsed; Commit(); };
            titleBox.TextChanged += (_, _) => { titles[theme.Key] = titleBox.Text; Commit(); };
            rows.Children.Add(check);
            rows.Children.Add(titleBox);
        }
        host.Children.Add(new Border
        {
            BorderBrush = ResourceBrush("BorderBrush"),
            BorderThickness = new Thickness(1),
            Background = ResourceBrush("SurfaceBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = rows,
        });
        host.Children.Add(Hint("The section auto-cycles: it shows whichever enabled holiday is currently in season, and hides itself when none match. Per-holiday titles override the section name only while that holiday is active."));
    }

    private static void AddEditorialFields(Dictionary<string, object> config, StackPanel host)
    {
        AddCombo(host, "Subject type", [new Option("director", CollectionText.Get("web.home.rows.variants.options.director", "Director")), new Option("studio", CollectionText.Get("web.home.rows.variants.options.studio", "Studio")),
            new Option("actor", CollectionText.Get("web.home.rows.variants.options.actor", "Actor")), new Option("era", "Era")],
            StringValue(config, "subject_type", "director"), value => config["subject_type"] = value);
        var autoRotate = BoolValue(config, "auto_rotate", !config.ContainsKey("subject"));
        var subject = CollectionText.KeyedPlaceholder(CollectionText.KeyedHeader(new TextBox { Header = "Subject", PlaceholderText = "e.g. Christopher Nolan", Text = StringValue(config, "subject") }, "web.home.addRow.params.subject"), "web.home.addRow.params.subjectPerson");
        var cadence = CreateCombo(CollectionText.Get("web.home.addRow.params.howOften", "Rotation cadence"), [new Option("daily", CollectionText.Get("web.home.addRow.params.everyDay", "Daily")),
            new Option("weekly", CollectionText.Get("web.home.addRow.params.everyWeek", "Weekly (default)")), new Option("monthly", CollectionText.Get("web.home.addRow.params.everyMonth", "Monthly"))],
            StringValue(config, "rotation_cadence", "weekly"));
        var toggle = CollectionText.KeyedContent(new CheckBox { Content = "Auto-rotate", IsChecked = autoRotate }, "web.home.addRow.params.autoRotate");
        void ApplyMode()
        {
            var on = toggle.IsChecked == true;
            config["auto_rotate"] = on;
            cadence.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            subject.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        }
        toggle.Checked += (_, _) => ApplyMode();
        toggle.Unchecked += (_, _) => ApplyMode();
        cadence.SelectionChanged += (_, _) => { if (cadence.SelectedItem is Option option) config["rotation_cadence"] = option.Value; };
        subject.TextChanged += (_, _) => SetOptional(config, "subject", subject.Text);
        host.Children.Add(toggle);
        host.Children.Add(cadence);
        host.Children.Add(subject);
        ApplyMode();
    }

    private static void AddPositiveInteger(StackPanel host, Dictionary<string, object> config,
        string key, string label, string placeholder, string hint)
    {
        var box = new NumberBox
        {
            Header = label,
            PlaceholderText = placeholder,
            Minimum = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        };
        var current = IntValue(config, key);
        if (current > 0) box.Value = current;
        box.ValueChanged += (_, _) =>
        {
            if (double.IsNaN(box.Value) || box.Value < 1 || box.Value != Math.Truncate(box.Value)) config.Remove(key);
            else config[key] = (int)box.Value;
        };
        host.Children.Add(box);
        host.Children.Add(Hint(hint));
    }

    private static void AddOptionalText(StackPanel host, Dictionary<string, object> config,
        string key, string label, string placeholder, string hint)
    {
        var box = new TextBox { Header = label, PlaceholderText = placeholder, Text = StringValue(config, key) };
        box.TextChanged += (_, _) => SetOptional(config, key, box.Text);
        host.Children.Add(box);
        host.Children.Add(Hint(hint));
    }

    private static void AddCombo(StackPanel host, string header, IReadOnlyList<Option> options,
        string selected, Action<string> changed)
    {
        var combo = CreateCombo(header, options, selected);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is Option option)
                changed(option.Value);
        };
        host.Children.Add(combo);
    }

    private static ComboBox CreateCombo(string header, IReadOnlyList<Option> options, string selected)
    {
        var combo = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var option in options) combo.Items.Add(option);
        combo.SelectedItem = combo.Items.OfType<Option>().FirstOrDefault(option => option.Value == selected) ?? combo.Items[0];
        return combo;
    }

    private static string? Validate(RecipeDefinition definition, Dictionary<string, object> config)
    {
        if (definition.Type == "collection")
        {
            var hasCollection = StringValue(config, "library_collection_id").Length > 0 || StringValue(config, "user_collection_id").Length > 0;
            if (!hasCollection) return "Choose a collection before adding this row.";
        }
        if (definition.Type == "collection_posters" && !HomeRowCollections.CanSave(HomeRowCollections.RefsOf(config)))
            return HomeRowText.T("web.home.rows.draft.addCollection");
        if (definition.Type == "seasonal_themed") return SeasonalRowConfiguration.Validate(config, int.MaxValue);
        if (definition.Type == "admin_curated_list" && StringListValue(config, "item_ids").Count == 0)
            return "Add at least one title to the curated list.";
        return null;
    }

    private static int Score(string query, GalleryPreset preset)
    {
        if (string.IsNullOrWhiteSpace(query)) return 1;
        // Search finds a row by its English name or by what the interface shows.
        var score = 0;
        foreach (var (name, description) in new[] { (preset.DisplayName, preset.DescriptionShort), (preset.DisplayNameText, preset.DescriptionShortText) })
        {
            if (name.Equals(query, StringComparison.CurrentCultureIgnoreCase)) score = Math.Max(score, 100);
            else if (name.StartsWith(query, StringComparison.CurrentCultureIgnoreCase)) score = Math.Max(score, 80);
            else if (name.Contains(query, StringComparison.CurrentCultureIgnoreCase)) score = Math.Max(score, 60);
            else if (description.Contains(query, StringComparison.CurrentCultureIgnoreCase)) score = Math.Max(score, 30);
        }
        return score;
    }

    /// <summary>A row kind's English name. A blank row name saves this, so it never follows the interface language.</summary>
    private static string SectionTypeLabel(string type) => type switch
    {
        "recently_added" => "Recently Added",
        "recently_released" => "Recently Released",
        "genre" => "Genre",
        "custom_filter" => "Custom Filter",
        "random" => "Random",
        "continue_watching" => "Continue Watching",
        "recommended_for_you" => "Recommended For You",
        "because_you_watched" => "Because You Watched",
        "similar_users_liked" => "Profiles Like You Enjoyed",
        "taste_match" => "Top Picks Today",
        "next_up" => "Next Up",
        "next_in_series" => "Next in Series",
        "watchlist" => "Watchlist",
        "favorites" => "Favorites",
        "requested_by_you" => "Your requests",
        "recently_requested" => "Recently requested",
        "collection" => "Collection",
        // A row of collections starts as, and falls back to, "Collections": its kind's own name, not the preset's.
        "collection_posters" => HomeRowCollections.DefaultRowName,
        _ => type.Replace('_', ' '),
    };

    private static string FormatFilterValue(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return string.Join(", ", value.EnumerateArray().Select(FormatFilterValue));
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
    }

    private static ContentDialog CreateDialog(XamlRoot xamlRoot, double maxWidth)
    {
        var dialog = new ContentDialog { XamlRoot = xamlRoot };
        dialog.Resources["ContentDialogMaxWidth"] = maxWidth;
        return dialog;
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = ResourceBrush("SecondaryTextBrush"),
    };

    private static TextBlock Hint(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = ResourceBrush("TertiaryTextBrush"),
        TextWrapping = TextWrapping.Wrap,
    };

    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];
    private static Style ResourceStyle(string key) => (Style)Application.Current.Resources[key];

    private static void SetOptional(Dictionary<string, object> config, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) config.Remove(key);
        else config[key] = value.Trim();
    }

    private static string StringValue(Dictionary<string, object> config, string key, string fallback = "")
    {
        if (!config.TryGetValue(key, out var value) || value is null) return fallback;
        if (value is JsonElement json && json.ValueKind == JsonValueKind.String) return json.GetString() ?? fallback;
        return value as string ?? value.ToString() ?? fallback;
    }

    private static bool BoolValue(Dictionary<string, object> config, string key, bool fallback)
    {
        if (!config.TryGetValue(key, out var value) || value is null) return fallback;
        if (value is JsonElement json && json.ValueKind is JsonValueKind.True or JsonValueKind.False) return json.GetBoolean();
        return value is bool boolean ? boolean : fallback;
    }

    private static int IntValue(Dictionary<string, object> config, string key)
    {
        if (!config.TryGetValue(key, out var value) || value is null) return 0;
        if (value is JsonElement json && json.ValueKind == JsonValueKind.Number && json.TryGetInt32(out var parsed)) return parsed;
        return value is IConvertible convertible ? Convert.ToInt32(convertible) : 0;
    }

    private static List<string> StringListValue(Dictionary<string, object> config, string key)
    {
        if (!config.TryGetValue(key, out var value) || value is null) return [];
        if (value is JsonElement json && json.ValueKind == JsonValueKind.Array)
            return json.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToList();
        return value is IEnumerable<string> strings ? strings.ToList() : [];
    }

    private static List<int> IntListValue(Dictionary<string, object> config, string key)
    {
        if (!config.TryGetValue(key, out var value) || value is null) return [];
        if (value is JsonElement json && json.ValueKind == JsonValueKind.Array)
        {
            var ids = new List<int>();
            foreach (var item in json.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number)) ids.Add(number);
                else if (item.ValueKind == JsonValueKind.String && int.TryParse(item.GetString(), out var textId)) ids.Add(textId);
            }
            return ids;
        }
        return value is IEnumerable<int> ints ? ints.ToList() : [];
    }

    private static Dictionary<string, object> DictionaryValue(Dictionary<string, object> config, string key)
    {
        if (!config.TryGetValue(key, out var value) || value is null) return [];
        if (value is Dictionary<string, object> dictionary) return new(dictionary);
        if (value is JsonElement json && json.ValueKind == JsonValueKind.Object)
            return json.EnumerateObject().ToDictionary(property => property.Name, property => (object)(property.Value.GetString() ?? ""));
        return [];
    }

    private sealed record RecipeChoice(RecipeDefinition Definition, GalleryPreset Preset);
    private sealed record ConfigurationDialogResult(bool BackToGallery, RecipeConfigurationResult? Result);
    private sealed record SectionTypeOption(string Type, string Label, string Category)
    {
        public override string ToString() => Category.Length == 0
            ? Label
            : $"{Category.Replace('_', ' ')} — {Label}";
    }
    private sealed record Option(string Value, string Label)
    {
        public override string ToString() => Label;
    }
    private sealed class CollectionOption(string id, string title, string group, string source)
    {
        public string Id { get; } = id;
        public string Title { get; } = title;
        public string Group { get; set; } = group;
        public string Source { get; } = source;
        /// <summary>Every library that shows this collection; the library filter goes by these. Empty on a personal collection.</summary>
        public List<HomeRowCollectionLibrary> Libraries { get; } = [];
        public override string ToString() => Group.Length == 0 ? Title : $"{Title} — {Group}";
    }
}

public sealed record RecipeConfigurationResult(
    string SectionType,
    string Title,
    int ItemLimit,
    bool Featured,
    Dictionary<string, object> Config);
