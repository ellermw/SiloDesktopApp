using System.Globalization;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using PageUi = SiloPlayer.Views.Admin.Tv.AdminTvChannelPageUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// How the channel's logo shows over its picture, with a preview of it (WebUI <c>OnScreenLogoPanel.tsx</c>). While it is off and nothing of it is
/// staged there is only its switch.
/// </summary>
internal sealed class AdminTvChannelPageScreenLogo
{
    private readonly AdminTvChannelPageController _controller;
    private readonly AdminTvChannelPageSwitch _enabled, _bright, _onTune, _avoidCredits;
    private readonly TextBlock _refusal = PageUi.Problem("TvChannelPageScreenLogoError");
    private readonly Border _needsLogo;
    private readonly AdminTvChannelPageColumns _columns = new() { ColumnSpacing = 20, RowSpacing = 20 };
    private readonly AdminTvChannelPageColumns _fields = new() { ColumnSpacing = 16, RowSpacing = 16, VerticalAlignment = VerticalAlignment.Top };
    private readonly List<(double Aspect, Button Button)> _shapes = [];
    private readonly TextBlock _status = Kit.Polite(Kit.Named(Kit.Text("", muted: true), "TvChannelPageScreenImageStatus"));
    private readonly TextBlock _imageProblem = PageUi.Problem("TvChannelPageScreenImageError");
    private readonly Button _useLogo;
    private readonly AdminTvChannelPageSelect _corner, _anchor, _style, _every, _showFor;
    private readonly TextBlock _anchorHelp = Kit.Text("", 12, muted: true), _styleHelp = Kit.Text(Text.T("channels.screenLogo.styleWhiteHelp"), 12, muted: true);
    private readonly AdminTvChannelPageField _showForField;
    private readonly AdminTvChannelPageAmount _size, _opacity, _fromSide, _fromEdge;
    private readonly StackPanel _onTuneField;
    private readonly TextBlock _burnIn = Kit.Polite(Kit.Named(Kit.Text(Text.T("channels.screenLogo.burnIn")), "TvChannelPageBurnIn"));
    private double _aspect = AdminTvScreenLogo.Shapes[0].Aspect;
    private bool _isBright;

    internal StackPanel Root { get; } = new() { Spacing = 16 };
    internal AdminTvChannelPagePreview Preview { get; }
    internal Button Choose { get; }

    private AdminTvOnScreenLogo Set => _controller.ScreenLogo;

    internal AdminTvChannelPageScreenLogo(IAdminTvChannelPageHost host, AdminTvChannelPageController controller, AdminTvChannelPageCover cover, AdminTvChannelPageTouch touch)
    {
        _controller = controller;
        void Edit(AdminTvOnScreenLogo set) => controller.SetScreenLogo(set);
        _enabled = new("TvChannelPageScreenLogo", Text.T("channels.screenLogo.enabled"), on => Edit(Set with { Enabled = on }));
        Root.Children.Add(new StackPanel
        {
            Spacing = 8,
            Children = { AdminTvChannelPageHeading.Row(Text.T("channels.field.screenLogo"), cover.Over(_enabled, 20, 170)), Kit.Text(Text.T("channels.screenLogo.help"), 12, muted: true) },
        });
        Root.Children.Add(_refusal);
        _needsLogo = Kit.Named(Kit.Polite(new Border
        {
            Child = Kit.Text(Text.T("channels.screenLogo.needsLogo")), Padding = new(12), CornerRadius = new(Kit.RadiusXl), BorderThickness = new(1),
            Background = Ui.Solid(Ui.Warning, .10), BorderBrush = Ui.Solid(Ui.Warning, .40), Visibility = Visibility.Collapsed,
        }), "TvChannelPageNeedsLogo");
        Root.Children.Add(_needsLogo);

        // --- The preview
        Preview = new(() => host.Logos);
        var frame = new Border { Child = Preview, CornerRadius = new(Kit.RadiusXl) };
        var shapes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        AutomationProperties.SetName(shapes, Text.T("channels.screenLogo.previewShape"));
        foreach (var (name, aspect) in AdminTvScreenLogo.Shapes)
        {
            var button = touch.Add(Kit.Action(name, "TvChannelPageShape_" + name.Replace(':', '-'), style: "GhostButtonStyle"));
            AutomationProperties.SetHelpText(button, Text.T("channels.screenLogo.previewShape"));
            button.Click += (_, _) => { _aspect = aspect; DrawPreview(); };
            _shapes.Add((aspect, button));
            shapes.Children.Add(button);
        }
        _bright = new("TvChannelPageBright", Text.T("channels.screenLogo.previewBright"), on => { _isBright = on; DrawPreview(); }) { VerticalAlignment = VerticalAlignment.Center };
        _columns.Add(new StackPanel
        {
            Spacing = 12, VerticalAlignment = VerticalAlignment.Top,
            Children = { frame, new LogsWrapPanel { Spacing = 20, RowSpacing = 8, CenterItemsVertically = true, Children = { shapes, _bright } } },
        });

        // --- Its settings
        Choose = touch.Add(PageUi.Action(Text.T("channels.screenLogo.imageChoose"), "TvChannelPageScreenImageChoose", "image-up"));
        Choose.Click += (_, _) => host.Choose(AdminTvChannelImage.OnScreenLogo);
        _useLogo = touch.Add(Kit.Action(Text.T("channels.screenLogo.imageUseLogo"), "TvChannelPageScreenImageUseLogo", style: "GhostButtonStyle"));
        _useLogo.Click += (_, _) => { controller.UseLogoOnScreen(); Choose.Focus(FocusState.Programmatic); };
        _status.TextReadingOrder = TextReadingOrder.DetectFromContent;
        _fields.Add(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                PageUi.Label(Text.T("channels.screenLogo.image")), _status, new LogsWrapPanel { Spacing = 8, RowSpacing = 8, Children = { Choose, _useLogo } },
                Kit.Text(Text.T("channels.screenLogo.imageHelp"), 12, muted: true), _imageProblem,
            },
        }, wide: true);
        AdminTvChannelPageSelect Select(string id, string label, Action<string> chosen) => new("TvChannelPage" + id, label, chosen, host.Redraw, touch);
        AdminTvChannelPageField Field(AdminTvChannelPageSelect select, params FrameworkElement[] below) => new(AutomationProperties.GetName(select.Box), select.Box, select.Box, null, below);
        _corner = Select("Corner", Text.T("channels.screenLogo.corner"), corner => Edit(Set with { Corner = corner }));
        _fields.Add(Field(_corner));
        _anchor = Select("Anchor", Text.T("channels.screenLogo.anchor"), anchor => Edit(Set with { Anchor = anchor }));
        _fields.Add(Field(_anchor, _anchorHelp));
        _size = new("TvChannelPageSize", Text.T("channels.screenLogo.size"), AdminTvScreenLogo.WidthMin, AdminTvScreenLogo.WidthMax, 1, value => Edit(Set with { WidthPercent = value }));
        _opacity = new("TvChannelPageOpacity", Text.T("channels.screenLogo.opacity"), AdminTvScreenLogo.OpacityMin, AdminTvScreenLogo.OpacityMax, AdminTvScreenLogo.OpacityStep,
            value => Edit(Set with { OpacityPercent = value }));
        _fromSide = new("TvChannelPageFromSide", Text.T("channels.screenLogo.fromRight"), 0, AdminTvScreenLogo.MarginMax, 1, value => Edit(Set with { MarginXPercent = value }));
        _fromEdge = new("TvChannelPageFromEdge", Text.T("channels.screenLogo.fromBottom"), 0, AdminTvScreenLogo.MarginMax, 1, value => Edit(Set with { MarginYPercent = value }));
        foreach (var amount in new[] { _size, _opacity, _fromSide, _fromEdge }) _fields.Add(amount);
        _style = Select("Style", Text.T("channels.screenLogo.style"), style => Edit(Set with { Style = style }));
        // A row of its own, so that how often and how long stay side by side.
        _fields.Add(Field(_style, _styleHelp), wide: true);
        _every = Select("Every", Text.T("channels.screenLogo.every"), value => Edit(AdminTvScreenLogo.WithEvery(Set, Number(value))));
        _fields.Add(Field(_every));
        _showFor = Select("ShowFor", Text.T("channels.screenLogo.show"), value => Edit(Set with { ShowSeconds = Number(value) }));
        _showForField = Field(_showFor);
        _fields.Add(_showForField);
        _onTune = new("TvChannelPageOnTune", Text.T("channels.screenLogo.onTune"), on => Edit(Set with { ShowOnTune = on }));
        _onTuneField = Explained(_onTune, "channels.screenLogo.onTuneHelp");
        _fields.Add(_onTuneField, wide: true);
        _avoidCredits = new("TvChannelPageAvoidCredits", Text.T("channels.screenLogo.avoidCredits"), on => Edit(Set with { AvoidCredits = on }));
        _fields.Add(Explained(_avoidCredits, "channels.screenLogo.avoidCreditsHelp"), wide: true);
        _burnIn.Foreground = Ui.Brush("WarningLabelBrush");
        _fields.Add(_burnIn, wide: true);
        _columns.Add(_fields);
        _columns.Visibility = Visibility.Collapsed;
        Root.Children.Add(_columns);
        DrawPreview();
    }

    private static StackPanel Explained(AdminTvChannelPageSwitch control, string help)
    {
        var text = Text.T(help);
        AutomationProperties.SetHelpText(control.Box, text);
        return new StackPanel { Spacing = 6, Children = { control, Kit.Text(text, 12, muted: true) } };
    }

    private static int Number(string value) => int.Parse(value, CultureInfo.InvariantCulture);
    private static string Value(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static string CornerText(string corner) => corner switch
    {
        "top_left" => Text.T("channels.screenLogo.topLeft"),
        "top_right" => Text.T("channels.screenLogo.topRight"),
        "bottom_left" => Text.T("channels.screenLogo.bottomLeft"),
        _ => Text.T("channels.screenLogo.bottomRight"),
    };

    internal void Draw()
    {
        var set = Set;
        var edits = _controller.CanEdit;
        _enabled.Show(set.Enabled, edits);
        PageUi.Say(_refusal, _controller.ScreenLogoRefusal);
        Kit.Show(_needsLogo, _controller.ScreenLogoNeedsImage);
        Kit.Show(_columns, _controller.ScreenLogoOpen);
        if (!_controller.ScreenLogoOpen) return;

        PageUi.Say(_status, _controller.ScreenImageStatus);
        PageUi.ShowPart(_useLogo, _controller.HasScreenImage);
        Choose.IsEnabled = _useLogo.IsEnabled = edits && !_controller.PickingImage;
        PageUi.Say(_imageProblem, _controller.ScreenImageProblem);
        AutomationProperties.SetHelpText(Choose, string.Join(" ", new[] { Text.T("channels.screenLogo.imageHelp"), _controller.ScreenImageProblem }.Where(text => text != null)));

        _corner.Show([.. AdminTvScreenLogo.Corners.Select(corner => new AdminTvChannelPageOption(corner, CornerText(corner)))], set.Corner, edits);
        var inPicture = set.Anchor == "picture";
        _anchor.Show([.. AdminTvScreenLogo.Anchors.Select(anchor => new AdminTvChannelPageOption(anchor,
            anchor == "picture" ? Text.T("channels.screenLogo.anchorPicture") : Text.T("channels.screenLogo.anchorScreen")))], set.Anchor, edits);
        Kit.SetText(_anchorHelp, inPicture ? Text.T("channels.screenLogo.anchorPictureHelp") : Text.T("channels.screenLogo.anchorScreenHelp"));
        AutomationProperties.SetHelpText(_anchor.Box, _anchorHelp.Text);
        _size.Show(Text.T("channels.screenLogo.size"), set.WidthPercent, edits);
        _opacity.Show(Text.T("channels.screenLogo.opacity"), set.OpacityPercent, edits);
        _fromSide.Show(AdminTvScreenLogo.IsLeft(set) ? Text.T("channels.screenLogo.fromLeft") : Text.T("channels.screenLogo.fromRight"), set.MarginXPercent, edits);
        _fromEdge.Show(AdminTvScreenLogo.IsTop(set) ? Text.T("channels.screenLogo.fromTop") : Text.T("channels.screenLogo.fromBottom"), set.MarginYPercent, edits);
        _style.Show([.. AdminTvScreenLogo.Styles.Select(style => new AdminTvChannelPageOption(style,
            style == "white" ? Text.T("channels.screenLogo.styleWhite") : Text.T("channels.screenLogo.styleColor")))], set.Style, edits);
        Kit.Show(_styleHelp, set.Style == "white");
        AutomationProperties.SetHelpText(_style.Box, set.Style == "white" ? _styleHelp.Text : "");
        _every.Show([.. AdminTvScreenLogo.EveryChoices(set).Select(seconds => new AdminTvChannelPageOption(Value(seconds),
            seconds == 0 ? Text.T("channels.screenLogo.always") : Text.T("channels.screenLogo.everyTime", ("time", Text.Duration(seconds)))))], Value(set.EverySeconds), edits);
        var now = set.EverySeconds > 0;
        Kit.Show(_showForField, now);
        if (now) _showFor.Show([.. AdminTvScreenLogo.ShowChoices(set).Select(seconds => new AdminTvChannelPageOption(Value(seconds), Text.Duration(seconds)))], Value(set.ShowSeconds), edits);
        // A logo that never leaves is there on tuning in as well.
        Kit.Show(_onTuneField, now);
        _onTune.Show(set.ShowOnTune, edits);
        _avoidCredits.Show(set.AvoidCredits, edits);
        Kit.Show(_burnIn, AdminTvScreenLogo.RisksBurnIn(set));
        _fields.Place();
        DrawPreview();
        Preview.Show(set, _controller.ScreenLogoShown);
    }

    private void DrawPreview()
    {
        foreach (var (aspect, button) in _shapes) Kit.SetPressed(button, aspect == _aspect);
        _bright.Show(_isBright, enabled: true);
        Preview.SetShape(_aspect);
        Preview.SetPicture(_isBright);
    }

    internal void Fit(double window)
    {
        _columns.SetColumns(window >= PageUi.Wide ? 2 : 1);
        _fields.SetColumns(window >= PageUi.Small ? 2 : 1);
    }
}
