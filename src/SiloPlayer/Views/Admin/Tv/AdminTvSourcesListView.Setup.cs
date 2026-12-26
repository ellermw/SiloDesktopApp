using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>What is left to do before live channels play (WebUI <c>LiveSetupSteps.tsx</c>).</summary>
internal sealed partial class AdminTvSourcesListView
{
    /// <summary>From this window width two steps stand beside each other.</summary>
    private const double TwoStepsFrom = 1024;

    private readonly StackPanel _setupBody = new() { Spacing = 16 };
    private Border _setup = null!;
    private string? _setupKey;
    private bool _twoSteps = true;

    private void BuildSetup() => _setup = Kit.Named(Kit.Panel(_setupBody, Kit.Radius2Xl, 20), "TvSourcesSetup", Text.T("live.steps.title"));

    private void FitSetup(double window)
    {
        _setup.Padding = new(AdminTvSourcesCard.Gutter(window));
        if (window >= TwoStepsFrom == _twoSteps) return;
        _twoSteps = !_twoSteps;
        if (_drawn && _controller.Tab == AdminTvSourcesTab.Channels) DrawSetup();
    }

    private void DrawSetup()
    {
        var steps = _controller.SetupSteps;
        Kit.Show(_setup, steps != null);
        if (steps == null) return;
        var key = _twoSteps + "\n" + string.Join('\n', steps);
        if (key == _setupKey) return;
        _setupKey = key;
        _setupBody.Children.Clear();

        var title = Kit.Text(Text.T("live.steps.title"), 16);
        title.LineHeight = 24;
        title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        // What is done takes a line; what is left says how.
        var head = new LogsWrapPanel { Spacing = 20, RowSpacing = 8, CenterItemsVertically = true };
        head.Children.Add(title);
        foreach (var step in steps.Where(step => step.Done))
        {
            var done = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Kit.Decorative(Kit.Icon("check", 16, Ui.Brush("SuccessBrush"))), Kit.Text(step.Title, muted: true, wrap: false) } };
            AutomationProperties.SetName(done, step.Title + " " + Text.T("live.steps.done"));
            head.Children.Add(done);
        }
        _setupBody.Children.Add(head);

        var left = steps.Where(step => !step.Done).ToArray();
        var columns = _twoSteps && left.Length > 1 ? 2 : 1;
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 16 };
        for (var at = 0; at < columns; at++) grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        for (var at = 0; at < left.Length; at++)
        {
            if (at % columns == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var step = Step(left[at]);
            Grid.SetRow(step, at / columns);
            Grid.SetColumn(step, at % columns);
            grid.Children.Add(step);
        }
        _setupBody.Children.Add(grid);
    }

    private Grid Step(AdminTvSetupStep step)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var number = Kit.Text(Text.Digits(step.Number));
        number.FontWeight = FontWeights.SemiBold;
        number.HorizontalAlignment = HorizontalAlignment.Center;
        row.Children.Add(Kit.Decorative(new Border { Child = number, Width = 28, Height = 28, CornerRadius = new(14), Background = Ui.Brush("MutedBrush"), VerticalAlignment = VerticalAlignment.Top }));
        var title = Kit.Text(step.Title, medium: true);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
        var words = new StackPanel { Spacing = 6, Children = { title, Kit.Text(step.Body, muted: true) } };
        if (Action(step) is { } action) words.Children.Add(action);
        Grid.SetColumn(words, 1);
        row.Children.Add(words);
        return row;
    }

    private FrameworkElement? Action(AdminTvSetupStep step)
    {
        switch (step.Action)
        {
            case AdminTvSetupAction.AddSource: return Start("live.sources.add", "TvSourcesSetupAdd", AdminTvNewSourceKind.Tuner);
            case AdminTvSetupAction.AddGuide: return Start("live.sources.addGuide", "TvSourcesSetupAddGuide", AdminTvNewSourceKind.Guide);
            case AdminTvSetupAction.OpenSource or AdminTvSetupAction.OpenSettings:
            {
                var href = step.Action == AdminTvSetupAction.OpenSettings ? AdminTvSourcesLinks.Settings : AdminTvSourcesLinks.Source(step.SourceId ?? "");
                // Words that say to open a page are left out while there is no such page.
                return Host.Opener(href) is { } open ? Kit.Link(Kit.Text(step.Label ?? ""), "TvSourcesSetupOpen" + Text.Digits(step.Number), open) : null;
            }
            default: return null;
        }

        Button Start(string key, string id, AdminTvNewSourceKind kind)
        {
            var start = Add(key, id, kind, "OutlineButtonStyle", 32);
            start.HorizontalAlignment = HorizontalAlignment.Left;
            return start;
        }
    }
}
