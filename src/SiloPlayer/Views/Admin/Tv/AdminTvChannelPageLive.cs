using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using PageUi = SiloPlayer.Views.Admin.Tv.AdminTvChannelPageUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// A live channel (WebUI <c>LiveChannelEditor.tsx</c>): where it comes from, and the values an administrator sets over its source's, each of which can be
/// given back. It plays what its source sends, so it has no schedule.
/// </summary>
internal sealed class AdminTvChannelPageLive : AdminTvChannelPageForm
{
    private const string GuidesHref = "/admin/live/sources?tab=guides";

    private readonly TextBlock _title;
    private readonly AdminTvChannelPageSwitch _enabled;
    private readonly AdminTvChannelPageInput _name, _number, _callsign;
    private readonly AdminTvChannelPageSelect _kind;
    private readonly AdminTvChannelPageField _nameField, _kindField, _numberField, _callsignField;
    private readonly AdminTvChannelPageNote _nameNote, _numberNote, _callsignNote, _colorNote;
    private readonly AdminTvChannelPageColumns _identity = new() { ColumnSpacing = 16, RowSpacing = 16 };
    private readonly Grid _source = new();
    private readonly StackPanel _states = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _match = Kit.Polite(Kit.Named(Kit.Text("", wrap: false), "TvChannelPageGuideMatch"));
    private readonly Grid _matchPlace = new() { MinHeight = 38 };
    private readonly AdminTvChannelPageCollections _collections;
    private readonly AdminTvChannelPageSection _appearance;
    private readonly AdminTvChannelPageColors _colors;
    private readonly AdminTvChannelPageLogo _logo;
    private (string Id, string Name, bool Opens)? _sourceShown;
    private string _statesKey = "";

    internal override bool IsLive => true;

    internal AdminTvChannelPageLive(IAdminTvChannelPageHost host, AdminTvChannelPageController controller, AdminTvChannelPageExpected expected) : base(host, controller)
    {
        // Under the title there is more room than between the panels.
        Root.Children.Add(BackLink());
        _title = AdminSettingsUi.Title("");
        // A line of its height until the name is known.
        _title.Text = expected.Title ?? Text.T("channels.live.title");
        _title.TextReadingOrder = TextReadingOrder.DetectFromContent;
        Kit.Named(_title, "TvChannelPageName");
        var badge = Kit.Badge(Kit.Text(Text.T("channels.live.title"), 12), "secondary");
        var help = Kit.Text(Text.T("channels.live.help"), muted: true);
        help.LineHeight = 22.75;
        help.MaxWidth = 640;
        help.HorizontalAlignment = HorizontalAlignment.Left;
        var head = new Grid { Margin = new(0, 24, 0, 8), Children = { new StackPanel { Spacing = 8, Children = { badge, TitleOf(Cover.Over(_title, 28, 260)), help } } } };
        Root.Children.Add(AdminSettingsUi.ClearActivityButton(Kit.Named(head, "TvChannelPageHead")));
        foreach (var notice in Notices.Views)
        {
            notice.Margin = new(0, 24, 0, 0);
            Root.Children.Add(notice);
        }

        // --- Channel details
        _enabled = new("TvChannelPageEnabled", Text.T("channels.field.enabled"), controller.SetEnabled);
        _name = new("TvChannelPageNameInput", Text.T("channels.field.name"), AdminTvChannelDraft.NameLength, controller.SetName);
        AutomationProperties.SetIsRequiredForForm(_name.Box, true);
        _nameNote = new("TvChannelPageNameNote", controller.UseSourceName, Touch);
        _nameField = new(Text.T("channels.field.name"), Cover.Over(Touch.Add(_name.Box), 36), _name.Box, null, _nameNote);
        if (expected.NameNote is { } named) _nameNote.Hold(named);
        _kind = new("TvChannelPageKind", Text.T("channels.field.programKind"), controller.SetProgramKind, host.Redraw, Touch);
        _kindField = KindField(Cover.Over(PageUi.UpTo(224, _kind.Box), 36), _kind);
        _number = new("TvChannelPageNumberInput", Text.T("channels.field.number"), AdminTvChannelDraft.NumberLength, controller.SetNumber, number: true);
        _numberNote = new("TvChannelPageNumberNote", controller.UseSourceNumber, Touch);
        if (expected.NumberNote is { } numbered) _numberNote.Hold(numbered);
        _numberField = new(Text.T("channels.field.number"), Cover.Over(PageUi.UpTo(160, Touch.Add(_number.Box)), 36), _number.Box, null, _numberNote);
        foreach (var field in new[] { _nameField, _kindField, _numberField }) _identity.Add(field);
        var origin = new LogsWrapPanel
        {
            Spacing = 8, RowSpacing = 4, CenterItemsVertically = true, Children = { Kit.Text(Text.T("channels.live.source"), muted: true), _source, _states },
        };
        var guides = Kit.Text(Text.T("live.sources.guideSources"));
        // What the guide was matched by takes the room of a usual answer before it is known.
        _match.Text = Text.T("live.match.guideId");
        var chip = new Border { Child = _match, Padding = new(12, 8, 12, 8), CornerRadius = new(Kit.RadiusLg), BorderThickness = new(1), BorderBrush = Kit.Line };
        _matchPlace.Children.Add(chip);
        _matchPlace.Opacity = 0;
        _matchPlace.IsHitTestVisible = false;
        if (expected.Source is { } known) DrawSource(known.Id, known.Name, known.States);
        var guide = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12,
            Children = { Kit.Link(guides, "TvChannelPageGuides", host.CanOpen(GuidesHref) ? () => host.Open(GuidesHref) : null), _matchPlace },
        };
        foreach (var part in guide.Children.OfType<FrameworkElement>()) part.VerticalAlignment = VerticalAlignment.Center;
        var basics = Text.T("setup.basics");
        var details = Panels.Add(new StackPanel
        {
            Spacing = 16,
            Children = { AdminTvChannelPageHeading.Row(basics, Cover.Over(_enabled, 20, 88)), _identity, new AdminTvChannelPageEnds(Cover.Over(origin, 14, 180), guide, 12, 12) },
        }, "TvChannelPageDetails", basics);

        _collections = new(host, controller, Cover, expected.Collections);

        // --- Appearance
        _callsign = new("TvChannelPageCallsign", Text.T("channels.field.callsign"), AdminTvChannelDraft.CallsignLength, controller.SetCallsign);
        _callsignNote = Note("TvChannelPageCallsignNote", () => controller.CallsignNote, controller.SetCallsign);
        _callsignField = new(Text.T("channels.field.callsign"), PageUi.UpTo(160, Touch.Add(_callsign.Box)), _callsign.Box, null, _callsignNote);
        _colorNote = Note("TvChannelPageColorNote", () => controller.ColorNote, controller.SetColor);
        _colors = new(controller.SetColor, _colorNote);
        _logo = new(host, controller, Touch);
        var appearance = Text.T("channels.live.appearance");
        _appearance = new(appearance, "TvChannelPageAppearance",
            new StackPanel { Spacing = 20, Margin = new(0, 20, 0, 0), Children = { _callsignField, _colors, _logo } }, Cover);
        _appearance.Show("", refused: false);

        foreach (var panel in new[] { details, Panels.Add(_collections.Section.Root, "TvChannelPageCollectionsPanel", Text.T("builder.memberships.groupTitle")),
                     Panels.Add(_appearance.Root, "TvChannelPageAppearancePanel", appearance) })
        {
            panel.Margin = new(0, 24, 0, 0);
            Root.Children.Add(panel);
        }
        Fit(PageUi.Wide);
    }

    /// <summary>What the source says of a value. Its button puts the source's in the field.</summary>
    private AdminTvChannelPageNote Note(string id, Func<AdminTvSourceNote?> note, Action<string> set) =>
        new(id, () => { if (note()?.Value is { } value) set(value); }, Touch);

    private static void Say(AdminTvChannelPageNote view, AdminTvSourceNote? note, bool edits) => view.Show(note?.Note, note?.Action, edits);

    internal override void Draw()
    {
        var details = Controller.Details;
        var edits = Controller.CanEdit;
        Kit.SetText(_title, Controller.ShownName);
        Notices.Draw();
        _enabled.Show(details.Enabled, edits);
        _name.Show(details.Name, edits);
        Say(_nameNote, Controller.NameNote, edits);
        _nameField.Say(Controller.NameError);
        _kind.Show(Kinds, details.ProgramKind, edits);
        _kindField.Say(Controller.ProgramKindError);
        _number.Show(details.Number, edits);
        Say(_numberNote, Controller.NumberNote, edits);
        _numberField.Say(Controller.NumberError);
        if (Controller.SourceId is { } source) DrawSource(source, Controller.SourceName, Controller.LiveStates);
        DrawMatch();
        _collections.Draw();

        _appearance.Show("", Controller.AppearanceRefused);
        _callsign.Show(details.Callsign, edits);
        Say(_callsignNote, Controller.CallsignNote, edits);
        _callsignField.Say(Controller.CallsignError);
        _colors.Show(details.Color, Controller.ColorError, edits);
        Say(_colorNote, Controller.ColorNote, edits);
        _logo.Draw();
    }

    private static string SourceHref(string id) => "/admin/live/sources/" + Uri.EscapeDataString(id);

    // A button made for the cached row must follow the source returned by the channel read.
    private void OpenGuideSource()
    {
        if (Controller.GuideMatch == null || Controller.SourceId is not { Length: > 0 } id) return;
        var href = SourceHref(id);
        if (Host.CanOpen(href)) Host.Open(href);
    }

    private void DrawSource(string id, string called, IReadOnlyList<string> badges)
    {
        var href = SourceHref(id);
        var opens = id.Length > 0 && Host.CanOpen(href);
        if ((id, called, opens) != _sourceShown)
        {
            _sourceShown = (id, called, opens);
            var name = Kit.Text(called, wrap: false);
            name.TextReadingOrder = TextReadingOrder.DetectFromContent;
            Kit.SetTip(name, name.Text);
            _source.Children.Clear();
            _source.Children.Add(Kit.Link(name, "TvChannelPageSource", opens ? () => Host.Open(href) : null));
            if (!opens && _matchPlace.Children[0] is Button { Content: Border previous } button)
            {
                button.Content = null;
                _matchPlace.Children.Clear();
                _matchPlace.Children.Add(previous);
            }
            else if (opens && _matchPlace.Children[0] is Border chip)
            {
                _matchPlace.Children.Clear();
                var open = Kit.Bare(chip, "TvChannelPageGuideMatchOpen", _match.Text, OpenGuideSource);
                open.IsEnabled = false;
                _matchPlace.Children.Add(open);
            }
        }
        var states = string.Join('\n', badges);
        if (states == _statesKey) return;
        _statesKey = states;
        _states.Children.Clear();
        foreach (var state in badges)
        {
            var badge = Kit.Badge(Kit.Text(state, 12));
            badge.BorderBrush = Ui.Solid(Ui.Warning, .5);
            ((TextBlock)badge.Child).Foreground = Ui.Brush("WarningLabelBrush");
            _states.Children.Add(badge);
        }
    }

    private void DrawMatch()
    {
        var match = IsDrawn ? Controller.GuideMatch : null;
        if (match != null) AdminSettingsUi.UpdateLiveText(_match, match);
        if (_matchPlace.Children[0] is Button open)
        {
            open.IsEnabled = match != null;
            if (match != null) AutomationProperties.SetName(open, match);
        }
        _matchPlace.Opacity = match == null ? 0 : 1;
        _matchPlace.IsHitTestVisible = match != null;
    }

    internal override void Fit(double window)
    {
        base.Fit(window);
        var star = new GridLength(1, GridUnitType.Star);
        const double any = double.PositiveInfinity;
        if (window >= PageUi.Wide) _identity.SetColumns((star, 448), (new(224), any), (new(160), any));
        else if (window >= PageUi.Small) _identity.SetColumns((star, any), (new(224), any));
        else _identity.SetColumns(1);
        _collections.Section.Fit(window);
        _appearance.Fit(window);
        _colors.Fit(window);
        _logo.Fit(window);
    }

    protected override Control? Target(AdminTvChannelFocus where)
    {
        if (where == AdminTvChannelFocus.Name) return _name.Box;
        if (where == AdminTvChannelFocus.Number) return _number.Box;
        if (where != AdminTvChannelFocus.Logo) return null;
        _appearance.Open(true);
        return _logo.Choose;
    }
}
