using System;
using System.Collections.Generic;
using Nebula.World;
using UnityEngine;

namespace Nebula
{
    /// <summary>
    /// One group of a scope's root containers that a worker simulates about an origin of its own
    /// (<c>docs/frame-clusters.md</c> D21): the scope's root chunks, and whatever else stands directly in the scope's
    /// space, near each other. A member stands at its absolute position plus <see cref="OriginOffset"/>, inside the
    /// cluster's claim of the scope's one physics scene. A scope whose members are all near each other has no clusters
    /// at all and is exactly as before; <see cref="ScopeClusters.ClustersOf"/> is empty for it.
    /// </summary>
    public sealed class ScopeCluster
    {
        internal ScopeCluster(ScopeSpace space, Vector3Int cell)
        {
            Space = space;
            Cell = cell;
        }

        internal readonly ScopeSpace Space;

        /// <summary>The scope's isolation id.</summary>
        public ulong InstanceId => Space.InstanceId;

        /// <summary>
        /// The cell of the scope's grid that sits at Unity's origin for this cluster's members: a member stands at its
        /// absolute position less this cell's corner (<see cref="OriginOffset"/>). The primary cluster's is the scope
        /// frame's own (<see cref="ScopeFrame.Cell"/>).
        /// </summary>
        public Vector3Int Cell { get; internal set; }

        /// <summary>Where absolute (0,0,0) sits in this cluster's simulation space, in double: what an absolute position is shifted by.</summary>
        public Double3 OriginOffset => Space.OffsetOf(Cell);

        /// <summary>Whether this is the scope's primary cluster, whose origin is the scope frame's own.</summary>
        public bool IsPrimary => Space.Primary == this;

        /// <summary>Whether the cluster was given back (merged into another, or emptied).</summary>
        public bool Released { get; internal set; }

        /// <summary>The root containers standing in this cluster.</summary>
        public IReadOnlyList<Container> Members => MemberList;

        internal readonly List<Container> MemberList = new List<Container>();

        /// <summary>The cluster's claim, in units of the scope's reach, in simulation space: lowest unit and size.</summary>
        internal Vector3Int ClaimLo, ClaimSize;

        /// <summary>Passes this cluster has had no member (a reservation waiting for what it was made for).</summary>
        internal int EmptyPasses;

        /// <summary>The claim's centre, in simulation space, when the cluster was last placed: what it drifts from.</summary>
        internal Double3 Anchor;

        // A lone entity that took this cluster with it since the last pass (Follow): its root container, and where it
        // is. The pass counts that container as reaching to the entity and keeps the origin where the entity put it.
        internal Container LeadBox;
        internal Double3 LeadAbs;

        /// <summary>Simulation-space box of the claim.</summary>
        internal void ClaimBox(out Double3 min, out Double3 max)
        {
            double u = Space.Reach;
            min = new Double3(ClaimLo.x * u, ClaimLo.y * u, ClaimLo.z * u);
            max = new Double3((ClaimLo.x + ClaimSize.x) * u, (ClaimLo.y + ClaimSize.y) * u, (ClaimLo.z + ClaimSize.z) * u);
        }

        /// <summary>Whether a simulation-space point is inside the claim.</summary>
        internal bool ClaimHolds(Double3 p)
        {
            ClaimBox(out var min, out var max);
            return p.X >= min.X && p.Y >= min.Y && p.Z >= min.Z && p.X < max.X && p.Y < max.Y && p.Z < max.Z;
        }

        /// <summary>How far a simulation-space point is outside the claim (0 inside), Chebyshev.</summary>
        internal double ClaimDistance(Double3 p)
        {
            ClaimBox(out var min, out var max);
            double dx = Math.Max(Math.Max(min.X - p.X, p.X - max.X), 0.0);
            double dy = Math.Max(Math.Max(min.Y - p.Y, p.Y - max.Y), 0.0);
            double dz = Math.Max(Math.Max(min.Z - p.Z, p.Z - max.Z), 0.0);
            return Math.Max(dx, Math.Max(dy, dz));
        }

        /// <inheritdoc/>
        public override string ToString() => $"scope cluster {Space.InstanceId:x}@{Cell} ({MemberList.Count} members)";
    }

    /// <summary>A scope a worker simulates in several clusters: its clusters, and which member is in which.</summary>
    internal sealed class ScopeSpace
    {
        public ulong InstanceId;
        public ScopeFrame Frame;
        public RuntimeGrid Grid;
        public Vector3 CellSize;
        public double Reach;
        public readonly List<ScopeCluster> Clusters = new List<ScopeCluster>();
        public ScopeCluster Primary;
        public readonly Dictionary<Container, ScopeCluster> ByMember = new Dictionary<Container, ScopeCluster>();
        public readonly Dictionary<Transform, ScopeCluster> ByRoot = new Dictionary<Transform, ScopeCluster>();
        public ulong Digest;

        public Double3 OffsetOf(Vector3Int cell) => new Double3(-(long)cell.x * (double)CellSize.x, -(long)cell.y * (double)CellSize.y, -(long)cell.z * (double)CellSize.z);

        /// <summary>Record that <paramref name="member"/> stands in <paramref name="cluster"/>; the member lists are rebuilt by <see cref="RebuildLists"/>.</summary>
        public void Assign(Container member, ScopeCluster cluster)
        {
            ByMember[member] = cluster;
            if (member != null) ByRoot[member.transform] = cluster;
        }

        /// <summary>Every cluster's member list again from <see cref="ByMember"/>, dropping members that are gone.</summary>
        public void RebuildLists()
        {
            foreach (var c in Clusters) c.MemberList.Clear();
            Stale.Clear();
            foreach (var pair in ByMember)
            {
                if (pair.Key == null || pair.Value.Released) { Stale.Add(pair.Key); continue; }
                pair.Value.MemberList.Add(pair.Key);
            }
            foreach (var key in Stale) ByMember.Remove(key);
            if (Stale.Count > 0)
            {
                StaleRoots.Clear();
                foreach (var pair in ByRoot) if (pair.Key == null || pair.Value.Released) StaleRoots.Add(pair.Key);
                foreach (var t in StaleRoots) ByRoot.Remove(t);
            }
        }

        private static readonly List<Container> Stale = new List<Container>();
        private static readonly List<Transform> StaleRoots = new List<Transform>();
    }

    /// <summary>
    /// A worker simulates the space of a scope in clusters (<c>docs/frame-clusters.md</c> D21 to D27, M5): its root
    /// containers (the scope's root chunks, and anything else standing directly in its space) are grouped by the same
    /// rule as a frame's members, at the scope's reach (<see cref="ReachOf"/>), and each group stands about an origin
    /// of its own inside a claim of the scope's one physics scene, so a ship near a planet 10^9 m from another is
    /// simulated as precisely as one near the origin. A scope whose members are near each other has one group and is
    /// exactly as before. Clients, the wire and what is saved do not change: positions on the wire are container-local,
    /// and a root container's place is the absolute one its lease row carries.
    /// </summary>
    public static class ScopeClusters
    {
        /// <summary>Off: every scope keeps one origin, as before NEB-508 (for tests that compare the two).</summary>
        public static bool Enabled = true;

        /// <summary>
        /// The reach a scope's space is clustered at unless <see cref="SetReach"/> says otherwise: members closer than this
        /// are in one cluster, and clusters' members are at least this far apart in simulation space. 4,096 m: ships
        /// interact further than people on the ground, and at this reach the clusters still sit within a few kilometres of
        /// Unity's origin, where a float steps by under a millimetre (<c>docs/frame-clusters.md</c> D14, D22).
        /// </summary>
        public static float DefaultReach = 4096f;

        private static readonly Dictionary<ulong, float> Reaches = new Dictionary<ulong, float>();
        private static readonly Dictionary<ulong, ScopeSpace> Spaces = new Dictionary<ulong, ScopeSpace>();
        private static readonly List<ScopeSpace> SpaceList = new List<ScopeSpace>();

        /// <summary>
        /// Set the reach scope <paramref name="instanceId"/>'s space is clustered at (<see cref="DefaultReach"/> by default).
        /// It takes effect at the next pass; a cluster's claim is in units of it. 0 or less puts the default back.
        /// </summary>
        /// <param name="instanceId">The scope's isolation id.</param>
        /// <param name="reach">The reach, in metres.</param>
        public static void SetReach(ulong instanceId, float reach)
        {
            if (reach > 0f) Reaches[instanceId] = reach;
            else Reaches.Remove(instanceId);
        }

        /// <summary>The reach scope <paramref name="instanceId"/>'s space is clustered at.</summary>
        /// <param name="instanceId">The scope's isolation id.</param>
        public static float ReachOf(ulong instanceId) => Reaches.TryGetValue(instanceId, out var r) ? r : DefaultReach;

        /// <summary>
        /// The scope cluster code works in right now: inside an entity's callback, the cluster the entity's root container
        /// stands in (or, for an entity in a physics frame, the frame's carrier's); null outside, and on a client.
        /// <see cref="ScopeFrame.Cell"/> and <see cref="ScopeFrame.OriginOffset"/> answer for it.
        /// </summary>
        public static ScopeCluster Current { get; internal set; }

        /// <summary>
        /// Raised on a worker after members of a scope were moved from one cluster's origin to another's, or a cluster's
        /// origin moved (<c>docs/frame-clusters.md</c> D25): the cluster they stand in now, how far they moved in simulation
        /// space, and which root containers moved. Each entity in them has had <see cref="NetworkBehaviour.OnOriginShifted"/>.
        /// A move of the primary cluster's origin also raises <see cref="ScopeFrame.Shifted"/>.
        /// </summary>
        public static event Action<ScopeCluster, Vector3, IReadOnlyList<Container>> Reposed;

        /// <summary>Whether scope <paramref name="instanceId"/>'s space is simulated in several clusters on this worker.</summary>
        /// <param name="instanceId">The scope's isolation id.</param>
        public static bool IsClustered(ulong instanceId) => Spaces.ContainsKey(instanceId);

        /// <summary>The clusters scope <paramref name="instanceId"/>'s space is simulated in here; empty when it has one origin.</summary>
        /// <param name="instanceId">The scope's isolation id.</param>
        public static IReadOnlyList<ScopeCluster> ClustersOf(ulong instanceId) => Spaces.TryGetValue(instanceId, out var s) ? s.Clusters : (IReadOnlyList<ScopeCluster>)Array.Empty<ScopeCluster>();

        /// <summary>
        /// The scope cluster <paramref name="thing"/> stands in: the cluster of its root container (the container at the
        /// bottom of its carrier chain); null when its scope has one origin, or it is in no container.
        /// </summary>
        /// <param name="thing">An entity, a container, or anything under one.</param>
        public static ScopeCluster ClusterOf(Component thing)
        {
            if (thing == null || Spaces.Count == 0) return null;
            var root = RootOf(thing);
            if (root == null || !Spaces.TryGetValue(root.InstanceId, out var space)) return null;
            return space.ByMember.TryGetValue(root, out var c) ? c : null;
        }

        /// <summary>How many root containers the last pass re-posed (moved to another cluster or with their cluster's origin).</summary>
        public static long Reposes { get; private set; }

        /// <summary>How many times an entity alone in its cluster took its cluster with it out of its claim (D15, D24).</summary>
        public static long Followed { get; private set; }

        /// <summary>Diagnostics: how many candidate regions the placement searches have tested against claims since the last <see cref="Reset"/>.</summary>
        internal static long SearchSteps;

        /// <summary>Diagnostics: the largest claim (in reaches, along its longest side) placed since the last <see cref="Reset"/>.</summary>
        internal static int LargestPlaced;

        /// <summary>How many times an entity was moved to the cluster that owns where it went (D24).</summary>
        public static long Moved { get; private set; }

        internal static Container RootOf(Component thing)
        {
            var id = thing as NetworkIdentity;
            if (id == null) id = thing.GetComponentInParent<NetworkIdentity>();
            Container box = id != null ? id.Container : null;
            if (box == null) box = thing as Container ?? thing.GetComponentInParent<Container>();
            return box != null ? box.ScopeRoot : null;
        }

        // ------------------------------------------------------------------------------------ the scope frame hook

        static ScopeClusters()
        {
            ScopeFrame.Clusters = new FrameCells();
        }

        /// <summary>Make sure the scope frames ask here (the static constructor runs on first use).</summary>
        internal static void Touch() { }

        private sealed class FrameCells : ScopeFrame.IClusterCells
        {
            public void Forget(ulong instanceId) => ScopeClusters.Forget(instanceId);

            public bool TryCell(ScopeFrame frame, out Vector3Int cell)
            {
                cell = default;
                if (Spaces.Count == 0 || !Spaces.TryGetValue(frame.InstanceId, out var space)) return false;
                var current = Current;
                if (current != null && !current.Released && current.Space == space)
                {
                    cell = current.Cell;
                    return true;
                }
                PhysicsFrames.WarnOnce($"scope {frame.ScopeKey} is simulated in {space.Clusters.Count} clusters on this worker and none is current here, so ScopeFrame.Cell/OriginOffset answered for its primary cluster, which may not be where this code works. Convert by position with ContainerRegistry.ToFrame(absolute, instanceId) and ContainerRegistry.ToAbsolutePrecise(position, instanceId), or wrap the code in using (PhysicsFrames.Near(entity)) (docs/frame-clusters.md D26).", false);
                cell = space.Primary.Cell;
                return true;
            }
        }

        // ------------------------------------------------------------------------------------ conversions by position

        /// <summary>
        /// Where absolute (0,0,0) sits in the simulation space of the cluster of scope <paramref name="instanceId"/> that
        /// owns the absolute point <paramref name="absolute"/>: the claim that holds it, a claim within half a reach of it
        /// that can grow to hold it, or (with <paramref name="reserve"/>) a new cluster made for it; without, the nearest
        /// cluster. False when the scope has one origin.
        /// </summary>
        internal static bool TryOffsetForAbsolute(ulong instanceId, Double3 absolute, bool reserve, out Double3 offset)
        {
            offset = default;
            if (Spaces.Count == 0 || !Spaces.TryGetValue(instanceId, out var space)) return false;
            offset = ClusterForAbsolute(space, absolute, reserve).OriginOffset;
            return true;
        }

        /// <summary>The offset of the cluster whose claim holds the simulation-space point, or of the nearest claim. False when the scope has one origin.</summary>
        internal static bool TryOffsetForSimulation(ulong instanceId, Double3 simulation, out Double3 offset)
        {
            offset = default;
            if (Spaces.Count == 0 || !Spaces.TryGetValue(instanceId, out var space)) return false;
            offset = ClusterForSimulation(space, simulation).OriginOffset;
            return true;
        }

        /// <summary>The origin cell a chunk of a clustered scope stands about: its cluster's, or the cluster near its centre. False when the scope has one origin.</summary>
        internal static bool TryCellForCoord(RuntimeGrid grid, Vector3Int coord, out Vector3Int cell)
        {
            cell = default;
            if (Spaces.Count == 0 || !Spaces.TryGetValue(grid.InstanceId, out var space)) return false;
            var c = ContainerRegistry.GetRuntime(grid.IdOf(coord));
            if (c != null && space.ByMember.TryGetValue(c, out var cluster)) { cell = cluster.Cell; return true; }
            cell = ClusterForAbsolute(space, ChunkCentre(grid, coord), false).Cell;
            return true;
        }

        /// <summary>The origin cell of the cluster whose claim holds the simulation-space point. False when the scope has one origin.</summary>
        internal static bool TryCellForSimulation(ulong instanceId, Vector3 simulation, out Vector3Int cell)
        {
            cell = default;
            if (Spaces.Count == 0 || !Spaces.TryGetValue(instanceId, out var space)) return false;
            cell = ClusterForSimulation(space, Double3.From(simulation)).Cell;
            return true;
        }

        /// <summary>
        /// For a scene root standing in a clustered scope: what to add to a simulation-space position under it to have it
        /// about the primary cluster's origin instead (zero for the primary, or a scope with one origin). Every
        /// scope-space position composed in double is about the primary's origin, so two of them subtract to the true
        /// offset wherever their clusters are (<c>docs/frame-clusters.md</c> D26).
        /// </summary>
        internal static Double3 ToPrimary(Transform t)
        {
            if (Spaces.Count == 0 || t == null) return Double3.Zero;
            var root = RootOf(t);
            if (root == null || !Spaces.TryGetValue(root.InstanceId, out var space) || !space.ByMember.TryGetValue(root, out var c) || c == space.Primary) return Double3.Zero;
            return space.Primary.OriginOffset - c.OriginOffset;
        }

        /// <summary>
        /// What to add to a scope-space point that came up out of <paramref name="fromTop"/> (or, for null, stands where it
        /// is) to have it about the origin of the cluster <paramref name="toTop"/> stands in: zero in a scope with one origin.
        /// </summary>
        internal static Double3 Across(Container fromTop, Container toTop, Double3 point)
        {
            if (Spaces.Count == 0 || toTop == null) return Double3.Zero;
            var toRoot = toTop.ScopeRoot;
            if (toRoot == null || !Spaces.TryGetValue(toRoot.InstanceId, out var space) || !space.ByMember.TryGetValue(toRoot, out var to)) return Double3.Zero;
            ScopeCluster from;
            if (fromTop != null)
            {
                var fromRoot = fromTop.ScopeRoot;
                if (fromRoot == null || !space.ByMember.TryGetValue(fromRoot, out from)) return Double3.Zero;
            }
            else from = ClusterForSimulation(space, point);
            return from == to ? Double3.Zero : to.OriginOffset - from.OriginOffset;
        }

        /// <summary>
        /// A root container was registered from its lease row at <paramref name="absolute"/>, about the origin of the cluster
        /// that owns that point (<see cref="ContainerRegistry.ToFrame(Double3, ulong)"/> chose it): it is that cluster's
        /// member from now, before the next pass, so a cluster that moves takes it along.
        /// </summary>
        internal static void Registered(Container root, Double3 absolute)
        {
            if (Spaces.Count == 0 || root == null || !Spaces.TryGetValue(root.InstanceId, out var space)) return;
            var cluster = ClusterForAbsolute(space, absolute, false);
            if (space.ByMember.TryGetValue(root, out var was) && was == cluster) return;
            space.Assign(root, cluster);
            cluster.MemberList.Add(root);
            cluster.EmptyPasses = 0;
        }

        /// <summary>
        /// <paramref name="found"/> when it stands in the scope cluster <paramref name="near"/> stands in (or the scope has
        /// one origin); otherwise the root container <paramref name="near"/> stands in, the box whose cluster a point taken
        /// out of <paramref name="near"/>'s frame is about.
        /// </summary>
        internal static Container WithinClusterOf(Container found, Container near)
        {
            if (Spaces.Count == 0 || near == null) return found;
            var nearRoot = near.ScopeRoot;
            if (nearRoot == null || !Spaces.TryGetValue(nearRoot.InstanceId, out var space) || !space.ByMember.TryGetValue(nearRoot, out var cluster)) return found;
            var foundRoot = found != null ? found.ScopeRoot : null;
            if (foundRoot != null && space.ByMember.TryGetValue(foundRoot, out var other) && other == cluster) return found;
            return nearRoot;
        }

        /// <summary>
        /// The cluster a scope-space point of <paramref name="instanceId"/> is about when <paramref name="subject"/> is
        /// resolved at it: the cluster of the root it stands in, when it stands directly in the scope's space, else the one
        /// whose claim holds the point. Null when the scope has one origin.
        /// </summary>
        internal static ScopeCluster FromOf(ulong instanceId, Container current, Vector3 p)
        {
            if (Spaces.Count == 0 || !Spaces.TryGetValue(instanceId, out var space)) return null;
            if (current != null && current.Space == null && current.InnerSpace == null)
            {
                var root = current.ScopeRoot;
                if (root != null && space.ByMember.TryGetValue(root, out var c)) return c;
            }
            return ClusterForSimulation(space, Double3.From(p));
        }

        /// <summary>
        /// A scope-space point about <paramref name="from"/>'s origin, about the origin of the cluster <paramref name="box"/>
        /// stands in (D30): a carried box of another cluster (a planet's) answers for where the point really is, not for
        /// where it happens to stand in the shared scene. Unchanged for one origin, the same cluster, or a box in a frame.
        /// </summary>
        internal static Vector3 Into(ScopeCluster from, Container box, Vector3 p)
        {
            if (from == null || box == null || box.Space != null) return p;
            var root = box.ScopeRoot;
            if (root == null || !from.Space.ByMember.TryGetValue(root, out var to) || to == from) return p;
            return (Double3.From(p) + to.OriginOffset - from.OriginOffset).ToVector3();
        }

        /// <summary>
        /// Leaving a frame into a clustered scope's space (D30): the point, about the cluster of the frame's carrier
        /// (<paramref name="fromTop"/>, the frame's top container), seen from the cluster whose claim holds where it really
        /// is. False when the scope has one origin, or that is the carrier's cluster. <paramref name="cluster"/> is the
        /// cluster and <paramref name="there"/> the point about its origin. With <paramref name="reserve"/>, a point no claim
        /// holds gets a cluster reserved for it, as <see cref="ContainerRegistry.ToFrame(Double3, ulong)"/> reserves one
        /// (NEB-520, D32): the chunk later registered there is that cluster's member, and the entity leaves into it.
        /// </summary>
        internal static bool TryOutOf(Container fromTop, Vector3 p, bool reserve, out ScopeCluster cluster, out Vector3 there)
        {
            cluster = null;
            there = p;
            if (Spaces.Count == 0 || fromTop == null) return false;
            var root = fromTop.ScopeRoot;
            if (root == null || !Spaces.TryGetValue(root.InstanceId, out var space) || !space.ByMember.TryGetValue(root, out var from)) return false;
            var absolute = Double3.From(p) - from.OriginOffset;
            var to = ClusterForAbsolute(space, absolute, reserve);
            if (to == null || to == from || to.ClaimDistance(absolute + to.OriginOffset) > 0.0) return false;
            cluster = to;
            there = (absolute + to.OriginOffset).ToVector3();
            return true;
        }

        /// <summary>
        /// What to add to a scope-space point that came up out of frame <paramref name="fromSpace"/> (about its carrier's
        /// cluster) to have it about the cluster <paramref name="to"/> stands in: zero for one origin or the same cluster.
        /// </summary>
        internal static Double3 OutOf(Container fromSpace, Container to, Double3 point)
        {
            if (Spaces.Count == 0) return Double3.Zero;
            var top = fromSpace;
            for (int i = 0; top != null && top.Space != null && i < 64; i++) top = top.Space;
            return Across(top, to, point);
        }

        /// <summary>Whether <paramref name="box"/> stands in <paramref name="cluster"/> (its root is the cluster's member).</summary>
        internal static bool In(ScopeCluster cluster, Container box)
        {
            var root = box != null ? box.ScopeRoot : null;
            return root != null && cluster.Space.ByMember.TryGetValue(root, out var c) && c == cluster;
        }

        /// <summary>
        /// The cluster of scope <paramref name="instanceId"/> that owns the absolute point: the claim that holds it, a claim
        /// that grows to hold it, or (with <paramref name="reserve"/>) a new one reserved there; null for a scope with one origin.
        /// </summary>
        internal static ScopeCluster ForAbsolute(ulong instanceId, Double3 absolute, bool reserve)
        {
            if (Spaces.Count == 0 || !Spaces.TryGetValue(instanceId, out var space)) return null;
            return ClusterForAbsolute(space, absolute, reserve);
        }

        /// <summary>
        /// Where <paramref name="entity"/> really is in its clustered scope, from its position in the scope's own space
        /// (<see cref="NetworkIdentity.ScopePositionPrecise"/>): that position is about the cluster of the root it stands in,
        /// through every frame and carrier, so its offset comes off (NEB-520). Read by the claim the point falls in instead,
        /// a point that came up out of a planet's frame, hundreds of kilometres from the planet's chunk, would be read
        /// about whichever cluster's claim happens to lie there in the shared simulation space. False for one origin.
        /// </summary>
        internal static bool TryAbsoluteOf(NetworkIdentity entity, Double3 scope, out Double3 absolute)
        {
            absolute = default;
            var cluster = ClusterOf(entity);
            if (cluster == null) return false;
            absolute = scope - cluster.OriginOffset;
            return true;
        }

        private static ScopeCluster ClusterForSimulation(ScopeSpace space, Double3 p)
        {
            ScopeCluster best = space.Primary;
            double bestDistance = double.MaxValue;
            for (int i = 0; i < space.Clusters.Count; i++)
            {
                var c = space.Clusters[i];
                double d = c.ClaimDistance(p);
                if (d < bestDistance) { bestDistance = d; best = c; }
                if (d <= 0.0) break;
            }
            return best;
        }

        private static ScopeCluster ClusterForAbsolute(ScopeSpace space, Double3 absolute, bool reserve)
        {
            ScopeCluster best = space.Primary, reserved = null;
            double bestDistance = double.MaxValue;
            for (int i = 0; i < space.Clusters.Count; i++)
            {
                var c = space.Clusters[i];
                double d = c.ClaimDistance(absolute + c.OriginOffset);
                // A cluster with members owns the point before a reservation made there earlier (the pass drops that).
                if (d <= 0.0)
                {
                    if (c.MemberList.Count > 0) return c;
                    reserved ??= c;
                    continue;
                }
                if (d < bestDistance) { bestDistance = d; best = c; }
            }
            if (reserved != null) return reserved;
            if (!reserve) return best;
            // Within half a reach of a claim: the claim grows to take it, when nothing else is there.
            if (bestDistance <= space.Reach * 0.5 && GrowTo(space, best, absolute + best.OriginOffset)) return best;
            return Reserve(space, absolute);
        }

        // ------------------------------------------------------------------------------------ the pass

        private static int _passTick;
        private static readonly List<Container> Roots = new List<Container>();
        private static readonly Dictionary<ulong, List<Container>> RootsByScope = new Dictionary<ulong, List<Container>>();
        private static readonly List<ulong> ScopeScratch = new List<ulong>();

        /// <summary>Worker, once a tick: every <see cref="PhysicsFrames.ClusterPassTicks"/> ticks, regroup every scope's root containers.</summary>
        internal static void Tick()
        {
            if (++_passTick < Math.Max(1, PhysicsFrames.ClusterPassTicks)) return;
            _passTick = 0;
            Pass();
        }

        /// <summary>
        /// Group each scope's root containers on this worker into clusters at the scope's reach, give each cluster a claim
        /// and an origin, and re-pose what changed cluster (<c>docs/frame-clusters.md</c> D21, D23). A scope found in one
        /// group has no clusters and keeps its one origin; one that had clusters and comes back to one group goes back to
        /// one origin (the last cluster's, so nothing moves).
        /// </summary>
        internal static void Pass()
        {
            ScopeClusters.Touch();
            foreach (var list in RootsByScope.Values) list.Clear();
            var runtime = ContainerRegistry.Runtime;
            for (int i = 0; i < runtime.Count; i++)
            {
                var c = runtime[i];
                // Only what stands in the scope's own space: a chunk hosted in a planet's frame goes with the planet.
                if (c == null || c.FixedParent != null || c.IsDynamic || c.Space != null) continue;
                ulong id = c.InstanceId;
                if (id == 0 || !Clusterable(id)) continue;
                if (!RootsByScope.TryGetValue(id, out var list)) RootsByScope[id] = list = new List<Container>();
                list.Add(c);
            }
            ScopeScratch.Clear();
            foreach (var pair in RootsByScope) ScopeScratch.Add(pair.Key);
            foreach (var pair in Spaces) if (!RootsByScope.ContainsKey(pair.Key)) ScopeScratch.Add(pair.Key);
            for (int i = 0; i < ScopeScratch.Count; i++)
            {
                ulong id = ScopeScratch[i];
                RootsByScope.TryGetValue(id, out var roots);
                PassScope(id, roots ?? Roots);
            }
        }

        private static bool Clusterable(ulong instanceId)
        {
            if (!ScopeFrames.HasFrame(instanceId)) return false;
            var frame = ScopeFrames.Of(instanceId);
            // A pinned instance frame too (D28): its parts near the pin stay about the pin while they are the largest group.
            return frame != null && !frame.IsFollowing && !frame.IsPublic;
        }

        private struct MemberInfo
        {
            public Container Box;
            public Double3 Min, Max;
            public int Group;
            /// <summary>The origin cell the member stands about before this pass.</summary>
            public Vector3Int From;
        }

        private static readonly List<MemberInfo> Infos = new List<MemberInfo>();
        private static readonly Dictionary<Vector3Int, int> CellOwner = new Dictionary<Vector3Int, int>();
        private static int[] _parent = new int[64];

        /// <summary>Most cells of the reach one member counts as occupying; a larger one counts its centre only (as a frame's).</summary>
        private const int MaxMemberCells = 64;

        private static void PassScope(ulong instanceId, List<Container> roots)
        {
            Spaces.TryGetValue(instanceId, out var space);
            if (!Enabled || roots.Count == 0)
            {
                if (space != null) Collapse(space);
                return;
            }
            // Nothing joined or left since the last pass: nothing to regroup (members of a scope's space stand still).
            ulong digest = DigestOf(roots);
            if (space != null && digest == space.Digest && !AnyReservation(space)) return;
            var frame = ScopeFrames.Of(instanceId);
            var grid = NebulaChunks.RootGridOf(instanceId);
            double reach = Math.Max(1.0, ReachOf(instanceId));
            Infos.Clear();
            for (int i = 0; i < roots.Count; i++)
            {
                var c = roots[i];
                AbsoluteBox(space, frame, grid, c, out var min, out var max);
                // A container whose lone entity has run ahead of it reaches to the entity, so the pass does not pull the
                // cluster's origin back to the container (D24).
                if (space != null && space.ByMember.TryGetValue(c, out var led) && led.LeadBox == c)
                {
                    min = Min(min, led.LeadAbs);
                    max = Max(max, led.LeadAbs);
                }
                var from = space != null && space.ByMember.TryGetValue(c, out var was) ? was.Cell : space != null ? space.Primary.Cell : frame.PrimaryCell;
                Infos.Add(new MemberInfo { Box = c, Min = min, Max = max, Group = i, From = from });
            }
            int groups = Group(reach);
            if (groups <= 1 && space == null) return;
            if (space == null)
            {
                space = new ScopeSpace
                {
                    InstanceId = instanceId, Frame = frame, Grid = grid, CellSize = frame.CellSize, Reach = reach,
                };
                var primary = new ScopeCluster(space, frame.PrimaryCell);
                space.Primary = primary;
                space.Clusters.Add(primary);
                for (int i = 0; i < Infos.Count; i++) space.Assign(Infos[i].Box, primary);
                space.RebuildLists();
                Spaces[instanceId] = space;
                SpaceList.Add(space);
                WarnSweepAndPrune(frame);
            }
            space.Reach = reach;
            space.Grid = grid;
            space.Digest = digest;
            Regroup(space, groups);
        }

        private static ulong DigestOf(List<Container> roots)
        {
            ulong h = (ulong)roots.Count * 0x9E3779B97F4A7C15UL;
            for (int i = 0; i < roots.Count; i++)
            {
                ulong x = roots[i].RuntimeId != 0 ? roots[i].RuntimeId : (ulong)(uint)roots[i].ContainerId.GetHashCode();
                x ^= x >> 33; x *= 0xff51afd7ed558ccdUL; x ^= x >> 33;
                h += x;
            }
            return h;
        }

        private static bool AnyReservation(ScopeSpace space)
        {
            for (int i = 0; i < space.Clusters.Count; i++) if (space.Clusters[i].MemberList.Count == 0) return true;
            return false;
        }

        /// <summary>A root container's box in its scope's absolute coordinates, in double.</summary>
        private static void AbsoluteBox(ScopeSpace space, ScopeFrame frame, RuntimeGrid grid, Container c, out Double3 min, out Double3 max)
        {
            Double3 offset;
            if (space != null && space.ByMember.TryGetValue(c, out var cluster)) offset = cluster.OriginOffset;
            else
            {
                var cell = frame.PrimaryCell;
                var size = frame.CellSize;
                offset = new Double3(-(long)cell.x * (double)size.x, -(long)cell.y * (double)size.y, -(long)cell.z * (double)size.z);
            }
            if (grid != null && grid.TryCoordOf(c.RuntimeId, out var coord))
            {
                var centre = ChunkCentre(grid, coord);
                var h = grid.CellSize * 0.5f;
                min = centre - h;
                max = centre + h;
            }
            else
            {
                var b = c.WorldBounds;
                min = Double3.From(b.min) - offset;
                max = Double3.From(b.max) - offset;
            }
            // A carrier standing in it (a planet in its chunk) is not counted (D30): its frame is simulated in its own
            // scene, and what stands near it in open space is grouped by where it is, not chained through its box.
        }

        private static Double3 ChunkCentre(RuntimeGrid grid, Vector3Int coord)
        {
            var s = grid.CellSize;
            return new Double3((coord.x + 0.5) * s.x, grid.Planar ? 0.0 : (coord.y + 0.5) * s.y, (coord.z + 0.5) * s.z);
        }

        /// <summary>Union members whose cells of the reach touch; returns the number of groups (each info's Group is its root).</summary>
        private static int Group(double reach)
        {
            int n = Infos.Count;
            if (_parent.Length < n) _parent = new int[Math.Max(n, _parent.Length * 2)];
            for (int i = 0; i < n; i++) _parent[i] = i;
            CellOwner.Clear();
            for (int i = 0; i < n; i++)
            {
                var info = Infos[i];
                var lo = CellOf(info.Min, reach, 1e-6);
                var hi = CellOf(info.Max, reach, -1e-6);
                long count = (long)(hi.x - lo.x + 1) * (hi.y - lo.y + 1) * (hi.z - lo.z + 1);
                if (count > MaxMemberCells) lo = hi = CellOf(Mid(info.Min, info.Max), reach, 0.0);
                for (int x = lo.x; x <= hi.x; x++)
                for (int y = lo.y; y <= hi.y; y++)
                for (int z = lo.z; z <= hi.z; z++)
                {
                    var cell = new Vector3Int(x, y, z);
                    if (!CellOwner.ContainsKey(cell)) CellOwner[cell] = i;
                }
            }
            foreach (var pair in CellOwner)
            {
                var cell = pair.Key;
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (dx == 0 && dy == 0 && dz == 0) continue;
                    if (CellOwner.TryGetValue(new Vector3Int(cell.x + dx, cell.y + dy, cell.z + dz), out int other)) Union(pair.Value, other);
                }
            }
            // A member that claimed no cell of its own (all its cells were another's first) is joined through that one.
            for (int i = 0; i < n; i++)
            {
                var info = Infos[i];
                var cell = CellOf(Mid(info.Min, info.Max), reach, 0.0);
                if (CellOwner.TryGetValue(cell, out int owner)) Union(i, owner);
            }
            int groups = 0;
            for (int i = 0; i < n; i++)
            {
                int root = Find(i);
                if (root == i) groups++;
                var info = Infos[i];
                info.Group = root;
                Infos[i] = info;
            }
            return groups;
        }

        private static Vector3Int CellOf(Double3 p, double reach, double nudge) => new Vector3Int(
            (int)Math.Floor(p.X / reach + nudge), (int)Math.Floor(p.Y / reach + nudge), (int)Math.Floor(p.Z / reach + nudge));

        private static int Find(int a)
        {
            while (_parent[a] != a) { _parent[a] = _parent[_parent[a]]; a = _parent[a]; }
            return a;
        }

        private static void Union(int a, int b)
        {
            a = Find(a); b = Find(b);
            if (a != b) _parent[Math.Max(a, b)] = Math.Min(a, b);
        }

        private sealed class GroupWork
        {
            public int Root;
            public readonly List<int> Members = new List<int>();
            public Double3 Min, Max;
            public ScopeCluster Cluster;
        }

        private static readonly List<GroupWork> Groups = new List<GroupWork>();
        private static readonly Stack<GroupWork> GroupPool = new Stack<GroupWork>();
        private static readonly Dictionary<int, GroupWork> GroupByRoot = new Dictionary<int, GroupWork>();
        private static readonly Dictionary<ScopeCluster, int> VoteScratch = new Dictionary<ScopeCluster, int>();
        private static readonly HashSet<ScopeCluster> Taken = new HashSet<ScopeCluster>();
        private static readonly List<Move> Moves = new List<Move>();
        private static readonly List<ScopeCluster> Dropping = new List<ScopeCluster>();

        private struct Move
        {
            public Container Box;
            public ScopeCluster To;
            public Vector3Int From;
        }

        /// <summary>Give each group a cluster (the one most of its members are in, if no larger group took it), claims and origins, and move what changed.</summary>
        private static void Regroup(ScopeSpace space, int groupCount)
        {
            foreach (var g in Groups) GroupPool.Push(g);
            Groups.Clear();
            GroupByRoot.Clear();
            for (int i = 0; i < Infos.Count; i++)
            {
                var info = Infos[i];
                if (!GroupByRoot.TryGetValue(info.Group, out var g))
                {
                    g = GroupPool.Count > 0 ? GroupPool.Pop() : new GroupWork();
                    g.Root = info.Group;
                    g.Members.Clear();
                    g.Cluster = null;
                    g.Min = info.Min;
                    g.Max = info.Max;
                    GroupByRoot[info.Group] = g;
                    Groups.Add(g);
                }
                g.Members.Add(i);
                g.Min = Min(g.Min, info.Min);
                g.Max = Max(g.Max, info.Max);
            }
            // Largest groups first: they keep their clusters (and the primary keeps the scope frame's origin) and are placed first.
            Groups.Sort((a, b) => b.Members.Count.CompareTo(a.Members.Count));
            Taken.Clear();
            foreach (var g in Groups)
            {
                VoteScratch.Clear();
                foreach (int m in g.Members)
                    if (space.ByMember.TryGetValue(Infos[m].Box, out var c) && !c.Released)
                        VoteScratch[c] = VoteScratch.TryGetValue(c, out int v) ? v + 1 : 1;
                ScopeCluster best = null;
                int bestVotes = 0;
                foreach (var pair in VoteScratch)
                    if (!Taken.Contains(pair.Key) && (pair.Value > bestVotes || (pair.Value == bestVotes && pair.Key == space.Primary)))
                    {
                        best = pair.Key;
                        bestVotes = pair.Value;
                    }
                g.Cluster = best;
                if (best != null) Taken.Add(best);
            }
            // One group again: the scope goes back to one origin, the group's cluster's.
            if (groupCount <= 1)
            {
                var g = Groups[0];
                var survivor = g.Cluster ?? space.Primary;
                Moves.Clear();
                foreach (int m in g.Members)
                    if (Infos[m].From != survivor.Cell) Moves.Add(new Move { Box = Infos[m].Box, To = survivor, From = Infos[m].From });
                Apply(space, Moves);
                Release(space, survivor.Cell);
                return;
            }
            // Clusters no group took: one whose members all went to other groups' clusters goes once they have moved; an
            // empty one (a reservation) waits a few passes for what it was made for. Neither holds its claim meanwhile,
            // except a reservation.
            Dropping.Clear();
            for (int i = space.Clusters.Count - 1; i >= 0; i--)
            {
                var c = space.Clusters[i];
                if (Taken.Contains(c)) { c.EmptyPasses = 0; continue; }
                // A reservation where a group now stands is that group's place: one absolute point, one cluster.
                if (c.MemberList.Count > 0 || ++c.EmptyPasses > ReservationPasses || UnderAGroup(space, c))
                {
                    Dropping.Add(c);
                    c.ClaimSize = Vector3Int.zero;
                }
            }
            // Claims: the groups that keep their cluster where it is first, then the ones that must be placed.
            foreach (var g in Groups)
            {
                if (g.Cluster == null) continue;
                if (!Fits(space, g.Cluster, g.Min, g.Max, out var lo, out var size) || (g.Cluster.LeadBox == null && Drifted(space, g.Cluster, lo, size))) continue;
                g.Cluster.ClaimLo = lo;
                g.Cluster.ClaimSize = size;
            }
            Moves.Clear();
            foreach (var g in Groups)
            {
                var cluster = g.Cluster;
                bool place = cluster == null;
                if (!place)
                {
                    // A cluster a lone entity leads stays where the entity put it while its claim fits.
                    place = !Fits(space, cluster, g.Min, g.Max, out var lo, out var size) || (cluster.LeadBox == null && Drifted(space, cluster, lo, size));
                    if (!place) { cluster.ClaimLo = lo; cluster.ClaimSize = size; }
                }
                if (place)
                {
                    if (cluster == null)
                    {
                        cluster = new ScopeCluster(space, space.Primary.Cell);
                        space.Clusters.Add(cluster);
                        g.Cluster = cluster;
                    }
                    Place(space, cluster, g.Min, g.Max, Infos[g.Members[0]].Box.ContainerId + (g.Members.Count > 1 ? $" and {g.Members.Count - 1} more" : ""));
                }
                foreach (int m in g.Members)
                {
                    var box = Infos[m].Box;
                    space.ByMember.TryGetValue(box, out var c);
                    if (Infos[m].From != cluster.Cell || c != cluster) Moves.Add(new Move { Box = box, To = cluster, From = Infos[m].From });
                }
            }
            Apply(space, Moves);
            // The primary went with its members into a larger group's cluster: that one carries the scope frame's origin now.
            if (Dropping.Contains(space.Primary))
            {
                space.Primary = Groups[0].Cluster;
                space.Frame.AdoptCell(space.Primary.Cell);
            }
            foreach (var c in Dropping) DropCluster(space, c);
            foreach (var c in space.Clusters) c.LeadBox = null;
            // Members that left the scope (or this worker) since the last pass.
            Prune(space);
        }

        private static bool UnderAGroup(ScopeSpace space, ScopeCluster reservation)
        {
            if (reservation.ClaimSize == Vector3Int.zero) return false;
            reservation.ClaimBox(out var lo, out var hi);
            var off = reservation.OriginOffset;
            lo = lo - off;
            hi = hi - off;
            double pad = space.Reach * 0.5;
            foreach (var g in Groups)
                if (lo.X < g.Max.X + pad && g.Min.X - pad < hi.X && lo.Y < g.Max.Y + pad && g.Min.Y - pad < hi.Y && lo.Z < g.Max.Z + pad && g.Min.Z - pad < hi.Z)
                    return true;
            return false;
        }

        /// <summary>How many passes an empty cluster (a place reserved by a conversion, or one whose members all left) is kept.</summary>
        internal const int ReservationPasses = 4;

        private static Double3 Mid(Double3 a, Double3 b) => new Double3((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5, (a.Z + b.Z) * 0.5);
        private static Double3 Min(Double3 a, Double3 b) => new Double3(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
        private static Double3 Max(Double3 a, Double3 b) => new Double3(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));

        /// <summary>The claim an absolute box needs about <paramref name="cluster"/>'s current origin, and whether it is free of every other claim.</summary>
        private static bool Fits(ScopeSpace space, ScopeCluster cluster, Double3 min, Double3 max, out Vector3Int lo, out Vector3Int size)
        {
            Need(space, cluster.OriginOffset, min, max, out lo, out size);
            return Free(space, lo, size, cluster);
        }

        private static void Need(ScopeSpace space, Double3 offset, Double3 min, Double3 max, out Vector3Int lo, out Vector3Int size)
        {
            double u = space.Reach, pad = u * 0.5;
            var a = min + offset;
            var b = max + offset;
            lo = new Vector3Int(Down((a.X - pad) / u), Down((a.Y - pad) / u), Down((a.Z - pad) / u));
            var hi = new Vector3Int(Up((b.X + pad) / u), Up((b.Y + pad) / u), Up((b.Z + pad) / u));
            size = new Vector3Int(Math.Max(1, hi.x - lo.x), Math.Max(1, hi.y - lo.y), Math.Max(1, hi.z - lo.z));
        }

        private static int Down(double v) => (int)Math.Floor(v + 1e-9);
        private static int Up(double v) => (int)Math.Ceiling(v - 1e-9);

        /// <summary>
        /// How far a cluster's claim may stand from Unity's origin before the cluster is placed again nearer it: past
        /// this, the far side of a claim is simulated less precisely than a millimetre (<c>docs/frame-clusters.md</c> D23).
        /// </summary>
        public static float RecentreDistance = 8192f;

        private static bool Drifted(ScopeSpace space, ScopeCluster cluster, Vector3Int lo, Vector3Int size)
        {
            double u = space.Reach;
            double far = Math.Max(Math.Max(Math.Abs(lo.x * u), Math.Abs((lo.x + size.x) * u)),
                Math.Max(Math.Max(Math.Abs(lo.y * u), Math.Abs((lo.y + size.y) * u)), Math.Max(Math.Abs(lo.z * u), Math.Abs((lo.z + size.z) * u))));
            // A claim larger than the limit can only be centred; it has drifted when its centre is more than a reach off.
            double half = Math.Max(size.x, Math.Max(size.y, size.z)) * u * 0.5;
            if (far <= Math.Max(RecentreDistance, half + u)) return false;
            // Where it was placed (packed among other claims, further out than the limit) is not drift: only a claim
            // whose centre has moved more than a reach from that place is placed again.
            var centre = new Double3((lo.x + size.x * 0.5) * u, (lo.y + size.y * 0.5) * u, (lo.z + size.z * 0.5) * u);
            double dx = centre.X - cluster.Anchor.X, dy = centre.Y - cluster.Anchor.Y, dz = centre.Z - cluster.Anchor.Z;
            return dx * dx + dy * dy + dz * dz > u * u;
        }

        private static bool Free(ScopeSpace space, Vector3Int lo, Vector3Int size, ScopeCluster except)
        {
            for (int i = 0; i < space.Clusters.Count; i++)
            {
                var c = space.Clusters[i];
                if (c == except || c.ClaimSize == Vector3Int.zero) continue;
                if (lo.x < c.ClaimLo.x + c.ClaimSize.x && c.ClaimLo.x < lo.x + size.x &&
                    lo.y < c.ClaimLo.y + c.ClaimSize.y && c.ClaimLo.y < lo.y + size.y &&
                    lo.z < c.ClaimLo.z + c.ClaimSize.z && c.ClaimLo.z < lo.z + size.z) return false;
            }
            return true;
        }

        /// <summary>
        /// Give <paramref name="cluster"/> an origin and a claim for an absolute box: a free region nearest Unity's origin, a
        /// unit larger than the box needs, the origin cell chosen so the box sits in its middle.
        /// </summary>
        private static void Place(ScopeSpace space, ScopeCluster cluster, Double3 min, Double3 max, string what)
        {
            double u = space.Reach;
            var cs = space.CellSize;
            Need(space, Double3.Zero, min, max, out _, out var need);
            var size = need + Vector3Int.one;
            LargestPlaced = Math.Max(LargestPlaced, Math.Max(size.x, Math.Max(size.y, size.z)));
            var lo = NearestFree(space, size, cluster, what);
            var centreSim = new Double3((lo.x + size.x * 0.5) * u, (lo.y + size.y * 0.5) * u, (lo.z + size.z * 0.5) * u);
            var centreAbs = Mid(min, max);
            // offset = -cell * cs, and centreAbs + offset = centreSim.
            var cell = new Vector3Int(
                (int)Math.Round((centreAbs.X - centreSim.X) / cs.x),
                space.Grid != null && space.Grid.Planar ? space.Primary.Cell.y : (int)Math.Round((centreAbs.Y - centreSim.Y) / cs.y),
                (int)Math.Round((centreAbs.Z - centreSim.Z) / cs.z));
            cluster.Cell = cell;
            Need(space, cluster.OriginOffset, min, max, out var claimLo, out var claimSize);
            cluster.ClaimLo = claimLo;
            cluster.ClaimSize = claimSize;
            cluster.Anchor = centreSim;
        }

        private static readonly List<Vector3Int> Ring = new List<Vector3Int>();

        /// <summary>
        /// The longest side, in reaches, of a claim that is searched for; a larger one is placed beyond every claim at once
        /// (NEB-518): it is far from Unity's origin anyway, and a search for its room costs its size to the fourth power.
        /// </summary>
        internal const int MaxSearchedClaimSide = 16;

        /// <summary>How many candidate regions one placement may test before it gives up the search, with a warning (NEB-518).</summary>
        internal const int MaxSearchSteps = 20_000;

        /// <summary>
        /// The lowest corner of a free region of <paramref name="size"/> units nearest Unity's origin, searched shell by
        /// shell (only each shell's surface). A region longer than <see cref="MaxSearchedClaimSide"/> is placed beyond
        /// every claim without a search, and a search that tests more than <see cref="MaxSearchSteps"/> regions stops
        /// there with a warning naming <paramref name="what"/>: no claim costs more than a few milliseconds to place.
        /// </summary>
        private static Vector3Int NearestFree(ScopeSpace space, Vector3Int size, ScopeCluster except, string what)
        {
            if (Math.Max(size.x, Math.Max(size.y, size.z)) > MaxSearchedClaimSide) return Beyond(space, size, except);
            // Corners whose region's centre is nearest Unity's origin first: a shell of single units at a time, the best
            // free corner of the shell taken (a face neighbour before a diagonal one).
            var half = new Vector3Int(size.x / 2, size.y / 2, size.z / 2);
            int steps = 0;
            for (int r = 0; steps < MaxSearchSteps; r++)
            {
                bool found = false;
                var best = default(Vector3Int);
                long bestDistance = long.MaxValue;
                for (int x = -r; x <= r; x++)
                for (int y = -r; y <= r; y++)
                {
                    // Inside the shell's x and y faces only its two z faces are on the shell.
                    bool face = x == -r || x == r || y == -r || y == r;
                    int zStep = face ? 1 : Math.Max(1, 2 * r);
                    for (int z = -r; z <= r; z += zStep)
                    {
                        long d = (long)x * x + (long)y * y + (long)z * z;
                        if (d >= bestDistance) continue;
                        var lo = new Vector3Int(x - half.x, y - half.y, z - half.z);
                        SearchSteps++;
                        steps++;
                        if (!Free(space, lo, size, except)) continue;
                        best = lo;
                        bestDistance = d;
                        found = true;
                    }
                }
                if (found) return best;
            }
            var far = Beyond(space, size, except);
            NebulaLog.Warn($"Scope {space.InstanceId:x}: no free room for {what} ({size.x} x {size.y} x {size.z} reaches of {space.Reach:0} m) within {MaxSearchSteps} tries of Unity's origin; its cluster is placed beyond every claim, at {far} (docs/frame-clusters.md D30).");
            return far;
        }

        private static readonly List<int> BeyondScratch = new List<int>();

        /// <summary>
        /// A region of <paramref name="size"/> units on the +x axis, at the first free place from Unity's origin outwards
        /// among the claims' far edges: free by construction past them all, and found in the claims' count squared, so two
        /// oversized clusters placed in turn take the same two places rather than leapfrogging outwards.
        /// </summary>
        private static Vector3Int Beyond(ScopeSpace space, Vector3Int size, ScopeCluster except)
        {
            BeyondScratch.Clear();
            BeyondScratch.Add(0);
            int maxX = 0;
            for (int i = 0; i < space.Clusters.Count; i++)
            {
                var c = space.Clusters[i];
                if (c == except || c.ClaimSize == Vector3Int.zero) continue;
                int end = c.ClaimLo.x + c.ClaimSize.x;
                if (end > 0) BeyondScratch.Add(end);
                maxX = Math.Max(maxX, end);
            }
            BeyondScratch.Sort();
            foreach (int x in BeyondScratch)
            {
                var lo = new Vector3Int(x, -size.y / 2, -size.z / 2);
                if (Free(space, lo, size, except)) return lo;
            }
            return new Vector3Int(maxX, -size.y / 2, -size.z / 2);
        }

        /// <summary>Grow <paramref name="cluster"/>'s claim to hold a simulation-space point, when the larger claim is free.</summary>
        private static bool GrowTo(ScopeSpace space, ScopeCluster cluster, Double3 p)
        {
            double u = space.Reach, pad = u * 0.5;
            var lo = cluster.ClaimLo;
            var hi = cluster.ClaimLo + cluster.ClaimSize;
            lo = Vector3Int.Min(lo, new Vector3Int(Down((p.X - pad) / u), Down((p.Y - pad) / u), Down((p.Z - pad) / u)));
            hi = Vector3Int.Max(hi, new Vector3Int(Up((p.X + pad) / u), Up((p.Y + pad) / u), Up((p.Z + pad) / u)));
            var size = hi - lo;
            if (!Free(space, lo, size, cluster)) return false;
            cluster.ClaimLo = lo;
            cluster.ClaimSize = size;
            return true;
        }

        /// <summary>A new, empty cluster for an absolute point no cluster holds: what a conversion places something into (a lease row, a teleport).</summary>
        private static ScopeCluster Reserve(ScopeSpace space, Double3 absolute)
        {
            var cluster = new ScopeCluster(space, space.Primary.Cell);
            space.Clusters.Add(cluster);
            Place(space, cluster, absolute, absolute, $"a place reserved at {absolute}");
            return cluster;
        }

        private static void DropCluster(ScopeSpace space, ScopeCluster c)
        {
            foreach (var m in c.MemberList) { space.ByMember.Remove(m); if (m != null) space.ByRoot.Remove(m.transform); }
            c.MemberList.Clear();
            c.Released = true;
            space.Clusters.Remove(c);
            if (Current == c) Current = null;
        }

        private static readonly HashSet<Container> Present = new HashSet<Container>();
        private static readonly List<Container> Gone = new List<Container>();

        /// <summary>Forget members that left the scope (or this worker) since the last pass, and rebuild the member lists.</summary>
        private static void Prune(ScopeSpace space)
        {
            Present.Clear();
            for (int i = 0; i < Infos.Count; i++) Present.Add(Infos[i].Box);
            Gone.Clear();
            foreach (var pair in space.ByMember) if (pair.Key == null || !Present.Contains(pair.Key)) Gone.Add(pair.Key);
            foreach (var box in Gone)
            {
                space.ByMember.Remove(box);
                if (box != null) space.ByRoot.Remove(box.transform);
            }
            space.RebuildLists();
        }

        /// <summary>The scope is one group again: the survivor's origin becomes the scope frame's, without moving anything, and the clusters go.</summary>
        private static void Release(ScopeSpace space, Vector3Int cell)
        {
            space.Frame.AdoptCell(cell);
            foreach (var c in space.Clusters) { c.Released = true; c.MemberList.Clear(); }
            space.Clusters.Clear();
            space.ByMember.Clear();
            space.ByRoot.Clear();
            Spaces.Remove(space.InstanceId);
            SpaceList.Remove(space);
            if (Current != null && Current.Space == space) Current = null;
        }

        /// <summary>The scope's last runtime container on this worker went: forget its clusters, keeping the primary's origin.</summary>
        internal static void Forget(ulong instanceId)
        {
            if (!Spaces.TryGetValue(instanceId, out var space)) return;
            // Members still here (a pinned instance frame giving way to a grid's, D28) go back to the primary's origin
            // first, so every container of the scope stands about the one cell the frame keeps.
            Moves.Clear();
            foreach (var pair in space.ByMember)
                if (pair.Key != null && pair.Value != space.Primary && !pair.Value.Released)
                    Moves.Add(new Move { Box = pair.Key, To = space.Primary, From = pair.Value.Cell });
            if (Moves.Count > 0) Apply(space, new List<Move>(Moves));
            Collapse(space);
        }

        /// <summary>A scope whose members all left this worker: forget its clusters, keeping the primary's origin.</summary>
        private static void Collapse(ScopeSpace space) => Release(space, space.Primary.Cell);

        // ------------------------------------------------------------------------------------ re-posing

        private static readonly Dictionary<Container, Vector3> MovedBy = new Dictionary<Container, Vector3>();
        private static readonly List<CharacterController> Suspended = new List<CharacterController>();
        private static readonly Dictionary<ScopeCluster, List<Container>> MovedInto = new Dictionary<ScopeCluster, List<Container>>();

        /// <summary>
        /// Move each root container to the origin of the cluster it is now in: its transform to its absolute place about
        /// that origin, every entity in it told (history, interpolation, <see cref="NetworkBehaviour.OnOriginShifted"/>),
        /// every physics frame carried in it rebased, character controllers reinserted rather than swept.
        /// </summary>
        private static void Apply(ScopeSpace space, List<Move> moves)
        {
            if (moves.Count == 0) return;
            MovedBy.Clear();
            foreach (var list in MovedInto.Values) list.Clear();
            Suspended.Clear();
            foreach (var m in moves)
            {
                if (m.Box == null) continue;
                foreach (var e in m.Box.Entities)
                {
                    if (e == null) continue;
                    var controller = e.GetComponent<CharacterController>();
                    if (controller != null && controller.enabled) { controller.enabled = false; Suspended.Add(controller); }
                }
            }
            PhysicsFrames.BeginRebase();
            try
            {
                foreach (var m in moves)
                {
                    var box = m.Box;
                    if (box == null) continue;
                    space.Assign(box, m.To);
                    if (m.From == m.To.Cell) continue;
                    var delta = ScopeFrame.ShiftDelta(space.CellSize, m.From, m.To.Cell);
                    if (space.Grid != null && space.Grid.TryCoordOf(box.RuntimeId, out var coord))
                    {
                        var before = box.transform.position;
                        box.transform.position = AboutCell(space, coord, m.To.Cell);
                        delta = box.transform.position - before;
                    }
                    else if (box.HasPlacedCenter && box.FixedParent == null)
                    {
                        // An instance's part (or any root placed from its row): from its absolute centre in double, so one
                        // first placed about a far origin, where a float is metres apart, lands exactly (D28).
                        var before = box.transform.position;
                        box.transform.position = (box.PlacedCenter + m.To.OriginOffset).ToVector3();
                        delta = box.transform.position - before;
                    }
                    else box.transform.position += delta;
                    box.RefreshCache();
                    MovedBy[box] = delta;
                    if (!MovedInto.TryGetValue(m.To, out var into)) MovedInto[m.To] = into = new List<Container>();
                    into.Add(box);
                }
                Reposes += MovedBy.Count;
                if (MovedBy.Count > 0)
                {
                    foreach (var e in NetworkIdentity.Live)
                    {
                        if (e == null || e.Container == null) continue;
                        var root = e.Container.ScopeRoot;
                        if (root != null && MovedBy.TryGetValue(root, out var d)) e.ShiftScopeSpace(d);
                    }
                    ContainerRegistry.RehashRuntimeInternal();
                }
            }
            finally
            {
                PhysicsFrames.EndRebase();
                foreach (var controller in Suspended) if (controller != null) controller.enabled = true;
                Suspended.Clear();
            }
            Physics.SyncTransforms();
            space.RebuildLists();
            foreach (var pair in MovedInto)
            {
                if (pair.Value.Count == 0) continue;
                var d = MovedBy[pair.Value[0]];
                Reposed?.Invoke(pair.Key, d, pair.Value);
            }
        }

        /// <summary>A chunk's centre about an origin cell, as <see cref="RuntimeGrid.CenterOf"/> computes it.</summary>
        private static Vector3 AboutCell(ScopeSpace space, Vector3Int coord, Vector3Int origin)
        {
            var cs = space.CellSize;
            bool planar = space.Grid != null && space.Grid.Planar;
            return new Vector3(
                (float)(((long)coord.x - origin.x + 0.5) * cs.x),
                planar ? (float)(-(long)origin.y * (double)cs.y) : (float)(((long)coord.y - origin.y + 0.5) * cs.y),
                (float)(((long)coord.z - origin.z + 0.5) * cs.z));
        }

        // ------------------------------------------------------------------------------------ keeping entities in claims

        private static readonly List<NetworkIdentity> Out = new List<NetworkIdentity>();

        /// <summary>
        /// Worker, after the callbacks and before the scenes step: an authoritative entity standing directly in a root
        /// container of a clustered scope that a callback moved out of its cluster's claim (by more than half a reach) goes
        /// to the cluster that owns where it is now, its absolute position, velocity and history kept. One alone in its
        /// cluster takes the cluster with it instead (an origin shift of that cluster), absorbing an empty cluster that
        /// waits where it went (D15, <c>docs/frame-clusters.md</c> D24).
        /// </summary>
        internal static void KeepInClaims(IReadOnlyList<NetworkIdentity> entities)
        {
            if (Spaces.Count == 0 || entities == null) return;
            Out.Clear();
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (e == null || e.Container == null || e.Space != null) continue;
                var root = e.Container.ScopeRoot;
                if (root == null || !Spaces.TryGetValue(root.InstanceId, out var space)) continue;
                if (!space.ByMember.TryGetValue(root, out var cluster)) continue;
                if (cluster.ClaimDistance(Double3.From(e.transform.position)) <= space.Reach * 0.5) continue;
                Out.Add(e);
            }
            foreach (var e in Out) Keep(e, entities);
            Out.Clear();
        }

        private static void Keep(NetworkIdentity e, IReadOnlyList<NetworkIdentity> entities)
        {
            var root = e.Container.ScopeRoot;
            var space = Spaces[root.InstanceId];
            var cluster = space.ByMember[root];
            var sim = Double3.From(e.transform.position);
            var absolute = sim - cluster.OriginOffset;
            ScopeCluster target = null;
            for (int i = 0; i < space.Clusters.Count; i++)
            {
                var c = space.Clusters[i];
                if (c != cluster && c.ClaimDistance(absolute + c.OriginOffset) <= 0.0) { target = c; break; }
            }
            if (AloneIn(cluster, e, entities) && (target == null || !HasEntities(target)))
            {
                Follow(space, cluster, target, absolute);
                cluster.LeadBox = root;
                cluster.LeadAbs = absolute;
                Followed++;
                return;
            }
            if (target == null) target = Reserve(space, absolute);
            var to = absolute + target.OriginOffset;
            var before = e.transform.position;
            var rb = e.GetComponent<Rigidbody>();
            e.transform.position = to.ToVector3();
            if (rb != null) rb.position = e.transform.position;
            e.ShiftScopeSpace(e.transform.position - before);
            Moved++;
        }

        private static bool AloneIn(ScopeCluster cluster, NetworkIdentity e, IReadOnlyList<NetworkIdentity> entities)
        {
            for (int i = 0; i < entities.Count; i++)
            {
                var other = entities[i];
                if (other == null || other == e || other.Container == null) continue;
                var root = other.Container.ScopeRoot;
                if (root != null && cluster.Space.ByMember.TryGetValue(root, out var c) && c == cluster) return false;
            }
            return true;
        }

        private static bool HasEntities(ScopeCluster cluster)
        {
            foreach (var m in cluster.MemberList) if (m != null && m.Entities.Count > 0) return true;
            return false;
        }

        /// <summary>Move <paramref name="cluster"/>'s origin so the absolute point is in the middle of its claim, taking <paramref name="absorb"/>'s members with it.</summary>
        private static void Follow(ScopeSpace space, ScopeCluster cluster, ScopeCluster absorb, Double3 absolute)
        {
            var cs = space.CellSize;
            // Put the point where the cluster was placed (nearest Unity's origin its claim allows), or else in the claim's
            // middle, keeping the claim where it is in simulation space: a lone mover stays near Unity's origin.
            cluster.ClaimBox(out var min, out var max);
            var centre = cluster.ClaimHolds(cluster.Anchor) ? cluster.Anchor : Mid(min, max);
            var cell = new Vector3Int(
                (int)Math.Round((absolute.X - centre.X) / cs.x),
                space.Grid != null && space.Grid.Planar ? cluster.Cell.y : (int)Math.Round((absolute.Y - centre.Y) / cs.y),
                (int)Math.Round((absolute.Z - centre.Z) / cs.z));
            Moves.Clear();
            var oldCell = cluster.Cell;
            cluster.Cell = cell;
            foreach (var m in cluster.MemberList) Moves.Add(new Move { Box = m, To = cluster, From = oldCell });
            if (absorb != null)
            {
                foreach (var m in absorb.MemberList) Moves.Add(new Move { Box = m, To = cluster, From = absorb.Cell });
            }
            var list = new List<Move>(Moves);
            if (absorb != null) DropClusterKeepMembers(space, absorb);
            Apply(space, list);
            if (cluster == space.Primary) space.Frame.AdoptCell(cell);
            // The members behind it are out of the claim now; the next pass regroups them.
            space.Digest = 0;
        }

        private static void DropClusterKeepMembers(ScopeSpace space, ScopeCluster c)
        {
            c.Released = true;
            space.Clusters.Remove(c);
            if (Current == c) Current = null;
        }

        // ------------------------------------------------------------------------------------ warnings

        private static bool _warnedSweepAndPrune;

        /// <summary>
        /// In the Editor: a scope's clusters share its one physics scene, so under Sweep and Prune the first step after a
        /// cluster's members are re-posed re-sorts everything they crossed (D20, D27). Warned once.
        /// </summary>
        [System.Diagnostics.Conditional("UNITY_EDITOR")]
        private static void WarnSweepAndPrune(ScopeFrame frame)
        {
#if UNITY_EDITOR
            if (_warnedSweepAndPrune) return;
            _warnedSweepAndPrune = true;
            var assets = UnityEditor.AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/DynamicsManager.asset");
            if (assets == null || assets.Length == 0 || assets[0] == null) return;
            var type = new UnityEditor.SerializedObject(assets[0]).FindProperty("m_BroadphaseType");
            if (type == null || type.intValue != 0) return;
            NebulaLog.Warn($"{frame}'s space is simulated in clusters that share its one physics scene, and the project's broadphase is Sweep and Prune: the first physics step after a cluster's members are re-posed costs time for every collider they passed, hundreds of milliseconds for thousands of colliders moved kilometres. Set Project Settings > Physics > Broadphase Type to Automatic Box Pruning (docs/frame-clusters.md D20, D27).");
#endif
        }

        /// <summary>Forget every scope's clusters (tests, and a worker shutting down).</summary>
        internal static void Reset()
        {
            Spaces.Clear();
            SpaceList.Clear();
            Current = null;
            _passTick = 0;
            Reposes = Followed = Moved = 0;
            SearchSteps = 0;
            LargestPlaced = 0;
        }
    }
}
