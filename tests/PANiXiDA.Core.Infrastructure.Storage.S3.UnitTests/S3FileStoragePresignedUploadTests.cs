using System.Net;
using Amazon;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Microsoft.Extensions.Options;
using NSubstitute;
using PANiXiDA.Core.Application.Storage.Constants;
using PANiXiDA.Core.Infrastructure.Storage.S3.Configuration;

namespace PANiXiDA.Core.Infrastructure.Storage.S3.UnitTests;

public sealed class S3FileStoragePresignedUploadTests
{
    private readonly IAmazonS3 _client = Substitute.For<IAmazonS3>();
    private readonly ITransferUtility _transfer = Substitute.For<ITransferUtility>();

    [Theory(DisplayName = "Signed upload metadata is bound to the SDK request and returned as required headers")]
    [InlineData("", 0)]
    [InlineData("development", 4_294_967_296L)]
    public async Task GetPresignedUploadUrlAsync_Should_BindMetadata_When_MetadataIsProvided(string prefix, long size)
    {
        var storage = CreateStorage(prefix);
        var metadata = new Dictionary<string, string>
        {
            [FileMetadataNames.OperationAttemptId] = "attempt-1",
            ["Display-Name"] = "report + / % =",
            ["empty"] = ""
        };
        GetPreSignedUrlRequest? captured = null;
        _client.GetPreSignedURLAsync(Arg.Do<GetPreSignedUrlRequest>(request => captured = request))
            .Returns("https://signed.example/upload");
        var before = DateTimeOffset.UtcNow;

        var result = await storage.GetPresignedUploadUrlAsync(
            "folder/file.txt", "text/plain", size, metadata, TestContext.Current.CancellationToken);

        captured.ShouldNotBeNull();
        captured.BucketName.ShouldBe("files");
        captured.Key.ShouldBe(prefix.Length == 0 ? "folder/file.txt" : prefix + "/folder/file.txt");
        captured.Verb.ShouldBe(HttpVerb.PUT);
        captured.ContentType.ShouldBe("text/plain");
        captured.Headers.ContentLength.ShouldBe(size);
        captured.Metadata.Count.ShouldBe(3);
        captured.Metadata[FileMetadataNames.OperationAttemptId].ShouldBe("attempt-1");
        captured.Metadata["Display-Name"].ShouldBe("report + / % =");
        captured.Metadata["empty"].ShouldBe("");
        result.Url.ShouldBe("https://signed.example/upload");
        captured.Expires.ShouldBe(result.ExpiresAt.UtcDateTime);
        result.ExpiresAt.ShouldBeInRange(before.AddMinutes(15), DateTimeOffset.UtcNow.AddMinutes(15));
        result.RequiredHeaders.Count.ShouldBe(4);
        result.RequiredHeaders["Content-Type"].ShouldBe("text/plain");
        result.RequiredHeaders["x-amz-meta-operation-attempt-id"].ShouldBe("attempt-1");
        result.RequiredHeaders["X-AMZ-META-DISPLAY-NAME"].ShouldBe("report + / % =");
        result.RequiredHeaders["x-amz-meta-empty"].ShouldBe("");
        metadata[FileMetadataNames.OperationAttemptId] = "changed-after-signing";
        result.RequiredHeaders["x-amz-meta-operation-attempt-id"].ShouldBe("attempt-1");
        await _client.DidNotReceive().GetObjectMetadataAsync(
            Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory(DisplayName = "Signed uploads reject absent or ambiguous metadata before signing")]
    [InlineData("null")]
    [InlineData("empty-name")]
    [InlineData("whitespace-name")]
    [InlineData("null-value")]
    [InlineData("prefixed-name")]
    [InlineData("duplicate-name")]
    public async Task GetPresignedUploadUrlAsync_Should_RejectMetadata_When_MetadataIsInvalid(string condition)
    {
        var storage = CreateStorage();
        IReadOnlyDictionary<string, string>? metadata = condition switch
        {
            "null" => null,
            "empty-name" => new Dictionary<string, string> { [""] = "value" },
            "whitespace-name" => new Dictionary<string, string> { [" "] = "value" },
            "null-value" => new Dictionary<string, string> { ["id"] = null! },
            "prefixed-name" => new Dictionary<string, string> { ["X-Amz-Meta-id"] = "value" },
            _ => new Dictionary<string, string> { ["id"] = "first", ["ID"] = "second" }
        };

        await Should.ThrowAsync<ArgumentException>(() => storage.GetPresignedUploadUrlAsync(
            "file", "text/plain", 0, metadata!, TestContext.Current.CancellationToken));

        await _client.DidNotReceive().GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>());
    }

    [Theory(DisplayName = "Signed uploads reject malformed metadata header names and values")]
    [InlineData("bad name", "value")]
    [InlineData("id", "first\r\nInjected: value")]
    public async Task GetPresignedUploadUrlAsync_Should_RejectInjection_When_MetadataContainsInvalidHeaders(
        string name, string value)
    {
        var storage = CreateStorage();
        var metadata = new Dictionary<string, string> { [name] = value };

        await Should.ThrowAsync<FormatException>(() => storage.GetPresignedUploadUrlAsync(
            "file", "text/plain", 0, metadata, TestContext.Current.CancellationToken));

        await _client.DidNotReceive().GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>());
    }

    [Fact(DisplayName = "Signed upload failures preserve the storage exception")]
    public async Task GetPresignedUploadUrlAsync_Should_PropagateFailure_When_SigningFails()
    {
        var storage = CreateStorage();
        var failure = new AmazonS3Exception("Access denied") { StatusCode = HttpStatusCode.Forbidden };
        _client.GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>())
            .Returns(Task.FromException<string>(failure));

        var thrown = await Should.ThrowAsync<AmazonS3Exception>(() => storage.GetPresignedUploadUrlAsync(
            "file", "text/plain", 0,
            new Dictionary<string, string> { [FileMetadataNames.OperationAttemptId] = "attempt-1" },
            TestContext.Current.CancellationToken));

        thrown.ShouldBeSameAs(failure);
    }

    private S3FileStorage CreateStorage(string prefix = "development")
    {
        _client.Config.Returns(new AmazonS3Config { RegionEndpoint = RegionEndpoint.USEast1 });
        _transfer.S3Client.Returns(_client);
        return new S3FileStorage(_transfer, Options.Create(new S3StorageOptions
        {
            BucketName = "files",
            KeyPrefix = prefix
        }));
    }
}
