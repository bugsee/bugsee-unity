namespace Bugsee.Contracts.Options
{
    /// <summary>
    /// Keys of the per-call options taken by <c>Bugsee.LogException(exception, options)</c> and
    /// <c>Bugsee.Upload(summary, description, severity, labels, options)</c>, mirroring
    /// <c>com.bugsee.library.contracts.options.ReportOptions</c> (Android SDK 7.7.0) and the iOS SDK's
    /// <c>BugseeReportOption*</c> keys (7.2.0). The native SDKs ignore keys a call does not read.
    /// The native <c>domain</c> key is not listed: the wrapper sets the domain of a managed exception itself
    /// (<c>UnityManagedException</c>) and a caller's value is replaced, on both platforms.
    /// </summary>
    public static class ReportOptions
    {
        /// <summary>
        /// A <c>bool</c>; <c>false</c> leaves the captured video out of the report the call creates (default: the video is
        /// included). Read by <c>LogException</c> and <c>Upload</c> on both platforms; <c>LogUnhandledException</c> takes no
        /// options (a report handler can still set <see cref="Bugsee.Contracts.Reporting.IReport.VideoIncluded"/> on its report).
        /// Only a <c>bool</c> counts: a number (0 or 1) is not a boolean and is ignored, and both SDKs log it. Everything else in the report is kept; the report lists the video as
        /// absent, with the reason <c>excluded_by_app</c> (or a more specific one, such as <c>not_enabled</c>, when there was no
        /// video anyway). It is the report's initial <see cref="Bugsee.Contracts.Reporting.IReport.VideoIncluded"/>, which a
        /// report handler still sees and can change. Only this report's video is left out: frames already captured are not
        /// redacted, so a later report whose window overlaps them includes them unless it leaves its video out too. To keep
        /// content out of every report, use secure rectangles or blackout.
        /// </summary>
        public const string VideoIncluded = "videoIncluded";

        /// <summary>
        /// An integer: the number of top stack frames the SDK skips. Read by <c>LogException</c> on iOS; Android ignores it
        /// (the wrapper's managed exception carries no Java stack to skip).
        /// </summary>
        public const string SkipFrames = "skipFrames";
    }
}
