# Public installer mirror (optional)

The existing self-host server can serve a **dedicated directory containing only public LinkBridge installer packages**. This is independent of the encrypted offline mailbox; never set the mirror directory to the mailbox, relay room registry, web root, or another shared directory.

Requirements: Linux, Node.js >=22.13 (for the offline SQLite service) and Python 3.8+, sufficient disk space for at least two complete releases plus one staged release. Run the relay and synchronization under the same unprivileged service account; the mirror directory is private to that account. Example configuration:

    LINKBRIDGE_UPDATE_MIRROR=/var/lib/linkbridge/updates

If this environment variable is unset, all update mirror requests return 404. Enable it in the relay's service configuration and invoke the sync under the same account:

    python3 /opt/linkbridge/selfhost/sync-updates.py --directory /var/lib/linkbridge/updates

Run this command on demand after a successful GitHub release, or on an approximately 15-minute systemd timer. No GitHub credentials, enrollment code or private offline mailbox records are needed by this script. Concurrent synchronization runs are serialized by a lock file. The source feed is fixed to the public `zhuhengdainzi/linkbridge-mobile-transfer` main branch and all three versioned installer URLs must match the exact repo and tag.

The script limits the manifest to 128 KiB, each package to 512 MiB and the three combined to 1536 MiB. Downloads are streamed and checked against declared size and SHA-256. The version is staged under the same filesystem; it is exposed only once all three files pass verification. The public manifest is replaced atomically after staging/promotion succeeds. Downgrades and changes to the bytes of an already mirrored version are rejected. A same-version sync re-verifies existing files without downloading them again if intact; a corrupt local copy can be repaired from the same upstream digests. Two verified version directories are retained where available; older verified mirror-only directories can be pruned after promotion. Unrecognized directories, incomplete versions and unexpected contents are never removed by pruning.

The existing Nginx route under `/linkbridge/` must continue stripping that prefix when forwarding to the self-host HTTP server. It needs to forward public GET and HEAD plus Range headers. The internal relay paths are:

- `GET /updates/update.json` (also HEAD)
- `GET /updates/v0.5.0-preview/LinkBridge-Windows-x64-v0.5.0.exe`
- `GET /updates/v0.5.0-preview/LinkBridge-Android-arm64-v0.5.0.apk`
- `GET /updates/v0.5.0-preview/LinkBridge-iOS-v0.5.0-unsigned.ipa`

Only exact matching versioned filenames with a published version-directory marker are available; no symlinks, path traversal, directory listings, internal markers, staging files or unversioned aliases. Assets stream with Content-Length and single byte-range support for resumable downloads. The manifest is not cached; immutable versioned assets receive cache headers. Public links in the mirrored manifest use `https://hengnuoan.cn/linkbridge/updates/<tag>/<name>`. Client-side package SHA-256/size validation remains mandatory. The mirror feed itself is authenticated by normal HTTPS to the user's selected mirror, not by a separate code-signing infrastructure.

Tests: `npm ci && npm test` runs the v1 relay, encrypted offline API and mirror HTTP tests plus fixture-based Python sync tests; no test contacts or changes the production mirror.
