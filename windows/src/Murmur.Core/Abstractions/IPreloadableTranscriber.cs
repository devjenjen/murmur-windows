namespace Murmur.Core.Abstractions;

/// <summary>
/// Optional transcriber capability that reloads or warms up native resources in the background
/// when capture starts so recognition is ready by the time the hotkey is released.
/// </summary>
public interface IPreloadableTranscriber : ITranscriber
{
    /// <summary>Triggers background model warm-up without blocking audio capture.</summary>
    void WarmUp();
}
