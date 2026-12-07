# Changelog

All notable changes to the .NET package are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the package uses
[Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added

- `ElastiCacheIamAuthTokenProvider` generates 15-minute IAM authentication tokens
  for serverless caches and node-based replication groups.
- `ElastiCacheIamAuthTokenManager` caches tokens, refreshes them in the background,
  and supports on-demand replacement after authentication failures.
- `ToolkitInputException`, `InvalidParameterException`, and
  `ConfigurationException` identify input and AWS configuration errors.
- `TokenRefreshException` reports when an expired cached token could not be replaced.
- Strong-named .NET 8 library with SourceLink symbols.
