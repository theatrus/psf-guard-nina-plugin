# PSF Guard remote sync protocol v1

This document pins the client contract used by the N.I.N.A. plugin. It follows
PSF Guard's data-transfer design: the wire format is versioned and moves
logical rows, never a live SQLite file.

The Target Scheduler database contract comes from Tom Palmer (@tcpalmer) and
contributors' [MPL-2.0 project](https://github.com/tcpalmer/nina.plugin.targetscheduler).
Our compatibility layer and fixture schemas follow its table relationships,
grading meanings, progress counters, and flat-history behavior. See
[third-party notices](../THIRD-PARTY-NOTICES.txt) for attribution and database
license details. Target Scheduler assemblies are not bundled; the shipped
SQLite engine and ADO.NET provider are public domain. These software notices
do not relicense users' catalog or image data.

## Transport

- Base path: `/api/sync/v1`
- Authentication: `Authorization: Bearer <per-database remote API key>`
- Production transport: HTTPS
- Plain HTTP is permitted only for loopback development.
- Request and response media type: `application/json`
- Responses may be direct resources or PSF Guard's standard
  `{"success":true,"data":...}` envelope.

Each key identifies exactly one configured database. The same key can
authenticate database sync and image ingest; image ingest remains separately
disabled until the database setting enables it.

### Plugin version and capabilities

The plugin sends two headers with every request:

| Header | Value |
|---|---|
| `X-PSF-Guard-Plugin-Version` | The release version, such as `0.4.0.20`. A local build sends `0.1.0.0`. |
| `X-PSF-Guard-Plugin-Capabilities` | What the plugin supports, comma-separated. |

A server matches its behavior to the capability list, not to the version, and
treats a request without the header as coming from an older plugin. The
version is for logs. Current plugin capabilities:

- `waiting_profile_v1`: the plugin writes rows on PSF Guard's waiting profile
  into the profile it runs in. See **Rows waiting for a profile**.

The plugin does not list a capability for sequence status. It sends reports
only to a server that lists `sequence_status_v1`; see **Sequence Status**.

In the other direction, `GET /capabilities` returns the server's
`product_version` and its own `capabilities` list. The plugin shows the version
on **Test connection** and gates optional request fields on the list.

## Capabilities

```http
GET /api/sync/v1/capabilities
```

```json
{
  "protocol_version": 1,
  "product": "psf-guard",
  "product_version": "0.6.0",
  "capabilities": ["merge", "push_planning", "push_grades", "preview_apply", "preview_refresh", "async_preview_jobs", "exports", "image_upload", "project_tombstones_v1", "template_tombstones_v1", "waiting_profile_v1"],
  "catalogs": [
    {
      "id": "review",
      "name": "Review catalog",
      "readable": true,
      "writable": true
    }
  ]
}
```

## Push Preview

```http
POST /api/sync/v1/previews
Idempotency-Key: <bundle UUID>
Prefer: respond-async
```

```json
{
  "protocol_version": 1,
  "catalog_id": "review",
  "operation": "merge",
  "bundle": {
    "protocol_version": 1,
    "bundle_id": "22fe08e4-3691-4c04-b735-c8f89d2752a8",
    "created_at_utc": "2026-07-24T05:00:00Z",
    "operation": "merge",
    "source": {
      "id": "nina-target-scheduler-a8c69ba40328",
      "product": "N.I.N.A. Target Scheduler",
      "product_version": "5.9.6.0",
      "schema_version": 23
    },
    "tables": {},
    "payload_sha256": "<lowercase hex>"
  }
}
```

Supported operations:

- `merge`: scheduler structure plus captures and optional thumbnails
- `push_planning`: projects, targets, templates, plans, and rule weights
- `push_grades`: acquired-image GUID, grade, and reject reason

The server validates the protocol version, token scope, catalog scope, row
limits, expanded size, and required columns before creating a preview. The
payload digest is advisory because independent JSON implementations do not
share one canonical byte encoding.

An async-capable server returns `202 Accepted` immediately:

```json
{"job_id":"job-opaque-id","state":"running","phase":"materializing"}
```

The plugin polls `GET /api/sync/v1/jobs/{job_id}` until the job returns either
`state: "ready"` with its `preview`, or `state: "failed"` with an error. Older
servers may ignore `Prefer` and return the ready preview synchronously. A retry
with the same idempotency key returns the same retained job.

PSF Guard #353 reports `phase: "materializing"` while it stages the bundle and
`phase: "comparing"` while it builds the dry-run result. Older servers omit it.

```json
{
  "preview_id": "preview-opaque-id",
  "state": "ready",
  "expires_at": "2026-07-24T05:30:00Z",
  "summary": {
    "inserted": 1,
    "updated": 0,
    "skipped": 0
  }
}
```

Preview inspection and apply:

```http
GET  /api/sync/v1/previews/{preview_id}
POST /api/sync/v1/previews/{preview_id}/apply
POST /api/sync/v1/previews/{preview_id}/refresh
```

Apply is one-use and must use the frozen source bundle reviewed by the preview.
If relevant destination rows changed, it returns `409 Conflict` and makes no
writes. Refresh recalculates the kept preview against the current destination
without uploading its bundle again.

## Pull Export

```http
POST /api/sync/v1/exports
```

```json
{
  "protocol_version": 1,
  "catalog_id": "review",
  "operation": "merge",
  "reviewed_only": false,
  "include_thumbnails": false,
  "include_project_tombstones": true,
  "include_template_tombstones": true
}
```

For a full `merge` export, `include_thumbnails` defaults to `false` on PSF Guard
versions that implement the option. An older server may ignore the field and
return `imagedata`, so the plugin verifies that the returned merge bundle is
thumbnail-free before applying it locally.

`include_project_tombstones` defaults to `false`. The plugin sends it, set to
`true`, only on `push_planning` and `merge` exports and only when the server's
capabilities include `project_tombstones_v1`. Otherwise the request leaves the
field out, so a server without the capability never sees it. The plugin reads
the capabilities once per pull: a merge pull reuses the round-trip check, and
a planning pull reads them before its export. See
[Deleted projects](#deleted-projects).

`include_template_tombstones` works the same way for `template_tombstones_v1`:
it defaults to `false`, and the plugin sends it as `true` on `push_planning`
and `merge` exports only when the server advertises that capability. The
plugin asks for each table on its own, so a server may advertise one
capability without the other. See
[Deleted exposure templates](#deleted-exposure-templates).

The server may return a ready export immediately:

```json
{
  "export_id": "export-opaque-id",
  "state": "ready",
  "bundle": {}
}
```

Or it may return `state: "queued"` / `state: "running"`. The client polls:

```http
GET /api/sync/v1/exports/{export_id}
```

until `ready` or `failed`.

The plugin accepts these export operations:

- `push_planning` for a local planning apply
- `push_grades` for a local grade apply
- `merge` for a transactional full-catalog apply; the bundle must contain the
  planning and `acquiredimage` tables and must not contain `imagedata`

Catalog bundles do not accept remote SQL, table names outside the allowlist,
or an arbitrary local database path. The only deletes a bundle can cause are
the deleted-project rule below, limited to projects that its
`psf_guard_removed_project` table lists, the deleted-template rule, limited to
templates that its `psf_guard_removed_template` table lists, and the merge of
repeated templates. Flat coverage uses the separate guarded protocol below,
not the GUID-keyed bundle merge.

## Deleted Projects

PSF Guard can delete a project from a catalog. It keeps a tombstone so later
syncs and imports do not bring the project back, and a user can later allow
the project back. Servers that implement this advertise `project_tombstones_v1`.

When the export request sets `include_project_tombstones: true`, `push_planning`
and `merge` bundles carry an optional table `psf_guard_removed_project` with
one row per project deleted in that catalog:

| Column | Type | Meaning |
|---|---|---|
| `project_guid` | TEXT | Target Scheduler GUID of the deleted project; required |
| `name` | TEXT | Project name, used in messages; required column, may be NULL |
| `removed_at` | INTEGER | Unix seconds when the project was deleted; optional |
| `allowed_back_at` | INTEGER | Unix seconds when it was allowed back, or NULL; optional |

The plugin applies a row as a deletion only when `allowed_back_at` is absent
or NULL. A row with a value describes a project that was allowed back; it is
for PSF Guard peers, and the plugin ignores it. A server without the
`allowed_back_at` column sends only standing deletions. The plugin ignores any
other columns.

The plugin validates the table before it opens the Target Scheduler database.
It refuses the whole bundle, and writes nothing, when the `project_guid` or
`name` column is missing. A row whose `project_guid` is null, not text, or not
a valid non-empty GUID is skipped; the apply result counts it and reports that
it was skipped. The other rows still apply. A bundle without the table
applies exactly as before.

Inside the planning or merge apply transaction, the plugin first applies the
planning rows and, for a merge, the captured images. Targets moving into live
projects keep their existing local IDs, flat history, exposure order and
filter cadence. It then handles each standing deletion:

1. It matches the GUID against `project.guid` case-insensitively, ignoring
   surrounding spaces. A GUID that matches no project changes nothing.
2. When the bundle's own `project` table contains the GUID, the project is
   live in PSF Guard. The plugin keeps it and reports it as kept because it is
   live in PSF Guard.
3. When more than one project has the GUID, it keeps them all.
4. When a target still under the project appears in the incoming bundle, a
   move could not be applied safely. The plugin keeps the former project and
   its remaining targets and reports the conflict.
5. When Target Scheduler has acquired images for the project, either rows with
   its `projectId` or rows on any of its targets, it keeps the project. The
   apply result lists the project and the number of images.
6. Otherwise it deletes the project's rows, child first, probing optional
   tables and columns: for each target `overrideexposureorderitem`,
   `filtercadenceitem`, `flathistory` and `exposureplan`; then `target`; then
   `ruleweight`; then any PSF Guard records in the file keyed by the targets'
   GUIDs (`psf_guard_director_target`, `psf_guard_director_plan`,
   `psf_guard_collaboration_plan`, `psf_guard_scheduler_flat_history`) or by
   the project's GUID (`psf_guard_director_target`,
   `psf_guard_director_project`); then `project`. Exposure templates belong
   to the profile and stay, unless the bundle also lists them as deleted
   templates.

### Rows waiting for a profile

PSF Guard cannot tell which N.I.N.A. profile is open, so it gives a project it
adds the profile ID `00000000-0000-4000-8000-505346475244`. No N.I.N.A. profile
has this ID. It appears on `project`, `exposuretemplate`, `exposureplan` and
`acquiredimage` rows in planning and merge bundles. The plugin writes those
rows as follows:

- A new project goes into the profile the plugin runs in.
- A new plan or image goes into its project's profile, so a project placed
  before the user switched profiles keeps its plans together. When the project
  is waiting too, the row goes into the running profile.
- A waiting template goes into the profile of each plan that uses it. When that
  profile has a template with the same filter, gain, offset, binning and readout
  mode, the plan uses it. Otherwise the plugin adds a copy. The first copy keeps
  PSF Guard's GUID, so later pulls update it in place; a copy in a second
  profile gets a new GUID. Every pull resolves the template in its plan's final
  profile, including when another profile already has the original GUID. An
  edit matched by GUID updates only the copy in that plan's profile. Templates
  no plan uses are not written.
- A row Target Scheduler already holds keeps its profile, so switching profiles
  between pulls does not move a project. A row an older plugin wrote with the
  waiting ID moves to the running profile.

When a waiting plan references a template explicitly assigned to another
profile, Sync keeps the source template and uses an identical template in the
plan's profile, or creates a copy there. Existing installations repair the
reference the next time they pull that plan.

Explicit profile IDs otherwise apply as received unless the user moved the
project in Sync settings. The local catalog records that choice by project
row ID and GUID. Both planning and merge pulls use it for the project, its
plans and incoming images. A move also updates the profile on existing images
and target flat history. Target, plan and image IDs stay stable. The local
placement table is outside the catalog bundle.

A server that may send waiting rows advertises `waiting_profile_v1`. It sends
them as they are only to a plugin that lists `waiting_profile_v1` in
`X-PSF-Guard-Plugin-Capabilities`. For any other client, the server first gives
them a real profile: the one the plugin last reported with its star-detection
settings, else the catalog's only profile. When it knows neither, it sends them
unchanged, and N.I.N.A. hides them until the plugin is updated.

### Exposure templates a pull writes

Target Scheduler lists every template a profile has, so a planning or merge
pull must not add a second copy of a template the file already has.

- After applying incoming template edits, the plugin merges the running
  profile's templates that repeat one another: the same name and filter (without case or surrounding
  spaces) and every other column but `Id` and `guid` equal, with a gain,
  offset or readout mode that is `NULL` or below zero read as -1 and a
  binning below one read as one. Each copy's exposure plans move to the
  template kept, and the copy is deleted. The template kept is one whose
  GUID the bundle has, then the one most plans use, then the oldest. When
  the plugin cannot tell which profile is running, it merges every
  profile's. Older plugins added such copies when two databases had given
  one template different GUIDs. GUIDs shared by multiple local templates are
  left ambiguous, even when their settings match; merging cannot make them
  eligible for a deletion record. Incoming plan references are remapped to
  the surviving template in the same transaction.
- A template whose GUID the file lacks takes the oldest template in its
  profile that is identical to it in every other column, read the same
  way, and gives it the bundle's GUID, so later pulls match it by GUID.
  When another row of the bundle has that template's GUID, or took it
  earlier in the same pull, this row only maps to it. A template that
  differs in any setting is never rewritten: the row is inserted. Existing
  GUIDs are updated before twin matching, so bundle row order cannot match
  stale settings. A bundle missing a destination template setting cannot
  prove an identical twin and therefore does not take over that row.
- A waiting template placed in a profile reads camera defaults the same
  way when it looks for the profile's template with the same filter and
  settings.

The apply result reports `TemplatesMerged`, and the plugin adds a sentence
about them to the pull's status line.

### Which rows a push carries

Each N.I.N.A. profile pairs with its own PSF Guard catalog, so merge, planning
and grade bundles carry only the running profile's projects. Rows still on the
waiting ID stay out: the plugin places waiting rows as it pulls, so any left in
the file came from an older plugin, perhaps for another profile's catalog. The
next pull from their own catalog places them. The plugin compares profile IDs
without regard to case.

- `project` rows match by `profileId`.
- `target` and `ruleweight` rows follow their project, and `exposureplan` rows
  follow their target.
- `acquiredimage` and `imagedata` rows match by the image's `profileId` or
  follow its project, so grades of frames whose project was deleted still go
  out.
- `exposuretemplate` rows match by `profileId`, plus any template a carried
  plan uses.
- A current-target reconcile looks for the target only in those projects.
- A capture bundle carries the captured image's rows whatever their profile.

When the plugin cannot tell which profile is running, a bundle carries every
row in the file. PSF Guard never deletes rows a bundle leaves out.

Image-ownership checks use one grouped scan for all candidate projects, not a
separate capture-history scan per deletion. A frame counts toward both
projects when its direct project and target ownership differ, but only once
when both links name the same project. All upserts and deletions commit
together; a deletion failure rolls back target moves and other updates too.

The apply result reports `ProjectsDeleted`, `ProjectsKept`,
`ProjectRowsSkipped`, `TemplatesMerged` and one message per project or skipped-row group, next to
the inserted, updated, unchanged and skipped counts.

## Deleted Exposure Templates

PSF Guard can delete an exposure template from a catalog. Servers that
implement this advertise `template_tombstones_v1`.

When the export request sets `include_template_tombstones: true`,
`push_planning` and `merge` bundles carry an optional table
`psf_guard_removed_template` with one row per template deleted in that
catalog:

| Column | Type | Meaning |
|---|---|---|
| `template_guid` | TEXT | Target Scheduler GUID of the deleted template; required |
| `name` | TEXT | Template name, used in messages; required column, may be NULL |
| `removed_at` | INTEGER | Unix seconds when the template was deleted; optional |

The plugin ignores any other columns. A bundle without the table deletes no
templates. The plugin never sends this table: Target Scheduler keeps no
record of deleted templates.

The plugin validates the table before it opens the Target Scheduler database.
It refuses the whole bundle, and writes nothing, when the `template_guid` or
`name` column is missing. A row whose `template_guid` is null, not text, or
not a valid non-empty GUID is skipped; the apply result counts it and reports
that it was skipped. The other rows still apply.

Inside the planning or merge apply transaction, the plugin handles deleted
templates last: after the planning rows, the captured images of a merge, and
any deleted projects. A plan that the bundle moved to another template, or a
plan of a deleted project, no longer counts against its old template. For each
row, the plugin:

1. Skips it when the bundle's own `exposuretemplate` table has the GUID. The
   template is live in PSF Guard.
2. Matches the GUID against `exposuretemplate.guid` case-insensitively,
   ignoring surrounding spaces. A GUID that matches no template changes
   nothing.
3. Keeps every match, and reports it, when more than one template has the
   GUID.
4. Keeps the template, and reports how many exposure plans use it, when any
   `exposureplan` row has its `Id` in `exposureTemplateId`.
5. Otherwise deletes the `exposuretemplate` row. No other row changes.

The apply result reports `TemplatesDeleted`, `TemplatesKept`,
`TemplateRowsSkipped` and one message for each template, and the plugin adds a
sentence about them to the pull's status line.

## Refused Uploads

A server with `project_tombstones_v1` refuses some image uploads with
`410 Gone` and its standard error envelope, `{"success":false,"error":"..."}`.
It does this for a file whose project was deleted from that catalog, and for a
file it removed as a reject. The error message explains the reason and how to
undo it in PSF Guard, for example by allowing the project back or restoring
the reject.

The plugin treats `410` from the upload endpoint as a refusal, not a failure:

- It does not retry the upload and does not mark the job blocked.
- It reports `PSF Guard refused <file>: <server message>` in the status line
  and the N.I.N.A. log.
- It moves the job into the queue's `refused` folder. The background worker
  reads only the queue's top folder, so held jobs cost nothing on later queue
  passes.
- The plugin settings show how many uploads are held for the current
  destination. **Retry refused uploads** moves them back into the queue.
  Undo the deletion in PSF Guard first; otherwise the server refuses the file
  again. **Forget refused uploads** deletes the held queue records; the image
  files stay on disk. **Retry blocked** does not touch refused uploads.
- A combined capture job whose scheduler phase already applied keeps its
  applied receipt. Re-queueing it repeats only the upload, and the queue
  reports the applied scheduler phase once. Forgetting it leaves the applied
  Target Scheduler row in PSF Guard.
- A sequence upload trigger without deferral reports the refusal and lets the
  sequence continue.

Older servers never answer `410` for an upload.

## Flat Coverage

Servers advertise `flat_history_v1` when the paired catalog supports it. All
three endpoints use the same per-database bearer credential and reject a
different `catalog_id`. Requests carry `protocol_version: 1`, `catalog_id`, and
`origin_id`; responses echo the catalog and origin, which the plugin validates
before modifying the local database.

```http
POST /api/sync/v1/flat-history/snapshot
POST /api/sync/v1/flat-history/pending
POST /api/sync/v1/flat-history/acknowledge
```

Snapshot adds `source_name` (a display label, not a local path) and `records`.
Each record has `source_row_id`, `fingerprint`, nullable `target_guid` and
`target_name`, `profile_id`, `light_session_date`, `light_session_id`,
`flats_taken_date`, `flats_type`, `filter_name`, `gain`, `offset`, `bin`,
`readout_mode`, `rotation`, and `roi`. Optional native values remain nullable.
The response adds `received`. Snapshots are upserts in batches of at most 1,000
records; an empty snapshot is allowed. Absence from a snapshot is never a
deletion or an invalidation.

The plugin generates a random persistent origin UUID per local scheduler
database path. A row's SHA-256 fingerprint covers all native columns and SQLite
values plus its resolved target GUID. The server treats it as an opaque
64-character lowercase hexadecimal token, not a cross-language JSON checksum.
Identity is `(origin_id, source_row_id, fingerprint)`; a reused SQLite ID or
changed row creates a different incarnation. Server invalidations remain tied
to the old incarnation across repeated or stale snapshots.

Pending requests optionally add `target_guid`, resolved from the exact target
GUID in the target-reconcile bundle. Responses add up to 1,000 `decisions`, each
with `record_id`, `source_row_id`, `fingerprint`, nullable `target_guid`, and
`reason`. Only an explicit invalidation produces a decision. The plugin checks
the current local origin, row values, and target GUID inside a short SQLite
transaction before deleting that one `flathistory` row. Missing rows are already
absent; changed rows are conflicts and remain untouched.

Acknowledge adds `results`: each result repeats `record_id`, `source_row_id`,
and `fingerprint`, with `status` equal to `removed`, `absent`, or `conflict`, and
optional `detail`. The response adds `acknowledged`. Acknowledgments are
idempotent and retained for audit. A lost acknowledgment retries as `absent`
when the original row is gone; a reused ID retries as `conflict`. The plugin
drains bounded batches and rejects repeated or out-of-target decisions.

Grade pulls and applied reconciles perform this exchange after the catalog
operation. Applying a saved reconcile preview also performs it, preserving the
original target GUID scope. Preview-only operations and per-image pushes do
not delete history. Flat coverage does not require a full catalog round trip.
Partial completion is reported if the catalog committed but this stage failed.
Servers without the capability leave ordinary catalog sync available and
produce an upgrade advisory.

No calibration file, acquired-image row, or generated master is deleted by
this exchange. Target Scheduler has no individual flat-file link or rejection
flag in `flathistory`. Equivalent and duplicate coverage records must be
explicitly selected; invalidating one does not imply deleting the others.

### Local Conformance

`FlatHistoryLiveConformanceTests` exercises the actual server's snapshot,
invalidation, grade pull, and applied-reconcile flow. It mutates an isolated
loopback catalog; do not point it at the user's database registry. Start PSF
Guard with a disposable registry and catalog, enable database management and
remote sync, then set `PSF_GUARD_FLAT_HISTORY_LIVE_URL` (with a trailing slash),
`PSF_GUARD_FLAT_HISTORY_LIVE_API_KEY`, and
`PSF_GUARD_FLAT_HISTORY_LIVE_CATALOG_ID` for that test process. UI mutations use
the isolated server's local unauthenticated management mode. The test refuses
non-loopback hosts and runs only when all three variables are present.

```powershell
dotnet test tests\PsfGuard.Nina.Sync.Tests\PsfGuard.Nina.Sync.Tests.csproj `
  --configuration Release --filter FullyQualifiedName~FlatHistoryLiveConformanceTests
```

## Bundle Values

Every table carries ordered column metadata and ordered rows. Each SQLite value
is explicit:

```json
{"kind":"null"}
{"kind":"integer","value":"42"}
{"kind":"real","value":"1.25"}
{"kind":"text","value":"M 31"}
{"kind":"blob","value":"AQID"}
```

Integer and real values use invariant strings to avoid JSON number precision
loss. Blob values are base64. `payload_sha256`, when present, is a courtesy
checksum over the producer's compact JSON with that field omitted. It is not a
credential and receivers do not require their own serialization to reproduce
it.

## Direct Image Upload

```http
POST /api/db/{catalog_id}/images/upload
Authorization: Bearer <per-database remote API key>
X-PSF-Guard-Database-ID: <catalog_id>
X-Content-SHA256: <lowercase SHA-256>
Content-Type: multipart/form-data

image=@capture.fits
```

The plugin hashes and streams the file from its durable background queue.
PSF Guard accepts readable FITS or XISF lights, bias frames, darks, dark-flats,
and flats, publishes without overwriting a different file, and imports through
its normal one-frame importer. Lights resolve through the target and
exposure-plan catalog. Calibration frames enter PSF Guard's calibration tables
and never enter Target Scheduler's `acquiredimage` table. Repeating the same
basename and digest is idempotent.

## Star-Detection Settings

PSF Guard's quality scan reproduces N.I.N.A.'s recorded star count and HFR
only when it knows the rig's star-detection settings. FITS headers do not
record them, so the plugin sends them from the active profile.

Servers advertise `star_detection_profile_v1` when they accept these
settings. Before each send, the plugin reads `/api/sync/v1/capabilities` and
sends nothing to a server that does not list it.

```http
POST /api/sync/v1/star-detection/profile
Authorization: Bearer <per-database remote API key>
Content-Type: application/json
```

```json
{
  "protocol_version": 1,
  "catalog_id": "review",
  "profile_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
  "profile_name": "C925",
  "captured_at": "2026-11-02T21:00:00+00:00",
  "nina_version": "3.2.0.9001",
  "hocus_focus_version": "2.4.0.0",
  "settings": {
    "star_detector": "hocus_focus",
    "star_sensitivity": "high",
    "noise_reduction": "none",
    "auto_stretch_factor": 0.2,
    "black_clipping": -2.8,
    "autofocus_inner_crop_ratio": 1,
    "autofocus_outer_crop_ratio": 1,
    "autofocus_brightest_stars": 30,
    "focal_length_mm": 2350,
    "pixel_size_um": 3.76,
    "hocus_focus": {
      "BrightnessSensitivity": 1.2000000000000002,
      "MinStarBoundingBoxSize": 6,
      "NoiseReductionRadius": 4,
      "Simple_FocusRange": "WideRange",
      "Simple_PixelScale": "LongFocalLength",
      "StructureLayers": 6,
      "UseAdvanced": true
    }
  }
}
```

- `catalog_id` is the paired catalog. The server refuses a different one.
- `captured_at` is the UTC time the plugin read the settings. The server
  applies them to frames captured from then on.
- `hocus_focus_version` is the loaded Hocus Focus assembly version, or null
  when Hocus Focus is not loaded.
- `settings` has the shape of PSF Guard's `ProfileSettings`, which also holds
  settings read from an imported `.profile` file. The server refuses unknown
  fields.
- `star_detector` is `nina` for N.I.N.A.'s built-in detector, `hocus_focus`
  for Hocus Focus, or the full type name of another selected `IStarDetection`.
- `star_sensitivity` and `noise_reduction` are N.I.N.A.'s enum names in lower
  case.
- The plugin leaves out a number the server would refuse, and the server uses
  N.I.N.A.'s default instead. It leaves out `focal_length_mm` and
  `pixel_size_um` unless they are positive, a crop ratio outside (0, 1], and
  any value that is not finite.
- `hocus_focus` lists the keys that Hocus Focus's block in the profile stores,
  read from an allowlist of its detection and measurement settings that
  matches the server's. Values keep their stored kind: boolean, number, or
  string. The plugin leaves out a key whose value is null, not finite, or a
  string longer than 16,384 characters. A key left out takes Hocus Focus's
  default on the server. The plugin never reads other keys, such as save paths
  or autofocus history, or other plugins' blocks.

**Send star-detection settings to PSF Guard**, in the plugin's Connection
settings, controls this exchange. It is on by default and does not depend on
profile automation. While it is off, the plugin neither reads nor sends the
settings and makes no checks. Turning it back on sends the current settings
once, even when the server already has them.

While it is on and the active profile is paired, the plugin sends after
N.I.N.A. starts, after pairing, after a profile switch, and when the settings
change. It reacts to N.I.N.A.'s change events and also checks once a minute.
It sends only when the settings, apart from `captured_at`, differ from the
last ones the same server and catalog accepted in this N.I.N.A. session.

The server refuses bodies over 64 KiB and answers in its standard envelope:

```json
{"success": true, "data": {"profile_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "stored": true}}
```

The acknowledgement must name the same `profile_id` as the request and include
an explicit boolean `stored`. A missing or mismatched acknowledgement is a
failed send and retries with backoff.

`stored` is false when the profile already had these settings in effect. The
plugin treats both answers as accepted.

`400` or `422` means the server refused the settings as invalid: `400` from
its checks, `422` when the body does not match the request type. The plugin
does not send the same settings again; it sends once they change. `403` means the token
does not belong to `catalog_id`; the plugin retries it like other failures,
and pairing again fixes it.

Any other failure is retried after 30 seconds, doubling up to 30 minutes. A
server without `star_detection_profile_v1`, or one that answers `404` or
`405`, does not accept these settings. The plugin then waits six hours before asking
that catalog again, or until the option is turned off and on. The sender runs
in the background and never blocks or fails an exposure.

## Sequence Status

The plugin reports what N.I.N.A.'s Advanced Sequencer is doing, so PSF
Guard's Live page can show it. The PSF Guard Director plugin sends a simpler
form of this report to its own route.

Servers advertise `sequence_status_v1` when they accept reports. The plugin
sends no report to a server that does not list it, so an older server never
sees this route. The plugin reads `/api/sync/v1/capabilities` before its first
report to each server and catalog, and again after pairing or a server change.
It reads only the `capabilities` list, ignores other fields and any entry that
is not a string, and treats an answer without that list as unreadable.

- The list lacks `sequence_status_v1`: the plugin sends nothing and asks again
  when the next sequence starts.
- The check or a report gets `404`, `405`, or a body the plugin cannot read:
  the plugin turns reports off for that server and catalog.
- The check or a report times out, loses its connection, or gets `5xx`, `401`,
  `403` or `400`: the plugin waits 15 seconds and tries again, so a link that
  drops while a sequence starts does not stop reports for the night.

Reports stay off until you pair again, change the server or profile, or
restart N.I.N.A. The plugin logs this once, at info level, and shows no error
or notification.

```http
POST /api/sync/v1/sequence-status
Authorization: Bearer <per-database remote API key>
Content-Type: application/json
```

```json
{
  "session_id": "0f0c6f1e-6a43-4f43-9f0e-3b8c3b8f2a11",
  "reported_at_ms": 1800000000000,
  "running": true,
  "fresh_for_ms": 45000,
  "operation": "M 31 › Imaging › Smart Exposure",
  "activity": {
    "kind": "exposing",
    "name": "Smart Exposure",
    "started_ms": 1799999880000,
    "until_ms": null,
    "target_name": "M 31",
    "filter": "L",
    "exposure_seconds": 300,
    "completed": 12,
    "total": 30,
    "target_temperature_c": null
  },
  "recent": {
    "image_saved_ms": 1799999870000,
    "dither_ms": 1799999600000,
    "autofocus_ms": 1799990000000,
    "meridian_flip_ms": null
  }
}
```

The body carries no catalog ID; the key identifies the database.

- `session_id` is a new UUID in `D` format when the plugin first sees a
  sequence running. The plugin keeps it while the sequence runs, sends one
  last report with `running: false`, and then drops it.
- `reported_at_ms` is the plugin's wall clock when it read the sequencer, in
  Unix milliseconds. All `*_ms` times use the same clock.
- `fresh_for_ms` is 45000. The server shows a report as stale after this long
  without another.
- `operation` lists the running instructions' paths, built as the Director
  plugin builds them: up to four paths, each of up to four names joined with
  ` › `, paths joined with ` · `, and ` · More instructions running` when
  there are more. Names lose control characters, are cut to 80 characters,
  and are trimmed. It is null when the sequence is not running.
- `activity` is the most specific running instruction, or null:
  - A running trigger comes first, since the sequence waits for it.
  - Otherwise the plugin picks an instruction that is not a container, then
    the deepest, then the first N.I.N.A. lists. An instruction inside a Smart
    Exposure or Take Many Exposures reports as that instruction.
  - `kind` comes from the instruction's type name, or its base types' names:

    | `kind` | Instructions | Triggers |
    | --- | --- | --- |
    | `exposing` | Take Exposure, Take Many Exposures, Smart Exposure, Take Subframe Exposure | |
    | `autofocus` | Run Autofocus | Autofocus after … |
    | `dithering` | Dither | Dither after exposures |
    | `guiding` | Start Guiding | Restore guiding |
    | `meridian_flip` | | Meridian flip |
    | `mount_slew` | Slew to Ra/Dec, Slew to Alt/Az | |
    | `mount_center` | Center, Center and Rotate | Center after drift |
    | `plate_solve` | Solve and Sync, Solve and Rotate | |
    | `camera_cooling` | Cool Camera | |
    | `camera_warming` | Warm Camera | |
    | `time_wait` | Wait for Time, Wait for Time Span | |
    | `astronomical_wait` | Wait for Altitude, Moon Altitude, Sun Altitude, Wait until Above Horizon | |
    | `safety_wait` | Wait until Safe | |
    | `condition_wait` | Wait Until (expression) | |
    | `manual_wait` | Wait Indefinitely, Break, Message Box | |
    | `other` | anything else | anything else |

  - `name` is the instruction's name, cleaned as in `operation`.
  - `started_ms` is when the plugin first saw this instruction running.
  - `until_ms` is the expected end of a `time_wait` or `astronomical_wait`
    when N.I.N.A. knows it. The plugin keeps the earlier value when a new
    estimate moves by less than two seconds.
  - `target_name` is the nearest enclosing target's name, including Target
    Scheduler's current target.
  - `filter`, `exposure_seconds`, `completed` and `total` appear only for
    `exposing`. `completed` and `total` are the instruction's own exposure
    counts; a single Take Exposure has no `total`. `filter` is the Smart
    Exposure's filter, or else the filter wheel's current filter.
  - `target_temperature_c` appears only for `camera_cooling`.
- `recent` holds the times of the latest image save, dither, finished
  autofocus run and finished meridian flip since the session started. Each is
  null until it happens.

The plugin sends no coordinates, `Wait Until` expressions, `Break` reasons,
message text or file paths.

The plugin reads the sequencer once a second. It sends a report when anything
but `reported_at_ms` changes, and every 15 seconds while the sequence runs.
A clock correction cannot move `reported_at_ms` backwards within a session.
The plugin checks the active pairing before each request, refuses redirects,
and keeps a final report pending until the server accepts it.
After a failed request that does not turn reports off, it waits 15 seconds
before the next one and logs only the first failure. Each request times out after 10 seconds. Reports
run on their own background loop and HTTP connections, and read N.I.N.A.'s
UI thread only to take the snapshot. A slow or failed report never blocks,
delays or fails a sequencer instruction, upload, push, pull or reconcile.
Nothing else in the plugin depends on `sequence_status_v1`.

The server answers in its standard envelope:

```json
{"success": true, "data": {"accepted": true, "received_at_ms": 1800000000250}, "error": null}
```

`accepted` is false when the server holds a newer report for the same
session; the plugin carries on. An answer without `accepted` counts as a
failure that turns reports off. `400` means a malformed body, and `401` or
`403` mean what they mean for other Sync routes; the plugin retries each after
15 seconds. As on every Sync route, the database must allow scheduler sync.

**Report sequence activity to PSF Guard**, in the plugin's Connection
settings, controls this exchange. It is on by default and does not depend on
profile automation. While it is off, the plugin sends no reports.

## Merge Rules

- GUID-keyed rows match by stable Target Scheduler GUID.
- Empty or duplicate GUIDs are skipped.
- Parent IDs are remapped through parent GUID matches.
- Rule weights match by destination project plus name.
- Planning apply preserves destination `acquired` and `accepted`.
- Grade apply changes only `gradingStatus` and `rejectreason` on acquired-image
  rows, then reconciles `exposureplan.accepted` for each affected plan.
- Catalog bundles delete destination rows only for a project their optional
  `psf_guard_removed_project` table lists as a standing deletion, only when the
  bundle does not also hold it as live, and only when Target Scheduler has no
  acquired images for it; see [Deleted projects](#deleted-projects).
- Catalog bundles delete an exposure template only when their optional
  `psf_guard_removed_template` table lists it, the bundle does not also hold
  it as live, and no exposure plan in Target Scheduler uses it; see
  [Deleted exposure templates](#deleted-exposure-templates). The
  separate `flat_history_v1` exchange only removes explicitly invalidated,
  unchanged Target Scheduler coverage rows.
