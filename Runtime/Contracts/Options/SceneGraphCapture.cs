namespace Bugsee.Contracts.Options
{
    /// <summary>
    /// How much of the Unity scene the managed view hierarchy sends with a report (launch option
    /// <c>com.bugsee.option.unity.capture-scene-graph</c>, Unity only). The native
    /// <c>com.bugsee.option.capture.view-hierarchy</c> still gates the whole capture: with it off nothing is asked for.
    /// <para>
    /// The values combine two independent choices: whether positions are sent (<c>Structure</c>: no, <c>Scene</c>: yes) and whether
    /// object names are sent (the <c>WithNames</c> values; off unless asked for, so that the capture is as cheap and as steady as it
    /// can be: reading a name allocates a string per object on the main thread). Every tree carries the component type names
    /// (code identifiers), and a node is labelled by its class: the type of the component that says best what the object is (the app's own script before a
    /// uGUI control before any other component), or <c>RectTransform</c> / <c>GameObject</c> for an object that has none.
    /// </para>
    /// The option is stored in the launch options by its constant name (<c>"None"</c>, <c>"Structure"</c>,
    /// <c>"StructureWithNames"</c>, <c>"Scene"</c>, <c>"SceneWithNames"</c>).
    /// </summary>
    /// <remarks>
    /// The numbers are not in the order of the levels on purpose: 1 and 2 are what the first builds with this option called
    /// <c>NamesOnly</c> and <c>All</c>, so a value a project stored as a number (a serialized field) still means what it sent then.
    /// </remarks>
    public enum SceneGraphCapture
    {
        /// <summary>No managed tree: the report carries the native view hierarchy only.</summary>
        None = 0,

        /// <summary>
        /// The managed tree with component type names only: no object or scene names, and no positioning data at all (no
        /// <c>bounds</c> on any node, no <c>scene</c> block). Names are not read from the engine.
        /// </summary>
        Structure = 3,

        /// <summary>
        /// <see cref="Structure"/> plus the names of the objects and of the loaded scenes. Names are still withheld under secure
        /// rectangles (positions are computed for that test and not sent).
        /// </summary>
        StructureWithNames = 1,

        /// <summary>
        /// The default. The managed tree with component type names and 2D <c>bounds</c>, plus the <c>scene</c> block: the cameras and
        /// the 3D bounding boxes (position, orientation, size) of the visible scene objects, in metres. In an AR app that includes the
        /// device pose and the geometry of the AR planes and meshes the app renders. No object or scene names: they are not read from
        /// the engine.
        /// </summary>
        Scene = 4,

        /// <summary>
        /// <see cref="Scene"/> plus the names of the objects and of the loaded scenes (withheld under secure rectangles). Reading a name
        /// allocates a string per object on the main thread, so a capture reads fewer objects of a large scene in its time window.
        /// </summary>
        SceneWithNames = 2
    }

    /// <summary>Reads and writes <see cref="SceneGraphCapture"/> as it appears in the launch options.</summary>
    public static class SceneGraphCaptureOption
    {
        public const SceneGraphCapture Default = SceneGraphCapture.Scene;

        /// <summary>The value names, as a warning lists them.</summary>
        public const string ValueNames = "None, Structure, StructureWithNames, Scene, SceneWithNames";

        /// <summary>True for the levels that send object and scene names (the <c>WithNames</c> values). False for anything else, also a value that is not a level.</summary>
        public static bool SendsNames(SceneGraphCapture level) =>
            level == SceneGraphCapture.StructureWithNames || level == SceneGraphCapture.SceneWithNames;

        /// <summary>True for the levels that send positions: node <c>bounds</c> and the <c>scene</c> block (the <c>Scene</c> values). False for anything else, also a value that is not a level.</summary>
        public static bool SendsPositions(SceneGraphCapture level) =>
            level == SceneGraphCapture.Scene || level == SceneGraphCapture.SceneWithNames;

        /// <summary>The value stored in the launch options (the constant name).</summary>
        public static string ToWire(SceneGraphCapture level)
        {
            switch (level)
            {
                case SceneGraphCapture.None: return "None";
                case SceneGraphCapture.Structure: return "Structure";
                case SceneGraphCapture.StructureWithNames: return "StructureWithNames";
                case SceneGraphCapture.Scene: return "Scene";
                case SceneGraphCapture.SceneWithNames: return "SceneWithNames";
                default: return ((int)level).ToString(System.Globalization.CultureInfo.InvariantCulture); // not a level: read back as one that sends nothing
            }
        }

        /// <summary>
        /// The level a launch-option value means. An absent value (<c>null</c>) is the default (<see cref="Default"/>). A value that is
        /// not one of the names (a typo, an unknown number) is <see cref="SceneGraphCapture.None"/> and <paramref name="recognized"/>
        /// is false: an option that asks for less must never send more than the developer meant.
        /// <para>
        /// The two names earlier builds of this package wrote are still read, as what they sent then: <c>"NamesOnly"</c> is
        /// <see cref="SceneGraphCapture.StructureWithNames"/> and <c>"All"</c> is <see cref="SceneGraphCapture.SceneWithNames"/>.
        /// Neither sends more than the same string did before.
        /// </para>
        /// </summary>
        public static SceneGraphCapture Parse(object value, out bool recognized)
        {
            recognized = true;
            if (value == null) return Default;
            if (value is SceneGraphCapture level)
            {
                if (level == SceneGraphCapture.None || level == SceneGraphCapture.Structure || level == SceneGraphCapture.StructureWithNames
                    || level == SceneGraphCapture.Scene || level == SceneGraphCapture.SceneWithNames) return level;
                recognized = false;
                return SceneGraphCapture.None;
            }

            var text = (value as string ?? string.Empty).Trim().Replace("_", string.Empty).Replace("-", string.Empty);
            if (Is(text, "None")) return SceneGraphCapture.None;
            if (Is(text, "Structure")) return SceneGraphCapture.Structure;
            if (Is(text, "StructureWithNames") || Is(text, "NamesOnly")) return SceneGraphCapture.StructureWithNames;
            if (Is(text, "Scene")) return SceneGraphCapture.Scene;
            if (Is(text, "SceneWithNames") || Is(text, "All")) return SceneGraphCapture.SceneWithNames;
            recognized = false;
            return SceneGraphCapture.None;
        }

        static bool Is(string text, string name) => string.Equals(text, name, System.StringComparison.OrdinalIgnoreCase);
    }
}
