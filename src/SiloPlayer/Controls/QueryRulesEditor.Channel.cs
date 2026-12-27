using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Controls;

public sealed partial class QueryRulesEditor
{
    private bool _channel;
    // The line just added, whose value takes focus.
    private QueryRule? _fresh;

    /// <summary>
    /// The rule list of a virtual channel (WebUI <c>RuleBuilder</c> with a channel's words): the lines and nothing else. The sentence over them, with the
    /// kind of titles, the libraries and how the rules combine, belongs to whoever shows the list; order and limit are no matter of a channel's.
    /// </summary>
    public bool ChannelPresentation
    {
        get => _channel;
        // Its lines have the size of the collection's.
        set => _channel = CollectionPresentation = value;
    }

    /// <summary>What the list says while it has no rule.</summary>
    public string EmptyText { get; set; } = "";

    /// <summary>The kind of titles is another: other fields are offered. The lines stay as they are.</summary>
    public void SetChannelScope(string scope)
    {
        if (_mediaScope == scope) return;
        _mediaScope = scope;
        _refreshingChoices = true;
        try { foreach (var (choice, field) in _fieldChoices) PopulateFieldChoice(choice, field); }
        finally { _refreshingChoices = false; }
    }

    /// <summary>Puts focus on the value of the first rule. False when there is none.</summary>
    public bool FocusFirstValue() => Query.Groups.Count > 0 && Query.Groups[0].Rules.Count > 0 && FocusValueOf(Query.Groups[0].Rules[0]);

    private readonly Dictionary<QueryRule, FrameworkElement> _lines = [];
    private readonly List<ComboBox> _channelJoins = [];
    private string? _singleGroupMatch;

    private void BuildChannelPresentation()
    {
        _channelJoins.Clear();
        _body.Spacing = 0;
        _lines.Clear();
        // A group goes with its last rule.
        Query.Groups.RemoveAll(group => group.Rules.Count == 0);
        if (Query.Groups.Count < 2 && _singleGroupMatch != null)
        {
            Query.Match = _singleGroupMatch;
            _singleGroupMatch = null;
        }
        var list = new StackPanel { Spacing = 10 };
        if (Query.Groups.Count == 0)
        {
            list.Children.Add(new TextBlock
            {
                Text = EmptyText, FontSize = 14, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, TextWrapping = TextWrapping.Wrap,
                Foreground = CollectionBrush("SecondaryTextBrush"),
            });
            list.Children.Add(AddRuleButton(() =>
            {
                var group = new QueryGroup();
                Query.Groups.Add(group);
                return group;
            }));
        }
        for (var index = 0; index < Query.Groups.Count; index++)
        {
            var group = Query.Groups[index];
            var body = new StackPanel { Spacing = 8 };
            if (index > 0) body.Children.Add(JoinLine(group, index));
            for (var at = 0; at < group.Rules.Count; at++)
            {
                var rule = group.Rules[at];
                var line = _lines[rule] = BuildRule(group, rule);
                DressSelects(line);
                line.Loaded += (_, _) =>
                {
                    Dress(line);
                    // It can take focus now that it is laid out, and not before.
                    if (!ReferenceEquals(rule, _fresh)) return;
                    _fresh = null;
                    FocusValueOf(rule);
                };
                body.Children.Add(line);
            }
            var actions = new WrapPanel { HorizontalSpacing = 4, VerticalSpacing = 4, Children = { AddRuleButton(() => group) } };
            if (index == Query.Groups.Count - 1) actions.Children.Add(AddGroupButton());
            body.Children.Add(actions);
            list.Children.Add(body);
        }
        var panel = new Border { Child = list, Padding = new(ChannelPadding), BorderBrush = CollectionBrush("BorderBrush"), BorderThickness = new(1), CornerRadius = new(20) };
        panel.SizeChanged += (_, _) => panel.Padding = new(ChannelPadding);
        Children.Add(panel);
    }

    /// <summary>The selects of a line take that look before they are drawn: what they are drawn with once is not asked for again.</summary>
    private static void DressSelects(UIElement part)
    {
        if (part is ComboBox select) AdminSettingsUi.UseInputEdge(select);
        else if (part is Panel panel) foreach (var child in panel.Children) DressSelects(child);
    }

    /// <summary>
    /// Gives the boxes of a line the look of the inputs around it: their ground, edge and corners, and their letters in the middle. A box that searches has its
    /// own box inside, which is there once the line is.
    /// </summary>
    private static void Dress(DependencyObject at)
    {
        switch (at)
        {
            case AutoSuggestBox or CalendarDatePicker: ((Control)at).CornerRadius = new(10); break;
            case TextBox box:
                box.Background = CollectionBrush("AppBackgroundBrush");
                (box.Padding, box.CornerRadius, box.BorderThickness) = (new(12, 7, 12, 4), new(10), new(1));
                AdminSettingsUi.UseInputEdge(box);
                return;
            case ComboBox: return;
        }
        for (var child = 0; child < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(at); child++) Dress(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(at, child));
    }

    private double ChannelPadding => (XamlRoot?.Size.Width ?? 1280) < 640 ? 12 : 16;

    /// <summary>A group's own line over its rules: how the groups join, and how its rules combine.</summary>
    private Border JoinLine(QueryGroup group, int index)
    {
        var number = CollectionText.Number(index + 1);
        TextBlock Word(string text) => new() { Text = text, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        var join = new ComboBox { MinWidth = 0, MinHeight = 0, Height = 36, FontSize = 14 };
        var options = new[] { new Option(CollectionText.Get("web.home.addRow.rules.joinAnd", "and"), "all"), new Option(CollectionText.Get("web.home.addRow.rules.joinOr", "or"), "any") };
        join.ItemsSource = options;
        join.SelectedItem = options.FirstOrDefault(option => option.Value == Query.Match) ?? options[0];
        _channelJoins.Add(join);
        AutomationProperties.SetAutomationId(join, "ChannelRuleJoin" + index);
        AutomationProperties.SetName(join, CollectionText.Get("web.home.addRow.rules.howGroupsCombine", "How the groups combine"));
        join.SelectionChanged += (_, _) =>
        {
            if (join.SelectedIndex < 0 || Selected(join) == Query.Match) return;
            Query.Match = Selected(join);
            foreach (var other in _channelJoins)
                if (other != join) other.SelectedIndex = join.SelectedIndex;
            if (_addGroupLabel != null) _addGroupLabel.Text = AddGroupText;
            Changed?.Invoke();
        };
        var match = CollectionMatchChoice(group.Match, CollectionText.Get("web.home.addRow.rules.groupMatchLabel", $"How group {index + 1}'s rules combine", ("number", number)));
        (match.Height, match.FontSize) = (36, 14);
        match.SelectionChanged += (_, _) => { group.Match = Selected(match); Changed?.Invoke(); };
        var remove = RemoveButton(CollectionText.Get("web.home.addRow.rules.removeGroup", $"Remove group {index + 1}", ("number", number)));
        AutomationProperties.SetAutomationId(remove, "ChannelRuleRemoveGroup" + index);
        remove.Click += (_, _) => { Query.Groups.Remove(group); Rebuild(); Changed?.Invoke(); };
        remove.VerticalAlignment = VerticalAlignment.Top;
        remove.Margin = new(0, 4, 0, 0);
        AdminSettingsUi.UseInputEdge(join);
        AdminSettingsUi.UseInputEdge(match);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8, Children = { join, Word("titles that match"), match, Word("of these:") } });
        Grid.SetColumn(remove, 1);
        row.Children.Add(remove);
        return new Border { BorderThickness = new(0, 1, 0, 0), BorderBrush = CollectionBrush("BorderBrush"), Padding = new(0, 12, 0, 0), Child = row };
    }

    private Button AddRuleButton(Func<QueryGroup> group)
    {
        var add = CollectionAddButton(CollectionText.Get("web.home.addRow.rules.addRule", "Add rule"));
        AutomationProperties.SetAutomationId(add, "ChannelRuleAdd");
        add.Click += (_, _) => AddTo(group());
        return add;
    }

    private TextBlock? _addGroupLabel;

    /// <summary>It says how the new group will join.</summary>
    private string AddGroupText => Query.Groups.Count > 1 && Query.Match != "any" ? CollectionText.Get("web.home.addRow.rules.addAndGroup", "Add an “and” group")
        : CollectionText.Get("web.home.addRow.rules.addOrGroup", "Add an “or” group");

    private Button AddGroupButton()
    {
        var add = CollectionAddButton(AddGroupText);
        _addGroupLabel = (TextBlock)((StackPanel)add.Content).Children[1];
        AutomationProperties.SetAutomationId(add, "ChannelRuleAddGroup");
        add.Click += (_, _) =>
        {
            // With one group, how groups join changes nothing yet, so the new one joins with "or".
            if (Query.Groups.Count == 1)
            {
                _singleGroupMatch = Query.Match;
                Query.Match = "any";
            }
            var group = new QueryGroup();
            Query.Groups.Add(group);
            AddTo(group);
        };
        return add;
    }

    private void AddTo(QueryGroup group)
    {
        group.Rules.Add(_fresh = new() { Field = "genre", Op = "is", Value = "" });
        Rebuild();
        Changed?.Invoke();
    }

    private bool FocusValueOf(QueryRule rule)
    {
        // The field, the condition, the button that removes the line, and last the value.
        if (!_lines.TryGetValue(rule, out var line) || line is not StackPanel { Children.Count: > 0 } body || body.Children[0] is not Grid { Children.Count: 4 } parts) return false;
        var value = parts.Children[3];
        var control = value as Control ?? Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(value) as Control;
        return control?.Focus(FocusState.Programmatic) == true;
    }
}
