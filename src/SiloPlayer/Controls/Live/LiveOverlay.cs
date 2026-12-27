using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;

namespace SiloPlayer.Controls.Live;

/// <summary>
/// A dialog, or a sheet at the side, over the whole window. It opens where it stays and at the size it keeps: nothing slides or
/// grows. It holds the keyboard's focus while it is open; Escape or a press beside it closes it, and focus goes back to what
/// opened it, or to where <see cref="ReturnFocus"/> says when that is gone.
/// </summary>
internal sealed class LiveOverlay
{
    private readonly Popup _popup;
    private readonly Grid _scrim;
    private readonly Border _surface;
    private readonly XamlRoot _root;
    private readonly Action<Border, double, double> _fit;
    private readonly DependencyObject? _opener;
    private Action? _uncover;
    private bool _closed;

    /// <param name="fit">Sizes and places the surface for the window's width and height.</param>
    internal LiveOverlay(XamlRoot root, string name, FrameworkElement content, Action<Border, double, double> fit)
    {
        _root = root;
        _fit = fit;
        _opener = FocusManager.GetFocusedElement(root) as DependencyObject;
        _surface = new Border
        {
            Background = LiveUi.Resource("AppBackgroundBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), Child = content,
        };
        AutomationProperties.SetName(_surface, name);
        _scrim = new DialogRoot { Background = LiveUi.Solid(0, 128), Children = { _surface }, TabFocusNavigation = KeyboardNavigationMode.Cycle };
        AutomationProperties.SetName(_scrim, name);
        _scrim.PointerPressed += (_, args) => { if (ReferenceEquals(args.OriginalSource, _scrim)) { args.Handled = true; Close(); } };
        var escape = new KeyboardAccelerator { Key = Windows.System.VirtualKey.Escape };
        escape.Invoked += (_, args) => { args.Handled = true; Close(); };
        _scrim.KeyboardAccelerators.Add(escape);
        _scrim.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Localized.SetDirection(_scrim, true);
        _popup = new Popup { XamlRoot = root, Child = _scrim, IsLightDismissEnabled = false };
        _popup.Closed += (_, _) => Close();
        Fit();
        root.Changed += OnRootChanged;
    }

    internal event Action? Closed;
    /// <summary>Where the focus goes when what opened this is gone.</summary>
    internal Func<Control?>? ReturnFocus { get; set; }
    internal bool IsOpen => _popup.IsOpen;
    internal FrameworkElement Surface => _surface;

    internal void Open(Func<Control?>? focus = null)
    {
        if (_closed || _popup.IsOpen) return;
        _uncover = App.MainWindowInstance?.CoverLiveDockPicture(_root);
        try { _popup.IsOpen = true; }
        catch { Close(); throw; }
        var content = (FrameworkElement)_surface.Child;
        void Settle(object sender, RoutedEventArgs args)
        {
            content.Loaded -= Settle;
            if (App.Services.GetService(typeof(AccessibilityService)) is AccessibilityService { ChangesText: true } readability) readability.ApplySavedToNew(_scrim);
            if ((focus?.Invoke() ?? FocusManager.FindFirstFocusableElement(content) as Control) is { } first) first.Focus(FocusState.Programmatic);
        }
        if (content.IsLoaded) Settle(content, null!);
        else content.Loaded += Settle;
    }

    internal void Close()
    {
        if (_closed) return;
        _closed = true;
        _root.Changed -= OnRootChanged;
        try
        {
            _popup.IsOpen = false;
            _surface.Child = null;
            _popup.Child = null;
            Closed?.Invoke();
        }
        finally
        {
            _uncover?.Invoke();
            _uncover = null;
        }
        // Once the page has laid out what the dialog changed: the control that has the focus next may have just come.
        LiveUi.FocusSoon(() => _opener is Control { IsLoaded: true, IsEnabled: true, Visibility: Visibility.Visible } opener ? opener : ReturnFocus?.Invoke());
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Fit();

    private void Fit()
    {
        (_scrim.Width, _scrim.Height) = (_root.Size.Width, _root.Size.Height);
        _fit(_surface, _root.Size.Width, _root.Size.Height);
    }

    /// <summary>A dialog in the middle of the window, at most 448 wide.</summary>
    internal static Action<Border, double, double> Centered(double? height = null) => (surface, width, tall) =>
    {
        surface.Width = Math.Min(448, Math.Max(200, width - 32));
        if (height is { } wanted) surface.Height = Math.Min(wanted, tall * .85);
        else surface.MaxHeight = tall * .85;
        (surface.HorizontalAlignment, surface.VerticalAlignment, surface.CornerRadius) = (HorizontalAlignment.Center, VerticalAlignment.Center, new(12));
        surface.Padding = new(24);
    };

    /// <summary>A sheet along the reading's end, 448 wide; at a phone's width, along the foot.</summary>
    internal static void Side(Border surface, double width, double tall)
    {
        var wide = width >= 640;
        surface.Width = wide ? 448 : width;
        surface.Height = wide ? tall : double.NaN;
        surface.MaxHeight = wide ? tall : tall * .88;
        surface.HorizontalAlignment = wide ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        surface.VerticalAlignment = wide ? VerticalAlignment.Stretch : VerticalAlignment.Bottom;
        surface.CornerRadius = wide ? new(0) : new(20, 20, 0, 0);
        surface.BorderThickness = wide ? new(1, 0, 0, 0) : new(0, 1, 0, 0);
    }
}

/// <summary>What a screen reader takes for the dialog.</summary>
internal sealed class DialogRoot : Grid
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(FrameworkElement owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Window;
        protected override string GetClassNameCore() => nameof(DialogRoot);
        protected override bool IsDialogCore() => true;
    }
}

/// <summary>A dialog's head: its title and what it is for, with the cross.</summary>
internal sealed class LiveDialogHead : Grid
{
    internal LiveDialogHead(string title, string? description, Action close)
    {
        ColumnDefinitions.Add(new() { Width = LiveUi.Star });
        ColumnDefinitions.Add(new() { Width = LiveUi.Auto });
        RowDefinitions.Add(new() { Height = LiveUi.Auto });
        RowDefinitions.Add(new() { Height = LiveUi.Auto });
        var heading = LiveUi.Text(18, Microsoft.UI.Text.FontWeights.SemiBold, lineHeight: 24, lines: 2);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        heading.Text = title;
        Children.Add(heading);
        if (description != null)
        {
            var text = LiveUi.Text(14, brush: "SecondaryTextBrush", lineHeight: 20, lines: 5);
            text.Text = description;
            // Under the title the cross takes no room.
            text.Margin = new(0, 8, 0, 0);
            SetColumnSpan(text, 2);
            Children.Add(text.At(1));
        }
        var cross = new Button
        {
            Style = LiveUi.StyleOf("GhostButtonStyle"), Width = 28, Height = 28, MinWidth = 0, MinHeight = 0, Padding = new(0), CornerRadius = new(6), Margin = new(8, -6, -8, 0), VerticalAlignment = VerticalAlignment.Top,
            Content = LiveIcon.Create("x", 16, LiveUi.Resource("SecondaryTextBrush")),
        };
        cross.Named(LiveStrings.Get("web.ui.close", "Close"));
        cross.Click += (_, _) => close();
        Children.Add(cross.At(column: 1));
    }
}
