using System.Text;

namespace Murmur.Speech;

/// <summary>
/// Splits long 16 kHz mono recordings into bounded chunks at quiet speech pauses so offline
/// ONNX Runtime encoders stay within a predictable CPU memory arena high-water mark.
/// </summary>
public static class AudioChunker
{
    /// <summary>16 kHz sample rate expected by sherpa-onnx recognizers.</summary>
    public const int SampleRate = 16000;

    /// <summary>Maximum samples per offline decode chunk (25 seconds at 16 kHz).</summary>
    public const int DefaultMaxChunkSamples = SampleRate * 25;

    /// <summary>Trailing search window used to locate a quiet pause before the chunk limit (5 seconds at 16 kHz).</summary>
    public const int DefaultSearchWindowSamples = SampleRate * 5;

    private const int AnalysisWindowSamples = SampleRate / 20; // 50 ms
    private const int AnalysisStepSamples = SampleRate / 40;   // 25 ms

    /// <summary>
    /// Splits <paramref name="samples"/> into contiguous slices each no longer than <paramref name="maxChunkSamples"/>.
    /// </summary>
    public static IReadOnlyList<ReadOnlyMemory<float>> Split(
        ReadOnlyMemory<float> samples,
        int maxChunkSamples = DefaultMaxChunkSamples,
        int searchWindowSamples = DefaultSearchWindowSamples)
    {
        if (maxChunkSamples <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkSamples), "Maximum chunk size must be positive.");
        }

        if (searchWindowSamples < 0 || searchWindowSamples >= maxChunkSamples)
        {
            throw new ArgumentOutOfRangeException(nameof(searchWindowSamples), "Search window must be non-negative and smaller than the maximum chunk size.");
        }

        if (samples.IsEmpty)
        {
            return [];
        }

        if (samples.Length <= maxChunkSamples)
        {
            return [samples];
        }

        var chunks = new List<ReadOnlyMemory<float>>((samples.Length + maxChunkSamples - 1) / maxChunkSamples);
        var span = samples.Span;
        var offset = 0;

        while (samples.Length - offset > maxChunkSamples)
        {
            var windowEnd = offset + maxChunkSamples;
            var windowStart = windowEnd - searchWindowSamples;
            var splitIndex = FindQuietestSplitPoint(span, windowStart, windowEnd);
            chunks.Add(samples.Slice(offset, splitIndex - offset));
            offset = splitIndex;
        }

        if (offset < samples.Length)
        {
            chunks.Add(samples[offset..]);
        }

        return chunks;
    }

    internal static string DecodeChunks(
        ReadOnlyMemory<float> samples,
        Func<ReadOnlyMemory<float>, string> decodeChunk,
        CancellationToken cancellationToken)
    {
        var chunks = Split(samples);
        if (chunks.Count == 0)
        {
            return string.Empty;
        }

        if (chunks.Count == 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return decodeChunk(chunks[0]) ?? string.Empty;
        }

        var combined = new StringBuilder();
        foreach (var chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var piece = decodeChunk(chunk);
            if (string.IsNullOrWhiteSpace(piece))
            {
                continue;
            }

            if (combined.Length > 0)
            {
                combined.Append(' ');
            }

            combined.Append(piece.Trim());
        }

        cancellationToken.ThrowIfCancellationRequested();
        return combined.ToString();
    }

    private static int FindQuietestSplitPoint(ReadOnlySpan<float> samples, int windowStart, int windowEnd)
    {
        if (windowEnd - windowStart < AnalysisWindowSamples)
        {
            return windowEnd;
        }

        var bestEnergy = double.PositiveInfinity;
        var bestSplit = windowEnd;

        for (var pos = windowStart; pos + AnalysisWindowSamples <= windowEnd; pos += AnalysisStepSamples)
        {
            double energy = 0;
            for (var i = 0; i < AnalysisWindowSamples; i++)
            {
                var sample = samples[pos + i];
                energy += sample * sample;
            }

            if (energy < bestEnergy)
            {
                bestEnergy = energy;
                bestSplit = pos + (AnalysisWindowSamples / 2);
            }
        }

        return bestSplit;
    }
}
