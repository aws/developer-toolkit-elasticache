// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace AWS.DeveloperToolkit.ElastiCache;

/// <summary>Base exception for invalid toolkit inputs and missing AWS configuration.</summary>
public abstract class ToolkitInputException : Exception
{
    /// <summary>Creates an input error with the given message and optional cause.</summary>
    protected ToolkitInputException(string message, Exception? innerException = null) : base(message, innerException) { }
}

/// <summary>An argument does not meet the toolkit's requirements.</summary>
public sealed class InvalidParameterException : ToolkitInputException
{
    /// <summary>Creates a validation error for the named parameter.</summary>
    public InvalidParameterException(string message, string paramName)
        : base($"{message} (Parameter '{paramName}')")
    {
        ParamName = paramName;
    }

    /// <summary>The parameter that failed validation.</summary>
    public string ParamName { get; }
}

/// <summary>Required AWS configuration, such as credentials or a region, could not be resolved.</summary>
public sealed class ConfigurationException : ToolkitInputException
{
    /// <summary>Creates a configuration error with the given message.</summary>
    public ConfigurationException(string message) : base(message) { }

    /// <summary>Creates a configuration error with the given message and underlying cause.</summary>
    public ConfigurationException(string message, Exception? innerException) : base(message, innerException) { }
}

/// <summary>A cached token expired before a replacement could be generated.</summary>
public sealed class TokenRefreshException(string message, Exception innerException) : Exception(message, innerException);
