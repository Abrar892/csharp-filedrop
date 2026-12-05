using System.Security.Cryptography;
using System.Text.Json;

namespace FileDrop;

/// <summary>
/// Resumable chunked uploads. Each session owns a staging file under
/// <c>data/uploads/{id}.part</c> plus a <c>session.json</c> that records the offset,
/// so an interrupted upload resumes after a restart without re-sending bytes.
/// On the final chunk the whole file is SHA-256 hashed; a mismatch (or a hash
/// mismatch against the client-declared digest) discards the upload instead of
/// storing corrupt data. Completed files are stored content-addressed under
/// <c>data/files/&lt;sha256&gt;</c>, so identical content is stored once.
/// </summary>
public sealed class ChunkStore
{
    public const long MaxFileSize = 512L * 1024 * 1024; // 512 MiB per file

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _uploadsDir;
    private readonly string _filesDir;
    private readonly MetadataStore _meta;
    private readonly object _gate = new();

    public ChunkStore(string dataDir, MetadataStore meta)
    {
        _uploadsDir = Path.Combine(dataDir, "uploads");
        _filesDir = Path.Combine(dataDir, "files");
        Directory.CreateDirectory(_uploadsDir);
        Directory.CreateDirectory(_filesDir);
        _meta = meta;
    }

    public string FilesDir => _filesDir;

    public UploadSession Create(string fileName, long size, string? expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("File name is required.", nameof(fileName));
        if (size < 0 || size > MaxFileSize)
            throw new ArgumentOutOfRangeException(nameof(size), $"Size must be between 0 and {MaxFileSize} bytes.");
        if (expectedSha256 is not null && !IsHexSha256(expectedSha256))
            throw new ArgumentException("Expected SHA-256 must be 64 lowercase hex characters.", nameof(expectedSha256));

        var session = new UploadSession(
            Id: Guid.NewGuid().ToString("N")[..16],
            FileName: Path.GetFileName(fileName),
            Size: size,
            ExpectedSha256: expectedSha256,
            Offset: 0,
            CreatedAt: DateTimeOffset.UtcNow,
            Completed: false,
            FileId: null);

        lock (_gate)
        {
            File.WriteAllText(SessionPath(session.Id), JsonSerializer.Serialize(session, Json));
            using (File.Create(PartPath(session.Id))) { }
        }
        return session;
    }

    public UploadSession? Get(string id)
    {
        var path = SessionPath(id);
        if (!File.Exists(path)) return null;
        lock (_gate)
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<UploadSession>(File.ReadAllText(path))
                : null;
        }
    }

    public IReadOnlyList<UploadSession> List()
    {
        lock (_gate)
        {
            return Directory.GetFiles(_uploadsDir, "session-*.json")
                .Select(p => JsonSerializer.Deserialize<UploadSession>(File.ReadAllText(p)))
                .Where(s => s is not null)
                .Select(s => s!)
                .OrderBy(s => s.CreatedAt)
                .ToList();
        }
    }

    /// <summary>Appends one chunk. The chunk must start exactly at the stored offset;
    /// anything else is a 409-style conflict the client resolves by re-reading the offset.</summary>
    /// <returns>The updated session; when the upload completes, <see cref="UploadSession.FileId"/> is set.</returns>
    /// <exception cref="KeyNotFoundException">Unknown session id.</exception>
    /// <exception cref="InvalidOperationException">Session already completed, or offset mismatch.</exception>
    /// <exception cref="InvalidDataException">Final SHA-256 does not match the declared digest; the upload is discarded.</exception>
    public UploadSession Append(string id, long offset, ReadOnlySpan<byte> chunk)
    {
        lock (_gate)
        {
            var session = Get(id) ?? throw new KeyNotFoundException($"No upload session '{id}'.");
            if (session.Completed)
                throw new InvalidOperationException($"Upload session '{id}' is already complete.");
            if (offset != session.Offset)
                throw new InvalidOperationException($"Offset mismatch: expected {session.Offset}, got {offset}.");
            if (offset + chunk.Length > session.Size)
                throw new InvalidOperationException($"Chunk overruns declared size {session.Size}.");

            using (var stream = new FileStream(PartPath(id), FileMode.Append, FileAccess.Write, FileShare.None))
            {
                stream.Write(chunk);
            }

            var newOffset = offset + chunk.Length;
            if (newOffset < session.Size)
            {
                var updated = session with { Offset = newOffset };
                File.WriteAllText(SessionPath(id), JsonSerializer.Serialize(updated, Json));
                return updated;
            }

            // Final chunk: verify integrity, then move into the content-addressed store.
            var sha256 = ComputeSha256(PartPath(id));
            if (session.ExpectedSha256 is not null &&
                !string.Equals(sha256, session.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                DiscardLocked(id);
                throw new InvalidDataException(
                    $"SHA-256 mismatch: file hashes to {sha256}, expected {session.ExpectedSha256}. Upload discarded.");
            }

            var fileId = Guid.NewGuid().ToString("N")[..16];
            var dest = Path.Combine(_filesDir, sha256);
            if (!File.Exists(dest))
                File.Move(PartPath(id), dest);
            else
                File.Delete(PartPath(id));

            _meta.AddFile(new StoredFile(fileId, session.FileName, session.Size, sha256, DateTimeOffset.UtcNow));

            var done = session with { Offset = newOffset, Completed = true, FileId = fileId };
            File.WriteAllText(SessionPath(id), JsonSerializer.Serialize(done, Json));
            return done;
        }
    }

    /// <summary>Aborts an upload and deletes its staged bytes.</summary>
    /// <returns>False when the session does not exist.</returns>
    public bool Abort(string id)
    {
        lock (_gate)
        {
            if (!File.Exists(SessionPath(id))) return false;
            DiscardLocked(id);
            return true;
        }
    }

    /// <summary>Deletes a stored file's bytes (metadata removal is the caller's job).</summary>
    public void DeleteStoredFile(string sha256)
    {
        var path = Path.Combine(_filesDir, sha256);
        if (File.Exists(path)) File.Delete(path);
    }

    public string StoredPath(StoredFile file) => Path.Combine(_filesDir, file.Sha256);

    private void DiscardLocked(string id)
    {
        var part = PartPath(id);
        if (File.Exists(part)) File.Delete(part);
        var session = SessionPath(id);
        if (File.Exists(session)) File.Delete(session);
    }

    private string PartPath(string id) => Path.Combine(_uploadsDir, id + ".part");
    private string SessionPath(string id) => Path.Combine(_uploadsDir, "session-" + id + ".json");

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool IsHexSha256(string value) =>
        value.Length == 64 && value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
}
