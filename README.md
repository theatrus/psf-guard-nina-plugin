# PSF Guard Sync for N.I.N.A.

[![CI](https://github.com/theatrus/psf-guard-nina-plugin/actions/workflows/ci.yml/badge.svg)](https://github.com/theatrus/psf-guard-nina-plugin/actions/workflows/ci.yml)

A N.I.N.A. 3.2 plugin that synchronizes a live Target Scheduler catalog with a
remote PSF Guard catalog and can upload captured lights and calibration frames
directly.

Read [Data and privacy](docs/PRIVACY.md) before pairing. Sync can send private
catalog metadata and file paths to your chosen server; image uploads send the
original files, including their headers. Pairing does not enable capture
automation or uploads.

The plugin subscribes to N.I.N.A.'s `IImageSaveMediator.ImageSaved` event. For
each saved light it can durably queue the FITS or XISF file for direct upload.
An additional opt-in includes bias, dark, dark-flat, and flat saves. If Target
Scheduler is installed, saved lights can also wait briefly for the matching
`acquiredimage` row, build a schema-preserving bundle with its dependencies,
and queue that bundle. Network work never blocks N.I.N.A.'s image-save
pipeline.

## Status

The N.I.N.A. side is implemented and tested against the versioned remote
protocol in [PROTOCOL.md](docs/PROTOCOL.md).

PSF Guard serves the matching `/api/sync/v1/*` protocol and the per-database
FITS ingest route. The plugin deliberately does not copy a live SQLite file or
expose arbitrary SQL.

## Features

- Push each captured light frame after Target Scheduler commits it.
- Upload saved FITS or XISF lights and calibration frames without requiring
  Target Scheduler.
- Destination-bound, durable, idempotent sync and image queues below
  `%LOCALAPPDATA%\NINA\PsfGuardSync`.
- Optional deferred image transfer with settings and sequencer actions to start
  the queued uploads at the end of a target or session.
- Manual full merge, blocking catalog reconcile, planning push, and
  reviewed-grade push.
- Manual planning and reviewed-grade pull.
- GUID-based identity and Target Scheduler schema 22+ checks.
- Parent-ID remapping for projects, targets, templates, and plans.
- Preservation of telescope-side `acquired` and `accepted` plan counters.
- Grade pulls update only `gradingStatus` and `rejectreason` on acquired-image
  rows, then reconcile the affected plans' accepted counts.
- Grade pulls and applied reconciles synchronize Target Scheduler flat coverage
  and apply explicit invalidations made in PSF Guard.
- Pairing credentials stored in Windows Credential Manager and never shown in
  the plugin UI.
- Optional Target Scheduler thumbnail transfer.
- Sends the active profile's N.I.N.A. and Hocus Focus star-detection settings
  to the paired catalog, so PSF Guard measures stars the way this rig's
  N.I.N.A. does. **Send star-detection settings to PSF Guard** turns it off.
- Reports what the Advanced Sequencer is doing to the paired catalog, so
  PSF Guard's Live page shows the running instruction, target and exposure
  progress. It sends no coordinates. **Report sequence activity to PSF Guard**
  turns it off.
- Background preview jobs for catalogs whose merge planning outlives an HTTP
  proxy timeout.

## Requirements

- Windows x64
- N.I.N.A. `3.2.0.9001` or newer in the 3.2 line
- A PSF Guard server implementing sync protocol v1

Target Scheduler schema 22 or newer is required only for catalog sync. Direct
image upload works without Target Scheduler.

Target Scheduler's default database is:

```text
%LOCALAPPDATA%\NINA\SchedulerPlugin\schedulerdb.sqlite
```

## Build

### Pairing recovery verification

To opt into testing the real Windows credential store on a development machine:

```powershell
$env:PSF_GUARD_TEST_NATIVE_CREDENTIALS = '1'
dotnet test tests\PsfGuard.Nina.Plugin.Tests\PsfGuard.Nina.Plugin.Tests.csproj --configuration Release --filter FullyQualifiedName~OptionsButtonStyleTests
Remove-Item Env:\PSF_GUARD_TEST_NATIVE_CREDENTIALS
```

This creates a disposable credential under a random test profile ID, deletes
that exact entry with `cmdkey` while the plugin controls remain loaded, resets,
and re-pairs against a temporary loopback HTTP fixture. It checks rejection and
retry as well as success. Cleanup removes only credentials created by the test.
These pairing UI tests use an in-memory store unless opted in. The sequencer
tests also use disposable native credentials for their loopback fixtures.
Neither suite runs the full NINA host.

For a manual check in the actual NINA application:

1. Use a disposable NINA profile and PSF Guard catalog. Record the NINA and
   plugin versions, pair successfully, and leave the plugin settings open.
2. In Windows Credential Manager, remove only the test profile's
   `PSFGuard.Nina.Plugin/<profile-id>/...` entry. Keep NINA running.
3. Return to the same settings page, select **Reset pairing**, generate a
   fresh one-time code for the same catalog, and enter it without changing the
   server URL. Check whether **Pair** enables and whether pairing succeeds.
4. If it stays disabled, capture the connection section and status with the
   code hidden before navigating away. Record whether the server URL and code
   fields are editable, and whether **Reset pairing** is still enabled.
5. Only after capturing the stuck state, close/reopen the plugin settings,
   then restart NINA if necessary. Record which step restores the button.
6. Repeat with a sync operation in progress at deletion time using only test
   data. Record when the operation ends and whether controls recover afterward.

Keep codes and credential values out of screenshots and shared logs. Revoke
the disposable server pairing and remove its local credential when finished.

### Compile

```powershell
dotnet restore PsfGuard.Nina.sln
dotnet test PsfGuard.Nina.sln --configuration Release
dotnet build src\PsfGuard.Nina.Plugin\PsfGuard.Nina.Plugin.csproj --configuration Release
pwsh -File tools\TestPackageChecks.ps1 -BuildOutput src\PsfGuard.Nina.Plugin\bin\Release\net8.0-windows7.0
```

### Settings validation

For `0.4.0.17`, local validation on 2026-10-10 passed 223 automated tests,
locked restore, formatting, release build, and positive/negative package checks.
The generated manifest passed the current upstream JSON schema. It includes
the two settings screenshots for N.I.N.A.'s plugin browser.
An isolated N.I.N.A. `3.2.0.9001` profile loaded the plugin and displayed the
pairing disclosure, disabled automation defaults, queue warning, catalog
controls, and activity status. No hardware connected or catalog operations ran
in that host check. It is UI evidence, not an end-to-end acquisition test.
The host's unavailable loopback registry fixture logged a fetch error unrelated
to the plugin.

<details>
<summary>N.I.N.A. settings screenshots</summary>

![Pairing disclosure and opt-in automation](docs/images/settings-pairing.png)

![Queue recovery and local catalog mutation warning](docs/images/settings-catalog.png)

</details>

For local N.I.N.A. development, copy the build output into the versioned plugin
directory:

```powershell
dotnet build src\PsfGuard.Nina.Plugin\PsfGuard.Nina.Plugin.csproj `
  --configuration Release `
  -p:CopyToNina=true
```

Restart N.I.N.A., open **Plugins > Installed > PSF Guard Sync**, and configure:

1. Enter the PSF Guard server URL.
   Read the data-sharing disclosure and [privacy guide](docs/PRIVACY.md), and
   use a server whose operator you trust.
2. In PSF Guard database settings, create a one-time client pairing code.
3. Enter that code in the plugin and select **Pair**. Pairing stores the
   catalog ID and a server-bound credential for the active N.I.N.A. profile;
   the credential is never displayed or manually editable. Changing the
   server URL requires pairing that profile again.
4. Confirm the connection, then select the optional Target Scheduler database.
5. Choose the automatic capture, image upload, and catalog-reconcile policies.

Pair each N.I.N.A. profile with its own PSF Guard database, for example one for
the reducer and one without it. Pushes and reconciles send only the active
profile's projects. On a planning pull, a new project awaiting placement goes into
the active profile. A project already assigned to a profile keeps that assignment.

To correct a misplaced project, open the destination N.I.N.A. profile. In
**PSF Guard Sync → Move a Target Scheduler project**, select **List projects**,
choose the project by name and source profile, then select **Move to this profile**
while Target Scheduler is idle. The move applies to this local catalog. Its
targets, plans, image history and flat history move together. Subsequent pulls
remember the destination even if PSF Guard still sends the former profile.

If the saved credential was deleted from Windows Credential Manager, generate a
**new** one-time code in PSF Guard and pair again. A previously used pairing code
cannot be reused. The plugin reports **Credential missing** when it detects the
deletion. **Reset pairing** clears the active profile's pairing and catalog
selection without changing its server URL, sync settings, or queued jobs. Then
pair with a new code for the intended database. Pairing with the same database
restores access to its queue; use **Retry blocked** to resume blocked jobs.
Pairing with another database does not redirect the old database's jobs.

**Pair** remains available while no manual operation is running. Missing codes
and invalid server URLs report an error in the status area instead of silently
disabling the button. Remote servers require a full HTTPS URL; plain HTTP is
supported only for loopback addresses such as `http://127.0.0.1:3000`.

Direct upload sends each saved light independently of scheduler sync. Enable
**Also upload calibration frames** to include bias, dark, dark-flat, and flat
saves. PSF Guard stores them in the receive directory selected for that
destination catalog; when the catalog has several image roots, its settings
choose exactly one. Lights resolve through the Target Scheduler-compatible
catalog. Calibration frames enter PSF Guard's calibration library and never
create `acquiredimage` rows. Reconcile operations transfer scheduler rows and
optional thumbnails, never image bytes.

Direct uploads use the receive layout configured for that database in PSF
Guard. **Receive directory** keeps every file at the selected root;
**Target and frame type** groups lights and flats by target and filter and
places the other calibration kinds in frame-type folders. PSF Guard derives
and sanitizes every folder name; the plugin sends only the file basename.

Enable **Defer image uploads until released** to persist requested image
transfers without starting them. Target Scheduler records still sync
immediately. Select **Start queued uploads** in plugin settings, or run
**Start PSF Guard uploads** in the Advanced Sequencer, to release the deferred
bundle and standalone-image jobs for the active server, catalog, and profile
credential. The action starts the
background transfers and does not wait for every upload to finish. It includes
all image-save work queued before the action; captures that arrive after that
barrier remain deferred for the next run. Keep each source FITS or XISF file at
its original path until its upload completes.

Thumbnail transfer defaults off. When enabled, the plugin keeps thumbnail
BLOBs binary in memory and streams bundle hashing, queue persistence, and HTTP
serialization. A reconcile refuses more than 256 MiB of raw thumbnails before
loading them; disable thumbnails or reconcile a smaller target when a catalog
exceeds that limit.

All profile-wide capture automation defaults off, including scheduler-row
pushes and both image-upload switches. For sequence-local control, leave them
off and add **PSF Guard image upload** to the applicable
Advanced Sequencer trigger set. The trigger can include lights, calibration
frames, or both and waits for N.I.N.A. to finish saving before it uploads. When
a matching global policy is also enabled, the trigger recognizes that the
durable global queue owns the file and does not send it twice.

Profile-wide capture automation requires **Enable PSF Guard for this N.I.N.A.
profile**. It does not require an Advanced Sequencer trigger.

Turning it off stops new capture automation and sequencer sync. It does not
cancel queued work, pause transfers, or disable explicit manual commands.
Existing queue jobs can resume on N.I.N.A. startup even with automation off.
Close N.I.N.A. to stop local transfers, and revoke the relevant pairing in PSF
Guard to prevent future access. Reset pairing clears the active credential but
does not erase queued jobs or undo requests already in flight. See
[consent and queued work](docs/PRIVACY.md#consent-and-queued-work).

Use **Test connection** before enabling automatic work. When direct image
upload is selected, the check also verifies that the chosen PSF Guard database
has enabled its separate upload gate.

Use **Reconcile** for an immediate snapshot of the active profile's Target
Scheduler projects. It waits for
PSF Guard to create the preview and follows **Apply remote previews
automatically**; when automatic apply is off, the status reports the preview ID
left ready for review. The plugin keeps that manual preview available beside the
status area so it can be applied or forgotten before its server expiry. Reconcile
reports the server check, each Target Scheduler table, row and byte milestones,
bundle preparation, remote-job heartbeats, and apply phases in both the settings
status and the N.I.N.A. log. An indeterminate progress bar remains active for
the whole operation, and background queue messages cannot replace its current
phase. The completion status uses PSF Guard's apply result and reports inserted
and updated counts when the server supplies them. **Push all** remains the
durable queue-based equivalent.

Enable **Pull merged catalog back after full reconcile** for a round trip: after
PSF Guard applies the incoming snapshot, the plugin downloads the resulting
catalog with `include_thumbnails: false` and transactionally merges it back into
Target Scheduler. This requires the thumbnail export option introduced by
[PSF Guard #353](https://github.com/theatrus/psf-guard/pull/353). The plugin
rejects a legacy response that still contains `imagedata`. Sequencer reconcile
instructions always apply their preview, regardless of **Apply remote previews
automatically**, so round trips work with that setting off too. Other sequencer
push instructions still follow that setting and may leave a staged preview for
PSF Guard's Data Transfer UI.

Queue records retain their original server, catalog, and profile-specific
Credential Manager reference. They never store the pairing credential itself
and never follow a later profile or server change. Authentication, catalog,
and payload errors become blocked jobs instead of retrying forever. After
correcting the original destination's configuration, select **Retry blocked**
to resume them.
Transient network and server failures retry with bounded exponential backoff.
Errors naming the **remote server** refer to PSF Guard's catalog database;
errors naming the **local Target Scheduler database** refer to the scheduler
file configured in this plugin.

## Suspect Flat Coverage

Run **Pull grades** or an applied **Reconcile** to publish Target Scheduler's
flat-history records to the paired PSF Guard database. In PSF Guard's calibration
library, select the suspect **Scheduler flats** coverage records and invalidate
them with a reason. The next grade pull or applied reconcile removes only the
unchanged, explicitly selected coverage rows from the local scheduler database.
Full catalog pull-back, global capture triggers, and image uploads are not
required. Preview-only reconcile does not apply invalidations.

Put **Pull PSF Guard grades** before the next Target Scheduler flats action.
Target Scheduler reads coverage when that action starts; an action already in
progress may retain its earlier decision or write new history afterward. Missing
coverage makes flats eligible to be taken again, subject to the scheduler's
normal profile, target, cadence, and recent-light rules. Its 45-day light cutoff
can require manual flats for older runs.

These are coverage records, not individual files. Select all suspect matching
records when duplicate coverage exists; leaving an equivalent record can still
satisfy Target Scheduler. Rejecting a frame or inspecting a bad master does not
automatically invalidate history because Target Scheduler does not record which
flat files backed each coverage row. Invalidation never deletes FITS/XISF files
or changes a master. A changed row or a reused row ID is preserved and reported
as a conflict, protecting flats taken after the snapshot.

The plugin keeps a random origin ID for each configured scheduler database path
under `%LOCALAPPDATA%\NINA\PsfGuardSync\flat-history-origins`. Keep that state
when moving a plugin installation. Changing the database path creates a new
origin; old-origin decisions are not applied to it. Every response must match
both this origin and the paired catalog. Older PSF Guard servers continue normal
catalog sync but report that flat-history support requires an update. If the flat
stage fails after the catalog stage committed, the error says so explicitly;
retrying finishes safely, including a lost acknowledgment after local deletion.

## Sequencer Instructions

The plugin contributes these instructions under **PSF Guard Sync** in N.I.N.A.'s
advanced sequencer:

- **Check PSF Guard connection** verifies the server, paired credential, and
  selected catalog. Put it near the beginning of a session when a remote
  outage should follow the instruction's configured error behavior.
- **Start PSF Guard uploads** releases image jobs deferred for the active
  destination. Put it at the end of a target or session. It starts the durable
  queue and reports how many uploads were released without waiting for them to
  finish.
- **Pull PSF Guard planning** applies remote projects, targets, templates, and
  plans to Target Scheduler. Run it before a Target Scheduler container starts;
  an already-running container may retain its in-memory plan.
- **Push PSF Guard planning** sends Target Scheduler projects, targets,
  templates, and plans to PSF Guard and waits for the preview or apply.
- **Pull PSF Guard grades** applies reviewed grades and rejection reasons by
  unambiguous acquired-image GUID, then reconciles each affected Target
  Scheduler plan's accepted count from its acquired images. It also syncs flat
  coverage and applies explicit PSF Guard coverage invalidations.
- **Push PSF Guard grades** sends reviewed Target Scheduler grades and rejection
  reasons to PSF Guard and waits for the preview or apply.
- **Reconcile PSF Guard catalog** pushes a fresh full scheduler snapshot and
  waits until PSF Guard creates and applies its preview. It is
  suitable for session-end instructions.
- **Reconcile current target with PSF Guard** pushes only the enclosing target's
  project, plans, captures, and optional thumbnails, then applies the preview.
  Put it inside a target container near that target's end.
- **PSF Guard target sync** is an Advanced Sequencer
  trigger. Add it to a target or an ancestor trigger set and choose how many
  successfully completed light exposures occur between target-scoped
  reconciliations. It applies each preview before returning. Its counter resets
  when the active target changes.
- **PSF Guard exposure sync** waits for the completed save and Target Scheduler
  commit, then pushes only that acquired-image row and its required parent
  records. Its optional **Upload image** switch sends the same saved file after
  the capture sync, or queues it when deferred uploads are enabled. Use it when
  each exposure should sync without reconciling the whole target.
- **PSF Guard image upload** waits for N.I.N.A.'s completed
  save and uploads or defers the resulting FITS or XISF file. Its own light and
  calibration switches are serialized with the sequence, so it works without
  enabling profile-wide automatic uploads or installing Target Scheduler.

The trigger is a blocking synchronization point. The separate
**Automatically push saved light records** setting remains a durable
background queue; disable that setting when the trigger should be the only
catalog-sync policy for those exposures.

Reconciliation instructions wait two seconds for final Target Scheduler image
transactions before taking one consistent, read-only SQLite snapshot. They then
await and apply the remote preview, making them actual sequence barriers rather
than queue-only actions. They apply even when **Apply remote previews
automatically** is off. Other push instructions follow that setting. Automatic
per-capture pushes remain durably queued and retry independently.

Current-target reconciliation matches the enclosing N.I.N.A. target name
case-insensitively. It refuses ambiguous Target Scheduler target names instead
of guessing.

## Capture Flow

Global direct image mode:

1. N.I.N.A. saves a FITS or XISF light, or an opted-in calibration frame.
2. The plugin persists an image-upload job and returns immediately. With
   deferred uploads enabled, the job remains held until a settings or
   sequencer action releases it.
3. Its background worker hashes and streams the file to the selected PSF Guard
   database.
4. PSF Guard verifies the digest and imports the image. Lights resolve or
   create a target and exposure plan; calibration frames enter its calibration
   library.

Sequence-triggered image mode follows the same server path. Without deferral,
it uploads as a blocking trigger after each selected exposure, and a failure
uses the trigger's configured sequence error behavior. With deferral, the
trigger returns after persisting a held job; later delivery and retries use the
durable background queue.

Target Scheduler catalog mode:

1. N.I.N.A. saves the image.
2. The plugin persists a destination-bound pending-capture job.
3. Target Scheduler's own image-save watcher writes its database transaction.
4. PSF Guard Sync first matches the canonical saved path. When another save
   plugin or Windows path alias changes the root, it accepts only one row with
   the same filename and exposure start instead of guessing. Durable attempts
   continue after N.I.N.A. restarts without holding up later captures.
5. The plugin reads the capture, thumbnail, and required scheduler parents in a
   read-only connection.
6. It replaces the pending record with the immutable bundle.
7. It creates a PSF Guard preview using the bundle ID as the idempotency key.
8. When automatic apply is enabled, it applies that exact preview.

When both automatic scheduler push and saved-light upload are enabled, they
use one durable job. The plugin applies the scheduler row first, records that
phase on disk, and only then uploads the image. This prevents the image import
from creating a second acquired-image row with a different GUID. The combined
mode requires automatic apply; without it, the scheduler preview is queued but
the dependent image upload is withheld.

For sequencer-driven light delivery, use the exposure sync trigger's own image
option. Do not combine separate scheduler-sync and image-upload triggers for
the same light; independent triggers cannot guarantee which request arrives
first.

Scheduler sync does not wait for the image to exist on PSF Guard's storage.
This supports an external copy process that publishes the file later. Preserve
the basename and publish through a temporary name followed by an atomic rename
so PSF Guard never opens a partial frame.

If N.I.N.A., Target Scheduler, or the network stops after step 2, the queue
resumes after the next plugin start.

## Pull Safety

Back up the local Target Scheduler database before a pull or round trip. Pulls
can change later acquisition: planning changes targets and requested exposures,
grade pulls change accepted counts, and explicit flat coverage invalidations
make matching flats eligible to be taken again. Full-catalog pull-back can also
merge capture records. These are local database writes, not a remote equipment
control API.

Planning and grade pulls are explicit commands. Planning upserts are one
SQLite transaction and preserve the destination plan's progress counters.

When a project is deleted in PSF Guard, a planning pull or full-catalog
pull-back from a PSF Guard version that supports deleted projects also deletes
it from Target Scheduler, with its targets, exposure plans and their order,
cadence and flat-history rows. PSF Guard Sync deletes a project only when
Target Scheduler has no captured images for it. Targets moved into another
project keep their local IDs, flat history, exposure order and filter cadence.
An ambiguous move keeps the former project and reports the conflict instead
of deleting the target. A project with captured images
stays, and the pull result shows its name and why it was kept; delete it in
Target Scheduler if you no longer need it. A project that was allowed back in
PSF Guard is not deleted.

When you delete an exposure template in PSF Guard, the next planning pull or
full-catalog pull-back from a PSF Guard version that supports deleted
templates also deletes it from Target Scheduler, if no exposure plan there
uses it. A template that exposure plans still use stays, and the pull result
shows its name and how many plans use it. Move those plans to another
template, or delete them, and the next pull deletes the template. Deleting a
project does not delete its templates.

PSF Guard refuses an upload of a file whose project was deleted, or of a file
it removed as a reject. The status line and N.I.N.A. log show PSF Guard's
explanation, and the upload is held without retrying. The queue section of
the plugin settings shows how many uploads are held. After you allow the
project back or restore the reject in PSF Guard, select **Retry refused
uploads** to upload them again. Select **Forget refused uploads** to remove
the held uploads from the queue; the image files stay on disk.
Grade pulls match only unambiguous image GUIDs and change only the grade and
reject reason on acquired-image rows. After the pull, the plugin recomputes the
accepted count for each affected exposure plan from those acquired-image
grades.

Do not pull planning or a full catalog while a Target Scheduler Container is
actively executing.
The database write is transactional, but Target Scheduler can still hold an
older in-memory plan until its next refresh.

## Repository Layout

```text
src/PsfGuard.Nina.Plugin/  N.I.N.A. manifest, options UI, capture hook
src/PsfGuard.Nina.Sync/    protocol, HTTP client, queue, SQLite adapter
tests/                     protocol and Target Scheduler fixture tests
docs/PROTOCOL.md           PSF Guard remote contract expected by the client
```

## Releases

Release tags use the four-part N.I.N.A. plugin version format, such as
`0.1.0.0`. Pushing a matching tag builds the plugin, packages only its runtime
dependencies, generates a registry-compatible manifest, and publishes both
files on the GitHub release. Every ZIP includes the MPL license, matching-tag
source instructions, [third-party notices](THIRD-PARTY-NOTICES.txt), and the
privacy guide. CI and release builds check the exact package inventory and
manifest checksum; release builds verify the bundled notices against source.

`PLUGIN_IS_BETA` in the release workflow controls both the GitHub prerelease
flag and the manifest's N.I.N.A. channel. Keep it disabled for stable releases
and enable it only when publishing a prerelease.

The workflow can also be dispatched manually to build and validate a release
candidate without creating a tag or GitHub release.

For an upstream submission, place the generated manifest at
`manifests/p/PSF Guard Sync/3.2.0.9001/<version>/manifest.json` in a fork of
[`isbeorn/nina.plugin.manifests`](https://github.com/isbeorn/nina.plugin.manifests),
validate it against the current schema, and run `npm install` and `node gather.js`.
Include the release URL, package checksum, test results, host smoke-test evidence,
privacy guide, and AI-use disclosure in the proposed PR. Yann handles upstream
submissions manually; automation must not open upstream PRs.

## Development and Maintenance

Yann Ramin (@theatrus) maintains this plugin. Development uses AI assistance,
including code, tests, documentation, and review. Automated checks and local
tests do not replace the maintainer's responsibility to understand the code,
validate releases, and confirm licensing before distribution or an upstream
submission. Report bugs in the
[issue tracker](https://github.com/theatrus/psf-guard-nina-plugin/issues).

## Acknowledgements

[Target Scheduler](https://github.com/tcpalmer/nina.plugin.targetscheduler)
by **Tom Palmer (@tcpalmer) and contributors** provides the database foundation
this integration works with. Its project, target, exposure-plan, capture,
grading, and flat-history definitions guide our compatibility layer and test
fixtures. Target Scheduler is MPL-2.0 software and is installed separately,
not bundled in PSF Guard Sync.

Database access uses the public-domain SQLite engine and System.Data.SQLite
ADO.NET provider. The separate MS-PL LINQ/EF6 assemblies are not shipped.
See [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) for source, license, and
database-provenance details. That file and the full MPL-2.0 license are included
in every release ZIP. Software licenses do not change ownership or licensing
of the user's catalogs, metadata, or image files.

## License

Mozilla Public License 2.0. See [LICENSE](LICENSE).
