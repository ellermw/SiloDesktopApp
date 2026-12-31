using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Section = SiloPlayer.Core.Services.Admin.AdminTvScheduleController;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The rules of a channel (WebUI <c>RuleBuilder</c> with a channel's words): a sentence with the kind of titles and the libraries, "Play movies and shows
/// from all video libraries that match all of these:", and the rule lines under it.
/// </summary>
internal sealed class AdminTvScheduleRules
{
    private const string All = "all", Separator = "rule", Retry = "retry", Unavailable = "unavailable";
    private static readonly (string Value, string Key, string English)[] Scopes =
        [("video", "scopeVideo", "movies and shows"), ("movie", "scopeMovie", "movies"), ("series", "scopeSeries", "shows")];

    private readonly Section _section;
    private readonly TextBlock _help = Kit.Text("", 13, muted: true);
    private readonly AdminTvSelect _scope, _match;
    private readonly AdminTvScheduleMenu _libraries;
    private readonly Grid _libraryNotice;
    private readonly AdminTvReservedText _libraryNoticeText;
    private readonly LogsWrapPanel _what = Line(), _that = Line();
    // The words before, between and after the controls.
    private readonly TextBlock[] _words = [Word(), Word(), Word(), Word(), Word()];
    private readonly QueryRulesEditor _editor;
    private readonly TextBlock _unfinished = Kit.Polite(Kit.Named(Kit.Text("", 12, muted: true), "TvScheduleUnfinished"));
    private readonly TextBlock _problem = AdminTvScheduleUi.Problem("TvScheduleRulesError");
    private int _loaded = -1;

    internal StackPanel Root { get; } = new() { Spacing = 12 };

    internal AdminTvScheduleRules(Section section, AdminTvScheduleApi api, MonitorAuthorityLease owner, AdminTvScheduleTouch touch)
    {
        _section = section;
        // A missing selection replaces the normal rules hint in place. Both states
        // are measured together so a late library read cannot move the controls.
        Kit.Named(_help, "TvScheduleRulesHelp");
        var warning = Kit.Polite(Kit.Named(Kit.Text("", 13), "TvScheduleUnavailableLibraries"));
        warning.Foreground = AdminMonitorUi.Brush("WarningLabelBrush");
        _libraryNoticeText = new(warning);
        _libraryNoticeText.Reserve([Text.T("builder.plays.librariesGone"), Text.T("builder.plays.someLibrariesGone")]);
        var mark = Kit.Icon("triangle-alert", 16, warning.Foreground);
        mark.VerticalAlignment = VerticalAlignment.Top;
        mark.Margin = new(0, 2, 0, 0);
        _libraryNoticeText.Margin = new(24, 0, 0, 0);
        mark.HorizontalAlignment = HorizontalAlignment.Left;
        _libraryNotice = new Grid { IsHitTestVisible = false, Children = { mark, _libraryNoticeText } };
        var hint = new Grid { Children = { _help, _libraryNotice } };
        Root.Children.Add(new StackPanel { Spacing = 2, Children = { AdminTvScheduleUi.Heading(Text.T("builder.what.filters"), 14, AutomationHeadingLevel.Level3), hint } });

        _scope = Inline("TvScheduleScope", Rules("kindOfTitles", "Kind of titles"), touch);
        _scope.Chosen += value => Change(query => query.MediaScope = value);
        _libraries = new("TvScheduleLibraries", 36, medium: true, 260, FlyoutPlacementMode.BottomEdgeAlignedLeft, PressLibrary);
        touch.Add(_libraries.Button);
        _libraries.Button.MaxWidth = 260;
        _libraries.Opening += ShowLibraries;
        _match = Inline("TvScheduleRulesMatch", Rules("howRulesCombine", "How the rules combine"), touch);
        _match.Chosen += value => Change(query => { if (query.Groups.Count > 0) query.Groups[0].Match = value; });
        foreach (var part in new FrameworkElement[] { _words[0], _scope.Box, _words[1], _libraries.Button, _words[2] }) _what.Children.Add(part);
        foreach (var part in new FrameworkElement[] { _words[3], _match.Box, _words[4] }) _that.Children.Add(part);
        Root.Children.Add(Kit.Named(new StackPanel { Spacing = 8, Children = { _what, _that } }, "TvScheduleSentence", Text.T("rule.whatChannelPlays")));

        _editor = Kit.Named(new QueryRulesEditor
        {
            ChannelPresentation = true, EmptyText = Text.T("builder.what.noFilters"), AllowPersonalizedFilters = false, AllowPersonalizedSorts = false, ShownRatingSources = new HashSet<string>(),
            // The values the titles in the rule's own libraries and of its kind have, as the rule is when they are asked for.
            CapabilitiesLoader = ct => api.RuleCapabilitiesAsync(owner, ct),
            PeopleSearch = (_, typed, ct) => api.PeopleAsync(owner, typed, ct),
            FacetSearch = (field, typed, ct) => api.FacetValuesAsync(owner, field, typed, _section.Rule.Filter.LibraryIds, _section.Rule.Scope, ct),
            LanguageLoader = (field, ct) => api.LanguagesAsync(owner, field, _section.Rule.Filter.LibraryIds, _section.Rule.Scope, ct),
        }, "TvScheduleRules");
        _editor.Changed += () => _section.SetFilter(_editor.Query);
        Root.Children.Add(_editor);
        Root.Children.Add(_unfinished);
        Root.Children.Add(_problem);
    }

    private static string Rules(string key, string english) => AppStrings.Get("web.home.addRow.rules." + key, null, english);
    private static LogsWrapPanel Line() => new() { Spacing = 8, RowSpacing = 8, CenterItemsVertically = true };
    private static TextBlock Word() => Kit.Text("", 15, wrap: false);

    private static AdminTvSelect Inline(string id, string name, AdminTvScheduleTouch touch)
    {
        var select = new AdminTvSelect(id, name, double.NaN);
        AdminSettingsUi.UseInputEdge(touch.Add(select.Box));
        select.Box.MinWidth = 0;
        select.Box.FontWeight = FontWeights.Medium;
        return select;
    }

    internal bool FocusLibraries() => _libraries.Button.Focus(FocusState.Keyboard);
    internal bool FocusRule() => _editor.FocusFirstValue();
    internal void Close() => _libraries.Close();

    /// <summary>The sentence and the lines change one query: the editor's.</summary>
    private void Change(Action<Core.Models.Collections.QueryDefinition> change)
    {
        change(_editor.Query);
        _section.SetFilter(_editor.Query);
    }

    internal void Draw()
    {
        var filter = _section.Rule.Filter;
        if (_loaded != _section.FilterRevision)
        {
            _loaded = _section.FilterRevision;
            _editor.SetChannelScope(_section.Rule.Scope);
            _editor.Load(_section.CopyFilter());
        }
        _editor.SetChannelScope(_section.Rule.Scope);
        DrawSentence();
        _scope.Set([.. Scopes.Select(scope => (scope.Value, Rules(scope.Key, scope.English)))], _section.Rule.Scope);
        if (filter.Groups.Count > 0) _match.Set([("all", Rules("matchAll", "all")), ("any", Rules("matchAny", "any"))], filter.Groups[0].Match == "any" ? "any" : "all");
        var libraries = Summary(filter.LibraryIds);
        var gone = _section.GoneLibraries.Count;
        Kit.SetText(_help, gone == 0 ? _section.RulesHelp : "");
        _libraryNoticeText.Say(gone == 0 ? "" : Text.T(_section.AllLibrariesGone ? "builder.plays.librariesGone" : "builder.plays.someLibrariesGone"));
        Kit.Show(_libraryNotice, filter.LibraryIds.Count > 0);
        _libraryNotice.Opacity = gone == 0 ? 0 : 1;
        // The inline sentence keeps its wrap points while the selected IDs acquire names.
        _libraries.Button.Width = filter.LibraryIds.Count > 0 ? 220 : double.NaN;
        _libraries.Show(libraries, AppStrings.Get("web.home.addRow.libraries", null, "Libraries") + ": " + libraries);
        if (_libraries.IsOpen) ShowLibraries();
        AdminTvScheduleUi.Say(_unfinished, _section.UnfinishedNote);
        AdminTvScheduleUi.Say(_problem, _section.RulesRefusal);
    }

    private void DrawSentence()
    {
        var (said, place, more) = (new string[_words.Length], 0, false);
        foreach (var part in _section.Sentence)
            switch (part.Place)
            {
                case AdminTvSentencePlace.Words: said[place] = string.IsNullOrEmpty(said[place]) ? part.Text : said[place] + " " + part.Text; break;
                case AdminTvSentencePlace.Scope: place = 1; break;
                case AdminTvSentencePlace.Libraries: place = 2; break;
                case AdminTvSentencePlace.LineBreak: (place, more) = (3, true); break;
                default: place = 4; break;
            }
        for (var at = 0; at < _words.Length; at++)
        {
            Kit.SetText(_words[at], said[at] ?? "");
            Kit.Show(_words[at], !string.IsNullOrEmpty(said[at]));
        }
        Kit.Show(_that, more);
    }

    // --- The libraries ----------------------------------------------------------------------------------------------

    /// <summary>What the button says (WebUI <c>LibraryMultiSelect</c>): the first names, and how many more.</summary>
    private string Summary(IReadOnlyList<int> chosen)
    {
        if (chosen.Count == 0) return Text.T("builder.plays.allLibraries");
        var libraries = _section.Libraries;
        var names = chosen.Select(id => libraries.FirstOrDefault(library => library.Id == id)?.Name).Where(name => !string.IsNullOrEmpty(name)).ToArray();
        static string Say(string key, string english, params (string Name, object? Value)[] values) => AppStrings.Get(key, values.ToDictionary(value => value.Name, value => value.Value), english);
        if (_section.AllLibrariesGone) return UnavailableLabel(chosen.Count);
        if (names.Length == 0)
            return Say("web.profiles.libraries.count", chosen.Count == 1 ? "1 library" : chosen.Count + " libraries", ("count", chosen.Count), ("count_text", Text.Plain(chosen.Count)));
        if (chosen.Count == 1) return names[0]!;
        // One without a name, gone or not read yet, still counts.
        if (chosen.Count == 2 && names.Length == 2) return Say("web.profiles.librarySelect.pair", names[0] + ", " + names[1], ("first", names[0]), ("second", names[1]));
        var more = chosen.Count - 1;
        return Say("web.profiles.librarySelect.more", $"{names[0]} +{more} more", ("count", more), ("count_text", Text.Plain(more)), ("name", names[0]));
    }

    private static string UnavailableLabel(int count)
    {
        var formatted = Text.Plain(count);
        return AppStrings.Get("web.profiles.librarySelect.unavailable", new Dictionary<string, object?> { ["count"] = count, ["count_text"] = formatted },
            formatted + (count == 1 ? " unavailable library" : " unavailable libraries"));
    }

    private void ShowLibraries()
    {
        var chosen = _section.Rule.Filter.LibraryIds;
        var all = Text.T("builder.plays.allLibraries");
        List<AdminTvScheduleMenuRow> rows = [new(All, char.ToUpper(all[0], AppStrings.FormatCulture) + all[1..], IsEnabled: chosen.Count > 0), new(Separator, "")];
        if (_section.LibrariesLoading) rows.Add(new("loading", Text.T("common.loading"), IsEnabled: false));
        else if (_section.LibrariesFailed)
        {
            rows.Add(new("failed", Text.T("libraries.loadFailed"), IsEnabled: false));
            rows.Add(new(Retry, Text.T("common.retry")));
        }
        if (_section.GoneLibraries.Count is > 0 and var gone)
        {
            rows.Add(new(Unavailable, UnavailableLabel(gone), true,
                Help: AppStrings.Get("web.profiles.librarySelect.unavailableHelp", null, "Deleted or hidden")));
            rows.Add(new("after-unavailable", ""));
        }
        foreach (var library in _section.Libraries)
        {
            var id = library.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            rows.Add(new(id, library.Name, chosen.Contains(library.Id)));
        }
        _libraries.SetRows(rows);
    }

    private void PressLibrary(string key, bool ticked)
    {
        if (key == Retry) { _ = _section.RetryLibrariesAsync(); return; }
        Change(query =>
        {
            if (key == All) { query.LibraryIds = []; return; }
            if (key == Unavailable)
            {
                query.LibraryIds = [.. query.LibraryIds.Except(_section.GoneLibraries)];
                return;
            }
            var id = int.Parse(key, System.Globalization.CultureInfo.InvariantCulture);
            query.LibraryIds = [.. query.LibraryIds.Where(other => other != id)];
            if (ticked) query.LibraryIds.Add(id);
        });
        ShowLibraries();
    }
}

/// <summary>Which episodes of the channel's shows play (WebUI <c>ChannelEpisodesField.tsx</c>). Closed, it says what is chosen.</summary>
internal sealed class AdminTvScheduleEpisodes
{
    private readonly Section _section;
    private readonly AdminTvScheduleDisclosure _head;
    private readonly AdminTvScheduleSwitch _specials;
    private readonly AdminTvScheduleInput _only;
    private readonly TextBlock _problem = AdminTvScheduleUi.Problem("TvScheduleEpisodesError");

    internal StackPanel Root { get; } = new();

    internal AdminTvScheduleEpisodes(Section section, AdminTvScheduleTouch touch)
    {
        _section = section;
        _specials = new("TvScheduleSpecials", Text.T("builder.episodes.specials"), section.SetSpecials);
        var label = Text.T("builder.episodes.only");
        _only = new("TvScheduleMentions", label, Text.T("builder.episodes.onlyExample"), 400, section.SetMentions);
        touch.Add(_only.Box);
        var help = Text.T("builder.episodes.onlyHelp");
        AutomationProperties.SetHelpText(_only.Box, help);
        var body = new StackPanel
        {
            Spacing = 16, Margin = new(0, 12, 0, 0),
            Children =
            {
                _specials,
                new StackPanel { Spacing = 6, Children = { AdminTvScheduleUi.Label(label), AdminTvScheduleUi.UpTo(448, _only.Box), Kit.Text(help, 12, muted: true) } },
                _problem,
            },
        };
        _head = new("TvScheduleEpisodes", Text.T("builder.episodes.title"), body);
        Root.Children.Add(_head);
        Root.Children.Add(body);
    }

    internal void Fit(double window) => _head.Fit(window);

    internal void Draw()
    {
        var refusal = _section.EpisodesRefusal;
        _specials.Show(!_section.Rule.SkipsSpecials);
        _only.Show(_section.Rule.Mentions);
        AdminTvScheduleUi.Say(_problem, refusal);
        _head.Show(_section.EpisodesSummary, refusal != null);
    }
}
