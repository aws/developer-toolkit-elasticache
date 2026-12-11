// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Threading.Channels;
using Amazon.Runtime;
using Xunit;
using static AWS.DeveloperToolkit.ElastiCache.Tests.TokenProviderTests;

namespace AWS.DeveloperToolkit.ElastiCache.Tests;

public sealed class TokenManagerTests
{
    private static readonly ImmutableCredentials Initial = new(AccessKey, SecretKey, null);
    private static readonly ImmutableCredentials Rotated = new("ASIAEXAMPLE", "rotated-secret", "session");

    [Fact]
    public async Task ConcurrentCallersShareInitialAndForcedRefreshes()
    {
        var initial = new TaskCompletionSource<ImmutableCredentials>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new TaskCompletionSource<ImmutableCredentials>(TaskCreationOptions.RunContinuationsAsynchronously);
        var credentials = new TestCredentials(attempt => attempt == 1 ? initial.Task : replacement.Task);
        var clock = new TestClock();
        using var manager = new ElastiCacheIamAuthTokenManager(Options, credentials, timeProvider: clock);

        Assert.Equal(0, credentials.Calls);
        var first = manager.GetTokenAsync();
        Assert.Same(first, manager.GetTokenAsync());
        initial.SetResult(Initial);
        var original = await first;
        Assert.Equal(("testuser", original), await manager.GetCredentialsAsync());
        Assert.Equal(1, credentials.Calls);

        var forced = manager.RefreshTokenAsync();
        Assert.Same(forced, manager.GetTokenAsync());
        Assert.Same(forced, manager.RefreshTokenAsync());
        replacement.SetResult(Rotated);
        var refreshed = await forced;
        Assert.NotEqual(original, refreshed);
        Assert.Contains("X-Amz-Security-Token=session", refreshed);
        Assert.Equal(refreshed, await manager.GetTokenAsync());
        Assert.Equal(2, credentials.Calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task BackgroundRefreshRetriesWhileServingTheValidToken(int failures)
    {
        var failure = new InvalidOperationException("Credential source unavailable");
        var credentials = new TestCredentials(attempt => attempt switch
        {
            1 => Task.FromResult(Initial),
            _ when attempt <= failures + 1 => Task.FromException<ImmutableCredentials>(failure),
            _ => Task.FromResult(Rotated),
        });
        var clock = new TestClock();
        using var manager = new ElastiCacheIamAuthTokenManager(Options, credentials, timeProvider: clock);

        var original = await manager.GetTokenAsync();
        await clock.AdvanceToNextTimerAsync();
        for (var retry = 0; retry < Math.Min(failures, 7); retry++)
        {
            var backoff = await clock.NextDelayAsync();
            Assert.Equal(original, await manager.GetTokenAsync());
            clock.Advance(backoff);
        }

        if (failures == 8)
        {
            var retryDelay = await clock.NextDelayAsync();
            Assert.Equal(TimeSpan.FromSeconds(5), retryDelay);
            Assert.Equal(9, credentials.Calls);
            Assert.Equal(original, await manager.GetTokenAsync());

            clock.Advance(retryDelay - TimeSpan.FromMilliseconds(1));
            Assert.Equal(9, credentials.Calls);
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        // The next background schedule is installed only after the replacement is cached.
        Assert.Equal(TimeSpan.FromMinutes(5), await clock.NextDelayAsync());
        Assert.Equal(failures + 2, credentials.Calls);
        Assert.Contains("X-Amz-Security-Token=session", await manager.GetTokenAsync());
    }

    [Fact]
    public async Task ThrowingNotificationDoesNotPreventLaterRefreshes()
    {
        var notifications = Channel.CreateUnbounded<string>();
        var credentials = new TestCredentials(attempt => Task.FromResult(attempt == 1 ? Initial : Rotated));
        using var manager = new ElastiCacheIamAuthTokenManager(Options, credentials, onTokenChanged: token =>
        {
            notifications.Writer.TryWrite(token);
            throw new InvalidOperationException("Consumer callback failed");
        }, timeProvider: new TestClock());

        var original = await manager.GetTokenAsync();
        Assert.Equal(original, await ReadNextAsync(notifications.Reader));
        var refreshed = await manager.RefreshTokenAsync();
        Assert.Equal(refreshed, await ReadNextAsync(notifications.Reader));
        Assert.NotEqual(original, refreshed);
        Assert.Equal(refreshed, await manager.GetTokenAsync());
    }

    [Fact]
    public async Task ExpiredTokenIsNeverReturnedAfterRetryExhaustion()
    {
        var failure = new TimeoutException("Credential source timed out");
        var firstFailure = new TaskCompletionSource<ImmutableCredentials>(TaskCreationOptions.RunContinuationsAsynchronously);
        var credentials = new TestCredentials(attempt => attempt switch
        {
            1 => Task.FromResult(Initial),
            2 => firstFailure.Task,
            10 => Task.FromResult(Rotated),
            _ => Task.FromException<ImmutableCredentials>(failure),
        });
        var clock = new TestClock();
        using var manager = new ElastiCacheIamAuthTokenManager(Options, credentials, timeProvider: clock);

        var original = await manager.GetTokenAsync();
        Assert.Equal(TimeSpan.FromMinutes(5), await clock.NextDelayAsync());
        clock.Advance(TimeSpan.FromSeconds(880));
        var expiredRefresh = manager.GetTokenAsync();
        firstFailure.SetException(failure);
        for (var retry = 0; retry < 7; retry++)
        {
            await clock.AdvanceToNextTimerAsync();
        }
        var error = await Assert.ThrowsAsync<TokenRefreshException>(() => expiredRefresh);
        var configurationError = Assert.IsType<ConfigurationException>(error.InnerException);
        Assert.Same(failure, configurationError.InnerException);
        Assert.Equal(9, credentials.Calls);
        Assert.NotEqual(original, await manager.GetTokenAsync());
    }

    [Fact]
    public async Task FailedInitialRefreshPreservesCauseAndAllowsForcedRecovery()
    {
        var failure = new TimeoutException("Credential source timed out");
        var credentials = new TestCredentials(attempt => attempt <= 8
            ? Task.FromException<ImmutableCredentials>(failure)
            : Task.FromResult(Rotated));
        var clock = new TestClock();
        using var manager = new ElastiCacheIamAuthTokenManager(Options, credentials, timeProvider: clock);

        var pending = manager.GetTokenAsync();
        for (var retry = 0; retry < 7; retry++)
        {
            await clock.AdvanceToNextTimerAsync();
        }
        var error = await Assert.ThrowsAsync<ConfigurationException>(() => pending);
        Assert.Same(failure, error.InnerException);
        Assert.Equal(8, credentials.Calls);

        var token = await manager.RefreshTokenAsync();
        Assert.Contains("X-Amz-Security-Token=session", token);
        Assert.Equal(token, await manager.GetTokenAsync());
        Assert.Equal(9, credentials.Calls);
    }

    [Fact]
    public async Task DisposingDuringBackoffStopsRetriesAndFaultsPendingCallers()
    {
        var credentials = new TestCredentials(_ =>
            Task.FromException<ImmutableCredentials>(new TimeoutException("Credential source timed out")));
        var clock = new TestClock();
        using var manager = new ElastiCacheIamAuthTokenManager(Options, credentials, timeProvider: clock);
        var pending = manager.GetTokenAsync();

        var backoff = await clock.NextDelayAsync();
        Assert.False(pending.IsCompleted);
        manager.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);

        await clock.WaitForTimerDisposalAsync(); // Background refresh timer.
        await clock.WaitForTimerDisposalAsync(); // Backoff delay timer.
        clock.Advance(backoff);
        Assert.Equal(1, credentials.Calls);
    }

    [Fact]
    public async Task DisposingCompletesPendingCallersAndRejectsSubsequentRequests()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource<ImmutableCredentials>(TaskCreationOptions.RunContinuationsAsynchronously);
        var credentials = new TestCredentials(_ =>
        {
            entered.SetResult();
            return blocked.Task;
        });
        using var manager = new ElastiCacheIamAuthTokenManager(Options, credentials);
        var token = manager.GetTokenAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            manager.Dispose();
            manager.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => token);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await manager.GetTokenAsync());
        }
        finally
        {
            blocked.SetResult(Initial);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(880)]
    public void RejectsUnsafeRefreshIntervals(int seconds) =>
        Assert.Equal("refreshAfter", Assert.Throws<InvalidParameterException>(() =>
            new ElastiCacheIamAuthTokenManager(Options, refreshAfter: TimeSpan.FromSeconds(seconds))).ParamName);

    private static Task<T> ReadNextAsync<T>(ChannelReader<T> reader)
    {
        var cancellation = TestContext.Current.CancellationToken;
        return reader.ReadAsync(cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellation);
    }

    private sealed class TestClock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private readonly Channel<TimeSpan> schedules = Channel.CreateUnbounded<TimeSpan>();
        private readonly Channel<ManualTimer> disposals = Channel.CreateUnbounded<ManualTimer>();
        private long ticks = new SigningClock().GetUtcNow().UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (gate)
            {
                var timer = new ManualTimer(this, callback, state);
                timer.Change(dueTime, period);
                timers.Add(timer);
                return timer;
            }
        }

        public Task<TimeSpan> NextDelayAsync() => ReadNextAsync(schedules.Reader);

        public Task WaitForTimerDisposalAsync() => ReadNextAsync(disposals.Reader);

        public async Task AdvanceToNextTimerAsync() => Advance(await NextDelayAsync());

        public void Advance(TimeSpan elapsed)
        {
            ManualTimer[] ready;
            lock (gate)
            {
                var now = Interlocked.Add(ref ticks, elapsed.Ticks);
                ready = timers.Where(timer => timer.DueAt <= now).ToArray();
                foreach (var timer in ready)
                {
                    timer.DueAt = long.MaxValue;
                }
            }

            foreach (var timer in ready)
            {
                timer.Fire();
            }
        }

        private sealed class ManualTimer(TestClock clock, TimerCallback callback, object? state) : ITimer
        {
            private bool disposed;

            public long DueAt { get; set; } = long.MaxValue;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan)
                {
                    throw new NotSupportedException("Tests only use one-shot timers.");
                }

                lock (clock.gate)
                {
                    if (disposed)
                    {
                        return false;
                    }

                    DueAt = dueTime == Timeout.InfiniteTimeSpan
                        ? long.MaxValue : (clock.GetUtcNow() + dueTime).UtcTicks;
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        clock.schedules.Writer.TryWrite(dueTime);
                    }
                    return true;
                }
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (clock.gate)
                {
                    disposed = true;
                    if (clock.timers.Remove(this))
                    {
                        clock.disposals.Writer.TryWrite(this);
                    }
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
