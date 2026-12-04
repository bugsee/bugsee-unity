namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// How big the managed view walk's snapshot and seen-set start. A snapshot that starts at 512 nodes and doubles reallocates its ten
    /// parallel arrays twice for a 1500 node tree (about 210 KB allocated for 121 KB used) and rehashes the seen-set about a dozen times,
    /// all on the main thread inside the walk's slices. Measured on a HONOR WOD-LX1 and an iPhone XS this was a part of the walk's
    /// managed overhead that was worth removing (see the changelog entry).
    /// </summary>
    public static class ManagedViewSnapshotSizing
    {
        /// <summary>The snapshot never starts below the size it always had, so a small scene allocates exactly what it did before.</summary>
        public const int MinCapacity = 512;

        /// <summary>
        /// The size to start with: the node count of the previous capture plus an eighth (a scene grows a little between captures), at
        /// least <see cref="MinCapacity"/> and at most the budget's cap plus the root and a scene node. The first capture after launch has
        /// no previous count and starts at the minimum.
        /// </summary>
        public static int Capacity(int previousCount, int maxNodes)
        {
            var cap = maxNodes + 2;
            if (cap < MinCapacity) cap = MinCapacity;
            if (previousCount <= 0) return MinCapacity;
            var want = (long)previousCount + previousCount / 8;
            if (want < MinCapacity) return MinCapacity;
            return want > cap ? cap : (int)want;
        }

        /// <summary>
        /// True when the seen-set (<see cref="ManagedViewIdSet"/>) is created for the snapshot's capacity. Below the minimum it starts at its
        /// own minimum (1 KB: a small scene pays next to nothing); above it, the set would otherwise grow several times on the way to a big tree.
        /// </summary>
        public static bool PresizeSeenSet(int capacity) => capacity > MinCapacity;

        /// <summary>The scene feed's renderer list never starts below the size it always had.</summary>
        public const int MinFeedCapacity = 256;

        /// <summary>
        /// The size the scene feed's renderer list starts with, by the same rule as <see cref="Capacity"/>: the renderers the previous
        /// capture's tree fed plus an eighth, at least <see cref="MinFeedCapacity"/> and at most one per node of the budget. A list that
        /// starts at 256 and doubles reallocates three times for a tree of 1500 renderers.
        /// </summary>
        public static int FeedCapacity(int previousRenderers, int maxNodes)
        {
            var cap = maxNodes < MinFeedCapacity ? MinFeedCapacity : maxNodes;
            if (previousRenderers <= 0) return MinFeedCapacity;
            var want = (long)previousRenderers + previousRenderers / 8;
            if (want < MinFeedCapacity) return MinFeedCapacity;
            return want > cap ? cap : (int)want;
        }

        /// <summary>
        /// The object rows the 3D scene's snapshot starts with, by the same rule: the objects the previous capture read plus an eighth, at
        /// least <see cref="ManagedViewSceneSnapshot.MinObjectCapacity"/>. Starting at 256 and doubling allocated the six arrays twice over
        /// for a scene of thousands of visible renderers (about 85 bytes a row). No upper bound of its own: the read stops at its deadline.
        /// </summary>
        public static int SceneObjectCapacity(int previousObjects)
        {
            if (previousObjects <= 0) return ManagedViewSceneSnapshot.MinObjectCapacity;
            var want = (long)previousObjects + previousObjects / 8;
            if (want < ManagedViewSceneSnapshot.MinObjectCapacity) return ManagedViewSceneSnapshot.MinObjectCapacity;
            return want > MaxSceneObjectCapacity ? MaxSceneObjectCapacity : (int)want;
        }

        /// <summary>
        /// The most object rows a scene snapshot starts with (0.7 MB; it still grows past it when the scene has more): the rows are
        /// allocated before the read knows what this capture's scene holds, so a scene that shrank since the last capture does not pay
        /// for more than this.
        /// </summary>
        public const int MaxSceneObjectCapacity = 8192;
    }
}
