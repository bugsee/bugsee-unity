# Bugsee Unity SDK — Design

UPM package `com.bugsee.unity` (repo: `bugsee/bugsee-unity`).  
Legacy foundation: `cross/unity`. Min Unity: **2021.3**.

## Understanding

- **What:** UPM-first Unity SDK whose public C# API mirrors Android SDK **7.x** (`Bugsee` facade + public `contracts`), with platform bridges for Android (Maven, declared in the generated Gradle project) and iOS (remote SPM `github.com/bugsee/spm`).
- **Why:** Replace legacy `.unitypackage` / `Assets/Plugins` distribution; align with 7.0 redesign and other wrappers (Flutter 7.x pattern).
- **Who:** Unity game/app developers; Bugsee maintainers.
- **Non-goals (initial implementation):** OpenUPM publish, dual release repo, Asset Store `.unitypackage`, full iOS nextgen API parity deep-dive before Android bridge works, RN 6.x bridge patterns.

## Assumptions

1. Android pin: Maven `com.bugsee:bugsee-android:7.7.0` + `bugsee-android-ndk:7.7.0`, injected into the generated `unityLibrary/build.gradle` by an `IPostGenerateGradleAndroidProject` step (no EDM4U, no custom templates); Gradle plugin `4.1.1`. Core publishes no transitives (no kotlin-stdlib / fragment pull); NDK must be declared. Feedback AAR stays optional: opt-in with the scripting define `BUGSEE_FEEDBACK` (or env `BUGSEE_FEEDBACK=1`), which also links the iOS `BugseeFeedback` package; see Documentation~/index.md.
2. iOS: SPM-only. Pin [`bugsee/spm`](https://github.com/bugsee/spm) `7.2.0` (`IOS_SDK_VERSION` in `Tools~/versions.env`). Xcode resolves the remote package at export; no CocoaPods and no vendored xcframework.
3. Public C# surface mirrors Android 7.0; intentional C#/.NET deviations allowed (see below).
4. SDK-internal contracts (`capture` aggregators, most `contracts.internal.*` except what wrappers need for `BugseeWrapper`) are **not** public C# API.
5. Optional Gradle network extensions (OkHttp/Ktor/Cronet) are out of default Unity deps unless explicitly added later.

## Decision log

| Decision | Choice | Alternatives | Why |
|---|---|---|---|
| Repo layout | UPM package at repo root | `package/` subfolder; Sentry dual-repo | Simplest Git URL install |
| Android natives | Maven, declared by a post-generate Gradle step | EDM4U (needs OpenUPM scoped registry + resolve step); vendored Unity AAR | Install is just the UPM package; matches Flutter/RN 7.x; smaller repo |
| iOS natives | Remote SPM `github.com/bugsee/spm` | Vendored xcframework; CocoaPods | iOS 7.x is SPM-only |
| Min Unity | 2021.3 | 2018.3 / Unity 6 only | SPM `PBXProject` APIs + practical floor |
| Primary C# API | Android 7.0 mirror | Keep legacy `BugseePlugin` names | Clean 7.0 surface; legacy shims optional later |
| Launch options shape | Shared base + platform subclasses | Single shared type; two independent types | Legacy Unity DX; platform-only props stay typed |
| Launch options API | Write-only properties (no getters) | Mutable get/set; fluent-only builder | Omit unset keys → native defaults; no false “read your writes” |
| Launch options defaults | Empty until set | Constructor-filled defaults | Native SDK owns defaults when key omitted |
| Launch overloads | Single `Dictionary` param (+ implicit from typed/`OptionsBuilder`) | Separate typed + `IDictionary` overloads | Avoids CS0121 on `Launch(token, null)`; typed still feels first-class |
| Options secondary API | Keep `Options.*` keys + `OptionsBuilder` | Hide keys; drop builder | Advanced / custom keys without forcing the map path alone |
| Options property names | Android 7.0 contract names | Legacy Unity names; dual aliases | Clean 7.0 mirror; **revisit unify when iOS SDK is RC/stable** |
| `BugseeWrapper` | Unity implements + `Bugsee.setWrapper` | App-only listeners | Required wrapper contract for metadata, secure rects, report/lifecycle hooks, `requestData` |
| Filters/handlers | First-class C# callbacks + JNI proxies | Omit (legacy gap) | Parity with Android/Flutter |
| C# deviations | Allowed where idioms win | Pure Java-shaped API | Better Unity/.NET DX |
| Per-report video (Android 7.7.0, iOS 7.2.0) | `IReport.VideoIncluded` (get/set), `ReportOptions.VideoIncluded` key read by `LogException` and a new `Upload(summary, description, severity, labels, options)` overload; `ReportOptions` mirrors Android `contracts.options.ReportOptions` minus `Domain` (the wrapper owns the managed exception's domain) | Typed `bool videoIncluded` parameters; an optional `options` parameter on the existing `Upload`; no `IReport` member | Mirrors the Android contract and the dictionary `LogException` already takes; a separate overload with a required `options` keeps the existing `Upload` binary compatible and avoids an ambiguous call; the property is the only way to reach the handler's and `CreateReport`'s report. Adding a member to `IReport` breaks only a class of the app's own that implements it (noted in the CHANGELOG) |
| iOS report handler threading (iOS 7.2.0) | Keep the bridge as is: the native wrapper method returns at once and C# queues the handler to Unity's main thread; `+[Bugsee reportHandlerCompletionAwaited]` is not used | Run the handler on the SDK's queue; branch on `reportHandlerCompletionAwaited` | Unity APIs are main-thread only; the bridge never blocks the SDK's queue (which would hold every report's handlers), so it has no decision for which the live/recovery flag would help. Consequence: a hang report's handler runs after the hang if within the SDK's 30 s, and a paused loop delays iOS handlers as it does Android's |
| `CaptureLogsUseAllSources` (deprecated, Android 7.7.0) | Keep the constant and setter, `[Obsolete]` (warning) | Remove them | The SDK still accepts the key and does nothing; a warning tells users without breaking their build |
| `DetectAndReportExitMemoryLimit` (Android 7.7.0) | Exposed: `Options` constant and `AndroidLaunchOptions` property, Android-only in `OptionPlatformGate` | Allow-list as not exposed | Same family as the other `DetectAndReportExit*` options, all exposed |
| Android network filter reply window (AARs 7.5.0 to 7.7.0) | 10 s window, as for the log filter (`FilterReplyWindow.NetworkFilterSdkTimeoutMs`): a later reply is withheld | Keep no window (the 7.4.x AARs had no network timeout) | The 7.5.0 to 7.7.0 AARs time the network filter out after 10 s and reuse its pooled callback with no per-event check, so a late reply would complete another request's event and skip its redaction; withholding loses only an event the SDK already dropped |
| Managed exception signatures | One key per event; Unity primary when strong (RVA / file:line); weak = canonical method tokens; no append | Worker always rehash; dual Unity+native keys | Merge set must stay bounded; raw stacks are not device-stable. See `Documentation~/exception-signatures.md` |

### C# idiom deviations (approved)

| Android | C# |
|---|---|
| `EventFilter.filter(T, Callback1<T>)` | Prefer sync `Func<T,T>` (null/drop = omit); async completion only when needed |
| `Callback1` / `Runnable` | `Action` / `Action<T>` |
| `Map<String,Serializable>` options | Typed write-only `*LaunchOptions` (primary) **+** `OptionsBuilder` / raw dictionary (secondary) |
| `Bugsee.ext(Feedback.class)` | `Bugsee.Feedback` property (resolves extension under the hood) |
| Java listeners | C# `event` / `Action<>` on `Bugsee` |
| Lifecycle string constants | `LifecycleEvents` consts **+** optional enum for known events |
| `IssueSeverity` | Same values on both 7.x SDKs: `Critical = 4` exists and matches Android and iOS (`VeryLow = 1` is iOS `Low`; iOS `0` is unset); no mapping is needed |

## Launch options (approved)

Legacy reference: `cross/unity/.../LaunchOptions/` (`BugseeLaunchOptions` + `AndroidLaunchOptions` / `IOSLaunchOptions`).

### Types

| Type | Role |
|---|---|
| `BugseeLaunchOptions` | Base; internal map; shared write-only props; `SetCustomOption(key, value)`; serialize via `ToDictionary()` (not for direct `new` by apps) |
| `AndroidLaunchOptions` | Android-only write-only props (video mode, notification/broadcast triggers, …) |
| `IOSLaunchOptions` | iOS-only write-only props (stub/minimal until iOS bridge); shared props via base |

### Semantics

- **Write-only properties** — setters write into the map; no public getters.
- **Omit unset keys** — empty until set; no constructor defaults that pre-fill the map. Native SDK applies defaults for omitted keys.
- **Wire keys** — property setters store under Android 7.0 `Options.*` (the iOS SDK reads the same key strings; the bridge does not translate keys). Enums as wire ints/bytes; bridge coerces to native enums (`AndroidOptionsMapper`).
- **Platform gate** — the bridge does not translate keys (only `AndroidOptionsMapper` coerces the enum-valued Android keys to SDK enums and boxes scalars, plus a `CrashSignals` value as its int; byte/short/uint/array values are dropped with a warning). `OptionPlatformGate` drops, before the native call, the keys the other SDK does not know, because iOS keeps an unknown key verbatim (it shows in `GetLaunchOptions` and in `sdk.options` of every report): `ForIos` removes the Android-only keys (the exit sub-reasons `detect.exit.*` but not the shared `detect.exit`, notification/broadcast triggers, video mode, custom muxer, secure scrolling, fullscreen remember/keep-running, report-handler callback timeout, performance upload mode, NDK/sampling/pending-report keys, ...), including the leak-module keys `Options` has no constant for (the wrapper does not ship that module); `MaxDataSize` and `NotifyFlushDelay` are shared and not gated; `ForAndroid` removes the iOS-only `capture.crash-handler-type` (Android 7.4.2 drops unregistered keys itself, so that is defensive). A test requires every `Options` constant to be classified as Android-only, iOS-only, shared or wrapper. The `unity.*` wrapper keys are read by the wrapper from the managed dictionary and are not gated (iOS keeps them in `sdk.options`; gating them is a possible follow-up).
- **Custom keys** — `SetCustomOption(string, object)` on the base (and/or raw map / `OptionsBuilder`).

### Facade

- Primary: `Bugsee.Launch(token, androidOptions)` / `iosOptions` via implicit conversion to `Dictionary<string, object>` (single optional-map overload — avoids `Launch(token, null)` ambiguity across typed types).
- Secondary: `Launch(token, dictionary)`, `OptionsBuilder` (same implicit conversion), public `Options.*` constants, `SetCustomOption`.
- `Relaunch` mirrors `Launch`, except that its options replace the option set instead of merging.

### Naming revisit (explicit follow-up)

Property / key naming currently follows **Android 7.0**. When the Bugsee **iOS** SDK reaches **RC or stable**, revisit options naming to properly unify the cross-platform typed surface (base vs platform splits and any divergent key vocabularies).

### Do not copy (stale / wrong)

- Flutter still calling removed `setAdditionalDataCapture` / `setSystemSecureRects` → use **`BugseeWrapper`** instead.
- React Native Android bridge (still 6.x packages).
- Legacy Unity V4 `Snapshot` / `onNewFrame` path.
- Bundled 6.x `Bugsee-Unity.aar` / `BugseeUnityAdapter`.

## Native packaging (already scaffolded)

- `package.json` → `com.bugsee.unity`, no package dependencies
- `Editor/BugseeAndroidMavenDependencies.cs` → declares Maven 7.7.0 (+ NDK, both explicit) in the generated Gradle project; text edits in `Runtime/WrapperPolicy/GradleMavenInjection.cs`. A project-declared Bugsee dependency (EDM4U, custom template, local AAR) is kept and a version mismatch warned about; `.gradle.kts` files (project-converted; Unity generates Groovy) are edited in Kotlin syntax and `repositoriesMode` (`FAIL_ON_PROJECT_REPOS`) is respected; a project declaration is only a direct runtime-configuration argument in a top-level `dependencies {}` (never compileOnly/test/exclude/platform/constraints/variables), and a filtered `mavenCentral { content {} }` counts only if its filter serves `com.bugsee`. `maven { url <Central> content {} }` and `exclusiveContent` filters are read too. A declaration nested in an `if`/`else`/`with` block suppresses injection but never removes an earlier one. Not interpreted: version-catalog accessors, flavor-prefixed configurations
- `Editor/BugseeAndroidGradleSetup.cs` → applies the Bugsee Gradle plugin on AGP 8.6+; text edits in `Runtime/WrapperPolicy/GradlePluginInjection.cs` (Groovy and Kotlin DSL, root `plugins {}` or `buildscript` classpath, launcher `apply plugin:` or `plugins {}` after AGP; never ahead of AGP, never when it cannot be done safely: a warning names the lines to add) and `GradleVersionCatalog.cs` (AGP version through `libs.versions.toml`); `pluginManagement` repositories get Maven Central when they list neither it nor the plugin portal. The plugin cannot see an app token in a Unity build (it reads only its DSL, `bugsee.properties` and the manifest, never the environment), so its own mapping/native/build-info uploads skip; the Editor's upload is the symbol path for a build the Editor runs. For an Export Project (nothing for the Editor to upload) the `bugsee { }` block reads `BUGSEE_APP_TOKEN`/`BUGSEE_ENDPOINT`/`BUGSEE_CLI_PATH` from the environment of the Gradle process at Gradle time (`GradlePluginInjection.BlockLines(gradleUploads: true)`), so no token is stored in the exported project; enabling it for every build would only repeat the Editor's mapping and ELF uploads and add build-record registration to Editor builds.
- `Editor/BugseeIosSpmPostProcess.cs` → remote SPM `github.com/bugsee/spm` `7.2.0`
- `Plugins/iOS/BugseeUnityBridge.mm` + `Plugins/Android/UnityManagedException.java`
- `Tools~/scripts/update-native-sdks.sh` + `versions.env`
- `Tools~/scripts/update-options-manifest.sh` + `Tests~/WrapperPolicy/Fixtures/options-manifest/` → the native SDKs' published option manifests (`download.bugsee.com/sdk/options/<android|ios>/<version>.json`, spec `bugsee/specs` `sdk/options`) for the pinned versions, vendored verbatim with their sha256. `OptionsManifestTests` checks the option surface against them, offline: every `Options` constant is a native key or a listed wrapper-only key; setter types and enum values (the SDK's internal ints) agree; every non-hidden native option is exposed or in an allow-list with its issue (Android #96, iOS #97: the allow-lists now hold only deliberate non-exposures); hidden options are not exposed unless listed (#108); the wrapper's hardcoded enum fallbacks and the documented iOS crash-handler default equal the manifest defaults. A bump of an SDK pin without its manifest fails `Vendored_manifests_are_verbatim_copies_of_the_pinned_versions`; a native option nobody decided about fails with the instruction to add a constant and setter or an allow-list entry; an allow-list entry that is no longer needed fails too, so the lists only shrink. Defaults are compared only against the manifest of the platform they apply to (they differ between the SDKs on purpose). The sha256 in `sources.txt` only detects an accidental edit of a vendored file, it is not a signature (re-recording it passes; the manifest's own `sdkVersion` and the immutable published URL are the provenance). Not checked by it: whether `OptionPlatformGate` drops every Android-only key on iOS, and so the spec's per-platform "strict on keys" rule is only approximated (a constant must be a key of at least one manifest, not of the manifest of every platform it is sent to) until the gate's classification (#148) can be cross-checked. Open: `FrameRate.Raw` goes to iOS through the shared setter although `BugseeFrameRate` has no such value (frozen in `CsharpEnumValuesIosLacks`).

## Runtime project structure

```
Runtime/
├── Bugsee.cs                         # Static facade mirroring Bugsee.java
├── Bugsee.Runtime.asmdef
│
├── Contracts/                        # Public mirror of com.bugsee.library.contracts
│   ├── Options/                      # Options keys, enums, OptionsBuilder,
│   │                                 # BugseeLaunchOptions + Android/IOS subclasses
│   ├── Exchange/                     # NetworkEvent, LogEvent, Breadcrumb, filters, factory
│   ├── Reporting/                    # Report, Attachment, ReportHandler, …
│   ├── Lifecycle/                    # LifecycleEvents, BugseeStatus, listener
│   ├── Appearance/                   # IAppearance + key constant types
│   ├── Performance/                  # Span, Transaction, …
│   ├── Feedback/                     # IFeedbackListener, …
│   └── Capture/                      # VideoFrameConsumer RowOrder (bridge-facing)
│
├── Callbacks/                        # App-facing events wired from contracts
│   └── BugseeCallbacks.cs            # Network/Log/Breadcrumb filters, ReportHandler,
│                                     # Lifecycle, Feedback (completion semantics explicit)
│
├── Platform/
│   ├── IBugseeNativeBridge.cs
│   ├── Android/
│   │   ├── AndroidBridge.cs
│   │   ├── AndroidOptionsMapper.cs
│   │   ├── Proxies/
│   │   │   ├── BugseeWrapperProxy.cs     # REQUIRED: setWrapper(impl)
│   │   │   ├── EventFilterProxy.cs
│   │   │   ├── ReportHandlerProxy.cs
│   │   │   ├── LifecycleListenerProxy.cs
│   │   │   ├── FeedbackListenerProxy.cs
│   │   │   └── JavaCallbackProxies.cs    # Callback1 / Runnable
│   │   ├── AndroidReport.cs
│   │   └── AndroidExchangeFactory.cs
│   ├── iOS/
│   │   └── IOSBridge.cs                  # P/Invoke → BugseeUnityBridge.mm + xcframework
│   └── Editor/
│       └── EditorBridge.cs               # Editor / unsupported no-op (SetAttribute still validates)
│
├── Capture/
│   └── BugseeFrameCapturer.cs            # VideoMode.DirectBuffers → getVideoFrameConsumer()
│
├── Internal/
│   ├── ExceptionPipeline.cs              # Managed capture (ILogHandler + AppDomain)
│   ├── ManagedExceptionPayload.cs        # UnityManagedException JSON contract
│   ├── MainThreadDispatcher.cs
│   └── BugseePackageVersion.cs
│
└── Components/
    ├── BugseeLauncher.cs
    └── BugseeBehaviour.cs                # GameObject host if needed
```

**Editor/**: Android Maven dependency injection, Gradle NDK enablement, iOS SPM post-process, IL2CPP linemap + symbol orchestrator (dSYM/ELF/ProGuard).

**Samples~/BugseeMiniGame/**: standalone Unity 2021.3 QA project (`file:../../..` → this package, relative to `Packages/`). Uses the `~` suffix so UPM does not import the minigame (avoids nested `Library` / duplicate `PlayerSettings`). Arena + Bugsee HUD + in-world stations.

## Bridge duties on Launch (Android)

Always register (Flutter-style), regardless of whether the app subscribed yet:

1. **`Bugsee.setWrapper(unityWrapperImpl)`** — identity, `requestData`, secure rects, wrapper report hooks, `onLifecycleEvent`
   `requestData` answers one flow, `"vh"` (managed view hierarchy): the SDK asks on its main thread (Android: the UI thread, so Unity's reply is always asynchronous; iOS: Unity's thread). Only Unity's main thread may read the scene, so `ManagedViewWalker` (`Runtime/Internal/ManagedViewHierarchy.cs`) copies it into a `ManagedViewSnapshot` of plain arrays in per-frame slices of 5% of a frame (of the real frame when it is longer than the display's), up to 10% when the rest of the walk needs it to end by its deadline (see "The slice's share of the frame" below), driven from `MainThreadDispatcher.Update` (inside a slice only the walk runs on the main thread, so what it read of a transform there, that it is alive and how many children it has, holds until the slice ends and is read once per slice; what a component type is called and what the walk does with it is kept per type in a cache of at most 512 types that `Application.lowMemory` drops); the JSON (`ManagedViewSnapshotJson`, written from the snapshot's arrays; see "The capture's write path" below), the secure-rectangle privacy test and the reply run on a thread-pool thread, orchestrated by the Unity-free `ManagedViewCaptureEngine` (`WrapperPolicy/ManagedViewCapture.cs`, unit-tested over fakes). The walk (tree and scene) stops at its deadline, at 24 levels or at the node ceiling (8000 nodes: a safety bound, time is what a capture normally meets; see "The tree's node ceiling" below). Deadlines from the request: walk 250 ms (290 ms with the 3D scene, which the same walk reads: see "One walk for the tree and the 3D scene" below), write 370 ms (truncated JSON), a timer answers null at 400 ms (the SDK gives up at 500 ms, ignores a late reply and on iOS counts a timeout towards a 50 ms silent mode, so the wrapper aims to reply before that; the timer and the worker share the thread pool, so a saturated pool can delay both and the 400 ms is a target, not a guarantee). Android's reply attaches the pool thread with `AndroidJniScope` (callback call and global-ref release inside the scope); iOS calls `_bugsee_complete_data_request` from the worker (the SDK's pass claims atomically, any thread). Requests during a running capture join it; pause finishes the walk in one go (for at most 25 ms, `FlushTreeMs`, tree and scene together) and the worker answers, quit aborts it; a request made while Unity's main thread is blocked in a synchronous SDK call (logged exceptions) and every other type are answered `null`. What the reply carries is the Unity-only launch option `CaptureSceneGraph` (`SceneGraphCapture`: `None`, `Structure`, `StructureWithNames`, `Scene` (default), `SceneWithNames`), two independent choices in one enum: positions (node `bounds` and the `scene` block) and object names. Names are an opt-in, for the cost and the steadiness of the capture first (`Object.name` is the one per-node read that allocates) and for privacy as a side benefit: at the levels without them the walker never reads `Object.name` or `Scene.name` (scene names included: no per-node string, nothing collected that is not sent) and the writer writes no `options.name` whatever a snapshot holds. A node is labelled by `class_name`, the component that says best what the object is (`ManagedViewLabel` in `WrapperPolicy/ManagedViewTypeCache.cs`: a script from outside the `UnityEngine`, `Unity`, `TMPro` and `Cinemachine` namespaces, then a uGUI control, then any other component, then a `MeshFilter`; the first of equals; the rank is kept per type in the type cache, so the walk pays one integer comparison per component), and by `options.components`. A reply without names says so with `"names_omitted": true` on its root (specs: `sdk/wrapper-data-requests`, "Object names"; written only when true, ignored by an older viewer), because an absent `options.name` alone already meant "withheld" for a node under a secure rectangle and could not also mean "names are off". The strings earlier betas stored (`NamesOnly`, `All`) are read as the levels with names they were.
2. `setNetworkEventFilter` / `setLogEventFilter` / `setBreadcrumbFilter` → C# (passthrough if no subscribers)
3. `setReportHandler` → app `IReportHandler` / events (wrapper runs first inside SDK)
4. `setLifecycleEventsListener` → forward **all** 7.0 `LifecycleEvents` (+ feedback lifecycle strings when present)
5. `Bugsee.ext(Feedback)` → `setOnNewFeedbackListener` when feedback AAR present
6. If `Options.CaptureVideoMode == DirectBuffers` → start `BugseeFrameCapturer`

### The tree's node ceiling (managed view hierarchy)

Time limits the tree; the node count (`ManagedViewBudget.DefaultMaxNodes`, 8000, the root and the scene nodes included) is a safety ceiling. The first version capped the tree at 1500 nodes because it read the scene in one block on the main thread and wrote the JSON there too (about 90-190 ms for 1500 nodes in a development build): the cap was what bounded the hitch, the JSON and the report. Since then the read is sliced (5% of a frame) and the JSON is written on a worker, and the cap had become the thing that cut a tree with time to spare: staging report IUTA-153 (iPhone XS, the sample's scene of 1729 objects) stored 1500 nodes, 24 of the scene's 34 root objects and the last of those with no children, in captures that replied 55-153 ms after the request. With the ceiling the same scene is stored whole (1731 nodes, nothing truncated, in 11 of 12 reports, IUTA-154..165; the one cut by time was the capture 4 s after a cold start), and the HONOR's trees are what its time allows, as before (250-761 nodes, the scene block present in 12 of 12 reports, AU-472..483).

What each concern the cap stood for costs now, measured with release IL2CPP builds (Unity 2021.3.45f1) on a HONOR WOD-LX1 and an iPhone XS, `vhscale` (a synthetic scene of N objects on top of the sample's own 1729), 8 captures per figure, medians:

- **Main thread.** (Measured with the split of #303, since replaced by one walk: see "One walk for the tree and the 3D scene"; at a pause the 25 ms now bound the scene too.) Unchanged for a sliced walk: the tree reads for its window (150 ms with the 3D scene, 250 ms without) at 5% of each frame, 10-15 ms in total with either limit, in slices of at most 0.8-1.6 ms on the iPhone and 1.2-4.2 ms on the HONOR (5% of its longer frames). In that window the iPhone reads 1650 nodes of the N=1500 scene, 4090 of N=6000 and 7974 of N=10000 (cheap objects read faster), the HONOR 650-900 whatever N is: on the HONOR time always stopped the tree first, on the iPhone the cap did. The one read no frame slices is the pause (`ManagedViewCaptureEngine.Flush`: a manual report's native screen pauses the player); under the cap it read at most 1500 nodes (about 22 ms on the HONOR, 7 ms on the iPhone), without it 8000 nodes take 97 ms there (measured with the sample's unsliced captures, which read the same way; no pause was timed), so the tree now gets `ManagedViewRequests.FlushTreeMs` (25 ms) of a pause and is cut like a tree that met its deadline. Only the tree was limited then: the 3D scene read that followed in the same call still ran until it is done or 290 ms from the request, as before (not timed at a pause either; the unsliced captures' whole main-thread block, tree and scene, was 23-68 ms on the HONOR under the old cap).
- **Worker and the deadlines** (measured with the split of #303; scene build 340 ms, write 370 ms, reply 400 ms; unchanged). A tree's JSON must be complete before 340 ms or the scene block is left out. The tree writer built a string per literal and per number; it now appends them in place (same bytes), which made the tree's JSON 4 to 6 times faster to write: 8000 nodes in 7 ms on the iPhone (41 ms before for 7760) and 5733 nodes in 33 ms on the HONOR (184 ms before). On the HONOR's sliced captures the tree's JSON is complete 5-9 ms after the worker starts (17-27 ms before). At the ceiling the iPhone replies 325 ms after the request (345 at most), against 270 ms (286) with the cap, because the tree now uses its whole window before the scene is read; the scene block was present in all 240 sliced captures of the measurement (5 scenes, 3 limits: 1500, 8000 and 12000, 8 captures each, on the two phones) (on the HONOR it holds no objects in these synthetic scenes with either limit: the scene read runs out of time in the sample's own world, which the scenario hides).
- **3D scene.** (Measured with the split of #303, since replaced by one walk: see "One walk for the tree and the 3D scene".) The split of #303 was unchanged (the tree stops at 150 ms, the scene reads until 290 ms), but a tree that the cap used to stop early now runs to its 150 ms, so a scene with thousands of visible renderers gets less read time on a fast phone: at N=4000 the iPhone's scene block carried 1676 objects instead of 2025 (cut in 8 of 8 captures instead of 3), at N=2500 1226 instead of 1258, at N=6000 2718 instead of 2996; at N=1500 and N=10000 it was the same (744 and 4972). The sample's own scene is complete either way.
- **Memory** (figures from before the write path was reworked; see "The capture's write path" for what a capture allocates now). While the reply is built a node costs about 1 KB of managed heap (1.65-1.8 KB before the writer change): 75 bytes in the snapshot's arrays on the main thread (59 a slot and two component references; 110 KB at the old cap, 586 KB at the ceiling, plus a seen-set of 16 to 64 KB), the rest on the worker (the node objects and the JSON text, which at the levels with the 3D scene exists three times while it is handed over: the builder, the tree-only copy kept for the deadline timer and the reply; twice without a scene block). The heap a capture allocated, both threads, collector off: 3.5 MB at 1500 nodes with a 744-object scene block, 19.6 MB at 7974 nodes with a 4972-object one, against 13.4 MB for that scene under the old cap (the scene block is most of it). The arrays are sized by the previous capture (plus an eighth), not by the ceiling, so a small scene starts with the 512 slots (32 KB) it always did.
- **Reply and report size.** A node is 100-115 characters of JSON without names, so a tree at the ceiling is about 0.8-0.9 MB, the size the scene block's own limits already allow (5000 objects, 1 MB). A report stores the captures of its last 60 seconds: IUTA-153 held five 1500-node captures in 1.26 MB (115 KB as stored, gzip). Nothing on the way has a limit near that: the SDKs store the reply as a string (read in their sources: iOS replaces a string above 64 MB with a placeholder, Android cannot read back a field above 128 MB), the bundle goes to storage in one upload, and the backend gzips the `viewtree` without parsing it.
- **Viewer** (read from `bugsee/bugsee-web-viewer` at main, not measured): the tree pane is virtualized and folds everything below the top level, so several thousand rows are not a cost there; the 2D layers presenter builds one mesh, material and outline per drawn node, rebuilds them all on a hide or show and was measured at 1500 nodes only, so trees of several thousand nodes need a measurement and probably batching there.

A larger ceiling was measured too (12000): on the iPhone it changes nothing with the scene on (time stops the tree at about 8000) and reads 11733 nodes of N=10000 when unsliced (2.2 MB of reply, 24 MB of heap); 8000 is where an iPhone XS's own time limit is with the scene on, and the cost above it is memory and reply size with no phone we measured needing it. Everything here was measured at the default level; at the levels without the 3D scene the tree has 250 ms, so there a fast phone meets the ceiling, not its time, in a scene of many thousands of cheap objects (not measured sliced; unsliced it reads 8000 nodes in 11.5 ms).

Not solved by the ceiling, at the time: the walk was depth-first, so a tree cut by time held the first subtrees whole and nothing of the later ones (on the HONOR, 4 of the sample's 34 scene roots: the 1274-node `FieldWorld` took the budget and the player, the hills and the pickups after it were missing). The order this paragraph asked for is in place: see "One walk for the tree and the 3D scene" below (the walk lists every root object first and goes into their subtrees the smallest first; with the scene read in the same walk there is no prefix property to keep).

### One walk for the tree and the 3D scene (managed view hierarchy)

The 3D scene used to be read after the tree: the tree stopped at 150 ms from the request (with a scene), the renderers the tree had met were read (the "feed"), and a second walk went over the part of the scene the tree had not reached, until 290 ms. That second walk added boxes that had no node in the tree, and the viewer links a box and its row by the shared `id` (specs: sdk/viewtree-scene, rule 10), so clicking such a box selected nothing. Staging AU-607 (HONOR WOD-LX1, 5 captures of the sample's world): 226 of the 439 scene objects had no tree node, 53 of 163 in the last capture (857 nodes). The spec allows a scene object without a node (rule 10: "a scene object need not be in the tree"); the viewer works better without them.

Now one walk reads both. Every node the walk takes becomes a tree node, and when the object has a renderer or a root canvas drawn by the world or a camera, the same visit adds its scene object, through `ManagedViewSnapshot.AddSceneObject(node, ...)`, which takes the id from the node: a box can only be one of a node in the tree. The feed (`ManagedViewSceneFeed`), the second walk, `FindObjectsOfType<Canvas>` and the 150/290 ms split are gone. The walk has the whole window: 290 ms from the request at the levels with the scene (the deadline the scene read had), 250 ms without (unchanged). A cut (time, node ceiling, depth 24, a pause's 25 ms, a scene loaded during the walk, an object destroyed or a child removed under a frame the walk had started, a read that throws) cuts the tree and the scene at the same place, and the worker marks the scene incomplete wherever the tree has a `truncated` node (`MarkSceneIncompleteWhereTreeIs`; not a scene with no camera, which is complete and empty wherever the walk stopped), so `truncated` means the same for both. The cameras are read before the walk's first node and again when it ends (the selection uses where they ended up), as before.

Order: the walk lists every root object of every scene first (each gets its node, in hierarchy order), then goes into their subtrees the smallest first (`ManagedViewRootOrder`, by `Transform.hierarchyCount`, one native call per root object), depth-first inside each, one subtree on the stack at a time. A cut therefore normally falls in the biggest subtrees with every root object in the tree (unless it comes while the root objects are still being listed: thousands of them, a pause's 25 ms, a request that waited long for a slow frame); before, the 1274-node `FieldWorld` took a slow phone's window and the root objects listed after it were missing. The children of every node are still read in hierarchy order, so a tree read whole is the same tree (a unit test walks random hierarchies in the new order, over a model of the walker, and checks every node's children come out in hierarchy order). After a cut the waiting subtrees are marked `truncated` without a call into Unity, and a root object destroyed before the walk went into it is dropped without marking the tree cut (its subtree went with it). The stack, the waiting frames and the order are kept for the next walk up to 1024 entries each (dropped on `Application.lowMemory`).

What it costs and gives, measured with release IL2CPP builds of the sample (iPhone XS, Unity 2022.3.62f3; HONOR WOD-LX1, Unity 2021.3.45f1), production slicing, the `vhscale` scenario, 2 launches of 8 captures per build, medians (before is `origin/main` at #308 with the same harness):

| | tree nodes | scene objects | boxes without a node | walk, main thread | reply after request | heap per capture |
|---|---|---|---|---|---|---|
| iPhone XS, the sample's world (N=0), before | 1558 (cut in 14 of 16) | 94 | 11 (max 35) | 10.3 ms | 204 ms (max 206) | 1114 KB |
| iPhone XS, the sample's world, after | 1731 (whole, 16 of 16) | 93 | 0 | 10.4 ms | 204 ms (max 222) | 1150 KB |
| iPhone XS, N=5000, before | 4340 | 2512 | 1993 (max 2512) | 14.5 ms | 304 ms (max 308) | 5184 KB |
| iPhone XS, N=5000, after | 6044 | 1935 | 0 | 15.0 ms | 309 ms (max 311) | 5864 KB |
| HONOR, N=1, before | 734 | 0 (*) | 0 (*) | 12.4 ms | 255 ms (max 296) | 654 KB |
| HONOR, N=1, after | 1374 | 0 (*) | 0 (*) | 14.3 ms | 291 ms (max 308) | 1014 KB |
| HONOR, N=5000, before | 742 | 0 (*) | 0 (*) | 15.1 ms | 282 ms (max 300) | 548 KB |
| HONOR, N=5000, after | 1506 | 0 (*) | 0 (*) | 15.0 ms | 283 ms (max 296) | 922 KB |

(*) The HONOR rows were measured with the camera drawing only the scenario's synthetic layer (a harness bug since fixed), so neither build had a visible scene object there; they show the tree and the time, not the link. The link on the HONOR's real world is AU-607 (before).

- **Main thread.** The same: 5% of each frame (the scene's share is timed per scene object, two clock reads for each node with a renderer or canvas, for `sceneMainMs`), slices of at most 0.85-1.25 ms on the iPhone (max 2.6 ms on the HONOR, 5% of its longer frames); the scene's share of the walk (`sceneMainMs`: the cameras and the renderers' reads) is 0.8-1.8 ms on the iPhone, against 1.7-6.3 ms for the old second walk.
- **More tree in the same window.** The tree used to stop at 150 ms; it now reads to 290 ms, with the scene read along the way: the iPhone reads the sample's world whole (1731 nodes) and 6044 nodes of N=5000 (4340 before), the HONOR about twice the nodes it did (1374-1506 against 734-742).
- **Fewer scene objects in a scene too big for the window.** At N=5000 on the iPhone the scene carried 1935 objects instead of 2512: the old second walk reached objects the tree never did, and those had no node. Both builds mark that scene `truncated` (before in 3 of 16 captures, now in 16 of 16: the scene is now incomplete whenever the tree is).
- **Reply time.** Unchanged where the window is the limit (the walk ends at 290 ms either way); the worker then writes a bigger tree and its scene (12-15 ms at N=5000 on the iPhone, 11-13 ms before; about 3 ms for the sample's world in both). Every reply came before 312 ms on the iPhone and 308 ms on the HONOR; none was cut or answered `null`.
- **Heap.** About 3-13% more per capture on the iPhone, because the tree is bigger (75 bytes a node on the main thread, the rest is its JSON); on the HONOR 922-1014 KB against 548-654 KB, for twice the nodes.
- **A pause** (`vhscalepause`: what `OnApplicationPause` does to a running capture, timed around the call). iPhone XS: 5.4 ms against 5.8 ms (the world), 11.9 ms against 11.0 ms (N=5000), both trees whole within the 25 ms. HONOR before: 15.4 ms (max 26) for the world and 47 ms (max 61) at N=5000, where the tree stopped at 25 ms and the old scene read went on to its own deadline (2476 boxes without a node in that reply); with one walk the 25 ms bound the whole read. The HONOR's pause was not measured with this change (the phone dropped off adb during the run).
- **Staging.** Manual reports of the sample's world with this change on the iPhone XS: IUTA-302 holds 6 captures, each the whole tree (1731 nodes) and 93-97 scene objects, none without its node.

Spec: no change is needed (rule 10 allows what the producer no longer sends). Two notes for the spec's owners: `sdk/wrapper-data-requests` asks a wrapper to give the scene "its own deadline inside the budget" (the scene now shares the walk's deadline on the main thread and keeps its own build deadline on the worker, 340 ms), and a scene the walk cut is written with `truncated: true` and no `objects_qualified` (the count is unknown), which rule 9 does not foresee ("a producer that sends `truncated` also sends `objects_qualified`"); this was so before for a scene cut by time and is now so for every cut walk.

### The capture's write path (managed view hierarchy)

What the worker does with a snapshot, and what a capture allocates. Before this, the worker turned the snapshot's arrays into a tree of node objects (`ManagedViewSnapshot.ToTree`: a node, a child list and a joined component string per node), wrote that into a `StringBuilder`, copied the finished tree into a string for the reply timer (which answers with the tree alone when the 3D scene block is not written by 400 ms), built a string for every number and id of the scene block (about twelve per object) and copied the whole text once more as the reply. A capture of 8000 nodes with a 4972-object scene block allocated 19.5 MB that way, and on a slow phone the scene block's numbers were most of the worker's time.

Now:

- **One buffer, no tree.** `ManagedViewSnapshotJson` writes the reply from the arrays into a `JsonCharBuffer` (one `char[]`). A node's children are found through first-child and next-sibling index arrays (`ManagedViewWriteScratch`, 14 bytes a node; a parent before its children is the only order it relies on), its component names are appended one after another with the commas between them, and the box of a node that has none (the union of its children's) is resolved in one pass from the end and kept in that node's unused slot of the snapshot. Nothing is allocated per node or per value.
- **No copy for the reply timer.** When the tree is written the worker publishes the text it has (`ManagedViewJsonPrefix`: the array and a length) and goes on appending the scene after it. The timer closes that prefix into a string only if it has to answer; the worker never writes below the published length again, and a buffer that outgrows its array leaves the old array as it was.
- **The scene block's numbers are written by hand**, like the tree's coordinates since #307: `JsonCharBuffer.TryAppendDecimal` writes a value already rounded with `Math.Round` from its whole number of units of the last place; a value of 1e14 units or more (a coordinate beyond ten million with seven decimals) is still formatted.
- **Arrays get their size once.** The buffer starts at an estimate of the reply (`ManagedViewSnapshotJson.EstimateChars`: 5 to 25% above the real size in the measured scenes), the scene's rows at the previous capture's count plus an eighth (as the snapshot's node slots already did), the scene document's list at the row count. A reply that outgrows the estimate grows the buffer by half.
- **Arrays are kept for the next capture, briefly and within limits** (`ManagedViewBuffers`): the snapshot and the writer's index arrays up to 4096 nodes, the buffer up to 262,144 characters, the scene's rows and document up to 1024 objects, 1.1 MB at the most together. Anything bigger is allocated for its capture and let go, as before. What is kept is dropped when no capture came for 30 s (up to 60 s when a capture took arrays and never gave them back: the timer then starts another interval) and on `Application.lowMemory`, so between reports nothing is held: keeping only serves a second capture soon after the first (a report after a report, the harness). A snapshot is emptied when it is given back (no object name or class string of the capture stays referenced), and whoever takes an array owns it until it gives it back, so a capture that outlives its reply and the one after it never share one.
- **The worker's code is run once at launch** (`ManagedViewWarmUp`, on a pool thread, when the launch turns the managed view hierarchy on): a 48-node snapshot with a 24-object scene through the same writer. An IL2CPP player initialises a method's metadata and a class's statics on first use, and the first capture used to pay for that inside its deadlines.

**Same bytes.** `ManagedViewTreeJson` over `ToTree()` stays in the package as the reference writer, with a mode (`ManagedViewWriteOptions.Formatted`) that builds every literal and number with the calls the reply was first written with (`JsonWire.String`, `ToString("0.##")`, `ManagedViewSceneJson.Num`), so it shares no formatting code with the in-place writers. `ManagedViewWritePathTests` writes 2500 random snapshots both ways (any parent order, every kind of string, box, flag, scale and secure rectangle, a scene or none, a deadline at any check) and compares the texts, the counts and the tree-only text; 1.5 million doubles and 400,000 floats against the formats; every UTF-16 code unit against `JsonWire.String`. On a device the sample does the same for whole replies (`bugsee_vh_check_writer`: the worker writes each snapshot a second time with the reference writer after the reply and compares): 21 replies compared on each phone in the scale runs (1500 and 10000 extra objects, 8 captures each) and 4 to 6 more in each run of manual reports, none different (`writerMismatches=0`).

**Measurements** (release IL2CPP, Unity 2021.3.45f1, HONOR WOD-LX1 and iPhone XS, the sample's `vhscale` scenes, medians; "heap" is what the managed heap in use grew by from the request to the reply, both threads, collector off, as in the section above; "kept" rows are a second capture while the arrays of the first are still held):

| Scene (release IL2CPP) | Heap per capture before | after, nothing kept | after, arrays kept | Worker ms before / after |
|---|---|---|---|---|
| iPhone XS, 8000 nodes, 4965-object scene block, 1.72 M characters | 19,554 KB | 9,294 KB | 9,294 KB (too big to keep) | 80.7 / 13.9 |
| iPhone XS, the same scene held to 1500 nodes | 13,380 KB | 5,842 KB | 5,692 KB | 76.9 / 10.4 |
| iPhone XS, the sample's scene (about 1600-2000 nodes, 744-object scene block) | 3,612 KB | 2,376 KB | 1,666 KB | 25.1 / 6.9 |
| HONOR WOD-LX1, the sample's scene (about 570-660 nodes) | 984 KB | 580 KB | 506 KB | 8.9 / 2.3 |
| HONOR WOD-LX1, 10000 extra objects (about 720 nodes) | 832 KB | 634 KB | 404 KB | 4.3 / 2.5 |

- The remaining heap of a capture is the reply string itself (two bytes a character, unavoidable while the bridge takes a `string`), the buffer it was written in when that is too big to be kept, the snapshot (75 bytes a node) and the scene's rows and document (about 190 bytes an object).
- **Memory kept between captures.** At most 1.1 MB (every array at its limit); after a capture of the sample's scene 205 KB on the iPhone XS and 127-193 KB on the HONOR (`keptAfterKB` in the sample's log). An array above its limit (the reply buffer above 262,144 characters, a snapshot above 4096 nodes) is not kept, so the 9 MB captures above leave none of those behind. The drop after 30 s idle and on `Application.lowMemory` is held by unit tests (`ManagedViewWritePathTests`) and was not observed on a device.
- **Closing the tree-only text at the deadline costs a copy that the worker used to make ahead of time.** When the timer has to answer with the tree alone it builds the string then (two copies of the tree's text). The sample's `prefix close` line measured it in release IL2CPP: 0.3-1.1 ms for 1500 to 8000 nodes on the iPhone XS, 6-21 ms on the HONOR (collector included; 556 KB to 3 MB of text). That path runs only when the worker has not answered by 400 ms, which did not happen in any capture of these runs, and the SDK waits until 500 ms; it is the price of not keeping a second copy of the tree (1.2 to 3.6 MB at the ceiling) for every capture.

**Not done: writing the tree's JSON while the main thread still reads the scene.** The question was whether a scene block is still lost when the tree is not finished by 340 ms. It was not in any report measured after #307: staging AU-472..495 (24 reports) and, with this change, 24 manual reports on the two phones (AU-575..580, AU-589..594, IUTA-267..272, IUTA-279..284): every one carries its scene block (32-198 objects), the tree was complete 1-20 ms after the worker started and every reply came 41-320 ms after the request. The write starts when the walk ends (at 270-295 ms on the HONOR, where the walk's window is the limit; 35-200 ms on the iPhone XS) and takes 1-20 ms, so starting it earlier would save a few ms at most; and a tree that is still being read is not final (the walk is depth-first and the box of a node without one is the union of its children's), so an early write risks a wrong tree for no measurable gain. Not done.

**The slow first capture (AU-478).** AU-478 (HONOR, first capture after a cold start, 250 nodes) replied 392 ms after the request. A cold start leaves the frames slow, so the walk used its whole window: the worker started 270-293 ms after the request with 111-455 nodes read, and the writer's first run took 37-74 ms (median 52) on the HONOR against about 10 ms warm, in 8 captures of `origin/main` measured the same way (replies 324-390 ms). The cost is the first use of the code (an IL2CPP player initialises a method's metadata and a class's statics at its first call); the pool thread start and the JNI attach are in the 3-12 ms of the reply call and are not it. The new writer alone brings that first run to 22-29 ms (median 24, replies 301-323 ms); the warm-up, run once on a pool thread at launch (20-32 ms of that thread on the HONOR, 2.7 ms on the iPhone XS, about 100 KB of garbage, nothing kept), to 2-18 ms (median 10, replies 283-317 ms, 16 captures on two builds). On the iPhone XS the first run took 11.7 ms (median, `origin/main`), 6.0 without the warm-up and 4.6 with it; there the walk is what the first reply's time is made of. The warm-up stays: one short pool-thread run, no resident memory, and the first capture's worker time on the slowest phone we have went from 24 to 10 ms. What it cannot change is that a cold capture's walk runs to the end of its window and hands over at 270-295 ms, so the reply cannot come much before 285 ms there. None of the 66 captures of the cold-start and report runs on the two phones replied later than 323 ms; the timer's null answer at 400 ms is unchanged.

### The slice's share of the frame (managed view hierarchy)

A slice took 5% of the frame, whatever the scene. On a slow phone that left the sample's own world cut: a HONOR WOD-LX1 read 755-1342 of its 1731 nodes in the 290 ms window (16 of 16 captures cut), with 15 ms of main thread spent over about 12 frames. Reading it whole takes about 20 ms there, so a larger share for that capture alone would do it.

Now the share is worked out each frame (`ManagedViewSliceShare`, `WrapperPolicy/ManagedViewSliceShare.cs`): 5% stays the base and the floor, 10% is a constant cap (not an option), and in between a slice gets what the rest of the walk is estimated to need: the units left times the cost of a unit measured in the capture's earlier slices, over the whole frames left before the walk's deadline (290 ms with the 3D scene, 250 without), as a share of the measured frame. A scene the estimate says fits at 5% stays at 5% (the estimate can be high, see below); one that does not fit at 10% is read at 10% and cut by the deadline as before (the node ceiling of 8000 and the depth of 24 are unchanged). The slice in ms is that share of the frame the Unity side measures (smoothed `unscaledDeltaTime`, the frame the 5% was always a share of), so a 30 fps game gets 10% of its 33 ms frame, not more of it than a 60 fps game gets of its 16.7 ms.

- **Units.** A unit is a transform of a root object's subtree. The walk already reads `Transform.hierarchyCount` of every root object for its order (smallest subtree first), so the size of the scene is known once the root objects are listed. What a subtree did not give as nodes (inactive objects and everything below them, objects below the depth limit, read already, destroyed, a read that threw) is credited when the walk leaves that subtree; a walk that was cut is not credited with what it did not read. Skipped objects cannot be credited where they are skipped: `hierarchyCount` of a transform that is not a root is the count of its whole root hierarchy (Unity 2021.3.45f1: every transform of a 106-transform hierarchy answers 106), and nothing cheaper sizes a subtree. So an object pool (thousands of inactive objects under an active root) counts as work still to do until its root subtree is left, and can raise the share up to the cap while it waits or is read, never above it. The bookkeeping is `ManagedViewWalkProgress` (pure, unit-tested); the walker calls it once per root object. Until the root objects are listed, the root objects not yet listed count one unit each (a lower bound). A `hierarchyCount` that could not be read makes what is left unknown, and the walk is sliced at the old fixed 5%.
- **The cost of a unit** is the main-thread time of the walk's slices over the units they did, from the second slice on (the first carries the cameras, the scene list, cold caches and, on Android, the wait for the main thread). No share above 5% is given before two slices were measured. A slice's time counts up to half a slice past its limit only: time beyond that is not the walk's (a collection, the OS taking the thread), and one hitch must not ask for the cap for the rest of the walk. The estimate is an average over the capture so far: a scene whose first objects are dearer than the rest (or the root listing, read first) can be given more than it strictly needs, and the slice that leaves a pool's subtree makes the units look cheaper. Neither can take a slice past the cap.
- **Frames left** are counted whole and rounded down, from before this frame's slice; with the engine's rule that a slice runs on the frame that reaches the deadline, about two slices are a margin, so a walk just above 5% gets a little more than it strictly needs.
- **What is unchanged.** A pause still reads for at most 25 ms (`FlushTreeMs`), the inline first slice inside an iOS request is 5%, a source that does not report its progress is sliced at 5%. When the base slice is at its floor (0.1 ms, frames under 2 ms) the share is not raised, since the real frame is not known there. The frame the share is taken of includes the walk's own slice, as it did at 5%: 10% of it is about 11% of the frame the game would have had without the capture.

Measured with release IL2CPP builds of the sample (HONOR WOD-LX1, Unity 2021.3.45f1; iPhone XS, Unity 2022.3.62f3), `vhscale` at N=0 (the sample's own world: 1731 nodes, 94 visible objects, the camera as the game sets it) and N=5000 (synthetic objects on top, the camera drawing only them), 2 launches of 8 captures each per build (the after rows were measured about an hour after the before rows, on the final revision; an earlier revision measured alternating with the before build gave the same picture); cold is the first capture of 8 fresh launches; pause is `vhscalepause` (one launch, 8 captures). Medians, the range in brackets:

| | tree nodes | tree whole | scene objects | boxes without a node | walk, main thread | longest slice | share (max per capture) | reply after request |
|---|---|---|---|---|---|---|---|---|
| HONOR, world, before | 1071 (755-1342) | 0 of 16 | 75 | 0 | 14.8 ms | 1.67 ms (max 2.77) | 5% | 295 ms (max 333) |
| HONOR, world, after | 1731 (1334-1731) | 15 of 16 | 93 | 0 | 19.2 ms | 2.42 ms (max 3.29) | 10% | 298 ms (max 322) |
| HONOR, world, cold, before | 664 (430-947) | 0 of 8 | 51 | 0 | 19.0 ms | 3.21 ms (max 10.8) | 5% | 294 ms (max 311) |
| HONOR, world, cold, after | 1731 (1595-1731) | 6 of 8 | 92 | 0 | 26.1 ms | 2.88 ms (max 4.00) | 10% | 295 ms (max 327) |
| HONOR, N=5000, before | 1364 (1088-1716) | 0 of 16 | 0 (*) | 0 | 14.0 ms | 2.37 ms (max 2.70) | 5% | 280 ms (max 302) |
| HONOR, N=5000, after | 2685 (2035-3472) | 0 of 16 | 0 (*) | 0 | 24.3 ms | 4.16 ms (max 4.76) | 10% | 294 ms (max 315) |
| iPhone XS, world, before | 1731 | 16 of 16 | 94 | 0 | 9.8 ms | 0.86 ms (max 1.52) | 5% | 189 ms (max 253) |
| iPhone XS, world, after | 1731 | 16 of 16 | 96 | 0 | 10.0 ms | 0.84 ms (max 0.95) | 5% (all 16) | 188 ms (max 270) |
| iPhone XS, world, cold, before | 1731 | 8 of 8 | 94 | 0 | 13.6 ms | 1.07 ms (max 1.27) | 5% | 255 ms (max 272) |
| iPhone XS, world, cold, after | 1731 | 8 of 8 | 94 | 0 | 11.8 ms | 0.92 ms (max 1.03) | 5% (max 5.2%) | 222 ms (max 255) |
| iPhone XS, N=5000, before | 6132 (5460-6551) | 0 of 16 | 2011 | 0 | 15.0 ms | 0.84 ms (max 0.96) | 5% | 309 ms (max 314) |
| iPhone XS, N=5000, after | 6733 | 16 of 16 | 2512 | 0 | 16.3 ms | 1.35 ms (max 1.67) | 8.1% (max 10%) | 310 ms (max 313) |

(*) The N=5000 scene is drawn by a camera that shows only the synthetic layer; on the HONOR none of it was reached in either build (the tree is cut in the sample's own world first).

- **Frame times** (`unscaledDeltaTime` of every frame from the request to the reply, against 300 idle frames of the same launch). iPhone XS: unchanged, every frame of the walk 16.7-16.9 ms in both builds (idle 16.7-17.3); the larger slices (up to 1.67 ms) fit in the frame's slack. HONOR: its frames are on the 60 Hz vsync grid, 16.7, 33.3 or 50 ms, and idle already varies between launches (world: p50 16.7, p95 33.3, max 33-117 ms; N=5000: p50 33.3, p95 50 ms). During the walk the after build's frames were p50 16.7 / p95 33.3 / max 50 ms in the world (before: 16.7 / 33.3 / 83 ms) and at N=5000 p50 33.3 / p95 50 / max 50 ms (before: 33.3-50 / 50 / 50). No frame longer than the launch's own idle frames showed up in either build; the cost is the slice itself, 2.4 ms (world) and 4.2 ms (N=5000) at the median instead of 1.7 and 2.4 ms, at most 4.8 ms, on a frame that is 16.7-50 ms long.
- **Pause** (unchanged by design): HONOR 18.6 ms (max 25.4) against 18.6 (max 27.1) for the world, 25.2 against 25.2 ms at N=5000; iPhone XS 5.3 against 5.5 ms and 11.2 against 12.4 ms. Same trees.
- **What it does not reach.** On the HONOR 10% is just enough for the world: 15 of 16 warm captures and 6 of 8 cold ones read it whole (the others stop at 1334-1705 nodes), always at the cap; the walk takes 19-26 ms of main thread over its 12 slices. The 5000-object scene on the HONOR is cut at 10% as it was at 5% (about twice the nodes). An earlier revision credited a skipped inactive object with its `hierarchyCount`, which on a child is the whole root hierarchy's; it read the world whole in only 6 of 16 captures.
- **Staging.** Manual reports of the sample's world with this build: AU-616..618 (HONOR) hold 6 distinct captures, 1731 nodes whole in 4 of them and 1194 and 1705 cut in the other two, 81-95 scene objects, none without its node; IUTA-306..308 (iPhone XS) hold 6 captures, all 1731 nodes whole, 93-96 scene objects, none without its node.

## Public surface checklist (must not miss)

### Facade (`Bugsee`)

Lifecycle: `Launch`, `Relaunch`, `Stop`, `GetLaunched`/`Status`, `GetLaunchOptions`, `DeleteCollectedDataOnDevice` (also `DeleteCollectedDataOnDeviceAsync` and a `DeleteScope`)  
Blackout: `StartBlackout`, `EndBlackout`, `IsBlackout` (obsolete Pause/Resume → blackout if shimmed)  
Logging: `Log`, `Trace`, `Event`, `LogException`, `LogUnhandledException`, `TestCrash`  
Reporting: `ShowReportDialog`, `Upload`, `CreateReport`, `SetReportHandler`, `Upload(Report)`  
Filters: network / log / breadcrumb  
Exchange: `GetExchangeFactory`, `AddNetworkEvent`, `AddBreadcrumb`  
Privacy: secure rectangles (Unity-relevant; `AddSecureRectangle` covers Unity-drawn content). Native `addSecureActivity` (Android only), `addSecureView` and `addSecureWebView` take a native Activity, View or WebView that a Unity script does not own, so they are not exposed as-is. A WebView an app embeds through a plugin goes through `Bugsee.AddSecureWebView` / `RemoveSecureWebView`, which take the plugin's native handle (Android `android.webkit.WebView`, iOS `WKWebView*`; #103)
Identity: `SetUserIdentifier` / `Get` / `Clear` (not email-as-primary)  
Attributes: set/get/clear/clearAll/getAll  
Appearance: `GetAppearance()`  
Video: `GetVideoFrameConsumer` (internal to capturer); `ResetVideoCapturePermission`  
APM: `StartTransaction` returning a managed `ISpan` with child spans (no global `StartSpan` / `GetActiveSpan`: the native active span is per thread)  
Feedback: `Bugsee.Feedback` → show UI, greeting, listener (opt-in native add-on: define `BUGSEE_FEEDBACK`)  
Wrapper: **internal registration only** — not an app-facing `SetWrapper`

### Contracts to port (public)

`Options` (the `Options.*` key constants: native keys are checked against the vendored manifests by `Tests~/WrapperPolicy/OptionsManifestTests.cs`, plus wrapper-only `unity.*` keys), option enums, `OptionsBuilder`, `BugseeLaunchOptions` / `AndroidLaunchOptions` / `IOSLaunchOptions`  

`EventFilter`, `NetworkEvent`, `LogEvent`, `Breadcrumb`, `BugseeExchangeFactory`  
`Report`, `Attachment`, `ReportHandler`, `ReportCreationListener`  
`LifecycleEvents`, `LifecycleEventListener`, `BugseeStatus`, feedback lifecycle consts  
`Appearance`, `ReportAppearance`, `NotificationAppearance`, `FeedbackAppearance`  
`VideoFrameConsumer.RowOrder`  
Performance: `Span`, `Transaction`, `SpanStatus`, …  
Feedback: `FeedbackListener`, …  

### Wrapper-only (implement, don’t expose as app API)

`contracts.internal.BugseeWrapper` (+ `DataRequestProvider` / `DataRequestResultCallback`)

## Reference sources

- Android facade: `android/sdk/library/.../Bugsee.java`
- Contracts: `android/sdk/**/com/bugsee/library/contracts/`
- Docs: `android/sdk/docs/api-7.x.md`, `migration-6.x-to-7.x.md` (may lag source)
- Wrapper option map: `cross/_WRAPPER_OPTION_SPEC.md`
- Flutter 7.x bridge patterns: `cross/flutter/android/.../BugseePlugin.java` (minus stale APIs)
- Legacy Unity inventory: `cross/unity/.../Plugins/Bugsee/` (reference only)

## Implementation order (suggested)

1. `Contracts/Options` + enums + `OptionsBuilder` + typed `*LaunchOptions` (write-only)
2. `IBugseeNativeBridge` + Android facade methods (no callbacks yet)
3. `BugseeWrapperProxy` + `setWrapper` on launch
4. Filters + `ReportHandler` + lifecycle proxies (**done** Android JNI + iOS MonoPInvokeCallback)
5. Feedback extension property
6. `BugseeFrameCapturer` (DirectBuffers)
7. Appearance + exchange factory + APM
8. iOS bridge against nextgen SPM (**crash/identity/filters/handler/lifecycle wired**; remote SPM when published)
9. Optional legacy `BugseePlugin` compat shim (if product needs it)

## Releasing (wrapper build id)

`environment.sdk.wrapper.build` is the build id stamped into the package; `main` keeps the placeholder `dev`, which the wrapper reports as no build.

1. Branch from `main` at the commit to release (`git switch -c release/vX.Y.Z origin/main`). Bump the version in `Tools~/versions.env` and run `Tools~/scripts/update-native-sdks.sh` if it changes, and update `CHANGELOG.md`; commit.
2. `Tools~/scripts/stamp-wrapper-build.sh` writes the short hash of that commit (it refuses a dirty tree) into the C# and Java constants; commit it. The id names the commit before the stamp commit, so after it only CHANGELOG and the build/version lines of the two constant files, `package.json` and `versions.env` may change (an SDK pin or other code change fails the check; re-stamp instead).
3. `Tools~/scripts/check-release-build.sh vX.Y.Z`, then `git tag vX.Y.Z` and `git push origin vX.Y.Z`. Run the check before pushing the tag: the `Release check` workflow runs it again on the pushed `v<digit>*` tag, but it only reports, it cannot stop a tag that exists. A prerelease tag (`v7.0.0-beta.1`) needs `package.json` `"version": "7.0.0-beta.1"`.
4. Do not merge the release branch into `main`: that would make `main` report the release hash. The CI job "Wrapper build id is the dev placeholder" fails a push or PR that does. Carry release-only edits (CHANGELOG) to `main` by cherry-pick.

## Risks

- JNI proxy threading: always marshal app callbacks to Unity main thread; honor `isTerminating` (no async round-trip).
- Local iOS SPM pbxproj injection is custom (no Unity local-SPM API) — verify on real Xcode export.
- Doc drift in `api-7.x.md` — trust `Bugsee.java` + contracts source.
- Options property naming is Android-first until iOS SDK RC/stable — then unify typed names across platforms.

## iOS Crash Report Extension (post-process)

Goal: iOS 27+ devices report launch watchdog (0x8badf00d, "Main thread locked"), foreground jetsam ("Foreground Out of memory") and background jetsam (non-fatal) through the Bugsee SPM product `BugseeCrashExtension` (present since `bugsee/spm` 7.0.0; the pinned 7.0.1 has it; 7.0.0-beta7 does not). Sources of truth: the Xcode 27 "Crash Reporter Extension" template (ExtensionKit extension, product type `com.apple.product-type.extensionkit-extension`, Info.plist `EXAppExtensionAttributes/EXExtensionPointIdentifier = com.apple.crash-reporter.extension`, not `NSExtension`) and the Bugsee iOS doc.

- Split: pure logic in `Runtime/WrapperPolicy/IosCrashExtensionPolicy.cs` (decision, Xcode version, group id, plist/entitlements/Swift text, version resolve) and `XcodeCrashExtensionProject.cs` (pbxproj text edits); Unity glue in `Editor/BugseeIosCrashExtensionPostProcess.cs` (order 1100, after the SPM link 999 and symbol upload 1000). Text edits because Unity's PBXProject API only has `AddAppExtension` (app-extension product type), not ExtensionKit.
- Phase order: the app target's last build phase is `Bugsee Upload Symbols` (symbol upload), after "Embed Frameworks" and "Embed ExtensionKit Extensions". The upload phase declares the app's dSYM as an input; the dSYM is written after the app's Info.plist is processed, and Xcode processes that only after the embedded extensions are copied in. An embed phase listed after the upload phase would wait for the script and close the loop: `error: Cycle inside Unity-iPhone` (Xcode 27.1; the cycle trace names ProcessInfoPlistFile, Copy of `BugseeCrashReport.appex`, the PhaseScriptExecution and the app's dSYM). `XcodeShellScriptPhase.MoveToEnd` puts the phase last; the extension step calls it from `XcodeCrashExtensionProject.Apply` (new, refreshed or Append-repaired project) and the upload step after it writes the phase. Both are idempotent, so the order holds whichever of the two runs first and on an Append re-run. Not covered: a post-process of someone else that runs later (order above 1100) and appends a copy phase to the app target. The script still runs before the app is signed.
- Gate: iOS only; Xcode >= 27 (`xcodebuild -version`); setting Off/Auto/On (env `BUGSEE_IOS_CRASH_EXTENSION`, EditorPrefs menu). Default Auto = on only in an interactive Editor build with Automatically Sign + team (off in `-batchmode`: scripted signing without `-allowProvisioningUpdates`, manual profiles and fastlane match would break on the new entitlement; `BUGSEE_IOS_CRASH_EXTENSION=1` forces it), since the App Group needs explicit App IDs that a manual wildcard profile cannot give, and a default that breaks device signing of existing projects is not acceptable. Skipped (never an error) for a local package without the product, a foreign crash-reporter extension, an invalid group id, or any failure; the pbxproj is edited in memory and written last.
- Target: `BugseeCrashReport`, bundle id `<app>.BugseeCrashReport`, `IPHONEOS_DEPLOYMENT_TARGET=27.0` on the extension only, `SWIFT_VERSION=5.0`, `CODE_SIGN_STYLE=Automatic` with the app's team, embedded by an "Embed ExtensionKit Extensions" copy phase (`dstSubfolderSpec=16`, `dstPath=$(EXTENSIONS_FOLDER_PATH)`, i.e. `<app>.app/Extensions`). It links only `BugseeCrashExtension` from the package reference the app already uses; `CrashReportExtension.framework` is never linked explicitly (the Simulator SDK lacks it; the package compiles a stub there).
- App Group: `group.<bundle id>` or `BUGSEE_IOS_APP_GROUP`; entitlement on the app (new `Unity-iPhone.entitlements` or the file the target names) and the extension; `BugseeAppGroup` in the extension Info.plist. Versions copied from the app's Info.plist (or the build setting it names) onto the extension's `MARKETING_VERSION` / `CURRENT_PROJECT_VERSION`.
- App Group ownership: the export records the app entitlements files it added the group to (`BugseeAppGroupAddedTo` in the extension Info.plist, an unknown key Xcode/codesign tolerate; verified with an ad-hoc codesign of the built appex) and removes a group, on Off/skip or a bundle-id change, only from those files and only inside the `application-groups` array; a pre-existing group is never removed. Pure code: `IosCrashExtensionPolicy.RewriteEntitlements` / `RetireEntitlements` / `ReadAppGroupState`.
- Append: an existing target is refreshed (bundle id, version, build, team, signing style, entitlements path) and removed, with its files and the app's group, when the decision is no longer Enabled. The mode setting is an EditorPrefs value (the package has no project-level settings store). Unity 2021.3/2022.3 players abort on iOS 27 without UIScene; the extension only helps on a Unity that runs there.
- Reporting scope in Unity: Bugsee starts at `Bugsee.Launch` (IOSBridge -> `_bugsee_launch`), after iOS's launch watchdog window, so 0x8badf00d is normally not reported (a 60 s sleep in Start/Awake did not trigger it; a native block in scene connect did, and with Bugsee not launched in that process the extension recorded run=0 and nothing reached the dashboard, as the Bugsee doc says). Foreground/background out-of-memory kills and exits after `Bugsee.Launch` are reported. Dashboard issues currently carry the summary 'Application process exited'; the kind is in the description/attributes.
- Verified on an iPhone 16 Pro, iOS 27.2 (Unity 2022.3 plus a scratch UIScene shim): foreground jetsam, background jetsam, launch watchdog (only when Bugsee was already launched natively in that process), and a native crash giving a single report; an iOS 18.7.9 device installs and runs the app with the iOS-27.0 extension.
- Unverified: Release archive and App Store validation, Unity 6000.x, a simulator build of the exported project in Unity, a shipping Unity setup that runs on iOS 27 without a shim (Unity 2021.3/2022.3 abort at launch on iOS 27 without UIScene adoption), and that a later `PBXProject.WriteToFile` keeps the ExtensionKit target intact on 2021.3 / 6000.0.

## iOS native early launch (opt-in)

Goal: start the iOS SDK before Unity runs C#. EXPECTED per the SDK docs (/sdk/ios/lifecycle, crash-report-extension), UNVERIFIED on device here: the SDK installs its crash handler at once, the real session starts when the app becomes active, and a watchdog kill in that window is filed as a crash without a recording; nothing is filed with a debugger attached. Default OFF: with no setting, nothing is written and nothing changes.

- SDK facts (bugsee-cocoa 7.0.1 headers, device logs): the SDK defers `launchWithToken:` until the app becomes active (`Bugsee.handleActiveNotification, deferred launch`), `status` stays Stopped meanwhile; wrapper identity is read from the registered `BugseeWrapper` (`+setWrapper:`), so the early launch sets version/build/context through the existing `_bugsee_ensure_wrapper` / `_bugsee_set_wrapper_context` first. The headers do not document a second `launch` call while running (the wrapper docs say it is ignored); the design never makes one: the C# Launch skips the native call when it adopts.
- Config: Editor post-process (`Editor/BugseeIosEarlyLaunchPostProcess.cs`, order 1200) writes Info.plist dictionary `BugseeEarlyLaunch` (Token, Options JSON string, wrapper version/build, Unity version, product name) by text edit (`IosEarlyLaunchPolicy.SetInfoPlistEntry`, idempotent, removed on an Append export when off). Settings: `BUGSEE_IOS_EARLY_LAUNCH` (1/0), `BUGSEE_IOS_APP_TOKEN`, `BUGSEE_IOS_EARLY_LAUNCH_OPTIONS` (JSON, same keys as C# options), or the Bugsee/iOS/Early Launch window (EditorPrefs). The token is in the app bundle anyway. Options are plain JSON stored in Info.plist; Xcode expands build settings in plist strings (`$$` becomes `$`, `$(NAME)` expands), which dropped the internal `com.bugsee.option.$$ENDPOINT` key, so `$` is written as the JSON escape `\u0024` (`IosEarlyLaunchPolicy.PlistSafeJson`; JSON parsing restores it). Callbacks, filters, attributes and user are set from C# later. Android-only keys are dropped as for a normal Launch.
- Native: new `Plugins/iOS/BugseeEarlyLaunch.mm` (the protected bridge files are untouched). `+load` registers a `UIApplicationDidFinishLaunchingNotification` observer only when the dictionary exists; no subclassing of UnityAppController. No-op on Simulator / Mac Catalyst / without the SDK. Hook choice: didFinishLaunching is reachable without swizzling and before Unity loads the first scene; a direct launch from `+load` would be earlier but runs before UIApplication exists, and was not validated, so it is not used. Crashes inside Unity's own `didFinishLaunching` are therefore not covered.
- Adoption: the first C# `Launch` calls `_bugsee_early_launch_adopt(token)` (after wrapper registration). Adopts whenever the early launch ran (`launchWithToken` was called), whatever the status: the SDK defers the start until the app is active (status Stopped), so adopting only on Launching/Launched would make C# issue a second launch. Only a stop in flight (status Stopping) is left to the normal Launch. No native launch; managed side is set up as usual (exception pipeline, log forwarder, launch buffers), Launching/Launched lifecycle events the callback missed are replayed once (`EarlyLifecycleReplay`: events that fire after a deferred adoption pass once, a racing duplicate is dropped), the started callback gets true. A different token: adopt anyway with a warning (silent re-routing would be worse than a clear message). Options that differ are launch-only: warned, not applied. The slot has one owner: the first question (from the first C# `Launch`) claims it even when the early launch has not run yet, in which case the early launch never runs (it checks the claim under the same lock, and again right where it records the launch) and that `Launch` starts the SDK normally; a missing or invalid early configuration records nothing, so there is nothing to adopt. Answers once, and a `Stop` or delete (any native stop) claims the session through `_bugsee_early_launch_cancel` before the first `Launch` can: after a `Stop`, `Launch`/`Relaunch` behave exactly as without early launch. If the early session is not running (launch failed, stopped), Launch starts normally.
- Not carried over: `RelaunchedAfterCrash` is not replayed (it fires before C# listens); `wrapper_info.fps` is 30 (no target frame rate is known yet); the Unity-side DirectBuffers capture is Android-only so unaffected.
- Known gaps: `wrapper_info.fps` fixed 30; replayed Launched has null data; coverage could start earlier via `+load` (not validated); consent: the SDK starts before any C# consent check. The early-launch post-process (order 1200, after the crash-extension step at 1100) calls `XcodeCrashExtensionProject.Has` only to log a hint, when early launch is off, that the export has the Crash Report Extension and watchdog kills need it; the early launch itself works without the extension, which is what files the kills.
- Verification state: the watchdog-kill arrival of an early-launched session was not verified on a device (both test phones were blocked by a Local Network permission dialog of another app that could not be dismissed remotely); only the expectation above is documented.

## Phase B — IL2CPP LineNumberMappings & address contract

Authoritative design: `bugsee-cli/docs/unity-il2cpp-linenumber-mappings.md` and epic `il2cpp_linenumbermaps_epic`.

### Symbol upload

Editor/CI discovers `LineNumberMappings.json` (+ `MethodMap.tsv`, and `il2cppFileRoot.txt` when it sits beside the map; Unity writes that file itself (observed on Android; iOS not checked here), the package does not, and the worker resolves the same frames without it for Unity's flat output, #208) and shells:

```text
bugsee-cli debug-files upload <path> --type il2cpp-linemap \
  --version … --build … --uuid <libil2cpp-or-UnityFramework-uuid…>
```

Alongside `dsym` / `elf` / `proguard` uploads (`BugseeSymbolUpload`).

**Editor failure policy (never fail the Unity build):**

- Auto-discovery miss → warn + continue
- Explicit `BUGSEE_IL2CPP_MAPPING` missing → warn + skip
- Unresolved UUID → warn + skip (iOS often deferred to archive Run Script)
- CLI non-zero / timeout → warn + continue
- `BUGSEE_NO_SYMBOL_UPLOAD` or `BUGSEE_NO_IL2CPP_MAPPING` set → silent skip (the iOS Run Script also reads `BUGSEE_NO_SYMBOL_UPLOAD` at archive time and exits without uploading)
- No `BUGSEE_APP_TOKEN` → silent skip of the upload (opt-in); the mapping files are still emitted by the build (`--emit-source-mapping --emit-method-map`, any IL2CPP build unless `BUGSEE_NO_IL2CPP_MAPPING`), so a later CI job can upload them; the iOS Run Script prints a `warning:` for an archive (a `note:` for other builds) for a missing token and for every failed upload (with the exit code's meaning), and never `error:` (which would fail the archive, also when the script exits 0): the CLI prints `error:` on stderr for every failure, so its output is rewritten (`error -`) while the exit code is kept

Standalone `bugsee-cli` may still exit non-zero when used directly in CI scripts.

### Event payload (who emits addresses)

| Event class | Payload | Apply path | Dependency |
|---|---|---|---|
| Native fatal (iOS) | module UUID + PC (native SDK) | primary (dSYM → cpp → LNM) | archive dSYM + linemap |
| Native fatal (Android) | module UUID + PC | primary | NDK + ELF/Breakpad **line** info + linemap |
| Managed fatal (IL2CPP) | UnityManagedException JSON; `address` when present in stack lines; else MethodMap strings | primary if addrs; else MethodMap | ExceptionPipeline / bridge |

Managed stacks without instruction addresses use MethodMap demangle only (not LNM file/line).
