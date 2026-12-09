using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Controls;

/// <summary>
/// Subtitle brightness for one device (official <c>SubtitleBrightnessDialog</c> with <c>SubtitleBrightnessFields</c>,
/// #5994). The three ranges start from the value shown; Save sends the whole value only when a range changed, and
/// Reset appears only when there is a device override to clear. The dialog stays open while either request runs and
/// after a refused one.
/// </summary>
public sealed class SubtitleBrightnessDialog : ContentDialog
{
    private readonly SubtitleBrightness _value;
    private readonly Dictionary<SubtitleDynamicRange, int> _patch = [];
    private readonly Dictionary<SubtitleDynamicRange, NumberBox> _boxes = [];
    private readonly Func<SubtitleBrightness, Task> _save;
    private readonly Func<Task>? _reset;
    private readonly string? _saveError, _resetError;
    private bool _pending, _syncing;

    /// <summary>A save or reset reached the server, so whatever shows the value should read it again.</summary>
    public bool Changed { get; private set; }
    /// <summary>The value with this dialog's edits applied (official <c>{ ...value, ...patch }</c>).</summary>
    public SubtitleBrightness Draft => _value.Apply(_patch);

    // The web client can dim subtitle layers that the desktop libmpv renderer cannot.
    internal static string DesktopPlaybackDescription => AppStrings.Get("settings.subtitles.brightnessDesktopDescription",
        fallback: "The desktop player dims text subtitles without changing opacity. ASS subtitles keep their original colors. Image subtitles such as PGS can only be dimmed on HDR output.");

    public SubtitleBrightnessDialog(string title, SubtitleBrightness value, Func<SubtitleBrightness, Task> save,
        Func<Task>? reset = null, string? saveError = null, string? resetError = null)
    {
        _value = value; _save = save; _reset = reset; _saveError = saveError; _resetError = resetError;
        Title = new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 16 };
        body.Children.Add(new TextBlock
        {
            Text = DesktopPlaybackDescription,
            FontSize = 14, TextWrapping = TextWrapping.Wrap, Foreground = Brush("SecondaryTextBrush"),
        });
        var first = true;
        foreach (var range in SubtitleBrightness.Ranges)
        {
            body.Children.Add(Field(range, first));
            first = false;
        }
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        EditorDialogPresentation.Configure(this, 512, new Thickness(24));
        var close = EditorDialogPresentation.CornerClose(this);
        // Footer order matches the reference: Reset (outline) before Save.
        if (reset != null)
        {
            PrimaryButtonText = AppStrings.Get("web.settings.resetButton.label", fallback: "Reset");
            PrimaryButtonStyle = (Style)Application.Current.Resources["OutlineButtonStyle"];
            PrimaryButtonClick += (sender, args) => { args.Cancel = true; _ = SubmitAsync(_reset!, _resetError); };
        }
        SecondaryButtonText = AppStrings.Get("common.save", fallback: "Save");
        SecondaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
        SecondaryButtonClick += (_, args) => { args.Cancel = true; Save(); };
        DefaultButton = ContentDialogButton.Secondary;
        // Official onOpenChange: the dialog cannot be dismissed while a request runs.
        Closing += (_, args) => { if (_pending) args.Cancel = true; };
        // The template surface can settle after Opened on a first open; place the corner close again once it has.
        void PlaceClose() => EditorDialogPresentation.PlaceCornerClose(this, null, close);
        Opened += (_, _) => { PlaceClose(); DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, PlaceClose); };
        SizeChanged += (_, _) => PlaceClose();
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    private FrameworkElement Field(SubtitleDynamicRange range, bool first)
    {
        var (label, description) = range switch
        {
            SubtitleDynamicRange.Hdr => (
                AppStrings.Get("web.settings.subtitleAppearance.brightness.hdrLabel", fallback: "HDR brightness"),
                AppStrings.Get("web.settings.subtitleAppearance.brightness.hdrDescription", fallback: "Brightness for HDR10, HDR10+, and HLG playback.")),
            SubtitleDynamicRange.DolbyVision => (
                AppStrings.Get("web.settings.subtitleAppearance.brightness.dolbyVisionLabel", fallback: "Dolby Vision brightness"),
                AppStrings.Get("web.settings.subtitleAppearance.brightness.dolbyVisionDescription", fallback: "Brightness for Dolby Vision playback.")),
            _ => (
                AppStrings.Get("web.settings.subtitleAppearance.brightness.sdrLabel", fallback: "SDR brightness"),
                AppStrings.Get("web.settings.subtitleAppearance.brightness.sdrDescription", fallback: "Brightness for standard dynamic range playback.")),
        };
        var row = new Grid { ColumnSpacing = 16, Padding = new Thickness(0, first ? 0 : 16, 0, 0) };
        if (!first)
        {
            row.BorderThickness = new Thickness(0, 1, 0, 0);
            row.BorderBrush = new SolidColorBrush(((SolidColorBrush)Brush("BorderBrush")).Color) { Opacity = .5 };
        }
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var copy = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(new TextBlock { Text = label, FontSize = 14, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
        copy.Children.Add(new TextBlock { Text = description, FontSize = 14, TextWrapping = TextWrapping.Wrap, Foreground = Brush("SecondaryTextBrush") });
        row.Children.Add(copy);
        var input = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var box = new NumberBox
        {
            Name = "Brightness" + range + "Box",
            Minimum = SubtitleBrightness.Minimum, Maximum = SubtitleBrightness.Maximum, SmallChange = 1, LargeChange = 10,
            Value = _value.For(range), Width = 80,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
            ValidationMode = NumberBoxValidationMode.Disabled,
        };
        AutomationProperties.SetName(box, label);
        AutomationProperties.SetHelpText(box, description);
        box.ValueChanged += (sender, args) => Edit(range, sender, args.NewValue);
        _boxes[range] = box;
        input.Children.Add(box);
        input.Children.Add(new TextBlock
        {
            Text = AppStrings.Get("web.settings.subtitleAppearance.percentSign", fallback: "%"),
            FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("SecondaryTextBrush"),
        });
        Grid.SetColumn(input, 1);
        row.Children.Add(input);
        return row;
    }

    /// <summary>Official <c>usePercentDraft</c> commit with the 10% floor; a range back at its shown value leaves the patch.</summary>
    private void Edit(SubtitleDynamicRange range, NumberBox box, double next)
    {
        if (_syncing) return;
        var current = Draft.For(range);
        if (double.IsNaN(next)) { Show(box, current); return; }
        var percent = SubtitleBrightness.Clamp((int)Math.Round(next));
        if (box.Value != percent) { Show(box, percent); }
        if (percent == _value.For(range)) _patch.Remove(range);
        else _patch[range] = percent;
    }

    private void Show(NumberBox box, int value)
    {
        _syncing = true;
        try { box.Value = value; }
        finally { _syncing = false; }
    }

    private void Save()
    {
        if (_pending) return;
        if (_patch.Count == 0) { Hide(); return; }
        var value = Draft;
        _ = SubmitAsync(() => _save(value), _saveError);
    }

    private async Task SubmitAsync(Func<Task> request, string? errorMessage)
    {
        if (_pending) return;
        SetPending(true);
        try
        {
            await request();
            Changed = true;
            SetPending(false);
            Hide();
        }
        catch (Exception ex)
        {
            SetPending(false);
            if (errorMessage != null)
                App.Services.GetRequiredService<ToastService>().Error(ex, ex is ApiException api ? ApiProblemText.Display(api, errorMessage) : errorMessage);
        }
    }

    private void SetPending(bool pending)
    {
        _pending = pending;
        foreach (var box in _boxes.Values) box.IsEnabled = !pending;
        IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = !pending;
    }
}
