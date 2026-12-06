using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using static SiloPlayer.Views.Admin.LogsNativeUi;

namespace SiloPlayer.Views.Admin;

/// <summary>The media pieces of the admin issue queue and sheet (official #5910): posters, provider links, files, copy actions.</summary>
public sealed partial class AdminIssuesPage
{
    private readonly Dictionary<string, BitmapImage> _posters = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _posterSlots = new(4, 4);

    /// <summary>
    /// <c>IssuePoster</c>: a 2:3 poster tile with a media-kind icon until the artwork arrives (and when there is none). The artwork
    /// is a signed server path, read under the admin lease; a failed read keeps the tile.
    /// </summary>
    private FrameworkElement IssuePoster(string? url, string kind, double width)
    {
        var height = Math.Round(width * 1.5);
        var fallback = IssueUi.Icon(kind == "movie" ? "film" : "tv", 16, Brush("SecondaryTextBrush"));
        fallback.Opacity = .7;
        fallback.HorizontalAlignment = HorizontalAlignment.Center;
        fallback.VerticalAlignment = VerticalAlignment.Center;
        var tile = new Border
        {
            Width = width, Height = height, CornerRadius = new(6), BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left, Background = Brush("MutedBrush"), BorderBrush = Tint("BorderBrush", .5),
            Child = fallback,
        };
        AutomationProperties.SetAutomationId(tile, "AdminIssuePoster");
        AutomationProperties.SetAccessibilityView(tile, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        if (string.IsNullOrEmpty(url)) return tile;

        void Show(BitmapImage bitmap)
        {
            tile.Background = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill };
            tile.Child = null;
            tile.Tag = "loaded";
        }
        if (_posters.TryGetValue(url, out var cached))
        {
            Show(cached);
            return tile;
        }
        var retired = new CancellationTokenSource();
        var started = false;
        tile.Unloaded += (_, _) => retired.Cancel();
        tile.Loaded += async (_, _) =>
        {
            if (started || _lifetime?.Owner is not { IsCurrent: true } owner) return;
            started = true;
            var acquired = false;
            try
            {
                await _posterSlots.WaitAsync(retired.Token);
                acquired = true;
                if (_posters.TryGetValue(url, out var shared))
                {
                    if (owner.IsCurrent && tile.IsLoaded) Show(shared);
                    return;
                }
                var bytes = await _api.PosterBytesAsync(owner, url, retired.Token);
                if (!owner.IsCurrent || !tile.IsLoaded || retired.IsCancellationRequested) return;
                using var stream = new MemoryStream(bytes);
                using var source = stream.AsRandomAccessStream();
                var bitmap = new BitmapImage { DecodePixelWidth = 160, DecodePixelHeight = 240 };
                await bitmap.SetSourceAsync(source);
                if (!owner.IsCurrent || retired.IsCancellationRequested) return;
                _posters[url] = bitmap;
                if (tile.IsLoaded) Show(bitmap);
            }
            catch (Exception)
            {
                // A poster that cannot be read keeps its media-kind tile. The signed address is never printed.
            }
            finally
            {
                if (acquired) _posterSlots.Release();
            }
        };
        return tile;
    }

    /// <summary>A provider link chip (<c>TMDB 95396</c> with an external-link icon) that opens the title's metadata page.</summary>
    private static Button ProviderChip(AdminIssueProviderLink link)
    {
        var label = Text($"{link.Provider} {link.Id}", 11, true);
        label.FlowDirection = FlowDirection.LeftToRight;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { label, IssueUi.Icon("external-link", 10, Brush("SecondaryTextBrush")) } };
        var chip = new Button
        {
            Content = content, Padding = new(6, 2, 6, 2), MinHeight = 0, MinWidth = 0, CornerRadius = new(6), BorderThickness = new(1),
            BorderBrush = Tint("BorderBrush", .7), Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(chip, "AdminIssueProvider_" + link.Provider);
        AutomationProperties.SetName(chip, T("sheet.openExternal", new { provider = link.Provider, id = link.Id }));
        chip.Click += async (_, _) =>
        {
            if (!ExternalBrowserUrlPolicy.TryGetSafeUri(link.Href, out var uri)) return;
            try { await Windows.System.Launcher.LaunchUriAsync(uri); }
            catch (Exception) { /* The browser could not be opened; nothing to undo. */ }
        };
        return chip;
    }

    /// <summary>The sheet's heading chips: status, category and the title's external provider links.</summary>
    private LogsWrapPanel IssueBadges(AdminIssueDetail detail)
    {
        var badges = new LogsWrapPanel { Spacing = 6, RowSpacing = 6, CenterItemsVertically = true };
        badges.Children.Add(IssueUi.StatusBadge(detail.Status));
        badges.Children.Add(IssueUi.CategoryBadge(detail.Category));
        foreach (var link in AdminIssueSummary.ExternalProviderLinks(detail)) badges.Children.Add(ProviderChip(link));
        return badges;
    }

    /// <summary>Resolve and Dismiss (or Reopen), the copy split button and, at the end, Delete (WebUI <c>border-b bg-muted/20</c> bar).</summary>
    private FrameworkElement IssueActionBar(AdminIssueSheet model, AdminIssueDetail detail)
    {
        var bar = new LogsWrapPanel { Spacing = 8, RowSpacing = 6, CenterItemsVertically = true };
        AutomationProperties.SetAutomationId(bar, "AdminIssueCommands");
        if (detail.Status == "open")
        {
            bar.Children.Add(Small(Command("sheet.resolve", "AdminIssueResolve",
                () => ShowIssuePromptAsync(model, detail, AdminIssueCommand.Resolve), style: "AccentButtonStyle")));
            bar.Children.Add(Small(Command("sheet.dismiss", "AdminIssueDismiss", () => ShowIssuePromptAsync(model, detail, AdminIssueCommand.Dismiss))));
        }
        else if (detail.Status is "resolved" or "dismissed")
            bar.Children.Add(Small(Command("sheet.reopen", "AdminIssueReopen", () => RunIssueActionAsync(model, detail, AdminIssueCommand.Reopen))));
        bar.Children.Add(CopyActions(detail));
        var delete = Small(Command("sheet.delete", "AdminIssueDelete", () => ShowIssuePromptAsync(model, detail, AdminIssueCommand.Delete), style: "GhostButtonStyle"));
        delete.Foreground = ErrorText("").Foreground;
        bar.TrailingActions = delete;
        bar.Children.Add(delete);
        return bar;
    }

    /// <summary>A <c>size="sm"</c> button: 32px high, 12px side padding.</summary>
    private static Button Small(Button button)
    {
        button.MinHeight = 32;
        button.Height = 32;
        button.Padding = new(12, 0, 12, 0);
        button.CornerRadius = new(8);
        button.FontSize = 13;
        return button;
    }

    private FrameworkElement CopyActions(AdminIssueDetail detail)
    {
        var files = detail.Files ?? [];
        var folders = detail.FolderPaths ?? [];
        var paths = AdminIssueSummary.FormatPaths(detail);
        var copiedMark = IssueUi.Icon("check", 14, new SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 185, 129)));
        copiedMark.Visibility = Visibility.Collapsed;
        var mainIcon = IssueUi.Icon("copy", 14, Brush("PrimaryTextBrush"));
        var face = new Grid { Width = 14, Height = 14, Children = { mainIcon, copiedMark } };
        var main = Small(Button("", "AdminIssueCopySummary", "OutlineButtonStyle"));
        main.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { face, new TextBlock { Text = T("sheet.copySummary"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center } },
        };
        AutomationProperties.SetName(main, T("sheet.copySummary"));
        main.CornerRadius = new(8, 0, 0, 8);
        var more = Small(Button("", "AdminIssueCopyMore", "OutlineButtonStyle"));
        more.Content = IssueUi.Icon("chevron-down", 14, Brush("PrimaryTextBrush"));
        AutomationProperties.SetName(more, T("sheet.copyMore"));
        more.Padding = new(8, 0, 8, 0);
        more.MinWidth = 0;
        more.CornerRadius = new(0, 8, 8, 0);
        more.Margin = new(-1, 0, 0, 0);

        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        void Item(string text, string id, Func<Task> run)
        {
            var item = new MenuFlyoutItem { Text = text };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += async (_, _) => await run();
            menu.Items.Add(item);
        }
        Item(T("sheet.copySummary"), "AdminIssueCopySummaryItem", () => CopySummaryAsync());
        Item(T("sheet.copyIssueLink"), "AdminIssueCopyIssueLink", () =>
            CopyAsync(AdminIssueSummary.AbsoluteUrl(AdminIssueSummary.IssueHref(detail.Id), ServerBase()), "sheet.copiedIssueLink"));
        if (!string.IsNullOrEmpty(detail.Target.ContentId))
            Item(T("sheet.copyItemLink"), "AdminIssueCopyItemLink", () =>
                CopyAsync(AdminIssueSummary.AbsoluteUrl(AdminIssueSummary.ItemHref(detail.Target.ContentId), ServerBase()), "sheet.copiedItemLink"));
        if (files.Count > 0)
            Item(T("sheet.copyFilePaths", new { count = files.Count }), "AdminIssueCopyPaths", () => CopyAsync(paths, files.Count > 1 ? "sheet.copiedPaths" : "sheet.copiedPath"));
        else if (folders.Count > 0)
            Item(T("sheet.copyFolderPaths", new { count = folders.Count }), "AdminIssueCopyPaths", () => CopyAsync(paths, folders.Count > 1 ? "sheet.copiedPaths" : "sheet.copiedPath"));
        more.Flyout = menu;
        main.Click += async (_, _) => await CopySummaryAsync();

        async Task CopySummaryAsync()
        {
            if (!await CopyAsync(AdminIssueSummary.Format(detail, IssueUi.MediumDateTime), "sheet.copiedSummary")) return;
            mainIcon.Visibility = Visibility.Collapsed;
            copiedMark.Visibility = Visibility.Visible;
            AutomationProperties.SetItemStatus(main, "copied");
            await Task.Delay(1500);
            mainIcon.Visibility = Visibility.Visible;
            copiedMark.Visibility = Visibility.Collapsed;
            AutomationProperties.SetItemStatus(main, "");
        }

        var split = new StackPanel { Orientation = Orientation.Horizontal, Children = { main, more } };
        return split;
    }

    /// <summary>The address of the server the administrator is signed in to, for links that name this issue or title.</summary>
    private static string? ServerBase() => App.Services.GetService<SiloPlayer.Core.Api.SiloApiClient>()?.BaseUrl;

    private Task<bool> CopyAsync(string text, string confirmKey)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            _toast?.Success(T(confirmKey));
            return Task.FromResult(true);
        }
        catch (Exception)
        {
            _toast?.Error(T("sheet.copyFailed"));
            return Task.FromResult(false);
        }
    }

    /// <summary>One path with its folder muted and its file name emphasised, always left to right, and a copy button.</summary>
    private FrameworkElement PathRow(string path, bool folder)
    {
        var text = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"), FontSize = 12, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FlowDirection = FlowDirection.LeftToRight,
            TextReadingOrder = TextReadingOrder.UseFlowDirection,
        };
        var slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        if (folder || slash < 0 || slash == path.Length - 1)
            text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = path, FontWeight = folder ? FontWeights.Normal : FontWeights.Medium, Foreground = Brush("PrimaryTextBrush") });
        else
        {
            text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = path[..(slash + 1)], Foreground = Brush("SecondaryTextBrush") });
            text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = path[(slash + 1)..], FontWeight = FontWeights.Medium, Foreground = Brush("PrimaryTextBrush") });
        }
        var row = new Grid { ColumnSpacing = 8 };
        if (folder)
        {
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var icon = IssueUi.Icon("folder-open", 14, Brush("SecondaryTextBrush"));
            icon.Margin = new(0, 3, 0, 0);
            icon.VerticalAlignment = VerticalAlignment.Top;
            row.Children.Add(icon);
        }
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(text, folder ? 1 : 0);
        row.Children.Add(text);
        var copy = CopyPathButton(path);
        Grid.SetColumn(copy, folder ? 2 : 1);
        row.Children.Add(copy);
        return row;
    }

    private Button CopyPathButton(string path)
    {
        var mark = IssueUi.Icon("check", 14, new SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 185, 129)));
        mark.Visibility = Visibility.Collapsed;
        var icon = IssueUi.Icon("copy", 14, Brush("SecondaryTextBrush"));
        var button = new Button
        {
            Content = new Grid { Width = 14, Height = 14, Children = { icon, mark } }, Width = 28, Height = 28, MinWidth = 0, MinHeight = 0, Padding = new(0),
            VerticalAlignment = VerticalAlignment.Top, Style = (Style)Application.Current.Resources["GhostButtonStyle"], CornerRadius = new(6),
        };
        AutomationProperties.SetAutomationId(button, "AdminIssueCopyPath");
        AutomationProperties.SetName(button, T("sheet.copyPathFor", new { name = AdminIssueSummary.PathBasename(path) }));
        ToolTipService.SetToolTip(button, T("sheet.copyPath"));
        button.Click += async (_, _) =>
        {
            if (!await CopyAsync(path, "sheet.copiedPath")) return;
            icon.Visibility = Visibility.Collapsed;
            mark.Visibility = Visibility.Visible;
            await Task.Delay(1500);
            icon.Visibility = Visibility.Visible;
            mark.Visibility = Visibility.Collapsed;
        };
        return button;
    }

    /// <summary><c>FilesSection</c>: the files of the reported version (or every current version), else a series or season's folders.</summary>
    private FrameworkElement? FilesSection(AdminIssueDetail issue)
    {
        var files = issue.Files ?? [];
        var folders = issue.FolderPaths ?? [];
        if (files.Count > 0)
        {
            var section = Section("sheet.filesHeading", new { count = files.Count });
            AutomationProperties.SetAutomationId(section, "AdminIssueFiles");
            if (issue.Version == null) section.Children.Add(Text(T("sheet.allCurrentVersions"), 12, true));
            var list = Stack(8);
            foreach (var file in files) list.Children.Add(FileRow(file));
            section.Children.Add(list);
            return section;
        }
        if (folders.Count > 0)
        {
            var section = Section("sheet.foldersHeading", new { count = folders.Count });
            AutomationProperties.SetAutomationId(section, "AdminIssueFolders");
            var list = Stack(8);
            foreach (var folder in folders) list.Children.Add(IssueUi.Card(PathRow(folder, folder: true), new(12)));
            section.Children.Add(list);
            return section;
        }
        return null;
    }

    private FrameworkElement FileRow(AdminIssueFile file)
    {
        var card = Stack(6);
        var hasMeta = !string.IsNullOrEmpty(file.Label) || !string.IsNullOrEmpty(file.LibraryName) || file.FileSize is > 0 || !file.Present;
        if (hasMeta)
        {
            var meta = new LogsWrapPanel { Spacing = 6, RowSpacing = 4, CenterItemsVertically = true };
            if (!string.IsNullOrEmpty(file.Label))
            {
                var label = Text(file.Label, 12);
                label.FontWeight = FontWeights.Medium;
                label.TextReadingOrder = TextReadingOrder.DetectFromContent;
                meta.Children.Add(label);
            }
            if (!string.IsNullOrEmpty(file.LibraryName)) meta.Children.Add(OutlineBadge(file.LibraryName, destructive: false));
            if (file.FileSize is > 0) meta.Children.Add(Text(AdminPreparationPresentation.FormatFileSize(file.FileSize), 12, true));
            if (!file.Present) meta.Children.Add(WithId(OutlineBadge(T("sheet.fileMissing"), destructive: true), "AdminIssueFileMissing"));
            card.Children.Add(meta);
        }
        card.Children.Add(PathRow(file.FilePath, folder: false));
        return IssueUi.Card(card, new(12));
    }

    /// <summary>A small outline badge (<c>text-[0.6875rem]</c>, rounded-md): a library name, or "Missing" in the destructive colour.</summary>
    private static Border OutlineBadge(string label, bool destructive)
    {
        var text = Text(label, 11, !destructive);
        text.TextWrapping = TextWrapping.NoWrap;
        text.LineHeight = 16;
        text.TextReadingOrder = TextReadingOrder.DetectFromContent;
        if (destructive) text.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
        return new Border
        {
            Child = text, CornerRadius = new(6), Padding = new(6, 0, 6, 0), BorderThickness = new(1),
            BorderBrush = destructive ? Tint("ErrorBrush", .4) : Tint("BorderBrush", .8), VerticalAlignment = VerticalAlignment.Center,
        };
    }
}
