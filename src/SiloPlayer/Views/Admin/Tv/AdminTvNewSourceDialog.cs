using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The dialog that adds a tuner, a playlist or a guide source (WebUI <c>NewSourceDialog.tsx</c>). The model holds the form; after a channel source was
/// added the same dialog offers a guide.
/// </summary>
internal sealed class AdminTvNewSourceDialog
{
    /// <summary>The height of a tuner in the list, whose room is kept while the network is searched.</summary>
    private const double TunerHeight = 62;

    private readonly AdminTvSourcesController _page;
    private readonly AdminTvNewSource _adding;
    private readonly ContentDialog _dialog;
    private readonly TextBlock _description = Kit.Text("", muted: true);
    private readonly ContentControl _form = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    private readonly StackPanel _kindPart = new() { Spacing = 8 };
    private readonly RadioButton _tuner, _playlist;
    private readonly StackPanel _tunerPart = new() { Spacing = 8 };
    private readonly StackPanel _looking = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _state = new() { MinHeight = TunerHeight };
    private readonly TextBlock _scanError = AdminTvSourcesUi.Problem("TvNewSourceScanError");
    private readonly TextBlock _noTuners = Kit.Polite(Kit.Text(Text.T("live.new.tuners.none"), muted: true));
    private readonly StackPanel _found = new() { Spacing = 8 };
    private readonly AdminTvSourcesViews<AdminTvSourcesTuner, AdminTvNewSourceTuner> _tuners;
    private readonly AdminTvNewSourceTuner _manual;
    private readonly TextBlock _tunerError = AdminTvSourcesUi.Problem("TvNewSourceTunerError", 12);
    private readonly Button _again;
    private readonly AdminTvSourcesInput _name, _limit;
    private readonly AdminTvSourcesField _nameField, _limitField;
    private readonly AdminTvSourcesAddressField _address = new("TvNewSourceAddress");
    private readonly AdminTvSourcesTestView _tested = new("TvNewSourceTest");
    private readonly TextBlock _error = AdminTvSourcesUi.Problem("TvNewSourceError");
    private readonly Button _leave, _test, _submit;
    private bool _syncing;

    internal static AdminTvSourcesDialog Create(AdminTvSourcesHost host, AdminTvSourcesController page, AdminTvNewSource adding)
    {
        var view = new AdminTvNewSourceDialog(host, page, adding);
        return new()
        {
            Dialog = view._dialog,
            Follow = view.Draw,
            Refuse = () =>
            {
                if (adding.IsWorking) return false;
                adding.Leave();
                return true;
            },
        };
    }

    private AdminTvNewSourceDialog(AdminTvSourcesHost host, AdminTvSourcesController page, AdminTvNewSource adding)
    {
        (_page, _adding) = (page, adding);
        var wide = host.Window.Width >= 640;

        // --- What kind
        _tuner = Kind("tuner", AdminTvNewSourceKind.Tuner);
        _playlist = Kind("playlist", AdminTvNewSourceKind.Playlist);
        var kinds = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        kinds.Children.Add(_tuner);
        kinds.Children.Add(_playlist);
        for (var at = 0; at < 2; at++) if (wide) kinds.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); else kinds.RowDefinitions.Add(new() { Height = GridLength.Auto });
        if (wide) Grid.SetColumn(_playlist, 1); else Grid.SetRow(_playlist, 1);
        AutomationProperties.SetName(kinds, Text.T("live.new.kind.legend"));
        _kindPart.Children.Add(Kit.Text(Text.T("live.new.kind.legend"), medium: true));
        _kindPart.Children.Add(kinds);

        // --- Which tuner
        _looking.Children.Add(Ui.Spinner(16, Ui.Muted, "loader-circle"));
        _looking.Children.Add(Kit.Polite(Kit.Text(Text.T("live.new.tuners.looking"), muted: true)));
        // While the network is searched, what is said of it has the room of one tuner: what is under it stays where it is when the first is found.
        foreach (var said in new FrameworkElement[] { _looking, _scanError, _noTuners }) _state.Children.Add(said);
        var list = new StackPanel { Spacing = 8 };
        _tuners = new(_found, tuner => tuner.DeviceId, tuner => new AdminTvNewSourceTuner(tuner.DeviceId, Pick), (view, tuner, _) => view.Show(AdminTvNewSource.TunerName(tuner),
            AdminTvNewSource.TunerFacts(tuner) + (string.IsNullOrEmpty(tuner.SourceId) ? "" : "  " + Text.T("live.new.tuners.added")), string.IsNullOrEmpty(tuner.SourceId), _adding.Device == tuner.DeviceId));
        _manual = new(AdminTvNewSource.Manual, Pick);
        foreach (var part in new FrameworkElement[] { _state, _found, _manual }) list.Children.Add(part);
        _again = Kit.Action(Text.T("live.new.tuners.again"), "TvNewSourceScan", style: "GhostButtonStyle");
        _again.HorizontalAlignment = HorizontalAlignment.Left;
        _again.AllowFocusWhenDisabled = true;
        _again.Click += (_, _) => _ = _adding.ScanAsync();
        AutomationProperties.SetName(list, Text.T("live.new.tuners.legend"));
        foreach (var part in new FrameworkElement[] { Kit.Text(Text.T("live.new.tuners.legend"), medium: true), list, _tunerError, _again }) _tunerPart.Children.Add(part);

        // --- Its name, its address and its limit
        _name = new(Text.T("live.field.name"), "TvNewSourceName", maxLength: 200);
        _name.Typed += _adding.SetName;
        _nameField = new(Text.T("live.field.name"), AdminTvSourcesUi.UpTo(448, _name.Box), "TvNewSourceName", input: _name);
        _address.Changed += _adding.SetAddress;
        _limit = new(Text.T("live.field.streamLimit"), "TvNewSourceLimit");
        _limit.Box.InputScope = AdminTvSourcesInput.Digits;
        _limit.Typed += _adding.SetLimit;
        _limitField = new(Text.T("live.field.streamLimit"), AdminTvSourcesUi.UpTo(96, _limit.Box), "TvNewSourceLimit", Text.T("live.field.streamLimitHelp"), input: _limit);
        foreach (var input in new[] { _name.Box, _address.Box, _limit.Box })
            input.KeyDown += (_, args) =>
            {
                if (args.Key != Windows.System.VirtualKey.Enter) return;
                args.Handled = true;
                _ = _adding.SubmitAsync();
            };
        _form.Content = new StackPanel { Spacing = 20, Children = { _kindPart, _tunerPart, _nameField.Root, _address.Root, _limitField.Root } };

        _leave = Kit.Action("", "TvNewSourceCancel", style: "GhostButtonStyle", height: 36);
        _leave.Click += (_, _) => _adding.Leave();
        _test = Kit.Action("", "TvNewSourceTestRun", height: 36);
        _test.Click += (_, _) => _ = _adding.TestAsync();
        _submit = Kit.Action("", "TvNewSourceSubmit", style: "AccentButtonStyle", height: 36);
        _submit.Click += (_, _) => _ = _adding.SubmitAsync();
        // The one that was pressed keeps the keyboard while it works.
        _test.AllowFocusWhenDisabled = _submit.AllowFocusWhenDisabled = true;

        // The form scrolls when the window is too low for it; the buttons stay.
        var scroll = new ScrollViewer
        {
            Content = new StackPanel { Spacing = 20, Padding = new(2, 2, 14, 2), Children = { _description, _form, _tested.Root, _error } },
            MaxHeight = Math.Max(160, host.Window.Height - 220), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new(-2, 0, -14, 0),
        };
        _dialog = AdminTvSourcesDialog.New(host, _adding.Title, new StackPanel { Spacing = 12, Children = { scroll, AdminTvSourcesDialog.Footer(null, _leave, _test, _submit) } }, 672, "TvNewSourceDialog");
        // On the kind that is chosen: on the first one a key press would change the kind and search the network.
        _dialog.Opened += (_, _) => (_adding.Kind switch { AdminTvNewSourceKind.Tuner => _tuner, AdminTvNewSourceKind.Playlist => _playlist, _ => (Control)_name.Box }).Focus(FocusState.Programmatic);
        _adding.FocusAsked += field => host.Focus(() => field switch
        {
            AdminTvSourceField.Address => _address.Target,
            AdminTvSourceField.StreamLimit => _limit.Box,
            _ => _name.Box,
        });

        RadioButton Kind(string key, AdminTvNewSourceKind kind)
        {
            var name = Kit.Text(Text.T("live.new.kind." + key));
            name.FontWeight = FontWeights.SemiBold;
            var help = Kit.Text(Text.T("live.new.kind." + key + "Help"), 13, muted: true);
            help.LineHeight = 18;
            var choice = AdminTvSourcesUi.Choice(new StackPanel { Spacing = 4, Children = { name, help } }, "TvNewSourceKind" + GetHashCode(), "TvNewSourceKind_" + key, name.Text, new(14), Kit.RadiusXl);
            AutomationProperties.SetHelpText(choice, help.Text);
            choice.Checked += (_, _) => { if (!_syncing) _adding.SetKind(kind); };
            return choice;
        }
    }

    private void Pick(string device)
    {
        if (!_syncing) _adding.PickDevice(device);
    }

    private void Draw()
    {
        var kind = _adding.Kind;
        if (_dialog.Title as string != _adding.Title) _dialog.Title = _adding.Title;
        Kit.SetText(_description, _adding.Description);
        _form.IsEnabled = !_adding.IsWorking;
        _syncing = true;
        try
        {
            Kit.Show(_kindPart, kind != AdminTvNewSourceKind.Guide);
            if (_tuner.IsChecked != (kind == AdminTvNewSourceKind.Tuner)) _tuner.IsChecked = kind == AdminTvNewSourceKind.Tuner;
            if (_playlist.IsChecked != (kind == AdminTvNewSourceKind.Playlist)) _playlist.IsChecked = kind == AdminTvNewSourceKind.Playlist;
            Kit.Show(_tunerPart, kind == AdminTvNewSourceKind.Tuner);
            if (kind == AdminTvNewSourceKind.Tuner) DrawTuners();
        }
        finally { _syncing = false; }

        _name.Show(_adding.Name);
        _nameField.Refuse(_adding.NameError);
        Kit.Show(_address.Root, _adding.NeedsAddress);
        if (_adding.NeedsAddress)
            _address.Show(new(_adding.Address, _adding.AddressKind, _page.Settings, Error: _adding.AddressError, HeadersError: _adding.HeadersError, Warning: _adding.Warning));
        Kit.Show(_limitField.Root, _adding.OffersLimit);
        _limit.Show(_adding.Limit);
        _limitField.Refuse(_adding.LimitError);
        _tested.Show(_adding.Tested);
        AdminTvSourcesUi.Say(_error, _adding.Error);
        Kit.Relabel(_leave, _adding.LeaveLabel);
        Kit.Show(_test, _adding.OffersTest);
        Kit.Relabel(_test, _adding.TestLabel);
        Kit.Relabel(_submit, _adding.SubmitLabel);
        _leave.IsEnabled = !_adding.IsWorking;
        _test.IsEnabled = _submit.IsEnabled = !_adding.IsWorking && _adding.HasUsableDevice;
    }

    private void DrawTuners()
    {
        var tuners = _adding.Tuners;
        var error = _adding.IsScanning ? null : _adding.ScanError;
        // Another search leaves the tuners of the one before where they are, and is said by its button.
        Kit.Show(_state, tuners.Count == 0 || error != null);
        Kit.Show(_looking, _adding.IsScanning && tuners.Count == 0);
        AdminTvSourcesUi.Say(_scanError, error);
        Kit.Show(_noTuners, !_adding.IsScanning && error == null && tuners.Count == 0);
        Kit.Show(_found, tuners.Count > 0);
        _tuners.Set(tuners);
        _manual.Show(Text.T("live.new.tuners.manual"), null, true, _adding.Device == AdminTvNewSource.Manual);
        AdminTvSourcesUi.Say(_tunerError, _adding.TunerError);
        Kit.Relabel(_again, Text.T(_adding.IsScanning && tuners.Count > 0 ? "live.new.tuners.looking" : "live.new.tuners.again"));
        _again.IsEnabled = !_adding.IsScanning;
    }
}

/// <summary>A tuner that was found, to pick; or the last entry, which takes an address instead.</summary>
internal sealed partial class AdminTvNewSourceTuner : Grid
{
    private readonly TextBlock _name = Kit.Text("", medium: true);
    private readonly TextBlock _facts = Kit.Text("", 12, muted: true);
    private readonly RadioButton _choice;

    internal AdminTvNewSourceTuner(string device, Action<string> pick)
    {
        BorderThickness = new(1);
        BorderBrush = Kit.Line;
        CornerRadius = new(Kit.RadiusLg);
        _choice = new RadioButton
        {
            Content = new StackPanel { Children = { _name, _facts } }, GroupName = "TvNewSourceDevice", MinWidth = 0, MinHeight = 0, Padding = new(10, 6, 12, 6), Margin = new(12, 6, 0, 6),
            VerticalContentAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _choice.Checked += (_, _) => pick(device);
        Kit.Named(_choice, "TvNewSourceDevice_" + device);
        Children.Add(_choice);
    }

    internal void Show(string name, string? facts, bool free, bool picked)
    {
        Kit.SetText(_name, name);
        Kit.Show(_facts, facts != null);
        Kit.SetText(_facts, facts ?? "");
        AutomationProperties.SetName(_choice, facts == null ? name : name + ", " + facts);
        _choice.IsEnabled = free;
        Opacity = free ? 1 : .6;
        if (_choice.IsChecked != picked) _choice.IsChecked = picked;
    }
}
