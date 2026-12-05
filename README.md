# FileDrop — Resumable File-Upload Server with Share Links

A small self-hosted file-sharing server in C# (.NET 8, zero runtime dependencies).
Upload a file in resumable chunks, then hand out a short link that expires or
stops working after N downloads — the way a file-sharing service should behave,
without trusting a third party with your bytes.

## What it does

- **Resumable uploads** — files go up in 64 KiB chunks; each chunk must start
  exactly at the offset the server reports, so a dropped connection resumes
  instead of restarting. `HEAD /api/uploads/{id}` reports the current offset.
- **Integrity-checked** — the client hashes the file (SHA-256) before uploading
  and the server re-hashes on the final chunk. A mismatch discards the upload
  instead of storing corrupt data.
- **Content-addressed storage** — files are stored by their SHA-256 hash, so
  uploading the same content twice stores the bytes once.
- **Share links** — short unguessable tokens (`/s/{token}`) with optional
  expiry (`--expires SEC`) and download cap (`--max-downloads N`). Revoked,
  expired, and exhausted links answer 410.
- **Optional bearer auth** — pass `--token` to `serve` (or set
  `FILEDROP_TOKEN`) and every `/api/*` route requires it. Share downloads stay
  public: the token in the URL *is* the credential.
- **Crash-safe metadata** — files and links live in one JSON document rewritten
  atomically (temp file + rename), and upload sessions persist their offset to
  disk, so a restart resumes cleanly.

## Design decisions

1. **HttpListener, not ASP.NET** — the server is a single self-contained binary
   with no framework beyond the .NET runtime. Routing is a small pattern match
   over path segments; there is nothing to configure.
2. **Upload protocol over plain HTTP** — `POST` creates a session,
   `PATCH` with an `Upload-Offset` header appends a chunk,
   `HEAD` reports the offset. No extra protocol library, and any HTTP client
   can implement it.
3. **One JSON store, one lock** — metadata is a single document guarded by a
   lock and rewritten atomically. It keeps the code honest at this scale;
   a database would add a dependency for no benefit.
4. **Raw-socket HTTP client** — the client connects with a raw `Socket`
   instead of the platform HTTP stack, so it is unaffected by environment
   proxy settings when talking to a loopback server.

## Quick start

```bash
# Build
dotnet build

# Start the server (data in ./data, port 8080)
dotnet run --project src/FileDrop -- serve

# Upload a file (chunks, progress, SHA-256 verified)
dotnet run --project src/FileDrop -- upload ./report.pdf

# Share it: link expires in 1 hour, at most 5 downloads
dotnet run --project src/FileDrop -- share <file-id> --expires 3600 --max-downloads 5

# Download via a share link
dotnet run --project src/FileDrop -- download <token> ./report.pdf
```

Other commands: `files` (list stored files), `links` (list share links),
`revoke <token>`, `delete <file-id>`. Run `filedrop --help` for all options.
Use `--server http://host:port` to talk to a server elsewhere, and
`--token TOKEN` when the server requires bearer auth.

## API

| Method | Route | Purpose |
| ------ | ----- | ------- |
| `GET` | `/health` | Liveness check |
| `POST` | `/api/uploads` | Create a session `{fileName, size, sha256?}` → 201 |
| `GET` / `HEAD` | `/api/uploads/{id}` | Session state / current offset |
| `PATCH` | `/api/uploads/{id}` | Append a chunk (`Upload-Offset` header) |
| `DELETE` | `/api/uploads/{id}` | Abort an upload |
| `GET` / `DELETE` | `/api/files[/{id}]` | List / inspect / delete stored files |
| `POST` | `/api/links` | Create a share link `{fileId, expiresInSeconds?, maxDownloads?}` |
| `GET` / `DELETE` | `/api/links[/{token}]` | List / revoke share links |
| `GET` | `/s/{token}` | Download a shared file |

Error responses are JSON `{ "error": "..." }`: 400 bad input, 401 missing
bearer token, 404 unknown id, 409 offset conflict (re-read the offset and
retry), 410 dead link, 422 SHA-256 mismatch, 413 chunk too large (max 8 MiB).

## Running the tests

`dotnet test` hangs in sandboxed environments because the test runner never
connects, so the suite ships with a small reflection harness that invokes every
`[Fact]` directly:

```bash
dotnet run --project tools/TestHarness   # 37 tests
```

The three [test classes](tests/FileDrop.Tests) cover the chunk store (resume,
offset conflicts, checksum rejection, dedup), the link service (expiry, caps,
revocation, persistence), the metadata store, and end-to-end HTTP flows
against a real server on a loopback port.

## Limits

- Max file size: 512 MiB. Max chunk: 8 MiB.
- Single server instance (one process owns the data directory).
- No download resume (`Range` support) yet — uploads are the resumable half.

## License

MIT — see [LICENSE](LICENSE).
