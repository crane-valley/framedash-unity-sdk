# Changelog

All notable changes to the Framedash Unity SDK are documented here. This project
follows [Keep a Changelog](https://keepachangelog.com/) and
[Semantic Versioning](https://semver.org/).

## [Unreleased]

## [0.1.11] - 2026-12-21

### Security

- `FlushBlocking` now sends the request only after negotiating TLS 1.2 or
  later, as the direct-socket fallback already does. A connection that
  negotiates an older protocol is closed before the API key is written and is
  handled like any other transport failure.

## [0.1.10] - 2026-12-07

### Added

- `TelemetrySDK.ShutdownAndDiscard()` to shut down the session, discard buffered
  events and batches still owned by the SDK without sending or saving them
  (requests already handed to the network may still complete), and delete the
  offline queue file for the active endpoint and API key.
- `TelemetrySDK.DeleteOfflineQueue(string apiKey, string? endpointUrl)` (static)
  to delete the stored offline queue file while the SDK is uninitialized.
- See [Handling Consent Withdrawal](README.md#handling-consent-withdrawal) in
  the README for the contract, boundary, and usage guidance. The existing
  `Shutdown()` method is unchanged and no overload was added.

### Changed

- Corrected map-load guidance: an initialized SDK instance supports worker-thread
  timing and direct reports using its cached performance snapshot. Runtime
  behavior is unchanged.
- Clarified that automatic-flush payload bytes are estimated at 500 bytes per
  event, separately from encoded transport limits. Runtime behavior is unchanged.
- `perf_heartbeat` no longer measures the frame that crosses the 10-second
  heartbeat boundary. That frame now only arms the sample, and the next frame
  that does not itself cross the boundary is measured, matching the UE5 SDK.
  Previously a frame's chance of being sampled grew with its duration, which
  skewed heartbeat `frame_time_ms` percentiles toward long frames, and any gap
  of 10 seconds or more (resume from background, a debugger break, a long load)
  was reported as a 10000 ms frame. Heartbeats still fire about every 10
  seconds; the wire format is unchanged.
- An asynchronous flush now takes only a leading chunk of the event buffer,
  sized from a per-event serialized-size estimate so its first serialization
  normally fits under the payload limit (102,400 bytes by default). Previously
  a flush serialized and gzipped the entire buffer (up to 10,000 events) on the
  main thread before checking the payload size, then re-serialized each half
  while splitting, all in one frame. A larger backlog now drains over
  consecutive flushes while delivery succeeds; after a failed chunk the
  remaining events wait for the normal flush triggers. Events restored from the
  offline queue (at most 1,000) still leave together in one flush because their
  disk acknowledgement is positional. The wire format and the per-request
  server limits are unchanged.
- Offline-queue file updates after a flush (acknowledging delivered events and
  appending the undelivered tail) now run on a single serialized background
  worker instead of the main thread, removing a recurring hitch for players who
  stay offline. Updates still apply in submission order. `Shutdown` and
  application pause finish queued updates and then write synchronously on the
  calling thread, before taking the SDK's lifecycle lock, so a log handler that
  calls `Track` from the worker cannot deadlock them. `FlushBlocking` leaves
  its updates on the worker and waits for them only up to its timeout, so slow
  storage cannot hold the main thread past the budget; when queued updates
  cannot finish in time it returns false, and the updates still complete on
  the worker. While two updates are pending, flushes leave events in
  the ring buffer, so a stalled worker cannot hold an unbounded number of
  batches. WebGL, which has no worker threads, keeps writing inline.
  Reading the process ID for the temporary queue file can no longer throw out
  of a write and abort the rest of shutdown persistence.
- `TelemetrySDK.Initialize(...)` now keeps the configured offline-queue setting
  when `enableOfflineQueue` is omitted, like its other arguments. The parameter
  is now `bool? enableOfflineQueue = null`; passing `true` or `false` behaves as
  before. The earlier `bool` signature remains as an overload with all five
  arguments required, so five-argument calls, delegate conversions, and
  assemblies compiled against an earlier version keep working unchanged. One
  source pattern changes meaning: a call that names `enableOfflineQueue:
  default` without passing all five arguments used to mean `false` and now
  keeps the configured setting; pass `false` explicitly. Previously an omitted argument
  meant `true` and overwrote the **Enable Offline Queue** Inspector toggle, so
  a component with the toggle off that was initialized from code (for example
  `Initialize(apiKey)` after consent) wrote unsent events to disk anyway. A
  value passed to an earlier `Initialize` call now also stays in effect for a
  later `Initialize` after `Shutdown()` until another value is passed.

### Fixed

- A send waiting to retry is now cancelled when pause, `Shutdown()`, `FlushBlocking()` or re-initialization stops it, so it no longer posts a batch those paths already saved or delivered.
- The SDK no longer writes log lines while it holds its internal locks. A
  warning such as "Event buffer full" was written while the event buffer was
  locked, so a log handler that calls `Track` (from
  `Application.logMessageReceived` or `logMessageReceivedThreaded`) could
  deadlock against a `Track` call on another thread. Lines raised during
  initialization, `Track`, shutdown, and pause are now written after the lock
  is released, in their original order.

- Application pause now persists events durably when the offline queue is
  enabled. `OnApplicationPause(true)` previously started an asynchronous flush
  that dequeued the batch into a coroutine that cannot run while the app is
  suspended, and wrote nothing to disk, so an OS kill in the background lost
  those events. Pause now stops any in-flight send and synchronously moves the
  in-flight batch, retained envelopes and buffered events that are not already
  on disk into the offline queue. When the queue file held only the in-memory
  persisted prefix, newly written events stay in the buffer as an extension
  of that prefix and the SDK requests a flush so they are delivered and
  removed from disk on resume rather than waiting for the next launch (without
  reloading from disk); if the file also holds events not in memory (such as
  a failed send's tail or an in-flight batch), persisted events leave memory
  and are delivered on the next launch. Events restored at startup that are
  still waiting in the buffer stay there and are sent in the current session.
  A send aborted at pause that had already reached the server can be resent on
  the next launch (the same at-least-once trade-off as shutdown). With the
  offline queue disabled, pause still starts a best-effort asynchronous
  flush.
- When the offline queue already holds 1,000 events (`MaxPersistedEvents`),
  the queue head still changes only through acknowledgements and the cap never
  trims the head. Appends now report how many events were accepted; events the
  full queue refuses stay in memory (in retained envelopes or the ring buffer)
  and are sent normally by later flushes, lost only if the process ends before
  they are delivered. `FlushBlocking` now returns false when the offline queue
  is full and keeps the undelivered events in memory for a later flush instead
  of returning true and dropping them; a later `FlushBlocking` sends every
  envelope held this way and returns true only when all of them arrive. A
  batch that was already sent is written to the queue whole or not at all, so
  a later flush resends it under its original deduplication token; after a
  pause it may be re-batched, so a lost response can still cause a duplicate.
- A buffer overflow that evicts events restored from the offline queue now
  stops acknowledgements for the rest of the session instead of clearing the
  queue. The queue keeps those events, so they may be sent again on the next
  launch (duplicates are possible; loss is not).
- Two processes sharing `Application.persistentDataPath` (such as ParrelSync or
  Multiplayer Play Mode clones, or two desktop instances) could restore the
  same queued events, and their positional acknowledgements could delete each
  other's unsent events. The SDK now claims the queue file at initialization
  via an in-process claim and an exclusive open of
  `offline-queue-<hash>.bin.lock` beside it; if another instance holds it, that
  instance runs without offline persistence and logs a warning. The exclusive
  open keeps separate processes apart only where the runtime enforces file
  share modes (Windows); elsewhere only instances within one process are
  guaranteed apart. The claim is released at `Shutdown`.
- An existing offline queue file that cannot be read due to an I/O error (such
  as a sharing violation or access denied) is no longer deleted. It is kept for
  the next launch, the SDK runs without offline persistence for that session (if
  it happens at startup), and nothing is written over it. Only content that is
  genuinely corrupt or incompatible is still discarded.
- If the offline queue file cannot be read later in a session after it was
  loaded successfully at startup, only that queue operation fails: nothing is
  written to the file, the file is kept, and the next queue operation reads the
  file again. The SDK keeps offline persistence for the rest of the session.
- Temporary offline queue files (`<queue file>.<pid>.tmp`, where `<pid>` is
  the writing process's ID) left behind when a process crashed or was killed
  during a write are now cleaned up when the offline queue is loaded at
  initialization. Previously nothing removed them. Temporary files of that
  queue whose writing process is no longer running are deleted, as is a
  leftover temporary file with the current process's own ID; temporary files
  of a process that is still running are left alone.
- The IP-literal URL used by the direct-socket fallback keeps the percent
  escaping of the configured endpoint. Previously an escaped path or query
  (for example `%20` or `%26`) was unescaped when the host was rewritten.
- When `Initialize` restores a non-empty set of events from the offline queue,
  it now requests one flush, so restored events are sent right after
  initialization. Previously, when fewer events than the batch size (100) were
  restored, they waited for the 30-second interval flush.

### Security

- The editor heatmap no longer sends an `analytics:read` key taken from the
  `FRAMEDASH_ANALYTICS_API_KEY` environment variable to whatever API base URL
  the project settings name. Those settings live in a per-project file that
  anyone who can change the project can change, and the heatmap restores its
  data without a click, so opening a project could send the environment key to
  a host named by that file. The environment key is now sent only to the
  default origin (`https://app.framedash.dev`) or to a base URL that itself
  comes from the new `FRAMEDASH_API_BASE_URL` environment variable, which
  overrides the API base URL setting when set. A key typed into the heatmap
  settings is sent to the configured base URL as before. Origins are compared
  on scheme, host and port. The editor request does not follow redirects
  (`redirectLimit = 0`, unchanged), so a key is never repeated to a redirect
  target.
  Migration: a self-hosted setup that relied on the environment key together
  with a base URL from the settings now sees a status message (and one log
  warning) and no heatmap. Either type the key into the heatmap settings, or
  set `FRAMEDASH_API_BASE_URL` to the base URL before launching the editor.
- The editor heatmap draws at most 10,000 cells, the same cap as the Godot
  editor. It drops a cell whose coordinates or weight are not finite, whose
  coordinates lie outside +/-1e9 world units, or whose box is pushed outside
  that range by the map bounds. The status line says how many cells were
  dropped.
- The offline queue file is checked before it is read. A file larger than the
  largest queue the SDK can write (1,000 events at the per-field caps, about
  99 MB) is discarded like a corrupt file instead of being read into memory,
  and restored events get the same field clamps as newly tracked events
  (string lengths, position, timings, memory, non-finite metrics). Queue files
  written by earlier versions are still read.
- A failure response body is no longer buffered whole or logged in full. Only
  its first 2,000 bytes are kept, and the logged text is cut to 500 characters
  with control characters replaced by spaces.
- The direct-socket fallback is no longer used when the primary request failed
  with a TLS or certificate error; it remains in place for the DNS and
  connection failures it exists for. The cause is read from the
  `UnityWebRequest` error text, so this is best effort. The fallback sends the request only
  after negotiating TLS 1.2 or later.

## [0.1.9] - 2026-11-04

### Changed

- The SceneView heatmap overlay now requests `coordinates=world` and draws Y-up
  maps on the engine X/Z ground with height along Y. The Z Offset control is
  renamed Height Offset and moves along the map's active up axis (Y for Y-up
  maps). Click Refresh Maps after changing a
  map's up axis in the dashboard.

## [0.1.8] - 2026-09-12

Shutdown attempts both recovered and buffered envelopes asynchronously without
merging their dedup identities. The player loop must continue; with persistence
disabled, immediate process exit can interrupt delivery.
Normal asynchronous sends retain their undelivered tail if their finalizer runs
while shutdown is stopping them, before the shutdown envelopes are captured.

Failed offline-queue acknowledgements now make blocking flush return false and
pause later positional acknowledgements until reinitialization. Tracking APIs
expose nullable metadata for optional references and non-null event names.
Fresh fully delivered events remain successful when no disk acknowledgement is
needed. A completed recovered send re-arms delivery of the untouched producer ring.
Blocking flush uses the initialized transport endpoint, so later configuration
edits cannot combine a new destination with the current session's credential.
Initialization parameters and the optional session ID carry nullable metadata;
the `Initialize` return value remains non-null.
Failed blocking snapshots stay outside the producer ring, with at most two
retained envelopes. A retry can return false while newly buffered events wait
for a retained slot. Shutdown also attempts this third independent envelope.
Worker performance reads now observe one complete cached refresh, including
unavailable GPU/CPU timings, without allocating a snapshot on the hot path.
Failed disk appends also retain fresh tails outside the producer ring. Shutdown
retries persistence for retained envelopes without re-appending their disk prefix.

### Added

- Opt-in `BeginPerformanceRun` / `EndPerformanceRun` with explicit run UUIDs,
  declared conditions, bounded warm-up/frame windows, a fixed 256-bin histogram,
  exact hitch counts and completion/dropped-sample evidence. CLI 0.1.11 can compare
  these runs through the matching web endpoint. COPPA-enabled organizations are
  excluded because server-side redaction removes the required attributes.
- `FieldClamp.ClampNullableValueAttributes(Dictionary<string, string?>?)`: the same
  attribute clamping as `ClampAttributes`, for callers whose dictionary VALUES are
  nullable (deserialized JSON, a save file, an interop boundary). Previously such a
  caller had to null-forgive the dictionary or accept a CS8620 nullability warning.
  Behavior is unchanged in both entry points -- a null value is serialized as the
  empty string, and a null or empty key still skips the entry. It is a separately
  named method rather than an overload because C# erases the nullability of a type
  argument, so a second `ClampAttributes` differing only in value nullability cannot
  be declared. No wire-format change; `ClampAttributes` keeps its
  signature and now forwards to the new method.

### Changed

- Aborting an asynchronous flush also cancels a pending direct-socket fallback,
  including when Unity does not dispose its nested iterator. Repeated blocking
  flush timeouts reuse one pending DNS lookup per configured transport instead of
  accumulating lookups; a newly configured endpoint has an independent resolver.
- Failed blocking sends with offline persistence disabled retain reclaimed and
  buffered envelopes separately, including retries, so two full envelopes are
  not squeezed into one ring buffer. Reinitialization clears the previous
  endpoint's retained state. The performance-run entry point now exposes its
  required options parameter to nullable-enabled callers.
- Background event tracking reads frame-time and memory values cached on the main
  thread, avoiding Unity API exceptions. Tracking admission and enqueueing are
  synchronized with shutdown and reinitialization so an admitted call finishes
  before the old queue is drained or its session state is replaced.
  Performance-run begin/end report marker
  admission failures, and buffer overflow during capture prevents a successful end.
- Editor JSON parsing rejects more than 64 nested containers before recursion can
  exhaust the stack; wide map and heatmap responses remain supported.

- Added nullable reference annotations to the public API. Projects compiling with
  nullable enabled may see new (accurate) warnings; with `TreatWarningsAsErrors`
  these surface as errors -- add the indicated null guards or suppress per-site.
  No runtime behavior change. The same release drops the
  `InternalsVisibleTo("Framedash.Tests")` attribute, which named a test assembly
  removed earlier; internals were never public API, so no supported usage changes.

### Delivery

- `TelemetrySDK.FlushBlocking(int timeoutMs)`: an optional synchronous flush that
  blocks the main thread up to `timeoutMs` (clamped to 30,000 ms) and returns
  whether every event buffered at call time was confirmed delivered (HTTP 2xx)
  within the budget. Call it at moments that can afford a short block -- level end,
  or before quit on a platform without offline storage -- to wait for an HTTP
  acknowledgement. HTTP 202 does not prove durable storage; verify a fresh marker
  through an authorized read when persistence evidence is needed. It drives a bounded
  synchronous socket POST (Unity's coroutine/UnityWebRequest path cannot run from a
  blocked main thread), reuses the same wire format, gzip, and headers as the async
  transport, and honors the endpoint transport-security fail-closed check. It never
  throws, never blocks meaningfully past the budget, and loses nothing on
  failure/timeout: undelivered events stay on the offline queue (or in the in-memory
  buffer when the queue is disabled). It returns `false` without sending on a
  non-positive timeout, an uninitialized/disabled SDK, WebGL, or a call from a
  non-main thread.

## [0.1.7] - 2026-07-24

### Added

- The in-editor SceneView heatmap now requests opt-in XYZ aggregation and renders
  measured telemetry height as translucent voxels using the same five-stop
  blue-to-red palette as the UE5 editor overlay. Older API responses without
  `z` remain visible as flat cells at the configured map floor.
- A SceneView **Framedash Heatmap** overlay now exposes independent **Show**,
  **Frame**, and **Controls** actions. The controls include a Frame Heatmap button,
  a five-stop intensity legend, cell count, and maximum weight.

### Changed

- The selected map and overlay preference now persist per project. The controls
  restore the map list after reopening and refetch an enabled heatmap after script
  reloads, while closing the controls window no longer destroys the SceneView mesh.
- Map selection and refresh controls now stack vertically, preserving full map
  names in narrow docked layouts, and the cached map-label array avoids repaint-time
  allocations.

### Fixed

- The standalone NUnit project writes build artifacts under Unity-ignored
  `Tests/.dotnet/`, preventing a local `dotnet test` run from importing test-host
  assemblies into a consuming Unity project.

## [0.1.6] - 2026-07-22

### Added

- The editor heatmap can read its `analytics:read` key from
  `FRAMEDASH_ANALYTICS_API_KEY` when the per-project Read API Key is empty. The
  environment value is used only by the current Unity process and is never
  persisted under `UserSettings/`; an explicitly configured key still wins.

## [0.1.5] - 2026-07-20

### Fixed

- A full in-memory buffer no longer evicts restored offline-queue events before
  they are acknowledged. While a durable prefix is pending, new events are
  rejected at capacity so positional disk acknowledgements cannot target the
  wrong events or make shutdown discard an unpersisted fresh tail.

## [0.1.4] - 2026-07-17

### Added

- Memory-category metrics: the SDK auto-attaches `mem.vram` (allocated
  graphics-driver memory via `Profiler.GetAllocatedMemoryForGraphicsDriver`)
  and `mem.heap` (managed heap via `Profiler.GetMonoUsedSizeLong`) to
  `perf_heartbeat` metrics and to position-qualified events (non-empty
  `map_id`; a cached sample refreshed at heartbeat cadence -- the event path
  does no engine reads). Absent means not collected: a zero reading is
  omitted, never emitted as a fabricated 0. Caller-supplied metric keys
  always win, both on key collision and on capacity -- `mem.*` fills only
  the remaining slots below the 50-metric ingest cap, with `mem.vram`
  taking priority when capacity is partial, so an event that already
  carries 50 caller metrics behaves exactly as before.
- In-editor SceneView cloud heatmap overlay: a new editor-only
  `Framedash.Editor` assembly fetches the project's maps and aggregated
  heatmap cells from the Framedash REST API (requires a Read API Key with
  the `analytics:read` scope plus the Project ID -- never the game's
  write-only ingest key) and renders translucent heatmap quads in the
  SceneView at the recorded world coordinates. Overlay settings persist
  per-project via `ScriptableSingleton` under `UserSettings/` (never
  packaged, never VCS-tracked). Editor HTTP fetches are bounded by a 30s
  timeout, and quad geometry is built once per data load into a cached
  mesh drawn with a single call per repaint.

## [0.1.3] - 2026-07-12

### Added

- Map/level load-time capture: `BeginMapLoad(mapName)` / `EndMapLoad()` time a
  load on a monotonic, time-scale- and pause-safe clock, and
  `ReportMapLoad(mapName, loadTimeMs)` lets self-measured loaders report a load
  time directly. Both paths emit a `map_load` auto event carrying
  `metrics["load_time_ms"]` and `attributes["map_name"]`; `map_id` is
  deliberately left empty so the event stays out of the spatial heatmap grid
  and the activation gate. `ReportMapLoad` drops (does not clamp) a NaN,
  Infinity, or negative `loadTimeMs`. Calling `BeginMapLoad` again before
  `EndMapLoad` replaces the pending measurement. Main-thread only; fail-safe
  (never throws, no-op if the SDK is not initialized).
- `io.*` disk metrics: the SDK auto-attaches `io.read_bytes` / `io.read_time_ms`
  / `io.read_ops` (deltas since the previous heartbeat) to `perf_heartbeat`
  metrics, sourced from Unity's `AsyncReadManagerMetrics` API in editor and
  development builds only (unavailable in release players, where only the
  manual feed contributes). `ReportIoSample(bytes, readTimeMs, ops)` is
  available on every build target for developers who want to feed their own
  disk-I/O reads; the attach only happens once a sample -- automatic or
  manual -- has actually landed (no zero-stuffing for unused feeds).

## [0.1.2] - 2026-07-05

### Added

- Opt-in verbose transport logging (F29, parity with the UE5 SDK's transport
  logging): with `TelemetrySDK.VerboseLogging` enabled (Inspector toggle or the
  `VerboseLogging` property, with live propagation to the transport; default off),
  each send attempt logs the endpoint and gzip-compressed payload size, and each
  accepted batch logs "Flushed N events (HTTP 202)" so first-time integrators can
  positively confirm delivery client-side.
- API-key environment-variable fallback for CI (F32): when no key is configured
  via the Inspector or `TelemetrySDK.Initialize(apiKey, ...)`, the SDK falls back
  to the `FRAMEDASH_API_KEY` environment variable (`ApiKeyResolver`), so a CI
  build can authenticate without hardcoding a secret in the project. An
  explicitly configured key always wins, matching the CLI's `--api-key` vs
  `FRAMEDASH_API_KEY` precedence contract; the env read is lazy and fail-safe
  (a sandboxed runtime that throws on environment access degrades to "no env
  key" instead of surfacing an exception).
- Prefer-IPv4-with-IPv6-fallback ingest connect (parity with the Godot SDK). When
  the primary UnityWebRequest attempt fails at the transport level (network error /
  timeout, `responseCode` 0), the transport resolves the endpoint to concrete IPv4
  and IPv6 addresses and retries within the same flush over a direct TLS socket
  pinned to the IPv4 literal first, falling back to IPv6 (and toggling family
  across retries) only if IPv4 also fails at the transport level. TLS is
  authenticated against the original hostname via
  `SslStream.AuthenticateAsClient(fqdn)`, so SNI and full standard certificate
  validation (chain, expiry, hostname) are preserved -- no custom certificate
  logic -- and the request carries a `Host: <fqdn>` header so routing is unchanged.
  This turns the previous fail-fast + persist behavior into active in-flush
  delivery on broken-IPv6 networks (a global AAAA advertised via Router
  Advertisement with no working IPv6 route). Loopback, IP-literal, and plain-HTTP
  endpoints are unaffected (passthrough), a total DNS failure falls back to the
  previous behavior, and WebGL builds are exempt (no sockets in the browser
  sandbox; the offline queue remains the safety net there).
  Attempt accounting: the retry budget (`RetryPolicy.MaxRetries`) bounds PRIMARY
  UnityWebRequest attempts, and each transport-level primary failure may add one
  direct-socket fallback POST within the same attempt -- worst case (total
  blackout, both paths timing out every attempt) is 2 x MaxRetries POSTs and
  roughly 20s wall time per attempt, in exchange for in-flush delivery whenever
  either path works.

### Changed

- Transport whole-request timeout bounded 30s -> 10s. On a broken-IPv6 network (a
  global AAAA advertised via Router Advertisement with no working route)
  UnityWebRequest has no Happy Eyeballs, so an OS-resolver AAAA-first pick wedges
  each flush connect; the shorter timeout fails fast instead of stalling 30s. The
  offline queue (on by default) keeps the timed-out batch so it is retried on the
  next run/initialization. Paired with the direct-socket IPv4 fallback above, the
  timeout now bounds each primary attempt before the same flush actively retries
  over IPv4; the persisted queue is the safety net only when both paths fail.
- The SDK version reported via `X-SDK-Version` is now a code constant instead of
  a serialized Inspector field. A `[SerializeField]` version was captured into
  scenes/prefabs, so upgrading the package kept sending the OLD version from the
  saved scene; the constant always matches the installed package.

## [0.1.1] - 2026-06-30

### Added

- Automated profiling sessions for CI: `BeginAutomatedSession(buildId, branch,
  commit, scenario)` (and `BeginAutomatedSessionFromEnvironment()`, which reads the
  `FRAMEDASH_BUILD_ID` / `FRAMEDASH_GIT_BRANCH` / `FRAMEDASH_GIT_COMMIT` /
  `FRAMEDASH_TEST_SCENARIO` environment variables) tag every subsequent event with
  CI metadata so build-over-build performance can be compared in the dashboard and
  via `framedash perf-diff`. The build id is stamped as the first-class `build_id`
  field; branch, commit, and scenario ride in the existing attributes map as
  `ci.branch` / `ci.commit` / `ci.scenario` (no proto change). `EndAutomatedSession()`
  stops the tagging. The session tags merge into every event -- including the
  automatic `perf_heartbeat` that carries the performance metrics -- and a per-event
  attribute with the same key overrides the session value.
- On-disk offline queue (enabled by default; toggle "Enable Offline Queue" in the
  inspector, or pass `enableOfflineQueue` to `TelemetrySDK.Initialize(...)` for
  code-only setups). Events that cannot be sent -- transient network failures
  after retries, or events still buffered when the app shuts down -- are written
  to a small file under `Application.persistentDataPath` and retried on the next
  run instead of being lost. A permanent client error (bad API key, wrong path)
  drops the batch rather than queuing an undeliverable payload. The queue is
  capped at 1,000 events (oldest dropped first), rewritten atomically, and
  partitioned by ingest configuration so switching endpoint/key never resends one
  project's events to another. Restored events are sent first; once the server
  confirms delivery they are removed from disk, and only genuinely undelivered
  events are kept, so an event is never lost and is not re-sent once
  acknowledged. Set the flag off for a pure in-memory buffer with no disk writes.
- In-editor quickstart sample ("In-Editor Quickstart", listed under Package Manager
  -> Samples). The `FramedashQuickstart` MonoBehaviour initializes the SDK and emits
  a map-qualified event from Play mode, so a project activates (its first spatial
  heatmap event) without a CI build: press Play to send one automatically, then the
  send key for more. These are real events, not the dashboard's synthetic demo data,
  so they count toward activation. The logic is Editor-only (members wrapped in
  `#if UNITY_EDITOR`), so it is stripped from player builds and never sends from a
  game; the empty class shell stays so a forgotten component is inert, not a missing
  script.

### Changed

- The SDK now clamps every per-event field to the ingest server limits
  client-side before buffering. The ingest validator rejects the entire batch if
  any single event field exceeds a limit, so one over-length attribute or one
  non-finite coordinate would previously drop every event in that flush. Event
  name, map ID, build ID, and player ID are truncated; positions are made finite
  and bounded; attributes and metrics are capped in count and length (non-finite
  metric values dropped); FPS and timing metrics are clamped to their valid
  ranges. See the README "Field Limits" section for the exact caps.

### Fixed

- `Track()` now drops whitespace-only event names (previously only null/empty
  were rejected). This is an SDK-level data-quality tightening: ingest only
  requires a non-empty name, so a whitespace-only name would otherwise be sent
  but carries no analytic value.
- The per-frame `Update`, camera-sampling, and lifecycle callbacks
  (`OnApplicationPause`/`OnApplicationQuit`/`OnDestroy`) now swallow exceptions,
  upholding the never-throw fault-safety contract.
- Retry backoff now uses real (unscaled) time, so a paused app or
  `Time.timeScale == 0` no longer stalls transport retries.
- Re-initializing after `Shutdown()` now resets the flush state. A flush left
  in flight by the previous session no longer wedges the single-flight guard
  (which would otherwise silently block every flush of the new session,
  including `session_start`), and a stale flush completing after re-init no
  longer releases the new session's guard early (a flush-generation check keeps
  the two sessions' flushes from overlapping).

## [0.1.0] - 2026-06-06

Initial public pre-release (beta).

- Unity telemetry SDK: `TelemetrySDK.Initialize(apiKey, endpointUrl, buildId)` and
  `TelemetrySDK.Instance.Track(...)`.
- Automatic performance collection (FPS, frame time, memory) and session lifecycle.
- Batched, gzip-compressed HTTP transport with retry and an offline queue.
- Hand-written Protobuf serialization (no codegen dependency).
