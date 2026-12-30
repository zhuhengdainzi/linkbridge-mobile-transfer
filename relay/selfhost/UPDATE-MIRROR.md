# Public installer mirror (optional)

The existing self-host server can serve a **dedicated directory containing only public LinkBridge installer packages**. This is independent of the encrypted offline mailbox; never set the mirror directory to the mailbox, relay room registry, web root, or another shared directory.

Requirements: Linux, Node.js >=22.13 (for the offline SQLite service) and Python 3.8+, sufficient disk space for at least two complete releases plus one staged release. Run the relay and synchronization under the same unprivileged service account; the mirror directory is private to that account. Example configuration:

    LINKBRIDGE_UPDATE_MIRROR=/var/lib/linkbridge/updates

If this environment variable is unset, all update mirror requests return 404. Enable it in the relay's service configuration and invoke the sync under the same account:

    python3 /opt/linkbridge/selfhost/sync-updates.py --directory /var/lib/linkbridge/updates

Run this command on demand after a successful GitHub release, or on an approximately 15-minute systemd timer. No GitHub credentials, enrollment code or private offline mailbox records are needed by this script. Concurrent synchronization runs are serialized by a lock file. The source feed is fixed to the public `zhuhengdainzi/linkbridge-mobile-transfer` main branch and all three versioned installer URLs must match the exact repo and tag.

The script limits the manifest to 128 KiB, each package to 512 MiB and the three combined to 1536 MiB. Downloads are streamed and checked against declared size and SHA-256. The version is staged under the same filesystem; it is exposed only once all three files pass verification. The public manifest is replaced atomically after staging/promotion succeeds. Downgrades and changes to the bytes of an already mirrored version are rejected. A same-version sync re-verifies existing files without downloading them again if intact; a corrupt local copy can be repaired from the same upstream digests. Only the latest complete verified version directory (all three installers) is retained after successful atomic promotion. Previous installers remain available until the replacement has passed all checks. Older verified mirror-only directories are pruned after promotion. Unrecognized directories, incomplete versions and unexpected contents are never removed by pruning.

The existing Nginx route under `/linkbridge/` must continue stripping that prefix when forwarding to the self-host HTTP server. It needs to forward public GET and HEAD plus Range headers. The internal relay paths are:

- `GET /updates/update.json` (also HEAD)
- `GET /updates/v0.5.0-preview/LinkBridge-Windows-x64-v0.5.0.exe`
- `GET /updates/v0.5.0-preview/LinkBridge-Android-arm64-v0.5.0.apk`
- `GET /updates/v0.5.0-preview/LinkBridge-iOS-v0.5.0-unsigned.ipa`

Only exact matching versioned filenames with a published version-directory marker are available; no symlinks, path traversal, directory listings, internal markers, staging files or unversioned aliases. Assets stream with Content-Length and single byte-range support for resumable downloads. The manifest is not cached; immutable versioned assets receive cache headers. Public links in the mirrored manifest use `https://hengnuoan.cn/linkbridge/updates/<tag>/<name>`. Client-side package SHA-256/size validation remains mandatory. The mirror feed itself is authenticated by normal HTTPS to the user's selected mirror, not by a separate code-signing infrastructure.

Tests: `npm ci && npm test` runs the v1 relay, encrypted offline API and mirror HTTP tests plus fixture-based Python sync tests; no test contacts or changes the production mirror.

## GitHub Actions directly pushes releases (preferred when pull is slow)

The independent workflow **Push verified LinkBridge release to domestic mirror**
downloads the three already-public versioned assets on the GitHub runner,
verifies their exact byte lengths and SHA-256, then sends authenticated 4 MiB
HTTPS chunks to the existing `https://hengnuoan.cn/linkbridge/push/` route.
No SSH port, additional listening port, reverse-proxy route or unauthenticated public
upload endpoint is required. Existing Nginx's LinkBridge request-body cap must
allow a 4 MiB body; the existing scoped 10 MiB cap is sufficient.

The push path is disabled (HTTP 404) unless both existing
`LINKBRIDGE_UPDATE_MIRROR` and a separate 64-character random lowercase
hexadecimal `LINKBRIDGE_UPDATE_PUSH_TOKEN` are configured. Authentication uses
an Authorization Bearer header over standard HTTPS. The enrollment code,
device pairing credentials and offline mailbox secrets are never used; the
receiver stays disabled if the push token equals the enrollment code.
The token is a deployment credential: keep it in a root-readable service
environment file and the matching GitHub repository Secret named
`LINKBRIDGE_UPDATE_PUSH_TOKEN`. Do not place it in a workflow input, source
code, URL, chat, terminal history or logs. Anyone who obtains the secret can
submit a mirror release, so rotate it promptly if exposed (separate from
relay enrollment). The server trusts the CI publisher and verifies each
declared digest; this is not a separately signed release manifest.

Minimal deployment (after authorized change review):

1. Install `update-push.mjs`, `receive-update-push.py` and the updated
   `server.mjs` alongside the existing `sync-updates.py`. Use the existing
   unprivileged service account, mirror path and Python 3.8+. Add the secret
   to the relay service environment and restart only that relay process;
   confirm the relay health endpoint and private push authentication.
   Do not stop a presently active pull job just to install these files.
2. Store the same private value as the GitHub repository Actions Secret above.
   No GitHub write token or Tencent Cloud API key is required by this workflow.
3. Use the independent workflow's **Run workflow** button on main. Set
   `tag=v0.5.0-preview` (or the currently published tag) and
   `stage_only=true` to verify all three packages in staging without
   modifying public `update.json`. The workflow reports a nonsecret upload ID.
4. When the existing pull job finishes (or the operator explicitly chooses to
   stop it after the verified push stage is available), dispatch the same tag
   with `stage_only=false`. It resumes from the prepared stage without
   retransmitting. Existing pull and push share the same `.sync.lock`.
   Assembly and all three SHA-256 checks happen **before** the push attempts
   that lock. A busy lock returns an explicit verified/busy response, keeping
   the stage intact; the workflow retries boundedly for ten minutes, then exits
   with a clear retryable failure. It never kills the pull job.
5. Confirm the public update manifest's version and exact expected hashes and
   sizes; the prior release stays available according to the existing retention
   rule. Keep pull synchronization as a less-frequent fallback (for example,
   once daily and outside expected publishing windows) if desired.

For subsequent successful complete release jobs, call this reusable workflow
after the verified public `update.json` is committed to main:

    push-domestic-mirror:
      needs: [prepare-release, publish-update-manifest]
      if: needs.publish-update-manifest.result == 'success'
      uses: ./.github/workflows/push-update-mirror.yml
      with:
        tag: ${{ needs.prepare-release.outputs.tag }}
        stage_only: false
      secrets:
        LINKBRIDGE_UPDATE_PUSH_TOKEN: ${{ secrets.LINKBRIDGE_UPDATE_PUSH_TOKEN }}

The publisher must ensure this job is gated by actual complete successful
release publication. GitHub-token-created release events alone do not
reliably trigger a second workflow. This workflow also supports direct manual
dispatch; it only checks out the trusted repository main branch and the
optional expected tag must match the currently verified public manifest.

Private staging lives under `<mirror>/.push-staging/<manifest-sha256>/`.
The room registry, offline mailbox, application website and public installer
versions are separate. A deterministic release ID permits interrupted transfers
to resume, with per-chunk checksums and whole-package validation. Corrupt
chunks are repaired and verified again, not silently accepted. Only two staged
releases can be reserved and each is capped by the complete release limits.
Unverified stages expire after one day and verified unpromoted stages after
seven days, with cleanup on the next staging admission. If a prior process
is killed forcibly, unknown or unrelated directories are never removed by the
receiver. Successfully committed staging is removed only after atomic
publication, and the existing verified-version retention policy applies.
The public mirror handler does not expose staging, upload secrets or metadata.

`npm test` also runs `push-updates-test.py`, which exercises the actual HTTP
receiver and sender with a two-chunk fixture, checksum corruption recovery,
server restart, authenticated/disabled routes, verified staging, lock
contention, later promotion, and public package SHA-256 checks. It does not
contact the production server or configure GitHub Secrets.
