# Framedash Unity SDK

Unity UPM package for collecting game telemetry and sending it to the Framedash platform.

## Use cases

- **Game telemetry:** capture custom gameplay events, spatial positions, automatic performance metrics, and build/session metadata.
- **Heatmap analytics:** explore cloud-aggregated player and performance hotspots in the Framedash dashboard or directly in the Unity Scene view.
- **Performance regression CI:** label automated runs by build, compare candidates with `framedash perf-diff`, and fail CI when a configured regression threshold is exceeded.

## Requirements

- Unity 2022.3+

## Installation

Add via Unity Package Manager using the git URL:

```
https://github.com/crane-valley/framedash-unity-sdk.git
```

To pin a release, append a tag, e.g. `https://github.com/crane-valley/framedash-unity-sdk.git#v0.1.10`.

> **Test sources are intentionally excluded from this public distribution.** The private monorepo keeps the engine-free NextUnit harness under `Tests/` for SDK development. It is omitted from the UPM git package because Unity would import those C# files without the NextUnit NuGet dependency, leaving the NextUnit APIs unresolved. There is no `Tests/` folder in the package installed through the git URL.

## In-Editor Quickstart (fastest first activation)

Want real data on a heatmap before wiring the SDK into your game? The **In-Editor
Quickstart** sample activates your project from Play mode in about two minutes --
no CI build and no real players.

Your project activates on its first **map-qualified** event: an explicit
`Track(eventName, mapId)` with a non-empty, registered `map_id`. (The automatic
performance heartbeat sends an empty `map_id` and does not count.)

1. **Register a map.** In the dashboard, open your project's **Maps** page and click
   **Generate demo** (or upload a map image). Copy a `map_id` from the list -- the
   heatmap 404s on an unknown map, so it must already exist.
2. **Import the sample.** In **Package Manager -> Framedash Telemetry SDK ->
   Samples**, click **Import** next to *In-Editor Quickstart*.
3. **Add + configure.** Add the `FramedashQuickstart` component
   (**Framedash > Framedash Quickstart**) to an empty GameObject, then set its
   **Api Key** (an **Ingest** key -- it needs the `events:write` scope; a read/admin
   key is rejected by ingest) and **Map Id**.
4. **Press Play.** One map-qualified event is sent automatically (your project
   activates); press the send key for more points (the send-key shortcut needs the
   legacy Input Manager; on Input-System-only projects it is disabled, but the
   automatic activation still works). Open that map's heatmap in the dashboard to
   see them.

These are **real** events (not the dashboard's synthetic "Generate demo" data), so
they count toward activation. The sample's logic is **Editor-only** (every member is
wrapped in `#if UNITY_EDITOR`), so it is stripped from player builds and never sends
telemetry from a game; only an inert empty component remains if you leave it attached.
See `Samples~/InEditorQuickstart/README.md` for the full walkthrough.

## In-Editor Cloud Heatmap

Open **Window > Framedash Heatmap** to inspect aggregated cloud telemetry directly
in the SceneView without entering Play mode. Configure a Read API Key with the
`analytics:read` scope and the Project ID, refresh the map list, select a map, then
click **Fetch** and enable the overlay. If the key comes from
`FRAMEDASH_ANALYTICS_API_KEY`, the editor uses it only with the default origin or
with a base URL supplied by `FRAMEDASH_API_BASE_URL`. To use a self-hosted API,
set that environment variable before launching Unity or enter the key in the heatmap window.

The editor requests XYZ aggregation automatically. Cells with a measured `z`
coordinate render as translucent voxels centered on that recorded height; an older
server response without `z` remains visible as a flat cell at the map's minimum Z.
The mesh is cached when data is fetched and drawn once per SceneView repaint. It is
suppressed while the Editor is in Play mode and resumes afterward if the overlay
toggle is still enabled.

The **Framedash Heatmap** SceneView overlay provides **Show**, **Frame**, and
**Controls** actions. Closing the controls window does not remove a loaded overlay;
**Frame** focuses the SceneView on its current bounds. The selected map and overlay
preference persist per project, and an open controls window restores its map list
and refetches enabled heatmap data after a script/domain reload. The controls also
show the cell count, maximum weight, and the low-to-high color legend. Map selection
and refresh controls stack vertically so names remain readable in narrow docks.

The SDK still records raw Unity `Vector3` positions. Register the map as Y-up using
the dashboard Upload Map "Up axis" select or the CLI sidecar `up_axis: "y"` with
`"version": "1.1"` so the dashboard bins X/Z and the overlay draws on the X/Z ground
with height along Y. After changing a map's up axis, click **Refresh Maps**.

**Height Offset** moves along Y for Y-up maps and is still only a display translation; it
does not rewrite cloud coordinates. A Unity top-down orthographic capture (camera
looking down -Y, up = +Z) matches the map image orientation directly.

## Components

| File | Description |
|------|-------------|
| `TelemetrySDK*.cs` | Main entry point — initialization, configuration, tracking, delivery, persistence, and session lifecycle |
| `TelemetryEvent.cs` | Event data model |
| `TelemetrySerializer.cs` | Event serialization |
| `ProtobufWriter.cs` | Protobuf binary encoding |
| `TransportLayer.cs` | HTTPS transport with gzip compression |
| `SessionManager.cs` | Session ID and metadata management |
| `PerformanceCollector.cs` | Automatic FPS, frame time, GPU time, memory collection |
| `SamplingPolicy.cs` | Configurable event sampling and throttling |
| `EventBuffer.cs` | Batched event buffering before transmission, default 10,000 events |

## Automatic Events

The SDK automatically sends the following events with `Source=Automated`. These bypass sampling policy and always fire regardless of the configured sampling rate.

| Event | Trigger | Description |
|-------|---------|-------------|
| `session_start` | Once, on initialization | Guarantees the backend sees at least one event per session |
| `perf_heartbeat` | Every 10 seconds | Continuous performance baseline (FPS, frame time, GPU time, memory); optionally carries disk I/O (`io.*`) and extra memory readings (`mem.*`, see below) |

Both events include full performance metrics from `PerformanceCollector`. The heartbeat timer uses `Time.unscaledDeltaTime`, so it continues during `timeScale=0` (pause menus).

## Automatic Flush

The SDK requests a flush at 100 buffered events, after 30 seconds, or when its
payload estimate reaches 102,400 bytes. The estimate is a fixed 500 bytes per
event; it does not measure attribute text, encoded Protobuf, or gzip bytes.
With the defaults, the 100-event trigger fires before the size estimate reaches
its limit. For example, 80 attribute-heavy events still count as 40,000 estimated
bytes even when their encoded payload is larger than 100 KiB. Transport separately
splits oversized serialized requests to respect its payload limit.

## Performance Collection

`PerformanceCollector.cs` uses `Time.unscaledDeltaTime * 1000f` for `frame_time_ms` (timeScale-independent). See the [Unity SDK guide](https://docs.framedash.dev/en/sdk/unity/) for setup and supported metrics.

## Disk I/O Metrics

To make asset-loading-induced frame drops visible, the `perf_heartbeat` event can
carry disk I/O window totals (bytes read, read time, and read-operation count
since the previous heartbeat) in the generic metrics map:

| Metric key | Meaning |
|------------|---------|
| `io.read_bytes` | Bytes read during the window |
| `io.read_time_ms` | Total read time during the window (ms) |
| `io.read_ops` | Number of read operations completed during the window |

These keys are attached **only when a source has ever been active**; a build that
collects no I/O leaves them off entirely (absent = not collected, unlike the
always-present frame/memory fields). Query them via the data-export / query REST
API (e.g. `metrics['io.read_bytes']`); there is no dedicated proto or ClickHouse
column yet, and the `framedash perf-diff` CLI gate does **not** compare `io.*` today
(it covers `frame_time` / `memory` / `gpu_time` only -- `io.*` comparison is Phase 2).

- **Automatic capture (development builds / Editor only).** The SDK reads Unity's
  `AsyncReadManagerMetrics` (engine loader I/O: AssetBundles, Resources, scene and
  streaming loads). This API only exists under the `ENABLE_PROFILER` define, so it
  is compiled out of release players and no automatic I/O is collected there. In
  the Editor, launch with `-enable-file-read-metrics` for full coverage. Any engine
  call is wrapped so an unsupported platform simply collects nothing -- it never
  throws.

  Interop: the metrics buffer is process-global, so the SDK reads it
  **non-destructively** (cumulative, computing its own per-heartbeat deltas) and
  never clears it -- a host game or profiling tool that also reads the metrics is
  not disturbed. It calls `StartCollectingMetrics()` once (idempotent) but never
  `StopCollectingMetrics()` (another consumer may have started collection first).
  Leaving collection on carries a small metrics-buffer memory overhead, in dev
  builds / the Editor only. If the host itself clears the metrics, the affected
  heartbeat window is under-counted (re-baselined), never garbage.
- **Manual feed (works everywhere, including release players).** Report your own
  samples -- for a release build, a custom loader, or a virtual file system the
  engine metrics do not see -- and they accumulate into the same heartbeat window:

  ```csharp
  // Call whenever your loader finishes reads (any thread; never throws).
  TelemetrySDK.Instance.ReportIoSample(bytes: 4096, readTimeMs: 8f, ops: 1);
  ```

  Negative or non-finite components are dropped. Automatic and manual data are
  summed within the same window.

## Memory Metrics

Two additional memory readings can ride the generic metrics map:

| Metric key | Meaning |
|------------|---------|
| `mem.vram` | Graphics driver memory allocation, in bytes (`Profiler.GetAllocatedMemoryForGraphicsDriver()`) |
| `mem.heap` | Managed (Mono/IL2CPP) heap bytes in use (`Profiler.GetMonoUsedSizeLong()`) |

Each key is attached **only when the underlying API reports a positive value**;
a platform/build where the API returns 0 (unsupported, or a non-development
player for the driver reading) omits that key entirely (absent = not collected,
same rule as `io.*`). Query them via the data-export / query REST API (e.g.
`metrics['mem.vram']`); there is no dedicated proto or ClickHouse column, and
these are separate from the always-present `memory_used_bytes` Tier-1 field
(`Profiler.GetTotalAllocatedMemoryLong()`) reported by `PerformanceCollector`.

**Dual attach path.** `perf_heartbeat` carries an empty `map_id` and no
position, so it never reaches the spatial heatmap grid query (which requires
`map_id` + cell bounds). To make `mem.*` visible on the heatmap, the SDK also
attaches it to **position-qualified `Track()` calls** -- any call with a
non-empty `mapId` argument:

- The values are sampled from `Profiler` **only on `perf_heartbeat`** (every
  ~10s) and cached; position-qualified events attach the cached reading rather
  than sampling again, so the per-event path never calls into `Profiler` (cheap:
  only cached floats and precomputed key strings).
- The cache is also eagerly sampled once at `Initialize()`, so a
  position-qualified event fired in the first ~10s of a session (before the
  first heartbeat) is not left blind.
- Events with an empty `map_id` (other than `perf_heartbeat` itself, e.g.
  `session_start`, `map_load`) never get `mem.*`.
- If your own `Track()` call supplies a metric with the same key name
  (`mem.vram` / `mem.heap`), your value wins -- the cached reading is never
  appended on top of it.

## Map/Level Load-Time

Measure how long a level/scene takes to load and emit it as a `map_load` event.
The load time rides the generic metrics map (`load_time_ms`) and the loaded map
name rides the attributes map as `attributes["map_name"]`. `map_id` is left **empty**
on purpose (like `perf_heartbeat`): a `map_load` has no world position, so an empty
`map_id` keeps it out of the spatial heatmap and the activation gate, which key on a
non-empty `map_id`. There is no dedicated proto or ClickHouse column yet (web/CLI
charts, grouped by `attributes['map_name']`, and `perf-diff` gating land in a
follow-up PR). Query it today via the data-export / query REST API (e.g.
`metrics['load_time_ms']`). The event flows through the normal `Track` path, so it is
sampled and buffered like any other event.

```csharp
// Time a load with the built-in timer:
TelemetrySDK.Instance.BeginMapLoad("world_1");
// ... load the scene ...
TelemetrySDK.Instance.EndMapLoad();   // emits map_load (map_name="world_1", load_time_ms=elapsed)

// Or report a time you measured yourself (custom/streaming loaders):
TelemetrySDK.Instance.ReportMapLoad("world_1", loadTimeMs: 842.0);
```

The timer uses a monotonic wall clock, so a paused game or changed `Time.timeScale`
does not distort the measurement. Calling `BeginMapLoad` again before `EndMapLoad`
replaces the pending measurement; `EndMapLoad` with no pending `BeginMapLoad` is a
no-op. A NaN/Infinity/negative `ReportMapLoad` time is dropped (not clamped). All
three methods never throw and are no-ops before `Initialize()`. Initialize and
obtain the SDK instance on Unity's main thread, then pass that instance to worker
loaders. `BeginMapLoad`, `EndMapLoad`, and `ReportMapLoad` support worker calls;
events use the latest performance snapshot collected on the main thread. The
timer holds one pending measurement, so overlapping loaders should measure their
own durations and call `ReportMapLoad` separately.

## Field Limits

The ingest pipeline validates every event and rejects the **entire batch** if any single field is out of range -- *after* returning 202, so the drop is silent. To prevent one oversized value from dropping unrelated events in the same flush, the SDK clamps each per-event field client-side (in `FieldClamp.cs`, with `player_id` normalized in `SessionManager.cs`) before buffering:

| Field | Limit | Over-limit behavior |
|-------|-------|---------------------|
| `event_name` | 128 chars | Truncated |
| `map_id` | 128 chars | Truncated |
| `build_id` | 128 chars | Truncated |
| `player_id` | 128 chars | Trimmed, then truncated |
| `position` (x/y/z) | finite, \|v\| ≤ 1e9 | NaN/Inf → 0; magnitude clamped to ±1e9 |
| Attributes | ≤ 50 entries; key ≤ 64 chars; value ≤ 512 chars | Excess entries and empty/null keys dropped; key/value truncated |
| Metrics | ≤ 50 entries; key ≤ 64 chars; value must be finite | Excess entries, empty keys, and NaN/Inf values dropped; key truncated |
| `fps` | 0–1000 | Derived from the raw frame delta; capped at 1000 |
| `frame_time_ms` / `gpu_time_ms` / `game_thread_ms` / `render_thread_ms` | 0–10000 | NaN/negative → 0; capped at 10000 |
| `memory_used_bytes` | 0–64 GiB | Negative → 0; above 64 GiB capped |
| `platform` / `engine_version` | 64 chars | Auto-collected; truncated |

Whitespace-only event names are also dropped (ingest requires a non-empty name).

## Camera Direction

When **Capture Camera Rotation** is enabled (the default), every event records the main camera's yaw and pitch, which powers the direction breakdown on the heatmap cell-detail view. The SDK samples `Camera.main` once per frame and stamps events with that value (the same per-frame caching used for performance metrics); initialize and shut down the SDK on Unity's main thread. Worker threads may call `Track()` through the initialized instance. An admitted tracking call finishes before shutdown drains its queue or reinitialization replaces its session. If no camera tagged `MainCamera` exists (for example a headless or dedicated build), the fields are simply omitted. Yaw is normalized to `[0, 360)` and increases clockwise; the direction chart labels yaw 0 as North, with the engine's forward axis as that reference (a game world has no geographic North, so the compass labels are relative). Pitch is `[-90, 90]` (+90 = looking up).

Disable it by unchecking **Capture Camera Rotation** on the `TelemetrySDK` component inspector, or from code (including the `TelemetrySDK.Initialize(...)` path) via `TelemetrySDK.Instance.CaptureCameraRotation = false;`.

## Quick Start

### 1. Initialize once at startup

Attach `TelemetrySDK` to a persistent GameObject and fill the serialized fields,
or initialize it from code:

```csharp
using Framedash;
using UnityEngine;

public sealed class GameBootstrap : MonoBehaviour
{
    private void Start()
    {
        TelemetrySDK.Initialize(
            apiKey: "your-api-key",
            endpointUrl: "https://ingest.framedash.dev/v1/events",
            buildId: Application.version
        );
    }
}
```

### 2. Track gameplay events

```csharp
TelemetrySDK.Instance.Track(
    eventName: "player_death",
    mapId: "map_01",
    position: playerTransform.position
);
```

### 3. Set the player ID after login (optional)

```csharp
TelemetrySDK.Instance.SetPlayerId(playerId);
```

### 4. Sampling

The SDK applies a global sampling rate (default `1.0` = keep all) configured
via the `_samplingRate` inspector field. High-frequency events can opt into a
lower per-event-name rate that overrides the global rate at runtime:

```csharp
TelemetrySDK.Instance.SetEventSamplingRate("ai_pathfind_step", 0.05f); // ~5%
TelemetrySDK.Instance.RemoveEventSamplingRate("ai_pathfind_step");      // back to global
```

Automatic events (`session_start`, `perf_heartbeat`) bypass sampling.

### 5. Automated profiling sessions (CI)

For build-over-build performance gating, tag a run's events with build metadata
so the dashboard and `framedash perf-diff` can compare one build against another.
Call this once after `Initialize()` in your automated-test / profiling entry point:

```csharp
TelemetrySDK.Instance.BeginAutomatedSession(
    buildId:  commitSha,       // -> the first-class build_id field
    branch:   "main",          // -> ci.branch attribute
    commit:   commitSha,       // -> ci.commit attribute
    scenario: "boot_to_menu"); // -> ci.scenario attribute

// ... run the scenario; gameplay + perf_heartbeat events are now tagged ...

TelemetrySDK.Instance.Flush();
TelemetrySDK.Instance.EndAutomatedSession();
```

`branch`, `commit`, and `scenario` ride in the existing event `attributes` map
(`ci.*`), so no schema change is required; the tags apply to every event,
including the automatic `perf_heartbeat` that carries the frame-time / memory /
GPU metrics. A per-event attribute with the same key overrides the session value.

If your CI harness exports the standard Framedash variables (`FRAMEDASH_BUILD_ID`,
`FRAMEDASH_GIT_BRANCH`, `FRAMEDASH_GIT_COMMIT`, `FRAMEDASH_TEST_SCENARIO`) -- the
`framedash run-profile-test` runner exports these for you -- call the
zero-argument overload instead:

```csharp
TelemetrySDK.Instance.BeginAutomatedSessionFromEnvironment();
```

Then gate the build in CI with
`framedash perf-diff --baseline <old_build_id> --candidate <new_build_id> --fail-on-regression`.

Two things to know when wiring this into a real pipeline:

- `build_id` is the dimension `perf-diff` compares. It groups and compares by
  `build_id` (optionally narrowed by map/platform), not by `ci.scenario`, so two
  scenarios under one `build_id` fold into a single aggregate. To compare
  scenarios independently, give each its own `build_id` (for example
  `<commit>-<scenario>`) and treat `ci.scenario` as a queryable label rather than
  a `perf-diff` split key.
- The `ci.*` tags live in the event `attributes` map, which COPPA-redacted
  projects strip on ingest -- under COPPA only `build_id` survives. If you run
  automated profiling on a COPPA project, make `build_id` carry everything the
  comparison must distinguish.

## Per-frame run capture (pilot)

This opt-in API is added in SDK 0.1.8; version 0.1.7 and earlier do not include it.
Install the v0.1.8 tag to use this API. The
[public pilot guide](https://docs.framedash.dev/en/guides/unity-performance-runs/)
covers baseline, unchanged-repeat and candidate measurements on your own PC.
COPPA-enabled organizations cannot use this pilot: server-side redaction removes
its run attributes, and the comparison endpoint returns 403. Local capture/flush
success does not establish eligibility. After initialization and build identity setup, call
`BeginPerformanceRun(PerformanceRunOptions)` on the main thread around a known
scenario. Supply a fresh lowercase UUID v4 `RunId`, `Scenario`, `Hardware`,
`Graphics`, `Resolution`, `Configuration`, actual `Commit`, and `Branch`.
Each declared label and the build ID must be nonblank, at most 128 characters,
and contain no ASCII control characters. Machine profiles are declarations,
not hardware attestation; do not put personal identifiers in them.

`WarmupFrames` defaults to 120 (allowed 0..60,000); `TargetFrames` defaults to
3,600 (allowed 1,000..1,000,000). Monotonic intervals between SDK `Update`
callbacks are collected into 256 fixed bins with exact hitch counts. The first
callback after beginning is excluded. Invalid or >=32,768 ms measurement
intervals count as dropped and cannot pass completion. This is player-loop
wall time, not GPU or present-to-present timing.

Check the boolean from `BeginPerformanceRun`, then call `EndPerformanceRun()`
after scenario completion. An intentional abort uses `completed: false`.
Ending before the frame budget completes, dropped samples, and shutdown without
an explicit successful end remain incomplete. Check completion and the existing
bounded `FlushBlocking` result separately; local capture does not prove delivery.
Begin/end return false if their marker cannot enter the event buffer. An overflow
during capture conservatively prevents a successful end because it can evict the
start marker, even if unrelated telemetry was dropped. Later delivery or buffer
loss still requires checking the server comparison.
CLI 0.1.11 adds `run-diff` to compare run IDs and optional unchanged repeats.
It reports intervals and condition/completeness failures without changing the
existing `perf-diff` gate. `run-profile-test` alone does not enable this capture.

## Synchronous Flush

`Flush()` schedules an asynchronous send and returns immediately. When a level
transition or shutdown can afford a short block, use `FlushBlocking` to wait for
an HTTP acknowledgement. HTTP 202 does not prove durable storage; verify a fresh
marker through an authorized read when persistence evidence is needed.

```csharp
bool delivered = TelemetrySDK.Instance.FlushBlocking(timeoutMs: 2000);
```

- The budget is clamped to 30,000 ms. A `timeoutMs <= 0` returns `false`
  immediately without sending.
- It drives a bounded synchronous socket POST (Unity's coroutine/UnityWebRequest
  path cannot run from a blocked main thread), using the same Protobuf + gzip wire
  format and headers as the normal transport, and honors the same endpoint
  transport-security check (HTTPS, or HTTP only for loopback).
- It never throws and never blocks meaningfully past the budget.
- It loses nothing on failure or timeout. With the offline queue enabled
  the undelivered events are written to the on-disk queue, which is loaded at
  SDK initialization -- so their delivery resumes on the next run (the
  current run's periodic flush does not re-read the disk queue). When the
  offline queue is full, undelivered events stay in memory for a later flush
  and `FlushBlocking` returns `false`. With the queue disabled the
  undelivered events stay in at most two independent retained envelopes and
  the current run's periodic flush retries them. New events remain in the
  bounded producer ring; a blocking retry returns `false` if those events
  must wait for a retained slot. Sustained producer overflow still follows
  the ring's existing drop-oldest policy.
- If a disk append fails, its fresh tail stays in the corresponding retained
  envelope without evicting concurrent producers. The current process retries it,
  and shutdown tries to persist retained tails again. Restored events already on
  disk are not appended again. In-memory data cannot survive process exit or SDK
  reinitialization if persistence remains unavailable.
- A failed offline-queue acknowledgement returns `false` and logs a warning.
  Later positional acknowledgements pause until reinitialization to avoid
  removing the wrong queued prefix. Already delivered events may replay from disk.
- With persistence disabled, `Shutdown` attempts recovered, retained and buffered
  envelopes asynchronously while the player loop continues. Immediate process
  exit can interrupt that attempt; call and check `FlushBlocking` before exit.
- A batch whose delivery confirmation arrives only after the deadline is still
  acknowledged (it was delivered, so it is not resent -- no duplicate); the
  `false` return then only reports that confirmation missed the budget.
- It returns `false` (sending nothing) when the SDK is not initialized, the
  endpoint failed the security check, on WebGL (no sockets), or when called from a
  thread other than the main thread (a warning is logged; the call is never
  marshaled-and-blocked).

## Offline Queue

Telemetry that cannot be delivered right away is written to disk so it
survives a restart. When a batch still fails after its retries, or when events
are still buffered as the app shuts down, the SDK writes them to a small file
under `Application.persistentDataPath` and resends them on the next run. Once
the queue holds 1,000 events, further events stay in memory only and are lost
if the process exits before they are sent.

- Enabled by default. Toggle it with the **Enable Offline Queue** inspector
  field on the `[Framedash]` component, or, for code-only setups, pass
  `enableOfflineQueue: false` to `TelemetrySDK.Initialize(...)`.
- The on-disk queue is capped at 1,000 events; the queue head is never trimmed.
  Events the full queue refuses stay in memory and are sent by later flushes,
  lost only if the process ends before delivery. The file is rewritten
  atomically, so a crash never corrupts it.
- Application pause (`OnApplicationPause(true)`) writes buffered events to disk
  before suspension. If the queue held only the in-memory persisted prefix, the
  new events stay in memory and flush immediately upon resume; otherwise they
  are delivered on the next launch. Nothing is reloaded from disk on resume.
- Only one instance may write a given queue file. The SDK acquires an in-process
  claim and lock file (`offline-queue-<hash>.bin.lock`) at initialization; a
  contending instance runs without offline persistence and logs a warning.
  Separate processes are kept apart only where the runtime enforces file share
  modes (Windows); elsewhere only instances within one process are guaranteed
  apart. The claim is released at `Shutdown`.
- An existing queue file that cannot be read due to an I/O error (such as a
  sharing violation or access denied) is kept untouched for the next launch
  rather than deleted, and nothing is written over it. If the error occurs at
  startup, the SDK runs without offline persistence for that session. Only
  genuinely corrupt or incompatible files are discarded.
- The queue file is partitioned by the ingest configuration (endpoint + API
  key), so moving the same install between local/staging/prod -- or rotating
  keys -- never resends one project's events to another.
- Only transient failures are queued. A permanent client error (a bad API key,
  a wrong path, a 4xx other than rate-limiting) drops the batch instead of
  queuing a payload that could never succeed.
- Restored events are sent before new ones. Once the server confirms delivery
  they are removed from disk; only genuinely undelivered events are kept. An
  acknowledged event is never resent, and an undelivered event on disk is
  never lost (a rare duplicate is only possible if a single oversized batch is
  split and delivered in part). Events the full queue refused are held only in
  memory and are lost if the process exits before they are sent.
- Turn the flag off for a pure in-memory buffer with no disk writes (events
  buffered at shutdown are then dropped, as before).

A best-effort note: a batch that is mid-flight over the network at the exact
moment the process is force-killed is not captured (the same limitation as any
in-flight HTTP request). The queue covers the common cases -- retry exhaustion
and graceful shutdown.

## Collecting Only After Consent

The SDK collects nothing until it is initialized, so a game that needs the
player's consent first initializes it after the player has agreed:

- Do not set an **API Key** on a `TelemetrySDK` component in a scene. A
  component with a key in the Inspector initializes itself in `Start()`; one
  without a key does not, and the `FRAMEDASH_API_KEY` environment variable is
  not read until `Initialize()` is called.
- Call `TelemetrySDK.Initialize(apiKey)` once the player has consented.

Until then there is no session, the offline queue file is not read, and no
request is made. Calls made before that drop their input (`Track()` logs a
warning).

To stop collection, discard buffered data, or delete the offline queue file
after initialization, see [Handling Consent Withdrawal](#handling-consent-withdrawal).

## Handling Consent Withdrawal

If a player withdraws consent while the game is running, call
`ShutdownAndDiscard()` to end the session and delete local telemetry:

```csharp
// Store the player's consent choice in game settings:
SaveConsentChoice(consentGranted: false);

bool queueDeleted = TelemetrySDK.Instance.ShutdownAndDiscard();
if (TelemetrySDK.Instance.IsInitialized)
{
    // The call was refused (for example called off the main thread, or a discard
    // is already running). The session keeps running; resolve the condition and
    // call again from the main thread.
}
else if (!queueDeleted)
{
    // The SDK is not running and the stored queue may remain, so retry
    // DeleteOfflineQueue:
    bool deleted = TelemetrySDK.DeleteOfflineQueue(apiKey, endpointUrl);
    if (!deleted)
    {
        // While deletion returns false, keep the consent-withdrawn state
        // and retry later or at next startup.
    }
}
```

### What It Does

- Ends the active telemetry session.
- Discards buffered events and batches still owned by the SDK without sending or
  persisting them; requests already handed to the network may still complete.
- Drops any active performance run without emitting `perf_run_end`.
- Deletes the offline queue file for the active endpoint and API key.
- Must be called from Unity's main thread; calls from other threads return `false`
  and do nothing.

The normal `Shutdown()` method is unchanged: it ends the session but still
persists or sends buffered events.

### Return Value and DeleteOfflineQueue

`ShutdownAndDiscard()` returns `true` only when the on-disk offline queue file is
confirmed deleted. It returns `false` if the call is refused (called off the main
thread, SDK not initialized, or a discard is already running) or if the queue
file could not be confirmed deleted (for example due to file locking). When
refused, an initialized session keeps running.

To tell the cases apart, check `TelemetrySDK.Instance.IsInitialized` after the
call: if the SDK is still initialized, the call was refused; otherwise the
SDK is not running and the stored queue may remain. In that case, retry queue
deletion using `DeleteOfflineQueue`: while it returns `false`, keep the
consent-withdrawn state and retry later or at next startup.

On WebGL, both `ShutdownAndDiscard()` and `DeleteOfflineQueue()` always return
`false` (when not refused), because the browser's stored IndexedDB copy cannot
be confirmed deleted. A retry cannot confirm deletion. Keep consent withdrawn
and treat deletion as unconfirmed; do not initialize while consent remains
withdrawn. Consequently, re-consent on WebGL initializes without a confirmed
deletion, so events stored before the withdrawal may be sent.

```csharp
bool deleted = TelemetrySDK.DeleteOfflineQueue(
    apiKey: "your-api-key",
    endpointUrl: "https://ingest.framedash.dev/v1/events"
);
```

- Static method, callable only on the main thread while the SDK is not initialized
  (returns `false` if initialized or if a discard is in progress).
- Both parameters are required (`endpointUrl` is nullable). Passing a null or
  empty `endpointUrl` uses the built-in default
  (`https://ingest.framedash.dev/v1/events`). This is not necessarily what
  `Initialize` used, as omitting `endpointUrl` retains the component's configured
  endpoint. If a custom endpoint was used, passing an empty `endpointUrl` targets
  the default endpoint's file and can return true while the real queue remains.
  Pass the resolved endpoint URL and API key that the session actually used.
  Passing an empty `apiKey` returns `false`.

### Startup While Consent Is Withdrawn

The SDK does not persist consent state across game restarts; your game must store
the player's consent choice. While consent is withdrawn:

- Do not call `TelemetrySDK.Initialize(...)`, as initialization reads and replays
  the stored offline queue.
- Keep the **Api Key** field on any scene `TelemetrySDK` component empty so it
  does not auto-initialize in `Start()`. (A component instance that was previously
  discarded latches itself and will not auto-initialize in a later `Start()`.)
- Call `TelemetrySDK.DeleteOfflineQueue(apiKey, endpointUrl)` at startup if an
  offline queue from an earlier consented session may remain on disk.
  Both `ShutdownAndDiscard()` and `DeleteOfflineQueue()` check the main thread
  against a thread ID captured in
  `[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]`.
  Before that capture runs, both return `false` even on the main thread. A game
  callback running in that same phase may execute before the ID is captured and
  be refused (`false`). In practice `ShutdownAndDiscard()` runs after
  `Initialize`, but call `DeleteOfflineQueue()` from `BeforeSceneLoad` or
  later, or from a `MonoBehaviour` `Awake()` or `Start()` method.
- When the player grants consent again later, calling `TelemetrySDK.Initialize(...)`
  starts a new session. If consent is granted again before deletion is confirmed,
  the game must resolve the remaining queue (`DeleteOfflineQueue` returns `true`)
  before initializing; otherwise initialization may replay events collected
  before the withdrawal.

### Boundaries and Limitations

- **Network handoff:** A request already handed to the network stack before the
  call may still complete transmission. Requests or fallback tasks left by an
  earlier session that ended with the normal shutdown (`Shutdown()`) are not
  cancelled by this call.
- **Concurrent threads:** Discard does not stop concurrent tracking calls from
  other threads. Stop your game's worker-thread tracking calls before calling
  `ShutdownAndDiscard()`. Calls made after discard returns record nothing.
- **Shared queue files:** The offline queue is partitioned per endpoint and API
  key, not per player. Deleting the queue removes all unsent events for all
  players recorded in that file.
- **Cross-process locking:** Another running instance of the game writing to the
  same queue file is not stopped. Cross-process exclusion depends on whether the
  runtime enforces `FileShare.None` across processes. An empty `<queue>.lock`
  claim file remains on disk after deletion.
- **Log callbacks:** Never call `ShutdownAndDiscard()` or `DeleteOfflineQueue()`
  from `Application.logMessageReceived`, `Application.logMessageReceivedThreaded`,
  or a custom `ILogHandler` (`Debug.unityLogger.logHandler`) that receives
  Framedash SDK logs, as this can deadlock; and do not destroy the SDK
  GameObject from a log callback.

## Local Development

To point the Unity SDK at a local Framedash stack:

1. Follow the local setup guide in the root README of the Framedash monorepo to start Docker services. Then create the local environment files from the checked-in examples:
   ```bash
   cp apps/web/.env.example apps/web/.env.local
   cp apps/ingest/.dev.vars.example apps/ingest/.dev.vars
   cp apps/consumer/.dev.vars.example apps/consumer/.dev.vars
   ```
   Edit these files as described in the root setup guide.
2. Start the ingest Worker locally:
   ```bash
   pnpm --filter @framedash/ingest dev
   ```
3. Initialize the SDK with the localhost ingest endpoint:
   ```csharp
   TelemetrySDK.Initialize(
       apiKey: "your-local-api-key",
       endpointUrl: "http://localhost:8787/v1/events",
       buildId: Application.version
   );
   ```

The local API key must exist in your local PostgreSQL `api_keys` table. Create
one via the dashboard at `http://localhost:3000`.
