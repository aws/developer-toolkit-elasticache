// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Auth;

/// <summary>Required AWS configuration, such as credentials or a region, could not be resolved.</summary>
public sealed class ConfigurationException : Exception
{
    /// <summary>Creates a configuration error with the given message.</summary>
    public ConfigurationException(string message) : base(message) { }

    /// <summary>Creates a configuration error with the given message and underlying cause.</summary>
    public ConfigurationException(string message, Exception? innerException) : base(message, innerException) { }
}

/// <summary>A cached token expired before a replacement could be generated.</summary>
public sealed class TokenRefreshException(string message, Exception innerException) : Exception(message, innerException);
