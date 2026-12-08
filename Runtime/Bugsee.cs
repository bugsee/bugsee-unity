using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Bugsee.Contracts.Apm;
using Bugsee.Contracts.Appearance;
using Bugsee.Contracts.Exchange;
using Bugsee.Contracts.Feedback;
using Bugsee.Contracts.Lifecycle;
using Bugsee.Contracts.Options;
using Bugsee.Contracts.Reporting;
using Bugsee.Internal;
using Bugsee.Platform;
using Bugsee.Platform.EditorStub;
using Bugsee.WrapperPolicy;
using UnityEngine;
#if UNITY_ANDROID && !UNITY_EDITOR
using Bugsee.Platform.Android;
#elif UNITY_IOS && !UNITY_EDITOR
using Bugsee.Platform.IOS;
#endif

namespace Bugsee
{
    /// <summary>
    /// Public Bugsee facade mirroring <c>com.bugsee.library.Bugsee</c> (Android 7.x).
    /// </summary>
    public static class Bugsee
    {
        static readonly IBugseeNativeBridge Bridge = CreateBridge();
        static ILifecycleEventListener _appLifecycleListener;
        const int DefaultSecureRectDisplayId = 0;
        static readonly SecureRectManualOwners _manualSecureRectOwners = new SecureRectManualOwners();
        static readonly SecureRectScreenSync _screenSecureRects = new SecureRectScreenSync(
            SecureRectRegistry.Instance, ReadSecureRectView, PushSecureBufferForDisplay,
            message => Debug.LogWarning("[Bugsee] " + message));
        // Snapshot and push of one display happen under this lock, so a stale snapshot cannot land after a newer one.
        static readonly object _secureBufferLock = new object();

        /// <summary>Raised for every native lifecycle event (all 7.x <see cref="LifecycleEvents"/> strings).</summary>
        public static event Action<string, object> LifecycleEvent;

        /// <summary>The in-app feedback chat. Opt-in native add-on: see <see cref="IFeedback"/>.</summary>
        public static IFeedback Feedback => Bridge.Feedback;

        public static IAppearance Appearance => Bridge.GetAppearance();

        static IBugseeNativeBridge CreateBridge()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            return new AndroidBridge();
#elif UNITY_IOS && !UNITY_EDITOR
            return new IOSBridge();
#else
            return new EditorBridge();
#endif
        }

        /// <summary>
        /// Launch Bugsee. Pass typed <see cref="AndroidLaunchOptions"/> /
        /// <see cref="IOSLaunchOptions"/> / <see cref="OptionsBuilder"/> (implicit
        /// conversion), a <see cref="Dictionary{TKey,TValue}"/>, or omit for native defaults.
        /// Does not wait for the SDK to finish launching; on iOS, off the Unity main thread, it waits up to 5 s for
        /// the main thread to take the call and does not run if that times out (logged). A Launch made while a stop
        /// is in flight waits for it, and a Launch while the SDK is already running ignores the new token and
        /// native options (stop first; on iOS the managed capture options are still applied again). Ordering rules
        /// differ per platform: see the lifecycle section of the documentation.
        /// </summary>
        public static void Launch(string appToken, Dictionary<string, object> options = null)
        {
            if (string.IsNullOrEmpty(appToken))
                throw new ArgumentException("appToken is required", nameof(appToken));

            MainThreadDispatcher.Ensure();
            BuildTokenCheck.OnLaunch(appToken);
            options = ApplyCapturePolicy(options, out bool startPusher);
            if (Bridge is ILifecycleResultBridge bridge)
            {
                Interlocked.Increment(ref _pendingLaunches);
                bridge.Launch(appToken, options, accepted => AfterLaunchResultCounted(accepted, startPusher, options));
            }
            else
            {
                Bridge.Launch(appToken, options);
                AfterLaunchResult(true, startPusher, options);
            }
        }

        /// <summary>
        /// Relaunch the SDK with new options. The options REPLACE the whole option set (native SDKs do not merge): every
        /// native option, the endpoint, <c>CaptureManagedExceptions</c> and <c>CaptureUnobservedTaskExceptions</c> not passed
        /// again goes back to its default, and a call without options resets every option to its default (handlers, filters and
        /// the lifecycle listener are kept). <c>TreatUnityLogExceptionsAsFatal</c> is only read when the managed exception
        /// hooks are installed, so a Relaunch that keeps them does not change it. Pass the full option set you launched
        /// with. Does not wait for the SDK, and waits for a stop in flight like
        /// <see cref="Launch"/> (the same 5 s main-thread hand-off applies on iOS). Android ignores it with a
        /// warning unless the SDK is Launched (the SDK refuses it). On Android (SDK 7.4.2) a Relaunch while one is in flight
        /// joins it and its options are IGNORED, and a Stop before the relaunch has launched cancels it. See
        /// <see cref="RelaunchAsync"/> for the result.
        /// </summary>
        public static void Relaunch(Dictionary<string, object> options = null)
        {
            options = ApplyCapturePolicy(options, out bool startPusher);
            if (Bridge is ILifecycleResultBridge bridge)
            {
                Interlocked.Increment(ref _pendingLaunches);
                // A relaunch that joined one in flight applied nothing of its own: it is answered as a request that changed
                // nothing (the request it joined decides the pusher), which still lets a fallback deferred for it run.
                var joined = false;
                bridge.Relaunch(options, accepted =>
                    AfterLaunchResultCounted(!joined && accepted, startPusher, joined ? null : options), () => joined = true);
            }
            else
            {
                Bridge.Relaunch(options);
                AfterLaunchResult(true, startPusher, options);
            }
        }

        // VideoMode.DirectBuffers needs a frame source, and in Unity that is the Unity-side capturer (Unity 2022.2+). When it
        // cannot run, the native SDK is launched in its default capture mode instead, never in a DirectBuffers session
        // without frames. See UnityCapturePolicy.
        static Dictionary<string, object> ApplyCapturePolicy(Dictionary<string, object> options, out bool startPusher)
        {
            var effective = UnityCapturePolicy.Apply(options, UnityCaptureProbe.Current, out VideoModeDecision decision);
            startPusher = decision.UseUnityCapture;
            if (decision.FallbackReason != null)
                Debug.LogWarning("[Bugsee] VideoMode.DirectBuffers was requested, but Unity-side capture cannot run: "
                    + decision.FallbackReason + ". Launching with the SDK's default capture instead.");
            return effective;
        }

        static readonly PusherLaunchState PusherState = new PusherLaunchState();
        static bool _pusherFailureHooked;
        // Launch/Relaunch requests handed to the native SDK whose answer has not arrived. While one is waiting, a fallback
        // relaunch would replace its options in the lifecycle queue, so the fallback is left to that request.
        static int _pendingLaunches;

        // Not atomic with the lifecycle machine: a request can arrive between this check and the relaunch. The window is
        // small, a request made then is queued behind it (it still runs and decides), and the worst case is that the fallback
        // relaunch's options are replaced by that request's, which has its own policy/fallback handling when it is answered.
        static bool NoNewerLaunchWaiting() => Volatile.Read(ref _pendingLaunches) == 0;

        static void AfterLaunchResultCounted(bool accepted, bool startPusher, Dictionary<string, object> options)
        {
            Interlocked.Decrement(ref _pendingLaunches);
            AfterLaunchResult(accepted, startPusher, options);
        }

        // The pusher follows what the native SDK actually did with a launch request, once its answer is known: an ignored or
        // refused request (e.g. a Launch while the SDK is running) leaves it alone, an accepted one is read back from the
        // effective launch options. If it cannot start (now, or later after repeated readback failures) the session is
        // relaunched with the default capture. All of it runs on the main thread.
        static void AfterLaunchResult(bool accepted, bool startPusher, Dictionary<string, object> options)
        {
            if (!_pusherFailureHooked)
            {
                _pusherFailureHooked = true;
                Capture.BugseeFrameCapturer.Failed += () => MainThreadDispatcher.Run(() =>
                    CaptureStartup.OnPusherFailed(PusherState, NoNewerLaunchWaiting, Bridge.Relaunch,
                        message => Debug.LogWarning("[Bugsee] " + message)));
            }
            CaptureStartup.OnLaunchResult(
                accepted,
                startPusher,
                options,
                PusherState,
                NoNewerLaunchWaiting,
                () => IsStartingOrLaunched(Bridge.GetStatus()),
                EffectiveVideoMode,
                () => Capture.BugseeFrameCapturer.Enable(Capture.BugseeFrameCapturer.DefaultOptions),
                Capture.BugseeFrameCapturer.Disable,
                Bridge.Relaunch,
                message => Debug.LogWarning("[Bugsee] " + message),
                MainThreadDispatcher.Run);
        }

        // The video mode the native SDK is really running with, from its effective launch options; null when unreadable.
        static VideoMode? EffectiveVideoMode()
        {
            IReadOnlyDictionary<string, object> launch = Bridge.GetLaunchOptions();
            if (launch == null || !launch.TryGetValue(Options.CaptureVideoMode, out object mode) || mode == null) return null;
            return int.TryParse(Convert.ToString(mode, System.Globalization.CultureInfo.InvariantCulture), out int value)
                ? VideoModeExtensions.FromIntValue(value)
                : (VideoMode?)null;
        }

        /// <summary>
        /// Stop Bugsee. <paramref name="completion"/> runs once the SDK has finished stopping. A Launch/Relaunch
        /// requested during the stop waits for it, and the completion runs before that Launch does. If the
        /// completion itself calls Launch, that later request replaces the waiting one (it completes false) and is
        /// the one that starts. On iOS the completion is dropped if the stop itself did not run (called off the main thread and the Unity main thread
        /// did not take it within 5 s; an error is logged), or if an earlier completion of the same stop already
        /// launched. Use <see cref="StopAsync"/> to be told about the first case. If the SDK has not reported the stop within 10 s of
        /// the call, the completion runs anyway with a warning (a Launch still waits for the stop); after 60 s the
        /// wrapper stops waiting for the stop. Residual race after that: on iOS a late native stop can still stop a
        /// Launch made after the 60 s give-up.
        /// </summary>
        public static void Stop(Action completion = null)
        {
            ForgetPusherSession();
            Bridge.Stop(completion);
        }

        // A stopped session has no DirectBuffers state: a later pusher failure must not relaunch it with old options.
        static void ForgetPusherSession()
        {
            PusherState.OnStopped();
            Capture.BugseeFrameCapturer.Disable();
        }

        /// <summary>
        /// <see cref="Launch"/> that completes with the SDK's answer: true when it accepted the launch, false
        /// when it refused it or the launch never ran (a later request cancelled it while it waited
        /// for a stop in flight; which requests do, differs per platform, see the lifecycle section of the
        /// documentation). If the SDK gives no answer within 10 s the result is true when its status
        /// is Launching/Launched and false otherwise. Does not wait for the SDK; on iOS, off the Unity main thread, it
        /// waits up to 5 s for the main thread to take the call (false if it does not). Awaited from the Unity main
        /// thread, the continuation resumes there.
        /// </summary>
        public static Task<bool> LaunchAsync(string appToken, Dictionary<string, object> options = null)
        {
            if (string.IsNullOrEmpty(appToken))
                throw new ArgumentException("appToken is required", nameof(appToken));

            MainThreadDispatcher.Ensure();
            BuildTokenCheck.OnLaunch(appToken);
            options = ApplyCapturePolicy(options, out bool startPusher);
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Bridge is ILifecycleResultBridge bridge)
            {
                Interlocked.Increment(ref _pendingLaunches);
                bridge.Launch(appToken, options, accepted =>
                {
                    // The task must complete even if the capture follow-up throws (the lifecycle machine swallows it).
                    try { AfterLaunchResultCounted(accepted, startPusher, options); }
                    finally { result.TrySetResult(accepted); }
                });
            }
            else
            {
                Bridge.Launch(appToken, options);
                AfterLaunchResult(true, startPusher, options);
                result.TrySetResult(IsStartingOrLaunched(Bridge.GetStatus()));
            }
            return result.Task;
        }

        /// <summary>
        /// <see cref="Relaunch"/> that completes with the SDK's answer, as <see cref="LaunchAsync"/>. Like <see cref="Relaunch"/> it
        /// replaces the whole option set: options not passed again go back to their defaults (see its note on
        /// <c>TreatUnityLogExceptionsAsFatal</c>).
        /// </summary>
        public static Task<bool> RelaunchAsync(Dictionary<string, object> options = null)
        {
            options = ApplyCapturePolicy(options, out bool startPusher);
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Bridge is ILifecycleResultBridge bridge)
            {
                Interlocked.Increment(ref _pendingLaunches);
                var joined = false; // a joined relaunch applied nothing of its own (Android): the request it joined decides the pusher
                bridge.Relaunch(options, accepted =>
                {
                    try { AfterLaunchResultCounted(!joined && accepted, startPusher, joined ? null : options); }
                    finally { result.TrySetResult(accepted); }
                }, () => joined = true);
            }
            else
            {
                Bridge.Relaunch(options);
                AfterLaunchResult(true, startPusher, options);
                result.TrySetResult(IsStartingOrLaunched(Bridge.GetStatus()));
            }
            return result.Task;
        }

        /// <summary>
        /// <see cref="Stop"/> that completes once the SDK has finished stopping. Unlike a Stop completion it
        /// completes even when a Launch follows before it does. Faults with <see cref="TimeoutException"/> if the
        /// SDK has not reported the stop within 10 s of this call (a Launch still waits for that stop). On iOS it
        /// also faults when the stop could not be handed to the Unity main thread within 5 s. On Android the
        /// hand-off is queued and never refused, so if the Unity main thread is stalled the Task stays pending
        /// (the 10 s deadline is itself driven from the main thread).
        /// </summary>
        public static Task StopAsync()
        {
            ForgetPusherSession();
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Bridge is ILifecycleResultBridge bridge)
            {
                bridge.Stop(ran =>
                {
                    if (ran) result.TrySetResult(true);
                    else result.TrySetException(new TimeoutException("Stop did not finish in time."));
                });
            }
            else
            {
                Bridge.Stop(() => result.TrySetResult(true));
            }
            return result.Task;
        }

        static bool IsStartingOrLaunched(BugseeStatus status) =>
            status == BugseeStatus.Launching || status == BugseeStatus.Launched;

        public static bool IsLaunched => Bridge.GetLaunched();

        public static BugseeStatus Status => Bridge.GetStatus();

        /// <summary>
        /// The options the SDK is running with: its defaults with the ones passed to the last <see cref="Launch"/> or
        /// <see cref="Relaunch"/> merged over them, as a read-only snapshot (changing it changes nothing). Null while the SDK
        /// is not launched. Keys are the native SDK's own option names and differ between Android and iOS; values are string,
        /// bool, long, double (or a nested dictionary or list); narrower numeric types are widened the same way on both
        /// platforms. The SDK's internal keys (a double-dollar-sign name, bare or after the <c>com.bugsee.option.</c> prefix,
        /// such as the endpoint) and the iOS wrapper_info map are left out. The Unity-only <c>unity.*</c> options are not reported on Android and can be
        /// echoed on iOS, so this cannot rebuild the full set for a <see cref="Relaunch"/>: pass the set you launched with.
        /// A value with no such form, such as a Java array, reads as its text.
        /// </summary>
        public static IReadOnlyDictionary<string, object> GetLaunchOptions()
        {
            var options = LaunchOptionsWire.Normalize(Bridge.GetLaunched() ? Bridge.GetLaunchOptions() : null);
            return options == null ? null : new ReadOnlyDictionary<string, object>(options);
        }

        /// <summary>
        /// Only the launch options the app itself passed to <see cref="Launch"/>/Relaunch, without the
        /// SDK defaults that <see cref="GetLaunchOptions"/> merges them over, so "the app asked for this" can be told
        /// from "this is the default". Never null: empty when nothing was passed (before the first launch it is empty,
        /// unless the SDK restored the previous run's configuration, which it then returns). It keeps
        /// describing the last applied configuration after <see cref="Stop"/> and is replaced, not merged, by the next
        /// Launch or Relaunch (so a Relaunch with no options leaves it empty). Keys, value types and the left-out
        /// internal keys are as in <see cref="GetLaunchOptions"/>; the keys are the native SDK's own and may differ
        /// between Android and iOS. On iOS an option passed with its default value may be missing (the SDK drops
        /// typed options equal to their default), and the wrapper's own <c>com.bugsee.option.unity.*</c> keys appear
        /// (Android drops them). A read-only snapshot.
        /// </summary>
        public static IReadOnlyDictionary<string, object> GetHostLaunchOptions() =>
            new ReadOnlyDictionary<string, object>(
                LaunchOptionsWire.Normalize(Bridge.GetHostLaunchOptions()) ?? new Dictionary<string, object>());

        public static void StartBlackout() => Bridge.StartBlackout();

        public static void EndBlackout() => Bridge.EndBlackout();

        public static bool IsBlackout => Bridge.IsBlackout();

        [Obsolete("Use StartBlackout/EndBlackout instead.")]
        public static void Pause() => StartBlackout();

        [Obsolete("Use StartBlackout/EndBlackout instead.")]
        public static void Resume() => EndBlackout();

        /// <summary>Write a line to the Bugsee log. It skips the log filter (<see cref="SetLogEventFilter"/>): the native default. Use <see cref="Log(string, LogLevel, bool)"/> to run it through the filter.</summary>
        public static void Log(string message, LogLevel level = LogLevel.Info) =>
            Bridge.Log(message, level, false);

        /// <summary>
        /// Write a line to the Bugsee log. With <paramref name="requiresFiltering"/> true the line also goes through the log
        /// filter (<see cref="SetLogEventFilter"/>), which can edit or drop it: use it when the message may hold data that
        /// the filter redacts from captured logs. Do not call it from inside the log filter itself: Android runs the filter during the call, so that recurses. On iOS a line below <c>CaptureLogsLevel</c> never reaches the filter. With false it skips the filter, like <see cref="Log(string, LogLevel)"/>.
        /// Does nothing for a null message or before the SDK is launched.
        /// </summary>
        public static void Log(string message, LogLevel level, bool requiresFiltering) =>
            Bridge.Log(message, level, requiresFiltering);

        public static void AddNetworkEvent(INetworkEvent networkEvent) =>
            Bridge.AddNetworkEvent(networkEvent);

        /// <summary>
        /// Delete the data collected on the device, including finished report bundles. Stops the SDK first if it
        /// is not stopped (joining a stop in flight) and leaves it stopped: Launch again to resume. It has no
        /// result; a failure is logged (use <see cref="DeleteCollectedDataOnDeviceAsync"/> for one, or to delete less).
        /// On Android it runs in request order with Launch/Relaunch (ones requested
        /// earlier run first); on iOS a Launch/Relaunch requested after it waits for the wipe. A delete already
        /// handed to the native SDK can finish after the 10 s warning, and after the 60 s hard deadline an Android
        /// Launch can run while a native delete is still wiping.
        /// </summary>
        public static void DeleteCollectedDataOnDevice()
        {
            ForgetPusherSession(); // it stops the SDK
            Bridge.DeleteCollectedDataOnDevice();
        }

        /// <summary>
        /// <see cref="DeleteCollectedDataOnDevice()"/> for the data of <paramref name="scope"/> only. The narrower
        /// scopes keep what the wider one deletes (see <see cref="DeleteScope"/>); the SDK is stopped either way.
        /// </summary>
        public static void DeleteCollectedDataOnDevice(DeleteScope scope)
        {
            CheckScope(scope);
            ForgetPusherSession(); // it stops the SDK
            if (Bridge is ILifecycleResultBridge bridge) bridge.DeleteCollectedData(scope, null);
            else Bridge.DeleteCollectedDataOnDevice();
        }

        /// <summary>
        /// <see cref="DeleteCollectedDataOnDevice(DeleteScope)"/> that completes with the SDK's answer: true when it
        /// reported the data deleted, false when it refused, gave no answer in time, or on iOS the call did not reach
        /// the Unity main thread within 5 s (a delete that was never started). It never completes with a
        /// <see cref="TimeoutException"/> as <see cref="StopAsync"/> does: a timeout is a false. The time is counted
        /// on Android from when this delete starts, after the operations requested before it, and includes its stop
        /// (10 s); on iOS the stop and the wipe each give up after 60 s, so up to about 120 s, more behind another
        /// wipe. A false after a timeout can still be followed by the wipe finishing. Deletes
        /// <see cref="DeleteScope.Everything"/> by default, as <see cref="DeleteCollectedDataOnDevice()"/>. The SDK is
        /// left stopped. On the other players, the Editor included, nothing is collected, so it completes true. A
        /// value that is not a <see cref="DeleteScope"/> throws <see cref="ArgumentOutOfRangeException"/>. A failure of
        /// the call is carried by the Task. Awaited from the Unity main thread, the continuation resumes there.
        /// </summary>
        public static Task<bool> DeleteCollectedDataOnDeviceAsync(DeleteScope scope = DeleteScope.Everything)
        {
            CheckScope(scope);
            ForgetPusherSession(); // it stops the SDK
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                if (Bridge is ILifecycleResultBridge bridge)
                {
                    bridge.DeleteCollectedData(scope, wiped => result.TrySetResult(wiped));
                }
                else
                {
                    Bridge.DeleteCollectedDataOnDevice();
                    result.TrySetResult(true);
                }
            }
            catch (Exception ex)
            {
                result.TrySetException(ex); // a failure of the call is carried by the Task, not thrown from the Async method
            }
            return result.Task;
        }

        // An undefined value, such as (DeleteScope)5, is refused: no native SDK may read it as one of the three, least of all as the widest.
        static void CheckScope(DeleteScope scope)
        {
            if (!Enum.IsDefined(typeof(DeleteScope), scope))
                throw new ArgumentOutOfRangeException(nameof(scope), scope, "Not a DeleteScope value.");
        }

        public static IReport CreateReport()
        {
            Internal.AttachmentSnapshotBootstrap.EnsureConfigured();
            return Bridge.CreateReport();
        }

        /// <summary>Release a report from <see cref="CreateReport"/> without uploading.</summary>
        public static void Discard(IReport report) => Bridge.DiscardReport(report);

        /// <summary>
        /// Add a breadcrumb to the report. Does nothing unless the launch option <c>CaptureBreadcrumbs</c> is true:
        /// both native SDKs default it to false, and the breadcrumb filter is not called either.
        /// </summary>
        public static void AddBreadcrumb(string category, string message, string levelName) =>
            Bridge.AddBreadcrumb(category, message, levelName);

        public static IBugseeExchangeFactory GetExchangeFactory() =>
            Bridge.GetExchangeFactory();

        public static void Trace(string name, object value) => Bridge.Trace(name, value);

        public static void Event(string name, IDictionary<string, object> parameters = null) =>
            Bridge.Event(name, parameters);

        /// <summary>
        /// Report a handled managed exception. <paramref name="options"/> take the keys in <see cref="ReportOptions"/>:
        /// <see cref="ReportOptions.VideoIncluded"/> = <c>false</c> leaves the video out of this report (both platforms,
        /// Android SDK 7.7.0, iOS SDK 7.2.0), and <see cref="ReportOptions.SkipFrames"/> is read on iOS. The domain is the
        /// wrapper's (<c>UnityManagedException</c>). See the documentation for what each platform does with other keys.
        /// </summary>
        public static void LogException(Exception exception, IDictionary<string, object> options = null) =>
            Bridge.LogException(exception, options);

        /// <summary>
        /// Report a managed exception as unhandled (crash path / MethodMap).
        /// Prefer ExceptionPipeline auto-capture for uncaught cases.
        /// </summary>
        public static void LogUnhandledException(Exception exception, IDictionary<string, object> options = null) =>
            Bridge.LogUnhandledException(exception, options);

        public static void TestCrash() => Bridge.TestCrash();

        /// <summary>
        /// Show the report dialog. An omitted <paramref name="severity"/> lets the SDK pick its default, the
        /// <c>ReportingDefaultBugPriority</c> launch option (High unless configured).
        /// </summary>
        public static void ShowReportDialog(
            string summary = "",
            string description = "",
            IssueSeverity? severity = null,
            IList<string> labels = null) =>
            Bridge.ShowReportDialog(summary, description, severity, labels);

        /// <summary>
        /// Create and upload a report without UI. An omitted <paramref name="severity"/> lets the SDK pick its
        /// default, the <c>ReportingDefaultBugPriority</c> launch option (High unless configured).
        /// </summary>
        public static void Upload(
            string summary,
            string description = "",
            IssueSeverity? severity = null,
            IList<string> labels = null) =>
            Bridge.Upload(summary, description, severity, labels, null);

        /// <summary>
        /// Create and upload a report without UI, with per-call <paramref name="options"/> (keys in
        /// <see cref="ReportOptions"/>). Both SDKs read only <see cref="ReportOptions.VideoIncluded"/> here (Android SDK
        /// 7.7.0, iOS SDK 7.2.0): <c>false</c> leaves the captured video out of this report. Other keys are ignored, and a
        /// null or empty <paramref name="options"/> is the overload without them. A null <paramref name="severity"/> lets
        /// the SDK pick its default, as in the overload above.
        /// </summary>
        public static void Upload(
            string summary,
            string description,
            IssueSeverity? severity,
            IList<string> labels,
            IDictionary<string, object> options) =>
            Bridge.Upload(summary, description, severity, labels, options);

        /// <summary>Upload a report created with <see cref="CreateReport"/>.</summary>
        public static void Upload(IReport report) => Bridge.UploadReport(report);

        /// <summary>
        /// Relay a lightweight notification to the app's messaging integrations, without creating a report (no video,
        /// logs or events are attached). It is stored offline and uploaded in batches. Ignored, with a native warning,
        /// when <paramref name="title"/> is empty or the SDK is not launched. <paramref name="urgent"/> asks for
        /// delivery without waiting for the batch; <paramref name="fields"/> are extra string key/value pairs
        /// (entries with a null key or value are dropped).
        /// </summary>
        public static void Notify(
            string title,
            string body = null,
            IssueSeverity severity = IssueSeverity.Medium,
            IDictionary<string, string> fields = null,
            bool urgent = false)
        {
            if (!NotifyPolicy.HasTitle(title))
            {
                Debug.LogWarning("[Bugsee] Notify ignored: a title is required.");
                return;
            }
            Bridge.Notify(title, body, severity, NotifyPolicy.CleanFields(fields), urgent);
        }

        /// <summary>
        /// Starts a performance transaction, the root of a trace; start child spans with <see cref="ISpan.StartChild"/>
        /// and finish (or dispose) every span. Spans are always created from a parent: there is no global "current
        /// span", because the native SDKs track it per thread. Returns an inert span that accepts every call when the
        /// SDK is not launched, when <paramref name="name"/> or <paramref name="operation"/> is empty, or when
        /// performance monitoring is off. <paramref name="attributes"/> take the same values as
        /// <see cref="SetAttribute"/>; invalid entries are dropped with a warning.
        /// </summary>
        public static ISpan StartTransaction(string name, string operation, IDictionary<string, object> attributes = null)
        {
            if (!SpanPolicy.HasText(name) || !SpanPolicy.HasText(operation))
            {
                Debug.LogWarning("[Bugsee] StartTransaction ignored: a name and an operation are required.");
                return new NoopSpan();
            }
            var rejected = new List<string>();
            var clean = SpanPolicy.CleanAttributes(attributes, rejected);
            foreach (var reason in rejected) Debug.LogWarning("[Bugsee] StartTransaction attribute dropped: " + reason + ".");

            return SpanStart.Transaction(
                () => Bridge.GetLaunched(),
                () => Bridge.StartTransaction(name, operation, clean),
                operation,
                message => Debug.LogWarning("[Bugsee] " + message));
        }

        public static void SetUserIdentifier(string userIdentifier) =>
            Bridge.SetUserIdentifier(userIdentifier);

        public static string GetUserIdentifier() => Bridge.GetUserIdentifier();

        public static void ClearUserIdentifier() => Bridge.ClearUserIdentifier();

        public static void SetAttribute(string key, object value) => Bridge.SetAttribute(key, value);

        public static object GetAttribute(string key) => Bridge.GetAttribute(key);

        /// <summary>
        /// A read-only snapshot of every attribute set with <see cref="SetAttribute"/>, typed as
        /// <see cref="GetAttribute"/> reads them: string, bool, long or double. A container set natively reads as a
        /// nested dictionary or list on Android and as its JSON text on iOS. Never null: empty when none is set.
        /// </summary>
        public static IReadOnlyDictionary<string, object> GetAllAttributes() =>
            new ReadOnlyDictionary<string, object>(
                new Dictionary<string, object>(Bridge.GetAllAttributes()));

        public static void ClearAttribute(string key) => Bridge.ClearAttribute(key);

        public static void ClearAllAttributes() => Bridge.ClearAllAttributes();

        /// <summary>
        /// Hides a screen region in captured video and report screenshots.
        /// Coordinates are screen pixels with the origin at the TOP-LEFT of the screen, as both native SDKs
        /// expect (Android pixels; iOS points, converted by the screen scale). The rectangle is passed through
        /// as given: it is NOT flipped from Unity's bottom-left <c>Screen</c>/<c>Input</c> space. Convert with
        /// <c>y = Screen.height - rect.yMax</c>; see the package documentation.
        /// Limitation: the rectangle must already be in the native display's coordinate space. With Android
        /// Resolution Scaling or <c>Screen.SetResolution</c>, or a non-fullscreen Unity view (status bar or notch
        /// offset), <c>Screen.height</c> and pixels differ from native pixels, so scale or offset the rectangle
        /// yourself, or use <see cref="AddSecureScreenRectangle"/>, which takes Unity screen space and does it for you.
        /// Adding the same rectangle twice needs two removals.
        /// On iOS the wrapper divides by <c>UIScreen.scale</c>, which is wrong if the render size
        /// differs from points x scale.
        /// </summary>
        public static void AddSecureRectangle(RectInt pixelRect)
        {
            _manualSecureRectOwners.Add(
                pixelRect.xMin,
                pixelRect.yMin,
                pixelRect.xMax,
                pixelRect.yMax,
                SecureRectRegistry.Instance,
                DefaultSecureRectDisplayId);
            PushSecureBufferForDisplay(DefaultSecureRectDisplayId);
        }

        /// <summary>
        /// Stops hiding a rectangle added with <see cref="AddSecureRectangle"/>. It must be the same
        /// top-left-origin rectangle that was added (see <see cref="AddSecureRectangle"/>).
        /// </summary>
        public static void RemoveSecureRectangle(RectInt pixelRect)
        {
            if (!_manualSecureRectOwners.Remove(
                pixelRect.xMin,
                pixelRect.yMin,
                pixelRect.xMax,
                pixelRect.yMax,
                SecureRectRegistry.Instance))
                return;

            PushSecureBufferForDisplay(DefaultSecureRectDisplayId);
        }

        /// <summary>
        /// The rectangles currently hidden through <see cref="AddSecureRectangle"/>, in the top-left-origin pixels
        /// they were registered with (normalised: an inverted rectangle has its corners in order), in no particular
        /// order; empty when none. Each distinct rectangle is listed once and stays until removed as often as it was
        /// added; rectangles added with <c>AddSecureScreenRectangle</c> are not returned. Answered by the wrapper, not the native
        /// SDK: the wrapper hands the SDK its rectangles through its own secure-buffer provider, so the SDK's own
        /// getAllSecureRectangles list is always empty here.
        /// </summary>
        public static RectInt[] GetAllSecureRectangles()
        {
            var rects = SecureRectRegistry.Instance.GetRects(
                SecureRectManualOwners.OwnerIdPrefix, DefaultSecureRectDisplayId);
            var result = new RectInt[rects.Count];
            for (int i = 0; i < result.Length; i++)
            {
                int[] r = rects[i];
                result[i] = new RectInt(r[0], r[1], r[2] - r[0], r[3] - r[1]);
            }
            return result;
        }

        public static void RemoveAllSecureRectangles()
        {
            _manualSecureRectOwners.RemoveAll(SecureRectRegistry.Instance);
            PushSecureBufferForDisplay(DefaultSecureRectDisplayId);
            // Queued like every screen-space call, so an add made before it, on any thread, is removed too.
            MainThreadDispatcher.Post(() => _screenSecureRects.RemoveAll());
        }

        /// <summary>
        /// Hides a region given in Unity screen space: pixels of <c>Screen.width</c> x <c>Screen.height</c> with the origin at
        /// the BOTTOM-left, as <c>Input.mousePosition</c> and <c>RectTransform.GetWorldCorners</c> of a Screen Space - Overlay
        /// canvas give it (not <c>RectTransformUtility.PixelAdjustRect</c>, which is local to the canvas). The wrapper flips
        /// it, scales it by the Unity surface's size over <c>Screen</c> (Resolution Scaling, <c>Screen.SetResolution</c>, iOS
        /// render scale), offsets it by where the surface sits on the display (Android: its position on the screen; iOS: Unity's
        /// view on the screen) and rounds outwards.
        /// <para>
        /// Contract: the rectangle is remembered as a FRACTION of the screen it was added for. It is converted again, within a
        /// frame, when the screen size or the surface position changes, so it follows Resolution Scaling, a moving surface and
        /// any layout that scales with the screen. It does NOT know about your layout: after a rotation, or any change that moves
        /// the content differently (fixed-size UI, anchored elements), call <see cref="RemoveSecureScreenRectangle"/> with the
        /// rectangle you added and add the new one, or it covers the wrong place.
        /// </para>
        /// <para>
        /// It runs on the main thread, always queued: it takes effect on the next frame, in call order with the other
        /// screen-space calls and with <see cref="RemoveAllSecureRectangles"/> (which removes the manual ones at once). Adding the same rectangle twice needs
        /// two removals. Remove with exactly the values that were added (a rectangle recomputed from floats may differ in the
        /// last bit and then removes nothing). NaN is ignored with a warning.
        /// </para>
        /// <paramref name="displayId"/> 0 is the main display and the only one verified on devices. For another one the rectangle
        /// is in that <c>Display.displays[displayId]</c> rendering space and is converted with the display's system size and no
        /// offset; whether the native SDKs ask for that display's rectangles was not verified. A display that does not exist
        /// registers nothing and logs a warning; a negative id throws. A rectangle entirely off screen hides nothing.
        /// </summary>
        public static void AddSecureScreenRectangle(Rect unityScreenRect, int displayId = DefaultSecureRectDisplayId)
        {
            if (displayId < 0) throw new ArgumentOutOfRangeException(nameof(displayId));
            // On the main thread the screen size is the one the rectangle was given for, read now; from another thread it is read
            // when the call runs (Unity's Screen cannot be read there).
            int sw = 0, sh = 0;
            if (MainThreadDispatcher.IsMainThread)
            {
                if (displayId == DefaultSecureRectDisplayId)
                {
                    sw = Screen.width;
                    sh = Screen.height;
                }
                else if (displayId < Display.displays.Length)
                {
                    sw = Display.displays[displayId].renderingWidth;
                    sh = Display.displays[displayId].renderingHeight;
                }
            }
            MainThreadDispatcher.Post(() => _screenSecureRects.Add(
                unityScreenRect.xMin, unityScreenRect.yMin, unityScreenRect.xMax, unityScreenRect.yMax, displayId, sw, sh));
        }

        /// <summary>Stops hiding a rectangle added with <see cref="AddSecureScreenRectangle"/>; pass exactly the same rectangle and display.</summary>
        public static void RemoveSecureScreenRectangle(Rect unityScreenRect, int displayId = DefaultSecureRectDisplayId)
        {
            if (displayId < 0) throw new ArgumentOutOfRangeException(nameof(displayId));
            MainThreadDispatcher.Post(() => _screenSecureRects.Remove(
                unityScreenRect.xMin, unityScreenRect.yMin, unityScreenRect.xMax, unityScreenRect.yMax, displayId));
        }

        // Unity's screen size and the surface's place in native pixels, for one display. Main thread only.
        static SecureRectViewRead ReadSecureRectView(int displayId)
        {
            var read = new SecureRectViewRead();
            if (displayId == DefaultSecureRectDisplayId)
            {
                read.ScreenWidth = Screen.width;
                read.ScreenHeight = Screen.height;
                // Android reports the display's real size here even when rendering at a lower resolution.
                var current = Screen.currentResolution;
                bool android = Application.platform == RuntimePlatform.Android;
                read.FallbackWidth = android ? current.width : Screen.width;
                read.FallbackHeight = android ? current.height : Screen.height;
                read.Ok = Bridge.TryGetSecureRectViewRegion(
                    read.ScreenWidth, read.ScreenHeight,
                    out read.Left, out read.Top, out read.Width, out read.Height, out read.Settled);
                // An unreadable surface may still report the display's native size (iOS): that is the better fallback.
                if (!read.Ok && read.Width > 0 && read.Height > 0)
                {
                    read.FallbackWidth = read.Width;
                    read.FallbackHeight = read.Height;
                }
                return read;
            }

            var displays = Display.displays;
            if (displayId < displays.Length)
            {
                var d = displays[displayId];
                read.ScreenWidth = d.renderingWidth;
                read.ScreenHeight = d.renderingHeight;
                read.Ok = read.Settled = true;
                read.Width = read.FallbackWidth = d.systemWidth;
                read.Height = read.FallbackHeight = d.systemHeight;
            }
            return read; // a display that does not exist: not Ok, no size
        }

        // Main thread: the registered rectangles of the default display from native pixels into Unity render pixels (the managed view hierarchy's space).
        // Fail closed: a surface that was never read, or an unusable view, covers everything.
        internal static void ConvertSecureRectsToRender(int[] rects, int count)
        {
            var view = _screenSecureRects.CurrentView(DefaultSecureRectDisplayId, out var exact);
            if (!exact || !SecureRectSpace.NativeToRender(rects, count, view))
                SecureRectSpace.CoverScreen(rects, count);
        }

        /// <summary>Called every frame by the dispatcher: converts screen-space rectangles again when their view changed.</summary>
        internal static void TickSecureScreenRects() => _screenSecureRects.Tick();

        static void PushSecureBufferForDisplay(int displayId)
        {
            lock (_secureBufferLock)
            {
                float pixelsPerNativeUnit = Bridge.GetSecureRectSnapshotScale();
                int[] packed = SecureRectRegistry.Instance.Snapshot(displayId, pixelsPerNativeUnit);
                Bridge.SetSecureBuffer(displayId, packed);
            }
        }

        public static void CaptureViewHierarchy() => Bridge.CaptureViewHierarchy();

        /// <summary>
        /// Android: forgets the stored screen-capture (MediaProjection) decision, so the next capture start asks again.
        /// It matters only with <c>VideoMode.Fullscreen</c> and <c>CaptureVideoFullscreenRememberUserDecision</c>, has no
        /// effect before launch (the SDK only warns in logcat) and does not change a session that is already capturing.
        /// iOS: nothing to reset (the SDK needs no capture permission), so the call does nothing and logs a warning once.
        /// Editor: does nothing.
        /// </summary>
        public static void ResetVideoCapturePermission() => Bridge.ResetVideoCapturePermission();

        public static void SetNetworkEventFilter(EventFilter<INetworkEvent> filter) =>
            Bridge.SetNetworkEventFilter(filter);

        /// <summary>
        /// Android and iOS (SDK 7.0.0+). Runs the SDK's built-in network sanitizer on the event, in place: sensitive URL query
        /// values, sensitive header values (<c>Authorization</c>, <c>Cookie</c>, ...), sensitive body fields (<c>password</c>, ...),
        /// and, on Android only, the error texts and <c>user:password@</c> URL credentials. Returns true when it ran; false
        /// in the Editor, for a null event, and when the sanitizer could not run (see below).
        /// <para>
        /// Why it exists: on Android and iOS a filter set with <see cref="SetNetworkEventFilter"/> (on Android also a manifest one) turns the built-in
        /// redaction off, so everything the filter does not redact is recorded as is. Call this first inside the filter to keep
        /// it. On the event the filter was handed (valid only inside the callback) it needs nothing else and works on any thread.
        /// </para>
        /// <para>
        /// An event the app built itself (<see cref="GetExchangeFactory"/>, or its own <see cref="INetworkEvent"/>) is sanitized
        /// through a native copy, whose redacted fields are copied back. On Android the SDK hands out such a copy only while it
        /// is launched with network capture on: otherwise nothing is redacted and the result is false, so check it. The iOS
        /// sanitizer needs no launch.
        /// </para>
        /// </summary>
        public static bool ApplyDefaultNetworkSanitizer(INetworkEvent networkEvent) =>
            Bridge.ApplyDefaultNetworkSanitizer(networkEvent);

        /// <summary>
        /// Android: marks an <c>android.webkit.WebView</c> secure, so its area is redacted in the captured video. Pass the WebView
        /// plugin's native handle. The call is made on the UI thread and returns when it is done (a request the UI thread does not reach within 3 s is dropped, logged, and returns false: call it again); false when the argument is null
        /// or not a WebView, or on a failure (logged), and in the Editor. A registration made before the SDK launches is
        /// buffered by the SDK; it does not survive <see cref="Stop"/>, so register again after a relaunch.
        /// <para>
        /// Only a native view the SDK sees is affected: nothing for a page drawn into a Unity texture (use
        /// <see cref="AddSecureRectangle"/>), and nothing while the Android Unity frame pusher is the capture source.
        /// </para>
        /// </summary>
        public static bool AddSecureWebView(AndroidJavaObject nativeWebView) =>
            Bridge.AddSecureWebView(nativeWebView);

        /// <summary>
        /// iOS: marks a <c>WKWebView*</c> secure. The SDK masks the view in the video and also protects secure areas inside the
        /// page. The pointer must be a live Objective-C object (false for another class of object, undefined for a stale or
        /// non-object pointer); the work runs on the main queue. Unlike Android, the SDK masks a view only while it is launched:
        /// a call made before the launch finished has no effect on the video, so call it after <see cref="IsLaunched"/> is true.
        /// Returns false for <see cref="IntPtr.Zero"/> and in the Editor.
        /// </summary>
        public static bool AddSecureWebView(IntPtr nativeWebView) =>
            Bridge.AddSecureWebView(nativeWebView);

        /// <summary>Takes a WebView passed to <see cref="AddSecureWebView(AndroidJavaObject)"/> off the secure list. Same rules and result.</summary>
        public static bool RemoveSecureWebView(AndroidJavaObject nativeWebView) =>
            Bridge.RemoveSecureWebView(nativeWebView);

        /// <summary>
        /// iOS: takes a <c>WKWebView*</c> off the secure list (<c>+removeSecureView:</c>, which also lifts a mask the app set itself
        /// with <c>addSecureView:</c> on the same view). The SDK's page-level protection added by the add call stays in place, harmlessly.
        /// </summary>
        public static bool RemoveSecureWebView(IntPtr nativeWebView) =>
            Bridge.RemoveSecureWebView(nativeWebView);

        /// <summary>
        /// Filter the captured logs: the Unity log the wrapper forwards, and logcat on Android (both need
        /// <c>CaptureLogs</c>). Lines written with <see cref="Log(string, LogLevel)"/> skip this filter (the native default); pass
        /// <c>requiresFiltering: true</c> to <see cref="Log(string, LogLevel, bool)"/> to run a line through it.
        /// </summary>
        public static void SetLogEventFilter(EventFilter<ILogEvent> filter) =>
            Bridge.SetLogEventFilter(filter);

        /// <summary>
        /// Filter breadcrumbs before they are recorded. The filter is called only while the launch option
        /// <c>CaptureBreadcrumbs</c> is true; both native SDKs default it to false, so with the default no
        /// breadcrumb (from <see cref="AddBreadcrumb"/> or the SDK) reaches it.
        /// </summary>
        public static void SetBreadcrumbFilter(EventFilter<IBreadcrumb> filter) =>
            Bridge.SetBreadcrumbFilter(filter);

        public static void SetReportHandler(IReportHandler handler) =>
            Bridge.SetReportHandler(handler);

        public static void SetLifecycleEventListener(ILifecycleEventListener listener)
        {
            _appLifecycleListener = listener;
            Bridge.SetLifecycleEventListener(listener);
        }

        /// <summary>Called from native wrapper / lifecycle proxy. Not for app use.</summary>
        internal static void HandleNativeLifecycle(string eventType, object data)
        {
            try { Bridge.NotifyLifecycle(eventType); }
            catch (Exception ex) { Debug.LogException(ex); }

            try { LifecycleEvent?.Invoke(eventType, data); }
            catch (Exception ex) { Debug.LogException(ex); }

            try { _appLifecycleListener?.OnEvent(eventType, data); }
            catch (Exception ex) { Debug.LogException(ex); }
        }
    }
}
