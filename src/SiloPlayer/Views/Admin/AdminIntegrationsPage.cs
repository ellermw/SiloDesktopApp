using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminIntegrationsPage : Page, IAdminGutterScrollPage, IAdminNavigationGuard, IAdminPageSuspension
{
    private readonly AdminIntegrationsApi _api;
    private readonly AdminMonitorAuthority _authority;
    private AdminIntegrationSettingsController? _controller;
    private AdminLeaveGuard? _leave;
    private AdminRouteRequest? _location;
    private AdminRoute _route;
    private readonly Dictionary<string, FrameworkElement> _fields = new(StringComparer.Ordinal);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private readonly StackPanel _alerts = new() { Spacing = 8 };
    private readonly StackPanel _recovery = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel _domain = new() { Spacing = 16 };
    // AI Services only (official #5145): the skeleton until the first settings read ends, and the load error when it failed.
    private readonly StackPanel _aiLoading = new() { Spacing = 24 };
    private readonly TextBlock _aiLoadError = AdminSettingsUi.Text("", 14);
    private FrameworkElement? _settingsHost;
    private readonly StackPanel _providerEditorHost = new() { Spacing = 12 };
    private readonly TextBlock _domainStatus = AdminSettingsUi.Text("", 13, true);
    private readonly DispatcherQueueTimer _poll;
    private readonly DispatcherQueueTimer _modelDebounce;
    private IReadOnlyList<AdminAiProvider> _providers = [];
    private IReadOnlyList<AdminAiProviderType> _providerTypes = [];
    private AdminRecommendationStatus? _recommendations;
    private AdminJellyfinWebStatus? _jellyfinWeb;
    private AdminJellyfinWebStatus? _acceptedWebOperation;
    private DateTimeOffset? _webReceiptDeadline;
    private AdminAiCapabilities? _capabilities;
    private AdminChatGptStatus? _connection;
    private IReadOnlyList<AdminChatGptModel> _accountModels = [];
    private readonly Dictionary<string, IReadOnlyList<AdminAiModel>> _models = new(StringComparer.Ordinal);
    private bool _active, _retired, _syncing, _busy, _domainReading, _quietRead, _domainLoaded, _refreshAgain, _refreshHeld, _commandUnknown;
    private string? _domainError;
    /// <summary>Whether this opening has read the provider list, and whether its first read failed (official #5905): see <see cref="AdminIntegrationPolicy.AiPageView"/>.</summary>
    private bool _providersRead, _providersFailed;
    private string? _accountModelsError;
    private ContentDialog? _dialog;
    private Task _openTask = Task.CompletedTask, _refreshTask = Task.CompletedTask, _commandTask = Task.CompletedTask;
    private Task _dialogTask = Task.CompletedTask, _saveTask = Task.CompletedTask, _fieldCommitTask = Task.CompletedTask;
    private Task _interactionTask = Task.CompletedTask, _browserTask = Task.CompletedTask, _callbackTask = Task.CompletedTask;
    private Button? _save, _discard;

    public AdminIntegrationsPage()
    {
        InitializeComponent(); NavigationCacheMode = NavigationCacheMode.Disabled;
        _api = App.Services.GetRequiredService<AdminIntegrationsApi>();
        _authority = App.Services.GetRequiredService<AdminMonitorAuthority>();
        _poll = DispatcherQueue.CreateTimer(); _poll.Interval = PollInterval; _poll.IsRepeating = false;
        _poll.Tick += async (_, _) => await ReadDomainAsync(quiet: true);
        _modelDebounce = DispatcherQueue.CreateTimer(); _modelDebounce.Interval = TimeSpan.FromMilliseconds(300); _modelDebounce.IsRepeating = false;
        _modelDebounce.Tick += (_, _) => RequestModelRefresh();
        AutomationProperties.SetAutomationId(this, "AdminIntegrationsPage");
        Loaded += (_, _) => { if (_location != null) Open(); };
        Unloaded += (_, _) => Close();
    }

    public FrameworkElement ScrollContent => ContentRoot;
    internal void SetHeaderTopInset(double top)
    {
        var padding = ContentRoot.Padding;
        ContentRoot.Padding = new(padding.Left, top, padding.Right, padding.Bottom);
    }

    public bool RequiresLeaveConfirmation => _leave?.RequiresConfirmation == true;
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not AdminRouteRequest request || request.Route is not (AdminRoute.AiSettings or AdminRoute.Recommendations or AdminRoute.CompatibilitySettings)) return;
        if (_location?.Route != request.Route) Close();
        _location = request; _route = request.Route;
        if (IsLoaded) Open();
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e) { Close(); base.OnNavigatedFrom(e); }

    private void Open()
    {
        if (_active || _location == null) return;
        _active = true; _retired = false;
        _writesRecaps = null; _writesRecapsShown = false;
        _authority.AvailabilityChanged -= OnAuthorityChanged; _authority.AvailabilityChanged += OnAuthorityChanged;
        var keys = _route switch { AdminRoute.AiSettings => AdminIntegrationsSettings.AiKeys, AdminRoute.Recommendations => AdminIntegrationsSettings.RecommendationKeys, _ => AdminIntegrationsSettings.CompatibilityKeys };
        _controller = ActivatorUtilities.CreateInstance<AdminIntegrationSettingsController>(App.Services, keys);
        _leave = new(() => _controller?.State.Owner, () => _controller?.State.DirtyKeys.Count > 0 || _providerDirty, () => { _controller?.Discard(); ClearProviderEditor(); });
        _controller.Changed += QueueRender;
        // Recommendations saves a field as focus leaves it, so its follow-up read is quiet: a foreground read would disable the control focus has just moved to.
        _controller.Saved += changedKeys => { DispatcherQueue.TryEnqueue(async () =>
        {
            // These settings decide whether Understory is offered, and by which model: this page and the player ask again.
            if (changedKeys.Any(key => key.StartsWith("ai.", StringComparison.Ordinal) || key.StartsWith("understory.", StringComparison.Ordinal)))
            {
                _writesRecaps = null;
                App.Services.GetService<SiloPlayer.Core.Services.WatchCompanion.WatchCompanionCapabilityCache>()?.Invalidate();
            }
            var quiet = _route == AdminRoute.Recommendations; _models.Clear();
            // A read already in flight may predate the save; read once more after it.
            if (_active && _domainReading) RepeatRead(quiet);
            await ReadDomainAsync(quiet);
        }); };
        Build(); _openTask = OpenAsync(_controller);
    }
    private async Task OpenAsync(AdminIntegrationSettingsController controller)
    {
        await controller.OpenAsync();
        if (Current(controller)) await RefreshDomainAsync();
    }
    // A page retired by an authority change reopens once admin authority is available again.
    private void OnAuthorityChanged() => DispatcherQueue.TryEnqueue(() => { if (_retired && !_active && IsLoaded && _authority.IsAvailable) Open(); });
    private bool Current(AdminIntegrationSettingsController controller) => _active && ReferenceEquals(controller, _controller) && controller.State.Owner?.IsCurrent == true;
    /// <summary>A foreground domain read holds the controls. A quiet one (the background poll, or the refresh a selection or edit asks for) does not: disabling and re-enabling them would move keyboard focus.</summary>
    private bool DomainHeld => _domainReading && !_quietRead;
    private bool Ready => _active && _domainLoaded && !_busy && !DomainHeld && !_commandUnknown && _controller?.State is { Loaded: true, Loading: false, Saving: false, Conflict: false, OutcomeUnknown: false, Owner.IsCurrent: true };
    private void Build()
    {
        _fields.Clear(); ContentRoot.Children.Clear(); _alerts.Children.Clear(); _recovery.Children.Clear(); _domain.Children.Clear(); _domainShape = ""; _providerEditorHost.Children.Clear();
        // Render runs on every poll and keystroke, so the recovery actions are built once: a focused or pressed one must survive it.
        AddAction(_recovery, "Retry", "AdminIntegrationsRetry", false, async () => { if (_controller?.State.Loaded != true) await ReloadAsync(false); else await RefreshDomainAsync(); });
        AddAction(_recovery, "Reload", "AdminIntegrationsReloadKeep", false, () => ReloadAsync(true));
        AddAction(_recovery, "Reload, discard changes", "AdminIntegrationsReloadDiscard", false, () => ReloadAsync(false));
        _alerts.Children.Add(_recovery);
        ContentRoot.Children.Add(AdminSettingsUi.ClearActivityButton(AdminSettingsUi.Title(_route switch { AdminRoute.AiSettings => AdminText.T("web.admin.settings.ai.page.title"), AdminRoute.Recommendations => "Recommendations", _ => "Compatibility proxies" })));
        // The AI load error reads above Retry, which is the recovery row at the end of the alerts.
        if (_route == AdminRoute.AiSettings) { BuildAiLoading(); ContentRoot.Children.Add(_aiLoadError); }
        ContentRoot.Children.Add(_alerts);
        if (_route == AdminRoute.AiSettings) ContentRoot.Children.Add(_aiLoading);
        if (_route == AdminRoute.AiSettings) _domainStatus.MinHeight = Math.Ceiling(_domainStatus.LineHeight);
        ContentRoot.Children.Add(_domain); ContentRoot.Children.Add(_providerEditorHost); ContentRoot.Children.Add(_domainStatus);
        ContentRoot.Children.Add(_settingsHost = BuildSettings());
        if (_route == AdminRoute.AiSettings) ApplyAiView(_controller?.State);
    }

    private void BuildAiLoading()
    {
        _aiLoading.Children.Clear();
        AutomationProperties.SetName(_aiLoading, AdminText.T("web.admin.settings.ai.page.loading"));
        AutomationProperties.SetAutomationId(_aiLoading, "AdminAiLoading");
        AutomationProperties.SetLiveSetting(_aiLoading, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _aiLoading.Children.Add(AdminSettingsUi.Skeleton(48)); _aiLoading.Children.Add(AdminSettingsUi.Skeleton(160)); _aiLoading.Children.Add(AdminSettingsUi.Skeleton(256));
        _aiLoadError.Text = AdminText.T("web.admin.settings.ai.page.loadError");
        AutomationProperties.SetAutomationId(_aiLoadError, "AdminAiLoadError");
        AutomationProperties.SetLiveSetting(_aiLoadError, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
    }

    /// <summary>
    /// The AI Services page without loaded settings shows the header and the skeleton, or after a failed first read the header, the
    /// load error and Retry: never a form over unloaded values. A failed re-read after a load keeps the form and its drafts.
    /// </summary>
    private AdminAiPageView ApplyAiView(AdminIntegrationSettingsState? state)
    {
        if (_route != AdminRoute.AiSettings) return AdminAiPageView.Form;
        var view = state == null ? AdminAiPageView.Loading : AdminIntegrationPolicy.AiPageView(state, _providersRead, _providersFailed);
        var form = view == AdminAiPageView.Form ? Visibility.Visible : Visibility.Collapsed;
        _aiLoading.Visibility = view == AdminAiPageView.Loading ? Visibility.Visible : Visibility.Collapsed;
        _aiLoadError.Visibility = view == AdminAiPageView.LoadFailed ? Visibility.Visible : Visibility.Collapsed;
        _domain.Visibility = _providerEditorHost.Visibility = _domainStatus.Visibility = form;
        if (_settingsHost != null) _settingsHost.Visibility = form;
        // Only Retry belongs under the load error: there is no draft to keep or discard.
        foreach (var action in _recovery.Children.OfType<Button>())
            action.Visibility = view != AdminAiPageView.Form && AutomationProperties.GetAutomationId(action) != "AdminIntegrationsRetry" ? Visibility.Collapsed : Visibility.Visible;
        _recovery.Visibility = view == AdminAiPageView.Loading ? Visibility.Collapsed : Visibility.Visible;
        return view;
    }

    private Task RefreshDomainAsync() => ReadDomainAsync(quiet: false);
    private Task ReadDomainAsync(bool quiet)
    {
        if (!_active || _controller is not { } controller || !Current(controller)) return Task.CompletedTask;
        if (_domainReading) return _refreshTask;
        _domainReading = true; _quietRead = quiet; _poll.Stop();
        // A provider list that has never been read is read again from the skeleton, not from under the load error.
        if (!_providersRead && _providersFailed) { _providersFailed = false; Render(controller.State); }
        if (_domainLoaded && !quiet) { Render(controller.State); BuildDomain(); }
        return _refreshTask = RefreshDomainCoreAsync(controller);
    }
    private async Task RefreshDomainCoreAsync(AdminIntegrationSettingsController controller)
    {
        string? loginFailure = null;
        try
        {
            using var lease = controller.CaptureAction();
            if (_route is AdminRoute.AiSettings or AdminRoute.Recommendations)
            {
                // Read beside the providers, so the text model's sentence is right when the form first shows.
                var recaps = _route == AdminRoute.AiSettings ? ReadWritesRecapsAsync(lease) : Task.CompletedTask;
                var providers = await _api.GetProvidersAsync(lease);
                await recaps;
                if (!Current(controller)) return;
                ShowTextModelDescription();
                _providers = providers.Providers; _providerTypes = providers.Types; _providersRead = true; _providersFailed = false; ReconcileProviderEditor();
                if (_route == AdminRoute.AiSettings)
                {
                    var model = Value("ai.chat_model", "gpt-6-luna");
                    var understory = ReadUnderstoryCapabilitiesAsync(lease);
                    var capabilities = await _api.GetCapabilitiesAsync(lease, model);
                    var understoryCapabilities = await understory;
                    if (!Current(controller)) return;
                    _capabilities = capabilities; _understoryCapabilities = understoryCapabilities;
                    if (capabilities.ChatGptSignIn || Value("ai.auth_mode") == "chatgpt")
                    {
                        AdminChatGptStatus? connection = null;
                        try { connection = await _api.GetChatGptStatusAsync(lease); }
                        catch (ApiException error) when (!capabilities.ChatGptSignIn && error.StatusCode is 404 or 405 or 501) { }
                        if (!Current(controller)) return;
                        _connection = connection;
                        if (connection?.Active is { Authenticated: true } account)
                        {
                            try
                            {
                                var models = await _api.GetChatGptModelsAsync(lease, account.ClientId);
                                if (!Current(controller)) return;
                                _accountModels = models; _accountModelsError = null;
                            }
                            catch (OperationCanceledException) when (!lease.IsCurrent) { throw; }
                            catch { if (Current(controller)) { _accountModels = []; _accountModelsError = "Could not load this account's models. Retry, test the text connection, or choose another account."; } }
                        }
                        else _accountModels = [];
                        if (connection != null) loginFailure = ObserveLogin(connection);
                    }
                    else { _connection = null; _accountModels = []; }
                }
                foreach (var id in SelectedProviderIds().Where(id => id != "").Distinct(StringComparer.Ordinal))
                {
                    if (_models.ContainsKey(id) || !_providers.Any(provider => provider.Id == id)) continue;
                    try
                    {
                        var result = await _api.GetProviderModelsAsync(lease, id);
                        if (!Current(controller)) return;
                        _models[id] = result.Success ? result.Models : [];
                    }
                    catch (OperationCanceledException) when (!lease.IsCurrent) { throw; }
                    catch { if (Current(controller)) _models[id] = []; }
                }
                if (_route == AdminRoute.Recommendations)
                {
                    var status = await _api.GetRecommendationsStatusAsync(lease);
                    if (!Current(controller)) return;
                    _recommendations = status;
                }
            }
            else
            {
                var status = await _api.GetJellyfinWebStatusAsync(lease);
                if (!Current(controller)) return;
                _jellyfinWeb = AdminIntegrationPolicy.ReconcileWebOperation(status, _acceptedWebOperation);
                if (_acceptedWebOperation != null && ReferenceEquals(_jellyfinWeb, status))
                {
                    _webReceiptDeadline = null;
                    _acceptedWebOperation = status.OperationRunning ? status : null;
                    if (!status.OperationRunning)
                    {
                        _commandUnknown = false; _domainError = null;
                        // A failed save already requires an explicit settings reload, which will pick up the installer change.
                        if (controller.State is { Saving: false, Conflict: false, OutcomeUnknown: false })
                            await controller.ReloadAsync(true);
                    }
                }
                else if (_webReceiptDeadline is { } deadline && DateTimeOffset.UtcNow >= deadline)
                {
                    _commandUnknown = true;
                    _domainError = "The accepted local operation is not visible on this server. Reload and review before trying another command, or use the server status if it still does not appear.";
                }
                // An operation the server showed and then stopped reporting gets the same wait as one it never showed.
                else if (_acceptedWebOperation != null && _webReceiptDeadline == null) _webReceiptDeadline = DateTimeOffset.UtcNow.AddSeconds(30);
            }
            if (Current(controller))
            {
                _domainLoaded = true; _poll.Interval = PollInterval; if (!_commandUnknown) _domainError = loginFailure;
                if (_callbackError is { Text: LoginReadFailed } settled) settled.Text = "";
            }
        }
        catch (OperationCanceledException) when (!Current(controller)) { }
        catch (Exception)
        {
            // The page alert and Retry sit behind the sign-in dialog: keep the last good read so the callback can still be completed, say so in the dialog, and keep polling more slowly.
            if (Current(controller) && _login != null && _domainLoaded)
            {
                if (_callbackError is { Text: "" } notice) notice.Text = LoginReadFailed;
                _poll.Interval = TimeSpan.FromSeconds(Math.Min(_poll.Interval.TotalSeconds * 2, 30));
            }
            else if (Current(controller)) { _domainLoaded = false; _providersFailed = !_providersRead; _domainError = "Could not refresh this page. Try again."; }
        }
        finally
        {
            _domainReading = false; _quietRead = false;
            if (Current(controller))
            {
                BuildDomain(); Render(controller.State); SchedulePoll();
                if (_refreshAgain) { var quiet = !_refreshHeld; _refreshAgain = _refreshHeld = false; DispatcherQueue.TryEnqueue(async () => await ReadDomainAsync(quiet)); }
            }
            else if (_active && _controller is { } replacement && Current(replacement)) DispatcherQueue.TryEnqueue(async () => await RefreshDomainAsync());
        }
    }
    private IEnumerable<string> SelectedProviderIds() => _route == AdminRoute.AiSettings
        ? new[] { Value("ai.text_provider_id"), Value("ai.speech_provider_id") } : new[] { Value("recommendations.embedding_provider_id") };
    // The provider selector, model picker or model box asking for this has focus, so the read is quiet: a foreground read would disable the selector or picker under it.
    private void RequestModelRefresh()
    {
        if (_domainReading) RepeatRead(quiet: true);
        else _ = ReadDomainAsync(quiet: true);
    }
    /// <summary>Asks for one more read after the one in flight. It holds the controls only if one of its requesters needs that.</summary>
    private void RepeatRead(bool quiet) { _refreshAgain = true; _refreshHeld |= !quiet; }
    private void SchedulePoll()
    {
        if (_active && !_busy && !_domainReading && !_commandUnknown && _domainError == null &&
            (_route == AdminRoute.Recommendations || _jellyfinWeb?.OperationRunning == true || _login != null)) _poll.Start();
        else _poll.Stop();
    }

    private Task RunCommandAsync(Func<MonitorAuthorityLease, Task> command, Func<bool>? allowed = null, string? title = null, string? confirmation = null)
    {
        if (!Ready || allowed?.Invoke() == false || _controller == null) return Task.CompletedTask;
        MonitorAuthorityLease lease;
        try { lease = _controller.CaptureAction(); } catch (OperationCanceledException) { return Task.CompletedTask; }
        _busy = true; _poll.Stop(); Render(_controller.State); BuildDomain();
        return _commandTask = ExecuteCommandAsync(_controller, lease, command, allowed, title, confirmation);
    }
    private async Task ExecuteCommandAsync(AdminIntegrationSettingsController controller, MonitorAuthorityLease lease, Func<MonitorAuthorityLease, Task> command,
        Func<bool>? allowed, string? title, string? confirmation)
    {
        using (lease)
        {
            string? failure = null;
            try
            {
                if (title != null)
                {
                    var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = confirmation, PrimaryButtonText = "Continue", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
                    if (await ShowDialogAsync(dialog, lease) != ContentDialogResult.Primary) return;
                }
                lease.ThrowIfRetired();
                if (!Current(controller) || controller.State is { Loading: true } or { Saving: true } or { Conflict: true } or { OutcomeUnknown: true } || allowed?.Invoke() == false) return;
                await command(lease);
            }
            catch (OperationCanceledException) when (!lease.IsCurrent) { }
            catch (AdminIntegrationsOutcomeUnknownException)
            {
                if (Current(controller)) { _commandUnknown = true; _domainError = "The command outcome is unknown. Reload and review before trying again."; _loginDialog?.Hide(); ClearLogin(); }
            }
            catch (Exception) { failure = "The action failed. Review this page before trying again."; }
            finally
            {
                if (Current(controller))
                {
                    _busy = false;
                    _writesRecaps = null; // A command can change the account or provider behind the text model.
                    // A read that began before the command settled may predate its effect; read once more after it.
                    if (!_commandUnknown) { if (_domainReading) RepeatRead(quiet: false); await RefreshDomainAsync(); }
                    if (failure != null) _domainError = failure;
                    if (_fieldCommits.Count > 0 && !_commandUnknown && !controller.State.Saving) _fieldCommitTask = CommitFieldsCoreAsync();
                    BuildDomain(); Render(controller.State); SchedulePoll();
                }
            }
        }
    }
    private Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, MonitorAuthorityLease lease)
    {
        if (_dialog != null) return Task.FromResult(ContentDialogResult.None);
        lease.ThrowIfRetired(); _dialog = dialog;
        var task = ShowDialogCoreAsync(dialog, lease); _dialogTask = task; return task;
    }
    private async Task<ContentDialogResult> ShowDialogCoreAsync(ContentDialog dialog, MonitorAuthorityLease lease)
    {
        var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RoutedEventHandler onUnload = (_, _) => unloaded.TrySetResult(); dialog.Unloaded += onUnload;
        using var registration = lease.Token.Register(() => DispatcherQueue.TryEnqueue(() => { if (ReferenceEquals(_dialog, dialog)) dialog.Hide(); }));
        try
        {
            var result = await dialog.ShowAsync();
            if (dialog.IsLoaded) await unloaded.Task;
            return result;
        }
        catch (Exception error) when (error.HResult == unchecked((int)0x80000019)) { return ContentDialogResult.None; }
        finally { dialog.Unloaded -= onUnload; if (ReferenceEquals(_dialog, dialog)) _dialog = null; }
    }
    private void SetDomainStatus(MonitorAuthorityLease lease, string value) { if (_active && lease.IsCurrent) UpdateDomainStatus(value); }
    private void UpdateDomainStatus(string value)
    {
        _modelCheck = null;
        AdminSettingsUi.UpdateLiveText(_domainStatus, value);
    }
    private void QueueRender() => DispatcherQueue.TryEnqueue(() =>
    {
        var state = _controller?.State;
        if (!_active || state == null) return;
        if (state.Owner == null || !state.Owner.IsCurrent)
        {
            // The authority changed: clear the retired owner's data, then reload under the new authority while still admin.
            Close(retired: true);
            if (IsLoaded && _authority.IsAvailable) Open();
            return;
        }
        Render(state);
        if (_route != AdminRoute.AiSettings || _domainLoaded) BuildDomain();
    });
    private void Render(AdminIntegrationSettingsState state)
    {
        if (!_active) return;
        if (_modelCheck is { } check && !IsCurrent(check))
            UpdateDomainStatus("");
        // Only the alerts above the recovery row are replaced; the row itself stays the last child.
        while (_alerts.Children.Count > 1) _alerts.Children.RemoveAt(0);
        var alerts = new List<string>();
        // Under the AI load error or skeleton the page shows its own error text, not the form's alerts.
        if (ApplyAiView(state) == AdminAiPageView.Form)
        {
            if (state.Error != null) alerts.Add(state.Error);
            if (_domainError != null) alerts.Add(_domainError);
            else if (_commandUnknown) alerts.Add("The earlier command outcome is still unknown. Reload and review before trying again.");
            if (state.RestartRequired || _jellyfinWeb?.RestartRequired == true) alerts.Add("A server restart is required for some saved settings.");
        }
        for (var index = 0; index < alerts.Count; index++) _alerts.Children.Insert(index, AdminSettingsUi.Alert(alerts[index]));
        foreach (var action in _recovery.Children.OfType<Button>()) action.IsEnabled = !_busy && !DomainHeld && !state.Loading && !state.Saving;
        // Recommendations saves a field as focus leaves it. Holding the inputs for that save would disable the one focus has just moved to.
        var committing = state.Saving && _route == AdminRoute.Recommendations;
        _syncing = true;
        UpdateChoices();
        foreach (var (key, element) in _fields)
        {
            var value = key == "ai.text_provider_id" && Value("ai.auth_mode") == "chatgpt" ? "__chatgpt" : Value(key);
            if (key is "ai.service_tier" or AdminIntegrationsSettings.UnderstoryTier && value == "default") value = "";
            switch (element)
            {
                // Keep the caret and surrounding spaces while typing; only the normalized identifier is staged.
                case TextBox text when key == AdminIntegrationsSettings.UnderstoryModel && text.FocusState != FocusState.Unfocused && text.Text.Trim() == value: break;
                case TextBox text when text.Text != value: text.Text = value; break;
                case TextBlock readOnly: readOnly.Text = value != "" ? value : key == "jellyfin_compat.server_id" ? "Created on the next start" : "Not installed"; break;
                case ToggleSwitch toggle: toggle.IsOn = value.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                case ComboBox combo:
                    combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == value);
                    if (combo.IsEditable) combo.Text = value;
                    break;
            }
            if (element is Control control)
            {
                control.IsEnabled = state.Loaded && !state.Loading && (!state.Saving || committing) && !_busy && !_commandUnknown && !state.Conflict && !state.OutcomeUnknown && !state.ManagedByEnvironment.Contains(key);
                if (control is ToggleSwitch feature && !feature.IsOn && !FeatureReady(key)) control.IsEnabled = false;
                if (key.EndsWith("provider_id", StringComparison.Ordinal)) control.IsEnabled &= _domainLoaded && !DomainHeld;
                if (key == "ai.text_provider_id" && state.ManagedByEnvironment.Contains("ai.auth_mode") && Value("ai.auth_mode") == "chatgpt") control.IsEnabled = false;
            }
            // A setting the server's environment sets shows the official note naming the variable, and says so to a screen reader.
            var environmentNote = state.EnvManaged.Note(key) ?? "";
            if (_environmentNotes.TryGetValue(key, out var noteBlock))
            {
                if (noteBlock.Text != environmentNote) noteBlock.Text = environmentNote;
                noteBlock.Visibility = environmentNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            AutomationProperties.SetHelpText(element, environmentNote);
            if (_modelPickers.TryGetValue(key, out var suggested)) AutomationProperties.SetHelpText(suggested, environmentNote);
        }
        _syncing = false;
        foreach (var (key, picker) in _modelPickers)
        {
            picker.IsEnabled = (Ready || (committing && _domainLoaded && !_busy && !DomainHeld && !_commandUnknown)) && !state.ManagedByEnvironment.Contains(key) && picker.Items.Count > 0;
            if (_fields.GetValueOrDefault(key) is TextBox input) input.IsReadOnly = key == "ai.chat_model" && Value("ai.auth_mode") == "chatgpt";
        }
        if (_route == AdminRoute.AiSettings && _serviceTierRow != null && _textModelAdvanced != null)
        {
            var dirty = state.DirtyKeys.Contains("ai.service_tier");
            var openAi = _providers.Any(provider => provider.Id == Value("ai.text_provider_id") && provider.Type == "openai");
            _serviceTierRow.Visibility = AdminIntegrationPolicy.ShowServiceTier(dirty, Value("ai.auth_mode") == "chatgpt", openAi, _capabilities?.ServiceTiers)
                ? Visibility.Visible : Visibility.Collapsed;
            _serviceTierRow.State(dirty, state.RestartKeys.Has("ai.service_tier"));
            if (dirty || state.DirtyKeys.Contains("ai.reasoning_effort")) _textModelAdvanced.IsExpanded = true;
        }
        RenderUnderstoryModel(state);
        // The same-address switch has a row only when the server sent its value (a server from before the setting has no such switch).
        if (_fields.GetValueOrDefault(AdminIntegrationsSettings.AddressStreamGrant) is { } grant && grant.Parent is FrameworkElement grantRow)
            grantRow.Visibility = state.Loaded && AdminIntegrationsSettings.AddressStreamGrantShown(state.PersistedValues, state.DirtyKeys) ? Visibility.Visible : Visibility.Collapsed;
        if (_save != null) _save.IsEnabled = Ready && state.DirtyKeys.Count > 0;
        if (_discard != null) _discard.IsEnabled = !state.Saving && !_busy && state.DirtyKeys.Count > 0;
        if (_completeLogin != null) _completeLogin.IsEnabled = Ready && !_callbackSubmitted;
        foreach (var (kind, button) in _modelChecks)
            button.IsEnabled = Ready && (kind == "ai_chat" ? TextReady || Value("ai.auth_mode") == "chatgpt" && _connection?.Active is { UsageLimited: true, Authenticated: true } && Value("ai.chat_model") != "" : kind == "ai_transcription" ? FeatureReady("subtitle_ai.transcribe_enabled") : AdminIntegrationPolicy.ProviderReady(_providers, Value("recommendations.embedding_provider_id"), "embeddings", Value("recommendations.embedding_model")));
        UpdateProviderEditorEnabled();
    }
    private async Task ReloadAsync(bool preserve, bool adoptServerStatus = false)
    {
        var controller = _controller; if (controller == null || _busy || DomainHeld) return;
        // A background poll leaves this action enabled; let it settle instead of dropping the request.
        if (_domainReading) { await _refreshTask; if (!ReferenceEquals(controller, _controller) || _busy || _domainReading) return; }
        _loginDialog?.Hide(); ClearLogin();
        if (preserve) { if (_providerKey != null) _providerKey.Password = ""; }
        else ClearProviderEditor();
        _models.Clear();
        await controller.ReloadAsync(preserve);
        if (!Current(controller)) return;
        // A plain reload keeps the accepted operation; only the explicit review gives it up, and only once its wait has passed.
        if (adoptServerStatus && WebReceiptOverdue) { _acceptedWebOperation = null; _webReceiptDeadline = null; }
        await RefreshDomainAsync();
        if (Current(controller) && controller.State.Error == null && _domainLoaded && _acceptedWebOperation == null) { _commandUnknown = false; _domainError = null; Render(controller.State); BuildDomain(); }
    }
    internal async Task WhenSettledAsync()
    {
        while (true)
        {
            if (_modelDebounce.IsRunning) { _modelDebounce.Stop(); RequestModelRefresh(); }
            var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            DispatcherQueue.TryEnqueue(() => turn.TrySetResult()); await turn.Task;
            var tasks = new[] { _openTask, _refreshTask, _commandTask, _dialogTask, _saveTask, _fieldCommitTask, _interactionTask, _browserTask, _callbackTask }.Where(task => !task.IsCompleted).ToArray();
            if (tasks.Length == 0) return;
            await Task.WhenAll(tasks);
        }
    }
    public async Task<bool> CanLeaveAsync()
    {
        // A save already sent can be neither discarded nor safely cancelled by leaving, and Recommendations sends one as focus moves to whatever navigates away.
        // Let it land, then ask only about what is still unsaved.
        while (_active && (!_fieldCommitTask.IsCompleted || !_saveTask.IsCompleted))
        {
            try { await Task.WhenAll(_fieldCommitTask, _saveTask); } catch { }
        }
        if (_leave is not { } leave) return true;
        // A save running inside a command has no task of its own to wait for; keep the page until it settles.
        if (_controller?.State is { Saving: true, Owner.IsCurrent: true }) return false;
        return await leave.CanLeaveAsync(async owner =>
        {
            if (_dialog != null || !owner.IsCurrent) return null;
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "Discard changes?", Content = "Your unsaved settings and provider edits will be discarded.", PrimaryButtonText = "Discard", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            return await ShowDialogAsync(dialog, owner) == ContentDialogResult.Primary;
        });
    }
    public void SuspendAdminPage() => Close();
    private static void ClearPrivateTree(DependencyObject root)
    {
        var children = Enumerable.Range(0, Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root))
            .Select(index => Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, index)).ToArray();
        foreach (var child in children) ClearPrivateTree(child);
        switch (root)
        {
            case PasswordBox secret: secret.Password = ""; break;
            case TextBox input: input.Text = ""; break;
            case TextBlock text: text.Text = ""; break;
            case ComboBox select: select.Items.Clear(); if (select.IsEditable) select.Text = ""; break;
            case ToggleSwitch toggle: toggle.IsOn = false; break;
        }
    }
    private void Close(bool retired = false)
    {
        // Only an authority retirement keeps listening for a reopen; navigation, unload and suspension are final.
        if (!retired) { _retired = false; _authority.AvailabilityChanged -= OnAuthorityChanged; }
        if (!_active) return;
        _active = false; _retired = retired; _poll.Stop(); _modelDebounce.Stop(); _refreshAgain = false; _refreshHeld = false;
        _dialog?.Hide(); ClearLogin(); ClearProviderEditor();
        _syncing = true; ClearPrivateTree(ContentRoot); _syncing = false;
        var controller = _controller; _controller = null; _leave = null;
        if (controller != null) { controller.Changed -= QueueRender; controller.Dispose(); }
        _providers = []; _providerTypes = []; _providersRead = false; _providersFailed = false; _models.Clear(); _accountModels = []; _capabilities = _understoryCapabilities = null; _understoryModel = null; _connection = null; _chatGptSetupOpen = false;
        _recommendations = null; _jellyfinWeb = null; _acceptedWebOperation = null; _webReceiptDeadline = null; _domainLoaded = false; _domainError = null; _accountModelsError = null; _commandUnknown = false; _busy = false;
        _fields.Clear(); _fieldCommits.Clear(); _alerts.Children.Clear(); _recovery.Children.Clear(); _domain.Children.Clear(); _domainShape = ""; _providerEditorHost.Children.Clear();
        _modelCheck = null; _domainStatus.Text = ""; AutomationProperties.SetName(_domainStatus, "");
        ContentRoot.Children.Clear(); _save = null; _discard = null;
        _modelChecks.Clear();
        _modelPickers.Clear();
    }
}
