using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Wrapped;
using static SiloPlayer.Views.WrappedStory.WrappedUi;

namespace SiloPlayer.Views.WrappedStory;

// The last scene (official WrappedFinale.tsx): the ticket as a picture, which can be saved. What is shown is what is saved.
public sealed partial class WrappedStoryView
{
    private readonly Dictionary<(string, bool), Task<Ticket?>> _tickets = [];

    private sealed record Ticket(byte[] Png, BitmapImage Picture);

    /// <summary>Writes the picture where the viewer says, and answers whether it was written. Replaced in fixtures, which open no Windows dialog.</summary>
    public Func<string, byte[], Task<bool>> SavePicture { get; set; } = SaveWithPickerAsync;
    public Button? SaveButton { get; private set; }

    private Task<Ticket?> TicketFor(WrappedCard card, bool portrait)
    {
        // Another recap or another language never shows or saves the earlier picture.
        var key = (card.Description + "|" + string.Join(',', card.Months), portrait);
        if (!_tickets.TryGetValue(key, out var ticket)) _tickets[key] = ticket = DrawAsync(card, portrait);
        return ticket;
    }

    private static async Task<Ticket?> DrawAsync(WrappedCard card, bool portrait)
    {
        try
        {
            var png = await WrappedTicketPicture.RenderAsync(card, portrait);
            var picture = new BitmapImage();
            using var stream = new MemoryStream(png);
            await picture.SetSourceAsync(stream.AsRandomAccessStream());
            return new(png, picture);
        }
        catch (Exception error)
        {
            LocalLog.AppendLine("errors.txt", $"wrapped_ticket_failed | type={error.GetType().Name} | hresult=0x{error.HResult:X8}");
            return null;
        }
    }

    private FrameworkElement Finale(WrappedCard card, WrappedMetrics m)
    {
        var rem = m.Rem;
        var width = m.Ticket;
        var stack = new StackPanel();
        // The ticket's place is there before the ticket is.
        var place = new Grid { Width = width, Height = width * (m.Narrow ? 1350d / 1080 : 1125d / 2000), HorizontalAlignment = HorizontalAlignment.Center };
        place.Children.Add(WrappedPoster.Shadow(place.Width, place.Height));
        place.Children.Add(new Border { CornerRadius = new(.9 * rem), Background = Solid(Navy) });
        var words = Text(card.Description, rem, 550, Soft);
        words.Margin = new(1.5 * rem);
        words.Visibility = Visibility.Collapsed;
        place.Children.Add(words);
        var picture = new Border { CornerRadius = new(.9 * rem), Opacity = 0, FlowDirection = FlowDirection.LeftToRight };
        AutomationProperties.SetName(picture, card.Description);
        AutomationProperties.SetAccessibilityView(picture, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
        place.Children.Add(picture);
        stack.Children.Add(place);

        var heading = Text(WrappedScenes.FinaleHeading, m.Clamp(1.2, 2 * m.Width / 100, 2), 650, line: 1.12, spacing: -.025);
        AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        var note = Text(WrappedFormat.T("web.ui.loading", "Loading..."), .95 * rem, 500, Soft, line: 1.4, spacing: -.025);
        note.Margin = new(0, .4 * rem, 0, 0);
        note.MaxWidth = 58 * Ch * .95 * rem;
        AutomationProperties.SetLiveSetting(note, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var about = new StackPanel { Children = { heading, note }, VerticalAlignment = VerticalAlignment.Center };
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = .65 * rem, Children = { Icon("download", 1.35 * rem, Theme("AccentForegroundBrush")), Text(WrappedFormat.T("web.wrapped.saveCard", "Save PNG"), rem, 750, Theme("AccentForegroundBrush")) } };
        var save = SaveButton = MakeButton(label, primary: true, .75 * rem, rem);
        AutomationProperties.SetName(save, WrappedFormat.T("web.wrapped.saveCard", "Save PNG"));
        (save.MinHeight, save.Padding, save.VerticalAlignment) = (2.9 * rem, new(1.15 * rem, .75 * rem, 1.15 * rem, .75 * rem), VerticalAlignment.Center);
        (save.Opacity, save.IsHitTestVisible, save.IsTabStop) = (0, false, false);
        var reach = Math.Max(width, Math.Min(m.Frame, 44 * rem));
        FrameworkElement foot;
        if (m.Narrow)
        {
            foreach (var text in new[] { heading, note }) { text.TextAlignment = TextAlignment.Center; text.HorizontalAlignment = HorizontalAlignment.Center; }
            save.HorizontalAlignment = HorizontalAlignment.Center;
            foot = new StackPanel { Spacing = .7 * rem, Margin = new(0, .8 * rem, 0, 0), Children = { about, save } };
        }
        else
        {
            note.HorizontalAlignment = HorizontalAlignment.Left;
            var row = new Grid { ColumnSpacing = rem, Margin = new(0, m.Clamp(.5, 2 * m.Tall, 1.15), 0, 0) };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(save, 1);
            row.Children.Add(about);
            row.Children.Add(save);
            foot = row;
        }
        foot.Width = reach;
        foot.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(foot);

        // The note keeps the room its final words need, so nothing below or beside it moves when they come.
        var held = Text(card.Privacy, .95 * rem, 500, line: 1.4, spacing: -.025);
        held.MaxWidth = note.MaxWidth;
        held.Measure(new(m.Narrow ? reach : reach - 11 * rem, double.PositiveInfinity));
        note.MinHeight = held.DesiredSize.Height;

        _ = ShowTicketAsync();
        return stack;

        async Task ShowTicketAsync()
        {
            var ready = TicketFor(card, m.Narrow);
            var waited = !ready.IsCompleted;
            if (await ready is not { } ticket)
            {
                words.Visibility = Visibility.Visible;
                note.Text = WrappedFormat.T("web.wrapped.cardError", "Couldn\u2019t create the summary image.");
                return;
            }
            if (waited && WrappedMotion.Enabled) picture.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(250) };
            picture.Background = new ImageBrush { ImageSource = ticket.Picture, Stretch = Stretch.Uniform };
            picture.Opacity = 1;
            note.Text = card.Privacy;
            (save.Opacity, save.IsHitTestVisible, save.IsTabStop) = (1, true, true);
            save.Click += async (_, _) =>
            {
                save.IsEnabled = false;
                try { await SavePicture(card.FileName, ticket.Png); note.Text = card.Privacy; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
                {
                    LocalLog.AppendLine("errors.txt", $"wrapped_save_failed | type={error.GetType().Name} | hresult=0x{error.HResult:X8}");
                    note.Text = WrappedFormat.T("web.wrapped.cardError", "Couldn\u2019t create the summary image.");
                }
                finally { save.IsEnabled = true; }
            };
        }
    }

    private static async Task<bool> SaveWithPickerAsync(string name, byte[] png)
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary, SuggestedFileName = Path.GetFileNameWithoutExtension(name) };
        picker.FileTypeChoices.Add("PNG", [".png"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance));
        if (await picker.PickSaveFileAsync() is not { } file) return false;
        await Windows.Storage.FileIO.WriteBytesAsync(file, png);
        return true;
    }
}
