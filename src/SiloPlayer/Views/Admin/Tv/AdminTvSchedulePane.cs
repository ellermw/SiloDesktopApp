using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The live preview over what is chosen (WebUI <c>ChannelPreviewPane.tsx</c>): the figures on one line, and the next 24 hours as a guide row. It keeps the
/// height of the row from the first draw, whatever it has to say, so that the controls under it stay where they are.
/// </summary>
internal sealed class AdminTvSchedulePane
{
    // On a phone the figures take up to four lines: open, they have that room before they are there.
    private const double PhoneFacts = 64;

    private readonly AdminTvSchedulePreviewer _preview;
    private readonly ScalarTransition _fade = new() { Duration = TimeSpan.FromMilliseconds(150) };
    private readonly Grid _head = new() { MinHeight = 24 };
    private readonly TextBlock _title = AdminTvScheduleUi.Heading(Text.T("builder.preview.heading"), 16, AutomationHeadingLevel.Level2);
    private readonly TextBlock _facts = Kit.Named(Kit.Text("", 12, muted: true), "TvPreviewFacts").Foreign();
    private readonly TextBlock _status = Kit.Named(Kit.Text("", 12, muted: true, wrap: false), "TvPreviewStatus");
    // What the status says is in the figures already where it is not drawn: it is read out all the same.
    private readonly TextBlock _spoken = Kit.Polite(new TextBlock { Width = 1, Height = 1, Opacity = 0, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top });
    private readonly Button _fold;
    private readonly StackPanel _body = new() { Spacing = 8 };
    private readonly StackPanel _message = new() { Spacing = 4, Padding = new(0, 12, 0, 12) };
    private readonly TextBlock _messageTitle = Kit.Text("", medium: true), _messageText = Kit.Named(Kit.Text(""), "TvPreviewMessage");
    private readonly Button _again;
    private readonly TextBlock _nothingTitle = Kit.Text(Text.T("builder.preview.nothingTitle"), medium: true), _nothingText = Kit.Text("");
    private readonly TextBlock[] _overTexts = [Kit.Text("", medium: true), Kit.Text(""), Kit.Text("")];
    private readonly Border _nothing, _over;
    private readonly TextBlock _capped = Kit.Polite(Kit.Text(""));
    private double _window = AdminTvScheduleUi.Wide;
    private bool _asked;

    internal Border Root { get; }
    internal AdminTvPreviewLaneView Lane { get; }

    internal AdminTvSchedulePane(AdminTvSchedulePreviewer preview, AdminTvScheduleTouch touch, Func<AdminTvLogos?> logos)
    {
        _preview = preview;
        Lane = new(logos);
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) _head.ColumnDefinitions.Add(new() { Width = width });
        // Each keeps its own distance: one that is not shown leaves no gap.
        _title.Margin = new(0, 0, 16, 0);
        _head.Children.Add(_title);
        Grid.SetColumn(_facts, 1);
        _head.Children.Add(_facts);
        _head.Children.Add(_status);
        _head.Children.Add(_spoken);
        _fold = touch.Add(Kit.Action("", "TvPreviewFold"));
        _fold.Click += (_, _) => { _asked = !_asked; Draw(); };
        _fold.Margin = new(16, 0, 0, 0);
        Grid.SetColumn(_fold, 3);
        _head.Children.Add(_fold);

        _again = touch.Add(Kit.Action(Text.T("rule.preview.tryAgain"), "TvPreviewTryAgain"));
        _again.Click += (_, _) => _preview.TryAgain();
        _again.Margin = new(0, 4, 0, 0);
        _again.HorizontalAlignment = HorizontalAlignment.Left;
        _message.Children.Add(_messageTitle);
        _message.Children.Add(_messageText);
        _message.Children.Add(_again);
        AutomationProperties.SetLiveSetting(_messageText, AutomationLiveSetting.Polite);
        _nothing = Kit.Named(Kit.Warning("triangle-alert", new StackPanel { Spacing = 4, Children = { _nothingTitle, _nothingText } }), "TvPreviewNothing");
        _over = Kit.Named(Kit.Warning("triangle-alert", new StackPanel { Spacing = 4, Children = { _overTexts[0], _overTexts[1], _overTexts[2] } }), "TvPreviewOverLimit");
        _capped.Foreground = Ui.Brush("WarningLabelBrush");
        Kit.Named(_capped, "TvPreviewCapped");
        foreach (var part in new FrameworkElement[] { _message, _nothing, _over, _capped, Lane }) _body.Children.Add(part);

        Root = Kit.Named(new Border
        {
            Child = new StackPanel { Spacing = 8, Children = { _head, _body } }, Background = Ui.Brush("PopoverBrush"), BorderBrush = Kit.Line, BorderThickness = new(1),
            CornerRadius = new(Kit.Radius2Xl),
        }, "TvSchedulePreview", Text.T("builder.preview.heading"));
        Fit(_window);
    }

    internal void Fit(double window)
    {
        _window = window;
        var small = window >= AdminTvScheduleUi.Small;
        Root.Padding = new(small ? 16 : 12, 12, small ? 16 : 12, 12);
        Kit.Show(_title, small);
        _body.MinHeight = AdminTvPreviewLaneView.HeightAt(window);
        Lane.Fit(window);
        Draw();
    }

    internal void Draw()
    {
        var (state, facts, status, working) = (_preview.State, _preview.Facts, _preview.Status, _preview.IsWorking);
        var (wide, shown) = (_window >= AdminTvScheduleUi.Wide, state == AdminTvPreviewState.Shown);
        // On a narrow window the preview is one line until it is asked for. What is wrong, or still to be done, is never folded away.
        var unfolded = wide || _asked || _preview.MustSay;

        Kit.Show(_facts, shown);
        if (shown)
        {
            Kit.SetText(_facts, string.Join(Text.Separator, facts));
            (_facts.TextWrapping, _facts.TextTrimming) = (wide ? TextWrapping.NoWrap : TextWrapping.Wrap, wide || !unfolded ? TextTrimming.CharacterEllipsis : TextTrimming.None);
            _facts.MaxLines = wide ? 1 : unfolded ? 0 : 2;
            Kit.SetTip(_facts, wide ? _facts.Text : null);
        }
        Fade(_facts, working);
        Kit.SetText(_status, status);
        Kit.Show(_status, status.Length > 0 && !_preview.StatusIsSpokenOnly);
        Grid.SetColumn(_status, shown ? 2 : 1);
        _status.Margin = new(shown ? 16 : 0, 0, 0, 0);
        AdminSettingsUi.UpdateLiveText(_spoken, status);
        Kit.Show(_fold, !wide && !_preview.MustSay);
        if (!wide) Kit.Relabel(_fold, Text.T(unfolded ? "builder.preview.hide" : "builder.preview.show"));
        Kit.Show(_body, unfolded);
        _head.MinHeight = _window < AdminTvScheduleUi.Small && unfolded && !_preview.MustSay ? PhoneFacts : 24;

        DrawMessage(state);
        Kit.Show(_nothing, state == AdminTvPreviewState.Nothing);
        Kit.SetText(_nothingText, _preview.NothingHint ?? "");
        var over = _preview.OverLimit;
        Kit.Show(_over, over.Count > 0);
        for (var at = 0; at < _overTexts.Length; at++)
        {
            Kit.Show(_overTexts[at], at < over.Count);
            if (at < over.Count) Kit.SetText(_overTexts[at], over[at]);
        }
        AdminTvScheduleUi.Say(_capped, _preview.CappedNote);
        var lane = _preview.Lane;
        if (lane != null) Lane.Show(lane, _preview.Airtime);
        Kit.Show(Lane, lane != null);
        Fade(Lane, working);
    }

    private void DrawMessage(AdminTvPreviewState state)
    {
        var (title, text) = state switch
        {
            AdminTvPreviewState.Empty => (Text.T("builder.preview.emptyTitle"), Text.T("builder.preview.emptyHelp")),
            AdminTvPreviewState.Loading => ("", Text.T("rule.preview.loading")),
            AdminTvPreviewState.Busy or AdminTvPreviewState.StillBusy or AdminTvPreviewState.Failed => ("", _preview.Problem ?? ""),
            _ => ("", ""),
        };
        Kit.Show(_message, text.Length > 0);
        if (text.Length == 0) return;
        Kit.SetText(_messageTitle, title);
        Kit.Show(_messageTitle, title.Length > 0);
        _messageText.Foreground = state switch
        {
            AdminTvPreviewState.Failed => Ui.Solid(Ui.Destructive),
            AdminTvPreviewState.Busy or AdminTvPreviewState.StillBusy => Kit.Ink,
            _ => Kit.Muted,
        };
        AdminSettingsUi.UpdateLiveText(_messageText, text);
        Kit.Show(_again, state is AdminTvPreviewState.StillBusy or AdminTvPreviewState.Failed);
    }

    /// <summary>What is of before stays, faded, until the new answer is in.</summary>
    private void Fade(UIElement element, bool faded)
    {
        var opacity = faded ? .5 : 1;
        if (element.Opacity == opacity) return;
        element.OpacityTransition = SystemMotion.AnimationsEnabled ? _fade : null;
        element.Opacity = opacity;
    }
}
