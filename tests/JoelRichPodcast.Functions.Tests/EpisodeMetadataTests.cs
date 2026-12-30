using System.Xml.Linq;
using JoelRichPodcast.Functions.Models;
using JoelRichPodcast.Functions.Services;
using Xunit;

namespace JoelRichPodcast.Functions.Tests;

public class EpisodeMetadataTests
{
    private static readonly XNamespace Itunes = "http://www.itunes.com/dtds/podcast-1.0.dtd";

    private static readonly AudioRoundupLink Link = new(
        Description: "A survey of the sources.",
        LinkTitle: "Rabbi Itamar Rosensweig – Jewish Law and Economics",
        LinkUrl: "https://www.yutorah.org/lectures/1196288",
        PublishDate: new DateTimeOffset(2026, 11, 17, 0, 0, 0, TimeSpan.Zero),
        RoundupUrl: "https://www.torahmusings.com/2026/11/audio-roundup/",
        RoundupIndex: 3);

    private static readonly TorahDlResult Resolved = new(
        DownloadUrl: "https://download.yutorah.org/2026/1/1196288/1196288.mp3",
        Title: "Jewish Law and Economics",
        FileFormat: "audio/mpeg",
        FileName: "1196288.mp3");

    [Fact]
    public void CreateEpisode_UsesRoundupTitleButKeepsResolverTitleAsRowKeyBasis()
    {
        var (episode, rowKeyTitle) = PodcastPipeline.CreateEpisode(Link, Resolved);

        Assert.Equal(Link.LinkTitle, episode.Title);
        Assert.Equal(Resolved.Title, rowKeyTitle);
    }

    [Fact]
    public void CreateEpisode_FallsBackToRoundupTitleForRowKeyWhenResolverHasNoTitle()
    {
        var (_, rowKeyTitle) = PodcastPipeline.CreateEpisode(Link, Resolved with { Title = null });

        Assert.Equal(Link.LinkTitle, rowKeyTitle);
    }

    [Theory]
    [InlineData("Jewish Law", "Rabbi X – Jewish Law — Some description", "Rabbi X – Jewish Law")]
    [InlineData("Rabbi", "Rabbi Y – Shabbos", "Rabbi Y – Shabbos")]
    public void Repair_RestoresRoundupTitleFromDescription(string title, string description, string expected)
    {
        var episode = new EpisodeEntity { Title = title, Description = description };

        Assert.True(EpisodeRepair.Repair(episode));
        Assert.Equal(expected, episode.Title);
    }

    [Theory]
    [InlineData("Rabbi X – Part A — Part B", "Rabbi X – Part A — Part B — Some description")]
    [InlineData("Rabbi Y – Shabbos", "Rabbi Y – Shabbos")]
    public void Repair_LeavesRoundupTitlesAlone(string title, string description)
    {
        var episode = new EpisodeEntity { Title = title, Description = description };

        Assert.False(EpisodeRepair.Repair(episode));
        Assert.Equal(title, episode.Title);
    }

    [Theory]
    [InlineData(
        "https://proxier.torahanytime.com/abc/def.mp3?has_women=0u0026lecture_id=1u0026speaker_id=2",
        "https://proxier.torahanytime.com/abc/def.mp3?has_women=0&lecture_id=1&speaker_id=2")]
    [InlineData(
        "https://download.yutorah.org/2026/1/u0026.mp3?au0026b",
        "https://download.yutorah.org/2026/1/u0026.mp3?au0026b")]
    public void Repair_RestoresTorahAnytimeQueryAmpersandsOnly(string audioUrl, string expected)
    {
        var episode = new EpisodeEntity { Title = "T", Description = "T", AudioUrl = audioUrl };

        EpisodeRepair.Repair(episode);

        Assert.Equal(expected, episode.AudioUrl);
    }

    [Fact]
    public void TryGetDuration_UsesXingFrameCount()
    {
        // MPEG-1 Layer III, 128 kbps, 48 kHz: 384-byte frames of 1152 samples.
        var frame = Mp3Frame(0x94, 384);
        "Xing"u8.CopyTo(frame.AsSpan(36));
        frame[43] = 0x01;
        frame[46] = 0x09;
        frame[47] = 0xC4; // 2500 frames * 1152 / 48000 = 60 seconds
        var head = frame.Concat(Mp3Frame(0x94, 384)).ToArray();

        var duration = Mp3DurationReader.TryGetDuration(head, totalLength: 5_000_000);

        Assert.Equal(TimeSpan.FromSeconds(60), duration);
    }

    [Fact]
    public void TryGetDuration_EstimatesConstantBitrateAfterId3Tag()
    {
        // ID3v2 header with a syncsafe size of 100, then MPEG-1 Layer III, 128 kbps, 44.1 kHz frames.
        byte[] id3 = [.. "ID3"u8, 3, 0, 0, 0, 0, 0, 100, .. new byte[100]];
        var head = id3.Concat(Mp3Frame(0x90, 417)).Concat(Mp3Frame(0x90, 417)).ToArray();

        var duration = Mp3DurationReader.TryGetDuration(head, totalLength: id3.Length + 960_000);

        Assert.Equal(TimeSpan.FromSeconds(60), duration);
        Assert.Equal(110, Mp3DurationReader.GetId3v2Size(head));
    }

    [Fact]
    public void TryGetDuration_ReturnsNullForNonMp3Data()
    {
        Assert.Null(Mp3DurationReader.TryGetDuration(new byte[2048], totalLength: 2048));
    }

    [Fact]
    public void GenerateFeed_WritesItunesDurationWhenKnown()
    {
        var episodes = new[]
        {
            new EpisodeEntity { RowKey = "a", Title = "A", AudioUrl = "https://x/a.mp3", DurationSeconds = 3725 },
            new EpisodeEntity { RowKey = "b", Title = "B", AudioUrl = "https://x/b.mp3" },
        };

        var items = XDocument.Parse(new PodcastFeedGenerator().GenerateFeed(episodes, "https://x/feed.xml"))
            .Descendants("item")
            .ToDictionary(i => i.Element("title")!.Value, i => i.Element(Itunes + "duration")?.Value);

        Assert.Equal("1:02:05", items["A"]);
        Assert.Null(items["B"]);
    }

    private static byte[] Mp3Frame(byte bitrateAndSampleRate, int length)
    {
        var frame = new byte[length];
        frame[0] = 0xFF;
        frame[1] = 0xFB;
        frame[2] = bitrateAndSampleRate;
        return frame;
    }
}
