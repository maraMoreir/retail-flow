using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using RetailFlow.Fiscal.Archive;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Fiscal.Host;

public sealed class ObjectStorageOptions
{
    public const string SectionName = "ObjectStorage";

    public Uri ServiceUrl { get; init; } = new("http://localhost:8333");

    public string Bucket { get; init; } = "fiscal-xml";

    public string AccessKey { get; init; } = "dev";

    public string SecretKey { get; init; } = "dev";
}

/// <summary>
/// <see cref="IXmlArchive"/> on any S3-compatible store (SeaweedFS in dev). Write-once
/// is checked by content hash before writing; in production the bucket also carries
/// object lock in compliance mode for the retention period, so not even an operator
/// with credentials can delete a document early.
/// </summary>
public sealed class S3XmlArchive(IAmazonS3 s3, ObjectStorageOptions options) : IXmlArchive
{
    private const string HashMetadata = "x-amz-meta-sha256";

    public Task<string> StoreAsync(TenantId tenant, AccessKey key, DateTimeOffset issuedAt, string xml, CancellationToken cancellationToken = default) =>
        StoreAtAsync(ArchivePath.For(tenant, key, issuedAt), xml, cancellationToken);

    public async Task<string> StoreAtAsync(string path, string xml, CancellationToken cancellationToken = default)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(xml)));

        var existing = await HashOfAsync(path, cancellationToken);
        if (existing is not null)
        {
            return existing == hash ? path : throw new ArchiveConflictException(path);
        }

        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = options.Bucket,
            Key = path,
            ContentBody = xml,
            ContentType = "application/xml",
            Metadata = { [HashMetadata] = hash },

            // Plain body, not aws-chunked: not every S3-compatible store decodes the chunked
            // SigV4 framing, and one that does not would store the framing as the document.
            UseChunkEncoding = false,
        }, cancellationToken);
        return path;
    }

    public async Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await s3.GetObjectAsync(options.Bucket, path, cancellationToken);
            using var reader = new StreamReader(response.ResponseStream);
            return await reader.ReadToEndAsync(cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<string?> HashOfAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var head = await s3.GetObjectMetadataAsync(options.Bucket, path, cancellationToken);
            return head.Metadata[HashMetadata] ?? string.Empty;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
