using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Core.Services.Tv;
using Windows.System;

// How the Full Guide moves (selector scroll-smoothness-guide): 20,000 channels in a window of 3440x1440, off the screen, recorded for
// each frame as Home and the Dashboard are (ScrollSmoothnessNativeFixture, whose rule this keeps: times are measured and reported,
// and the checks are those that do not depend on what else the machine does). A schedule change arrives in the middle of each motion.
internal static partial class LivePageNativeFixture
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    private static async Task GuideSmoothnessAsync(IServiceProvider provider)
    {
        ScrollGcProbe.UiThread = GetCurrentThreadId();
        await ResizeAsync(ScrollSmoothnessNativeFixture.ClientWidth, ScrollSmoothnessNativeFixture.ClientHeight);
        var reads = provider.GetRequiredService<TvReadCoordinator>();
        var opening = Stopwatch.StartNew();
        var guide = await OpenGuideAsync(provider);
        Program.Log($"INFO: guide smoothness: open and filled after {opening.ElapsedMilliseconds - 500} ms, {guide.Layout.LanesWidth:0} px of lanes and {guide.Layout.RowsHeight / guide.Layout.RowHeight:0.0} rows on screen, {GuideCells(guide.View).Count} programs made");
        ScrollSmoothnessNativeFixture.LogMemory("with the guide open");
        await Task.Delay(2500);
        var notch = typeof(App).Assembly.GetType("SiloPlayer.Helpers.SmoothWheelScrolling", throwOnError: true)!.GetMethod("Notch", BindingFlags.NonPublic | BindingFlags.Static)!;
        var scroll = guide.Grid.GetType().GetMethod("ScrollTo", Any)!;
        var across = guide.Grid.GetType().GetMethod("Across", Any)!;
        var change = 0;

        foreach (var compact in new[] { false, true })
            await Part(compact ? "guide moves, compact" : "guide moves", async () =>
            {
                if (guide.Page.Choices.CompactRows != compact) guide.Page.SetCompactRows(compact);
                guide.GoTo(guide.Layout.X(guide.NowMs) - 150, 9_000 * guide.Layout.RowHeight);
                await Until(() => guide.IsFilled, "the guide fills");
                await Task.Delay(1500);
                var name = compact ? "guide-compact" : "guide";
                using var recorder = new ScrollSmoothnessNativeFixture.FrameRecorder(guide.Scroller, guide.View, () => guide.Scroller.VerticalOffset + guide.Scroller.HorizontalOffset);
                using var look = new MotionLook(guide);

                await Segment("idle", 0, () => Task.Delay(1500), changes: false);
                await Segment("wheel-down", 60, async () => { for (var at = 0; at < 60; at++) { Wheel(1); await Task.Delay(30); if (at == 30) Change(); } });
                await Segment("notches-up", 6, async () => { for (var at = 0; at < 6; at++) { Wheel(-1); await Task.Delay(250); if (at == 3) Change(); } });
                await Segment("spin-up", 12, async () => { for (var at = 0; at < 12; at++) { Wheel(-1); await Task.Delay(30); } }, changes: false);
                await Segment("wheel-across", 10, async () => { for (var at = 0; at < 10; at++) { across.Invoke(guide.Grid, [.15 * guide.Layout.LanesWidth]); await Task.Delay(120); if (at == 5) Change(); } });
                await Segment("drag", 1, () => DragAsync(-12 * 60 * 5, 700, 2200));
                guide.Grid.Focus(FocusState.Keyboard);
                await Segment("held-down", 60, async () => { for (var at = 0; at < 60; at++) { guide.Key(VirtualKey.Down); await Task.Delay(33); if (at == 30) Change(); } });
                await Segment("held-right", 24, async () => { for (var at = 0; at < 24; at++) { guide.Key(VirtualKey.Right); await Task.Delay(33); } }, changes: false);

                recorder.Analyze();
                foreach (var line in recorder.Summary) Program.Log(line);
                foreach (var segment in recorder.Segments)
                    Program.Log($"INFO: guide smoothness {segment.Name}: frames {segment.Frames}, average {segment.Average:0.0} ms, p95 {segment.P95:0.0} ms, worst {segment.Worst:0.0} ms, over 16.7 ms {segment.Over16}, over 33.3 ms {segment.Over33}; "
                        + $"moved in {segment.Moved} of {segment.MotionFrames} frames; the guide's own work for a frame: p95 {segment.WorkP95:0.0} ms, most {segment.WorkWorst:0.0} ms; {look.Say(segment.Name)}");
                Check(recorder.Segments.Where(segment => segment.Notches > 0).All(segment => segment.Travel > 0), name + ": every motion moved the guide");
                Check(recorder.Segments[0].Layouts <= recorder.Segments[0].Frames / 10, $"{name}: a guide that rests lays nothing out ({recorder.Segments[0].Layouts} layout passes in {recorder.Segments[0].Frames} frames)");
                var smooth = recorder.Segments.Where(segment => segment.Name[(name.Length + 1)..] is "wheel-down" or "spin-up" or "wheel-across" or "drag").ToList();
                Check(smooth.Count == 4 && smooth.All(segment => segment.MotionFrames == segment.Moved), $"{name}: a turning wheel and a drag never stall ({string.Join(", ", smooth.Select(segment => $"{segment.Name} {segment.MotionFrames - segment.Moved}"))} stalled frames)");
                Check(smooth.All(segment => look.TurnedBack(segment.Name) == 0), name + ": and never turn back, also as the schedule changes");
                await Until(() => guide.IsFilled, name + ": where it stops every row is drawn");
                var rows = ((System.Collections.ICollection)guide.Grid.GetType().GetField("_rows", Any)!.GetValue(guide.Grid)!).Count;
                var fit = (int)Math.Ceiling(guide.Layout.RowsHeight / guide.Layout.RowHeight) + 1;
                Check(rows <= Math.Max(s_mostRows, fit + 2 * GuideLayout.OverscanRows + 1), $"{name}: {rows} rows are made in all, for {fit} on screen");
                s_mostRows = Math.Max(s_mostRows, rows);
                await CaptureAsync(s_root, $"scroll-{name}-after.png");

                void Wheel(int way) { if (notch.Invoke(null, [guide.Scroller, (double)way]) is not true) throw new InvalidOperationException("The guide does not follow the wheel by itself."); }
                void Change()
                {
                    Server.Revision = $"rev-motion-{++change}";
                    reads.Apply(TvFrameKind.Event, "tv.guide_changed", Server.Revision);
                }
                async Task Segment(string what, int notches, Func<Task> input, bool changes = true)
                {
                    var (before, asked) = (change, Server.Count("guide?"));
                    look.Begin($"{name}-{what}");
                    await recorder.SegmentAsync($"{name}-{what}", input, notches);
                    look.End();
                    if (changes && change > before) await Until(() => Server.Count("guide?") > asked, $"{what}: the change of the schedule was read");
                    await Task.Delay(700);
                }
                // As the hand does: from rest to a speed and back, a step for each frame.
                async Task DragAsync(double dx, double dy, double ms)
                {
                    var (left, top, clock, done) = (guide.Scroller.HorizontalOffset, guide.Scroller.VerticalOffset, Stopwatch.StartNew(), new TaskCompletionSource());
                    var changed = false;
                    guide.Model.SetDragging(true);
                    void Step(object? sender, object args)
                    {
                        var part = Math.Min(1, clock.Elapsed.TotalMilliseconds / ms);
                        var way = part * part * (3 - 2 * part);
                        scroll.Invoke(guide.Grid, [left + dx * way, top + dy * way]);
                        if (part >= .5 && !changed) { changed = true; Change(); }
                        if (part < 1) return;
                        CompositionTarget.Rendering -= Step;
                        done.TrySetResult();
                    }
                    CompositionTarget.Rendering += Step;
                    await done.Task;
                    guide.Model.SetDragging(false);
                }
            });
    }

    private static int s_mostRows;

    /// <summary>What the eye sees of each motion beside its speed: rows that are read and not drawn yet, and steps back.</summary>
    private sealed class MotionLook : IDisposable
    {
        private readonly GuideProbe _guide;
        private readonly Dictionary<string, (int Frames, int Undrawn, int Most, int Back)> _seen = [];
        private string? _name;
        private double _left, _top;
        private (int X, int Y) _way;

        internal MotionLook(GuideProbe guide)
        {
            _guide = guide;
            CompositionTarget.Rendering += Look;
        }

        internal void Begin(string name) => (_name, _left, _top, _way) = (name, _guide.Scroller.HorizontalOffset, _guide.Scroller.VerticalOffset, default);
        internal void End() => _name = null;
        internal int TurnedBack(string name) => _seen[name].Back;
        internal string Say(string name) => _seen.TryGetValue(name, out var seen) ? $"rows on screen still to be drawn in {seen.Undrawn} of {seen.Frames} frames, at most {seen.Most}" : "";

        private void Look(object? sender, object args)
        {
            if (_name == null) return;
            var seen = _seen.GetValueOrDefault(_name);
            var undrawn = _guide.Undrawn;
            var (dx, dy) = (_guide.Scroller.HorizontalOffset - _left, _guide.Scroller.VerticalOffset - _top);
            var back = false;
            if (Math.Abs(dx) > .5) (back, _way.X) = (back || _way.X == -Math.Sign(dx), _way.X == 0 ? Math.Sign(dx) : _way.X);
            if (Math.Abs(dy) > .5) (back, _way.Y) = (back || _way.Y == -Math.Sign(dy), _way.Y == 0 ? Math.Sign(dy) : _way.Y);
            (_left, _top) = (_guide.Scroller.HorizontalOffset, _guide.Scroller.VerticalOffset);
            _seen[_name] = (seen.Frames + 1, seen.Undrawn + (undrawn > 0 ? 1 : 0), Math.Max(seen.Most, undrawn), seen.Back + (back ? 1 : 0));
        }

        public void Dispose() => CompositionTarget.Rendering -= Look;
    }
}
