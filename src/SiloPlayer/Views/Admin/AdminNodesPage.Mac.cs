using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using Windows.ApplicationModel.DataTransfer;
using U = SiloPlayer.Controls.AdminSettingsUi;
using N = SiloPlayer.Core.Services.Admin.AdminPlaybackNodePresentation;

namespace SiloPlayer.Views.Admin;

/// <summary>Official 7fc2ead30: a Mac added from the Add Transcode Node dialog (#6077, #6203, #6166) and path mappings on a transcode node (#6078).</summary>
public sealed partial class AdminNodesPage
{
    // Examples, not text: an address or a path reads the same in every language.
    private const string ServerAddressExample = "http://192.168.1.10:8090", MacAddressExample = "http://mac-mini.example:8100";
    private const string ServerPathExample = "/mnt/media", NodePathExample = "/Volumes/media";
    private static readonly Windows.UI.Color Emerald = Windows.UI.Color.FromArgb(255, 0x34, 0xD3, 0x99), Amber = Windows.UI.Color.FromArgb(255, 0xFB, 0xBF, 0x24);

    private const string SiloNodeMacReleases = "https://github.com/Silo-Server/silo-node-mac/releases/latest";
    private bool CanPairMac => _controller?.State.Capabilities is { Available: true, MacPairing: true };
    /// <summary>Opens a link; the fixture replaces it. Only links that passed the safe-link policy reach it.</summary>
    public Func<Uri, Task<bool>> Launcher { get; set; } = async uri => await Windows.System.Launcher.LaunchUriAsync(uri);

    /// <summary>A text box that fills its row: the dialog fields of this page are full width.</summary>
    private static TextBox Field(string label, string id, string placeholder = "", bool ltr = false)
    {
        var box = U.Input(label, id, placeholder); box.Width = double.NaN; box.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (ltr) box.FlowDirection = FlowDirection.LeftToRight;
        return box;
    }
    private static TextBlock Colored(string text, Windows.UI.Color color, double size = 12) { var line = U.Text(text, size); line.Foreground = new SolidColorBrush(color); return line; }
    private static FrameworkElement Labeled(string label, FrameworkElement control, double size = 14, bool muted = false)
    {
        var row = new StackPanel { Spacing = 8 }; var text = U.Text(label, size, muted); if (!muted) text.FontWeight = Microsoft.UI.Text.FontWeights.Medium; row.Children.Add(text); row.Children.Add(control); return row;
    }

    // ---- node card: library folders the node could not see or may not read ----

    /// <summary>Official NodeUnreadableFoldersLines: a warning line per kind, its count label, the folders left to right in the mono face, and the meaning as a tooltip.</summary>
    private static void AddFolderLines(StackPanel details, AdminPlaybackNode node)
    {
        if (node.Type != "transcode") return;
        var missing = N.MissingFolders(node); var denied = N.DeniedFolders(node);
        if (missing.Count > 0) details.Children.Add(FoldersLine("folder-x", T("web.admin.nodes.missingFolders.line", new { count = missing.Count }), T("web.admin.nodes.missingFolders.meaning"), missing, "NodeMissingFolders_" + node.Id));
        if (denied.Count > 0) details.Children.Add(FoldersLine("folder-lock", T("web.admin.nodes.deniedFolders.line", new { count = denied.Count }), T("web.admin.nodes.deniedFolders.meaning"), denied, "NodeDeniedFolders_" + node.Id));
    }
    private static FrameworkElement FoldersLine(string icon, string label, string meaning, IReadOnlyList<string> folders, string id)
    {
        var row = new LogsWrapPanel { Spacing = 8, RowSpacing = 4 };
        var glyph = AdminPlaybackNodeIcons.Icon(icon, 12, new SolidColorBrush(Warning)); glyph.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(glyph);
        var text = U.Text(label, 12); text.Foreground = new SolidColorBrush(Warning); text.FontWeight = Microsoft.UI.Text.FontWeights.Medium; row.Children.Add(text);
        foreach (var folder in folders.Take(32)) { var path = Mono(AdminPathText.Isolate(P(folder, 1024))); path.VerticalAlignment = VerticalAlignment.Center; path.MaxWidth = 480; row.Children.Add(path); }
        var line = new Border { Child = row, Margin = new(0, 6, 0, 0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        ToolTipService.SetToolTip(line, meaning); AutomationProperties.SetName(line, label + " " + string.Join(", ", folders.Take(32))); AutomationProperties.SetHelpText(line, meaning); AutomationProperties.SetAutomationId(line, id);
        return line;
    }

    // ---- node editor: Library folders on this node ----

    /// <summary>
    /// Official NodePathMappings: rows of server folder and node folder, stacked (library paths are long and the dialog is narrow), with remove, the help text, the server's
    /// library folders offered for the server side, the node's missing and denied notes, and the incomplete message. Shown only while the node reads its own library mount.
    /// </summary>
    private sealed class PathMappingsSection
    {
        private readonly AdminPlaybackNodeEditor _editor; private readonly bool _supported; private readonly Action _changed;
        private readonly HashSet<string> _missing, _denied; private IReadOnlyList<string> _suggestions = [];
        private readonly StackPanel _rows = new() { Spacing = 8 };
        private readonly TextBlock _incomplete = U.Text(T("web.admin.nodes.form.pathMappings.incomplete"), 12);
        private readonly List<(AdminNodePathMappingDraft Row, Control Server, TextBox Node)> _inputs = [];
        private bool _syncing;
        public StackPanel Root { get; } = new() { Spacing = 12 };
        public bool Disabled { set { foreach (var control in Descendants(Root).OfType<Control>()) control.IsEnabled = !value; } }
        public PathMappingsSection(AdminPlaybackNodeEditor editor, bool supported, Action changed)
        {
            _editor = editor; _supported = supported; _changed = changed;
            _missing = N.MissingFolders(editor.Target).ToHashSet(StringComparer.Ordinal); _denied = N.DeniedFolders(editor.Target).ToHashSet(StringComparer.Ordinal);
            var heading = new StackPanel { Spacing = 4 }; var title = U.Text(T("web.admin.nodes.form.pathMappings.heading")); heading.Children.Add(title); heading.Children.Add(U.Text(T("web.admin.nodes.form.pathMappings.help"), 13, true));
            AutomationProperties.SetAutomationId(Root, "NodePathMappings");
            _incomplete.Foreground = new SolidColorBrush(Danger); AutomationProperties.SetLiveSetting(_incomplete, AutomationLiveSetting.Polite); AutomationProperties.SetAutomationId(_incomplete, "NodePathMappingsIncomplete");
            var add = U.Action("", "NodePathMappingAdd"); var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var plus = AdminPlaybackNodeIcons.Icon("plus", 14, U.Brush("PrimaryTextBrush")); plus.VerticalAlignment = VerticalAlignment.Center; content.Children.Add(plus);
            content.Children.Add(new TextBlock { Text = T("web.admin.nodes.form.pathMappings.add"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            add.Content = content; add.Height = 32; add.HorizontalAlignment = HorizontalAlignment.Left; AutomationProperties.SetName(add, T("web.admin.nodes.form.pathMappings.add"));
            add.Click += (_, _) => { _editor.PathMappings.Add(new AdminNodePathMappingDraft()); RenderRows(); _changed(); };
            Root.Children.Add(heading); Root.Children.Add(_rows); Root.Children.Add(_incomplete); Root.Children.Add(add);
            RenderRows(); Update();
        }
        /// <summary>The server's library folders, once read: offered while the server side is typed (the web's datalist).</summary>
        public IReadOnlyList<string> Suggestions { set { _suggestions = value; } }
        public void Update()
        {
            Root.Visibility = _editor.ShowsPathMappings(_supported) ? Visibility.Visible : Visibility.Collapsed;
            _incomplete.Visibility = _editor.PathMappings.Any(row => row.IsIncomplete) ? Visibility.Visible : Visibility.Collapsed;
            _rows.Visibility = _editor.PathMappings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        /// <summary>Back to the rows the dialog opened with for a new node: none.</summary>
        public void Reset() { _editor.PathMappings.Clear(); RenderRows(); _changed(); }
        public void Clear() { _syncing = true; foreach (var (_, server, node) in _inputs) { if (server is AutoSuggestBox box) box.Text = ""; node.Text = ""; } _rows.Children.Clear(); _inputs.Clear(); }
        private void RenderRows()
        {
            _rows.Children.Clear(); _inputs.Clear();
            for (var index = 0; index < _editor.PathMappings.Count; index++)
            {
                var row = _editor.PathMappings[index]; var position = index + 1;
                var server = new AutoSuggestBox { Text = row.ServerPath, PlaceholderText = ServerPathExample, FontFamily = new("Consolas"), FontSize = 12, FlowDirection = FlowDirection.LeftToRight, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 36, UpdateTextOnSelect = true };
                AutomationProperties.SetName(server, T("web.admin.nodes.form.pathMappings.serverLabel")); AutomationProperties.SetAutomationId(server, "NodePathMappingServer_" + position);
                var node = Field(T("web.admin.nodes.form.pathMappings.nodeLabel"), "NodePathMappingNode_" + position, NodePathExample, ltr: true); node.Text = row.NodePath; node.FontFamily = new("Consolas"); node.FontSize = 12;
                var fieldBorder = node.BorderBrush; server.Resources["TextControlBorderBrushPointerOver"] = fieldBorder;
                // The suggestion box's own text box takes no background or border from it: give it the node field's look, so both inputs match and an incomplete one turns red.
                TextBox? serverBox = null;
                void ServerLook(bool invalid)
                {
                    if (serverBox == null) return;
                    serverBox.Background = node.Background; serverBox.CornerRadius = node.CornerRadius; serverBox.Padding = node.Padding; serverBox.Resources["TextControlBorderBrushPointerOver"] = fieldBorder;
                    serverBox.BorderBrush = invalid ? new SolidColorBrush(Danger) : fieldBorder;
                }
                server.Loaded += (_, _) => { serverBox ??= Inner<TextBox>(server); ServerLook(row.IsIncomplete); };
                var missing = Colored(T("web.admin.nodes.form.pathMappings.missing"), Warning); var denied = Colored(T("web.admin.nodes.form.pathMappings.denied"), Warning);
                AutomationProperties.SetAutomationId(missing, "NodePathMappingMissing_" + position); AutomationProperties.SetAutomationId(denied, "NodePathMappingDenied_" + position);
                void Notes()
                {
                    var nodePath = row.NodePath.Trim();
                    missing.Visibility = _missing.Contains(nodePath) ? Visibility.Visible : Visibility.Collapsed; denied.Visibility = _denied.Contains(nodePath) ? Visibility.Visible : Visibility.Collapsed;
                    var invalid = row.IsIncomplete; var flagged = invalid || missing.Visibility == Visibility.Visible || denied.Visibility == Visibility.Visible;
                    ServerLook(invalid); node.BorderBrush = flagged ? new SolidColorBrush(Danger) : fieldBorder;
                }
                node.TextChanged += (_, _) => { if (_syncing) return; row.NodePath = node.Text; Notes(); _changed(); };
                server.TextChanged += (_, args) =>
                {
                    if (_syncing) return; row.ServerPath = server.Text;
                    if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) server.ItemsSource = Matching(server.Text);
                    Notes(); _changed();
                };
                server.GotFocus += (_, _) => { if (_suggestions.Count > 0 && server.ItemsSource == null) server.ItemsSource = Matching(server.Text); };
                server.SuggestionChosen += (_, args) => { if (args.SelectedItem is string chosen) { row.ServerPath = chosen; Notes(); _changed(); } };
                var fields = new StackPanel { Spacing = 8 };
                fields.Children.Add(Labeled(T("web.admin.nodes.form.pathMappings.serverLabel"), server, 12, true)); fields.Children.Add(Labeled(T("web.admin.nodes.form.pathMappings.nodeLabel"), node, 12, true));
                var remove = IconAction(T("web.admin.nodes.form.pathMappings.removeAria", new { index = position }), "NodePathMappingRemove_" + position, "trash-2");
                remove.Content = AdminPlaybackNodeIcons.Icon("trash-2", 14, new SolidColorBrush(Danger)); remove.BorderThickness = new(0); remove.Margin = new(0, 24, 0, 0); remove.VerticalAlignment = VerticalAlignment.Top;
                remove.Click += (_, _) => { _editor.PathMappings.Remove(row); RenderRows(); _changed(); };
                var line = new Grid { ColumnSpacing = 8 }; line.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                line.Children.Add(fields); Grid.SetColumn(remove, 1); line.Children.Add(remove);
                var card = new StackPanel { Spacing = 8 }; card.Children.Add(line); card.Children.Add(missing); card.Children.Add(denied);
                _rows.Children.Add(new Border { Child = card, Padding = new(12), CornerRadius = new(6), BorderThickness = new(1), BorderBrush = U.Brush("BorderBrush") });
                _inputs.Add((row, server, node)); Notes();
            }
            Update();
        }
        private IReadOnlyList<string> Matching(string typed)
        {
            var text = typed.Trim();
            return _suggestions.Where(path => text.Length == 0 || path.Contains(text, StringComparison.OrdinalIgnoreCase)).Take(50).ToArray();
        }
    }

    // ---- Add Transcode Node: how the node runs ----

    /// <summary>
    /// Official #6203 TranscodeNodeKindPicker: two choice cards, "Silo container" and "Mac with Apple silicon", at the top of the Add Transcode Node dialog.
    /// Two columns from a 640 px window, one below it. It also holds the dialog at the web's one width (sm:max-w-xl) whichever side shows.
    /// </summary>
    private sealed class NodeKindPicker
    {
        private readonly Border[] _cards; private readonly RadioButton[] _radios;
        private readonly XamlRoot _window; private readonly Windows.Foundation.TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> _resized;
        public Grid Root { get; } = new() { ColumnSpacing = 8, RowSpacing = 8 };
        public NodeKindPicker(XamlRoot root, FrameworkElement host, Action<bool> chosen)
        {
            _radios = [new() { GroupName = "NodeKind", IsChecked = true }, new() { GroupName = "NodeKind" }];
            _cards = new Border[2];
            foreach (var (index, key) in new[] { (0, "container"), (1, "mac") })
            {
                var title = T("web.admin.nodes.addTranscode." + key); var hint = T("web.admin.nodes.addTranscode." + key + "Hint");
                var radio = _radios[index]; _cards[index] = AdminUsersFormKit.ChoiceCard(radio, title, hint);
                radio.VerticalAlignment = VerticalAlignment.Top; radio.VerticalContentAlignment = VerticalAlignment.Top; radio.Padding = new(8, 0, 0, 0);
                AutomationProperties.SetName(radio, title); AutomationProperties.SetHelpText(radio, hint); AutomationProperties.SetAutomationId(radio, "NodeKind_" + key);
                Root.Children.Add(_cards[index]);
            }
            AutomationProperties.SetName(Root, T("web.admin.nodes.addTranscode.kindLabel")); AutomationProperties.SetAutomationId(Root, "NodeKindPicker");
            foreach (var radio in _radios) radio.Checked += (sender, _) => { Paint(); chosen(ReferenceEquals(sender, _radios[1])); };
            void Lay()
            {
                host.MinWidth = Math.Clamp(root.Size.Width - 52, 0, 525);
                var columns = root.Size.Width >= 640 ? 2 : 1;
                if (Root.ColumnDefinitions.Count == columns) return;
                Root.ColumnDefinitions.Clear(); Root.RowDefinitions.Clear();
                for (var i = 0; i < columns; i++) Root.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                for (var i = 0; i < 2 / columns; i++) Root.RowDefinitions.Add(new() { Height = GridLength.Auto });
                for (var i = 0; i < 2; i++) { Grid.SetColumn(_cards[i], i % columns); Grid.SetRow(_cards[i], i / columns); }
            }
            // The window, not the cards: a dialog whose width does not change with it would keep its two columns.
            _window = root; _resized = (_, _) => Lay(); root.Changed += _resized; Lay(); Paint();
        }
        public void Detach() => _window.Changed -= _resized;
        public void SelectMac(bool mac) => _radios[mac ? 1 : 0].IsChecked = true;
        /// <summary>Held while the container form saves or a pairing is being created.</summary>
        public bool Enabled { set { for (var i = 0; i < 2; i++) { _radios[i].IsEnabled = value; _cards[i].Opacity = value ? 1 : 0.6; } } }
        private void Paint() { for (var i = 0; i < 2; i++) AdminUsersFormKit.PaintChoice(_cards[i], _radios[i].IsChecked == true); }
    }

    // ---- Add a Mac ----

    private enum MacStage { Form, Creating, Paired }

    /// <summary>The Mac side of the Add Transcode Node dialog: its panel, what the dialog's buttons do while it shows, and how it is forgotten.</summary>
    private sealed record MacPane(FrameworkElement Root, Func<Task> Create, Func<Task> Revoke, Action Refresh, Action Close);

    /// <summary>
    /// Official AddMacNode, rendered inside the Add Transcode Node dialog. Each showing starts afresh, as on the web; switching back to the container form,
    /// closing the dialog or losing the authority forgets everything, so a pairing still being created is never shown.
    /// </summary>
    private MacPane ShowMacPane(ContentDialog dialog, AdminPlaybackNodesController controller, MonitorAuthorityLease owner, Action<MacStage> stage)
    {
        var api = App.Services.GetRequiredService<AdminPlaybackAdministrationApi>();
        var session = new AdminNodeMacPairingSession(api, owner);
        var form = new AdminNodeMacPairingForm(); try { form.SignedIn = owner.Context.BaseUrl; } catch { }
        var group = _group ?? ""; var closed = false; var syncing = false; var reading = false; var connectionsError = false;
        // The command and pairing text: only here, while this dialog is open. Never in state, a log, a tooltip or an automation property.
        string? command = null, pairingText = null;
        var body = new StackPanel { Spacing = 16 };
        // ---- the form ----
        var formPanel = new StackPanel { Spacing = 16 }; body.Children.Add(formPanel);
        formPanel.Children.Add(U.Text(T("web.admin.nodes.addMac.requirements"), 14, true));
        var name = Field(T("web.admin.nodes.addMac.nameLabel"), "AddMacName"); name.Text = form.Name; name.MaxLength = AdminNodeMacPairingForm.MaxName;
        formPanel.Children.Add(Labeled(T("web.admin.nodes.addMac.nameLabel"), name));
        var choices = new StackPanel { Spacing = 8 }; var legend = U.Text(T("web.admin.nodes.addMac.connectionLabel")); legend.FontWeight = Microsoft.UI.Text.FontWeights.Medium; choices.Children.Add(legend);
        var radios = new List<RadioButton>();
        foreach (var (choice, key) in new[] { (AdminNodeMacConnection.Local, "local"), (AdminNodeMacConnection.Tailscale, "tailscale"), (AdminNodeMacConnection.Custom, "custom") })
        {
            var text = new StackPanel { Spacing = 2 }; var label = U.Text(T("web.admin.nodes.addMac.connection." + key), 14); label.FontWeight = Microsoft.UI.Text.FontWeights.Medium; text.Children.Add(label); text.Children.Add(U.Text(T("web.admin.nodes.addMac.connection." + key + "Hint"), 12, true));
            var radio = new RadioButton { Content = text, GroupName = "AddMacConnection", IsChecked = form.Connection == choice, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top, MinWidth = 0, Tag = choice, Padding = new(8, 0, 0, 0) };
            AutomationProperties.SetName(radio, T("web.admin.nodes.addMac.connection." + key)); AutomationProperties.SetAutomationId(radio, "AddMacConnection_" + key);
            radios.Add(radio); choices.Children.Add(new Border { Child = radio, Padding = new(12, 10, 12, 10), CornerRadius = new(6), BorderThickness = new(1), BorderBrush = U.Brush("BorderBrush") });
        }
        formPanel.Children.Add(choices);
        var server = Field(T("web.admin.nodes.addMac.serverAddressLabel"), "AddMacServerAddress", ServerAddressExample, ltr: true); server.InputScope = new() { Names = { new(Microsoft.UI.Xaml.Input.InputScopeNameValue.Url) } };
        var publicWarning = Colored(T("web.admin.nodes.addMac.publicWarning"), Amber); var unencrypted = Colored(T("web.admin.nodes.addMac.unencryptedWarning"), Amber);
        AutomationProperties.SetAutomationId(publicWarning, "AddMacPublicWarning"); AutomationProperties.SetAutomationId(unencrypted, "AddMacUnencryptedWarning");
        var serverRow = new StackPanel { Spacing = 8 }; serverRow.Children.Add(Labeled(T("web.admin.nodes.addMac.serverAddressLabel"), server)); serverRow.Children.Add(publicWarning); serverRow.Children.Add(unencrypted); formPanel.Children.Add(serverRow);
        var mac = Field(T("web.admin.nodes.addMac.macAddressLabel"), "AddMacAddress", MacAddressExample, ltr: true); mac.InputScope = new() { Names = { new(Microsoft.UI.Xaml.Input.InputScopeNameValue.Url) } };
        var macRow = Labeled(T("web.admin.nodes.addMac.macAddressLabel"), mac); formPanel.Children.Add(macRow);
        var connectionsFailed = new Grid { ColumnSpacing = 12 }; connectionsFailed.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); connectionsFailed.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var failedText = U.Text(T("web.admin.nodes.addMac.connectionsFailed"), 14); failedText.Foreground = new SolidColorBrush(Danger); connectionsFailed.Children.Add(failedText);
        var retry = U.Action(T("common.retry"), "AddMacConnectionsRetry"); retry.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(retry, 1); connectionsFailed.Children.Add(retry);
        AutomationProperties.SetLiveSetting(connectionsFailed, AutomationLiveSetting.Assertive); AutomationProperties.SetAutomationId(connectionsFailed, "AddMacConnectionsFailed");
        formPanel.Children.Add(connectionsFailed);
        var error = U.Text("", 14); error.Foreground = new SolidColorBrush(Danger); AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite); AutomationProperties.SetAutomationId(error, "AddMacError"); body.Children.Add(error);
        // ---- after creation ----
        var createdPanel = new StackPanel { Spacing = 16, Visibility = Visibility.Collapsed };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var tabApp = U.Action(T("web.admin.nodes.addMac.appTab"), "AddMacTab_app", pill: true); var tabTerminal = U.Action(T("web.admin.nodes.addMac.terminalTab"), "AddMacTab_terminal", pill: true);
        tabs.Children.Add(tabApp); tabs.Children.Add(tabTerminal); createdPanel.Children.Add(new Border { Child = tabs, Padding = new(3), CornerRadius = new(19), Background = U.Brush("SecondaryBackgroundBrush"), HorizontalAlignment = HorizontalAlignment.Left });
        var (terminalPanel, terminalBox, terminalCopy) = CopyBlock(T("web.admin.nodes.addMac.terminalHelp"), "AddMacCommand", "AddMacCopy_terminal");
        var (appPanel, appBox, appCopy) = CopyBlock(T("web.admin.nodes.addMac.appHelp"), "AddMacPairingText", "AddMacCopy_app");
        // Official #6166: where to get the app, under the help and above the pairing text.
        var download = U.Action("", "AddMacDownload"); SetCopyLabel(download, T("web.admin.nodes.addMac.downloadApp"), "download"); download.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(download, T("web.admin.nodes.addMac.downloadApp")); appPanel.Children.Insert(1, download);
        download.Click += async (_, _) =>
        {
            if (closed || !owner.IsCurrent || !ExternalBrowserUrlPolicy.TryGetSafeUri(SiloNodeMacReleases, out var uri)) return;
            try { await Launcher(uri); } catch (Exception failure) when (failure is not OutOfMemoryException) { }
        };
        createdPanel.Children.Add(appPanel); createdPanel.Children.Add(terminalPanel);
        var status = new StackPanel { Spacing = 4 }; AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite); AutomationProperties.SetAutomationId(status, "AddMacStatus"); createdPanel.Children.Add(status);
        var revokeError = U.Text("", 14); revokeError.Foreground = new SolidColorBrush(Danger); AutomationProperties.SetAutomationId(revokeError, "AddMacRevokeError"); createdPanel.Children.Add(revokeError);
        body.Children.Add(createdPanel);
        dialog.PrimaryButtonText = T("web.admin.nodes.addMac.create"); dialog.SecondaryButtonText = ""; dialog.CloseButtonText = T("common.cancel"); dialog.DefaultButton = ContentDialogButton.Primary;
        var showApp = true;
        void SelectTab(bool app)
        {
            showApp = app; terminalPanel.Visibility = app ? Visibility.Collapsed : Visibility.Visible; appPanel.Visibility = app ? Visibility.Visible : Visibility.Collapsed;
            foreach (var (tab, active) in new[] { (tabTerminal, !app), (tabApp, app) })
            {
                tab.Background = active ? U.Brush("AppBackgroundBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent); tab.BorderThickness = new(0);
                tab.Foreground = U.Brush(active ? "PrimaryTextBrush" : "SecondaryTextBrush"); AutomationProperties.SetItemStatus(tab, active ? "Selected" : "");
            }
        }
        tabTerminal.Click += (_, _) => SelectTab(false); tabApp.Click += (_, _) => SelectTab(true); SelectTab(showApp);
        terminalCopy.Click += (_, _) => Copy(command, terminalCopy); appCopy.Click += (_, _) => Copy(pairingText, appCopy);
        foreach (var radio in radios) radio.Checked += (_, _) => { if (!syncing && radio.Tag is AdminNodeMacConnection choice) { form.Choose(choice); Refresh(); } };
        name.TextChanged += (_, _) => { if (!syncing) { form.Name = name.Text; Refresh(); } };
        // TextChanging runs inside the sync guard for programmatic writes; defer UI updates to TextChanged.
        server.TextChanging += (_, _) => { if (!syncing) form.Address = server.Text; };
        server.TextChanged += (_, _) => { if (!syncing && form.Address != null) Refresh(); };
        mac.TextChanged += (_, _) => { if (!syncing) { form.MacAddress = mac.Text; Refresh(); } };
        async Task ReadConnections()
        {
            if (reading || closed) return; reading = true; Refresh();
            try { form.Connections = await api.ConnectionsAsync(owner, owner.Token); form.ConnectionsLoaded = true; }
            catch (Exception failure) when (failure is not OutOfMemoryException) { form.Connections = null; form.ConnectionsLoaded = false; connectionsError = true; }
            finally { reading = false; }
            if (form.ConnectionsLoaded) connectionsError = false;
            if (!closed) Refresh();
        }
        retry.Click += async (_, _) => await ReadConnections();
        void Refresh()
        {
            if (closed) return;
            syncing = true;
            try
            {
                if (form.Address == null && server.Text != form.ServerAddress) server.Text = form.ServerAddress;
                foreach (var radio in radios) radio.IsChecked = (AdminNodeMacConnection)radio.Tag == form.Connection;
            }
            finally { syncing = false; }
            macRow.Visibility = form.Connection == AdminNodeMacConnection.Custom ? Visibility.Visible : Visibility.Collapsed;
            publicWarning.Visibility = form.PublicAddress ? Visibility.Visible : Visibility.Collapsed; unencrypted.Visibility = form.Unencrypted ? Visibility.Visible : Visibility.Collapsed;
            connectionsFailed.Visibility = connectionsError ? Visibility.Visible : Visibility.Collapsed; retry.IsEnabled = !reading;
            if (!session.Created)
            {
                var state = controller.State;
                dialog.IsPrimaryButtonEnabled = form.CanCreate && !session.Creating && state.CanWrite;
                error.Text = (state.ReviewRequired ? state.Error : session.CreateError) ?? "";
                stage(session.Creating ? MacStage.Creating : MacStage.Form);
            }
            error.Visibility = error.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        void ShowCreated()
        {
            if (closed || command == null || pairingText == null) return;
            formPanel.Visibility = Visibility.Collapsed; createdPanel.Visibility = Visibility.Visible; error.Text = ""; error.Visibility = Visibility.Collapsed; stage(MacStage.Paired);
            terminalBox.Text = command; appBox.Text = pairingText; SelectTab(showApp);
            dialog.PrimaryButtonText = ""; dialog.CloseButtonText = T("common.done"); dialog.DefaultButton = ContentDialogButton.Close;
            ShowStatus();
        }
        void ShowStatus()
        {
            if (closed || !session.Created) return;
            var line = AdminNodeMacStatus.For(session.Pairing, session.Name ?? ""); status.Children.Clear();
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (line.Kind is AdminNodeMacStatusKind.Waiting or AdminNodeMacStatusKind.Checking) row.Children.Add(new ProgressRing { Width = 16, Height = 16, IsActive = true, VerticalAlignment = VerticalAlignment.Center });
            if (line.Kind == AdminNodeMacStatusKind.Confirmed) { var check = AdminPlaybackNodeIcons.Icon("check", 16, new SolidColorBrush(Emerald)); check.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(check); }
            var text = line.Kind switch { AdminNodeMacStatusKind.Confirmed => Colored(line.Text, Emerald, 14), AdminNodeMacStatusKind.Failed => Colored(line.Text, Amber, 14), _ => U.Text(line.Text, 14, true) };
            AutomationProperties.SetAutomationId(text, "AddMacStatusText"); row.Children.Add(text); status.Children.Add(row);
            if (line.Detail != null) status.Children.Add(U.Text(line.Detail, 14, true));
            var open = session.IsOpen;
            dialog.SecondaryButtonText = open ? T("web.admin.nodes.addMac.cancelPairing") : ""; dialog.IsSecondaryButtonEnabled = open && !session.Revoking;
            revokeError.Text = open ? session.RevokeError ?? "" : ""; revokeError.Visibility = revokeError.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        session.Changed += () => DispatcherQueue.TryEnqueue(() => { if (!closed) { if (session.Created) ShowStatus(); else Refresh(); } });
        session.NodesChanged += () => DispatcherQueue.TryEnqueue(() => { if (!closed && owner.IsCurrent && ReferenceEquals(controller, _controller) && !controller.State.ReviewRequired) _ = controller.ReloadAsync(); });
        async Task Create()
        {
            if (closed || session.Creating || session.Created || !form.CanCreate || !owner.IsCurrent) return;
            dialog.IsPrimaryButtonEnabled = false; stage(MacStage.Creating);
            // Sent once. The answer reaches this dialog only while it is open; afterwards it changes nothing.
            // Read during the reveal itself: the API blanks the answer's secret as soon as the reveal returns.
            await session.CreateAsync(form, group, created =>
            {
                var shownCommand = created.Command; var shownText = created.PairingText;
                DispatcherQueue.TryEnqueue(() => { if (closed) return; command = shownCommand; pairingText = shownText; ShowCreated(); });
            }, controller);
            Refresh();
        }
        // Closing forgets the pairing's secret: nothing kept here, in the boxes or on the dialog, and the session stops reading.
        void Close() { if (closed) return; closed = true; session.Dispose(); command = null; pairingText = null; terminalBox.Text = ""; appBox.Text = ""; body.Children.Clear(); }
        Refresh(); _ = ReadConnections();
        return new MacPane(body, Create, async () => { if (!closed) await session.RevokeAsync(); }, Refresh, Close);
        void Copy(string? value, Button button)
        {
            if (closed || string.IsNullOrEmpty(value) || !owner.IsCurrent) return;
            // The text carries a one-time secret: kept out of clipboard history and cloud sync, which would outlive this dialog.
            try
            {
                var data = new DataPackage(); data.SetText(value);
                if (Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false })) SetCopyLabel(button, T("web.admin.nodes.addMac.copied"), "check");
                else error.Text = T("web.admin.nodes.key.copyFailed");
            }
            catch { error.Text = T("web.admin.nodes.key.copyFailed"); }
            error.Visibility = error.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    private static T? Inner<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T direct) return direct;
            var nested = Inner<T>(child); if (nested != null) return nested;
        }
        return null;
    }
    private static void SetCopyLabel(Button button, string label, string icon)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var glyph = AdminPlaybackNodeIcons.Icon(icon, 14, U.Brush("PrimaryTextBrush")); glyph.VerticalAlignment = VerticalAlignment.Center; content.Children.Add(glyph);
        content.Children.Add(new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        button.Content = content;
    }
    /// <summary>Official CopyBlock: the help line, the text in a monospace box that wraps and scrolls, and a Copy button that turns to Copied.</summary>
    private static (StackPanel Panel, TextBox Box, Button Copy) CopyBlock(string help, string id, string copyId)
    {
        var panel = new StackPanel { Spacing = 8 }; panel.Children.Add(U.Text(help, 14, true));
        var box = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, FontFamily = new("Consolas"), FontSize = 12, MaxHeight = 160, MinHeight = 36, Padding = new(12),
            CornerRadius = new(6), FlowDirection = FlowDirection.LeftToRight, Background = U.Brush("SecondaryBackgroundBrush"), BorderBrush = U.Brush("BorderBrush"), BorderThickness = new(1),
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        AutomationProperties.SetAutomationId(box, id); panel.Children.Add(box);
        var copy = U.Action(T("web.admin.nodes.addMac.copy"), copyId, secondary: true); copy.Height = 32; copy.HorizontalAlignment = HorizontalAlignment.Left; SetCopyLabel(copy, T("web.admin.nodes.addMac.copy"), "copy");
        panel.Children.Add(copy);
        return (panel, box, copy);
    }
}
