#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Text;
using Bugsee.Contracts.Options;
using Bugsee.Contracts.Reporting;
using Bugsee.WrapperPolicy;
using UnityEngine;

namespace Bugsee.Platform.Android
{
    /// <summary>Thin managed wrapper over a Java Report instance.</summary>
    sealed class AndroidReport : IReport
    {
        readonly AndroidJavaObject _report;
        readonly ReportEditGate _gate;

        /// <param name="gate">Once closed, every edit does nothing (a handler that outlived its turn); null: always editable.</param>
        public AndroidReport(AndroidJavaObject report, ReportEditGate gate = null)
        {
            _report = report;
            _gate = gate;
        }

        bool Closed => _gate != null && !_gate.IsOpen;

        public string Id => _report.Call<string>("getId");

        public IssueType Type
        {
            get
            {
                using (var t = _report.Call<AndroidJavaObject>("getType"))
                {
                    var wire = t?.Call<string>("toString");
                    return IssueTypeExtensions.FromWireValue(wire);
                }
            }
        }

        public string Summary
        {
            get => _report.Call<string>("getSummary");
            set { if (!Closed) _report.Call("setSummary", value); }
        }

        public string Description
        {
            get => _report.Call<string>("getDescription");
            set { if (!Closed) _report.Call("setDescription", value); }
        }

        public string Email
        {
            get => _report.Call<string>("getEmail");
            set { if (!Closed) _report.Call("setEmail", value); }
        }

        public IssueSeverity? Severity
        {
            get
            {
                using (var s = _report.Call<AndroidJavaObject>("getSeverity"))
                {
                    if (s == null)
                        return null;
                    var v = s.Call<int>("getValue");
                    return IssueSeverityWire.TryFromWire(v, out var severity) ? severity : (IssueSeverity?)null;
                }
            }
            set
            {
                if (!value.HasValue || Closed)
                    return;

                using (var clazz = new AndroidJavaClass("com.bugsee.library.contracts.options.IssueSeverity"))
                using (var sev = clazz.CallStatic<AndroidJavaObject>("fromIntValue", (int)value.Value))
                {
                    _report.Call("setSeverity", sev);
                }
            }
        }

        // Report.isVideoIncluded / setVideoIncluded (Android SDK 7.7.0).
        public bool VideoIncluded
        {
            get => _report.Call<bool>("isVideoIncluded");
            set { if (!Closed) _report.Call("setVideoIncluded", value); }
        }

        public IReadOnlyDictionary<string, object> Attributes
        {
            get
            {
                using (var map = _report.Call<AndroidJavaObject>("getAttributes"))
                    return AndroidJavaConverters.AttributesToDictionary(map);
            }
        }

        public object GetAttribute(string name)
        {
            using (var value = _report.Call<AndroidJavaObject>("getAttribute", name))
                return AndroidJavaConverters.UnboxAttribute(value);
        }

        public void SetAttribute(string name, object value)
        {
            if (Closed) return;
            using (var boxed = AndroidJavaConverters.Box(AttributeWire.ToBoxable(value)))
                _report.Call("setAttribute", name, boxed);
        }

        public void RemoveAttribute(string name) { if (!Closed) _report.Call("removeAttribute", name); }
        public void ClearAllAttributes() { if (!Closed) _report.Call("clearAllAttributes"); }

        public IReadOnlyList<string> Labels
        {
            get
            {
                var list = new List<string>();
                using (var javaList = _report.Call<AndroidJavaObject>("getLabels"))
                {
                    if (javaList == null) return list;
                    var size = javaList.Call<int>("size");
                    for (var i = 0; i < size; i++)
                        list.Add(javaList.Call<string>("get", i));
                }
                return list;
            }
        }

        public void AddLabel(string label) { if (!Closed) _report.Call("addLabel", label); }
        public void ClearLabels() { if (!Closed) _report.Call("clearLabels"); }

        public void SetLabels(IEnumerable<string> labels)
        {
            if (Closed) return;
            using (var javaList = new AndroidJavaObject("java.util.ArrayList"))
            {
                if (labels != null)
                {
                    foreach (var label in labels)
                        javaList.Call<bool>("add", label);
                }
                if (Closed) return; // the handler's turn can end while the caller's sequence is enumerated
                _report.Call("setLabels", javaList);
            }
        }

        public IReadOnlyList<IAttachment> Attachments
        {
            get
            {
                var list = new List<IAttachment>();
                using (var javaList = _report.Call<AndroidJavaObject>("getAttachments"))
                {
                    if (javaList == null) return list;
                    var size = javaList.Call<int>("size");
                    for (var i = 0; i < size; i++)
                    {
                        var att = javaList.Call<AndroidJavaObject>("get", i);
                        if (att != null) list.Add(new AndroidAttachment(att, _gate));
                    }
                }
                return list;
            }
        }

        // addAttachment returns null when the report refuses it (not live, attachment limit); keep that as null.
        public IAttachment AddAttachmentFile(string path, string name, string mimeType)
        {
            if (string.IsNullOrEmpty(path) || Closed)
                return null;

            var attachmentName = string.IsNullOrEmpty(name) ? "attachment" : name;
            using (var file = new AndroidJavaObject("java.io.File", path))
            {
                var att = _report.Call<AndroidJavaObject>("addAttachment", file, attachmentName, mimeType, false);
                return att == null ? null : new AndroidAttachment(att, _gate);
            }
        }

        public IAttachment AddAttachmentBytes(byte[] data, string name, string mimeType)
        {
            if (data == null || Closed)
                return null;

            var attachmentName = string.IsNullOrEmpty(name) ? "attachment" : name;
            var att = _report.Call<AndroidJavaObject>("addAttachment", data, attachmentName, mimeType);
            return att == null ? null : new AndroidAttachment(att, _gate);
        }

        public void ClearAttachments() { if (!Closed) _report.Call("clearAttachments"); }

        public IReadOnlyList<int> ScreenshotDisplayIds => AndroidReportScreenshots.DisplayIds(_report, _gate);
        public byte[] GetScreenshotPng(int displayId) => AndroidReportScreenshots.GetPng(_report, _gate, displayId);
        public bool SetScreenshotPng(int displayId, byte[] png) => AndroidReportScreenshots.SetPng(_report, _gate, displayId, png);
        public bool IsScreenshotChanged => AndroidReportScreenshots.IsChanged(_report, _gate);
    }

    sealed class AndroidAttachment : IAttachment
    {
        readonly AndroidJavaObject _attachment;
        readonly ReportEditGate _gate;

        public AndroidAttachment(AndroidJavaObject attachment, ReportEditGate gate = null)
        {
            _attachment = attachment;
            _gate = gate;
        }

        bool Closed => _gate != null && !_gate.IsOpen;

        // The Java setters are fluent (return Attachment); a void-typed JNI call would not resolve them.
        void Set(string method, string value)
        {
            if (Closed) return;
            using (_attachment.Call<AndroidJavaObject>(method, value))
            {
            }
        }

        public string Name
        {
            get => _attachment.Call<string>("getName");
            set => Set("setName", value);
        }

        public string Filename
        {
            get => _attachment.Call<string>("getFileName", (string)null);
            set => Set("setFileName", value);
        }

        public string MimeType
        {
            get => _attachment.Call<string>("getMimeType");
            set => Set("setMimeType", value);
        }

        // Empty data is valid: the stream is opened (which truncates the attachment) and closed without a write.
        public void SetData(byte[] data)
        {
            if (data == null || Closed) return;

            using (var stream = _attachment.Call<AndroidJavaObject>("openStream"))
            {
                if (stream == null)
                    throw new InvalidOperationException("Attachment.openStream() returned null.");

                try
                {
                    if (data.Length > 0)
                    {
                        var signed = AndroidJavaConverters.ToSBytes(data);
                        stream.Call("write", signed);
                    }
                    stream.Call("flush");
                }
                finally
                {
                    stream.Call("close");
                }
            }
        }

        public void SetData(string text)
        {
            if (text == null) return;
            SetData(Encoding.UTF8.GetBytes(text));
        }
    }

    /// <summary>Upload generation fence; Stop/Delete invalidate in-flight createReport callbacks.</summary>
    internal static class AndroidManagedReportUploadFence
    {
        static ulong _fence;

        public static ulong Current => _fence;

        public static void Invalidate()
        {
            checked { _fence++; }
        }

        public static bool IsActive(ulong captured) => captured == _fence;
    }

    /// <summary>Managed report snapshot; native Report is created at upload.</summary>
    sealed class AndroidManagedReport : IReport
    {
        readonly Dictionary<string, object> _attributes = new Dictionary<string, object>();
        readonly HashSet<string> _removedAttributes = new HashSet<string>();
        readonly List<string> _labels = new List<string>();
        readonly List<AndroidManagedAttachment> _attachments = new List<AndroidManagedAttachment>();
        bool _emailAssigned;
        bool _attributesOverlayDirty;
        bool _attributesClearAll;
        bool _labelsDirty;
        bool _attachmentsDirty;

        public string Id => "";

        public IssueType Type => IssueType.Bug;

        public string Summary { get; set; }
        public string Description { get; set; }

        public string Email
        {
            get => _email;
            set
            {
                _email = value;
                _emailAssigned = true;
            }
        }

        string _email;

        public IssueSeverity? Severity { get; set; }

        // Applied only when set: an untouched snapshot leaves the native report's own value (true) alone.
        bool _videoIncluded = true;
        bool _videoIncludedAssigned;

        public bool VideoIncluded
        {
            get => _videoIncluded;
            set
            {
                _videoIncluded = value;
                _videoIncludedAssigned = true;
            }
        }

        public IReadOnlyDictionary<string, object> Attributes => _attributes;

        public object GetAttribute(string name)
        {
            if (name == null) return null;
            return _attributes.TryGetValue(name, out var v) ? v : null;
        }

        public void SetAttribute(string name, object value)
        {
            if (string.IsNullOrEmpty(name)) return;
            _attributes[name] = value;
            _removedAttributes.Remove(name);
            _attributesOverlayDirty = true;
        }

        public void RemoveAttribute(string name)
        {
            if (name == null) return;
            _attributes.Remove(name);
            _removedAttributes.Add(name);
            _attributesOverlayDirty = true;
        }

        public void ClearAllAttributes()
        {
            _attributes.Clear();
            _removedAttributes.Clear();
            _attributesClearAll = true;
            _attributesOverlayDirty = false;
        }

        public IReadOnlyList<string> Labels => _labels;

        public void AddLabel(string label)
        {
            if (!string.IsNullOrEmpty(label))
            {
                _labels.Add(label);
                _labelsDirty = true;
            }
        }

        public void ClearLabels()
        {
            _labels.Clear();
            _labelsDirty = true;
        }

        public void SetLabels(IEnumerable<string> labels)
        {
            _labels.Clear();
            _labelsDirty = true;
            if (labels == null) return;
            foreach (var label in labels)
            {
                if (!string.IsNullOrEmpty(label)) _labels.Add(label);
            }
        }

        public IReadOnlyList<IAttachment> Attachments => _attachments;

        public IAttachment AddAttachmentFile(string path, string name, string mimeType)
        {
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
                return null;
            var snapshotPath = SnapshotAttachmentFile(path);
            if (snapshotPath == null)
                return null;

            var att = new AndroidManagedAttachment(string.IsNullOrEmpty(name) ? "attachment" : name, MarkAttachmentsDirty);
            var baseName = System.IO.Path.GetFileName(path);
            att.Filename = string.IsNullOrEmpty(baseName) ? att.Name : baseName;
            att.MimeType = string.IsNullOrEmpty(mimeType) ? null : mimeType;
            att.SetSnapshotPath(snapshotPath);
            _attachments.Add(att);
            _attachmentsDirty = true;
            return att;
        }

        static string SnapshotAttachmentFile(string sourcePath) => AttachmentSnapshot.TryCopy(sourcePath);

        internal void ReleaseSnapshotFiles()
        {
            for (var i = 0; i < _attachments.Count; i++)
                _attachments[i].DeleteSnapshotIfOwned();
        }

        public IAttachment AddAttachmentBytes(byte[] data, string name, string mimeType)
        {
            if (data == null)
                return null;
            var att = new AndroidManagedAttachment(string.IsNullOrEmpty(name) ? "attachment" : name, MarkAttachmentsDirty);
            att.MimeType = string.IsNullOrEmpty(mimeType) ? null : mimeType;
            att.SetData(data);
            _attachments.Add(att);
            _attachmentsDirty = true;
            return att;
        }

        public void ClearAttachments()
        {
            ReleaseSnapshotFiles();
            _attachments.Clear();
            _attachmentsDirty = true;
        }

        void MarkAttachmentsDirty() => _attachmentsDirty = true;

        // A managed snapshot has no native report: nothing is captured and a set would never reach the upload.
        public IReadOnlyList<int> ScreenshotDisplayIds => new int[0];
        public byte[] GetScreenshotPng(int displayId) => null;

        public bool SetScreenshotPng(int displayId, byte[] png)
        {
            AndroidReportScreenshots.SnapshotNotice();
            return false;
        }

        public bool IsScreenshotChanged => false;

        internal void ApplyTo(AndroidJavaObject javaReport)
        {
            if (javaReport == null)
                return;

            var report = new AndroidReport(javaReport);
            if (Summary != null)
                report.Summary = Summary;
            if (Description != null)
                report.Description = Description;
            if (_emailAssigned)
                report.Email = Email;
            if (Severity.HasValue)
                report.Severity = Severity;
            if (_videoIncludedAssigned)
                report.VideoIncluded = _videoIncluded;

            if (_attributesClearAll)
            {
                report.ClearAllAttributes();
                foreach (var kv in _attributes)
                {
                    if (kv.Key == null) continue;
                    report.SetAttribute(kv.Key, kv.Value);
                }
            }
            else if (_attributesOverlayDirty)
            {
                foreach (var name in _removedAttributes)
                    report.RemoveAttribute(name);
                foreach (var kv in _attributes)
                {
                    if (kv.Key == null) continue;
                    report.SetAttribute(kv.Key, kv.Value);
                }
            }

            if (_labelsDirty)
            {
                report.ClearLabels();
                report.SetLabels(_labels);
            }

            if (_attachmentsDirty)
            {
                report.ClearAttachments();
                for (var i = 0; i < _attachments.Count; i++)
                    _attachments[i].ApplyTo(report);
            }
        }
    }

    sealed class AndroidManagedAttachment : IAttachment
    {
        readonly Action _markDirty;
        byte[] _bytes;
        string _text;
        string _path;
        bool _ownsSnapshotFile;

        public AndroidManagedAttachment(string name, Action markDirty)
        {
            _markDirty = markDirty;
            Name = name;
            Filename = name;
        }

        public string Name { get; set; }
        public string Filename { get; set; }
        public string MimeType { get; set; }

        public void SetData(byte[] data)
        {
            _bytes = data;
            _text = null;
            _path = null;
            _markDirty?.Invoke();
        }

        public void SetData(string text)
        {
            _text = text ?? "";
            _bytes = null;
            _path = null;
            _markDirty?.Invoke();
        }

        public void SetFilePath(string path)
        {
            DeleteSnapshotIfOwned();
            _path = path;
            _bytes = null;
            _text = null;
            _ownsSnapshotFile = false;
            _markDirty?.Invoke();
        }

        internal void SetSnapshotPath(string snapshotPath)
        {
            DeleteSnapshotIfOwned();
            _path = snapshotPath;
            _bytes = null;
            _text = null;
            _ownsSnapshotFile = true;
            _markDirty?.Invoke();
        }

        internal void DeleteSnapshotIfOwned()
        {
            if (!_ownsSnapshotFile || string.IsNullOrEmpty(_path))
                return;
            try
            {
                if (System.IO.File.Exists(_path))
                    System.IO.File.Delete(_path);
            }
            catch (System.IO.IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            _ownsSnapshotFile = false;
        }

        internal void ApplyTo(AndroidReport report)
        {
            IAttachment attachment = null;
            if (!string.IsNullOrEmpty(_path))
                attachment = report.AddAttachmentFile(_path, Name ?? "attachment", MimeType);
            else
            {
                byte[] payload = _bytes;
                if (payload == null && _text != null)
                    payload = Encoding.UTF8.GetBytes(_text);
                if (payload != null)
                    attachment = report.AddAttachmentBytes(payload, Name ?? "attachment", MimeType);
            }

            if (attachment == null)
                return;
            attachment.Filename = Filename;
            if (MimeType != null)
                attachment.MimeType = MimeType;
        }
    }
}
#endif
