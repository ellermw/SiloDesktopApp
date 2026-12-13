using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;

namespace SiloPlayer.Views.Admin;

/// <summary>The Lucide glyphs the Nodes page needs that the shared Admin icon set does not draw (it would show a plus instead): resume, key, info and download.</summary>
internal static class AdminPlaybackNodeIcons
{
    private static string? Path(string name) => name switch
    {
        "circle-play" => "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0 M10 8l6 4-6 4z",
        "key-round" => "M2.586 17.414A2 2 0 0 0 2 18.828V21a1 1 0 0 0 1 1h3a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h1a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h.172a2 2 0 0 0 1.414-.586l.814-.814a6.5 6.5 0 1 0-4-4z M16.5 7.5h.01",
        "download" => "M12 15V3 M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4 M7 10l5 5 5-5",
        "info" => "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0 M12 16v-4 M12 8h.01",
        "plus" => "M5 12h14 M12 5v14",
        "folder-x" => "M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z M9.5 10.5l5 5 M14.5 10.5l-5 5",
        "folder-lock" => "M15 17h6a1 1 0 0 1 1 1v3a1 1 0 0 1-1 1h-6a1 1 0 0 1-1-1v-3a1 1 0 0 1 1-1z M10 20H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h3.9a2 2 0 0 1 1.69.9l.81 1.2a2 2 0 0 0 1.67.9H20a2 2 0 0 1 2 2v2.5 M20 17v-2a2 2 0 1 0-4 0v2",
        _ => null,
    };
    internal static Viewbox Icon(string name, double size, Brush foreground)
    {
        if (Path(name) is not { } data) return AdminMonitorUi.Icon(name, size, foreground);
        var canvas = new Canvas { Width = 24, Height = 24 };
        var path = SiloPlayer.Controls.WebUiIcon.CreatePath(data);
        path.Stroke = foreground; path.StrokeThickness = 2; canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false };
    }
}
