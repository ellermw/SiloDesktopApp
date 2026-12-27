using System.Text.Json;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Downloads;

namespace SiloPlayer.Tests;

public sealed class DownloadsCurrentParityTests
{
    [Fact]
    public void ManagedDownloadResponseUsesCurrentStringIdAndPreparationFields()
    {
        var json = """
        {
          "downloads": [{
            "id": "download-uuid",
            "content_id": "movie-1",
            "media_file_id": 42,
            "file_size": 9000000000,
            "bytes_sent": 1048576,
            "kind": "movie",
            "status": "ready",
            "quality": "10mbps",
            "effective_quality": "10mbps",
            "delivery_format": "transcode",
            "target_bitrate_kbps": 10000,
            "revision": 3,
            "created_at": "2026-07-16T12:00:00Z"
          }]
        }
        """;
        var response = JsonSerializer.Deserialize<DownloadsResponse>(json,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });

        var download = Assert.Single(response!.Downloads);
        Assert.Equal("download-uuid", download.Id);
        Assert.Equal("movie-1", download.ContentId);
        Assert.Equal("transcode", download.DeliveryFormat);
        Assert.Equal(10_000, download.TargetBitrateKbps);
    }

    [Fact]
    public void DesktopUsesCurrentCapabilityManagedAndDirectDownloadContracts()
    {
        var root = FindRepositoryRoot();
        var api = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer.Core", "Api", "DownloadsApi.cs"));
        var itemPage = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs"));
        var downloadsPage = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Views", "DownloadsPage.xaml.cs"));

        Assert.Contains("/api/v2/capabilities/downloads", api);
        Assert.Equal("/api/v2/direct-download?file_id=42", DownloadsApi.GetDirectDownloadPath(42));
        Assert.Equal("/api/v2/downloads/a%2Fb/file", DownloadsApi.GetDownloadFilePath("a/b"));
        Assert.Contains("SaveDirectDownloadAsync", itemPage);
        Assert.Contains("Choose a file to download", itemPage);
        Assert.Contains("CanCurrentUserDownload", itemPage);
        Assert.Contains("ShowBatchDownloadDialogAsync", itemPage);
        Assert.Contains("Download Series", itemPage);
        Assert.Contains("Download Season", itemPage);
        Assert.DoesNotContain("MediaFileId = _selectedVersion.FileId", itemPage);
        var rowText = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer.Core", "Services", "DownloadPresentation.cs"));
        Assert.Contains("Quality(dl.EffectiveQuality, dl.DeliveryFormat)", rowText);
        Assert.Contains("CreateAuthenticatedRequest(HttpMethod.Get, downloadPath)", downloadsPage, StringComparison.Ordinal);
        Assert.Contains("CreateAuthenticatedRequest(context, HttpMethod.Get, path)", itemPage, StringComparison.Ordinal);
        Assert.Contains("DownloadsApi.GetDownloadFilePath(downloadId)", downloadsPage, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"(?i)[?&]token\s*="), downloadsPage);
        Assert.DoesNotContain("AppendToken", downloadsPage, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"(?i)[?&]token\s*="), api);
    }

    private static string FindRepositoryRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "SiloPlayer.sln"))) return dir;
            dir = Directory.GetParent(dir)?.FullName ?? "";
        }
        throw new InvalidOperationException("Could not find repository root.");
    }
}
