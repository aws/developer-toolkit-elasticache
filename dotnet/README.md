# Developer Toolkit for ElastiCache for .NET

Generate IAM authentication tokens for Amazon ElastiCache for Valkey and Redis OSS on .NET 8 or later. The library works with any client that accepts an ACL username and password.

## Generate a token

Reference the library with `dotnet add reference /path/to/developer-toolkit-elasticache/dotnet/src/AWS.DeveloperToolkit.ElastiCache/AWS.DeveloperToolkit.ElastiCache.csproj`.

```csharp
using AWS.DeveloperToolkit.ElastiCache;

var auth = new ElastiCacheIamAuthTokenProvider(new IamAuthTokenOptions
{
    ServerlessCacheName = "my-cache",
    UserId = "iam-user",
    Region = "us-east-1",
});

string username = auth.UserId;
string password = await auth.GetTokenAsync();
```

Set `ServerlessCacheName` for a serverless cache or `ReplicationGroupId` for a node-based replication group. Supply the resource identifier for signing and configure your client with the cache's connection endpoint and TLS. The provider normalizes the identifier and username to lowercase and signs a fresh token with a 15-minute lifetime each time you call `GetTokenAsync()`.

The signing region resolves from `Region`, `AWS_REGION`, `AWS_DEFAULT_REGION`, and then the AWS SDK region chain. The AWS SDK for .NET default credentials chain resolves credentials at signing time. You can supply your own `AWSCredentials` provider in the constructor. For credentials that use IAM Identity Center or STS, include the corresponding AWS SDK credential support packages in the calling application. [AWS SDK credential resolution](https://docs.aws.amazon.com/sdk-for-net/v4/developer-guide/creds-assign.html)

The IAM principal needs `elasticache:Connect` permission for the cache and ElastiCache user. [ElastiCache IAM authentication prerequisites](https://docs.aws.amazon.com/AmazonElastiCache/latest/dg/auth-iam.html)

## Cache and refresh tokens

Keep one manager for each cache and user pair. Have the client's credential callback call `GetCredentialsAsync()` when it opens a connection.

```csharp
using var auth = new ElastiCacheIamAuthTokenManager(new IamAuthTokenOptions
{
    ReplicationGroupId = "my-group",
    UserId = "iam-user",
    Region = "us-east-1",
});

var (username, password) = await auth.GetCredentialsAsync();
```

For a client configured with a password at startup, populate its username and password from the tuple. For example, with StackExchange.Redis installed in your application:

```csharp
var configuration = new StackExchange.Redis.ConfigurationOptions
{
    EndPoints = { "my-group.example.cache.amazonaws.com:6379" },
    Ssl = true,
    User = username,
    Password = password,
};
using var connection = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(configuration);
```

This example supplies credentials at startup. If the client reuses its original password for future connections, recreate its connection with a current token when needed, or wire the manager into a client credential callback. Background refresh updates the manager's cached token. Existing connections follow the client's connection and reauthentication lifecycle.

The manager begins signing on the first request. It refreshes after five minutes by default, serves a cached token while it is usable, and shares one active refresh across concurrent requests. A 20-second margin keeps it from returning a cached token near expiry. After an authentication rejection, call `RefreshTokenAsync()` to invalidate the cached password and obtain a replacement before reconnecting. Dispose the manager when the application no longer needs it.

Catch `ToolkitInputException` to handle validation and AWS configuration errors together. Its subclasses are `InvalidParameterException` and `ConfigurationException`.

## Build and test

The library uses the public SigV4 presigner in `AWSSDK.Core` 4.0.102.11 or later, along with the SDK's credential and region resolution. CI runs the tests against the minimum and latest stable v4 releases on Linux, Windows, and macOS.

The checked-in `.snk` provides a stable assembly identity for strong-named consumers.

Run from the repository root with the .NET 8 SDK or later and the .NET 8 runtime. The test project includes an executable xUnit runner.

```bash
dotnet format dotnet/AWS.DeveloperToolkit.ElastiCache.sln --verify-no-changes
dotnet run --project dotnet/tests/AWS.DeveloperToolkit.ElastiCache.Tests --configuration Release
dotnet pack dotnet/src/AWS.DeveloperToolkit.ElastiCache --configuration Release
```
