using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using PageUi = SiloPlayer.Views.Admin.Tv.AdminTvChannelPageUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// A virtual channel, new or existing (WebUI <c>AdminTvChannelEditor.tsx</c>, <c>ChannelIdentityPanel.tsx</c>): its details, what it plays, its
/// collections, how the guide shows it, and its logo over the picture.
/// </summary>
internal sealed class AdminTvChannelPageVirtual : AdminTvChannelPageForm
{
    private readonly bool _isNew;
    // The head
    private readonly AdminTvChannelTile _tile;
    private readonly TextBlock _name = Kit.Text("", 24, wrap: false), _numberText = Kit.Text("", 12), _facts = Kit.Polite(Kit.Named(Kit.Text("", muted: true), "TvChannelPageFacts"));
    private readonly Border _number;
    private readonly Button _delete;
    // Channel details
    private readonly AdminTvChannelPageSwitch _enabled;
    private readonly TextBlock _enabledHelp = Kit.Text(Text.T("channels.field.enabledHelp"), 12, muted: true);
    private readonly AdminTvChannelPageInput _nameBox, _numberBox;
    private readonly AdminTvChannelPageField _nameField, _numberField;
    private readonly AdminTvChannelPageNote _numberNote;
    private readonly AdminTvChannelPageColumns _identity = new() { ColumnSpacing = 16, RowSpacing = 16 };
    // What it plays
    private readonly Border _schedule = new() { Visibility = Visibility.Collapsed };
    // Channel collections
    private readonly AdminTvChannelPageCollections _collections;
    // Appearance and guide
    private readonly AdminTvChannelPageSection _appearance;
    private readonly AdminTvChannelPageColumns _appearanceFields = new() { ColumnSpacing = 20, RowSpacing = 20, Margin = new(0, 20, 0, 0) };
    private readonly AdminTvChannelPageSelect _kind, _rating, _guideMin;
    private readonly AdminTvChannelPageInput _callsign, _seconds;
    private readonly AdminTvChannelPageField _kindField, _callsignField, _ratingField, _guideMinField;
    private readonly StackPanel _custom = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly AdminTvChannelPageColors _colors;
    private readonly AdminTvChannelPageLogo _logo;
    private readonly AdminTvChannelPageScreenLogo _screenLogo;
    private readonly IReadOnlyList<FrameworkElement> _later;
    // "Custom" stays chosen, though the number typed is one of the named ones.
    private bool _typesSeconds;
    private int _guideMinShown;

    internal override bool IsLive => false;
    internal AdminTvChannelPageScreenLogo ScreenLogo => _screenLogo;

    /// <param name="scheduled">A section between the panels will say what the channel plays. Until it is there, nothing is drawn where it moves it.</param>
    internal AdminTvChannelPageVirtual(IAdminTvChannelPageHost host, AdminTvChannelPageController controller, AdminTvChannelPageExpected expected, bool isNew, bool scheduled) : base(host, controller)
    {
        _isNew = isNew;
        Root.Spacing = 20;
        Root.Children.Add(BackLink());

        // --- The head
        _tile = new(44, 44, Kit.RadiusXl, 14, () => host.Logos) { VerticalAlignment = VerticalAlignment.Center };
        _name.FontWeight = FontWeights.SemiBold;
        _name.LineHeight = 32;
        _name.CharacterSpacing = -20;
        _name.TextReadingOrder = TextReadingOrder.DetectFromContent;
        _name.Text = expected.Title ?? Text.T("builder.newTitle");
        Kit.Named(_name, "TvChannelPageName");
        AutomationProperties.SetHeadingLevel(_name, AutomationHeadingLevel.Level1);
        PageUi.Tabular(_numberText);
        _number = Kit.Named(Kit.Badge(_numberText), "TvChannelPageNumberBadge");
        _numberText.Text = expected.Number ?? "";
        Kit.Show(_number, _numberText.Text.Length > 0);
        // As long as what is said of a channel that is built, so that it takes as many lines before it is known.
        var now = DateTimeOffset.Now;
        _facts.Text = isNew ? controller.Subtitle : expected.Facts ?? string.Join(Text.Separator, Text.T("channels.status.built", ("when", Text.DateAndTime(now))),
            Text.Counted("channels.status.matched", 100), Text.T("channels.status.horizon", ("when", Text.DateAndTime(now))));
        var line = new LogsWrapPanel { Spacing = 10, RowSpacing = 4, CenterItemsVertically = true, Children = { _name, _number } };
        var texts = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { TitleOf(Cover.Over(line, 24, 200)), Cover.Over(_facts, 14, 280) } };
        var start = new Grid { ColumnSpacing = 14 };
        start.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        start.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var tile = Cover.Over(_tile, 44, 44, Kit.RadiusXl);
        tile.VerticalAlignment = VerticalAlignment.Center;
        start.Children.Add(tile);
        Grid.SetColumn(texts, 1);
        start.Children.Add(texts);
        _delete = Touch.Add(PageUi.Action(Text.T("channels.delete"), "TvChannelPageDelete", "trash-2", height: 36));
        _delete.Click += (_, _) => controller.AskDelete();
        // Its place is kept from the start: the facts beside it are as wide before the channel is read as after.
        _delete.IsEnabled = false;
        _delete.Visibility = isNew ? Visibility.Collapsed : Visibility.Visible;
        Root.Children.Add(Kit.Named(new AdminTvChannelPageEnds(start, _delete, 16, 12, middle: false), "TvChannelPageHead"));
        foreach (var notice in Notices.Views) Root.Children.Add(notice);

        // --- Channel details
        _enabled = new("TvChannelPageEnabled", Text.T("channels.field.enabled"), controller.SetEnabled);
        AutomationProperties.SetHelpText(_enabled.Box, _enabledHelp.Text);
        Kit.Show(_enabledHelp, !expected.IsEnabled);
        _nameBox = new("TvChannelPageNameInput", Text.T("channels.field.name"), AdminTvChannelDraft.NameLength, controller.SetName);
        AutomationProperties.SetIsRequiredForForm(_nameBox.Box, true);
        _nameField = new(Text.T("channels.field.name"), Cover.Over(Touch.Add(_nameBox.Box), 36), _nameBox.Box);
        _numberBox = new("TvChannelPageNumberInput", Text.T("channels.field.number"), AdminTvChannelDraft.NumberLength, controller.SetNumber, number: true);
        _numberNote = new("TvChannelPageNumberNote", controller.UseFreeNumber, Touch);
        _numberField = new(Text.T("channels.field.number"), Cover.Over(Touch.Add(_numberBox.Box), 36), _numberBox.Box, null, _numberNote);
        _identity.Add(_nameField);
        _identity.Add(_numberField);
        var basics = Text.T("setup.basics");
        Root.Children.Add(Panels.Add(new StackPanel
        {
            Spacing = 16,
            Children = { new StackPanel { Spacing = 8, Children = { AdminTvChannelPageHeading.Row(basics, Cover.Over(_enabled, 20, 88)), _enabledHelp } }, _identity },
        }, "TvChannelPageDetails", basics));

        Root.Children.Add(_schedule);

        _collections = new(host, controller, Cover, expected.Collections);
        var memberships = Panels.Add(_collections.Section.Root, "TvChannelPageCollectionsPanel", Text.T("builder.memberships.groupTitle"));

        // --- Appearance and guide
        _kind = new("TvChannelPageKind", Text.T("channels.field.programKind"), controller.SetProgramKind, host.Redraw, Touch);
        _kindField = KindField(PageUi.UpTo(224, _kind.Box), _kind);
        _callsign = new("TvChannelPageCallsign", Text.T("channels.field.callsign"), AdminTvChannelDraft.CallsignLength, controller.SetCallsign);
        _callsignField = new(Text.T("channels.field.callsign"), PageUi.UpTo(224, Touch.Add(_callsign.Box)), _callsign.Box);
        _rating = new("TvChannelPageRating", Text.T("channels.field.rating"), controller.SetRating, host.Redraw, Touch);
        _ratingField = new(Text.T("channels.field.rating"), PageUi.UpTo(208, _rating.Box), _rating.Box, Text.T("builder.identity.ratingHelp"));
        _guideMin = new("TvChannelPageGuideMin", Text.T("channels.field.guideMin"), ChooseGuideMin, host.Redraw, Touch);
        _guideMin.Box.Width = 224;
        _seconds = new("TvChannelPageGuideMinSeconds", Text.T("channels.guideMin.seconds"), 4, controller.SetGuideMin, number: true);
        _seconds.Box.Width = 96;
        Touch.Add(_seconds.Box);
        _custom.Children.Add(_seconds.Box);
        _custom.Children.Add(Kit.Decorative(Kit.Text(Text.T("channels.guideMin.seconds"), muted: true)));
        _guideMinField = new(Text.T("channels.field.guideMin"), new LogsWrapPanel { Spacing = 8, RowSpacing = 8, CenterItemsVertically = true, Children = { _guideMin.Box, _custom } },
            _seconds.Box, Text.T("builder.identity.guideMinHelp"));
        _colors = new(controller.SetColor);
        _logo = new(host, controller, Touch);
        foreach (var field in new[] { _kindField, _callsignField, _ratingField, _guideMinField }) _appearanceFields.Add(field);
        _appearanceFields.Add(_colors, wide: true);
        _appearanceFields.Add(_logo, wide: true);
        var appearance = Text.T("setup.appearance");
        _appearance = new(appearance, "TvChannelPageAppearance", _appearanceFields, Cover);
        _appearance.Show(expected.Appearance ?? string.Join(Text.Separator, Text.T("builder.identity.kindAuto"), Text.T("builder.identity.ratingNone"), Text.T("builder.identity.noLogo"),
            Text.T("builder.identity.guideMinimum", ("duration", Text.Duration(300)))), refused: false);
        var shown = Panels.Add(_appearance.Root, "TvChannelPageAppearancePanel", appearance);

        _screenLogo = new(host, controller, Cover, Touch);
        var screen = Panels.Add(_screenLogo.Root, "TvChannelPageScreenLogoPanel", Text.T("channels.field.screenLogo"));
        _later = [memberships, shown, screen];
        foreach (var panel in _later)
        {
            Root.Children.Add(panel);
            Kit.Show(panel, !scheduled);
        }
        Fit(PageUi.Wide);
    }

    // --- The minimum guide duration ---------------------------------------------------------

    private const string Custom = "custom";
    private readonly IReadOnlyList<AdminTvChannelPageOption> _guideMins =
        [.. AdminTvChannelDraft.GuideMinChoices.Select(seconds => new AdminTvChannelPageOption(seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), AdminTvChannelDraft.GuideMinText(seconds))),
         new(Custom, Text.T("channels.guideMin.custom"))];

    private bool TypesSeconds => _typesSeconds || !AdminTvChannelDraft.IsNamedGuideMin(Controller.Details.GuideMin);

    private void ChooseGuideMin(string value)
    {
        _typesSeconds = value == Custom;
        if (!_typesSeconds) Controller.SetGuideMin(value);
        Host.Redraw();
    }

    // --- Drawing -----------------------------------------------------------------------------

    internal override void Draw()
    {
        var details = Controller.Details;
        var edits = Controller.CanEdit;
        DrawHead(details);
        Notices.Draw();

        _enabled.Show(details.Enabled, edits);
        // What it does is worth the room once it is off.
        Kit.Show(_enabledHelp, !details.Enabled);
        _nameBox.Show(details.Name, edits);
        _nameField.Say(Controller.NameError);
        _numberBox.Show(details.Number, edits);
        DrawNumberNote(details, edits);
        _numberField.Say(Controller.NumberError);

        DrawSchedule();
        foreach (var panel in _later) Kit.Show(panel, true);
        _collections.Draw();
        DrawAppearance(details, edits);
        _screenLogo.Draw();
    }

    private void DrawHead(AdminTvChannelDetails details)
    {
        var logo = Controller.LogoShown;
        Kit.SetText(_name, Controller.ShownName);
        Kit.SetTip(_name, Controller.ShownName);
        _tile.Show(Controller.ShownName, details.Color, logo.Url, logo.File);
        var number = Controller.ShownNumber;
        Kit.SetText(_numberText, number ?? "");
        PageUi.ShowPart(_number, number != null);
        AdminSettingsUi.UpdateLiveText(_facts, Controller.Subtitle);
        Kit.Show(_delete, Controller.OffersDelete);
        _delete.IsEnabled = Controller.CanDelete;
    }

    private void DrawNumberNote(AdminTvChannelDetails details, bool edits)
    {
        var free = Controller.FreeNumber;
        var use = free == null ? null : Text.T("builder.identity.useNumber", ("number", free));
        if (Controller.IsBadNumber) _numberNote.Show(null, null, edits);
        else if (Controller.NumberClash is { } other)
            _numberNote.Show(Text.T("builder.identity.numberClash", ("number", details.Number.Trim()), ("name", other)), use, edits, warns: true);
        else if (details.Number.Trim().Length == 0 && free != null) _numberNote.Show(Text.T("builder.identity.noNumber"), use, edits);
        else _numberNote.Show(null, null, edits);
    }

    private void DrawSchedule()
    {
        if (Controller.Schedule is not AdminTvChannelPageSchedule schedule)
        {
            _schedule.Child = null;
            Kit.Show(_schedule, false);
            return;
        }
        if (!ReferenceEquals(_schedule.Child, schedule.Section.Root)) _schedule.Child = schedule.Section.Root;
        Kit.Show(_schedule, true);
        var details = Controller.Details;
        schedule.ShowChannel(new(Controller.ShownName, details.Number.Trim(), details.Color.Length > 0 ? details.Color : null, Controller.LogoShown.Url, details.ProgramKind,
            AdminTvChannelDraft.ParseGuideMin(details.GuideMin) ?? 0));
    }

    private void DrawAppearance(AdminTvChannelDetails details, bool edits)
    {
        _appearance.Show(Controller.AppearanceSummary, Controller.AppearanceRefused);
        _kind.Show(Kinds, details.ProgramKind, edits);
        _kindField.Say(Controller.ProgramKindError);
        _callsign.Show(details.Callsign, edits);
        _callsignField.Say(Controller.CallsignError);
        var ratings = Controller.Ratings;
        List<AdminTvChannelPageOption> options = [new("", Text.T("builder.identity.ratingNone"))];
        void Group(IReadOnlyList<string> group, string key)
        {
            if (group.Count == 0) return;
            options.Add(new(null, Text.T(key)));
            options.AddRange(group.Select(rating => new AdminTvChannelPageOption(rating, rating)));
        }
        Group(ratings.Movie, "builder.identity.ratingMovies");
        Group(ratings.Tv, "builder.identity.ratingTv");
        Group(ratings.Other, "builder.identity.ratingOther");
        _rating.Show(options, details.Rating, edits);
        _ratingField.Say(Controller.RatingError);

        if (_guideMinShown != Controller.GuideMinShown)
        {
            // Back to what is saved: it shows by its name again when it has one.
            _guideMinShown = Controller.GuideMinShown;
            _typesSeconds = false;
        }
        var typed = TypesSeconds;
        _guideMin.Show(_guideMins, typed ? Custom : details.GuideMin.Trim(), edits);
        PageUi.ShowPart(_custom, typed);
        _seconds.Show(details.GuideMin, edits);
        _guideMinField.Say(Controller.GuideMinError);
        PageUi.SetRefused(_guideMin.Box, typed ? null : Controller.GuideMinError, Text.T("builder.identity.guideMinHelp"));
        _colors.Show(details.Color, Controller.ColorError, edits);
        _logo.Draw();
    }

    internal override void Fit(double window)
    {
        base.Fit(window);
        var small = window >= PageUi.Small;
        if (small) _identity.SetColumns((new(1, GridUnitType.Star), 448), (new(160), double.PositiveInfinity));
        else _identity.SetColumns(1);
        _appearanceFields.SetColumns(small ? 2 : 1);
        _collections.Section.Fit(window);
        _appearance.Fit(window);
        _colors.Fit(window);
        _logo.Fit(window);
        _screenLogo.Fit(window);
    }

    protected override Control? Target(AdminTvChannelFocus where)
    {
        switch (where)
        {
            case AdminTvChannelFocus.Name: return _nameBox.Box;
            case AdminTvChannelFocus.Number: return _numberBox.Box;
            case AdminTvChannelFocus.GuideMin:
                _appearance.Open(true);
                return TypesSeconds ? _seconds.Box : _guideMin.Box;
            case AdminTvChannelFocus.Logo:
                _appearance.Open(true);
                return _logo.Choose;
            case AdminTvChannelFocus.ScreenLogo: return _screenLogo.Choose;
            case AdminTvChannelFocus.Libraries:
                (Controller.Schedule as AdminTvChannelPageSchedule)?.Section.FocusLibraries();
                return null;
            default:
                (Controller.Schedule as AdminTvChannelPageSchedule)?.Section.FocusSources();
                return null;
        }
    }

    /// <summary>Where a new channel starts: at the one value its preset leaves to choose, else at its name.</summary>
    internal Control? Start() => _isNew && (Controller.Schedule as AdminTvChannelPageSchedule)?.Section.FocusStart() != true ? _nameBox.Box : null;
}
