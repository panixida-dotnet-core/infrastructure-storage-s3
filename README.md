# PANiXiDA.Core.Infrastructure.Storage.S3

S3 implementation of `IFileStorage` from `PANiXiDA.Core.Application` for .NET 10.
Supports Amazon S3 and compatible providers, including custom endpoints.

## Status

[![CI](https://github.com/panixida-dotnet-core/infrastructure-storage-s3/actions/workflows/ci.yml/badge.svg)](https://github.com/panixida-dotnet-core/infrastructure-storage-s3/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/PANiXiDA.Core.Infrastructure.Storage.S3.svg)](https://www.nuget.org/packages/PANiXiDA.Core.Infrastructure.Storage.S3)
[![NuGet downloads](https://img.shields.io/nuget/dt/PANiXiDA.Core.Infrastructure.Storage.S3.svg)](https://www.nuget.org/packages/PANiXiDA.Core.Infrastructure.Storage.S3)
[![Target Framework](https://img.shields.io/badge/target-net10.0-512BD4)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/github/license/panixida-dotnet-core/infrastructure-storage-s3.svg)](LICENSE)

## Overview

This package connects the file storage contract in
[`PANiXiDA.Core.Application`](https://github.com/panixida-dotnet-core/application#file-storage)
to S3 through the AWS SDK. Register it in the application's composition root;
consumers continue to depend on `IFileStorage`.
Applications own file keys, metadata, authorization, and database coordination.

## Features

- Stream upload, download, and idempotent deletion.
- Stored content type, size, caller metadata, and version queries without downloading content.
- Metadata-bearing uploads with the exact uploaded version returned by S3.
- Streams and signed download URLs pinned to a specific version, plus lazy version enumeration.
- Multipart uploads and parallel ranged downloads through the AWS SDK TransferUtility.
- Presigned PUT and GET URLs with configurable expiration.
- Optional key prefix for separating environments in one bucket.
- Configuration binding, startup validation, and dependency injection.

## Quick Start

### Requirements

- .NET 10 SDK.
- An existing S3 bucket and credentials with access to the required operations.
- Docker for running integration tests.

### Installation

```bash
dotnet add package PANiXiDA.Core.Infrastructure.Storage.S3
```

### Minimal setup

Add the settings from [Configuration](#configuration), then register storage
with the host's service collection and configuration:

```csharp
using PANiXiDA.Core.Infrastructure.Storage.S3.DependencyInjection;

builder.Services.AddS3FileStorage(builder.Configuration);
```

## Usage

### Stream uploads and downloads

Consumers depend on the application contract:

```csharp
using PANiXiDA.Core.Application.Storage;

public sealed class FileContentService(IFileStorage storage)
{
    public Task UploadAsync(
        string key,
        Stream content,
        CancellationToken cancellationToken)
    {
        return storage.UploadAsync(key, content, "application/octet-stream", cancellationToken);
    }

    public async Task CopyToAsync(
        string key,
        Stream destination,
        CancellationToken cancellationToken)
    {
        await using var content = await storage.DownloadAsync(key, cancellationToken);
        await content.CopyToAsync(destination, cancellationToken);
    }
}
```

### Stored metadata

Call `IFileStorage.GetMetadataAsync(key, cancellationToken)` to read a stored object's
content type, size, caller metadata, and version identifier using an S3 HEAD request. It returns
`FileMetadata` with `ContentType`, a `long Size` in bytes, required `Metadata`, and optional `VersionId`,
or `null` when S3 responds with HTTP 404, regardless of its error code. Size includes
zero for empty objects. `VersionId` is passed through unchanged from S3 and is `null`
when the response omits it. Enable bucket versioning to identify replacement uploads.
The configured bucket and key prefix are applied in the same way as for uploads.
Metadata names omit the `x-amz-meta-` prefix and support case-insensitive lookup.
Objects without caller metadata return an empty dictionary. Stored values still require application validation.

Other storage failures propagate. The request honors cancellation and does not
download file content.

### Versioned content

Enable bucket versioning when replacements must remain independently readable.
The metadata overload of `UploadAsync` returns the `VersionId` from that upload's
S3 response, including multipart completion; it does not perform a subsequent HEAD
to guess which upload is current. The identifier remains `null` when S3 omits it.

```csharp
var uploaded = await storage.UploadAsync(
    key, content, "application/octet-stream",
    new Dictionary<string, string> { ["operation-id"] = operationId },
    cancellationToken);
var versionId = uploaded.VersionId
    ?? throw new InvalidOperationException("Storage did not report an uploaded version.");

var metadata = await storage.GetMetadataAsync(key, versionId, cancellationToken);
await using var versionContent = await storage.DownloadAsync(key, versionId, cancellationToken);
var download = await storage.GetPresignedDownloadUrlAsync(
    key, versionId, "file.bin", "application/octet-stream", cancellationToken);

await foreach (var version in storage.GetVersionsAsync(key, cancellationToken))
{
    // Inspect this exact version's metadata when identifying an earlier upload.
    var stored = await storage.GetMetadataAsync(key, version.VersionId, cancellationToken);
}
```

Pass metadata names without provider prefixes. Null names/values, duplicate names
ignoring case, prefixed names, and malformed HTTP headers are rejected before upload.
The adapter does not interpret metadata values.

Version identifiers are opaque, including S3's literal `"null"` identifier. Version
reads never fall back to current content: a missing version yields `null` for
metadata or `FileNotFoundException` for streams. Version-bound URLs remain pinned
after a newer upload. Ranged-download fallback also retains the requested version.

`GetVersionsAsync` follows both S3 pagination markers lazily and returns only content
versions of the exact prefixed key. It excludes deletion markers and similarly named
objects, includes historical content after deletion, and does not guarantee ordering.
Listings do not contain caller metadata; use version-specific HEAD requests to inspect it.
Version listing needs `s3:ListBucketVersions`; historical reads need `s3:GetObjectVersion`.

### Copying and deleting specific versions

`CopyAsync(sourceKey, sourceVersionId, destinationKey, contentType, size, metadata, cancellationToken)`
uses a server-side S3 CopyObject request for the exact source version and returns the destination version.
Both keys use the configured bucket and prefix. Source content remains intact; caller metadata is replaced.
The source and destination keys must differ. Supply the actual source version size in bytes.
Copies use CopyObject and support objects up to 5 GiB (5,368,709,120 bytes), inclusive.
A larger size throws ArgumentOutOfRangeException for `size` before any storage request.
Multipart copying is not currently supported.
No source HEAD request or download is needed. Size does not resize or truncate the source.

`DeleteAsync(key, versionId, cancellationToken)` permanently removes only that version without a delete marker.
Other versions remain available; deleting a current version can reveal an older version.
Copy and deletion failures propagate, and cancelled requests may already have completed at S3.
Required permissions include `s3:GetObjectVersion`, `s3:PutObject`, and `s3:DeleteObjectVersion`.

### Direct client transfers

For browser or other direct clients, authorize the operation and generate a
presigned URL through `IFileStorage`. The client uploads with HTTP PUT or downloads
with HTTP GET. After an upload, verify the stored content before marking the
application's file record ready. See [Storage behavior](#storage-behavior) for
header, expiration, and stream ownership requirements.

The metadata overload binds an operation marker to the signed PUT request:

```csharp
using PANiXiDA.Core.Application.Storage.Constants;

var upload = await storage.GetPresignedUploadUrlAsync(
    key: "personal/user-id/file-id",
    contentType: "image/png",
    size: 1024,
    metadata: new Dictionary<string, string>
    {
        [FileMetadataNames.OperationAttemptId] = operationAttemptId.ToString()
    },
    cancellationToken: cancellationToken);
```

Pass metadata names without the `x-amz-meta-` prefix. The adapter validates them
using the same rules as stream uploads, includes them in the signed request, and
returns the corresponding `x-amz-meta-*` headers in `RequiredHeaders`.
The client must send every returned header unchanged; missing or modified signed
metadata invalidates the signature. Read the stored marker through
`GetMetadataAsync` after upload to correlate the version with the application operation.
The existing overload remains available for uploads without caller metadata.

Signed URLs are reusable until expiration. Expiration limits when a request may
start; an upload already in progress can complete later. Applications must coordinate
their operation state and active version rather than treating expiration as proof
that every upload has stopped. Browser CORS rules must allow the required metadata headers.

## Configuration

Configure an existing bucket and the AWS SDK endpoint in `appsettings.json`:

```json
{
  "AWS": {
    "ServiceURL": "https://s3.example.com",
    "AuthenticationRegion": "us-east-1",
    "ForcePathStyle": true
  },
  "S3Storage": {
    "BucketName": "files",
    "KeyPrefix": "development",
    "MaxInMemoryDownloadParts": 4,
    "DownloadPartSizeBytes": 8388608,
    "PresignedUrlLifetime": "00:15:00"
  }
}
```

Provide credentials through `S3Storage__AccessKey` and `S3Storage__SecretKey`
environment variables or a secret configuration provider. Omit both to use the
standard AWS credential chain. For Amazon S3, use `AWS:Region` instead of a custom
`ServiceURL` and `AuthenticationRegion`.

`S3StorageOptions` binds to the required `S3Storage` section and is validated at startup:

| Setting | Default | Requirement |
| --- | --- | --- |
| `BucketName` | Empty | An existing bucket name is required. |
| `KeyPrefix` | Empty | Optional relative prefix without surrounding whitespace, leading or trailing slashes, backslashes, or dot segments. |
| `AccessKey` / `SecretKey` | Empty | Supply both or use the AWS credential chain. |
| `DownloadPartSizeBytes` | `8388608` (8 MiB) | Must be positive. |
| `MaxInMemoryDownloadParts` | `4` | Must be positive. |
| `PresignedUrlLifetime` | `00:15:00` | Greater than zero and at most seven days. |

The package does not create buckets or configure their access policies.
Browser clients also require a suitable bucket CORS policy.

## Project Structure

```text
.
├── src/
│   └── PANiXiDA.Core.Infrastructure.Storage.S3/
│       ├── Configuration/
│       ├── DependencyInjection/
│       └── S3FileStorage.cs
├── tests/
│   ├── PANiXiDA.Core.Infrastructure.Storage.S3.UnitTests/
│   └── PANiXiDA.Core.Infrastructure.Storage.S3.IntegrationTests/
├── .github/workflows/ci.yml
├── .editorconfig
├── .gitattributes
├── .gitignore
├── Directory.Build.props
├── Directory.Build.targets
├── Directory.Packages.props
├── global.json
├── version.json
├── icon.png
├── LICENSE
└── README.md
```

### Main repository files

- `src/` contains the adapter, options, and dependency injection registration.
- `tests/` contains unit tests and container-based S3 integration tests.
- `Directory.Build.props` defines shared build settings; `Directory.Build.targets`
  defines NuGet metadata and includes the README and icon in the package.
- `Directory.Packages.props` centralizes dependency versions.
- `global.json` selects the .NET SDK and Microsoft.Testing.Platform runner.
- `version.json` configures Nerdbank.GitVersioning and package version inputs.

## Development

### Native AOT

The library declares `IsAotCompatible` and enables AOT and trimming analyzers.
Configuration binding is generated at compile time with
`EnableConfigurationBindingGenerator`; options use setters for generated binding.
The adapter contains no explicit runtime reflection or dynamic code generation.
AWS SDK and dependency injection internals may use AOT-compatible reflection.

Consumers should also check AOT publication of their application and any
additional credential providers.

### Build

```bash
dotnet restore
dotnet build --configuration Release
```

### Format

```bash
dotnet format
```

### Test

```bash
dotnet test --configuration Release
```

Unit tests cover validation, SDK request mapping, error handling, cancellation,
and registration. Integration tests require Docker and start
[SeaweedFS](https://github.com/seaweedfs/seaweedfs) `4.48` through Testcontainers.
The test bucket has versioning enabled. Tests exercise real S3 requests, prefixes,
metadata, historical version reads and listing, presigned HTTP uploads and downloads,
and rejection of modified signed requests. Transfer tests verify single PUT below
the 16 MiB threshold, multipart requests at and above it, ranged downloads exceeding
the part buffer limit, and SHA-256 hashes for small and large files. Each test uses a unique
prefix; disposing the container removes its data. No external S3 credentials are needed.

### Pack

```bash
dotnet pack --configuration Release
```

### Continuous integration

Every pull request and push to `main` runs formatting, tests, coverage checks, and
mandatory SonarQube analysis. Publishing from `main` requires the SonarQube Quality Gate to pass.

### Full local validation

```bash
dotnet restore
dotnet format
dotnet build --configuration Release
dotnet test --configuration Release
dotnet pack --configuration Release
```

### Tooling and conventions

The repository uses .NET 10 with nullable reference types, implicit usings, and
central package management. Tests use Microsoft.Testing.Platform, xUnit v3,
Shouldly, NSubstitute, and Testcontainers. GitHub Actions runs CI and SonarQube;
Nerdbank.GitVersioning generates package versions.

## API Overview

| Entry point | Namespace | Purpose |
| --- | --- | --- |
| `AddS3FileStorage` | `PANiXiDA.Core.Infrastructure.Storage.S3.DependencyInjection` | Registers scoped `IFileStorage`, singleton AWS client and transfer utility, and validated options. |
| `S3StorageOptions` | `PANiXiDA.Core.Infrastructure.Storage.S3.Configuration` | Configures bucket, prefix, credentials, download buffering, and URL lifetime. |
| `IFileStorage` | `PANiXiDA.Core.Application.Storage` | Application contract for stream operations, metadata queries and presigned URLs, provided by Core.Application. |
| `FileMetadata` | `PANiXiDA.Core.Application.Storage.Models` | Stored content type, byte size, caller metadata, and optional version identifier. |
| `FileUploadResult` / `FileCopyResult` / `FileVersion` | `PANiXiDA.Core.Application.Storage.Models` | Uploaded/copied version identities and enumerated content version descriptors. |
| `PresignedUploadUrl` / `PresignedDownloadUrl` | `PANiXiDA.Core.Application.Storage.Models` | URL results provided by Core.Application. |

### Storage behavior

Keys are case-sensitive, relative paths generated and persisted by the application.
The adapter prepends `KeyPrefix`: `files/avatar.png` becomes
`development/files/avatar.png`. Empty keys, leading slashes, backslashes, and `.` or
`..` path segments are rejected. Prefixes are logical namespaces; access policies
must enforce any required isolation.

Uploads read from the stream's current position, leave it open, and replace existing
content at the same key. The caller disposes download streams and passes cancellation
tokens to subsequent reads. Downloading a missing object raises `FileNotFoundException`;
other storage failures propagate. Deleting an absent object succeeds. With bucket versioning
enabled, `DeleteAsync` creates a delete marker; historical versions and their version-bound
URLs remain available until those versions are removed by S3 lifecycle or explicit version deletion.
The basic `UploadAsync` overload and `DeleteAsync` validate arguments synchronously
before returning the SDK task.

Downloads use parallel HTTP Range requests. The product of `DownloadPartSizeBytes`
and `MaxInMemoryDownloadParts` estimates part buffering per active download:
32 MiB with defaults, plus SDK and HTTP overhead.
Account for simultaneous downloads when sizing these limits.
If opening a ranged download fails with HTTP 416, the adapter retries once
with a regular GET, supporting providers that reject ranged or part GETs for empty files.

`GetPresignedUploadUrlAsync` signs an HTTP PUT for the declared content type and size.
Send the returned `RequiredHeaders` and the exact content length. The HTTP client
normally sets content length from the upload body. `GetPresignedDownloadUrlAsync`
signs an HTTP GET with the suggested file name and response content type; no extra
request headers are needed. Use URLs unchanged. Credentials can expire or be revoked
before the configured URL expiration.
Expiration uses the AWS SDK's corrected clock for the resolved endpoint;
an application-registered `TimeProvider` does not affect signed URLs.

URL generation does not transfer content or check whether the object exists.

## Contributing

### General rules

Keep the public API small, preserve existing contracts, avoid unnecessary dependencies,
and update documentation when behavior changes. Breaking changes require review.

### Code style

Follow [`.editorconfig`](.editorconfig) and the repository conventions in
[`AGENTS.md`](AGENTS.md). Prefer explicit code and consistent naming.

### Tests

Cover meaningful behavior changes with success and failure cases; add regression
tests for bug fixes. Integration tests must use the disposable container rather
than require credentials for an external account.

### Validation before completion

Run [full local validation](#full-local-validation) with Docker running before
submitting a pull request.

## License

This project is licensed under the Apache-2.0 license.
See the [LICENSE](LICENSE) file for details.

## Maintainers / Contacts

Maintained by PANiXiDA. For questions or improvements, use
[GitHub Issues](https://github.com/panixida-dotnet-core/infrastructure-storage-s3/issues)
or [Pull Requests](https://github.com/panixida-dotnet-core/infrastructure-storage-s3/pulls).
