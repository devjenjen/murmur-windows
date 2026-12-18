using Shouldly;
using Xunit;

namespace Murmur.Speech.Tests;

public class AudioChunkerTests
{
    private const int SampleRate = 16000;

    [Fact]
    public void EmptyAudioProducesNoChunks()
    {
        var chunks = AudioChunker.Split(ReadOnlyMemory<float>.Empty);
        chunks.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(25)]
    public void AudioWithinMaxChunkReturnsSingleUnchangedChunk(int seconds)
    {
        var samples = new float[seconds * SampleRate];
        samples[0] = 0.25f;
        samples[^1] = -0.5f;

        var chunks = AudioChunker.Split(samples);

        chunks.Count.ShouldBe(1);
        chunks[0].Length.ShouldBe(samples.Length);
        chunks[0].Span[0].ShouldBe(0.25f);
        chunks[0].Span[^1].ShouldBe(-0.5f);
    }

    [Fact]
    public void LongAudioSplitsAtQuietSilenceInSearchWindow()
    {
        var totalSamples = 40 * SampleRate;
        var samples = new float[totalSamples];
        for (var i = 0; i < totalSamples; i++)
        {
            samples[i] = 0.5f;
        }

        // Carve a 200ms silence valley centered at 22.5s (inside the [20s..25s] search window).
        var silenceStart = (int)(22.4 * SampleRate);
        var silenceEnd = (int)(22.6 * SampleRate);
        for (var i = silenceStart; i < silenceEnd; i++)
        {
            samples[i] = 0.0f;
        }

        var chunks = AudioChunker.Split(samples);

        chunks.Count.ShouldBe(2);
        chunks[0].Length.ShouldBeInRange(silenceStart, silenceEnd);
        chunks[0].Length.ShouldBeLessThanOrEqualTo(AudioChunker.DefaultMaxChunkSamples);
        chunks[1].Length.ShouldBeLessThanOrEqualTo(AudioChunker.DefaultMaxChunkSamples);
        (chunks[0].Length + chunks[1].Length).ShouldBe(totalSamples);
    }

    [Fact]
    public void ContinuousLoudAudioStillBoundsEveryChunkAndPreservesAllSamples()
    {
        var totalSamples = 75 * SampleRate;
        var samples = new float[totalSamples];
        for (var i = 0; i < totalSamples; i++)
        {
            samples[i] = (i % 100) / 100.0f;
        }

        var chunks = AudioChunker.Split(samples);

        chunks.Count.ShouldBeGreaterThanOrEqualTo(3);
        var reconstructed = new List<float>(totalSamples);
        foreach (var chunk in chunks)
        {
            chunk.Length.ShouldBeGreaterThan(0);
            chunk.Length.ShouldBeLessThanOrEqualTo(AudioChunker.DefaultMaxChunkSamples);
            reconstructed.AddRange(chunk.Span);
        }

        reconstructed.ToArray().ShouldBe(samples);
    }

    [Fact]
    public async Task SherpaOnnxTranscriberDecodesLongAudioInBoundedChunksAndJoinsResults()
    {
        var chunkLengths = new List<int>();
        var responses = new Queue<string>(["  erster satz ", "   ", " zweiter satz  "]);
        using var transcriber = new SherpaOnnxTranscriber(
            decodeChunk: chunk =>
            {
                chunkLengths.Add(chunk.Length);
                return responses.Count > 0 ? responses.Dequeue() : string.Empty;
            });

        var result = await transcriber.TranscribeAsync(new float[64 * SampleRate]);

        chunkLengths.Count.ShouldBe(3);
        chunkLengths.ShouldAllBe(len => len > 0 && len <= AudioChunker.DefaultMaxChunkSamples);
        chunkLengths.Sum().ShouldBe(64 * SampleRate);
        result.ShouldBe("erster satz zweiter satz");
    }

    [Fact]
    public async Task SherpaOnnxWhisperTranscriberDecodesLongAudioInBoundedChunksAndJoinsResults()
    {
        var chunkLengths = new List<int>();
        var responses = new Queue<string>(["part one", "part two", "part three"]);
        using var transcriber = new SherpaOnnxWhisperTranscriber(
            decodeChunk: chunk =>
            {
                chunkLengths.Add(chunk.Length);
                return responses.Count > 0 ? responses.Dequeue() : string.Empty;
            });

        var result = await transcriber.TranscribeAsync(new float[64 * SampleRate]);

        chunkLengths.Count.ShouldBe(3);
        chunkLengths.ShouldAllBe(len => len > 0 && len <= AudioChunker.DefaultMaxChunkSamples);
        chunkLengths.Sum().ShouldBe(64 * SampleRate);
        result.ShouldBe("part one part two part three");
    }

    [Fact]
    public async Task ChunkedTranscriptionStopsBeforeNextChunkWhenCancelled()
    {
        using var cts = new CancellationTokenSource();
        var decodeCalls = 0;
        using var transcriber = new SherpaOnnxTranscriber(
            decodeChunk: _ =>
            {
                decodeCalls++;
                cts.Cancel();
                return "first";
            });

        await Should.ThrowAsync<OperationCanceledException>(
            () => transcriber.TranscribeAsync(new float[64 * SampleRate], cts.Token));

        decodeCalls.ShouldBe(1);
    }
}
