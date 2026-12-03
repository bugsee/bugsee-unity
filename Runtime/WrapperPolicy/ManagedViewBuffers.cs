namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// The arrays one managed view capture works in, kept for the next one: the snapshot the main thread fills, the 3D scene's rows,
    /// the characters the reply is written into, the writer's index arrays and the scene document. One of each, because one capture
    /// runs at a time; whoever takes one owns it until it is given back, so a capture that outlives its reply (the timer answered) and
    /// the capture after it never share an array.
    ///
    /// Keeping them trades memory that stays allocated for memory that is not allocated again, so it is bounded three ways:
    /// an array bigger than the limits below is not kept (a capture of a big scene allocates its arrays and lets them go, as before);
    /// what is kept is dropped when no capture used it for <see cref="IdleDropMs"/>, checked by a timer that starts another one when it finds
    /// the arrays used since it began, so up to twice that (captures come with reports, seldom and in bursts: between bursts nothing is held); and the owner drops everything on <c>Application.lowMemory</c> (<see cref="Drop"/>),
    /// after which the arrays a running capture still holds are not kept when they come back.
    /// At the limits the arrays are about 1.1 MB together (<see cref="KeptBytes"/> says what is held now; the scene's camera rows, about
    /// 0.2 KB each, and the snapshot's secure rectangles, 16 bytes each, are not counted: a scene has a handful of cameras).
    /// Thread-safe: the main thread takes the snapshot and the scene, the worker takes the rest and gives everything back.
    /// </summary>
    public sealed class ManagedViewBuffers
    {
        /// <summary>A snapshot, and the writer's index arrays, are kept up to this many node slots (about 0.3 MB and 57 KB).</summary>
        public const int MaxKeptNodes = 4096;
        /// <summary>The reply's characters are kept up to this many (0.5 MB): the reply of about 2000 nodes with a small scene block.</summary>
        public const int MaxKeptChars = 262144;
        /// <summary>The 3D scene's rows and the scene document are kept up to this many objects (87 KB and about 0.1 MB).</summary>
        public const int MaxKeptSceneObjects = 1024;
        /// <summary>What is kept is dropped when no capture took or returned anything for this long.</summary>
        public const double IdleDropMs = 30000;

        // A scene document's row: SceneObjectDoc (an id, a kind, ten doubles, two ints and the priority).
        const int DocumentBytesPerObject = 104;

        readonly object _sync = new object();
        ManagedViewSnapshot _snapshot;
        ManagedViewSceneSnapshot _scene;
        JsonCharBuffer _chars;
        ManagedViewWriteScratch _scratch;
        ManagedViewSceneDocument _document;
        int _lastSceneObjects;
        long _uses;
        // Drop() starts a new generation; every array carries the one it was taken in (PoolGeneration) and is kept only when it comes
        // back in that same generation, whatever other captures took in between.
        int _generation;

        /// <summary>Counts every take and return: a drop scheduled at one value is skipped when the value has moved (<see cref="DropIfIdle"/>).</summary>
        public long Uses { get { lock (_sync) return _uses; } }

        /// <summary>Main thread: an empty snapshot of at least <paramref name="capacity"/> node slots, the kept one when it is big enough.</summary>
        public ManagedViewSnapshot RentSnapshot(int capacity)
        {
            ManagedViewSnapshot kept;
            int generation;
            lock (_sync)
            {
                _uses++;
                kept = _snapshot;
                _snapshot = null;
                generation = _generation;
            }

            var snapshot = kept != null && kept.Capacity >= capacity ? kept : new ManagedViewSnapshot(capacity);
            snapshot.PoolGeneration = generation;
            return snapshot;
        }

        /// <summary>Main thread: empty rows for the 3D scene, sized by what the last scene given back held (<see cref="ManagedViewSnapshotSizing.SceneObjectCapacity"/>).</summary>
        public ManagedViewSceneSnapshot RentScene()
        {
            ManagedViewSceneSnapshot kept;
            int capacity, generation;
            lock (_sync)
            {
                _uses++;
                kept = _scene;
                _scene = null;
                capacity = ManagedViewSnapshotSizing.SceneObjectCapacity(_lastSceneObjects);
                generation = _generation;
            }

            var scene = kept != null && kept.ObjectCapacity >= capacity ? kept : new ManagedViewSceneSnapshot(capacity);
            scene.PoolGeneration = generation;
            return scene;
        }

        /// <summary>An empty buffer of at least <paramref name="capacity"/> characters; <paramref name="reused"/> says it is the kept one.</summary>
        public JsonCharBuffer RentChars(int capacity, out bool reused)
        {
            JsonCharBuffer kept;
            int generation;
            lock (_sync)
            {
                _uses++;
                kept = _chars;
                _chars = null;
                generation = _generation;
            }

            // A kept buffer up to an eighth under the estimate is used as it is (the estimate is 5 to 25% above the real size, and a capture
            // of a few more nodes than the one before must not lose the buffer); a reply that outgrows it grows the buffer.
            reused = kept != null && kept.Capacity >= capacity - capacity / 8;
            var chars = reused ? kept : new JsonCharBuffer(capacity);
            chars.Clear();
            chars.PoolGeneration = generation;
            return chars;
        }

        public ManagedViewWriteScratch RentScratch()
        {
            lock (_sync)
            {
                _uses++;
                var scratch = _scratch ?? new ManagedViewWriteScratch();
                _scratch = null;
                scratch.PoolGeneration = _generation;
                return scratch;
            }
        }

        public ManagedViewSceneDocument RentDocument()
        {
            lock (_sync)
            {
                _uses++;
                var document = _document ?? new ManagedViewSceneDocument();
                _document = null;
                document.PoolGeneration = _generation;
                return document;
            }
        }

        /// <summary>
        /// Gives back a snapshot whose reply is written, with its 3D scene. Both are emptied here (no name or class string of the capture
        /// stays referenced); the caller must not touch them again. Like every array given back, they are kept only when they are within
        /// the limits and were taken here since the last <see cref="Drop"/> (what a capture held while the player ran short of memory is let go).
        /// </summary>
        public void Return(ManagedViewSnapshot snapshot)
        {
            if (snapshot == null) return;
            var scene = snapshot.Scene;
            var sceneObjects = scene == null ? -1 : scene.ObjectCount;
            var keepScene = scene != null && scene.ObjectCapacity <= MaxKeptSceneObjects;
            // (the component names have an array of their own that grows with the scene: a snapshot is kept by its bytes too)
            var keepSnapshot = snapshot.Capacity <= MaxKeptNodes && snapshot.AllocatedBytes <= MaxKeptSnapshotBytes;
            if (keepScene) scene.Reset();
            if (keepSnapshot) snapshot.Reset();
            lock (_sync)
            {
                _uses++;
                if (sceneObjects >= 0) _lastSceneObjects = sceneObjects;
                if (keepScene && scene.PoolGeneration == _generation) _scene = scene;
                if (keepSnapshot && snapshot.PoolGeneration == _generation) _snapshot = snapshot;
            }
        }

        public void Return(JsonCharBuffer chars)
        {
            if (chars == null) return;
            var keep = chars.Capacity <= MaxKeptChars;
            if (keep) chars.Wipe(); // (the reply's text, object names included at the levels with names, is not held past the reply)
            lock (_sync)
            {
                _uses++;
                if (keep && chars.PoolGeneration == _generation) _chars = chars;
            }
        }

        public void Return(ManagedViewWriteScratch scratch)
        {
            if (scratch == null) return;
            lock (_sync)
            {
                _uses++;
                if (scratch.Capacity <= MaxKeptNodes && scratch.PoolGeneration == _generation) _scratch = scratch;
            }
        }

        public void Return(ManagedViewSceneDocument document)
        {
            if (document == null) return;
            var keep = document.Objects.Capacity <= MaxKeptSceneObjects;
            if (keep) document.Reset(); // (the layer names are the project's strings: not held past the reply)
            lock (_sync)
            {
                _uses++;
                if (keep && document.PoolGeneration == _generation) _document = document;
            }
        }

        /// <summary>
        /// Lets go of everything kept (the player is short of memory), and of what a capture that is running now gives back later. The
        /// next capture allocates its arrays again. Any thread.
        /// </summary>
        public void Drop()
        {
            lock (_sync)
            {
                _generation++;
                _snapshot = null;
                _scene = null;
                _chars = null;
                _scratch = null;
                _document = null;
            }
        }

        /// <summary>
        /// <see cref="Drop"/>, unless something was taken or given back since <see cref="Uses"/> was <paramref name="usesThen"/>: a timer
        /// started after a capture calls it, so the arrays of a burst of captures are let go once the burst is over. False when skipped.
        /// </summary>
        public bool DropIfIdle(long usesThen)
        {
            lock (_sync)
            {
                if (_uses != usesThen) return false;
                _snapshot = null;
                _scene = null;
                _chars = null;
                _scratch = null;
                _document = null;
                return true;
            }
        }

        /// <summary>Managed bytes of the arrays kept now (array headers and the small per-object fields left out).</summary>
        public long KeptBytes
        {
            get
            {
                lock (_sync)
                {
                    long bytes = 0;
                    if (_snapshot != null) bytes += _snapshot.AllocatedBytes;
                    if (_scene != null) bytes += (long)_scene.ObjectCapacity * ManagedViewSceneSnapshot.BytesPerObject;
                    if (_chars != null) bytes += (long)_chars.Capacity * 2;
                    if (_scratch != null) bytes += _scratch.AllocatedBytes;
                    if (_document != null) bytes += (long)_document.Objects.Capacity * DocumentBytesPerObject;
                    return bytes;
                }
            }
        }

        // A snapshot at the limit as it is allocated: its slots and two component references a slot.
        const long MaxKeptSnapshotBytes = (long)MaxKeptNodes * (ManagedViewSnapshot.BytesPerSlot + 16);

        /// <summary>The most <see cref="KeptBytes"/> can be: every array at its limit.</summary>
        public const long MaxKeptBytes =
            MaxKeptSnapshotBytes + (long)MaxKeptSceneObjects * ManagedViewSceneSnapshot.BytesPerObject
            + (long)MaxKeptChars * 2 + (long)MaxKeptNodes * ManagedViewWriteScratch.BytesPerNode + (long)MaxKeptSceneObjects * DocumentBytesPerObject;
    }
}
