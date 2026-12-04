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
using Windows.UI;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// "Access groups from provider groups" (official <c>ProviderGroupMappingSection</c>, Silo Server a55887d31): the section that sits after the provider group and before
/// Network sign-in. It keeps to the section's own state in <see cref="AdminSignInGroupMappingSection"/>, saves on its own buttons, and is drawn again only when its rows
/// change (a read, a rule added, removed or moved, a discard, a save): typing in a box and every other edit only bring what depends on them up to date, in place.
/// </summary>
public sealed partial class AdminSignInSettingsPage
{
    private StackPanel? _mappingHost;
    private readonly List<Action> _mappingSyncs = [];
    private readonly Dictionary<string, Control> _mappingControls = [];
    private int _mappingBuilt = -1, _mappingFocusSeen;
    private AdminGroupMappingPhase _mappingBuiltPhase;
    private bool _mappingSync;
    private string? _mappingFocus;
    private ContentControl? _mappingFeedback;
    private const string MappingId = "SignInGroupMapping";

    /// <summary>The count of times the section's rows were drawn. For tests: typing in a rule's box must not change it.</summary>
    public int GroupMappingBuildCount { get; private set; }

    private void ResetMapping()
    {
        _mappingHost = null; _mappingSyncs.Clear(); _mappingControls.Clear(); _mappingBuilt = -1; _mappingBuiltPhase = AdminGroupMappingPhase.None; _mappingFeedback = null;
    }

    private void AddMappingHost()
    {
        _mappingHost = new StackPanel(); _ui.Fields.Children.Add(_mappingHost); _mappingBuilt = -1; _mappingBuiltPhase = AdminGroupMappingPhase.None;
        RenderMapping();
    }

    private void RenderMapping()
    {
        if (_mappingHost is not { } host) return;
        var section = Controller.GroupMapping;
        var phase = section.Available ? section.Phase : AdminGroupMappingPhase.None; var structure = section.Structure;
        var prior = _mappingSync; _mappingSync = true;
        try
        {
            if (phase != _mappingBuiltPhase || structure != _mappingBuilt)
            {
                // A failed save's sentence holds focus; the rows are drawn again when the rules are read back, and the new sentence takes it over.
                var feedbackFocused = _mappingFeedback is { FocusState: not FocusState.Unfocused };
                BuildMapping(host, section, phase); _mappingBuilt = structure; _mappingBuiltPhase = phase;
                if (feedbackFocused && _mappingFeedback is { } kept) DispatcherQueue.TryEnqueue(() => kept.Focus(FocusState.Programmatic));
                if (_mappingFocus is { } id && _mappingControls.TryGetValue(id, out var target)) DispatcherQueue.TryEnqueue(() => { if (target.IsEnabled) target.Focus(FocusState.Programmatic); });
                _mappingFocus = null;
            }
            if (phase == AdminGroupMappingPhase.Ready) foreach (var sync in _mappingSyncs) sync();
            if (section.FocusFeedback != _mappingFocusSeen)
            {
                _mappingFocusSeen = section.FocusFeedback;
                if (_mappingFeedback is { } feedback) DispatcherQueue.TryEnqueue(() => feedback.Focus(FocusState.Programmatic));
            }
        }
        finally { _mappingSync = prior; }
    }

    private void BuildMapping(StackPanel host, AdminSignInGroupMappingSection section, AdminGroupMappingPhase phase)
    {
        GroupMappingBuildCount++;
        AdminAccessPageUi.ClearPrivateControls(host); host.Children.Clear(); _mappingSyncs.Clear(); _mappingControls.Clear(); _mappingFeedback = null;
        if (phase == AdminGroupMappingPhase.None || section.Provider is not { } provider) return;
        var name = Plain(provider.Name, 60);
        var title = T("groupMapping.title");
        if (phase == AdminGroupMappingPhase.Loading)
        {
            var loading = new AdminSettingsGroup(title); var skeleton = U.Skeleton(64); skeleton.Margin = new(0, 12, 0, 12); AutomationProperties.SetAutomationId(skeleton, MappingId + "Loading"); loading.Add(skeleton); host.Children.Add(loading);
            return;
        }
        if (phase == AdminGroupMappingPhase.Failed || section.Mapping is not { } mapping || section.Draft is not { } initial)
        {
            var failed = new AdminSettingsGroup(title); var text = U.Text(T("groupMapping.loadFailed"), 14, true); text.Margin = new(0, 12, 0, 12);
            AutomationProperties.SetAutomationId(text, MappingId + "LoadFailed"); AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite); failed.Add(text); host.Children.Add(failed);
            return;
        }
        var description = T("groupMapping.description", new { name });
        var group = new AdminSettingsGroup(title, description);
        AutomationProperties.SetAutomationId(group, MappingId + "Group");
        host.Children.Add(group);
        if (!mapping.Supported)
        {
            var unsupported = U.Text(T("groupMapping.unsupported", new { name }), 14, true); unsupported.Margin = new(0, 12, 0, 12);
            AutomationProperties.SetAutomationId(unsupported, MappingId + "Unsupported"); AutomationProperties.SetLiveSetting(unsupported, AutomationLiveSetting.Polite); group.Add(unsupported);
            _mappingSyncs.Add(() => group.State(false, description));
            return;
        }
        var groups = section.Groups;

        // Set access groups from groups.
        var enabled = new ToggleSwitch { OffContent = "", OnContent = "", MinWidth = 0 }; AutomationProperties.SetAutomationId(enabled, MappingId + "Enabled");
        var enabledRow = new AdminSettingsRow(T("groupMapping.enabledLabel"), T("groupMapping.enabledDescription", new { name }), enabled);
        var providerOff = U.Text(T("groupMapping.providerOff", new { name }), 13, true); providerOff.Margin = new(0, 2, 0, 0); providerOff.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(providerOff, MappingId + "ProviderOff"); enabledRow.AddStatus(providerOff);
        var releasing = U.Status(T("groupMapping.releasing"), MappingId + "Releasing"); enabledRow.AddStatus(releasing);
        enabled.Toggled += (_, _) => { if (!_mappingSync) section.SetEnabled(enabled.IsOn); };
        group.Add(enabledRow);

        // Fallback group.
        var fallback = U.Select(T("groupMapping.fallbackLabel"), MappingId + "Fallback", groups.Select(g => (g.Id, Plain(g.Name, 120)))); fallback.PlaceholderText = T("groupMapping.chooseGroup");
        U.UseInputEdge(fallback); _mappingControls[MappingId + "Fallback"] = fallback;
        var fallbackRow = new AdminSettingsRow(T("groupMapping.fallbackLabel"), T("groupMapping.fallbackDescription"), fallback);
        fallback.SelectionChanged += (_, _) => { if (!_mappingSync) section.SetFallback(AdminAccessPageUi.Selected(fallback)); };
        group.Add(fallbackRow);

        // The provider reports groups from another source than the rules were written for.
        if (AdminSignInGroupMappingRules.SourceChanged(mapping, initial))
        {
            var notice = new Grid { ColumnSpacing = 12, RowSpacing = 8, Padding = new(0, 14, 0, 14), BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Border, .6), BorderThickness = new(0, 0, 0, 1) };
            var said = U.Text(T("groupMapping.sourceChanged", new { name }), 14); said.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Amber400);
            AutomationProperties.SetAutomationId(said, MappingId + "SourceChanged"); AutomationProperties.SetLiveSetting(said, AutomationLiveSetting.Polite);
            var use = U.Action(T("groupMapping.useNewSource"), MappingId + "UseSource"); use.Height = 32; _mappingControls[MappingId + "UseSource"] = use;
            use.Click += (_, _) => section.UseNewSource();
            Adaptive(notice, said, use);
            group.Add(notice);
        }

        // Ordered rules.
        var rules = new Border { Padding = new(0, 14, 0, 14), BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Border, .6) };
        var rulesBody = new StackPanel(); rules.Child = rulesBody;
        var label = U.Text(T("groupMapping.rulesLabel"), 14); label.FontWeight = FontWeights.Medium; rulesBody.Children.Add(label);
        var rulesHelp = U.Text(T("groupMapping.rulesDescription"), 12, true); rulesHelp.Margin = new(0, 4, 0, 0); rulesBody.Children.Add(rulesHelp);
        var list = new StackPanel { Spacing = 8, Margin = new(0, 12, 0, 0) }; AutomationProperties.SetAutomationId(list, MappingId + "Rules"); rulesBody.Children.Add(list);
        var ruleControls = new List<Control>();
        for (var index = 0; index < initial.Rules.Count; index++) list.Children.Add(RuleRow(section, mapping, groups, initial.Rules[index], index, initial.Rules.Count, ruleControls));
        if (initial.Rules.Count == 0)
        {
            var none = U.Text(T("groupMapping.noRules"), 12, true); none.Margin = new(0, 8, 0, 0); AutomationProperties.SetAutomationId(none, MappingId + "NoRules"); rulesBody.Children.Add(none);
        }
        var add = U.Action(T("groupMapping.addRule"), MappingId + "Add"); add.Height = 32; add.HorizontalAlignment = HorizontalAlignment.Left; add.Margin = new(0, 12, 0, 0); _mappingControls[MappingId + "Add"] = add;
        add.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { WebUiIcon.Create("plus", 16, U.Brush("PrimaryTextBrush")), new TextBlock { Text = T("groupMapping.addRule"), FontSize = 14, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center } } };
        add.Click += (_, _) => { _mappingFocus = MappingId + "Add"; section.AddRule(); };
        rulesBody.Children.Add(add);
        group.Add(rules);

        // Linked accounts the rules place, and the ones an administrator keeps.
        var choose = U.Action(T("groupMapping.chooseAccounts"), MappingId + "Choose"); choose.Height = 32; _mappingControls[MappingId + "Choose"] = choose;
        var accountsRow = new AdminSettingsRow(T("groupMapping.accountsLabel"), T("groupMapping.accountsManaged", new { count = mapping.ManagedAccounts }), choose);
        var pinned = U.Text(T("groupMapping.accountsPinned", new { count = mapping.PinnedAccounts }), 13, true); pinned.Margin = new(0, 2, 0, 0); AutomationProperties.SetAutomationId(pinned, MappingId + "Pinned"); accountsRow.AddStatus(pinned);
        choose.Click += async (_, _) => await ShowAdoptDialogAsync();
        group.Add(accountsRow);

        // The section's own buttons.
        var save = U.Action(AdminText.T("common.save"), MappingId + "Save", primary: true); _mappingControls[MappingId + "Save"] = save;
        var discard = U.Action(T("groupMapping.discard"), MappingId + "Discard"); discard.BorderThickness = new(0); _mappingControls[MappingId + "Discard"] = discard;
        var feedback = new ContentControl { IsTabStop = true, Padding = new(0, 4, 0, 4), VerticalAlignment = VerticalAlignment.Center, UseSystemFocusVisuals = true, Content = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight } };
        AutomationProperties.SetAutomationId(feedback, MappingId + "Feedback"); AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite); _mappingFeedback = feedback;
        // The result's sentence takes what is left of the line and wraps there, so a long server message never runs out of the section.
        var buttons = new Grid { ColumnSpacing = 12 };
        buttons.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); buttons.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); buttons.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Grid.SetColumn(discard, 1); Grid.SetColumn(feedback, 2); feedback.HorizontalAlignment = HorizontalAlignment.Left; feedback.HorizontalContentAlignment = HorizontalAlignment.Left;
        buttons.Children.Add(save); buttons.Children.Add(discard); buttons.Children.Add(feedback);
        var actions = new Border { Padding = new(0, 14, 0, 14), Child = buttons };
        group.Add(actions);
        save.Click += async (_, _) => await SaveMappingAsync(section);
        discard.Click += (_, _) => { _mappingFocus = MappingId + "Add"; section.Discard(); };

        // Everything that follows the draft or the last answer, brought up to date in place.
        _mappingSyncs.Add(() =>
        {
            var draft = section.Draft ?? initial; var saved = section.Saved ?? initial; var live = section.Mapping ?? mapping; var saving = section.Saving;
            group.State(section.Dirty, description);
            enabled.IsOn = draft.Enabled; enabled.IsEnabled = !saving && !AdminSignInGroupMappingRules.EnabledSwitchLocked(live, draft);
            AutomationProperties.SetName(enabled, T("groupMapping.enabledLabel"));
            var status = AdminSignInGroupMappingRules.EnabledStatus(live, draft);
            providerOff.Visibility = status == AdminGroupMappingEnabledStatus.ProviderOff ? Visibility.Visible : Visibility.Collapsed;
            releasing.Visibility = status == AdminGroupMappingEnabledStatus.Releasing ? Visibility.Visible : Visibility.Collapsed;
            enabledRow.State(draft.Enabled != saved.Enabled, false); fallbackRow.State(draft.Fallback != saved.Fallback, false);
            AdminAccessPageUi.Select(fallback, draft.Fallback); if (fallback.SelectedItem == null) fallback.SelectedIndex = -1;
            fallback.IsEnabled = !saving; add.IsEnabled = !saving;
            // A move or remove button that has nowhere to go (the first rule's up, the last rule's down) stays off whatever else is on.
            foreach (var control in ruleControls) control.IsEnabled = !saving && (control is not Button || control.Tag is true);
            choose.IsEnabled = live.PinnedAccounts > 0;
            save.IsEnabled = section.CanSave; discard.IsEnabled = section.CanDiscard;
            if (section.Feedback is { } result)
            {
                var text = (TextBlock)feedback.Content; text.Text = result.Text; text.Foreground = result.Ok ? new SolidColorBrush(Color.FromArgb(255, 0x4A, 0xDE, 0x80)) : new SolidColorBrush(AdminMonitorUi.Destructive);
                AutomationProperties.SetName(feedback, result.Text); feedback.Visibility = Visibility.Visible;
            }
            else { ((TextBlock)feedback.Content).Text = ""; AutomationProperties.SetName(feedback, ""); feedback.Visibility = Visibility.Collapsed; }
        });
    }

    private async Task SaveMappingAsync(AdminSignInGroupMappingSection section)
    {
        if (!section.CanSave) return;
        if (section.NeedsTurnOffConfirmation && section.Mapping is { } mapping && section.Draft is { } draft)
        {
            var owner = Controller.Owner;
            if (!await ConfirmAsync(T("groupMapping.offConfirmTitle"), AdminSignInGroupMappingRules.TurnOffDescription(mapping, draft, section.Groups), T("groupMapping.offConfirmAction"), destructive: true) || !ReferenceEquals(owner, Controller.Owner)) return;
        }
        try { await section.SaveAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    /// <summary>
    /// One rule: its position, the provider group (typed exactly, with the groups the provider reported as suggestions), the access group, and move up, move down and remove.
    /// A third-party group name is drawn as plain text; what is typed and sent is never changed.
    /// </summary>
    private FrameworkElement RuleRow(AdminSignInGroupMappingSection section, AdminGroupMapping mapping, IReadOnlyList<AdminSignInAccessGroup> groups, AdminGroupMappingRuleDraft rule, int index, int count, List<Control> controls)
    {
        var position = index + 1;
        var row = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        var number = U.Text(position.ToString(System.Globalization.CultureInfo.CurrentCulture), 12, true); number.VerticalAlignment = VerticalAlignment.Center; number.HorizontalAlignment = HorizontalAlignment.Left; number.Width = 24;

        var box = new AutoSuggestBox { PlaceholderText = T("groupMapping.providerGroupPlaceholder"), Text = rule.ProviderGroupId, MinWidth = 0, Height = 36, FontSize = 14, CornerRadius = new(10), DisplayMemberPath = "Label", TextMemberPath = "Id", HorizontalAlignment = HorizontalAlignment.Stretch };
        box.Resources["TextControlBorderBrushPointerOver"] = U.Brush("InputBorderBrush"); box.BorderBrush = U.Brush("InputBorderBrush");
        AutomationProperties.SetName(box, T("groupMapping.providerGroupLabel", new { position })); AutomationProperties.SetAutomationId(box, MappingId + "RuleGroup_" + index);
        // Machine ids (a claim value, an LDAP DN) read left to right; a name typed in Arabic or Hebrew keeps its own direction.
        void Direct() { box.FlowDirection = PageRtl && AdminSignInText.StartsRightToLeft(box.Text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight; }
        Direct();
        box.TextChanged += (_, args) =>
        {
            // Only what is typed counts: a box blanked when the page is torn down, or filled from the draft, is not an edit.
            // A box that the rows were drawn again without (its text is cleared as it leaves) is no longer this rule's box.
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput || _mappingSync || !IsLive(MappingId + "RuleGroup_" + index, box)) return;
            section.SetRuleProviderGroup(index, box.Text); Direct();
            box.ItemsSource = AdminSignInGroupMappingRules.Suggestions(mapping, box.Text);
        };
        box.GotFocus += (_, _) => { if (box.ItemsSource == null && mapping.SeenGroups.Count > 0) box.ItemsSource = AdminSignInGroupMappingRules.Suggestions(mapping, box.Text); };
        box.SuggestionChosen += (_, args) => { if (args.SelectedItem is AdminGroupSuggestion chosen) { section.SetRuleProviderGroup(index, chosen.Id); var prior = _mappingSync; _mappingSync = true; try { box.Text = chosen.Id; } finally { _mappingSync = prior; } Direct(); } };
        controls.Add(box); _mappingControls[MappingId + "RuleGroup_" + index] = box;

        var access = U.Select(T("groupMapping.ruleGroupLabel", new { position }), MappingId + "RuleAccess_" + index, groups.Select(g => (g.Id, Plain(g.Name, 120)))); access.PlaceholderText = T("groupMapping.chooseGroup");
        U.UseInputEdge(access); AdminAccessPageUi.Select(access, rule.AccessGroupId);
        access.SelectionChanged += (_, _) => { if (!_mappingSync && IsLive(MappingId + "RuleAccess_" + index, access)) section.SetRuleAccessGroup(index, AdminAccessPageUi.Selected(access)); };
        controls.Add(access); _mappingControls[MappingId + "RuleAccess_" + index] = access;

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        Button Tool(string icon, string text, string id, bool allowed, Action run)
        {
            var button = U.Action(text, id); button.Width = 36; button.Height = 36; button.MinHeight = 36; button.Padding = new(0); button.BorderThickness = new(0);
            button.Content = WebUiIcon.Create(icon, 16, U.Brush("PrimaryTextBrush")); AutomationProperties.SetName(button, text); ToolTipService.SetToolTip(button, text);
            button.Tag = allowed; button.IsEnabled = allowed; button.Click += (_, _) => { _mappingFocus = allowed ? id : null; run(); }; controls.Add(button); _mappingControls[id] = button; return button;
        }
        tools.Children.Add(Tool("arrow-up", T("groupMapping.moveUp", new { position }), MappingId + "Up_" + index, index > 0, () => { _mappingFocus = index > 1 ? MappingId + "Up_" + (index - 1) : MappingId + "Down_" + (index - 1); section.MoveRule(index, -1); }));
        tools.Children.Add(Tool("arrow-down", T("groupMapping.moveDown", new { position }), MappingId + "Down_" + index, index < count - 1, () => { _mappingFocus = index + 1 < count - 1 ? MappingId + "Down_" + (index + 1) : MappingId + "Up_" + (index + 1); section.MoveRule(index, 1); }));
        tools.Children.Add(Tool("x-mark", T("groupMapping.removeRule", new { position }), MappingId + "Remove_" + index, true, () => { _mappingFocus = MappingId + "Add"; section.RemoveRule(index); }));

        row.Children.Add(number); row.Children.Add(box); row.Children.Add(access); row.Children.Add(tools);
        // Wide: number, group, access group and tools in one line; narrow: each on its own line (official sm breakpoint).
        void Layout()
        {
            var wide = (XamlRoot?.Size.Width ?? row.ActualWidth) >= 640 && row.ActualWidth >= 520;
            row.ColumnDefinitions.Clear(); row.RowDefinitions.Clear();
            if (wide)
            {
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new() { Width = new(192) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                for (var i = 0; i < 4; i++) { Grid.SetRow((FrameworkElement)row.Children[i], 0); Grid.SetColumn((FrameworkElement)row.Children[i], i); Grid.SetColumnSpan((FrameworkElement)row.Children[i], 1); }
                access.Width = 192; access.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            else
            {
                row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                for (var i = 0; i < 4; i++) { row.RowDefinitions.Add(new() { Height = GridLength.Auto }); Grid.SetRow((FrameworkElement)row.Children[i], i); Grid.SetColumn((FrameworkElement)row.Children[i], 0); Grid.SetColumnSpan((FrameworkElement)row.Children[i], 1); }
                access.Width = double.NaN; access.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
        }
        Layout(); row.SizeChanged += (_, _) => Layout(); row.Loaded += (_, _) => Layout();
        return row;
    }

    private bool IsLive(string id, Control control) => _mappingControls.TryGetValue(id, out var live) && ReferenceEquals(live, control);

    /// <summary>Two parts of one line (official <c>flex-col gap-2 sm:flex-row sm:items-center sm:justify-between</c>): side by side while there is room, else stacked.</summary>
    private void Adaptive(Grid host, FrameworkElement first, FrameworkElement second)
    {
        host.Children.Add(first); host.Children.Add(second);
        void Layout()
        {
            var wide = (XamlRoot?.Size.Width ?? host.ActualWidth) >= 640 && host.ActualWidth >= 520;
            host.ColumnDefinitions.Clear(); host.RowDefinitions.Clear();
            if (wide)
            {
                host.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); host.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                Grid.SetRow(first, 0); Grid.SetColumn(first, 0); Grid.SetRow(second, 0); Grid.SetColumn(second, 1); second.HorizontalAlignment = HorizontalAlignment.Right; second.VerticalAlignment = VerticalAlignment.Center;
            }
            else
            {
                host.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); host.RowDefinitions.Add(new() { Height = GridLength.Auto }); host.RowDefinitions.Add(new() { Height = GridLength.Auto });
                Grid.SetRow(first, 0); Grid.SetColumn(first, 0); Grid.SetRow(second, 1); Grid.SetColumn(second, 0); second.HorizontalAlignment = HorizontalAlignment.Left;
            }
        }
        Layout(); host.SizeChanged += (_, _) => Layout(); host.Loaded += (_, _) => Layout();
    }

    /// <summary>"Hand accounts to the group rules": the linked accounts an administrator keeps, a page at a time, and a hand-over of the ones that are ticked. Nothing starts ticked.</summary>
    private async Task ShowAdoptDialogAsync()
    {
        if (XamlRoot is not { } root || Controller.GroupMapping.CreateAccountList() is not { } accounts) return;
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(accounts.OwnerToken);
        var dispatcher = DispatcherQueue;
        var chosen = new List<string>(); var pending = false; var built = 0;
        var dialog = new ContentDialog { Title = T("groupMapping.adoptTitle") };
        AutomationProperties.SetAutomationId(dialog, MappingId + "AdoptDialog");
        var description = U.Text(T("groupMapping.adoptDescription"), 14, true);
        var rows = new StackPanel(); var loading = U.Skeleton(96);
        var none = U.Text(T("groupMapping.adoptNone"), 14, true); none.Visibility = Visibility.Collapsed; AutomationProperties.SetAutomationId(none, MappingId + "AdoptNone");
        var more = U.Action(T("groupMapping.loadMore"), MappingId + "AdoptMore"); more.BorderThickness = new(0); more.HorizontalAlignment = HorizontalAlignment.Left; more.Visibility = Visibility.Collapsed;
        var body = new StackPanel { Spacing = 12, Margin = new(0, 0, 12, 0) }; body.Children.Add(loading); body.Children.Add(none); body.Children.Add(rows); body.Children.Add(more);
        var scroll = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, ZoomMode = ZoomMode.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(scroll, MappingId + "AdoptAccounts");
        var error = U.Text("", 14); error.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive); error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(error, MappingId + "AdoptError"); AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        var cancel = U.Action(AdminText.T("common.cancel"), MappingId + "AdoptCancel"); cancel.BorderThickness = new(0); cancel.Height = 36;
        var action = U.Action("", MappingId + "AdoptAction", primary: true); action.Height = 36;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, action } };
        var content = new Grid { RowSpacing = 12 };
        AddConfirmationRow(content, description, GridLength.Auto); AddConfirmationRow(content, scroll, new GridLength(1, GridUnitType.Star)); AddConfirmationRow(content, error, GridLength.Auto); AddConfirmationRow(content, buttons, GridLength.Auto);
        dialog.Content = content; dialog.Resources["ContentDialogMinWidth"] = 0d;

        void SizeContent()
        {
            var height = Math.Max(0, root.Size.Height - 64);
            dialog.Resources["ContentDialogMaxHeight"] = height; dialog.Resources["ContentDialogMaxWidth"] = 736d;
            content.Width = Math.Min(672, Math.Max(160, root.Size.Width - 88)); content.MaxHeight = Math.Max(0, height - 112); scroll.MaxHeight = Math.Max(120, root.Size.Height * .55);
        }
        SizeContent();
        void Resized(XamlRoot sender, XamlRootChangedEventArgs args) => SizeContent();

        void Update()
        {
            for (; built < accounts.Items.Count; built++) rows.Children.Add(AdoptRow(accounts.Items[built], accounts.Groups, built > 0, chosen, Refresh));
            loading.Visibility = accounts.Loading && accounts.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            none.Visibility = accounts.Loaded && accounts.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            more.Visibility = accounts.HasMore ? Visibility.Visible : Visibility.Collapsed;
            Refresh();
        }
        void Refresh()
        {
            action.Content = T("groupMapping.adoptAction", new { count = chosen.Count }); AutomationProperties.SetName(action, action.Content.ToString());
            var current = accounts.IsCurrent;
            action.IsEnabled = current && chosen.Count > 0 && !pending;
            more.IsEnabled = current && !accounts.Loading;
            if (!current && !pending && error.Visibility != Visibility.Visible)
            {
                error.Text = T("groupMapping.adoptStale"); error.Visibility = Visibility.Visible;
            }
        }
        void ContextChanged()
        {
            if (!accounts.IsCurrent) dispatcher.TryEnqueue(() => { if (!closed.IsCancellationRequested) Refresh(); });
        }
        async Task Load()
        {
            try { await accounts.LoadNextAsync(closed.Token); }
            catch (OperationCanceledException) when (closed.IsCancellationRequested) { return; }
            if (!closed.IsCancellationRequested) Update();
        }
        more.Click += async (_, _) => { more.IsEnabled = false; var load = Load(); Update(); await load; };
        cancel.Click += (_, _) => dialog.Hide();
        action.Click += async (_, _) =>
        {
            if (pending || chosen.Count == 0) return;
            pending = true; error.Visibility = Visibility.Collapsed; Refresh();
            var message = await accounts.AdoptAsync(chosen.ToArray());
            pending = false;
            if (closed.IsCancellationRequested) return;
            if (message == null) { dialog.Hide(); return; }
            error.Text = message; error.Visibility = Visibility.Visible; Refresh();
        };
        dialog.Opened += async (_, _) => { root.Changed += Resized; cancel.Focus(FocusState.Programmatic); var load = Load(); Update(); await load; };
        dialog.Closed += (_, _) => root.Changed -= Resized;
        Controller.Changed += ContextChanged;
        try { Refresh(); await _ui.ShowAsync(dialog); }
        finally { Controller.Changed -= ContextChanged; closed.Cancel(); }
        if (_mappingControls.TryGetValue(MappingId + "Choose", out var choose) && choose.IsEnabled && Controller.Current) choose.Focus(FocusState.Programmatic);
    }

    /// <summary>One linked account: a tick, its name, what it has now and what the rules give it, and the groups the provider reported. All of it is plain text.</summary>
    private static FrameworkElement AdoptRow(AdminGroupMappingAccount account, IReadOnlyList<AdminSignInAccessGroup> groups, bool rule, List<string> chosen, Action changed)
    {
        var row = new Grid { ColumnSpacing = 12, Padding = new(0, 10, 0, 10), BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Border, .6), BorderThickness = new(0, rule ? 1 : 0, 0, 0) };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var username = Plain(account.Username, 255);
        var tick = new CheckBox { MinWidth = 0, Padding = new(0), VerticalAlignment = VerticalAlignment.Top, IsChecked = false };
        AutomationProperties.SetAutomationId(tick, MappingId + "Adopt_" + account.Id); AutomationProperties.SetName(tick, username);
        tick.Checked += (_, _) => { if (!chosen.Contains(account.Id)) chosen.Add(account.Id); changed(); };
        tick.Unchecked += (_, _) => { chosen.Remove(account.Id); changed(); };
        var text = new StackPanel { Spacing = 0 };
        var name = U.Text(username, 14); name.FontWeight = FontWeights.Medium; text.Children.Add(name);
        text.Children.Add(U.Text(AdminSignInGroupMappingRules.AccountLine(account, groups), 12, true));
        var provider = U.Text(AdminSignInGroupMappingRules.ProviderGroupsText(account), 12, true); provider.TextWrapping = TextWrapping.NoWrap; provider.TextTrimming = TextTrimming.CharacterEllipsis; text.Children.Add(provider);
        // Another tick lives beside the text, and the text names it: pressing the text ticks it, as a label does.
        text.Tapped += (_, _) => tick.IsChecked = tick.IsChecked != true;
        Grid.SetColumn(text, 1); row.Children.Add(tick); row.Children.Add(text);
        return row;
    }
}
