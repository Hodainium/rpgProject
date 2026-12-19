using System.Net;
using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Rpg.Hosting.Lake;

/// <summary>One name in the store's listing.</summary>
public sealed record LakeListing(string Name, DateTimeOffset LastModified);

/// <summary>The lake's bucket, read only: what the reader and the check need of an S3 store.</summary>
public interface ILakeStore
{
    /// <summary>The bucket's top directories, without their slash (<c>facts</c>, <c>facts-2</c>, <c>lake</c>).</summary>
    Task<IReadOnlyList<string>> DirectoriesAsync(CancellationToken ct);

    Task<IReadOnlyList<LakeListing>> ListAsync(string prefix, CancellationToken ct);

    /// <summary>The object's bytes as stored; null when there is none of that name.</summary>
    Task<byte[]?> GetAsync(string name, CancellationToken ct);
}

/// <summary>Spec data-lake DL3: the store through the S3 API only, so a cloud's S3 or Ceph is a change of <see cref="LakeOptions"/>.</summary>
public sealed class S3LakeStore(LakeOptions options) : ILakeStore, IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly AmazonS3Client _client = new(new BasicAWSCredentials(options.AccessKey, options.SecretKey), new AmazonS3Config
    {
        ServiceURL = options.ServiceUrl,
        AuthenticationRegion = options.Region,
        ForcePathStyle = true,
        Timeout = RequestTimeout,   // a store that hangs (spec F2) is an answer within a minute, not the SDK's long default
        MaxErrorRetry = 1,
        // The SDK's newer default checksums are an AWS extension; other stores need not know them.
        RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
    });

    public async Task<IReadOnlyList<string>> DirectoriesAsync(CancellationToken ct)
    {
        var found = new List<string>();
        await foreach (var page in PagesAsync(new ListObjectsV2Request { BucketName = options.Bucket, Delimiter = "/" }, ct))
        {
            found.AddRange((page.CommonPrefixes ?? []).Select(p => p.TrimEnd('/')));
        }

        return found;
    }

    public async Task<IReadOnlyList<LakeListing>> ListAsync(string prefix, CancellationToken ct)
    {
        var found = new List<LakeListing>();
        await foreach (var page in PagesAsync(new ListObjectsV2Request { BucketName = options.Bucket, Prefix = prefix }, ct))
        {
            found.AddRange((page.S3Objects ?? []).Select(o => new LakeListing(o.Key,
                new DateTimeOffset((o.LastModified ?? DateTime.UnixEpoch).ToUniversalTime()))));
        }

        return found;
    }

    public async Task<byte[]?> GetAsync(string name, CancellationToken ct)
    {
        // The client's timeout ends with the response's headers; this one covers the body as well.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(4 * RequestTimeout);
        try
        {
            using var response = await _client.GetObjectAsync(options.Bucket, name, limit.Token);
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer, limit.Token);
            return buffer.ToArray();
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound && e.ErrorCode != "NoSuchBucket")
        {
            return null;
        }
    }

    public void Dispose() => _client.Dispose();

    private async IAsyncEnumerable<ListObjectsV2Response> PagesAsync(ListObjectsV2Request request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ListObjectsV2Response page;
        do
        {
            page = await _client.ListObjectsV2Async(request, ct);
            yield return page;
            request.ContinuationToken = page.NextContinuationToken;
        }
        while (page.IsTruncated == true);
    }
}
