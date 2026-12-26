using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using Windows.Storage.Pickers;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>A file that was picked: its size is known before any of it is read. The page keeps no path of it.</summary>
internal sealed record AdminTvPickedImage(string Name, string MediaType, long Size, Func<CancellationToken, Task<Stream>> Open);

/// <summary>Choosing an image from the computer. It is staged like any other field, and sent when the page is saved.</summary>
public sealed partial class AdminTvChannelPage
{
    async void IAdminTvChannelPageHost.Choose(AdminTvChannelImage which)
    {
        if (_picking || _controller is not { CanEdit: true, Owner: { IsCurrent: true } owner } controller) return;
        _picking = true;
        try
        {
            if (await PickImage(which, owner.Token) is not { } picked) return;
            var image = await ReadAsync(picked, owner.Token);
            if (!_active || !ReferenceEquals(controller, _controller) || !owner.IsCurrent) return;
            if (which == AdminTvChannelImage.Logo) controller.SetLogo(AdminTvLogoDraft.Upload(image));
            else controller.SetScreenImage(AdminTvLogoDraft.Upload(image));
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            LocalLog.AppendException("admin_monitor.txt", error, "tv channel page image");
            if (_active && ReferenceEquals(controller, _controller)) Say(new(AdminTvToastKind.Error, Presentation.ErrorText(error)));
        }
        finally { _picking = false; }
    }

    /// <summary>The image with its bytes, or without them when it is larger than the server takes: it is staged all the same, and the page says so.</summary>
    private static async Task<AdminTvImageFile> ReadAsync(AdminTvPickedImage picked, CancellationToken ct)
    {
        const long most = AdminTvChannelPageApi.ImageMaxBytes;
        if (picked.Size > most) return new(picked.Name, picked.MediaType, picked.Size, []);
        return await Task.Run(async () =>
        {
            await using var source = await picked.Open(ct);
            using var held = new MemoryStream((int)Math.Max(0, picked.Size));
            var buffer = new byte[81920];
            while (await source.ReadAsync(buffer, ct) is > 0 and var count)
            {
                held.Write(buffer, 0, count);
                // It has grown since it was picked.
                if (held.Length > most) return new AdminTvImageFile(picked.Name, picked.MediaType, held.Length, []);
            }
            return new AdminTvImageFile(picked.Name, picked.MediaType, held.Length, held.ToArray());
        }, ct);
    }

    private static async Task<AdminTvPickedImage?> PickImageAsync(AdminTvChannelImage which, CancellationToken ct)
    {
        if (App.MainWindowInstance is not { } window) return null;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        foreach (var extension in new[] { ".png", ".jpg", ".jpeg", ".webp" }) picker.FileTypeFilter.Add(extension);
        if (await picker.PickSingleFileAsync() is not { } file) return null;
        ct.ThrowIfCancellationRequested();
        var properties = await file.GetBasicPropertiesAsync();
        var type = file.FileType.ToLowerInvariant() switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
        return new(file.Name, type, (long)properties.Size, async token => await file.OpenStreamForReadAsync().WaitAsync(token));
    }
}
