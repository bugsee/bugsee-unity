using System;
using Bugsee.WrapperPolicy;
using NUnit.Framework;

// Stand-ins for the engine's types: ManagedViewLabel recognises a type by its full name and its base types, never by a reference to
// the engine, so the same code is exercised here as on a device. Only the shape matters (namespace, name, base type).
namespace UnityEngine
{
    public class LabelFakeComponent { }
    public class MonoBehaviour : LabelFakeComponent { }
    public sealed class MeshFilter : LabelFakeComponent { }
    public class MeshRenderer : LabelFakeComponent { }
    public sealed class LabelFakeCamera : LabelFakeComponent { }
    public sealed class LabelFakeBoxCollider : LabelFakeComponent { }
}

namespace UnityEngine.UI
{
    public class LabelFakeUiBehaviour : UnityEngine.MonoBehaviour { }
    public class Selectable : LabelFakeUiBehaviour { }
    public class LabelFakeButton : Selectable { }
    public class LabelFakeImage : LabelFakeUiBehaviour { }
}

namespace UnityEngine.Rendering.Universal
{
    public class LabelFakeCameraData : UnityEngine.MonoBehaviour { }
}

namespace Unity.Cinemachine
{
    public class LabelFakeBrain : UnityEngine.MonoBehaviour { }
}

namespace Cinemachine
{
    public class LabelFakeBrain2 : UnityEngine.MonoBehaviour { }
}

namespace Cinemachine.PostFX
{
    public class LabelFakeVolume : UnityEngine.MonoBehaviour { }
}

namespace Unity.FPS.Game
{
    public class LabelFakeTemplateScript : UnityEngine.MonoBehaviour { }
}

namespace UnityStandardAssets.Vehicles
{
    public class LabelFakeCarController : UnityEngine.MonoBehaviour { }
}

namespace CinemachineExtras
{
    public class LabelFakeShake : UnityEngine.MonoBehaviour { }
}

namespace TMPro
{
    public class LabelFakeText : UnityEngine.MonoBehaviour { }
}

namespace LabelFakeGame
{
    public class PlayerController : UnityEngine.MonoBehaviour { }
    public class ShopButton : UnityEngine.UI.LabelFakeButton { }
    public class Derived : PlayerController { }
}

public class LabelFakeGlobalScript : UnityEngine.MonoBehaviour { }

namespace Bugsee.WrapperPolicy.Tests
{
    /// <summary>
    /// Which component names a node (<c>class_name</c>): the rank of each type, and the choice the walk makes with it (the highest rank,
    /// the first of equals), replayed here exactly as the walk's loop does it.
    /// </summary>
    public class ManagedViewLabelTests
    {
        [TestCase(typeof(UnityEngine.MeshFilter), ManagedViewLabel.Plumbing)]
        [TestCase(typeof(UnityEngine.MonoBehaviour), ManagedViewLabel.Plumbing, Description = "exactly MonoBehaviour: a missing script")]
        [TestCase(typeof(UnityEngine.MeshRenderer), ManagedViewLabel.Component)]
        [TestCase(typeof(UnityEngine.LabelFakeCamera), ManagedViewLabel.Component)]
        [TestCase(typeof(UnityEngine.LabelFakeBoxCollider), ManagedViewLabel.Component)]
        [TestCase(typeof(UnityEngine.UI.LabelFakeImage), ManagedViewLabel.Component, Description = "a uGUI script is the engine's, not the app's")]
        [TestCase(typeof(UnityEngine.Rendering.Universal.LabelFakeCameraData), ManagedViewLabel.Component, Description = "a package's helper script must not name a camera")]
        [TestCase(typeof(Unity.Cinemachine.LabelFakeBrain), ManagedViewLabel.Component)]
        [TestCase(typeof(Cinemachine.LabelFakeBrain2), ManagedViewLabel.Component, Description = "Cinemachine 2: not under Unity.*")]
        [TestCase(typeof(Cinemachine.PostFX.LabelFakeVolume), ManagedViewLabel.Component)]
        [TestCase(typeof(Unity.FPS.Game.LabelFakeTemplateScript), ManagedViewLabel.Component, Description = "app code under Unity.* is taken for a package's: the documented limit")]
        [TestCase(typeof(UnityStandardAssets.Vehicles.LabelFakeCarController), ManagedViewLabel.Script, Description = "only the exact namespace or a dotted prefix is the engine's")]
        [TestCase(typeof(CinemachineExtras.LabelFakeShake), ManagedViewLabel.Script)]
        [TestCase(typeof(TMPro.LabelFakeText), ManagedViewLabel.Component)]
        [TestCase(typeof(UnityEngine.UI.Selectable), ManagedViewLabel.Control)]
        [TestCase(typeof(UnityEngine.UI.LabelFakeButton), ManagedViewLabel.Control)]
        [TestCase(typeof(LabelFakeGame.PlayerController), ManagedViewLabel.Script)]
        [TestCase(typeof(LabelFakeGame.Derived), ManagedViewLabel.Script)]
        [TestCase(typeof(LabelFakeGame.ShopButton), ManagedViewLabel.Script, Description = "the app's own control is the app's script first")]
        [TestCase(typeof(LabelFakeGlobalScript), ManagedViewLabel.Script, Description = "a script without a namespace")]
        [TestCase(typeof(string), ManagedViewLabel.Component, Description = "not a component at all: ranked like any other type, never an error")]
        [TestCase(null, ManagedViewLabel.Plumbing)]
        public void EveryTypeHasItsRank(Type type, int rank)
        {
            Assert.That(ManagedViewLabel.RankOf(type), Is.EqualTo(rank));
        }

        [Test]
        public void TheRanksAreOrderedScriptControlComponentPlumbing()
        {
            Assert.That(ManagedViewLabel.Script, Is.GreaterThan(ManagedViewLabel.Control));
            Assert.That(ManagedViewLabel.Control, Is.GreaterThan(ManagedViewLabel.Component));
            Assert.That(ManagedViewLabel.Component, Is.GreaterThan(ManagedViewLabel.Plumbing));
            Assert.That(ManagedViewLabel.Plumbing, Is.GreaterThan(0), "any component beats none");
        }

        // The walk's loop: `if (rank > bestRank) { bestRank = rank; best = name; }` over the components in their order.
        static string Label(params Type[] components)
        {
            var cache = new ManagedViewTypeCache();
            string best = null;
            var bestRank = 0;
            foreach (var type in components)
            {
                var info = cache.Of(type);
                if (info.Rank > bestRank) { bestRank = info.Rank; best = info.Name; }
            }

            return best;
        }

        [Test]
        public void ANodeIsNamedByItsMostTellingComponent()
        {
            Assert.That(Label(typeof(UnityEngine.MeshFilter), typeof(UnityEngine.MeshRenderer)), Is.EqualTo("MeshRenderer"), "a mesh object was MeshFilter");
            Assert.That(Label(typeof(UnityEngine.MeshFilter)), Is.EqualTo("MeshFilter"), "better than nothing");
            Assert.That(Label(typeof(UnityEngine.MeshFilter), typeof(UnityEngine.MeshRenderer), typeof(UnityEngine.LabelFakeBoxCollider), typeof(LabelFakeGame.PlayerController)),
                Is.EqualTo("PlayerController"));
            Assert.That(Label(typeof(UnityEngine.UI.LabelFakeImage), typeof(UnityEngine.UI.LabelFakeButton)), Is.EqualTo("LabelFakeButton"), "a button was Image");
            Assert.That(Label(typeof(UnityEngine.UI.LabelFakeImage), typeof(UnityEngine.UI.LabelFakeButton), typeof(LabelFakeGame.ShopButton)), Is.EqualTo("ShopButton"));
            Assert.That(Label(typeof(UnityEngine.LabelFakeCamera), typeof(UnityEngine.Rendering.Universal.LabelFakeCameraData)), Is.EqualTo("LabelFakeCamera"));
            Assert.That(Label(typeof(UnityEngine.LabelFakeCamera), typeof(Cinemachine.LabelFakeBrain2)), Is.EqualTo("LabelFakeCamera"), "the main camera of a Cinemachine 2 project is still a camera");
            Assert.That(Label(typeof(UnityEngine.LabelFakeCamera), typeof(Unity.Cinemachine.LabelFakeBrain)), Is.EqualTo("LabelFakeCamera"));
            Assert.That(Label(typeof(UnityEngine.MonoBehaviour), typeof(UnityEngine.LabelFakeCamera)), Is.EqualTo("LabelFakeCamera"), "a missing script never names the object when anything else can");
            Assert.That(Label(), Is.Null, "no component: the walk writes RectTransform or GameObject");
        }

        [Test]
        public void AmongEqualsTheFirstInComponentOrderWins()
        {
            Assert.That(Label(typeof(UnityEngine.LabelFakeCamera), typeof(UnityEngine.LabelFakeBoxCollider)), Is.EqualTo("LabelFakeCamera"));
            Assert.That(Label(typeof(UnityEngine.LabelFakeBoxCollider), typeof(UnityEngine.LabelFakeCamera)), Is.EqualTo("LabelFakeBoxCollider"));
            Assert.That(Label(typeof(LabelFakeGame.PlayerController), typeof(LabelFakeGlobalScript)), Is.EqualTo("PlayerController"));
        }

        [Test]
        public void TheCacheKeepsTheRankWithTheTypeSoTheWalkAsksOncePerType()
        {
            var cache = new ManagedViewTypeCache(t => 7);
            var first = cache.Of(typeof(LabelFakeGame.PlayerController));
            Assert.That(first.Rank, Is.EqualTo(ManagedViewLabel.Script));
            Assert.That(first.Kind, Is.EqualTo(7));
            Assert.That(cache.Of(typeof(LabelFakeGame.PlayerController)), Is.SameAs(first));
            Assert.That(new ManagedViewTypeInfo("X", 0).Rank, Is.EqualTo(ManagedViewLabel.Component), "an info built without a rank is an ordinary component");
        }

        // The walk itself is Unity code; its text is what can be pinned here: the two type tests carry the rank the rule gives those
        // types, and the choice is the comparison above and nothing more (no extra engine call per node).
        [Test]
        public void TheWalkChoosesByRankWithOneComparisonPerComponent()
        {
            var dir = TestContext.CurrentContext.TestDirectory;
            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "package.json"))) dir = System.IO.Path.GetDirectoryName(dir);
            var source = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "Runtime", "Internal", "ManagedViewHierarchy.cs"));
            var start = source.IndexOf("static string ReadComponents(", StringComparison.Ordinal);
            var end = source.IndexOf("static int KindOfComponent(", StringComparison.Ordinal);
            Assert.That(start, Is.GreaterThan(0));
            Assert.That(end, Is.GreaterThan(start));
            var read = source.Substring(start, end - start);
            Assert.That(read, Does.Contain("if (rank > bestRank) { bestRank = rank; best = name; }"));
            Assert.That(read, Does.Contain("name = MeshFilterName;\n                    rank = ManagedViewLabel.Plumbing;").Or.Contain("name = MeshFilterName;\r\n                    rank = ManagedViewLabel.Plumbing;"));
            Assert.That(read, Does.Contain("name = MeshRendererName;\n                    rank = ManagedViewLabel.Component;").Or.Contain("name = MeshRendererName;\r\n                    rank = ManagedViewLabel.Component;"));
            Assert.That(read, Does.Contain("rank = info.Rank;"));
            Assert.That(ManagedViewLabel.RankOf(typeof(UnityEngine.MeshFilter)), Is.EqualTo(ManagedViewLabel.Plumbing), "the type test and the rule agree");
            Assert.That(ManagedViewLabel.RankOf(typeof(UnityEngine.MeshRenderer)), Is.EqualTo(ManagedViewLabel.Component));
            var calls = System.Text.RegularExpressions.Regex.Matches(read, @"\.GetType\(\)").Count;
            Assert.That(calls, Is.EqualTo(1), "still one GetType, and only for what the type tests do not settle");
            Assert.That(read, Does.Not.Contain("GetComponent<"));
            Assert.That(System.Text.RegularExpressions.Regex.Matches(read, @"\.GetComponents\(").Count, Is.EqualTo(1));
        }
    }
}
