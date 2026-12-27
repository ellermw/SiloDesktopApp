using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// A whole number in a box (official <c>WholeNumberInput</c>). It can be emptied to type another number: the last number stays and returns when focus
/// leaves. A number above the maximum becomes the maximum and anything but digits is not taken.
/// </summary>
internal sealed class AdminWholeNumberBox
{
    private readonly long _min, _max;
    private string _shown = "";

    internal TextBox Box { get; }
    internal long Value { get; private set; }
    internal event Action? Changed;

    internal AdminWholeNumberBox(string label, string id, long value, long min, long max, double width = 96)
    {
        _min = min; _max = max;
        Box = new TextBox { Width = width, MinWidth = 0, InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } } };
        AutomationProperties.SetName(Box, label); AutomationProperties.SetAutomationId(Box, id);
        Set(value);
        // TextChanged may arrive after the assignment that caused it, so every step here is safe to run again.
        Box.TextChanged += (_, _) =>
        {
            if (Box.Text == _shown) return;
            var taken = AdminLiveStreamLimits.Typed(Box.Text, _min, _max, out var text, out var typed);
            if (taken) _shown = text;
            if (Box.Text != _shown) { Box.Text = _shown; Box.SelectionStart = _shown.Length; }
            if (typed is not { } next || next == Value) return;
            Value = next; Changed?.Invoke();
        };
        Box.LostFocus += (_, _) => Show();
    }

    internal void Set(long value) { Value = value; Show(); }

    private void Show()
    {
        _shown = Value.ToString(CultureInfo.InvariantCulture);
        if (Box.Text != _shown) Box.Text = _shown;
    }
}

/// <summary>How many live streams: not allowed, unlimited, or up to a number (official <c>LiveStreamCountInput</c>).</summary>
internal sealed class AdminLiveStreamCountBox
{
    private readonly ComboBox _mode = new() { Width = 144 };
    private readonly AdminWholeNumberBox _count;
    private bool _syncing;

    internal FrameworkElement Content { get; }
    internal long Value { get; private set; }
    internal event Action? Changed;
    internal bool Enabled { set => _mode.IsEnabled = _count.Box.IsEnabled = value; }

    internal static string Format(long count) => count == 0 ? NotAllowed
        : count < 0 ? AdminUsersText.T("web.admin.users.detail.access.value.unlimited") : count.ToString(CultureInfo.CurrentCulture);

    private static string NotAllowed => AppStrings.Get("web.profiles.userPolicy.notAllowed", fallback: "Not allowed");

    internal AdminLiveStreamCountBox(string label, string id, long value)
    {
        _mode.Items.Add(new ComboBoxItem { Content = NotAllowed, Tag = 0L });
        _mode.Items.Add(new ComboBoxItem { Content = AdminUsersText.T("web.admin.users.detail.access.value.unlimited"), Tag = AdminLiveStreamLimits.Unlimited });
        _mode.Items.Add(new ComboBoxItem { Content = AdminUsersText.T("web.admin.users.detail.access.playback.upTo"), Tag = 1L });
        AutomationProperties.SetName(_mode, label); AutomationProperties.SetAutomationId(_mode, id);
        _count = new AdminWholeNumberBox(label, id + "Count", Math.Max(value, 1), 1, AdminLiveStreamLimits.MaxStreams, 80);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(_mode); row.Children.Add(_count.Box);
        Content = row;
        Set(value);
        _mode.SelectionChanged += (_, _) =>
        {
            if (_syncing || _mode.SelectedItem is not ComboBoxItem { Tag: long picked } || picked == Kind(Value)) return;
            Set(picked); Changed?.Invoke();
        };
        _count.Changed += () => { Value = _count.Value; Changed?.Invoke(); };
    }

    /// <summary>The choice a count belongs to: 0, -1 or 1 for any number.</summary>
    private static long Kind(long count) => Math.Sign(count);

    internal void Set(long value)
    {
        Value = value;
        _syncing = true;
        _mode.SelectedItem = _mode.Items.OfType<ComboBoxItem>().First(item => (long)item.Tag == Kind(value));
        _syncing = false;
        if (value > 0) _count.Set(value);
        _count.Box.Visibility = value > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
