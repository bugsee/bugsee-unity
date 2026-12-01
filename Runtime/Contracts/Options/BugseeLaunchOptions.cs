using System;
using System.Collections.Generic;

namespace Bugsee.Contracts.Options
{
    /// <summary>
    /// Base launch options: write-only properties over an internal map.
    /// Unset keys are omitted so the native SDK applies its defaults.
    /// Prefer <see cref="AndroidLaunchOptions"/> or <see cref="IOSLaunchOptions"/>;
    /// do not construct this type directly from app code.
    /// </summary>
    /// <remarks>
    /// Property names follow Android 7.0 contracts for now. Revisit unification
    /// when the Bugsee iOS SDK reaches RC or stable.
    /// </remarks>
    public abstract class BugseeLaunchOptions
    {
        readonly Dictionary<string, object> _map = new Dictionary<string, object>();

        protected BugseeLaunchOptions() { }

        /// <summary>Sets or replaces an arbitrary option key (escape hatch).</summary>
        public void SetCustomOption(string key, object value)
        {
            if (string.IsNullOrEmpty(key))
                throw new ArgumentException("key is required", nameof(key));
            Set(key, value);
        }

        /// <summary>Removes all previously set options from this instance.</summary>
        public void Clear() => _map.Clear();

        /// <summary>Snapshot of set keys only (for the native bridge).</summary>
        public Dictionary<string, object> ToDictionary() =>
            new Dictionary<string, object>(_map);

        /// <summary>
        /// Enables <c>Bugsee.Launch(token, launchOptions)</c> via conversion to
        /// <see cref="Dictionary{TKey,TValue}"/> (avoids null-literal overload ambiguity).
        /// </summary>
        public static implicit operator Dictionary<string, object>(BugseeLaunchOptions options) =>
            options == null ? null : new Dictionary<string, object>(options._map);

        protected void Set(string key, object value)
        {
            if (value == null) _map.Remove(key);
            else _map[key] = value;
        }

        // --- Config ---

        public int Duration
        {
            set => Set(Options.Duration, value);
        }

        public bool WifiOnlyUpload
        {
            set => Set(Options.WifiOnlyUpload, value);
        }

        /// <summary>
        /// Megabytes of disk the reports waiting to be sent may occupy.
        /// Default when omitted: 150 on both platforms (iOS 7.0.0 and later; iOS 7.0.0-beta7 defaulted to 50 and did not
        /// enforce it). A value below 10 is raised to 10, and when exceeded pending reports are deleted (errors first, then
        /// bug reports, then crashes, oldest first, never the newest crash; Android also keeps a report being sent).
        /// </summary>
        public int MaxDataSize
        {
            set => Set(Options.MaxDataSize, value);
        }

        /// <summary>
        /// Maximum number of reports waiting to be sent. Default when omitted: 30 on both platforms; the SDK raises a value below 1 to 1.
        /// Over the limit, whole pending reports are deleted (errors first, then bug reports, then crashes, oldest first;
        /// the newest crash is kept, and on Android also a report being exported or uploaded). iOS enforces it from SDK 7.0.0. Lower values lose reports sooner.
        /// </summary>
        public int MaxPendingReports
        {
            set => Set(Options.MaxPendingReports, value);
        }

        /// <summary>
        /// Maximum age in days of a report waiting to be sent; older ones are deleted whatever their type.
        /// Default when omitted: 30 on both platforms. 0 or a negative value disables aging (reports then wait until sent or evicted by
        /// <see cref="MaxDataSize"/> or <see cref="MaxPendingReports"/>).
        /// </summary>
        public int MaxPendingReportAge
        {
            set => Set(Options.MaxPendingReportAge, value);
        }

        /// <summary>
        /// Milliseconds the notification relay waits before draining its queue, so nearby notifications upload together.
        /// Default when omitted: 0 (post as soon as the item is on disk).
        /// </summary>
        public int NotifyFlushDelay
        {
            set => Set(Options.NotifyFlushDelay, value);
        }

        /// <summary>Android only: the iOS launch drops this key (the iOS SDK has no such option).</summary>
        public int ReportHandlerCallbackTimeout
        {
            set => Set(Options.ReportHandlerCallbackTimeout, value);
        }

        // --- Detect ---

        public bool DetectAndReportHang
        {
            set => Set(Options.DetectAndReportHang, value);
        }

        public int DetectAndReportHangFairLevel
        {
            set => Set(Options.DetectAndReportHangFairLevel, value);
        }

        public int DetectAndReportHangMediumLevel
        {
            set => Set(Options.DetectAndReportHangMediumLevel, value);
        }

        public int DetectAndReportHangSevereLevel
        {
            set => Set(Options.DetectAndReportHangSevereLevel, value);
        }

        public bool DetectAndReportCrash
        {
            set => Set(Options.DetectAndReportCrash, value);
        }

        /// <summary>
        /// The fatal signals the native crash reporter intercepts, on both platforms. Default when omitted:
        /// <c>CrashSignals.Default</c> (every signal; the iOS SDK drops <c>Segv</c>/<c>Bus</c> only for its Xamarin/.NET
        /// wrappers, not for Unity, and the Android SDK never drops any). Keep <c>Segv</c> and <c>Bus</c>: Unity's IL2CPP raises
        /// <c>NullReferenceException</c> with explicit null checks, not from a signal, so managed null references never reach the
        /// crash reporter, while a real fault would go unreported without them. On Android the key belongs to the
        /// <c>bugsee-android-ndk</c> extension and is ignored without it. See <see cref="CrashSignals"/> for the per-platform
        /// differences in how a value is read. Android used to drop this key: a mask meant only for iOS (for example
        /// <c>CrashSignals.None</c>) now also applies there, so leave it out of the Android options to keep every signal.
        /// </summary>
        public CrashSignals CrashSignals
        {
            set => Set(Options.CaptureCrashSignals, (int)value);
        }

        /// <summary>
        /// Unity managed auto-capture (ExceptionPipeline). Independent of
        /// <see cref="DetectAndReportCrash"/>. Omit for default (enabled).
        /// </summary>
        public bool CaptureManagedExceptions
        {
            set => Set(Options.CaptureManagedExceptions, value);
        }

        /// <summary>
        /// Reports <c>TaskScheduler.UnobservedTaskException</c> as a handled error (needs
        /// <see cref="CaptureManagedExceptions"/>). Omit for default (enabled). Set false to silence faulted
        /// fire-and-forget tasks: the event only fires once the Task is garbage-collected, so its timing is not
        /// predictable.
        /// </summary>
        public bool CaptureUnobservedTaskExceptions
        {
            set => Set(Options.CaptureUnobservedTaskExceptions, value);
        }

        /// <summary>
        /// When true, Unity-routed <c>LogType.Exception</c> is reported as unhandled.
        /// </summary>
        public bool TreatUnityLogExceptionsAsFatal
        {
            set => Set(Options.TreatUnityLogExceptionsAsFatal, value);
        }

        /// <summary>
        /// Unity only: how much of the Unity scene goes into the managed view hierarchy of a report. Omit for the default,
        /// <see cref="SceneGraphCapture.Scene"/>: the tree with component type names and 2D bounds plus the 3D scene (cameras and
        /// bounding boxes of the visible objects), without object names. <see cref="SceneGraphCapture.Structure"/> sends the tree with
        /// no positions of any kind, <see cref="SceneGraphCapture.None"/> sends no managed tree. Object and scene names are read and
        /// sent only by <see cref="SceneGraphCapture.SceneWithNames"/> and <see cref="SceneGraphCapture.StructureWithNames"/>: they are
        /// off by default to keep the capture cheap and steady (a name is a string allocation per object on the main thread).
        /// The native <c>CaptureViewHierarchy</c> option still gates all of it.
        /// With the default an AR app ships the pose of its camera and the boxes of the AR geometry it renders: set a
        /// <c>Structure</c> level or <c>None</c> to opt out.
        /// </summary>
        public SceneGraphCapture CaptureSceneGraph
        {
            set => Set(Options.CaptureSceneGraph, SceneGraphCaptureOption.ToWire(value));
        }

        public bool DetectAndReportEarlyCrash
        {
            set => Set(Options.DetectAndReportEarlyCrash, value);
        }

        public bool DetectAndReportHttpErrors
        {
            set => Set(Options.DetectAndReportHttpErrors, value);
        }

        public bool DetectAndReportAnomaly
        {
            set => Set(Options.DetectAndReportAnomaly, value);
        }

        public bool DetectFrustration
        {
            set => Set(Options.DetectFrustration, value);
        }

        // --- Capture: logs / screenshot / network / breadcrumbs / video (shared) ---

        public bool CaptureLogs
        {
            set => Set(Options.CaptureLogs, value);
        }

        public LogLevel CaptureLogsLevel
        {
            set => Set(Options.CaptureLogsLevel, (int)value);
        }

        public bool CaptureScreenshot
        {
            set => Set(Options.CaptureScreenshot, value);
        }

        public float CaptureScreenshotScale
        {
            set => Set(Options.CaptureScreenshotScale, value);
        }

        public bool CaptureNetwork
        {
            set => Set(Options.CaptureNetwork, value);
        }

        public int CaptureNetworkBodySizeLimit
        {
            set => Set(Options.CaptureNetworkBodySizeLimit, value);
        }

        public bool CaptureNetworkBodyWithoutType
        {
            set => Set(Options.CaptureNetworkBodyWithoutType, value);
        }

        public bool CaptureNetworkUseDefaultSanitizer
        {
            set => Set(Options.CaptureNetworkUseDefaultSanitizer, value);
        }

        public bool CaptureViewHierarchy
        {
            set => Set(Options.CaptureViewHierarchy, value);
        }

        /// <summary>
        /// Record breadcrumbs. Off by default on both native SDKs. While it is off,
        /// <see cref="Bugsee.AddBreadcrumb"/> records nothing and the breadcrumb filter
        /// (<see cref="Bugsee.SetBreadcrumbFilter"/>) is never called: set it to true to use either.
        /// </summary>
        public bool CaptureBreadcrumbs
        {
            set => Set(Options.CaptureBreadcrumbs, value);
        }

        public bool CaptureBreadcrumbsExtras
        {
            set => Set(Options.CaptureBreadcrumbsExtras, value);
        }

        public bool CaptureVideo
        {
            set => Set(Options.CaptureVideo, value);
        }

        public VideoQuality CaptureVideoQuality
        {
            set => Set(Options.CaptureVideoQuality, (int)value);
        }

        public FrameRate CaptureVideoFrameRate
        {
            set => Set(Options.CaptureVideoFrameRate, (int)value);
        }

        public float CaptureVideoScale
        {
            set => Set(Options.CaptureVideoScale, value);
        }

        // --- Reporting (shared) ---

        public bool ReportingTriggerByShake
        {
            set => Set(Options.ReportingTriggerByShake, value);
        }

        public bool ReportingTriggerByScreenshot
        {
            set => Set(Options.ReportingTriggerByScreenshot, value);
        }

        public IssueSeverity ReportingDefaultCrashPriority
        {
            set => Set(Options.ReportingDefaultCrashPriority, (int)value);
        }

        public IssueSeverity ReportingDefaultErrorPriority
        {
            set => Set(Options.ReportingDefaultErrorPriority, (int)value);
        }

        public IssueSeverity ReportingDefaultBugPriority
        {
            set => Set(Options.ReportingDefaultBugPriority, (int)value);
        }

        public bool ReportingUISummaryRequired
        {
            set => Set(Options.ReportingUISummaryRequired, value);
        }

        public bool ReportingUIDescriptionRequired
        {
            set => Set(Options.ReportingUIDescriptionRequired, value);
        }

        public bool ReportingUIEmailRequired
        {
            set => Set(Options.ReportingUIEmailRequired, value);
        }

        public bool ReportingUILabelsEnabled
        {
            set => Set(Options.ReportingUILabelsEnabled, value);
        }

        public bool ReportingUILabelsRequired
        {
            set => Set(Options.ReportingUILabelsRequired, value);
        }

        public bool ReportingUIPrioritySelectorEnabled
        {
            set => Set(Options.ReportingUIPrioritySelectorEnabled, value);
        }

        // --- Performance ---

        public bool PerformanceMonitoring
        {
            set => Set(Options.PerformanceMonitoring, value);
        }

        public float PerformanceSampleRate
        {
            set => Set(Options.PerformanceSampleRate, value);
        }

        public bool PerformanceAdaptiveSampling
        {
            set => Set(Options.PerformanceAdaptiveSampling, value);
        }

        /// <summary>Android only: the iOS launch drops this key (the iOS SDK has no such option).</summary>
        public string PerformanceUploadMode
        {
            set => Set(Options.PerformanceUploadMode, value);
        }
    }
}
