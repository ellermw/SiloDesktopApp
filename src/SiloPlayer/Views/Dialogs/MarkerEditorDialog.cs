using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Messaging;
using SiloPlayer.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using System.Text.Json;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class MarkerEditorDialog : ItemScopedDialog
{
    private readonly Dictionary<string, (TextBox Start, TextBox End, Button Clear)> _fields = [];
    private JsonElement _original;
    private long? _displayedFileId;
    private bool _explicitTitleEdit;
    private readonly MediaMarkerApi _api;
    private readonly StackPanel _history = new() { Spacing = 0 };
    private readonly StackPanel _historySection = new() { Spacing = 8 };
    private readonly Button _editTitleMarkers = new()
    {
        Content = AppStrings.Get("desktop.markers.editTitleInstead", fallback: "Edit markers for the whole title instead"),
        Visibility = Visibility.Collapsed,
    };
    private readonly CheckBox _confirmTitleSave = new()
    {
        Content = Text(AppStrings.Get("desktop.markers.confirmTitleSave", fallback: "This server can’t save to a specific file. I agree to update the title’s first accessible version at save time, even if it differs from the displayed version.")),
        Visibility = Visibility.Collapsed,
    };
    public MarkerEditorDialog(string id) : this(id, [], null, null) { }

    public MarkerEditorDialog(string id, IReadOnlyList<FileVersion> versions, IReadOnlyList<PlaybackVariant>? variants, int? defaultFileId)
        : base(id, "Edit markers", "Set intro, recap, credits, and preview times. Use m:ss or h:mm:ss; leave both fields empty to remove a marker. Removed markers stay absent through detection and rescans until you set them again.", 672, "Save", AuthorizationPolicy.CanEditMarkers)
    {
        KeyHeading("web.markers.editTitle", "web.markers.dialog.description", "common.save");
        ConfigureVersionPicker(versions, variants, defaultFileId);
        // A ContentDialog's template can be detached from the popup tree.
        // Size the realized content directly, including single-file editors.
        Body.Loaded += (_, _) =>
        {
            if (App.Services.GetService<AccessibilityService>() is not { } typography) return;
            typography.ApplySaved(Body);
            if (Title is FrameworkElement heading) typography.ApplySaved(heading);
        };
        Opened += (_, _) => App.Services.GetService<AccessibilityService>()?.ApplySaved(this);
        Body.Children.Add(_editTitleMarkers);
        _editTitleMarkers.Click += async (_, _) =>
        {
            if (_editTitleMarkers.Visibility != Visibility.Visible || Busy || !CanAct) return;
            _selectedFileId = null;
            _explicitTitleEdit = true;
            if (_versionRow != null) _versionRow.Visibility = Visibility.Collapsed;
            // Start a new revision so late history cannot replace the resolved file's history.
            await LoadSafelyAsync();
        };
        Body.Children.Add(_confirmTitleSave);
        _api = new(Client); var rows = new StackPanel { Spacing = 12, Margin = new Thickness(0, 4, 0, 4) };
        foreach (var kind in MarkerEditPlan.Kinds)
        {
            var row = new Grid { ColumnSpacing = 8 };
            foreach (var width in new[] { new GridLength(88), new GridLength(1, GridUnitType.Star), new GridLength(1, GridUnitType.Star), new GridLength(36) }) row.ColumnDefinitions.Add(new() { Width = width });
            var label = Text(MarkerEditPlan.Label(kind)); label.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(label);
            var start = Input(kind, "start"); var end = Input(kind, "end");
            var clear = new Button { Content = WebUiIcon.Create("trash-2", 16), Width = 36, Height = 36, MinWidth = 0, MinHeight = 0, Padding = new Thickness(10), Style = (Style)Application.Current.Resources["GhostButtonStyle"] };
            AutomationProperties.SetName(clear, AppStrings.Get("web.markers.dialog.clearLabel", new Dictionary<string, object?> { ["kind"] = MarkerEditPlan.Label(kind) }, "Clear " + MarkerEditPlan.Label(kind))); clear.Click += (_, _) => { start.Text = end.Text = ""; Status.Text = ""; };
            Grid.SetColumn(start, 1); Grid.SetColumn(end, 2); Grid.SetColumn(clear, 3); row.Children.Add(start); row.Children.Add(end); row.Children.Add(clear); rows.Children.Add(row); _fields.Add(kind, (start, end, clear));
        }
        Body.Children.Add(rows);
        _historySection.Children.Add(Text(AppStrings.Get("web.markers.history.title", fallback: "Recent changes"))); _historySection.Children.Add(SiloPlayer.Helpers.ScrollbarGutter.Reserve(new ScrollViewer { Content = _history, MaxHeight = 192, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }));
        Body.Children.Add(new Border { Child = _historySection, BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 12, 0, 0), Visibility = AuthorizationPolicy.IsActingAdmin(Auth) ? Visibility.Visible : Visibility.Collapsed });
    }
    private TextBox Input(string kind, string edge)
    {
        var input = new TextBox { PlaceholderText = edge, Height = 36, MinHeight = 0, MinWidth = 0, FontSize = 14, Padding = new Thickness(12, 6, 12, 6) };
        AutomationProperties.SetName(input, MarkerEditPlan.Label(kind) + " " + edge); input.TextChanged += (_, _) => { if (Ready) Status.Text = ""; }; return input;
    }
    protected override async Task LoadAsync()
    {
        var revision = LoadRevision;
        var fileId = _selectedFileId;
        _editTitleMarkers.Visibility = Visibility.Collapsed;
        _confirmTitleSave.Visibility = Visibility.Collapsed;
        _confirmTitleSave.IsChecked = false;
        _original = default;
        _displayedFileId = null;
        foreach (var field in _fields.Values) field.Start.Text = field.End.Text = "";
        _history.Children.Clear();
        if (fileId.HasValue && AuthorizationPolicy.IsActingAdmin(Auth)) _ = LoadHistoryAsync(fileId, revision);
        JsonElement markers;
        try
        {
            markers = fileId is int file
                ? await _api.GetFileMarkersAsync(Context, file, Lifetime.Token)
                : await _api.GetMarkersAsync(Context, ItemId, Lifetime.Token);
        }
        catch (ApiException error) when (fileId.HasValue && error.StatusCode == 404)
        {
            if (revision != LoadRevision) return;
            RequireAuthority();
            // A 404 can mean the selected file is gone, not that the route is unsupported.
            _editTitleMarkers.Visibility = Visibility.Visible;
            throw new InvalidOperationException(AppStrings.Get("desktop.markers.versionLoadFailed",
                fallback: "Could not load markers for the selected version."), error);
        }
        if (revision != LoadRevision) return;
        RequireAuthority();
        _displayedFileId = MarkerEditPlan.DisplayedFileId(markers, fileId);
        if (_displayedFileId == null)
        {
            if (fileId.HasValue || markers.ValueKind != JsonValueKind.Object ||
                (markers.TryGetProperty("file_id", out var id) && id.ToString() != "0"))
                throw new InvalidOperationException(AppStrings.Get("web.markers.dialog.loadFailed", fallback: "Failed to load markers."));
            if (!_explicitTitleEdit)
            {
                _editTitleMarkers.Visibility = Visibility.Visible;
                throw new InvalidOperationException(AppStrings.Get("desktop.markers.noFileIdentity",
                    fallback: "This server didn’t identify a version. Saving will update the title’s first accessible version at save time."));
            }
        }
        if (!fileId.HasValue)
        {
            var scope = _displayedFileId is long resolved ? ResolvedVersionLabel(resolved) :
                AppStrings.Get("desktop.markers.itemScope", fallback: "You’re editing the title’s marker settings, not the selected version’s.");
            var scopeText = Text(scope, muted: true);
            Body.Children.Insert(Body.Children.IndexOf(Status), scopeText);
            App.Services.GetService<AccessibilityService>()?.ApplySavedToNew(scopeText);
            if (AuthorizationPolicy.IsActingAdmin(Auth)) _ = LoadHistoryAsync(_displayedFileId, revision);
        }
        _original = markers;
        foreach (var (kind, field) in _fields)
        {
            var segment = _original.TryGetProperty(kind, out var marker) ? marker : default;
            field.Start.Text = MarkerEditPlan.Format(MarkerEditPlan.Edge(segment, "start")); field.End.Text = MarkerEditPlan.Format(MarkerEditPlan.Edge(segment, "end"));
        }
    }
    private string ResolvedVersionLabel(long fileId)
    {
        var id = fileId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var label = AppStrings.Get("web.detail.versions.fileIdFallback", new Dictionary<string, object?> { ["id"] = id }, $"File {id}");
        var version = _versionPicker?.Items.OfType<ComboBoxItem>().Select(item => item.Tag).OfType<FileVersion>()
            .FirstOrDefault(file => file.FileId == fileId);
        return string.IsNullOrWhiteSpace(version?.FileName) ? label : label + " · " + version.FileName;
    }
    private async Task LoadHistoryAsync(long? fileId, long revision)
    {
        _history.Children.Clear(); _history.Children.Add(Text(AppStrings.Get("web.item.menu.loading", fallback: "Loading…"), 13, true));
        var typography = App.Services.GetService<AccessibilityService>();
        typography?.ApplySavedToNew(_history);
        try
        {
            var response = fileId is long file
                ? await _api.GetFileHistoryAsync(Context, file, Lifetime.Token)
                : await _api.GetHistoryAsync(Context, ItemId, Lifetime.Token);
            if (revision != LoadRevision || !AuthorizationPolicy.IsActingAdmin(Auth)) return;
            RequireAuthority();
            _history.Children.Clear(); foreach (var row in response.GetProperty("history").EnumerateArray())
            {
                string Value(string key) => row.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : "";
                var created = DateTimeOffset.TryParse(Value("created_at"), out var time) ? DateTimeDisplay.FormatShortDateTime(time) : Value("created_at");
                string Range(string key) { var marker = row.TryGetProperty(key, out var value) ? value : default; var start = MarkerEditPlan.Edge(marker, "start"); var end = MarkerEditPlan.Edge(marker, "end"); return start == null || end == null ? "none" : MarkerEditPlan.Format(start) + "-" + MarkerEditPlan.Format(end); }
                var segment = Value("segment"); var label = MarkerEditPlan.Kinds.Contains(segment) ? MarkerEditPlan.Label(segment) : segment;
                var content = new Grid { ColumnSpacing = 4, RowSpacing = 4, Padding = new Thickness(0, 8, 0, 8) };
                var narrow = (XamlRoot?.Size.Width ?? 900) < 640;
                content.ColumnDefinitions.Add(new() { Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(128) });
                content.ColumnDefinitions.Add(new() { Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star) });
                content.RowDefinitions.Add(new() { Height = GridLength.Auto }); if (narrow) content.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var identity = new StackPanel(); identity.Children.Add(Text(created, 12, true)); identity.Children.Add(Text(Value("username") is { Length: > 0 } user ? user : AppStrings.Get("web.markers.history.unknownUser", fallback: "Unknown user"), 12, true)); content.Children.Add(identity);
                var detail = new StackPanel(); var action = Text((Value("action") == "clear" ? "Cleared " : "Set ") + label); action.FontWeight = Microsoft.UI.Text.FontWeights.Medium; detail.Children.Add(action);
                var range = Text(Range("before") + " -> " + Range("after"), 12, true); range.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"); detail.Children.Add(range); Grid.SetColumn(detail, narrow ? 0 : 1); Grid.SetRow(detail, narrow ? 1 : 0); content.Children.Add(detail);
                _history.Children.Add(new Border { Child = content, BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1) });
            }
            if (_history.Children.Count == 0) _history.Children.Add(Text(AppStrings.Get("web.markers.history.empty", fallback: "No marker edits recorded."), 14, true));
        }
        catch (OperationCanceledException) { }
        catch { if (revision == LoadRevision && CanAct) { _history.Children.Clear(); _history.Children.Add(Text("Could not load recent changes.", 13, true)); } }
        finally
        {
            if (revision == LoadRevision && CanAct) typography?.ApplySavedToNew(_history);
        }
    }
    private async Task<long?> SaveTargetAsync()
    {
        if (_displayedFileId is long resolved)
        {
            if (_selectedFileId.HasValue) return resolved;
            // Probe with a read, never a PUT. A missing version has a structured API error;
            // only a bare route 404 can indicate a title-only server.
            try
            {
                var current = await _api.GetFileMarkersAsync(Context, resolved, Lifetime.Token);
                if (MarkerEditPlan.DisplayedFileId(current, null) == resolved) return resolved;
            }
            catch (ApiException error) when (error is { StatusCode: 404, ErrorCode: "unknown", ProblemType: null })
            {
                // Don't redirect edits if the title now resolves to a different file.
                RequireAuthority();
                var current = await _api.GetMarkersAsync(Context, ItemId, Lifetime.Token);
                if (MarkerEditPlan.DisplayedFileId(current, null) == resolved) return null;
            }
        }
        else if (_explicitTitleEdit) return null;
        throw new InvalidOperationException(AppStrings.Get("web.markers.saveFailed", fallback: "Failed to save markers"));
    }
    protected override async Task SubmitAsync()
    {
        RequireAuthority();
        var plan = MarkerEditPlan.Build(_original, _fields.ToDictionary(pair => pair.Key, pair => (pair.Value.Start.Text, pair.Value.End.Text)));
        if (plan.Count > 0)
        {
            var target = await SaveTargetAsync();
            RequireAuthority();
            // An item PUT resolves the file again, even if the verification GET matched.
            if (target == null && _displayedFileId.HasValue && _confirmTitleSave.IsChecked != true)
            {
                Status.Text = "";
                _confirmTitleSave.Visibility = Visibility.Visible;
                _confirmTitleSave.StartBringIntoView();
                return;
            }
            if (target is long file) await _api.SetFileMarkersAsync(Context, file, plan, Lifetime.Token);
            else await _api.SetMarkersAsync(Context, ItemId, plan, Lifetime.Token);
            // An accepted write retires cached markers even if dialog authority was revoked.
            if (Client.IsCurrentContext(Context))
                WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.ItemMetadataRefreshed, ItemId, context: Context));
            RequireAuthority(); HasSaved = true;
        }
        // Hide after the command deferral releases the pending-close guard.
        DispatcherQueue.TryEnqueue(Hide);
    }
    protected override void SetEditing(bool enabled)
    {
        _confirmTitleSave.IsEnabled = enabled;
        foreach (var field in _fields.Values) field.Start.IsEnabled = field.End.IsEnabled = field.Clear.IsEnabled = enabled;
        if (_versionPicker != null) _versionPicker.IsEnabled = _selectedFileId.HasValue && !Busy && CanAct;
    }
}
