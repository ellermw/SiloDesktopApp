using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services.Wrapped;
using static SiloPlayer.Views.WrappedStory.WrappedUi;

namespace SiloPlayer.Views.WrappedStory;

// The scenes only the whole server's year has (official WrappedStory.tsx, Audience, and ServerWrappedScenes.tsx).
internal sealed partial class WrappedSceneFactory
{
    /// <summary>Leaves the story for the profiles it names.</summary>
    internal Action? OpenPeople { get; init; }

    private FrameworkElement Statement(WrappedStatementBody body)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(body.Heading, m.SmallHeading));
        stack.Children.Add(Stat(body.Stat, m.Stat));
        if (body.Line != null) stack.Children.Add(Paragraph(body.Line));
        if (body.Note != null) stack.Children.Add(Note(body.Note, 1.15 * Rem));
        return stack;
    }

    private FrameworkElement Audience(WrappedAudienceBody body)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(body.Heading, m.Heading, max: 19 * m.Heading));
        var list = new StackPanel { Margin = new(0, 1.8 * Rem, 0, 1.8 * Rem) };
        var size = m.Clamp(1, 1.65 * m.Unit, 1.8);
        foreach (var person in body.People)
        {
            var name = Text(person.Name, size, 750);
            var account = Text(person.Account, .82 * size, 400, Quiet);
            var time = Text(person.Time, size, 700);
            Typography.SetNumeralAlignment(time, FontNumeralAlignment.Tabular);
            time.TextWrapping = TextWrapping.NoWrap;
            foreach (var part in new[] { name, account, time }) part.VerticalAlignment = VerticalAlignment.Center;
            Grid row;
            if (Narrow)
            {
                row = Columns(Rem, Star, GridLength.Auto);
                row.RowSpacing = .2 * Rem;
                row.RowDefinitions.Add(new() { Height = GridLength.Auto });
                row.RowDefinitions.Add(new() { Height = GridLength.Auto });
                Grid.SetRow(account, 1);
                Grid.SetRowSpan(time, 2);
                At(time, 1);
            }
            else
            {
                row = Columns(Rem, Star, Star, GridLength.Auto);
                At(account, 1);
                At(time, 2);
            }
            row.Children.Add(name);
            row.Children.Add(account);
            row.Children.Add(time);
            list.Children.Add(new Border { Child = row, Padding = new(0, .6 * size, 0, .6 * size), BorderBrush = Solid(Hairline), BorderThickness = new(0, 0, 0, 1) });
        }
        stack.Children.Add(list);
        if (OpenPeople is not { } open) return stack;
        var words = Text(body.Link, 1.05 * Rem, 750);
        words.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
        var link = MakeButton(new StackPanel { Orientation = Orientation.Horizontal, Spacing = .65 * Rem, Children = { words, Icon("out", 1.35 * 1.05 * Rem, Ink) } }, primary: false, 6, 1.05 * Rem);
        Dress(link, "Button", Solid(Microsoft.UI.Colors.Transparent), Solid(Microsoft.UI.Colors.Transparent), Ink, Solid(Microsoft.UI.Colors.Transparent));
        (link.Padding, link.BorderThickness, link.HorizontalAlignment) = (new(0), new(0), HorizontalAlignment.Left);
        AutomationProperties.SetName(link, body.Link);
        AutomationProperties.SetAutomationControlType(link, Microsoft.UI.Xaml.Automation.Peers.AutomationControlType.Hyperlink);
        link.Click += (_, _) => open();
        stack.Children.Add(link);
        return stack;
    }
}
