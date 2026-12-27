using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The page of one source or guide source: what both have, in the same order (WebUI <c>AdminTvSourceDetail.tsx</c>,
/// <c>AdminTvGuideSourceDetail.tsx</c>). It is drawn once the record, the settings and the lists were read, whole; its placeholders have the places of
/// the cards that come.
/// </summary>
internal abstract class AdminTvSourcesRecordView<TRecord, TDraft> : AdminTvSourcesView where TRecord : AdminTvAnySource where TDraft : class
{
    private readonly string _id;
    private readonly Button _back;
    private readonly StackPanel _cover = new() { Spacing = 24 };
    private readonly StackPanel _whole = new() { Spacing = 24, Visibility = Visibility.Collapsed };
    private readonly StackPanel _gone = new() { Spacing = 24, Padding = new(0, 96, 0, 64), Visibility = Visibility.Collapsed };
    private readonly Border _room = new() { Height = AdminTvSourcesSaveBar.Room, Visibility = Visibility.Collapsed };
    // The header
    private readonly TextBlock _title, _subtitle, _badge;
    private readonly ToggleSwitch _switch = AdminTvSourcesUi.Switch("TvSourceEnabled", Text.T("live.detail.enabled"));
    private readonly AdminTvReservedText _state = new(Kit.Text("", medium: true));
    private readonly Button _delete;
    // The notices
    private readonly StackPanel _notices = new() { Spacing = 24 };
    private readonly Border _off, _clip, _reloaded;
    private readonly TextBlock _offText = Kit.Polite(Kit.Named(Kit.Text(""), "TvSourceOffNotice"));
    private readonly StackPanel _conflict;
    private readonly Button _reload;
    private readonly TextBlock _updated = Kit.Text(""), _kept = Kit.Text(""), _overwrites = Kit.Text("");
    private readonly StackPanel _error = new() { Spacing = 4 };
    private readonly TextBlock _errorText = AdminTvSourcesUi.Problem("TvSourceError");
    private readonly StackPanel _unplaced = new() { Spacing = 2, Margin = new(20, 0, 0, 0) };
    private readonly AdminTvSourcesPlaces<(string Field, string Detail), TextBlock> _refusals;
    private readonly AdminTvSourcesSaveBar _bar;
    private readonly AdminTvSourcesCard _coverCard;
    private readonly StackPanel _coverFacts = new() { Spacing = 8 };
    private bool _drawn, _syncing, _left, _opened;
    private string? _named, _goneKey;

    // The form
    private readonly AdminTvSourcesInput _name;
    private readonly AdminTvSourcesField _nameField;
    private readonly AdminTvSourcesAddressField _address = new("TvSourceAddress");
    private readonly AdminTvSelect _refreshEvery;
    private readonly AdminTvSourcesField _refreshEveryField;
    private readonly ContentControl _form = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };

    protected AdminTvRecordEditor<TRecord, TDraft> Editor { get; }
    protected StackPanel Fields { get; } = new() { Spacing = 20 };
    protected AdminTvSourcesCard Details { get; }
    protected IReadOnlyList<FrameworkElement> Covers { get; }
    protected AdminTvSourcesRefreshCard Status { get; }

    internal override AdminTvSourcesModel Model => Editor;
    internal override FrameworkElement Overlay => _bar.Root;
    internal override bool IsDrawn => _drawn;
    internal override bool IsDirty => Editor.RequiresLeaveConfirmation;
    internal override void Discard() => Editor.Discard();
    internal override void Readdressed() => _named = null;

    /// <param name="subtitle">What the page says of most sources of this kind: its placeholder has the room of it.</param>
    /// <param name="covers">What the placeholders show under the status card.</param>
    protected AdminTvSourcesRecordView(AdminTvSourcesHost host, AdminTvRecordEditor<TRecord, TDraft> editor, string id, string badge, string subtitle, string refreshHelp,
        IReadOnlyList<FrameworkElement> covers) : base(host)
    {
        (Editor, _id, Covers) = (editor, id, covers);
        _back = Kit.Action(Text.T("live.detail.all"), "TvSourceBack", "arrow-left", "GhostButtonStyle");
        _back.HorizontalAlignment = HorizontalAlignment.Left;
        _back.Margin = new(-8, 0, 0, 0);
        _back.Click += (_, _) => Host.Go(ListHref);

        // --- The header: what it is above its name, its switch and its end at the right
        _state.Reserve([Text.T("channels.state.on"), Text.T("channels.state.off")]);
        _state.VerticalAlignment = VerticalAlignment.Center;
        _switch.Toggled += (_, _) =>
        {
            if (_syncing || Editor.Record is not { } record || _switch.IsOn == record.Enabled) return;
            var wanted = _switch.IsOn;
            Turn(record.Enabled, back: true);
            AskEnable(wanted);
        };
        _delete = Kit.Action(Text.T("live.detail.delete"), "TvSourceDelete", "trash-2", height: 36);
        _delete.Click += (_, _) => Editor.AskDelete();
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0, 0, 4, 0), Children = { _switch, _state } }, _delete },
        };
        var header = new LogsPageHeader(" ", " ", actions).LimitSubtitleToMeasure();
        var titles = (StackPanel)header.Children[0];
        (_title, _subtitle) = ((TextBlock)titles.Children[0], (TextBlock)titles.Children[1]);
        _title.TextReadingOrder = TextReadingOrder.DetectFromContent;
        // Under a name that is longer than it, the sentence starts where the name does.
        _subtitle.HorizontalAlignment = HorizontalAlignment.Left;
        Kit.Named(_title, "TvSourceTitle");
        Kit.Named(_subtitle, "TvSourceSubtitle");
        _badge = Kit.Text(badge);
        titles.Children.Insert(0, Kit.Badge(_badge, "secondary"));
        _whole.Children.Add(header);

        // --- The notices
        _off = Kit.Subtle(_offText);
        _clip = Kit.Subtle(new AdminTvSourcesNote("circle-pause", Kit.Polite(Kit.Named(Kit.Text(Text.T("live.source.repeatingClip")), "TvSourceClipNotice"))));
        _reload = Kit.Action(Text.T("web.admin.common.editorConflict.reload"), "TvSourceReload");
        _reload.HorizontalAlignment = HorizontalAlignment.Left;
        _reload.Click += (_, _) => _ = Editor.ReloadAsync();
        var conflict = Kit.Named(Kit.Text(Text.T("live.detail.conflict")), "TvSourceConflict");
        AutomationProperties.SetLiveSetting(conflict, AutomationLiveSetting.Assertive);
        _conflict = new StackPanel { Spacing = 8, Children = { conflict, _reload } };
        _overwrites.Foreground = AdminTvSourcesUi.Amber;
        _reloaded = Kit.Named(Kit.Subtle(Kit.Polite(new StackPanel { Spacing = 4, Children = { _updated, _kept, _overwrites } })), "TvSourceReloaded");
        _refusals = new(_unplaced, _ =>
        {
            var line = Kit.Text("");
            line.Foreground = AdminTvSourcesUi.Red;
            return line;
        }, (line, refusal) => Kit.SetText(line, "\u2022  " + refusal.Field + " " + refusal.Detail));
        _error.Children.Add(_errorText);
        _error.Children.Add(_unplaced);
        foreach (var notice in new FrameworkElement[] { _off, _clip, _conflict, _reloaded, _error }) _notices.Children.Add(notice);
        _whole.Children.Add(_notices);

        // --- Its status
        Status = new(Editor.RefreshAsync, Editor.AskHeld, Editor.ReadStatusAgainAsync);
        _whole.Children.Add(Status.Card.Root);

        // --- The fields both kinds have
        Details = new(Text.T("live.detail.details"), "TvSourceDetails");
        _name = new(Text.T("live.field.name"), "TvSourceName", maxLength: 200);
        _name.Typed += SetName;
        _nameField = new(Text.T("live.field.name"), AdminTvSourcesUi.UpTo(448, _name.Box), "TvSourceName", input: _name);
        _address.Changed += Editor.SetAddress;
        _refreshEvery = new("TvSourceRefreshEvery", Text.T("live.field.refreshEvery"), double.NaN);
        _refreshEvery.Chosen += value => SetRefreshEvery(long.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
        _refreshEveryField = new(Text.T("live.field.refreshEvery"), AdminTvSourcesUi.UpTo(224, _refreshEvery.Box), "TvSourceRefreshEvery", refreshHelp);
        Fields.Children.Add(_nameField.Root);
        Fields.Children.Add(_address.Root);
        Fields.Children.Add(_refreshEveryField.Root);
        _form.Content = Fields;
        Details.Body.Children.Add(_form);

        _bar = new(Editor.Discard, SaveAsync);
        Editor.FocusAsked += field => Host.Focus(() => TargetOf(field));

        // --- What stands in their place until all of it was read
        _coverCard = new(Text.T("live.refresh.title"), "TvSourceStatusCover", actions: AdminTvSourcesUi.Skeleton(36, 120, Kit.RadiusMd));
        BuildCover(badge, subtitle);
        BuildGone();
        foreach (var part in new FrameworkElement[] { _back, _cover, _whole, _gone, _room }) Root.Children.Add(part);
    }

    // --- What each kind says and does its own way -------------------------------------------

    protected abstract string ListHref { get; }
    /// <summary>What kind it is, when that is known only from the record.</summary>
    protected virtual string? Badge(TRecord record) => null;
    protected abstract string RefreshLabel { get; }
    protected virtual bool IsReview => false;
    protected virtual bool IsRepeatingClip => false;
    protected abstract string DraftName { get; }
    protected abstract long DraftRefreshEvery { get; }
    protected abstract void AskEnable(bool enable);
    protected abstract void SetName(string name);
    protected abstract void SetRefreshEvery(long seconds);
    protected abstract Task SaveAsync();
    protected abstract void DrawMore();
    /// <summary>What follows once the record was read for the first time.</summary>
    protected virtual void Opened() { }
    protected virtual void CoverMore() { }
    /// <summary>Puts a card of its own after those before it.</summary>
    protected void Add(FrameworkElement card) => _whole.Children.Add(card);

    protected virtual Control? TargetOf(AdminTvSourceField field) => field switch
    {
        AdminTvSourceField.Name => _name.Box,
        AdminTvSourceField.Address => _address.Target,
        // After a save or a discard the bar is gone: the keyboard goes to the start of the form.
        _ => _name.Box,
    };

    // --- Coming and going ----------------------------------------------------------------------

    internal override void Open()
    {
        var added = Host.Request.Get("added") == "1";
        Editor.Open(_id, added);
        // It is said once, by the page that was opened by adding it.
        if (added) Host.Replace(Host.Request.WithQuery("added", null));
    }

    internal override void Cover()
    {
        _drawn = false;
        _opened = false;
        _named = null;
        Kit.Show(_back, true);
        Kit.Show(_cover, true);
        foreach (var part in new FrameworkElement[] { _whole, _gone, _room, _bar.Root }) Kit.Show(part, false);
        CoverMore();
    }

    private void BuildCover(string badge, string subtitle)
    {
        // The header is laid out as the one that comes, unseen, and bars stand in its place: what is under it stays where it is on every window.
        var state = new AdminTvReservedText(Kit.Text("", medium: true));
        state.Reserve([Text.T("channels.state.on"), Text.T("channels.state.off")]);
        var delete = Kit.Action(Text.T("live.detail.delete"), "TvSourceDeleteCover", "trash-2", height: 36);
        delete.IsEnabled = delete.IsTabStop = false;
        var header = new LogsPageHeader(" ", subtitle, new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0, 0, 4, 0), Children = { new Border { Width = 32 }, state } }, delete },
        }).LimitSubtitleToMeasure();
        ((StackPanel)header.Children[0]).Children.Insert(0, Kit.Badge(Kit.Text(badge), "secondary"));
        header.Opacity = 0;
        header.IsHitTestVisible = false;
        _cover.Children.Add(new Grid
        {
            Children =
            {
                header,
                new StackPanel
                {
                    Spacing = 8, VerticalAlignment = VerticalAlignment.Top,
                    Children = { AdminTvSourcesUi.Skeleton(22, 110, Kit.RadiusMd), AdminTvSourcesUi.UpTo(320, AdminTvSourcesUi.Skeleton(32)), AdminTvSourcesUi.UpTo(460, AdminTvSourcesUi.Skeleton(18, radius: 6)) },
                },
            },
        });
        // The facts, and under them the line that a refresh speaks in.
        for (var at = 0; at < 5; at++) _coverFacts.Children.Add(AdminTvSourcesUi.Skeleton(20, at % 2 == 0 ? 300 : 240, 6));
        _coverCard.Body.Children.Add(_coverFacts);
        _coverCard.Body.Children.Add(new Border { Height = 20, Margin = new(0, 12, 0, 0) });
        _cover.Children.Add(_coverCard.Root);
        foreach (var card in Covers) _cover.Children.Add(card);
        Kit.Decorative(_cover);
    }

    private readonly TextBlock _goneTitle = Kit.Text("", 24), _goneText = Kit.Text("", muted: true);
    private readonly Grid _goneIcon = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private Button _goneBack = null!, _goneRetry = null!;

    private void BuildGone()
    {
        _goneTitle.FontWeight = FontWeights.SemiBold;
        _goneTitle.LineHeight = 32;
        AutomationProperties.SetHeadingLevel(_goneTitle, AutomationHeadingLevel.Level1);
        Kit.Named(_goneTitle, "TvSourceUnavailable");
        _goneText.MaxWidth = 448;
        foreach (var text in new[] { _goneTitle, _goneText })
        {
            text.TextAlignment = TextAlignment.Center;
            text.HorizontalAlignment = HorizontalAlignment.Center;
        }
        _goneRetry = Kit.Action(Text.T("common.tryAgain"), "TvSourceTryAgain", style: "AccentButtonStyle", height: 36);
        _goneRetry.Click += (_, _) => _ = Editor.RetryLoadAsync();
        _goneBack = Kit.Action(Text.T("live.detail.all"), "TvSourceUnavailableBack", height: 36);
        _goneBack.Click += (_, _) => Host.Go(ListHref);
        _gone.Children.Add(Kit.Decorative(_goneIcon));
        _gone.Children.Add(new StackPanel { Spacing = 8, Children = { _goneTitle, _goneText } });
        _gone.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, Children = { _goneRetry, _goneBack } });
    }

    // --- Drawing ----------------------------------------------------------------------------------

    internal override void Draw()
    {
        if (Editor.Owner == null) return;
        if (Editor.IsDeleted)
        {
            if (_left) return;
            _left = true;
            Host.Leave(ListHref);
            return;
        }
        var failed = Editor.Record == null && (Editor.NotFound || Editor.LoadError != null);
        var ready = !failed && Editor.IsReady;
        Kit.Show(_gone, failed);
        Kit.Show(_back, !failed);
        Kit.Show(_cover, !failed && !ready);
        Kit.Show(_whole, ready);
        if (failed) DrawGone();
        _drawn = failed || ready;
        if (!ready || Editor.Record is not { } record || Editor.Status is not { } status)
        {
            Kit.Show(_bar.Root, false);
            Kit.Show(_room, false);
            return;
        }
        if (!_opened)
        {
            _opened = true;
            Opened();
        }
        DrawHeader(record);
        DrawNotices();
        var refresh = Editor.Refresh;
        Status.Show(new(RefreshLabel, IsReview, Editor.IsRefreshing, Editor.CanRefresh, Editor.CanApplyHeld, status.ConfigPresent, Editor.StatusFacts, Editor.RefreshLines, refresh.ReadFailed,
            Editor.HeldText, Editor.HeldAgainText, Editor.StatusNotice));
        DrawForm(record, status);
        DrawMore();
        _bar.Show(Editor.IsDirty, Editor.SaveMessage, Editor.SaveLabel, Editor.CanSave, !Editor.IsBusy);
        Kit.Show(_room, Editor.IsDirty);
    }

    private void DrawGone()
    {
        var missing = Editor.NotFound;
        Kit.SetText(_goneTitle, Text.T(missing ? "live.detail.notFoundTitle" : "live.detail.loadFailedTitle"));
        Kit.SetText(_goneText, missing ? Text.T("live.detail.notFoundDescription") : Editor.LoadError ?? "");
        Kit.Show(_goneRetry, !missing);
        Kit.Show(_goneBack, missing);
        var icon = missing ? "search-x" : "circle-alert";
        if (icon == _goneKey) return;
        _goneKey = icon;
        _goneIcon.Children.Clear();
        _goneIcon.Children.Add(AdminTvSourcesUi.Icon(icon, 40, AdminMonitorUi.Solid(AdminMonitorUi.Muted, .5)));
    }

    private void DrawHeader(TRecord record)
    {
        if (Badge(record) is { } badge) Kit.SetText(_badge, badge);
        Kit.SetText(_title, record.Name);
        AutomationProperties.SetName(_title, record.Name);
        Kit.SetText(_subtitle, Editor.Subtitle);
        AutomationProperties.SetName(_subtitle, Editor.Subtitle);
        if (_named != record.Name)
        {
            _named = record.Name;
            App.MainWindowInstance?.SetDynamicTitle(record.Name);
        }
        Turn(record.Enabled);
        _state.Say(Text.T(record.Enabled ? "channels.state.on" : "channels.state.off"));
        _switch.IsEnabled = Editor.CanSwitch;
        _delete.IsEnabled = Editor.CanDelete;
    }

    private void Turn(bool on, bool back = false)
    {
        _syncing = true;
        try
        {
            if (back) AdminTvSourcesUi.TurnBack(_switch, on);
            else if (_switch.IsOn != on) _switch.IsOn = on;
        }
        finally { _syncing = false; }
    }

    private void DrawNotices()
    {
        var off = Editor.OffNotice;
        Kit.Show(_off, off != null);
        if (off != null) AdminTvSourcesUi.SetRich(_offText, off, Host.Opener(AdminTvSourcesLinks.Settings));
        Kit.Show(_clip, IsRepeatingClip);
        Kit.Show(_conflict, Editor.HasConflict);
        _reload.IsEnabled = !Editor.IsBusy;
        var reloaded = Editor.HasConflict ? null : Editor.Reloaded;
        Kit.Show(_reloaded, reloaded != null);
        if (reloaded != null)
        {
            Kit.SetText(_updated, reloaded.UpdatedText);
            Kit.Show(_kept, reloaded.KeptText != null);
            Kit.SetText(_kept, reloaded.KeptText ?? "");
            Kit.Show(_overwrites, reloaded.OverwritesText != null);
            Kit.SetText(_overwrites, reloaded.OverwritesText ?? "");
        }
        var error = Editor.WriteError;
        Kit.Show(_error, error != null);
        AdminTvSourcesUi.Say(_errorText, error?.Text);
        _refusals.Set(error?.Unplaced ?? []);
        Kit.Show(_unplaced, error is { Unplaced.Count: > 0 });
        Kit.Show(_notices, _notices.Children.Any(notice => notice.Visibility == Visibility.Visible));
    }

    private void DrawForm(TRecord record, TRecord status)
    {
        _form.IsEnabled = !Editor.IsBusy;
        _name.Show(DraftName);
        _nameField.Refuse(Editor.NameError);
        _address.Show(new(Editor.Address, Editor.AddressKind, Editor.Settings, status.ConfigPresent, status.AddressOrigin, status.AddressFile, Editor.AddressError, Editor.HeadersError));
        var every = DraftRefreshEvery;
        // A stored value the list lacks stays on offer, also while another one is chosen.
        var choices = AdminTvSourceDraft.RefreshChoicesWith(record.RefreshIntervalSeconds).Append(every).Distinct().Order();
        _refreshEvery.Set([.. choices.Select(seconds => (Text.Digits(seconds), AdminTvSourceHealth.RefreshEveryText(seconds)))], Text.Digits(every));
    }

    internal override void Fit(double window)
    {
        _coverCard.Fit(window);
        for (var at = 0; at < _coverFacts.Children.Count; at++)
        {
            // On a wide window two facts share a line, and on a phone they are smaller.
            Kit.Show(_coverFacts.Children[at], at < 3 || window < 1024);
            ((FrameworkElement)_coverFacts.Children[at]).Height = window >= 640 ? 20 : 16;
        }
        Status.Fit(window);
        Details.Fit(window);
        _bar.Fit(Host.Body.Margin);
    }

    // --- Questions ----------------------------------------------------------------------------------

    internal override string? Asked => Editor.AskingDelete != null ? "delete" : Editor.AskingHeld != null ? "held" : null;

    internal override AdminTvSourcesDialog Ask(string question) => question == "delete"
        ? AdminTvSourcesDialog.Confirm(Host, "TvSourceDeleteDialog", () => Editor.AskingDelete, Editor.ConfirmDeleteAsync, Editor.CloseDelete, () => Editor.IsDeleting, () => Editor.DeleteError,
            irreversible: true)
        : AdminTvSourcesDialog.Confirm(Host, "TvSourceHeldDialog", () => Editor.AskingHeld, Editor.ConfirmHeldAsync, Editor.CloseHeld);
}
