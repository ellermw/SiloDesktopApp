using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Converters;
using SiloPlayer.Helpers;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage;
using Windows.Storage.Pickers;
using SiloPlayer.Core.Localization;
using SiloPlayer.Services;

namespace SiloPlayer.Views.Dialogs;

/// <summary>
/// Native counterpart of the current WebUI ProfileEditorDialog. It intentionally
/// keeps profile identity, access restrictions, playback limits, and avatar
/// operations in one save surface so desktop changes produce the same request.
/// </summary>
public sealed partial class ProfileEditorDialog
{
    private static readonly UrlToImageSourceConverter RemoteImageConverter = new();
    private static (string Value, string Label)[] RatingOptions =>
    [
        ("", AppStrings.Get("web.profiles.helpers.contentRating.any", fallback: "Any content")),
        ("G", "G / TV-G"),
        ("6", "6 / FSK 6"),
        ("PG", "PG / TV-PG / TV-Y7"),
        ("12", "12 / 12A / FSK 12"),
        ("PG-13", "PG-13 / TV-14"),
        ("15", "15 / MA 15+"),
        ("16", "16 / FSK 16"),
        ("R", "R / TV-MA / NC-17"),
    ];

    private static (string Value, string Label)[] QualityOptions =>
    [
        ("", AppStrings.Get("web.profiles.helpers.quality.any", fallback: "Any")),
        ("1080p", AppStrings.Get("web.profiles.helpers.quality.standard", fallback: "Standard")),
        ("2160p", "4K"),
    ];

    private readonly Profile? _profile;
    private readonly bool _isPrimary;
    private readonly IReadOnlyList<Library> _libraries;
    private readonly bool _avatarUploadEnabled;
    private readonly AuthApi.ProfileEditSession _editSession;
    private readonly ContentDialog _dialog;
    private readonly TextBox _nameBox = new() { PlaceholderText = "Alex", Height = 36 };
    private readonly PasswordBox _pinBox = new() { PlaceholderText = "4 digits", MaxLength = 4, Height = 36 };
    private readonly TextBlock _pinLabel = new() { FontSize = 14, Height = 14, LineHeight = 14, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = FontWeights.Medium };
    private readonly Button _removeAvatarButton = new() { Content = "Remove", Padding = new Thickness(12, 6, 12, 6) };
    private readonly Button _clearPinButton = new() { Content = "Remove PIN", Height = 28, MinHeight = 0, FontSize = 12, Padding = new Thickness(8, 3, 8, 3) };
    private readonly ToggleSwitch _kidsToggle = new();
    private readonly ToggleSwitch _requestsAllowed = new();
    private Border? _requestsAllowedRow;
    private bool _requestsAllowedSupported;
    private bool _requestsTouched;
    private void ConfigureRequestsPermission(bool supported)
    {
        _requestsAllowedSupported = supported;
        if (_requestsAllowedRow != null) _requestsAllowedRow.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
    }
    private readonly ComboBox _ratingBox = new() { Height = 36, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _advisoryBox = new() { Height = 36, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ToggleSwitch _requireAdvisory = new();
    private readonly bool _ageSupported;
    private readonly bool _requireAgeSupported;
    private readonly List<string> _ratingValues = RatingOptions.Select(option => option.Value).ToList();
    private readonly ComboBox _qualityBox = new() { Height = 36, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ToggleSwitch _restrictLibrariesToggle = new();
    private readonly StackPanel _libraryRows = new() { Spacing = 8 };
    private readonly StackPanel _presetHost = new() { Visibility = Visibility.Collapsed };
    private FarmAvatarPicker? _avatarPicker;
    private bool _farmAvatarsConfigured;
    private readonly Ellipse _avatarPreview = new() { Width = 96, Height = 96, Visibility = Visibility.Collapsed };
    private readonly TextBlock _avatarFallback = new()
    {
        FontSize = 30,
        LineHeight = 36,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        FontWeight = FontWeights.Bold,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _avatarStatus = new() { FontSize = 12, LineHeight = 16 };
    private readonly TextBlock _avatarNamePreview = new() { FontSize = 14, LineHeight = 20, FontWeight = FontWeights.Medium };
    private readonly TextBlock _validationText = new() { FontSize = 12, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<int, ToggleSwitch> _libraryChecks = [];
    private readonly ToggleSwitch _keepUnavailableLibraries = new();
    private int[] _unavailableLibraryIds = [];
    private readonly List<Action> _viewportReflows = [];

    /// <summary>The chosen farm icon id, or "" for none.</summary>
    private string _selectedAvatar = "";
    private byte[]? _avatarFileBytes;
    private string? _avatarFileName;
    private string? _avatarContentType;
    private ImageSource? _avatarFileImage;
    /// <summary>The chosen file still being read; a later choice clears it.</summary>
    private object? _avatarRead;
    /// <summary>The stored avatar is being replaced or removed; until then a save leaves it alone.</summary>
    private bool _avatarChanged;
    private bool _saving;
    private bool _clearPin;
    private readonly bool _canEditPin;
    private bool _applyingKidsPreset;
    private bool _contentRatingTouched;
    private bool _libraryAccessTouched;
    private ProfileAddSession? _addSession;

    private ProfileEditorDialog(
        XamlRoot xamlRoot,
        Profile? profile,
        IReadOnlyList<Library> libraries,
        bool avatarUploadEnabled,
        AuthApi authApi, bool ageSupported, bool requireAgeSupported, bool createsPrimary = false)
    {
        _profile = profile;
        _canEditPin = string.IsNullOrEmpty(profile?.SyncId) ||
            App.Services.GetRequiredService<AuthService>().CurrentUser?.Impersonation?.Active != true;
        _isPrimary = profile?.IsPrimary ?? createsPrimary;
        _libraries = libraries.OrderBy(library => library.SortOrder).ToList();
        _avatarUploadEnabled = avatarUploadEnabled;
        _editSession = authApi.BeginProfileEdit();
        _ageSupported = ageSupported; _requireAgeSupported = requireAgeSupported;

        _dialog = new ContentDialog
        {
            Title = profile == null ? AppStrings.Get("web.profiles.editor.titleNew") : AppStrings.Get("web.profiles.editor.titleEdit"),
            PrimaryButtonText = AppStrings.Get("web.profiles.editor.save"),
            CloseButtonText = AppStrings.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
        };
        EditorDialogPresentation.Configure(_dialog, 768, new Thickness(24, 24, 24, 0));
        _dialog.CornerRadius = new CornerRadius(12); _dialog.Resources["OverlayCornerRadius"] = new CornerRadius(12);
        var heading = new StackPanel { Spacing = 8 };
        heading.Children.Add(new TextBlock { Text = profile == null ? "New profile" : "Edit profile", FontSize = 18, LineHeight = 18, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock { Text = _canEditPin ? "Set the avatar, name, PIN, and access rules for this profile." : "The account holder manages the PIN for this shared profile.", FontSize = 14, LineHeight = 20, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, FontWeight = FontWeights.Normal, Foreground = Brush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap });
        ((TextBlock)heading.Children[0]).Keyed(profile == null ? "web.profiles.editor.titleNew" : "web.profiles.editor.titleEdit");
        ((TextBlock)heading.Children[1]).Keyed(_canEditPin ? "web.profiles.editor.description" : "web.profiles.editor.sharedPinDescription");
        _dialog.Title = heading;
        void Reflow()
        {
            foreach (var text in heading.Children.OfType<TextBlock>()) text.TextAlignment = xamlRoot.Size.Width < 640 ? TextAlignment.Center : TextAlignment.Left;
            _nameBox.FontSize = _pinBox.FontSize = xamlRoot.Size.Width < 768 ? 16 : 14;
            foreach (var apply in _viewportReflows) apply();
            EditorDialogPresentation.ReflowCommands(_dialog, xamlRoot.Size.Width < 640, new Thickness(24), buttonHeight: 36, stackNarrow: true);
            foreach (var button in EditorDialogPresentation.Descendants<Button>(_dialog).Where(button => button.Name is "PrimaryButton" or "CloseButton")) button.CornerRadius = new CornerRadius(10);
            var background = EditorDialogPresentation.Descendants<Border>(_dialog).FirstOrDefault(border => border.Name == "BackgroundElement");
            if (background != null)
            {
                background.Width = Math.Min(768, Math.Max(0, xamlRoot.Size.Width - 32));
                background.MaxHeight = Math.Max(160, xamlRoot.Size.Height - 64);
            }
        }
        void ViewportChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Reflow();
        _dialog.Opened += (_, _) => { xamlRoot.Changed += ViewportChanged; Reflow(); };
        _dialog.SizeChanged += (_, _) => Reflow();
        _dialog.Closed += (_, _) => xamlRoot.Changed -= ViewportChanged;

        foreach (var control in new Control[] { _nameBox, _pinBox })
        {
            control.Background = Brush("AppBackgroundBrush"); control.BorderBrush = Brush("BorderBrush");
            control.CornerRadius = new CornerRadius(10); control.Padding = new Thickness(12, 4, 12, 4);
        }
        _clearPinButton.Style = (Style)Application.Current.Resources["GhostButtonStyle"]; _clearPinButton.Foreground = Brush("SecondaryTextBrush");
        InitializeValues();
        _dialog.Content = BuildContent();
        // Retained while open: state-dependent text follows a language change.
        AppLocalization.Register(_dialog, RefreshLocale);
        _dialog.PrimaryButtonClick += SaveButton_Click;
        _dialog.CloseButtonClick += (_, _) => _addSession?.Cancel();
        _dialog.Closing += (_, args) =>
        {
            args.Cancel = _saving && _addSession == null;
            if (_addSession != null && SavedProfile == null) _addSession.Cancel();
        };
    }

    public Profile? SavedProfile { get; private set; }
    public string SubmittedPin { get; private set; } = "";

    public static async Task<Profile?> ShowAsync(XamlRoot xamlRoot, Profile? profile)
        => (await ShowWithContextAsync(xamlRoot, profile)).Profile;

    public static async Task<ProfileEditorResult> ShowWithContextAsync(XamlRoot xamlRoot, Profile? profile)
    {
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var owner = client.CaptureContext();
        var authApi = App.Services.GetRequiredService<AuthApi>();
        var catalogApi = App.Services.GetRequiredService<CatalogApi>();
        var profileTask = authApi.GetProfilesAsync();
        var libraryTask = catalogApi.GetLibrariesAsync();
        await Task.WhenAll(profileTask, libraryTask);
        if (!client.IsCurrentContext(owner)) return new(null, "");

        var profileResponse = await profileTask;
        if (profile != null)
        {
            var id = profile.Id;
            profile = profileResponse.Profiles.FirstOrDefault(candidate => candidate.Id == id);
            if (profile == null) return new(null, "") { ProfileMissing = true };
        }
        else if (!ProfileLimits.CanAdd(profileResponse.Profiles.Count, profileResponse.MaxProfiles))
            return new(null, "");
        var editor = new ProfileEditorDialog(
            xamlRoot,
            profile,
            await libraryTask,
            profileResponse.AvatarUploadEnabled,
            authApi, profileResponse.MaxAdvisoryAgeSupported, profileResponse.RequireAdvisoryAgeSupported, profileResponse.Profiles.Count == 0);
        // The editor must have captured the same owner that loaded its capabilities.
        if (!client.IsCurrentContext(owner)) return new(null, "");
        editor.ConfigureRequestsPermission(profileResponse.RequestsAllowedSupported);
        // The tags are listed as the acting profile; with none, the field takes typed tags only.
        editor.ConfigureExcludedTags(profileResponse.ExcludedTagsSupported,
            string.IsNullOrEmpty(owner.ProfileId) ? null : ct => catalogApi.GetCustomTagsAsync(owner, ct));
        editor.ConfigureFarmAvatars(profileResponse.FarmAvatarsSupported);
        await editor._dialog.ShowAsync();
        if (!editor._editSession.IsCurrent) return new(null, "");
        return new ProfileEditorResult(editor.SavedProfile, editor.SubmittedPin);
    }

    public static async Task<ProfileEditorResult> ShowForPickerAsync(XamlRoot xamlRoot, ProfileAddSession session)
    {
        session.EnsureCurrent();
        var capabilities = session.Capabilities;
        var editor = new ProfileEditorDialog(xamlRoot, null, session.Libraries, capabilities.AvatarUploadEnabled,
            App.Services.GetRequiredService<AuthApi>(), capabilities.MaxAdvisoryAgeSupported, capabilities.RequireAdvisoryAgeSupported)
        { _addSession = session };
        editor.ConfigureRequestsPermission(capabilities.RequestsAllowedSupported);
        editor.ConfigureExcludedTags(capabilities.ExcludedTagsSupported,
            ct => session.GetCustomTagsAsync(App.Services.GetRequiredService<CatalogApi>(), ct));
        editor.ConfigureFarmAvatars(capabilities.FarmAvatarsSupported);
        using var registration = session.CancellationToken.Register(() => editor._dialog.DispatcherQueue.TryEnqueue(() => editor._dialog.Hide()));
        await editor._dialog.ShowAsync();
        return session.IsCurrent ? new(editor.SavedProfile, editor.SubmittedPin) : new(null, "");
    }

    private void InitializeValues()
    {
        _nameBox.Text = _profile?.Name ?? "";
        RefreshPinText();
        _clearPinButton.Visibility = _profile?.HasPin == true ? Visibility.Visible : Visibility.Collapsed;
        _kidsToggle.IsOn = _profile?.IsChild ?? false;
        _requestsAllowed.IsOn = _profile?.RequestsAllowed ?? true;
        _requestsAllowed.Toggled += (_, _) => { if (!_applyingKidsPreset) _requestsTouched = true; };
        _restrictLibrariesToggle.IsOn = !_isPrimary && (_profile?.LibraryRestrictionsEnabled ?? false);
        _libraryRows.Visibility = _restrictLibrariesToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

        foreach (var option in RatingOptions) _ratingBox.Items.Add(option.Label);
        // Items are display text only; the selected index maps to _ratingValues.
        _ratingBox.SelectedIndex = Math.Max(0, Array.FindIndex(RatingOptions,
            option => string.Equals(option.Value, _profile?.MaxContentRating ?? "", StringComparison.OrdinalIgnoreCase)));
        if (_profile != null && !_ratingValues.Contains(_profile.MaxContentRating, StringComparer.OrdinalIgnoreCase))
        {
            _ratingValues.Add(_profile.MaxContentRating); _ratingBox.Items.Add(SavedLimitLabel(_profile.MaxContentRating));
            _ratingBox.SelectedIndex = _ratingValues.Count - 1;
        }
        foreach (var label in AdvisoryLabels()) _advisoryBox.Items.Add(label);
        _advisoryBox.SelectedIndex = _profile?.MaxAdvisoryAge is >= 1 and <= 21 ? _profile.MaxAdvisoryAge.Value : 0;
        _requireAdvisory.IsOn = _profile?.RequireAdvisoryAge == true;
        _requireAdvisory.IsEnabled = _advisoryBox.SelectedIndex > 0;
        _advisoryBox.SelectionChanged += (_, _) => _requireAdvisory.IsEnabled = _advisoryBox.SelectedIndex > 0;
        foreach (var option in QualityOptions) _qualityBox.Items.Add(option.Label);
        _qualityBox.SelectedIndex = CanonicalQualityIndex(_profile?.MaxPlaybackQuality);
        _selectedAvatar = FarmAvatars.ParseId(_profile?.Avatar);
        _clearPinButton.Click += (_, _) =>
        {
            _clearPin = !_clearPin;
            _pinBox.IsEnabled = !_clearPin;
            if (_clearPin) _pinBox.Password = "";
            RefreshPinText();
            ClearValidation();
        };
        _restrictLibrariesToggle.Toggled += (_, _) =>
        {
            _libraryRows.Visibility = _restrictLibrariesToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            if (!_applyingKidsPreset) _libraryAccessTouched = true;
            ClearValidation();
        };
        _kidsToggle.Toggled += (_, _) => ApplyKidsPreset();
        _ratingBox.SelectionChanged += (_, _) =>
        {
            if (!_applyingKidsPreset) _contentRatingTouched = true;
        };
        _nameBox.TextChanged += (_, _) => { UpdateAvatarPreview(); ClearValidation(); };
        _pinBox.PasswordChanged += (_, _) => ClearValidation();
    }

    private FrameworkElement BuildContent()
    {
        var root = new StackPanel { MaxWidth = 720, Spacing = 20, HorizontalAlignment = HorizontalAlignment.Stretch };
        root.Children.Add(BuildProfileSection());
        root.Children.Add(BuildAccessSection());
        _validationText.Foreground = Brush("ErrorBrush", "SecondaryTextBrush");
        root.Children.Add(_validationText);

        BuildLibraryRows();

        return SiloPlayer.Helpers.ScrollbarGutter.Reserve(new ScrollViewer
        {
            MaxHeight = 690,
            Padding = new Thickness(0, 0, 8, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = root,
        });
    }

    private Border BuildProfileSection()
    {
        var section = Section("Profile", "Choose an avatar and basic details.", "web.profiles.editor.profileSection", "web.profiles.editor.profileSectionHint");
        var body = (StackPanel)section.Child;

        var basic = new Grid { ColumnSpacing = 16 };
        basic.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(208) });
        basic.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var previewBorder = new Border
        {
            Name = "ProfileAvatarPreviewRing",
            Width = 100,
            Height = 100,
            Margin = new Thickness(-2),
            CornerRadius = new CornerRadius(50),
            Background = Brush("SurfaceBrush"),
            BorderBrush = Brush("BorderBrush"),
            BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new Grid { Children = { _avatarFallback, _avatarPreview } },
        };
        _avatarFallback.Foreground = Brush("AccentTextBrush");
        var previewStack = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
        previewStack.Children.Add(new Grid { Width = 96, Height = 96, Children = { previewBorder } });
        _avatarNamePreview.TextAlignment = TextAlignment.Center;
        _avatarStatus.Foreground = Brush("SecondaryTextBrush");
        _avatarStatus.TextAlignment = TextAlignment.Center;
        previewStack.Children.Add(new StackPanel { Children = { _avatarNamePreview, _avatarStatus } });
        var previewCard = new Border { Name = "ProfileAvatarPreviewCard", CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), BorderBrush = Brush("BorderBrush"), Padding = new Thickness(20, 16, 20, 16), Child = previewStack };
        Grid.SetColumn(previewCard, 0);
        basic.Children.Add(previewCard);

        var fields = new StackPanel { Spacing = 16 };
        fields.Children.Add(Field("Name", _nameBox, "web.profiles.editor.name"));
        var pinField = new StackPanel { Spacing = 8 };
        pinField.Children.Add(_pinLabel);
        pinField.Children.Add(_pinBox);
        pinField.Children.Add(_clearPinButton);
        if (_canEditPin) fields.Children.Add(pinField);
        Grid.SetColumn(fields, 1);
        basic.Children.Add(fields);
        basic.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        basic.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        void ReflowBasic()
        {
            var narrow = (_dialog.XamlRoot?.Size.Width ?? basic.ActualWidth) < 1024;
            basic.ColumnSpacing = narrow ? 0 : 16;
            basic.ColumnDefinitions[0].Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(208);
            basic.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(fields, narrow ? 0 : 1); Grid.SetRow(fields, narrow ? 1 : 0);
            basic.RowSpacing = narrow ? 16 : 0;
        }
        basic.SizeChanged += (_, _) => ReflowBasic(); _viewportReflows.Add(ReflowBasic);
        body.Children.Add(basic);

        body.Children.Add(_presetHost);
        body.Children.Add(BuildUploadRow());
        return section;
    }

    private Border BuildAccessSection()
    {
        var section = Section("Access", "Content limits and library visibility for this profile.", "web.profiles.editor.accessSection", "web.profiles.editor.accessSectionHint");
        var body = (StackPanel)section.Child;
        body.Children.Add(ToggleRow("Kids profile", "Seeds a safer default rating and library setup.", _kidsToggle, "web.profiles.editor.kids", "web.profiles.editor.kidsHint"));

        var limits = new Grid { Name = "ProfileAccessLimits", ColumnSpacing = 16, RowSpacing = 16 };
        limits.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        limits.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        limits.Children.Add(Field("Maximum content rating", _ratingBox, "web.profiles.editor.maxContentRating"));
        if (_ageSupported)
        {
            var advisory = Field("Maximum advisory age", _advisoryBox, "web.profiles.editor.maxAdvisoryAge");
            var help = new TextBlock { FontSize = 12, LineHeight = 16, Foreground = Brush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap };
            advisory.Children.Add(help);
            var requireRow = ToggleRow("Hide titles without an advisory age",
                "Shows only titles rated at or under this age. Ages are looked up over time, so this profile may see few titles at first.", _requireAdvisory,
                "web.profiles.editor.hideWithoutAge", "web.profiles.editor.hideWithoutAgeHint");
            requireRow.BorderThickness = new Thickness(0); requireRow.Padding = new Thickness(0, 4, 0, 0);
            if (_requireAgeSupported) advisory.Children.Add(requireRow);
            void ReflowAdvisory()
            {
                requireRow.Visibility = _advisoryBox.SelectedIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
                help.Text = _requireAgeSupported && _advisoryBox.SelectedIndex > 0 && _requireAdvisory.IsOn
                    ? AppStrings.Get("web.profiles.editor.advisoryAgeHelp")
                    : AppStrings.Get("web.profiles.editor.advisoryAgeHelpFallback");
            }
            _advisoryBox.SelectionChanged += (_, _) => ReflowAdvisory(); _requireAdvisory.Toggled += (_, _) => ReflowAdvisory(); ReflowAdvisory();
            _localeRefreshers.Add(ReflowAdvisory);
            limits.Children.Add(advisory);
        }
        limits.Children.Add(Field("Maximum playback quality", _qualityBox, "web.profiles.editor.maxPlaybackQuality"));
        limits.RowDefinitions.Add(new() { Height = GridLength.Auto }); limits.RowDefinitions.Add(new() { Height = GridLength.Auto });
        void ReflowLimits()
        {
            var narrow = (_dialog.XamlRoot?.Size.Width ?? limits.ActualWidth) < 640;
            limits.ColumnSpacing = narrow ? 0 : 16;
            limits.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            while (limits.RowDefinitions.Count < limits.Children.Count) limits.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var index = 0; index < limits.Children.Count; index++)
            {
                Grid.SetColumn((FrameworkElement)limits.Children[index], narrow ? 0 : index % 2);
                Grid.SetRow((FrameworkElement)limits.Children[index], narrow ? index : index / 2);
            }
        }
        limits.SizeChanged += (_, _) => ReflowLimits(); _viewportReflows.Add(ReflowLimits);
        body.Children.Add(limits);
        _requestsAllowedRow = ToggleRow("Allow requests",
            "Lets this profile discover titles not in the library and request them. Maximum content rating limits these titles by US ratings only, and maximum advisory age does not apply to them.",
            _requestsAllowed, "web.profiles.editor.requestsAllowed", "web.profiles.editor.requestsAllowedHint");
        _requestsAllowedRow.Visibility = Visibility.Collapsed;
        if (_isPrimary)
        {
            body.Children.Add(new TextBlock { Text = "This profile sees every library your account allows. Hide libraries in Settings.", TextWrapping = TextWrapping.Wrap, Foreground = Brush("SecondaryTextBrush") });
            body.Children.Add(BuildExcludedTags());
            body.Children.Add(_requestsAllowedRow);
            return section;
        }
        var libraryGroup = new StackPanel { Spacing = 12 };
        var libraryToggle = ToggleRow("Restrict libraries", "Limit this profile to a specific set of libraries.", _restrictLibrariesToggle, "web.profiles.editor.restrictLibraries", "web.profiles.editor.restrictLibrariesHint");
        libraryToggle.BorderThickness = new Thickness(0); libraryToggle.Padding = new Thickness(0);
        libraryGroup.Children.Add(libraryToggle); libraryGroup.Children.Add(_libraryRows);
        body.Children.Add(new Border { BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12), Child = libraryGroup });
        body.Children.Add(BuildExcludedTags());
        body.Children.Add(_requestsAllowedRow);
        body.Children.Add(BuildAllowanceManagement());
        return section;
    }

    private FrameworkElement BuildUploadRow()
    {
        var panel = new StackPanel { Spacing = 8 };
        if (!_avatarUploadEnabled)
        {
            var unavailable = new StackPanel { Spacing = 4 };
            unavailable.Children.Add(RetainedLabel(new TextBlock { FontSize = 14, LineHeight = 20, FontWeight = FontWeights.Medium }, "web.profiles.editor.uploadsUnavailable"));
            unavailable.Children.Add(RetainedLabel(new TextBlock
            {
                Text = AppStrings.Get("web.profiles.editor.uploadsUnavailableHint"),
                FontSize = 12,
                Foreground = Brush("SecondaryTextBrush"),
                TextWrapping = TextWrapping.Wrap,
            }, "web.profiles.editor.uploadsUnavailableHint"));
            panel.Children.Add(new Border
            {
                BorderBrush = Brush("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 12, 16, 12),
                Child = unavailable,
            });
            return panel;
        }

        panel.Children.Add(Label("Custom upload", "web.profiles.editor.customUpload"));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var choose = new Button { Content = "Choose image", Padding = new Thickness(12, 6, 12, 6) };
        _removeAvatarButton.Click += (_, _) => RemoveAvatarUpload();
        choose.Click += async (_, _) => await PickAvatarAsync();
        row.Children.Add(choose);
        row.Children.Add(_removeAvatarButton);
        panel.Children.Add(row);
        return panel;
    }

    /// <summary>Drops the chosen file; with none chosen, marks the stored upload for removal.</summary>
    private void RemoveAvatarUpload()
    {
        if (_saving) return;
        var pending = _avatarFileBytes != null;
        ClearPendingUpload();
        if (!pending && KeepsUpload) _avatarChanged = true;
        UpdateAvatarPreview();
    }

    private void SetAvatarRead(object? read)
    {
        _avatarRead = read;
        _dialog.IsPrimaryButtonEnabled = read == null && !_saving;
    }

    private void ClearPendingUpload()
    {
        SetAvatarRead(null);
        _avatarFileBytes = null;
        _avatarFileName = null;
        _avatarContentType = null;
        _avatarFileImage = null;
    }

    private bool KeepsUpload => !_avatarChanged && _profile?.AvatarSource == "upload";

    /// <summary>The farm pictures, only on a server that accepts them (official #6220).</summary>
    private void ConfigureFarmAvatars(bool supported)
    {
        _farmAvatarsConfigured = true;
        _presetHost.Children.Clear();
        _avatarPicker = null;
        _presetHost.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        if (supported)
        {
            _avatarPicker = new FarmAvatarPicker(App.Services.GetRequiredService<SiloApiClient>(), _selectedAvatar);
            _avatarPicker.Pressed += SelectAvatar;
            _avatarPicker.CatalogChanged += UpdateAvatarPreview;
            _presetHost.Children.Add(_avatarPicker.Root);
        }
        UpdateAvatarPreview();
    }

    /// <summary>A press chooses the icon and drops a pending upload; pressing the chosen one again leaves initials.</summary>
    private void SelectAvatar(FarmAvatar avatar)
    {
        if (_saving) return;
        var hadFile = _avatarFileBytes != null || _avatarRead != null;
        ClearPendingUpload();
        _avatarChanged = true;
        _selectedAvatar = !hadFile && _selectedAvatar == avatar.Id ? "" : avatar.Id;
        UpdateAvatarPreview();
    }
    private void BuildLibraryRows()
    {
        _libraryRows.Children.Clear();
        _libraryChecks.Clear();
        if (_libraries.Count == 0)
        {
            _libraryRows.Children.Add(RetainedLabel(new TextBlock { Foreground = Brush("SecondaryTextBrush") }, "web.profiles.noLibraries"));
        }

        var allowed = (_profile?.AllowedLibraryIds ?? []).ToHashSet();
        foreach (var library in _libraries)
        {
            var toggle = new ToggleSwitch
            {
                IsOn = allowed.Contains(library.Id),
            };
            // The switch is named for its library (official #5120).
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, library.Name);
            _libraryChecks[library.Id] = toggle;
            var (name, help) = AddRow(toggle);
            name.Text = library.Name;
            help.Text = SiloPlayer.Core.Services.Admin.AdminLibraryPresentation.TypeLabel(library.Type);
        }

        // A missing catalog row is not a decision to remove a saved restriction.
        if (!_restrictLibrariesToggle.IsOn) return;
        _unavailableLibraryIds = allowed.Except(_libraryChecks.Keys).ToArray();
        var count = _unavailableLibraryIds.Length;
        if (count > 0)
        {
            _keepUnavailableLibraries.IsOn = true;
            var (name, help) = AddRow(_keepUnavailableLibraries);
            name.TextWrapping = help.TextWrapping = TextWrapping.Wrap;
            RetainedLabel(help, "web.profiles.librarySelect.unavailableHelp");
            void RefreshCount()
            {
                name.Text = AppStrings.Get("web.profiles.librarySelect.unavailable",
                    new Dictionary<string, object?> { ["count"] = count, ["count_text"] = count.ToString("N0", AppStrings.FormatCulture) });
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_keepUnavailableLibraries, name.Text);
            }
            RefreshCount();
            _localeRefreshers.Add(RefreshCount);
        }

        (TextBlock Name, TextBlock Help) AddRow(ToggleSwitch toggle)
        {
            toggle.Toggled += (_, _) =>
            {
                if (!_applyingKidsPreset) _libraryAccessTouched = true;
                ClearValidation();
            };

            var labels = new StackPanel { Spacing = 1 };
            var name = new TextBlock { FontSize = 14, LineHeight = 20, FontWeight = FontWeights.Medium };
            var help = new TextBlock
            {
                FontSize = 12,
                LineHeight = 16,
                Foreground = Brush("SecondaryTextBrush"),
            };
            labels.Children.Add(name);
            labels.Children.Add(help);
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(labels);
            Grid.SetColumn(toggle, 1);
            row.Children.Add(toggle);
            _libraryRows.Children.Add(new Border
            {
                BorderBrush = Brush("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 8, 12, 8),
                Child = row,
            });
            return (name, help);
        }
    }

    private IEnumerable<int> SelectedLibraryIds() => _libraryChecks.Where(pair => pair.Value.IsOn).Select(pair => pair.Key)
        .Concat(_keepUnavailableLibraries.IsOn ? _unavailableLibraryIds : []);

    private async Task PickAvatarAsync()
    {
        if (_saving) return;
        var picker = new FileOpenPicker();
        foreach (var extension in new[] { ".jpg", ".jpeg", ".png", ".webp" })
            picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(
            picker,
            WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance!));
        StorageFile? file = await picker.PickSingleFileAsync();
        if (file == null) return;
        await ReadAvatarFileAsync(file);
    }

    /// <summary>
    /// Reads the chosen file. A farm picture pressed, a removal or another file chosen while it is still being read is the
    /// newer choice, and this one is dropped.
    /// </summary>
    private async Task ReadAvatarFileAsync(StorageFile file)
    {
        if (_saving) return;
        var read = new object();
        SetAvatarRead(read);
        try
        {
            // The server refuses larger avatars; do not read and upload them first.
            var size = (await file.GetBasicPropertiesAsync()).Size;
            if (!ReferenceEquals(_avatarRead, read)) return;
            if (size > ProfileAvatarLimits.MaximumBytes)
            {
                ShowValidation(ProfileAvatarLimits.OversizeMessage);
                return;
            }

            var buffer = await FileIO.ReadBufferAsync(file);
            if (!ReferenceEquals(_avatarRead, read)) return;
            await UseAvatarFileAsync(file.Name, buffer.ToArray(),
                string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_avatarRead, read)) ShowValidation(ex.DisplayMessage());
        }
        finally
        {
            if (ReferenceEquals(_avatarRead, read)) SetAvatarRead(null);
        }
    }

    /// <summary>Holds a picture to upload after the profile saves; the stored choice stays until then.</summary>
    private async Task UseAvatarFileAsync(string name, byte[] bytes, string contentType)
    {
        _avatarFileBytes = bytes;
        _avatarFileName = name;
        _avatarContentType = contentType;
        _avatarFileImage = null;
        UpdateAvatarPreview();
        var image = new BitmapImage { DecodePixelWidth = 192 };
        try
        {
            using var stream = new MemoryStream(bytes);
            await image.SetSourceAsync(stream.AsRandomAccessStream());
        }
        // A file Windows cannot draw still uploads; the server is the judge of it.
        catch (Exception) { return; }
        if (!ReferenceEquals(_avatarFileBytes, bytes)) return;
        _avatarFileImage = image;
        UpdateAvatarPreview();
    }

    private async void SaveButton_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_saving || _avatarRead != null) return;
        // Captured picker saves use args.Cancel and manual pending state. A
        // WinUI primary-click deferral blocks the Cancel button until it ends.
        var deferral = _addSession == null ? args.GetDeferral() : null;
        try
        {
            if (_addSession?.CreatedProfile == null && !Validate()) return;
            _saving = true;
            sender.IsPrimaryButtonEnabled = false;
            sender.PrimaryButtonText = AppStrings.Get("web.profiles.editor.saving");

            var avatar = _avatarFileBytes != null && _avatarFileName != null
                ? new ProfileAvatarUpload(_avatarFileName, _avatarFileBytes, _avatarContentType ?? "application/octet-stream") : null;
            // A stored upload left without a replacement is removed through its own operation.
            var deleteUpload = _profile?.AvatarSource == "upload" && _avatarChanged &&
                avatar == null && _selectedAvatar.Length == 0;
            var preset = avatar == null && _selectedAvatar.Length > 0 ? "preset:" + _selectedAvatar : null;
            var request = new CreateProfileRequest
            {
                Name = _nameBox.Text.Trim(),
                // A new profile sends its preset. An edit omits the avatar unless it was changed here ("" clears it), and
                // leaves a stored one in place when a chosen file replaces it by the upload that follows.
                Avatar = _profile == null ? preset
                    : avatar != null || deleteUpload || !_avatarChanged ? null : preset ?? "",
                Pin = !_canEditPin ? null : _clearPin ? "" : string.IsNullOrWhiteSpace(_pinBox.Password) ? null : _pinBox.Password,
                IsChild = _kidsToggle.IsOn,
                MaxContentRating = _ratingValues[Math.Max(0, _ratingBox.SelectedIndex)],
                MaxAdvisoryAgeSupported = _ageSupported, RequireAdvisoryAgeSupported = _requireAgeSupported,
                MaxAdvisoryAge = _advisoryBox.SelectedIndex > 0 ? _advisoryBox.SelectedIndex : null,
                RequireAdvisoryAge = _requireAdvisory.IsOn,
                RequestsAllowedSupported = _requestsAllowedSupported, RequestsAllowed = _requestsAllowed.IsOn,
                ExcludedTagsSupported = _excludedTagsSupported, ExcludedTags = ExcludedTagsWrite(),
                MaxPlaybackQuality = QualityOptions[Math.Max(0, _qualityBox.SelectedIndex)].Value,
                IsPrimary = _isPrimary,
                LibraryRestrictionsEnabled = !_isPrimary && _restrictLibrariesToggle.IsOn,
                AllowedLibraryIds = !_isPrimary && _restrictLibrariesToggle.IsOn
                    ? SelectedLibraryIds().Order().ToList()
                    : [],
            };

            if (_addSession != null)
            {
                var created = await _addSession.SaveAsync(request, avatar);
                _addSession.EnsureCurrent();
                SavedProfile = created; SubmittedPin = request.Pin ?? "";
                App.Services.GetRequiredService<SiloPlayer.Services.ToastService>().Success("Profile created");
                _saving = false; sender.Hide(); return;
            }

            if (_profile != null && request.ExcludedTags != null && !await _editSession.ExclusionsUnchangedAsync(_profile))
            {
                ShowValidation(AppStrings.Get("web.profiles.excludedTags.conflict",
                    fallback: "Tag restrictions changed elsewhere. Close and reopen this profile to review them before saving."));
                _validationText.UpdateLayout();
                _validationText.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                sender.IsPrimaryButtonEnabled = true;
                sender.PrimaryButtonText = AppStrings.Get("web.profiles.editor.save");
                return;
            }
            var saved = await _editSession.SaveAsync(_profile?.Id, request);
            var toast = App.Services.GetRequiredService<SiloPlayer.Services.ToastService>();
            toast.Success(_profile == null ? "Profile created" : "Profile updated");

            if (avatar != null)
            {
                try
                {
                    saved = await _editSession.UploadProfileAvatarAsync(saved.Id, avatar.FileName, avatar.Bytes, avatar.ContentType);
                    toast.Success("Avatar updated");
                }
                catch (Exception ex) when (_editSession.IsCurrent)
                {
                    toast.Error(string.IsNullOrWhiteSpace(ex.Message) ? "Failed to upload avatar" : ex.Message);
                }
            }
            else if (deleteUpload)
            {
                try
                {
                    saved = await _editSession.DeleteProfileAvatarAsync(saved);
                    toast.Success("Avatar removed");
                }
                catch (Exception ex) when (_editSession.IsCurrent)
                {
                    toast.Error(string.IsNullOrWhiteSpace(ex.Message) ? "Failed to remove avatar" : ex.Message);
                }
            }

            SavedProfile = saved;
            SubmittedPin = request.Pin ?? "";
            _saving = false;
            sender.Hide();
        }
        catch (Exception ex)
        {
            if (_addSession is { IsCurrent: false }) { sender.Hide(); return; }
            if (_addSession == null && !_editSession.IsCurrent) { _saving = false; sender.Hide(); return; }
            if (_addSession?.CreatedProfile != null)
            {
                ShowValidation("Profile created, but the avatar could not be uploaded. Retry the avatar upload or cancel to keep the profile.");
                sender.IsPrimaryButtonEnabled = true; sender.PrimaryButtonText = "Retry avatar";
                if (sender.Content is Control content) content.IsEnabled = false;
                return;
            }
            ShowValidation(ex.DisplayMessage());
            sender.IsPrimaryButtonEnabled = true;
            sender.PrimaryButtonText = AppStrings.Get("web.profiles.editor.save");
        }
        finally
        {
            _saving = false;
            deferral?.Complete();
        }
    }

    private bool Validate()
    {
        if (string.IsNullOrWhiteSpace(_nameBox.Text))
        {
            ShowValidation(AppStrings.Get("web.profiles.editor.nameRequired"));
            return false;
        }
        if (!_clearPin && _pinBox.Password.Length > 0 && (_pinBox.Password.Length != 4 || _pinBox.Password.Any(ch => !char.IsDigit(ch))))
        {
            ShowValidation(AppStrings.Get("web.profiles.editor.pinInvalid"));
            return false;
        }
        if (!_isPrimary && _restrictLibrariesToggle.IsOn && !SelectedLibraryIds().Any())
        {
            ShowValidation(AppStrings.Get("web.profiles.editor.librariesRequired"));
            return false;
        }
        if (!ValidateExcludedTags()) return false;
        _validationText.Visibility = Visibility.Collapsed;
        return true;
    }

    private void ApplyKidsPreset()
    {
        _applyingKidsPreset = true;
        try
        {
            if (_kidsToggle.IsOn)
            {
                if (!_requestsTouched) _requestsAllowed.IsOn = false;
                if (!_contentRatingTouched && _ratingBox.SelectedIndex == 0) _ratingBox.SelectedIndex = 2;
                if (!_isPrimary && !_libraryAccessTouched && !_restrictLibrariesToggle.IsOn)
                {
                    _restrictLibrariesToggle.IsOn = true;
                    foreach (var check in _libraryChecks.Values) check.IsOn = false;
                }
                return;
            }

            _ratingBox.SelectedIndex = 0;
            _qualityBox.SelectedIndex = 0;
            // Only a library-access choice may discard unavailable selections.
            if (!_keepUnavailableLibraries.IsOn)
            {
                _restrictLibrariesToggle.IsOn = false;
                foreach (var check in _libraryChecks.Values) check.IsOn = false;
            }
            _contentRatingTouched = false;
            _libraryAccessTouched = false;
            _requestsAllowed.IsOn = true; _requestsTouched = false;
        }
        finally
        {
            _applyingKidsPreset = false;
        }
    }

    private void UpdateAvatarPreview()
    {
        if (!_farmAvatarsConfigured) return;
        _avatarNamePreview.Text = string.IsNullOrWhiteSpace(_nameBox.Text) ? AppStrings.Get("web.profiles.editor.preview") : _nameBox.Text.Trim();
        var pending = _avatarFileBytes != null;
        var chosen = _avatarPicker?.Find(_selectedAvatar) ?? FarmAvatars.Find(_selectedAvatar);
        _avatarPicker?.Show(_selectedAvatar, hint: !KeepsUpload && !pending, pendingUpload: pending);
        _removeAvatarButton.Visibility = pending || KeepsUpload ? Visibility.Visible : Visibility.Collapsed;

        ImageSource? picture = null;
        if (pending)
        {
            picture = _avatarFileImage;
            _avatarStatus.Text = AppStrings.Get("web.profiles.editor.customUploadSelected", fallback: "Custom upload selected");
        }
        else if (chosen != null || (!_avatarChanged && !string.IsNullOrWhiteSpace(_profile?.AvatarUrl)))
        {
            var client = App.Services.GetRequiredService<SiloApiClient>();
            var stored = _avatarChanged ? null : client.ResolveServerUrl(_profile?.AvatarUrl);
            var address = FarmAvatarPicker.PreviewUrl(_avatarPicker, client.BaseUrl, _selectedAvatar, chosen, stored);
            if (address != null)
                picture = RemoteImageConverter.Convert(address, typeof(ImageSource), chosen == null ? null! : 96d, "") as ImageSource;
            _avatarStatus.Text = chosen?.Label ?? AppStrings.Get(KeepsUpload ? "web.profiles.editor.customUpload" : "web.profiles.editor.avatarAlt");
        }
        else
        {
            _avatarStatus.Text = AppStrings.Get("web.profiles.editor.initialsFallback");
        }

        FarmAvatarPicker.ShowPreview(_avatarPreview, picture, _avatarFallback, _avatarPicker);
        _avatarFallback.Text = AvatarInitials.One(_nameBox.Text);
    }
    private void ShowValidation(string message)
    {
        _validationText.Text = message;
        _validationText.Visibility = Visibility.Visible;
    }

    private void ClearValidation()
    {
        _validationText.Visibility = Visibility.Collapsed;
    }

    // English titles keep the section's stable element Name; keys supply the displayed text.
    private static Border Section(string title, string description, string titleKey, string descriptionKey)
    {
        var stack = new StackPanel { Spacing = 16 };
        var heading = new StackPanel { Spacing = 4 };
        heading.Children.Add(new TextBlock { Text = title, FontSize = 14, LineHeight = 20, FontWeight = FontWeights.SemiBold }.Keyed(titleKey));
        heading.Children.Add(new TextBlock { Text = description, FontSize = 14, LineHeight = 20, Foreground = Brush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap }.Keyed(descriptionKey));
        stack.Children.Add(heading);
        return new Border
        {
            Name = $"ProfileEditor{title}Section",
            BorderBrush = Brush("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16),
            Child = stack,
        };
    }

    private static StackPanel Field(string label, Control control, string key)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(Label(label, key));
        stack.Children.Add(control);
        return stack;
    }

    private static TextBlock Label(string text, string key) => new TextBlock
    {
        Text = text,
        FontSize = 14,
        Height = 14,
        LineHeight = 14,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        FontWeight = FontWeights.Medium,
    }.Keyed(key);

    private static Border ToggleRow(string title, string description, ToggleSwitch toggle, string titleKey, string descriptionKey)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(Label(title, titleKey));
        text.Children.Add(new TextBlock { Text = description, FontSize = 12, Foreground = Brush("SecondaryTextBrush"), TextWrapping = TextWrapping.Wrap }.Keyed(descriptionKey));
        grid.Children.Add(text);
        Grid.SetColumn(toggle, 1);
        grid.Children.Add(toggle);
        return new Border
        {
            BorderBrush = Brush("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8, 12, 8),
            Child = grid,
        };
    }

    private static Brush Brush(string key, string? fallback = null)
    {
        if (Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush)
            return brush;
        if (fallback != null && Application.Current.Resources.TryGetValue(fallback, out value) && value is Brush fallbackBrush)
            return fallbackBrush;
        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    private static int CanonicalQualityIndex(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "2160p" or "4k" or "uhd" or "4320p" => 2,
        "1080p" or "720p" or "480p" or "standard" => 1,
        _ => 0,
    };

}

public sealed record ProfileEditorResult(Profile? Profile, string Pin)
{
    public bool ProfileMissing { get; init; }
}
