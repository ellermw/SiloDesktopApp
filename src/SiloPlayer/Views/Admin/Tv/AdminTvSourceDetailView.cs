using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The page of one channel source (WebUI <c>AdminTvSourceDetail.tsx</c>): its settings and who may watch it in sections that open, and the channels it
/// lists, which are a part of the app of their own.
/// </summary>
internal sealed class AdminTvSourceDetailView : AdminTvSourcesRecordView<AdminTvSourceRecord, AdminTvSourceDraft>
{
    private readonly AdminTvSourceEditor _editor;
    private readonly AdminTvSourcesSection _settings;
    private readonly Button _test;
    private readonly AdminTvSourcesTestView _tested = new("TvSourceTest");
    private readonly TextBlock _testError = AdminTvSourcesUi.Problem("TvSourceTestError");
    private readonly AdminTvSourcesInput _limit, _start, _days;
    private readonly AdminTvSourcesField _limitField, _tunerLimitField, _startField, _daysField;
    private readonly TextBlock _tunerLimit = Kit.Text("");
    private readonly AdminTvSelect _numbers, _newChannels;
    private readonly AdminTvFollowedGroupsView _groups;
    private readonly ToggleSwitch _inferKinds, _changesHeavily;
    private readonly AdminTvSourceReachView _reach;
    private readonly Border _channels = new();
    private IAdminTvSourceChannels? _section;
    private AdminTvSourcesCard? _summary;
    private (object? Source, object? Guides) _told;
    private bool _refused, _added, _matched, _syncing;

    internal AdminTvSourceDetailView(AdminTvSourcesHost host, AdminTvSourceEditor editor, string id)
        : base(host, editor, id, Text.T("live.kind.playlist"), Text.T("live.detail.onHelp"), Text.T("live.field.refreshEveryHelp"),
        [
            AdminTvSourcesSection.Cover(Text.T("setup.sourceSettings"), AdminTvSourceHealth.SettingsSummary(new() { Id = "", Etag = "", Name = "", RemoveUnlistedAfterDays = 7 })),
            AdminTvSourcesSection.Cover(Text.T("access.reach.title"), AdminTvSourceReachView.UsualFacts),
            AdminTvSourcesUi.Skeleton(71, radius: Kit.Radius2Xl),
        ])
    {
        _editor = editor;

        // --- Concurrent streams, which a tuner has of itself
        _limit = Digits("live.field.streamLimit", "TvSourceLimit", editor.SetStreamLimit);
        _limitField = new(Text.T("live.field.streamLimit"), AdminTvSourcesUi.UpTo(96, _limit.Box), "TvSourceLimit", Text.T("live.field.streamLimitHelp"), input: _limit);
        _tunerLimitField = new(Text.T("live.field.streamLimit"), Kit.Named(_tunerLimit, "TvSourceTunerLimit"), "TvSourceTunerLimit", Text.T("live.field.streamLimitTunerHelp"));
        Fields.Children.Insert(2, _limitField.Root);
        Fields.Children.Insert(3, _tunerLimitField.Root);

        // --- Numbers and new channels
        _numbers = new("TvSourceNumbers", Text.T("live.field.numbers"), double.NaN);
        _numbers.Chosen += editor.SetNumberMode;
        Fields.Children.Add(new AdminTvSourcesField(Text.T("live.field.numbers"), AdminTvSourcesUi.UpTo(288, _numbers.Box), "TvSourceNumbers", Text.T("live.field.numbersHelp")).Root);
        _start = Digits("live.field.numberStart", "TvSourceNumberStart", editor.SetNumberStart);
        _startField = new(Text.T("live.field.numberStart"), AdminTvSourcesUi.UpTo(128, _start.Box), "TvSourceNumberStart", Text.T("live.field.numberStartHelp"), input: _start);
        Fields.Children.Add(_startField.Root);
        _newChannels = new("TvSourceNewChannels", Text.T("live.field.newChannels"), double.NaN);
        _newChannels.Chosen += editor.SetNewChannels;
        Fields.Children.Add(new AdminTvSourcesField(Text.T("live.field.newChannels"), AdminTvSourcesUi.UpTo(320, _newChannels.Box), "TvSourceNewChannels", Text.T("live.field.newChannelsHelp")).Root);
        _groups = new(() => _editor.Groups);
        Fields.Children.Add(_groups.Root);

        // --- What the server does by itself
        _inferKinds = Turnable("live.field.inferKinds", "TvSourceInferKinds", editor.SetInferKinds);
        _days = Digits("live.field.removeUnlisted", "TvSourceRemoveDays", editor.SetRemoveDays);
        _daysField = new(Text.T("live.field.removeUnlisted"), AdminTvSourcesUi.UpTo(128, _days.Box), "TvSourceRemoveDays", Text.T("live.field.removeUnlistedHelp"), input: _days);
        Fields.Children.Add(_daysField.Root);
        _changesHeavily = Turnable("live.field.changesHeavily", "TvSourceChangesHeavily", editor.SetChangesHeavily);

        // --- The settings, closed until they are asked for or refused
        _test = Kit.Action(Text.T("live.test.run"), "TvSourceTestRun");
        _test.HorizontalAlignment = HorizontalAlignment.Left;
        _test.AllowFocusWhenDisabled = true;
        _test.Click += (_, _) => _ = editor.TestAsync();
        var test = new StackPanel { Spacing = 8, Padding = new(16), Children = { _test, AdminTvSourcesUi.Help(Text.T("live.test.help"), double.PositiveInfinity), _tested.Root, _testError } };
        _settings = new(Text.T("setup.sourceSettings"), "TvSourceSettings", new StackPanel { Margin = new(0, 12, 0, 0), Children = { test, Details.Root } });
        Add(_settings.Root);

        _reach = new(host, () => _editor.Reach);
        Add(_reach.Section.Root);
        Add(_channels);
    }

    private static AdminTvSourcesInput Digits(string key, string id, Action<string> typed)
    {
        var input = new AdminTvSourcesInput(Text.T(key), id);
        input.Box.InputScope = AdminTvSourcesInput.Digits;
        input.Typed += typed;
        return input;
    }

    private ToggleSwitch Turnable(string key, string id, Action<bool> turned)
    {
        var toggle = AdminTvSourcesUi.Switch(id, Text.T(key));
        AutomationProperties.SetHelpText(toggle, Text.T(key + "Help"));
        toggle.Toggled += (_, _) => { if (!_syncing) turned(toggle.IsOn); };
        Fields.Children.Add(new StackPanel
        {
            Spacing = 6,
            Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { toggle, Kit.Text(Text.T(key), medium: true, wrap: false) } }, AdminTvSourcesUi.Help(Text.T(key + "Help")) },
        });
        return toggle;
    }

    protected override string ListHref => AdminTvSourcesLinks.Sources;
    protected override string Badge(AdminTvSourceRecord record) => AdminTvSourceHealth.KindText(record);
    protected override string RefreshLabel => _editor.RefreshLabel;
    protected override bool IsReview => _editor.IsReview;
    protected override bool IsRepeatingClip => _editor.IsRepeatingClip;
    protected override string DraftName => _editor.Draft?.Name ?? "";
    protected override long DraftRefreshEvery => _editor.Draft?.RefreshSeconds ?? 0;
    protected override void AskEnable(bool enable) => _editor.AskSwitch(enable);
    protected override void SetName(string name) => _editor.SetName(name);
    protected override void SetRefreshEvery(long seconds) => _editor.SetRefreshEvery(seconds);
    protected override Task SaveAsync() => _editor.SaveAsync();

    protected override Control? TargetOf(AdminTvSourceField field) => field switch
    {
        AdminTvSourceField.StreamLimit => _limit.Box,
        AdminTvSourceField.NumberStart => _start.Box,
        AdminTvSourceField.RemoveDays => _days.Box,
        _ => base.TargetOf(field),
    };

    // --- Its channels ------------------------------------------------------------------------

    protected override void Opened()
    {
        if (_editor.Owner is not { } owner || _editor.Record is not { } record) return;
        if (App.Services.GetService<IAdminTvSourceChannelsFactory>() is { } factory)
        {
            _section = factory.Create(new(owner, Host.Page, record.Id, () => _ = _editor.SectionWroteAsync()));
            _channels.Child = _section.Root;
            return;
        }
        Button? open = null;
        if (Host.Opener(AdminTvSourcesLinks.ChannelsOf(record.Id)) is { } press)
        {
            open = Kit.Action(Text.T("nav.channels"), "TvSourceChannelsOpen");
            open.Click += (_, _) => press();
        }
        _summary = new(Text.T("live.channels.title"), "TvSourceChannels", " ", open, padded: false);
        _summary.HeadOnly();
        _channels.Child = _summary.Root;
    }

    internal override void Leave()
    {
        _section?.Dispose();
        _section = null;
        _summary = null;
        _channels.Child = null;
        _told = default;
    }

    protected override void CoverMore()
    {
        Leave();
        _refused = _added = _matched = false;
        _settings.Open(false);
        _reach.Section.Open(false);
    }

    private void DrawChannels()
    {
        if (_editor.SectionSource is not { } source) return;
        _summary?.Describe(Text.Counted("live.channels.summary", source.ChannelCount, ("on", Text.Number(source.EnabledCount)), ("guide", Text.Number(source.MappedCount))));
        if (_section is not { } section) return;
        var guides = _editor.GuideSources;
        if (!ReferenceEquals(_told.Source, source) || !ReferenceEquals(_told.Guides, guides))
        {
            _told = (source, guides);
            section.Show(source.Raw, [.. guides.Select(guide => guide.Raw)]);
        }
        var added = _editor.Refresh.AddedChannels;
        if (added && !_added) section.ChannelsAdded();
        _added = added;
        if (_matched || !_editor.ShouldMatchNow) return;
        _matched = true;
        section.MatchNow();
    }

    // --- Drawing ---------------------------------------------------------------------------------

    protected override void DrawMore()
    {
        if (_editor.Record is not { } record || _editor.Draft is not { } draft) return;
        _settings.SetFacts(_editor.SettingsSummary);
        // A refused field opens the section that holds it; nothing but the administrator closes it again.
        var refused = _editor.HasRefusal;
        if (refused && !_refused) _settings.Open(true);
        _refused = refused;

        Kit.Relabel(_test, _editor.TestLabel);
        _test.IsEnabled = _editor.CanTest;
        _tested.Show(_editor.Tested);
        AdminTvSourcesUi.Say(_testError, _editor.TestError);

        Kit.Show(_limitField.Root, !record.IsTuner);
        Kit.Show(_tunerLimitField.Root, record.IsTuner);
        _limit.Show(draft.StreamLimit);
        _limitField.Refuse(_editor.LimitError);
        Kit.SetText(_tunerLimit, Text.Counted("live.sources.streamLimit", record.StreamLimit));
        _tunerLimitField.Refuse(record.IsTuner ? _editor.LimitError : null);

        _numbers.Set([.. new[] { "source", "ignore", "list_order" }.Select(mode => (mode, AdminTvSourceHealth.NumberModeText(mode)))], draft.NumberMode);
        Kit.Show(_startField.Root, draft.NumberMode == "list_order");
        _start.Show(draft.NumberStart);
        _startField.Refuse(_editor.NumberStartError);
        _newChannels.Set([.. new[] { "off", "on", "groups" }.Select(choice => (choice, AdminTvSourceHealth.NewChannelsText(choice)))], draft.NewChannels);
        _groups.Draw();
        _days.Show(draft.RemoveDays);
        _daysField.Refuse(_editor.RemoveDaysError);
        _syncing = true;
        try
        {
            if (_inferKinds.IsOn != draft.InferKinds) _inferKinds.IsOn = draft.InferKinds;
            if (_changesHeavily.IsOn != draft.ChangesHeavily) _changesHeavily.IsOn = draft.ChangesHeavily;
        }
        finally { _syncing = false; }

        _reach.Draw();
        DrawChannels();
    }

    internal override void Fit(double window)
    {
        base.Fit(window);
        // On a phone the counts take a second line beside the button.
        Covers[2].Height = window >= 480 ? 71 : 92;
        _summary?.Fit(window);
    }

    internal override string? Asked => _editor.AskingSwitch != null ? "switch" : _editor.AskingSave != null ? "save" : base.Asked;

    internal override AdminTvSourcesDialog Ask(string question) => question switch
    {
        "switch" => AdminTvSourcesDialog.Switch(Host, () => _editor.AskingSwitch, _editor.ConfirmSwitchAsync, _editor.CloseSwitch),
        "save" => AdminTvSourcesDialog.Confirm(Host, "TvSourceSaveDialog", () => _editor.AskingSave?.Question, _editor.ConfirmSaveAsync, _editor.CloseSaveQuestion),
        _ => base.Ask(question),
    };
}
