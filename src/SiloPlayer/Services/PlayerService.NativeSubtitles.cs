using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Services.PlaybackMenus;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    // This presentation draft never replaces the backend's selection owner.
    private sealed record NativeSubtitlePending(NativeMenuOwner Owner, int Index);
    private NativeSubtitlePending? _nativeSubtitlePending;
    private int ExecutedSubtitleIndex => _playbackManager?.CurrentSession?.MediaFileId == _executedSubtitleFileId
        ? _executedSubtitleTrack?.Index ?? -1 : -1;
    private ContentDialog? _nativeSubtitleDialog;
    private async Task HandoffNativeSubtitleDialogAsync(string action, PlaybackMenuRequest request, PlaybackUiSnapshot owner, Func<bool> canOpen)
    {
        try
        {
            if (!owner.IsCurrent() || !canOpen()) return;
            if (action == "add") await ShowSubtitleSearchDialogAsync(request);
            else if (action == "appearance") await ShowSubtitleAppearanceDialogAsync(request);
            else await ShowSubtitleAiDialogAsync(request);
        }
        catch (Exception)
        {
            if (owner.IsCurrent()) ShowNotice("Subtitle tool unavailable", "Please try opening the subtitle tool again.", "error");
        }
        finally
        {
            // Early refusal and exceptions must complete the same handshake as
            // an opened dialog. A duplicate scoped completion is ignored by Lua.
            NotifySubtitleDialogClosed(owner, request);
        }
    }
    private async Task ShowOwnedSubtitleDialogAsync(ContentDialog dialog, PlaybackUiSnapshot owner, IntPtr hwnd)
    {
        if (!owner.IsCurrent()) return;
        _nativeSubtitleDialog = dialog;
        var watch = _nativeMenuDispatcher!.CreateTimer();
        watch.Interval = TimeSpan.FromMilliseconds(100);
        watch.Tick += (_, _) => { if (!owner.IsCurrent()) dialog.Hide(); };
        watch.Start();
        try { await PlaybackDialogHost.ShowContentDialogAsync(dialog, PlaybackDialogHost.IsForegroundOwnedBy(hwnd)); }
        finally
        {
            watch.Stop();
            if (ReferenceEquals(_nativeSubtitleDialog, dialog)) _nativeSubtitleDialog = null;
        }
    }

    private Action<string>? _nativeSubtitleAction;
    private sealed record NativeSubtitleAiCapability(PlaybackAuthorityScope Authority,
        SiloPlayer.Core.Api.ApiIdentityContext Context, PlaybackStartResponse? Session, long FileGeneration,
        bool CanTranslateTrack, bool CanTranscribeAudio)
    {
        public string Mode => CanTranslateTrack ? "translate" : CanTranscribeAudio ? "generate" : "";
    }
    private NativeSubtitleAiCapability? _nativeSubtitleAiCapability;
    private string NativeSubtitleAiMode => _tvProgram == null && _nativeSubtitleAiCapability is { } capability &&
        ReferenceEquals(capability.Authority, _activeAuthority) && capability.Authority.ApiClient.IsCurrentIdentityContext(capability.Context) &&
        ReferenceEquals(capability.Session, _playbackManager?.CurrentSession) &&
        capability.FileGeneration == Volatile.Read(ref _playbackFileGeneration) ? capability.Mode : "";
    private bool NativeSubtitleAiAvailable => NativeSubtitleAiMode.Length != 0;

    private readonly record struct NativeSubtitleIdentity(int Index, int File, string? Track, string? Sync,
        string Language, string? Codec, string Label, string? Source, string? Delivery,
        bool Forced, bool HearingImpaired, bool Unplayable, bool? NativeSelectable, string Url,
        int? StreamIndex, string? ContainerTrackId, string? NativeTitle);
    private static NativeSubtitleIdentity CaptureNativeSubtitleIdentity(SubtitleTrackInfo track)
        => new(track.Index, track.MediaFileId, track.TrackId, track.SyncKey, track.Language,
            track.Codec, track.Label, track.Source, track.Delivery, track.Forced, track.HearingImpaired, track.Unplayable, track.NativeSelectable, track.Url,
            track.StreamIndex, track.ContainerTrackId, track.NativeTitle);

    private static bool NativeSubtitleInventoryMatches(IReadOnlyList<SubtitleTrackInfo> inventory,
        NativeSubtitleIdentity[] identities)
    {
        if (inventory.Count != identities.Length) return false;
        for (var i = 0; i < inventory.Count; i++)
            if (CaptureNativeSubtitleIdentity(inventory[i]) != identities[i]) return false;
        return true;
    }

    private PlaybackChoiceMenu CreateNativeSubtitleMenu(NativeMenuOwner owner, PlaybackMenuRequest request,
        Action<PlaybackMenuCloseReason> finish)
    {
        var manager = _playbackManager!;
        var session = manager.CurrentSession!;
        var tracks = session.SubtitleUrls.ToArray();
        var identities = tracks.Select(CaptureNativeSubtitleIdentity).ToArray();
        bool InventoryCurrent()
        {
            if (!owner.IsCurrent() || !ReferenceEquals(session, _playbackManager?.CurrentSession)) return false;
            lock (manager.SubtitleInventorySyncRoot)
                return NativeSubtitleInventoryMatches(session.SubtitleUrls, identities);
        }
        bool Current() => InventoryCurrent() && _nativeMenuGate.IsCurrent(request);
        // Advertised routes are fixed for the captured inventory. Only rows
        // without one need to check for newly loaded tracks or cached sidecars.
        var advertisedSidecars = manager.GetSubtitleUrls(tracks)
            .Where(pair => Uri.TryCreate(pair.FullUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
            .Select(pair => pair.Track.Index).ToHashSet();
        var availableTracks = tracks.Where(track => !track.Unplayable &&
            (IsUnsupportedBitmapSubtitle(track) || advertisedSidecars.Contains(track.Index))).ToHashSet();
        var dynamicTracks = tracks.Where(track => !track.Unplayable && !availableTracks.Contains(track)).ToArray();
        var embeddedTracks = dynamicTracks.Where(track =>
            string.Equals(track.Source, "embedded", StringComparison.OrdinalIgnoreCase)).ToArray();
        var nativeAvailable = new HashSet<SubtitleTrackInfo>();
        (bool UseNative, long Revision)? nativeInventory = null;
        var sidecarIndices = new HashSet<int>();
        bool RefreshAvailability()
        {
            if (dynamicTracks.Length == 0) return false;
            var useNative = embeddedTracks.Length > 0 && CanUseNativeEmbeddedSubtitleTrack();
            // Observe changes without reading native properties on stable ticks.
            var nextInventory = (useNative, useNative ? owner.Mpv.TrackListRevision : 0L);
            if (nativeInventory is not { } previousInventory || nextInventory != previousInventory)
            {
                nativeInventory = nextInventory;
                nativeAvailable.Clear();
                if (useNative)
                {
                    var routes = new SubtitleRouteSnapshot(owner.Mpv.GetEmbeddedSubtitleTracks(),
                        owner.Mpv.HasFfmpegTrackIndices(), owner.Mpv.HasContainerTrackIds(), session.ProtocolVersion < 3, [], session);
                    foreach (var track in embeddedTracks)
                        if (ResolveNativeEmbeddedSidFromSnapshot(track, routes) > 0)
                            nativeAvailable.Add(track);
                }
            }
            // A SID or bytes can become a route even when the URL is blank.
            sidecarIndices.Clear();
            lock (_subtitleTrackStateLock) sidecarIndices.UnionWith(CachedSubtitleSidecarIndices());
            var changed = false;
            foreach (var track in dynamicTracks)
                changed |= nativeAvailable.Contains(track) || sidecarIndices.Contains(track.Index)
                    ? availableTracks.Add(track) : availableTracks.Remove(track);
            return changed;
        }
        RefreshAvailability();
        (int Current, int? Pending, int? Preference) SelectionState()
        {
            var pending = _nativeSubtitlePending is { } draft && draft.Owner.IsCurrent() ? draft.Index : (int?)null;
            return (ExecutedSubtitleIndex, pending, _pendingSubtitlePreferenceIndex);
        }
        var choiceState = SelectionState();
        // SubtitleMenu.tsx under the track list: a hairline, the Delay line
        // (label, then − value + Reset), Timing with its actions, a hairline, and
        // the tools as icon rows.
        var footer = new StackPanel();
        var delayStatus = PlaybackMenuStyle.Label(""); delayStatus.TextTrimming = TextTrimming.CharacterEllipsis;
        var delay = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var delayValue = new TextBlock { MinWidth = 68, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = PlaybackMenuStyle.Paper };
        PlaybackChoiceMenu? menu = null;
        var timer = _nativeMenuDispatcher!.CreateTimer(); timer.Interval = TimeSpan.FromMilliseconds(500);
        System.Action refresh = () => { };
        void Action(string id)
        {
            if (!Current()) return;
            switch (id)
            {
                case "earlier": if (CanChangeDelay()) _ = SetSubtitleOffsetAsync(SubtitleOffsetMs - 100); break;
                case "later": if (CanChangeDelay()) _ = SetSubtitleOffsetAsync(SubtitleOffsetMs + 100); break;
                case "reset-delay": if (CanChangeDelay()) _ = SetSubtitleOffsetAsync(0); break;
                case "sync": case "reset-timing": case "reload-sync":
                    var key = ActiveTiming().Key;
                    if (key != null) _ = SubtitleSyncActionAsync(id == "reload-sync" ? "" : key,
                        id == "sync" ? "sync" : id == "reset-timing" ? "reset" : "reload");
                    break;
                case "add": case "appearance": case "ai":
                    if (id == "ai" && !NativeSubtitleAiAvailable) return;
                    var dialogOwner = CapturePlaybackUiSnapshot();
                    owner.Mpv.SendScriptMessage("osc-native-subtitle-dialog-opening", request.OwnerToken, request.Sequence.ToString(CultureInfo.InvariantCulture));
                    menu?.Close(PlaybackMenuCloseReason.Selection);
                    // Close synchronously releases this exact menu's dialog lease.
                    _ = HandoffNativeSubtitleDialogAsync(id, request, dialogOwner, InventoryCurrent);
                    return;
            }
            refresh();
        }
        // Footer labels re-render with the interface language (see Localize below).
        var footerText = new List<Action>();
        Button Button(Func<string> title, Func<string> name, string id)
        {
            var button = PlaybackMenuStyle.Mini(new Button());
            void Text() { button.Content = title(); AutomationProperties.SetName(button, name()); }
            Text(); footerText.Add(Text);
            Action click = () => Action(id); button.Tag = click; button.Click += (_, _) => click();
            return button;
        }
        Grid Tool(string icon, Func<string> title, Func<string> name, string id) => PlaybackMenuStyle.ToolRow(icon, Button(title, name, id));
        Func<string> Key(string key, string english) => () => HudText(key, english);
        Func<string> Step(string key, string english) => () => AppStrings.Get(key,
            new Dictionary<string, object?> { ["step"] = 100 }, fallback: english);
        var earlier = Button(() => "−", Step("web.subtitles.menu.delayEarlier", "Subtitle delay 100ms earlier"), "earlier");
        var later = Button(() => "+", Step("web.subtitles.menu.delayLater", "Subtitle delay 100ms later"), "later");
        var resetDelay = Button(Key("web.subtitles.menu.resetDelay", "Reset"), Key("web.subtitles.menu.resetDelayLabel", "Reset subtitle delay"), "reset-delay");
        earlier.FontSize = later.FontSize = 16;
        delay.Children.Add(earlier); delay.Children.Add(delayValue); delay.Children.Add(later); delay.Children.Add(resetDelay);
        Grid Line(FrameworkElement label, FrameworkElement controls, Thickness margin)
        {
            var line = new Grid { Margin = margin, ColumnSpacing = 12 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(controls, 1); line.Children.Add(label); line.Children.Add(controls);
            return line;
        }
        footer.Children.Add(PlaybackMenuStyle.Divider());
        footer.Children.Add(Line(delayStatus, delay, new Thickness(16, 4, 16, 4)));
        var syncActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var sync = Button(Key("web.subtitles.menu.syncToAudio", "Sync to audio"), Key("web.subtitles.menu.syncToAudio", "Sync to audio"), "sync");
        var resetTiming = Button(Key("web.subtitles.menu.resetTiming", "Reset timing"), Key("web.subtitles.menu.resetTiming", "Reset timing"), "reset-timing");
        // Native-only: the catalog has no reload-status action.
        var reload = Button(() => "Reload status", () => "Reload subtitle sync status", "reload-sync");
        syncActions.Children.Add(sync); syncActions.Children.Add(resetTiming); syncActions.Children.Add(reload);
        var timingLabel = PlaybackMenuStyle.Label(HudText("web.subtitles.menu.timing", "Timing"));
        footerText.Add(() => timingLabel.Text = HudText("web.subtitles.menu.timing", "Timing"));
        var timingLine = Line(timingLabel, syncActions, new Thickness(16, 6, 16, 2));
        footer.Children.Add(timingLine);
        var syncStatus = PlaybackMenuStyle.Secondary("", wrap: true); syncStatus.Margin = new Thickness(16, 2, 16, 4);
        footer.Children.Add(syncStatus);
        footer.Children.Add(PlaybackMenuStyle.Divider());
        // Adding or re-timing a subtitle changes the library's file for every later play of it: a channel offers neither.
        var forLibrary = _tvProgram == null;
        if (forLibrary) footer.Children.Add(Tool("plus", Key("web.subtitles.menu.addSubtitles", "Add Subtitles…"), Key("web.subtitles.search.title", "Add Subtitles"), "add"));
        string AiTitle(string mode) => mode == "generate"
            ? HudText(OscLocalization.GenerateSubtitlesKey, OscLocalization.GenerateSubtitlesFallback)
            : HudText("web.subtitles.menu.translateWithAi", "Translate with AI…");
        string AiName(string mode) => mode == "generate" ? AiTitle(mode)
            : HudText("web.subtitles.translate.titleTranslate", "Translate subtitles with AI");
        var aiButton = Button(() => AiTitle(NativeSubtitleAiMode), () => AiName(NativeSubtitleAiMode), "ai");
        var ai = PlaybackMenuStyle.ToolRow("translate", aiButton); footer.Children.Add(ai);
        footer.Children.Add(Tool("sliders-horizontal", Key("web.subtitles.menu.appearance", "Appearance…"), Key("web.subtitles.menu.appearance", "Appearance…"), "appearance"));
        bool CanChangeDelay() => ExecutedSubtitleIndex >= 0 && SubtitlePreferencesLoaded;
        (string? Key, string Status, bool Busy, bool Sync, bool Reset, bool Reload) ActiveTiming()
        {
            if (!forLibrary) return (null, "", false, false, false, false);
            lock (_subtitleSyncGate)
            {
                var active = tracks.FirstOrDefault(track => track.Index == ExecutedSubtitleIndex);
                var key = active == null ? null : SubtitleSyncPolicy.Key(active);
                _subtitleSyncEntries.TryGetValue(key ?? "", out var entry);
                return (key,
                    entry?.Forbidden == true ? HudText("web.subtitles.menu.timingForbidden", "This server doesn't allow changing subtitle timing.") : entry?.Error ??
                        (entry == null ? "" : entry.State.Sync?.Status == "failed" ? SubtitleSyncPolicy.Failure(entry.State.Sync.Failure) : SubtitleSyncPolicy.Status(entry.State)),
                    entry?.Busy == true || SubtitleSyncPolicy.InProgress(entry?.State.Sync),
                    entry != null && !entry.Forbidden && !entry.Unsupported && _subtitleSyncCapability?.State == "available" &&
                        (entry.State.Source != "external" || _subtitleSyncCapability.External),
                    entry != null && !entry.Forbidden && !entry.State.Timing.IsIdentity,
                    key != null && (_subtitleSyncInventoryError || entry?.Error != null));
            }
        }
        IReadOnlyList<PlaybackMenuChoice> Choices((int Current, int? Pending, int? Preference) state)
        {
            var current = state.Current;
            var choices = new List<PlaybackMenuChoice>
            {
                new("-1", HudText("web.subtitles.menu.off", "Off"), "", [], current < 0, IsPending: state.Pending < 0 || state.Preference == -1),
            };
            foreach (var track in tracks.OrderBy(track => track.Source switch { "external" => 1, "downloaded" => 2, _ => 0 }))
            {
                var language = LanguageCodeToName(track.Language);
                var title = string.IsNullOrWhiteSpace(language) ? HudText("web.languageName.unknown", "Unknown") : language;
                var detail = track.Label == title || track.Label == track.Language ||
                    string.Equals(track.Label.TrimStart('.'), track.Codec, StringComparison.OrdinalIgnoreCase) ? "" : track.Label;
                // SubtitleMenu.tsx: the language, with "SRT · Embedded" at the end of
                // its line; a track's own name and its flags go on the line below.
                var format = string.Join(" · ", new[] { track.Codec?.ToUpperInvariant() ?? "", track.Source switch
                    { "ai_generated" or "generated" => "AI Generated", "downloaded" => HudText("web.subtitles.menu.source.downloaded", "Downloaded"),
                        "external" => HudText("web.subtitles.menu.source.external", "External"), _ => HudText("web.subtitles.menu.source.embedded", "Embedded") } }
                    .Where(text => text.Length > 0));
                var flags = new[] { track.Forced ? HudText("web.subtitles.translate.forced", "Forced") : "",
                    track.HearingImpaired ? HudText("web.subtitles.translate.sdh", "SDH") : "" }
                    .Where(text => text.Length > 0 && !detail.Contains(text, StringComparison.OrdinalIgnoreCase));
                var available = availableTracks.Contains(track);
                choices.Add(new(track.Index.ToString(CultureInfo.InvariantCulture), title,
                    string.Join(" · ", new[] { detail }.Concat(flags).Where(text => text.Length > 0)), [],
                    track.Index == current, IsEnabled: available,
                    DisabledReason: available ? "" : "Subtitle unavailable",
                    IsPending: track.Index == state.Pending || track.Index == state.Preference) { Trailing = format, SingleLine = true });
            }
            return choices;
        }
        void Refresh()
        {
            if (!Current()) { menu?.Close(PlaybackMenuCloseReason.OwnerRetired); return; }
            var offset = SubtitleOffsetMs;
            var shownDelay = offset == 0 ? "0" : offset.ToString("+0;-0", AppStrings.FormatCulture);
            delayValue.Text = AppStrings.Get("web.subtitles.menu.delayValue", new Dictionary<string, object?> { ["delay"] = shownDelay },
                fallback: shownDelay + " ms");
            delayStatus.Text = SubtitlePreferenceError ?? (!SubtitlePreferencesLoaded ? "Loading subtitle preferences" :
                _subtitleOffsetDraft.HasValue ? "Saving subtitle delay…" : HudText("web.subtitles.menu.delay", "Delay"));
            earlier.IsEnabled = CanChangeDelay() && offset > -10000; later.IsEnabled = CanChangeDelay() && offset < 10000;
            resetDelay.IsEnabled = CanChangeDelay() && offset != 0;
            var timing = ActiveTiming(); syncStatus.Text = timing.Status;
            syncStatus.Visibility = timing.Status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            sync.Visibility = timing.Sync ? Visibility.Visible : Visibility.Collapsed; sync.IsEnabled = !timing.Busy;
            sync.Content = timing.Busy ? HudText("web.subtitles.menu.syncing", "Syncing…") : HudText("web.subtitles.menu.syncToAudio", "Sync to audio");
            resetTiming.Visibility = timing.Reset ? Visibility.Visible : Visibility.Collapsed; resetTiming.IsEnabled = !timing.Busy;
            reload.Visibility = timing.Reload ? Visibility.Visible : Visibility.Collapsed;
            timingLine.Visibility = timing.Sync || timing.Reset || timing.Reload ? Visibility.Visible : Visibility.Collapsed;
            ai.Visibility = NativeSubtitleAiAvailable ? Visibility.Visible : Visibility.Collapsed;
            var aiMode = NativeSubtitleAiMode;
            if (aiMode.Length != 0)
            {
                var title = AiTitle(aiMode); var name = AiName(aiMode);
                if (!Equals(aiButton.Content, title)) aiButton.Content = title;
                if (AutomationProperties.GetName(aiButton) != name) AutomationProperties.SetName(aiButton, name);
            }
            bool availabilityChanged;
            try { availabilityChanged = RefreshAvailability(); }
            catch (ObjectDisposedException) { menu?.Close(PlaybackMenuCloseReason.OwnerRetired); return; }
            var nextState = SelectionState();
            if (availabilityChanged || nextState != choiceState)
            {
                choiceState = nextState;
                menu?.UpdateChoices(Choices(choiceState));
            }
        }
        var action = (Action<string>)Action; _nativeSubtitleAction = action;
        void Closed(PlaybackMenuCloseReason reason)
        {
            timer.Stop();
            if (ReferenceEquals(_nativeSubtitleAction, action)) _nativeSubtitleAction = null;
            finish(reason);
        }
        menu = new PlaybackChoiceMenu(owner.Video, request.Anchor, HudText("web.subtitles.menu.heading", "Subtitles"), Choices(choiceState), Current,
            id => { if (InventoryCurrent() && int.TryParse(id, out var index)) _ = SelectNativeSubtitleAsync(owner, index); },
            Closed, root => App.Services.GetService<AccessibilityService>()?.ApplySaved(root), footer) { PanelWidth = 384 };
        menu.Localize(() => HudText("web.subtitles.menu.heading", "Subtitles"), () =>
        {
            foreach (var text in footerText) text();
            Refresh();
            return Choices(choiceState);
        });
        refresh = Refresh; timer.Tick += (_, _) => Refresh(); timer.Start(); Refresh();
        if (forLibrary) _ = SubtitleSyncActionAsync("", "refresh");
        return menu;
    }

    private void InvokeNativeSubtitleAction(string action) => _nativeSubtitleAction?.Invoke(action);

    private async Task SelectNativeSubtitleAsync(NativeMenuOwner owner, int index)
    {
        if (!owner.IsCurrent()) return;
        var pending = new NativeSubtitlePending(owner, index);
        _nativeSubtitlePending = pending;
        // Bitmap and fallback URL sub-adds can download synchronously in mpv.
        // Publish pending state on the dispatcher, but keep selection I/O off it.
        try
        {
            await Task.Run(() => owner.IsCurrent() && ReferenceEquals(_nativeSubtitlePending, pending)
                ? SelectSubtitleByServerIndexAsync(index) : Task.FromResult(false));
        }
        catch (Exception) { if (owner.IsCurrent()) ShowNotice("Subtitle unavailable", "Please try selecting the subtitle again.", "error"); }
        finally { if (ReferenceEquals(_nativeSubtitlePending, pending)) _nativeSubtitlePending = null; }
    }
}
