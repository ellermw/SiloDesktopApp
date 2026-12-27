using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

public sealed partial class SettingsPage
{
    private const double BadgeAdjustWidth = 320;
    private const double BadgeAdjustPadding = 16;
    private const double BadgeAdjustChrome = 2 * (BadgeAdjustPadding + 1);

    /// <summary>One badge a settings row edits, wherever its settings are kept: the card document's own, or one the server defines.</summary>
    private sealed record BadgeEdit(string Id, string Label, bool HasIcon, bool HasValueImages, Func<OverlayItemConfig?> Read, Action<OverlayItemConfig> Write);

    private Button BuildBadgeAdjust(BadgeEdit edit)
    {
        var (id, badgeLabel) = (edit.Id, edit.Label);
        var owner = _cardOverlayService.CaptureImageOwner();
        var presenter = new Style(typeof(FlyoutPresenter))
        {
            Setters =
            {
                new Setter(Control.BackgroundProperty, BadgeAdjustBrush("PopoverBrush")),
                new Setter(Control.BorderBrushProperty, BadgeAdjustBrush("BorderBrush")),
                new Setter(Control.BorderThicknessProperty, new Thickness(1)),
                new Setter(Control.CornerRadiusProperty, new CornerRadius(12)),
                new Setter(Control.PaddingProperty, new Thickness(BadgeAdjustPadding)),
                new Setter(FrameworkElement.MinWidthProperty, 0d),
                new Setter(FrameworkElement.MaxWidthProperty, BadgeAdjustWidth),
            },
        };
        var flyout = new Flyout
        {
            AreOpenCloseAnimationsEnabled = false,
            FlyoutPresenterStyle = presenter,
            Placement = FlowDirection == FlowDirection.RightToLeft
                ? FlyoutPlacementMode.BottomEdgeAlignedLeft : FlyoutPlacementMode.BottomEdgeAlignedRight,
        };
        var adjustLabel = BadgeAdjustText(L("web.settings.cardOverlay.adjust", "Adjust"));
        adjustLabel.FontSize = 14;
        var adjust = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"],
            Padding = new Thickness(8, 4, 8, 4),
            Flyout = flyout,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { WebUiIcon.Create("sliders-horizontal", 16), adjustLabel },
            },
        };
        var automationName = L("web.settings.cardOverlay.adjustLabel", "Adjust " + badgeLabel, Args(("badge", badgeLabel)));
        AutomationProperties.SetName(adjust, automationName);
        AutomationProperties.SetAutomationId(adjust, "BadgeAdjust_" + id);
        ToolTipService.SetToolTip(adjust, automationName);
        XamlRoot? root = null;
        void Resize(XamlRoot sender)
        {
            adjustLabel.Visibility = sender.Size.Width >= 640 ? Visibility.Visible : Visibility.Collapsed;
            if (flyout.Content is ScrollViewer viewer) SizeBadgeAdjust(viewer, sender);
        }
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize(sender);
        adjust.Loaded += (_, _) =>
        {
            root = adjust.XamlRoot;
            root.Changed += RootChanged;
            Resize(root);
        };
        adjust.Unloaded += (_, _) =>
        {
            if (root != null) root.Changed -= RootChanged;
            root = null;
        };
        flyout.Opening += (_, _) =>
        {
            flyout.Content = null;
            if (!IsCurrentCardOverlayDraft() || !_cardOverlayService.IsCurrentImageOwner(owner)
                || edit.Read() is not { Enabled: true } config) return;

            void Change(Func<OverlayItemConfig, OverlayItemConfig> change)
            {
                if (_cardOverlayService.IsCurrentImageOwner(owner) && edit.Read() is { Enabled: true } current)
                    edit.Write(change(current));
            }

            var hasImages = _cardOverlayService.AdvancedAvailable
                && (_cardOverlayService.Images.Count > 0 || config.Image != null || config.ValueImages?.Count > 0);
            var body = new StackPanel { Spacing = hasImages ? 8 : 16, HorizontalAlignment = HorizontalAlignment.Left };
            var title = BadgeAdjustText(badgeLabel, heading: true);
            title.FontWeight = FontWeights.SemiBold;
            body.Children.Add(title);
            body.Children.Add(BuildBadgePositionDiagram(config.Position, value => Change(item => item with { Position = value })));
            body.Children.Add(BuildBadgeColors(config.AccentColor, value => Change(item => item with { AccentColor = value })));
            if (edit.HasIcon)
            {
                var showIcon = L("web.settings.cardOverlay.showIcon", "Show icon");
                var presetIcon = OverlayAppearance.Resolve(_cardOverlayDraft!.Preset, null, null).PreferIcon;
                var iconRow = new Grid { ColumnSpacing = 12 };
                iconRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                iconRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var toggle = new ToggleSwitch
                {
                    IsOn = config.ShowIcon ?? presetIcon,
                    OnContent = "", OffContent = "", MinWidth = 0,
                };
                AutomationProperties.SetName(toggle, showIcon);
                AutomationProperties.SetAutomationId(toggle, "BadgeAdjustShowIcon");
                toggle.Toggled += (_, _) => Change(item => (item.ShowIcon ?? presetIcon) == toggle.IsOn ? item : item with { ShowIcon = toggle.IsOn });
                Grid.SetColumn(toggle, 1);
                var iconLabel = BadgeAdjustText(showIcon, heading: true); iconLabel.VerticalAlignment = VerticalAlignment.Center; toggle.VerticalAlignment = VerticalAlignment.Center;
                iconRow.Children.Add(iconLabel);
                iconRow.Children.Add(toggle);
                body.Children.Add(iconRow);
            }
            if (hasImages)
                body.Children.Add(BuildBadgeImageControls(edit, config, owner));
            var popup = ScrollbarGutter.Reserve(new ScrollViewer
            {
                Content = body,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            });
            SizeBadgeAdjust(popup, adjust.XamlRoot);
            // WinUI's overlay scrollbar can cover the body despite the viewer's gutter padding.
            void FitBesideGutter() => body.Width = Math.Max(0, popup.Width - popup.Padding.Left - popup.Padding.Right);
            popup.RegisterPropertyChangedCallback(WidthProperty, (_, _) => FitBesideGutter());
            popup.RegisterPropertyChangedCallback(PaddingProperty, (_, _) => FitBesideGutter());
            FitBesideGutter();
            popup.Loaded += (_, _) => App.Services.GetService<AccessibilityService>()?.ApplySaved(popup);
            flyout.Content = popup;
        };
        return adjust;
    }

    private static void SizeBadgeAdjust(ScrollViewer viewer, XamlRoot root)
    {
        viewer.Width = Math.Max(1, Math.Min(BadgeAdjustWidth, root.Size.Width - 32) - BadgeAdjustChrome);
        viewer.MaxHeight = Math.Max(1, root.Size.Height * .8 - BadgeAdjustChrome);
    }

    private Grid BuildBadgePositionDiagram(OverlayPosition position, Action<OverlayPosition> change)
    {
        var modern = _cardOverlayService.ManifestRevision >= 25;
        var input = BadgeAdjustBrush("InputBorderBrush");
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var accent = BadgeAdjustBrush("AccentBrush");
        var title = L("web.settings.cardOverlay.position", "Position");
        var artwork = new Canvas { FlowDirection = FlowDirection.LeftToRight };
        AutomationProperties.SetName(artwork, title);
        AutomationProperties.SetAutomationId(artwork, "BadgeAdjustPosition");
        if (modern)
        {
            var watched = new Ellipse { Width = 14, Height = 14, Stroke = input, StrokeThickness = 1, StrokeDashArray = [2, 2] };
            Canvas.SetLeft(watched, 60); Canvas.SetTop(watched, 4);
            artwork.Children.Add(watched);
        }

        void Add(OverlayPosition value, string label, double left, double top, double width = 28, double height = 16)
        {
            var option = BadgeOption(label, value == position);
            option.Tag = value;
            option.Width = width; option.Height = height;
            option.CornerRadius = new CornerRadius(4);
            option.BorderBrush = input;
            void Paint(bool selected)
            {
                option.Background = selected ? accent : transparent;
                option.BorderThickness = new Thickness(selected ? 0 : 1);
            }
            Paint(option.IsChecked == true);
            option.Checked += (_, _) => { Paint(true); change(value); };
            option.Unchecked += (_, _) => Paint(false);
            Canvas.SetLeft(option, left); Canvas.SetTop(option, top);
            artwork.Children.Add(option);
        }
        Add(OverlayPosition.TopLeft, L("web.settings.overlays.position.topLeft", "Top Left"), 4, 4);
        if (modern)
        {
            Add(OverlayPosition.LeftEdge, L("web.settings.overlays.position.leftEdge", "Left Edge"), 0, 45, 12, 28);
            Add(OverlayPosition.RightEdge, L("web.settings.overlays.position.rightEdge", "Right Edge"), 66, 45, 12, 28);
        }
        else Add(OverlayPosition.TopRight, L("web.settings.overlays.position.topRight", "Top Right"), 47, 4);
        Add(OverlayPosition.BottomLeft, L("web.settings.overlays.position.bottomLeft", "Bottom Left"), 4, 98);
        Add(OverlayPosition.BottomRight, L("web.settings.overlays.position.bottomRight", "Bottom Right"), 46, 98);
        var diagram = new Border
        {
            Child = artwork, Width = 80, Height = 120, BorderBrush = BadgeAdjustBrush("BorderBrush"), BorderThickness = new Thickness(1),
            Background = BadgeAdjustBrush("MutedBrush"), CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Top,
        };
        var text = new StackPanel { Spacing = 4, Children = { BadgeAdjustText(title, heading: true), BadgeAdjustText(L("web.settings.cardOverlay.positionHint", "Pick a corner or a side. Badges in the same place stack. The top-right corner shows whether you watched it.")) } };
        var bottomHint = BadgeAdjustText(L("web.settings.cardOverlay.positionShortcutsHint", "Shortcut buttons cover the bottom corners while they show."));
        void UpdateHint(OverlayPosition value) => bottomHint.Visibility = _cardOverlayService.QuickActionsEnabled
            && value is (OverlayPosition.BottomLeft or OverlayPosition.BottomRight) ? Visibility.Visible : Visibility.Collapsed;
        UpdateHint(position);
        text.Children.Add(bottomHint);
        foreach (var option in artwork.Children.OfType<RadioButton>()) option.Checked += (_, _) => UpdateHint((OverlayPosition)option.Tag);

        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(text, 1);
        row.Children.Add(diagram); row.Children.Add(text);
        return row;
    }

    private StackPanel BuildBadgeColors(string? selected, Action<string?> change)
    {
        var title = L("web.settings.cardOverlay.color", "Color");
        var swatches = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        AutomationProperties.SetName(swatches, title);
        foreach (var (label, value) in OverlayAccentOptions)
        {
            var option = BadgeOption(label, string.Equals(value, selected, StringComparison.OrdinalIgnoreCase));
            option.MinHeight = 28;
            option.CornerRadius = new CornerRadius(14);
            option.BorderThickness = new Thickness(1);
            if (OverlayColor.Parse(value) is { } color)
            {
                option.Width = 28; option.Height = 28;
                option.Background = OverlayBadgeRenderer.Brush(color);
                option.Content = WebUiIcon.Create("check", 14, OverlayBadgeRenderer.Brush(color.ReadableText));
            }
            else
            {
                option.Padding = new Thickness(10, 4, 10, 4);
                var pill = BadgeAdjustText(label);
                pill.FontSize = 12;
                pill.FontWeight = FontWeights.Medium;
                option.Content = pill;
            }
            void Paint(bool active)
            {
                option.BorderBrush = BadgeAdjustBrush(active ? "AccentMarkBrush" : "BorderBrush");
                if (value != null && option.Content is FrameworkElement check) check.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                if (value == null && option.Content is TextBlock pill) pill.Foreground = BadgeAdjustBrush(active ? "PrimaryTextBrush" : "SecondaryTextBrush");
            }
            Paint(option.IsChecked == true);
            option.Checked += (_, _) => { Paint(true); change(value); };
            option.Unchecked += (_, _) => Paint(false);
            swatches.Children.Add(option);
        }
        return new StackPanel { Spacing = 8, Children = { BadgeAdjustText(title, heading: true), swatches } };
    }

    private RadioButton BadgeOption(string label, bool selected)
    {
        var option = new RadioButton
        {
            Template = (ControlTemplate)Resources["BadgeAdjustOptionTemplate"],
            IsChecked = selected, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), UseSystemFocusVisuals = true,
        };
        AutomationProperties.SetName(option, label);
        ToolTipService.SetToolTip(option, label);
        return option;
    }

    private static TextBlock BadgeAdjustText(string text, bool heading = false) => new()
    {
        Text = text, FontSize = heading ? 14 : 13, TextWrapping = TextWrapping.Wrap,
        FontWeight = heading ? FontWeights.Medium : FontWeights.Normal,
        Foreground = BadgeAdjustBrush(heading ? "PrimaryTextBrush" : "SecondaryTextBrush"),
    };

    private static Brush BadgeAdjustBrush(string resource) => (Brush)Application.Current.Resources[resource];
}
