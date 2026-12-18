using System.Diagnostics;
using System.Globalization;
using Murmur.Core.Abstractions;

namespace Murmur.Speech;

/// <summary>
/// Wraps an offline <see cref="ITranscriber"/> to release its native model and ONNX memory arena
/// after a period of inactivity and transparently reload it in the background on demand.
/// </summary>
public sealed class IdleUnloadingTranscriber : IPreloadableTranscriber
{
    /// <summary>Default inactivity period after which the underlying speech model is unloaded.</summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(5);

    private readonly Func<ITranscriber> _factory;
    private readonly TimeSpan _idleTimeout;
    private readonly Action<string>? _log;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private readonly Lock _nativeLifecycleLock = new();
    private readonly ITimer _idleTimer;

    private ITranscriber? _instance;
    private Task<ITranscriber>? _loadTask;
    private Task _pendingUnload = Task.CompletedTask;
    private int _activeTranscriptions;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="IdleUnloadingTranscriber"/>.
    /// </summary>
    /// <param name="factory">Factory creating a fresh underlying transcriber when reloaded.</param>
    /// <param name="initialInstance">Optional already-loaded transcriber to adopt immediately.</param>
    /// <param name="idleTimeout">Inactivity duration before unloading the underlying transcriber.</param>
    /// <param name="log">Optional diagnostic logger callback.</param>
    /// <param name="timeProvider">Optional clock abstraction for deterministic scheduling.</param>
    public IdleUnloadingTranscriber(
        Func<ITranscriber> factory,
        ITranscriber? initialInstance = null,
        TimeSpan? idleTimeout = null,
        Action<string>? log = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var resolvedTimeout = idleTimeout ?? DefaultIdleTimeout;
        if (resolvedTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), "Idle timeout must be positive.");
        }

        _factory = factory;
        _idleTimeout = resolvedTimeout;
        _log = log;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _instance = initialInstance;

        var initialDue = initialInstance != null ? _idleTimeout : Timeout.InfiniteTimeSpan;
        _idleTimer = _timeProvider.CreateTimer(OnIdleTimerFired, null, initialDue, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Gets whether the underlying native speech model is currently loaded in memory.</summary>
    public bool IsLoaded
    {
        get
        {
            lock (_lock)
            {
                return _instance != null;
            }
        }
    }

    /// <inheritdoc />
    public void WarmUp()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (_instance != null)
            {
                _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
                return;
            }

            if (_loadTask == null)
            {
                _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _loadTask = StartLoadLocked();
            }
        }
    }

    /// <inheritdoc />
    public async Task<string> TranscribeAsync(ReadOnlyMemory<float> audioSamples, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ITranscriber? instance;
        Task<ITranscriber>? loadTask = null;

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _activeTranscriptions++;

            instance = _instance;
            if (instance == null)
            {
                loadTask = _loadTask ??= StartLoadLocked();
            }
        }

        try
        {
            instance ??= await loadTask!.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await instance.TranscribeAsync(audioSamples, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ITranscriber? deferredDispose = null;
            lock (_lock)
            {
                _activeTranscriptions--;
                if (_disposed)
                {
                    if (_activeTranscriptions == 0 && _instance != null)
                    {
                        deferredDispose = _instance;
                        _instance = null;
                    }
                }
                else if (_activeTranscriptions == 0 && _instance != null)
                {
                    _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
                }
            }

            if (deferredDispose != null)
            {
                DisposeNative(deferredDispose);
            }
        }
    }

    private Task<ITranscriber> StartLoadLocked()
    {
        var pendingUnload = _pendingUnload;
        Task<ITranscriber>? createdTask = null;
        createdTask = Task.Run(async () =>
        {
            await pendingUnload.ConfigureAwait(false);

            var sw = Stopwatch.StartNew();
            ITranscriber created;
            try
            {
                lock (_nativeLifecycleLock)
                {
                    created = _factory();
                }
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_loadTask, createdTask))
                    {
                        _loadTask = null;
                    }
                }

                _log?.Invoke($"Speech model reload failed: {ex.Message}");
                throw;
            }

            sw.Stop();
            var disposeImmediately = false;
            lock (_lock)
            {
                if (ReferenceEquals(_loadTask, createdTask))
                {
                    _loadTask = null;
                }

                if (_disposed)
                {
                    disposeImmediately = true;
                }
                else
                {
                    _instance = created;
                    if (_activeTranscriptions == 0)
                    {
                        _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
                    }
                }
            }

            if (disposeImmediately)
            {
                DisposeNative(created);
                throw new ObjectDisposedException(nameof(IdleUnloadingTranscriber));
            }

            _log?.Invoke(string.Format(
                CultureInfo.InvariantCulture,
                "Speech model reloaded in {0} ms after idle unload.",
                sw.ElapsedMilliseconds));
            return created;
        });

        ObserveFailure(createdTask);
        return createdTask;
    }

    private void OnIdleTimerFired(object? state)
    {
        ITranscriber? toDispose;
        lock (_lock)
        {
            if (_disposed || _activeTranscriptions > 0 || _loadTask != null || _instance == null)
            {
                return;
            }

            toDispose = _instance;
            _instance = null;

            var previousUnload = _pendingUnload;
            _pendingUnload = Task.Run(async () =>
            {
                await previousUnload.ConfigureAwait(false);
                DisposeNative(toDispose);
                _log?.Invoke("Speech model unloaded after idle timeout.");
            });
            ObserveFailure(_pendingUnload);
        }
    }

    private void DisposeNative(ITranscriber target)
    {
        lock (_nativeLifecycleLock)
        {
            target.Dispose();
        }
    }

    private static void ObserveFailure(Task task) => _ = task.ContinueWith(
        static completed => { _ = completed.Exception; },
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);

    /// <inheritdoc />
    public void Dispose()
    {
        ITranscriber? toDispose = null;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _idleTimer.Dispose();
            if (_activeTranscriptions == 0 && _instance != null)
            {
                toDispose = _instance;
                _instance = null;
            }
        }

        if (toDispose != null)
        {
            DisposeNative(toDispose);
        }
    }
}
