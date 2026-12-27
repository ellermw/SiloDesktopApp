using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The bar over the end of a page that has unsaved edits (WebUI <c>SaveBar</c>, <c>placement="page"</c>): which parts are edited, and what saves or drops
/// them. It stands over the page and moves nothing of it.
/// </summary>
internal sealed class AdminTvSourcesSaveBar
{
    /// <summary>What the page keeps free under its last card while the bar shows.</summary>
    internal const double Room = 112;

    private readonly TextBlock _message = Kit.Polite(Kit.Named(Kit.Text("", medium: true), "TvSourceUnsaved"));
    private readonly Button _discard, _save;
    private readonly Border _bar;

    internal Grid Root { get; } = new() { VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed };

    internal AdminTvSourcesSaveBar(Action discard, Func<Task> save)
    {
        _message.MaxLines = 2;
        _message.TextTrimming = TextTrimming.CharacterEllipsis;
        _discard = Kit.Action(Text.T("web.shell.unsavedChanges.discard"), "TvSourceDiscard", style: "GhostButtonStyle");
        _discard.Click += (_, _) => discard();
        _save = Kit.Action(Text.T("common.save"), "TvSourceSave", style: "AccentButtonStyle");
        _save.AllowFocusWhenDisabled = true;
        _save.Click += (_, _) => _ = save();
        var row = new Grid { ColumnSpacing = 8 };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) row.ColumnDefinitions.Add(new() { Width = width });
        row.Children.Add(Kit.Decorative(new Border { Width = 7, Height = 7, CornerRadius = new(3.5), Background = Ui.Solid(Ui.Warning), VerticalAlignment = VerticalAlignment.Center }));
        Grid.SetColumn(_message, 1);
        row.Children.Add(_message);
        Grid.SetColumn(_discard, 2);
        row.Children.Add(_discard);
        Grid.SetColumn(_save, 3);
        row.Children.Add(_save);
        _bar = Kit.Named(new Border
        {
            Child = row, MaxWidth = 1000, Padding = new(16, 8, 8, 8), CornerRadius = new(Kit.Radius2Xl), BorderThickness = new(1), BorderBrush = Kit.Line,
            Background = Ui.Solid(Ui.Surface), VerticalAlignment = VerticalAlignment.Bottom,
        }, "TvSourceSaveBar", Text.T("live.detail.saveLabel"));
        var ground = Ui.ColorOf("AppBackgroundBrush", Microsoft.UI.Colors.Black);
        var fade = new LinearGradientBrush { StartPoint = new(0, 1), EndPoint = new(0, 0) };
        fade.GradientStops.Add(new() { Color = ground, Offset = 0 });
        fade.GradientStops.Add(new() { Color = Ui.WithAlpha(ground, .72), Offset = .5 });
        fade.GradientStops.Add(new() { Color = Ui.WithAlpha(ground, 0), Offset = 1 });
        Root.Children.Add(new Border { Height = 160, Background = fade, IsHitTestVisible = false });
        Root.Children.Add(_bar);
    }

    /// <summary>The bar lines up with the column of the page under it.</summary>
    internal void Fit(Thickness column) => _bar.Margin = new(column.Left, 0, column.Right, 0);

    internal void Show(bool shown, string message, string save, bool canSave, bool canDiscard)
    {
        Kit.Show(Root, shown);
        if (!shown) return;
        AdminSettingsUi.UpdateLiveText(_message, message);
        Kit.SetTip(_message, message);
        Kit.Relabel(_save, save);
        _save.IsEnabled = canSave;
        _discard.IsEnabled = canDiscard;
    }
}
