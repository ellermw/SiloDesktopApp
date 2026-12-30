using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Wrapped;
using SiloPlayer.Services;

namespace SiloPlayer.Views.WrappedStory;

/// <summary>
/// The button that opens a recap (official <c>WrappedLauncher.tsx</c>). It stays away until the server has said that this profile
/// may open one, and on servers that have none.
/// </summary>
public sealed partial class WrappedLauncher : Button
{
    private readonly TextBlock _label;
    private WrappedAccess? _access;
    private bool _invitations;
    private int _generation;

    public WrappedLauncher()
    {
        Style = (Style)Application.Current.Resources["OutlineButtonStyle"];
        Padding = new(12, 6, 12, 6);
        Visibility = Visibility.Collapsed;
        _label = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.Children.Add(WrappedUi.Icon("clapper", 16, WrappedUi.Ink));
        Grid.SetColumn(_label, 1);
        row.Children.Add(_label);
        Content = row;
        AppLocalization.Register(this, Word);
        Word();
        Click += (_, _) => Open();
    }

    /// <summary>The story currently open here.</summary>
    public WrappedOverlay? Overlay { get; private set; }

    /// <summary>Shows the button once this profile may use it.</summary>
    public async Task OfferAsync(CancellationToken ct = default)
    {
        var generation = ++_generation;
        Visibility = Visibility.Collapsed;
        _access = null;
        if (App.Services.GetService<SiloApiClient>() is not { } client) return;
        var api = WrappedApi.For(client);
        var access = api.Capture();
        if (!access.HasProfile) return;
        WrappedCapabilities capability;
        try { capability = await api.GetCapabilitiesAsync(access, ct); }
        catch (OperationCanceledException) { return; }
        if (generation != _generation || ct.IsCancellationRequested || !access.IsCurrent || !capability.CanOpen) return;
        (_access, _invitations) = (access, capability.CanInvite);
        Visibility = Visibility.Visible;
    }

    private void Word()
    {
        _label.Text = WrappedScenes.Title;
        AutomationProperties.SetName(this, _label.Text);
    }

    private void Open()
    {
        if (_access is not { IsCurrent: true } access || XamlRoot == null || Overlay?.IsOpen == true) return;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var invitations = WrappedSeasonal.For(client);
        var season = invitations.Season;
        // Only the viewer can answer their invitation, not an administrator viewing as them.
        if (season is { } year && _invitations && WrappedSeasonal.CanAnswer) _ = invitations.DismissAsync(access, server: false, year);
        var overlay = Overlay = WrappedOverlay.OpenStory(XamlRoot, new PersonalWrappedSource(WrappedApi.For(client), access), client, access, season ?? invitations.CurrentYear, () => this);
        overlay.Closed += () => { if (ReferenceEquals(Overlay, overlay)) Overlay = null; };
    }
}

/// <summary>The app's own invitations; a fixture brings ones with a date of their own.</summary>
internal static class WrappedSeasonal
{
    internal static bool CanAnswer => App.Services.GetService<AuthService>()?.IsViewingAs != true;
    internal static WrappedInvitations For(SiloApiClient client) => App.Services.GetService<WrappedInvitations>() ?? WrappedInvitations.For(client);
}
