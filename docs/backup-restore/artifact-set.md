# Artifact set contract (BR-0202)

Logical custom-stream backups still write `manifest.v1.json` and the same chunked object format. The artifact-set layer sits between production and destination commit; it does not introduce directory-format `pg_dump`, globals, physical backup, snapshot, or manifest-v2 recovery-point commit behavior.

## Contracts

- `IBackupArtifactProducer` yields deterministic, replayable descriptors. Each descriptor carries portable relative path, required/optional restore role, plaintext length/SHA-256, stored length/SHA-256, content type, and optional encryption metadata.
- `DirectoryBackupArtifactProducer` is foundation for multi-file sources. It enumerates files deterministically, rejects links/reparse points and unsafe paths, and enforces file-count and byte limits.
- `StreamingFileArtifactProducer` spools with a fixed-size buffer so input size does not become managed-memory usage. Its run root must be below configured spool root.
- `IArtifactCommitter` bounds concurrent storage work, verifies remote stored length/SHA-256 after upload, and commits manifest descriptors last.

## Resume and destination semantics

Resume state belongs to one destination. A retry skips an object only when persisted metadata matches current descriptor and the remote object is read back and verified. State alone is never trusted.

Required destinations are quorum candidates (`MinimumRequiredDestinationCopies`); optional destinations report secondary-copy health independently. Required artifacts determine whether a destination is committed. Failure of an optional artifact degrades copy health but does not claim required recovery data is missing.

Current logical-v1 policy keeps existing behavior: every configured destination is a required candidate and one complete committed copy is sufficient; other copy failures produce the existing partial-copy status.

## Path and cleanup boundary

Artifact paths use `/`, cannot be rooted, contain drive separators, backslashes, control characters, empty segments, `.` or `..`. File producers do not follow symbolic links/reparse points. Recursive cleanup is allowed only for an explicitly owned run directory strictly below configured spool root; configured root and siblings are never cleanup targets.
