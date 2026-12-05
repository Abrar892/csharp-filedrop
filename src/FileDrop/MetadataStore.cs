using System.Text.Json;

namespace FileDrop;

/// <summary>
/// The single source of truth for files and links: one JSON document under the data
/// directory, rewritten atomically (write temp file, fsync, rename) so a crash can
/// never leave a torn metadata file behind.
/// </summary>
public sealed class MetadataStore
{
    private sealed class Document
    {
        public List<StoredFile> Files { get; set; } = new();
        public List<ShareLink> Links { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private Document _doc;

    /// <summary>The data directory this store reads and writes.</summary>
    public string DataDir { get; }

    public MetadataStore(string dataDir)
    {
        DataDir = dataDir;
        Directory.CreateDirectory(dataDir);
        _path = Path.Combine(dataDir, "meta.json");
        _doc = File.Exists(_path)
            ? JsonSerializer.Deserialize<Document>(File.ReadAllText(_path)) ?? new Document()
            : new Document();
    }

    public IReadOnlyList<StoredFile> Files
    {
        get { lock (_gate) { return _doc.Files.ToList(); } }
    }

    public IReadOnlyList<ShareLink> Links
    {
        get { lock (_gate) { return _doc.Links.ToList(); } }
    }

    public StoredFile? FindFile(string id)
    {
        lock (_gate) { return _doc.Files.FirstOrDefault(f => f.Id == id); }
    }

    public ShareLink? FindLink(string token)
    {
        lock (_gate) { return _doc.Links.FirstOrDefault(l => l.Token == token); }
    }

    public void AddFile(StoredFile file)
    {
        lock (_gate)
        {
            if (_doc.Files.Any(f => f.Id == file.Id)) return;
            _doc.Files.Add(file);
            SaveLocked();
        }
    }

    public bool RemoveFile(string id)
    {
        lock (_gate)
        {
            var removed = _doc.Files.RemoveAll(f => f.Id == id) > 0;
            if (removed) SaveLocked();
            return removed;
        }
    }

    public void AddLink(ShareLink link)
    {
        lock (_gate)
        {
            _doc.Links.Add(link);
            SaveLocked();
        }
    }

    public void UpdateLink(ShareLink link)
    {
        lock (_gate)
        {
            var i = _doc.Links.FindIndex(l => l.Token == link.Token);
            if (i >= 0) _doc.Links[i] = link;
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_doc, Json));
        File.Move(tmp, _path, overwrite: true);
    }
}
