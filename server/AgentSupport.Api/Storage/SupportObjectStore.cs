using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;

namespace AgentSupport.Api.Storage;

/// <summary>The bucket isn't configured, or didn't do what was asked: nothing that depended on it was written.</summary>
public sealed class SupportStorageException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>An S3 POST policy for one exact key.</summary>
public sealed record PostPolicy(string Url, IReadOnlyDictionary<string, string> Fields, DateTimeOffset ExpiresAt);

/// <summary>An object's bytes as read back: its length, SHA-256 (lowercase hex) and stored content type.</summary>
public sealed record ObjectDigest(long SizeBytes, string Sha256, string? ContentType);

/// <summary>One listed object.</summary>
public sealed record StoredObject(string Key, DateTimeOffset LastModified);

/// <summary>An object being read; disposing releases the connection.</summary>
public sealed record ObjectRead(Stream Content, string ContentType, long? Length) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

/// <summary>
/// Support's own bucket (<c>support-attachments</c>): the only bucket the service holds credentials for, and
/// held by nothing on the platform side. Keys never carry a file name or an identity.
/// </summary>
public interface ISupportObjectStore
{
    bool IsConfigured { get; }

    /// <summary>A POST policy bound to <paramref name="key"/>, exactly <paramref name="contentType"/>, 1..<paramref name="maxBytes"/> bytes.</summary>
    PostPolicy CreatePostPolicy(string key, string contentType, long maxBytes, TimeSpan ttl);

    /// <summary>A signed GET, downloaded as an attachment under <paramref name="fileName"/>.</summary>
    Task<(string Url, DateTimeOffset ExpiresAt)> PresignDownloadAsync(string key, string fileName, string contentType, TimeSpan ttl);

    /// <summary>A server-side copy. False when <paramref name="sourceKey"/> doesn't exist.</summary>
    Task<bool> CopyAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken);

    /// <summary>Reads the object through, hashing it. Null when it doesn't exist.</summary>
    Task<ObjectDigest?> DigestAsync(string key, CancellationToken cancellationToken);

    /// <summary>Stores <paramref name="content"/> (already in a seekable buffer) at <paramref name="key"/>.</summary>
    Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken);

    Task<ObjectRead?> OpenAsync(string key, CancellationToken cancellationToken);

    /// <summary>Deletes; a missing object is not an error.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>Objects under <paramref name="prefix"/> last modified before <paramref name="olderThan"/>, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<StoredObject>> ListOlderThanAsync(string prefix, DateTimeOffset olderThan, int limit, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="ISupportObjectStore"/> over an S3-compatible bucket (Tigris deployed, <c>.claude/tools/s3-mock</c> locally),
/// path-style, from <c>SUPPORT_ATTACHMENTS_*</c>. Unconfigured, every call throws <see cref="SupportStorageException"/>.
/// </summary>
/// <remarks>
/// The POST policy is signed here by hand (SigV4 over the policy document): Core's <c>BucketStorageBase</c> does the same,
/// and is out of this family's reach. A policy is a bearer credential for its key until it expires and the bucket
/// never learns an upload was used, so nothing durable lives at a policy's key: the seal copies it elsewhere.
/// </remarks>
public sealed class S3SupportObjectStore : ISupportObjectStore, IDisposable
{
    public const string BucketVariable = "SUPPORT_ATTACHMENTS_BUCKET";
    public const string EndpointVariable = "SUPPORT_ATTACHMENTS_ENDPOINT";
    public const string RegionVariable = "SUPPORT_ATTACHMENTS_REGION";
    public const string AccessKeyVariable = "SUPPORT_ATTACHMENTS_ACCESS_KEY_ID";
    public const string SecretKeyVariable = "SUPPORT_ATTACHMENTS_SECRET_ACCESS_KEY";

    private readonly AmazonS3Client? _client;
    private readonly string _bucket = "";
    private readonly string _endpoint = "";
    private readonly string _region = "";
    private readonly string _accessKey = "";
    private readonly string _secretKey = "";

    public S3SupportObjectStore(IConfiguration configuration)
    {
        var bucket = configuration[BucketVariable];
        var endpoint = configuration[EndpointVariable];
        var accessKey = configuration[AccessKeyVariable];
        var secretKey = configuration[SecretKeyVariable];
        if (string.IsNullOrWhiteSpace(bucket) || string.IsNullOrWhiteSpace(endpoint)
            || string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
            return;

        _bucket = bucket.Trim();
        _endpoint = endpoint.Trim().TrimEnd('/');
        _region = configuration[RegionVariable] is { Length: > 0 } region ? region.Trim() : "auto";
        _accessKey = accessKey.Trim();
        _secretKey = secretKey.Trim();
        _client = new AmazonS3Client(new BasicAWSCredentials(_accessKey, _secretKey), new AmazonS3Config
        {
            ServiceURL = _endpoint,
            ForcePathStyle = true,
            AuthenticationRegion = _region,
        });
    }

    public bool IsConfigured => _client is not null;

    public PostPolicy CreatePostPolicy(string key, string contentType, long maxBytes, TimeSpan ttl)
    {
        Ensure();
        var now = DateTime.UtcNow;
        var expiresAt = now.Add(ttl);
        var amzDate = now.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var credential = $"{_accessKey}/{dateStamp}/{_region}/s3/aws4_request";

        // Every form field but file / policy / signature must be a condition, or the bucket refuses the upload.
        var policyJson = JsonSerializer.Serialize(new
        {
            expiration = expiresAt.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            conditions = new object[]
            {
                new Dictionary<string, string> { ["bucket"] = _bucket },
                new object[] { "eq", "$key", key },
                new object[] { "eq", "$Content-Type", contentType },
                new object[] { "content-length-range", 1, maxBytes },
                new Dictionary<string, string> { ["x-amz-algorithm"] = "AWS4-HMAC-SHA256" },
                new Dictionary<string, string> { ["x-amz-credential"] = credential },
                new Dictionary<string, string> { ["x-amz-date"] = amzDate },
            },
        });
        var policy = Convert.ToBase64String(Encoding.UTF8.GetBytes(policyJson));

        var signingKey = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + _secretKey), dateStamp), _region), "s3"), "aws4_request");
        var signature = Convert.ToHexString(Hmac(signingKey, policy)).ToLowerInvariant();

        return new PostPolicy($"{_endpoint}/{_bucket}", new Dictionary<string, string>
        {
            ["key"] = key,
            ["Content-Type"] = contentType,
            ["x-amz-algorithm"] = "AWS4-HMAC-SHA256",
            ["x-amz-credential"] = credential,
            ["x-amz-date"] = amzDate,
            ["policy"] = policy,
            ["x-amz-signature"] = signature,
        }, new DateTimeOffset(expiresAt, TimeSpan.Zero));
    }

    public async Task<(string Url, DateTimeOffset ExpiresAt)> PresignDownloadAsync(string key, string fileName, string contentType, TimeSpan ttl)
    {
        var client = Ensure();
        var expires = DateTime.UtcNow.Add(ttl);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = expires,
            Protocol = _endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTP : Protocol.HTTPS,
        };
        // Always a download, never rendered inline; a type a browser would run (HTML, SVG, script) goes as bytes.
        request.ResponseHeaderOverrides.ContentDisposition = ContentDispositionFor(fileName);
        request.ResponseHeaderOverrides.ContentType = InlineSafe(contentType) ? contentType : "application/octet-stream";
        try
        {
            return (await client.GetPreSignedURLAsync(request), new DateTimeOffset(expires, TimeSpan.Zero));
        }
        catch (AmazonServiceException ex)
        {
            throw new SupportStorageException("The bucket refused to sign a download.", ex);
        }
    }

    public async Task<bool> CopyAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken)
    {
        var client = Ensure();
        try
        {
            await client.CopyObjectAsync(new CopyObjectRequest
            {
                SourceBucket = _bucket,
                SourceKey = sourceKey,
                DestinationBucket = _bucket,
                DestinationKey = destinationKey,
            }, cancellationToken);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (AmazonServiceException ex)
        {
            throw new SupportStorageException("The bucket refused a copy.", ex);
        }
    }

    public async Task<ObjectDigest?> DigestAsync(string key, CancellationToken cancellationToken)
    {
        await using var read = await OpenAsync(key, cancellationToken);
        if (read is null) return null;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long size = 0;
        int count;
        while ((count = await read.Content.ReadAsync(buffer, cancellationToken)) > 0)
        {
            sha.AppendData(buffer, 0, count);
            size += count;
        }
        return new ObjectDigest(size, Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), read.ContentType);
    }

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
    {
        var client = Ensure();
        try
        {
            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = _bucket,
                Key = key,
                InputStream = content,
                ContentType = contentType,
                AutoCloseStream = false,
            }, cancellationToken);
        }
        catch (AmazonServiceException ex)
        {
            throw new SupportStorageException("The bucket refused a write.", ex);
        }
    }

    public async Task<ObjectRead?> OpenAsync(string key, CancellationToken cancellationToken)
    {
        var client = Ensure();
        try
        {
            var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = key }, cancellationToken);
            return new ObjectRead(response.ResponseStream, response.Headers.ContentType ?? "application/octet-stream", response.ContentLength);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (AmazonServiceException ex)
        {
            throw new SupportStorageException("The bucket refused a read.", ex);
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        var client = Ensure();
        try
        {
            await client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key }, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Already gone.
        }
        catch (AmazonServiceException ex)
        {
            throw new SupportStorageException("The bucket refused a delete.", ex);
        }
    }

    public async Task<IReadOnlyList<StoredObject>> ListOlderThanAsync(string prefix, DateTimeOffset olderThan, int limit, CancellationToken cancellationToken)
    {
        var client = Ensure();
        var found = new List<StoredObject>();
        string? token = null;
        try
        {
            do
            {
                var page = await client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = _bucket,
                    Prefix = prefix,
                    ContinuationToken = token,
                    MaxKeys = 1000,
                }, cancellationToken);
                foreach (var o in page.S3Objects ?? [])
                {
                    var modified = o.LastModified is { } at ? new DateTimeOffset(at.ToUniversalTime(), TimeSpan.Zero) : DateTimeOffset.MinValue;
                    if (modified < olderThan) found.Add(new StoredObject(o.Key, modified));
                    if (found.Count >= limit) return found;
                }
                token = page.IsTruncated == true ? page.NextContinuationToken : null;
            } while (token is not null);
        }
        catch (AmazonServiceException ex)
        {
            throw new SupportStorageException("The bucket refused a listing.", ex);
        }
        return found;
    }

    public void Dispose() => _client?.Dispose();

    /// <summary>Types a browser shows without running anything; everything else downloads as bytes.</summary>
    public static bool InlineSafe(string contentType) => contentType is "image/png" or "image/jpeg" or "image/gif" or "image/webp"
        or "application/pdf" or "text/plain" or "text/csv" or "application/json" or "application/zip" or "video/mp4";

    /// <summary><c>attachment</c> with an ASCII fallback and the RFC 5987 UTF-8 name.</summary>
    public static string ContentDispositionFor(string fileName)
    {
        var ascii = new string(fileName.Select(c => c is >= ' ' and < (char)127 and not '"' and not '\\' ? c : '_').ToArray());
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }

    private AmazonS3Client Ensure() =>
        _client ?? throw new SupportStorageException(
            $"Support's bucket isn't configured ({BucketVariable}, {EndpointVariable}, {AccessKeyVariable}, {SecretKeyVariable}).");

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
}
