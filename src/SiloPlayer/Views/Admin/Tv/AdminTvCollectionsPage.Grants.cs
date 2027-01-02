using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;
using TvUi = SiloPlayer.Views.Admin.Tv.AdminTvCollectionsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// "Who can see it": everyone or chosen profiles, the profiles that hold the collection and every account to grant more (WebUI
/// <c>CollectionGrantsPanel.tsx</c>), and below them who may watch it (<c>.Reach.cs</c>). It opens on demand, and reads what only it shows then.
/// </summary>
public sealed partial class AdminTvCollectionsPage
{
    private AdminTvCollectionSection _who = null!;
    private Border _whoPanel = null!;
    private AdminTvCollectionRadioCards _visibility = null!;
    private TextBlock _grantsTitle = null!, _grantsNone = null!, _grantsLoading = null!, _accountsNone = null!, _accountsFailed = null!;
    private AdminTvCollectionRetry _grantsFailed = null!;
    private Grid _grantColumns = null!;
    private AdminTvCollectionList<AdminTvCollectionGrantView> _held = null!;
    private AdminTvCollectionList<AdminTvCollectionAccountView> _accounts = null!;
    private TextBox _accountSearch = null!;
    private Border _accountsFrame = null!, _accountsBar = null!;
    private bool? _grantsBeside;

    private void BuildWho()
    {
        _grantsBeside = null;
        _visibility = new("TvCollectionWho", Text.T("collections.filter.title"),
            ("everyone", Text.T("collections.filter.show"), Text.T("collections.filter.showHelp")),
            ("chosen", Text.T("collections.create.visibility.grantedOnly"), Text.T("collections.filter.grantedHelp")), everyone => _editor?.SetDefaultVisible(everyone));

        _grantsTitle = Kit.Polite(Kit.Named(TvUi.Heading("", 14, AutomationHeadingLevel.Level3), "TvCollectionGrantsTitle"));
        var help = Kit.Text(Text.T("collections.profileHelp"), 13, muted: true);
        _grantsFailed = new("TvCollectionGrantsFailed", _touch, () => _ = _editor?.RetryGrantsAsync(), Text.T("builder.grants.loadFailed"));
        _grantsLoading = Kit.Polite(Kit.Text(Text.T("common.loading"), muted: true));

        _held = new(() => new AdminTvCollectionGrantView(_touch, (profiles, granted) => _editor?.Grant(profiles, granted)), 12);
        _grantsNone = Kit.Named(Kit.Text(Text.T("builder.grants.none"), muted: true), "TvCollectionGrantsNone");
        var held = Column(Text.T("builder.grants.held"), "TvCollectionGrantsHeld", _grantsNone, _held.Root);

        _accountSearch = _touch.Add(LogsNativeUi.Input(Text.T("builder.grants.search"), "TvCollectionAccountSearch", double.NaN));
        _accountSearch.MinWidth = 0;
        _accountSearch.BorderBrush = Ui.Brush("InputBorderBrush");
        _accountSearch.TextChanging += (_, args) => { if (args.IsContentChanging) _editor?.SetAccountSearch(_accountSearch.Text); };
        _accounts = new(() => new AdminTvCollectionAccountView(_touch, (profiles, granted) => _editor?.Grant(profiles, granted)));
        _accountsFrame = Kit.Named(TvUi.ListFrame(TvUi.ListScroll(_accounts.Root, 384)), "TvCollectionAccounts", Text.T("builder.grants.accounts"));
        _accountsBar = Kit.Decorative(AdminSettingsUi.Skeleton(134));
        _accountsBar.CornerRadius = new(Kit.RadiusXl);
        _accountsNone = Kit.Polite(Kit.Text(Text.T("builder.grants.noAccounts"), muted: true));
        _accountsFailed = TvUi.Problem("TvCollectionAccountsFailed");
        var accounts = Column(Text.T("builder.grants.accounts"), "TvCollectionGrantsAccounts", _accountSearch, _accountsFailed, _accountsNone, _accountsBar, _accountsFrame);

        _grantColumns = new Grid { ColumnSpacing = 24, RowSpacing = 24, Children = { held, accounts } };
        var grants = new StackPanel { Spacing = 16, Children = { new StackPanel { Spacing = 4, Children = { _grantsTitle, help } }, _grantsFailed.Root, _grantsLoading, _grantColumns } };
        BuildReach();
        _who = new(Text.T("collections.who.title"), "TvCollectionWhoSection", 16, new StackPanel { Spacing = 20, Children = {
            new StackPanel { Spacing = 8, Children = { Kit.Text(Text.T("collections.filter.title"), medium: true), Kit.Text(Text.T("collections.filter.help"), 12, muted: true), _visibility } },
            grants, _reachPanel } })
        {
            // It is drawn at once: it does not open on what it had before.
            Opened = () => { _editor?.OpenWho(); Draw(); },
        };
        _whoPanel = Kit.Named(Kit.Panel(_who.Root, Kit.Radius2Xl, 20), "TvCollectionWhoPanel", Text.T("collections.who.title"));
        Kit.Show(_whoPanel, false);
        _editorParts.Children.Add(_whoPanel);

        static StackPanel Column(string title, string id, params FrameworkElement[] parts)
        {
            var name = Kit.Text(title, medium: true);
            AutomationProperties.SetHeadingLevel(name, AutomationHeadingLevel.Level4);
            var column = Kit.Named(new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Top, Children = { name } }, id, title);
            foreach (var part in parts) column.Children.Add(part);
            return column;
        }
    }

    private void FitWho(double window)
    {
        _whoPanel.Padding = new(window >= TvUi.Small ? 20 : 16);
        _who.Fit(window);
        _reach.Fit(window);
        _visibility.SetBeside(window >= TvUi.Small);
        var beside = window >= TvUi.Wide;
        if (_grantsBeside == beside) return;
        _grantsBeside = beside;
        _grantColumns.ColumnDefinitions.Clear();
        _grantColumns.RowDefinitions.Clear();
        for (var at = 0; at < 2; at++)
        {
            if (beside) _grantColumns.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            else _grantColumns.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetColumn((FrameworkElement)_grantColumns.Children[at], beside ? at : 0);
            Grid.SetRow((FrameworkElement)_grantColumns.Children[at], beside ? 0 : at);
        }
    }

    private void DrawWho(AdminTvCollectionEditorController editor)
    {
        _who.Show(editor.WhoSummary);
        if (!_who.IsOpen) return;
        // After the page was made again under it, it is asked for again.
        if (editor.Reach == null) editor.OpenWho();
        _visibility.Show(editor.Details.DefaultVisible, editor.CanEdit);
        AdminSettingsUi.UpdateLiveText(_grantsTitle, editor.GrantsTitle);
        _grantsFailed.Show(editor.GrantsFailed);
        Kit.Show(_grantsLoading, editor.GrantsLoading);
        var known = !editor.GrantsFailed && !editor.GrantsLoading;
        Kit.Show(_grantColumns, known);
        if (known) DrawGrants(editor);
        DrawReach(editor);
    }

    private void DrawGrants(AdminTvCollectionEditorController editor)
    {
        var enabled = editor.CanEdit;
        var groups = editor.GrantGroups;
        Kit.Show(_grantsNone, groups.Count == 0);
        Kit.Show(_held.Root, groups.Count > 0);
        _held.Show([.. groups.Select(group => group.UserId)], (view, at) => view.Show(groups[at], enabled));

        var accounts = editor.Accounts;
        TvUi.Say(_accountsFailed, editor.AccountsFailed ? Text.T("builder.grants.accountsFailed") : null);
        Kit.Show(_accountsBar, accounts == null && !editor.AccountsFailed);
        Kit.Show(_accountsNone, accounts is { Count: 0 });
        Kit.Show(_accountsFrame, accounts is { Count: > 0 });
        if (accounts != null) _accounts.Show([.. accounts.Select(account => account.Id)], (view, at) => view.Show(accounts[at], first: at == 0, editor.IsGranted, enabled));
    }
}

/// <summary>One profile: a tick box with its name, and whether it is a child's.</summary>
internal sealed class AdminTvCollectionProfileTick
{
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false));
    private readonly Border _child = Kit.Badge(Kit.Text(Text.T("builder.grants.child")));
    private AdminTvCollectionProfile? _profile;

    internal AdminTvCollectionTick Root { get; }

    internal AdminTvCollectionProfileTick(Action<AdminTvCollectionProfile, bool> turned)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(_name);
        Grid.SetColumn(_child, 1);
        row.Children.Add(_child);
        Root = new(row, 10, Kit.RadiusLg);
        Root.Turned += on => { if (_profile != null) turned(_profile, on); };
    }

    internal void Show(AdminTvCollectionProfile profile, bool granted, bool enabled, string where)
    {
        _profile = profile;
        Kit.SetText(_name, profile.ProfileName);
        Kit.Show(_child, profile.IsChild);
        Root.Show($"TvCollection{where}_{profile.UserId}_{profile.ProfileId}", profile.ProfileName, granted, enabled);
        Root.Fact = profile.IsChild ? Text.T("builder.grants.child") : "";
    }
}

/// <summary>Ticks of profiles under each other. The views are kept for the next that are shown.</summary>
internal sealed class AdminTvCollectionProfileTicks(Action<IReadOnlyList<AdminTvCollectionProfile>, bool> grant, string where)
{
    private readonly List<AdminTvCollectionProfileTick> _ticks = [];

    internal StackPanel Root { get; } = new();

    internal void Show(IReadOnlyList<AdminTvCollectionProfile> profiles, Func<AdminTvCollectionProfile, bool> granted, bool enabled)
    {
        while (_ticks.Count < profiles.Count)
        {
            var tick = new AdminTvCollectionProfileTick((profile, on) => grant([profile], on));
            _ticks.Add(tick);
            Root.Children.Add(tick.Root);
        }
        for (var at = 0; at < _ticks.Count; at++)
        {
            Kit.Show(_ticks[at].Root, at < profiles.Count);
            if (at < profiles.Count) _ticks[at].Show(profiles[at], granted(profiles[at]), enabled, where);
        }
    }
}

/// <summary>The profiles of one account that hold the collection, each to untick, or all at once.</summary>
internal sealed class AdminTvCollectionGrantView : Grid
{
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false));
    private readonly Button _revoke;
    private readonly AdminTvCollectionProfileTicks _ticks;
    private AdminTvCollectionGrantGroup? _group;

    internal AdminTvCollectionGrantView(AdminTvCollectionTouch touch, Action<IReadOnlyList<AdminTvCollectionProfile>, bool> grant)
    {
        Padding = new(8);
        CornerRadius = new(Kit.RadiusXl);
        BorderThickness = new(1);
        BorderBrush = Kit.Line;
        _name.FontWeight = FontWeights.SemiBold;
        _revoke = touch.Add(Kit.Action(Text.T("builder.grants.revokeAll"), "", style: "GhostButtonStyle"));
        _revoke.Click += (_, _) => { if (_group != null) grant(_group.Profiles, false); };
        _ticks = new(grant, "Granted");
        var head = new Grid { ColumnSpacing = 8, Padding = new(10, 4, 10, 4) };
        head.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head.Children.Add(_name);
        Grid.SetColumn(_revoke, 1);
        head.Children.Add(_revoke);
        Children.Add(new StackPanel { Children = { head, _ticks.Root } });
    }

    internal void Show(AdminTvCollectionGrantGroup group, bool enabled)
    {
        _group = group;
        Kit.SetText(_name, group.Title);
        Kit.Named(_revoke, "TvCollectionRevoke_" + group.UserId, Text.T("builder.grants.revokeAllOf", ("name", group.Title)));
        _revoke.IsEnabled = enabled;
        _ticks.Show(group.Profiles, _ => true, enabled);
    }
}

/// <summary>One account of the server: it opens to its profiles (WebUI <c>AccountProfiles</c>).</summary>
internal sealed class AdminTvCollectionAccountView : Grid
{
    private readonly AdminTvCollectionDisclosure _head;
    private readonly TextBlock _name = TvUi.FromContent(Kit.Text("", wrap: false, medium: true));
    private readonly TextBlock _granted = Kit.Text("", 12, muted: true, wrap: false);
    private readonly Viewbox _arrow = Kit.Icon("chevron-down", 16);
    private readonly RotateTransform _turned = new() { CenterX = 8, CenterY = 8 };
    private readonly StackPanel _profiles = new() { Padding = new(28, 0, 8, 8) };
    private readonly TextBlock _loading = Kit.Polite(Kit.Text(Text.T("common.loading"), 12, muted: true));
    private readonly TextBlock _failed = TvUi.Problem("", 12);
    private readonly Button _all;
    private readonly AdminTvCollectionProfileTicks _ticks;
    private AdminTvCollectionAccountRow? _account;
    private bool _open;

    internal AdminTvCollectionAccountView(AdminTvCollectionTouch touch, Action<IReadOnlyList<AdminTvCollectionProfile>, bool> grant)
    {
        BorderBrush = Ui.Solid(Ui.Border, .6);
        _arrow.RenderTransform = _turned;
        var line = new Grid { ColumnSpacing = 8 };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) line.ColumnDefinitions.Add(new() { Width = width });
        line.Children.Add(_arrow);
        Grid.SetColumn(_name, 1);
        line.Children.Add(_name);
        Grid.SetColumn(_granted, 2);
        line.Children.Add(_granted);
        _head = new(() => _account?.IsOpen == true, open => { if (_account is { } account && account.IsOpen != open) account.Toggle(); }, new(12, 8, 12, 8), ground: true) { Content = line, MinHeight = 44 };
        _head.Click += (_, _) => _account?.Toggle();
        _all = touch.Add(Kit.Action(Text.T("builder.grants.grantAll"), "", style: "GhostButtonStyle"));
        _all.HorizontalAlignment = HorizontalAlignment.Left;
        _all.Click += (_, _) => _account?.GrantAll();
        _loading.Margin = _failed.Margin = new(0, 8, 0, 8);
        _ticks = new(grant, "Account");
        foreach (var part in new FrameworkElement[] { _loading, _failed, _all, _ticks.Root }) _profiles.Children.Add(part);
        Children.Add(new StackPanel { Children = { _head, _profiles } });
        Kit.Show(_profiles, false);
        _turned.Angle = -90;
    }

    internal void Show(AdminTvCollectionAccountRow account, bool first, Func<AdminTvCollectionProfile, bool> granted, bool enabled)
    {
        var other = !ReferenceEquals(_account, account);
        _account = account;
        BorderThickness = new(0, first ? 0 : 1, 0, 0);
        if (other)
        {
            Kit.SetText(_name, account.Name);
            Kit.Named(_head, "TvCollectionAccount_" + account.Id, account.Name);
            AutomationProperties.SetAutomationId(_all, "TvCollectionGrantAll_" + account.Id);
        }
        var held = account.Granted ?? "";
        Kit.SetText(_granted, held);
        if (AutomationProperties.GetHelpText(_head) != held) AutomationProperties.SetHelpText(_head, held);
        if (_open != account.IsOpen)
        {
            _open = account.IsOpen;
            _turned.Angle = _open ? 0 : -90;
            Kit.Show(_profiles, _open);
            // A view that is given another account was not opened: it only shows one that is.
            if (!other) _head.Report(_open);
        }
        if (!_open) return;
        Kit.Show(_loading, account is { Profiles: null, Failed: false });
        TvUi.Say(_failed, account.Failed ? Text.T("builder.grants.profilesFailed") : null);
        Kit.Show(_all, account.OffersAll);
        _all.IsEnabled = enabled;
        _ticks.Show(account.Profiles ?? [], granted, enabled);
    }
}
