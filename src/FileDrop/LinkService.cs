using System.Security.Cryptography;

namespace FileDrop;

/// <summary>
/// Share links: short unguessable tokens that grant one file a download.
/// A link stops working when it is revoked, its expiry passes, or its download
/// cap is reached — whichever comes first. Download counting goes through the
/// metadata store so a restart never resets the count.
/// </summary>
public sealed class LinkService
{
    private readonly MetadataStore _meta;

    public LinkService(MetadataStore meta)
    {
        _meta = meta;
    }

    /// <exception cref="KeyNotFoundException">No stored file with this id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Non-positive expiry or cap.</exception>
    public ShareLink Create(string fileId, int? expiresInSeconds, int? maxDownloads)
    {
        if (_meta.FindFile(fileId) is null)
            throw new KeyNotFoundException($"No stored file '{fileId}'.");
        if (expiresInSeconds is <= 0)
            throw new ArgumentOutOfRangeException(nameof(expiresInSeconds), "Expiry must be a positive number of seconds.");
        if (maxDownloads is <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxDownloads), "Max downloads must be positive.");

        var link = new ShareLink(
            Token: NewToken(),
            FileId: fileId,
            ExpiresAt: expiresInSeconds is null ? null : DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds.Value),
            MaxDownloads: maxDownloads,
            Downloads: 0,
            CreatedAt: DateTimeOffset.UtcNow,
            Revoked: false);

        _meta.AddLink(link);
        return link;
    }

    /// <summary>Resolves a token to its file, or reports why it cannot be used.</summary>
    public (StoredFile? File, LinkFailure? Failure) Resolve(string token)
    {
        var link = _meta.FindLink(token);
        if (link is null) return (null, LinkFailure.NotFound);
        if (link.Revoked) return (null, LinkFailure.Revoked);
        if (link.ExpiresAt is not null && DateTimeOffset.UtcNow >= link.ExpiresAt) return (null, LinkFailure.Expired);
        if (link.MaxDownloads is not null && link.Downloads >= link.MaxDownloads) return (null, LinkFailure.Exhausted);

        var file = _meta.FindFile(link.FileId);
        if (file is null) return (null, LinkFailure.FileMissing);
        return (file, null);
    }

    /// <summary>Records one successful download. Returns false when the link no longer exists.</summary>
    public bool RecordDownload(string token)
    {
        var link = _meta.FindLink(token);
        if (link is null) return false;
        _meta.UpdateLink(link with { Downloads = link.Downloads + 1 });
        return true;
    }

    /// <summary>Revokes a link. Returns false when the token does not exist.</summary>
    public bool Revoke(string token)
    {
        var link = _meta.FindLink(token);
        if (link is null) return false;
        _meta.UpdateLink(link with { Revoked = true });
        return true;
    }

    public IReadOnlyList<ShareLink> List() => _meta.Links;

    /// <summary>128 bits of entropy, URL-safe, no padding — safe to paste into a URL path.</summary>
    private static string NewToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
