# Bugsee Anteater Fields Sample

Standalone Unity **2021.3+** project that exercises the local `com.bugsee.unity` package
inside an **open grassy field with hills** — a procedural, animal-like coral anteater,
third-person camera, and twofold Bugsee controls:

1. **Floating HUD** (top-right) — three status lines (`launched=… status=… blackout=…` with the last status message,
   `lc:` the last lifecycle event, and the filter counters `flt on|off nR/S lD/S bD/S`), then Show/Hide Bugsee HUD with
   Report, Upload, Blackout, Log, Feedback, Identity and Debug… (the debug panel) below it
   (**Blackout** also toggles day ↔ night: sun/shadows ↔ moon/stars/weaker shadows)
2. **Hilltop actions** — each hill groups related Bugsee APIs; walk onto it and **tap the action bubble**

Every action is reachable without passing through any other.

## Open

1. Unity Hub → **Open** → select this folder (`Samples~/BugseeMiniGame`).
2. Use Unity **2021.3** (matches the SDK package).
3. Package Manager resolves `com.bugsee.unity` via `file:../../..` (repo root; path is relative to `Packages/`).
4. Nothing else to install: the package has no dependencies (no EDM4U, no scoped registry).

## Set your app token

Either:

- Select `MiniGameBootstrap` in the scene and set **Bugsee App Token**, or
- Edit `Assets/Scripts/MiniGame/MiniGameBootstrap.cs` inspector field after first import.

Without a token, Launch is skipped and the HUD status explains why. The Editor build never reaches a native SDK: it calls the
no-op bridge, so `IsLaunched` stays false and the e2e scenarios below only make sense on a device or simulator.

## Play

On first launch you get a short onboarding strip (until you move, or ~8s):
**WASD or left stick · climb a hill · tap the bubble**.

| Control | Action |
|---------|--------|
| WASD / arrows | Move anteater |
| Left half of screen (drag) | Virtual stick (mobile) |
| Approach hilltop beacon | Action bubble appears — **tap/click** to run |
| E / Space | Run the selected action of the hill in range (shown as `> name` in the bubble list) |
| Q / Tab | Select the next action of the hill in range |
| `` ` `` or F1 | Toggle full debug panel |
| Yellow orbs | Score + `Bugsee.Event` |
| Red hazard orbs | `LogException` |

Walk cycle + swaying trees + drifting pollen keep continuous motion visible for stutter QA.

### Hilltop actions

The 13 hills (one per action group) reach every method of the `Bugsee` facade except the synchronous `Relaunch(options)` (the
Relaunch bubble calls `RelaunchAsync`; Launch and Stop bubbles call `Launch` and `Stop(completion)`, and the Lifecycle hill the
async forms): Status, ShowReportDialog, Upload, `CreateReport` and the report draft, Notify, TestCrash, Log / Trace / Event /
LogException / LogUnhandledException, Blackout, Identity and attributes, secure rectangles, CaptureViewHierarchy,
ResetVideoCapturePermission, Feedback, Appearance, the three filters, the report handler, the lifecycle listener,
`GetLaunchOptions`, `GetExchangeFactory` + `AddNetworkEvent`, `AddBreadcrumb`, `StartTransaction`,
`DeleteCollectedDataOnDevice`, but not every member of the types they return: see the list below the table. A bubble that
needs no input runs at once; the others open a form.

| Hill | Bubbles (SDK call) |
|------|--------------------|
| Reporting | Report (`ShowReportDialog`), Upload, Report Hdlr, Hierarchy, **Notify** (`Notify`: form with title, body, severity, `key=value` fields, urgent) |
| Reports | **New Report** (`CreateReport`), **Edit Report** (form: `Description`, `Email`, `Severity`, `SetLabels`/`AddLabel`/`ClearLabels`, `SetAttribute`/`RemoveAttribute`/`ClearAllAttributes`, `AddAttachmentBytes` + `IAttachment.SetData(string)`, `AddAttachmentFile`, `ClearAttachments`), **Send Report** (`Upload(IReport)`), **Discard Report** (`Discard`); one draft at a time (stopping the SDK or deleting its data closes the SDK's open report, so the sample drops the draft: make a new one) |
| Exchange | **Breadcrumb** (`AddBreadcrumb`: category, message, level), **Network Event** (`GetExchangeFactory` + `AddNetworkEvent`: a started and a completed POST to a `.../password-reset` URL, the kind of URL the Filters bubble's network filter redacts; the filter counters on the HUD show it ran) |
| APM | **Start Txn** (`StartTransaction`), **Child Span** (`StartChild`), **Finish Txn** (`Finish`); while a transaction is open, every yellow orb you collect becomes a finished child span |
| Logging | Log Bundle, Log Levels, Exception, **Log Unhandled** (`LogUnhandledException`), Test Crash |
| Attributes | Set / Get / Clear Attr, Clear Attrs |
| Identity | Set User ID, Get ID, Identity, Clear ID |
| Blackout | Blackout, Pause/Resume (old) |
| Privacy | Set Secure Rect, **Remove Rect** (`RemoveSecureRectangle` of the rect last added), Clear Rects, Reset Video |
| Feedback | Feedback, Greeting, FB Listen |
| Session | Launch, Relaunch, Stop, Status, Lifecycle (listener) |
| Lifecycle | **Launch Async**, **Relaunch Async**, **Stop Async** (`LaunchAsync`/`RelaunchAsync`/`StopAsync`; the status line shows the result), **Launch Options** (`GetLaunchOptions`, all keys in the log, values of token/endpoint-like keys redacted), **Delete Data** (`DeleteCollectedDataOnDevice` behind a confirm; the SDK stays stopped until you launch it again) |
| Appearance | Appearance (colors), **Texts** (`Appearance.SetString`/`GetString` for the report placeholders; an empty field restores the default), Filters |

The SetSecureRect, SetAttribute, SetUserIdentifier, Appearance, Breadcrumb, Edit Report, Notify and Texts bubbles
open IMGUI forms for input (they block game input while open); Delete Data opens a confirm dialog.
All 13 hills place for every world seed (14 would not, at the current gap), and a warning is logged if the world ever has fewer
summits than hills.

Not reachable from the hills: the synchronous `Bugsee.Relaunch(options)` (no bubble calls it; the `blackout` scenario calls `Relaunch()` on both platforms, and the iOS launch with `BUGSEE_E2E_RELAUNCH_FIRST` = 1 calls it with options), and these members of the objects the facade returns
(the `interactions` and `apm*` e2e scenarios call some of them, no bubble does):
`IReport.Summary` and `Type` of a draft (`Summary` only inside the report handler), `IReport.Attributes` and `GetAttribute` of a
draft (the `interactions` check reads them back), `IAttachment.SetData(byte[])` and the `Name` / `Filename` / `MimeType`
setters, `ISpan.SetName` / `SetDescription` and the `Operation` getter (`apm` and `apmoff` call them; `ISpan.SetAttribute`
runs from the orb pickups of an open transaction), and `INetworkEvent.IsOverride`, `ErrorShortMessage` and `ErrorDescription`
(the Network Event bubble sends a started and a completed event, never a failed one). The filters are observable only through
the HUD counters and the filter check below, not through anything a player sees.

## Platforms

| Platform | Expectation |
|----------|-------------|
| **Editor** | Game + HUD work; Bugsee uses no-op bridge (`IsLaunched` stays false). |
| **Android** | Launch with the default capture (`VideoMode.V2`), reports, blackout, the filter counters and the `filters` check, and every bubble. `DirectBuffers` (the experimental Unity-side frame pusher) is opt-in: pass the intent extra `bugsee_frame_pusher` = `1` (the shipped scene adds `BugseeSampleBootstrap` at runtime, so its `experimentalFramePusher` field can only be changed in the code); the wrapper falls back to `V2` with a warning where this Unity cannot run it (see "Experimental: Unity frame pusher" in `Documentation~/index.md`). The `minimal` preset sets its own video mode (`V1`, video off) and so overrides the frame pusher; `detect` and `privacy` leave it alone. |
| **iOS** | Launch + managed/native crash path via `BugseeUnityBridge` + remote SPM (`github.com/bugsee/spm` `7.2.0`). Requires **iOS 15+** (sample Player Settings and the export post-process both set `IPHONEOS_DEPLOYMENT_TARGET` to 15.0). |

### iOS Simulator

`BUGSEE_E2E_IOS_SIM=1` with `E2EBuild.BuildIos` exports a Simulator player (`BUGSEE_E2E_IOS_SIM_ARCH`, default arm64 on an Apple silicon Mac). Unity 2021.3 only ships an x86_64 Simulator player, which Apple silicon iOS 26+ simulator runtimes cannot install; use 2022.3 or newer. Built with the iOS 27 SDK, Unity 2022.3's player aborts at launch on an iOS 27 runtime (`UIScene life cycle is required for apps built with this SDK`): run it on an iOS 26 runtime, or stamp an older SDK into the built executable (`vtool -set-build-version iossim 15.0 26.0 -replace -output <exe> <exe>`, then `codesign --force --sign - --deep <app>`). On the Simulator the iOS SDK logs no exception and produces no native crash report, so scenarios that depend on them need a device.

## Build for e2e (`E2EBuild`)

`Bugsee.Sample.Editor.E2EBuild.BuildAndroid` and `BuildIos` (Unity `-batchmode -executeMethod`) build the sample with these
environment variables (the full list is in `Assets/Editor/E2EBuild.cs`): `BUGSEE_APP_TOKEN` (required; baked into the build and
used for symbol upload), `BUGSEE_ENDPOINT` (API host without `/v2`), `BUGSEE_E2E_BACKEND` (`il2cpp` default | `mono`),
`BUGSEE_E2E_DEV` (`1` default | `0`), `BUGSEE_E2E_ARCH` (Android: `armv7` | `arm64` | `both`; default arm64 for IL2CPP, armv7 for Mono; `arm64` and `both` are IL2CPP only, a Mono build rejects them because Unity ships no ARM64 Mono runtime; a set value is added to the default output name), `BUGSEE_E2E_MINIFY`, `BUGSEE_E2E_OUT`, `BUGSEE_E2E_FORMAT` (Android: `apk` default | `aab` | `export`, a Gradle project), `BUGSEE_E2E_LAUNCH_TOKEN` (launch with a token other than the build's, to see the token-mismatch warning), `BUGSEE_E2E_NO_TOKEN` = 1 (build as a CI without the token: a dummy launch token and no symbol upload), and for iOS `BUGSEE_E2E_IOS_SIM`,
`BUGSEE_E2E_IOS_SIM_ARCH`, `BUGSEE_E2E_APPEND`, `BUGSEE_E2E_SETTING_DEV`. A build modifies the tracked `ProjectSettings`.

The sample sets the SDK-internal `$$ENDPOINT` launch option (from `BUGSEE_ENDPOINT`; both platforms) and `$$DEBUG` (Android only; the iOS SDK has no such option) with `SetCustomOption` and the raw keys in `InternalOptionKeys`: the native manifests mark them hidden, so the package has no typed `Endpoint`/`Debug` option (#108).

## Build Android

1. Switch platform to Android.
2. Set a real Bugsee app token on `MiniGameBootstrap`.
3. Build & Run on device.

Each build declares `bugsee-android:7.7.0` + `bugsee-android-ndk:7.7.0` in the generated
`unityLibrary/build.gradle` (core publishes no transitives; NDK is explicit); no custom Gradle templates are needed (the sample ships none; the package copies Unity's own default templates, so it builds on Unity 2021.3 and Unity 6).
Gradle plugin `4.1.1` is applied on Unity 6+ launcher templates (`ndk { enabled = true }`).

## E2E scenarios and launch switches

A scenario is chosen by the Android intent extra `bugsee_e2e` or the iOS environment variable `BUGSEE_E2E_SCENARIO` (on a
simulator with the `SIMCTL_CHILD_` prefix); it also arms itself when an endpoint override is set (default scenario `sig`); an unknown name also runs `sig`, so check the `armed scenario=` log line. The
checks below log `[Sample] <scenario> PASS|FAIL ...` lines ending in `<scenario> e2e done failures=N`; the other scenarios only
fire something and are judged by what reaches the backend or the log. `Tools~/scripts/e2e-android.sh` (path from the repo root)
runs scenarios on one Android device.

| Scenario | What it does |
|----------|--------------|
| `interactions`, `actions`, `filters`, `presets`, `nested`, `lifecycle` | self-checking (`PASS`/`FAIL` lines), described below; `nested` sends a handled exception with a three-level `InnerException` chain and checks that its payload has 3 levels and 2 `cause` keys (`[Sample] nested PASS levels=3 causes=2`) |
| `vh` | self-checking (issue #111): calls `Bugsee.CaptureViewHierarchy()` twice and checks the native SDK asked and the wrapper built a non-null managed tree within the SDK's 500 ms window (development build only; it stops with a `SKIP` line when the preset turned `CaptureViewHierarchy` off). Then it registers a screen-sized secure rectangle with `AddSecureScreenRectangle`, captures again and checks the wrapper's debug line reports at least a quarter of the labelled nodes secured (the share of nodes that carry a label is read from the reply before the rectangle: nearly all with names, fewer at the default level; the sliced walk reaches 50-170 nodes in a development build, and the first ones include some outside the screen) (component list dropped, and the name at the `CaptureSceneGraph` levels that send names; at the default level a node without a component has no label and is not counted; a secured node still writes its `class_name`, the type of the component that names it, and its bounds), and that the count is 0 again after `RemoveSecureScreenRectangle`. It does not prove the reply reached a report. A capture in the sample is truncated whenever the walk's time ends before its 1729 active objects are read (always in a development build and on a slow phone; a release build on an iPhone XS usually reads them all), so do not expect a complete tree. Use `WAIT=40` with `Tools~/scripts/e2e-android.sh` (the default 25 s can lose the `done` line; the four captures and their waits take about 7 s after the scenario starts) |
| `vhscale`, `vhscaleunsliced` | measurement, not self-checking (managed view hierarchy performance; the extra `bugsee_scene_graph` / `BUGSEE_E2E_SCENE_GRAPH` sets the `CaptureSceneGraph` level as for `vhscene`, for example `scenewithnames` to measure the cost of object names against the default, which reads none): for N = 500, 1500, 5000 and 20000 it builds a synthetic scene (N objects, about 60% cheap 3D renderers on one shared mesh and material and 40% RectTransforms under an overlay canvas, nested in groups, some rotated), records 300 idle frames, then calls `Bugsee.CaptureViewHierarchy()` 8 times (1.5 s apart) and logs `[VHSCALE] n=.. ceiling=.. run=.. outcome nodes chars mainMs slices maxSliceMs workerMs workerStartMs treeWrittenMs totalMs truncated cut snapshotSlots snapshotKB heapKB frames p50/p95/p99/max` per capture (main-thread ms of the snapshot, worker ms of the write, when the worker started and when the tree's JSON was complete, request-to-reply ms; `snapshotKB` is the size of the arrays the walk filled, `heapKB` what the managed heap in use grew by from the call to the reply with the collector switched off for that time, so everything both threads allocated, with the game's own allocations in it: an `idle heap growth over 30 frames` line per N gives that floor; the frames are those from the call to 300 ms after the reply) and a `[VHSCALE] summary` line per N with idle against capture-window percentiles. The numbers come from `Bugsee.Internal.ManagedViewDiagnostics`, so it works in release builds (the wrapper's own log line is enabled for it). `vhscaleunsliced` makes the wrapper take the whole snapshot in one frame instead of 5% slices. Optional extra `bugsee_vh_counts` (iOS `BUGSEE_E2E_VH_COUNTS`) = a comma separated list of N (for example `1000,5000`) replaces the default list (`0` is the sample's own world as it stands: no synthetic object and the camera as the game set it, so the 3D scene block holds what the game draws); each capture line ends with `replyNodes replySceneObjects boxesWithoutNode`, counted in the reply itself (the tree's node ids, the scene block's objects, and the objects whose id is no node's: must be 0, the viewer links a box and its row by the id); optional extra `bugsee_vh_max_nodes` (iOS `BUGSEE_E2E_VH_MAX_NODES`) = a comma separated list of node ceilings for the tree, each measured on every scene (`0` is the SDK's own, 8000; `1500,0` compares the cap the tree had before with it in one launch); each capture line also carries `usPerNode` (mainMs per node), and a `[VHSCALE] reads check PASS\|FAIL` line compares the walk's corner math with `RectTransform.GetWorldCorners` bit for bit (it only logs; `vhscene` fails on a mismatch). Run with `bugsee_e2e` = `vhscale` and read logcat (`adb logcat -s Unity \| grep VHSCALE`); it takes about 2 minutes (the 20000-object scene builds in a few seconds) |
| `vhscalepause` | measurement, not self-checking: for each N of `bugsee_vh_counts` (iOS `BUGSEE_E2E_VH_COUNTS`, default `0,5000`: the sample's own world as it stands, then 5000 synthetic objects) it asks for a capture 8 times and, in the first frame the capture runs, does what a pause of the player does to it (`ManagedViewDiagnostics.FlushAsOnPause`: the rest of the walk is read at once on the main thread, as `OnApplicationPause` does, without pausing anything), and logs `[VHSCALE] pause n=.. run=.. callMs ..` (`callMs`: the whole unsliced read) with the reply's `replyNodes replySceneObjects boxesWithoutNode`, and a `[VHSCALE] pause summary` per N; ends with `[VHSCALE] done` |
| `vhscaleupload` | not self-checking: for each N of the extra `bugsee_vh_counts` (iOS `BUGSEE_E2E_VH_COUNTS`, default `2000,5000,20000`) it builds the synthetic scene of `vhscale` in front of the main camera (objects spread and kept at their drawn size so the viewer shows a picture), lets it stand, takes one managed view hierarchy capture (`[VHSCALE] upload n=..` line) and uploads ONE manual report titled `e2e-vhscale-<N>-<runId>`, so the stored `viewtree` and its `scene` block can be opened in the web viewer. `bugsee_vh_slice_ms` (iOS `BUGSEE_E2E_VH_SLICE_MS`, default 1000 = the whole snapshot in one frame; 0 = the SDK's 5% slices, which on a phone leave the scene block empty with `skipped: time_budget`). `bugsee_vh_max_nodes` (iOS `BUGSEE_E2E_VH_MAX_NODES`) sets the tree's node ceiling for these captures (default: the SDK's own, 8000; `1500` is the cap the tree had before, for a report to compare with). `bugsee_scene_graph` (iOS `BUGSEE_E2E_SCENE_GRAPH`) picks `all` (default) or `namesonly`. About 30 s per N (with `Tools~/scripts/e2e-android.sh` use `WAIT=150` or more, the default 25 s stops the app after the first report); development or release build |
| `vhsecurescale` | self-checking (issue #291): builds an overlay canvas with a card (it carries a component, so it has a label to lose also at the default `CaptureSceneGraph` level, which sends no names), registers a secure rectangle exactly over it (`AddSecureScreenRectangle`), captures the managed view hierarchy at the native resolution and again after `Screen.SetResolution` to half, and compares the wrapper's secured-node counts (the scene's own objects are switched off for the run so the count is stable) (`[VHSECURESCALE]` lines, `[Sample] vhsecurescale PASS\|FAIL`); the two must be equal. Before the fix the half-resolution capture did not secure the card. Release builds work (the count comes from `ManagedViewDiagnostics`); the scenario sets the resolution back at the end |
| `vhscene` | self-checking: the 3D `scene` block of the managed view hierarchy on a real scene. It switches the scene's own objects off and builds the spec's handedness fixture out of engine objects (a perspective camera at the origin, an orthographic one drawing into the bottom-left quarter, a 1 x 2 x 3 box turned 30 degrees, a cube beside it), plus a box under a rotated and non-uniformly scaled parent, a mirrored box, a sprite and a canvas in each render mode (world space, screen space with a camera, overlay; the world and camera ones must be `ui` planes, the overlay one must stay a tree node). It reads back the JSON the wrapper replied (`ManagedViewDiagnostics.LastReply`) and checks the camera and box values the spec prescribes, the nested box against the engine's own transform, that each box projected through the emitted camera lies inside its node's `bounds`, and that a screen-sized secure rectangle withholds every name and component list and leaves the scene geometry. The launch option comes from the extra `bugsee_scene_graph` (iOS `BUGSEE_E2E_SCENE_GRAPH`) = `none` \| `structure` \| `structurewithnames` \| `scene` \| `scenewithnames` (unset = the default, Scene; the earlier `namesonly` and `all` are read as the two levels with names): with `none` the reply must be null, at the `structure` levels a tree with no `bounds` and no `scene`, and only at the `withnames` levels may a node carry a name (without them the fixture's object names must be nowhere in the reply and the root must carry `names_omitted`, which it must not carry with them; the nodes are found by id and checked for their class and component list: a cube is `MeshRenderer`, the scenario's runner object is labelled by its script, a camera is `Camera`). The reply is also written to `persistentDataPath/vh-scene-<level>.json` (`run-as` on a development Android build). Release builds work (`[Sample] vhscene PASS\|FAIL`, `done failures=N`) |
| `vhsecure` | not self-checking (issue #229): registers a secure rectangle over the top half of the screen (`AddSecureScreenRectangle`), uploads a manual report titled `e2e-vhsecure-<UTC HHmmss>` and removes the rectangle. Used to read the stored `viewtree` of that report on the dashboard: every node that overlaps the top half, or has no bounds, has no `name` or component list, while a report from the `upload` scenario (no rectangle) has its component lists, and its names when launched with a `WithNames` level of `CaptureSceneGraph` (`bugsee_scene_graph`; the default sends no names). Staging runs (made when names were always sent): 762 of 1394 nodes secured on Android, 856 of 1500 on an iPhone XS; the trees were truncated at the 1500-node cap the tree had then (it is a ceiling of 8000 now), and no specific bottom-half node was confirmed to keep its name. Works on Android and iOS; development or release build (the report is the probe, not the log line) |
| `sig` (default), `handled`, `unhandled`, `pipeline`, `upload`, `labels`, `logerror` | send handled / unhandled exceptions, a pipeline exception, a plain `Upload`, a handled exception with labels, or a Unity `LogError`, to see that a report arrives (`sig` sends three, to check the grouping signature) |
| `crash`, `native`, `abort`, `fatal`, `java`, `hang` | kill the process (or block the main thread) for the crash matrix; one per run |
| `sigraise` | raise SIGSEGV (iOS only; does nothing on Android) |
| `nullderef` | write to an unmapped address, a hardware fault on both platforms |
| `nullref`, `nullrefnochk` | issue #95: whether a .NET null reference reaches the native crash reporter as a signal. `nullref` checks that the SDK launched, that a null read is catchable, that Unity logged the uncaught coroutine exception and that a task faulted (`PASS`/`FAIL` lines); that the process lives on and that the next launch reports no crash are judged by the script or by hand (run it without `PRESET=detect`, which files the uncaught exception as an unhandled report). `nullrefnochk` (IL2CPP only: Mono ignores the option, so nothing dies) reads a null field in a method with IL2CPP's null checks off (a real SIGSEGV; the process dies and the next launch reports `RelaunchedAfterCrash` unless `BUGSEE_E2E_CRASH_SIGNALS` leaves `Segv`/`Bus` out; Android script: counts as a killer). Tagged `[NULLREF]`. Switch (both platforms; on Android pass it by hand as `--es bugsee_crash_signals <n>`, `e2e-android.sh` does not forward it): `BUGSEE_E2E_CRASH_SIGNALS` = a `CrashSignals` bit set (Default = 128) |
| `attrsnoop`, `attrsedit` | a report handler runs on a report with an int, bool, double, string and numeric-looking-string attribute; `attrsedit` also adds, changes and removes attributes. Logged `[ATTRS]` with each attribute's managed type before and after the handler; `attrsedit` also logs `[ATTRS] check ...` PASS/FAIL lines (integers read back as `long`; a list and a map set in the handler must carry their data: JSON text on Android, a managed container on iOS, never a type name) |
| `severity`, `severitylabels` | reports with no severity must take `ReportingDefaultBugPriority` (`bugsee_bug_priority`), an explicit severity must win; `severitylabels` does it with labels. Logged by a handler; ends on an open report dialog to dismiss |
| `trace` | `Trace` with a map, a list, an array, oversized lists (one with an emoji at the cap), a string, an int, a float 1.0 and a `byte[]`; asserts on what the bridge handed to the SDK (`TraceProbe`: the JSON string on iOS, the boxed Java value on Android) and fails if the SDK did not launch. Logs `[TRACE] wire ...` and `[Sample] trace PASS\|FAIL ...` lines ending in `trace e2e done failures=N` |
| `culture` | self-checking: under de-DE and ru-RU sends double, float, decimal and bool values as attributes (read back with GetAttribute, must be 1.5 and true, not "1,5" or "True") and through event parameters, a trace value, LogException fields and a breadcrumb filter (issue #143; only the attribute read-back can detect the bug, the rest is logged as SMOKE ONLY); logs `[Sample] culture PASS/FAIL` lines |
| `netfilter` | four network event filters (pass-through, redacting, one that empties the body, one that returns a replacement event) over events from the exchange factory; each logs what it was handed and left, tagged `[NETFILTER]`, and the run ends with `managed checks` (what native applied is not visible from C#) |
| `options` | logs which launch-option keys the platform gate lets reach the native SDK, tagged `[OPTIONS]` |
| `securerect` | paints a green box at a Unity screen rectangle, registers it with `AddSecureScreenRectangle` and logs the native rectangle the wrapper made of it, tagged `[SECURERECT]`, again whenever it changes (`bugsee_secure_scale` / `BUGSEE_SECURE_SCALE` = N renders at 1/N resolution first, `bugsee_secure_rotate_s` / `BUGSEE_SECURE_ROTATE_S` = S rotates after S seconds); the scenario also logs the bounding box of the rendered green box; compare with a screenshot |
| `sigthreads` | the same managed exception thrown at one site and reported from the main thread and from a worker thread; logs `[SIGTHREADS]` with the client signature and (Android) the SDK's own signature for each, `PASS` (Android only; `INCONCLUSIVE` if the probe could not run, `SKIP` elsewhere) when they agree and the control differs; a plain Java exception is logged as a control that differs per thread |
| `blackout` | logs `IsBlackout` after StartBlackout, EndBlackout, StartBlackout + Relaunch, StartBlackout + Stop and a fresh Launch, tagged `[BLACKOUT]` |
| `feedback` | calls `Feedback.SetDefaultGreeting`, `SetListener` and `ShowFeedbackUi`, then logs the Unity focus (and, on iOS, the view controllers presented over Unity) for 3 s and the count of the wrapper's "Feedback is not available" warning, tagged `[FEEDBACK]`; pass `bugsee_feedback=on` / `BUGSEE_E2E_FEEDBACK=on` for a build made with the add-on (`BUGSEE_FEEDBACK=1` or the `BUGSEE_FEEDBACK` scripting define: expect no warning and the native chat on top), `off` for one without (expect exactly one warning); the native UI is checked on the device (screenshot, `dumpsys`) |
| `videoperm` | calls `ResetVideoCapturePermission` twice and counts the wrapper's warning for the iOS no-op (expected: iOS one, Android none); logs `[VIDPERM] RESULT PASS` or `FAIL`; the iOS warning is once per process, so run it in a fresh process (an earlier Reset call from the debug panel makes it report `already warned` and FAIL) |
| `screenshots` | self-checking (`[Sample] screenshots PASS\|FAIL ...`, ending in `screenshots e2e done failures=N`): in a report handler lists the report's screenshot display ids, reads the screenshot when the report holds one (PNG signature; an API report may hold none, then it seeds display 0), refuses a non-PNG, replaces it with a generated 16x16 PNG and reads it back, removes it and checks `IsScreenshotChanged`; puts the generated PNG back for the upload; also checks a `CreateReport` snapshot lists none and refuses a set |
| `novideo` | self-checking (`[Sample] novideo PASS\|FAIL ...`, ending in `novideo e2e done failures=N`; Android SDK 7.7.0, iOS SDK 7.2.0): a report handler checks `IReport.VideoIncluded` on `novideo-upload-<id>` (`Upload` with `ReportOptions.VideoIncluded = false`), a handled exception with the same option, `novideo-handler-<id>` (the handler sets it false) and `novideo-control-<id>` (left alone); `novideo-create-<id>` is a `CreateReport` report with `VideoIncluded = false`. On the dashboard the first four have no video and the control has one (not checked by the scenario) |
| `readapis` | self-checking (`[Sample] readapis PASS\|FAIL ...`, ending in `readapis e2e done failures=N`): relaunches with known options and compares `GetHostLaunchOptions` with them (and with `GetLaunchOptions`), sets attributes of every type and compares `GetAllAttributes`, adds and removes secure rectangles and compares `GetAllSecureRectangles` |
| `delete` | `DeleteCollectedDataOnDevice`, a relaunch, then an upload |
| `deletescope` | self-checking (`PASS`/`FAIL`): for each `DeleteScope`, makes capture data, a draft report and a report whose upload fails (the SDK is relaunched against a dead endpoint, so its bundle waits for upload), calls `DeleteCollectedDataOnDeviceAsync` and checks the result, the status and the SDK's files left on disk (capture, snapshots, bundles); also the plain call, the default argument, the synchronous scoped overload, two scopes at once and a launch right after the delete |
| `apm`, `apmoff`, `apmleak`, `apmpool`, `apmthrnew`, `apmthrjava`, `apmthrui` | APM stress and API-shape checks |
| `logpath` | self-checking (`PASS`/`FAIL`): feeds `ManagedExceptionPayload.FromUnityLog` the text Unity really rendered for a logged exception, plus synthetic frames with IL offsets, Mono method starts, `#00 pc` and absolute `0x` values, and checks no frame carries an address and `moduleUUID` is set on IL2CPP. It tests `FromUnityLog` itself, not the payload the SDK sent (a normal `Debug.LogException` takes the throw path); also logs the throw path's payload and image, tagged `[LOGPATH]` (issue #105) |
| `shapes` | throw shapes for frame/IP pairing, logged tagged `[SHAPE]` |
| `none` | arm nothing (recovery launch) |

Switches, by platform. Android reads intent extras (`am start ... --es <name> <value>`); iOS reads environment variables, and
only these:

| Switch | Android extra | iOS variable |
|--------|---------------|--------------|
| scenario | `bugsee_e2e` | `BUGSEE_E2E_SCENARIO` |
| run id (stops a crash scenario from firing again when Android restarts the activity) | `bugsee_e2e_run` | `BUGSEE_E2E_RUN` |
| launch preset (`minimal` / `detect` / `privacy`) | `bugsee_preset` | `BUGSEE_PRESET` |
| launch without video (set it on the Simulator, whose video capture crashes the SDK) | n/a | `BUGSEE_E2E_VIDEO=0` |
| iOS crash handler (1, 2 or 3; overrides the preset) | n/a | `BUGSEE_E2E_CRASH_HANDLER` |
| crash signals (a `CrashSignals` bit set, `Default` = 128) | `bugsee_crash_signals` | `BUGSEE_E2E_CRASH_SIGNALS` |
| default report severity (1..5), sets `ReportingDefaultBugPriority` | `bugsee_bug_priority` | `BUGSEE_E2E_BUG_PRIORITY` |
| install a report handler for the callback-timeout checks: `prompt`, `slow<seconds>`, `never` or `filter<seconds>` (a log filter that blocks for N s); and the second after launch at which a worker thread calls `Upload` | `bugsee_handler_mode`, `bugsee_handler_report_s` | `BUGSEE_HANDLER_MODE`, `BUGSEE_HANDLER_REPORT_S` |
| call `Relaunch` as the very first call, with no `Launch` before it | n/a | `BUGSEE_E2E_RELAUNCH_FIRST` = 1 |
| launch from a worker thread | `bugsee_launch_thread` = 1 | n/a |
| show the status bar | `bugsee_status_bar` = 1 | n/a |
| rotate after N seconds / upload a report after N seconds | `bugsee_orient_after_s` / `bugsee_report_after_s` (comma list of seconds) | n/a |
| frame-time log | `bugsee_frame_stats` = 1 | n/a |
| DirectBuffers frame pusher | `bugsee_frame_pusher` = 1 | n/a |
| red-over-blue test pattern and orientation probe log (also starts the secure-rect demo without the pusher) | `bugsee_frame_pattern` = 1 | n/a |
| declare the readback row order | `bugsee_frame_row_order` = `topdown` / `bottomup` | n/a |
| secure rectangles for the video: `l,t,r,b` fractions of the screen, or `px:l,t,r,b` window pixels, `;`-separated; needs the pusher or the pattern | `bugsee_secure_rect`, `bugsee_secure_rect_delay_s` (default 2), `bugsee_secure_rect_remove_s` | n/a |

### Interaction check (`interactions` e2e scenario)

`BUGSEE_E2E_SCENARIO=interactions` (iOS env var; Android intent extra `bugsee_e2e`, e.g. `am start -n com.bugsee.minigame/com.unity3d.player.UnityPlayerActivity --es bugsee_e2e interactions`) waits for the SDK to launch (up to 60 s, then starts anyway and the checks fail), then runs every action of the hills above through the same
`BugseeActionCatalog.Run` item a bubble calls (and the same `BugseeInteractions` method a form's apply button calls), reads the
effect back, and logs `[Sample] interactions PASS|FAIL <name> :: <detail>` lines ending in `interactions e2e done failures=N`.
It covers the report draft (every field and attachment reads back, upload and discard), Notify, Breadcrumb, network events,
the APM transaction with a child span and orb-pickup spans, `LogUnhandledException`, `RemoveSecureRectangle`, the Appearance
strings, `GetLaunchOptions`, and the async lifecycle (`StopAsync`, `LaunchAsync`, `RelaunchAsync`, then a confirmed Delete Data
and a final launch), and ends with the SDK launched. It does not tap bubbles or type into the forms: it checks that the
bubbles' forms open and calls what their apply buttons call. Staging does not show these uploads right away; read the
`[Sample] interactions` lines in the device log.

### Launch presets and the presets check (`presets` e2e scenario)

The sample launches with the same options as before (the `default` preset) unless a preset is chosen: the intent extra
`bugsee_preset` (Android) or the variable `BUGSEE_PRESET` (iOS) set to `minimal`, `detect` or `privacy`; `PRESET=detect
Tools~/scripts/e2e-android.sh ...` passes it on Android. The presets (`LaunchPresets.cs`) sit on top of the sample's own options.
`minimal` and `detect` set every switch (detectors, capture, triggers, the Android exit reasons and WebView options) to opposite
values, so each of those options differs from the SDK default in at least one of them; `detect` also lowers the hang levels, scales
the screenshot and, on Android, sets a WebView domain allowlist; `privacy` is built with `OptionsBuilder` (scaled video, a 1 KB
network body limit, required reporting-form fields, default priorities, `PerformanceUploadMode`; it does not capture screenshots).
The iOS crash handler is set through the typed `IOSLaunchOptions.CrashHandlerType` (`BUGSEE_E2E_CRASH_HANDLER` = 1, 2 or 3 still
overrides it). Two things to know before running a preset by hand: `detect` makes a logged exception fatal
(`TreatUnityLogExceptionsAsFatal`, so the hazard orbs' `LogException` is reported as unhandled), and `privacy` uploads over Wi-Fi
only, which can hold reports on a device or emulator without it. The debug panel (`` ` ``) has a **Launch options** section: the
preset in use, the number of option keys the SDK reports, one button per preset that relaunches with it, and a `GetLaunchOptions`
button that logs every key.

A relaunch REPLACES the SDK's option set on both platforms (the native SDKs do not merge): the options that are not passed again go
back to their defaults, including the endpoint, `CaptureManagedExceptions` and `CaptureUnobservedTaskExceptions` (`TreatUnityLogExceptionsAsFatal`
is only read when the managed exception hooks are installed, so a relaunch that keeps them does not change it), and `Relaunch()` without options resets every option to its default. The Relaunch bubble therefore passes the whole option set of the last launch again (on Android it used to pass
only the video options, on iOS nothing).

`BUGSEE_E2E_SCENARIO=presets` waits for the SDK to launch, relaunches with only the options the sample cannot run without (endpoint, debug, video capture and mode) to learn each other option's SDK default, then
relaunches with each preset in turn (`RelaunchAsync`) and compares every option the sample sent with what
`Bugsee.GetLaunchOptions()` reports (numbers by value; the Android SDK reports enum options by name, such as `V2` or `Verbose`, and
never reports the Unity-only options, so those are not compared there; the SDK's own `$$` keys, on iOS the Android-only options and on Android the iOS-only options (the gate drops them) are left out; at least 5 keys must be compared). An option whose value equals the SDK default proves nothing, so the scenario counts
only the options that differ from the default: every non-default preset must have at least 8, every option the presets set must
differ from the default in at least one preset, and each preset must read back differently from the launch before it. It also
checks that the Relaunch bubble keeps the whole set, that a relaunch with only `Duration` applies it and leaves the others at their
defaults, and that after returning to the default preset the options only the other presets set are back at their defaults.

What this does not prove: on iOS the readback shows the SDK stored the host options as given (also Android-only ones such as
`ReportHandlerCallbackTimeout`), not that each has an effect. Two options of `minimal` and `detect` have a visible effect and are
checked as such: with `CaptureBreadcrumbs` a breadcrumb reaches the breadcrumb filter and without it none does; with `CaptureNetwork`
a network event reaches the network filter and without it none does. The effect of the other options is not observable from the sample.
It logs `[Sample] presets PASS|FAIL ...` lines ending in `presets e2e done failures=N`.

The iOS presets also set `CrashSignals` (on Android only `privacy` does) and the typed iOS-only options of `IOSLaunchOptions` (`CaptureWebSocket`, `CaptureAVPlayer`,
`CaptureVideoPrivacyBlur`, the frame-rate limits, `DataEncryption`, `ReportingUIStyle`, `BuildTarget`, ... #97); `minimal` and `detect`
set the booleans to opposite values and the `privacy` preset sets some through `OptionsBuilder`. Android never sets them and drops them
if they are sent (the `options` scenario sends every one and checks that Android reports none). `CrashSignals` is the exception: both SDKs know it, so the privacy preset's value goes to Android too and the `options` scenario checks it comes back as sent on both. `detect` turns on
`CaptureBluetoothStatus`, which only reports a status when the app itself got Bluetooth permission (the sample never asks, so it reads unknown).

The presets also set the Android 7.4.2 options with typed properties (#96): `MaxDataSize`, `MaxPendingReports` (iOS from SDK 7.0.0), `MaxPendingReportAge` (iOS from SDK 7.0.0) and `NotifyFlushDelay` on both platforms, and on Android the hang and ANR sampling switches, `DetectAndReportExitLowMemoryBackgroundAsError`, `DetectAndReportCrashNdk` and `CrashNdkIncludeTombstoneLogs`. The two NDK keys are compared like the rest: they must come back as sent, on Unity 6 with the Gradle plugin too (the wrapper registers the NDK extension, #226). The `options` scenario sends each at a non-default value and logs `[OPTIONS] key sent=... native=...`.

### Lifecycle check (`lifecycle` e2e scenario, Android)

The `lifecycle` scenario (Android intent extra `bugsee_e2e`, issue #176) runs Launch/Relaunch/Stop sequences once the SDK is launched. Part 1 calls the native
`Bugsee.relaunch/stop/launch` directly and logs what the SDK itself answers (`[Sample] lifecycle RAW ...`): a refused relaunch, two
relaunches in a row, `stop()` during a relaunch, `launch()` during a relaunch's stop, and `stop()` in a relaunch's launch half. The
same scenario in a build that pins another Android SDK version shows what a release changed; PASS/FAIL is judged only when the build
pins SDK 7.4.2. Part 2 runs the same sequences through the public facade (the wrapper's lifecycle machine) and logs
`[Sample] lifecycle PASS|FAIL ...`, ending in `lifecycle e2e done failures=N`. It does nothing on iOS.

### Filter check (`filters` e2e scenario)

`BUGSEE_E2E_SCENARIO=filters` (iOS env var, Android intent extra `bugsee_e2e`) waits for the SDK to launch, turns the Filters
bubble on, and sends what the Network Event and Breadcrumb bubbles send plus, on Android, a Debug line written to logcat. It
waits for each filter's counter to move: the network filter redacts the `password-reset` URL and the body, the breadcrumb filter
drops every breadcrumb (the scenario counts its own `e2e` breadcrumbs apart from the SDK's `http` ones), and the log filter drops
Debug and Verbose lines. `Bugsee.Log(message, level)` lines skip the log filter on both platforms (the native log API defaults to no filtering), while `Bugsee.Log(message, level, true)` lines go through it; the scenario writes one of each (Error level, so it passes the iOS capture level of every preset; the sample's filter drops the opt-in one by its text) and requires the filter to see and drop only the opt-in one. Besides those the log filter sees the captured logs (the Unity log the wrapper forwards, logcat on Android); on iOS which Debug lines it drops depends
on what the SDK logs, so the scenario only requires that it ran there. It then turns the filters off and checks that the SDK calls
no filter any more (the seen counters stay 0), then runs the filters in pass-through mode (nothing dropped; one breadcrumb is left alone, one has only its message edited) to exercise results that carry only the touched fields (#160); it checks that the filter saw the untouched breadcrumb and edited the marked one (the SDK has no read-back, so the applied values are covered by `BridgeTests`). It logs `[Sample] filters PASS|FAIL ...` lines ending in
`filters e2e done failures=N`. The sample launches with `CaptureBreadcrumbs = true`: the option is off by default, and without it no
breadcrumb reaches the breadcrumb filter. The HUD shows the live counters on its `flt on|off nR/S lD/S bD/S` line (redacted or
dropped / seen, for the network, log and breadcrumb filter); the network and breadcrumb filters also log each redaction or drop.

### Native extras check (`extras` e2e scenario)

`BUGSEE_E2E_SCENARIO=extras` (iOS env var, Android intent extra `bugsee_e2e`) waits for the SDK to launch, then checks
`Bugsee.ApplyDefaultNetworkSanitizer` on a hand-built event with a `token=` query value, `user:password@` credentials, an
`Authorization` header and a `password` body field (redacted on Android and iOS, except that iOS leaves the `user:password@` credentials; left as is with a `false` result in the Editor), and inside a
network filter (a filter without it records the raw values, one that calls it does not). It then creates a real
`android.webkit.WebView` (or, on iOS, a `WKWebView` from `Assets/Plugins/iOS/BugseeSampleNativeViews.mm`) and passes it to
`Bugsee.AddSecureWebView` and `RemoveSecureWebView`, and checks that a plain native view and null are refused. On iOS it also reads `UIView.bugseeProtectedView` to check that the SDK holds the view in its hidden-view set after the add and not after the remove (Android has no read-back). It
logs `[Sample] extras PASS|FAIL ...` lines ending in `extras e2e done failures=N`. Whether the secure view redacts the video is not
observable from the scenario; on Android only the return values and the absence of a failure are checked.

### Action check (`actions` e2e scenario)

`BUGSEE_E2E_SCENARIO=actions` (iOS env var, Android intent extra `bugsee_e2e`) waits for the SDK to launch, then runs the same
action-catalog items the bubbles call (Set/Get/Clear Attr, Clear ID, Pause/Resume, Exception) and the hill selection used by
E/Space, and logs `[Sample] actions PASS|FAIL ...` lines ending in `actions e2e done failures=N`.

Notes: `Pause()`/`Resume()` are obsolete aliases of `StartBlackout()`/`EndBlackout()`, so the Pause/Resume bubble follows
`IsBlackout` (a blackout started by the Blackout bubble makes the next tap a Resume). The `count` option of the Exception bubble is
only a marker in the message and options: it does not change report grouping (the signature uses type and stack), and the iOS bridge (SDK 7.0.0)
honours only `skipFrames`.

## Character

The player prefers the Meshy **rigged** FBX at `Resources/Anteater/ScarletSnout`
(quadruped Auto-Rig + Walking). Walk samples the FBX `AnimationClip` directly each
frame (`SampleAnimation`) so it works on Editor and device without Legacy conversion
or a Mecanim controller. Stick scales playback with move speed. If the FBX is missing,
falls back to the static remesh OBJ, then the procedural organic anteater.

## Layout

```
Assets/Art/Anteater/           # logo + Generated FBX/OBJ + LICENSE
Assets/Resources/Anteater/     # runtime ScarletSnout FBX + logo + mesh fallback
Assets/Editor/                 # ScarletSnout Generic import + Animator setup
Assets/Scripts/MiniGame/       # bootstrap, HUD, stations, collectibles
Assets/Scripts/MiniGame/World/ # field builder, tree sway, particles
Assets/Scripts/MiniGame/Player/# anteater mesh, controller, third-person camera
Assets/Scripts/BugseeHarness/  # catalog, forms, interactions, launch presets, SDK bootstrap, floating HUD, debug panel,
                               # and the *E2E.cs scenario drivers
Assets/Scenes/MiniGame.unity   # single bootstrap object; world built at runtime
```

All Bugsee demo calls go through `BugseeActionCatalog` so HUD and stations stay aligned.
