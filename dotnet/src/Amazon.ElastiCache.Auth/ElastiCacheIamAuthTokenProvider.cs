// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.Runtime.Credentials;
using Amazon.Runtime.Internal;
using Amazon.Runtime.Internal.Auth;
using Amazon.Runtime.Internal.Util;

namespace Amazon.ElastiCache.Auth;

/// <summary>Generates fresh SigV4 authentication tokens for an ElastiCache user.</summary>
public sealed class ElastiCacheIamAuthTokenProvider
{
    internal const int TokenLifetimeSeconds = 900;
    private const string SigningService = "elasticache";
    private const string NoRegionMessage = "No AWS region found. Specify a region or configure one through AWS_REGION, AWS_DEFAULT_REGION, or the AWS SDK region chain.";
    private const string NoCredentialsMessage = "No AWS credentials found. Configure credentials through the AWS SDK credential chain or supply an AWSCredentials provider.";
    private const string CredentialResolutionFailedMessage = "Could not resolve AWS credentials. Check the AWS SDK credential chain or the supplied AWSCredentials provider.";
    private static readonly Regex CacheNamePattern = new(@"\A[a-z][a-z0-9]*(?:-[a-z0-9]+)*\z");
    private static readonly Regex UserIdPattern = new(@"\A(?:default\.)?[a-z][a-z0-9-]*\z");

    private readonly string cacheName;
    private readonly bool serverless;
    private readonly string region;
    private readonly AWSCredentials? credentials;
    private readonly TimeProvider timeProvider;

    /// <summary>Validates the target and resolves the signing region.</summary>
    /// <param name="options">The cache identifier, ElastiCache user ID, and optional signing region.</param>
    /// <param name="credentials">An optional AWS credentials provider. Defaults to the AWS SDK chain.</param>
    /// <param name="timeProvider">An optional clock. Defaults to the system clock.</param>
    public ElastiCacheIamAuthTokenProvider(
        IamAuthTokenOptions options, AWSCredentials? credentials = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        serverless = !string.IsNullOrEmpty(options.ServerlessCacheName);
        if (serverless == !string.IsNullOrEmpty(options.ReplicationGroupId))
        {
            throw new ArgumentException("Specify exactly one of ServerlessCacheName and ReplicationGroupId.", nameof(options));
        }

        cacheName = serverless
            ? Normalize(options.ServerlessCacheName, CacheNamePattern, nameof(options.ServerlessCacheName))
            : Normalize(options.ReplicationGroupId, CacheNamePattern, nameof(options.ReplicationGroupId));
        UserId = Normalize(options.UserId, UserIdPattern, nameof(options.UserId));
        region = ResolveRegion(options.Region);
        this.credentials = credentials;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The normalized ElastiCache user ID to use as the ACL username.</summary>
    public string UserId { get; }

    /// <summary>Resolves AWS credentials and generates a fresh token to use as the cache password.</summary>
    public async Task<string> GetTokenAsync() =>
        (await SignTokenAsync().ConfigureAwait(false)).Token;

    internal async Task<(string Token, DateTimeOffset IssuedAt)> SignTokenAsync()
    {
        ImmutableCredentials resolved;
        try
        {
            var provider = credentials ?? await DefaultAWSCredentialsIdentityResolver.GetCredentialsAsync(null).ConfigureAwait(false);
            resolved = await provider.GetCredentialsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new ConfigurationException(CredentialResolutionFailedMessage, ex);
        }

        if (resolved is null || string.IsNullOrEmpty(resolved.AccessKey) || string.IsNullOrEmpty(resolved.SecretKey))
        {
            throw new ConfigurationException(NoCredentialsMessage);
        }

        // ElastiCache expects the resource identifier as the signing host.
        var request = new DefaultRequest(new ConnectRequest(), SigningService)
        {
            Endpoint = new Uri($"https://{cacheName}/"),
            ResourcePath = "/",
            HttpMethod = "GET",
            UseQueryString = true,
        };
        request.Parameters.Add("Action", "connect");
        request.Parameters.Add("User", UserId);
        request.Parameters.Add("X-Amz-Expires", TokenLifetimeSeconds.ToString(CultureInfo.InvariantCulture));
        if (serverless)
        {
            request.Parameters.Add("ResourceType", "ServerlessCache");
        }
        if (resolved.UseToken)
        {
            request.Parameters.Add("X-Amz-Security-Token", resolved.Token);
        }

        var issuedAt = timeProvider.GetUtcNow();
        var signature = AWS4PreSignedUrlSigner.SignRequest(
            request, null, new RequestMetrics(), resolved.AccessKey, resolved.SecretKey,
            SigningService, region, issuedAt.UtcDateTime);
        var query = string.Join("&", request.Parameters.Select(parameter =>
            $"{Uri.EscapeDataString(parameter.Key)}={Uri.EscapeDataString(parameter.Value)}"));
        return ($"{cacheName}/?{query}&{signature.ForQueryParameters}", issuedAt);
    }

    private static string Normalize(string? value, Regex pattern, string parameterName)
    {
        var normalized = value?.ToLowerInvariant();
        if (normalized is null || !pattern.IsMatch(normalized))
        {
            throw new ArgumentException($"The value must match {pattern}.", parameterName);
        }

        return normalized;
    }

    private static string ResolveRegion(string? explicitRegion)
    {
        string? resolved;
        try
        {
            string?[] candidates = [
                explicitRegion,
                Environment.GetEnvironmentVariable("AWS_REGION"),
                Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION"),
            ];
            resolved = candidates.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                ?? FallbackRegionFactory.GetRegionEndpoint()?.SystemName;
        }
        catch (Exception ex)
        {
            throw new ConfigurationException(NoRegionMessage, ex);
        }

        return resolved ?? throw new ConfigurationException(NoRegionMessage);
    }

    private sealed class ConnectRequest : AmazonWebServiceRequest;
}
