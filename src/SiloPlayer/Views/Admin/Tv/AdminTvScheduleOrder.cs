using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Windows.System;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Section = SiloPlayer.Core.Services.Admin.AdminTvScheduleController;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// How a channel plays what it holds (WebUI <c>ChannelOrderField.tsx</c>): each way named for what the viewer gets, one under the other, with the chosen
/// one's own settings directly under it.
/// </summary>
internal sealed class AdminTvScheduleOrder
{
    private readonly Section _section;
    private readonly StackPanel _ways = new() { Spacing = 8, Margin = new(0, 16, 0, 0) };
    private readonly Dictionary<AdminTvOrderChoice, Way> _byChoice = [];
    private readonly Grid _turns = new() { ColumnSpacing = 20, RowSpacing = 16 };
    private readonly AdminTvScheduleField _balance, _perTurn, _start, _direction;
    private readonly Draw _drawShows, _drawAll;
    private readonly TextBlock _problem = AdminTvScheduleUi.Problem("TvScheduleOrderError"), _collectionProblem = AdminTvScheduleUi.Problem("TvScheduleCollectionOrderError");
    private readonly IReadOnlyList<(string, string)> _counts =
        [.. Enumerable.Range(1, AdminTvScheduleDraft.MaxEpisodesPerTurn).Select(count => (count.ToString(System.Globalization.CultureInfo.InvariantCulture), Text.Counted("builder.how.episodes", count)))];
    private IReadOnlyList<AdminTvScheduleField> _placed = [];
    private int _columns = 3, _placedColumns;
    private bool _writing;

    /// <summary>A way to play: its card, and its settings where it has some.</summary>
    private sealed record Way(StackPanel Root, AdminTvScheduleCard Card, StackPanel? Settings);

    internal StackPanel Root { get; } = new();

    internal AdminTvScheduleOrder(Section section, AdminTvScheduleTouch touch)
    {
        _section = section;
        _balance = new("TvScheduleBalance", Text.T("builder.how.balance"), touch, value => section.SetByLength(value == "length"));
        _perTurn = new("TvSchedulePerTurn", Text.T("builder.how.perTurn"), touch, value => section.SetEpisodesPerTurn(int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));
        _start = new("TvScheduleStart", Text.T("builder.how.start"), touch, value => section.SetStartsRandom(value == "random"));
        _direction = new("TvScheduleDirection", Text.T("builder.how.direction"), touch, value => section.SetNewestFirst(value == "newest"));
        (_drawShows, _drawAll) = (new("TvScheduleReshuffleShows", section, touch), new("TvScheduleReshuffle", section, touch));

        var help = Kit.Text(Text.T("builder.how.help"), 13, muted: true);
        help.Margin = new(0, 4, 0, 0);
        Root.Children.Add(AdminTvScheduleUi.Heading(Text.T("builder.how.title"), 16, AutomationHeadingLevel.Level2));
        Root.Children.Add(help);
        Root.Children.Add(_ways);
        // Groups of radios reach over a whole window: this one has a name of its own.
        var group = "TvScheduleOrder" + Guid.NewGuid().ToString("N");
        foreach (var choice in Enum.GetValues<AdminTvOrderChoice>())
        {
            var settings = choice switch
            {
                AdminTvOrderChoice.ShuffleShows => new StackPanel { Spacing = 16, Children = { _turns, _drawShows.Root } },
                AdminTvOrderChoice.Shuffle => new StackPanel { Children = { _drawAll.Root } },
                AdminTvOrderChoice.Date => new StackPanel { Children = { _direction } },
                _ => null,
            };
            var card = new AdminTvScheduleCard("TvScheduleOrder_" + choice, AdminTvOrderView.NameOf(choice), group);
            card.Checked += (_, _) => { if (!_writing) section.Choose(choice); };
            card.Click += (_, _) => card.Take(FocusState.Pointer);
            var root = new StackPanel { Spacing = 8, Children = { card } };
            if (choice == AdminTvOrderChoice.Collection) root.Children.Add(_collectionProblem);
            if (settings != null) root.Children.Add(settings);
            _byChoice[choice] = new(root, card, settings);
            _ways.Children.Add(root);
        }
        _ways.PreviewKeyDown += (_, args) =>
        {
            if (args.OriginalSource is not AdminTvScheduleCard at) return;
            var step = args.Key switch { VirtualKey.Down or VirtualKey.Right => 1, VirtualKey.Up or VirtualKey.Left => -1, _ => 0 };
            if (step == 0) return;
            args.Handled = true;
            var shown = _byChoice.Values.Where(way => way.Root.Visibility == Visibility.Visible).Select(way => way.Card).ToArray();
            var next = shown[(Array.IndexOf(shown, at) + step + shown.Length) % shown.Length];
            next.IsChecked = true;
            next.Take(FocusState.Keyboard);
        };
        _problem.Margin = new(0, 8, 0, 0);
        Root.Children.Add(_problem);
    }

    internal void Fit(double window)
    {
        _columns = window >= AdminTvScheduleUi.Medium ? 3 : 1;
        var padding = new Thickness(window >= AdminTvScheduleUi.Small ? 42 : 14, 8, 14, 12);
        foreach (var way in _byChoice.Values) if (way.Settings != null) way.Settings.Padding = padding;
        Place(_placed);
    }

    internal void Show()
    {
        var order = _section.Order;
        var rule = _section.Rule;
        _writing = true;
        try
        {
            foreach (var (choice, way) in _byChoice)
            {
                var chosen = choice == order.Chosen;
                Kit.Show(way.Root, order.Offered.Contains(choice));
                way.Card.Show(order.Help[choice], chosen);
                if (way.Settings != null) Kit.Show(way.Settings, chosen && order.HasSettings);
            }
        }
        finally { _writing = false; }
        if (order.AsksTurns)
        {
            _balance.Show([("equal", Text.T("builder.how.balanceEqual")), ("length", Text.T("builder.how.balanceLength"))], rule.ByLength ? "length" : "equal", order.BalanceHelp);
            _perTurn.Show(_counts, rule.EpisodesPerTurn.ToString(System.Globalization.CultureInfo.InvariantCulture), order.PerTurnHelp);
        }
        if (order.AsksStart) _start.Show([("first", Text.T("builder.how.startFirst")), ("random", Text.T("builder.how.startRandom"))], rule.StartsRandom ? "random" : "first", Text.T("builder.how.startHelp"));
        if (order.AsksDirection)
            _direction.Show([("oldest", Text.T("builder.order.oldestFirst")), ("newest", Text.T("builder.order.newestFirst"))], rule.Ordering == AdminTvScheduleDraft.NewestFirst ? "newest" : "oldest");
        Place([.. (order.AsksTurns ? new[] { _balance, _perTurn } : []), .. (order.AsksStart ? new[] { _start } : [])]);
        (order.Chosen == AdminTvOrderChoice.ShuffleShows ? _drawShows : _drawAll).Show(order);
        var atCard = order.Chosen == AdminTvOrderChoice.Collection;
        AdminTvScheduleUi.Say(_collectionProblem, atCard ? order.Refusal : null);
        AdminTvScheduleUi.Say(_problem, atCard ? null : order.Refusal);
    }

    /// <summary>Puts the fields that are asked beside each other, or one under the other.</summary>
    private void Place(IReadOnlyList<AdminTvScheduleField> fields)
    {
        if (_placedColumns == _columns && _placed.SequenceEqual(fields)) return;
        (_placed, _placedColumns) = (fields, _columns);
        AdminTvScheduleUi.Arrange(_turns.Children, [.. fields]);
        while (_turns.ColumnDefinitions.Count < _columns) _turns.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        while (_turns.ColumnDefinitions.Count > _columns) _turns.ColumnDefinitions.RemoveAt(0);
        var rows = (fields.Count + _columns - 1) / _columns;
        while (_turns.RowDefinitions.Count < rows) _turns.RowDefinitions.Add(new() { Height = GridLength.Auto });
        while (_turns.RowDefinitions.Count > rows) _turns.RowDefinitions.RemoveAt(0);
        for (var at = 0; at < fields.Count; at++)
        {
            Grid.SetRow(fields[at], at / _columns);
            Grid.SetColumn(fields[at], at % _columns);
        }
        Kit.Show(_turns, fields.Count > 0);
    }

    /// <summary>The button that draws another order, and what is so of the order now.</summary>
    private sealed class Draw
    {
        private readonly Button _button;
        private readonly TextBlock _label = new() { FontSize = 14, Foreground = Kit.Ink, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _status = Kit.Polite(Kit.Text("", 12, muted: true));

        internal LogsWrapPanel Root { get; } = new() { Spacing = 12, RowSpacing = 6, CenterItemsVertically = true };

        internal Draw(string id, Section section, AdminTvScheduleTouch touch)
        {
            _button = touch.Add(Kit.Action("", id));
            _button.Padding = new(10, 0, 10, 0);
            _button.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Kit.Icon("shuffle", 14), _label } };
            _button.Click += (_, _) => section.Reshuffle();
            Root.Children.Add(_button);
            Root.Children.Add(_status);
        }

        internal void Show(AdminTvOrderView order)
        {
            Kit.Show(Root, order.Reshuffle != null);
            if (order.Reshuffle is not { } label) return;
            Kit.SetText(_label, label);
            if (AutomationProperties.GetName(_button) != label) AutomationProperties.SetName(_button, label);
            AdminSettingsUi.UpdateLiveText(_status, order.ReshuffleStatus);
            if (AutomationProperties.GetHelpText(_button) != order.ReshuffleStatus) AutomationProperties.SetHelpText(_button, order.ReshuffleStatus);
        }
    }
}
