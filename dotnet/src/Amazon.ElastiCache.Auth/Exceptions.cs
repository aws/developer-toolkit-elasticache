// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Auth;

/// <summary>Required AWS configuration, such as credentials or a region, could not be resolved.</summary>
public sealed class ConfigurationException(string message) : Exception(message);

/// <summary>A cached token expired before a replacement could be generated.</summary>
public sealed class TokenRefreshException(string message, Exception innerException) : Exception(message, innerException);
