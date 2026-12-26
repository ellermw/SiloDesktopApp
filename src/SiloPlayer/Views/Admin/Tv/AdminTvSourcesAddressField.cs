using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Documents;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>What an address field shows now.</summary>
/// <param name="Stored">An address is stored for this source; the server never sends it.</param>
/// <param name="Origin">Its scheme, host and port. Absent for a file.</param>
/// <param name="File">The file it is read from, by its path in the import folder.</param>
/// <param name="Warning">Worth a look, and no reason to stop: such as an address added before.</param>
internal sealed record AdminTvSourcesAddressState(AdminTvAddressDraft Draft, AdminTvAddressKind Kind, AdminTvSourcesSettings? Settings, bool Stored = false, string? Origin = null,
    string? File = null, string? Error = null, string? HeadersError = null, string? Warning = null);

/// <summary>
/// Where a source is read from (WebUI <c>AddressField.tsx</c>): the stored address as far as it is shown, with what replaces it, or the fields of a new
/// one. What is typed here can hold an account's password: it goes to the model and nowhere else.
/// </summary>
internal sealed class AdminTvSourcesAddressField
{
    private readonly string _id;
    private readonly StackPanel _keep = new() { Spacing = 6 };
    private readonly TextBlock _stored = Kit.Text("");
    private readonly Button _replace;
    private readonly StackPanel _edit = new() { Spacing = 12 };
    private readonly TextBlock _legend = Kit.Text("", medium: true);
    private readonly StackPanel _modes = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly RadioButton _byUrl, _byFile;
    private readonly TextBlock _label = Kit.Decorative(Kit.Text("", medium: true));
    private readonly AdminTvSourcesInput _address;
    private readonly TextBlock _error;
    private readonly AdminTvSourcesNote _warning = new("circle-alert", Kit.Polite(Kit.Text("")), AdminTvSourcesUi.Amber);
    private readonly TextBlock _help = AdminTvSourcesUi.Help("", double.PositiveInfinity);
    private readonly StackPanel _private = new() { Spacing = 4 };
    private readonly CheckBox _allowPrivate;
    private readonly StackPanel _headersPart = new() { Spacing = 6 };
    private readonly AdminTvSourcesInput _headers;
    private readonly TextBlock _headersError;
    private readonly TextBlock _headersHelp = AdminTvSourcesUi.Help("", double.PositiveInfinity);
    private readonly Button _keepCurrent;
    private AdminTvAddressDraft _draft = AdminTvAddressDraft.Keep;
    private string? _storedKey;
    private bool _syncing;

    internal StackPanel Root { get; } = new();
    internal event Action<AdminTvAddressDraft>? Changed;
    /// <summary>What has the keyboard when the address is wrong.</summary>
    internal Control Target => _keep.Visibility == Visibility.Visible ? _replace : _headersError.Visibility == Visibility.Visible ? _headers.Box : _address.Box;
    internal TextBox Box => _address.Box;

    internal AdminTvSourcesAddressField(string id)
    {
        _id = id;
        // --- What is stored
        Kit.Named(_stored, id + "Stored");
        LogsNativeUi.LeftToRight(_stored);
        _replace = Kit.Action(Text.T("live.address.replace"), id + "Replace");
        _replace.Click += (_, _) =>
        {
            Changed?.Invoke(AdminTvAddressDraft.Web);
            // The button is gone with what it was beside.
            _replace.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _address!.Box.Focus(FocusState.Programmatic));
        };
        var row = new LogsWrapPanel { Spacing = 12, RowSpacing = 6, CenterItemsVertically = true };
        row.Children.Add(_stored);
        row.Children.Add(_replace);
        _keep.Children.Add(Kit.Text(Text.T("live.address.label"), medium: true));
        _keep.Children.Add(row);
        _keep.Children.Add(AdminTvSourcesUi.Help(Text.T("live.address.writeOnly"), double.PositiveInfinity));

        // --- A new one
        var group = id + Guid.NewGuid().ToString("N");
        _byUrl = Mode("live.address.byWeb", "Url", AdminTvAddressMode.Url);
        _byFile = Mode("live.address.byFile", "File", AdminTvAddressMode.File);
        _modes.Children.Add(_byUrl);
        _modes.Children.Add(_byFile);
        _address = new("", id);
        _address.Box.FlowDirection = FlowDirection.LeftToRight;
        _address.Box.IsSpellCheckEnabled = false;
        _address.Box.IsTextPredictionEnabled = false;
        _address.Typed += text => Edit(_draft with { Value = text });
        _error = AdminTvSourcesUi.Problem(id + "Error", 12);
        Kit.Named(_warning.Block, id + "Warning");
        _warning.Block.Foreground = AdminTvSourcesUi.Amber;
        var field = new StackPanel { Spacing = 6, Children = { _label, AdminTvSourcesUi.UpTo(AdminTvSourcesUi.HelpWidth, _address.Box), _error, _warning, _help } };

        _allowPrivate = new CheckBox { Content = Kit.Text(Text.T("live.address.allowPrivate"), medium: true), MinWidth = 0, MinHeight = 0, Padding = new(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        Kit.Named(_allowPrivate, id + "AllowPrivate", Text.T("live.address.allowPrivate"));
        AutomationProperties.SetHelpText(_allowPrivate, Text.T("live.address.allowPrivateHelp"));
        _allowPrivate.Click += (_, _) => Edit(_draft with { AllowPrivate = _allowPrivate.IsChecked == true });
        var privateHelp = AdminTvSourcesUi.Help(Text.T("live.address.allowPrivateHelp"), double.PositiveInfinity);
        privateHelp.Margin = new(28, 0, 0, 0);
        _private.Children.Add(_allowPrivate);
        _private.Children.Add(privateHelp);

        _headers = new(Text.T("live.address.headers"), id + "Headers", AdminTvAddressDraft.HeadersExample);
        _headers.Box.Height = double.NaN;
        _headers.Box.MinHeight = 64;
        _headers.Box.AcceptsReturn = true;
        _headers.Box.TextWrapping = TextWrapping.NoWrap;
        _headers.Box.FontFamily = Ui.Mono;
        _headers.Box.FontSize = 12;
        _headers.Box.FlowDirection = FlowDirection.LeftToRight;
        _headers.Box.IsSpellCheckEnabled = false;
        _headers.Box.IsTextPredictionEnabled = false;
        _headers.Typed += text => Edit(_draft with { Headers = text });
        _headersError = AdminTvSourcesUi.Problem(id + "HeadersError", 12);
        _headersPart.Children.Add(Kit.Decorative(Kit.Text(Text.T("live.address.headers"), medium: true)));
        _headersPart.Children.Add(AdminTvSourcesUi.UpTo(AdminTvSourcesUi.HelpWidth, _headers.Box));
        _headersPart.Children.Add(_headersError);
        _headersPart.Children.Add(_headersHelp);

        _keepCurrent = Kit.Action(Text.T("live.address.keep"), id + "Keep", style: "GhostButtonStyle");
        _keepCurrent.HorizontalAlignment = HorizontalAlignment.Left;
        _keepCurrent.Click += (_, _) =>
        {
            Changed?.Invoke(AdminTvAddressDraft.Keep);
            _replace.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _replace.Focus(FocusState.Programmatic));
        };
        foreach (var part in new FrameworkElement[] { _legend, _modes, field, _private, _headersPart, _keepCurrent }) _edit.Children.Add(part);
        Root.Children.Add(_keep);
        Root.Children.Add(_edit);

        RadioButton Mode(string key, string name, AdminTvAddressMode mode)
        {
            var label = Kit.Text(Text.T(key), wrap: false);
            var choice = AdminTvSourcesUi.Choice(label, group, _id + "By" + name, label.Text, new(12, 8, 12, 8), Kit.RadiusLg);
            choice.Checked += (_, _) => { if (!_syncing) Edit(_draft.By(mode)); };
            return choice;
        }
    }

    private void Edit(AdminTvAddressDraft draft)
    {
        _draft = draft;
        Changed?.Invoke(draft);
    }

    internal void Show(AdminTvSourcesAddressState state)
    {
        _draft = state.Draft;
        var editing = _draft.Replaces;
        Kit.Show(_keep, !editing);
        Kit.Show(_edit, editing);
        Kit.Relabel(_replace, Text.T(state.Stored ? "live.address.replace" : "live.address.set"));
        ShowStored(state);
        if (!editing) return;

        var kind = state.Kind;
        Kit.SetText(_legend, Text.T(state.Stored ? "live.address.newLabel" : "live.address.label"));
        Kit.Show(_modes, AdminTvAddressDraft.OffersFile(kind));
        _syncing = true;
        try
        {
            var byFile = _draft.Mode == AdminTvAddressMode.File;
            if (_byFile.IsChecked != byFile) _byFile.IsChecked = byFile;
            if (_byUrl.IsChecked == byFile) _byUrl.IsChecked = !byFile;
            ((TextBlock)_byFile.Content).FontWeight = byFile ? FontWeights.Medium : FontWeights.Normal;
            ((TextBlock)_byUrl.Content).FontWeight = byFile ? FontWeights.Normal : FontWeights.Medium;
        }
        finally { _syncing = false; }
        var label = _draft.FieldLabel(kind);
        Kit.SetText(_label, label);
        AutomationProperties.SetName(_address.Box, label);
        var example = _draft.Example(kind);
        if (_address.Box.PlaceholderText != example) _address.Box.PlaceholderText = example;
        _address.Show(_draft.Value);
        AdminTvSourcesUi.Say(_error, state.Error);
        _address.Refuse(!string.IsNullOrEmpty(state.Error));
        _warning.Say(state.Warning);
        var help = _draft.Help(kind, state.Settings);
        Kit.SetText(_help, help);
        AutomationProperties.SetHelpText(_address.Box, help);
        Kit.Show(_private, _draft.OffersPrivate(kind));
        if (_allowPrivate.IsChecked != _draft.AllowPrivate) _allowPrivate.IsChecked = _draft.AllowPrivate;
        Kit.Show(_headersPart, _draft.OffersHeaders(kind));
        _headers.Show(_draft.Headers);
        AdminTvSourcesUi.Say(_headersError, state.HeadersError);
        _headers.Refuse(!string.IsNullOrEmpty(state.HeadersError));
        Kit.SetText(_headersHelp, AdminTvAddressDraft.HeadersHelp(kind));
        Kit.Show(_keepCurrent, state.Stored);
    }

    private void ShowStored(AdminTvSourcesAddressState state)
    {
        var key = state.Stored + "\n" + state.Origin + "\n" + state.File + "\n" + state.Kind;
        if (key == _storedKey) return;
        _storedKey = key;
        _stored.Inlines.Clear();
        if (!string.IsNullOrEmpty(state.File)) Add(Text.T("live.address.isFile", ("file", Text.Path(state.File))), Kit.Muted);
        else if (state.Stored && !string.IsNullOrEmpty(state.Origin))
        {
            Add(state.Origin, Kit.Ink);
            if (state.Kind != AdminTvAddressKind.Tuner) Add(Text.HiddenPath, Kit.Muted);
        }
        else Add(AdminTvAddressDraft.StoredText(state.Kind, state.Stored), Kit.Muted);

        void Add(string text, Microsoft.UI.Xaml.Media.Brush ink) => _stored.Inlines.Add(new Run { Text = text, Foreground = ink });
    }
}
