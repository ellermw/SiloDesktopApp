using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using Windows.Foundation;
using P = SiloPlayer.Core.Services.Admin.AdminDirectConnectionsPeerRules;
using Presentation = SiloPlayer.Core.Services.Admin.AdminDirectConnectionsPresentation;
using R = SiloPlayer.Core.Services.Admin.AdminDirectConnectionsRules;
using T = SiloPlayer.Core.Services.Admin.AdminDirectConnectionsText;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// The Direct connections section of Network access (official <c>DirectConnectionsSection.tsx</c>, #5927): the enable switch, the summary (Run check,
/// the devices count and the UDP port, direct state and reachability tiles), the addresses this server offers devices, the feature rows, the host
/// tuning and listeners fold, the paged and searchable connected devices, and the advanced Port mapping, STUN servers and Announced endpoints
/// settings, the last two edited one entry per row. The page-wide save bar and leave guard cover its three settings. Every server string is shown
/// as plain text, left to right.
/// </summary>
internal sealed class NetworkAccessDirectSection : StackPanel
{
    private const string DirectKey = "web.admin.settings.network.direct.";
    private const int PeersTableWidth = 600;
    private static string Description => T.T(DirectKey + "udpDescription", new { variable = "SILO_NET_DIRECT_UDP_PORT" });
    private readonly Func<AdminDirectConnectionsController?> _controller;
    private readonly StackPanel _loadAlert = new() { Spacing = 8, Padding = new(0, 14, 0, 14), Visibility = Visibility.Collapsed };
    private readonly TextBlock _loadText = U.Text("", 14);
    private readonly Button _loadReload = U.Action(T.T("common.retry"), "NetworkAccessDirectLoadReload");
    private readonly AdminSettingsGroup _group = new(T.T(DirectKey + "title"), Description);
    private readonly StackPanel _saveAlert = new() { Spacing = 8, Padding = new(0, 14, 0, 14), Visibility = Visibility.Collapsed };
    private readonly TextBlock _saveText = U.Text("", 14);
    private readonly Button _saveReload = U.Action(T.T("configure.native.direct.reload"), "NetworkAccessDirectSaveReload");
    private readonly ToggleSwitch _enabled = new() { OffContent = "", OnContent = "", MinWidth = 0 };
    private readonly AdminSettingsRow _enabledRow;
    // Summary.
    private readonly Border _summary;
    private readonly DirectBetweenLine _top;
    private readonly (Button Button, Border Icon, TextBlock Label) _run;
    private readonly TextBlock _checkMessage = U.Text("", 14);
    private readonly StackPanel _statusAlert = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly TextBlock _statusText = U.Text("", 14);
    private readonly Button _retry = U.Action(AdminDirectConnectionsText.T("configure.native.network.retry"), "NetworkAccessDirectRetry");
    private readonly TextBlock _checkLine = U.Text("", 12, true);
    private readonly TextBlock _count = U.Text("", 14);
    private readonly Border _countSkeleton = U.Skeleton(20, 180);
    private readonly DirectTileGrid _tileSkeleton = new() { Visibility = Visibility.Collapsed };
    private readonly DirectTileGrid _tiles = new() { Visibility = Visibility.Collapsed };
    // Addresses, features and the fold.
    private readonly Border _addressesSection;
    private readonly StackPanel _addresses = new() { Spacing = 12 };
    private readonly Border _networkSection, _thisServerSection, _foldSection;
    private readonly TextBlock _networkHeading = U.Text("", 16), _thisServerHeading = U.Text("", 16);
    private readonly StackPanel _networkRows = new(), _thisServerRows = new();
    private readonly DirectDisclosure _fold;
    private readonly TextBlock _listenersHeading = U.Text("", 16), _tuningHeading = U.Text("", 16);
    private readonly StackPanel _listenerRows = new(), _knobRows = new();
    private readonly StackPanel _listenersBlock = new() { Spacing = 8, Padding = new(0, 0, 0, 12) };
    // Connected devices.
    private readonly Border _peersSection;
    private readonly TextBox _search;
    private readonly DispatcherTimer _searchTimer = new() { Interval = P.SearchDebounce };
    private readonly ContentControl _peersBody = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    private readonly StackPanel _footer = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly TextBlock _showing = U.Text("", 13, true);
    private readonly Button _loadMore = U.Action(T.T("web.common.ui.loadMore.button"), "NetworkAccessDirectPeersMore");
    private readonly TextBlock _moreError = U.Text("", 13);
    private bool _peersWide;
    // Advanced.
    private readonly DirectDisclosure _advanced;
    private readonly ToggleSwitch _portMapping = new() { OffContent = "", OnContent = "", MinWidth = 0 };
    private readonly AdminSettingsRow _portRow;
    private readonly DirectAddressListRow _stun;
    private readonly TextBlock _stunError = U.Text("", 13);
    private readonly DirectAddressListRow _announced;
    private bool _syncing, _checking;
    private string _statusSignature = "";
    private AdminDirectConnectionsState _last = new();

    internal AdminSettingsGroup Group => _group;
    internal ToggleSwitch EnabledSwitch => _enabled;
    internal ToggleSwitch PortMappingSwitch => _portMapping;
    internal DirectAddressListRow StunList => _stun;
    internal DirectAddressListRow AnnouncedList => _announced;
    internal TextBlock StunError => _stunError;
    internal Button RunCheckButton => _run.Button;
    internal Button RetryButton => _retry;
    internal Button Disclosure => _advanced.Button;
    internal Button TuningDisclosure => _fold.Button;
    internal bool AdvancedOpen => _advanced.IsOpen;
    internal bool TuningOpen => _fold.IsOpen;
    internal DirectTileGrid Tiles => _tiles;
    internal TextBlock CountText => _count;
    internal TextBox SearchBox => _search;
    internal Button LoadMoreButton => _loadMore;
    internal TextBlock ShowingText => _showing;
    internal TextBlock MoreError => _moreError;
    internal StackPanel Addresses => _addresses;
    internal StackPanel NetworkRows => _networkRows;
    internal StackPanel ThisServerRows => _thisServerRows;
    internal StackPanel ListenerRows => _listenerRows;
    internal StackPanel KnobRows => _knobRows;
    internal IEnumerable<DirectDiagnosticRow> DiagnosticRows =>
        _networkRows.Children.Concat(_thisServerRows.Children).Concat(_listenerRows.Children).Concat(_knobRows.Children).OfType<DirectDiagnosticRow>();

    private static Border Section(UIElement content) => new()
    {
        Child = content, Padding = new(0, 16, 0, 16), BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Border, .6), BorderThickness = new(0, 0, 0, 1),
    };

    private static void Heading(TextBlock heading, AutomationHeadingLevel level)
    {
        heading.FontWeight = FontWeights.Medium; heading.LineHeight = 24;
        AutomationProperties.SetHeadingLevel(heading, level);
    }

    internal NetworkAccessDirectSection(Func<AdminDirectConnectionsController?> controller, Func<LoggingDisclosurePreferences?> preferences)
    {
        _controller = controller;
        AutomationProperties.SetAutomationId(_group, "NetworkAccessDirectGroup");
        // Keep the group visible and offer Retry if the settings could not be read.
        AutomationProperties.SetAutomationId(_loadText, "NetworkAccessDirectLoadError");
        _loadText.Foreground = U.Brush("ErrorBrush");
        AutomationProperties.SetLiveSetting(_loadText, AutomationLiveSetting.Assertive);
        _loadReload.HorizontalAlignment = HorizontalAlignment.Left;
        _loadReload.Click += async (_, _) => { if (_controller() is { } controller) await controller.ReloadAsync(preserveDraft: true); };
        _loadAlert.Children.Add(_loadText); _loadAlert.Children.Add(_loadReload);
        _group.Fields.Children.Add(_loadAlert);

        // A save the server refused, or whose outcome is unknown, is explained inside the group, next to what was staged.
        AutomationProperties.SetAutomationId(_saveText, "NetworkAccessDirectSaveError");
        _saveText.Foreground = U.Brush("ErrorBrush");
        _saveText.FlowDirection = FlowDirection.LeftToRight;
        AutomationProperties.SetLiveSetting(_saveText, AutomationLiveSetting.Assertive);
        _saveReload.HorizontalAlignment = HorizontalAlignment.Left;
        _saveReload.Click += async (_, _) => { if (_controller() is { } controller) await controller.ReloadAsync(preserveDraft: true); };
        _saveAlert.Children.Add(_saveText); _saveAlert.Children.Add(_saveReload);
        _group.Fields.Children.Add(_saveAlert);

        _enabledRow = new AdminSettingsRow(T.T("web.admin.settings.network.direct.enable"), "", _enabled);
        AutomationProperties.SetAutomationId(_enabled, "NetworkAccessDirectEnabled");
        _enabled.Toggled += (_, _) => { if (!_syncing) _controller()?.SetEnabled(_enabled.IsOn); };
        _group.Add(_enabledRow);

        // Summary: the note and Run check on one line (space between, wrapping), the check message, the status failure, the count line and the tiles.
        var summary = new StackPanel { Spacing = 16 };
        var note = U.Text(T.T("web.admin.settings.network.direct.readinessNote"), 14, true);
        _run = NetworkAccessUi.SmallButton(T.T("web.admin.settings.network.direct.runCheck"), "NetworkAccessDirectRunCheck", filled: false);
        _run.Button.Click += async (_, _) => { if (_controller() is { } controller) await controller.RunCheckAsync(); };
        _top = new DirectBetweenLine(note, _run.Button);
        summary.Children.Add(_top);
        AutomationProperties.SetAutomationId(_checkLine, "NetworkAccessDirectCheckLine");
        _checkLine.FlowDirection = FlowDirection.LeftToRight; _checkLine.Visibility = Visibility.Collapsed;
        summary.Children.Add(_checkLine);
        AutomationProperties.SetAutomationId(_checkMessage, "NetworkAccessDirectCheckMessage");
        _checkMessage.FlowDirection = FlowDirection.LeftToRight; _checkMessage.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_checkMessage, AutomationLiveSetting.Assertive);
        summary.Children.Add(_checkMessage);
        AutomationProperties.SetAutomationId(_statusText, "NetworkAccessDirectStatusError");
        _statusText.Foreground = U.Brush("ErrorBrush");
        AutomationProperties.SetLiveSetting(_statusText, AutomationLiveSetting.Assertive);
        _retry.HorizontalAlignment = HorizontalAlignment.Left;
        _retry.Click += (_, _) => _controller()?.RetryStatus();
        _statusAlert.Children.Add(_statusText); _statusAlert.Children.Add(_retry);
        summary.Children.Add(_statusAlert);
        AutomationProperties.SetAutomationId(_count, "NetworkAccessDirectCount");
        _count.Visibility = Visibility.Collapsed; _countSkeleton.Visibility = Visibility.Collapsed;
        summary.Children.Add(_count); summary.Children.Add(_countSkeleton);
        AutomationProperties.SetAutomationId(_tileSkeleton, "NetworkAccessDirectTilesLoading");
        AutomationProperties.SetName(_tileSkeleton, T.T("configure.native.direct.loadingStatus"));
        AutomationProperties.SetLiveSetting(_tileSkeleton, AutomationLiveSetting.Polite);
        for (var index = 0; index < 3; index++) _tileSkeleton.Children.Add(U.Skeleton(44));
        summary.Children.Add(_tileSkeleton);
        AutomationProperties.SetAutomationId(_tiles, "NetworkAccessDirectTiles");
        summary.Children.Add(_tiles);
        _summary = Section(summary);
        _group.Fields.Children.Add(_summary);

        // The addresses this server offers devices.
        var addressesHeading = U.Text(T.T(DirectKey + "addresses.title"), 16);
        Heading(addressesHeading, AutomationHeadingLevel.Level3);
        var addressesBody = new StackPanel { Spacing = 12 };
        var addressesHead = new StackPanel { Spacing = 4 };
        addressesHead.Children.Add(addressesHeading);
        addressesHead.Children.Add(U.Text(T.T(DirectKey + "addresses.description"), 13, true));
        addressesBody.Children.Add(addressesHead); addressesBody.Children.Add(_addresses);
        AutomationProperties.SetAutomationId(_addresses, "NetworkAccessDirectAddresses");
        _addressesSection = Section(addressesBody);
        _group.Fields.Children.Add(_addressesSection);

        // The feature lists and the host tuning and listeners fold.
        _networkSection = FeatureSection(_networkHeading, _networkRows, "NetworkAccessDirectNetwork");
        _thisServerSection = FeatureSection(_thisServerHeading, _thisServerRows, "NetworkAccessDirectThisServer");
        _group.Fields.Children.Add(_networkSection); _group.Fields.Children.Add(_thisServerSection);
        _fold = new DirectDisclosure("NetworkAccessDirectTuning", "network.direct.tuning", T.T(DirectKey + "hostTuningAndListeners"), preferences);
        foreach (var heading in new[] { _listenersHeading, _tuningHeading }) Heading(heading, AutomationHeadingLevel.Level4);
        _listenersBlock.Children.Add(_listenersHeading); _listenersBlock.Children.Add(_listenerRows);
        var tuning = new StackPanel { Spacing = 8 };
        tuning.Children.Add(_tuningHeading); tuning.Children.Add(_knobRows);
        _fold.Body.Children.Add(_listenersBlock); _fold.Body.Children.Add(tuning);
        _foldSection = new Border { Child = _fold, BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Border, .6), BorderThickness = new(0, 0, 0, 1) };
        _group.Fields.Children.Add(_foldSection);

        // Connected devices: the heading with the search field, the list and the Load more line.
        var peers = new StackPanel { Spacing = 8 };
        var peersHeading = U.Text(T.T(DirectKey + "connected.title"));
        peersHeading.FontWeight = FontWeights.Medium; peersHeading.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(peersHeading, AutomationHeadingLevel.Level3);
        _search = new TextBox
        {
            PlaceholderText = T.T(DirectKey + "connected.searchLabel"), MaxLength = 200, MinHeight = 36, Height = 36, MinWidth = 0, FontSize = 14,
            Padding = new(12, 4, 12, 4), VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new(10), Background = U.Brush("AppBackgroundBrush"), HorizontalAlignment = HorizontalAlignment.Stretch,
            BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Muted, .25), Visibility = Visibility.Collapsed, FlowDirection = FlowDirection.LeftToRight,
        };
        _search.Resources["TextControlBorderBrushPointerOver"] = AdminMonitorUi.Solid(AdminMonitorUi.Muted, .25);
        AutomationProperties.SetAutomationId(_search, "NetworkAccessDirectPeersSearch");
        AutomationProperties.SetName(_search, T.T(DirectKey + "connected.searchLabel"));
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); if (!_syncing) _controller()?.SetPeerSearch(_search.Text); };
        _search.TextChanged += (_, _) => { if (_syncing) return; _searchTimer.Stop(); _searchTimer.Start(); };
        _search.Width = 240;
        peers.Children.Add(new DirectBetweenLine(peersHeading, _search, 12, 8));
        peers.Children.Add(_peersBody);
        AutomationProperties.SetAutomationId(_showing, "NetworkAccessDirectPeersShowing");
        _showing.VerticalAlignment = VerticalAlignment.Center;
        _loadMore.Click += (_, _) => _controller()?.LoadMorePeers();
        AutomationProperties.SetAutomationId(_moreError, "NetworkAccessDirectPeersMoreError");
        _moreError.Foreground = U.Brush("ErrorBrush"); _moreError.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_moreError, AutomationLiveSetting.Assertive);
        _footer.Children.Add(new DirectBetweenLine(_showing, _loadMore)); _footer.Children.Add(_moreError);
        peers.Children.Add(_footer);
        AutomationProperties.SetAutomationId(peers, "NetworkAccessDirectPeers");
        _peersBody.SizeChanged += (_, args) =>
        {
            var wide = args.NewSize.Width >= PeersTableWidth;
            if (wide == _peersWide) return;
            _peersWide = wide;
            if (_last.PeersVisible && _last.Peers is { Count: > 0 }) RenderPeers(_last);
        };
        _peersSection = Section(peers);
        _group.Fields.Children.Add(_peersSection);

        // Advanced: Port mapping, STUN servers and Announced endpoints.
        _advanced = new DirectDisclosure("NetworkAccessDirectAdvanced", "network.direct", AdminText.T("web.settings.advancedSection.title"), preferences);
        _portRow = new AdminSettingsRow(T.T("web.admin.settings.network.direct.portMapping.label"), T.T("web.admin.settings.network.direct.portMapping.description"), _portMapping);
        AutomationProperties.SetAutomationId(_portMapping, "NetworkAccessDirectPortMapping");
        _portMapping.Toggled += (_, _) => { if (!_syncing) _controller()?.SetPortMapping(_portMapping.IsOn); };
        _advanced.Body.Children.Add(_portRow);
        _stun = new DirectAddressListRow(T.T(DirectKey + "stunServers.label"), T.T(DirectKey + "stunServers.description"), T.T(DirectKey + "stunServers.add"),
            "NetworkAccessDirectStun", value => { if (!_syncing) _controller()?.SetStunServers(value); });
        AutomationProperties.SetAutomationId(_stunError, "NetworkAccessDirectStunError");
        _stunError.Foreground = U.Brush("ErrorBrush"); _stunError.FlowDirection = FlowDirection.LeftToRight; _stunError.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_stunError, AutomationLiveSetting.Polite);
        _stun.Row.AddStatus(_stunError);
        _advanced.Body.Children.Add(_stun.Row);
        _announced = new DirectAddressListRow(T.T(DirectKey + "announcedEndpoints.label"), T.T(DirectKey + "announcedEndpoints.description"),
            T.T(DirectKey + "announcedEndpoints.add"), "NetworkAccessDirectAnnouncedEndpoints", value => { if (!_syncing) _controller()?.SetAnnouncedEndpoints(value); });
        _announced.Row.BorderThickness = new(0); // the last row of the list: official last:border-b-0
        _advanced.Body.Children.Add(_announced.Row);
        _group.Fields.Children.Add(_advanced);
        Children.Add(_group);
        _group.Visibility = Visibility.Collapsed;
    }

    private static Border FeatureSection(TextBlock heading, StackPanel rows, string id)
    {
        Heading(heading, AutomationHeadingLevel.Level3);
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(heading); body.Children.Add(rows);
        AutomationProperties.SetAutomationId(body, id);
        return Section(body);
    }

    /// <summary>The message the last refused or unknown save is showing, or null; the page also raises it as a toast, as the official save does.</summary>
    internal string? SaveMessage { get; private set; }

    internal bool HasContent => _group.Visibility == Visibility.Visible || _loadAlert.Visibility == Visibility.Visible;

    internal void Reset()
    {
        // Typed text belongs to the owner it was typed for: the next owner's form replaces the rows on its first loaded render.
        _stun.Reset(); _announced.Reset(); _fold.Reset(); _advanced.Reset();
        ClearStatusArea();
        _peersBody.Content = null;
        ClearSearch();
        _last = new();
        _group.Visibility = Visibility.Collapsed; _loadAlert.Visibility = Visibility.Collapsed;
    }

    private void ClearSearch()
    {
        _searchTimer.Stop();
        if (_search.Text.Length == 0) { _search.Visibility = Visibility.Collapsed; return; }
        _syncing = true;
        try { _search.Text = ""; _search.Visibility = Visibility.Collapsed; }
        finally { _syncing = false; }
    }

    internal void Render(AdminDirectConnectionsState state)
    {
        var previous = _last;
        _last = state;
        var current = state.Owner?.IsCurrent == true;
        var visible = current && state.SectionVisible;
        var loadFailed = visible && state.LoadFailure != null;
        _loadAlert.Visibility = loadFailed ? Visibility.Visible : Visibility.Collapsed;
        if (loadFailed)
            U.UpdateLiveText(_loadText, state.Loaded
                ? SettingsMessage(state.LoadFailure) ?? T.T("configure.native.direct.settingsFailed")
                : T.T(DirectKey + "loadError"));
        _loadReload.IsEnabled = !state.Loading;
        _group.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) { SaveMessage = null; ClearStatusArea(); _peersBody.Content = null; ClearSearch(); return; }

        _syncing = true;
        try
        {
            var dirty = state.DirtyKeys;
            bool Editable(string key) => !state.Loading && !state.Saving && !state.EnvManaged.IsManaged(key) && state.Loaded;
            _group.State(dirty.Count > 0, Description);
            RenderSaveMessage(state);
            _enabled.IsOn = state.Values.GetValueOrDefault(R.Enabled) == "true";
            _enabled.IsEnabled = Editable(R.Enabled);
            _enabledRow.State(dirty.Contains(R.Enabled), false);
            _enabledRow.SetEnvironmentNote(state.EnvManaged.Note(R.Enabled));
            _portMapping.IsOn = state.Values.GetValueOrDefault(R.PortMapping) == "true";
            _portMapping.IsEnabled = Editable(R.PortMapping);
            _portRow.State(dirty.Contains(R.PortMapping), false);
            _portRow.SetEnvironmentNote(state.EnvManaged.Note(R.PortMapping));
            _stun.Sync(state.Values.GetValueOrDefault(R.StunServers) ?? "", Editable(R.StunServers), state.Stun.IsValid ? -1 : state.Stun.EntryIndex, state.Loaded);
            _stun.Row.State(dirty.Contains(R.StunServers), false);
            _stun.Row.SetEnvironmentNote(state.EnvManaged.Note(R.StunServers));
            var stunMessage = state.Stun.IsValid ? "" : state.Stun.Message;
            U.UpdateLiveText(_stunError, stunMessage);
            _stunError.Visibility = stunMessage.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _announced.Sync(state.Values.GetValueOrDefault(R.AnnouncedEndpoints) ?? "", Editable(R.AnnouncedEndpoints), -1, state.Loaded);
            _announced.Row.State(dirty.Contains(R.AnnouncedEndpoints), false);
            _announced.Row.SetEnvironmentNote(state.EnvManaged.Note(R.AnnouncedEndpoints));
            var advancedDirty = R.AdvancedForcedOpen(dirty);
            _advanced.Visibility = state.Loaded || advancedDirty ? Visibility.Visible : Visibility.Collapsed;
            _advanced.Update(advancedDirty, R.AdvancedKeys.Count);
        }
        finally { _syncing = false; }
        RenderSummary(state);
        _peersSection.Visibility = state.PeersVisible ? Visibility.Visible : Visibility.Collapsed;
        RenderSearch(state);
        if (previous.PeersVisible != state.PeersVisible || previous.PeersLoading != state.PeersLoading ||
            previous.PeersFailure != state.PeersFailure || previous.PeersErrorDetail != state.PeersErrorDetail ||
            previous.PeersSearch != state.PeersSearch || previous.PeersRetrying != state.PeersRetrying ||
            !ReferenceEquals(previous.Peers, state.Peers))
            RenderPeers(state);
        RenderFooter(state);
        _group.RefreshRules();
    }

    private void RenderSearch(AdminDirectConnectionsState state)
    {
        var show = state.PeersVisible && state.PeersSearchVisible;
        _search.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!state.PeersVisible && _search.Text.Length > 0) ClearSearch();
    }

    private void RenderPeers(AdminDirectConnectionsState state)
    {
        if (!state.PeersVisible) { _peersBody.Content = null; return; }
        if (state.PeersLoading)
        {
            var skeleton = U.Skeleton(48);
            AutomationProperties.SetLiveSetting(skeleton, AutomationLiveSetting.Polite);
            _peersBody.Content = skeleton;
            return;
        }
        if (state.PeersFailure is { } failure)
        {
            var box = new StackPanel { Spacing = 8 };
            var error = U.Text(state.PeersErrorDetail ?? SettingsMessage(failure) ?? T.T("web.common.ui.loadError.generic"));
            error.Foreground = U.Brush("ErrorBrush");
            AutomationProperties.SetAutomationId(error, "NetworkAccessDirectPeersError");
            AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
            var retry = U.Action(AdminDirectConnectionsText.T("configure.native.network.retry"), "NetworkAccessDirectPeersRetry");
            retry.HorizontalAlignment = HorizontalAlignment.Left; retry.IsEnabled = !state.PeersRetrying;
            retry.Click += (_, _) => _controller()?.RetryPeers();
            box.Children.Add(error); box.Children.Add(retry);
            _peersBody.Content = box;
            return;
        }
        if (state.Peers is not { Count: > 0 } peers)
        {
            var empty = U.Text(Presentation.EmptyList(state.PeersSearch), muted: true);
            AutomationProperties.SetAutomationId(empty, "NetworkAccessDirectPeersEmpty");
            _peersBody.Content = empty;
            return;
        }

        var headers = new[] { "device", "account", "peerEndpoint", "connectedSince" }.Select(key => T.T(DirectKey + "connected." + key)).ToArray();
        var rows = new StackPanel { Spacing = _peersWide ? 0 : 8 };
        AutomationProperties.SetAutomationId(rows, _peersWide ? "NetworkAccessDirectPeersTable" : "NetworkAccessDirectPeersCards");
        if (_peersWide) rows.Children.Add(PeerBorder(PeerTableRow(headers.Select(label => U.Text(label, 13, true)).ToArray()), table: true));
        var now = DateTimeOffset.UtcNow;
        foreach (var peer in peers)
        {
            var (device, account, remoteAddress, since) = Presentation.PresentPeer(peer, now, at => DateTimeDisplay.FormatDate(at, medium: true));
            var endpoint = U.Text(remoteAddress, 12);
            endpoint.FontFamily = new FontFamily("Consolas");
            endpoint.FlowDirection = FlowDirection.LeftToRight;
            TextBlock[] cells = [U.Text(device), U.Text(account), endpoint, U.Text(since)];
            rows.Children.Add(PeerBorder(_peersWide ? PeerTableRow(cells) : PeerCard(headers, cells), _peersWide));
        }
        _peersBody.Content = rows;
    }

    /// <summary>The line under the list: how many devices show of how many, Load more, and the failure of the last Load more. The rows stay when it fails.</summary>
    private void RenderFooter(AdminDirectConnectionsState state)
    {
        var shown = state.PeersVisible && state.Peers is { Count: > 0 };
        var more = shown && (state.PeersHasMore || state.PeersLoadingMore || state.PeersLoadMoreFailure != null);
        _footer.Visibility = more ? Visibility.Visible : Visibility.Collapsed;
        if (!more) return;
        U.UpdateLiveText(_showing, Presentation.Showing(state.PeersTotal ?? state.Peers!.Count, state.Peers!.Count));
        var label = state.PeersLoadingMore ? T.T("web.common.ui.loadMore.loading") : T.T("web.common.ui.loadMore.button");
        _loadMore.Content = label;
        AutomationProperties.SetName(_loadMore, label);
        _loadMore.IsEnabled = !state.PeersLoadingMore;
        _loadMore.Visibility = state.PeersHasMore || state.PeersLoadingMore || state.PeersLoadMoreFailure != null ? Visibility.Visible : Visibility.Collapsed;
        var failed = state.PeersLoadMoreFailure != null && !state.PeersLoadingMore;
        _moreError.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        if (failed) U.UpdateLiveText(_moreError, state.PeersLoadMoreDetail ?? SettingsMessage(state.PeersLoadMoreFailure) ?? T.T("web.common.ui.loadError.generic"));
    }

    private static Grid PeerTableRow(IReadOnlyList<TextBlock> cells)
    {
        var row = new Grid { ColumnSpacing = 12 };
        double[] widths = [1, 1, 1.6, 1];
        for (var index = 0; index < cells.Count; index++)
        {
            row.ColumnDefinitions.Add(new() { Width = new(widths[index], GridUnitType.Star) });
            Grid.SetColumn(cells[index], index);
            row.Children.Add(cells[index]);
        }
        return row;
    }

    private static Grid PeerCard(IReadOnlyList<string> headers, IReadOnlyList<TextBlock> cells)
    {
        var card = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        card.ColumnDefinitions.Add(new() { Width = new(108) });
        card.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        for (var index = 0; index < cells.Count; index++)
        {
            card.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var label = U.Text(headers[index], 13, true);
            Grid.SetRow(label, index);
            Grid.SetRow(cells[index], index);
            Grid.SetColumn(cells[index], 1);
            card.Children.Add(label);
            card.Children.Add(cells[index]);
        }
        return card;
    }

    private static Border PeerBorder(Grid row, bool table) => new()
    {
        BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Border, .65),
        BorderThickness = table ? new(0, 0, 0, 1) : new(1),
        CornerRadius = table ? new(0) : new(8),
        Child = row,
        Padding = new(12, 8, 12, 8),
    };

    private void RenderSaveMessage(AdminDirectConnectionsState state)
    {
        string? message = null;
        if (state.Conflict) message = T.T("configure.native.direct.conflict");
        else if (state.OutcomeUnknown) message = T.T("configure.native.direct.outcomeUnknown");
        else if (!string.IsNullOrEmpty(state.SaveDetail)) message = state.SaveDetail;
        else if (state.SaveFailure is { } failure) message = SettingsMessage(failure) ?? T.T("configure.native.direct.saveFailed");
        SaveMessage = message;
        _saveAlert.Visibility = message != null ? Visibility.Visible : Visibility.Collapsed;
        if (message != null) U.UpdateLiveText(_saveText, message);
        _saveReload.Visibility = state.Conflict || state.OutcomeUnknown ? Visibility.Visible : Visibility.Collapsed;
        _saveReload.IsEnabled = !state.Loading && !state.Saving;
    }

    // ── Summary, addresses, features and the fold ───────────────────────────────────

    private void RenderSummary(AdminDirectConnectionsState state)
    {
        SetChecking(state.Checking);
        _top.Visibility = state.DiagnosticsVisible ? Visibility.Visible : Visibility.Collapsed;
        string? message = null;
        if (state.DiagnosticsVisible)
        {
            if (state.CheckOutcome == AdminDirectConnectionsCheckOutcome.Unknown) message = T.T("configure.native.direct.checkUnknown");
            else if (state.CheckOutcome == AdminDirectConnectionsCheckOutcome.Refused)
                message = !string.IsNullOrEmpty(state.CheckDetail) ? state.CheckDetail : SettingsMessage(state.CheckFailure) ?? T.T("configure.native.direct.checkRefused");
        }
        _checkMessage.Visibility = message != null ? Visibility.Visible : Visibility.Collapsed;
        _checkMessage.Foreground = U.Brush(state.CheckOutcome == AdminDirectConnectionsCheckOutcome.Unknown ? "WarningBrush" : "ErrorBrush");
        if (message != null) U.UpdateLiveText(_checkMessage, message);
        // A failed read keeps the last status on screen with the failure above it and keeps polling.
        var failed = state.StatusFailure != null;
        _statusAlert.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        if (failed) U.UpdateLiveText(_statusText, StatusMessage(state));
        // The count line: a skeleton while the first read of the list is pending; nothing until a replica that runs the engine answers.
        var counting = state.DiagnosticsVisible && state.PeersCountLoading;
        var counted = state.DiagnosticsVisible && !counting && state.PeersCount != null;
        _countSkeleton.Visibility = counting ? Visibility.Visible : Visibility.Collapsed;
        _count.Visibility = counted ? Visibility.Visible : Visibility.Collapsed;
        if (counted) U.UpdateLiveText(_count, Presentation.DevicesConnected(state.PeersCount!.Value));
        _tileSkeleton.Visibility = state.StatusLoading ? Visibility.Visible : Visibility.Collapsed;
        var status = state.Status;
        var live = state.StatusVisible;
        _summary.Visibility = Visibility.Visible;
        _addressesSection.Visibility = live && status != null ? Visibility.Visible : Visibility.Collapsed;
        if (!live || status == null) { _checkLine.Visibility = Visibility.Collapsed; ClearStatusArea(); return; }
        var host = status.Hosts.FirstOrDefault();
        var tiles = new[] { Presentation.PortTile(host), Presentation.DirectTile(host), Presentation.ReachabilityTile(host, FormatChecked) };
        var groups = Presentation.AddressGroups(host);
        var view = host == null ? null : Presentation.Present(host, FormatChecked);
        // The line under Run check: the host and when it was last checked.
        _checkLine.Visibility = state.DiagnosticsVisible && view != null ? Visibility.Visible : Visibility.Collapsed;
        if (view != null) _checkLine.Text = view.CheckLine;
        var signature = Signature(tiles, groups, view);
        if (signature == _statusSignature) return;
        _statusSignature = signature;
        _tiles.Children.Clear();
        string[] ids = ["Port", "Direct", "Reachability"];
        for (var index = 0; index < tiles.Length; index++) _tiles.Children.Add(new DirectTile(tiles[index], "NetworkAccessDirectTile_" + ids[index]));
        _tiles.Visibility = Visibility.Visible;
        FillAddresses(groups);
        FillFeatures(view);
    }

    private void FillAddresses(IReadOnlyList<AdminDirectConnectionsAddressGroupView> groups)
    {
        _addresses.Children.Clear();
        if (groups.Count == 0)
        {
            var none = U.Text(T.T(DirectKey + "reason.not_available"), 14, true);
            AutomationProperties.SetAutomationId(none, "NetworkAccessDirectAddressesNone");
            _addresses.Children.Add(none);
            return;
        }
        foreach (var group in groups)
        {
            var list = new StackPanel { Spacing = 8 };
            AutomationProperties.SetAutomationId(list, "NetworkAccessDirectAddressGroup_" + group.Group);
            var heading = U.Text(group.Heading, 13, true); heading.FontWeight = FontWeights.Medium; heading.FlowDirection = FlowDirection.LeftToRight;
            list.Children.Add(heading);
            for (var index = 0; index < group.Rows.Count; index++)
            {
                var row = group.Rows[index];
                var endpoint = U.Text(row.Endpoint, 13);
                endpoint.FontFamily = new FontFamily("Consolas"); endpoint.FlowDirection = FlowDirection.LeftToRight; endpoint.IsTextSelectionEnabled = true;
                var tone = row.Tone switch { "info" => ActivityTone.Info, "warning" => ActivityTone.Warning, _ => ActivityTone.Muted };
                var badge = AdminMonitorUi.Badge(row.Source, AdminMonitorUi.ToneColor(tone), 11, radius: 10, foreground: AdminMonitorUi.LabelColor(tone));
                badge.HorizontalAlignment = HorizontalAlignment.Left; badge.FlowDirection = FlowDirection.LeftToRight;
                var line = new DirectBetweenLine(endpoint, badge, 16, 4);
                AutomationProperties.SetAutomationId(line, "NetworkAccessDirectAddress_" + group.Group + "_" + (index + 1));
                AutomationProperties.SetName(line, row.Endpoint + " " + row.Source);
                list.Children.Add(line);
            }
            _addresses.Children.Add(list);
        }
    }

    private void FillFeatures(AdminDirectConnectionsHostView? view)
    {
        _networkSection.Visibility = view is { NetworkFeatures.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        _thisServerSection.Visibility = view is { LocalFeatures.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        _foldSection.Visibility = view is { FoldCount: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (view == null) { _networkRows.Children.Clear(); _thisServerRows.Children.Clear(); _listenerRows.Children.Clear(); _knobRows.Children.Clear(); return; }
        _networkHeading.Text = view.NetworkTitle; AutomationProperties.SetName(_networkHeading, view.NetworkTitle);
        Fill(_networkRows, view.NetworkFeatures, "NetworkAccessDirectFeature_", false);
        _thisServerHeading.Text = view.ThisServerTitle; AutomationProperties.SetName(_thisServerHeading, view.ThisServerTitle);
        Fill(_thisServerRows, view.LocalFeatures, "NetworkAccessDirectFeature_", false);
        _listenersBlock.Visibility = view.ListenersHeading != null ? Visibility.Visible : Visibility.Collapsed;
        _listenersHeading.Text = view.ListenersHeading ?? ""; AutomationProperties.SetName(_listenersHeading, view.ListenersHeading ?? "");
        Fill(_listenerRows, view.Listeners, "NetworkAccessDirectListener_", false);
        _tuningHeading.Text = view.TuningHeading; AutomationProperties.SetName(_tuningHeading, view.TuningHeading);
        Fill(_knobRows, view.Knobs, "NetworkAccessDirectKnob_", true);
        _fold.Update(false, view.FoldCount);
    }

    /// <summary>Rows are rebuilt from the view: their hairlines (divide-y) belong to the list, not the row.</summary>
    private static void Fill(StackPanel list, IReadOnlyList<AdminDirectConnectionsRowView> rows, string idPrefix, bool tuning)
    {
        list.Children.Clear();
        for (var index = 0; index < rows.Count; index++)
            list.Children.Add(new DirectDiagnosticRow(rows[index], idPrefix + rows[index].Key, tuning, first: index == 0));
    }

    private void ClearStatusArea()
    {
        _statusSignature = "";
        _tiles.Children.Clear(); _tiles.Visibility = Visibility.Collapsed;
        _addresses.Children.Clear();
        _networkRows.Children.Clear(); _thisServerRows.Children.Clear(); _listenerRows.Children.Clear(); _knobRows.Children.Clear();
        _networkSection.Visibility = Visibility.Collapsed; _thisServerSection.Visibility = Visibility.Collapsed; _foldSection.Visibility = Visibility.Collapsed;
        _addressesSection.Visibility = Visibility.Collapsed;
    }

    private static string Signature(IReadOnlyList<AdminDirectConnectionsTileView> tiles, IReadOnlyList<AdminDirectConnectionsAddressGroupView> groups, AdminDirectConnectionsHostView? view)
    {
        static string Rows(IEnumerable<AdminDirectConnectionsRowView> rows) =>
            string.Join("\u001e", rows.Select(row => string.Join("\u001d", new[] { row.Key, row.Label, row.Variable ?? "", row.Value }.Concat(row.Details))));
        var parts = new List<string>();
        parts.AddRange(tiles.Select(tile => string.Join("\u001d", new[] { tile.Label, tile.Value, tile.Dot?.ToString() ?? "" }.Concat(tile.Details))));
        parts.AddRange(groups.Select(group => group.Group + "\u001d" + group.Heading + "\u001d" + string.Join("\u001c", group.Rows.Select(row => row.Endpoint + "|" + row.Source + "|" + row.Tone))));
        if (view != null)
            parts.AddRange([view.NetworkTitle, Rows(view.NetworkFeatures), view.ThisServerTitle, Rows(view.LocalFeatures), view.ListenersHeading ?? "", Rows(view.Listeners), view.TuningHeading, Rows(view.Knobs), view.FoldCount.ToString()]);
        return string.Join("\u001f", parts);
    }

    /// <summary>Official formatDateTime(value, { seconds: false }): "date, time" under the display preferences.</summary>
    private static string FormatChecked(DateTimeOffset at) => $"{DateTimeDisplay.FormatDate(at)}, {DateTimeDisplay.FormatTime(at)}";

    private void SetChecking(bool checking)
    {
        _run.Button.IsEnabled = !checking;
        if (_checking == checking) return;
        _checking = checking;
        _run.Icon.Child = checking ? AdminMonitorUi.Spinner(16, ((SolidColorBrush)_run.Button.Foreground).Color, "loader-circle") : null;
        _run.Icon.Visibility = checking ? Visibility.Visible : Visibility.Collapsed;
        _run.Button.Padding = checking ? new(10, 0, 10, 0) : new(12, 0, 12, 0);
    }

    private static string? SettingsMessage(AdminFailureKind? failure) => AdminNetworkAccessSettingsPage.FailureMessage(failure);

    private static string StatusMessage(AdminDirectConnectionsState state)
    {
        if (state.StatusLimit is { } limit) return T.T("configure.native.network.limit", new { limit });
        if (SettingsMessage(state.StatusFailure) is { } message && state.StatusFailure is not (AdminFailureKind.InvalidResponse or AdminFailureKind.Transport)) return message;
        return T.T("configure.native.direct.statusFailed");
    }
}

/// <summary>
/// <c>flex flex-wrap items-center justify-between gap-3</c>: the note takes the left, the button the right; the button wraps
/// below the note only when both cannot share the line.
/// </summary>
internal sealed class DirectBetweenLine : Panel
{
    private readonly double _gap, _wrapGap;
    private readonly FrameworkElement _note, _action;
    private bool _wrap;
    /// <param name="gap">The space between the two on one line (12).</param>
    /// <param name="wrapGap">The space between them once the second wraps below (the same as gap).</param>
    internal DirectBetweenLine(FrameworkElement note, FrameworkElement action, double gap = 12, double wrapGap = -1)
    {
        _note = note; _action = action; _gap = gap; _wrapGap = wrapGap < 0 ? gap : wrapGap;
        Children.Add(note); Children.Add(action);
    }

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsInfinity(available.Width) ? 100000 : available.Width;
        _action.Measure(new(width, double.PositiveInfinity));
        _note.Measure(new(width, double.PositiveInfinity));
        var action = _action.DesiredSize;
        var note = _note.DesiredSize;
        _wrap = note.Width + _gap + action.Width > width + 1;
        if (_wrap) _note.Measure(new(width, double.PositiveInfinity));
        // Never ask the note for exactly its own desired width again: a fractional scale could then wrap it.
        else _note.Measure(new(Math.Max(width - _gap - action.Width, note.Width + 1), double.PositiveInfinity));
        note = _note.DesiredSize;
        var height = _wrap ? note.Height + _wrapGap + action.Height : Math.Max(note.Height, action.Height);
        return new(double.IsInfinity(available.Width) ? note.Width + _gap + action.Width : width, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var note = _note.DesiredSize; var action = _action.DesiredSize;
        if (_wrap)
        {
            _note.Arrange(new(0, 0, Math.Min(final.Width, note.Width), note.Height));
            _action.Arrange(new(0, note.Height + _wrapGap, Math.Min(final.Width, action.Width), action.Height));
        }
        else
        {
            var height = Math.Max(note.Height, action.Height);
            _note.Arrange(new(0, (height - note.Height) / 2, Math.Min(final.Width, note.Width), note.Height));
            _action.Arrange(new(Math.Max(0, final.Width - action.Width), (height - action.Height) / 2, action.Width, action.Height));
        }
        return final;
    }
}

/// <summary>
/// One <c>DiagnosticRow</c>: the label (and, for host tuning, the variable under it) on the left, the value on the label line at the
/// right, and the detail lines under the value (host tuning) or under the whole row. Server text is plain text, left to right.
/// </summary>
internal sealed class DirectDiagnosticRow : Grid
{
    private readonly TextBlock _value;

    internal string Label { get; }
    internal string Value { get; }
    internal string? Variable { get; }
    internal IReadOnlyList<string> Details { get; }
    internal TextBlock ValueText => _value;
    internal IEnumerable<TextBlock> DetailTexts => Children.OfType<StackPanel>().SelectMany(panel => panel.Children.OfType<TextBlock>());

    internal DirectDiagnosticRow(AdminDirectConnectionsRowView row, string id, bool tuning, bool first)
    {
        Label = row.Label; Value = row.Value; Variable = row.Variable; Details = row.Details;
        AutomationProperties.SetAutomationId(this, id);
        Padding = new(0, 8, 0, 8); ColumnSpacing = 24; RowSpacing = 4;
        BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Border, .6); BorderThickness = new(0, first ? 0 : 1, 0, 0);
        ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        // The label may wrap; for a tuning variable it is the plain name over the variable in monospace.
        var label = new StackPanel { Spacing = 0, MinWidth = 0 };
        if (row.Label.Length > 0)
        {
            var text = U.Text(row.Label, 14); text.FlowDirection = FlowDirection.LeftToRight; label.Children.Add(text);
        }
        if (row.Variable != null && tuning)
        {
            var variable = U.Text(row.Variable, 12, row.Label.Length > 0);
            variable.FontFamily = new FontFamily("Consolas"); variable.TextWrapping = TextWrapping.Wrap; variable.FlowDirection = FlowDirection.LeftToRight;
            label.Children.Add(variable);
        }
        Children.Add(label);
        if (tuning) SetRowSpan(label, 2);
        _value = U.Text(row.Value, 14); _value.HorizontalAlignment = HorizontalAlignment.Right; _value.TextAlignment = TextAlignment.Right; _value.FlowDirection = FlowDirection.LeftToRight;
        SetColumn(_value, 1); Children.Add(_value);
        var details = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0, Visibility = row.Details.Count > 0 ? Visibility.Visible : Visibility.Collapsed };
        foreach (var line in row.Details)
        {
            var text = U.Text(line, 12, true);
            text.TextAlignment = TextAlignment.Right; text.HorizontalAlignment = HorizontalAlignment.Right; text.FlowDirection = FlowDirection.LeftToRight;
            details.Children.Add(text);
        }
        SetRow(details, 1); SetColumn(details, tuning ? 1 : 0); SetColumnSpan(details, tuning ? 1 : 2);
        Children.Add(details);
        AutomationProperties.SetName(this, string.Join(" ", new[] { row.Label.Length > 0 ? row.Label : row.Variable, row.Value }.Concat(row.Details).Where(part => !string.IsNullOrEmpty(part))));
        // A value too long for its share of the row wraps instead of squeezing the label to nothing.
        SizeChanged += (_, _) =>
        {
            var cap = Math.Max(96, ActualWidth * .6);
            if (Math.Abs(_value.MaxWidth - cap) > 1 || double.IsInfinity(_value.MaxWidth)) _value.MaxWidth = cap;
        };
    }
}
