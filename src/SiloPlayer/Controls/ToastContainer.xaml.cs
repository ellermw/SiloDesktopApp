using Microsoft.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace SiloPlayer.Controls;

/// <summary>
/// F2: Host container for transient toast notifications. Instantiated once
/// inside MainWindow and registered with <see cref="Services.ToastService"/>.
/// Individual toasts are <see cref="Border"/> elements dynamically appended
/// to <c>ToastStack</c>, with a slide-in + fade-out animation and a 4 s
/// auto-dismiss timer.
/// </summary>
public sealed partial class ToastContainer : UserControl
{
    private readonly Dictionary<Border, DispatcherTimer> _timers = new();
    private readonly HashSet<Border> _dismissing = new();

    public ToastContainer()
    {
        this.InitializeComponent();
        SiloPlayer.Services.AppLocalization.Register(this, () => SiloPlayer.Services.AppLocalization.ApplyDirection(this));
    }

    public enum ToastKind { Success, Error, Info, Warning, Progress }

    internal bool HasToasts => ToastStack.Children.Count != 0;
    internal IEnumerable<FrameworkElement> Toasts => ToastStack.Children.OfType<FrameworkElement>();
    internal event Action? ToastsChanged;

    /// <summary>
    /// Show a toast with the given message + kind. Returns immediately; the
    /// toast animates in, auto-dismisses after <paramref name="durationMs"/>,
    /// then fades out and is removed from the visual tree.
    /// </summary>
    public void Show(string message, ToastKind kind, int durationMs = 4000, string? actionLabel = null, Func<Task>? action = null)
        => ShowTimedToast(BuildToast(message, kind, actionLabel, action), durationMs);

    internal void ShowPlaybackEnd(string message, TaskCompletionSource? key, bool replaceOnly)
    {
        if (replaceOnly)
        {
            // A late detail keeps the original timeout and cannot resurrect a dismissed notice.
            var existing = key == null ? null : ToastStack.Children.OfType<Border>()
                .FirstOrDefault(item => ReferenceEquals(item.Tag, key));
            if (existing == null || _dismissing.Contains(existing)) return;
            BuildToast(message, ToastKind.Warning, null, null, existing);
            ToastsChanged?.Invoke();
            return;
        }
        var toast = BuildToast(message, ToastKind.Warning, null, null);
        toast.Tag = key;
        ShowTimedToast(toast, 4000);
    }

    private void ShowTimedToast(Border toast, int durationMs)
    {
        ToastStack.Children.Insert(0, toast);

        // Slide-in from the right + fade-in.
        // Keep the underlying values at the final state. Moving between
        // XamlRoots may stop an animation, but must not leave a toast invisible.
        var transform = new TranslateTransform();
        toast.RenderTransform = transform;
        toast.Opacity = 1;

        var sbIn = new Storyboard();
        var slide = new DoubleAnimation
        {
            From = 48,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(260)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "X");
        sbIn.Children.Add(slide);

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(260)),
        };
        Storyboard.SetTarget(fade, toast);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sbIn.Children.Add(fade);

        sbIn.Begin();

        StartTimer(toast, durationMs);
        ToastsChanged?.Invoke();
    }

    internal Border ShowProgress(string message, string detail)
    {
        var toast = BuildToast(message, ToastKind.Progress, null, null, detail: detail);
        ToastStack.Children.Insert(0, toast);
        ToastsChanged?.Invoke();
        return toast;
    }

    internal void FinishProgress(Border toast, string? message, ToastKind kind)
    {
        if (!ToastStack.Children.Contains(toast) || _dismissing.Contains(toast)) return;
        if (message == null)
        {
            ToastStack.Children.Remove(toast);
        }
        else
        {
            BuildToast(message, kind, null, null, toast);
            StartTimer(toast, 4000);
        }
        ToastsChanged?.Invoke();
    }

    private void StartTimer(Border toast, int durationMs)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(durationMs) };
        _timers.Add(toast, timer);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            DismissToast(toast);
        };
        timer.Start();
    }

    private void DismissToast(Border toast)
    {
        if (!ToastStack.Children.Contains(toast) || !_dismissing.Add(toast)) return;
        // Playback-end details can no longer replace this toast once fading starts.
        if (toast.Tag is TaskCompletionSource dismissed) dismissed.TrySetResult();
        if (_timers.Remove(toast, out var previous)) previous.Stop();
        var fade = new DoubleAnimation
        {
            From = toast.Opacity,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        Storyboard.SetTarget(fade, toast);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(fade);
        toast.Opacity = 0;
        // A separate retirement timer survives reparenting during fade-out;
        // Storyboard.Completed is not guaranteed after an unload.
        var retirement = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timers.Add(toast, retirement);
        retirement.Tick += (_, _) =>
        {
            retirement.Stop();
            _timers.Remove(toast);
            _dismissing.Remove(toast);
            if (ToastStack.Children.Contains(toast))
            {
                ToastStack.Children.Remove(toast);
                ToastsChanged?.Invoke();
            }
        };
        sb.Begin();
        retirement.Start();
    }

    private Border BuildToast(string message, ToastKind kind, string? actionLabel, Func<Task>? action,
        Border? existing = null, string? detail = null)
    {
        // An error toast uses the shared label red (--destructive-label, 5.24:1 on the raised surface the
        // toast sits on; the plain text red is 3.89:1 there). It is the live brush, so it follows the in-app
        // high contrast setting and a Windows contrast theme.
        var (iconGlyph, accent) = kind switch
        {
            ToastKind.Success => ("\uE73E", (Brush)new SolidColorBrush(Color.FromArgb(0xFF, 0x22, 0xC5, 0x5E))),
            ToastKind.Error => ("\uEA39", (Brush)Application.Current.Resources["ErrorLabelBrush"]),
            ToastKind.Warning => ("\uE7BA", (Brush)new SolidColorBrush(Color.FromArgb(0xFF, 0xFB, 0xBF, 0x24))),
            _ => ("\uE946", (Brush)new SolidColorBrush((Color)Application.Current.Resources["AccentTextColor"])),
        };

        var root = existing ?? new Border
        {
            Background = (SolidColorBrush)Application.Current.Resources["SurfaceRaisedBrush"],
            BorderBrush = accent,
            BorderThickness = new Thickness(1, 1, 1, 1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            MinWidth = 260,
            MaxWidth = 360,
            IsHitTestVisible = true,
        };
        root.BorderBrush = accent;
        var scale = kind == ToastKind.Progress || existing != null
            ? App.Services.GetService<Services.AccessibilityService>()?.TextScaleFactor ?? 1 : 1;

        // Accent stripe on the left edge.
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = kind == ToastKind.Progress
            ? (FrameworkElement)new ProgressRing { Width = 16, Height = 16, IsActive = true }
            : new FontIcon
        {
            Glyph = iconGlyph,
            FontSize = 16,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var text = new TextBlock
        {
            Text = message,
            FontSize = 13 * scale,
            FontWeight = FontWeights.Medium,
            Foreground = (SolidColorBrush)Application.Current.Resources["PrimaryTextBrush"],
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(text, 1);
        var content = new StackPanel { Spacing = 6 };
        content.Children.Add(text);
        if (!string.IsNullOrEmpty(detail))
            content.Children.Add(new TextBlock { Text = detail, FontSize = 12 * scale, TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] });
        if (actionLabel != null && action != null)
        {
            var button = new Button { Content = actionLabel, Padding = new Thickness(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Left,
                AllowFocusOnInteraction = false };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, actionLabel);
            button.Click += async (_, _) =>
            {
                if (!button.IsEnabled) return;
                button.IsEnabled = false;
                try { await action(); }
                catch (Exception ex) { Core.Services.LocalLog.AppendException("errors.txt", ex, "toast_action"); }
                finally { DismissToast(root); }
            };
            content.Children.Add(button);
        }
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);

        // Dismiss button.
        var dismissBtn = new Button
        {
            AllowFocusOnInteraction = false,
            Content = new FontIcon
            {
                Glyph = "\uE711",
                FontSize = 11,
                Foreground = (SolidColorBrush)Application.Current.Resources["SecondaryTextBrush"],
            },
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4),
            MinWidth = 24,
            MinHeight = 24,
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Center,
        };
        SiloPlayer.Services.Localized.SetName(dismissBtn, "web.ui.close");
        dismissBtn.Click += (_, _) => DismissToast(root);
        Grid.SetColumn(dismissBtn, 2);
        grid.Children.Add(dismissBtn);

        root.Child = grid;
        return root;
    }
}
