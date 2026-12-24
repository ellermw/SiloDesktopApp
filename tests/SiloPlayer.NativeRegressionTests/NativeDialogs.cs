using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

internal static class NativeDialogs
{
    /// <summary>
    /// A popup reports its ContentDialog as open before the first layout pass gives the dialog any children.
    /// How long that pass takes depends on the desktop: on an unlocked session it can land after the next poll.
    /// Wait for this before looking for a control inside the dialog.
    /// </summary>
    internal static bool IsRealized(ContentDialog? dialog)
        => dialog is { IsLoaded: true } and not { Content: FrameworkElement { IsLoaded: false } }
            && VisualTreeHelper.GetChildrenCount(dialog) > 0;
}
