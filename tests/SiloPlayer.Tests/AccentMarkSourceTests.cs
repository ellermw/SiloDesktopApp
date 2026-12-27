namespace SiloPlayer.Tests;

/// <summary>Official #5729: borders, rings and selected-state outlines draw the accent's mark variant; filled surfaces keep the accent.</summary>
public sealed class AccentMarkSourceTests
{
    private static string Source(params string[] path) => File.ReadAllText(Path.Combine(new[] { TestRepository.Root, "src", "SiloPlayer" }.Concat(path).ToArray()));

    [Fact]
    public void The_theme_defines_the_mark_resource_and_the_focus_ring_follows_the_ring_token()
    {
        var theme = Source("Themes", "DarkTheme.xaml");
        Assert.Contains("x:Key=\"AccentMarkColor\"", theme);
        Assert.Contains("x:Key=\"AccentMarkBrush\"", theme);
        Assert.Contains("<Setter Property=\"FocusVisualPrimaryBrush\" Value=\"{StaticResource RingBrush}\" />", theme);

        var service = Source("Services", "ThemeService.cs");
        Assert.Contains("[\"primary-mark\"] = (\"AccentMarkBrush\", \"AccentMarkColor\")", service);
        Assert.Contains("primary-mark-high-contrast", service);
        Assert.Contains("[\"Accent\", \"AccentMark\", \"Ring\"", service);
    }

    [Theory]
    [InlineData("Controls/LandscapeCard.xaml", "BorderBrush=\"{StaticResource AccentMarkBrush}\"")]
    [InlineData("Controls/MatchItemDialog.xaml.cs", "rowBtn.BorderBrush = (SolidColorBrush)Application.Current.Resources[\"AccentMarkBrush\"]")]
    [InlineData("Views/SettingsPage.xaml.cs", "? (Brush)Application.Current.Resources[\"AccentMarkBrush\"]")]
    [InlineData("Controls/FarmAvatarPicker.cs", "var ring = new Ellipse { Stroke = Brush(\"AccentMarkBrush\")")]
    [InlineData("Controls/FarmAvatarPicker.cs", "ring.Opacity = chosen ? 1 : hovered ? 0.5 : 0;")]
    [InlineData("Views/HistoryPage.xaml.cs", "card.BorderBrush = (Brush)Application.Current.Resources[selected ? \"AccentMarkBrush\"")]
    [InlineData("Views/Dialogs/EditMetadataDialog.cs", "button.BorderBrush = Brush(\"AccentMarkBrush\")")]
    [InlineData("Views/WatchTogetherRoomPage.Picker.cs", "row.BorderBrush = picked ? (Brush)Application.Current.Resources[\"AccentMarkBrush\"]")]
    public void A_selected_state_outline_uses_the_mark(string file, string snippet)
        => Assert.Contains(snippet, Source(file.Split('/')).ReplaceLineEndings("\n"));

    [Fact]
    public void The_theme_defines_the_text_resource_and_links_take_it()
    {
        var theme = Source("Themes", "DarkTheme.xaml");
        Assert.Contains("x:Key=\"AccentTextColor\"", theme);
        Assert.Contains("x:Key=\"AccentTextBrush\"", theme);
        Assert.Contains("x:Key=\"HyperlinkButtonForeground\" Color=\"{StaticResource AccentTextColor}\"", theme);

        var service = Source("Services", "ThemeService.cs");
        Assert.Contains("[\"primary-text\"] = (\"AccentTextBrush\", \"AccentTextColor\")", service);
        Assert.Contains("primary-text-high-contrast", service);
    }

    /// <summary>Official <c>text-primary</c> draws <c>--primary-text</c>: no XAML text or icon takes the raw accent.</summary>
    [Fact]
    public void No_XAML_text_or_icon_takes_the_raw_accent()
    {
        var app = Path.Combine(TestRepository.Root, "src", "SiloPlayer");
        var raw = new[] { "Controls", "Views", "Themes" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(app, folder), "*.xaml", SearchOption.AllDirectories))
            .Append(Path.Combine(app, "MainWindow.xaml"))
            .Where(file =>
            {
                var xaml = File.ReadAllText(file);
                return xaml.Contains("Foreground=\"{StaticResource AccentBrush}\"", StringComparison.Ordinal)
                    || xaml.Contains("Property=\"Foreground\" Value=\"{StaticResource AccentBrush}\"", StringComparison.Ordinal);
            })
            .Select(file => Path.GetRelativePath(app, file))
            .ToList();
        Assert.Empty(raw);
    }

    [Theory]
    [InlineData("Controls/DownloadRow.cs", "\"ready\" => Theme(\"AccentTextBrush\")")]
    [InlineData("Controls/EpisodeCardCaption.cs", "current ? \"AccentTextBrush\"")]
    [InlineData("Controls/LandscapeCard.xaml.cs", "BadgeText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[\"AccentTextBrush\"]")]
    [InlineData("Views/ItemDetailPage.SeriesCards.cs", "Foreground = upcoming ? SeriesBrush(\"AccentTextBrush\")")]
    [InlineData("Controls/AdminMonitorUi.cs", "text.Foreground = Solid(hot ? PrimaryText : rest)")]
    public void Accent_text_drawn_from_code_takes_the_text_variant(string file, string snippet)
        => Assert.Contains(snippet, Source(file.Split("/".ToCharArray())));

    [Fact]
    public void Filled_accent_surfaces_keep_the_stored_accent()
        => Assert.Contains("Background=\"{StaticResource AccentBrush}\"", Source("MainWindow.xaml"));
}
