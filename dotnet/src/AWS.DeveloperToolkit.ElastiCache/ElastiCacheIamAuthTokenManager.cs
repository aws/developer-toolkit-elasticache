// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using Amazon.Runtime;

namespace AWS.DeveloperToolkit.ElastiCache;

/// <summary>Caches an ElastiCache IAM token and renews it in the background.</summary>
public sealed class ElastiCacheIamAuthTokenManager : IDisposable
{
    private static readonly TimeSpan EffectiveLifetime =
        TimeSpan.FromSeconds(ElastiCacheIamAuthTokenProvider.TokenLifetimeSeconds - 20);
    private static readonly TimeSpan DefaultRefreshAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);
    private const int MaxAttempts = 8;

    private readonly object gate = new();
    private readonly ElastiCacheIamAuthTokenProvider provider;
    private readonly TimeProvider clock;
    private readonly TimeSpan refreshAfter;
    private readonly Action<string>? onTokenChanged;
    private readonly ITimer timer;
    private readonly CancellationTokenSource stopping = new();
    private CachedToken? cached;
    private TaskCompletionSource<string>? pending;
    private DateTimeOffset? nextRefresh;
    private bool disposed;

    /// <summary>Creates a manager. The first request for a token starts credential resolution.</summary>
    /// <param name="options">The cache identifier, ElastiCache user ID, and optional signing region.</param>
    /// <param name="credentials">An optional AWS credentials provider. Defaults to the AWS SDK chain.</param>
    /// <param name="refreshAfter">Time from signing to background refresh. Defaults to five minutes.</param>
    /// <param name="onTokenChanged">An optional callback invoked when a new token is installed.</param>
    /// <param name="timeProvider">An optional clock and timer source. Defaults to the system clock.</param>
    public ElastiCacheIamAuthTokenManager(
        IamAuthTokenOptions options,
        AWSCredentials? credentials = null,
        TimeSpan? refreshAfter = null,
        Action<string>? onTokenChanged = null,
        TimeProvider? timeProvider = null)
    {
        this.refreshAfter = refreshAfter ?? DefaultRefreshAfter;
        if (this.refreshAfter <= TimeSpan.Zero || this.refreshAfter >= EffectiveLifetime)
        {
            throw new InvalidParameterException("Use a refresh interval greater than zero and less than 880 seconds.", nameof(refreshAfter));
        }

        clock = timeProvider ?? TimeProvider.System;
        provider = new ElastiCacheIamAuthTokenProvider(options, credentials, clock);
        this.onTokenChanged = onTokenChanged;
        timer = clock.CreateTimer(_ => RefreshIfDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The normalized ElastiCache user ID to use as the ACL username.</summary>
    public string UserId => provider.UserId;

    /// <summary>Returns the normalized username and a valid token for a cache client.</summary>
    public async Task<(string UserId, string Token)> GetCredentialsAsync() =>
        (UserId, await GetTokenAsync().ConfigureAwait(false));

    /// <summary>Returns a valid cached token or waits for a fresh one.</summary>
    public Task<string> GetTokenAsync()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (cached is { } current && clock.GetUtcNow() < current.ExpiresAt)
            {
                RefreshIfDueLocked();
                return Task.FromResult(current.Token);
            }

            return StartRefreshLocked();
        }
    }

    /// <summary>Invalidates the cached token and waits for a new one, sharing any active refresh.</summary>
    public Task<string> RefreshTokenAsync()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cached = null;
            return StartRefreshLocked();
        }
    }

    /// <summary>Stops background refreshes and completes pending callers with an exception.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            cached = null;
            timer.Dispose();
            // Cancellation can resume the refresh and clear pending.
            var refresh = pending;
            if (refresh is not null)
            {
                refresh.TrySetException(new ObjectDisposedException(nameof(ElastiCacheIamAuthTokenManager)));
                _ = refresh.Task.Exception;
            }

            stopping.Cancel();
            if (refresh is null)
            {
                stopping.Dispose();
            }
        }
    }

    private void RefreshIfDue()
    {
        lock (gate)
        {
            if (!disposed)
            {
                RefreshIfDueLocked();
                // A queued callback can belong to a previous timer schedule, or the clock can move back.
                ArmTimerLocked();
            }
        }
    }

    private void RefreshIfDueLocked()
    {
        if (nextRefresh is { } due && clock.GetUtcNow() >= due)
        {
            _ = StartRefreshLocked();
        }
    }

    private Task<string> StartRefreshLocked()
    {
        if (pending is { } active)
        {
            return active.Task;
        }

        nextRefresh = null;
        ArmTimerLocked();
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = completion;
        _ = Task.Run(() => RefreshAsync(completion, stopping.Token));
        return completion.Task;
    }

    private async Task RefreshAsync(TaskCompletionSource<string> completion, CancellationToken cancellationToken)
    {
        (string Token, DateTimeOffset IssuedAt)? signed = null;
        Exception? lastError = null;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                signed = await provider.SignTokenAsync().ConfigureAwait(false);
                break;
            }
            catch (Exception error)
            {
                lastError = error;
                if (cancellationToken.IsCancellationRequested || attempt == MaxAttempts - 1)
                {
                    break;
                }
            }

            try
            {
                var backoff = Math.Min(100 * (1 << attempt), 5000) * (0.8 + 0.4 * Random.Shared.NextDouble());
                await Task.Delay(TimeSpan.FromMilliseconds(backoff), clock, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        lock (gate)
        {
            pending = null;
            if (disposed)
            {
                stopping.Dispose();
                return;
            }

            if (signed is { } result)
            {
                cached = new CachedToken(result.Token, result.IssuedAt + EffectiveLifetime);
                nextRefresh = result.IssuedAt + refreshAfter;
                ArmTimerLocked();
                completion.SetResult(result.Token);
            }
            else if (cached is { } previous && clock.GetUtcNow() < previous.ExpiresAt)
            {
                nextRefresh = clock.GetUtcNow() + RetryAfter;
                ArmTimerLocked();
                completion.SetResult(previous.Token);
            }
            else
            {
                completion.SetException(cached is null ? lastError! : new TokenRefreshException(
                    "Could not refresh the ElastiCache IAM authentication token before the previous token expired.", lastError!));
                // Observe background failures even when no caller joined the refresh.
                _ = completion.Task.Exception;
            }
        }

        if (signed is { } installed)
        {
            try
            {
                onTokenChanged?.Invoke(installed.Token);
            }
            catch (Exception)
            {
                // A callback failure does not invalidate the token.
            }
        }
    }

    private void ArmTimerLocked()
    {
        var delay = Timeout.InfiniteTimeSpan;
        if (nextRefresh is { } due)
        {
            // Timer resolution is milliseconds. Rounding up avoids rearming at zero just before the deadline.
            delay = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling((due - clock.GetUtcNow()).TotalMilliseconds)));
        }

        timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private sealed record CachedToken(string Token, DateTimeOffset ExpiresAt);
}
