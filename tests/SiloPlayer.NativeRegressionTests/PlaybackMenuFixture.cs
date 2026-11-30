using System.Globalization;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Services;

internal static class PlaybackMenuFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int _sequence;

    internal static async Task<object> OpenAsync(PlayerService service, string kind)
    {
        typeof(PlayerService).GetMethod("PublishNativeMenuScopes", Private)!.Invoke(service, null);
        var owner = typeof(PlayerService).GetField("_nativeMenuOwner", Private)!.GetValue(service)
            ?? throw new InvalidOperationException($"Native {kind} menu has no current playback owner.");
        var token = (string)owner.GetType().GetProperty("Token")!.GetValue(owner)!;
        var sequence = (++_sequence).ToString(CultureInfo.InvariantCulture);
        typeof(PlayerService).GetMethod("OnScriptMessage", Private)!.Invoke(service,
            [new[] { $"silo-native-{kind}-open", token, sequence, "1000", "620", "40", "40", "1280", "720" }]);
        for (var attempt = 0; attempt < 200; ++attempt)
        {
            if (Current(service) is { } menu && List(menu) is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 })
                return menu;
            await Task.Delay(20);
        }
        throw new InvalidOperationException($"Native {kind} menu did not render.");
    }

    internal static ListView List(object menu) => (ListView)menu.GetType().GetField("_list", Private)!.GetValue(menu)!;

    internal static async Task CloseAsync(PlayerService service, object menu)
    {
        menu.GetType().GetMethod("Input", Private)!.Invoke(menu, ["cancel"]);
        for (var attempt = 0; attempt < 200; ++attempt)
        {
            if (Current(service) == null && (bool)menu.GetType().GetField("_finished", Private)!.GetValue(menu)!) return;
            await Task.Delay(20);
        }
        throw new InvalidOperationException("Native playback menu did not close.");
    }

    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T element) yield return element;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static object? Current(PlayerService service) => typeof(PlayerService).GetField("_nativeMenu", Private)!.GetValue(service);
}
