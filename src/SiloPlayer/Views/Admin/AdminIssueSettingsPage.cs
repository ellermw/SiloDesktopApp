using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin;

/// <summary>Settings → Issues, pinned to the WebUI at bc17dc056.</summary>
public sealed partial class AdminIssueSettingsPage : Page, IAdminGutterScrollPage, IAdminNavigationGuard, IAdminPageSuspension
{
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    private readonly StackPanel _scrollContent = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel _body = new() { MaxWidth = 1120, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly AdminSettingsGroup _general = new(T("settings.general.label"));
    private readonly AdminSettingsGroup _trackers = new(T("trackers.label"), T("trackers.description"));
    private readonly AdminSettingsSaveBar _saveBar = new("Issues");
    private readonly Border _spacer = new() { Height = 76 };
    private readonly ToggleSwitch _enabled = new() { OffContent = "", OnContent = "", MinWidth = 0 };
    private readonly ComboBox _destination = U.Select(T("settings.general.destination"), "IssuesDestination", []);
    private readonly StackPanel _settingsLoading = new() { Spacing = 8, Margin = new(0, 14, 0, 14), Children = { U.Skeleton(36), U.Skeleton(36) } };
    private readonly StackPanel _settingsError;
    private readonly StackPanel _conflict;
    private readonly Button _reload = U.Action(AdminRequestsText.T("web.admin.common.editorConflict.reload"), "IssuesReload");
    private readonly AdminSettingsRow _enabledRow;
    private readonly AdminSettingsRow _destinationRow;
    private readonly Button _queue = U.Action(T("settings.queueLink"), "IssuesOpenQueue");
    private readonly AdminMonitorAuthority _authority = App.Services.GetRequiredService<AdminMonitorAuthority>();
    private readonly AdminIssueCountStore _counts = App.Services.GetRequiredService<AdminIssueCountStore>();
    private readonly ToastService? _toast = App.Services.GetService<ToastService>();
    private IReadOnlyList<AdminIssueTrackerConnection>? _options;
    private AdminIssueSettingsController? _controller;
    private AdminLeaveGuard? _leave;
    private ContentDialog? _dialog;
    private bool _sync;

    public FrameworkElement ScrollContent => _scrollContent;
    public AdminIssueSettingsController? Controller => _controller;
    public bool RequiresLeaveConfirmation => _dialog != null || _controller?.State.Busy == true || _leave?.RequiresConfirmation == true;

    public AdminIssueSettingsPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Disabled;
        AutomationProperties.SetAutomationId(this, "AdminIssueSettingsPage");
        AutomationProperties.SetAutomationId(_body, "IssuesBody");
        AutomationProperties.SetAutomationId(_settingsLoading, "IssuesSettingsLoading");
        AutomationProperties.SetAutomationId(_enabled, "IssuesEnabled");
        AutomationProperties.SetAutomationId(_scroll, "IssuesScroll");
        AutomationProperties.SetName(_scroll, AdminText.T("web.admin.settings.layout.regionLabel", new { label = T("settings.title") }));
        AutomationProperties.SetName(_settingsLoading, AdminText.T("web.admin.settings.fields.loadingSettings"));

        var header = new Grid { ColumnSpacing = 12, Margin = new(0, 0, 0, 32) };
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var subtitle = U.Text(AdminText.T("web.admin.settings.search.issues.description"), 14, muted: true);
        subtitle.MaxWidth = 800;
        subtitle.LineHeight = 22.75;
        subtitle.HorizontalAlignment = HorizontalAlignment.Left;
        header.Children.Add(new StackPanel { Spacing = 8, Children = { U.Title(T("settings.title")), subtitle } });
        _queue.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(_queue, 1);
        header.Children.Add(_queue);
        _queue.Click += (_, _) => AdminShellPage.Open(new(AdminRoute.IssueQueue));
        _body.Children.Add(U.ClearActivityButton(header));

        _enabledRow = new(T("settings.general.enabled"), T("settings.general.enabledDescription"), _enabled);
        _destinationRow = new(T("settings.general.destination"), T("settings.general.destinationDescription"), _destination);
        _settingsError = RetryPanel(T("settings.loadFailed"), "IssuesSettingsError", "IssuesRetrySettings",
            controller => controller.ReloadAsync());
        var note = U.Text(AdminRequestsText.T("web.admin.common.editorConflict.message"), 13);
        AutomationProperties.SetLiveSetting(note, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        _conflict = new() { Spacing = 8, Margin = new(0, 14, 0, 14), Children = { note, _reload } };
        _reload.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetAutomationId(_conflict, "IssuesConflict");
        _general.Add(_settingsLoading);
        _general.Add(_settingsError);
        _general.Add(_enabledRow);
        _general.Add(_destinationRow);
        _general.Add(_conflict);
        _body.Children.Add(_general);
        _trackers.SetAction(_addTracker);
        _addTracker.Click += async (_, _) =>
        {
            if (_controller?.State.Owner is { } owner) await OpenTrackerEditorAsync(null, owner);
        };
        _body.Children.Add(_trackers);
        _body.Children.Add(_spacer);
        _scrollContent.Children.Add(_body);
        _scroll.Content = _scrollContent;
        Content = new Grid { Children = { _scroll, _saveBar } };

        _enabled.Toggled += (_, _) => { if (!_sync) _controller?.SetEnabled(_enabled.IsOn); };
        _destination.SelectionChanged += (_, _) =>
        {
            if (!_sync && _destination.SelectedItem is ComboBoxItem { Tag: string id }) _controller?.SetDestination(id);
        };
        _reload.Click += async (_, _) => { if (_controller is { } controller) await controller.ReloadAsync(); };
        _saveBar.Save.Click += async (_, _) => { if (_controller is { } controller) await controller.SaveAsync(); };
        _saveBar.Discard.Click += (_, _) => _controller?.Discard();
        _scroll.SizeChanged += (_, _) => Fit();
        _scrollContent.RegisterPropertyChangedCallback(MarginProperty, (_, _) => Fit());
        Loaded += (_, _) => { Fit(); Activate(); };
        Unloaded += (_, _) => SuspendAdminPage();
        Render(new() { SettingsLoading = true, TrackersLoading = true });
    }

    private void Fit()
    {
        var available = _scroll.ActualWidth - _scrollContent.Margin.Left - _scrollContent.Margin.Right;
        if (available > 0)
        {
            _scrollContent.Width = Math.Min(_scrollContent.MaxWidth, available);
            _body.Width = Math.Min(_body.MaxWidth, _scrollContent.Width);
        }
        _saveBar.SetAvailableWidth(ActualWidth);
        _saveBar.Margin = new(16, 0, 16, 8);
    }

    private void Activate()
    {
        if (_controller != null || !_authority.IsAvailable) return;
        var controller = App.Services.GetRequiredService<AdminIssueSettingsController>();
        _controller = controller;
        _leave = new(() => controller.State.Owner, () => controller.State.Changes > 0, controller.Discard);
        controller.Changed += QueueRender;
        controller.Notice += ShowNotice;
        _authority.AvailabilityChanged += OnAuthorityChanged;
        _counts.Changed += QueueAvailabilityChanged;
        RenderQueueLink();
        _ = controller.OpenAsync();
    }

    private void OnAuthorityChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsLoaded || _controller == null) return;
        SuspendAdminPage();
        Activate();
    });

    private void QueueRender()
    {
        var controller = _controller;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded && controller != null && ReferenceEquals(controller, _controller)) Render(controller.State);
        });
    }

    private void ShowNotice(AdminIssueSettingsNotice notice)
    {
        var controller = _controller;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (controller == null || !ReferenceEquals(controller, _controller) || controller.State.Owner?.IsCurrent != true) return;
            if (notice.Error) _toast?.Error(notice.Text);
            else _toast?.Success(notice.Text);
        });
    }

    private void QueueAvailabilityChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (IsLoaded && _controller != null) RenderQueueLink();
    });

    private void RenderQueueLink() => _queue.IsEnabled = AdminShellPage.CanOpen(new(AdminRoute.IssueQueue));

    private void Render(AdminIssueSettingsState state)
    {
        _body.Visibility = Visible(!state.Unsupported);
        RenderQueueLink();
        var draft = state.Owner?.IsCurrent == true ? state.Draft : null;
        _settingsLoading.Visibility = Visible(state.SettingsLoading && draft == null);
        _settingsError.Visibility = Visible(!state.SettingsLoading && state.SettingsFailed && !state.Conflict);
        _enabledRow.Visibility = _destinationRow.Visibility = Visible(draft != null);
        _conflict.Visibility = Visible(draft != null && state.Conflict);
        _reload.IsEnabled = !state.SettingsLoading && !state.Busy;
        _enabledRow.State(state.EnabledDirty, false);
        _destinationRow.State(state.DestinationDirty, false);
        _general.State(state.Changes > 0, "");
        _general.RefreshRules();

        _sync = true;
        try
        {
            if (draft != null)
            {
                _enabled.IsOn = draft.Enabled;
                SyncDestination(state.Trackers, draft.Destination);
            }
            _enabled.IsEnabled = !state.Saving && !state.SettingsLoading;
            _destination.IsEnabled = _enabled.IsEnabled;
        }
        finally { _sync = false; }
        _saveBar.State(state.Changes, state.Saving, state.CanSave);
        _saveBar.Discard.IsEnabled = !state.Saving && !state.SettingsLoading;
        _spacer.Visibility = _saveBar.Visibility;
        RenderTrackers(state);
    }

    private void SyncDestination(IReadOnlyList<AdminIssueTrackerConnection> trackers, string selected)
    {
        if (!ReferenceEquals(_options, trackers))
        {
            _options = trackers;
            _destination.Items.Clear();
            Add("", T("settings.general.siloOnly"));
            foreach (var row in trackers)
                Add(row.Id, row.Enabled ? row.Name : T("settings.general.connectionOff", new { name = row.Name }));
        }
        var item = _destination.Items.Cast<ComboBoxItem>().FirstOrDefault(option => (string)option.Tag == selected);
        _destination.PlaceholderText = item == null ? T("settings.general.destinationUnavailable") : "";
        _destination.SelectedItem = item;

        void Add(string id, string label) => _destination.Items.Add(new ComboBoxItem { Content = label, Tag = id, MinHeight = 32, CornerRadius = new(6) });
    }

    private void RenderTrackers(AdminIssueSettingsState state)
    {
        _addTracker.IsEnabled = state.CanOpenTrackerEditor && state.Kinds.Count > 0;
        var fields = _trackers.Fields;
        var focused = XamlRoot == null ? null : Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) as FrameworkElement;
        var focusId = focused == null ? "" : AutomationProperties.GetAutomationId(focused);
        fields.Children.Clear();
        if (state.KindsFailed)
            fields.Children.Add(RetryPanel(T("trackers.kindsLoadFailed"), "IssuesTrackerKindsError", "IssuesRetryTrackerKinds",
                controller => controller.RetryKindsAsync()));
        if (state.TrackersLoading)
        {
            var skeleton = U.Skeleton(64);
            AutomationProperties.SetAutomationId(skeleton, "IssuesTrackersLoading");
            fields.Children.Add(skeleton);
        }
        else if (state.TrackersFailed && state.Trackers.Count == 0)
        {
            fields.Children.Add(RetryPanel(T("trackers.loadFailed"), "IssuesTrackersError", "IssuesRetryTrackers",
                controller => controller.RetryTrackersAsync()));
        }
        else if (state.Trackers.Count > 0)
        {
            foreach (var row in state.Trackers)
                fields.Children.Add(TrackerRow(row, state, focusId));
        }
        else if (!state.KindsFailed)
        {
            fields.Children.Add(!state.KindsLoading && state.Kinds.Count == 0
                ? NoPlugin()
                : WithId(U.Text(T("trackers.empty"), 14, muted: true), "IssuesTrackersEmpty"));
        }
        _trackers.RefreshRules();
    }

    private static TextBlock NoPlugin()
    {
        var text = WithId(U.Text("", 14, muted: true), "IssuesNoPlugin");
        var wording = T("trackers.noPlugin");
        var start = wording.IndexOf("<link>", StringComparison.Ordinal);
        var end = wording.IndexOf("</link>", StringComparison.Ordinal);
        if (start < 0 || end < start) { text.Text = wording; return text; }
        text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = wording[..start] });
        var pluginLabel = wording[(start + 6)..end];
        if (AdminShellPage.CanOpen(new AdminRouteRequest(AdminRoute.Plugins)))
        {
            var pluginLink = new Microsoft.UI.Xaml.Documents.Hyperlink { Foreground = U.Brush("PrimaryTextBrush") };
            pluginLink.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = pluginLabel });
            pluginLink.Click += (_, _) => AdminShellPage.Open(new(AdminRoute.Plugins));
            text.Inlines.Add(pluginLink);
        }
        else text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = pluginLabel });
        text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = wording[(end + 7)..] });
        return text;
    }

    private Grid TrackerRow(AdminIssueTrackerConnection row, AdminIssueSettingsState state, string focusId)
    {
        var grid = WithId(new Grid { ColumnSpacing = 12, Padding = new(0, 12, 0, 12), BorderBrush = U.Brush("BorderBrush") }, "IssuesTracker_" + row.Id);
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var labels = new StackPanel { Spacing = 2 };
        var title = new LogsWrapPanel { Spacing = 8, RowSpacing = 4 };
        var name = U.Text(row.Name);
        name.FontWeight = FontWeights.Medium;
        title.Children.Add(name);
        if (row.Id == state.Settings?.ActiveTrackerConnectionId) title.Children.Add(Badge(T("trackers.active"), filled: true));
        if (!row.Enabled) title.Children.Add(Badge(T("trackers.off"), filled: false));
        labels.Children.Add(title);

        var kind = state.Kinds.FirstOrDefault(kind => kind.PluginId == row.PluginId && kind.CapabilityId == row.CapabilityId);
        var kindName = state.KindsLoading || state.KindsFailed ? null
            : kind == null ? T("trackers.pluginUnavailable")
            : kind.DisplayName.Trim() == row.Name.Trim() ? null : kind.DisplayName;
        var address = string.Join(" · ", new[] { kindName, row.BaseUrl }.Where(text => !string.IsNullOrEmpty(text)));
        if (address.Length > 0) labels.Children.Add(U.Text(address, 12, muted: true));
        if (row.LastCheckAt is { } checkedAt)
        {
            var when = DashboardFormat.RelativeTime(checkedAt, DateTimeOffset.UtcNow) ?? "";
            var failed = row.LastCheckOk == false;
            var check = U.Text(failed ? T("trackers.checkFailed", new { when, message = row.LastCheckMessage ?? "" })
                : T("trackers.checkPassed", new { when }), 12, muted: true);
            if (failed) check.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
            labels.Children.Add(check);
        }
        grid.Children.Add(labels);

        var owner = state.Owner;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var test = RowAction(T("trackers.test"), "IssuesTest_" + row.Id, row.Name);
        var edit = RowAction(T("trackers.edit"), "IssuesEdit_" + row.Id, row.Name);
        var delete = RowAction(T("trackers.delete"), "IssuesDelete_" + row.Id, row.Name);
        delete.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
        test.IsEnabled = delete.IsEnabled = owner?.IsCurrent == true && !state.Busy && !state.SettingsLoading;
        edit.IsEnabled = state.CanOpenTrackerEditor;
        test.Click += async (_, _) => { if (owner?.IsCurrent == true && _controller is { } controller) await controller.TestAsync(row.Id, owner); };
        edit.Click += async (_, _) => { if (owner?.IsCurrent == true) await OpenTrackerEditorAsync(row, owner); };
        delete.Click += async (_, _) => { if (owner?.IsCurrent == true) await ConfirmDeleteAsync(row, owner); };
        actions.Children.Add(test);
        actions.Children.Add(edit);
        actions.Children.Add(delete);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);
        foreach (var button in new[] { test, edit, delete })
            if (focusId.Length > 0 && AutomationProperties.GetAutomationId(button) == focusId)
                button.Loaded += (_, _) => button.Focus(FocusState.Programmatic);
        return grid;
    }

    private static Button RowAction(string label, string id, string name)
    {
        var button = U.Action(label, id);
        button.BorderThickness = new(0);
        AutomationProperties.SetHelpText(button, name);
        return button;
    }

    private static Border Badge(string label, bool filled)
    {
        var text = U.Text(label, 11);
        text.TextWrapping = TextWrapping.NoWrap;
        text.FontWeight = FontWeights.Medium;
        if (filled) text.Foreground = U.Brush("AccentForegroundBrush");
        return new Border
        {
            Child = text, CornerRadius = new(10), Padding = new(6, 1, 6, 1), BorderBrush = U.Brush("BorderBrush"),
            Background = filled ? U.Brush("PrimaryTextBrush") : null, BorderThickness = new(filled ? 0 : 1),
        };
    }

    private async Task ConfirmDeleteAsync(AdminIssueTrackerConnection row, MonitorAuthorityLease owner)
    {
        var controller = _controller;
        if (controller == null || _dialog != null || XamlRoot == null || !owner.IsCurrent) return;
        var dialog = WithId(new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("trackers.deleteConfirm.title"),
            Content = U.Text(T("trackers.deleteConfirm.description", new { name = row.Name })),
            PrimaryButtonText = T("trackers.delete"), CloseButtonText = AdminText.T("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonStyle = AdminLibrariesUi.ButtonStyle("DestructiveButtonStyle"),
        }, "IssuesDeleteDialog");
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = false;
            // A retry needs a fresh confirmation of the refreshed row and its validator.
            try { await controller.DeleteAsync(row, owner); }
            finally
            {
                dialog.IsPrimaryButtonEnabled = true;
                dialog.IsSecondaryButtonEnabled = true;
                deferral.Complete();
            }
        };
        _dialog = dialog;
        try { await dialog.ShowAsync(); }
        catch (InvalidOperationException) { }
        finally { if (ReferenceEquals(_dialog, dialog)) _dialog = null; }
    }

    public Task<bool> CanLeaveAsync() => _dialog != null || _controller?.State.Busy == true
        ? Task.FromResult(false)
        : _leave?.CanLeaveAsync(owner => U.ConfirmDiscardAsync(this, owner, () => _dialog, dialog => _dialog = dialog)) ?? Task.FromResult(true);

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        SuspendAdminPage();
        base.OnNavigatedFrom(e);
    }

    public void SuspendAdminPage()
    {
        _dialog?.Hide();
        _dialog = null;
        if (_controller is not { } controller) return;
        _authority.AvailabilityChanged -= OnAuthorityChanged;
        _counts.Changed -= QueueAvailabilityChanged;
        _controller = null;
        _leave = null;
        controller.Changed -= QueueRender;
        controller.Notice -= ShowNotice;
        controller.Dispose();
    }

    private StackPanel RetryPanel(string message, string id, string actionId, Func<AdminIssueSettingsController, Task> retry)
    {
        var text = U.Text(message, 14);
        text.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
        var button = U.Action(SiloPlayer.Core.Localization.AppStrings.Get("common.tryAgain", fallback: "Try again"), actionId);
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.Click += async (_, _) => { if (_controller is { } controller) await retry(controller); };
        return WithId(new StackPanel { Spacing = 8, Margin = new(0, 14, 0, 14), Children = { text, button } }, id);
    }

    private static TElement WithId<TElement>(TElement element, string id) where TElement : FrameworkElement
    {
        AutomationProperties.SetAutomationId(element, id);
        return element;
    }
    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private static string T(string key, object? values = null) => AdminIssuesText.T("web.admin.issues." + key, values);
}
