using System.Net;
using System.Net.Http.Headers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;

/// <summary>Synthetic profile pictures for the places that draw them, and what each of those places shows.</summary>
internal static class ProfilePictureProbe
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAYAAABzenr0AAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAACBSURBVFhH7c67DYAwEARR90ODiBqok5gOQBc4GflzZyEsSxu8BOG9SduxPzMlfvibAhSggDUD7uus4r89oQAea+HbGncAD3hwo2SNAA5HcIsU0A3gYBT3qBtgOBrBLVKAK8Bw2IMbJesEGB5o4duaUEDGYyOHs6GALylAAQqYHvACbXVm0hLAXfsAAAAASUVORK5CYII=");

    /// <summary>Answers /fixture-pictures/*: every name is a picture except "missing.png", which the server does not have.</summary>
    internal static HttpResponseMessage? Answer(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (!path.StartsWith("/fixture-pictures/", StringComparison.Ordinal)) return null;
        if (request.Headers.Authorization != null) throw new InvalidOperationException("A profile picture request carried the account's authorization.");
        if (path.EndsWith("/missing.png", StringComparison.Ordinal)) return new(HttpStatusCode.NotFound);
        var content = new ByteArrayContent(Png);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return new(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>The picture circles under <paramref name="root"/>, whether or not their picture has opened.</summary>
    internal static Ellipse[] Faces(DependencyObject root)
    {
        var found = new List<Ellipse>();
        void Visit(DependencyObject node)
        {
            if (node is Ellipse { Fill: ImageBrush } face) found.Add(face);
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++) Visit(VisualTreeHelper.GetChild(node, index));
        }
        Visit(root);
        return found.ToArray();
    }

    internal static bool Opened(Ellipse face) => face.Fill is ImageBrush { ImageSource: BitmapImage { PixelWidth: > 0 } };
}
