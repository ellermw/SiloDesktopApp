using System.Collections.ObjectModel;
using Microsoft.UI.Xaml.Markup;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// Guide channels to pick from, one under another. A search can find hundreds: only those near the part shown have a view. A list that grows keeps
/// the views and the place it had; another list starts at its top.
/// </summary>
internal sealed class AdminTvGuideOfferList
{
    // Each list has its own: a repeater keeps the views it no longer needs with its template, and another list of the same template would be given them.
    private readonly DataTemplate _slot = (DataTemplate)XamlReader.Load(
        "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><ContentControl IsTabStop='False' HorizontalAlignment='Stretch' HorizontalContentAlignment='Stretch' /></DataTemplate>");

    private readonly ItemsRepeater _repeater = new();
    private readonly ObservableCollection<AdminTvGuideOffer> _offers = [];
    private readonly Func<FrameworkElement> _create;
    private readonly Action<FrameworkElement, AdminTvGuideOffer, int> _show;

    /// <param name="create">Makes a view, which is used for one offer after another.</param>
    /// <param name="show">Draws an offer into a view, with its place in the list.</param>
    internal AdminTvGuideOfferList(double spacing, Func<FrameworkElement> create, Action<FrameworkElement, AdminTvGuideOffer, int> show)
    {
        _create = create;
        _show = show;
        _repeater.Layout = new StackLayout { Spacing = spacing };
        _repeater.ItemTemplate = _slot;
        _repeater.ItemsSource = _offers;
        _repeater.ElementPrepared += (_, args) => Prepare((ContentControl)args.Element, args.Index);
    }

    internal FrameworkElement Root => _repeater;
    /// <summary>The list now shown is another one than before, not the same with more or fewer at its end.</summary>
    internal event Action? Replaced;

    /// <summary>Shows these, and draws again what is on screen of them.</summary>
    internal void Set(IReadOnlyList<AdminTvGuideOffer> offers)
    {
        var same = 0;
        while (same < _offers.Count && same < offers.Count && _offers[same] == offers[same]) same++;
        var replaced = same == 0 && _offers.Count > 0 && offers.Count > 0;
        while (_offers.Count > same) _offers.RemoveAt(_offers.Count - 1);
        for (var at = same; at < offers.Count; at++) _offers.Add(offers[at]);
        for (var at = 0; at < same; at++) if (_repeater.TryGetElement(at) is ContentControl slot) Prepare(slot, at);
        if (replaced) Replaced?.Invoke();
    }

    private void Prepare(ContentControl slot, int index)
    {
        if (index < 0 || index >= _offers.Count) return;
        if (slot.Content is not FrameworkElement view) slot.Content = view = _create();
        _show(view, _offers[index], index);
    }
}
