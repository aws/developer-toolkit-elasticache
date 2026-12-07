// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace AWS.DeveloperToolkit.ElastiCache;

/// <summary>Settings for ElastiCache IAM token generation.</summary>
public sealed record IamAuthTokenOptions
{
    /// <summary>The IAM-enabled ElastiCache user ID.</summary>
    public required string UserId { get; init; }

    /// <summary>The AWS region. If omitted, the library resolves it from AWS configuration.</summary>
    public string? Region { get; init; }

    /// <summary>The name of a serverless cache. Specify exactly one cache identifier.</summary>
    public string? ServerlessCacheName { get; init; }

    /// <summary>The ID of a node-based replication group. Specify exactly one cache identifier.</summary>
    public string? ReplicationGroupId { get; init; }
}
