using System.Collections;
using System.Collections.Generic;
using Bugsee.Contracts.Options;
using Bugsee.Internal;
using Bugsee.WrapperPolicy;
using UnityEngine;

namespace Bugsee.Sample
{
    /// <summary>
    /// Device check for the managed view hierarchy (BUGSEE_E2E_SCENARIO=vh, issue #111): waits for the SDK to launch, calls
    /// <c>Bugsee.CaptureViewHierarchy()</c> so the native SDK asks the wrapper for <c>requestData("vh")</c>, and counts the
    /// debug-build line the wrapper logs when it builds a non-null tree ("[Bugsee] managed view hierarchy: N nodes ...").
    /// Logs <c>[Sample] vh PASS|FAIL name :: detail</c> and a final <c>done failures=N</c>. It proves the native SDK asked and the
    /// wrapper built a reply within the SDK's 500 ms window; it also adds a secure
    /// rectangle over the screen and checks the wrapper's "secured N" count covers most nodes, then is 0 once it is removed. It does not prove the reply reached a report, and the SDK keeps it
    /// byte for byte, so what the viewer shows is not observable here. Needs a development build (the reply is logged only
    /// there) and a launch with CaptureViewHierarchy on (the presets minimal and privacy turn it off: the scenario then stops).
    /// The <c>vhsecure</c> scenario (<see cref="RunSecureReport"/>) is separate and also works in release builds.
    /// </summary>
    static class VhE2E
    {
        const string ErrorPrefix = "[Bugsee] The managed view hierarchy could not be read";
        const string ReplyPrefix = "[Bugsee] managed view hierarchy:";
        static int _replies;
        static int _nodes;
        static int _chars;
        static int _secured;
        const int WindowMs = 500; // the native SDK's wait for the reply
        static int _failures;
        static int _slowest; // longest call-to-log time in ms
        static float _calledAt;
        static string _error;

        public static IEnumerator Run(BugseeSampleBootstrap b)
        {
            _replies = 0; _nodes = 0; _chars = 0; _secured = -1; _failures = 0; _slowest = 0; _error = null;
            Debug.Log("[Sample] vh e2e start launched=" + Bugsee.IsLaunched + " status=" + Bugsee.Status + " dev=" + Debug.isDebugBuild);
            Application.logMessageReceived += OnLog;
            try
            {
                if (!Check("development build (the reply is logged only there)", Debug.isDebugBuild, "isDebugBuild=false"))
                    yield break;
                object enabled = null;
                Bugsee.GetLaunchOptions()?.TryGetValue(Options.CaptureViewHierarchy, out enabled);
                Debug.Log("[Sample] vh option CaptureViewHierarchy=" + (enabled ?? "(not reported)"));
                if (enabled != null && string.Equals(enabled.ToString(), "false", System.StringComparison.OrdinalIgnoreCase))
                {
                    Debug.Log("[Sample] vh SKIP CaptureViewHierarchy is off in this launch (preset minimal or privacy): the SDK never asks");
                    yield break;
                }
                ManagedViewDiagnostics.KeepReplies = true; // the reply says how many of its nodes carry a label (see the floor below)
                for (var i = 0; i < 2; i++)
                {
                    var before = _replies;
                    _calledAt = Time.realtimeSinceStartup;
                    Bugsee.CaptureViewHierarchy();
                    var waited = 0f;
                    while (_replies == before && waited < 10f) { waited += Time.unscaledDeltaTime; yield return null; }
                    Check("capture " + (i + 1) + " answered with a tree", _replies > before, "replies=" + _replies + (_error != null ? " wrapper error: " + _error : " (no reply logged: the SDK did not ask, or the request was answered null)") + " waited=" + waited.ToString("0.0") + "s");
                    yield return new WaitForSecondsRealtime(1f);
                }
                Check("tree has nodes", _nodes > 1, "nodes=" + _nodes);
                Check("tree is non-empty JSON", _chars > 100, "chars=" + _chars);
                Check("capture call to reply stayed inside the SDK's 500 ms window", _slowest < WindowMs, "slowest=" + _slowest + " ms");
                Check("no node is secured while no secure rectangle is registered", _secured == 0, "secured=" + _secured);
                // Only a node with a label can lose one. With names nearly every node has one; at the default level of CaptureSceneGraph
                // (no names) an object without a component, and a scene node, has none. The floor below is a share of the labelled nodes.
                var labelledShare = LabelledShare(ManagedViewDiagnostics.LastReply);
                Debug.Log("[Sample] vh labelled share of the nodes without a rectangle=" + labelledShare.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));

                // Secure rectangle over the whole screen: every node with a label loses it (its component list, and its name at the levels of
                // CaptureSceneGraph that send names; counted by the wrapper's log line). At the default level a node without a component
                // has no label and is not counted. Removed in the finally below even when the coroutine is stopped.
                // Unity screen space, so Resolution Scaling cannot leave part of the surface uncovered (queued to the next frame).
                var rect = new Rect(0, 0, Screen.width, Screen.height);
                _rect = rect;
                Bugsee.AddSecureScreenRectangle(rect);
                yield return null;
                yield return null; // the rectangle is registered before the next capture asks
                var withRect = _replies;
                yield return Capture();
                Check("capture with a secure rectangle answered with a tree", _replies > withRect, "replies=" + _replies);
                // The walk is sliced per frame, so how many nodes a capture reaches varies (a development build reads 50-170); the nodes
                // it reaches first include ones outside the screen, which a screen-sized rectangle does not cover. A quarter of the nodes
                // that carry a label is the floor (with names that is a quarter of nearly all nodes).
                Check("many nodes under the screen-sized rectangle lost their name or components",
                    _secured > 0 && _secured * 4 >= _nodes * labelledShare, "secured=" + _secured + " nodes=" + _nodes + " labelled share=" + labelledShare.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                RemoveRect();

                yield return new WaitForSecondsRealtime(1f);
                var afterRemoval = _replies;
                yield return Capture();
                Check("capture after removing the rectangle answered with a tree", _replies > afterRemoval, "replies=" + _replies);
                Check("nothing is secured once the rectangle is removed", _secured == 0, "secured=" + _secured);
            }
            finally
            {
                RemoveRect();
                ManagedViewDiagnostics.KeepReplies = false;
                Application.logMessageReceived -= OnLog;
                Debug.Log("[Sample] vh e2e done failures=" + _failures);
            }
        }

        // The share of a reply's nodes that carry a label (a name or a component list); 1 when the reply cannot be read, which keeps the
        // floor where it was.
        static float LabelledShare(string json)
        {
            var root = json == null ? null : JsonRead.Object(json);
            if (root == null) return 1f;
            int nodes = 0, labelled = 0;
            CountLabelled(root, ref nodes, ref labelled);
            return nodes == 0 ? 1f : (float)labelled / nodes;
        }

        static void CountLabelled(Dictionary<string, object> node, ref int nodes, ref int labelled)
        {
            nodes++;
            if (node.TryGetValue("options", out var o) && o is Dictionary<string, object> od && (od.ContainsKey("name") || od.ContainsKey("components"))) labelled++;
            if (node.TryGetValue("subitems", out var kids) && kids is List<object> list)
                foreach (var k in list)
                    if (k is Dictionary<string, object> kd) CountLabelled(kd, ref nodes, ref labelled);
        }

        /// <summary>
        /// Scenario <c>vhsecure</c>: registers a secure rectangle over the top half of the screen, uploads a manual report titled
        /// <paramref name="title"/> (the native SDK asks the wrapper for the managed view hierarchy while it takes the snapshot), then
        /// removes the rectangle. The report's <c>viewtree</c> on the dashboard is where the redaction is checked: nodes that overlap the
        /// rectangle, or have no bounds, lose their <c>name</c> and component list.
        /// </summary>
        public static IEnumerator RunSecureReport(string title)
        {
            var rect = new Rect(0, Screen.height / 2f, Screen.width, Screen.height / 2f); // Unity screen space: origin bottom-left
            _rect = rect;
            try
            {
                Bugsee.AddSecureScreenRectangle(rect);
                Debug.Log("[Sample] vhsecure rectangle " + rect + " screen=" + Screen.width + "x" + Screen.height);
                yield return null;
                yield return null;
                if (!Bugsee.IsLaunched) Debug.LogWarning("[Sample] vhsecure: the SDK is not launched, so no report will exist");
                Bugsee.Upload(title, "managed view hierarchy under a secure rectangle (top half)");
                Debug.Log("[Sample] vhsecure upload requested " + title + " launched=" + Bugsee.IsLaunched + " at " + System.DateTime.UtcNow.ToString("o"));
                yield return new WaitForSecondsRealtime(3f);
            }
            finally
            {
                RemoveRect();
                Debug.Log("[Sample] vhsecure done");
            }
        }

        static Rect? _rect;

        static void RemoveRect()
        {
            if (_rect == null) return;
            Bugsee.RemoveSecureScreenRectangle(_rect.Value);
            _rect = null;
        }

        // One more capture: only a reply logged after this call counts (the counters are reset first).
        static IEnumerator Capture()
        {
            var before = _replies;
            _secured = -1;
            _calledAt = Time.realtimeSinceStartup;
            Bugsee.CaptureViewHierarchy();
            var waited = 0f;
            while (_replies == before && waited < 10f) { waited += Time.unscaledDeltaTime; yield return null; }
        }

        static void OnLog(string condition, string stack, LogType type)
        {
            // Any tree built while this runs counts, also one for an SDK-initiated snapshot (unlikely in this idle scenario).
            if (condition != null && condition.StartsWith(ErrorPrefix)) { _error = condition; return; }
            if (condition == null || !condition.StartsWith(ReplyPrefix)) return;
            _replies++;
            // "...: 1500 nodes, 203441 chars, walk ..."
            var rest = condition.Substring(ReplyPrefix.Length).Trim().Split(' ');
            if (rest.Length > 3)
            {
                int.TryParse(rest[0], out _nodes);
                int.TryParse(rest[2], out _chars);
            }
            var at = condition.IndexOf(", secured ", System.StringComparison.Ordinal);
            _secured = -1; // unknown unless the suffix parses: a failed parse must not satisfy a "0 secured" check
            if (at >= 0)
            {
                var digits = 0;
                var tail = condition.Substring(at + 10);
                while (digits < tail.Length && char.IsDigit(tail[digits])) digits++;
                if (digits > 0 && int.TryParse(tail.Substring(0, digits), out var n)) _secured = n;
            }
            // Call to log, in ms: includes the main-thread queue delay and is a little long (the line is logged the frame after the reply).
            _slowest = System.Math.Max(_slowest, (int)((Time.realtimeSinceStartup - _calledAt) * 1000f));
        }

        static bool Check(string name, bool ok, string detail)
        {
            if (!ok) _failures++;
            Debug.Log("[Sample] vh " + (ok ? "PASS " : "FAIL ") + name + (ok ? "" : " :: " + detail));
            return ok;
        }
    }
}
