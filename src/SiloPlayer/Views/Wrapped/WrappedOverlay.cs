using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls.Live;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;

namespace SiloPlayer.Views.WrappedStory;

/// <summary>
/// The whole window for a story, or a card over the dimmed page. It holds the focus while it is open and gives it back, and it
/// closes when the active profile, its verification or its permissions change.
/// </summary>
public sealed class WrappedOverlay
{
    private static int s_open;
    private readonly XamlRoot _root;
    private readonly Popup _popup;
    private readonly Grid _ground;
    private readonly WrappedAccess _access;
    private readonly AuthService? _auth;
    private readonly DependencyObject? _opener;
    private readonly Func<Control?>? _returnTo;
    private Action? _uncover;
    private bool _closed;

    private WrappedOverlay(XamlRoot root, FrameworkElement content, string name, WrappedAccess access, bool dimmed, Func<Control?>? returnTo)
    {
        (_root, _access, _returnTo, Content) = (root, access, returnTo, content);
        _opener = FocusManager.GetFocusedElement(root) as DependencyObject;
        _ground = new DialogRoot { Background = WrappedUi.Solid(dimmed ? Windows.UI.Color.FromArgb(128, 0, 0, 0) : WrappedUi.Night), Children = { content }, TabFocusNavigation = KeyboardNavigationMode.Cycle };
        AutomationProperties.SetName(_ground, name);
        Localized.SetDirection(_ground, true);
        if (dimmed) _ground.PointerPressed += (_, args) => { if (ReferenceEquals(args.OriginalSource, _ground)) { args.Handled = true; Close(); } };
        _ground.KeyDown += (_, args) => { if (!args.Handled && args.Key == Windows.System.VirtualKey.Escape) { args.Handled = true; Close(); } };
        _popup = new Popup { XamlRoot = root, Child = _ground, IsLightDismissEnabled = false };
        _popup.Closed += (_, _) => Close();
        Fit();
        root.Changed += OnRootChanged;
        _access.ContextInvalidated += OnOwnerChanged;
        _auth = App.Services.GetService<AuthService>();
        if (_auth == null) return;
        _auth.ProfileChanged += OnOwnerChanged;
        _auth.ProfileVerificationRequired += OnOwnerChanged;
        _auth.UserChanged += OnOwnerChanged;
        _auth.LoggedOut += OnOwnerChanged;
        _auth.ViewAsChanged += OnViewAsChanged;
    }

    public static bool IsAnyOpen => s_open > 0;
    public FrameworkElement Content { get; }
    public bool IsOpen => !_closed && _popup.IsOpen;
    public event Action? Closed;

    internal static WrappedOverlay Open(XamlRoot root, FrameworkElement content, string name, WrappedAccess access, bool dimmed, Func<Control?>? focus, Func<Control?>? returnTo = null)
    {
        var overlay = new WrappedOverlay(root, content, name, access, dimmed, returnTo);
        s_open++;
        overlay._uncover = App.MainWindowInstance?.CoverLiveDockPicture(root);
        void Settle(object sender, RoutedEventArgs args)
        {
            content.Loaded -= Settle;
            // A change just before subscription has no event for us. Let the caller attach its Closed handlers first.
            if (!access.IsCurrent) { content.DispatcherQueue.TryEnqueue(overlay.Close); return; }
            if (focus?.Invoke() is not { } first || first.Focus(FocusState.Programmatic)) return;
            // The card is loaded before the buttons in it are.
            void Late(object late, RoutedEventArgs loaded)
            {
                first.Loaded -= Late;
                first.Focus(FocusState.Programmatic);
            }
            first.Loaded += Late;
        }
        content.Loaded += Settle;
        try { overlay._popup.IsOpen = true; }
        catch { overlay.Close(); throw; }
        return overlay;
    }

    /// <summary>Opens a story over the whole window.</summary>
    public static WrappedOverlay OpenStory(XamlRoot root, WrappedStorySource source, SiloApiClient client, WrappedAccess access, int year, Func<Control?>? returnTo = null)
    {
        WrappedOverlay? overlay = null;
        var story = new WrappedStoryView(source, client, year, WrappedSeasonal.For(client).CurrentYear, AdminInsightsRules.DetectTimezone(), () => overlay?.Close());
        overlay = Open(root, story, source.Title, access, dimmed: false, () => story, returnTo);
        overlay.Closed += story.Retire;
        return overlay;
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        s_open--;
        _root.Changed -= OnRootChanged;
        _access.ContextInvalidated -= OnOwnerChanged;
        if (_auth != null)
        {
            _auth.ProfileChanged -= OnOwnerChanged;
            _auth.ProfileVerificationRequired -= OnOwnerChanged;
            _auth.UserChanged -= OnOwnerChanged;
            _auth.LoggedOut -= OnOwnerChanged;
            _auth.ViewAsChanged -= OnViewAsChanged;
        }
        try
        {
            _popup.IsOpen = false;
            _ground.Children.Clear();
            _popup.Child = null;
        }
        finally
        {
            _uncover?.Invoke();
            _uncover = null;
            Closed?.Invoke();
        }
        // Another overlay may have taken this one's place.
        if (IsAnyOpen) return;
        _ground.DispatcherQueue.TryEnqueue(() =>
        {
            if (IsAnyOpen) return;
            var control = _opener is Control { IsLoaded: true, IsEnabled: true, Visibility: Visibility.Visible } opener ? opener : _returnTo?.Invoke();
            control?.Focus(FocusState.Programmatic);
        });
    }

    private void OnOwnerChanged()
    {
        if (_ground.DispatcherQueue.HasThreadAccess) Check();
        else _ground.DispatcherQueue.TryEnqueue(Check);
        void Check() { if (!_access.IsCurrent) Close(); }
    }

    private void OnViewAsChanged(ViewAsChange change) => OnOwnerChanged();
    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Fit();
    private void Fit() => (_ground.Width, _ground.Height) = (_root.Size.Width, _root.Size.Height);
}
