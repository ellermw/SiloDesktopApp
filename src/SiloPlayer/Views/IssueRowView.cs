using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views;

/// <summary>
/// One row of the Issues list (WebUI <c>IssueRow</c>): a bold truncated title, the muted "{detail} · {category} · {date}"
/// line, the status badge and a chevron, in <c>flex items-center gap-3 px-4 py-3</c>. The list draws one bordered card
/// (<c>rounded-lg border divide-y bg-card</c>): each row draws its share of the border and the first and last the corners.
/// </summary>
public sealed partial class IssueRowView : UserControl
{
    private readonly Border _frame;
    private readonly Grid _content;
    private readonly TextBlock _title;
    private readonly TextBlock _line;
    private readonly Border _badge;
    private Brush? _hover;

    public IssueRowView()
    {
        _title = IssueUi.Text("", 14, weight: Microsoft.UI.Text.FontWeights.Medium, wrap: false);
        _title.TextDirection();
        _line = IssueUi.Text("", 12, muted: true, wrap: false);
        _badge = IssueUi.StatusBadge("open");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _title, _line } };
        var chevron = WebUiIcon.Create("chevron-right", 16, IssueUi.Resource("SecondaryTextBrush"));
        chevron.VerticalAlignment = VerticalAlignment.Center;
        _content = new Grid { Padding = new Thickness(16, 12, 16, 12), ColumnSpacing = 12, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        _content.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _content.Children.Add(text);
        Grid.SetColumn(_badge, 1); _content.Children.Add(_badge);
        Grid.SetColumn(chevron, 2); _content.Children.Add(chevron);
        _frame = new Border { Child = _content, BorderBrush = IssueUi.Resource("BorderBrush"), Background = IssueUi.Resource("CardBackgroundBrush") };
        Content = _frame;
        PointerEntered += (_, _) => _content.Background = _hover ??= IssueUi.HoverBrush();
        PointerExited += (_, _) => _content.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        PointerCanceled += (_, _) => _content.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    /// <summary>What a screen reader reads for the row, as the WebUI link's text: title, line and status.</summary>
    public string SpokenName { get; private set; } = "";

    public IssueReport? Report { get; private set; }

    /// <summary>Fills the row for <paramref name="report"/>, at <paramref name="index"/> of <paramref name="count"/> rows.</summary>
    public void Show(IssueReport report, int index, int count)
    {
        Report = report;
        _title.Text = IssueText.RowTitle(report);
        _line.Text = IssueText.RowLine(report, DateTimeDisplay.FormatDate(report.CreatedAt, medium: true));
        IssueUi.StyleBadge(_badge, report.Status);
        SpokenName = string.Join(", ", _title.Text, _line.Text, ((TextBlock)_badge.Child).Text);
        var first = index == 0;
        var last = index >= count - 1;
        // divide-y: every row but the last draws the line under it; the card's own border closes the top and bottom.
        _frame.BorderThickness = new Thickness(1, first ? 1 : 0, 1, 1);
        var corners = new CornerRadius(first ? 12 : 0, first ? 12 : 0, last ? 12 : 0, last ? 12 : 0);
        _frame.CornerRadius = corners;
        _content.CornerRadius = new CornerRadius(first ? 11 : 0, first ? 11 : 0, last ? 11 : 0, last ? 11 : 0);
    }
}

internal static class IssueTextDirection
{
    /// <summary><c>dir="auto"</c>: a title in a right-to-left script reads from its own direction.</summary>
    internal static void TextDirection(this TextBlock text) => text.TextReadingOrder = TextReadingOrder.DetectFromContent;
}
