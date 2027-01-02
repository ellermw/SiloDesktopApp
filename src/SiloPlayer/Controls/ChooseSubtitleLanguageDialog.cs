using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Controls;

/// <summary>
/// Asks for a subtitle language when Always on is picked without one (official <c>ChooseSubtitleLanguageDialog</c>,
/// 592fda18). Choosing saves the language together with Always on. Closing it writes nothing, and it stays open after a
/// refused save. It cannot be dismissed while the save runs, unless the page it was opened from has moved on.
/// </summary>
public sealed class ChooseSubtitleLanguageDialog : ContentDialog
{
    private readonly Func<string, Task> _save;
    private readonly Func<bool> _isCurrent;
    private readonly Func<string> _saveError;
    private readonly Func<Exception, bool> _closeAfterError;
    private readonly TextBlock _error;
    private readonly List<Control> _inputs = [];
    private readonly Button _other, _use;
    private readonly StackPanel _entry;
    private readonly TextBox _code;
    private readonly TextBlock _codeNote;
    private bool _pending;

    /// <summary>A save was sent, so the stored values may have changed even if it did not succeed.</summary>
    public bool Attempted { get; private set; }
    public bool Saved { get; private set; }

    public ChooseSubtitleLanguageDialog(IEnumerable<string> suggestedLanguages, Func<string, Task> save, Func<bool> isCurrent,
        Func<string> saveError, Func<Exception, bool> closeAfterError)
    {
        _save = save; _isCurrent = isCurrent; _saveError = saveError; _closeAfterError = closeAfterError;
        Title = new TextBlock
        {
            Text = AppStrings.Get("settings.subtitles.chooseLanguageTitle", fallback: "Choose a subtitle language"),
            FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 32, 0),
        };
        var list = new StackPanel { Padding = new Thickness(4) };
        foreach (var (tag, label) in Languages(suggestedLanguages))
        {
            var choice = Choice(label);
            choice.Tag = tag;
            choice.Click += (_, _) => _ = ChooseAsync(tag);
            list.Children.Add(choice);
        }
        list.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 4, 0, 4), Background = Brush("BorderBrush"), Opacity = .5 });
        _other = Choice(AppStrings.Get("web.settings.languageSelect.otherChoice", fallback: "Other…"));
        AutomationProperties.SetAutomationId(_other, "SubtitleLanguageOther");
        _other.Click += (_, _) => StartEntering();
        list.Children.Add(_other);
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 360 };

        _code = new TextBox { PlaceholderText = AppStrings.Get("web.settings.languageSelect.codePlaceholder", fallback: "Language code, e.g. pt-BR") };
        AutomationProperties.SetName(_code, AppStrings.Get("web.settings.languageSelect.codeLabel", fallback: "Language code"));
        AutomationProperties.SetAutomationId(_code, "SubtitleLanguageCode");
        _use = new Button { Content = AppStrings.Get("web.settings.languageSelect.use", fallback: "Use"), Style = Themed("OutlineButtonStyle") };
        AutomationProperties.SetAutomationId(_use, "SubtitleLanguageUse");
        var cancel = new Button { Content = AppStrings.Get("common.cancel", fallback: "Cancel"), Style = Themed("GhostButtonStyle") };
        AutomationProperties.SetAutomationId(cancel, "SubtitleLanguageCancelCode");
        _codeNote = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("SecondaryTextBrush") };
        _code.TextChanged += (_, _) => ShowCode();
        _code.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter) return;
            args.Handled = true;
            UseCode();
        };
        _use.Click += (_, _) => UseCode();
        cancel.Click += (_, _) => StopEntering();
        // The native text box and both buttons can exceed the dialog width even in English.
        var actions = new WrapPanel { HorizontalSpacing = 8, Children = { _use, cancel } };
        _entry = new StackPanel { Spacing = 4, Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed, Children = { _code, _codeNote, actions } };
        _inputs.Add(_code); _inputs.Add(cancel);
        ShowCode();

        _error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brush("ErrorLabelBrush"), Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(_error, "SubtitleLanguageSaveError");
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        Content = new StackPanel { Children = { _error, scroll, _entry } };
        EditorDialogPresentation.Configure(this, 384, new Thickness(24));
        var close = EditorDialogPresentation.CornerClose(this);
        _inputs.Add(close);
        // Escape leaves the code entry first, and closes the list only from the list itself.
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Escape || _entry.Visibility != Visibility.Visible) return;
            args.Handled = true;
            if (!_pending) StopEntering();
        };
        Closing += (_, args) => { if (_pending && _isCurrent()) args.Cancel = true; };
        void Place()
        {
            if (XamlRoot != null) scroll.MaxHeight = Math.Max(160, XamlRoot.Size.Height * .5);
            EditorDialogPresentation.PlaceCornerClose(this, null, close);
        }
        // The template surface can settle after Opened on a first open; place the corner close again once it has.
        Opened += (_, _) => { Place(); DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Place); };
        SizeChanged += (_, _) => Place();
    }

    /// <summary>The named languages, then any the server suggests that the list lacks. There is no None: Always on needs one.</summary>
    private static IEnumerable<(string Tag, string Label)> Languages(IEnumerable<string> suggested) =>
        MediaLanguageCatalog.All.Select(language => (Tag: language.Code, language.Label))
            .Concat(suggested.Where(SubtitleAutoSelect.IsConcreteLanguageTag).Select(tag => (Tag: tag, Label: Name(tag))))
            .DistinctBy(language => language.Tag, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(language => language.Label, StringComparer.Ordinal);

    // The catalog names an unlisted region by its language alone, so say which region it is.
    private static string Name(string tag) =>
        MediaLanguageCatalog.All.FirstOrDefault(language => string.Equals(language.Code, tag, StringComparison.OrdinalIgnoreCase))?.Label
        ?? (tag.Contains('-') ? $"{MediaLanguageCatalog.Label(tag)} ({tag})" : MediaLanguageCatalog.Label(tag));

    private Button Choice(string label)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = label, FontSize = 14, TextWrapping = TextWrapping.Wrap },
            Style = Themed("GhostButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 8, 12, 8),
        };
        AutomationProperties.SetName(button, label);
        _inputs.Add(button);
        return button;
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    private static Style Themed(string key) => (Style)Application.Current.Resources[key];

    private string Code => _code.Text.Trim().Replace('_', '-');

    private void StartEntering()
    {
        _entry.Visibility = Visibility.Visible;
        _entry.UpdateLayout();
        _code.Focus(FocusState.Programmatic);
    }

    private void StopEntering()
    {
        _entry.Visibility = Visibility.Collapsed;
        _code.Text = "";
        _other.Focus(FocusState.Programmatic);
    }

    private void ShowCode()
    {
        var valid = SubtitleAutoSelect.IsConcreteLanguageTag(Code);
        var invalid = Code.Length > 0 && !valid;
        _use.IsEnabled = valid && !_pending;
        AutomationProperties.SetLiveSetting(_codeNote, invalid ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Off);
        _codeNote.Text = invalid ? AppStrings.Get("web.settings.languageSelect.invalid", fallback: "Not a valid language tag. Use an ISO code such as is, yue, or pt-BR.")
            : valid ? Name(Code)
            : AppStrings.Get("web.settings.languageSelect.hint", fallback: "Type an ISO language code to use a language not in the list.");
        if (invalid) FrameworkElementAutomationPeer.FromElement(_codeNote)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void UseCode()
    {
        if (SubtitleAutoSelect.IsConcreteLanguageTag(Code)) _ = ChooseAsync(Code);
    }

    private async Task ChooseAsync(string language)
    {
        if (_pending) return;
        // The device, profile or account this was opened for is gone: nothing may be written for it.
        if (!_isCurrent()) { Hide(); return; }
        _error.Visibility = Visibility.Collapsed;
        SetPending(true);
        Attempted = true;
        try
        {
            await _save(language);
            Saved = true;
            SetPending(false);
            Hide();
        }
        catch (Exception ex)
        {
            SetPending(false);
            if (!_isCurrent()) { Hide(); return; }
            var message = _saveError();
            if (_closeAfterError(ex))
            {
                App.Services.GetRequiredService<ToastService>().Error(ex, message);
                Hide();
                return;
            }
            _error.Text = ex is ApiException api ? ApiProblemText.Display(api, message) : message;
            _error.Visibility = Visibility.Visible;
            _error.StartBringIntoView();
            FrameworkElementAutomationPeer.CreatePeerForElement(_error)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void SetPending(bool pending)
    {
        _pending = pending;
        foreach (var input in _inputs) input.IsEnabled = !pending;
        ShowCode();
    }
}
