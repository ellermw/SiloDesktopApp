using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace SiloPlayer.Views.Dialogs;

internal static class AppSetupCodeDialog
{
    internal static async Task ShowAsync(XamlRoot root, AppSetupCode code, CancellationToken ct)
    {
        var expires = DateTimeOffset.UtcNow.AddSeconds(code.ExpiresIn);
        var address = new TextBox { Header = Text("serverAddress", "Server address"), Text = code.ServerAddress, IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap, FlowDirection = FlowDirection.LeftToRight };
        var value = new TextBox { Header = Text("code", "App code"), Text = code.Code, IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap, FlowDirection = FlowDirection.LeftToRight };
        var description = new TextBlock { Text = Text("singleUse", "Enter this address and one-time code in the Silo app."), TextWrapping = TextWrapping.Wrap };
        var fields = new StackPanel { Spacing = 12, Children = { description } };
        var scan = new Image { Width = 236, Height = 236, HorizontalAlignment = HorizontalAlignment.Center };
        if (code.ScanText() is { } scanText)
        {
            scan.Source = await LoginViewModel.CreateQrImageAsync(scanText);
            AutomationProperties.SetName(scan, Text("scanCodeLabel", "Scan code for the Silo app"));
            fields.Children.Add(scan);
        }
        fields.Children.Add(address);
        fields.Children.Add(value);
        var copy = new Button { Content = Text("copyCode", "Copy code") };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        copy.Click += (_, _) =>
        {
            if (ct.IsCancellationRequested || value.Text.Length == 0) return;
            try
            {
                var package = new DataPackage();
                package.SetText(value.Text);
                status.Text = Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false })
                    ? Text("codeCopied", "Code copied") : Text("copyFailed", "Couldn't copy the code.");
            }
            catch { status.Text = Text("copyFailed", "Couldn't copy the code."); }
        };
        fields.Children.Add(copy);
        fields.Children.Add(status);
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = AppStrings.Get("web.settings.openInSilo.title", fallback: "Open in Silo"),
            Content = new ScrollViewer { Content = fields, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            CloseButtonText = AppStrings.Get("common.close", fallback: "Close")
        };
        AutomationProperties.SetAutomationId(dialog, "SiloAppSetupCode");
        var remaining = expires - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return;
        var timer = new DispatcherTimer { Interval = remaining };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            value.Text = "";
            value.Visibility = Visibility.Collapsed;
            scan.Source = null;
            scan.Visibility = Visibility.Collapsed;
            copy.IsEnabled = false;
            status.Text = "";
            description.Text = Text("expired", "This code has expired. Close this window to request a new one.");
        };
        using var canceled = ct.Register(() => dialog.DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        ct.ThrowIfCancellationRequested();
        timer.Start();
        try { await dialog.ShowAsync(); }
        finally { timer.Stop(); value.Text = ""; scan.Source = null; }
    }

    private static string Text(string key, string fallback) => AppStrings.Get("web.auth.appCode." + key, fallback: fallback);
}
