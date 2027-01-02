using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;

namespace SiloPlayer.Views.Dialogs;

/// <summary>Current Home rows form: centered at desktop widths and full height below 1024px.</summary>
public static class HomeRowDialog
{
    /// <summary>
    /// True when the form was saved. With <paramref name="submit"/> the form waits for the server (official #6150): a null
    /// answer closes it, a refusal keeps it open with its draft and shows the text.
    /// </summary>
    public static async Task<bool> ShowAsync(XamlRoot root, Func<string> title, FrameworkElement content, Func<string> saveLabel, Func<string?> validate, CancellationToken cancellationToken = default, Action<Button>? saveButton = null, Func<Task<string?>>? submit = null)
    {
        var completion = new TaskCompletionSource<bool>();
        var popup = new Popup { XamlRoot = root, IsLightDismissEnabled = false };
        var overlay = new Grid { Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(150, 0, 0, 0)), Width = root.Size.Width, Height = root.Size.Height };
        var sheet = new Grid { Name = "HomeRowForm", Width = Math.Min(880, root.Size.Width), HorizontalAlignment = HorizontalAlignment.Center, Background = (Brush)Application.Current.Resources["AppBackgroundBrush"], Padding = new Thickness(24), RowSpacing = 18 };
        sheet.RowDefinitions.Add(new() { Height = GridLength.Auto }); sheet.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); sheet.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new TextBlock { Text = title(), FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        sheet.Children.Add(header);
        var scroller = SiloPlayer.Helpers.ScrollbarGutter.Reserve(new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }); Grid.SetRow(scroller, 1); sheet.Children.Add(scroller);
        // Reserve the refusal viewport before submitting. Long reasons scroll without moving the editor or its buttons.
        var error = new TextBlock { Name = "HomeRowFormError", TextWrapping = TextWrapping.Wrap };
        var errorScroller = SiloPlayer.Helpers.ScrollbarGutter.Reserve(new ScrollViewer
        {
            Content = error, MinHeight = submit == null ? 20 : 48, MaxHeight = 48,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        void ShowError(string message)
        {
            error.Text = message;
            errorScroller.ChangeView(null, 0, null, true);
        }
        var save = new Button { Content = saveLabel(), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        saveButton?.Invoke(save);
        using var locale = SiloPlayer.Services.AppLocalization.Register(sheet, () => { header.Text = title(); save.Content = saveLabel(); });
        var cancel = SiloPlayer.Helpers.CollectionText.KeyedContent(new Button { Content = "Cancel", Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] }, "common.cancel");
        var footer = new StackPanel { Spacing = 8, Children = { errorScroller, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, save } } } }; Grid.SetRow(footer, 2); sheet.Children.Add(footer);
        void Close(bool result) { popup.IsOpen = false; completion.TrySetResult(result); }
        cancel.Click += (_, _) => Close(false);
        var saving = false;
        async Task SubmitAsync(Func<Task<string?>> send)
        {
            saving = true;
            // A disabled button hands its focus on, which could scroll the form: Cancel holds it meanwhile.
            var held = ReferenceEquals(FocusManager.GetFocusedElement(root), save);
            if (held) cancel.Focus(FocusState.Programmatic);
            save.IsEnabled = false;
            scroller.IsEnabled = false;
            try
            {
                var refusal = await send();
                if (refusal == null) Close(true);
                // Closed while saving: the refusal is still said.
                else if (completion.Task.IsCompleted) App.Services.GetRequiredService<SiloPlayer.Services.ToastService>().Error(refusal);
                else
                {
                    ShowError(refusal);
                    scroller.IsEnabled = true;
                    save.IsEnabled = true;
                    if (held && ReferenceEquals(FocusManager.GetFocusedElement(root), cancel)) save.Focus(FocusState.Programmatic);
                }
            }
            catch (Exception ex) { completion.TrySetException(ex); popup.IsOpen = false; }
            finally { saving = false; }
        }
        save.Click += async (_, _) =>
        {
            if (saving || completion.Task.IsCompleted) return;
            var message = validate();
            if (message != null) ShowError(message);
            else if (submit == null) Close(true);
            else await SubmitAsync(submit);
        };
        overlay.Tapped += (_, args) => { if (ReferenceEquals(args.OriginalSource, overlay)) Close(false); };
        var escape = new KeyboardAccelerator { Key = Windows.System.VirtualKey.Escape };
        escape.Invoked += (_, args) => { Close(false); args.Handled = true; }; sheet.KeyboardAccelerators.Add(escape);
        overlay.Children.Add(sheet); popup.Child = overlay;
        SiloPlayer.Services.Localized.SetDirection(overlay, true);
        void Resize(XamlRoot sender, XamlRootChangedEventArgs args)
        {
            overlay.Width = root.Size.Width; overlay.Height = root.Size.Height;
            var narrow = root.Size.Width < 1024;
            sheet.Width = narrow ? root.Size.Width : Math.Min(880, root.Size.Width - 48);
            sheet.Height = narrow ? root.Size.Height : Math.Max(120, root.Size.Height - 64);
            sheet.VerticalAlignment = narrow ? VerticalAlignment.Bottom : VerticalAlignment.Center;
            sheet.CornerRadius = new CornerRadius(narrow ? 0 : 20);
            sheet.Padding = new Thickness(narrow ? 20 : 28);
        }
        Resize(root, null!);
        root.Changed += Resize;
        popup.Closed += (_, _) => completion.TrySetResult(false);
        using var cancellation = cancellationToken.Register(() => overlay.DispatcherQueue.TryEnqueue(() => Close(false)));
        var opener = FocusManager.GetFocusedElement(root) as Control; popup.IsOpen = true; save.Focus(FocusState.Programmatic);
        try { return await completion.Task; }
        finally { root.Changed -= Resize; popup.IsOpen = false; popup.Child = null; scroller.Content = null; if (opener?.IsLoaded == true) opener.Focus(FocusState.Programmatic); }
    }
}
