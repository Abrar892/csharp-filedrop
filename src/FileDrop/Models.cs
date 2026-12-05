namespace FileDrop;

/// <summary>A resumable upload in progress. Chunks are appended at <see cref="Offset"/> only;
/// any other offset is rejected, so a dropped connection can resume exactly where it stopped.</summary>
public sealed record UploadSession(
    string Id,
    string FileName,
    long Size,
    string? ExpectedSha256,
    long Offset,
    DateTimeOffset CreatedAt,
    bool Completed,
    string? FileId);

/// <summary>A fully uploaded file, stored content-addressed by its SHA-256 hash.</summary>
public sealed record StoredFile(
    string Id,
    string FileName,
    long Size,
    string Sha256,
    DateTimeOffset CreatedAt);

/// <summary>A shareable download link for one file, with optional expiry and download cap.</summary>
public sealed record ShareLink(
    string Token,
    string FileId,
    DateTimeOffset? ExpiresAt,
    int? MaxDownloads,
    int Downloads,
    DateTimeOffset CreatedAt,
    bool Revoked);

/// <summary>Why a share link cannot be used.</summary>
public enum LinkFailure
{
    NotFound,
    Revoked,
    Expired,
    Exhausted,
    FileMissing,
}
