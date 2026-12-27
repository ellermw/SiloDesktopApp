namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>Two alternating bitmap files for one overlay. The caller serializes writes and cleanup.</summary>
public sealed class LiveBitmapFiles
{
    private int _next;
    public IReadOnlyList<string> Files { get; }

    public LiveBitmapFiles(string directory)
    {
        var name = Guid.NewGuid().ToString("N");
        Files = [Path.Combine(directory, name + "-0.bgra"), Path.Combine(directory, name + "-1.bgra")];
    }

    public bool TryPublish(byte[] pixels, Func<string, int, bool> submit)
    {
        var path = Files[_next % 2];
        File.WriteAllBytes(path, pixels);
        // A failed write, superseded resize or rejected command leaves the previous file in use.
        if (!submit(path, _next)) return false;
        _next++;
        return true;
    }
}
