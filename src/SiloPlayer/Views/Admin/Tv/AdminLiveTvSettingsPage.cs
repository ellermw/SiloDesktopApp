using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>Live › Settings (/admin/settings/live-tv), the WebUI's LiveTvSettings at cd3a4e46d.</summary>
public sealed partial class AdminLiveTvSettingsPage : Page, IAdminGutterScrollPage, IAdminNavigationGuard, IAdminPageSuspension
{
    private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(5);
    private static readonly int[] OfferedBuffers = [0, 5, 10];

    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    private readonly StackPanel _scrollContent = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel _body = new() { MaxWidth = 1120, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly AdminSettingsGroup _general = new(T("streamLimits.general"));
    private readonly AdminSettingsGroup _access = new(T("access.settings.group"));
    private readonly AdminSettingsGroup _playback = new(T("web.admin.settings.playback.title"));
    private readonly AdminSettingsGroup _full = new(T("tieBreak.heading"));
    private readonly AdminSettingsSaveBar _saveBar = new("LiveTv");
    private readonly Border _spacer = new() { Height = 76 };

    private readonly ToggleSwitch _enabled = Switch("LiveTvEnabled");
    private readonly ToggleSwitch _live = Switch("LiveTvSources");
    private readonly ToggleSwitch _sourceGroups = Switch("LiveTvSourceGroups");
    private readonly ToggleSwitch _timeshift = Switch("LiveTvTimeshift");
    private readonly ComboBox _mode = U.Select(T("access.settings.mode", ("label", Label)), "LiveTvAccess",
        [(AdminLiveTvSettings.Everyone, T("access.settings.everyoneOption")), (AdminLiveTvSettings.Restricted, T("access.settings.restrictedOption"))]);
    private readonly TextBox _minutes = U.Input(T("streamLimits.window"), "LiveTvRewind", number: true);
    private readonly ComboBox _buffer = U.Select(T("liveBuffer.label"), "LiveTvBuffer", []);
    private readonly ComboBox _tie = U.Select(T("tieBreak.label"), "LiveTvTie",
        [(AdminLiveTvSettings.FewestViewers, T("tieBreak.fewestViewers")), (AdminLiveTvSettings.Oldest, T("tieBreak.oldest"))]);

    private readonly List<Border> _skeletons = [];
    private readonly List<Control> _covered = [];
    private readonly AdminSettingsRow _enabledRow;
    private readonly AdminSettingsRow _liveRow;
    private readonly AdminSettingsRow _sourceGroupsRow;
    private readonly AdminSettingsRow _modeRow;
    private readonly AdminSettingsRow _timeshiftRow;
    private readonly AdminSettingsRow _minutesRow;
    private readonly AdminSettingsRow _bufferRow;
    private readonly StackPanel _bufferError = new() { Spacing = 4 };
    private readonly AdminSettingsRow _tieRow;
    private readonly TextBlock _minutesError = U.Text("", 12);
    private readonly TextBlock _unratedText = U.Text("", 13, true);
    private readonly TextBlock _guideUnrated = U.Text(T("access.settings.guideUnrated"), 13, true);
    private readonly Border _unrated;
    private int? _unratedCount;

    private readonly TextBlock _previewTitle = U.Text("", 13, true);
    private readonly Grid _cards = new() { ColumnSpacing = 12, RowSpacing = 12 };
    private readonly List<TieCard> _tieCards = [];
    private readonly TextBlock _why = U.Text("", 14);

    private readonly StackPanel _loadError;
    private readonly TextBlock _reloaded = U.Text(T("access.settings.reloaded"), 14);
    private readonly TextBlock _reloadErrorText = U.Text("", 14);
    private readonly Button _reloadRetry = U.Action(TryAgain, "LiveTvReloadRetry");
    private readonly StackPanel _reloadError;
    private readonly TextBlock _error = U.Text("", 14);

    private readonly AdminMonitorAuthority _authority = App.Services.GetRequiredService<AdminMonitorAuthority>();
    private readonly ToastService? _toast = App.Services.GetService<ToastService>();
    private AdminLiveTvSettingsController? _controller;
    private AdminLeaveGuard? _leave;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _timer;
    private ContentDialog? _dialog;
    private Grid? _dialogContent;
    private AdminLiveTvRestrictCounts? _dialogCounts;
    private bool _renderQueued;
    private bool _sync;

    public FrameworkElement ScrollContent => _scrollContent;
    public AdminLiveTvSettingsController? Controller => _controller;
    private bool LeaveBlocked => _dialog != null || _controller?.State.Busy == true;
    public bool RequiresLeaveConfirmation => LeaveBlocked || _leave?.RequiresConfirmation == true;

    private static string Label => AdminLiveTvSettingsText.Label;
    private static string TryAgain => AppStrings.Get("common.tryAgain", fallback: "Try again");

    public AdminLiveTvSettingsPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Disabled;
        AutomationProperties.SetAutomationId(this, "AdminLiveTvSettingsPage");
        AutomationProperties.SetAutomationId(_body, "LiveTvBody");
        AutomationProperties.SetAutomationId(_scroll, "LiveTvScroll");
        AutomationProperties.SetName(_scroll, AdminText.T("web.admin.settings.layout.regionLabel", new { label = Label }));
        AutomationProperties.SetAutomationId(_general, "LiveTvGeneral");
        AutomationProperties.SetAutomationId(_access, "LiveTvAccessGroup");
        AutomationProperties.SetAutomationId(_playback, "LiveTvPlayback");
        AutomationProperties.SetAutomationId(_full, "LiveTvSourceFull");

        var subtitle = U.Text(AdminText.T("web.admin.tv.settings.description"), 14, muted: true);
        subtitle.MaxWidth = 800;
        subtitle.LineHeight = 22.75;
        subtitle.HorizontalAlignment = HorizontalAlignment.Left;
        var header = new Grid { Margin = new(0, 0, 0, 32) };
        header.Children.Add(new StackPanel { Spacing = 8, Children = { U.Title(Label), subtitle } });
        _body.Children.Add(U.ClearActivityButton(header));

        _loadError = new()
        {
            Spacing = 8, Margin = new(0, 14, 0, 14), Visibility = Visibility.Collapsed,
            Children = { ErrorText(U.Text(T("settings.loadFailed"), 14)) },
        };
        var retry = U.Action(TryAgain, "LiveTvRetry");
        retry.HorizontalAlignment = HorizontalAlignment.Left;
        retry.Click += async (_, _) => { if (_controller is { } controller) await controller.RetryLoadAsync(); };
        _loadError.Children.Add(retry);
        AutomationProperties.SetAutomationId(_loadError, "LiveTvLoadError");
        _body.Children.Add(_loadError);

        // The number sits in the middle of its box.
        _minutes.Padding = new(12, 7, 12, 4);

        // General.
        _enabledRow = Row(T("settings.enable", ("label", Label)), T("settings.enableDescription", ("label", Label)), Slot(_enabled), _enabled);
        _enabledRow.AddStatus(Links("settings.manage", ("channels", "/admin/live/channels"), ("collections", "/admin/live/collections")));
        _liveRow = Row(T("settings.live"), T("settings.liveDescription"), Slot(_live), _live);
        _liveRow.AddStatus(Links("settings.sources", ("sources", "/admin/live/sources")));
        _sourceGroupsRow = Row(T("settings.showGroups"), T("settings.showGroupsDescription"), Slot(_sourceGroups), _sourceGroups);
        _general.Add(_enabledRow);
        _general.Add(_liveRow);
        _general.Add(_sourceGroupsRow);
        _body.Children.Add(_general);

        // Access.
        _modeRow = Row(T("access.settings.mode", ("label", Label)), T("access.settings.modeDescription"), Slot(_mode), _mode);
        _modeRow.AddStatus(AccessLinks());
        _access.Add(_modeRow);
        AutomationProperties.SetAutomationId(_unratedText, "LiveTvUnrated");
        AutomationProperties.SetAutomationId(_guideUnrated, "LiveTvGuideUnrated");
        _guideUnrated.Margin = new(0, 4, 0, 0);
        _unrated = new()
        {
            Padding = new(0, 12, 0, 12), BorderBrush = Rule(), Visibility = Visibility.Collapsed,
            Child = new StackPanel { MaxWidth = 576, HorizontalAlignment = HorizontalAlignment.Left, Children = { _unratedText, _guideUnrated } },
        };
        _access.Add(_unrated);
        _body.Children.Add(_access);

        // Playback.
        _timeshiftRow = Row(T("streamLimits.timeshift"), T("streamLimits.timeshiftHelp"), Slot(_timeshift), _timeshift);
        _minutesRow = Row(T("streamLimits.window"), T("streamLimits.windowHelp"), Slot(_minutes), _minutes);
        ErrorText(_minutesError);
        _minutesError.Visibility = Visibility.Collapsed;
        _minutesError.Text = T("settings.wholeRange", ("min", 1), ("max", AdminLiveTvSettingsEdits.MaxRewindMinutes));
        AutomationProperties.SetAutomationId(_minutesError, "LiveTvRewindError");
        AutomationProperties.SetLiveSetting(_minutesError, AutomationLiveSetting.Assertive);
        _minutesRow.AddStatus(_minutesError);
        _bufferRow = Row(T("liveBuffer.label"), T("liveBuffer.help"), _buffer, _buffer);
        var bufferRetry = U.Action(TryAgain, "LiveTvBufferRetry");
        bufferRetry.HorizontalAlignment = HorizontalAlignment.Left;
        bufferRetry.Click += async (_, _) => { if (_controller is { } controller) await controller.RetryBufferAsync(); };
        _bufferError.Children.Add(ErrorText(U.Text(T("access.settings.reloadFailed"), 13)));
        _bufferError.Children.Add(bufferRetry);
        _bufferRow.AddStatus(_bufferError);
        _playback.Add(_timeshiftRow);
        _playback.Add(_minutesRow);
        _playback.Add(_bufferRow);
        _body.Children.Add(_playback);

        // When a source is full.
        _tieRow = Row(T("tieBreak.label"), T("tieBreak.help"), Slot(_tie), _tie);
        _full.Add(_tieRow);
        AutomationProperties.SetAutomationId(_previewTitle, "LiveTvPreviewTitle");
        AutomationProperties.SetAutomationId(_cards, "LiveTvPreview");
        AutomationProperties.SetAutomationId(_why, "LiveTvWhy");
        AutomationProperties.SetLiveSetting(_why, AutomationLiveSetting.Polite);
        _full.Add(new Border
        {
            Padding = new(0, 14, 0, 14), BorderBrush = Rule(),
            Child = new StackPanel { Spacing = 12, Children = { _previewTitle, _cards, _why } },
        });
        _cards.SizeChanged += (_, _) => ArrangeCards();
        _body.Children.Add(_full);

        _reloaded.Margin = new(0, 20, 0, 0);
        AutomationProperties.SetAutomationId(_reloaded, "LiveTvReloaded");
        AutomationProperties.SetLiveSetting(_reloaded, AutomationLiveSetting.Polite);
        ErrorText(_reloadErrorText);
        _reloadRetry.HorizontalAlignment = HorizontalAlignment.Left;
        _reloadRetry.Click += async (_, _) => { if (_controller is { } controller) await controller.ReconcileAsync(); };
        _reloadError = new() { Spacing = 8, Margin = new(0, 20, 0, 0), Children = { _reloadErrorText, _reloadRetry } };
        AutomationProperties.SetAutomationId(_reloadError, "LiveTvReloadError");
        ErrorText(_error);
        _error.Margin = new(0, 20, 0, 0);
        AutomationProperties.SetAutomationId(_error, "LiveTvError");
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        _body.Children.Add(_reloaded);
        _body.Children.Add(_reloadError);
        _body.Children.Add(_error);
        _body.Children.Add(_spacer);

        _scrollContent.Children.Add(_body);
        _scroll.Content = _scrollContent;
        Content = new Grid { Children = { _scroll, _saveBar } };

        _enabled.Toggled += (_, _) => { if (!_sync) _controller?.SetEnabled(_enabled.IsOn); };
        _live.Toggled += (_, _) => { if (!_sync) _controller?.SetLiveEnabled(_live.IsOn); };
        _sourceGroups.Toggled += (_, _) => { if (!_sync) _controller?.SetShowSourceGroups(_sourceGroups.IsOn); };
        _timeshift.Toggled += (_, _) => { if (!_sync) _controller?.SetTimeshift(_timeshift.IsOn); };
        _mode.SelectionChanged += (_, _) => { if (!_sync && _mode.SelectedItem is ComboBoxItem { Tag: string mode }) _controller?.SetAccessMode(mode); };
        _tie.SelectionChanged += (_, _) => { if (!_sync && _tie.SelectedItem is ComboBoxItem { Tag: string rule }) _controller?.SetTieBreak(rule); };
        // TextChanging runs inside the assignment, so the page's own writes are told apart; TextChanged arrives later.
        _minutes.TextChanging += (_, args) =>
        {
            if (!_sync && args.IsContentChanging && _controller is { } controller && controller.State.MinutesText != _minutes.Text)
                controller.SetMinutes(_minutes.Text);
        };
        _buffer.SelectionChanged += async (_, _) =>
        {
            if (!_sync && _buffer.SelectedItem is ComboBoxItem { Tag: int seconds } && _controller is { } controller)
                await controller.SetBufferAsync(seconds);
        };
        _saveBar.Save.Click += async (_, _) => await SaveAsync();
        _saveBar.Discard.Click += (_, _) => _controller?.Discard();
        _scroll.SizeChanged += (_, _) => Fit();
        _scrollContent.RegisterPropertyChangedCallback(MarginProperty, (_, _) => Fit());
        Loaded += (_, _) => { Fit(); Activate(); };
        Unloaded += (_, _) => { if (!IsLoaded) SuspendAdminPage(); };
        Render(new());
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
        var controller = App.Services.GetRequiredService<AdminLiveTvSettingsController>();
        _controller = controller;
        _leave = new(() => controller.State.Owner, () => controller.State.Changes > 0, controller.Discard);
        controller.Changed += QueueRender;
        controller.Notice += ShowNotice;
        _authority.AvailabilityChanged += OnAuthorityChanged;
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TickEvery;
        _timer.Tick += OnTick;
        _timer.Start();
        _ = controller.OpenAsync();
        Render(controller.State);
    }

    private async void OnTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_controller is not { } controller || XamlRoot?.IsHostVisible != true || App.MainWindowInstance?.Visible == false) return;
        await controller.TickAsync();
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
            if (controller == null || !ReferenceEquals(controller, _controller) || _renderQueued) return;
            _renderQueued = true;
            // Several answers that arrive together are drawn once.
            DispatcherQueue.TryEnqueue(() =>
            {
                _renderQueued = false;
                if (ReferenceEquals(controller, _controller)) Render(controller.State);
            });
        });
    }

    private void ShowNotice(AdminLiveTvSettingsNotice notice)
    {
        var controller = _controller;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (controller == null || !ReferenceEquals(controller, _controller) || controller.State.Owner?.IsCurrent != true) return;
            if (notice.Error) _toast?.Error(notice.Text);
            else _toast?.Success(notice.Text);
        });
    }

    private void Render(AdminLiveTvSettingsState state)
    {
        _body.Visibility = Visible(!state.Unsupported);
        var owned = state.Owner?.IsCurrent == true ? state : new AdminLiveTvSettingsState();
        var settings = owned.Shown?.Settings;
        var loaded = settings != null;
        var failed = owned.LoadFailed && !loaded;
        _loadError.Visibility = Visible(failed);
        _general.Visibility = _access.Visibility = Visible(!failed);
        // What may still grow above them is not known yet: the later groups appear once, where they stay.
        _playback.Visibility = _full.Visibility = Visible(loaded);

        foreach (var skeleton in _skeletons) skeleton.Visibility = Visible(!loaded);
        foreach (var control in _covered)
        {
            control.Opacity = loaded ? 1 : 0;
            control.IsHitTestVisible = loaded;
        }

        var edits = owned.Edits;
        var editable = loaded && !owned.Saving;
        foreach (var control in new Control[] { _enabled, _live, _sourceGroups, _timeshift, _mode, _minutes, _tie })
            if (control.IsEnabled != editable) control.IsEnabled = editable;

        _sync = true;
        try
        {
            if (settings != null)
            {
                _enabled.IsOn = edits.Enabled ?? settings.Enabled;
                _live.IsOn = edits.LiveEnabled ?? settings.LiveEnabled;
                _sourceGroups.IsOn = edits.ShowSourceGroups ?? settings.ShowSourceGroups ?? true;
                _timeshift.IsOn = owned.Timeshifting;
                Choose(_mode, edits.AccessMode ?? settings.AccessMode ?? AdminLiveTvSettings.Everyone);
                Choose(_tie, edits.TieBreak ?? settings.LiveTieBreak ?? AdminLiveTvSettings.FewestViewers);
                if (owned.Timeshifting && _minutes.Text != owned.MinutesText) _minutes.Text = owned.MinutesText;
            }
            SyncBuffer(owned);
        }
        finally { _sync = false; }

        _enabledRow.State(edits.Enabled != null, false);
        _liveRow.State(edits.LiveEnabled != null, false);
        _sourceGroupsRow.State(edits.ShowSourceGroups != null, false);
        _modeRow.State(edits.AccessMode != null, false);
        _timeshiftRow.State(owned.RewindSwitchDirty, false);
        _minutesRow.State(edits.RewindEdited, false);
        _tieRow.State(edits.TieBreak != null, false);
        _general.State(edits.Enabled != null || edits.LiveEnabled != null || edits.ShowSourceGroups != null, "");
        _access.State(edits.AccessMode != null, "");
        _playback.State(edits.RewindEdited, "");
        _full.State(edits.TieBreak != null, "");

        _minutesRow.Visibility = Visible(loaded && owned.Timeshifting);
        _minutesError.Visibility = Visible(edits.InvalidMinutes);
        RenderUnrated(settings);
        _general.RefreshRules();
        _access.RefreshRules();
        _playback.RefreshRules();
        _full.RefreshRules();
        if (settings != null) RenderPreview(owned, edits.TieBreak ?? settings.LiveTieBreak ?? AdminLiveTvSettings.FewestViewers);

        _reloaded.Visibility = Visible(owned.Reloaded);
        _reloadError.Visibility = Visible(owned.ReloadError != null && owned.Base != null);
        _reloadErrorText.Text = owned.ReloadError ?? "";
        _reloadRetry.IsEnabled = !owned.Saving;
        _error.Visibility = Visible(owned.Error != null);
        _error.Text = owned.Error ?? "";

        _saveBar.State(owned.Changes, owned.Saving, owned.CanSave);
        _spacer.Visibility = _saveBar.Visibility;
        RenderDialog(owned.Counts);
    }

    private void SyncBuffer(AdminLiveTvSettingsState state)
    {
        var stored = state.BufferSeconds;
        var choices = OfferedBuffers.Concat(stored is { } value ? [value] : []).Distinct().Order().ToArray();
        if (!_buffer.Items.Cast<ComboBoxItem>().Select(item => (int)item.Tag).SequenceEqual(choices))
        {
            _buffer.Items.Clear();
            foreach (var seconds in choices)
            {
                var item = new ComboBoxItem { Content = AdminLiveTvSettingsText.BufferLabel(seconds), Tag = seconds, CornerRadius = new(6), MinHeight = 32 };
                AutomationProperties.SetName(item, AdminLiveTvSettingsText.BufferLabel(seconds));
                _buffer.Items.Add(item);
            }
        }
        // The chosen amount stays shown while it is being saved.
        if (!state.BufferSaving)
            _buffer.SelectedItem = stored == null ? null : _buffer.Items.Cast<ComboBoxItem>().First(item => (int)item.Tag == stored);
        _bufferError.Visibility = Visible(state.BufferLoadFailed && !state.BufferSaving);
        var enabled = stored != null && !state.BufferSaving && !state.BufferLoading;
        if (_buffer.IsEnabled != enabled) _buffer.IsEnabled = enabled;
    }

    private void RenderUnrated(AdminLiveTvSettings? settings)
    {
        var count = settings?.UnratedLiveChannelCount ?? 0;
        _unrated.Visibility = Visible(count > 0);
        _guideUnrated.Visibility = Visible(settings?.GuideRatedLiveChannelCount == 0);
        if (count == 0 || count == _unratedCount) return;
        _unratedCount = count;
        _unratedText.Inlines.Clear();
        AddInlines(_unratedText, AdminLiveTvSettingsText.Rich("access.settings.unrated", ("count", count), ("count_text", AdminText.FormatNumber(count))),
            [("link", "/admin/live/channels")]);
    }

    private void RenderPreview(AdminLiveTvSettingsState state, string rule)
    {
        var tie = AdminLiveTvTiePreview.TiedNow(state.LiveOn ? state.Streams : null, state.Sources) ?? AdminLiveTvTiePreview.Example();
        U.UpdateLiveText(_previewTitle, tie.Source == null ? T("tieBreak.example") : T("tieBreak.preview", ("source", tie.Source)));
        // Cards are kept and rewritten: a live update changes their words, not the list.
        while (_tieCards.Count > tie.Channels.Count)
        {
            _cards.Children.Remove(_tieCards[^1].Root);
            _tieCards.RemoveAt(_tieCards.Count - 1);
        }
        while (_tieCards.Count < tie.Channels.Count)
        {
            var card = new TieCard(_tieCards.Count);
            _tieCards.Add(card);
            _cards.Children.Add(card.Root);
        }
        var stops = tie.StopsId(rule);
        for (var index = 0; index < tie.Channels.Count; index++)
        {
            var channel = tie.Channels[index];
            _tieCards[index].Show(channel, channel.Id == stops,
                AdminLiveTvSettingsText.T("tieBreak.facts", ("count", channel.Viewers), ("time", DateTimeDisplay.FormatTime(channel.StartedAt))));
        }
        ArrangeCards();
        var why = AdminLiveTvTiePreview.Why(tie, rule);
        _why.Visibility = Visible(why != null);
        U.UpdateLiveText(_why, why ?? "");
    }

    // Two across from 640, as the official grid.
    private void ArrangeCards()
    {
        var columns = (XamlRoot?.Size.Width ?? ActualWidth) >= 640 ? 2 : 1;
        if (_cards.ColumnDefinitions.Count != columns)
        {
            _cards.ColumnDefinitions.Clear();
            for (var column = 0; column < columns; column++) _cards.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        }
        var rows = (_tieCards.Count + columns - 1) / columns;
        while (_cards.RowDefinitions.Count < rows) _cards.RowDefinitions.Add(new() { Height = GridLength.Auto });
        while (_cards.RowDefinitions.Count > rows) _cards.RowDefinitions.RemoveAt(_cards.RowDefinitions.Count - 1);
        for (var index = 0; index < _tieCards.Count; index++)
        {
            Grid.SetColumn(_tieCards[index].Root, index % columns);
            Grid.SetRow(_tieCards[index].Root, index / columns);
        }
    }

    private async Task SaveAsync()
    {
        if (_controller is not { } controller) return;
        if (controller.State.NeedsConfirmation) await AskRestrictAsync(controller);
        else await controller.SaveAsync();
    }

    private async Task AskRestrictAsync(AdminLiveTvSettingsController controller)
    {
        if (_dialog != null || XamlRoot == null || !controller.State.CanSave) return;
        // The size of the answered question is reserved from the start, so the dialog does not grow when the counts arrive.
        var sizer = RestrictContent(new(AdminLiveTvCountState.Ready, 8888, 88, 8), live: false);
        sizer.Opacity = 0;
        sizer.IsHitTestVisible = false;
        _dialogContent = new Grid { Children = { sizer, new Grid() } };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = T("access.settings.confirmTitle", ("label", Label)), Content = _dialogContent,
            PrimaryButtonText = T("access.settings.confirm"), CloseButtonText = AdminText.T("common.cancel"),
            DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false,
            PrimaryButtonStyle = AdminLibrariesUi.ButtonStyle("DestructiveButtonStyle"),
        };
        AutomationProperties.SetAutomationId(dialog, "LiveTvRestrictDialog");
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            var counts = controller.State.Counts;
            // A queued retry click cannot confirm an answer the dialog has not displayed yet.
            var displayed = sender.IsPrimaryButtonEnabled && ReferenceEquals(_dialogCounts, counts);
            if (displayed && counts?.State == AdminLiveTvCountState.Ready) return;
            args.Cancel = true;
            if (displayed && counts?.State == AdminLiveTvCountState.Failed)
            {
                sender.IsPrimaryButtonEnabled = false;
                _ = controller.ReadCountsAsync();
            }
        };
        _dialog = dialog;
        _dialogCounts = null;
        _ = controller.ReadCountsAsync();
        RenderDialog(controller.State.Counts);
        ContentDialogResult answer = ContentDialogResult.None;
        try { answer = await dialog.ShowAsync(); }
        catch (System.Runtime.InteropServices.COMException) { }
        finally { if (ReferenceEquals(_dialog, dialog)) { _dialog = null; _dialogContent = null; _dialogCounts = null; } }
        if (!ReferenceEquals(controller, _controller)) return;
        if (answer == ContentDialogResult.Primary) await controller.SaveAsync();
    }

    private void RenderDialog(AdminLiveTvRestrictCounts? counts)
    {
        if (_dialog == null || _dialogContent == null || counts == null || ReferenceEquals(counts, _dialogCounts)) return;
        _dialogContent.Children[1] = RestrictContent(counts, live: true);
        _dialog.PrimaryButtonText = counts.State == AdminLiveTvCountState.Failed ? TryAgain : T("access.settings.confirm");
        _dialogCounts = counts;
        _dialog.IsPrimaryButtonEnabled = counts.State != AdminLiveTvCountState.Counting;
    }

    private StackPanel RestrictContent(AdminLiveTvRestrictCounts counts, bool live)
    {
        var content = new StackPanel { Spacing = 16, VerticalAlignment = VerticalAlignment.Top };
        var description = U.Text("", 14, muted: true);
        if (live)
        {
            AutomationProperties.SetAutomationId(description, "LiveTvRestrictText");
            AutomationProperties.SetLiveSetting(description, AutomationLiveSetting.Polite);
        }
        else AutomationProperties.SetAccessibilityView(description, AccessibilityView.Raw);
        content.Children.Add(description);
        if (counts.State != AdminLiveTvCountState.Ready)
        {
            description.Text = T(counts.State == AdminLiveTvCountState.Counting ? "access.settings.counting" : "access.settings.countFailed", ("label", Label));
            return content;
        }

        if (counts.Lost == 0) description.Text = T("access.settings.loseNone", ("label", Label));
        else
        {
            description.Inlines.Add(new Run
            {
                Text = AdminLiveTvSettingsText.Counted("access.settings.lose", counts.Lost,
                    ("total_text", AdminText.FormatNumber(counts.Total)), ("label", Label)) + " ",
            });
            var see = AdminLiveTvSettingsText.Rich("access.settings.loseSee")[0].Text;
            if (live && counts.EnabledAccounts.Count > 0)
            {
                var link = new Hyperlink { Foreground = U.Brush("PrimaryTextBrush") };
                link.Inlines.Add(new Run { Text = see });
                // Inspect the same enabled accounts that were counted, without navigating away from the draft.
                var accounts = new ListView { MaxHeight = 200, SelectionMode = ListViewSelectionMode.None, ItemContainerTransitions = new(), ItemsSource = counts.EnabledAccounts };
                AutomationProperties.SetAutomationId(accounts, "LiveTvEnabledAccounts");
                AutomationProperties.SetName(accounts, T("web.admin.shell.nav.page.users.label"));
                link.Click += (_, _) =>
                {
                    if (content.Children.Contains(accounts)) content.Children.Remove(accounts);
                    else content.Children.Insert(1, accounts);
                };
                description.Inlines.Add(link);
            }
            else description.Inlines.Add(new Run { Text = see });
        }

        var keeps = new StackPanel { Spacing = 4 };
        AutomationProperties.SetName(keeps, T("access.settings.keepLabel"));
        if (live) AutomationProperties.SetAutomationId(keeps, "LiveTvRestrictKeeps");
        if (counts.Accounts > 0) keeps.Children.Add(Bullet(AdminLiveTvSettingsText.Counted("access.settings.keepPermission", counts.Accounts), live));
        keeps.Children.Add(Bullet(AdminLiveTvSettingsText.Counted("access.settings.keepAdmins", counts.Administrators), live));
        keeps.Children.Add(Bullet(T("access.settings.cutOff"), live));
        content.Children.Add(keeps);
        return content;
    }

    private static Grid Bullet(string text, bool live)
    {
        var row = new Grid { Padding = new(4, 0, 0, 0) };
        row.ColumnDefinitions.Add(new() { Width = new(16) });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var dot = U.Text("•", 14);
        dot.VerticalAlignment = VerticalAlignment.Top;
        AutomationProperties.SetAccessibilityView(dot, AccessibilityView.Raw);
        var line = U.Text(text, 14);
        if (!live) AutomationProperties.SetAccessibilityView(line, AccessibilityView.Raw);
        Grid.SetColumn(line, 1);
        row.Children.Add(dot);
        row.Children.Add(line);
        return row;
    }

    public Task<bool> CanLeaveAsync() => LeaveBlocked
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
        _dialogContent = null;
        _dialogCounts = null;
        if (_timer != null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
            _timer = null;
        }
        if (_controller is not { } controller) return;
        _authority.AvailabilityChanged -= OnAuthorityChanged;
        _controller = null;
        _leave = null;
        controller.Changed -= QueueRender;
        controller.Notice -= ShowNotice;
        controller.Dispose();
    }

    private static ToggleSwitch Switch(string id)
    {
        var toggle = new ToggleSwitch { OffContent = "", OnContent = "", MinWidth = 0 };
        AutomationProperties.SetAutomationId(toggle, id);
        return toggle;
    }

    // The control holds its place from the start; a skeleton covers it until the stored value is known.
    private Grid Slot(Control control)
    {
        var toggle = control is ToggleSwitch;
        var slot = new Grid { Width = toggle ? double.NaN : control.Width };
        if (!toggle) control.Width = double.NaN;
        control.HorizontalAlignment = toggle ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        var skeleton = toggle ? U.Skeleton(20, 40) : U.Skeleton(36);
        skeleton.VerticalAlignment = VerticalAlignment.Center;
        slot.Children.Add(control);
        slot.Children.Add(skeleton);
        _covered.Add(control);
        _skeletons.Add(skeleton);
        return slot;
    }

    private static AdminSettingsRow Row(string label, string description, FrameworkElement editor, Control control)
    {
        var row = new AdminSettingsRow(label, description, editor, nameEditor: false) { HelpTarget = control };
        AutomationProperties.SetName(control, label);
        row.RefreshHelp();
        return row;
    }

    private static TextBlock Links(string key, params (string Tag, string Href)[] links)
    {
        var text = U.Text("", 13, muted: true);
        text.Margin = new(0, 2, 0, 0);
        AddInlines(text, AdminLiveTvSettingsText.Rich(key), links);
        return text;
    }

    // A link to a page this build does not have is the same words without one.
    private static void AddInlines(TextBlock text, IReadOnlyList<(string Text, string? Tag)> segments, (string Tag, string Href)[] links)
    {
        foreach (var (words, tag) in segments)
        {
            var href = links.FirstOrDefault(link => link.Tag == tag).Href;
            if (href == null || !AdminShellPage.CanOpenHref(href))
            {
                text.Inlines.Add(new Run { Text = words });
                continue;
            }
            var hyperlink = new Hyperlink { Foreground = U.Brush("PrimaryTextBrush") };
            hyperlink.Inlines.Add(new Run { Text = words });
            hyperlink.Click += (_, _) => AdminShellPage.TryOpenHref(href);
            text.Inlines.Add(hyperlink);
        }
    }

    private static TextBlock AccessLinks()
    {
        var text = U.Text("", 13);
        text.Margin = new(0, 2, 0, 0);
        AddInlines(text,
        [
            (T("web.admin.shell.nav.page.users.label"), "users"), ("    ", null),
            (T("web.admin.shell.nav.page.accessGroups.label"), "groups"),
        ], [("users", "/admin/users"), ("groups", "/admin/access-groups")]);
        return text;
    }

    private static void Choose(ComboBox select, string value)
    {
        var item = select.Items.Cast<ComboBoxItem>().FirstOrDefault(option => (string)option.Tag == value);
        if (!ReferenceEquals(select.SelectedItem, item)) select.SelectedItem = item;
    }

    private static TextBlock ErrorText(TextBlock text)
    {
        text.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
        return text;
    }

    private static Microsoft.UI.Xaml.Media.Brush Rule() => AdminMonitorUi.Solid(AdminMonitorUi.Border, .6);
    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private static string T(string key, params (string Name, object? Value)[] values) => AdminLiveTvSettingsText.T(key, values);

    /// <summary>One channel of the preview: its name, whether it would stop, and since when how many watch it.</summary>
    private sealed class TieCard
    {
        private readonly TextBlock _name = U.Text("", 14);
        private readonly TextBlock _status = U.Text("", 12);
        private readonly TextBlock _facts = U.Text("", 13, true);
        private bool? _stops;

        public Border Root { get; }

        public TieCard(int index)
        {
            _name.FontWeight = FontWeights.Medium;
            _name.TextWrapping = TextWrapping.NoWrap;
            _name.TextTrimming = TextTrimming.CharacterEllipsis;
            _name.TextReadingOrder = TextReadingOrder.DetectFromContent;
            _status.TextWrapping = TextWrapping.NoWrap;
            _facts.Margin = new(0, 4, 0, 0);
            var top = new Grid { ColumnSpacing = 8 };
            top.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(_status, 1);
            top.Children.Add(_name);
            top.Children.Add(_status);
            Root = new Border
            {
                Child = new StackPanel { Children = { top, _facts } }, Padding = new(14, 12, 14, 12), CornerRadius = new(8),
                BorderThickness = new(1), Background = U.Brush("AppBackgroundBrush"),
            };
            AutomationProperties.SetAutomationId(Root, "LiveTvTieCard_" + index);
            AutomationProperties.SetAutomationId(_name, "LiveTvTieName_" + index);
            AutomationProperties.SetAutomationId(_status, "LiveTvTieStatus_" + index);
            AutomationProperties.SetAutomationId(_facts, "LiveTvTieFacts_" + index);
        }

        public void Show(AdminLiveTvTiedChannel channel, bool stops, string facts)
        {
            if (_name.Text != channel.Name) _name.Text = channel.Name;
            if (_facts.Text != facts) _facts.Text = facts;
            if (_stops == stops) return;
            _stops = stops;
            _status.Text = AdminLiveTvSettingsText.T(stops ? "tieBreak.wouldStop" : "tieBreak.keepsPlaying");
            _status.FontWeight = stops ? FontWeights.Medium : FontWeights.Normal;
            _status.Foreground = stops ? AdminMonitorUi.Solid(AdminMonitorUi.Destructive) : U.Brush("SecondaryTextBrush");
            Root.BorderBrush = stops ? AdminMonitorUi.Solid(AdminMonitorUi.Destructive, .6) : U.Brush("BorderBrush");
        }
    }
}
