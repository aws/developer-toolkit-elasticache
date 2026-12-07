// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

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

    [Fact]
    public async Task BackgroundRefreshRetriesWhileServingTheValidToken()
    {
        var failureObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new TaskCompletionSource<ImmutableCredentials>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementInstalled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var credentials = new TestCredentials(attempt =>
        {
            if (attempt == 1)
            {
                return Task.FromResult(Initial);
            }
            if (attempt == 2)
            {
                failureObserved.SetResult();
                return Task.FromException<ImmutableCredentials>(new InvalidOperationException("Credential source unavailable"));
            }
            return replacement.Task;
        });
        var clock = new TestClock();
        using var manager = new ElastiCacheIamAuthTokenManager(Options, credentials,
            onTokenChanged: token =>
            {
                if (token.Contains("ASIAEXAMPLE", StringComparison.Ordinal))
                {
                    replacementInstalled.SetResult(token);
                }
                throw new InvalidOperationException("Consumer callback failed");
            }, timeProvider: clock);

        var original = await manager.GetTokenAsync();
        clock.Advance(TimeSpan.FromMinutes(5));
        await failureObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(original, await manager.GetTokenAsync());
        replacement.SetResult(Rotated);
        var refreshed = await replacementInstalled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(refreshed, await manager.GetTokenAsync());
        Assert.Equal(3, credentials.Calls);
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
        clock.Advance(TimeSpan.FromSeconds(880));
        var expiredRefresh = manager.GetTokenAsync();
        firstFailure.SetException(failure);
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
        using var manager = new ElastiCacheIamAuthTokenManager(Options, credentials, timeProvider: new TestClock());

        var error = await Assert.ThrowsAsync<ConfigurationException>(manager.GetTokenAsync);
        Assert.Same(failure, error.InnerException);
        Assert.Equal(8, credentials.Calls);

        var token = await manager.RefreshTokenAsync();
        Assert.Contains("X-Amz-Security-Token=session", token);
        Assert.Equal(token, await manager.GetTokenAsync());
        Assert.Equal(9, credentials.Calls);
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

    private sealed class TestClock : TimeProvider
    {
        private long ticks = new SigningClock().GetUtcNow().UtcTicks;
        private RefreshTimer? refreshTimer;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (refreshTimer is null)
            {
                refreshTimer = new RefreshTimer(this, callback, state);
                refreshTimer.Change(dueTime, period);
                return refreshTimer;
            }

            // Let Task.Delay drive retry continuations without waiting for the production backoff.
            return System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(1), period);
        }

        public void Advance(TimeSpan elapsed)
        {
            var now = Interlocked.Add(ref ticks, elapsed.Ticks);
            refreshTimer?.FireIfDue(now);
        }

        private sealed class RefreshTimer(TestClock clock, TimerCallback callback, object? state) : ITimer
        {
            private long dueAt;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Interlocked.Exchange(ref dueAt, dueTime == Timeout.InfiniteTimeSpan
                    ? long.MaxValue : (clock.GetUtcNow() + dueTime).UtcTicks);
                return true;
            }

            public void FireIfDue(long now)
            {
                var scheduled = Interlocked.Read(ref dueAt);
                if (now >= scheduled && Interlocked.CompareExchange(ref dueAt, long.MaxValue, scheduled) == scheduled)
                {
                    callback(state);
                }
            }

            public void Dispose() => Interlocked.Exchange(ref dueAt, long.MaxValue);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
