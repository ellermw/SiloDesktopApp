using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

internal static class AppDeviceReturnNativeFixture
{
    private const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static bool PlainWarning(StackPanel? notice, bool pending = false) =>
        notice is { Visibility: Visibility.Visible } && notice.Children.OfType<TextBlock>().Any(block =>
            block.Text.Contains(pending ? "may sign back in automatically" : "sign back in by themselves") &&
            !block.Inlines.OfType<Hyperlink>().Any());

    internal static async Task RunAsync(StackPanel parent)
    {
        var type = typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Controls.AppDeviceReturnNotice", true)!;
        var current = true;
        Func<bool> live = () => current;
        var container = new StackPanel { Width = 352, Spacing = 12, Padding = new(12) };
        container.Children.Add(new TextBlock { Text = "Sign out everywhere", FontSize = 20 });
        parent.Children.Add(container);
        StackPanel Create(Func<CancellationToken, Task<bool>> read, Action? open)
        {
            var panel = (StackPanel)Activator.CreateInstance(type, Internal, null, [read, live, open], null)!;
            container.Children.Add(panel);
            return panel;
        }
        bool HasLink(StackPanel panel) => panel.Children.OfType<TextBlock>()
            .Any(block => block.Inlines.OfType<Hyperlink>().Count() == 1);
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Program.Log("PASS: " + label);
        }
        async Task Until(Func<bool> ready, string label)
        {
            for (var i = 0; i < 160 && !ready(); i++) await Task.Delay(25);
            Check(ready(), label);
        }

        try
        {
            var reads = 0;
            var note = Create(_ => ++reads == 1 ? Task.FromException<bool>(new IOException()) : Task.FromResult(true), () => { });
            await Until(() => note.Children.OfType<HyperlinkButton>().Any(), "An unavailable capability offers Retry.");
            Check(PlainWarning(note, pending: true), "A failed lookup retains the conditional warning.");
            var retry = note.Children.OfType<HyperlinkButton>().Single();
            ((IInvokeProvider)new HyperlinkButtonAutomationPeer(retry).GetPattern(PatternInterface.Invoke)).Invoke();
            await Until(() => reads == 2 && HasLink(note), "Retry resolves to a single device management link.");
            container.UpdateLayout();
            await MediaParityNativeFixture.CaptureAsync(container, "app-device-return-narrow.png");
            void Busy(bool value) => type.GetMethod("SetBusy", Internal)!.Invoke(note, [value]);
            Busy(true);
            Check(!HasLink(note) && note.Children.OfType<TextBlock>().Single().Text.Contains("Remove a device"),
                "Pending sign-out keeps the warning and removes navigation.");
            Busy(false);
            Check(HasLink(note), "A refused write restores navigation.");
            container.Children.Remove(note);
            var recoveryRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var recovery = Create(_ => recoveryRead.Task, null);
            Check(PlainWarning(recovery, pending: true), "Recovery warns before the capability request completes.");
            recoveryRead.SetResult(true);
            await Until(() => PlainWarning(recovery), "Recovery can show the warning without an account.");
            Check(!HasLink(recovery), "Signed-out recovery has no privileged link.");
            var checkedDisabled = false;
            var unavailable = Create(_ => { checkedDisabled = true; return Task.FromResult(false); }, () => { });
            await Until(() => checkedDisabled && unavailable.IsLoaded, "Disabled capability mounted.");
            Check(unavailable.Visibility == Visibility.Collapsed, "Disabled app sign-in hides the warning.");
            var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken readToken = default;
            var stale = Create(ct => { readToken = ct; return held.Task; }, () => { });
            await Until(() => readToken.CanBeCanceled, "The mounted warning owns its read.");
            container.Children.Remove(stale);
            await Until(() => readToken.IsCancellationRequested, "An unloaded warning cancels its read.");
            current = false;
            held.SetResult(true);
            await Task.Delay(100);
            Check(stale.Children.Count == 0, "A late success cannot display a former account's warning.");
        }
        finally { parent.Children.Remove(container); }
    }
}
