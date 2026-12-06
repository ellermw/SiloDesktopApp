using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminIssueSettingsPage
{
    private readonly Button _addTracker = AdminLibrariesUi.Action(T("trackers.add"), "IssuesAddTracker", "plus");

    private async Task OpenTrackerEditorAsync(AdminIssueTrackerConnection? row, MonitorAuthorityLease owner)
    {
        var controller = _controller;
        var root = XamlRoot;
        if (controller == null || _dialog != null || root == null) return;
        var state = controller.State;
        if (!ReferenceEquals(owner, state.Owner) || !state.CanOpenTrackerEditor) return;
        var kinds = state.Kinds;
        if (row == null && kinds.Count == 0) return;

        using var draft = new AdminIssueTrackerEditorDraft(row, kinds);
        using var editor = new TrackerEditor(draft, root, App.Services.GetService<AccessibilityService>());
        var dialog = editor.Dialog;
        var queue = DispatcherQueue;
        var api = App.Services.GetRequiredService<AdminIssuesApi>();
        _dialog = dialog;
        using var retired = owner.Token.Register(() => queue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_dialog, dialog)) dialog.Hide();
        }));
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        editor.Reload.Click += (_, _) => dialog.Hide();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var save = draft.SaveAsync(api, owner);
                editor.RenderStatus();
                var saved = await save;
                args.Cancel = !saved && owner.IsCurrent;
                if (saved && owner.IsCurrent) _toast?.Success(T("trackers.toast.saved"));
                if (owner.IsCurrent) await controller.RefreshConnectionsAsync(owner);
                if (ReferenceEquals(_dialog, dialog)) editor.RenderStatus();
            }
            finally { deferral.Complete(); }
        };
        try
        {
            var showing = dialog.ShowAsync();
            _ = LoadRequestServersAsync();
            await showing;
        }
        catch (System.Runtime.InteropServices.COMException) { }
        finally
        {
            reads.Cancel();
            if (ReferenceEquals(_dialog, dialog)) _dialog = null;
        }

        async Task LoadRequestServersAsync()
        {
            try
            {
                var servers = await AdminIssueTrackerEditorDraft.ReadRequestServersAsync(
                    App.Services.GetRequiredService<AdminRequestsApi>(), App.Services.GetRequiredService<AdminPluginsApi>(), owner, reads.Token);
                if (!reads.IsCancellationRequested && ReferenceEquals(_dialog, dialog)) editor.SetRequestServers(servers);
            }
            catch (Exception) { } // As in the WebUI, a failed optional lookup leaves manual entry available.
        }
    }

    private sealed class TrackerEditor : IDisposable
    {
        private readonly AdminIssueTrackerEditorDraft _draft;
        private readonly XamlRoot _root;
        private readonly AccessibilityService? _accessibility;
        private readonly StackPanel _form = new() { Spacing = 16 };
        private readonly ScrollViewer _scroll;
        private readonly TextBlock _description = U.Text("", 14, muted: true);
        private readonly TextBlock _missingKind = U.Text("", 13, muted: true);
        private readonly ComboBox _kind = Select("kind", "IssuesEditorKind");
        private readonly TextBox _name = WithId(new TextBox { MinWidth = 0 }, "IssuesEditorName");
        private readonly ComboBox _request = Select("requestServer", "IssuesEditorRequestServer");
        private readonly TextBox _url = WithId(new TextBox { PlaceholderText = "https://", FlowDirection = FlowDirection.LeftToRight, MinWidth = 0 }, "IssuesEditorUrl");
        private readonly PasswordBox _key = WithId(new PasswordBox { MinWidth = 0, PasswordRevealMode = PasswordRevealMode.Hidden }, "IssuesEditorApiKey");
        private readonly TextBlock _urlLabel = U.Text("", 14);
        private readonly TextBlock _keyLabel = U.Text("", 14);
        private readonly ToggleSwitch _match = Toggle("matchByEmail", "IssuesEditorMatchByEmail");
        private readonly ToggleSwitch _relay = Toggle("relayComments", "IssuesEditorRelayComments");
        private readonly ToggleSwitch _showMessages = Toggle("showTrackerMessages", "IssuesEditorShowTrackerMessages");
        private readonly TextBlock _categoriesNote = WithId(U.Text("", 13, muted: true), "IssuesEditorCategoriesNote");
        private readonly ToggleSwitch _enabled = Toggle("enabled", "IssuesEditorEnabled");
        private readonly StackPanel _requestRow;
        private readonly StackPanel _urlRow;
        private readonly StackPanel _keyRow;
        private readonly StackPanel _matchRow;
        private readonly StackPanel _relayRow;
        private readonly StackPanel _showRow;
        private readonly StackPanel _schemaHost = new();
        private readonly TextBlock _formError = Error("IssuesEditorFormError");
        private readonly StackPanel _conflict;
        private readonly Dictionary<string, (StackPanel Row, TextBlock Error)> _errors = new(StringComparer.Ordinal);
        private IReadOnlyList<AdminIssueTrackerRequestServer> _servers = [];
        private AdminPluginConfigView? _schema;
        private bool _syncing;

        public ContentDialog Dialog { get; }
        public Button Reload { get; } = U.Action(AdminRequestsText.T("web.admin.common.editorConflict.reload"), "IssuesEditorReload");

        public TrackerEditor(AdminIssueTrackerEditorDraft draft, XamlRoot root, AccessibilityService? accessibility)
        {
            _draft = draft;
            _root = root;
            _accessibility = accessibility;
            _conflict = WithId(new StackPanel { Spacing = 8, Children = {
                U.Text(AdminRequestsText.T("web.admin.common.editorConflict.message"), 13), Reload,
            } }, "IssuesEditorConflict");
            Reload.HorizontalAlignment = HorizontalAlignment.Left;
            _kind.PlaceholderText = E("kindPlaceholder");
            foreach (var kind in draft.Kinds)
            {
                var item = new ComboBoxItem { Tag = kind, Content = U.Text(kind.DisplayName) };
                _kind.Items.Add(item);
                if (ReferenceEquals(kind, draft.Kind)) _kind.SelectedItem = item;
            }
            _kind.IsEnabled = !draft.Editing;
            _name.Text = draft.Name;
            AutomationProperties.SetName(_name, E("name"));
            _url.Text = draft.BaseUrl;
            _match.IsOn = draft.MatchByEmail;
            _relay.IsOn = draft.RelayComments;
            _showMessages.IsOn = draft.ShowTrackerMessages;
            _enabled.IsOn = draft.Enabled;
            _requestRow = Field(U.Text(E("requestServer")), _request, "request_integration_id", E("requestServerDescription"));
            _urlRow = Field(_urlLabel, _url, "base_url");
            _keyRow = Field(_keyLabel, _key, "api_key", draft.ApiKeyStored ? E("apiKeyKeep") : null);
            _matchRow = ToggleRow(_match, "matchByEmail");
            _relayRow = ToggleRow(_relay, "relayComments", "relay_comments");
            _showRow = ToggleRow(_showMessages, "showTrackerMessages", "show_tracker_messages");
            foreach (var element in new UIElement[] { _description, _formError, _conflict, Field(U.Text(E("kind")), _kind),
                _missingKind, Field(U.Text(E("name")), _name, "name"), _requestRow, _urlRow, _keyRow,
                _matchRow, _relayRow, _showRow, _categoriesNote, ToggleRow(_enabled, "enabled"), _schemaHost }) _form.Children.Add(element);

            _scroll = WithId(new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new(0, 0, 14, 0),
                Content = _form,
            }, "IssuesEditorScroll");
            Dialog = WithId(new ContentDialog
            {
                XamlRoot = root, Title = E(draft.Editing ? "editTitle" : "addTitle"),
                PrimaryButtonText = E("save"), CloseButtonText = AdminText.T("common.cancel"),
                DefaultButton = ContentDialogButton.Primary, Content = _scroll,
            }, "IssuesEditorDialog");
            Dialog.Resources["ContentDialogMaxWidth"] = 672d;
            Fit();
            root.Changed += OnRootChanged;
            Dialog.Opened += (_, _) =>
            {
                _accessibility?.ApplySaved(Dialog);
                _name.Focus(FocusState.Programmatic);
            };

            _name.TextChanged += (_, _) => { _draft.Name = _name.Text; RenderStatus(); };
            _url.TextChanged += (_, _) => { if (!_syncing) { _draft.BaseUrl = _url.Text; RenderStatus(); } };
            _key.PasswordChanged += (_, _) => { if (!_syncing) { _draft.ApiKey = _key.Password; RenderStatus(); } };
            _enabled.Toggled += (_, _) => { _draft.Enabled = _enabled.IsOn; RenderStatus(); };
            _match.Toggled += (_, _) => { _draft.MatchByEmail = _match.IsOn; RenderStatus(); };
            _relay.Toggled += (_, _) => { _draft.RelayComments = _relay.IsOn; RenderStatus(); };
            _showMessages.Toggled += (_, _) => { _draft.ShowTrackerMessages = _showMessages.IsOn; RenderStatus(); };
            _request.SelectionChanged += (_, _) =>
            {
                if (_syncing || _request.SelectedItem is not ComboBoxItem { Tag: string id }) return;
                _draft.RequestServerId = id;
                RenderFields();
            };
            _kind.SelectionChanged += (_, _) =>
            {
                if (_kind.SelectedItem is not ComboBoxItem { Tag: AdminIssueTrackerKind kind } || !_draft.SelectKind(kind)) return;
                _syncing = true;
                _url.Text = _key.Password = "";
                _syncing = false;
                RenderKind();
            };
            RenderKind();
        }

        private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Fit();

        private void Fit()
        {
            _scroll.Width = Math.Max(220, Math.Min(672, _root.Size.Width - 32) - 58);
            _scroll.MaxHeight = Math.Max(120, _root.Size.Height - 208);
        }

        public void SetRequestServers(IReadOnlyList<AdminIssueTrackerRequestServer> servers)
        {
            _servers = servers;
            RenderRequestServers();
        }

        private void RenderKind()
        {
            var kind = _draft.Kind;
            var description = kind?.Description;
            _description.Text = string.IsNullOrWhiteSpace(description) ? E("description") : description;
            _missingKind.Text = _draft.MissingPlugin is { } plugin ? T("trackers.editor.kindMissing", new { plugin }) : "";
            _missingKind.Visibility = Visible(_missingKind.Text.Length > 0);
            _urlLabel.Text = E(kind?.BaseUrlOptional == true ? "urlOptional" : "url");
            _keyLabel.Text = E(kind?.ApiKeyOptional == true ? "apiKeyOptional" : "apiKey");
            _key.PlaceholderText = _draft.ApiKeyStored ? E("apiKeyStored") : "";
            AutomationProperties.SetName(_url, _urlLabel.Text);
            AutomationProperties.SetName(_key, _keyLabel.Text);
            _schema?.Dispose();
            _schemaHost.Children.Clear();
            _schema = _draft.Config is { Form: not null } config ? new AdminPluginConfigView(config, expandSections: true) : null;
            if (_schema != null)
            {
                _schema.DraftChanged += RenderStatus;
                _schema.Loaded += (sender, _) => _accessibility?.ApplySaved((DependencyObject)sender);
                _schemaHost.Children.Add(_schema);
            }
            RenderRequestServers();
        }

        private void RenderRequestServers()
        {
            var options = _draft.Borrowable(_servers);
            _syncing = true;
            try
            {
                _request.Items.Clear();
                Add("", E("requestServerNone"));
                foreach (var server in options) Add(server.Id, server.Name);
                _request.SelectedItem = _request.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == _draft.RequestServerId);
            }
            finally { _syncing = false; }
            _requestRow.Visibility = Visible(options.Count > 0 || _draft.Borrowing);
            RenderFields();

            void Add(string id, string label) => _request.Items.Add(new ComboBoxItem { Tag = id, Content = U.Text(label) });
        }

        private void RenderFields()
        {
            _urlRow.Visibility = _keyRow.Visibility = Visible(!_draft.Borrowing);
            _matchRow.Visibility = Visible(_draft.Kind?.MatchesReportersByEmail == true);
            _relayRow.Visibility = _showRow.Visibility = Visible(_draft.RelaysMessages);
            _categoriesNote.Text = _draft.CategoriesNote ?? "";
            _categoriesNote.Visibility = Visible(_categoriesNote.Text.Length > 0);
            RenderStatus();
        }

        public void RenderStatus()
        {
            Dialog.IsPrimaryButtonEnabled = _draft.CanSave;
            Dialog.PrimaryButtonText = E(_draft.Saving ? "saving" : "save");
            _conflict.Visibility = Visible(_draft.Conflict);
            _kind.IsEnabled = !_draft.Editing && !_draft.Saving;
            _name.IsEnabled = _request.IsEnabled = _url.IsEnabled = _key.IsEnabled = _match.IsEnabled = _relay.IsEnabled = _showMessages.IsEnabled = _enabled.IsEnabled = !_draft.Saving;
            foreach (var (key, slot) in _errors) ShowError(slot.Error, _draft.FieldErrors.GetValueOrDefault(key));
            _schema?.SetBusy(_draft.Saving);
            const string configPrefix = "config.";
            _schema?.SetServerErrors(_draft.FieldErrors.Where(field => field.Key.StartsWith(configPrefix, StringComparison.Ordinal))
                .ToDictionary(field => field.Key[configPrefix.Length..], field => field.Value, StringComparer.Ordinal));

            var messages = new List<string>();
            if (_draft.FormError is { } formError) messages.Add(formError);
            foreach (var (key, message) in _draft.FieldErrors)
            {
                if (_errors.TryGetValue(key, out var slot) && slot.Row.Visibility == Visibility.Visible) continue;
                if (key.StartsWith(configPrefix, StringComparison.Ordinal) && _schema?.HasVisibleField(key[configPrefix.Length..]) == true) continue;
                messages.Add(message);
            }
            ShowError(_formError, string.Join("\n", messages));
        }

        private StackPanel Field(TextBlock label, Control control, string? errorKey = null, string? help = null)
        {
            var row = new StackPanel { Spacing = 6, Children = { label, control } };
            if (help != null) row.Children.Add(U.Text(help, 13, muted: true));
            if (errorKey != null)
            {
                var error = Error("IssuesEditorError_" + errorKey);
                _errors[errorKey] = (row, error);
                row.Children.Add(error);
            }
            return row;
        }

        private StackPanel ToggleRow(ToggleSwitch toggle, string key, string? errorKey = null)
        {
            var labels = new StackPanel { Spacing = 2, Children = { U.Text(E(key)), U.Text(E(key + "Description"), 13, muted: true) } };
            var row = new StackPanel { Spacing = 4, Children = { labels, toggle } };
            if (errorKey != null)
            {
                var error = Error("IssuesEditorError_" + errorKey);
                _errors[errorKey] = (row, error);
                row.Children.Add(error);
            }
            return row;
        }

        private static ComboBox Select(string key, string id)
        {
            var combo = U.Select(E(key), id, []);
            combo.Width = combo.Height = double.NaN;
            combo.HorizontalAlignment = HorizontalAlignment.Stretch;
            return combo;
        }

        private static ToggleSwitch Toggle(string key, string id)
        {
            var toggle = WithId(new ToggleSwitch { MinWidth = 0, OnContent = "", OffContent = "" }, id);
            AutomationProperties.SetName(toggle, E(key));
            return toggle;
        }

        private static TextBlock Error(string id)
        {
            var error = WithId(U.Text("", 13), id);
            error.Foreground = AdminMonitorUi.Solid(AdminMonitorUi.Destructive);
            AutomationProperties.SetLiveSetting(error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
            return error;
        }

        private static void ShowError(TextBlock text, string? message)
        {
            text.Text = message ?? "";
            text.Visibility = Visible(text.Text.Length > 0);
        }

        private static string E(string key) => T("trackers.editor." + key);

        public void Dispose()
        {
            _root.Changed -= OnRootChanged;
            _syncing = true;
            _key.Password = "";
            _schema?.Dispose();
        }
    }
}
