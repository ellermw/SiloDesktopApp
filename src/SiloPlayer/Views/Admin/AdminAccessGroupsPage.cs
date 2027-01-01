using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Views.Admin.AdminUserResourceUi;

namespace SiloPlayer.Views.Admin;

/// <summary>Official AdminAccessGroups list, create, editor, delete and member workflows at 217ff25. No dependency on the Users page.</summary>
public sealed partial class AdminAccessGroupsPage : Page, IAdminNavigationGuard, IAdminPageSuspension, IAdminGutterScrollPage
{
    private readonly AdminUserResourcesApi _api;
    private readonly AdminUserResourceHost _host;
    FrameworkElement IAdminGutterScrollPage.ScrollContent => _host.Body;
    private AdminRouteRequest _route = new(AdminRoute.AccessGroups);
    private IReadOnlyList<JsonElement> _groups = [], _libraries = [];
    private bool _available, _librariesReady;
    private int _visibleGroups = 60;
    private long _listRevision;
    private int _cardColumns = 1;
    private bool _cardWide;
    private readonly AdminLeaveGuard _leave;
    public AdminUserResourceController Session => _host.Session;
    public AdminAccessGroupsPage()
    {
        InitializeComponent(); NavigationCacheMode = NavigationCacheMode.Disabled;
        Id(this, "AdminAccessGroupsPage"); _api = App.Services.GetRequiredService<AdminUserResourcesApi>();
        _host = new(this, new(App.Services.GetRequiredService<AdminMonitorAuthority>()), LoadAsync, Clear);
        _host.StateChanged += UpdateActions;
        _leave = new(() => Session.Owner, () => Dirty || LiveDirty, () =>
        {
            // Only the guard's owner-checked callback may drop the acknowledged local draft.
            if (_liveCard?.Model is { NeedsReadback: true } unresolved) unresolved.LeaveUnverified();
            else _liveCard?.Model.Discard();
            if (!LiveDirty && Dirty) Discard();
        });
        Unloaded += (_, _) => RetireLiveCard();
        // The body, not the page: the page spans the shell gutters (IAdminGutterScrollPage).
        _host.Body.SizeChanged += (_, _) =>
        {
            var width = _host.Body.ActualWidth; var columns = width >= 1280 ? 3 : width >= 768 ? 2 : 1; var wide = width >= 1024;
            if (columns == _cardColumns && wide == _cardWide) return; _cardColumns = columns; _cardWide = wide;
            if (_route.Segments.Count == 0 && _available && _groups.Count > 0) RenderList();
        };
    }
    protected override void OnNavigatedTo(NavigationEventArgs e) { base.OnNavigatedTo(e); if (e.Parameter is AdminRouteRequest route) _route = route; }
    public bool RequiresLeaveConfirmation => _leave.RequiresConfirmation;
    public async Task<bool> CanLeaveAsync()
    {
        var allowed = await _leave.CanLeaveAsync(async _ =>
        {
            var model = _liveCard?.Model;
            var unverified = model?.OutcomeUnknown == true;
            var needsReadback = model?.NeedsReadback;
            bool Current() => ReferenceEquals(model, _liveCard?.Model) && model?.Saving != true &&
                model?.NeedsReadback == needsReadback && (model?.OutcomeUnknown == true) == unverified;
            if (!Current()) return false;
            var confirmed = unverified
                ? await _host.ConfirmAsync(AdminTvAccessText.T("access.card.leaveTitle"), AdminTvAccessText.T("access.card.leaveWarning"),
                    AdminTvAccessText.T("access.card.leave"), stillCurrent: Current)
                : await _host.ConfirmAsync("Discard unsaved changes?", "Your changes have not been saved.", "Discard", stillCurrent: Current);
            return confirmed && Current();
        });
        return allowed && !RequiresLeaveConfirmation;
    }
    public void SuspendAdminPage() { _host.Suspend(); RetireLiveCard(); }
    private static string G(string key, params (string Name, object? Value)[] args) => T("web.admin.access.groups." + key, args);

    private void Clear()
    {
        _editor = _limit = null; _draft = _baseline = null; _limitDraft = _limitBase = null; _invalid.Clear(); _bitrateText.Clear(); _maxProfilesText = "";
        _downloadSwitches = default; _requestDefaults = default; _limitFailed = false; _memberWrites.Clear();
        _memberQuery = ""; _memberVisible = 10; _listRevision++; _memberNotice = ""; _memberFailures.Clear(); _moveTarget = "";
        if (Session.Owner is not { IsCurrent: true }) RetireLiveCard();
        else if (_liveSlot != null) _liveSlot.Child = null;
        _liveSlot = null; _liveSettings = null; _liveFacts.Clear();
        _groups = _libraries = []; _accounts = _groupMembers = []; _memberRows = null; _selected.Clear(); _addRetry.Clear(); _writes.Clear(); _available = _librariesReady = _accountsReady = _accountsFailed = false;
        _host.Recovery.Children.Clear();
    }

    private void SetContent(params UIElement[] elements)
    {
        _host.Content.Children.Clear(); _writes.Clear();
        foreach (var element in elements) _host.Content.Children.Add(element);
    }
    /// <summary>A failed required read: the failure line above says why; this says what failed and offers the reload.</summary>
    private void ShowLoadFailed(string text, bool back = false)
    {
        var panel = Stack(8); if (back) panel.Children.Add(Button(G("allGroups"), "GroupBack", () => AdminShellPage.Open(new(AdminRoute.AccessGroups))));
        panel.Children.Add(Text(text)); panel.Children.Add(Button(T("common.retry"), "GroupRetry", () => _ = _host.ReloadAsync()));
        SetContent(panel); _host.RaiseChanged();
    }

    private async Task LoadAsync()
    {
        var pageOwner = Session.Owner;
        SetContent(Text(G("loadingList")));
        var capabilities = await Session.ReadAsync("capabilities", owner => _api.GroupCapabilitiesAsync(owner));
        if (!Session.IsCurrent(pageOwner)) return;
        if (capabilities.ValueKind != JsonValueKind.Object) { ShowLoadFailed(G("loadFailed"), _route.Segment(0) != null); return; }
        _available = capabilities.Flag("access_groups");
        if (!_available) { SetContent(LogsNativeUi.Header(G("title"), G("subtitle")), Text(G("unavailable"))); return; }
        if (pageOwner != null) _ = LoadLiveAsync(pageOwner);
        var groups = await Session.ReadAsync("groups", owner => _api.ConfigurationAsync(owner, cursor => _api.ListGroupsAsync(owner, cursor)));
        if (!Session.IsCurrent(pageOwner)) return;
        if (groups == null) { ShowLoadFailed(G("loadFailed"), _route.Segment(0) != null); return; }
        _groups = groups.OrderBy(x => x.Text("name").ToLowerInvariant(), StringComparer.CurrentCulture).ThenBy(x => long.TryParse(x.Text("id"), out var id) ? id : long.MaxValue).ToArray();
        var selected = _route.Segment(0);
        if (selected == null)
        {
            RenderList(); return;
        }
        await LoadEditorAsync(pageOwner, selected);
    }

    // ---------- list ----------
    private void RenderList()
    {
        var revision = ++_listRevision; _writes.Clear();
        var elements = new List<UIElement> { LogsNativeUi.Header(G("title"), G("subtitle"), WriteButton(G("newGroup"), "GroupNew", () => _ = CreateAsync(), accent: true)) };
        if (_groups.Count == 0) elements.Add(Panel(Section(G("empty.title"), Text(G("empty.body")))));
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 16 };
        for (var column = 0; column < _cardColumns; column++) grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var cardIndex = 0; var limitLabels = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
        var liveFacts = new Dictionary<string, Border>(StringComparer.Ordinal);
        foreach (var group in _groups.Take(_visibleGroups))
        {
            var id = group.Text("id"); var card = Stack(10);
            // Official card: the name is one cut line from the lg breakpoint up and at most two lines below it; the default mark and the member count are never cut.
            var nameText = _cardWide ? Truncated(group.Text("name"), 16) : Clamped(group.Text("name"), 2, 16);
            var head = new NameWithMark(nameText, group.Flag("is_default") ? Chip(G("card.default")) : null) { HorizontalAlignment = HorizontalAlignment.Left };
            var top = new Grid(); top.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); top.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var title = Stack(2); title.Children.Add(head); if (group.Text("description") is { Length: > 0 } description) title.Children.Add(Clamped(description, 2, 12, true));
            var members = Chip(G("card.memberCount", ("count", group.Number("member_count")), ("count_text", group.Number("member_count")))); Grid.SetColumn(members, 1);
            top.Children.Add(title); top.Children.Add(members); card.Children.Add(top);
            var facts = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
            var libraries = group.Member("library_ids") is { ValueKind: JsonValueKind.Array } ids ? G("card.libraryCount", ("count", ids.GetArrayLength()), ("count_text", ids.GetArrayLength())) : G("card.allLibraries");
            foreach (var fact in new[] { libraries, G(group.Flag("download_allowed") ? "card.downloadsOn" : "card.downloadsOff"),
                G("card.streams", ("count", Math.Max(group.Number("max_streams"), 0)), ("count_text", Math.Max(group.Number("max_streams"), 0))), G(group.Flag("requests_allowed") ? "card.requestsOn" : "card.requestsOff") })
                facts.Children.Add(Chip(fact));
            if (group.Flag("requests_allowed")) { var terms = Chip(""); terms.Visibility = Visibility.Collapsed; facts.Children.Add(terms); limitLabels[id] = (TextBlock)terms.Child; }
            AddLiveFact(facts, id, group.Flag("requests_allowed"), liveFacts);
            card.Children.Add(facts);
            var button = Id(new Button { Content = card, Padding = new(20), HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new(16),
                Background = Brush("SurfaceBrush"), BorderBrush = Brush("BorderBrush"), BorderThickness = new(1) }, "GroupCard_" + id);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, AdminNameText.Label(group.Text("name"), 200));
            StretchForLive(button);
            button.Click += (_, _) => AdminShellPage.Open(AdminRouteRequest.AccessGroup(id));
            if (cardIndex % _cardColumns == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(button, cardIndex / _cardColumns); Grid.SetColumn(button, cardIndex % _cardColumns); cardIndex++; grid.Children.Add(button);
        }
        elements.Add(grid);
        if (_groups.Count > _visibleGroups) elements.Add(Button("Show more groups", "GroupMoreCards", () => { _visibleGroups += 60; RenderList(); }));
        SetContent([.. elements]); UpdateActions(); _ = LoadCardLimitsAsync(revision, limitLabels, liveFacts);
    }
    /// <summary>The group's own approval and limit, when it sets any, and what it gives of restricted Live, on its card. A failed read leaves the card without that chip; nothing else is affected.</summary>
    private async Task LoadCardLimitsAsync(long revision, IReadOnlyDictionary<string, TextBlock> labels, IReadOnlyDictionary<string, Border> live)
    {
        var pageOwner = Session.Owner;
        foreach (var batch in labels.Keys.Union(live.Keys).Chunk(4))
        {
            if (!Session.IsCurrent(pageOwner) || revision != _listRevision) return;
            await Task.WhenAll(batch.Select(async id =>
            {
                var reading = labels.ContainsKey(id)
                    ? Session.ReadAsync("card-limit-" + id, async owner => { try { return await _api.GetGroupLimitAsync(owner, id); } catch (ApiException) { return null; } })
                    : Task.FromResult<AdminResourceDocument?>(null);
                var fact = live.ContainsKey(id) ? ReadLiveFactAsync(id) : Task.FromResult<string?>(null);
                await Task.WhenAll(reading, fact);
                if (!Session.IsCurrent(pageOwner) || revision != _listRevision) return;
                // Both are drawn in one step, so that neither pushes the other once it is on screen.
                if (await reading is { } limit && AdminRequestAccess.GroupSummary(AdminRequestLayer.From(limit.Value)) is { Length: > 0 } summary)
                {
                    labels[id].Text = summary; if (labels[id].Parent is Border border) border.Visibility = Visibility.Visible;
                }
                if (await fact is { } words) ShowLiveFact(id, live[id], words);
            }));
        }
    }

    private async Task CreateAsync()
    {
        var owner = Session.Owner; var input = Input(G("create.nameLabel"), "NewGroupName", ""); input.PlaceholderText = G("create.placeholder");
        string? createdId = null;
        var created = await _host.SaveDialogAsync(G("newGroup"), input, G("create.submit"), () => !string.IsNullOrWhiteSpace(input.Text), async () =>
        {
            var written = false;
            await Session.WriteAsync(async lease => { var group = await _api.CreateGroupAsync(lease, input.Text); createdId = group.Text("id"); written = true; });
            return written;
        });
        // Do not pull the admin away if they moved on while the group was created.
        if (created && createdId != null && Session.IsCurrent(owner)) AdminShellPage.Open(AdminRouteRequest.AccessGroup(createdId));
    }

    private readonly List<Button> _writes = [];
    private Button WriteButton(string label, string id, Action command, bool accent = false)
    {
        var owner = Session.Owner;
        var button = Button(label, id, () => { if (Session.IsCurrent(owner) && !Session.Busy && !Session.NeedsReview) command(); }, accent);
        _writes.Add(button); return button;
    }
}
