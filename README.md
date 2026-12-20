# ModularBlazor.Module.Storage

Storage: the tenant's files and folders, with NTFS-style access control, behind a Windows 11-like File Explorer. It is a
module of the [ModularBlazor](https://github.com/soft-square-net/ModularBlazor.Platform) platform, released on its own
as the bundle `storage`.

> **Status: phase 7 of 7.** The API, the data model, the access control, the blob stores (the local disk, S3 and MinIO
> through named connections, with presigned downloads and per-tenant quotas), the Files page (the Explorer: browsing,
> new folders, rename, cut/copy/paste and drag to move, delete, uploads of files and folders, downloads, image previews),
> the recycle bin, previous versions, the sweeper (purging old deletions, unused blobs and abandoned uploads) and sharing
> (with people, by links, public folders), and the integration points (the file and folder pickers for other modules,
> the change feed for Elsa, thumbnails, virus scanning with ClamAV) are in, and image renditions with a focal point
> (sizes and crops on demand, versioned `immutable` URLs) for published pages.
> The Security dialog and the image editor are in too. The Explorer and the editor need MudTail's components, on the
> platform's `feat/mudtail-explorer` branch. Nothing here is packed as a bundle yet: build it and upload the entry project's output in the admin area.

## Layout

The server part follows [Ardalis Clean Architecture](https://github.com/ardalis/CleanArchitecture), adapted to a runtime
module, like Module.Content.

```
src/WebApi.Modules.Storage.Core/             Core: ItemAggregate (files, folders, versions), access control (entries, evaluator), groups, blobs, upload sessions
src/WebApi.Modules.Storage.UseCases/         use cases: Mediator commands and queries returning an Ardalis Result; the blob store ports, placements and quotas
src/WebApi.Modules.Storage.Infrastructure/   data: StorageDbContext, configurations, tenant migrations per provider; the blob stores (disk, S3 / MinIO)
src/WebApi.Modules.Storage.Web/              entry assembly: IRuntimeModule, the Carter route table, endpoints, signed download links
src/WebApi.Modules.Storage.Client/           typed API client (NSwag), shipped as a hidden client module
src/Module.Storage/                          Blazor client module "Files": the Explorer (MudTail's explorer over the API), i18n ar default
src/Module.Storage.Shares/                   Blazor client module "Shared links": the anonymous page that opens a share link (/s/{tenant}/{token})
src/openapi/   the saved OpenAPI document the client is generated from
tests/         UnitTests (Core, UseCases; NSubstitute), IntegrationTests (Infrastructure on SQLite, the disk and S3 stores) and Module.Storage.Tests (the Files client's "open with")
playground/    Aspire AppHost: the platform (from a Platform checkout) with this module, see "Developing"
```

## The model

- **The database is the source of truth.** Every file and folder is a row (`storage.items`) with a materialized path
  (`/{id}/{id}/.../`); the blob store holds content only, under keys the module makes (`t/{tenant}/{yyyy}/{MM}/{id}`).
  Copies share a blob (reference counted); every upload of a file is a new version.
- **Top folders** per tenant, created on first use: `Files` (shared), `Users` (homes) and one home per user, named by
  the user id. Names follow the Windows rules (no `\ / : * ? " < > |`, no reserved names, case-insensitive uniqueness
  per folder). Deleting moves to the recycle bin (soft delete): a deleted folder takes what is in it along, and
  restoring puts it back where it was (numbered, "a (2).txt", if the name was taken meanwhile; a folder that is itself
  in the bin must be restored first). Each user sees what they deleted; `storage.admin` sees the whole tenant's bin.
- **Purging and blob GC:** purging (Shift+Delete, deleting in the bin, emptying it, or the sweeper after
  `Storage:RecycleBinDays`) removes the items and releases each version's blob. A blob nothing refers to any more
  (no version, no copy) is deleted from its store, then its row; a store that fails is retried on the next sweep.
- **Platform permissions** are the gate: `storage.access` to use Storage at all, `storage.admin` to bypass the access
  lists and manage storage groups.
- **Access lists (NTFS-style)** on every item: allow and deny entries for a user, everyone in the tenant, the holders of
  a platform permission, a storage group, or CREATOR OWNER; NTFS rights (read, write, delete, delete children, change
  permissions, take ownership, ...) and inheritance flags (this folder, subfolders, files, no propagation, inherit only).
  Evaluation is canonical: explicit deny, explicit allow, then inherited entries nearest first. Inheritance can be
  broken (copying or dropping the inherited entries). The owner can always read and change the permissions. Listings
  show only what the caller may see (access-based enumeration).
- **Transfers:** uploads are resumable, in chunks (8 MiB by default) streamed through the API; on S3 every chunk is a
  part of a multipart upload (at least 5 MiB), and a file has at most 500 chunks (big files get bigger ones). Downloads
  are streamed by the API (ranges on the local disk), or by a time-limited link that works without a token, for the
  browser and for players: presigned by S3 (the bytes go from the bucket to the browser), signed by the module on disk.
- **Where blobs live:** each tenant has a placement (a named connection, a bucket, a key prefix) and an optional quota.
  A blob remembers where it was written, so a new placement moves only new files. The quota counts what the tenant
  keeps (every version; a blob shared by copies once) plus uploads under way.
- **Sharing** is three things. *With people*: the Share dialog writes the person's access entries on the item (view =
  read and execute, edit = modify; a folder's entries reach its subfolders and files); it needs the new right `Share`
  (edit also needs `Modify` yourself). The people are Storage's own list: members who have opened Files, with the name
  and email from their token. *Links*: "anyone with the link" for a file or a folder, read-only, with an optional
  expiry, password (PBKDF2; sent in the `X-Share-Password` header, never in a URL) and download limit; revocable,
  at most 20 per item. *Public folders*: everything in (and below) a public folder has a stable anonymous address,
  `/api/storage/public/{tenant}/{fileId}/{name}`, for Content's published pages.
- **Virus scanning** (when `Storage:ClamAV:Host` is set): a new upload is *pending* until clamd has checked it, in the
  background. Until it is clean a file is listed (with its state) but cannot be downloaded, previewed, linked, shared by
  a link or served from a public folder. An infected file stays quarantined until someone deletes it; restoring a clean
  previous version recovers it. When clamd cannot be reached, files wait; without a scanner configured (or after it is
  removed) files are clean at once. The verdict belongs to the blob, so copies and versions sharing it share it.
- **Thumbnails:** clean JPEG, PNG, GIF, WebP, BMP and TIFF files (up to `Storage:ThumbnailMaxBytes`) get a WebP
  thumbnail in the background (ImageSharp), stored next to the blob (`{key}.thumb.webp`) and deleted with it. Listings
  carry a short-lived `thumbnailUrl`.
- **Renditions and the focal point:** an image in a public folder is served resized and cropped on demand: widths 320,
  640, 960, 1200, 1280 and 1920 px, or heights 180, 360, 720 and 1080 px (the width follows the ratio), the whole image or one of the crops 16:9, 4:3, 1:1, 1.91:1 (1200×630), 3:4, 3:2, 21:9 and 9:16,
  cut around the image's **focal point** (set in the image editor; the centre by default), in WebP or JPEG. Each is
  made on its first request, kept next to its blob (`{key}.r{version}.{w}x{h}.{ext}`, recorded in `storage.renditions`)
  and served `immutable`. The URL carries a **version** (12 hex digits of a hash of the file, its current bytes and
  its focal point), so a new version of the file or a new focal point gives new URLs; the sweeper deletes renditions of
  old versions and of files that are gone. No upscaling: an image offers only the widths it is at least as wide as
  (for a crop, as wide as the crop can be cut). Renditions do not count toward the quota. See "Image renditions" below.
- **Holds** keep a file, or one of its versions, from going away: while a file is held it cannot be deleted, moved to
  the recycle bin or purged (nor can a folder above it), and a held version is neither deleted nor pruned. A hold names
  an owner module and its own reference (`content` / `post:42`, `archiving` / `snapshot:7`), which Storage never reads;
  the owner releases its holds (one by one, or every hold of a reference at once). Holds are placed and released by
  callers with `storage.lifecycle` (other modules' services) or `storage.admin`; a **legal hold** is released only with
  `storage.legal-holds` or `storage.admin`. "Previous versions" shows a file's holds. A hold on **one version** (not a
  legal one) also keeps that version readable at its own public address while the file moves on: see "Pinned versions"
  below. The office editor never overwrites a held version in place; its next save makes a new version.
- **Version retention** (per tenant, `KeepVersions` and `KeepVersionDays` in the placement): the sweeper removes
  earlier versions beyond the newest N (the current one counts) and those replaced more than N days ago; never the
  current version, never a held one.
- **Tiers:** a tenant's placement is its Hot tier; `Cool` and `Archive` placements (each a connection, a bucket and a
  prefix; an S3 connection can set a `StorageClass` such as `STANDARD_IA` or `GLACIER_IR`) take older bytes.
  `POST /items/tier` asks for a move; the processor copies the bytes and the thumbnail, switches the blob, then deletes
  the old copy, so the file stays readable throughout. Every tier is read at once: classes that need a restore
  (`GLACIER`, `DEEP_ARCHIVE`) are refused. "Previous versions" shows each version's tier.
- **Integration events** (`storage.*.v1`, data `StorageItemChanged`): `file-created` (the first version: upload, copy, import), `file-versioned` (each later one), `item-deleted`,
  `item-restored`, `item-purged`, `hold-changed`, `versions-pruned`, `tier-changed`, published with the change.
- **The change feed** (an outbox, `storage.events`): every create, new version, rename, move, delete, restore, purge
  and scan verdict is a row written in the same transaction as the change, kept `Storage:EventRetentionDays`. Elsa (or
  anything else) reads it with `GET /events?after={last id}`.

## API

The API so far (the client module `WebApi.Modules.Storage.Client` is generated from it):

Under `/api/storage`, tenant-bound (header `X-Tenant`, the host name or the token), `storage.access` or `storage.admin`:

| Endpoint | What it does |
| --- | --- |
| `GET /roots` | The caller's top folders: Files, Users, and their home (created on first use) |
| `GET /usage` | The tenant's bytes kept, bytes of uploads under way, and the quota (null: none) |
| `GET /folders/{id}/items` | A folder's children the caller may see, the path to it, the caller's rights on it |
| `GET /items/{id}` | One item: details, path, versions, the caller's rights |
| `POST /items/batch` | Up to 200 items with the caller's rights on each; items without Read attributes are left out (for modules that keep data about files). Files in a public folder carry `publicPath`, clean files with a thumbnail a short-lived `thumbnailUrl` |
| `POST /folders` | New folder (`numberIfTaken` gives "New folder (2)") |
| `PATCH /items/{id}` | Rename |
| `POST /items/move`, `/items/copy`, `/items/delete` | Batches; each item that fails is reported, the rest go through |
| `GET /items/{id}/content?version=` | Download (ranges supported) |
| `GET /items/{id}/link?inline=&version=` | A link valid for `Storage:DownloadLinkLifetime`: presigned by S3, or the module's anonymous `GET /links/{token}` |
| `POST /uploads`, `PUT /uploads/{id}/chunks?offset=`, `GET /uploads/{id}`, `POST /uploads/{id}/complete`, `DELETE /uploads/{id}` | Resumable upload; on a name conflict: `Fail`, `Replace` (new version) or `KeepBoth` |
| `GET`/`PUT /items/{id}/acl`, `PUT /items/{id}/owner` | The access list (with inherited entries and where they come from, and names for people, groups, the owner and home folders), the owner |
| `GET /items/{id}/effective-access?userId=` | The rights a user has on an item, and whether they may use Storage at all |
| `POST /items/delete` with `permanent: true` | Delete without the recycle bin (needs the same rights) |
| `GET /recycle-bin` | What the caller deleted (everything, for `storage.admin`): the item, where it was, when, by whom |
| `POST /recycle-bin/restore`, `POST /recycle-bin/purge` | Restore or purge a batch (purge with no ids empties the visible bin); the deleter, or an admin for purge |
| `POST /items/{id}/versions/{number}/restore` | Make an old version current again (a new version with its content; needs `CreateFiles` on the folder) |
| `DELETE /items/{id}/versions/{number}` | Delete an old version (not the current one) |
| `GET /groups`; `POST`, `PUT`, `DELETE /groups/...` (`storage.admin`) | Storage groups |
| `POST /maintenance/sweep` (`storage.admin`) | Run the tenant's sweep now; returns what it purged and freed |
| `GET /placement` (`storage.admin`) | Where the tenant's new files go (connection, bucket, prefix), its quota, use and tiers |
| `GET /admin/connections` (`platform.modules.manage`, no tenant needed) | The configured connections (secrets never shown, access keys masked) and the placements using each |
| `POST /admin/connections/{connection}/test` | Ask the server for its buckets (a folder: write a probe file) |
| `GET`, `POST /admin/connections/{connection}/buckets` | List buckets (with the placements using each); create one (private) |
| `DELETE /admin/connections/{connection}/buckets/{bucket}` | Delete an empty bucket no placement writes to (409 otherwise) |
| `GET`, `PUT /admin/connections/{connection}/buckets/{bucket}/access` | Private or public-read (`confirm` = the bucket's name); a custom policy is shown |
| `PUT /admin/connections/{connection}/buckets/{bucket}/cors` | GET/HEAD from these origins; none removes the rules |
| `GET /admin/tenants`, `GET`, `PUT /admin/tenants/{tenant}/placement` | Each active tenant's placement; set one (all empty: back to the host's settings) |
| `GET`, `POST /admin/tenants/{tenant}/move` | What a move would do (files elsewhere, by where they are) and the current or last move; start one (`source` limits it to one location, `keepOldCopies`); 409 when one is under way |
| `POST /admin/tenants/{tenant}/move/pause`, `/resume`, `/cancel` | Pause the running move, carry on with a paused or failed one, or stop it for good |
| `GET /people?search=` | Storage's people (members who have used Files), by name or email; at least 2 characters |
| `GET /shared-with-me` | Items shared with the caller by name, with the owner and where they are |
| `GET /items/{id}/sharing` | The Share dialog: the people, the links, whether the folder is (or is in) a public folder |
| `POST /items/{id}/sharing/people`, `DELETE /items/{id}/sharing/people/{userId}` | Share with people (`View` or `Edit`), stop sharing |
| `PUT /items/{id}/sharing/public` | Make a folder public, or not (`Share` and `ChangePermissions`) |
| `POST /items/{id}/sharing/links`, `DELETE /sharing/links/{linkId}` | Create a link (expiry, password, download limit), remove one |
| `GET /items/{id}/image` | An image's upright size, focal point, rendition version, slug and the sizes of each crop (`path` when it is in a public folder). See "Image renditions" |
| `PUT /items/{id}/image/focal-point` | `{ x, y }`: the focal point, fractions of the upright image (0 to 1); both null puts it back in the centre. Needs `WriteAttributes` |
| `GET /items/{id}/holds` | A file's holds (Read attributes, or `storage.lifecycle`) |
| `POST /items/{id}/holds` (`storage.lifecycle`) | `{ fileVersion?, owner, reference, reason?, legal }`: hold a file or one version; the same hold again answers the one there |
| `DELETE /holds/{id}`, `POST /holds/release` (`storage.lifecycle`) | Release one hold, or every hold of `{ owner, reference }` (legal holds need `storage.legal-holds`) |
| `GET /holds?owner=&reference=` (`storage.lifecycle`) | Every hold of `{ owner, reference }` on any file: with `GET /items/{id}/holds` the reverse index both ways (the files a published post pins, the posts that pin a file) |
| `PUT /holds/sync` (`storage.lifecycle`) | `{ owner, reference, holds: [{ itemId, fileVersion? }], reason? }`: makes the owner's holds for the reference exactly these, in one save; answers `{ placed, released, problems }` (legal holds are never released; a missing file or version is a problem, the rest goes through) |
| `GET /tiers`, `GET /items/{id}/tiers` | The tiers the tenant can use; where a file's versions are kept and moves under way |
| `POST /items/tier` (`storage.lifecycle`) | `{ itemIds, tier, currentVersionOnly }`: move files' bytes to a tier, in the background |
| `POST /items/{id}/withdraw` (`storage.withdraw`) | `{ version?, reason: legal\|rights\|editorial, note? }`: withdraw (take down) the file, or one version. See "Withdrawn files" |
| `POST /items/{id}/reinstate` (`storage.withdraw`) | `{ version? }`: end the active withdrawal of the file or of that version (a legal one also needs `storage.legal-holds`) |
| `GET /items/{id}/withdrawals` | A file's withdrawals, newest first, ended ones too: `{ id, version?, reason, note, by, at, reinstatedAt?, reinstatedBy? }` (Read attributes, `storage.withdraw` or `storage.lifecycle`; a legal note only for `storage.legal-holds`) |
| `GET /events?after=&take=` (`storage.events` or `storage.admin`) | The change feed: events after an id, oldest first (`take` up to 500, default 100), `last` (the id to ask after next) and `more`. The newest `Storage:EventDelay` is held back, so a slower transaction's event is never skipped |

Downloads, links, share links and public addresses of a file that is not clean answer 409 (404 for public addresses).
Every address of a **withdrawn** version answers **410 Gone** with `Cache-Control: no-store` (see "Withdrawn files").

The change feed's events are `{ id, type, itemId, kind, name, parentId, fileVersion, by, at, detail }`, with `type` one
of `item.created`, `file.versioned`, `item.renamed` (detail: the old name), `item.moved` (detail: the old folder's id),
`item.deleted`, `item.restored`, `item.purged` (detail: how many items went), `file.scanned` (detail: `clean` or
`infected: {threat}`), `hold.placed`, `hold.released`, `file.versions-pruned`, `file.tiered`, `file.withdrawn` and
`file.reinstated` (detail: the reason class `legal`, `rights` or `editorial`, never the note; `fileVersion` is the
withdrawn version, null for the whole file). For Elsa, give its client the platform permission `storage.events` in the tenant and poll with a
client-credentials token and `X-Tenant`, keeping `last`.

Anonymous (no token; the tenant is in the URL):

| Endpoint | What it does |
| --- | --- |
| `GET /shares/{tenant}/{token}?folderId=` | Open a link: the shared item, or a folder in it (header `X-Share-Password` when it has one); 401 for a missing or wrong password, 404 when it no longer works |
| `GET /shares/{tenant}/{token}/files/{fileId}/link?inline=` | A short-lived download link of a file in the share; counts a download |
| `GET /images/{tenant}/{fileId}?fileVersion=` | The same image info for a file in a public folder (cached a minute), for renderers of published pages; with `fileVersion`, that version while a hold pins it (its `path` ends in `/v{n}`), else the current one |
| `GET /public/{tenant}/{fileId}/{w}x{h}/{slug}.{webp\|jpg}?v={version}` | A rendition (see "Image renditions"): the bytes, `immutable`, for the current version; a redirect to the current URL (cached a minute) for an old or missing one |
| `GET /public/{tenant}/{fileId}/v{n}/{w}x{h}/{slug}.{webp\|jpg}?v={version}` | A pinned version's rendition (see "Pinned versions"): `immutable` while a hold pins version `n`; once nobody pins it, a redirect (cached a minute) to the file's current URL |
| `GET /public/{tenant}/{fileId}/v{n}/{name}` | A pinned version of a file in a public folder: a redirect to a short-lived link to version `n` while a hold pins it, else to the current version |
| `GET /public/{tenant}/{fileId}/{name}` | A file in a public folder: a redirect to a short-lived link (cached a minute). On the local disk the `Location` is a path (`/api/storage/links/{token}`), so a gateway or proxy in front must route `/api/storage/*` at the root of the address readers use; on S3 it is the presigned URL |

## Image renditions

For the page renderer (DynamicFields displays, wave 2 of the SEO rollout): images in **public folders** have resized,
cropped renditions at stable, cacheable addresses.

**1. Ask for the image's info** (anonymous, by the file id the picker returned):

```http
GET /api/storage/images/acme/0193a5c2-...-7f2e
```

```json
{
  "fileId": "0193a5c2-...-7f2e", "name": "Cairo Metro Line 4.jpg",
  "width": 2400, "height": 1600,
  "focalX": 0.62, "focalY": 0.4, "hasFocalPoint": true,
  "version": "3f9a0c1e2b4d",
  "slug": "cairo-metro-line-4",
  "formats": ["webp", "jpg"],
  "path": "/api/storage/public/acme/0193a5c2-...-7f2e",
  "crops": [
    { "name": "original", "ratio": 1.5,    "sizes": [{ "width": 320, "height": 213 }, ..., { "width": 1920, "height": 1280 }] },
    { "name": "16:9",     "ratio": 1.7778, "sizes": [{ "width": 320, "height": 180 }, ..., { "width": 1920, "height": 1080 }] },
    { "name": "4:3",      "ratio": 1.3333, "sizes": [...] },
    { "name": "1:1",      "ratio": 1,      "sizes": [...] },
    { "name": "1.91:1",   "ratio": 1.9048, "sizes": [..., { "width": 1200, "height": 630 }, ...] },
    { "name": "3:4",      "ratio": 0.75,   "sizes": [...] }
  ]
}
```

`width` and `height` are the upright size (after the EXIF orientation). Signed in, `GET /api/storage/items/{id}/image`
answers the same (with `path` null when the file is not public). A file that is not public, not an image, not clean or
in the recycle bin is 404.

**2. Build the URLs:**

```
{path}/{width}x{height}/{slug}.{format}?v={version}
/api/storage/public/acme/0193a5c2-...-7f2e/1200x630/cairo-metro-line-4.jpg?v=3f9a0c1e2b4d
```

- `{width}x{height}` is one of the sizes the info lists: the crop is chosen by the size (640x360 is 16:9, 640x427 the
  whole image above). Any other size is 404; nothing is upscaled.
- `{format}` is one of `formats`: `webp` or `jpg` (`jpeg` works too). AVIF is not offered yet (ImageSharp has no AVIF
  encoder); when it is, it appears in `formats`, so write `<source type="image/avif">` only when it is listed.
- `{slug}` is free: lower case letters and digits of any script, single hyphens, at most 80 characters (`Renditions.Slug`
  makes one). Use the info's `slug` (from the file name) or one from the caption or headline. It never changes the
  bytes; other characters are 404.
- `v` is the info's `version`. With it, the answer is `Cache-Control: public, max-age=31536000, immutable` with an
  `ETag`; without it, or with an old one, a `302` to the current URL (cached a minute). So keep the version with the
  rendered page, and render again (or follow the redirect) after the focal point or the file changes.
- The host is the API's public address (the gateway), as for `publicUrl`.

**3. Write the markup**, for example the lead image:

```html
<picture>
  <source type="image/webp" sizes="(min-width: 960px) 960px, 100vw"
          srcset="{path}/320x180/{slug}.webp?v={v} 320w, {path}/640x360/{slug}.webp?v={v} 640w, ... 1920w">
  <img src="{path}/1280x720/{slug}.jpg?v={v}" srcset="... jpg ..." sizes="..." width="1280" height="720"
       alt="..." fetchpriority="high">
</picture>
```

`og:image` is the `1.91:1` crop at `1200x630`; JSON-LD `image` lists the 16:9, 4:3 and 1:1 crops.

## Pinned versions (published posts)

A published post must keep showing the file it went live with until it is republished or taken down, even when someone
uploads a new version or edits the image. So a public file has, besides its current address, one address **per pinned
version**:

```
/api/storage/public/{tenant}/{fileId}/v{n}/{w}x{h}/{slug}.{format}?v={version}   a rendition of version n
/api/storage/public/{tenant}/{fileId}/v{n}/{name}                                 version n itself
```

- **What pins a version**: a hold on that very version (`fileVersion` set) that is not a legal hold. Content places one per
  file version a live post shows (owner `content`, reference `post:{id}`, through `PUT /holds/sync`) when it publishes
  or republishes the post, and releases them when the post is unpublished or taken down (`POST /holds/release`). A
  whole-file hold or a legal hold publishes nothing: a legal hold keeps evidence, and an old version nobody pins stays
  private (a file is often replaced because its old bytes were wrong).
- **The info**: `GET /images/{tenant}/{fileId}?fileVersion=3` (signed in: `GET /items/{id}/image?fileVersion=3`) answers
  version 3's size, `version` hash, crops and `fileVersion: 3`, with `path` ending in `/v3`, so a renderer builds the URLs
  exactly as for the current version (step 2 above). Every image info now says which `fileVersion` it describes.
- **When the pin goes**: a URL of a version nobody pins any more redirects (`302`, cached a minute) to the file's
  current URL: what a republish would show. Its kept renditions are swept like any old version's; a pinned version's
  renditions are kept while it is pinned.
- **The focal point** belongs to the file, not to a version: moving it re-cuts a pinned version's crops too (the `v`
  hash changes and the old URL redirects to the new one, still of the pinned bytes). The picture itself never changes.
- **The office editor** never overwrites a held version in place (its autosave would change what readers see): the
  save makes a new version.
- **Setting up**: Content's service client (`Content:Render:ServiceClientId`) needs the platform permission
  `storage.lifecycle` in each tenant to place and release the holds. Without it posts still publish, unpinned (their
  public addresses show the file's current version). Arabic: `docs/pinned-versions.ar.md`.

## Withdrawn files (takedown)

A file, or one of its versions, can be **withdrawn**: a court order, a licence that ended, a wrong crop. Storage then
never hands those bytes out again, while keeping them.

- **Who**: the platform permission `storage.withdraw` (or `storage.admin`); no access list is read. Reinstating a
  **legal** withdrawal also needs `storage.legal-holds`, and only holders of it read a legal withdrawal's note.
- **Reasons**: `legal` (the bytes are kept under a **legal hold**, owner `storage`, reference `withdrawal:{id}`, as
  evidence; released on reinstatement), `rights` and `editorial`.
- **Scope**: the whole file (`version` null) or one version. A whole-file withdrawal covers every version the file had and,
  for `legal` and `rights`, every later one too; after an **editorial** whole-file withdrawal a new version starts clean.
- **Every route refuses it**: downloads, short-lived links, share links, public and version-addressed public addresses,
  renditions, image info and thumbnails answer **410 Gone** with `Cache-Control: no-store` (a pinned `/v{n}` URL of a
  withdrawn version is gone, never redirected to another version). The office editor (Collabora) and the pickers refuse it;
  it cannot be copied, shared, or made current again from "Previous versions".
- **Copies Storage made are deleted**: the withdrawn versions' renditions and thumbnails (best effort; the rendition
  sweeper finishes). The file's bytes stay.
- **Events**: `storage.file-withdrawn.v1` `{ tenantId, itemId, version?, reason, at }` and
  `storage.file-reinstated.v1` `{ tenantId, itemId, version?, at }`, plus the feed rows. Content reacts by replacing the
  asset in live posts with a placeholder; reinstating does **not** put it back (the post's owner decides).
- **The Explorer**: holders of `storage.withdraw` get **Withdraw…** on files that are served and **Reinstate…** on
  withdrawn ones (both open one dialog with the history). A withdrawn file shows an eye-off icon, "Withdrawn (reason)" in
  the Type column and tooltip, and a "Withdrawn" row in the details pane; Open, Download, Share, Edit and Copy are hidden.
- **Limits**: a short-lived download link handed out before the withdrawal works until it expires
  (`Storage:DownloadLinkLifetime`, 10 minutes by default; presigned S3 links cannot be revoked). A copy of the file made
  before the withdrawal is another file and is not withdrawn. Browsers and apps that already hold the bytes cannot be
  recalled. Arabic: `docs/withdrawn-files.ar.md`.

## Office editor

Office documents open in **Collabora Online** in the Explorer, over **WOPI**: Storage is the WOPI host, so the access
lists, versions, virus scan and quota stay the only rules. A document opens **for editing** when the user has Write data
on it (and the engine edits its type), otherwise **read-only**.

| Types | How they open |
| --- | --- |
| Word, Excel, PowerPoint and their templates and macro variants (`.docx .dotx .docm .xlsx .xlsb .pptx .potx` …), OpenDocument (`.odt .ods .odp .odg`, flat `.fodt .fods .fodp`) | edited |
| Older binary Office (`.doc .xls .ppt`), `.rtf` | edited and saved in the same format (no conversion on open); a feature the old format cannot hold is lost |
| Text and tables (`.txt .csv .tsv`) | edited and saved as text: the editor asks how to read a table first, and formatting is not kept |
| Visio, WordPerfect, Works, Apple Pages and Numbers (`.vsd .vsdx .wpd .wps .pages .numbers`) | read-only |
| `.pdf` | not in the editor: the browser's own viewer |

Only what the engine's discovery also lists is offered.

1. The Explorer asks `GET /office/capabilities` which extensions the editor opens; "Open" on one of them opens the
   office editor's window (the `Module.Storage/office` dialog, Storage's "open with" handler for documents), which asks
   `POST /items/{id}/office-session { hostOrigin, language }` (Read data, a clean file) for the editor's page and a WOPI
   access token, and posts the token as a form into a frame (never in a URL). Several documents can be open at once,
   each in its own window, and a window stays open when the user goes to another page.
2. Collabora calls `GET /wopi/{tenant}/files/{id}` (CheckFileInfo) and `GET /wopi/{tenant}/files/{id}/contents`
   (GetFile) with that token, server to server. Every call is checked: the engine's proof-key signature
   (`X-WOPI-Proof`, at most 20 minutes old), the token (Data Protection, its own purpose, 10 hours by default; one
   file, one tenant, one user), and the user's rights on the file **now**, so removing someone's access applies at once.
3. Editing: `POST /wopi/{tenant}/files/{id}` with `X-WOPI-Override` `LOCK` / `UNLOCK` / `REFRESH_LOCK` / `GET_LOCK`
   (one lock per file, table `wopi_locks`, 30 minutes unless refreshed; people editing together share it),
   `PUT_RELATIVE` (Save as, and the editor's exports: Create files on the folder; names in UTF-7) and `RENAME_FILE`
   (the Explorer's rename right), and `POST .../contents` with `X-WOPI-Override: PUT` (PutFile: Write data, the lock,
   the quota, at most `MaxFileSize`).
4. Versions: an editing session's first save makes a new version; its **autosaves overwrite that version**, and a save
   the user asks for (Collabora's `X-COOL-WOPI-IsAutosave: false`) closes it, so the history has one version per
   deliberate save, not one per autosave. A save over a file that changed meanwhile (an upload) answers Collabora's
   "document changed" (409, `COOLStatusCode` 1010) and the user chooses. Uploading over a file open for editing is
   refused until it is closed.
5. The window answers the editor's messages (WOPI PostMessage, `js/module.js`): it says it listens
   (`Host_PostmessageReady`), so Collabora hands **Save As** to it (`UI_SaveAs`); the page asks for the name and sends
   `Action_SaveAs`, the editor writes the new file (PutRelativeFile) and continues with it, and the page follows the new
   name (and a rename's). `UI_Close` closes the editor.
6. **New** → Word document, Excel workbook, PowerPoint presentation (offered for the types the editor reports, where the
   user may add files): the page asks for a name, builds an empty file (right to left in a right-to-left language) and
   uploads it as any upload, so the folder's access list, the quotas, versions and the virus check apply; a taken name
   gets a number. The new file then opens in the editor.
7. A frame says nothing of an editor that cannot be reached (and the API still answers, from its cached discovery), so
   the window watches the editor's `App_LoadingStatus`: with no `Frame_Ready` within 45 seconds, or no
   `Document_Loaded` 2 minutes after it, it shows a message with **Retry** (a new session) and **Download**. The frame
   keeps loading behind the message, which goes away if the editor answers late.

**Editing together.** Everyone who opens a file gets the same editor address for it (WOPISrc), so the editor puts them
in one session: each sees the others' changes as they type, and the session holds one lock. Each save is checked with the
rights of the person whose token carries it, and the version is written, and charged, in that person's name, so a shared
editing version names whoever saved it last. With more than one Collabora instance, route requests by `WOPISrc` so one
file always reaches the same instance.

| Setting (`Storage:Office:`) | Default | What it does |
| --- | --- | --- |
| `Url` | empty (off) | The editor as browsers reach it, e.g. `https://office.example.com` |
| `InternalUrl` | `Url` | The editor as the replicas reach it (discovery), e.g. `http://collabora:9980` |
| `WopiBaseUrl` | the request's host | What stands in front of `/api/storage` for the editor (goes into WOPISrc; Collabora's `aliasgroup1` must name it). One internal address, never a tenant's host |
| `TokenLifetime` | `10:00:00` | How long an editing session's token works |
| `VerifyProof` | `true` | Check Collabora's proof-key signature on every WOPI call |
| `MaxFileSize` | `104857600` (100 MiB) | The largest document the editor may save (also capped by `Storage:MaxFileSize`) |

Collabora's own settings: `aliasgroup1` = `WopiBaseUrl`, `server_name` = `Url`'s host, `--o:net.frame_ancestors` = the
client's origin, and a fonts volume with the press's Arabic fonts. The playground runs CODE on port 9980
(`Playground:Office=off` leaves it out). CODE is for development; production needs a Collabora Online subscription.

## Settings

The module's settings (defaults in the manifest, changed in the admin area) and the host's overrides
(`Modules:Settings:storage:<key>`: environment variables, user secrets, a vault; they reach the module but are never
written to the module catalog, so keys and secrets belong there):

| Key | What it is |
| --- | --- |
| `Storage:MaxFileSize`, `Storage:ChunkSize`, `Storage:UploadLifetime`, `Storage:DownloadLinkLifetime`, `Storage:MaxCopyItems` | Limits and lifetimes |
| `Storage:RecycleBinDays` | Days a deleted item stays in the recycle bin before the sweeper purges it (default 30; 0 keeps everything) |
| `Storage:EventRetentionDays`, `Storage:EventDelay` | How long the change feed keeps events (default 7 days; the sweeper removes older ones) and how much of its newest end it holds back (default `00:00:05`) |
| `Storage:ProcessInterval` | How often every active tenant's pending scans and thumbnails are looked for (default `00:01:00`); new uploads are processed at once |
| `Storage:ThumbnailSize`, `Storage:ThumbnailMaxBytes` | The thumbnails' longest side (default 320) and the largest image given one (default 50 MiB) |
| `Storage:ClamAV:Host`, `:Port`, `:Timeout` | clamd (empty host: no scanning; port 3310; timeout per file `00:02:00`). Set clamd's `StreamMaxLength` to at least `Storage:MaxFileSize`, or big files are reported as errors and wait |
| `Storage:SweepInterval` | How often every active tenant is swept (default `01:00:00`, the first a minute after the module loads; `00:00:00` turns it off). Every replica sweeps; a sweep is safe to run twice |
| `Storage:PublicBaseUrl` | The address clients reach the platform's API at, e.g. `https://api.example.com`. Set it when a gateway or proxy is in front and files are on the local disk (see "Download links behind a gateway"). Empty (default): links name the host of the request |
| `Storage:Local:Root` | The local disk (default `%LocalAppData%/ModularBlazor/storage`); every replica must see the same folder |
| `Storage:Connections:{name}:Kind` | `S3` (default) or `Local` |
| `...:ServiceUrl`, `...:Region` | S3: the endpoint (empty for Amazon S3) and the region (default `us-east-1`) |
| `...:AccessKey`, `...:SecretKey` | S3: the keys (empty: the default AWS credentials, e.g. an instance role). Host overrides only |
| `...:ForcePathStyle` | S3: `true` for MinIO |
| `...:PublicUrl` | S3: the endpoint browsers reach, when the API reaches another one; links are presigned for it |
| `...:CreateBucket` | S3: create a missing bucket on first use (development) |
| `...:Root` | Local: the folder (blobs under `Root/bucket/prefix`) |
| `Storage:Default:Connection`, `:Bucket`, `:Prefix`, `:Quota` | Every tenant's placement and quota in bytes (connection empty or `local`: the local disk; quota 0 or empty: none) |
| `Storage:Tenants:{tenant}:...` | The same keys for one tenant, over the default key by key |

For example, every tenant in MinIO, one tenant on the disk with a 10 GiB quota:

```bash
Modules__Settings__storage__Storage__Connections__minio__ServiceUrl=http://minio:9000
Modules__Settings__storage__Storage__Connections__minio__PublicUrl=https://files.example.com
Modules__Settings__storage__Storage__Connections__minio__ForcePathStyle=true
Modules__Settings__storage__Storage__Connections__minio__AccessKey=storage
Modules__Settings__storage__Storage__Connections__minio__SecretKey=<secret>
Modules__Settings__storage__Storage__Default__Connection=minio
Modules__Settings__storage__Storage__Default__Bucket=storage
Modules__Settings__storage__Storage__Tenants__acme__Connection=local
Modules__Settings__storage__Storage__Tenants__acme__Quota=10737418240
```

Removing a connection that blobs were written to makes those files unreadable (the error names the connection).

### Buckets and tenants' placements (admin pages)

Connections stay in the host's settings, and their secrets with them. Two pages of the Files client module work on what
they point at:

- **Storage connections** (`/files/storage-admin`, platform admins: `platform.modules.manage`, never while acting as
  someone else). It lists the connections, with access keys masked and secrets never shown. For each connection:
  - **Test**: list the buckets, or write a probe file to a folder.
  - Buckets: list, create, and delete an empty bucket that no placement writes to.
  - Access: private (no policy) or public-read. Public-read needs the bucket's name typed to confirm.
  - CORS: GET/HEAD from the origins given.

  The **Tenants** tab sets where each tenant's new files go: connection, bucket, prefix and quota.
- **Storage location** (`/files/storage-location`, Storage admins of the tenant): where the tenant's new files go, its
  quota and use. Read only.

The placement a platform admin sets is kept in the tenant's own database (table `storage.placement_settings`). It applies
over `Storage:Tenants:{tenant}` and `Storage:Default`:

- A connection named there brings its own bucket and prefix.
- Values left empty fall back on the host's.
- Version retention and the Cool and Archive tiers always come from the host.

Changing it moves only new files. Each change is a `storage.placement-changed` event in the tenant's feed. Every
bucket operation is logged under `soft.square.net.WebApi.Modules.Storage.Audit` with the caller's id.

Keep buckets **private**. Storage never needs public-read. Its public folders are served by `/api/storage/public/...`,
which checks the folder and then redirects to a short-lived presigned link. A public-read bucket opens every object to
anyone who once had its address, private folders' files included, even after the file is made private or withdrawn.

MinIO answers per-bucket CORS with `NotImplemented`: set `MINIO_API_CORS_ALLOW_ORIGIN` on the server instead.

#### Moving a tenant's existing files

Changing a placement leaves the files already written where they are. A platform admin moves them with **Move files**
on the Tenants tab (`/files/storage-admin`):

- The dialog shows how many files (and bytes) are not where the placement says, by where they are now. A move can take
  all of them or only those in one location. Each blob goes to the location of its own tier (Hot, Cool, Archive).
- It runs in the background, ten files per round of the processor, and survives restarts: the job is a row in
  `storage.move_jobs`, and the processor picks it up again. The dialog shows progress and has Pause, Resume and Cancel.
  What is copied stays copied.
- **No downtime for readers.** The old copy keeps serving until the new one is verified and the blob's location is
  saved. Only then is the old copy (and its thumbnail) deleted, unless **Keep the old copies** was chosen.
- **Verified before anything is deleted:** the new copy is read back; its size must be the database's and its SHA-256
  the one computed while reading the original. A copy that fails is never switched to; the file is tried again next round.
  After three rounds in a row that copy nothing (the store is down, a file is missing) the move stops as *failed*;
  **Resume** tries again.
- The target is looked up every round, so a placement changed meanwhile is followed. Files with a tier move waiting
  are left to that move. One move at a time per tenant.
- **Audit:** `storage.move-started`, `storage.move-changed` (paused, resumed, cancelled) and `storage.move-finished`
  (completed, or failed with the reason) in the tenant's feed, with who did it, and the same actions in the
  `...Storage.Audit` log. Finished jobs stay in `move_jobs` as the history.

### A tenant's own connections (`storage.connections`)

A tenant can bring its own S3 bucket (AWS S3, MinIO or any S3-compatible server) on **My storage connections**
(`/files/storage-connections`), and use it for the Hot, Cool or Archive tier. A tenant's connection of a name wins over a
host connection of the same name; one tenant never sees another's.

- **Sign-in modes:** access key + secret key; an IAM role the server assumes (`RoleArn`, optional `ExternalId`; AWS only);
  or the server's own identity (AWS only).
- **Secrets are write-only.** The secret key is protected by the platform's `ISecretVault` (Data Protection) and the tenant
  database stores only the ciphertext, bound to the tenant and connection. No endpoint returns a key, a vault reference or
  the ciphertext (`ConnectionDto` has `HasSecretKey` only); logs, events and error texts are redacted. Not even a platform
  admin can read a key; they can only replace it.
  **Prerequisite:** configure a shared, persisted Data Protection key ring (`DataProtection:*`) in every host that runs
  Storage. If the key ring is lost, the stored keys cannot be unprotected: the connection then shows a problem and its owner
  enters the keys again.
- **Test** (`POST .../connections/{name}/test?bucket=`): `head-bucket`, put, get and delete of a `.probe/...` object, and a
  presigned link; without a bucket it only lists buckets (a plain "access denied" there is fine for bucket-scoped keys).
  **Replace keys** tries the new keys first and keeps the old ones if the test fails.
- **Create a bucket** with options: public access always blocked, default encryption (none, S3 or KMS), versioning, Object
  Lock (governance, optional default retention) and tags. Each setting is reported as `ok`, `skipped` (the server does not
  support it) or `failed`. A one-time admin key can be sent for that call; it is never stored.
- **Attach** a connection + bucket + folder to a tier. A connection cannot be deleted while a placement or any file uses it.
- **Access:** `storage.connections` (tenant) or `platform.modules.manage`, and the permission is blocked while acting as
  someone else. Platform admins reach the same operations under `/admin/tenants/{tenant}/connections`. Every change writes
  `storage.connection-created|updated|rotated|deleted` and `storage.bucket-created` (names, never keys), recording who really acted.

Least-privilege IAM policy for a connection's keys (replace `BUCKET` and `PREFIX`):

```json
{
  "Version": "2012-10-17",
  "Statement": [
    { "Effect": "Allow", "Action": ["s3:ListBucket", "s3:GetBucketLocation"], "Resource": "arn:aws:s3:::BUCKET" },
    { "Effect": "Allow", "Action": ["s3:GetObject", "s3:PutObject", "s3:DeleteObject", "s3:AbortMultipartUpload", "s3:ListBucketMultipartUploads", "s3:ListMultipartUploadParts"], "Resource": "arn:aws:s3:::BUCKET/PREFIX/*" }
  ]
}
```

Creating buckets and their settings needs more (`s3:CreateBucket`, `s3:PutBucketPublicAccessBlock`, `s3:PutEncryptionConfiguration`,
`s3:PutBucketVersioning`, `s3:PutBucketObjectLockConfiguration`, `s3:PutBucketTagging`): give those to a one-time admin key, not to
the connection.

### Quotas tree (`storage.quota.manage`)

A tenant's quota is divided down the organization: **tenant > unit > sub-unit > user**. Every write (an upload, a copy, a restored
version, an editor's save) is charged to the whole chain at once, and refused when any node on it has no room.

- **What is charged.** The logical size of every version of every file, recycle bin included until it is purged (a copy counts again).
  A file is charged to the unit its folder is bound to (`PUT /items/{id}/unit`; the nearest bound folder up the tree wins). Homes go to the
  owner's primary unit. The person who wrote is charged too, whatever the folder.
- **Allocated or Cap.** A unit's limit is `Allocated` by default: its children's limits add up to at most its own, each child's share is
  guaranteed, and what is left is the unit's *pool* (also used by files charged to the unit itself). A child may be allowed to *borrow*
  from its parent's pool. `Cap` is only a ceiling and may be overbooked. A person's limit is their own, else the nearest *default user limit* up the tree.
- **Counters** (`usage_counters`) are changed only by atomic SQL updates (`Pending += n WHERE Used + Pending + n <= limit`), so
  parallel uploads cannot pass a limit. The allocation rules above are checked from a snapshot, so a tiny overshoot is possible under
  heavy concurrency; the recount below and the over-quota alert catch it.
- **Report first, then enforce.** Counters are always kept, but limits below the tenant are refused only while enforcement is on (the
  tenant's switch, else `Storage:Quotas:Enforce`). `POST /admin/quotas/reconcile` recounts from the files and open uploads and compares
  (report only; `?correct=true` fixes the counters). A Storage admin can turn enforcement on (`PUT /admin/quotas/enforcing`) only after a corrected run.
  The sweeper also reports (it corrects only with `AutoCorrect`) every `Storage:Quotas:ReconcileInterval`, when no `OrganizationApiBaseUrl` is set
  (a background run has no caller token to read the unit tree with).
- **Who may manage.** `storage.quota.manage` granted on a unit covers its subtree; Storage admins manage everything.
- **Events** (integration events, once per level): `storage.quota-warning.v1` (80% and 95% by default, per node `WarnAt`) and `storage.quota-exceeded.v1`.
- **The organization's unit tree** is read through a small local port, `IUnitTree` (units with their paths, a person's primary unit). Its
  adapter calls Organization's local API with the caller's token, using `Organization.Contracts` 1.0.0-preview.2 (`Directory.Build.props`,
  `OrganizationPackagesVersion`). Without `Storage:Quotas:OrganizationApiBaseUrl` (or when Organization is down) the tree is empty: only the
  tenant and people have quotas. `POST /admin/quotas/sync` (the Quotas page's "Read the unit tree again") carries moved units' nodes and use
  to their new parents and hands a removed unit's folders and children to the unit above.

| Key | What it is |
| --- | --- |
| `Storage:Quotas:Enforce` | Default for tenants that did not choose (default off) |
| `Storage:Quotas:ReconcileInterval` | How often the sweeper recounts a tenant (report only; default `1.00:00:00`, `00:00:00` never) |
| `Storage:Quotas:AutoCorrect` | The sweeper's recount corrects drift too (default off) |
| `Storage:Quotas:OrganizationApiBaseUrl` | The gateway address of Organization's local API (empty: no unit tree) |
| `Storage:Quotas:UnitCache` | How long the unit tree is cached (default `00:05:00`) |

The Files page shows the bars of the listed folder under the explorer; **Storage quotas** (menu) is the admin page.

### Archive plumbing: collections, fixity and tickets

What the archive (Archiving Central) builds on; each part also works without it.

**Checksums and fixity.** `Blob.Sha256` is taken when a file is written: the upload is read back once and hashed (up to
`Storage:Fixity:HashOnWriteMaxBytes`, default 256 MiB, and only when the read-back matches the upload's size); an import takes it from
the copy. Blobs without one (older files, the office editor's saves, big uploads) are hashed by the fixity job. A checksum is never replaced:
a different value later is a failure, not a new truth. The job (a step of the processor round, per tenant) re-reads each blob every
`Storage:Fixity:Interval` (default 30 days; `00:00:00` turns hashing and verifying off), at most `Batch` blobs (20) and `MaxBytesPerRound` (1 GiB) per round.
A blob whose bytes, size or presence differ is marked (`fixityError`) and one `FixityFailed` event goes to the feed; nothing is deleted or repaired.
A blob that failed cannot be exported. `GET /fixity` (counts and the failures) and `POST /fixity/run` need `storage.lifecycle` or `storage.admin`.

**Collections and folder placement.** `FolderRole.Collection` is a system folder (no rename, move or delete from the Explorer) that may sit
under Files or under another collection. `POST /collections` makes one (`storage.lifecycle` or `storage.admin`; choosing its place needs
`storage.connections` or `platform.modules.manage`). A folder, collection or not, can have a **placement** (`PUT /folders/{id}/placement`:
connection, bucket, prefix, and the Cool and Archive places): new files written under it, uploads and imports, go there; the nearest placement above
a folder wins, then the tenant's. Files written earlier stay where they are (each blob remembers its placement), and the tenant's move
job leaves them alone. A placement cannot be removed while files live under it, a connection used by a placement cannot be deleted,
and tiers resolve per blob (a tier no placement of the file's folder configures is reported, not guessed).

**`storage.archive-read`: one file by id, nothing else.** For Archiving's service client in a publication, which is told which file to deposit and
must read it, make its export ticket and never browse. It opens exactly three routes besides `storage.access`: `GET /items/{id}` (properties and
the folder path, shown with Read attributes only), `GET /items/{id}/link` and `POST /items/{id}/export-ticket`; for those, no access-list entry is needed.
It does **not** list folders, write, rename, move, delete, share, change access lists, holds, tiers or settings, and is tenant-bound like any grant (the
token's tenant is the only one it reads). Bin, withdrawn, unscanned, fixity-broken and Deep-tier files are refused as for everyone. `storage.lifecycle`
alone still cannot read (it is for holds and tiers). It is not limited to the files a rule names (Storage does not know the rules): a stolen token can read
any file whose id it knows (ids are random GUIDs, there is no listing) and make a ticket for it, but cannot enumerate, change or remove anything.

**`storage.archive-write`: the central archive's intake, inside collections only.** For Archiving's service client in the `archive` tenant, in place of
`storage.admin`. With `storage.archive-read` (a file's link and export ticket) and `storage.lifecycle` + `storage.legal-holds` (holds, tiers, the cost
report) it covers everything the central side asks of Storage. It opens exactly these routes besides `storage.access`: `POST /collections`,
`GET /collections/by-name?name=` (find a collection of the shared files by name), `GET` and `PUT /collections/{id}/quota`, `POST /imports` and
`GET /imports/{id}`, `POST /items/delete` and `POST`, `GET`, `DELETE` of `/restores`. The use cases keep it to collections, whatever the caller's lists say:
a collection is made at the top of the shared files or inside another collection; an import goes into a collection (or a folder in one); a file is
deleted (permanent or to the bin; a held file is still kept) or restored only when it is a file inside a collection, never a folder or a collection
itself. Everywhere else (any other folder, listing, reading content, renaming, moving, sharing, access lists, settings, connections, quotas outside
collections) it is refused like any caller with no entry. **`storage.lifecycle` alone no longer skips the folder's list for an import** (it never
reached the route without `storage.access`): importing needs Create files on the folder, or `storage.archive-write` inside a collection. A stolen token of
the central client can therefore still do harm inside the archive's collections (add, delete and restore files there); it cannot touch anything else.

**Export tickets and import by ticket.** `POST /items/{id}/export-ticket` makes a signed (Data Protection), expiring
(`Storage:Exchange:TicketLifetime` 15 minutes, at most `MaxTicketLifetime` 1 hour), single-use grant for one version of a clean, not
withdrawn file: where the bytes are, size, SHA-256 and, for S3, a presigned link; optionally `forTenant`. `POST /imports` with a ticket and a folder
validates it (not expired, for this tenant, never used: a unique index on the ticket id makes a second import fail even in a race, whatever
its outcome), reserves the quota and queues a job that the processor runs:

| Source and target | How the bytes travel |
| --- | --- |
| The same host connection | S3 `CopyObject` (a multipart `UploadPartCopy` above 5 GiB), inside the provider; read back and hashed unless `Storage:Exchange:VerifyServerSideCopies` is `false` |
| Two host connections (or the module's disk) | Streamed through the module in parts |
| A connection only the source tenant has | Streamed from the ticket's link |

Whatever the way, the copy's size and SHA-256 must equal the ticket's before the file appears; if not, the copy is deleted and the job fails
(`GET /imports/{id}` says why; the quota reserved is released). A job that fails for a transient reason is tried up to 3 times.

The ticket's **link is untrusted input** (another tenant made it): it is used only when its host is the endpoint of a configured connection (the host's,
or the tenant's own) or one of `Storage:Exchange:AllowedHosts`, over http(s), without credentials in the address, never following a redirect, and
a host that matched only the Amazon wildcard must resolve to public addresses (checked when the socket connects, so a DNS answer cannot change between the
check and the use). Without a link and without a connection the target can read, the import is refused up front.

| Key | What it is |
| --- | --- |
| `Storage:Fixity:HashOnWriteMaxBytes`, `:Interval`, `:Batch`, `:MaxBytesPerRound` | See above |
| `Storage:Exchange:TicketLifetime`, `:MaxTicketLifetime` | Default and largest ticket lifetime |
| `Storage:Exchange:AllowedHosts` | Extra hosts (`host` or `host:port`) a ticket's link may name |
| `Storage:Exchange:VerifyServerSideCopies`, `:ImportBatch`, `:ImportStale` | Read-back after a server-side copy (on); imports per round (3); when a running import is taken again (10 minutes) |

The Explorer shows a collection by its name, like any folder, and has no new text; the pages for placement and import are Archiving's.

### Deep tier, restores and costs

**Deep tier.** `StorageTier.Deep` is a fourth tier after Hot, Cool and Archive, placed like them (`Storage:Default:Deep`, a tenant's, a folder's `deepConnection/deepBucket/deepPrefix`). What it means depends on the connection:

- On an **Amazon S3** connection whose `StorageClass` is `GLACIER` or `DEEP_ARCHIVE`, the bytes cannot be read until a **restore** has made a temporary copy. The mover sets `Blob.RestoreRequired`; every read path (download, share, links, office editing, export tickets, image renditions) answers `409` with the problem extension `code = "restore-required"` until a restore is ready. Fixity and relocation skip such blobs. A connection with a restore class serves only the Deep tier; a file goes to Deep only once scanned; it leaves Deep only while a restored copy can be read.
- On **MinIO**, any other S3-compatible service or the local disk, Deep is just another place (a bucket or prefix, or a bucket whose ILM rule transitions to a remote tier), read at once. A restore request on such a file is refused ("no restore needed").

`GET /providers/tiers` lists what each provider kind offers (AwsS3, MinIO, S3Compatible, Local): the tiers, their storage classes, and which need a restore. A connection or folder placement that asks for a tier or class the provider does not have is refused. This is the module's own knowledge, not a live query of the provider.

**Restores.** `POST /restores` (anyone who may read the file; `{ itemId, version?, speed?, days?, reason? }`), `GET /restores?all&activeOnly`, `DELETE /restores/{id}` (not yet ready). A request goes Requested → InProgress → Ready (readable for `days`) → Expired (or Failed, Cancelled). The processor asks the provider once per blob (the most days and fastest speed asked), polls every `Storage:Restore:PollInterval`, and when the copy is there announces `storage.restore-ready.v1` (`restoreId`, `requestedBy`, `until`) once per request. A provider that cannot be reached is tried again; a request it never accepts is failed after two days. While one request of a blob is ready, anybody who may read the file may read it.

**Costs.** The report is an *estimate*, never an invoice:

- *Usage* is a daily snapshot (one per tenant per day, taken by the processor, `POST /admin/costs/snapshot` forces one) of logical bytes per scope (tenant, unit, collection), tier and provider; every version counts, the recycle bin is included. Kept `Storage:Costs:KeepDays` (800).
- *Prices* are the tenant's editable table (`GET/PUT /admin/prices`, `DELETE /admin/prices/{provider}/{tier}`): per GB (2^30 bytes) and month, and for Deep restores per GB by speed and per 1000 requests. **Until a row is entered the module uses placeholders** (round numbers in USD, in the order of magnitude of public price lists, not quotes and not current); every report and price table built on them says so (`pricesArePlaceholders`, `notice`). Enter your contract's figures.
- *The monthly report* (`GET /admin/costs?month=yyyy-MM&by=tenant|unit|collection`; `storage.lifecycle` or `storage.admin`): for each day of the month the latest snapshot on or before it stands for it, so GB-month = sum of the days' GB / days in the month (a file kept half the month costs half). Days before the first snapshot or after today are not counted (`daysCovered`). Restores cost their size in GB at the speed's price plus a request, counted in the month the provider accepted them. Reads, egress, fees and taxes are not measured. Provider/tier pairs with no price are counted as zero and named (`unpriced`).

| Setting | Meaning |
| --- | --- |
| `Storage:Restore:DefaultDays`, `:MaxDays` | Days a restored copy stays (7; at most 30) |
| `Storage:Restore:DefaultSpeed`, `:AllowExpedited` | Bulk / Standard / Expedited (Standard; Expedited off) |
| `Storage:Restore:PollInterval`, `:Batch` | How often the provider is asked about a restore (10 minutes); requests per round (20) |
| `Storage:Costs:Snapshots`, `:KeepDays` | Daily usage snapshots (on); days kept (800) |

Pages (Files module): *Storage costs* (`files/storage-costs`) and *Restore requests* (`files/storage-restores`); the Explorer's "Previous versions" dialog shows a Deep version's restore state and a "Request restore" button.

**What is tested, and what is not.** Unit tests cover the cost maths, the provider tier rules, the restore request rules, the restore runner and the Deep-tier move rules. The integration tests run on MinIO (Docker): MinIO has no GLACIER class and no restore API, so the archive behaviour is **simulated** there: a "glacier" connection that is MinIO underneath, wrapped to report the class `GLACIER`, refuse reads until a restore has run through a test clock, and answer `GetRestore` like S3 does. The real bytes, mover, database and runner are exercised; S3's own `RestoreObject` and a real ILM transition are not (they need a real AWS account or a MinIO remote tier).

### Download links behind a gateway

On the local disk the module signs its own download links. Those handed out in JSON (`GET /items/{id}/link`, a share
link's file link and `thumbnailUrl` in listings) are absolute. Without `Storage:PublicBaseUrl` they name the host the
replica was called by, which behind a gateway such as YARP is the pool's internal one, so set it to the gateway's public
address:

```bash
Modules__Settings__storage__Storage__PublicBaseUrl=https://api.example.com
```

- It stands for everything in front of `/api/storage`, so it can carry a path prefix
  (`https://example.com/platform`); the replica's own `PathBase` is not added to it.
- `{tenant}` becomes the tenant's id: `https://{tenant}.api.example.com`. When tenants are addressed by host name, use
  it, or an address whose host names no tenant: a link opened on another tenant's host answers 404.
- It must be an absolute `http` or `https` address without a query, fragment or user name. With any other value,
  requests that make an absolute local-disk link fail, and the log names the setting.
- It changes only what links say. No forwarded header is read for it, and who may read a file is the same.
- It does not apply to presigned S3 links (a connection has its own `PublicUrl`), nor to the redirect of
  `/public/...`, which stays a path.

## Pickers for other modules

Other modules open Storage's dialogs through `IModuleDialogs` (the result is web JSON; null when cancelled). Keep the
file's id and the snapshot: names change, the id does not.

| Dialog | Parameters | Result |
| --- | --- | --- |
| `Module.Storage/pick-files` (provides `picker:asset`) | `{ multiple?, accept?: [".pdf", "image/*", "text/plain"] or "image/*,.pdf", folderId?, publicOnly? }` | `{ ids, items: [{ id, text, thumbnailUrl, url }], files: [{ id, name, size, contentType, version, folderId, publicUrl }] }` |
| `Module.Storage/pick-folder` | `{ folderId?, rights?: "create" \| "read" }` (default `create`: the caller may add files) | `{ id, name, path: [{ id, name }], publicFolder }` |
| `Module.Storage/save-file` | `{ name, text? or base64?, contentType?, folderId? }` (`text` is saved as UTF-8) | `{ id, name, size, contentType, version, folderId, replaced }` |

`pick-files` is the whole Explorer in a dialog (the Files page's component): folders, views, upload, new, rename,
move, delete, sharing, security, "open with" and search, each as the user's rights allow. The selection is the choice
(**Choose**), and opening a file that can be chosen (double-click, Enter) chooses it. Files the caller does not accept
are faded and say why. With `multiple`, files chosen in one folder stay chosen while the user looks in others.

Files that are pending or infected cannot be chosen. `publicOnly` offers only files in public folders, and `publicUrl`
is their anonymous address (null elsewhere), for published pages.

`save-file` is the save-to-folder dialog: a module that writes a file for the user (an export) hands Storage the bytes
instead of saving to the device. The user picks a folder they may add files to and may change the name. A taken name
asks first ("Replace it?"); replacing makes the file there a new version, which needs the right to change it. Storage
uploads the bytes itself, so its rights, quota and virus check apply as to any upload.

## Open with (file handlers)

The Explorer's file commands come from the platform's **"open with" registry** (`IFileHandlers`, Platform preview.21+;
guide: the platform docs, *Open with*). A module declares a **file handler** (file types, a verb, one of its dialogs, a
permission) and the Explorer offers it on the files it takes. Storage's own editors are handlers too, so other modules
open a Storage file with them the same way (`Dialogs.ShowAsync(dialog, { file: { id, name, mimeType }, verb })`).

| Handler | Verb | Files | Dialog (a window) |
|---|---|---|---|
| `Module.Storage:edit-image` "Edit image" | Edit | JPEG, PNG, WebP | `Module.Storage/image-editor` |
| `Module.Storage:focal-point` "Focal point" | Describe | JPEG, PNG, WebP | `Module.Storage/image-editor` (opens on the focal point) |
| `Module.Storage:office-view` "Open in the office editor" | View | what the office editor reports | `Module.Storage/office` |
| `Module.Storage:office-edit` "Edit in the office editor" | Edit | the same | `Module.Storage/office` |

What the Explorer offers on a file:

- **Its type**: the handler's MIME types or extensions take the file. The office editor's handlers also need the
  extension in `GET /office/capabilities` (none while the editor is off).
- **Its access list**: every handler needs Read data; an Edit handler, and Storage's own handlers that change the file
  or its renditions, Write data too. View and Edit are not offered on a file that is not virus-checked (its bytes are not
  handed out); Describe is (it writes what is known about a file, right after an upload too). The handler's dialog reads
  the file through the API, which checks again.
- **The user's permissions**: the registry leaves out handlers whose permissions the user holds none of.

How the Explorer shows them, keeping its menu as it was:

- **Open** (Enter, double-click) on one file opens its best View handler (a document: the office editor), else the file
  in a new tab as before. **Edit** (images) opens its best Edit handler (the image editor).
- Every other handler is a command of the file's context menu, grouped View, Edit, Describe. A handler whose dialog
  Open or Edit already opens is not listed again (the focal point is in the image editor's bar). A handler that takes
  several files (`Multiple`) is offered on a selection of several.
- A handler's dialog opens as a window that stays open on navigation; the folder refreshes when it closes having saved
  something (`{ changed: true }`).
- After an upload, the banner offers the best Describe handler of another module that takes all the uploaded files (never
  Storage's own: the focal point, or "Withdraw…").

Accessibility: the editors are MudTail windows (move, resize, minimise to the taskbar, maximise, keyboard, RTL) titled
with the file's name; their bars are `role="toolbar"` with a label, and "Not saved" / "Read-only" are `role="status"`.
Closing the image editor with unsaved edits asks in an in-window `role="alertdialog"` (Cancel takes the focus). The focal
point moves with the arrow keys (Shift: 10 %), is described by its instructions (`aria-describedby`), and each crop
preview is named (`role="img"`). Names people type (file names, Save as) are `dir="auto"`.

The Explorer's menu is made once, so it reads `IFileHandlers.All()` (every handler the user may use); a host without
it, or without the registry, gets Storage's own handlers only. While this module builds on platform packages older than
preview.21 it declares its handlers with a copy of the platform's attribute (`OpenWith/FileHandlerAttribute.cs`: the
server reads it by name) and reaches the registry by name (`OpenWith/HostFileHandlers.cs`); both go when the package
pin moves (see the files' notes).

## Explorer extensions for other modules

Other modules add to the Files explorer by convention, without Storage referencing them (`StorageExtensions` in
`Dialogs/StorageDialogs.cs`). Module.Media uses them for keywords and descriptions.

| Extension | How a module provides it | What the explorer does |
|---|---|---|
| File command (**obsolete**: declare a file handler) | a dialog with `Provides = ["storage:file-action"]` | adapted into a Describe handler for any file, taking several: a menu command titled by the dialog's `Title`, opened with `{ ids, folderId }` as before; a result refreshes the folder. A dialog that is also a file handler is shown once, as the handler |
| After upload (**obsolete**: declare a Describe handler with `Multiple = true`) | a dialog with `Provides = ["storage:after-upload"]` | offered in the banner after an upload when no Describe handler takes the uploaded files; opened with `{ ids, folderId }` |
| Details rows | a lookup named `file-details` (key = file id) | the listed files' ids are resolved in one request per lookup; `extra.rows` = `[{ label, value }]` in the request's language become rows of the details pane |
| Search | a dialog with `Provides = ["storage:search"]` | a button above the explorer, titled by the dialog's `Title`; opened with `{ folderId }` (the open folder); closing it with `{ fileId, folderId }` opens that folder and selects the file |

A module that is not installed, fails or that the user may not use adds nothing.

**Moving a file command to a file handler**: add
`[assembly: FileHandler("describe", "Describe…", "Module.X/describe", Verb = "describe", MimeTypes = new[] { "*/*" }, Multiple = true, Permissions = new[] { "x.access" })]`,
and let the dialog read the platform's `FileHandlerParameters` (`{ file, verb, files }`: `files` holds every file when
several were chosen) besides `{ ids, folderId }`. Keep the `Provides` while older Storage versions are deployed (they
read only that); this Explorer shows the dialog once. Details rows and search stay as they are. Arabic:
`docs/open-with.ar.md`.

## Places from other modules

A module can add a **place** to the Files explorer (Archiving's "Central archive"): a root in the places list with its own
rows, details and context-menu commands, without Storage referencing it. With no provider the page is as it was.

**Declare it.** One dialog of the module with `Provides = new[] { "storage:place" }` (`StorageExtensions.Place`). Only its
metadata is read: the dialog is never opened. The provider's key is its module id without `Module.`, in lower case
(`Module.Archiving` → `archiving`).

**Answer it.** Four endpoints in the module's own API, under `/api/{key}/explorer/`, called with the user's token and tenant
(the same gateway client as Storage's own calls). Ids are the provider's own opaque strings; Storage prefixes them (`archiving~c:5e1…`)
and strips the prefix again, so a provider never sees Storage's ids and the other way round. JSON, camelCase.

| Endpoint | Answer |
|---|---|
| `GET place` | `{ id, name, icon?, hasChildren?, menuItems?: [{ id, label, icon?, single? }] }`. Any status but 200 means "no place for this user" (not a connector, no agreement, module off): it is left out. Asked once when the page opens. |
| `GET list?folderId=&search=` | `{ folder: { id, name }, path?: [{ id, name }], commands?: [ids], items: [{ id, name, kind: "folder"\|"file", size?, contentType?, modified?, created?, hasChildren?, thumbnail?, icon?, type?, tooltip?, properties?: [{ label, value }], commands?: [ids] }] }`. `folderId` is empty for the place itself. `properties` are the details rows (a row with no value is not shown). |
| `GET children?folderId=` | `[{ id, name, hasChildren? }]`, the folders for the tree. |
| `POST command` | Body `{ command, folderId?, items: [{ id, name, kind }], args? }`; answer `{ refresh?, open?: url, toast?: { text, kind? } }`: `open` opens a link in a new window (a presigned download), `toast` shows a message, `refresh` reloads the folder, `ask: { dialog, parameters?, title? }` needs the user first (a folder to choose, a reason to write): that module dialog opens, and when it closes with a result the same command is sent again with the dialog's data as `args` (cancelled: nothing happens). A refusal is a problem-details response; its `detail` is shown to the user. |

**What the explorer shows.** The provider's rows are read-only: rename, cut, copy, move, delete, share, Security, Previous versions
and Edit are hidden on them, and the open folder takes no new folders, uploads or pastes. A row shows only the commands it lists in
`commands` (the provider's own ids, plus the built-in `open` and `download`; none listed means none shown): that is how a locked
file hides Download. The provider's menu items are hidden on Storage's own rows, and Storage's file handlers ("open with") on the
provider's. Visibility trimming is the provider's: it answers only what this caller may see.

A provider that is slow or fails while the page opens is left out for that visit; one that fails on a folder shows its message in the
explorer's panel, like a folder that cannot be listed. Tests: `tests/Module.Storage.Tests/PlaceTests.cs`.

**Links.** `GET /items/{id}/link` follows the access lists, as the bytes do, except for callers that manage the lifecycle
(`storage.lifecycle`, or a Storage admin): they need no list entry, as for export tickets, and a withdrawn, unscanned, infected or
recycled file, or one waiting for a restore, is still refused. The module-signed link it returns (`/links/{token}`, for a tab,
an `<img>` or a PDF viewer, which send no `X-Tenant`) works without a tenant in the request: the token is the authorization.
The tenant's own bucket connections are read only when there is a tenant (a link to a file in one of them is a presigned link),
so the signed route never builds the tenant's database context, which cannot exist without a tenant.

## Building

Thumbnails use SixLabors.ImageSharp 4, which needs a licence key at build time: set the `SixLaborsLicenseKey`
environment variable (a CI secret). Debug builds only warn without it; Release builds fail. Never commit the key or a
`sixlabors.lic` file.

```bash
dotnet build
dotnet test
```

The S3 tests (the S3 store and the bucket admin) start MinIO in Docker with Testcontainers
(`pgsty/minio:RELEASE.2026-08-04T00-00-00Z`, a community build of MinIO, since `minio/minio` left Docker Hub). Without Docker they are skipped locally, and fail in CI. To use a server
of your own instead:

```bash
STORAGE_TEST_S3_URL=http://localhost:9000 STORAGE_TEST_S3_ACCESS_KEY=storagetest STORAGE_TEST_S3_SECRET_KEY=<secret> dotnet test
```

The platform packages come from the soft-square-net GitHub Packages feed, which needs a token to restore even though
the packages are public: create a personal access token (classic) with `read:packages` and put it in the environment
as `GITHUB_PACKAGES_TOKEN` (`NuGet.Config` reads it). The platform version is pinned once, in `global.json`.

Tools that need the platform's source run from a checkout of
[ModularBlazor.Platform](https://github.com/soft-square-net/ModularBlazor.Platform), pointed at this repo. Re-export the
OpenAPI document (the entry project is `Web`), then regenerate the client (`nswag.json` in the Client project):

```powershell
./src/WebApi/scripts/Export-ModuleOpenApi.ps1 -Project <this repo>/src/WebApi.Modules.Storage.Web -ModuleId storage
```

Add a migration for every database provider:

```powershell
./src/WebApi/scripts/Add-Migration.ps1 -Project <this repo>/src/WebApi.Modules.Storage.Infrastructure -Name <Name> `
    -MigrationsDir Data/Migrations -Namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Migrations
```

## How it builds and ships

- It compiles against the platform's contract packages (`WebApi.Contracts`, `ModularBlazor.Abstractions`, ...) from the
  soft-square-net GitHub Packages feed. It never references platform source.
- CI packs one bundle per release: `<module>-<version>.modpkg`, a zip with `module.json`, `server/`, `client/` and
  `contracts/`. The platform's admin area installs it: server part first (tenant migrations), then the client part.
- One version for the whole bundle, set once from the git tag. Unchanged parts are skipped on install.
- An API client ships once, inside the bundle that owns the API, as a hidden client module.

| Part | Project | Installed on |
| --- | --- | --- |
| server | `WebApi.Modules.Storage.Web` (its build output, zipped: every server layer plus the private Mediator, Ardalis.Result and AWS SDK) | Host Modules (`/host-modules`) |
| client, hidden | `WebApi.Modules.Storage.Client` | Client Modules (`/client-modules`), first |
| client | `Module.Storage`: menu item "Files", the page `/files` (`?folder={id}` opens a folder) | Client Modules, after the API client |
| client | `Module.Storage.Shares`: no menu item, the page `/s/{tenant}/{token}`, layout `public`, no sign-in | Client Modules, after the API client |

`Module.Storage` lists the API client in its `Dependencies` and references it with `Private="false"`, so its output
holds only `soft.square.net.Module.Storage.dll`. The API client does not require sign-in itself (`RequiresAuth = false`),
so the anonymous Shared links module can load it; its endpoints still need a token, except the anonymous ones above. Each build also copies both client parts to `playground/out/client`.

### The Explorer

The page creates MudTail's `explorer` (from the UI.MudTail runtime) and answers its questions from the API: the
places (My files, Files), folder listings and the tree, in-place renames, image previews (short-lived inline links), and
the commands. Uploads go chunk by chunk (the chunk size the API sets; each chunk read from the browser), a taken name
gets a number (`KeepBoth`), and a picked folder keeps its structure. The rights the API returns become the explorer's
deny lists, so refused commands are greyed out: renaming, moving and deleting need `Delete` on the item or
`DeleteChildren` on its folder; New folder needs `CreateFolders`, uploads `CreateFiles`. Search filters the open
folder. Pinned folders (Quick access) are kept in the browser.

**Security** (a file's or folder's "Show more options" menu, or the command bar for the open folder; needs Read
permissions, and Change permissions to change anything) is the Windows dialog: *Permissions* lists each user, group,
"Everyone", permission holders and CREATOR OWNER with the presets (Full control, Modify, Read & execute, Read, Write,
Share) to allow or deny; inherited ones are greyed. *Advanced* shows the owner (take ownership, or give it: Storage
admins), every entry with where it is inherited from and what it applies to (this folder only, subfolders and files,
files only, ... and "only items directly in this folder"), lets you add or edit entries with the individual NTFS rights,
and disables inheritance (converting the inherited entries, or removing them). Changes are sent on Apply / OK with the
version that was read, so a concurrent change is refused rather than overwritten. *Effective access* shows what one
person may do with the item through all their entries, groups and grants.

**Edit** (an image's context menu: JPEG, PNG or WebP, clean, for those who may write the file) opens MudTail's image
editor in a window (the `Module.Storage/image-editor` dialog, see "Open with"; crop, rotate, straighten, adjustments, filters, drawing and text). *Save* stores the result as a new version
of the same file (the old one stays in Previous versions; links and pickers keep working), *Save as a copy* as a new
file next to it. Both are ordinary uploads, so quotas and the virus scan apply; the thumbnail is remade.
*Focal point* (in the editor's bar) shows the image: a click (or the arrow keys) sets the point every crop keeps in
view, the previews show the five crops as they will be served, and *Save focal point* stores it (Write attributes;
the image's rendition URLs get a new version). *Reset to the centre* removes it. A new version of the file keeps the
point; a copy takes it along.

**Share** (a file's or folder's context menu, or the command bar, for those with the `Share` right) opens the Share
dialog: add people by name or email with view or edit access, change or remove it; create links (each is copied when
made) and remove them; make a folder public, or copy a file's public address when it is in a public folder.
**Shared with me** is a place in the navigation pane listing what others shared with the caller by name.

Images show their **thumbnails** in the large icon views, and a file that is waiting for the virus check or infected
says so in the details pane; it cannot be opened, downloaded or shared until it is clean.

The **Recycle bin** is a place in the navigation pane: Date modified is when the item was deleted; Restore puts the
selection back, Delete purges it, and Empty recycle bin purges everything the caller can see, each after asking.
Shift+Delete anywhere skips the bin (after asking). **Previous versions** (a file's context menu) lists every kept
version: open one in a new tab, restore it (it becomes a new current version) or delete it.

## Developing

`playground/` is a small Aspire AppHost: PostgreSQL, MinIO, the identity service, one WebApi and the Blazor client,
with this module in it. It builds the platform from source, from a
[ModularBlazor.Platform](https://github.com/soft-square-net/ModularBlazor.Platform) checkout next to this repo
(`<workspace>/Platform`; another location: `-p:PlatformRoot=<path>/`). It uses the platform lab's ports (identity 5090,
API 5080, client 5070), so stop the Hybird lab first.

| Profile | What it does |
| --- | --- |
| `dev` (default) | The WebApi loads the module and its client parts straight from their build output (`Modules:Local`, `ClientModules:Local`; Development only). Rebuild, restart the `webapi` resource |
| `install` | The platform starts without the module; every build zips it to `playground/out/storage.zip`, to upload on http://localhost:5070/host-modules and activate |

```bash
dotnet run --project playground --launch-profile dev
```

The Files page needs a platform with MudTail's explorer (until `feat/mudtail-explorer` is merged, point PlatformRoot at
a checkout of that branch: `dotnet run --project playground -p:PlatformRoot=<that checkout>/`). Sign in on
http://localhost:5070 as an `acme` account and open Files.

In Development the platform seeds the tenants `acme` and `globex`; call the API with the header `X-Tenant: acme`. The
playground grants, through `Access:DevGrants` (Development only, by email):

| Account | Storage permissions in `acme` |
| --- | --- |
| `acme-admin@modular.local` | `storage.*`: bypasses the access lists, manages groups |
| `editor@modular.local` | `storage.access`: a plain user, to try the access lists with two people |

Blobs go to MinIO, bucket `storage` (console http://localhost:9001, user `playground`, password: the parameter
`minio-password` in the dashboard); with `Playground:Blobs=local` they stay on the disk in `playground/.data/blobs`,
where files written before phase 2 also stay.

The MinIO image is pinned to `minio/minio:RELEASE.2025-09-07T16-13-09Z`. MinIO removed its images from Docker Hub (and
`quay.io/minio/minio` refuses anonymous pulls), so that tag can no longer be pulled: it has to be in the local Docker
already. A machine that has that release under another tag can name it, e.g.
`docker tag minio/minio:latest minio/minio:RELEASE.2025-09-07T16-13-09Z` (check first with
`docker run --rm minio/minio:latest --version`). Without it, use `Playground:Blobs=local`.

Data stays in the Docker volumes `storage-playground-data` and
`storage-playground-minio`, and in `playground/.data`. The playground is not in `ModularBlazor.Module.Storage.slnx`: CI builds the module without a
platform checkout.

## Branches

Trunk-based: `main` always produces an installable bundle; short-lived `feat/...` and `fix/...` branches; a release
is a tag such as `v1.2.0`.
