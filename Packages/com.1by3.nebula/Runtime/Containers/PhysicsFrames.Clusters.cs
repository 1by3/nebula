using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nebula
{
    // Frame clusters (docs/frame-clusters.md, M2): a worker simulates each group of far-apart members of a frame in a
    // cluster of its own, each with its own scene and floating origin. The pass that keeps them grouped, the moves
    // between them, and the current cluster the frame-wide members answer for.
    public static partial class PhysicsFrames
    {
        /// <summary>
        /// The cluster the frame-wide members of its frame (<see cref="PhysicsFrame.Root"/>, <see cref="PhysicsFrame.Scene"/>,
        /// <see cref="PhysicsFrame.PhysicsScene"/>, <see cref="PhysicsFrame.Origin"/>, the conversions) answer for, and of
        /// every frame around it for the cluster its carrier stands in (<c>docs/frame-clusters.md</c> D7). A worker sets it
        /// around every callback it makes for an entity (<see cref="NetworkBehaviour.NetworkTick"/>,
        /// <see cref="NetworkBehaviour.RemoteTick"/>, RPC handlers, <see cref="NetworkBehaviour.OnOriginShifted"/>, spawn
        /// and despawn, the crossing policy, handover) to the cluster the entity is in, so a behaviour that works on its own
        /// entity and what is near it reads the right scene and origin without naming one. Null outside those callbacks: a
        /// frame then answers for its cluster with the most authoritative entities. Always null on a client, which keeps
        /// one cluster per frame.
        /// </summary>
        public static FrameCluster Current { get; internal set; }

        /// <summary>
        /// How often, in worker ticks, each frame's clusters are brought up to date (<see cref="ClusterPass"/>): members
        /// regrouped, clusters merged and split, origins moved. Default 8.
        /// </summary>
        public static int ClusterPassTicks = 8;

        /// <summary>
        /// The largest cluster on this worker at the last pass: the longest side, in metres, of the box around one
        /// cluster's members (<c>docs/frame-clusters.md</c> D5). A cluster is never cut, so a chain of members closer
        /// than <see cref="PhysicsFrame.ClusterReach"/> to each other is one long cluster, simulated less precisely at its
        /// ends; this makes that case visible. Past <see cref="ClusterExtentWarning"/> the worker logs a warning, at most
        /// once a minute per frame.
        /// </summary>
        public static double LargestClusterExtent { get; private set; }

        /// <summary>
        /// Worker: the largest <see cref="PhysicsFrame.FarthestSimulated"/> of any frame at the last pass, in metres: how far
        /// from Unity's origin anything this worker simulates in a physics frame stands (<c>docs/frame-clusters.md</c> D37).
        /// </summary>
        public static double FarthestSimulated { get; private set; }

        /// <summary>How many times a worker moved a cluster's origin (a shift of every member at once; tests and profiling).</summary>
        internal static long ClusterOriginShifts;

        /// <summary>How many members a worker moved from one cluster to another (merges, splits, placements; tests and profiling).</summary>
        internal static long ClusterMemberMoves;

        /// <summary>The cluster size, in metres, past which the worker warns (<see cref="LargestClusterExtent"/>): 16 km, where floats are 2 mm apart at the ends.</summary>
        public static float ClusterExtentWarning = 16384f;

        /// <summary>
        /// What <see cref="Near(Component)"/> and <see cref="Near(PhysicsFrame, Double3)"/> return: while it is open, the
        /// cluster it names is <see cref="Current"/>, as inside that entity's callback. Disposing it puts the previous
        /// current cluster back; a second <c>Dispose</c> does nothing. Use it in a <c>using</c> statement. A default
        /// (empty) scope changes nothing.
        /// </summary>
        public struct NearScope : IDisposable
        {
            private readonly FrameCluster _previous;
            private readonly ScopeCluster _previousScope;
            private bool _set;

            internal NearScope(FrameCluster previous)
            {
                _previous = previous;
                _previousScope = ScopeClusters.Current;
                _set = true;
            }

            /// <summary>Put back the current cluster this scope replaced. Does nothing the second time, or for an empty scope.</summary>
            public void Dispose()
            {
                if (!_set) return;
                _set = false;
                Current = _previous != null && _previous.Released ? null : _previous;
                ScopeClusters.Current = _previousScope != null && _previousScope.Released ? null : _previousScope;
            }
        }

        /// <summary>Make <paramref name="cluster"/> current until the returned scope is disposed.</summary>
        internal static NearScope Enter(FrameCluster cluster)
        {
            var scope = new NearScope(Current);
            Current = cluster;
            return scope;
        }

        /// <summary>
        /// Make the cluster <paramref name="entity"/> is simulated in current until the returned scope is disposed (none,
        /// for an entity in no frame). Does nothing on a client.
        /// </summary>
        internal static NearScope Enter(NetworkIdentity entity)
        {
            if (RendersFrames || ReferenceEquals(entity, null) || entity == null) return default;
            var scope = Enter(SimulationClusterOf(entity));
            // And the scope cluster its root container stands in (docs/frame-clusters.md D26).
            ScopeClusters.Current = ScopeClusters.ClusterOf(entity);
            return scope;
        }

        /// <summary>The cluster of its own space's frame <paramref name="entity"/> is simulated in, or null in no frame.</summary>
        internal static FrameCluster SimulationClusterOf(NetworkIdentity entity)
        {
            var space = entity.Space;
            var frame = space != null ? space.Frame : null;
            if (frame == null) return null;
            var clusters = frame.Clusters;
            return clusters.Count == 1 ? clusters[0] : frame.ClusterOf(entity) ?? frame.Primary;
        }

        /// <summary>The cluster <paramref name="frame"/>'s frame-wide members answer for now (see <see cref="Current"/>).</summary>
        internal static FrameCluster ClusterFor(PhysicsFrame frame) => CurrentFor(frame) ?? frame.Primary;

        /// <summary>The cluster of <paramref name="frame"/> the current cluster names (itself, or the one its frame's carrier stands in), or null.</summary>
        internal static FrameCluster CurrentFor(PhysicsFrame frame)
        {
            var current = Current;
            if (current == null || current.Released) return null;
            if (current.Frame == frame) return current;
            int hops = 0;
            for (var s = current.Frame.Owner; s != null && hops <= ContainerRegistry.ChainBound; s = s.Space, hops++)
            {
                if (s.Space == null || s.Space.Frame != frame) continue;
                return frame.ClusterUnder(s.transform);
            }
            return null;
        }

        /// <summary>
        /// Whether <paramref name="c"/> is reporting contacts again because its entity just changed cluster
        /// (<c>docs/frame-clusters.md</c> D10): true during the worker tick of the change and the tick after it. Unity
        /// raises <c>OnCollisionEnter</c> and <c>OnTriggerEnter</c> again on the first step after a body moves to another
        /// physics scene, for everything it was already touching; a handler that must act once per real entry (a damage
        /// zone, a pickup) ignores the call while this is true. In a frame whose clusters share a scene
        /// (<see cref="ClusterScenes.Shared"/>) a cluster change is a re-pose within the scene, which raises nothing again
        /// (D20), so this stays false.
        /// </summary>
        /// <param name="c">The entity, or any component on it or under it.</param>
        public static bool IsReentry(Component c)
        {
            if (c == null) return false;
            var id = c as NetworkIdentity;
            if (id == null) id = c.GetComponentInParent<NetworkIdentity>();
            if (id == null || !id.HasChangedCluster || !id.ChangedClusterScene) return false;
            uint since = NetworkTime.Tick - id.ChangedClusterAtTick;
            return since <= 1;
        }

        /// <summary>Whether this process may give <paramref name="frame"/> more clusters: a worker with real physics scenes to put them in.</summary>
        private static bool CanAddClusters(PhysicsFrame frame) =>
            !RendersFrames && frame.OwnsScene && (Application.isPlaying || SceneFactory != null);

        private static Vector3Int CellOf(Double3 p, double reach) =>
            new Vector3Int((int)Math.Floor(p.X / reach), (int)Math.Floor(p.Y / reach), (int)Math.Floor(p.Z / reach));

        private static double ReachOf(PhysicsFrame frame) => Math.Max(1.0, frame.ClusterReach);

        /// <summary>
        /// The most cells one member occupies by its box (<see cref="CellsOfMember"/>): a member container larger than
        /// that (16 cells a side, 32 km at the default reach) occupies only the cell of its centre.
        /// </summary>
        private const int MaxMemberCells = 4096;

        private static readonly List<Vector3Int> _memberCells = new List<Vector3Int>();

        /// <summary>
        /// The cells a member at frame-local <paramref name="p"/> occupies (D3): the cell of its position and, for a
        /// member that is a container, every cell its box overlaps. Two members closer than the reach must share a
        /// cluster, and a container kilometres across (a planet's leased octant) is close to everything along its faces,
        /// not only to what is near its centre.
        /// </summary>
        private static void CellsOfMember(Transform t, Double3 p, double reach, List<Vector3Int> into)
        {
            Container box = null;
            if (t != null) t.TryGetComponent(out box);
            CellsOfMember(t, box, p, reach, into);
        }

        /// <summary><see cref="CellsOfMember(Transform, Double3, double, List{Vector3Int})"/> with the member's container (or null) already known.</summary>
        private static void CellsOfMember(Transform t, Container box, Double3 p, double reach, List<Vector3Int> into)
        {
            into.Clear();
            var cell = CellOf(p, reach);
            into.Add(cell);
            if (t == null || box == null) return;
            var h = box.Size * 0.5f;
            if (h.x <= 0f && h.y <= 0f && h.z <= 0f) return;
            var r = t.localRotation;
            var ax = r * new Vector3(h.x, 0f, 0f);
            var ay = r * new Vector3(0f, h.y, 0f);
            var az = r * new Vector3(0f, 0f, h.z);
            var e = new Double3(
                Math.Abs(ax.x) + Math.Abs(ay.x) + Math.Abs(az.x),
                Math.Abs(ax.y) + Math.Abs(ay.y) + Math.Abs(az.y),
                Math.Abs(ax.z) + Math.Abs(ay.z) + Math.Abs(az.z));
            var c = p + Double3.From(r * box.Center);
            var lo = CellOf(c - e, reach);
            var hi = CellOf(c + e, reach);
            long n = (long)(hi.x - lo.x + 1) * (hi.y - lo.y + 1) * (hi.z - lo.z + 1);
            if (n > MaxMemberCells && !box.WarnedLargeMember)
            {
                box.WarnedLargeMember = true;
                NebulaLog.Warn($"{box.ContainerId} is a member of a physics frame {box.Size.x / 1000f:0.#} x {box.Size.y / 1000f:0.#} x {box.Size.z / 1000f:0.#} km across, more than {MaxMemberCells} cells of the frame's ClusterReach ({reach:0} m): it is grouped by its centre alone, and everything in it is always simulated in one cluster, at the precision of its distance from that cluster's origin (docs/frame-clusters.md 8b). Put large regions in the frame as chunks or smaller containers.");
            }
            if (n <= 1 || n > MaxMemberCells) return;
            for (int x = lo.x; x <= hi.x; x++)
                for (int y = lo.y; y <= hi.y; y++)
                    for (int z = lo.z; z <= hi.z; z++)
                    {
                        var k = new Vector3Int(x, y, z);
                        if (k != cell) into.Add(k);
                    }
        }

        /// <summary>Read the cluster's members afresh into <see cref="FrameCluster.Infos"/> when Nebula changed them or their count changed.</summary>
        private static void EnsureInfos(FrameCluster c)
        {
            var root = c.Root;
            var infos = c.Infos;
            if (root == null) { infos.Clear(); return; }
            int count = root.childCount;
            if (!c.InfosDirty && infos.Count == count) return;
            c.InfosDirty = false;
            infos.Clear();
            for (int i = 0; i < count; i++)
            {
                var t = root.GetChild(i);
                t.TryGetComponent(out Container box);
                t.TryGetComponent(out NetworkIdentity id);
                infos.Add(new FrameCluster.MemberInfo { T = t, Box = box, Id = id, Position = c.MemberOrigin + t.localPosition });
            }
        }

        /// <summary>Work out a cluster's cells from its members when they are not known.</summary>
        private static void EnsureCells(FrameCluster c)
        {
            if (!c.CellsDirty) return;
            c.CellsDirty = false;
            c.Cells.Clear();
            c.Frame.CellOwnersDirty = true;
            if (c.Root == null) return;
            double reach = ReachOf(c.Frame);
            for (int i = 0; i < c.Root.childCount; i++)
            {
                var t = c.Root.GetChild(i);
                CellsOfMember(t, c.MemberOrigin + t.localPosition, reach, _memberCells);
                for (int k = 0; k < _memberCells.Count; k++) c.Cells.Add(_memberCells[k]);
            }
            _memberCells.Clear();
        }

        /// <summary>A member of <paramref name="cluster"/> stands at <paramref name="frameLocal"/>: its cell is the cluster's until the next pass.</summary>
        internal static void NoteCell(PhysicsFrame frame, FrameCluster cluster, Double3 frameLocal)
        {
            if (cluster.CellsDirty) return;
            var cell = CellOf(frameLocal, ReachOf(frame));
            cluster.Cells.Add(cell);
            if (!frame.CellOwnersDirty) frame.CellOwners.TryAdd(cell, cluster);
        }

        /// <summary><see cref="NoteCell(PhysicsFrame, FrameCluster, Double3)"/> for member <paramref name="t"/>: every cell it occupies.</summary>
        internal static void NoteCells(PhysicsFrame frame, FrameCluster cluster, Transform t, Double3 frameLocal)
        {
            if (cluster.CellsDirty) return;
            CellsOfMember(t, frameLocal, ReachOf(frame), _memberCells);
            for (int k = 0; k < _memberCells.Count; k++)
            {
                cluster.Cells.Add(_memberCells[k]);
                if (!frame.CellOwnersDirty) frame.CellOwners.TryAdd(_memberCells[k], cluster);
            }
            _memberCells.Clear();
        }

        /// <summary>
        /// A member container's box was set or changed after it was placed (a runtime container gets its size once it
        /// stands in its parent's frame): if the box reaches a cluster its own cluster does not, it joins that one now,
        /// as it would at the next pass.
        /// </summary>
        internal static void FitMember(PhysicsFrame frame, Transform t)
        {
            if (frame == null || t == null || frame.Cluster.Root == null || !MayChangeCluster(frame)) return;
            var own = frame.ClusterOfRoot(t.parent);
            if (own == null) return;
            var at = own.Anchors.TryGetValue(t, out var anchor) && anchor.Written.Equals(t.localPosition) ? anchor.FrameLocal : own.MemberOrigin + t.localPosition;
            var cluster = ClusterForMember(frame, at, t);
            if (cluster != own) MoveToCluster(frame, t, cluster);
            NoteCells(frame, cluster, t, at);
            ClaimMember(frame, cluster, t, at);
        }

        /// <summary>See <see cref="PhysicsFrame.ClusterAt(Double3)"/>.</summary>
        internal static FrameCluster ClusterNear(PhysicsFrame frame, Double3 frameLocal)
        {
            var clusters = frame.Clusters;
            if (clusters.Count == 1 && !CanAddClusters(frame)) return clusters[0];
            _nearCells.Clear();
            _nearCells.Add(CellOf(frameLocal, ReachOf(frame)));
            return ClusterNear(frame, _nearCells, null);
        }

        private static readonly List<Vector3Int> _nearCells = new List<Vector3Int>();

        /// <summary>The cluster other than <paramref name="except"/> that owns one of <paramref name="cells"/>, else one touching one of them.</summary>
        private static FrameCluster ClusterNear(PhysicsFrame frame, List<Vector3Int> cells, FrameCluster except)
        {
            var clusters = frame.Clusters;
            for (int i = 0; i < clusters.Count; i++)
            {
                if (clusters[i] == except) continue;
                EnsureCells(clusters[i]);
                for (int k = 0; k < cells.Count; k++)
                    if (clusters[i].Cells.Contains(cells[k])) return clusters[i];
            }
            for (int i = 0; i < clusters.Count; i++)
            {
                if (clusters[i] == except) continue;
                for (int k = 0; k < cells.Count; k++)
                    if (Touches(clusters[i], cells[k])) return clusters[i];
            }
            return null;
        }

        private static bool Touches(FrameCluster c, Vector3Int cell)
        {
            if (c.Cells.Count == 0) return false;
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                        if (c.Cells.Contains(new Vector3Int(cell.x + x, cell.y + y, cell.z + z))) return true;
            return false;
        }

        /// <summary>
        /// The cluster a member placed at <paramref name="frameLocal"/> belongs in between passes (<c>docs/frame-clusters.md</c>
        /// §3): <paramref name="member"/>'s own cluster while that is near the point, else the cluster that owns the
        /// point's cell or one touching it (any cell a member container's box overlaps counts), else an empty cluster,
        /// else a new one about the point. A member alone in its cluster stays there until it reaches another: its
        /// cluster follows it.
        /// </summary>
        internal static FrameCluster ClusterForMember(PhysicsFrame frame, Double3 frameLocal, Transform member)
        {
            var clusters = frame.Clusters;
            if (clusters.Count == 1 && !CanAddClusters(frame)) return clusters[0];
            var own = member != null ? frame.ClusterOfRoot(member.parent) : null;
            var cells = new List<Vector3Int>(1);
            CellsOfMember(member, frameLocal, ReachOf(frame), cells);
            bool alone = own != null && OnlyMember(own, member);
            if (own != null && !alone)
            {
                EnsureCells(own);
                for (int k = 0; k < cells.Count; k++)
                    if (own.Cells.Contains(cells[k]) || Touches(own, cells[k])) return own;
            }
            var near = ClusterNear(frame, cells, own);
            if (near != null) return near;
            for (int k = 0; k < cells.Count; k++)
                if (frame.Reservations.Count > 0 && frame.ReservedPlaces.TryGetValue(cells[k], out var reserved)) return Arrive(frame, reserved);
            // A member alone in its cluster stays there: its cluster follows it.
            if (alone) return own;
            FrameCluster empty = null;
            for (int i = 0; i < clusters.Count && empty == null; i++)
                if (clusters[i].Root != null && clusters[i].Root.childCount == 0 && clusters[i].Pending == 0) empty = clusters[i];
            if (empty == null) empty = NewCluster(frame, frameLocal);
            if (ClaimsFor(frame) && frame.Clusters.Count > 1)
            {
                // Room for it in simulation space (D12), before anything stands there.
                for (int k = 0; k < cells.Count; k++) empty.Cells.Add(cells[k]);
                frame.CellOwnersDirty = true;
                Claim(frame, empty);
            }
            return empty;
        }

        /// <summary>
        /// An entity entering <paramref name="frame"/> at the frame-local <paramref name="local"/> while nothing stands in
        /// it (a clustered frame of one empty cluster: the first ship into a planet's frame, 200 km from its centre): the
        /// cluster's origin goes to the place first, so the arrival is written about a near origin and not rounded to a
        /// float's spacing that far out and moved on the next pass (NEB-518, <c>docs/frame-clusters.md</c> D30). Nothing
        /// is moved by it, since nothing stands there. A worker only.
        /// </summary>
        internal static void OriginToArrival(PhysicsFrame frame, Double3 local)
        {
            if (RendersFrames || frame.Clusters.Count != 1 || !CanAddClusters(frame)) return;
            var c = frame.Clusters[0];
            if (c.Root == null || c.Root.childCount != 0 || c.Pending != 0) return;
            if (NextOrigin(c, local, out var origin)) ShiftOrigin(c, origin);
        }

        /// <summary>Whether a member of <paramref name="frame"/> placed somewhere may land in another cluster than its own on this process.</summary>
        internal static bool MayChangeCluster(PhysicsFrame frame) => frame.Clusters.Count > 1 || CanAddClusters(frame);

        /// <summary>
        /// Put <paramref name="t"/>, which stands directly in <paramref name="frame"/>, at the frame-local pose
        /// (<paramref name="frameLocal"/>, <paramref name="localRotation"/>): in the cluster that owns that place, moving
        /// it there first (as a cluster change: its bodies keep their motion) when that is another than its own.
        /// </summary>
        internal static void PlaceMember(PhysicsFrame frame, Transform t, Double3 frameLocal, Quaternion localRotation)
        {
            var cluster = ClusterForMember(frame, frameLocal, t);
            var from = frame.ClusterOfRoot(t.parent);
            if (from != null && from != cluster) MoveToCluster(frame, t, cluster);
            else if (t.parent != cluster.Root) t.SetParent(cluster.Root, false);
            t.SetLocalPositionAndRotation(cluster.ToMember(frameLocal), localRotation);
            cluster.InfosDirty = true;
            NoteCells(frame, cluster, t, frameLocal);
            ClaimMember(frame, cluster, t, frameLocal);
        }

        private static bool OnlyMember(FrameCluster c, Transform member) => c.Root != null && c.Root.childCount == 1 && member != null && member.parent == c.Root;

        /// <summary>
        /// A new cluster of <paramref name="frame"/>, its origin about <paramref name="near"/>: in a scene of its own, or in
        /// the frame's one scene when its clusters share it (D20), where it takes no scene and steps with the first.
        /// </summary>
        private static FrameCluster NewCluster(PhysicsFrame frame, Double3 near)
        {
            var c = new FrameCluster(frame);
            if (frame.SharesScene)
            {
                c.Scene = frame.Clusters[0].Scene;
                c.OwnsScene = false;
                WarnSweepAndPrune(frame);
            }
            else
            {
                c.Scene = TakeScene(out bool owns);
                c.OwnsScene = owns;
            }
            var root = new GameObject($"Frame: {(frame.Owner != null ? frame.Owner.ContainerId : "-")} [{frame.Clusters.Count}]");
            if (c.Scene.IsValid()) SceneManager.MoveGameObjectToScene(root, c.Scene);
            c.Root = root.transform;
            double step = Math.Max(1.0, OriginShiftStep);
            var origin = new Double3(Math.Round(near.X / step) * step, Math.Round(near.Y / step) * step, Math.Round(near.Z / step) * step);
            if (frame.KeepOriginLevel) origin.Y = frame.Primary.Origin.Y;
            c.Origin = origin;
            c.MemberOrigin = origin;
            c.CellsDirty = false;
            frame.AddCluster(c);
            frame._primary = null; // counted again on the next ask
            frame.CellOwnersDirty = true;
            return c;
        }

        private static bool _warnedSweepAndPrune;

        /// <summary>
        /// In the Editor: a frame's clusters share a scene while the project's broadphase is Sweep and Prune, under which
        /// the first step after a cluster change re-sorts everything the moved colliders crossed (D20): hundreds of
        /// milliseconds for a few thousand colliders moved kilometres. Warned once.
        /// </summary>
        [System.Diagnostics.Conditional("UNITY_EDITOR")]
        private static void WarnSweepAndPrune(PhysicsFrame frame)
        {
#if UNITY_EDITOR
            if (_warnedSweepAndPrune) return;
            _warnedSweepAndPrune = true;
            var assets = UnityEditor.AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/DynamicsManager.asset");
            if (assets == null || assets.Length == 0 || assets[0] == null) return;
            var type = new UnityEditor.SerializedObject(assets[0]).FindProperty("m_BroadphaseType");
            if (type == null || type.intValue != 0) return;
            NebulaLog.Warn($"{frame}'s clusters share one physics scene, and the project's broadphase is Sweep and Prune: the first physics step after a cluster changes (a merge, a split, a re-claim) costs time for every collider the moved ones passed, hundreds of milliseconds for thousands of colliders moved kilometres. Set Project Settings > Physics > Broadphase Type to Automatic Box Pruning (docs/frame-clusters.md D20).");
#endif
        }

        /// <summary>Give back a cluster that holds nothing (never the frame's first, which carries its pivot).</summary>
        private static void ReleaseCluster(FrameCluster c)
        {
            var frame = c.Frame;
            if (frame.Clusters.Count < 2 || frame.Clusters[0] == c) return;
            if (Current == c) Current = null;
            frame.RemoveCluster(c);
            if (frame._primary == c) frame._primary = null;
            DropClaim(frame, c);
            if (frame.Clusters.Count < 2) ClearClaims(frame);
            c.Released = true;
            c.Pending = 0;
            c.Anchors.Clear();
            c.Cells.Clear();
            frame.CellOwnersDirty = true;
            if (c.Root != null) Destroy(c.Root.gameObject);
            c.Root = null;
            if (c.OwnsScene) ReturnScene(c.Scene);
            c.Scene = default;
        }

        private struct MovedBody
        {
            public Rigidbody Body;
            public Vector3 Linear, Angular;
            public bool Sleeping;
        }

        private struct MovedEntity
        {
            public NetworkIdentity Entity;
            public FrameCluster From;
        }

        private static readonly List<Rigidbody> _bodyScratch = new List<Rigidbody>();
        private static readonly List<NetworkIdentity> _idScratch = new List<NetworkIdentity>();

        /// <summary>Move one member of <paramref name="frame"/> into cluster <paramref name="to"/> (see <see cref="MoveToCluster(PhysicsFrame, List{Transform}, FrameCluster)"/>).</summary>
        internal static void MoveToCluster(PhysicsFrame frame, Transform member, FrameCluster to)
        {
            var batch = new List<Transform>(1) { member };
            MoveToCluster(frame, batch, to);
        }

        /// <summary>
        /// Move <paramref name="members"/> (direct children of other clusters' roots of <paramref name="frame"/>) into
        /// cluster <paramref name="to"/> as one batch (<c>docs/frame-clusters.md</c> §3): their frame-local poses are kept
        /// exactly, every body under them keeps its velocities and a sleeping one stays asleep, and every entity under them
        /// has its pose history and interpolation moved by the change of origin and hears
        /// <see cref="NetworkBehaviour.OnOriginShifted"/> (and <see cref="NetworkBehaviour.OnPhysicsSceneChanged"/>). Worker
        /// only, at a point in the tick where nothing is queued in PhysX (after the scenes stepped).
        /// </summary>
        internal static void MoveToCluster(PhysicsFrame frame, List<Transform> members, FrameCluster to)
        {
            if (members.Count == 0 || to == null || to.Root == null) return;
            // Nested calls (a behaviour that moves something from OnOriginShifted) use their own lists.
            var bodies = new List<MovedBody>();
            var entities = new List<MovedEntity>();
            var froms = new List<FrameCluster>(2);
            // 1. The bodies' motion and sleep, and the entities, before anything moves.
            for (int m = 0; m < members.Count; m++)
            {
                var member = members[m];
                var from = member != null ? frame.ClusterOfRoot(member.parent) : null;
                if (from == null || from == to) continue;
                member.GetComponentsInChildren(true, _bodyScratch);
                for (int i = 0; i < _bodyScratch.Count; i++)
                {
                    var b = _bodyScratch[i];
                    bodies.Add(new MovedBody
                    {
                        Body = b,
                        Linear = b.isKinematic ? Vector3.zero : b.linearVelocity,
                        Angular = b.isKinematic ? Vector3.zero : b.angularVelocity,
                        Sleeping = b.IsSleeping(),
                    });
                }
                member.GetComponentsInChildren(true, _idScratch);
                for (int i = 0; i < _idScratch.Count; i++) entities.Add(new MovedEntity { Entity = _idScratch[i], From = from });
            }
            _bodyScratch.Clear();
            _idScratch.Clear();
            if (bodies.Count == 0 && entities.Count == 0 && !AnyFrom(frame, members, to)) return;
            // 2. Carriers among them keep their motion samples (D14).
            BeginRebase();
            var scene = to.Root.gameObject.scene;
            // 3. Each member into the new scene, under the new root, at its exact frame-local point.
            for (int m = 0; m < members.Count; m++)
            {
                var member = members[m];
                var from = member != null ? frame.ClusterOfRoot(member.parent) : null;
                if (from == null || from == to) continue;
                if (!froms.Contains(from)) froms.Add(from);
                member.GetLocalPositionAndRotation(out var local, out var rotation);
                bool anchored = from.Anchors.TryGetValue(member, out var anchor) && anchor.Written.Equals(local);
                var at = anchored ? anchor.FrameLocal : from.MemberOrigin + local;
                from.Anchors.Remove(member);
                // Into another scene only when the clusters have their own (D20): in a shared scene a re-parent and re-pose.
                if (scene.IsValid() && member.gameObject.scene != scene)
                {
                    member.SetParent(null, false);
                    SceneManager.MoveGameObjectToScene(member.gameObject, scene);
                }
                member.SetParent(to.Root, false);
                ClusterMemberMoves++;
                var written = to.ToMember(at);
                member.SetLocalPositionAndRotation(written, rotation);
                if (anchored) to.Anchors[member] = new FrameCluster.Anchor { FrameLocal = at, Written = written };
                NoteCells(frame, to, member, at);
            }
            // 4. One sync.
            Physics.SyncTransforms();
            // 5. The bodies' motion back; the sleepers asleep again (a move to another scene wakes every body, §9).
            for (int i = 0; i < bodies.Count; i++)
            {
                var b = bodies[i];
                if (b.Body == null) continue;
                if (!b.Body.isKinematic)
                {
                    b.Body.linearVelocity = b.Linear;
                    b.Body.angularVelocity = b.Angular;
                }
                if (b.Sleeping) b.Body.Sleep();
            }
            // 6. The entities' cached simulation-space positions follow, and their behaviours hear of it.
            uint tick = NetworkTime.Tick;
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (e.Entity == null) continue;
                var delta = (e.From.MemberOrigin - to.MemberOrigin).ToVector3();
                e.Entity.ChangedCluster(e.From, to, delta, tick);
            }
            // 7.
            frame._primary = null; // counted again on the next ask
            EndRebase();
            ContainerRegistry.RefreshCaches();
            to.InfosDirty = true;
            for (int i = 0; i < froms.Count; i++) froms[i].InfosDirty = true;
            for (int i = 0; i < froms.Count; i++) frame.RaiseClusterChanged(froms[i], to);
        }

        private static bool AnyFrom(PhysicsFrame frame, List<Transform> members, FrameCluster to)
        {
            for (int m = 0; m < members.Count; m++)
            {
                var from = members[m] != null ? frame.ClusterOfRoot(members[m].parent) : null;
                if (from != null && from != to) return true;
            }
            return false;
        }

        // ---- the pass (docs/frame-clusters.md §3)

        private struct PassMember
        {
            public Transform Transform;
            public FrameCluster Cluster;
            public Double3 Position;
            public int Cell;
            /// <summary>The member's first entry (a member container has one per cell of its box): it alone is counted and moved.</summary>
            public bool First;
        }

        private static readonly List<PassMember> _pass = new List<PassMember>();
        private static readonly Dictionary<Vector3Int, int> _cellIndex = new Dictionary<Vector3Int, int>();
        private static readonly List<Vector3Int> _cells = new List<Vector3Int>();
        private static readonly List<FrameCluster> _cellCluster = new List<FrameCluster>();
        private static readonly List<bool> _cellMixed = new List<bool>();
        private static readonly List<int> _union = new List<int>();
        private static readonly List<Collider> _colliderScratch = new List<Collider>();

        /// <summary>
        /// Worker: bring each frame's clusters up to date, every <see cref="ClusterPassTicks"/> ticks per frame
        /// (<c>docs/frame-clusters.md</c> §3). Members are hashed to cells of <see cref="PhysicsFrame.ClusterReach"/>;
        /// clusters whose cells touch merge into the one that brings the most simulated entities, then colliders (D38,
        /// D11), a cluster whose parts have two empty cells between them splits and the part with the most simulated
        /// entities stays (D39); then each cluster's origin follows the centre of its members' bounds, or of the
        /// authoritative entities among and in them when there are any (D19), every tick with one cluster and at each pass
        /// where its claim has room with several (D40). Runs after the scenes stepped and the frames' motion was sampled, when
        /// nothing is queued in PhysX. A frame whose members all lie in one group of touching cells (every small frame)
        /// costs a bounds check.
        /// </summary>
        internal static void ClusterPass()
        {
            if (RendersFrames || Frames.Count == 0) return;
            PruneDestroyed();
            int every = Math.Max(1, ClusterPassTicks);
            double largest = 0.0, farthest = 0.0;
            for (int i = 0; i < Frames.Count; i++)
            {
                var frame = Frames[i];
                if (frame.Owner == null || frame.Clusters[0].Root == null) continue;
                if (++frame.SincePass >= every)
                {
                    frame.SincePass = 0;
                    PassOver(frame);
                }
                else OriginStep(frame);
                largest = Math.Max(largest, frame.LargestExtent);
                farthest = Math.Max(farthest, frame.FarthestSimulated);
            }
            LargestClusterExtent = largest;
            FarthestSimulated = farthest;
        }

        /// <summary>
        /// The step every tick between passes: each cluster's origin still follows what it simulates, as the frame's did
        /// before clusters; only the regrouping waits for the pass. Allocates nothing unless an origin shifts.
        /// </summary>
        internal static void OriginStep(PhysicsFrame frame)
        {
            if (ReleaseEmpty(frame) > 1) frame._primary = null; // authority changes between passes too
            // A frame of several clusters keeps each in its claim (D12): members move only when a pass lays it out again.
            if (frame.ClaimUnit > 0.0) return;
            using (Enter((FrameCluster)null)) Origins(frame);
        }

        /// <summary>
        /// Give back the clusters after the first that hold nothing (D13); an empty first cluster takes over another's
        /// members, origin and claim instead (NEB-515); how many clusters are left.
        /// </summary>
        private static int ReleaseEmpty(PhysicsFrame frame)
        {
            var clusters = frame.Clusters;
            for (int c = clusters.Count - 1; c > 0; c--)
                if ((clusters[c].Root == null || clusters[c].Root.childCount == 0) && clusters[c].Pending == 0) ReleaseCluster(clusters[c]);
            if (clusters.Count > 1 && Empty(clusters[0])) TakeOverFirst(frame);
            return clusters.Count;
        }

        private static bool Empty(FrameCluster c) => c.Root != null && c.Root.childCount == 0 && c.Pending == 0;

        /// <summary>
        /// The frame's first cluster (which carries its pivot and content, and is never released) is empty while others
        /// hold members: it takes the origin and claim of the one with the most collider GameObjects (D11) and its
        /// members, at the same simulation pose, and that one is released. Nothing simulated moves.
        /// </summary>
        private static void TakeOverFirst(PhysicsFrame frame)
        {
            var first = frame.Clusters[0];
            FrameCluster from = null;
            long best = -1;
            for (int i = 1; i < frame.Clusters.Count; i++)
            {
                var c = frame.Clusters[i];
                if (c.Root == null || c.Pending != 0) continue;
                long w = CollidersOf(c);
                if (w > best) { best = w; from = c; }
            }
            if (from == null) return;
            if (frame.Anchor == from) frame.Anchor = first;
            first.Origin = from.Origin;
            first.MemberOrigin = from.MemberOrigin;
            if (from.HasClaim)
            {
                var lo = from.ClaimLo;
                var size = from.ClaimSize;
                DropClaim(frame, from);
                SetClaim(frame, first, lo, size);
            }
            else DropClaim(frame, first);
            var members = new List<Transform>(from.Members);
            if (members.Count > 0) MoveToCluster(frame, members, first);
            if (from.Root == null || from.Root.childCount == 0) ReleaseCluster(from);
            frame._primary = null;
            frame.CellOwnersDirty = true;
            first.CellsDirty = true;
            first.InfosDirty = true;
            TookOverFirst++;
        }

        /// <summary>How many times an empty first cluster took over another (NEB-515).</summary>
        internal static long TookOverFirst;

        /// <summary>Run the pass over one frame now (tests; the worker goes through <see cref="ClusterPass"/>).</summary>
        internal static void PassOver(PhysicsFrame frame)
        {
            using (Enter((FrameCluster)null)) Pass(frame);
        }

        private static void Pass(PhysicsFrame frame)
        {
            double reach = ReachOf(frame);
            var clusters = frame.Clusters;
            // A cluster left with no members goes, its scene back to the pool (D13); a reservation waits a few passes.
            AgeReservations(frame);
            ReleaseEmpty(frame);
            if (!CanAddClusters(frame))
            {
                // One cluster for good: nothing to regroup; its cells are worked out if anything asks.
                for (int c = 0; c < clusters.Count; c++)
                {
                    var cluster = clusters[c];
                    cluster.CellsDirty = true;
                    // Where the members are now, for an origin with nothing simulated to follow.
                    EnsureInfos(cluster);
                    var infos = cluster.Infos;
                    for (int m = 0; m < infos.Count; m++)
                    {
                        var info = infos[m];
                        if (info.T == null) continue;
                        info.Position = cluster.MemberOrigin + info.T.localPosition;
                        infos[m] = info;
                    }
                }
                frame.PassesSkipped++;
            }
            else
            {
                // Nothing changed cell, came or went since a pass that settled: no regrouping, and nothing allocated.
                ulong digest = Digest(frame, reach);
                if (digest == frame.SettledCells) frame.PassesSkipped++;
                else
                {
                    frame.PassesRegrouped++;
                    frame.SettledCells = HashAndRegroup(frame, reach) ? 0UL : digest;
                    // Each cluster's claim holds its cells as they are now (D12).
                    if (EnsureClaims(frame)) FitClaims(frame);
                }
            }
            Origins(frame);
            // The frame answers for its cluster with the most authoritative entities when no cluster is current.
            if (clusters.Count > 1) CountAuthoritative(frame);
            else frame._primary = null;
        }

        /// <summary>
        /// A digest of every member's cluster, identity and cells (<see cref="PhysicsFrame.SettledCells"/>): never 0.
        /// Allocates nothing.
        /// </summary>
        private static ulong Digest(PhysicsFrame frame, double reach)
        {
            ulong h = 0x243F6A8885A308D3UL;
            var clusters = frame.Clusters;
            for (int c = 0; c < clusters.Count; c++)
            {
                var cluster = clusters[c];
                h = Mix(h, c);
                EnsureInfos(cluster);
                var infos = cluster.Infos;
                h = Mix(h, infos.Count);
                for (int m = 0; m < infos.Count; m++)
                {
                    var info = infos[m];
                    if (info.T == null) { h = Mix(h, -1); continue; }
                    info.Position = cluster.MemberOrigin + info.T.localPosition;
                    infos[m] = info;
                    h = Mix(h, System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(info.T));
                    CellsOfMember(info.T, info.Box, info.Position, reach, _memberCells);
                    for (int k = 0; k < _memberCells.Count; k++)
                    {
                        var cell = _memberCells[k];
                        h = Mix(Mix(Mix(h, cell.x), cell.y), cell.z);
                    }
                }
            }
            _memberCells.Clear();
            return h == 0UL ? 1UL : h;
        }

        private static ulong Mix(ulong h, long v)
        {
            h = (h ^ (ulong)v) * 0x9E3779B97F4A7C15UL;
            return h ^ (h >> 29);
        }

        /// <summary>Steps 1 to 3 of the pass; whether any member moved to another cluster.</summary>
        private static bool HashAndRegroup(PhysicsFrame frame, double reach)
        {
            var clusters = frame.Clusters;
            _pass.Clear();
            _cellIndex.Clear();
            _cells.Clear();
            _cellCluster.Clear();
            _cellMixed.Clear();
            // 1. Hash every member to its cell.
            for (int c = 0; c < clusters.Count; c++)
            {
                var cluster = clusters[c];
                cluster.Cells.Clear();
                cluster.CellsDirty = false;
                var root = cluster.Root;
                if (root == null) continue;
                for (int m = 0; m < root.childCount; m++)
                {
                    var t = root.GetChild(m);
                    var p = cluster.MemberOrigin + t.localPosition;
                    // A member container occupies every cell its box overlaps: one entry each, the first its own.
                    CellsOfMember(t, p, reach, _memberCells);
                    for (int k = 0; k < _memberCells.Count; k++)
                    {
                        var cell = _memberCells[k];
                        cluster.Cells.Add(cell);
                        if (!_cellIndex.TryGetValue(cell, out int index))
                        {
                            index = _cells.Count;
                            _cellIndex[cell] = index;
                            _cells.Add(cell);
                            _cellCluster.Add(cluster);
                            _cellMixed.Add(false);
                        }
                        else if (_cellCluster[index] != cluster) _cellMixed[index] = true;
                        _pass.Add(new PassMember { Transform = t, Cluster = cluster, Position = p, Cell = index, First = k == 0 });
                    }
                }
                _memberCells.Clear();
            }
            KeepReserved(frame);
            frame.CellOwnersDirty = true;
            // 2 and 3, unless every member is in one cluster in cells that all touch (every small frame).
            bool moved = _cells.Count > 1 && !OneTouchingGroup(clusters.Count) && Regroup(frame);
            _pass.Clear();
            return moved;
        }

        /// <summary>Step 4 of the pass: each cluster's origin about the bulk of what it simulates (D19, D43), and the extent warning.</summary>
        private static void Origins(PhysicsFrame frame)
        {
            var clusters = frame.Clusters;
            frame.LargestExtent = 0.0;
            double farthest = 0.0, anchorFarthest = 0.0;
            // With claims, the cluster that simulates the most holds the middle (D42).
            var anchor = frame.ClaimUnit > 0.0 ? ChooseAnchor(frame) : null;
            for (int c = 0; c < clusters.Count; c++)
            {
                var cluster = clusters[c];
                if (cluster.Root == null || cluster.Root.childCount == 0) continue;
                // Nothing simulated in it (no authoritative entity, no entity standing in the frame): the origin stays
                // where it is; loaded containers alone never pull it (NEB-515).
                bool simulated = Bounds(cluster, out var min, out var max, out double far, out var centre);
                farthest = Math.Max(farthest, far);
                if (cluster == anchor || clusters.Count == 1) anchorFarthest = Math.Max(anchorFarthest, far);
                if (!simulated) continue;
                frame.LargestExtent = Math.Max(frame.LargestExtent, Math.Max(max.X - min.X, Math.Max(max.Y - min.Y, max.Z - min.Z)));
                // Several clusters: the anchor follows what it simulates and its claim goes with it, whoever stood there
                // (D42); any other follows while the claim it needs there is free (D40), else keeps its place (D12).
                if (NextOrigin(cluster, centre, out var origin))
                {
                    if (frame.ClaimUnit <= 0.0) ShiftOrigin(cluster, origin);
                    else if (cluster != anchor || !FollowAnchor(frame, cluster, origin)) FollowInClaims(frame, cluster, origin);
                }
            }
            frame.FarthestSimulated = farthest;
            frame.FarthestInAnchor = anchorFarthest;
            if (frame.LargestExtent > ClusterExtentWarning && Time.realtimeSinceStartup - frame.WarnedAt > 60f)
            {
                frame.WarnedAt = Time.realtimeSinceStartup;
                NebulaLog.Warn($"{frame} has a cluster {frame.LargestExtent / 1000.0:0.0} km across: members closer than its ClusterReach ({frame.ClusterReach:0} m) to each other are never cut apart, and the ends of a cluster this long are simulated at a few millimetres' precision (docs/frame-clusters.md D5).");
            }
        }

        /// <summary>Whether every member is in one cluster, in cells that all touch (the box around them is at most two cells on a side).</summary>
        private static bool OneTouchingGroup(int clusterCount)
        {
            if (clusterCount != 1) return false;
            var min = _cells[0];
            var max = min;
            for (int i = 1; i < _cells.Count; i++)
            {
                min = Vector3Int.Min(min, _cells[i]);
                max = Vector3Int.Max(max, _cells[i]);
            }
            var span = max - min;
            return span.x <= 1 && span.y <= 1 && span.z <= 1;
        }

        private static int Find(int a)
        {
            while (_union[a] != a)
            {
                _union[a] = _union[_union[a]];
                a = _union[a];
            }
            return a;
        }

        private static void Union(int a, int b)
        {
            a = Find(a);
            b = Find(b);
            if (a != b) _union[Math.Max(a, b)] = Math.Min(a, b);
        }

        /// <summary>Steps 2 and 3 of the pass for a frame whose members are not all in one touching group; whether anything moved.</summary>
        private static bool Regroup(PhysicsFrame frame)
        {
            // Label the groups: cells that touch always connect (a merge, D4); cells two apart stay connected while one
            // cluster holds both (a split needs two empty cells between the parts).
            _union.Clear();
            for (int i = 0; i < _cells.Count; i++) _union.Add(i);
            // D45: a cell that holds only bare containers (no entity in or among them, nothing else) bridges two groups only
            // through a cell that holds something else: a chain of bare leased ground no longer joins a ship to a town.
            _occupied.Clear();
            for (int i = 0; i < _cells.Count; i++) _occupied.Add(!CutBridges);
            if (CutBridges)
            {
                for (int i = 0; i < _pass.Count; i++) if (!_occupied[_pass[i].Cell] && !Bare(_pass[i].Transform)) _occupied[_pass[i].Cell] = true;
                // One member's cells are one thing, whatever they hold.
                for (int i = 1; i < _pass.Count; i++) if (!_pass[i].First && _pass[i].Transform == _pass[i - 1].Transform) Union(_pass[i - 1].Cell, _pass[i].Cell);
            }
            _bareLinks.Clear();
            for (int i = 0; i < _cells.Count; i++)
            {
                var cell = _cells[i];
                for (int x = 0; x <= 2; x++)
                    for (int y = -2; y <= 2; y++)
                        for (int z = -2; z <= 2; z++)
                        {
                            // Each pair once: only neighbours after this cell in (x, y, z) order.
                            if (x == 0 && (y < 0 || (y == 0 && z <= 0))) continue;
                            if (!_cellIndex.TryGetValue(new Vector3Int(cell.x + x, cell.y + y, cell.z + z), out int j)) continue;
                            bool touching = x <= 1 && Math.Abs(y) <= 1 && Math.Abs(z) <= 1;
                            bool linked = touching || _cellCluster[i] == _cellCluster[j] || _cellMixed[i] || _cellMixed[j];
                            if (!linked) continue;
                            if (_occupied[i] && _occupied[j]) Union(i, j);
                            else
                            {
                                // A bare cell touching an occupied one goes with it (anything there may reach it before the
                                // next pass); the rest is decided once every such cell is known.
                                if (_occupied[i] != _occupied[j] && touching) Union(i, j);
                                _bareLinks.Add((i, j, touching));
                            }
                        }
            }
            if (CutBridges && _bareLinks.Count > 0) LinkBareCells(frame);
            // Map groups to clusters: a group holding several clusters is a merge; a cluster in several groups a split.
            var groupClusters = new Dictionary<int, List<FrameCluster>>();
            var clusterGroups = new Dictionary<FrameCluster, List<int>>();
            for (int i = 0; i < _pass.Count; i++)
            {
                int g = Find(_pass[i].Cell);
                var c = _pass[i].Cluster;
                if (!groupClusters.TryGetValue(g, out var cs)) groupClusters[g] = cs = new List<FrameCluster>(1);
                if (!cs.Contains(c)) cs.Add(c);
                if (!clusterGroups.TryGetValue(c, out var gs)) clusterGroups[c] = gs = new List<int>(1);
                if (!gs.Contains(g)) gs.Add(g);
            }
            bool any = false;
            foreach (var kv in groupClusters) if (kv.Value.Count > 1) { any = true; break; }
            if (!any) foreach (var kv in clusterGroups) if (kv.Value.Count > 1) { any = true; break; }
            if (!any) return false;

            // What moving costs is the collider GameObjects under what moves (D11): counted now, per cluster and group.
            var colliders = new Dictionary<(FrameCluster, int), long>();
            var members = new Dictionary<(FrameCluster, int), int>();
            var simulates = new Dictionary<(FrameCluster, int), int>();
            for (int i = 0; i < _pass.Count; i++)
            {
                if (!_pass[i].First) continue;
                var key = (_pass[i].Cluster, Find(_pass[i].Cell));
                _pass[i].Transform.GetComponentsInChildren(true, _colliderScratch);
                colliders.TryGetValue(key, out long n);
                colliders[key] = n + _colliderScratch.Count;
                members.TryGetValue(key, out int k);
                members[key] = k + 1;
                simulates.TryGetValue(key, out int b);
                simulates[key] = b + SimulatedIn(_pass[i].Transform);
            }
            _colliderScratch.Clear();
            long Weight(FrameCluster c, int g) => colliders.TryGetValue((c, g), out long n) ? n : 0;
            int Count(FrameCluster c, int g) => members.TryGetValue((c, g), out int n) ? n : 0;
            int Bodies(FrameCluster c, int g) => simulates.TryGetValue((c, g), out int n) ? n : 0;
            // Each cluster keeps one part (a split): the one with the most entities this worker simulates, so the fewest
            // of them are placed again (D39); on a tie its largest part (D11).
            var kept = new Dictionary<FrameCluster, int>();
            foreach (var kv in clusterGroups)
            {
                var c = kv.Key;
                int best = kv.Value[0];
                for (int i = 1; i < kv.Value.Count; i++)
                {
                    int g = kv.Value[i];
                    int bg = Bodies(c, g), bb = Bodies(c, best);
                    long wg = Weight(c, g), wb = Weight(c, best);
                    if (bg > bb || (bg == bb && (wg > wb || (wg == wb && (Count(c, g) > Count(c, best) || (Count(c, g) == Count(c, best) && g < best)))))) best = g;
                }
                if (kv.Value.Count > 1) KeptBySimulated++;
                kept[c] = best;
            }
            // Each group is kept by the cluster that brings it the most simulated entities, so a town is never placed
            // again about a ship that came to it (D38); on a tie, the heaviest by collider GameObjects (D11); or it goes to
            // a new cluster.
            var keeper = new Dictionary<int, FrameCluster>();
            foreach (var kv in groupClusters)
            {
                FrameCluster best = null;
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    var c = kv.Value[i];
                    if (kept[c] != kv.Key) continue;
                    if (best == null) { best = c; continue; }
                    int bc = Bodies(c, kv.Key), bb = Bodies(best, kv.Key);
                    long wc = Weight(c, kv.Key), wb = Weight(best, kv.Key);
                    if (bc > bb || (bc == bb && (wc > wb || (wc == wb && frame.IndexOfCluster(c) < frame.IndexOfCluster(best))))) best = c;
                }
                keeper[kv.Key] = best;
            }
            // New clusters for the groups no cluster keeps, about their centres.
            foreach (var g in new List<int>(keeper.Keys))
            {
                if (keeper[g] != null) continue;
                double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
                for (int i = 0; i < _pass.Count; i++)
                {
                    if (Find(_pass[i].Cell) != g) continue;
                    var p = _pass[i].Position;
                    x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z);
                    x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z);
                }
                keeper[g] = NewCluster(frame, new Double3((x0 + x1) * 0.5, (y0 + y1) * 0.5, (z0 + z1) * 0.5));
            }
            // A cluster that splits re-centres on the part it keeps before its claim is laid out (D39): the origin it had
            // followed the whole, half-way to the part that left.
            foreach (var kv in clusterGroups)
            {
                if (kv.Value.Count < 2) continue;
                var c = kv.Key;
                int g = kept[c];
                if (keeper[g] != c || !SimulatedCentre(g, out var centre)) continue;
                // Frame-local positions and cells do not change with the origin: the pass's records stay right.
                if (NextOrigin(c, centre, out var origin)) ShiftOrigin(c, origin);
            }
            // 3. Move the members, one batch per cluster they join.
            var batches = new Dictionary<FrameCluster, List<Transform>>();
            for (int i = 0; i < _pass.Count; i++)
            {
                if (!_pass[i].First) continue;
                var to = keeper[Find(_pass[i].Cell)];
                if (to == _pass[i].Cluster) continue;
                if (!batches.TryGetValue(to, out var list)) batches[to] = list = new List<Transform>();
                list.Add(_pass[i].Transform);
            }
            // The cells are now the keepers' (before the moves, which may add to them).
            for (int c = 0; c < frame.Clusters.Count; c++) frame.Clusters[c].Cells.Clear();
            for (int i = 0; i < _pass.Count; i++) keeper[Find(_pass[i].Cell)].Cells.Add(_cells[_pass[i].Cell]);
            KeepReserved(frame);
            frame.CellOwnersDirty = true;
            // Each cluster's claim for the cells it keeps, before anything moves (D12): a new cluster takes a free place,
            // and the members join their cluster there.
            if (EnsureClaims(frame)) FitClaims(frame);
            foreach (var kv in batches) MoveToCluster(frame, kv.Value, kv.Key);
            // Clusters left with nothing go, their scenes back to the pool (D13).
            for (int c = frame.Clusters.Count - 1; c > 0; c--)
            {
                var cluster = frame.Clusters[c];
                if ((cluster.Root == null || cluster.Root.childCount == 0) && cluster.Pending == 0) ReleaseCluster(cluster);
            }
            return batches.Count > 0;
        }

        /// <summary>Off: bare cells bridge groups as any other cell does, as before D45 (tests comparing the two).</summary>
        internal static bool CutBridges = true;

        private static readonly List<bool> _occupied = new List<bool>();
        private static readonly List<bool> _attached = new List<bool>();
        private static readonly List<(int A, int B, bool Touching)> _bareLinks = new List<(int, int, bool)>();
        private static readonly Dictionary<int, int> _bareTo = new Dictionary<int, int>();

        /// <summary>How many times a group of bare cells joined only one of the groups it reached (D45; tests).</summary>
        internal static long BridgesCut;

        /// <summary>
        /// A member that bridges nothing by itself (D45): a container with no entity standing in it (simulated or not),
        /// which is not an entity itself. Leased ground with nothing on it.
        /// </summary>
        private static bool Bare(Transform member)
        {
            if (member == null || member.TryGetComponent<NetworkIdentity>(out _)) return false;
            if (!member.TryGetComponent<Container>(out var box)) return false;
            var entities = box.Entities;
            for (int e = 0; e < entities.Count; e++) if (entities[e] != null) return false;
            return true;
        }

        /// <summary>
        /// The links that involve a bare cell (D45). A bare cell touching an occupied one is already with it ("attached").
        /// The other bare cells ("free") join each other by the usual rules; then each group of free cells joins one group
        /// it reaches, the one whose cluster already holds it when there is such, so a run of bare ground between two
        /// groups goes with one of them and no longer joins them. Two attached cells of different groups are not joined:
        /// nothing in either group stands within a cell of the other's ground.
        /// </summary>
        private static void LinkBareCells(PhysicsFrame frame)
        {
            _attached.Clear();
            for (int i = 0; i < _cells.Count; i++) _attached.Add(false);
            for (int k = 0; k < _bareLinks.Count; k++)
            {
                var (a, b, touching) = _bareLinks[k];
                if (!touching || _occupied[a] == _occupied[b]) continue;
                _attached[_occupied[a] ? b : a] = true;
            }
            bool Free(int c) => !_occupied[c] && !_attached[c];
            for (int k = 0; k < _bareLinks.Count; k++)
            {
                var (a, b, _) = _bareLinks[k];
                if (Free(a) && Free(b)) Union(a, b);
            }
            // Each free group's one link out: a touching attached cell first, the cluster that holds it preferred; else
            // any linked cell (the rules before D45).
            _bareTo.Clear();
            for (int pass = 0; pass < 2; pass++)
                for (int k = 0; k < _bareLinks.Count; k++)
                {
                    var (a, b, touching) = _bareLinks[k];
                    if (Free(a) == Free(b)) continue;
                    if (pass == 0 && !touching) continue;
                    int free = Free(a) ? a : b, other = Free(a) ? b : a;
                    int root = Find(free);
                    if (_bareTo.TryGetValue(root, out int was))
                    {
                        if (pass == 1 || _cellCluster[was] == _cellCluster[free] || _cellCluster[other] != _cellCluster[free]) continue;
                    }
                    else if (pass == 1 && _bareReached.Contains(root)) continue;
                    _bareTo[root] = other;
                    if (pass == 0) _bareReached.Add(root);
                }
            _bareReached.Clear();
            // Count the cuts: free groups that reached more than one group, before they join theirs.
            foreach (var kv in _bareTo)
            {
                _reachedGroups.Clear();
                for (int k = 0; k < _bareLinks.Count; k++)
                {
                    var (a, b, _) = _bareLinks[k];
                    if (Free(a) == Free(b)) continue;
                    int free = Free(a) ? a : b, other = Free(a) ? b : a;
                    if (Find(free) == kv.Key) _reachedGroups.Add(Find(other));
                }
                if (_reachedGroups.Count > 1) BridgesCut++;
            }
            foreach (var kv in _bareTo) Union(kv.Key, kv.Value);
            _bareTo.Clear();
        }

        private static readonly HashSet<int> _bareReached = new HashSet<int>();
        private static readonly HashSet<int> _reachedGroups = new HashSet<int>();

        /// <summary>How many splits kept a part by its simulated entities (D39; tests).</summary>
        internal static long KeptBySimulated;

        /// <summary>The centre of the box around the members of group <paramref name="g"/> of the pass that are or hold an entity this worker simulates.</summary>
        private static bool SimulatedCentre(int g, out Double3 centre)
        {
            bool any = false;
            Double3 lo = default, hi = default;
            for (int i = 0; i < _pass.Count; i++)
            {
                if (!_pass[i].First || Find(_pass[i].Cell) != g || SimulatedIn(_pass[i].Transform) == 0) continue;
                Grow(ref lo, ref hi, ref any, _pass[i].Position);
            }
            centre = any ? new Double3((lo.X + hi.X) * 0.5, (lo.Y + hi.Y) * 0.5, (lo.Z + hi.Z) * 0.5) : default;
            return any;
        }

        /// <summary>How many entities this worker simulates in a member: itself, or those standing in it when it is a container.</summary>
        private static int SimulatedIn(Transform member)
        {
            if (member == null) return 0;
            if (member.TryGetComponent<NetworkIdentity>(out var id) && id.HasAuthority) return 1;
            if (!member.TryGetComponent<Container>(out var box)) return 0;
            int n = 0;
            var entities = box.Entities;
            for (int e = 0; e < entities.Count; e++) if (entities[e] != null && entities[e].HasAuthority) n++;
            return n;
        }

        /// <summary>
        /// The box the cluster's origin centres on: about what this worker simulates in it (the authoritative entities
        /// among its members and in its member containers) when there is any, as the frame's origin followed before
        /// clusters (a member container may be kilometres across, an octant of a planet); else about the entities
        /// standing directly in the frame. False when there is neither: loaded containers alone (chunks left behind after a
        /// merge, say) do not move the origin (NEB-515). <paramref name="bulk"/> is where the origin centres (D43): the
        /// median of the simulated positions on each axis, so one member leaving a crowd does not move it; with one or two
        /// positions, and about unsimulated entities, the centre of the box.
        /// </summary>
        private static bool Bounds(FrameCluster c, out Double3 min, out Double3 max, out double farthest, out Double3 bulk)
        {
            farthest = 0.0;
            _bulk.Clear();
            min = new Double3(double.MaxValue, double.MaxValue, double.MaxValue);
            max = new Double3(double.MinValue, double.MinValue, double.MinValue);
            EnsureInfos(c);
            var infos = c.Infos;
            bool simulated = false;
            for (int i = 0; i < infos.Count; i++)
            {
                var info = infos[i];
                if (info.T == null) continue;
                if (info.Id != null && info.Id.HasAuthority)
                {
                    var local = info.T.localPosition;
                    Grow(ref min, ref max, ref simulated, c.MemberOrigin + local);
                    _bulk.Add(c.MemberOrigin + local);
                    farthest = Math.Max(farthest, local.magnitude); // the root is at the identity: localPosition is simulation space
                }
                if (info.Box != null)
                {
                    var entities = info.Box.Entities;
                    for (int e = 0; e < entities.Count; e++)
                    {
                        var entity = entities[e];
                        if (entity == null || !entity.HasAuthority) continue;
                        // The cluster's root is at the identity in its scene: a world position there is root-local.
                        var sim = entity.transform.position;
                        Grow(ref min, ref max, ref simulated, c.MemberOrigin + sim);
                        _bulk.Add(c.MemberOrigin + sim);
                        farthest = Math.Max(farthest, sim.magnitude);
                    }
                }
            }
            if (simulated)
            {
                bulk = BulkOf(_bulk, min, max);
                _bulk.Clear();
                return true;
            }
            // Nothing simulated here: about the entities among the members, where the last pass read them.
            for (int i = 0; i < infos.Count; i++)
                if (infos[i].T != null && infos[i].Id != null) Grow(ref min, ref max, ref simulated, infos[i].Position);
            bulk = new Double3((min.X + max.X) * 0.5, (min.Y + max.Y) * 0.5, (min.Z + max.Z) * 0.5);
            return simulated;
        }

        private static readonly List<Double3> _bulk = new List<Double3>();
        private static readonly List<double> _axis = new List<double>();

        /// <summary>Off: a cluster's origin centres on the box around what it simulates, as before D43 (tests comparing the two).</summary>
        internal static bool FollowBulk = true;

        /// <summary>
        /// Where a cluster's origin centres (D43): the median of <paramref name="points"/> on each axis, the centre of the
        /// box (<paramref name="min"/>, <paramref name="max"/>) for one or two points or with <see cref="FollowBulk"/> off.
        /// </summary>
        internal static Double3 BulkOf(List<Double3> points, Double3 min, Double3 max)
        {
            if (!FollowBulk || points.Count < 3) return new Double3((min.X + max.X) * 0.5, (min.Y + max.Y) * 0.5, (min.Z + max.Z) * 0.5);
            return new Double3(MedianOf(points, 0), MedianOf(points, 1), MedianOf(points, 2));
        }

        private static double MedianOf(List<Double3> points, int axis)
        {
            _axis.Clear();
            for (int i = 0; i < points.Count; i++) _axis.Add(axis == 0 ? points[i].X : axis == 1 ? points[i].Y : points[i].Z);
            _axis.Sort();
            int n = _axis.Count;
            double m = (n & 1) == 1 ? _axis[n / 2] : (_axis[n / 2 - 1] + _axis[n / 2]) * 0.5;
            _axis.Clear();
            return m;
        }

        private static void Grow(ref Double3 min, ref Double3 max, ref bool any, Double3 p)
        {
            if (!any)
            {
                min = p;
                max = p;
                any = true;
                return;
            }
            min = new Double3(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
            max = new Double3(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
        }

        /// <summary>Count each cluster's authoritative entities (members that are entities, and the entities of member containers) and pick the frame's primary.</summary>
        internal static void CountAuthoritative(PhysicsFrame frame)
        {
            FrameCluster best = null;
            int bestEntities = -1, bestMembers = -1;
            var clusters = frame.Clusters;
            for (int c = 0; c < clusters.Count; c++)
            {
                var cluster = clusters[c];
                int n = 0, all = 0;
                EnsureInfos(cluster);
                var infos = cluster.Infos;
                int count = infos.Count;
                for (int i = 0; i < count; i++)
                {
                    var info = infos[i];
                    if (info.Id != null)
                    {
                        all++;
                        if (info.Id.HasAuthority) n++;
                    }
                    if (info.Box != null)
                    {
                        var entities = info.Box.Entities;
                        for (int e = 0; e < entities.Count; e++)
                        {
                            if (entities[e] == null) continue;
                            all++;
                            if (entities[e].HasAuthority) n++;
                        }
                    }
                }
                cluster.Authoritative = n;
                // The most authoritative entities; then the most entities (ghosts too); then the most members.
                if (best == null || n > best.Authoritative
                    || (n == best.Authoritative && (all > bestEntities || (all == bestEntities && count > bestMembers))))
                {
                    best = cluster;
                    bestEntities = all;
                    bestMembers = count;
                }
            }
            frame._primary = best;
        }
    }
}
