using System.Collections.Concurrent;
using Murmur.Core.Abstractions;
using Shouldly;
using Xunit;

namespace Murmur.Speech.Tests;

public class IdleUnloadingTranscriberTests
{
    private sealed class ManualTimeProvider : TimeProvider
    {
        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private long _dueTick = long.MaxValue;
            private bool _disposed;

            public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                Change(dueTime, Timeout.InfiniteTimeSpan);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (_disposed) return false;
                    _dueTick = dueTime == Timeout.InfiniteTimeSpan
                        ? long.MaxValue
                        : _owner._nowTicks + dueTime.Ticks;
                    return true;
                }
            }

            public bool TryTakeDue(long nowTicks, out TimerCallback? callback, out object? state)
            {
                if (!_disposed && _dueTick <= nowTicks)
                {
                    _dueTick = long.MaxValue;
                    callback = _callback;
                    state = _state;
                    return true;
                }

                callback = null;
                state = null;
                return false;
            }

            public void Dispose()
            {
                lock (_owner._lock)
                {
                    _disposed = true;
                    _dueTick = long.MaxValue;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private readonly Lock _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private long _nowTicks = new DateTimeOffset(2026, 12, 17, 20, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock) return new DateTimeOffset(_nowTicks, TimeSpan.Zero);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime);
            lock (_lock) _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (_lock)
            {
                _nowTicks += delta.Ticks;
                foreach (var timer in _timers)
                {
                    if (timer.TryTakeDue(_nowTicks, out var cb, out var state) && cb != null)
                    {
                        due.Add((cb, state));
                    }
                }
            }

            foreach (var (cb, state) in due)
            {
                cb(state);
            }
        }
    }

    private sealed class FakeInnerTranscriber : ITranscriber
    {
        private readonly Func<ReadOnlyMemory<float>, CancellationToken, Task<string>> _transcribe;
        private readonly Action? _onDispose;
        public int DisposeCount { get; private set; }
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeInnerTranscriber(
            Func<ReadOnlyMemory<float>, CancellationToken, Task<string>>? transcribe = null,
            Action? onDispose = null)
        {
            _transcribe = transcribe ?? ((_, _) => Task.FromResult("ok"));
            _onDispose = onDispose;
        }

        public Task<string> TranscribeAsync(ReadOnlyMemory<float> audioSamples, CancellationToken cancellationToken = default)
            => _transcribe(audioSamples, cancellationToken);

        public void Dispose()
        {
            _onDispose?.Invoke();
            DisposeCount++;
            Disposed.TrySetResult();
        }
    }

    [Fact]
    public async Task UnloadsInitialInstanceAfterIdleTimeout()
    {
        var clock = new ManualTimeProvider();
        var initial = new FakeInnerTranscriber();
        var logs = new ConcurrentQueue<string>();

        using var transcriber = new IdleUnloadingTranscriber(
            () => new FakeInnerTranscriber(),
            initialInstance: initial,
            idleTimeout: TimeSpan.FromMinutes(5),
            log: logs.Enqueue,
            timeProvider: clock);

        transcriber.IsLoaded.ShouldBeTrue();

        clock.Advance(TimeSpan.FromMinutes(4));
        initial.DisposeCount.ShouldBe(0);
        transcriber.IsLoaded.ShouldBeTrue();

        clock.Advance(TimeSpan.FromMinutes(1));
        await initial.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        initial.DisposeCount.ShouldBe(1);
        transcriber.IsLoaded.ShouldBeFalse();
        logs.ShouldContain(msg => msg.Contains("unloaded", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DoesNotUnloadWhileTranscriptionIsActive()
    {
        var clock = new ManualTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initial = new FakeInnerTranscriber(async (_, ct) =>
        {
            entered.TrySetResult();
            return await release.Task.WaitAsync(ct);
        });

        using var transcriber = new IdleUnloadingTranscriber(
            () => new FakeInnerTranscriber(),
            initialInstance: initial,
            idleTimeout: TimeSpan.FromMinutes(5),
            timeProvider: clock);

        var transcription = transcriber.TranscribeAsync(new float[160]);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromMinutes(10));
        initial.DisposeCount.ShouldBe(0);
        transcriber.IsLoaded.ShouldBeTrue();

        release.SetResult("done");
        (await transcription).ShouldBe("done");

        clock.Advance(TimeSpan.FromMinutes(4));
        initial.DisposeCount.ShouldBe(0);

        clock.Advance(TimeSpan.FromMinutes(1));
        await initial.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        initial.DisposeCount.ShouldBe(1);
        transcriber.IsLoaded.ShouldBeFalse();
    }

    [Fact]
    public async Task ReloadsAutomaticallyOnTranscribeAfterIdleUnload()
    {
        var clock = new ManualTimeProvider();
        var initial = new FakeInnerTranscriber();
        var factoryCalls = 0;
        var reloaded = new FakeInnerTranscriber((_, _) => Task.FromResult("after reload"));

        using var transcriber = new IdleUnloadingTranscriber(
            () =>
            {
                Interlocked.Increment(ref factoryCalls);
                return reloaded;
            },
            initialInstance: initial,
            idleTimeout: TimeSpan.FromMinutes(5),
            timeProvider: clock);

        clock.Advance(TimeSpan.FromMinutes(5));
        await initial.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        transcriber.IsLoaded.ShouldBeFalse();

        var text = await transcriber.TranscribeAsync(new float[160]);
        text.ShouldBe("after reload");
        factoryCalls.ShouldBe(1);
        transcriber.IsLoaded.ShouldBeTrue();

        clock.Advance(TimeSpan.FromMinutes(5));
        await reloaded.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        reloaded.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task WarmUpReloadsInBackgroundAndDeduplicatesWithTranscribeAsync()
    {
        var clock = new ManualTimeProvider();
        var initial = new FakeInnerTranscriber();
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowFactoryReturn = new ManualResetEventSlim();
        var factoryCalls = 0;
        var reloaded = new FakeInnerTranscriber((_, _) => Task.FromResult("preloaded"));

        using var transcriber = new IdleUnloadingTranscriber(
            () =>
            {
                Interlocked.Increment(ref factoryCalls);
                factoryEntered.TrySetResult();
                allowFactoryReturn.Wait();
                return reloaded;
            },
            initialInstance: initial,
            idleTimeout: TimeSpan.FromMinutes(5),
            timeProvider: clock);

        clock.Advance(TimeSpan.FromMinutes(5));
        await initial.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        transcriber.WarmUp();
        await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var transcription = transcriber.TranscribeAsync(new float[160]);
        transcriber.WarmUp();
        allowFactoryReturn.Set();

        (await transcription).ShouldBe("preloaded");
        factoryCalls.ShouldBe(1);
    }

    [Fact]
    public async Task WarmUpWithoutTranscribeStillUnloadsAfterIdleTimeout()
    {
        var clock = new ManualTimeProvider();
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloaded = new FakeInnerTranscriber();

        using var transcriber = new IdleUnloadingTranscriber(
            () =>
            {
                loaded.TrySetResult();
                return reloaded;
            },
            initialInstance: null,
            idleTimeout: TimeSpan.FromMinutes(5),
            timeProvider: clock);

        transcriber.WarmUp();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Wait until WarmUp completes and stores the loaded instance.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!transcriber.IsLoaded && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        transcriber.IsLoaded.ShouldBeTrue();

        clock.Advance(TimeSpan.FromMinutes(5));
        await reloaded.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        reloaded.DisposeCount.ShouldBe(1);
        transcriber.IsLoaded.ShouldBeFalse();
    }

    [Fact]
    public async Task FailedReloadCanBeRetriedOnNextCall()
    {
        var clock = new ManualTimeProvider();
        var attempts = 0;
        var working = new FakeInnerTranscriber((_, _) => Task.FromResult("recovered"));

        using var transcriber = new IdleUnloadingTranscriber(
            () =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new IOException("transient disk error");
                }

                return working;
            },
            initialInstance: null,
            idleTimeout: TimeSpan.FromMinutes(5),
            timeProvider: clock);

        await Should.ThrowAsync<IOException>(() => transcriber.TranscribeAsync(new float[160]));
        transcriber.IsLoaded.ShouldBeFalse();

        var result = await transcriber.TranscribeAsync(new float[160]);
        result.ShouldBe("recovered");
        attempts.ShouldBe(2);
    }

    [Fact]
    public async Task DisposeWhileWarmUpInFlightDisposesLateLoadedInstance()
    {
        var clock = new ManualTimeProvider();
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowFactoryReturn = new ManualResetEventSlim();
        var lateInstance = new FakeInnerTranscriber();

        var transcriber = new IdleUnloadingTranscriber(
            () =>
            {
                factoryEntered.TrySetResult();
                allowFactoryReturn.Wait();
                return lateInstance;
            },
            initialInstance: null,
            idleTimeout: TimeSpan.FromMinutes(5),
            timeProvider: clock);

        transcriber.WarmUp();
        await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        transcriber.Dispose();
        allowFactoryReturn.Set();

        await lateInstance.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lateInstance.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task SerializedUnloadAndReloadNeverOverlapNativeInstances()
    {
        var clock = new ManualTimeProvider();
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowDisposeFinish = new ManualResetEventSlim();
        var disposeCompleted = false;
        var overlapped = false;

        var initial = new FakeInnerTranscriber(onDispose: () =>
        {
            disposeEntered.TrySetResult();
            allowDisposeFinish.Wait();
            Volatile.Write(ref disposeCompleted, true);
        });

        var reloaded = new FakeInnerTranscriber((_, _) => Task.FromResult("clean"));
        using var transcriber = new IdleUnloadingTranscriber(
            () =>
            {
                if (!Volatile.Read(ref disposeCompleted))
                {
                    overlapped = true;
                }

                return reloaded;
            },
            initialInstance: initial,
            idleTimeout: TimeSpan.FromMinutes(5),
            timeProvider: clock);

        clock.Advance(TimeSpan.FromMinutes(5));
        await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var transcription = transcriber.TranscribeAsync(new float[160]);
        allowDisposeFinish.Set();

        (await transcription).ShouldBe("clean");
        overlapped.ShouldBeFalse();
    }
}
