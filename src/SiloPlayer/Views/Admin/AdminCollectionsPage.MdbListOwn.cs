using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// "Your lists" in a new server synced list's MDBList picker (official MDBListBrowser with scope "server", silo-server
/// #5534/#5535): the lists of the account that owns the server's MDBList API key, private ones included, read as the
/// acting admin, beside browsing MDBList. Rows and the pick are shared with the personal editor.
/// </summary>
public sealed partial class AdminCollectionsPage
{
    private JsonObject? _mdbListDraft;
    private MDBListPickerView _mdbListView = MDBListPickerView.Own;
    private string? _mdbListPickId;
    private string _ownListsFilter = "";
    private MonitorAuthorityLease? _ownListsOwner;
    private IReadOnlyList<MDBListAccountList>? _serverOwnLists;
    private string? _serverOwnListsError;
    private StackPanel? _mdbListPicker;
    private Action? _refreshMdbListPicker;

    private IReadOnlyList<MDBListAccountList>? ServerOwnLists => ReferenceEquals(_ownListsOwner, Controller.Owner) ? _serverOwnLists : null;
    private bool OffersServerOwnLists => MDBListAccountLists.OffersOwnLists(Controller.Capabilities?.MdblistAccountLists == true, ServerOwnLists);

    private void RenderMdbListPicker(JsonObject draft, JsonObject config)
    {
        if (!ReferenceEquals(_mdbListDraft, draft))
        {
            // A new draft starts on the account's own lists; one picked while browsing reopens there.
            _mdbListDraft = draft; _mdbListPickId = null; _ownListsFilter = "";
            _mdbListView = MDBListAccountLists.InitialView(_mdbListPickId);
        }
        var owner = Controller.Owner!;
        if (Controller.Capabilities?.MdblistAccountLists == true && !ReferenceEquals(_ownListsOwner, owner)) _ = LoadServerOwnListsAsync(owner);
        _mdbListPicker = Stack(12); _contents.Children.Add(_mdbListPicker);
        FillMdbListPicker(draft, config);
    }

    private void FillMdbListPicker(JsonObject draft, JsonObject config)
    {
        var host = _mdbListPicker; if (host == null) return;
        host.Children.Clear();
        var offered = OffersServerOwnLists;
        var showing = MDBListAccountLists.Showing(offered, _mdbListView);
        TextBlock? ownCount = null;
        var viewSwitch = offered ? MdbListViewSwitch(showing, draft, config, out ownCount) : null;
        if (viewSwitch != null) host.Children.Add(viewSwitch);
        Action? refreshRows = null;
        _refreshMdbListPicker = () =>
        {
            // Replace the active view only if an empty account forces a switch from Your lists to Browse.
            if (!OffersServerOwnLists)
            {
                if (showing == MDBListPickerView.Own) FillMdbListPicker(draft, config);
                else if (viewSwitch != null) host.Children.Remove(viewSwitch);
                return;
            }
            if (ownCount != null && ServerOwnLists is { } lists)
            {
                ownCount.Text = CollectionText.Number(lists.Count);
                ownCount.Visibility = Visibility.Visible;
            }
            refreshRows?.Invoke();
        };
        if (showing == MDBListPickerView.Browse) { RenderMdbListSearch(draft, config, host); return; }
        var filter = new TextBox { Text = _ownListsFilter, MaxLength = 256, HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = CollectionText.Get("web.collections.templateGallery.searchOwnLists", "Search your lists") };
        Identify(filter, "CollectionMdbListOwnSearch", CollectionText.Get("web.collections.templateGallery.searchLists", "Search lists"));
        var rows = Stack(0);
        var frame = new Border
        {
            CornerRadius = new(12), BorderThickness = new(1), BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Border), HorizontalAlignment = HorizontalAlignment.Stretch,
            // The page background, as in the personal editor, so the rows' poster boxes stand out from the card.
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBackgroundBrush"],
            Child = new ScrollViewer { Content = rows, MaxHeight = 420, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
        };
        AutomationIdOf(frame, "CollectionMdbListOwnLists");
        void Fill()
        {
            rows.Children.Clear();
            var heading = new TextBlock { FontSize = 13, Margin = new(14, 12, 14, 4), TextWrapping = TextWrapping.Wrap };
            heading.Inlines.Add(new Run { Text = CollectionText.Get("web.collections.copy.yourMdblistLists", "Your MDBList lists"), FontWeight = FontWeights.SemiBold });
            heading.Inlines.Add(new Run { Text = " " });
            heading.Inlines.Add(new Run { Text = CollectionText.Get("web.collections.copy.yourMdblistListsServerHelp", "From the account that owns the server's MDBList API key, private ones too"), Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Muted) });
            rows.Children.Add(heading);
            var query = filter.Text.Trim();
            var lists = ServerOwnLists;
            var shown = MDBListAccountLists.Filter(lists ?? [], query);
            var picked = CollectionImportPolicy.CleanMDBListLink(config["url"]?.ToString());
            foreach (var list in shown)
            {
                var feed = MDBListAccountLists.Feed(list);
                var pickId = MDBListAccountLists.PickId(list);
                var row = CollectionPickRow.Create(list, picked == feed, "server-mdblist-own-" + GetHashCode());
                AutomationIdOf(row, "CollectionMdbListOwnPick_" + list.Url);
                row.Checked += (_, _) =>
                {
                    if (string.Equals(Controller.MdbListTypedLink, feed, StringComparison.Ordinal) && _mdbListPickId == pickId) return;
                    Controller.SetMdbListLink(feed);
                    // A pick fills the name only where nothing was typed; an account list has no description.
                    if (string.IsNullOrWhiteSpace(draft["title"]?.ToString())) draft["title"] = list.Name;
                    _mdbListPickId = pickId;
                    RenderEditor();
                };
                rows.Children.Add(row);
            }
            TextBlock Line(string text, bool error = false)
            {
                var line = Text(text, 13, !error); line.Margin = new(14, 10, 14, 10);
                if (error) line.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Red500);
                return line;
            }
            if (_serverOwnListsError != null && ReferenceEquals(_ownListsOwner, Controller.Owner))
                rows.Children.Add(Line(CollectionText.Get("web.collections.templateGallery.accountListsFailed", "Couldn't load your MDBList lists. " + _serverOwnListsError, ("detail", _serverOwnListsError)).Trim(), true));
            else if (lists == null)
                rows.Children.Add(Line(CollectionText.Get("web.collections.templateGallery.loadingOwnLists", "Loading your lists…")));
            else if (query.Length > 0 && shown.Count == 0)
                rows.Children.Add(Line(CollectionText.Get("web.collections.templateGallery.noOwnMatches", $"None of your lists match “{query}”.", ("query", query))));
        }
        filter.TextChanged += (_, _) => { _ownListsFilter = filter.Text; Fill(); };
        refreshRows = Fill;
        Fill();
        host.Children.Add(filter); host.Children.Add(frame);
    }

    /// <summary>Your lists (lock and count) or Browse MDBList.</summary>
    private Border MdbListViewSwitch(MDBListPickerView showing, JsonObject draft, JsonObject config, out TextBlock? ownCount)
    {
        ownCount = null;
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var view in new[] { MDBListPickerView.Own, MDBListPickerView.Browse })
        {
            var selected = view == showing;
            var label = view == MDBListPickerView.Own ? CollectionText.Get("web.collections.templateGallery.viewOwnLists", "Your lists") : CollectionText.Get("web.collections.templateGallery.viewBrowse", "Browse MDBList");
            var foreground = AdminMonitorUi.Solid(selected ? AdminMonitorUi.Foreground : AdminMonitorUi.Muted);
            object content = label;
            if (view == MDBListPickerView.Own)
            {
                var own = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var icon = WebUiIcon.Create("lock", 14, foreground); icon.VerticalAlignment = VerticalAlignment.Center; own.Children.Add(icon);
                own.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
                var lists = ServerOwnLists;
                ownCount = new TextBlock
                {
                    Text = lists == null ? "" : CollectionText.Number(lists.Count), Visibility = lists == null ? Visibility.Collapsed : Visibility.Visible,
                    Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Muted), VerticalAlignment = VerticalAlignment.Center,
                };
                own.Children.Add(ownCount);
                content = own;
            }
            var button = new Button
            {
                Content = content, MinHeight = 32, Height = 32, Padding = new(12, 0, 12, 0), CornerRadius = new(8), FontSize = 13, BorderThickness = new(selected ? 1 : 0),
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Medium, Foreground = foreground,
                Background = selected ? AdminMonitorUi.Solid(AdminMonitorUi.Surface) : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Border),
            };
            Identify(button, view == MDBListPickerView.Own ? "CollectionMdbListViewOwn" : "CollectionMdbListViewBrowse", label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, selected ? "Selected" : "");
            button.Click += (_, _) => { if (_mdbListView == view) return; _mdbListView = view; FillMdbListPicker(draft, config); };
            tabs.Children.Add(button);
        }
        var group = new Border { Child = tabs, Padding = new(4), CornerRadius = new(10), HorizontalAlignment = HorizontalAlignment.Left, Background = AdminMonitorUi.Solid(AdminMonitorUi.Border, .45) };
        Identify(group, "CollectionMdbListViews", CollectionText.Get("web.collections.templateGallery.listViews", "Lists to show"));
        return group;
    }

    private async Task LoadServerOwnListsAsync(MonitorAuthorityLease owner)
    {
        _ownListsOwner = owner; _serverOwnLists = null; _serverOwnListsError = null;
        try
        {
            var response = await _api.MdbListAccountListsAsync(owner, owner.Token);
            if (!ReferenceEquals(_ownListsOwner, owner) || !Current(owner)) return;
            _serverOwnLists = response.Items;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error)
        {
            if (!ReferenceEquals(_ownListsOwner, owner) || !Current(owner)) return;
            _serverOwnListsError = AdminCollectionsController.Message(error);
        }
        if (Controller.Draft is { } draft && ReferenceEquals(draft, _mdbListDraft) && _mdbListPicker != null && _contents.Children.Contains(_mdbListPicker))
            _refreshMdbListPicker?.Invoke();
    }

    private static void AutomationIdOf(DependencyObject control, string id) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(control, id);
}
