using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The bar docked at the foot of the page (WebUI <c>SaveBar</c>, <c>placement="page"</c>): what is unsaved, what blocks a save, and the two buttons. It
/// stands over the page, which keeps <see cref="Room"/> free under its last panel all the time, so that the bar moves nothing when it comes or goes.
/// </summary>
internal sealed class AdminTvChannelPageSaveBar
{
    internal const double Room = 112;

    private readonly TextBlock _text = Kit.Polite(Kit.Named(Kit.Text("", medium: true), "TvChannelPageUnsaved"));
    private readonly Border _dot = Kit.Decorative(new Border { Width = 7, Height = 7, CornerRadius = new(3.5), VerticalAlignment = VerticalAlignment.Center });
    private readonly Button _discard, _save;
    private readonly Border _bar;
    private string _said = "";
    private bool _wide = true, _phone;

    internal Grid Root { get; } = new() { VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed };

    internal AdminTvChannelPageSaveBar(Action discard, Action save, AdminTvChannelPageTouch touch)
    {
        _text.TextTrimming = TextTrimming.CharacterEllipsis;
        _text.MaxLines = 1;
        _discard = touch.Add(Kit.Action("", "TvChannelPageDiscard", style: "GhostButtonStyle"));
        _discard.Click += (_, _) => discard();
        _save = touch.Add(Kit.Action("", "TvChannelPageSave", style: "AccentButtonStyle"));
        _save.MinWidth = 84;
        // The button that was pressed keeps the keyboard while its save runs.
        _save.AllowFocusWhenDisabled = true;
        _save.Click += (_, _) => save();
        var row = new Grid { ColumnSpacing = 8 };
        var parts = new FrameworkElement[] { _dot, _text, _discard, _save };
        for (var at = 0; at < parts.Length; at++)
        {
            row.ColumnDefinitions.Add(new() { Width = at == 1 ? new(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn(parts[at], at);
            row.Children.Add(parts[at]);
        }
        _bar = Kit.Named(new Border
        {
            Child = row, MaxWidth = 1000, Padding = new(16, 8, 8, 8), CornerRadius = new(Kit.Radius2Xl), BorderThickness = new(1), BorderBrush = Kit.Line,
            Background = Ui.Tint("PopoverBrush", .97, Ui.Surface), VerticalAlignment = VerticalAlignment.Bottom,
        }, "TvChannelPageSaveBar");
        var ground = Ui.ColorOf("AppBackgroundBrush", Microsoft.UI.Colors.Black);
        var fade = new LinearGradientBrush { StartPoint = new(0, 1), EndPoint = new(0, 0) };
        fade.GradientStops.Add(new() { Color = ground, Offset = 0 });
        fade.GradientStops.Add(new() { Color = Ui.WithAlpha(ground, .72), Offset = .5 });
        fade.GradientStops.Add(new() { Color = Ui.WithAlpha(ground, 0), Offset = 1 });
        Root.Children.Add(new Border { Height = 160, Background = fade, IsHitTestVisible = false });
        Root.Children.Add(_bar);
    }

    /// <summary>The bar lines up with the column of the page under it.</summary>
    internal void Fit(Thickness column, double window)
    {
        _bar.Margin = new(column.Left, 0, column.Right, 0);
        var (wide, phone) = (window >= AdminTvChannelPageUi.Wide, window < AdminTvChannelPageUi.Small);
        if ((wide, phone) == (_wide, _phone)) return;
        (_wide, _phone) = (wide, phone);
        _text.MaxLines = wide ? 1 : 2;
        _said = "";
    }

    internal void Draw(AdminTvChannelPageController controller)
    {
        var shown = controller.ShowsSaveBar;
        Kit.Show(Root, shown);
        if (!shown)
        {
            _said = "";
            _save.MinWidth = 84;
            _discard.MinWidth = 0;
            return;
        }
        AutomationProperties.SetName(_bar, controller.SaveBarLabel);
        _dot.Background = controller.SaveBarIsIdle ? Kit.Muted : Ui.Solid(Ui.Warning);
        // An untouched draft on a phone says only what is needed.
        Say(_phone && controller is { IsNew: true, IsDirty: false } ? "" : controller.SaveMessage, controller.SaveHint);
        Relabel(_discard, controller.DiscardLabel);
        Relabel(_save, controller.SaveLabel);
        _save.IsEnabled = controller.CanSave;
        _discard.IsEnabled = controller.IsNew ? !controller.IsBusy : controller.CanDiscard;
    }

    private void Say(string message, string hint)
    {
        var said = message + "\n" + hint;
        if (said == _said) return;
        _said = said;
        _text.Inlines.Clear();
        if (message.Length > 0) _text.Inlines.Add(new Run { Text = message });
        if (hint.Length > 0)
        {
            if (message.Length > 0) _text.Inlines.Add(_phone ? new LineBreak() : new Run { Text = "\u2003" });
            _text.Inlines.Add(new Run { Text = hint, Foreground = Kit.Muted, FontWeight = FontWeights.Normal });
        }
        var whole = string.Join(" ", new[] { message, hint }.Where(part => part.Length > 0));
        AutomationProperties.SetName(_text, whole);
        Kit.SetTip(_text, whole);
        if (_text.IsLoaded)
            (FrameworkElementAutomationPeer.FromElement(_text) ?? FrameworkElementAutomationPeer.CreatePeerForElement(_text))
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// <summary>A shorter label does not make the button narrower: the one beside it stays where it is.</summary>
    private static void Relabel(Button button, string label)
    {
        if (button.Content as string == label) return;
        if (button.ActualWidth > button.MinWidth) button.MinWidth = button.ActualWidth;
        Kit.Relabel(button, label);
    }
}
