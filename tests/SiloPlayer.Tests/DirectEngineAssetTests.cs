using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace SiloPlayer.Tests;

/// <summary>
/// The direct-connection helper is shipped as a pinned binary beside its source. These checks keep the three
/// in step: the binary is the one <c>libs/direct-engine/engine.json</c> names, and that record was written from
/// the source now in <c>native/direct-engine</c>. A change to the source without a rebuild
/// (<c>native/direct-engine/build.ps1</c>) fails here.
/// </summary>
public class DirectEngineAssetTests
{
    private const string Rebuild = "Rebuild the helper with native/direct-engine/build.ps1 and commit the binary, engine.json and notices together.";

    [Fact]
    public void Engine_record_was_written_from_the_current_helper_source()
    {
        var root = FindRepositoryRoot();
        using var record = ReadRecord(root);
        var source = Path.Combine(root, "native", "direct-engine");
        var names = Directory.GetFiles(source)
            .Select(Path.GetFileName)
            .Where(name => name is "go.mod" or "go.sum" ||
                (name!.EndsWith(".go", StringComparison.Ordinal) && !name.EndsWith("_test.go", StringComparison.Ordinal)))
            .Select(name => name!)
            .ToArray();
        Array.Sort(names, StringComparer.Ordinal);
        Assert.Contains("main.go", names);

        var listing = new StringBuilder();
        foreach (var name in names)
            listing.Append(name).Append(' ').Append(Hex(SHA256.HashData(File.ReadAllBytes(Path.Combine(source, name))))).Append('\n');
        var actual = Hex(SHA256.HashData(Encoding.UTF8.GetBytes(listing.ToString())));

        Assert.True(record.RootElement.GetProperty("source_sha256").GetString() == actual,
            "native/direct-engine has changed since libs/direct-engine/engine.json was written. " + Rebuild);
    }

    [Fact]
    public void Engine_binary_is_the_one_the_record_names()
    {
        var root = FindRepositoryRoot();
        using var record = ReadRecord(root);
        var expectedHash = record.RootElement.GetProperty("sha256").GetString();
        var expectedLength = record.RootElement.GetProperty("length").GetInt64();
        var path = Path.Combine(root, "libs", "direct-engine", record.RootElement.GetProperty("file").GetString()!);
        Assert.True(File.Exists(path), "The helper binary is missing from libs/direct-engine.");

        var info = new FileInfo(path);
        if (info.Length < 1024)
        {
            // A checkout without Git LFS content holds the pointer, which names the same hash and length.
            var pointer = File.ReadAllText(path);
            Assert.Contains("oid sha256:" + expectedHash, pointer, StringComparison.Ordinal);
            Assert.Contains("size " + expectedLength.ToString(System.Globalization.CultureInfo.InvariantCulture), pointer, StringComparison.Ordinal);
            return;
        }

        Assert.True(info.Length == expectedLength, "The helper binary's length is not the one engine.json records. " + Rebuild);
        using var stream = File.OpenRead(path);
        Assert.True(Hex(SHA256.HashData(stream)) == expectedHash, "The helper binary's SHA-256 is not the one engine.json records. " + Rebuild);
    }

    [Fact]
    public void Helper_source_is_checked_out_with_the_same_bytes_everywhere()
    {
        // The source hash is over file bytes, so the files must not change line endings between checkouts.
        var attributes = File.ReadAllText(Path.Combine(FindRepositoryRoot(), ".gitattributes"));
        Assert.Contains("native/direct-engine/** text eol=lf", attributes, StringComparison.Ordinal);
        Assert.Contains("libs/direct-engine/SiloPlayer.DirectEngine.exe filter=lfs", attributes, StringComparison.Ordinal);
    }

    private static JsonDocument ReadRecord(string root) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "libs", "direct-engine", "engine.json")));

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static string FindRepositoryRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "SiloPlayer.sln")))
                return dir;

            dir = Directory.GetParent(dir)?.FullName ?? "";
        }

        throw new InvalidOperationException("Could not find repository root.");
    }
}
