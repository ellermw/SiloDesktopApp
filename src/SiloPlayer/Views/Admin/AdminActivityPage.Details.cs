using Microsoft.UI.Text;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using A = SiloPlayer.Controls.AdminMonitorUi;
using P = SiloPlayer.Core.Services.Admin.AdminActivityPresentation;

namespace SiloPlayer.Views.Admin;

public sealed partial class AdminActivityPage
{
    private FrameworkElement ExpandedPanel(AdminActivitySession s, RowState state, bool inSheet = false)
    {
        var wide = IsWideTable && !inSheet;
        var compact = (inSheet ? Math.Min(576, ActivityViewportWidth) : ActivityViewportWidth) < 640;
        var panel = new StackPanel { Spacing = 16, Padding = new Thickness(16, 12, 16, 12), BorderBrush = A.Solid(A.Border, 0.4), BorderThickness = new Thickness(0, 1, 0, 0), Background = A.Solid(A.Surface, 0.3) };
        var columns = new Grid { ColumnSpacing = 20, RowSpacing = 16 };
        if (wide)
            foreach (var star in new[] { 1.7, 1d, 1d }) columns.ColumnDefinitions.Add(new() { Width = new GridLength(star, GridUnitType.Star) });
        else
            for (var i = 0; i < 3; i++) columns.RowDefinitions.Add(new() { Height = GridLength.Auto });

        var decision = new StackPanel { Spacing = 16 };
        var facts = FactList(wide: true, compact);
        var meta = P.MethodMeta(P.ClassifyActivityMethod(s));
        var method = new LogsWrapPanel { Spacing = 8, RowSpacing = 2 };
        var badge = A.Badge(meta.Label, A.ToneColor(meta.Tone), fontSize: 10, foreground: A.LabelColor(meta.Tone));
        method.Children.Add(badge); method.Children.Add(A.Text(meta.Description, 12, A.Foreground, trim: false));
        Fact(facts, "web.admin.activity.panel.decision", method);
        var reasons = new StackPanel { Spacing = 2 };
        foreach (var reason in AdminActivityReasons.Get(s))
        {
            var line = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
            line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = reason.Label, FontWeight = FontWeights.Medium, Foreground = A.Solid(A.Foreground) });
            if (!compact) line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "\u2002" });
            else line.Inlines.Add(new Microsoft.UI.Xaml.Documents.LineBreak());
            line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = reason.Description, Foreground = A.Solid(A.Muted) });
            reasons.Children.Add(line);
        }
        if (reasons.Children.Count > 0) Fact(facts, "web.admin.activity.panel.reasons", reasons);
        decision.Children.Add(facts);

        var stream = StreamTable(compact);
        void StreamRow(string key, string? source, string? delivered, string? streamDecision = null, params string?[] tags) =>
            StreamDetail(stream, AdminText.T(key), source, delivered, streamDecision, tags: tags);
        var video = P.VideoDecision(s); var audio = P.AudioDecision(s); var mode = P.FormatTranscodeModeSummary(s);
        StreamRow("web.admin.activity.row.video", P.FormatVideoSummary(s), P.FormatDeliveredVideoSummary(s), video,
            video == "transcode" ? mode : null, video == "transcode" ? P.FormatToneMapSummary(s)?.Badge : null, P.FormatRequestedSourceSwitch(s));
        StreamRow("web.admin.activity.row.audio", P.FormatAudioSummary(s), P.FormatDeliveredAudioSummary(s), audio, audio == "transcode" && video != "transcode" ? mode : null);
        StreamRow("web.admin.activity.row.container", P.FormatSourceContainerSummary(s), P.FormatDeliveredContainerSummary(s), P.NormalizeContainerDecision(s.PlayMethod));
        var bitrate = P.GetSessionBitrate(s);
        if (bitrate.Live != null || bitrate.Source != null)
            StreamRow("web.admin.activity.column.bitrate", bitrate.Source, bitrate.Live, null, bitrate.Limit != null ? AdminText.T("web.admin.activity.bitrate.limit", new { rate = bitrate.Limit }) : null);
        decision.Children.Add(stream);

        var client = new StackPanel { Spacing = 6 };
        client.Children.Add(A.Text(AdminText.T("web.admin.activity.client.heading"), 11, A.Muted, FontWeights.Medium));
        var clientFacts = FactList(compact: compact);
        Fact(clientFacts, "web.admin.activity.client.app", P.GetSessionClientLabelFull(s) is { Length: > 0 } label ? label : AdminText.T("web.admin.activity.client.unknown"));
        var device = string.Join("\n", new[] { s.DevicePlatform?.Trim(), s.DeviceId?.Trim() }.Where(v => !string.IsNullOrEmpty(v)));
        if (device.Length > 0) Fact(clientFacts, "web.admin.activity.client.device", device);
        if (s.ClientUserAgent?.Trim() is { Length: > 0 } agent) Fact(clientFacts, "web.admin.activity.client.agent", agent, muted: true);
        if (!ShowRoute || !wide)
        {
            var route = new StackPanel { Spacing = 4 }; route.Children.Add(RouteBadges(s));
            if (s.ClientIp?.Trim() is { Length: > 0 } ip) route.Children.Add(IpButton(ip));
            Fact(clientFacts, "web.admin.activity.column.route", route);
        }
        client.Children.Add(clientFacts);

        var session = new StackPanel { Spacing = 6 };
        session.Children.Add(A.Text(AdminText.T("web.admin.activity.session.heading"), 11, A.Muted, FontWeights.Medium));
        var sessionFacts = FactList(compact: compact); var now = DateTimeOffset.UtcNow;
        var started = DateTimeOffset.TryParse(s.StartedAt, out var date) ? SiloPlayer.Helpers.DateTimeDisplay.FormatTime(date, seconds: false) : s.StartedAt;
        Fact(sessionFacts, "web.admin.activity.session.started", AdminText.T("web.admin.activity.session.startedAgo", new { time = started, elapsed = P.GetElapsed(s.StartedAt, now) }));
        Fact(sessionFacts, "web.admin.activity.session.lastReport", AdminText.T("web.admin.activity.session.lastReportAgo", new { elapsed = P.GetElapsed(s.UpdatedAt, now) }));
        Fact(sessionFacts, "web.admin.activity.session.remoteControl", AdminText.T(s.HasPlaybackControl ? "web.admin.activity.session.remoteControlAvailable" : "web.admin.activity.session.remoteControlUnavailable"), muted: !s.HasPlaybackControl);
        var id = A.Text(s.SessionId, 11, A.Muted, trim: false); id.FontFamily = A.Mono; id.IsTextSelectionEnabled = true;
        Fact(sessionFacts, "web.admin.activity.session.id", id); session.Children.Add(sessionFacts);
        var sections = new[] { decision, client, session };
        for (var i = 0; i < sections.Length; i++)
        {
            var section = new Border { Child = sections[i] };
            if (wide) { Grid.SetColumn(section, i); if (i > 0) { section.BorderBrush = A.Solid(A.Border, 0.4); section.BorderThickness = new Thickness(1, 0, 0, 0); section.Padding = new Thickness(20, 0, 0, 0); } }
            else Grid.SetRow(section, i);
            columns.Children.Add(section);
        }
        panel.Children.Add(columns);
        if (!wide) { var ffmpeg = FfmpegButton(s, state); ffmpeg.HorizontalAlignment = HorizontalAlignment.Left; panel.Children.Add(ffmpeg); }
        if (state.Ffmpeg) panel.Children.Add(Console(s, state));
        return panel;
    }

    /// <summary>
    /// The official table of a stream's source and delivered values, for a library session and a live one: th/td cells with py-0.5 and pe-3, a header row
    /// of muted font-normal labels (pb-1), the decision chip beside the row label and the tags as inline px-1 text-[10px] leading-4 bordered chips after
    /// the delivered text. The label column is the table's auto-sized first column (sm:w-36 as its minimum): it grows to its widest "Video [Direct]"
    /// label, as an HTML table's would.
    /// </summary>
    private static Grid StreamTable(bool compact)
    {
        var stream = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        stream.ColumnDefinitions.Add(new() { Width = GridLength.Auto, MinWidth = compact ? 78 : 144 });
        stream.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        stream.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        StreamDetail(stream, null, AdminText.T("web.admin.activity.detail.source"), AdminText.T("web.admin.activity.detail.delivered"), header: true);
        return stream;
    }

    /// <returns>The source and delivered labels, for a row whose values change while it is shown.</returns>
    private static (TextBlock Source, TextBlock Delivered) StreamDetail(Grid stream, string? label, string? source, string? delivered, string? decision = null,
        bool header = false, IEnumerable<string?>? tags = null)
    {
        var row = stream.RowDefinitions.Count; stream.RowDefinitions.Add(new() { Height = GridLength.Auto });
        void Cell(FrameworkElement element, int column) { Grid.SetColumn(element, column); Grid.SetRow(element, row); stream.Children.Add(element); }
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        if (label != null) heading.Children.Add(A.Text(label, 12, A.Foreground, trim: false));
        if (!string.IsNullOrEmpty(decision))
        {
            var tone = P.DecisionTone(decision);
            var chip = A.Badge(P.FormatDecisionLabel(decision), A.ToneColor(tone), fontSize: 10, foreground: A.LabelColor(tone));
            chip.Padding = new Thickness(4, 2, 4, 2); heading.Children.Add(chip);
        }
        Cell(heading, 0);
        var from = A.Text(source ?? "", 12, A.Muted, trim: false); from.VerticalAlignment = VerticalAlignment.Top;
        Cell(from, 1);
        var output = new LogsWrapPanel { Spacing = 6, RowSpacing = 2, VerticalAlignment = VerticalAlignment.Top };
        var to = A.Text(delivered ?? "", 12, header ? A.Muted : A.Foreground, trim: false);
        output.Children.Add(to);
        foreach (var tag in (tags ?? []).Where(t => !string.IsNullOrEmpty(t)))
            output.Children.Add(new Border
            {
                BorderBrush = A.Solid(A.Border), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 0, 4, 0), MinHeight = 16,
                Child = new TextBlock { Text = tag!, FontSize = 10, Foreground = A.Solid(A.Muted), VerticalAlignment = VerticalAlignment.Center },
            });
        Cell(output, 2);
        return (from, to);
    }

    private static Grid FactList(bool wide = false, bool compact = false)
    {
        var list = new Grid { RowSpacing = 4, ColumnSpacing = 12 };
        list.ColumnDefinitions.Add(new() { Width = new GridLength(compact ? 96 : wide ? 144 : 112) });
        list.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        return list;
    }

    private static void Fact(Grid list, string key, string value, bool muted = false) => Fact(list, key, A.Text(value, 12, muted ? A.Muted : A.Foreground, trim: false));

    private static void Fact(Grid list, string key, FrameworkElement value) => LabelledFact(list, AdminText.T(key), value);

    private static void LabelledFact(Grid list, string name, FrameworkElement value)
    {
        var row = list.RowDefinitions.Count; list.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var label = A.Text(name, 12, A.Muted, trim: false); label.VerticalAlignment = VerticalAlignment.Top;
        // A value starts on the first line of a label that wraps.
        if (value is TextBlock text) text.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetRow(label, row); list.Children.Add(label); Grid.SetRow(value, row); Grid.SetColumn(value, 1); list.Children.Add(value);
    }

    private Button FfmpegButton(AdminActivitySession s, RowState state, bool iconOnly = false)
    {
        var label = AdminText.T(state.Ffmpeg ? "web.admin.activity.row.hideFfmpeg" : "web.admin.activity.row.ffmpeg");
        var button = iconOnly ? A.Plain(A.Icon("terminal", 14, A.Foreground), label) : A.Outline(label, "terminal", height: 28, fontSize: 12);
        if (iconOnly) button.Width = button.Height = 28;
        ToolTipService.SetToolTip(button, label);
        button.Click += (_, _) => { state.Ffmpeg = !state.Ffmpeg; if (state.Ffmpeg) { state.Details = true; _ = LoadFfmpegAsync(s.SessionId, state, force: false); } RenderTable(); };
        return button;
    }
}
