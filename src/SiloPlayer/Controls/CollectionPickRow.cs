using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Collections;

namespace SiloPlayer.Controls;

internal static class CollectionPickRow
{
    internal static RadioButton Create(CollectionTemplate template, bool selected, string group)
    {
        var posterUrl = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SiloPlayer.Core.Api.SiloApiClient>(App.Services).ResolveServerUrl(template.PosterPath);
        FrameworkElement posterChild = string.IsNullOrWhiteSpace(posterUrl) ? new TextBlock { Text = template.Icon, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } : new Image { Stretch = Stretch.UniformToFill, Source = (ImageSource)new SiloPlayer.Converters.UrlToImageSourceConverter().Convert(posterUrl, typeof(ImageSource), null!, "") };
        var tag = template.Source switch { "mdblist" => "MDBLIST", "tmdb" or "tmdb_list" => "TMDB", _ => null };
        var media = template.MediaKind switch
        {
            "movie" => SiloPlayer.Helpers.CollectionText.Get("web.collections.templates.mediaKind.movie", "Movies"),
            "series" or "tv" => SiloPlayer.Helpers.CollectionText.Get("web.collections.templates.mediaKind.tv", "TV"),
            "mixed" => SiloPlayer.Helpers.CollectionText.Get("web.collections.templates.mediaKind.mixed", "Movies + TV"),
            _ => "",
        };
        var meta = string.Join(" · ", new[] { media, template.DefaultLimit > 0 ? SiloPlayer.Helpers.CollectionText.Titles(template.DefaultLimit) : "", string.IsNullOrWhiteSpace(template.DefaultSyncSchedule) ? "" : Schedule(template.DefaultSyncSchedule) }.Where(value => value.Length > 0));
        return Row(template.Title, tag, posterChild, meta, selected, group);
    }

    /// <summary>
    /// One of the MDBList account's own or liked lists (official MDBListBrowser): a Private tag and a lock poster for a
    /// private list, and Liked · kind · title count beneath. Shared by the personal and the server collection editors.
    /// </summary>
    internal static RadioButton Create(MDBListAccountList list, bool selected, string group)
    {
        FrameworkElement? posterChild = null;
        if (list.Private)
        {
            posterChild = WebUiIcon.Create("lock", 14, (Brush)Application.Current.Resources["SecondaryTextBrush"]);
            posterChild.HorizontalAlignment = HorizontalAlignment.Center; posterChild.VerticalAlignment = VerticalAlignment.Center;
        }
        var tag = list.Private ? SiloPlayer.Core.Localization.AppStrings.Uppercase(SiloPlayer.Helpers.CollectionText.Get("web.collections.templateGallery.listPrivate", "Private")) : null;
        return Row(list.Name, tag, posterChild, AccountListMeta(list), selected, group);
    }

    /// <summary>"Liked" for a list the account only liked, the kind when it holds one, and its title count.</summary>
    internal static string AccountListMeta(MDBListAccountList list) => string.Join(" · ", new[]
    {
        list.Owned ? "" : SiloPlayer.Helpers.CollectionText.Get("web.collections.templateGallery.listLiked", "Liked"),
        list.MediaTypes is [var only] ? SiloPlayer.Helpers.CollectionText.Get("web.collections.templateGallery.listKind", only == "movie" ? "Movies" : "TV", ("kind", only)) : "",
        SiloPlayer.Helpers.CollectionText.Titles(list.Items),
    }.Where(value => value.Length > 0));

    private static RadioButton Row(string titleText, string? tag, FrameworkElement? posterChild, string meta, bool selected, string group)
    {
        var columns = new Grid { ColumnSpacing = 12 };
        columns.ColumnDefinitions.Add(new() { Width = new(30) }); columns.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var poster = new Border { Width = 30, Height = 45, CornerRadius = new(5), Background = (Brush)Application.Current.Resources["MutedBrush"], Child = posterChild };
        poster.Loaded += (_, _) => ClipPoster(poster);
        var copy = new StackPanel { Spacing = 2 };
        // Left-aligned with a star name column: the name takes only what it needs, the tag sits right after it, and a long
        // name is measured against the row width and ends in an ellipsis (official truncate + shrink-0 tag).
        var heading = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
        heading.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = new TextBlock { Text = titleText, FontSize = 14.5, LineHeight = 21.75, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextReadingOrder = TextReadingOrder.DetectFromContent };
        heading.Children.Add(title);
        if (tag != null)
        {
            var badge = new Border { Padding = new(6, 1, 6, 1), CornerRadius = new(4), Background = (Brush)Application.Current.Resources["MutedBrush"], VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = tag, FontSize = 10.5, FontWeight = FontWeights.SemiBold, CharacterSpacing = 25, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] } };
            Grid.SetColumn(badge, 1); heading.Children.Add(badge);
        }
        copy.Children.Add(heading);
        copy.Children.Add(new TextBlock { Text = meta, FontSize = 12.5, LineHeight = 18.75, Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"], TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(copy, 1); columns.Children.Add(poster); columns.Children.Add(copy);
        var row = new RadioButton { Content = columns, IsChecked = selected, GroupName = group, Padding = new(14, 10, 14, 10), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        row.Template = (ControlTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="RadioButton">
              <Grid x:Name="Root">
                <VisualStateManager.VisualStateGroups>
                  <VisualStateGroup x:Name="CommonStates">
                    <VisualState x:Name="Normal" />
                    <VisualState x:Name="PointerOver"><VisualState.Setters><Setter Target="Hover.Opacity" Value="0.6" /></VisualState.Setters></VisualState>
                    <VisualState x:Name="Pressed"><VisualState.Setters><Setter Target="Hover.Opacity" Value="0.6" /></VisualState.Setters></VisualState>
                    <VisualState x:Name="Disabled"><VisualState.Setters><Setter Target="Root.Opacity" Value="0.5" /></VisualState.Setters></VisualState>
                  </VisualStateGroup>
                  <VisualStateGroup x:Name="CheckStates">
                    <VisualState x:Name="Unchecked" />
                    <VisualState x:Name="Checked"><VisualState.Setters><Setter Target="CheckedSurface.Opacity" Value="1" /><Setter Target="Indicator.Opacity" Value="1" /><Setter Target="Dot.Opacity" Value="1" /><Setter Target="Dot.BorderBrush" Value="{StaticResource PrimaryTextBrush}" /></VisualState.Setters></VisualState>
                    <VisualState x:Name="Indeterminate" />
                  </VisualStateGroup>
                </VisualStateManager.VisualStateGroups>
                <Border Background="Transparent" />
                <Border x:Name="Hover" Background="{StaticResource AccentBackgroundBrush}" Opacity="0" />
                <Border x:Name="CheckedSurface" Background="{StaticResource AccentBackgroundBrush}" Opacity="0" />
                <Grid Padding="{TemplateBinding Padding}" ColumnSpacing="12">
                  <Grid.ColumnDefinitions><ColumnDefinition Width="18" /><ColumnDefinition Width="*" /></Grid.ColumnDefinitions>
                  <Border x:Name="Dot" Width="18" Height="18" CornerRadius="9" BorderThickness="1.5" BorderBrush="{StaticResource SecondaryTextBrush}" Opacity="0.7" VerticalAlignment="Center">
                    <Ellipse x:Name="Indicator" Width="8" Height="8" Fill="{StaticResource PrimaryTextBrush}" Opacity="0" />
                  </Border>
                  <ContentPresenter Grid.Column="1" Content="{TemplateBinding Content}" HorizontalContentAlignment="Stretch" VerticalContentAlignment="Center" />
                </Grid>
              </Grid>
            </ControlTemplate>
            """);
        AutomationProperties.SetName(row, titleText); AutomationProperties.SetHelpText(row, string.Join(" · ", new[] { tag, meta }.Where(value => !string.IsNullOrEmpty(value)))); return row;
    }
    private static string Schedule(string cron)
    {
        var fields = cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // "syncs daily" and the like, in the interface language; the cron itself is only read.
        string Syncs(string kind) => SiloPlayer.Helpers.CollectionText.Get("web.collections.templateGallery.syncs", "syncs " + (kind == "other" ? "on schedule" : kind), ("schedule", kind));
        if (fields.Length != 5) return Syncs("other");
        if (System.Text.RegularExpressions.Regex.IsMatch(fields[1], @"^\*/\d+$") && int.TryParse(fields[1][2..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var hours))
            return SiloPlayer.Helpers.CollectionText.Get("web.collections.templateGallery.syncsEveryHours", $"syncs every {fields[1][2..]} hours", ("count", hours), ("hours", SiloPlayer.Helpers.CollectionText.Number(hours)));
        if (fields[1] == "*") return Syncs("hourly");
        if (fields[2] == "1" && fields[3] == "*") return Syncs("monthly");
        if (fields[2] == "*" && fields[3] == "*" && fields[4] == "*") return Syncs("daily");
        return Syncs(fields[2] == "*" && fields[3] == "*" ? "weekly" : "other");
    }
    private static void ClipPoster(Border poster)
    {
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(poster);
        var geometry = visual.Compositor.CreateRoundedRectangleGeometry(); geometry.Size = new(30, 45); geometry.CornerRadius = new(5);
        visual.Clip = visual.Compositor.CreateGeometricClip(geometry);
    }
}
