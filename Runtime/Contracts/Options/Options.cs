namespace Bugsee.Contracts.Options
{
    /// <summary>
    /// Launch/option keys mirroring <c>com.bugsee.library.contracts.options.Options</c>.
    /// </summary>
    public static class Options
    {
        public const string Duration = "com.bugsee.option.config.duration";
        public const string WifiOnlyUpload = "com.bugsee.option.config.wifi-only-upload";
        /// <summary>Both platforms: int megabytes of disk the pending reports may use. Default 150 on both platforms (iOS 7.0.0 and later enforces it; 7.0.0-beta7 defaulted to 50 and did not); a value below 10 is raised to 10.</summary>
        public const string MaxDataSize = "com.bugsee.option.config.max-data-size";
        /// <summary>Both platforms: int milliseconds the notification relay waits before draining its queue, default 0.</summary>
        public const string NotifyFlushDelay = "com.bugsee.option.config.notify-flush-delay";
        /// <summary>Both platforms (iOS 7.0.0 and later): int, maximum number of reports waiting to be sent, default 30; the SDK raises a value below 1 to 1.</summary>
        public const string MaxPendingReports = "com.bugsee.option.config.max-pending-reports";
        /// <summary>Both platforms (iOS 7.0.0 and later): int days a report may wait to be sent, default 30; 0 or negative disables aging.</summary>
        public const string MaxPendingReportAge = "com.bugsee.option.config.max-pending-report-age";
        /// <summary>Android only: bool, default false.</summary>
        public const string DetectAndReportExitLowMemoryBackgroundAsError = "com.bugsee.option.detect.exit.bg_low_memory_as_error";
        /// <summary>Android only: bool, default true (needs the NDK extension, which registers the key).</summary>
        public const string DetectAndReportCrashNdk = "com.bugsee.option.detect.crash-ndk";
        /// <summary>Android only: bool, default false (needs the NDK extension, which registers the key).</summary>
        public const string CrashNdkIncludeTombstoneLogs = "com.bugsee.option.crash-ndk.tombstone-logs";
        /// <summary>Android only: bool, default true; only has effect with <see cref="DetectAndReportHang"/>.</summary>
        public const string DetectAndReportHangSampling = "com.bugsee.option.detect.hang.sampling";
        /// <summary>Android only: bool, default true; only has effect with <see cref="DetectAndReportExitNotResponding"/>.</summary>
        public const string DetectAndReportAnrSampling = "com.bugsee.option.detect.anr.sampling";
        public const string ReportProcessingInProcess = "com.bugsee.option.config.report-processing-in-process";
        public const string ReportHandlerCallbackTimeout = "com.bugsee.option.config.report-handler-callback-timeout";
        public const string DetectAndReportExit = "com.bugsee.option.detect.exit";
        public const string DetectAndReportExitLowMemory = "com.bugsee.option.detect.exit.low_memory";
        public const string DetectAndReportExitNotResponding = "com.bugsee.option.detect.exit.not_responding";
        public const string DetectAndReportExitNotRespondingAsCrash = "com.bugsee.option.detect.exit.not_responding.as_crash";
        public const string DetectAndReportExitExcessiveResourceUsage = "com.bugsee.option.detect.exit.excessive_resource_usage";
        public const string DetectAndReportExitDependencyDied = "com.bugsee.option.detect.exit.dependency_died";
        public const string DetectAndReportExitUserRequested = "com.bugsee.option.detect.exit.user_requested";
        public const string DetectAndReportExitUserWasStopped = "com.bugsee.option.detect.exit.user_was_stopped";
        public const string DetectAndReportExitPermissionChanged = "com.bugsee.option.detect.exit.permission_changed";
        public const string DetectAndReportExitPackageUpdated = "com.bugsee.option.detect.exit.package_updated";
        public const string DetectAndReportExitPackageStateChanged = "com.bugsee.option.detect.exit.package_state_changed";
        public const string DetectAndReportExitOther = "com.bugsee.option.detect.exit.other";
        public const string DetectAndReportExitUnknown = "com.bugsee.option.detect.exit.unknown";
        /// <summary>Android only (SDK 7.7.0 and later): bool, default true. Reports a kill by the Android 17 Memory Limiter as
        /// an <c>AppExit::MemoryLimit</c> exit; false turns that off. Needs <see cref="DetectAndReportExit"/>.</summary>
        public const string DetectAndReportExitMemoryLimit = "com.bugsee.option.detect.exit.memory_limit";
        public const string DetectAndReportHang = "com.bugsee.option.detect.hang";
        public const string DetectAndReportHangFairLevel = "com.bugsee.option.detect.hang.level.fair";
        public const string DetectAndReportHangMediumLevel = "com.bugsee.option.detect.hang.level.medium";
        public const string DetectAndReportHangSevereLevel = "com.bugsee.option.detect.hang.level.severe";
        public const string DetectAndReportCrash = "com.bugsee.option.detect.crash";
        public const string DetectAndReportMainThreadMisuse = "com.bugsee.option.detect.main_thread_misuse";
        public const string DetectAndReportEarlyCrash = "com.bugsee.option.detect.early-crash";
        public const string DetectAndReportHttpErrors = "com.bugsee.option.detect.http-errors";
        public const string DetectAndReportAnomaly = "com.bugsee.option.detect.anomaly";
        public const string DetectFrustration = "com.bugsee.option.detect.frustration";
        public const string CaptureLogs = "com.bugsee.option.capture.logs";
        public const string CaptureLogsLevel = "com.bugsee.option.capture.logs.level";
        /// <summary>Android only. Deprecated by the Android SDK in 7.7.0, where it does nothing (the key is still accepted).</summary>
        [System.Obsolete("Deprecated by the Android SDK in 7.7.0: the option does nothing. Remove it.")]
        public const string CaptureLogsUseAllSources = "com.bugsee.option.capture.logs.allsources";
        public const string CaptureScreenshot = "com.bugsee.option.capture.screenshot";
        public const string CaptureScreenshotScale = "com.bugsee.option.capture.screenshot.scale";
        public const string CaptureNetwork = "com.bugsee.option.capture.network";
        public const string CaptureNetworkBodySizeLimit = "com.bugsee.option.capture.network.body-size-limit";
        public const string CaptureNetworkBodyWithoutType = "com.bugsee.option.capture.network.body-without-type";
        public const string CaptureNetworkUseDefaultSanitizer = "com.bugsee.option.capture.network.default-sanitizer";
        public const string CaptureNetworkOnLaunch = "com.bugsee.option.capture.network.on-launch";
        public const string CaptureViewHierarchy = "com.bugsee.option.capture.view-hierarchy";
        public const string CaptureRespectFlagSecure = "com.bugsee.option.capture.respect-flag-secure";
        public const string CaptureBreadcrumbs = "com.bugsee.option.capture.breadcrumbs";
        public const string CaptureBreadcrumbsExtras = "com.bugsee.option.capture.breadcrumbs.extras";
        /// <summary>iOS only: a <see cref="CrashHandlerType"/>, sent as its int value.</summary>
        public const string CaptureCrashHandlerType = "com.bugsee.option.capture.crash-handler-type";
        /// <summary>A <see cref="CrashSignals"/> bit set, sent as its int value, to both platforms (Android: the <c>bugsee-android-ndk</c> extension reads it).</summary>
        public const string CaptureCrashSignals = "com.bugsee.option.capture.crash-signals";
        /// <summary>iOS only: bool.</summary>
        public const string CaptureOnDeviceSymbolication = "com.bugsee.option.capture.on-device-symbolication";
        /// <summary>iOS only: bool.</summary>
        public const string DetectCrashSwiftAsyncStackTraces = "com.bugsee.option.detect.crash.swift_async_stacktraces";
        /// <summary>iOS only: bool.</summary>
        public const string DetectCrashFillEmptyExceptionStacks = "com.bugsee.option.detect.crash.fill_empty_exception_stacks";
        /// <summary>iOS only: bool.</summary>
        public const string CaptureWebSocket = "com.bugsee.option.capture.websocket";
        /// <summary>iOS only: bool.</summary>
        public const string CaptureAVPlayer = "com.bugsee.option.capture.avplayer";
        /// <summary>iOS only: bool.</summary>
        public const string CaptureSampleBufferDisplayLayer = "com.bugsee.option.capture.sample-buffer-display-layer";
        /// <summary>iOS only: bool.</summary>
        public const string CaptureCameraPreview = "com.bugsee.option.capture.camera-preview";
        /// <summary>iOS only: bool.</summary>
        public const string CaptureBluetoothStatus = "com.bugsee.option.capture.bluetooth-status";
        /// <summary>iOS only: bool.</summary>
        public const string CaptureDiskSpace = "com.bugsee.option.capture.disk-space";
        /// <summary>iOS only: bool.</summary>
        public const string CaptureDeviceNetworkNames = "com.bugsee.option.capture.device-network-names";
        /// <summary>iOS only: bool.</summary>
        public const string CaptureVideoPrivacyBlur = "com.bugsee.option.capture.video.privacy-blur";
        /// <summary>iOS only: int frames per second, clamped by the SDK to 0..30 (0 = derived from the frame rate).</summary>
        public const string CaptureVideoMinFrameRate = "com.bugsee.option.capture.video.min-frame-rate";
        /// <summary>iOS only: int frames per second, clamped by the SDK to 0..30 (0 = derived from the frame rate).</summary>
        public const string CaptureVideoMaxFrameRate = "com.bugsee.option.capture.video.max-frame-rate";
        /// <summary>iOS only: a <see cref="DataEncryptionMode"/>, sent as its int value.</summary>
        public const string DataEncryption = "com.bugsee.option.config.data-encryption";
        /// <summary>iOS only: string.</summary>
        public const string BuildTarget = "com.bugsee.option.config.build-target";
        /// <summary>iOS only: string.</summary>
        public const string BuildType = "com.bugsee.option.config.build-type";
        /// <summary>iOS only: a <see cref="Bugsee.Contracts.Options.ReportingUIStyle"/>, sent as its int value.</summary>
        public const string ReportingUIStyle = "com.bugsee.option.reporting.ui.style";
        public const string AdvancedWebViewCapture = "com.bugsee.option.capture.webview.advanced";
        public const string WebViewDomainAllowlist = "com.bugsee.option.capture.webview.domain-allowlist";
        public const string WebViewReportTrigger = "com.bugsee.option.capture.webview.report-trigger";
        public const string CaptureVideo = "com.bugsee.option.capture.video";
        public const string CaptureVideoMode = "com.bugsee.option.capture.video.mode";
        public const string CaptureVideoQuality = "com.bugsee.option.capture.video.quality";
        public const string CaptureVideoFrameRate = "com.bugsee.option.capture.video.frame-rate";
        public const string CaptureVideoAdaptive = "com.bugsee.option.capture.video.adaptive";
        public const string CaptureVideoScale = "com.bugsee.option.capture.video.scale";
        public const string CaptureVideoSecureScrolling = "com.bugsee.option.capture.video.secure-scrolling";
        public const string CaptureVideoUsingCustomMuxer = "com.bugsee.option.capture.video.custom-muxer";
        public const string CaptureVideoFullscreenRememberUserDecision = "com.bugsee.option.capture.video.fullscreen-remember-decision";
        public const string CaptureVideoFullscreenKeepRunning = "com.bugsee.option.capture.video.fullscreen-keep-running";
        public const string ReportingTriggerByShake = "com.bugsee.option.reporting.triggers.shake";
        public const string ReportingTriggerByScreenshot = "com.bugsee.option.reporting.triggers.screenshot";
        public const string ReportingTriggerByNotification = "com.bugsee.option.reporting.triggers.notification-bar";
        public const string ReportingTriggerByBroadcast = "com.bugsee.option.reporting.triggers.broadcast";
        public const string ReportingDefaultCrashPriority = "com.bugsee.option.reporting.defaults.crash-priority";
        public const string ReportingDefaultErrorPriority = "com.bugsee.option.reporting.defaults.error-priority";
        public const string ReportingDefaultBugPriority = "com.bugsee.option.reporting.defaults.bug-priority";
        public const string ReportingUISummaryRequired = "com.bugsee.option.reporting.ui.summary-required";
        public const string ReportingUIDescriptionRequired = "com.bugsee.option.reporting.ui.description-required";
        public const string ReportingUIEmailRequired = "com.bugsee.option.reporting.ui.email-required";
        public const string ReportingUILabelsEnabled = "com.bugsee.option.reporting.ui.labels-enabled";
        public const string ReportingUILabelsRequired = "com.bugsee.option.reporting.ui.labels-required";
        public const string ReportingUIPrioritySelectorEnabled = "com.bugsee.option.reporting.ui.priority-selector-enabled";
        public const string PerformanceMonitoring = "com.bugsee.option.performance.enabled";
        public const string PerformanceSampleRate = "com.bugsee.option.performance.sample-rate";
        public const string PerformanceAdaptiveSampling = "com.bugsee.option.performance.adaptive-sampling";
        public const string PerformanceUploadMode = "com.bugsee.option.performance.upload-mode";

        /// <summary>
        /// Unity-only: capture managed exceptions via ExceptionPipeline.
        /// Separate from <see cref="DetectAndReportCrash"/> (native process death).
        /// Default when omitted: enabled.
        /// </summary>
        public const string CaptureManagedExceptions = "com.bugsee.option.unity.capture-managed-exceptions";

        /// <summary>
        /// Unity-only: treat Unity-routed <c>LogType.Exception</c> as fatal
        /// (LogUnhandledException). Default when omitted: false (non-fatal).
        /// </summary>
        public const string TreatUnityLogExceptionsAsFatal =
            "com.bugsee.option.unity.treat-log-exceptions-as-fatal";

        /// <summary>
        /// Unity-only: report <c>TaskScheduler.UnobservedTaskException</c> as a handled error. Raised only after
        /// the faulted Task is garbage-collected, so it can be late and noisy for fire-and-forget tasks. Needs
        /// <see cref="CaptureManagedExceptions"/>. Default when omitted: enabled.
        /// </summary>
        public const string CaptureUnobservedTaskExceptions =
            "com.bugsee.option.unity.capture-unobserved-task-exceptions";

        /// <summary>
        /// Unity-only: how much of the Unity scene the managed view hierarchy sends, a <see cref="SceneGraphCapture"/> stored by its
        /// constant name (<c>"None"</c>, <c>"Structure"</c>, <c>"StructureWithNames"</c>, <c>"Scene"</c>, <c>"SceneWithNames"</c>).
        /// Default when omitted: <c>Scene</c> (the tree with component type names and 2D bounds plus the <c>scene</c> block of cameras
        /// and 3D boxes, without object names; the <c>WithNames</c> values add them). The native <see cref="CaptureViewHierarchy"/> still gates
        /// the whole capture.
        /// </summary>
        public const string CaptureSceneGraph = "com.bugsee.option.unity.capture-scene-graph";
    }
}
