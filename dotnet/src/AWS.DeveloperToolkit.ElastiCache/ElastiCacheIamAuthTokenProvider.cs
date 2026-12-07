// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.Credentials;

namespace AWS.DeveloperToolkit.ElastiCache;

/// <summary>Generates fresh SigV4 authentication tokens for an ElastiCache user.</summary>
public sealed class ElastiCacheIamAuthTokenProvider
{
    internal const int TokenLifetimeSeconds = 900;
    private const string SigningAlgorithm = "AWS4-HMAC-SHA256";
    private const string SigningService = "elasticache";
    private const string SigningTerminator = "aws4_request";
    private const string EmptyPayloadHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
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
        if (options is null)
        {
            throw new InvalidParameterException("Specify token options.", nameof(options));
        }

        serverless = !string.IsNullOrEmpty(options.ServerlessCacheName);
        if (serverless == !string.IsNullOrEmpty(options.ReplicationGroupId))
        {
            throw new InvalidParameterException("Specify exactly one of ServerlessCacheName and ReplicationGroupId.", nameof(options));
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

        var issuedAt = timeProvider.GetUtcNow();
        return (Presign(resolved, issuedAt.UtcDateTime), issuedAt);
    }

    private string Presign(ImmutableCredentials credentials, DateTime utcTime)
    {
        var date = utcTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var timestamp = utcTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var scope = $"{date}/{region}/{SigningService}/{SigningTerminator}";

        // The fixed query parameter names are already URI-safe, so sort them directly.
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["Action"] = "connect",
            ["User"] = UserId,
            ["X-Amz-Algorithm"] = SigningAlgorithm,
            ["X-Amz-Credential"] = $"{credentials.AccessKey}/{scope}",
            ["X-Amz-Date"] = timestamp,
            ["X-Amz-Expires"] = TokenLifetimeSeconds.ToString(CultureInfo.InvariantCulture),
            ["X-Amz-SignedHeaders"] = "host",
        };
        if (serverless)
        {
            parameters.Add("ResourceType", "ServerlessCache");
        }

        if (credentials.UseToken)
        {
            parameters.Add("X-Amz-Security-Token", credentials.Token);
        }

        var query = string.Join("&", parameters.Select(parameter =>
            $"{parameter.Key}={Uri.EscapeDataString(parameter.Value)}"));
        // ElastiCache expects the resource identifier as the signing host.
        var canonicalRequest = $"GET\n/\n{query}\nhost:{cacheName}\n\nhost\n{EmptyPayloadHash}";
        var requestHash = ToLowerHex(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)));
        var stringToSign = $"{SigningAlgorithm}\n{timestamp}\n{scope}\n{requestHash}";

        var dateKey = Sign(Encoding.UTF8.GetBytes($"AWS4{credentials.SecretKey}"), date);
        var regionKey = Sign(dateKey, region);
        var serviceKey = Sign(regionKey, SigningService);
        var signingKey = Sign(serviceKey, SigningTerminator);
        var signature = ToLowerHex(Sign(signingKey, stringToSign));
        return $"{cacheName}/?{query}&X-Amz-Signature={signature}";
    }

    private static byte[] Sign(byte[] key, string value) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));

    private static string ToLowerHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static string Normalize(string? value, Regex pattern, string parameterName)
    {
        var normalized = value?.ToLowerInvariant();
        if (normalized is null || !pattern.IsMatch(normalized))
        {
            throw new InvalidParameterException($"The value must match {pattern}.", parameterName);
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
}
