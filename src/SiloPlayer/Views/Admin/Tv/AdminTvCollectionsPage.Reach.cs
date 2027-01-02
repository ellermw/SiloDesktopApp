using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;
using TvUi = SiloPlayer.Views.Admin.Tv.AdminTvCollectionsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>"Who has access": the permissions that let someone watch the collection, before ratings and profile rules (WebUI <c>TvWhoCanWatch.tsx</c>).</summary>
public sealed partial class AdminTvCollectionsPage
{
    private AdminTvCollectionSection _reach = null!;
    private Border _reachPanel = null!, _reachEveryone = null!, _reachBar = null!, _reachFrame = null!;
    private AdminTvCollectionRetry _reachFailed = null!;
    private StackPanel _reachShown = null!;
    private TextBlock _reachEveryoneText = null!, _reachEmpty = null!, _reachChannels = null!, _reachMoreFailed = null!;
    private AdminTvCollectionList<AdminTvCollectionReachView> _reachRows = null!;
    private Button _reachMore = null!;
    /// <summary>What the box over the list says now.</summary>
    private string? _reachNotice;

    private void BuildReach()
    {
        _reachNotice = null;
        _reachBar = Kit.Decorative(AdminSettingsUi.Skeleton(48));
        _reachFailed = new("TvCollectionReachFailed", _touch, () => { if (_editor?.Reach is { } reach) _ = reach.ReadAgainAsync(); }, Text.T("access.reach.loadFailed"), "common.tryAgain");
        _reachEveryoneText = Kit.Named(Kit.Text("", muted: true), "TvCollectionReachEveryone");
        _reachEveryone = new Border { Child = _reachEveryoneText, Padding = new(12, 8, 12, 8), CornerRadius = new(Kit.RadiusLg), Background = Ui.Solid(Ui.ColorOf("MutedBrush", Ui.Surface), .4) };
        _reachEmpty = Kit.Text("", muted: true);
        _reachRows = new(() => new AdminTvCollectionReachView());
        _reachFrame = Kit.Named(TvUi.ListFrame(_reachRows.Root), "TvCollectionReachList", Text.T("access.reach.title"));
        _reachFrame.CornerRadius = new(Kit.RadiusLg);
        _reachChannels = Kit.Text("", 12, muted: true);
        _reachMoreFailed = TvUi.Problem("TvCollectionReachMoreFailed");
        _reachMore = _touch.Add(Kit.Action("", "TvCollectionReachMore", height: 36));
        _reachMore.HorizontalAlignment = HorizontalAlignment.Left;
        _reachMore.Click += (_, _) => { if (_editor?.Reach is { } reach) _ = reach.ReadMoreAsync(); };
        _reachShown = new StackPanel
        {
            Spacing = 12, Children = { _reachEveryone, Kit.Text(Text.T("access.reach.limits"), muted: true), _reachEmpty, _reachFrame, _reachChannels, _reachMoreFailed, _reachMore },
        };
        _reach = new(Text.T("access.reach.title"), "TvCollectionReach", 14, new StackPanel { Padding = new(4, 0, 4, 0), Children = { _reachBar, _reachFailed.Root, _reachShown } }, AutomationHeadingLevel.Level2)
        {
            // It is drawn at once: it does not open on what it had before.
            Opened = () => { _editor?.OpenReach(); Draw(); },
        };
        _reachPanel = Kit.Named(Kit.Panel(_reach.Root, Kit.Radius2Xl, 16), "TvCollectionReachPanel", Text.T("access.reach.title"));
        Kit.Show(_reachPanel, false);
        _editorParts.Children.Add(_reachPanel);
    }

    private void DrawReach(AdminTvCollectionEditorController editor)
    {
        // After the page was made again under it, it is asked for again.
        if (_reach.IsOpen && editor.Reach == null) editor.OpenReach();
        _reach.Show(editor.Reach?.Summary ?? "");
        if (!_reach.IsOpen || editor.Reach is not { } reach) return;
        Kit.Show(_reachBar, reach.IsLoading);
        _reachFailed.Show(reach.Failed);
        var shown = !reach.IsLoading && !reach.Failed;
        Kit.Show(_reachShown, shown);
        if (!shown) return;
        SayEveryone(reach);
        Kit.Show(_reachEmpty, reach.EmptyText != null);
        Kit.SetText(_reachEmpty, reach.EmptyText ?? "");
        var rows = reach.Rows;
        Kit.Show(_reachFrame, rows.Count > 0);
        // Two may have the same name: a row is known by its place then.
        _reachRows.Show([.. rows.Select((row, at) => at + "\n" + row.Subject)], (view, at) => view.Show(rows[at], first: at == 0));
        Kit.Show(_reachChannels, reach.ChannelsText != null);
        Kit.SetText(_reachChannels, reach.ChannelsText ?? "");
        TvUi.Say(_reachMoreFailed, reach.MoreFailed ? Text.T("access.reach.moreFailed") : null);
        Kit.Show(_reachMore, reach.HasMore || reach.MoreFailed);
        Kit.Relabel(_reachMore, reach.MoreLabel);
        _reachMore.IsEnabled = !reach.IsReadingMore;
    }

    /// <summary>That it is open to everyone, with the words that open the access mode; the same words without a link while that page is not there.</summary>
    private void SayEveryone(AdminTvCollectionReach reach)
    {
        var notice = reach.EveryoneNotice;
        Kit.Show(_reachEveryone, notice != null);
        var words = notice == null ? null : string.Concat(notice.Select(part => part.Text));
        if (notice == null || words == _reachNotice) return;
        _reachNotice = words;
        _reachEveryoneText.Inlines.Clear();
        foreach (var (part, tag) in notice)
        {
            if (tag == null || !CanOpen(AdminTvCollectionLinks.AccessSettings)) { _reachEveryoneText.Inlines.Add(new Run { Text = part }); continue; }
            var link = new Hyperlink { Foreground = Kit.Ink, UnderlineStyle = UnderlineStyle.Single };
            link.Inlines.Add(new Run { Text = part });
            link.Click += (_, _) => Go(AdminTvCollectionLinks.AccessSettings);
            _reachEveryoneText.Inlines.Add(link);
        }
    }
}

/// <summary>Someone who may watch: who, whether all of it, and through which permissions.</summary>
internal sealed class AdminTvCollectionReachView : Grid
{
    private readonly TextBlock _subject = TvUi.FromContent(Kit.Text("", medium: true));
    private readonly TextBlock _extent = Kit.Text("", 12, muted: true, wrap: false);
    private readonly TextBlock _via = TvUi.FromContent(Kit.Text("", 12, muted: true));

    internal AdminTvCollectionReachView()
    {
        BorderBrush = Kit.Line;
        Padding = new(12, 8, 12, 8);
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head.Children.Add(_subject);
        Grid.SetColumn(_extent, 1);
        head.Children.Add(_extent);
        Children.Add(new StackPanel { Spacing = 2, Children = { head, _via } });
    }

    internal void Show(AdminTvCollectionReachRow row, bool first)
    {
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        Kit.SetText(_subject, row.Subject);
        Kit.SetText(_extent, row.Extent ?? "");
        Kit.SetText(_via, row.Via);
        AutomationProperties.SetName(this, string.Join(Text.Separator, new[] { row.Subject, row.Extent, row.Via }.OfType<string>()));
    }
}
