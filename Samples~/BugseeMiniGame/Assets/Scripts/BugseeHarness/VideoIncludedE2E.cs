using System;
using System.Collections;
using System.Collections.Generic;
using Bugsee.Contracts.Options;
using Bugsee.Contracts.Reporting;
using UnityEngine;

namespace Bugsee.Sample
{
    /// <summary>
    /// Scenario "novideo" (Android SDK 7.7.0, iOS SDK 7.2.0): one report each way of leaving the video out, and a control.
    /// A report handler logs what each report carries in <c>IReport.VideoIncluded</c> and checks it:
    /// <list type="bullet">
    /// <item><c>novideo-upload-&lt;id&gt;</c>: <c>Bugsee.Upload(..., options)</c> with <c>ReportOptions.VideoIncluded = false</c>;
    /// the handler must see false.</item>
    /// <item>a handled exception (<c>novideo exception &lt;id&gt;</c>) with the same option; the handler must see false.</item>
    /// <item><c>novideo-handler-&lt;id&gt;</c>: a plain upload; the handler sees true, sets false and must read false back.</item>
    /// <item><c>novideo-create-&lt;id&gt;</c>: <c>CreateReport</c> with <c>VideoIncluded = false</c>, then <c>Upload(report)</c>.</item>
    /// <item><c>novideo-control-&lt;id&gt;</c>: a plain upload, left alone; the handler must see true.</item>
    /// </list>
    /// The backend check (not done here): the first four reports have no video, the control has one.
    /// Logs <c>[Sample] novideo PASS|FAIL name :: detail</c> and a final <c>novideo e2e done failures=N</c>.
    /// </summary>
    static class VideoIncludedE2E
    {
        static int _failures;
        static readonly Dictionary<string, bool> Seen = new Dictionary<string, bool>();

        public static IEnumerator Run(string marker)
        {
            _failures = 0;
            Seen.Clear();
            Debug.Log("[Sample] novideo e2e start launched=" + Bugsee.IsLaunched);
            var waited = 0f;
            while (!Bugsee.IsLaunched && waited < 60f)
            {
                waited += 0.5f;
                yield return new WaitForSeconds(0.5f);
            }
            Bugsee.SetReportHandler(new Handler(marker));
            // Each report gets a few seconds of its own, so its video window is not only the previous report's.
            yield return new WaitForSeconds(4f);

            var off = new Dictionary<string, object> { { ReportOptions.VideoIncluded, false } };
            Bugsee.Upload("novideo-upload-" + marker, "Upload with ReportOptions.VideoIncluded = false", null, null, off);
            yield return Wait("upload", 30f);

            try { throw new InvalidOperationException("novideo exception " + marker); }
            catch (Exception ex) { Bugsee.LogException(ex, off); }
            yield return Wait("exception", 30f);

            Bugsee.Upload("novideo-handler-" + marker, "the report handler sets VideoIncluded = false");
            yield return Wait("handler", 30f);

            var created = Bugsee.CreateReport();
            created.Summary = "novideo-create-" + marker;
            created.Description = "CreateReport with VideoIncluded = false";
            created.VideoIncluded = false;
            Check("a CreateReport report reads back its VideoIncluded", created.VideoIncluded == false, "value=" + created.VideoIncluded);
            Bugsee.Upload(created);
            yield return Wait("create", 30f);

            Bugsee.Upload("novideo-control-" + marker, "plain upload, video included");
            yield return Wait("control", 30f);

            CheckSeen("upload", false);
            CheckSeen("exception", false);
            CheckSeen("handler", false);
            CheckSeen("control", true);
            // The CreateReport path may or may not pass through a report handler, depending on the SDK: logged, not judged.
            Debug.Log("[Sample] novideo info create handler-seen=" + (Seen.TryGetValue("create", out var c) ? c.ToString() : "not called"));
            Bugsee.SetReportHandler(null);
            Debug.Log("[Sample] novideo e2e done failures=" + _failures);
        }

        static IEnumerator Wait(string key, float seconds)
        {
            var waited = 0f;
            while (!Seen.ContainsKey(key) && waited < seconds)
            {
                waited += 0.5f;
                yield return new WaitForSeconds(0.5f);
            }
            // Spacing before the next report.
            yield return new WaitForSeconds(4f);
        }

        static void CheckSeen(string key, bool expected)
        {
            var seen = Seen.TryGetValue(key, out var value);
            Check("the handler saw the " + key + " report with VideoIncluded=" + expected, seen && value == expected,
                seen ? "value=" + value : "the handler was not called for it");
        }

        static void Check(string name, bool ok, string detail)
        {
            if (!ok) _failures++;
            Debug.Log("[Sample] novideo " + (ok ? "PASS " : "FAIL ") + name + " :: " + detail);
        }

        sealed class Handler : ReportHandlerBase
        {
            readonly string _marker;

            public Handler(string marker) { _marker = marker; }

            public override void OnBeforeReportCreated(IReport report, bool isTerminating, Action completionCallback)
            {
                try
                {
                    var summary = report.Summary ?? "";
                    var included = report.VideoIncluded;
                    var key = KeyOf(report, summary);
                    Debug.Log("[Sample] novideo handler key=" + (key ?? "-") + " type=" + report.Type + " summary=" + summary
                              + " videoIncluded=" + included);
                    if (key == "handler")
                    {
                        Check("the handler's report starts with the video included", included, "value=" + included);
                        report.VideoIncluded = false;
                        included = report.VideoIncluded;
                        Check("the handler reads back the VideoIncluded it set", !included, "value=" + included);
                    }
                    if (key != null && !Seen.ContainsKey(key)) Seen[key] = included;
                }
                catch (Exception ex) { Check("the handler ran without an exception", false, ex.GetType().Name + ": " + ex.Message); }
                completionCallback?.Invoke();
            }

            string KeyOf(IReport report, string summary)
            {
                foreach (var key in new[] { "upload", "handler", "create", "control" })
                {
                    if (summary == "novideo-" + key + "-" + _marker) return key;
                }
                // A handled exception's report has no summary of ours; it is the only other report this scenario raises.
                return report.Type == IssueType.Error ? "exception" : null;
            }
        }
    }
}
