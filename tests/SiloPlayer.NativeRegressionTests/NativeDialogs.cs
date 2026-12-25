using System.Diagnostics.CodeAnalysis;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

internal static class NativeDialogs
{
    /// <summary>
    /// A popup reports its ContentDialog as open before the first layout pass gives the dialog any children.
    /// With the display on that pass beats the next poll; once the display has switched off, frames are slow and it may not.
    /// Wait for this before looking for a control inside the dialog.
    /// </summary>
    internal static bool IsRealized([NotNullWhen(true)] ContentDialog? dialog)
        => dialog is { IsLoaded: true } and not { Content: FrameworkElement { IsLoaded: false } }
            && VisualTreeHelper.GetChildrenCount(dialog) > 0;
}
