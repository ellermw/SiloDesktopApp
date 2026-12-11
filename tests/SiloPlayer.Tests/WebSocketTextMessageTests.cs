using System.Text;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class WebSocketTextMessageTests
{
    [Fact]
    public void ACharacterSplitAcrossTwoFragmentsIsDecodedWhole()
    {
        const string text = "{\"title\":\"Amélie 東京物語 🎬\"}";
        var bytes = Encoding.UTF8.GetBytes(text);

        // Every possible split point, including the ones inside a multi-byte character.
        for (var split = 0; split <= bytes.Length; split++)
        {
            var message = new WebSocketTextMessage();
            Assert.True(message.TryAppend(bytes.AsSpan(0, split)));
            Assert.True(message.TryAppend(bytes.AsSpan(split)));
            Assert.Equal(text, message.Take());
        }
    }

    [Fact]
    public void DecodingEachFragmentOnItsOwnIsWhatDamagedTheText()
    {
        var bytes = Encoding.UTF8.GetBytes("é");

        var perFragment = Encoding.UTF8.GetString(bytes, 0, 1) + Encoding.UTF8.GetString(bytes, 1, 1);

        Assert.NotEqual("é", perFragment);
    }

    [Fact]
    public void AMessagePastTheLimitIsRefusedAndTheNextOneStartsClean()
    {
        var message = new WebSocketTextMessage(maxBytes: 8);

        Assert.True(message.TryAppend("12345"u8));
        Assert.False(message.TryAppend("6789"u8));
        Assert.True(message.TryAppend("12345678"u8));
        Assert.Equal("12345678", message.Take());
        Assert.Equal("", message.Take());
    }

    [Fact]
    public void AZeroOrNegativeLimitIsRejected()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new WebSocketTextMessage(0));

    [Fact]
    public void BothSocketLoopsCollectTheirMessagesThroughIt()
    {
        var events = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer.Core", "Services", "EventChannelClient.cs"));
        var playback = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services", "PlaybackWebSocket.cs"));

        Assert.Contains("if (!message.TryAppend(buffer.AsSpan(0, result.Count)))", events);
        Assert.Contains("var json = message.Take();", events);
        Assert.DoesNotContain("Encoding.UTF8.GetString(buffer, 0, result.Count)", events);
        Assert.Contains("if (!messageBuffer.TryAppend(buffer.AsSpan(0, result.Count)))", playback);
        Assert.Contains("await HandleMessage(messageBuffer.Take());", playback);
    }
}
