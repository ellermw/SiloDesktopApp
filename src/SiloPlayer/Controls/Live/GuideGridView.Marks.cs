using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services.Tv;
using Windows.Foundation;

namespace SiloPlayer.Controls.Live;

// What is laid over the rows: the selected program and the keyboard's place, the selected program's picture, and what the lanes say
// of time that is on its way or could not be read.
internal sealed partial class GuideGridView
{
    private readonly Border _ring = Ring(), _headRing = Ring();
    private readonly Border _pictureFrame = new() { Width = GuideCellShape.PictureWidth, Height = 44, CornerRadius = new(6), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly ProgramArtworkView _picture = new();
    private readonly Border _fullName = new()
    {
        Background = LiveUi.Resource("PopoverBrush"), BorderBrush = LiveUi.Resource("BorderBrush"), BorderThickness = new(1), CornerRadius = new(8), Padding = new(10, 6, 10, 6), MaxWidth = 320,
        Visibility = Visibility.Collapsed,
    };
    private readonly TextBlock _fullNameText = LiveUi.Text(14, FontWeights.SemiBold, "PopoverForegroundBrush", 20, 4).Foreign();
    private readonly List<WaitingBand> _loadingBands = [];
    private readonly List<FailedBand> _failedBands = [];
    private readonly List<(bool Failed, Rect At)> _said = [];
    private readonly LiveSkeleton _places = new();
    private bool _placesShown;
    private (int Rows, double Height, double Width, double Left, double Top) _placesFor;
    private (GuideSticky Sticky, Microsoft.UI.Composition.CompositionPropertySet Place)? _pictureHeld;
    // The keyboard's place shows once a key brought the viewer to it, not for a press.
    private bool _keyboard;
    private bool _nameAway;

    private static Border Ring() => new() { BorderThickness = new(2), CornerRadius = new(10), Visibility = Visibility.Collapsed, IsHitTestVisible = false };

    private void BuildMarks()
    {
        _pictureFrame.Child = _picture;
        _fullName.Child = _fullNameText;
        _marks.Children.Add(_pictureFrame);
        _marks.Children.Add(_ring);
        _headRing.BorderBrush = LiveUi.Resource("RingBrush");
        _headMarks.Children.Add(_headRing);
        _headMarks.Children.Add(_fullName);
        _drawing.Read(_fullName);
    }

    private GuideActive? SelectedPlace => _model.Selected is { } selected ? new(selected.Row.Channel.Id, GuideStop.Cell, selected.Cell.Key) : null;

    private GuideRowShape? RowOf(string channelId) => _sheet?.IndexOf(channelId) is { } index && _byRow.GetValueOrDefault(index) is { Row: not null } row ? row : null;

    /// <summary>The selection or the keyboard's place changed: the cells that gain and lose them, and the rings.</summary>
    private void DrawMarks()
    {
        var key = _model.Selected?.Cell.Key;
        if (_drawing.SelectedKey != key)
        {
            var before = _drawing.SelectedKey;
            _drawing.SelectedKey = key;
            foreach (var row in _byRow.Values)
                foreach (var cell in row.Lane.Cells)
                    if (cell.Cell!.Key is var own && (own == before || own == key))
                    {
                        cell.Fit();
                        cell.Paint(ReferenceEquals(cell, _over.Cell));
                    }
        }
        PlaceMarks();
    }

    /// <summary>Puts the rings and the picture where their cells are now. One whose row is not drawn has none.</summary>
    private void PlaceMarks()
    {
        var active = _keyboard && HasFocus ? _walk.Active : null;
        var place = active is { Stop: GuideStop.Cell } ? active : SelectedPlace;
        var row = place == null ? null : RowOf(place.Value.ChannelId);
        var cell = row?.Lane.CellOf(place!.Value.CellKey);
        // A program the keyboard is on whose time is not held: the selected one keeps its ring.
        if (cell == null && active is { Stop: GuideStop.Cell } && SelectedPlace is { } selected)
        {
            row = RowOf(selected.ChannelId);
            cell = row?.Lane.CellOf(selected.CellKey);
        }
        _ring.Show(cell != null);
        if (cell != null)
        {
            var brush = LiveUi.Resource(active is { Stop: GuideStop.Cell } ? "RingBrush" : "AccentBrush");
            if (!ReferenceEquals(_ring.BorderBrush, brush)) _ring.BorderBrush = brush;
            Put(_ring, new(cell.Start - 1, row!.Index * _layout.RowHeight + _drawing.Inset - 2, cell.DrawnWidth + 4, _drawing.CellHeight + 4));
        }
        PlacePicture();

        var head = active is { Stop: not GuideStop.Cell } at ? RowOf(at.ChannelId) : null;
        _headRing.Show(head != null);
        if (head != null)
        {
            var part = active!.Value.Stop == GuideStop.Channel ? head.Header.ChannelAt : head.Header.StarAt;
            Put(_headRing, new(part.X, head.Index * _layout.RowHeight + part.Y, part.Width, part.Height));
        }
        // A name that is cut is whole beside its row while the keyboard is on it.
        var named = head != null && active!.Value.Stop == GuideStop.Channel && head.Header.IsNameCut && !_nameAway;
        _fullName.Show(named);
        if (!named) return;
        _fullNameText.Set(LiveProgramText.ChannelName(head!.Header.Channel!));
        Canvas.SetLeft(_fullName, _drawing.ColumnWidth + 4);
        Canvas.SetTop(_fullName, head.Index * _layout.RowHeight + 4);
    }

    /// <summary>Only the selected program shows its picture, where there is room beside its text.</summary>
    private void PlacePicture()
    {
        GuideCellShape? cell = null;
        var row = _model.Selected is { } selected ? RowOf(selected.Row.Channel.Id) : null;
        if (row?.Lane.CellOf(_drawing.SelectedKey) is { HasPicture: true } shape) cell = shape;
        _pictureFrame.Show(cell != null);
        if (cell == null) return;
        _picture.Show(cell.Cell!.Summary, cell.Cell.Program, row!.Row!.Channel, GuideCellShape.PictureWidth);
        Canvas.SetLeft(_pictureFrame, cell.Start + 1 + GuideCellShape.Pad);
        Canvas.SetTop(_pictureFrame, row.Index * _layout.RowHeight + _drawing.Inset + Math.Round((_drawing.CellHeight - 44) / 2));
        // It leaves the view with the end of its cell, and is never over the next one.
        var most = Math.Max(0, cell.DrawnWidth - 2 * GuideCellShape.Pad - GuideCellShape.PictureWidth);
        if (_drawing.Sticky is not { } sticky) return;
        if (_pictureHeld is { } held && ReferenceEquals(held.Sticky, sticky)) GuideSticky.Place(held.Place, cell.Start, most);
        else _pictureHeld = (sticky, sticky.ToStart(_pictureFrame, cell.Start, most));
    }

    private static void Put(FrameworkElement element, Rect at)
    {
        if (Canvas.GetLeft(element) != at.X) Canvas.SetLeft(element, at.X);
        if (Canvas.GetTop(element) != at.Y) Canvas.SetTop(element, at.Y);
        if (element.Width != at.Width) element.Width = at.Width;
        if (element.Height != at.Height) element.Height = at.Height;
    }

    // ---- time that is not there --------------------------------------------------------------------------------------

    /// <summary>Time on its way. It pulses while it waits, and its words stay in view.</summary>
    private sealed class WaitingBand
    {
        internal readonly LiveSkeleton Element = new();
        private readonly TextBlock _text = LiveUi.Text(12, FontWeights.SemiBold, "SecondaryTextBrush", 16);
        private readonly GuideDrawing _drawing;
        internal Rect At;
        private GuideSticky? _sticky;
        private Microsoft.UI.Composition.CompositionPropertySet? _place;

        internal WaitingBand(GuideDrawing drawing)
        {
            _drawing = drawing;
            _text.Margin = new(12);
            _text.HorizontalAlignment = HorizontalAlignment.Left;
            Element.Children.Add(new Border { Background = LiveUi.Solid(GuidePaint.Rgb("MutedBrush"), 102) });
            Element.Children.Add(_text);
            drawing.Read(_text);
        }

        internal void Show(Rect at)
        {
            _text.Set(LiveStrings.Get("web.tv.guide.loadingMore", "Loading more\u2026"));
            if (At != at)
            {
                At = at;
                Put(Element, at);
            }
            if (_drawing.Sticky is not { } sticky) return;
            var most = Math.Max(0, at.Width - 130);
            if (ReferenceEquals(_sticky, sticky)) GuideSticky.Place(_place!, at.X, most);
            else (_sticky, _place) = (sticky, sticky.ToStart(_text, at.X, most));
        }
    }

    /// <summary>Time that could not be read, with a way to ask again. The rest of the guide stays.</summary>
    private sealed class FailedBand
    {
        internal readonly Border Element = new() { Background = LiveUi.Resource("CardBackgroundBrush") };
        private readonly Grid _said = LiveUi.Columns(12, LiveUi.Star, LiveUi.Auto);
        private readonly TextBlock _text = LiveUi.Text(14, brush: "SecondaryTextBrush", lineHeight: 20);
        private readonly Button _again;
        internal Rect At;

        internal FailedBand(GuideDrawing drawing, Action retry)
        {
            _again = LiveUi.Pill("SecondaryButtonStyle", 28, new(12, 0, 12, 0));
            _again.FontSize = 12;
            _again.FontWeight = FontWeights.SemiBold;
            _again.Click += (_, _) => retry();
            _said.HorizontalAlignment = HorizontalAlignment.Left;
            _said.VerticalAlignment = VerticalAlignment.Top;
            _text.VerticalAlignment = VerticalAlignment.Center;
            _said.Children.Add(_text);
            _said.Children.Add(_again.At(column: 1));
            Element.Child = _said;
            LiveMessage.LiveSetting(_text);
            drawing.Read(Element);
        }

        internal void Show(Rect at, Rect viewport)
        {
            _text.Set(LiveStrings.Get("web.tv.guide.loadFailed", "The guide couldn\u2019t be loaded."));
            if (_again.Content as string is var said && LiveStrings.Get("common.tryAgain", "Try again") is var again && said != again) _again.Content = again;
            if (At != at)
            {
                At = at;
                Put(Element, at);
            }
            // The band includes overscan. Only the part past the frozen column and below the ruler is reachable.
            var visible = at;
            visible.Intersect(viewport);
            _said.Show(!visible.IsEmpty);
            if (visible.IsEmpty) return;
            var inset = Math.Clamp((visible.Height - 28) / 2, 0, 12);
            _said.Margin = new(visible.X - at.X, visible.Y - at.Y + inset, 0, 0);
            _said.MaxWidth = visible.Width;
            _said.Padding = visible.Width >= 140 ? new(12, 0, 12, 0) : new(0);
            _text.Show(visible.Width >= 180);
        }
    }

    /// <summary>
    /// What the lanes say of time near the screen with no programs to draw: on its way, or failed. Each block of rows holds its own
    /// time, so it is said for each run of rows; those that are not read are told apart by the block that will hold them, as each
    /// has its own read, which can fail alone.
    /// </summary>
    private void DrawBands(GuideRange rows)
    {
        _said.Clear();
        if (_sheet is { } sheet && _total > 0)
        {
            var frame = _model.Frame;
            var (from, to) = (Math.Max(_drawing.Window.FromMs, frame.MinMs), Math.Min(_drawing.Window.ToMs, frame.MaxMs));
            var failed = _model.State.Failed;
            for (var row = rows.From; row <= rows.To;)
            {
                var block = sheet.BlockAt(row);
                var end = row + 1;
                while (end <= rows.To && ReferenceEquals(sheet.BlockAt(end), block) && (block != null || end / GuideBlock.RowCount == row / GuideBlock.RowCount)) end++;
                var (top, height) = (row * _layout.RowHeight, (end - row) * _layout.RowHeight);
                void Say(bool wrong, long start, long stop)
                {
                    (start, stop) = (Math.Max(start, from), Math.Min(stop, to));
                    if (stop > start) _said.Add((wrong, new(_layout.X(start), top, _layout.X(stop) - _layout.X(start), height)));
                }
                // What is not held, less what has failed.
                foreach (var (open, close) in block is { Held: var held } ? new[] { (from, held.FromMs), (held.ToMs, to) } : [(from, to)])
                {
                    var at = open;
                    foreach (var part in failed)
                    {
                        if (part.FromRow >= end || part.EndRow <= row || part.Span.ToMs <= at || part.Span.FromMs > close) continue;
                        Say(false, at, Math.Min(part.Span.FromMs, close));
                        at = Math.Max(at, part.Span.ToMs);
                    }
                    Say(false, at, close);
                }
                foreach (var part in failed) if (part.FromRow < end && part.EndRow > row) Say(true, part.Span.FromMs, part.Span.ToMs);
                row = end;
            }
        }
        var (waiting, wrongs) = (0, 0);
        foreach (var (wrong, at) in _said)
        {
            if (wrong)
            {
                if (_failedBands.Count == wrongs) _failedBands.Add(new(_drawing, () => _model.Retry()));
                var band = _failedBands[wrongs++];
                if (!_failed.Children.Contains(band.Element)) _failed.Children.Add(band.Element);
                band.Show(at, BandViewport);
            }
            else
            {
                if (_loadingBands.Count == waiting) _loadingBands.Add(new(_drawing));
                var band = _loadingBands[waiting++];
                if (!_loading.Children.Contains(band.Element)) _loading.Children.Add(band.Element);
                band.Show(at);
            }
        }
        // Taken out rather than hidden: a pulse that nobody sees stops.
        for (; waiting < _loadingBands.Count; waiting++) _loading.Children.Remove(_loadingBands[waiting].Element);
        for (; wrongs < _failedBands.Count; wrongs++) _failed.Children.Remove(_failedBands[wrongs].Element);
        DrawPlaces();
    }

    private Rect BandViewport => new(Left, Top, _layout.LanesWidth, _layout.RowsHeight);

    private void PlaceFailed() { foreach (var band in _failedBands) if (_failed.Children.Contains(band.Element)) band.Show(band.At, BandViewport); }

    /// <summary>Before the first answer each row has a bar where its programs will be.</summary>
    private void DrawPlaces()
    {
        if (_sheet != null)
        {
            if (_placesShown) _loading.Children.Remove(_places);
            _placesShown = false;
            return;
        }
        var of = (RowCount, _layout.RowHeight, _layout.LanesWidth, Left, Top);
        if (_placesFor != of)
        {
            _placesFor = of;
            _places.Children.Clear();
            for (var row = 0; row < of.RowCount; row++)
            {
                var bar = LiveSkeleton.Block(_drawing.CellHeight, 8);
                bar.Margin = new(8, row * _layout.RowHeight + _drawing.Inset, 8, 0);
                _places.Children.Add(bar);
            }
            _places.Width = _layout.LanesWidth;
            Canvas.SetLeft(_places, Left);
        }
        if (!_placesShown) _loading.Children.Add(_places);
        _placesShown = true;
    }
}
