using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;

namespace JoelRichPodcast.Functions.Services;

/// <summary>Reads an MP3's duration from the first bytes of the file.</summary>
/// <remarks>
/// Uses the Xing/Info frame count when the encoder wrote one, otherwise estimates a constant bitrate
/// from the first frame header and the file size.
/// </remarks>
public static class Mp3DurationReader
{
    private const int HeadBytes = 64 * 1024;

    private static readonly int[] Mpeg1Layer3Bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Layer3Bitrates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] Mpeg1SampleRates = [44100, 48000, 32000];

    /// <summary>The total file length and duration read from the start of <paramref name="url"/>.</summary>
    /// <remarks>Downloads at most two small byte ranges: the start of the file and, after a large ID3 tag, the first frame.</remarks>
    public static async Task<(long? TotalLength, TimeSpan? Duration)> ReadAsync(
        HttpClient httpClient, string url, CancellationToken cancellationToken = default)
    {
        var (head, totalLength) = await ReadRangeAsync(httpClient, url, 0, cancellationToken);
        if (head is null || totalLength is null)
            return (totalLength, null);

        var tagSize = GetId3v2Size(head);
        if (tagSize + 4 > head.Length && tagSize < totalLength)
        {
            var (audioHead, _) = await ReadRangeAsync(httpClient, url, tagSize, cancellationToken);
            if (audioHead is null)
                return (totalLength, null);

            return (totalLength, TryGetDuration(audioHead, totalLength.Value - tagSize, audioStart: 0));
        }

        return (totalLength, TryGetDuration(head, totalLength.Value));
    }

    /// <summary>Calculates the duration of an MP3 from its first bytes and total file length.</summary>
    /// <returns>The duration, or <see langword="null"/> when no MPEG audio frame is found.</returns>
    public static TimeSpan? TryGetDuration(ReadOnlySpan<byte> head, long totalLength) =>
        TryGetDuration(head, totalLength, GetId3v2Size(head));

    /// <summary>The size of a leading ID3v2 tag, including its header and footer, or 0 when there is none.</summary>
    public static int GetId3v2Size(ReadOnlySpan<byte> head)
    {
        if (head.Length < 10 || !head.StartsWith("ID3"u8))
            return 0;

        var size = (head[6] & 0x7F) << 21 | (head[7] & 0x7F) << 14 | (head[8] & 0x7F) << 7 | (head[9] & 0x7F);
        var hasFooter = (head[5] & 0x10) != 0;
        return 10 + size + (hasFooter ? 10 : 0);
    }

    private static TimeSpan? TryGetDuration(ReadOnlySpan<byte> head, long totalLength, int audioStart)
    {
        for (var offset = audioStart; offset + 4 <= head.Length; offset++)
        {
            if (TryParseHeader(head[offset..]) is not { } frame)
                continue;

            // Guard against a false sync: the next frame must also start with a valid header when it's in range.
            var next = offset + frame.Length;
            if (next + 4 <= head.Length && TryParseHeader(head[next..]) is null)
                continue;

            if (ReadXingFrameCount(head[offset..], frame) is { } frames)
                return TimeSpan.FromSeconds((double)frames * frame.SamplesPerFrame / frame.SampleRate);

            var audioBytes = totalLength - offset;
            return audioBytes <= 0 ? null : TimeSpan.FromSeconds(audioBytes * 8.0 / (frame.Bitrate * 1000));
        }

        return null;
    }

    private static Frame? TryParseHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || (data[1] & 0xE0) != 0xE0)
            return null;

        var version = (data[1] >> 3) & 0x03; // 3 = MPEG-1, 2 = MPEG-2, 0 = MPEG-2.5
        var layer = (data[1] >> 1) & 0x03;   // 1 = Layer III
        var bitrateIndex = data[2] >> 4;
        var sampleRateIndex = (data[2] >> 2) & 0x03;
        if (version == 1 || layer != 1 || bitrateIndex is 0 or 15 || sampleRateIndex == 3)
            return null;

        var isMpeg1 = version == 3;
        var bitrate = (isMpeg1 ? Mpeg1Layer3Bitrates : Mpeg2Layer3Bitrates)[bitrateIndex];
        var sampleRate = Mpeg1SampleRates[sampleRateIndex] / (isMpeg1 ? 1 : version == 2 ? 2 : 4);
        var samplesPerFrame = isMpeg1 ? 1152 : 576;
        var padding = (data[2] >> 1) & 0x01;
        var length = samplesPerFrame / 8 * bitrate * 1000 / sampleRate + padding;
        var isMono = data[3] >> 6 == 3;
        var sideInfoLength = isMpeg1 ? (isMono ? 17 : 32) : (isMono ? 9 : 17);

        return new Frame(bitrate, sampleRate, samplesPerFrame, length, sideInfoLength);
    }

    private static long? ReadXingFrameCount(ReadOnlySpan<byte> frameData, Frame frame)
    {
        var xing = 4 + frame.SideInfoLength;
        if (frameData.Length < xing + 12)
            return null;

        var tag = frameData.Slice(xing, 4);
        if (!tag.SequenceEqual("Xing"u8) && !tag.SequenceEqual("Info"u8))
            return null;

        var flags = BinaryPrimitives.ReadUInt32BigEndian(frameData[(xing + 4)..]);
        if ((flags & 0x1) == 0)
            return null;

        var frames = BinaryPrimitives.ReadUInt32BigEndian(frameData[(xing + 8)..]);
        return frames == 0 ? null : frames;
    }

    private static async Task<(byte[]? Head, long? TotalLength)> ReadRangeAsync(
        HttpClient httpClient, string url, long start, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(start, start + HeadBytes - 1);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return (null, null);

        // A server that ignores Range answers 200 with the whole file; read only the first chunk of it.
        var totalLength = response.StatusCode == HttpStatusCode.PartialContent
            ? response.Content.Headers.ContentRange?.Length
            : response.Content.Headers.ContentLength;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[HeadBytes];
        var read = await stream.ReadAtLeastAsync(buffer, HeadBytes, throwOnEndOfStream: false, cancellationToken);
        return (buffer[..read], totalLength);
    }

    private sealed record Frame(int Bitrate, int SampleRate, int SamplesPerFrame, int Length, int SideInfoLength);
}
