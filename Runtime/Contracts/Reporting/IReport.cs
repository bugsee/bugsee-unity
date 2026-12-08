using System.Collections.Generic;
using Bugsee.Contracts.Options;

namespace Bugsee.Contracts.Reporting
{
    /// <summary>
    /// Subset of com.bugsee.library.contracts.reporting.Report that is useful from C#. <c>exportVideo</c> is not exposed.
    ///
    /// Screenshots (<see cref="ScreenshotDisplayIds"/>, <see cref="GetScreenshotPng"/>, <see cref="SetScreenshotPng"/>,
    /// <see cref="IsScreenshotChanged"/>) work on the report a report handler receives
    /// (<c>Bugsee.SetReportHandler</c>, both phases), on Android and iOS, on Unity's main thread, inside the handler's
    /// turn. They are not available on a report from <c>Bugsee.CreateReport</c> (a managed snapshot with no captured
    /// screenshot): the getters return nothing and a set is refused with a one-time warning. Tracked in bugsee-unity#224.
    ///
    /// PRIVACY: a screenshot is the app's screen as captured, and can show anything on it, including content you
    /// marked secure (secure rectangles are drawn over the capture, not guaranteed to be absent from a bitmap you
    /// replace or re-encode) and personal data. Treat the bytes as sensitive: do not log them, write them to shared
    /// storage or send them anywhere the report itself does not go. A screenshot you set replaces the captured one in
    /// the report and its upload; nothing is redacted for you. To omit the SDK's screenshot altogether use the
    /// CaptureScreenshot launch option; attachments cannot remove, replace or redact it.
    /// </summary>
    public interface IReport
    {
        string Id { get; }
        IssueType Type { get; }
        string Summary { get; set; }
        string Description { get; set; }
        string Email { get; set; }
        IssueSeverity? Severity { get; set; }

        IReadOnlyDictionary<string, object> Attributes { get; }
        object GetAttribute(string name);
        void SetAttribute(string name, object value);
        void RemoveAttribute(string name);
        void ClearAllAttributes();

        IReadOnlyList<string> Labels { get; }
        void AddLabel(string label);
        void ClearLabels();
        void SetLabels(IEnumerable<string> labels);

        /// <summary>Whether the captured video goes into this report's upload; true by default (Android SDK 7.7.0, iOS SDK
        /// 7.2.0). Set it to false to leave the video out while keeping everything else the report holds (logs, network
        /// events, screenshots, attachments); the uploaded report then lists the video as absent, with the reason
        /// <c>excluded_by_app</c> (or a more specific one when there was no video anyway). It can be set back to true until
        /// the report is submitted. A report from <c>Bugsee.LogException</c> or <c>Bugsee.Upload</c> called with
        /// <see cref="Bugsee.Contracts.Options.ReportOptions.VideoIncluded"/> = false starts out false here. Only this report's
        /// video is left out: frames already captured are not redacted, so a later report whose window overlaps them includes
        /// them unless it leaves its video out too. To keep content out of every report, use secure rectangles or blackout.</summary>
        bool VideoIncluded { get; set; }

        /// <summary>The report's attachments. Both native SDKs (Android 7.7.0, iOS 7.2.0) keep at most 5 attachments per
        /// report, of at most 3 MB (3 × 1024 × 1024 bytes) each, however they were added; an attachment past the fifth, over
        /// 3 MB or (iOS) empty is dropped, and the SDK logs a warning naming it. On Android a report handler's
        /// <see cref="AddAttachmentFile"/> and <see cref="AddAttachmentBytes"/> return null when the SDK refuses one; on iOS,
        /// and on a report from <c>Bugsee.CreateReport</c> on both platforms, the attachments are handed to the SDK when the
        /// handler completes or the report is uploaded, and the SDK applies the limits then (nothing tells the caller).</summary>
        IReadOnlyList<IAttachment> Attachments { get; }
        IAttachment AddAttachmentFile(string path, string name, string mimeType);
        IAttachment AddAttachmentBytes(byte[] data, string name, string mimeType);
        void ClearAttachments();

        /// <summary>The displays that hold a screenshot, ascending (usually just 0). Empty when there is none, the report
        /// is not a report handler's, or the handler's turn is over.</summary>
        IReadOnlyList<int> ScreenshotDisplayIds { get; }

        /// <summary>The display's screenshot as PNG bytes. Null means one of two things, told apart with
        /// <see cref="ScreenshotDisplayIds"/>: the display is not listed (it has none, the report is not a report
        /// handler's, or the handler's turn is over), or it IS listed and holds a screenshot that could not be read
        /// (too large, over <c>ReportScreenshotPolicy.MaxPngBytes</c> (32 MiB) as PNG, or the platform could not encode
        /// it; a warning says which). In the second case do not assume there is nothing to redact: replace or remove
        /// it with <see cref="SetScreenshotPng"/>. Blocks the calling thread (Unity's main thread) while the SDK produces
        /// it. The returned array is a copy you own; see the privacy note on <see cref="IReport"/>.</summary>
        byte[] GetScreenshotPng(int displayId);

        /// <summary>Replaces the display's screenshot with <paramref name="png"/>, or removes it when null. Returns true
        /// when the report took the change; false (with a warning, never silently) when the data is not a PNG, is over
        /// 32 MiB, cannot be decoded by the platform, or the report cannot hold screenshots. Replacing or removing an
        /// existing screenshot sets <see cref="IsScreenshotChanged"/>. The pixels you pass reach the backend with the report.</summary>
        bool SetScreenshotPng(int displayId, byte[] png);

        /// <summary>True once a screenshot the report holds was replaced or removed (by this handler or an earlier edit).
        /// Adding one to a display that held none does not count (both platforms).</summary>
        bool IsScreenshotChanged { get; }
    }
}
