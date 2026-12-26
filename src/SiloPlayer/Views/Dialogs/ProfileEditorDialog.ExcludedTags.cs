using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Views.Dialogs;

/// <summary>
/// The profile editor's tag limit (official <c>ProfileExcludedTags</c>, #5820): a switch and, while it is on, the custom
/// tags whose titles the profile cannot see. Turning the switch off keeps the tags in the draft. Shown only when the
/// server says it enforces them.
/// </summary>
public sealed partial class ProfileEditorDialog
{
    private readonly ToggleSwitch _hideTags = new();
    private readonly StackPanel _excludedTagsBody = new() { Spacing = 8 };
    private readonly TextBlock _excludedTagsError = new() { FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private MetadataTagsInput? _excludedTags;
    private Border? _excludedTagsCard;
    private bool _excludedTagsSupported;
    private Func<CancellationToken, Task<IReadOnlyList<string>>>? _tagSuggestions;
    private CancellationTokenSource? _tagReads;

    private Border BuildExcludedTags()
    {
        var saved = _profile?.ExcludedTags ?? [];
        var input = _excludedTags = new MetadataTagsInput(saved, "web.item.editMetadata.addCustomTag", "Add tag...", CustomTags.Normalize);
        _hideTags.IsOn = saved.Count > 0;
        var row = ToggleRow("Hide titles with tags", "This profile can't see or play titles that carry any of these custom tags.", _hideTags,
            "web.profiles.excludedTags.title", "web.profiles.excludedTags.hint");
        row.BorderThickness = new Thickness(0); row.Padding = new Thickness(0);
        void Relabel()
        {
            var title = AppStrings.Get("web.profiles.excludedTags.title", fallback: "Hide titles with tags");
            AutomationProperties.SetName(_hideTags, title); input.NameInput(title);
            _excludedTagsError.Text = AppStrings.Get("web.profiles.excludedTags.required", fallback: "Choose at least one tag.");
            input.RefreshPlaceholder();
        }
        Relabel(); _localeRefreshers.Add(Relabel);
        _excludedTagsError.Foreground = Brush("ErrorBrush", "SecondaryTextBrush");
        _excludedTagsBody.Children.Add(input); _excludedTagsBody.Children.Add(_excludedTagsError);
        _excludedTagsBody.Visibility = _hideTags.IsOn ? Visibility.Visible : Visibility.Collapsed;
        input.Changed += (_, _) => ClearTagError();
        input.DraftChanged += (_, _) => ClearTagError();
        _hideTags.Toggled += (_, _) =>
        {
            _excludedTagsBody.Visibility = _hideTags.IsOn ? Visibility.Visible : Visibility.Collapsed;
            ClearTagError(); ClearValidation();
            LoadTagSuggestions();
        };
        var group = new StackPanel { Spacing = 12, Children = { row, _excludedTagsBody } };
        return _excludedTagsCard = new Border
        {
            Name = "ProfileExcludedTagsCard", Visibility = Visibility.Collapsed, BorderBrush = Brush("BorderBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12), Child = group,
        };
    }

    /// <summary>Called before the dialog is shown, so the card has its place from the first frame.</summary>
    private void ConfigureExcludedTags(bool supported, Func<CancellationToken, Task<IReadOnlyList<string>>>? suggestions = null)
    {
        _excludedTagsSupported = supported;
        _tagSuggestions = suggestions;
        if (_excludedTagsCard != null) _excludedTagsCard.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        LoadTagSuggestions();
    }

    /// <summary>The tags are listed once the field is on screen, and the read ends with the dialog.</summary>
    private void LoadTagSuggestions()
    {
        if (!_excludedTagsSupported || !_hideTags.IsOn || _excludedTags == null || _tagSuggestions == null) return;
        if (_tagReads == null)
        {
            var reads = _tagReads = new CancellationTokenSource();
            _dialog.Closed += (_, _) => reads.Cancel();
        }
        _ = _excludedTags.LoadSuggestionsAsync(_tagSuggestions, _tagReads.Token);
    }

    private void ClearTagError() => _excludedTagsError.Visibility = Visibility.Collapsed;

    /// <summary>Official <c>validate</c>: while the limit is on it needs at least one tag.</summary>
    private bool ValidateExcludedTags()
    {
        _excludedTags?.CommitPending();
        if (!_excludedTagsSupported || !_hideTags.IsOn || _excludedTags == null || _excludedTags.Values.Length > 0) return true;
        _validationText.Visibility = Visibility.Collapsed;
        _excludedTagsError.Visibility = Visibility.Visible;
        // The message was collapsed until now: it needs its place before the form can scroll to it.
        _excludedTagsBody.UpdateLayout();
        _excludedTagsBody.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        return false;
    }

    private List<string>? ExcludedTagsWrite()
    {
        _excludedTags?.CommitPending();
        return !_excludedTagsSupported || _excludedTags == null ? null
            : CustomTags.ProfileWrite(_profile != null, _hideTags.IsOn, _excludedTags.Values, _profile?.ExcludedTags)?.ToList();
    }
}
