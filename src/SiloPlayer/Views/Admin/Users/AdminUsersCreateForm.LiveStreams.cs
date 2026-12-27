using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Views.Admin.AdminUsersUi;

namespace SiloPlayer.Views.Admin;

internal sealed partial class AdminUsersCreateForm
{
    /// <summary>
    /// The live streams that count toward the total, set in under it (official <c>LiveCountPolicyField</c>). A new account takes reserved streams and a
    /// priority from its own page, not from this form.
    /// </summary>
    private FrameworkElement LiveStreamBlock()
    {
        var label = AdminLiveStreamLimitsText.T("conditional");
        var count = new AdminLiveStreamCountBox(label, "CreateUser_standardLiveValue", _policy.ConditionalLiveStreams ?? AdminLiveStreamLimits.Unlimited);
        count.Changed += () => _policy.ConditionalLiveStreams = count.Value;
        var body = new StackPanel { Spacing = 4 };
        body.Children.Add(count.Content); body.Children.Add(Text(AdminLiveStreamLimitsText.T("conditionalHelp"), 12, true));
        var field = OverrideField(label, "CreateUser_standardLive", _policy.ConditionalLiveStreams != null, on =>
        {
            if (!on) { _policy.ConditionalLiveStreams = null; return; }
            // Starts from what the account inherits; with that unknown, from unlimited.
            count.Set(Hints()?.ConditionalLiveStreams ?? AdminLiveStreamLimits.Unlimited);
            _policy.ConditionalLiveStreams = count.Value;
        }, hints => hints?.ConditionalLiveStreams is { } value
            ? value == 0 ? S("web.profiles.userPolicy.notAllowed", "Not allowed") : value < 0 ? S("web.profiles.userPolicy.unlimited", "Unlimited") : value.ToString(CultureInfo.InvariantCulture)
            : null, body, out _, out _);

        var stack = new StackPanel { Spacing = 12 };
        var title = Text(AdminLiveStreamLimitsText.T("headingLive"), 12); title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
        stack.Children.Add(title); stack.Children.Add(field);
        var block = new Border { Child = stack, Margin = new(8, 0, 0, 0), Padding = new(16, 0, 0, 0), BorderThickness = new(1, 0, 0, 0), BorderBrush = Brush("BorderBrush") };
        AutomationProperties.SetAutomationId(block, "CreateUserLiveStreams");
        return block;
    }
}
