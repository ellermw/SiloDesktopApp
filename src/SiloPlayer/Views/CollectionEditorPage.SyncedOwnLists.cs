using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

/// <summary>
/// "Your lists" in the MDBList tab of a new synced list (official MDBListBrowser, silo-server #5534/#5535): the
/// profile's own MDBList lists, private ones included, beside browsing popular picks and MDBList search.
/// </summary>
public sealed partial class CollectionEditorPage
{
    private MDBListPickerView _mdblistView = MDBListPickerView.Own;
    private IReadOnlyList<MDBListAccountList>? _ownLists;
    private string? _ownListsError;
    private bool _ownListsLoading;
    private int _ownListsGeneration;
    private readonly Border _mdblistViewSwitch = new() { Padding = new(4), CornerRadius = new(10), HorizontalAlignment = HorizontalAlignment.Left };
    private RadioButton? _ownListsTab, _browseListsTab;
    private readonly Border _connectOwnLists = new() { Padding = new(12, 10, 12, 10), CornerRadius = new(12) };
    private readonly TextBlock _connectOwnListsText = new() { FontSize = 13, LineHeight = 19.5, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _syncedLinkHelp = new() { FontSize = 12.5, LineHeight = 18.75, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _searchOffNote = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private WatchProvidersApi? _watchProviders;

    private bool MdblistBrowsing => _syncedSource != "mdblist" ||
        MDBListAccountLists.Showing(MDBListAccountLists.OffersOwnLists(_creationCapabilities?.MdblistAccountLists == true, _ownLists), _mdblistView) == MDBListPickerView.Browse;

    /// <summary>Adds the connect note and the view switch above the search box, and the private-list help under the link.</summary>
    private void BuildMdblistAccountUi()
    {
        _mdblistView = MDBListAccountLists.InitialView(_syncedPick?.Id);
        _connectOwnLists.Background = CurrentBrush("SurfaceBrush");
        var lockIcon = WebUiIcon.Create("lock", 16, CurrentBrush("SecondaryTextBrush")); lockIcon.VerticalAlignment = VerticalAlignment.Top; lockIcon.Margin = new(0, 2, 0, 0);
        var connect = new Grid { ColumnSpacing = 10 }; connect.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); connect.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Grid.SetColumn(_connectOwnListsText, 1); connect.Children.Add(lockIcon); connect.Children.Add(_connectOwnListsText);
        _connectOwnLists.Child = connect;
        var ownTab = _ownListsTab = SyncedSourceTab(CollectionText.Get("web.collections.templateGallery.viewOwnLists", "Your lists"), _mdblistView == MDBListPickerView.Own);
        var browseTab = _browseListsTab = SyncedSourceTab(CollectionText.Get("web.collections.templateGallery.viewBrowse", "Browse MDBList"), _mdblistView == MDBListPickerView.Browse);
        foreach (var (tab, view) in new[] { (ownTab, MDBListPickerView.Own), (browseTab, MDBListPickerView.Browse) })
        {
            // Not the source tabs' group: a view never unchecks MDBList.
            tab.GroupName = "mdblist-view-" + GetHashCode(); tab.Height = 32; tab.Padding = new(12, 0, 12, 0);
            tab.Checked += async (_, _) =>
            {
                if (_mdblistView == view) return;
                _mdblistView = view;
                if (view == MDBListPickerView.Browse && _listSearch.Text.Trim().Length > 0) await SearchSyncedListsAsync();
                else { _listSearchDebounce?.Cancel(); RenderSyncedSource(); }
            };
        }
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { ownTab, browseTab } };
        _mdblistViewSwitch.Background = CurrentBrush("SurfaceBrush"); _mdblistViewSwitch.Child = tabs;
        AutomationProperties.SetName(_mdblistViewSwitch, CollectionText.Get("web.collections.templateGallery.listViews", "Lists to show"));
        _listSearchPanel.Children.Insert(0, _mdblistViewSwitch);
        _listSearchPanel.Children.Insert(0, _connectOwnLists);
        _syncedLinkHelp.Foreground = CurrentBrush("SecondaryTextBrush");
        _syncedLinkField?.Children.Add(_syncedLinkHelp);
        _watchProviders = App.Services.GetService<WatchProvidersApi>();
        if (_watchProviders != null) { _watchProviders.ConnectionsChanged -= WatchProviderConnectionsChanged; _watchProviders.ConnectionsChanged += WatchProviderConnectionsChanged; }
    }

    private void DetachWatchProviderSignal()
    {
        if (_watchProviders != null) _watchProviders.ConnectionsChanged -= WatchProviderConnectionsChanged;
    }

    // A connection can turn mdblist_account_lists on or off: read the capabilities and the lists again.
    private void WatchProviderConnectionsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(async () =>
    {
        if (!_editorActive || !_newSynced) return;
        var client = App.Services.GetRequiredService<SiloApiClient>(); var context = client.CaptureContext();
        try
        {
            var capabilities = await App.Services.GetRequiredService<CollectionsApi>().GetCollectionCapabilitiesAsync();
            if (!_editorActive || !_newSynced || !client.IsCurrentContext(context)) return;
            _creationCapabilities = capabilities;
        }
        catch (Exception) { return; }
        _ownLists = null; RenderSyncedSource(); await LoadOwnListsAsync();
    });

    /// <summary>Reads the profile's MDBList lists when its capabilities offer them.</summary>
    private async Task LoadOwnListsAsync()
    {
        var generation = ++_ownListsGeneration;
        if (_creationCapabilities?.MdblistAccountLists != true) { _ownLists = null; _ownListsError = null; _ownListsLoading = false; return; }
        var client = App.Services.GetRequiredService<SiloApiClient>(); var context = client.CaptureContext();
        _ownListsLoading = true; _ownListsError = null; RenderSyncedSource();
        try
        {
            var response = await App.Services.GetRequiredService<CollectionsApi>().GetMyMDBListListsAsync();
            if (generation != _ownListsGeneration || !_editorActive || !_newSynced || !client.IsCurrentContext(context)) return;
            _ownLists = response.Items;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error)
        {
            if (generation != _ownListsGeneration || !_editorActive || !_newSynced || !client.IsCurrentContext(context)) return;
            _ownLists = null; _ownListsError = CollectionText.Problem(error);
        }
        finally { if (generation == _ownListsGeneration) _ownListsLoading = false; }
        RenderSyncedSource();
    }

    /// <summary>The switch, the connect note, the search box's wording and state, and the link help for the view on screen.</summary>
    private void UpdateMdblistViewControls()
    {
        var mdblist = _syncedSource == "mdblist";
        var capabilities = _creationCapabilities;
        var offered = mdblist && MDBListAccountLists.OffersOwnLists(capabilities?.MdblistAccountLists == true, _ownLists);
        var browsing = MdblistBrowsing; var searchEnabled = capabilities?.MdblistSearch == true;
        _mdblistViewSwitch.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
        if (_ownListsTab != null && _browseListsTab != null)
        {
            var ownLabel = new TextBlock { Text = CollectionText.Get("web.collections.templateGallery.viewOwnLists", "Your lists"), VerticalAlignment = VerticalAlignment.Center };
            var own = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { WebUiIcon.Create("lock", 14, _ownListsTab.Foreground), ownLabel } };
            ((FrameworkElement)own.Children[0]).VerticalAlignment = VerticalAlignment.Center;
            if (_ownLists != null) own.Children.Add(new TextBlock { Text = CollectionText.Number(_ownLists.Count), Foreground = CurrentBrush("SecondaryTextBrush"), VerticalAlignment = VerticalAlignment.Center });
            _ownListsTab.Content = own; AutomationProperties.SetName(_ownListsTab, ownLabel.Text + (_ownLists == null ? "" : " " + CollectionText.Number(_ownLists.Count)));
            var browseLabel = CollectionText.Get("web.collections.templateGallery.viewBrowse", "Browse MDBList");
            _browseListsTab.Content = browseLabel; AutomationProperties.SetName(_browseListsTab, browseLabel);
            if (offered) { _ownListsTab.IsChecked = !browsing; _browseListsTab.IsChecked = browsing; }
        }
        _connectOwnLists.Visibility = mdblist && capabilities?.MdblistAccountListsConnectable == true && capabilities.MdblistAccountLists != true ? Visibility.Visible : Visibility.Collapsed;
        if (_connectOwnLists.Visibility == Visibility.Visible) RenderConnectOwnListsText();
        Localized.SetPlaceholder(_listSearch, !browsing ? "web.collections.templateGallery.searchOwnLists" : searchEnabled ? "web.collections.templateGallery.searchPlaceholder" : "web.collections.templateGallery.searchOff");
        _listSearch.IsEnabled = searchEnabled || !browsing;
        _searchOffNote.Text = CollectionText.Get("web.collections.copy.mdblistSearchOffProfile", "Search is off for this profile. Popular picks and pasted links still work.");
        _searchOffNote.Visibility = _listSearch.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        if (!browsing) _syncedThemes.Visibility = Visibility.Collapsed;
        // A private list syncs through the same connection the account lists come from.
        var privateHelp = mdblist && (capabilities?.MdblistAccountLists == true || capabilities?.MdblistAccountListsConnectable == true);
        _syncedLinkHelp.Text = privateHelp ? CollectionText.Get("web.collections.templateGallery.pasteLinkPrivateProfile", "Private lists work too if they belong to this profile's connected MDBList account.") : "";
        _syncedLinkHelp.Visibility = privateHelp ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderConnectOwnListsText()
    {
        var english = "Connect MDBList in Settings › Watch providers to pick from your own lists, private ones included. Connecting also starts syncing watch history with MDBList, which you can turn off there.";
        string text; IReadOnlyList<MessageTagSpan> spans;
        if (AppStrings.TryGetTagged("web.collections.templateGallery.connectForOwnLists", null, out var formatted, out spans) && formatted != null) text = formatted;
        else { text = english; spans = [new("link", "Connect MDBList in ".Length, "Settings › Watch providers".Length)]; }
        var signature = text + "|" + string.Join(",", spans.Select(span => $"{span.Name}:{span.Start}:{span.Length}"));
        if (Equals(_connectOwnListsText.Tag, signature)) return;
        _connectOwnListsText.Tag = signature; _connectOwnListsText.Inlines.Clear();
        var position = 0;
        foreach (var span in spans.OrderBy(span => span.Start))
        {
            if (span.Start < position || span.Start + span.Length > text.Length) continue;
            if (span.Start > position) _connectOwnListsText.Inlines.Add(new Run { Text = text[position..span.Start] });
            var content = text.Substring(span.Start, span.Length);
            if (span.Name == "link")
            {
                var link = new Hyperlink { UnderlineStyle = UnderlineStyle.Single, FontWeight = FontWeights.Medium, Foreground = CurrentBrush("PrimaryTextBrush") };
                link.Inlines.Add(new Run { Text = content });
                link.Click += (_, _) => App.Services.GetRequiredService<NavigationService>().Navigate<SettingsPage>("WatchProviders");
                _connectOwnListsText.Inlines.Add(link);
            }
            else _connectOwnListsText.Inlines.Add(new Run { Text = content });
            position = span.Start + span.Length;
        }
        if (position < text.Length) _connectOwnListsText.Inlines.Add(new Run { Text = text[position..] });
        AutomationProperties.SetName(_connectOwnLists, text);
    }

    /// <summary>The "Your lists" group: the account's lists filtered by name, or their loading, failure or no-match line.</summary>
    private void RenderOwnLists()
    {
        _syncedChoices.Children.Add(SyncedGroupHeading(CollectionText.Get("web.collections.copy.yourMdblistLists", "Your MDBList lists"),
            CollectionText.Get("web.collections.copy.yourMdblistListsProfileHelp", "From this profile's MDBList connection, private ones too")));
        var query = _listSearch.Text.Trim();
        var shown = MDBListAccountLists.Filter(_ownLists ?? [], query);
        foreach (var list in shown)
        {
            var row = CollectionPickRow.Create(list, _syncedPick?.Id == MDBListAccountLists.PickId(list), "personal-list-" + GetHashCode());
            row.Checked += (_, _) =>
            {
                var pick = MDBListAccountLists.Pick(list);
                _pickingTemplate = true; ApplyPickedMdbListLink(pick.Mdblist!.Url); _syncedPick = pick; _syncedLink.Text = pick.Mdblist!.Url;
                ApplySyncedPickFields(list.Name, "", null, "");
                _pickingTemplate = false; UpdateNewMdbListOrderUi(); BuildSyncedLibraries(newPick: true); UpdateCurrentEditor();
            };
            _syncedChoices.Children.Add(row);
        }
        TextBlock Line(string text, bool error = false) => new()
        {
            Text = text, FontSize = 13, Margin = new(14, 10, 14, 10), TextWrapping = TextWrapping.Wrap,
            Foreground = CurrentBrush(error ? "ErrorBrush" : "SecondaryTextBrush"),
        };
        if (_ownListsError != null)
            _syncedChoices.Children.Add(Line(CollectionText.Get("web.collections.templateGallery.accountListsFailed", "Couldn't load your MDBList lists. " + _ownListsError, ("detail", _ownListsError)).Trim(), true));
        else if (_ownListsLoading || _ownLists == null)
            _syncedChoices.Children.Add(Line(CollectionText.Get("web.collections.templateGallery.loadingOwnLists", "Loading your lists…")));
        else if (query.Length > 0 && shown.Count == 0)
            _syncedChoices.Children.Add(Line(CollectionText.Get("web.collections.templateGallery.noOwnMatches", $"None of your lists match “{query}”.", ("query", query))));
    }
}
