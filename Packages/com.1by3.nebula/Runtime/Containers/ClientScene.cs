using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Nebula
{
    /// <summary>
    /// How a rendering client lays out its scene (<c>docs/frame-clusters.md</c> D31, NEB-519). By default the client
    /// <b>holds</b> one physics frame, the one with the most content in the render anchor's chain of frames (a planet
    /// the player walks on, a ship the player stands in): that frame stays at its simulation pose for good (its pivot and
    /// root at the identity, its members about its floating origin), so nothing below its root is written to draw it,
    /// predict in it or turn it. The scene <i>is</i> the held frame's simulation space, and the rest of the world is posed
    /// about it: every other frame's pivot, the scope's own roots that Nebula places (the replicas standing in the scope's
    /// space, the scope's runtime containers and what is parented under them) and every <see cref="ScopeAnchored"/> object
    /// (a sun light, a sky dome, a far planet's impostor) are written once a frame at their scope-space pose seen from the
    /// held frame. A planet turning under the player turns the sky, not the ground.
    /// <para>
    /// The poses hold for the whole frame, not only while cameras draw: what <c>Update</c>, <c>LateUpdate</c>,
    /// <c>FixedUpdate</c> and drawing read from a transform is the scene as it stands, and every conversion Nebula offers
    /// (<see cref="ContainerRegistry.ToFrame(Double3, ulong)"/>, <see cref="ContainerRegistry.ToAbsolutePrecise(Vector3, ulong)"/>,
    /// <see cref="PhysicsFrame.LocalToRenderPrecise"/>, <see cref="PhysicsFrames.Offset(Component, Component)"/> and the
    /// others) answers in it. <see cref="SceneToScope(Double3)"/> and <see cref="ScopeToScene(Double3)"/> convert between the
    /// scene and the scope's own space (what the client's scope frame held before: the space of the scope's containers
    /// and of the wire), which is fixed to the stars while the scene turns with the held frame.
    /// </para>
    /// <para>
    /// The client <b>folds</b> instead (the model before D31: each frame's pivot posed at its carrier, the scope's space
    /// being the scene) when no frame can be held: there is no render anchor, the anchor stands in no frame (open space),
    /// the client predicts something standing in the scope's own space (a ship it pilots, its pawn on a space walk), the
    /// client draws another scope through a portal, the frame's carrier is scaled, or the anchor moves so fast in the
    /// frame that its origin would move more than once every <see cref="FastMotionSeconds"/>. <see cref="Reason"/> says
    /// which, and <see cref="HeldPoses"/>, <see cref="FoldedPoses"/> and <see cref="FoldedPosesFor"/> count each path.
    /// </para>
    /// </summary>
    public static class ClientScene
    {
        /// <summary>
        /// The render anchor's speed through the frame it stands in, in metres a second, as the fast-motion rule reads it: the
        /// anchor's frame-local motion each rendered frame over <c>Time.unscaledDeltaTime</c>, smoothed over about a quarter of a
        /// second. The client folds above <see cref="OriginShiftThreshold"/> / <see cref="FastMotionSeconds"/> (512 m/s by
        /// default) and holds again below half that. Zero while nothing is measured.
        /// </summary>
        public static double AnchorSpeed => _speedFrame != null ? _speed : 0.0;

        /// <summary>Why the client folded on its last pose, or <see cref="None"/> while it holds a frame.</summary>
        public enum FoldReason
        {
            /// <summary>The client holds a frame.</summary>
            None,
            /// <summary>This process does not render frames (a worker, a gateway), or has not posed yet.</summary>
            NotRendering,
            /// <summary>A test asked for the folded model.</summary>
            Forced,
            /// <summary>The client has no physics frame.</summary>
            NoFrames,
            /// <summary>There is no render anchor (<see cref="PhysicsFrames.RenderAnchor"/>, the content anchor).</summary>
            NoAnchor,
            /// <summary>The render anchor stands in no frame: it is in the scope's own space.</summary>
            OpenSpace,
            /// <summary>The client predicts an entity that stands in the scope's own space (a ship it pilots, its pawn outside every frame).</summary>
            PredictsInScopeSpace,
            /// <summary>The client draws another scope through a portal (<c>docs/portals.md</c> D41).</summary>
            Portals,
            /// <summary>The frame's carrier is scaled.</summary>
            Scaled,
            /// <summary>The anchor moves faster in the frame than <see cref="OriginShiftThreshold"/> per <see cref="FastMotionSeconds"/>.</summary>
            FastMotion,
        }

        /// <summary>
        /// How far, in metres, the render anchor may be from the held frame's origin before the client moves that origin
        /// to it (D31): the client's own rule for the frame it holds, apart from the worker's
        /// (<see cref="PhysicsFrames.OriginShiftThreshold"/>), which the client still uses for every other frame.
        /// </summary>
        public static float OriginShiftThreshold = 1024f;

        /// <summary>The grid, in metres, a held frame's moved origin snaps to on a client (D31).</summary>
        public static float OriginShiftStep = 512f;

        /// <summary>
        /// The client folds while the render anchor moves through the frame it would hold faster than
        /// <see cref="OriginShiftThreshold"/> in this many seconds (its origin would move that often, and each move
        /// poses everything in the frame again). Smoothed over about a quarter of a second; a jump of more than the
        /// threshold in one frame (a teleport) is not counted as speed.
        /// </summary>
        public static float FastMotionSeconds = 2f;

        /// <summary>
        /// Turn <see cref="RenderSettings.ambientProbe"/> with the scope while a frame is held (D31): the probe the game
        /// sets is taken as lit in the scope's space (the sky about the sun) and drawn turned into the scene. On by default.
        /// </summary>
        public static bool RotateAmbientProbe = true;

        /// <summary>How far, in degrees, the scope turns in the scene before the ambient probe is turned again.</summary>
        public static float AmbientProbeStepDegrees = 0.05f;

        /// <summary>
        /// How far, in degrees, the scope may turn in the scene before <see cref="ReflectionRefreshDue"/> is raised, so a
        /// game can render its environment reflection again. Zero (the default) raises nothing.
        /// </summary>
        public static float ReflectionRefreshDegrees;

        /// <summary>
        /// Raised once the scope has turned in the scene by <see cref="ReflectionRefreshDegrees"/> or more since the last time
        /// (or since the client started holding), with the turn in degrees. Off until <see cref="ReflectionRefreshDegrees"/>
        /// is set.
        /// </summary>
        public static event Action<float> ReflectionRefreshDue;

        /// <summary>Whether the client holds a frame now (see the class remarks).</summary>
        public static bool Holding => _holding && PhysicsFrames.RendersFrames;

        /// <summary>The frame the client holds at its simulation pose, or null while it folds.</summary>
        public static PhysicsFrame HeldFrame => Holding ? _frame : null;

        /// <summary>The scope (its instance id) the held frame is in: the scope the scene is posed for. Zero while folded.</summary>
        public static ulong HeldScope => Holding ? _scope : 0UL;

        /// <summary>Why the client folded on its last pose (<see cref="FoldReason.None"/> while it holds a frame).</summary>
        public static FoldReason Reason => _reason;

        /// <summary>How many times the client has posed its scene holding a frame.</summary>
        public static long HeldPoses => _heldPoses;

        /// <summary>How many times the client has posed its scene folded, for any reason.</summary>
        public static long FoldedPoses => _foldedPoses;

        /// <summary>How many times the client has posed its scene folded for <paramref name="reason"/>.</summary>
        public static long FoldedPosesFor(FoldReason reason) => FoldCounts[(int)reason];

        /// <summary>Where the scene's origin stands in the scope's own space (the held frame's simulation origin there). Zero while folded.</summary>
        public static Double3 SceneOriginInScope => Holding ? _pt : Double3.Zero;

        /// <summary>How the scene's axes are turned in the scope's own space (the held frame's orientation there). Identity while folded.</summary>
        public static Quaternion SceneRotationInScope => Holding ? _pr : Quaternion.identity;

        /// <summary>A point of the scene as a point of the held scope's own space (unchanged while folded).</summary>
        public static Double3 SceneToScope(Double3 scene) => Holding ? _pt + PhysicsFrames.Rotate(_pr, scene) : scene;

        /// <summary>A point of the held scope's own space as a point of the scene (unchanged while folded).</summary>
        public static Double3 ScopeToScene(Double3 scope) => Holding ? PhysicsFrames.Rotate(_prInverse, scope - _pt) : scope;

        /// <summary>A rotation of the scene as one of the held scope's own space.</summary>
        public static Quaternion SceneToScope(Quaternion scene) => Holding ? _pr * scene : scene;

        /// <summary>A rotation of the held scope's own space as one of the scene.</summary>
        public static Quaternion ScopeToScene(Quaternion scope) => Holding ? _prInverse * scope : scope;

        /// <summary>A direction of the scene as one of the held scope's own space (a sun direction, a velocity).</summary>
        public static Vector3 SceneToScopeDirection(Vector3 scene) => Holding ? _pr * scene : scene;

        /// <summary>A direction of the held scope's own space as one of the scene.</summary>
        public static Vector3 ScopeToSceneDirection(Vector3 scope) => Holding ? _prInverse * scope : scope;

        // ------------------------------------------------------------------------------------ state

        private static bool _holding;
        private static PhysicsFrame _frame;
        private static ulong _scope;
        private static FoldReason _reason = FoldReason.NotRendering;
        private static long _heldPoses, _foldedPoses;
        private static readonly long[] FoldCounts = new long[Enum.GetValues(typeof(FoldReason)).Length];
        // Scene -> scope: f = _pt + _pr s.
        private static Double3 _pt;
        private static Quaternion _pr = Quaternion.identity, _prInverse = Quaternion.identity;

        /// <summary>Tests: fold whatever the anchor (the model before D31, kept as the fallback).</summary>
        internal static bool ForceFolded;

        /// <summary>Tests: the frame time the anchor's speed is measured over (zero: <see cref="Time.unscaledDeltaTime"/>).</summary>
        internal static float TestDeltaTime;

        /// <summary>The scene's pose in the scope changed this many times (tests, caches).</summary>
        internal static int Version;

        // The anchor's speed through the frame it would hold.
        private static PhysicsFrame _speedFrame;
        private static Double3 _speedLast;
        private static double _speed;
        private static bool _fast;

        private enum Kind { Entity, Container, Anchored }

        private sealed class Root
        {
            public Transform T;
            public Kind Kind;
            public NetworkIdentity Entity;
            public Container Container;
            public ScopeAnchored Anchored;
            public ulong Scope;
            public Double3 Position;
            public Quaternion Rotation = Quaternion.identity;
            public Vector3 WrittenPosition;
            public Quaternion WrittenRotation;
            public bool Written;
        }

        private static readonly Dictionary<Transform, Root> Roots = new Dictionary<Transform, Root>();
        private static readonly List<Root> RootList = new List<Root>();
        private static readonly List<ScopeAnchored> Anchored = new List<ScopeAnchored>();
        private static readonly Dictionary<Transform, PhysicsFrame> FrameByRoot = new Dictionary<Transform, PhysicsFrame>();
        private static readonly List<PhysicsFrame> Chain = new List<PhysicsFrame>();

        internal static void ResetForNewSession()
        {
            RestoreProbe();
            _holding = false;
            _frame = null;
            _scope = 0;
            _reason = FoldReason.NotRendering;
            _heldPoses = _foldedPoses = 0;
            Array.Clear(FoldCounts, 0, FoldCounts.Length);
            _pt = Double3.Zero;
            _pr = _prInverse = Quaternion.identity;
            ForceFolded = false;
            Version = 0;
            _speedFrame = null;
            _speed = 0;
            _fast = false;
            Roots.Clear();
            RootList.Clear();
            Anchored.Clear();
            FrameByRoot.Clear();
            Chain.Clear();
            Warned.Clear();
            Checked.Clear();
            PosedByGame.RemoveWhere(go => go == null);
            _nextScan = 0f;
            _reflectionValid = false;
            ReflectionRefreshDue = null;
        }

        // ------------------------------------------------------------------------------------ the pass

        /// <summary>
        /// Decide this pass's path: hold a frame of the anchor's chain, or fold (and why). Reads the last pass's scene, so
        /// it runs before anything is posed again.
        /// </summary>
        internal static PhysicsFrame Choose(List<PhysicsFrame> frames, Transform anchor, PhysicsFrame simulating)
        {
            var reason = FoldReason.None;
            PhysicsFrame chosen = null;
            if (ForceFolded) reason = FoldReason.Forced;
            else if (frames.Count == 0) reason = FoldReason.NoFrames;
            else if (anchor == null) reason = FoldReason.NoAnchor;
            else
            {
                FrameByRoot.Clear();
                for (int i = 0; i < frames.Count; i++)
                {
                    var root = frames[i].Cluster.Root;
                    if (root != null) FrameByRoot[root] = frames[i];
                }
                PhysicsFrame innermost = null;
                int hops = 0;
                for (var p = anchor.parent; p != null && hops < 256; p = p.parent, hops++)
                    if (FrameByRoot.TryGetValue(p, out innermost)) break;
                FrameByRoot.Clear();
                if (innermost == null) reason = FoldReason.OpenSpace;
                else
                {
                    Chain.Clear();
                    hops = 0;
                    for (var f = innermost; f != null && hops <= ContainerRegistry.ChainBound; hops++)
                    {
                        Chain.Add(f);
                        var space = f.Owner != null ? f.Owner.Space : null;
                        f = space != null ? space.Frame : null;
                    }
                    chosen = Pick(Chain);
                    Chain.Clear();
                    ulong scope = chosen.Owner != null ? chosen.Owner.InstanceId : 0UL;
                    if (!IsUnit(chosen.Owner != null ? chosen.Owner.transform.lossyScale : Vector3.one)) reason = FoldReason.Scaled;
                    else if (PredictsInScopeSpace(scope)) reason = FoldReason.PredictsInScopeSpace;
                    else if (DrawnScopes.PosesOtherScopes) reason = FoldReason.Portals;
                    else if (TooFast(chosen, anchor)) reason = FoldReason.FastMotion;
                }
            }
            if (reason != FoldReason.FastMotion && chosen == null) _speedFrame = null;
            _reason = reason;
            if (reason != FoldReason.None) chosen = null;
            return chosen;
        }

        /// <summary>The frame with the most content (transforms) in the chain; the one held now keeps its place unless another has twice as much.</summary>
        private static PhysicsFrame Pick(List<PhysicsFrame> chain)
        {
            PhysicsFrame best = null;
            int bestCount = -1;
            int current = -1;
            for (int i = 0; i < chain.Count; i++)
            {
                var root = chain[i].Cluster.Root;
                int count = root != null ? root.hierarchyCount : 0;
                if (chain[i] == _frame && Holding) current = count;
                if (count > bestCount) { best = chain[i]; bestCount = count; }
            }
            if (current >= 0 && bestCount <= current * 2) return _frame;
            return best;
        }

        private static bool IsUnit(Vector3 s) => Mathf.Abs(s.x - 1f) < 1e-4f && Mathf.Abs(s.y - 1f) < 1e-4f && Mathf.Abs(s.z - 1f) < 1e-4f;

        private static bool PredictsInScopeSpace(ulong scope)
        {
            foreach (var e in NetworkIdentity.Live)
                if (e != null && e.IsLocallyPredicted && e.Space == null && e.InstanceId == scope) return true;
            return false;
        }

        /// <summary>Whether the anchor moves through <paramref name="frame"/> fast enough to fold (see <see cref="FastMotionSeconds"/>).</summary>
        private static bool TooFast(PhysicsFrame frame, Transform anchor)
        {
            Double3 local;
            if (PhysicsFrames.IsUnder(anchor, frame.Cluster.Root)) local = frame.PointOf(anchor, Vector3.zero);
            else if (frame._posed) local = frame.RenderToLocalPrecise(Double3.From(anchor.position));
            else return false;
            float dt = TestDeltaTime > 0f ? TestDeltaTime : Time.unscaledDeltaTime;
            if (frame != _speedFrame || dt <= 0f)
            {
                _speedFrame = frame;
                _speedLast = local;
                _speed = 0;
                _fast = false;
                return false;
            }
            var d = local - _speedLast;
            _speedLast = local;
            double moved = Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z);
            double threshold = Math.Max(1.0, OriginShiftThreshold);
            // A teleport is a jump, not a speed.
            if (moved <= threshold)
            {
                double k = 1.0 - Math.Exp(-dt / 0.25);
                _speed += (moved / dt - _speed) * k;
            }
            double limit = threshold / Math.Max(0.01, FastMotionSeconds);
            _fast = _fast ? _speed > limit * 0.5 : _speed > limit;
            return _fast;
        }

        /// <summary>Count the pass and remember its path. <paramref name="held"/> is null when it folds.</summary>
        internal static void Begin(PhysicsFrame held)
        {
            if (held != null) _heldPoses++;
            else
            {
                _foldedPoses++;
                FoldCounts[(int)_reason]++;
            }
        }

        /// <summary>
        /// Take in what was written to the posed roots since the last pass (a write to one is a scene pose), drop roots that
        /// no longer stand in the scope's space, and take in new ones of <paramref name="scope"/>. Runs before the frames are
        /// posed again, so their carriers' scope-space poses are current.
        /// </summary>
        internal static void Capture(ulong scope, bool holding)
        {
            for (int i = RootList.Count - 1; i >= 0; i--)
            {
                var r = RootList[i];
                if (r.T == null || (r.Kind == Kind.Entity && !Qualifies(r.Entity)) || (r.Kind == Kind.Container && !Qualifies(r.Container)) || (r.Kind == Kind.Anchored && (r.Anchored == null || !r.Anchored.isActiveAndEnabled)))
                {
                    Remove(i);
                    continue;
                }
                if (r.Written && !IsWritten(r)) Adopt(r);
            }
            // A replica that came to the top of the scene since the last pass stands at a pose in that pass's scene: taken
            // in while the last pass held (so a fold puts it back in the scope's space) or this one holds.
            bool held = Holding;
            ulong last = held ? _scope : 0UL;
            if (!holding && !held) return;
            foreach (var e in NetworkIdentity.Live)
            {
                if (e == null || !((holding && e.InstanceId == scope) || (held && e.InstanceId == last)) || !Qualifies(e) || Roots.ContainsKey(e.transform)) continue;
                Add(e.transform, Kind.Entity, e.InstanceId, e, null, null);
            }
            if (!holding) return;
            var runtime = ContainerRegistry.Runtime;
            for (int i = 0; i < runtime.Count; i++)
            {
                var c = runtime[i];
                if (c == null || c.InstanceId != scope || !Qualifies(c) || Roots.ContainsKey(c.transform)) continue;
                // A box Nebula has not posed stands where the registry put it: in the scope's own space.
                Add(c.transform, Kind.Container, scope, null, c, null, scopeSpace: true);
            }
            for (int i = 0; i < Anchored.Count; i++)
            {
                var a = Anchored[i];
                if (a != null && a.isActiveAndEnabled && !Roots.ContainsKey(a.transform)) Add(a.transform, Kind.Anchored, scope, null, null, a);
            }
        }

        /// <summary>A replica Nebula poses with the scope: a top-level object standing in the scope's own space, not predicted here, not a scene's own object.</summary>
        private static bool Qualifies(NetworkIdentity e) =>
            e != null && e.transform.parent == null && e.Space == null && !e.IsSceneEntity && !e.IsLocallyPredicted;

        /// <summary>
        /// A runtime container Nebula poses with the scope: a box of the scope's own space at the top, wherever its root
        /// lives: under the registry's runtime root, or a root of the scope's own scene (<see cref="InstanceScenes"/> moves
        /// a scope's containers there, out of the registry's tree).
        /// </summary>
        private static bool Qualifies(Container c)
        {
            if (c == null || c.FixedParent != null || c.IsDynamic || c.Space != null) return false;
            var parent = c.transform.parent;
            return parent == null || parent == ContainerRegistry.RuntimeRoot;
        }

        private static Root Add(Transform t, Kind kind, ulong scope, NetworkIdentity entity, Container container, ScopeAnchored anchored, bool scopeSpace = false)
        {
            var r = new Root { T = t, Kind = kind, Entity = entity, Container = container, Anchored = anchored, Scope = scope };
            // Its transform is in the scene as it stands (in the scope's space when the scope is not posed), unless it is known
            // to be in the scope's space.
            t.GetPositionAndRotation(out var p, out var q);
            r.Position = scopeSpace ? Double3.From(p) : SceneToScope(Double3.From(p), scope);
            r.Rotation = scopeSpace ? q : SceneToScope(q, scope);
            Roots[t] = r;
            RootList.Add(r);
            return r;
        }

        private static void Remove(int index)
        {
            var r = RootList[index];
            if (r.T != null) Roots.Remove(r.T);
            else
            {
                // Destroyed: its key compares equal to null now; drop it by value.
                Transform key = null;
                foreach (var kv in Roots) if (kv.Value == r) { key = kv.Key; break; }
                if (!ReferenceEquals(key, null)) Roots.Remove(key);
            }
            RootList.RemoveAt(index);
        }

        private static bool IsWritten(Root r)
        {
            r.T.GetPositionAndRotation(out var p, out var q);
            return p.Equals(r.WrittenPosition) && q.Equals(r.WrittenRotation);
        }

        /// <summary>Someone wrote the root's transform: it is a scene pose.</summary>
        private static void Adopt(Root r)
        {
            r.T.GetPositionAndRotation(out var p, out var q);
            r.Position = SceneToScope(Double3.From(p), r.Scope);
            r.Rotation = SceneToScope(q, r.Scope);
            r.Written = false;
        }

        private static Double3 SceneToScope(Double3 scene, ulong scope) => Holding && scope == _scope ? SceneToScope(scene) : scene;
        private static Quaternion SceneToScope(Quaternion scene, ulong scope) => Holding && scope == _scope ? SceneToScope(scene) : scene;

        /// <summary>
        /// Set the scene's pose in the scope for this pass: the held frame's simulation origin and orientation in the scope's
        /// own space (its pivot's pose there), or the identity while folded.
        /// </summary>
        internal static void Set(PhysicsFrame held, Double3 origin, Quaternion rotation)
        {
            bool holding = held != null;
            ulong scope = holding && held.Owner != null ? held.Owner.InstanceId : 0UL;
            if (!holding) { origin = Double3.Zero; rotation = Quaternion.identity; }
            rotation = Normalized(rotation);
            if (holding != _holding || scope != _scope || held != _frame || origin != _pt || !rotation.Equals(_pr)) Version++;
            if (holding && !_holding) _reflectionValid = false;
            _holding = holding;
            _frame = held;
            _scope = scope;
            _pt = origin;
            _pr = rotation;
            _prInverse = Quaternion.Inverse(rotation);
        }

        private static Quaternion Normalized(Quaternion q)
        {
            double m = Math.Sqrt((double)q.x * q.x + (double)q.y * q.y + (double)q.z * q.z + (double)q.w * q.w);
            return m > 1e-9 ? new Quaternion((float)(q.x / m), (float)(q.y / m), (float)(q.z / m), (float)(q.w / m)) : Quaternion.identity;
        }

        /// <summary>
        /// Write every posed root at its scope-space pose seen from the scene. A root of another scope than the held one, or
        /// every Nebula root while folded, goes back to its scope-space pose and is no longer posed.
        /// </summary>
        internal static void PoseRoots()
        {
            for (int i = RootList.Count - 1; i >= 0; i--)
            {
                var r = RootList[i];
                if (r.T == null) { Remove(i); continue; }
                bool posed = Holding && (r.Kind == Kind.Anchored || r.Scope == _scope);
                if (r.Kind == Kind.Anchored) r.Scope = _scope;
                var p = posed ? ScopeToScene(r.Position) : r.Position;
                var q = posed ? ScopeToScene(r.Rotation) : r.Rotation;
                Write(r, p.ToVector3(), q);
                if (!posed && r.Kind != Kind.Anchored) Remove(i);
            }
        }

        private static void Write(Root r, Vector3 position, Quaternion rotation)
        {
            r.T.GetPositionAndRotation(out var p, out var q);
            if (!p.Equals(position) || !q.Equals(rotation)) r.T.SetPositionAndRotation(position, rotation);
            // What Unity holds after the write (a rotation may come back normalised): the next pass compares against it.
            r.T.GetPositionAndRotation(out r.WrittenPosition, out r.WrittenRotation);
            r.Written = true;
        }

        // ------------------------------------------------------------------------------------ Nebula's own writes

        /// <summary>
        /// Write a pose given in the scope's own space onto <paramref name="e"/>'s transform (Nebula's interpolation, a
        /// placement from the wire): converted into the scene when the scope is posed, and remembered in double so the
        /// replica is posed with the scope from then on.
        /// </summary>
        internal static void PlaceEntity(NetworkIdentity e, Double3 position, Quaternion rotation)
        {
            var t = e.transform;
            if (!Holding || e.InstanceId != _scope)
            {
                t.SetPositionAndRotation(position.ToVector3(), rotation);
                return;
            }
            if (!Qualifies(e))
            {
                t.SetPositionAndRotation(ScopeToScene(position).ToVector3(), ScopeToScene(rotation));
                return;
            }
            if (!Roots.TryGetValue(t, out var r)) r = Add(t, Kind.Entity, _scope, e, null, null);
            r.Position = position;
            r.Rotation = rotation;
            Write(r, ScopeToScene(position).ToVector3(), ScopeToScene(rotation));
        }

        /// <summary>
        /// Write a pose given in the scene onto <paramref name="e"/>'s transform (a crossing converted through the carriers,
        /// which stand in the scene): remembered in the scope's space when the replica is posed with the scope.
        /// </summary>
        internal static void PlaceEntityInScene(NetworkIdentity e, Vector3 position, Quaternion rotation)
        {
            var t = e.transform;
            t.SetPositionAndRotation(position, rotation);
            if (!Holding || e.InstanceId != _scope || !Qualifies(e)) return;
            if (!Roots.TryGetValue(t, out var r)) r = Add(t, Kind.Entity, _scope, e, null, null);
            else Adopt(r);
            t.GetPositionAndRotation(out r.WrittenPosition, out r.WrittenRotation);
            r.Written = true;
        }

        /// <summary>
        /// The scope's origin moved by <paramref name="delta"/> (a scope shift): a posed root's scope-space pose moves with it
        /// and its transform is left where it is (the scene does not move); anything else moves as before.
        /// </summary>
        internal static void Shift(Transform t, Vector3 delta)
        {
            if (Roots.TryGetValue(t, out var r) && Holding && r.Scope == _scope)
            {
                if (r.Written && !IsWritten(r)) Adopt(r);
                r.Position += delta;
                return;
            }
            t.position += delta;
        }

        /// <summary>
        /// A scope's origin moved by <paramref name="delta"/> (<paramref name="frameId"/> as <see cref="World.ScopeFrames.FrameIdOf"/>
        /// names it): every <see cref="ScopeAnchored"/> object of the scope the client draws moves with it, in the scope's
        /// space, so it stays where it is in the scene (the scope is the anchored objects' space; a game does not move them
        /// itself). Called by the scope shifts after Nebula's own objects moved.
        /// </summary>
        internal static void ShiftAnchored(ulong frameId, Vector3 delta)
        {
            if (Anchored.Count == 0 || delta == Vector3.zero || !PhysicsFrames.RendersFrames) return;
            ulong scope = Holding ? _scope : InstanceScenes.View;
            if (World.ScopeFrames.FrameIdOf(scope) != frameId) return;
            for (int i = 0; i < Anchored.Count; i++)
            {
                var a = Anchored[i];
                if (a == null || !Roots.TryGetValue(a.transform, out var r)) continue;
                if (r.Written && !IsWritten(r)) Adopt(r);
                r.Position += delta;
                // Folded, the scene is the scope's space: it moves as the rest of the scope did.
                if (!Holding) Write(r, r.Position.ToVector3(), r.Rotation);
            }
        }

        /// <summary>Put a runtime container of the scope's own space at <paramref name="position"/> in that space (unturned).</summary>
        internal static void PlaceContainer(Container c, Double3 position)
        {
            var t = c.transform;
            if (!Holding || c.InstanceId != _scope || !Qualifies(c))
            {
                if (Roots.ContainsKey(t)) Roots[t].Position = position;
                t.position = position.ToVector3();
                return;
            }
            if (!Roots.TryGetValue(t, out var r)) r = Add(t, Kind.Container, _scope, null, c, null);
            r.Position = position;
            r.Rotation = Quaternion.identity;
            Write(r, ScopeToScene(position).ToVector3(), ScopeToScene(Quaternion.identity));
        }

        // ------------------------------------------------------------------------------------ reading the scope's space

        /// <summary>
        /// <paramref name="t"/>'s pose in its scope's own space: composed in double from the posed root above it (or itself)
        /// when there is one, its transform otherwise (an object Nebula does not pose stands in the scope's space).
        /// </summary>
        internal static void ScopePoseOf(Transform t, out Double3 position, out Quaternion rotation)
        {
            if (RootList.Count > 0 && PhysicsFrames.RendersFrames && TryRootOf(t, out var r))
            {
                if (r.Written && !IsWritten(r)) Adopt(r);
                if (r.T == t)
                {
                    position = r.Position;
                    rotation = r.Rotation;
                    return;
                }
                var s = RootScale(r.T);
                var local = PhysicsFrames.PointIn(t, Vector3.zero, r.T);
                position = r.Position + PhysicsFrames.Rotate(r.Rotation, new Double3(local.X * s.x, local.Y * s.y, local.Z * s.z));
                rotation = r.Rotation * PhysicsFrames.RotationIn(t, r.T);
                return;
            }
            t.GetPositionAndRotation(out var p, out rotation);
            position = Double3.From(p);
        }

        /// <summary>
        /// The matrix that takes <paramref name="t"/>'s local coordinates to its scope's own space: its local-to-world matrix,
        /// through the scope-space pose of the posed root above it when there is one (a container's cached box stays in
        /// the scope's space, as the registry and the wire need it).
        /// </summary>
        internal static bool TryScopeMatrix(Transform t, out Matrix4x4 matrix)
        {
            matrix = default;
            if (RootList.Count == 0 || !PhysicsFrames.RendersFrames || !TryRootOf(t, out var r) || r.Kind == Kind.Anchored) return false;
            if (r.Written && !IsWritten(r)) Adopt(r);
            var root = Matrix4x4.TRS(r.Position.ToVector3(), r.Rotation, RootScale(r.T));
            if (t == r.T)
            {
                matrix = root;
                return true;
            }
            // Composed from the local poses in between, not through the scene's matrices: those are floats wherever the
            // root is posed now, 200 km out about a held planet.
            var below = Matrix4x4.identity;
            int hops = 0;
            for (var p = t; p != null && p != r.T && hops < 256; p = p.parent, hops++)
                below = Matrix4x4.TRS(p.localPosition, p.localRotation, p.localScale) * below;
            matrix = root * below;
            return true;
        }

        /// <summary>
        /// A posed root's scale: its own, times its parent's (a container's runtime root, unturned and unscaled). Its
        /// <c>lossyScale</c> is one only to a float's noise once it is turned into the scene, different each time it is
        /// written again, which a child 200 km out would carry as centimetres.
        /// </summary>
        private static Vector3 RootScale(Transform t)
        {
            var s = t.localScale;
            return t.parent == null ? s : Vector3.Scale(t.parent.lossyScale, s);
        }

        /// <summary>Whether anything is posed with a scope now, or was (a cache may need <see cref="TryScopeMatrix"/>): false on a worker.</summary>
        internal static bool MayPose => RootList.Count > 0 && PhysicsFrames.RendersFrames;

        private static bool TryRootOf(Transform t, out Root root)
        {
            int hops = 0;
            for (var p = t; p != null && hops < 256; p = p.parent, hops++)
                if (Roots.TryGetValue(p, out root)) return true;
            root = null;
            return false;
        }

        // ------------------------------------------------------------------------------------ ScopeAnchored

        internal static void Anchor(ScopeAnchored a)
        {
            if (a == null || Anchored.Contains(a)) return;
            Anchored.Add(a);
            // Enabled: its transform is its pose in the scope's own space (as authored), posed from the next pass on.
            if (!Roots.ContainsKey(a.transform))
            {
                var r = new Root { T = a.transform, Kind = Kind.Anchored, Anchored = a, Scope = _scope };
                a.transform.GetPositionAndRotation(out var p, out var q);
                r.Position = Double3.From(p);
                r.Rotation = q;
                Roots[a.transform] = r;
                RootList.Add(r);
            }
        }

        internal static void Unanchor(ScopeAnchored a)
        {
            Anchored.Remove(a);
            if (a == null || !Roots.TryGetValue(a.transform, out var r)) return;
            if (r.Written && !IsWritten(r)) Adopt(r);
            // Back at its scope-space pose, as it was enabled.
            a.transform.SetPositionAndRotation(r.Position.ToVector3(), r.Rotation);
            RootList.Remove(r);
            Roots.Remove(a.transform);
        }

        internal static void SetAnchoredPose(ScopeAnchored a, Double3 position, Quaternion rotation)
        {
            if (!Roots.TryGetValue(a.transform, out var r))
            {
                a.transform.SetPositionAndRotation(ScopeToScene(position).ToVector3(), ScopeToScene(rotation));
                return;
            }
            r.Position = position;
            r.Rotation = rotation;
            Write(r, ScopeToScene(position).ToVector3(), ScopeToScene(rotation));
        }

        internal static void AnchoredPose(ScopeAnchored a, out Double3 position, out Quaternion rotation)
        {
            if (Roots.TryGetValue(a.transform, out var r))
            {
                if (r.Written && !IsWritten(r)) Adopt(r);
                position = r.Position;
                rotation = r.Rotation;
                return;
            }
            a.transform.GetPositionAndRotation(out var p, out rotation);
            position = SceneToScope(Double3.From(p));
            rotation = SceneToScope(rotation);
        }

        // ------------------------------------------------------------------------------------ lighting

        private static bool _probeValid;
        private static SphericalHarmonicsL2 _probeBase, _probeWritten;
        private static Quaternion _probeTurn = Quaternion.identity;
        private static bool _reflectionValid;
        private static Quaternion _reflectionFrom = Quaternion.identity;

        /// <summary>Turn the ambient probe with the scope, and raise <see cref="ReflectionRefreshDue"/> when it has turned far enough.</summary>
        internal static void UpdateLighting()
        {
            if (Holding && RotateAmbientProbe)
            {
                var current = RenderSettings.ambientProbe;
                bool force = false;
                if (!_probeValid) { _probeBase = current; _probeValid = true; force = true; }
                else if (current != _probeWritten) { _probeBase = current; force = true; }
                if (force || AngleDegrees(_probeTurn, _prInverse) >= Mathf.Max(0f, AmbientProbeStepDegrees))
                {
                    _probeWritten = Rotate(_probeBase, _prInverse);
                    _probeTurn = _prInverse;
                    RenderSettings.ambientProbe = _probeWritten;
                }
            }
            else RestoreProbe();

            if (!Holding) { _reflectionValid = false; return; }
            if (!_reflectionValid) { _reflectionFrom = _pr; _reflectionValid = true; return; }
            float threshold = ReflectionRefreshDegrees;
            if (threshold <= 0f || ReflectionRefreshDue == null) return;
            double turned = AngleDegrees(_reflectionFrom, _pr);
            if (turned < threshold) return;
            _reflectionFrom = _pr;
            try { ReflectionRefreshDue.Invoke((float)turned); }
            catch (Exception e) { NebulaLog.Error($"ClientScene.ReflectionRefreshDue threw: {e}"); }
        }

        /// <summary>The probe back as the game set it, unless the game set another since.</summary>
        private static void RestoreProbe()
        {
            if (!_probeValid) return;
            _probeValid = false;
            if (RenderSettings.ambientProbe == _probeWritten) RenderSettings.ambientProbe = _probeBase;
        }

        /// <summary>The angle between two rotations in degrees, taken in double (a float's acos cannot see below a few hundredths of a degree).</summary>
        internal static double AngleDegrees(Quaternion a, Quaternion b)
        {
            var d = Quaternion.Inverse(a) * b;
            double v = Math.Sqrt((double)d.x * d.x + (double)d.y * d.y + (double)d.z * d.z);
            return 2.0 * Math.Atan2(v, Math.Abs((double)d.w)) * (180.0 / Math.PI);
        }

        private static Vector3[] _directions;
        private static double[,] _fit;
        private static Vector3[] _turned;
        private static Color[] _values;

        /// <summary>
        /// <paramref name="probe"/> turned by <paramref name="rotation"/>: the turned probe lights a direction d as the
        /// original lit <c>rotation⁻¹ d</c>. Fitted exactly by least squares from the probe evaluated in 26 directions,
        /// so it holds whatever basis convention Unity keeps the coefficients in.
        /// </summary>
        internal static SphericalHarmonicsL2 Rotate(SphericalHarmonicsL2 probe, Quaternion rotation)
        {
            EnsureFit();
            var inverse = Quaternion.Inverse(rotation);
            for (int i = 0; i < _directions.Length; i++) _turned[i] = inverse * _directions[i];
            probe.Evaluate(_turned, _values);
            var result = new SphericalHarmonicsL2();
            for (int k = 0; k < 9; k++)
            {
                double r = 0, g = 0, b = 0;
                for (int i = 0; i < _directions.Length; i++)
                {
                    double w = _fit[k, i];
                    r += w * _values[i].r;
                    g += w * _values[i].g;
                    b += w * _values[i].b;
                }
                result[0, k] = (float)r;
                result[1, k] = (float)g;
                result[2, k] = (float)b;
            }
            return result;
        }

        private static void EnsureFit()
        {
            if (_fit != null) return;
            var dirs = new List<Vector3>(26);
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                        if (x != 0 || y != 0 || z != 0) dirs.Add(new Vector3(x, y, z).normalized);
            _directions = dirs.ToArray();
            int n = _directions.Length;
            _turned = new Vector3[n];
            _values = new Color[n];
            // The basis: each coefficient alone, evaluated in every direction.
            var m = new double[n, 9];
            for (int k = 0; k < 9; k++)
            {
                var unit = new SphericalHarmonicsL2();
                unit[0, k] = 1f;
                unit.Evaluate(_directions, _values);
                for (int i = 0; i < n; i++) m[i, k] = _values[i].r;
            }
            // (MᵀM)⁻¹ Mᵀ.
            var a = new double[9, 18];
            for (int r = 0; r < 9; r++)
            {
                for (int c = 0; c < 9; c++)
                {
                    double s = 0;
                    for (int i = 0; i < n; i++) s += m[i, r] * m[i, c];
                    a[r, c] = s;
                }
                a[r, 9 + r] = 1.0;
            }
            for (int col = 0; col < 9; col++)
            {
                int pivot = col;
                for (int r = col + 1; r < 9; r++) if (Math.Abs(a[r, col]) > Math.Abs(a[pivot, col])) pivot = r;
                if (pivot != col) for (int c = 0; c < 18; c++) { var tmp = a[col, c]; a[col, c] = a[pivot, c]; a[pivot, c] = tmp; }
                double d = a[col, col];
                for (int c = 0; c < 18; c++) a[col, c] /= d;
                for (int r = 0; r < 9; r++)
                {
                    if (r == col) continue;
                    double f = a[r, col];
                    if (f == 0) continue;
                    for (int c = 0; c < 18; c++) a[r, c] -= f * a[col, c];
                }
            }
            _fit = new double[9, n];
            for (int k = 0; k < 9; k++)
                for (int i = 0; i < n; i++)
                {
                    double s = 0;
                    for (int j = 0; j < 9; j++) s += a[k, 9 + j] * m[i, j];
                    _fit[k, i] = s;
                }
        }

        // ------------------------------------------------------------------------------------ objects left unposed

        private static readonly HashSet<GameObject> Warned = new HashSet<GameObject>();
        private static readonly HashSet<GameObject> Checked = new HashSet<GameObject>();
        private static readonly HashSet<GameObject> PosedByGame = new HashSet<GameObject>();

        /// <summary>
        /// Mark a top-level object as posed by the game in the scene itself (as a <see cref="PosedInScene"/> component
        /// does), so the client does not warn that nothing poses it with the scope. Nothing is written to it. Mark it before
        /// the client first holds a frame with it loaded: an object already warned about stays warned about. The mark lasts
        /// until <see cref="UnmarkPosedInScene"/> or until the object is destroyed, across sessions.
        /// </summary>
        /// <param name="root">The top-level object (a pool's root, a far-ground root, a telegraph view).</param>
        public static void MarkPosedInScene(GameObject root)
        {
            if (root != null) PosedByGame.Add(root);
        }

        /// <summary>Take back <see cref="MarkPosedInScene"/>; an object scanned already is not warned about later.</summary>
        /// <param name="root">The object marked.</param>
        public static void UnmarkPosedInScene(GameObject root)
        {
            if (root != null) PosedByGame.Remove(root);
        }

        /// <summary>
        /// Whether <paramref name="root"/> is posed by the game in the scene: marked with <see cref="MarkPosedInScene"/> or
        /// carrying a <see cref="PosedInScene"/> component.
        /// </summary>
        /// <param name="root">The object.</param>
        /// <returns>True when the client leaves it to the game.</returns>
        public static bool IsPosedInScene(GameObject root) =>
            root != null && (PosedByGame.Contains(root) || root.TryGetComponent<PosedInScene>(out _));
        private static readonly HashSet<Scene> FrameScenes = new HashSet<Scene>();
        private static readonly List<GameObject> RootScratch = new List<GameObject>();
        private static float _nextScan;
        private static GameObject _persistentProbe;

        /// <summary>How many objects were warned about (tests).</summary>
        internal static int WarnedCount => Warned.Count;

        /// <summary>Whether <paramref name="go"/> was warned about (tests).</summary>
        internal static bool WarnedAbout(GameObject go) => go != null && Warned.Contains(go);

        /// <summary>
        /// While a frame is held, at most once a second: warn once for each top-level object of a loaded scene that is drawn
        /// (it has a renderer or a light), that nothing poses with the scope, and that stands in no frame. It keeps its
        /// scope-space pose, which is drawn about the held frame rather than where it is in the scope (D31).
        /// </summary>
        internal static void WarnUnposed(List<PhysicsFrame> frames, Transform anchor, bool now = false)
        {
            if (!Holding || (!now && Time.realtimeSinceStartup < _nextScan)) return;
            _nextScan = Time.realtimeSinceStartup + 1f;
            FrameScenes.Clear();
            for (int i = 0; i < frames.Count; i++)
            {
                var clusters = frames[i].Clusters;
                for (int c = 0; c < clusters.Count; c++) if (clusters[c].Scene.IsValid()) FrameScenes.Add(clusters[c].Scene);
            }
            for (int s = 0; s < SceneManager.sceneCount; s++) Scan(SceneManager.GetSceneAt(s), anchor);
            if (Application.isPlaying)
            {
                if (_persistentProbe == null)
                {
                    _persistentProbe = new GameObject("Nebula client scene probe") { hideFlags = HideFlags.HideAndDontSave };
                    UnityEngine.Object.DontDestroyOnLoad(_persistentProbe);
                }
                Scan(_persistentProbe.scene, anchor);
            }
            FrameScenes.Clear();
        }

        private static void Scan(Scene scene, Transform anchor)
        {
            if (!scene.IsValid() || !scene.isLoaded || FrameScenes.Contains(scene)) return;
            RootScratch.Clear();
            scene.GetRootGameObjects(RootScratch);
            var anchorRoot = anchor != null ? anchor.root : null;
            for (int i = 0; i < RootScratch.Count; i++)
            {
                var go = RootScratch[i];
                if (go == null || go == _persistentProbe) continue;
                if (Checked.Contains(go)) continue;
                var t = go.transform;
                if (Roots.ContainsKey(t) || t == anchorRoot || t == ContainerRegistry.RuntimeRoot) continue;
                Checked.Add(go);
                if (go.TryGetComponent<ScopeAnchored>(out _) || go.TryGetComponent<NetworkIdentity>(out _) || go.TryGetComponent<Container>(out _)) continue;
                if (IsPosedInScene(go)) continue;
                if (go.GetComponentInChildren<Camera>(true) != null || go.TryGetComponent<Canvas>(out _)) continue;
                if (go.GetComponentInChildren<Renderer>(true) == null && go.GetComponentInChildren<Light>(true) == null) continue;
                if (!Warned.Add(go)) continue;
                NebulaLog.Warn($"'{go.name}' is drawn in the scope's scene but nothing poses it with the scope: while this client holds the frame of " +
                    $"'{(_frame != null && _frame.Owner != null ? _frame.Owner.name : "?")}' at its simulation pose, it stays at its scope-space pose, about " +
                    "the held frame. Add a ScopeAnchored component to have Nebula pose it with the scope (a sun, a sky, a far planet placed in scope " +
                    "coordinates), or put it in a frame; if the game already places it in the scene through Nebula's conversions (far ground, pooled " +
                    "effects), add a PosedInScene component or call ClientScene.MarkPosedInScene (docs/frame-clusters.md D31).");
            }
            RootScratch.Clear();
        }
    }
}
