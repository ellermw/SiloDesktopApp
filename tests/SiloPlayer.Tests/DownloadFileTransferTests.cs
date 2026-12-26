using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class DownloadFileTransferTests : IDisposable
{
    [Theory]
    [InlineData("Mission: Impossible (1996).mkv", "Mission_ Impossible (1996).mkv")]
    [InlineData("/srv/media/Movies/What? (2020).mkv", "What_ (2020).mkv")]
    [InlineData(@"D:\Media\Show|Name.mp4", "Show_Name.mp4")]
    [InlineData("CON.mkv", "_CON.mkv")]
    [InlineData("Trailing dots...", "Trailing dots")]
    [InlineData("   ", "download.mkv")]
    [InlineData(null, "download.mkv")]
    public void SafeFileNameGivesSaveDialogsAWindowsBasename(string? name, string expected)
        => Assert.Equal(expected, DownloadFileTransfer.SafeFileName(name, "download.mkv"));

    [Theory]
    [InlineData(null, "../CON: bad?.mkv", "CON_ bad_.mkv")]
    [InlineData("...", "../COM¹.epub", "_COM¹.epub")]
    [InlineData(null, "...", "download")]
    public void SafeFileNameSanitizesFallbackToo(string? name, string fallback, string expected)
        => Assert.Equal(expected, DownloadFileTransfer.SafeFileName(name, fallback));

    [Fact]
    public void DirectSaveSuggestionBoundsNameAndPreservesExtension()
    {
        var result = DownloadFileTransfer.SafeFileName(new string('x', 300) + ".epub", "book");
        Assert.True(result.Length <= 180, $"Suggested {result.Length} UTF-16 units");
        Assert.EndsWith(".epub", result);
    }

    [Fact]
    public void ResponseSuggestionDoesNotSplitSupplementaryCharacters()
    {
        using var response = Response([1]);
        response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
        { FileNameStar = new string('x', 175) + "😀" + new string('y', 20) + ".mp4" };
        var result = DownloadFileTransfer.GetSuggestedFileName(response.Content.Headers);
        Assert.True(result.Length <= 180);
        Assert.DoesNotContain("\uD83D.mp4", result);
        Assert.EndsWith(".mp4", result);
    }

    [Fact]
    public void ResponseSuggestionDoesNotLeaveSpaceBeforePreservedExtensionAfterTruncation()
    {
        using var response = Response([1]);
        response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
        { FileNameStar = new string('x', 175) + " " + new string('y', 20) + ".mp4" };
        Assert.Equal(new string('x', 175) + ".mp4", DownloadFileTransfer.GetSuggestedFileName(response.Content.Headers));
    }

    [Theory]
    [InlineData("movie.mk?v", "Movie", "mkv", null, "movie.mk_v.mkv", ".mkv")]
    [InlineData("movie", "Movie", "mk?v", null, "movie.bin", ".bin")]
    [InlineData(null, "../CON: bad?", "../../mp4", null, "CON_ bad_.bin", ".bin")]
    [InlineData("movie", "Movie", "mkv", "video/mp4", "movie.mkv", ".mkv")]
    [InlineData("movie", "Movie", null, "video/mp4", "movie.mp4", ".mp4")]
    [InlineData("movie.MKV", "Movie", "mp4", "video/mp4", "movie.MKV", ".MKV")]
    [InlineData("movie.extensiontoolong", "Movie", null, "video/mp4", "movie.extensiontoolong.mp4", ".mp4")]
    [InlineData(null, "../COM¹.epub", null, null, "_COM¹.epub", ".epub")]
    [InlineData("LPT².pdf", "book", null, null, "_LPT².pdf", ".pdf")]
    [InlineData("COM³.txt", "book", null, null, "_COM³.txt", ".txt")]
    public void SaveSuggestionResolvesOneSafeNameAndExtension(string? name, string fallback, string? container,
        string? mime, string expectedName, string expectedExtension)
    {
        var suggestion = DownloadFileTransfer.GetSaveFileSuggestion(name, fallback, container, mime);
        Assert.Equal(expectedName, suggestion.FileName);
        Assert.Equal(expectedExtension, suggestion.Extension);
    }

    [Theory]
    [InlineData("Spider.Man", "mkv", "Spider.Man.mkv", ".mkv")]
    [InlineData("Avatar.2", "mkv", "Avatar.2.mkv", ".mkv")]
    [InlineData("Movie.mp4", "mkv", "Movie.mp4.mkv", ".mkv")]
    [InlineData("Avatar.2", "mk?v", "Avatar.2.bin", ".bin")]
    public void SaveSuggestionTreatsDottedTitlesAsStems(string title, string container, string expectedName,
        string expectedExtension)
    {
        var suggestion = DownloadFileTransfer.GetSaveFileSuggestion(null, title, container, fallbackIsStem: true);
        Assert.Equal(expectedName, suggestion.FileName);
        Assert.Equal(expectedExtension, suggestion.Extension);
    }

    [Theory]
    [InlineData("...", "Spider.Man.mkv", ".mkv")]
    [InlineData("/srv/media/...", "Spider.Man.mkv", ".mkv")]
    [InlineData(@"D:\Media\...", "Spider.Man.mkv", ".mkv")]
    [InlineData("/srv/media/", "Spider.Man.mkv", ".mkv")]
    [InlineData("\"...\"", "Spider.Man.mkv", ".mkv")]
    [InlineData("Spider.Man.mkv", "Spider.Man.mkv", ".mkv")]
    [InlineData("/srv/media/Spider.Man.mp4", "Spider.Man.mp4", ".mp4")]
    public void SaveSuggestionUsesTitleStemOnlyWhenSanitizedOriginalNameIsUnusable(string name,
        string expectedName, string expectedExtension)
    {
        var suggestion = DownloadFileTransfer.GetSaveFileSuggestion(name, "Spider.Man", "mkv", fallbackIsStem: true);
        Assert.Equal(expectedName, suggestion.FileName);
        Assert.Equal(expectedExtension, suggestion.Extension);
    }

    [Theory]
    [InlineData(0xD83D)]
    [InlineData(0xDE00)]
    public void SafeFileNameReplacesAnUnpairedSurrogate(int character)
        => Assert.Equal("_.mp4", DownloadFileTransfer.SafeFileName((char)character + ".mp4", "download"));

    [Fact]
    public void SafeFileNamePreservesCompleteSurrogatePairs()
        => Assert.Equal("😀.mp4", DownloadFileTransfer.SafeFileName("😀.mp4", "download"));

    [Fact]
    public void TruncatingTrailingSpacesCannotIntroduceAReservedDeviceName()
        => Assert.Equal("_CON.mp4", DownloadFileTransfer.SafeFileName("CON" + new string(' ', 180) + "X.mp4", "download"));

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SiloDownloadTests-" + Guid.NewGuid().ToString("N"));

    public DownloadFileTransferTests() => Directory.CreateDirectory(_directory);

    [Theory]
    [InlineData("Movie.mp4", "video/mp4", "Movie.mp4")]
    [InlineData("Movie.mkv", "video/x-matroska", "Movie.mkv")]
    [InlineData("Prepared.mp4", "application/octet-stream", "Prepared.mp4")]
    [InlineData("../../Movie: Final?.mp4", "video/mp4", "Movie_ Final_.mp4")]
    [InlineData("C:\\private\\Movie.webm", "video/webm", "Movie.webm")]
    [InlineData("CON.mkv", "video/x-matroska", "_CON.mkv")]
    [InlineData("Movie", "video/mp4", "Movie.mp4")]
    [InlineData(null, "video/mp4", "download.mp4")]
    [InlineData(null, "video/x-matroska", "download.mkv")]
    [InlineData(null, "video/webm", "download.webm")]
    [InlineData(null, "application/octet-stream", "download.bin")]
    public void SuggestsSanitizedResponseFilenameAndActualContainer(string? filename, string mime, string expected)
    {
        using var response = Response([1, 2, 3]);
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        if (filename != null)
            response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = filename };

        Assert.Equal(expected, DownloadFileTransfer.GetSuggestedFileName(response.Content.Headers));
    }

    [Fact]
    public void PrefersInternationalFilenameOverAsciiFallback()
    {
        using var response = Response([1]);
        response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
        {
            FileName = "fallback.mp4", FileNameStar = "Amélie.mp4"
        };
        Assert.Equal("Amélie.mp4", DownloadFileTransfer.GetSuggestedFileName(response.Content.Headers));
    }

    [Fact]
    public async Task CompleteTransferReplacesExistingFileWithoutTrailingBytes()
    {
        var path = Path.Combine(_directory, "chosen-by-user.mp4");
        await File.WriteAllBytesAsync(path, [9, 9, 9, 9, 9]);
        using var response = Response([1, 2, 3]);

        await DownloadFileTransfer.SaveAsync(response, path);

        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.PartialContent)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task RejectedResponseDoesNotCreateLocalOutput(HttpStatusCode status)
    {
        using var response = Response([1, 2, 3]);
        response.StatusCode = status;
        await Assert.ThrowsAsync<HttpRequestException>(() => DownloadFileTransfer.SaveAsync(response, Path.Combine(_directory, "movie.mp4")));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task ShortResponsePreservesPreviousFileAndRemovesPartialOutput()
    {
        var path = Path.Combine(_directory, "movie.mp4");
        await File.WriteAllBytesAsync(path, [9]);
        using var response = Response([1, 2, 3]);
        response.Content.Headers.ContentLength = 20;

        await Assert.ThrowsAsync<IOException>(() => DownloadFileTransfer.SaveAsync(response, path));

        Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task MidStreamFailurePreservesPreviousFileAndRemovesPartialOutput()
    {
        var path = Path.Combine(_directory, "movie.mp4");
        await File.WriteAllBytesAsync(path, [9]);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream()) };

        await Assert.ThrowsAsync<IOException>(() => DownloadFileTransfer.SaveAsync(response, path));

        Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task CancellationDuringTransferIsNotAnErrorAndRemovesPartialOutput()
    {
        using var cancellation = new CancellationTokenSource();
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new InterruptedStream(cancellation))
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DownloadFileTransfer.SaveAsync(response, Path.Combine(_directory, "movie.mp4"), cancellation.Token));

        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task DestinationWriteFailureRemovesPartialOutput()
    {
        var path = Path.Combine(_directory, "movie.mp4");
        await File.WriteAllBytesAsync(path, [9]);
        using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        using var response = Response([1, 2, 3]);

        var failure = await Record.ExceptionAsync(() => DownloadFileTransfer.SaveAsync(response, path));
        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());

        Assert.Single(Directory.GetFiles(_directory));
        Assert.Equal(9, locked.ReadByte());
    }

    [Fact]
    public async Task MissingDestinationDirectoryReportsWriteFailureWithoutClaimingPartialRemains()
    {
        using var response = Response([1, 2, 3]);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => DownloadFileTransfer.SaveAsync(response,
            Path.Combine(_directory, "missing-folder", "movie.mp4")));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task ContextChangeBeforeCommitPreservesPreviousFile()
    {
        var path = Path.Combine(_directory, "movie.mp4");
        await File.WriteAllBytesAsync(path, [9]);
        using var response = Response([1, 2, 3]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DownloadFileTransfer.SaveAsync(response, path,
            beforeCommit: () => throw new OperationCanceledException()));

        Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task CancellationAtCommitPreservesNewerSaveAndRemovesPartialFile()
    {
        var path = Path.Combine(_directory, "movie.mp4");
        using var cancellation = new CancellationTokenSource();
        using var response = Response([1, 2, 3]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DownloadFileTransfer.SaveAsync(response, path,
            cancellation.Token, beforeCommit: () =>
            {
                cancellation.Cancel();
                File.WriteAllBytes(path, [9]);
            }));

        Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task OriginalSizeVerifiesAResponseWithoutContentLength()
    {
        var path = Path.Combine(_directory, "movie.mp4");
        await File.WriteAllBytesAsync(path, [9]);
        using var response = Response([1, 2, 3]);
        response.Content.Headers.ContentLength = null;
        await Assert.ThrowsAnyAsync<IOException>(() => DownloadFileTransfer.SaveAsync(response, path, expectedLength: 4));
        Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(path));
        using var complete = Response([1, 2, 3]);
        complete.Content.Headers.ContentLength = null;
        await DownloadFileTransfer.SaveAsync(complete, path, expectedLength: 3);
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task CleanupFailureIdentifiesPartialFileAndRetainsCancellationState()
    {
        using var response = Response([1, 2, 3]);
        FileStream? lockedPartial = null;
        try
        {
            var error = await Assert.ThrowsAsync<DownloadCleanupException>(() => DownloadFileTransfer.SaveAsync(response,
                Path.Combine(_directory, "movie.mp4"), beforeCommit: () =>
                {
                    lockedPartial = new FileStream(Assert.Single(Directory.GetFiles(_directory)), FileMode.Open,
                        FileAccess.Read, FileShare.None);
                    throw new OperationCanceledException();
                }));

            Assert.True(error.WasCanceled);
            Assert.EndsWith(".partial", error.PartialPath);
            Assert.Equal(Assert.Single(Directory.GetFiles(_directory)), error.PartialPath);
            Assert.False(File.Exists(Path.Combine(_directory, "movie.mp4")));
        }
        finally { lockedPartial?.Dispose(); }
    }

    [Fact]
    public void SaveErrorDoesNotExposeServerRequestOrCredentialDetails()
    {
        var error = new HttpRequestException("Failed https://server/download?token=secret", null, HttpStatusCode.Forbidden);
        var message = DownloadFileTransfer.GetSaveErrorMessage(error);
        Assert.Contains("permission", message);
        Assert.DoesNotContain("secret", message);
        Assert.DoesNotContain("https://", message);
    }

    private const string Limit = "This account has reached its download limit. Wait for another download to finish or try again later.";

    [Fact]
    public void ARefusalForTheDownloadLimitReadsAsInTheWebUiOnBothSavePaths()
    {
        var error = new HttpRequestException("429 https://server/download?token=secret", null, HttpStatusCode.TooManyRequests);
        Assert.Equal(Limit, DownloadFileTransfer.LimitMessage);
        Assert.Equal(Limit, DownloadFileTransfer.GetSaveErrorMessage(error));
        Assert.Equal(Limit, DownloadFileTransfer.GetDirectSaveErrorMessage(error));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public void ARefusedSingleFileDownloadReadsAsInTheWebUiVersionPicker(HttpStatusCode status)
        => Assert.Equal("Download could not be started. Check access and try again.",
            DownloadFileTransfer.GetDirectSaveErrorMessage(new HttpRequestException("refused", null, status)));

    [Fact]
    public async Task AnUnexpectedRedirectCannotReplaceTheDestination()
    {
        var path = Path.Combine(_directory, "movie.mp4");
        await File.WriteAllBytesAsync(path, [9]);
        using var response = Response([1, 2, 3]);
        response.StatusCode = HttpStatusCode.TemporaryRedirect;
        response.Headers.Location = new Uri("file:///unexpected");
        await Assert.ThrowsAsync<HttpRequestException>(() => DownloadFileTransfer.SaveAsync(response, path));
        Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData("Content-Length: 1000\r\n", "half")]
    [InlineData("Content-Length: 0\r\n", "")]
    [InlineData("", "only the start")]
    public async Task ATransferTheServerCutsOffLeavesTheChosenFileAloneAndSaysTheConnectionWasInterrupted(string length, string body)
    {
        var path = Path.Combine(_directory, "movie.mp4");
        await File.WriteAllBytesAsync(path, [9]);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var served = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                var stream = connection.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\n{length}Connection: close\r\n\r\n{body}"));
                await stream.FlushAsync();
            });
            using var client = SiloHttpClientFactory.CreateClient();
            using var response = await client.GetAsync(
                $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/file", HttpCompletionOption.ResponseHeadersRead);

            var failure = await Record.ExceptionAsync(() => DownloadFileTransfer.SaveAsync(response, path));
            await served;

            Assert.IsAssignableFrom<IOException>(failure);
            Assert.Contains("interrupted", DownloadFileTransfer.GetDirectSaveErrorMessage(failure!));
            Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(path));
            Assert.Single(Directory.GetFiles(_directory));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void EmptyPickerPlaceholderIsExplicitlyIdentifiedWithoutDeletingIt()
    {
        var path = Path.Combine(_directory, "movie.mp4");
        File.WriteAllBytes(path, []);
        Assert.Contains(path, DownloadFileTransfer.GetEmptyDestinationNotice(path));
        Assert.True(File.Exists(path));
        File.WriteAllBytes(path, [9]);
        Assert.Equal("", DownloadFileTransfer.GetEmptyDestinationNotice(path));
        Assert.Equal("", DownloadFileTransfer.GetEmptyDestinationNotice(null));
    }

    private static HttpResponseMessage Response(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class InterruptedStream(CancellationTokenSource? cancellation = null) : Stream
    {
        private bool _started;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_started) throw new IOException("Injected interrupted network stream");
            _started = true;
            buffer.Span[0] = 1;
            cancellation?.Cancel();
            return ValueTask.FromResult(1);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
