using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Nebula
{
    /// <summary>
    /// The motion of a physics frame in the space around it, once per tick, on every process that holds the frame
    /// (<c>docs/container-tree.md</c> D14): its pose, linear and angular velocity, and linear acceleration. The frame's
    /// owner computes it from the carrier it simulates; everyone else from the replicated stream, so a leased interior
    /// reads it one replication delay late. Nebula applies no fictitious forces by itself: whether crates slide when the
    /// ship brakes is the game's call, made with <see cref="FrameInertia"/> on the bodies that should, or from
    /// <see cref="LocalAcceleration"/> and <see cref="LocalAngularVelocity"/> directly.
    /// </summary>
    public struct PhysicsFrameState
    {
        /// <summary>The frame's origin in the space around it.</summary>
        public Vector3 Position;
        /// <summary>The frame's orientation in the space around it.</summary>
        public Quaternion Rotation;
        /// <summary>Linear velocity of the frame's origin, in the space around it (m/s).</summary>
        public Vector3 Velocity;
        /// <summary>Angular velocity, in the space around it (radians per second, axis times rate).</summary>
        public Vector3 AngularVelocity;
        /// <summary>Linear acceleration of the frame's origin, in the space around it (m/s²).</summary>
        public Vector3 Acceleration;
        /// <summary>The tick this state was taken at.</summary>
        public uint Tick;
        /// <summary>At least two samples have been taken, so the rates mean something.</summary>
        public bool HasRates;

        /// <summary><see cref="Acceleration"/> expressed in the frame's own axes: what an accelerometer bolted to the deck reads.</summary>
        public Vector3 LocalAcceleration => Quaternion.Inverse(Rotation) * Acceleration;
        /// <summary><see cref="AngularVelocity"/> in the frame's own axes.</summary>
        public Vector3 LocalAngularVelocity => Quaternion.Inverse(Rotation) * AngularVelocity;

        /// <summary>A frame-local point in the space around the frame.</summary>
        public Vector3 ToParent(Vector3 local) => Position + Rotation * local;
        /// <summary>A point in the space around the frame, in frame-local coordinates.</summary>
        public Vector3 ToLocal(Vector3 parent) => Quaternion.Inverse(Rotation) * (parent - Position);
        /// <summary>How fast a point fixed in the frame moves in the space around it: v + ω × r.</summary>
        public Vector3 PointVelocity(Vector3 local) => Velocity + Vector3.Cross(AngularVelocity, Rotation * local);
    }

    /// <summary>What a crossing policy says about one entity crossing a frame boundary (<c>docs/container-tree.md</c> D16).</summary>
    public enum FrameCrossing
    {
        /// <summary>Cross now.</summary>
        Allow,
        /// <summary>Do not cross: the entity stays in the container it is in. The game keeps it on its side (a hull wall).</summary>
        Veto,
        /// <summary>Not yet: ask again next tick (the airlock is cycling).</summary>
        Defer,
    }

    /// <summary>
    /// The game's say over where entities may cross a physics frame's boundary: anywhere on the hull, or only through
    /// portals. Asked on the worker that performs the crossing (the frame's pose owner, D15), once per tick while the
    /// entity wants to cross. Install one on <see cref="PhysicsFrames.CrossingPolicy"/>.
    /// </summary>
    public interface IFrameCrossingPolicy
    {
        /// <param name="entity">The entity that wants to cross.</param>
        /// <param name="frame">The frame whose boundary it crosses.</param>
        /// <param name="leaving">True when it leaves the frame for the space around it, false when it enters.</param>
        /// <param name="from">The container it is in.</param>
        /// <param name="to">The container it would be in after the crossing.</param>
        FrameCrossing Decide(NetworkIdentity entity, PhysicsFrame frame, bool leaving, Container from, Container to);
    }

    /// <summary>
    /// Where a physics frame's clusters simulate (<see cref="PhysicsFrame.ClusterScenes"/>, <c>docs/frame-clusters.md</c>
    /// D20). A frame with one cluster is the same in both.
    /// </summary>
    public enum ClusterScenes
    {
        /// <summary>
        /// Each cluster in a physics scene of its own: a cluster is isolated from the others by its scene. A worker
        /// steps one scene per cluster, and a member that changes cluster moves scene, which its behaviours hear in
        /// <see cref="NetworkBehaviour.OnPhysicsSceneChanged"/>.
        /// </summary>
        Separate,
        /// <summary>
        /// Every cluster in the frame's one physics scene, each in its own claim of simulation space: a cluster is
        /// isolated from the others by distance alone (at least <see cref="PhysicsFrame.ClusterReach"/> between any two
        /// clusters' cells). A worker steps one scene per frame; a member that changes cluster is re-parented and re-posed
        /// in place, and <see cref="NetworkBehaviour.OnPhysicsSceneChanged"/> never fires. Bound every query, or clamp
        /// it with <see cref="PhysicsFrame.ClaimExit"/>.
        /// </summary>
        Shared,
    }

    /// <summary>
    /// A group of things in a physics frame that are near each other, simulated in one Unity scene about one floating
    /// origin (<c>docs/frame-clusters.md</c>). A worker keeps one cluster for each group of members that are within
    /// <see cref="PhysicsFrame.ClusterReach"/> of each other (<see cref="PhysicsFrames.ClusterPass"/>), so far-apart
    /// places in one frame are each simulated near Unity's origin; a client keeps exactly one.
    /// <see cref="PhysicsFrame.Root"/>, <see cref="PhysicsFrame.Scene"/>, <see cref="PhysicsFrame.PhysicsScene"/> and
    /// <see cref="PhysicsFrame.Origin"/> answer for the current cluster (<see cref="PhysicsFrames.Current"/>).
    /// <para>
    /// The cluster's <see cref="Root"/> stays at the identity pose under the frame's pivot, and each <i>member</i> (a
    /// direct child of the root: a chunk of a planet's ground, an entity standing directly in the frame, the frame's
    /// interior geometry) carries the origin: it sits at its frame-local position less <see cref="Origin"/>, worked out
    /// in double, so every position Unity composes under it stays small however large the frame is (D1). A worker and a
    /// client hold the same layout (<c>docs/frame-clusters.md</c> D29): a client's one cluster follows its render anchor
    /// and what it predicts, and the pivot alone carries the frame's drawn pose. Read and write a member's pose through
    /// <see cref="PhysicsFrame.LocalOf(Transform)"/> and <see cref="PhysicsFrame.Attach(Transform, Double3)"/>.
    /// </para>
    /// </summary>
    public sealed class FrameCluster
    {
        internal FrameCluster(PhysicsFrame frame) { Frame = frame; }

        /// <summary>The frame this cluster is part of.</summary>
        public PhysicsFrame Frame { get; }

        /// <summary>The cluster's root: the members hang under it. At the identity pose on a worker.</summary>
        public Transform Root { get; internal set; }

        /// <summary>The Unity scene the cluster simulates in; invalid in the Editor outside play mode without a test scene factory.</summary>
        public Scene Scene { get; internal set; }

        /// <summary>The cluster's physics scene: where queries about anything in the cluster belong.</summary>
        public PhysicsScene PhysicsScene => Scene.IsValid() ? Scene.GetPhysicsScene() : Physics.defaultPhysicsScene;

        /// <summary>
        /// The cluster's floating origin: the frame-local point that sits at Unity's origin in the cluster's simulation
        /// space (<c>docs/container-tree.md</c> D19), and on a client the point the frame is drawn about too
        /// (<c>docs/frame-clusters.md</c> D29). Zero until it is moved: by a worker
        /// (<see cref="PhysicsFrames.ShiftOrigin(PhysicsFrame, Double3)"/>), or by a client as its render anchor travels.
        /// </summary>
        public Double3 Origin { get; internal set; }

        /// <summary>
        /// The frame-local point a member's <c>localPosition</c> is measured from: the cluster's <see cref="Origin"/>
        /// (members carry the origin, D1), on a worker and on a client alike (<c>docs/frame-clusters.md</c> D29). Every
        /// helper that reads or writes a member's pose goes through this one value.
        /// </summary>
        internal Double3 MemberOrigin;

        /// <summary>A member whose frame-local position Nebula knows exactly, and the <c>localPosition</c> it was given for it.</summary>
        internal struct Anchor
        {
            public Double3 FrameLocal;
            public Vector3 Written;
        }

        /// <summary>
        /// Members placed at an exact frame-local point (<see cref="PhysicsFrame.Attach(Transform, Double3, Quaternion)"/>:
        /// containers placed from their <see cref="ContainerPlacement.Center"/>, the frame's content at zero). An origin
        /// shift poses them again from that point rather than by adding the delta, and <see cref="PhysicsFrame.LocalOf"/>
        /// reads it back exactly, as long as the member still stands where it was put.
        /// </summary>
        internal readonly Dictionary<Transform, Anchor> Anchors = new Dictionary<Transform, Anchor>();

        /// <summary>
        /// The exact frame-local point <paramref name="member"/> was attached at, while it still stands there; else
        /// where its transform is (<see cref="MemberOrigin"/> plus its <c>localPosition</c>, in double). What a placement
        /// is written back from. Poses are composed from the transform itself (<see cref="PhysicsFrame.LocalOf"/>), which
        /// differs from this by at most the float spacing of the member's <c>localPosition</c>.
        /// </summary>
        internal Double3 PlacedPosition(Transform member)
        {
            var local = member.localPosition;
            if (Anchors.Count > 0 && Anchors.TryGetValue(member, out var anchor) && anchor.Written.Equals(local)) return anchor.FrameLocal;
            return MemberOrigin + local;
        }

        /// <summary>A frame-local point as the <c>localPosition</c> of a member standing there.</summary>
        internal Vector3 ToMember(Double3 frameLocal) => (frameLocal - MemberOrigin).ToVector3();

        /// <summary>
        /// Put every member where it belongs about <paramref name="memberOrigin"/>: an anchored one from its exact
        /// frame-local point, anything else moved by the difference (worked out in double).
        /// </summary>
        internal void MoveMembers(Double3 memberOrigin)
        {
            var shift = MemberOrigin - memberOrigin;
            MemberOrigin = memberOrigin;
            if (Root == null) return;
            for (int i = 0; i < Root.childCount; i++)
            {
                var member = Root.GetChild(i);
                var local = member.localPosition;
                if (Anchors.Count > 0 && Anchors.TryGetValue(member, out var anchor))
                {
                    if (anchor.Written.Equals(local))
                    {
                        anchor.Written = ToMember(anchor.FrameLocal);
                        Anchors[member] = anchor;
                        member.localPosition = anchor.Written;
                        continue;
                    }
                    Anchors.Remove(member); // moved since it was placed: from here on it is an ordinary member
                }
                member.localPosition = (Double3.From(local) + shift).ToVector3();
            }
            PruneAnchors();
        }

        private static readonly List<Transform> _stale = new List<Transform>();

        /// <summary>Forget anchors of members that are gone or no longer hang under the root.</summary>
        internal void PruneAnchors()
        {
            if (Anchors.Count == 0) return;
            _stale.Clear();
            foreach (var kv in Anchors) if (kv.Key == null || kv.Key.parent != Root) _stale.Add(kv.Key);
            for (int i = 0; i < _stale.Count; i++) Anchors.Remove(_stale[i]);
            _stale.Clear();
        }

        private readonly List<Transform> _members = new List<Transform>();

        /// <summary>
        /// The cluster's members: the direct children of its <see cref="Root"/> (chunks, entities standing directly in
        /// the frame, the frame's content, anything the game attached). Read afresh on each call; whatever hangs under a
        /// member goes where the member goes.
        /// </summary>
        public IReadOnlyList<Transform> Members
        {
            get
            {
                _members.Clear();
                if (Root != null) for (int i = 0; i < Root.childCount; i++) _members.Add(Root.GetChild(i));
                return _members;
            }
        }

        /// <summary>The cluster's scene is its own (made or taken from the pool) and goes back to the pool when it is released.</summary>
        internal bool OwnsScene;

        /// <summary>The worker steps the scene the cluster simulates in: its own, or the frame's first cluster's when they share it (D20).</summary>
        internal bool SceneSteps => OwnsScene || (Frame.SharesScene && Frame.OwnsScene);

        /// <summary>The cells (cubes of <see cref="PhysicsFrame.ClusterReach"/>) the cluster's members were in at the last pass, and those added since.</summary>
        internal readonly HashSet<Vector3Int> Cells = new HashSet<Vector3Int>();

        /// <summary>The cells are not known yet (a new cluster, or members put under the root without going through <see cref="PhysicsFrame.Attach(Transform, Double3, Quaternion)"/>).</summary>
        internal bool CellsDirty = true;

        /// <summary>Authoritative entities counted in the cluster at the last pass: the frame answers for the cluster with the most when no cluster is current.</summary>
        internal int Authoritative;

        /// <summary>What the pass knows of one member without asking Unity again: its components and its frame-local place when last read.</summary>
        internal struct MemberInfo
        {
            public Transform T;
            public Container Box;
            public NetworkIdentity Id;
            public Double3 Position;
        }

        /// <summary>The members as the pass last read them (<see cref="PhysicsFrames"/>' cluster pass); rebuilt when <see cref="InfosDirty"/> or the root's child count changed.</summary>
        internal readonly List<MemberInfo> Infos = new List<MemberInfo>();

        /// <summary>Members came or went through Nebula since <see cref="Infos"/> was read.</summary>
        internal bool InfosDirty = true;

        /// <summary>The cluster was released: its members went elsewhere and its scene back to the pool.</summary>
        public bool Released { get; internal set; }

        /// <summary>
        /// The cluster holds a claim (<c>docs/frame-clusters.md</c> D12): a box of simulation space, lattice cells
        /// <see cref="ClaimLo"/> to <see cref="ClaimLo"/> + <see cref="ClaimSize"/> of <see cref="PhysicsFrame.ClaimUnit"/>,
        /// that holds every member and no other cluster's claim. Only while the frame has more than one cluster.
        /// </summary>
        internal bool HasClaim;
        internal Vector3Int ClaimLo, ClaimSize;

        /// <summary>Whether the warning for a claim too large to lay out (NEB-518) was logged for this cluster.</summary>
        internal bool WarnedLargeClaim;

        /// <summary>
        /// Passes left before an empty cluster reserved for a place (<see cref="PhysicsFrame.LocalToSimulation(Vector3)"/>
        /// near no cluster) is released; 0 for an ordinary cluster.
        /// </summary>
        internal int Pending;

        /// <summary>The cell a pending cluster was reserved for: its cell until something stands there or it is released.</summary>
        internal Vector3Int ReservedCell;

        public override string ToString() => $"cluster({Frame}, origin {Origin})";
    }

    /// <summary>
    /// A container's own physics frame: a local physics scene in which the container stands still
    /// (<c>docs/container-tree.md</c> §3). Everything the container holds is parented under <see cref="Root"/>, so in
    /// simulation space (every worker, and a client while it predicts) positions inside the frame are container-local
    /// and "down" is the container's own down.
    /// <para>
    /// The frame is simulated in <see cref="Clusters"/> (one for now, <c>docs/frame-clusters.md</c>). On a worker the
    /// root stays at the identity and each direct child of it carries the floating origin (D1), so read a pose in the
    /// frame with <see cref="LocalOf(Transform)"/> and put something into it with <see cref="Attach(Transform, Double3)"/>
    /// rather than through <c>localPosition</c> under the root.
    /// </para>
    /// </summary>
    public sealed class PhysicsFrame
    {
        internal PhysicsFrame()
        {
            _clusters.Add(new FrameCluster(this));
        }

        private readonly List<FrameCluster> _clusters = new List<FrameCluster>(1);

        /// <summary>
        /// The clusters the frame is simulated in (<c>docs/frame-clusters.md</c>): one on a client and for any frame
        /// whose contents stay within <see cref="ClusterReach"/> of each other; one for each far-apart group on a worker.
        /// </summary>
        public IReadOnlyList<FrameCluster> Clusters => _clusters;

        /// <summary>
        /// The cluster the frame-wide members (<see cref="Root"/>, <see cref="Scene"/>, <see cref="Origin"/>, the
        /// conversions) answer for: the current cluster (<see cref="PhysicsFrames.Current"/>) when it is in this frame, or
        /// holds something that stands in it; else the cluster with the most authoritative entities (<see cref="Primary"/>).
        /// </summary>
        internal FrameCluster Cluster => _clusters.Count == 1 ? _clusters[0] : PhysicsFrames.ClusterFor(this);

        /// <summary>
        /// <see cref="Cluster"/> for a read of a frame-wide member by game code (<see cref="Root"/>, <see cref="Scene"/>,
        /// <see cref="PhysicsScene"/>, <see cref="Origin"/>, <see cref="Container.ContentRoot"/>): with several clusters and
        /// no current one the answer is the primary cluster's, which says nothing about where the caller works, so the
        /// Editor and development builds warn once per call site (<c>docs/frame-clusters.md</c> D7). Nebula's own code
        /// reads <see cref="Cluster"/>.
        /// </summary>
        internal FrameCluster Answering
        {
            get
            {
                if (_clusters.Count == 1) return _clusters[0];
                var current = PhysicsFrames.CurrentFor(this);
                if (current != null) return current;
                WarnAmbiguous();
                return Primary;
            }
        }

        [System.Diagnostics.Conditional("UNITY_EDITOR"), System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
        private void WarnAmbiguous() => PhysicsFrames.WarnAmbiguousRead(this);

        /// <summary>
        /// The cluster with the most authoritative entities, then the most entities, then the most members: counted on
        /// the first ask after each worker tick, after clusters were added or members moved between them, and after an
        /// entity entered or left a container of the frame.
        /// </summary>
        internal FrameCluster Primary
        {
            get
            {
                if (_primary != null && !_primary.Released) return _primary;
                if (_clusters.Count > 1) PhysicsFrames.CountAuthoritative(this);
                return _primary != null ? _primary : _clusters[0];
            }
        }
        internal FrameCluster _primary;

        /// <summary>
        /// Worker, with claims: the cluster that holds the middle of the layout (<c>docs/frame-clusters.md</c> D42), the
        /// one that simulates the most entities. It keeps the role until another simulates strictly more.
        /// </summary>
        internal FrameCluster Anchor;

        /// <summary>The longest side of the box around one cluster's members at the last pass, in metres.</summary>
        internal double LargestExtent;

        /// <summary>
        /// Worker: how far from Unity's origin, in metres, the farthest body this worker simulates in the frame stood in
        /// its cluster's simulation space at the last cluster pass (the authoritative entities among and in its clusters'
        /// members). What a body's float precision follows: 0.12 mm of spacing to 2 km, 0.5 mm to 8 km, 4 mm at 50 km.
        /// See also <see cref="FarthestInAnchor"/>.
        /// <c>docs/frame-clusters.md</c> D37 says what Nebula holds it to; a game can show it in a dev command.
        /// 0 on a client and before the first pass.
        /// </summary>
        public double FarthestSimulated { get; internal set; }

        /// <summary>
        /// Worker: <see cref="FarthestSimulated"/> for the frame's cluster that simulates the most (with one cluster, that
        /// one), which Nebula keeps within <see cref="PhysicsFrames.OriginShiftThreshold"/> plus half the extent of what
        /// it simulates of Unity's origin (<c>docs/frame-clusters.md</c> D42). The other clusters sit at their places in
        /// the layout, a few lattice cells out. 0 on a client and before the first pass.
        /// </summary>
        public double FarthestInAnchor { get; internal set; }

        /// <summary>Ticks since the last cluster pass over this frame (<see cref="PhysicsFrames.ClusterPassTicks"/>).</summary>
        internal int SincePass;

        /// <summary>
        /// A digest of every member's cluster and cells at the last pass that regrouped nothing (0: none yet). A pass
        /// that finds the same digest skips the regrouping: no member changed cell, none came or went, and the
        /// arrangement was already settled.
        /// </summary>
        internal ulong SettledCells;

        /// <summary>How many passes skipped the regrouping, and how many ran it (tests and profiling).</summary>
        internal int PassesSkipped, PassesRegrouped;

        /// <summary>When the frame last warned of a cluster larger than <see cref="PhysicsFrames.ClusterExtentWarning"/> (realtime seconds).</summary>
        internal float WarnedAt = float.NegativeInfinity;

        /// <summary>
        /// The side of a lattice cell of the clusters' claims, in metres (<see cref="ClusterReach"/> when they were laid
        /// out); 0 while the frame has one cluster and so no claims.
        /// </summary>
        internal double ClaimUnit;

        /// <summary>Which cluster's claim holds each lattice cell of simulation space (<see cref="ClaimUnit"/>).</summary>
        internal readonly Dictionary<Vector3Int, FrameCluster> ClaimCells = new Dictionary<Vector3Int, FrameCluster>();

        /// <summary>Per claim size, where in the sorted places the last search found room (<see cref="PhysicsFrames"/>' claims).</summary>
        internal readonly Dictionary<Vector3Int, int> PlaceCursor = new Dictionary<Vector3Int, int>();

        /// <summary>
        /// Light reservations (<c>docs/frame-clusters.md</c> 8e): a claim and a mapping for a place near no cluster, with no
        /// cluster and no scene until something arrives. By the lattice cells of their claims, and by the cluster-grid cell
        /// of their place.
        /// </summary>
        internal readonly Dictionary<Vector3Int, PhysicsFrames.Reservation> ReservedClaims = new Dictionary<Vector3Int, PhysicsFrames.Reservation>();
        internal readonly Dictionary<Vector3Int, PhysicsFrames.Reservation> ReservedPlaces = new Dictionary<Vector3Int, PhysicsFrames.Reservation>();
        internal readonly List<PhysicsFrames.Reservation> Reservations = new List<PhysicsFrames.Reservation>();
        internal long ReservationClock;
        /// <summary>Where in the sorted places the last light reservation found room; -1 to search from beyond the populated claims again.</summary>
        internal int ReservationCursor = -1;

        /// <summary>How many light reservations the frame holds now.</summary>
        internal int ReservationCount => Reservations.Count;

        /// <summary>Which cluster owns each cell of the cluster grid; rebuilt when <see cref="CellOwnersDirty"/>.</summary>
        internal readonly Dictionary<Vector3Int, FrameCluster> CellOwners = new Dictionary<Vector3Int, FrameCluster>();
        internal bool CellOwnersDirty = true;

        /// <summary>
        /// The size of a cell of the cluster grid, in metres (<c>docs/frame-clusters.md</c> D3): two members closer than
        /// this are always simulated in the same cluster, and so in the same physics scene. Set it to the longest
        /// physical interaction in the frame: the longest ray cast, lag-compensated shot or physics sensor sweep. Clusters
        /// merge as soon as their cells touch and split only when two empty cells lie between their parts (D4). Default
        /// 2,048 m. A frame smaller than this never has a second cluster.
        /// </summary>
        public float ClusterReach { get; set; } = 2048f;

        private ClusterScenes _clusterScenes = PhysicsFrames.DefaultClusterScenes;

        /// <summary>
        /// Whether this frame's clusters each simulate in a physics scene of their own (<see cref="Nebula.ClusterScenes.Separate"/>)
        /// or all share the frame's one scene, each in its own claim (<see cref="Nebula.ClusterScenes.Shared"/>,
        /// <c>docs/frame-clusters.md</c> D20). Starts at <see cref="PhysicsFrames.DefaultClusterScenes"/>. Set it before the
        /// frame has a second cluster, for example in <see cref="PhysicsFrames.Created"/>: once it has, a change is ignored
        /// with a warning. A frame with one cluster is the same in both modes.
        /// </summary>
        public ClusterScenes ClusterScenes
        {
            get => _clusterScenes;
            set
            {
                if (value == _clusterScenes) return;
                if (_clusters.Count > 1)
                {
                    NebulaLog.Warn($"{this} has {_clusters.Count} clusters: its ClusterScenes stays {_clusterScenes} (set it before the frame has a second cluster, docs/frame-clusters.md D20).");
                    return;
                }
                _clusterScenes = value;
            }
        }

        /// <summary>The frame's clusters share its one physics scene (D20).</summary>
        internal bool SharesScene => _clusterScenes == ClusterScenes.Shared;

        /// <summary>
        /// Raised on a worker after members of this frame moved from one cluster to another (a merge, a split, or a member
        /// placed far away), with the cluster they left and the one they joined. Whatever moved changed physics scene and
        /// simulation space; Nebula has already shifted the moved entities' pose history and called
        /// <see cref="NetworkBehaviour.OnOriginShifted"/> and <see cref="NetworkBehaviour.OnPhysicsSceneChanged"/> on them.
        /// </summary>
        public event Action<FrameCluster, FrameCluster> ClusterChanged;

        internal void RaiseClusterChanged(FrameCluster from, FrameCluster to)
        {
            try { ClusterChanged?.Invoke(from, to); }
            catch (Exception e) { NebulaLog.Error($"PhysicsFrame.ClusterChanged threw: {e}"); }
        }

        internal void AddCluster(FrameCluster cluster) => _clusters.Add(cluster);
        internal int IndexOfCluster(FrameCluster cluster) => _clusters.IndexOf(cluster);
        internal void RemoveCluster(FrameCluster cluster) => _clusters.Remove(cluster);

        /// <summary>The cluster whose root is <paramref name="root"/>, or null.</summary>
        internal FrameCluster ClusterOfRoot(Transform root)
        {
            if (root == null) return null;
            for (int i = 0; i < _clusters.Count; i++) if (_clusters[i].Root == root) return _clusters[i];
            return null;
        }

        /// <summary>The cluster whose root <paramref name="t"/> is or hangs under, or null.</summary>
        internal FrameCluster ClusterUnder(Transform t)
        {
            if (t == null) return null;
            if (_clusters.Count == 1)
            {
                var only = _clusters[0];
                return only.Root != null && (t == only.Root || PhysicsFrames.IsUnder(t, only.Root)) ? only : null;
            }
            int hops = 0;
            for (var x = t; x != null && hops < 256; x = x.parent, hops++)
            {
                var c = ClusterOfRoot(x);
                if (c != null) return c;
            }
            return null;
        }

        /// <summary>
        /// The cluster <paramref name="c"/> is simulated in, in this frame: the cluster it hangs under, or for something
        /// in a frame inside this one (a crate in a ship standing on a planet), the cluster its outermost carrier in this
        /// frame hangs under. Null when it is not in this frame.
        /// </summary>
        public FrameCluster ClusterOf(Component c)
        {
            if (c == null) return null;
            var under = ClusterUnder(c.transform);
            if (under != null) return under;
            Container space = null;
            if (c is NetworkIdentity id) space = id.Space;
            else if (c is Container box) space = box.Space;
            else
            {
                var owner = c.GetComponentInParent<NetworkIdentity>();
                if (owner != null) space = owner.Space;
            }
            int hops = 0;
            for (var s = space; s != null && hops <= ContainerRegistry.ChainBound; s = s.Space, hops++)
            {
                if (s.Space == null || s.Space.Frame != this) continue;
                return ClusterUnder(s.transform);
            }
            return null;
        }

        /// <summary>
        /// The cluster that owns the cell (a cube of <see cref="ClusterReach"/>) holding the frame-local point
        /// <paramref name="frameLocal"/>, else one that owns a cell touching it; null when no cluster is near it.
        /// What a new member placed there joins.
        /// </summary>
        public FrameCluster ClusterAt(Double3 frameLocal) => PhysicsFrames.ClusterNear(this, frameLocal);

        /// <summary>The container that owns this frame.</summary>
        public Container Owner { get; internal set; }
        /// <summary>
        /// The frame root: every entity and fixed child container inside the frame hangs under it. On a worker it stays
        /// at the identity pose and its direct children carry the floating origin; place things in the frame with
        /// <see cref="Attach(Transform, Double3)"/> and read where they are with <see cref="LocalOf(Transform)"/>.
        /// </summary>
        public Transform Root { get => Answering.Root; internal set => Cluster.Root = value; }
        /// <summary>
        /// The Unity scene the frame (its current cluster) simulates in; invalid in the Editor outside play mode without a
        /// test scene factory. In a frame whose clusters share a scene (<see cref="ClusterScenes"/>), that one scene.
        /// </summary>
        public Scene Scene { get => SharesScene ? _clusters[0].Scene : Answering.Scene; internal set => Cluster.Scene = value; }
        /// <summary>
        /// The frame's physics scene: where queries about anything inside the frame belong. In a frame whose clusters share
        /// a scene (<see cref="ClusterScenes"/>), that one scene, whatever cluster the caller works in.
        /// </summary>
        public PhysicsScene PhysicsScene => SharesScene ? _clusters[0].PhysicsScene : Answering.PhysicsScene;
        /// <summary>The frame's motion this tick (D14).</summary>
        public PhysicsFrameState State => _state;
        /// <summary>The frame's pose is driven by an entity (its carrier), so only that entity's authority knows it exactly (D15).</summary>
        public bool HasPoseOwner => Owner != null && Owner.IsDynamic;

        /// <summary>
        /// The frame's floating origin (<c>docs/container-tree.md</c> D19): the frame-local point that sits at Unity's
        /// origin in simulation space. Zero until the worker moves it with <see cref="PhysicsFrames.ShiftOrigin"/>; a
        /// planet's frame is large, and physics a few thousand kilometres from Unity's origin would be imprecise. A
        /// client keeps one too, near what it predicts in the frame, by the same rule
        /// (<see cref="PhysicsFrames.BeginSimulation(Container, Transform)"/>). Narrowed from the cluster's
        /// <see cref="FrameCluster.Origin"/>, which is held in double.
        /// </summary>
        public Vector3 Origin { get => Answering.Origin.ToVector3(); internal set => Cluster.Origin = Double3.From(value); }

        /// <summary>
        /// The worker's automatic origin shifts (<see cref="PhysicsFrames.AutoShift"/>) move this frame's origin across,
        /// never up or down. Set by a planar chunk grid hosted in the frame (<c>docs/container-tree.md</c> D22), whose
        /// columns, like a planar root grid's, never shift vertically; a game may set it for a frame of its own.
        /// <see cref="PhysicsFrames.ShiftOrigin"/> called directly still moves the origin wherever it is told.
        /// </summary>
        public bool KeepOriginLevel { get; set; }

        /// <summary>
        /// Raised after this frame's origin moved: the delta every cached simulation-space position of this frame gets
        /// (pose history, interpolation buffers and game caches are moved by Nebula for its own entities), and every
        /// <c>localPosition</c> of a member (a direct child of the root) got. On a worker, and on a client as its
        /// render anchor travels (<c>docs/frame-clusters.md</c> D29).
        /// </summary>
        public event Action<Vector3> Shifted;

        internal void RaiseShifted(Vector3 delta) => Shifted?.Invoke(delta);

        /// <summary>
        /// A frame-local position (container-local) where it sits in simulation space right now. Inside a worker's
        /// callback for an entity, in the simulation space of that entity's cluster (<see cref="PhysicsFrames.Current"/>).
        /// Outside one, in the space of the cluster that has a cell within half of <see cref="ClusterReach"/> of the
        /// point; for a point near no cluster, a worker reserves a place for it (a claim with no cluster or scene until
        /// something arrives, released after a few passes if nothing comes, at most
        /// <see cref="PhysicsFrames.ReservationCap"/> a frame), so whatever is then put at the returned position stands at
        /// <paramref name="local"/> (<c>docs/frame-clusters.md</c> D12, 8e). To ask without reserving, call
        /// <see cref="TryLocalToSimulation(Double3, out Vector3)"/>.
        /// </summary>
        public Vector3 LocalToSimulation(Vector3 local) => local + OffsetForLocal(Double3.From(local), true).ToVector3();

        /// <summary>
        /// A frame-local position given in double where it sits in simulation space right now: the difference is taken
        /// in double before it is narrowed, so a point 200 km from the frame's centre but near its floating origin comes
        /// out exact to a float's spacing at its simulation position (a fraction of a millimetre), not at 200 km. Which
        /// cluster's space it is in follows <see cref="LocalToSimulation(Vector3)"/>.
        /// </summary>
        public Vector3 LocalToSimulation(Double3 local) => (local + OffsetForLocal(local, true)).ToVector3();

        /// <summary>
        /// <see cref="LocalToSimulation(Double3)"/> without reserving anything: true, with the position, when a cluster
        /// owns the point (the current one inside a callback; outside one, a cluster with a cell within half of
        /// <see cref="ClusterReach"/> of it, or a place already reserved for it); false when none does, and then
        /// <paramref name="position"/> is the point read through the primary cluster, which is not where something put
        /// there would stand. Use it to ask about many far points (spawn candidates across a planet) without making a
        /// reservation for each; call <see cref="LocalToSimulation(Double3)"/> for the one you then use. A frame of one
        /// cluster that cannot have more (a client) answers every point.
        /// </summary>
        /// <param name="frameLocal">A point in the frame's own coordinates.</param>
        /// <param name="position">Where the point is in simulation space, when the result is true.</param>
        public bool TryLocalToSimulation(Double3 frameLocal, out Vector3 position)
        {
            bool owned = TryOffsetForLocal(frameLocal, out var offset);
            position = (frameLocal + offset).ToVector3();
            return owned;
        }

        /// <summary>
        /// A simulation-space position inside this frame as a frame-local (container-local) one. Inside a worker's
        /// callback for an entity, read in the space of that entity's cluster; outside one, in the space of the cluster
        /// whose claim holds the position (<see cref="ClusterAtSimulation"/>).
        /// </summary>
        public Vector3 SimulationToLocal(Vector3 position) => position - OffsetForSimulation(position, true).ToVector3();

        /// <summary>
        /// <see cref="SimulationToLocal(Vector3)"/> in double: a simulation-space position inside this frame as an exact
        /// frame-local one, wherever in the frame it is.
        /// </summary>
        public Double3 SimulationToLocalPrecise(Vector3 position) => Double3.From(position) - OffsetForSimulation(position, true);

        /// <summary><see cref="SimulationToLocalPrecise"/> for Nebula's own look-ups: never warns.</summary>
        internal Double3 SimulationToLocalQuiet(Vector3 position) => Double3.From(position) - OffsetForSimulation(position, false);

        /// <summary><see cref="SimulationToLocal"/> for Nebula's own look-ups: never warns.</summary>
        internal Vector3 SimulationToLocalQuietFloat(Vector3 position) => position - OffsetForSimulation(position, false).ToVector3();

        /// <summary>
        /// The cluster a simulation-space position of this frame belongs to. On a worker, each cluster of a frame takes
        /// its own region of simulation space (its claim, <c>docs/frame-clusters.md</c> D12), so a position names one
        /// cluster: the one whose claim holds it, or for a position in no claim, the nearest claim's (a development build
        /// warns once per call site). Inside a callback for an entity, the position is in that entity's cluster's space,
        /// and the answer is that cluster. With one cluster, it.
        /// </summary>
        /// <param name="position">A position in simulation space, such as a <c>transform.position</c> of something in the frame.</param>
        public FrameCluster ClusterAtSimulation(Vector3 position) => ClusterForSimulation(position, true, true);

        /// <summary>
        /// The physics scene that simulates <paramref name="position"/> (<see cref="ClusterAtSimulation"/>): where a ray
        /// cast or overlap test from that position belongs. In a frame whose clusters share a scene
        /// (<see cref="ClusterScenes"/>), that one scene for any position.
        /// </summary>
        /// <param name="position">A position in simulation space, such as a <c>transform.position</c> of something in the frame.</param>
        public PhysicsScene PhysicsSceneAt(Vector3 position) => SharesScene ? _clusters[0].PhysicsScene : ClusterForSimulation(position, true, true).PhysicsScene;

        /// <summary>
        /// How far, in metres, a query from <paramref name="origin"/> along <paramref name="direction"/> may reach and stay
        /// in the region of simulation space its cluster claims (<c>docs/frame-clusters.md</c> D12, D20): pass the smaller
        /// of this and the query's own length as its maximum distance, and it can never touch another cluster's colliders,
        /// even in a frame whose clusters share one scene (<see cref="ClusterScenes"/>). The cluster is the current one
        /// inside a callback for an entity, else the one whose claim holds <paramref name="origin"/>, else the nearest. From a
        /// point a little outside its claim (a fast mover before the next pass grows it), the region is the claim widened by
        /// half of <see cref="ClusterReach"/>, which still meets no other cluster's cells. A frame with one cluster has no
        /// claims: <see cref="float.PositiveInfinity"/>. Allocates nothing.
        /// </summary>
        /// <param name="origin">Where the query starts, in simulation space (a <c>transform.position</c> of something in the frame).</param>
        /// <param name="direction">Its direction, any length but zero.</param>
        /// <returns>The distance to the edge of the region, or 0 from a point far outside every claim.</returns>
        public float ClaimExit(Vector3 origin, Vector3 direction) => PhysicsFrames.ClaimExit(this, origin, direction);

        /// <summary>
        /// A ray cast in <see cref="PhysicsSceneAt"/> of <paramref name="origin"/>, bounded by <paramref name="maxDistance"/>
        /// and by <see cref="ClaimExit"/>: it sees only the cluster it starts in.
        /// </summary>
        /// <param name="origin">Where the ray starts, in simulation space.</param>
        /// <param name="direction">Its direction.</param>
        /// <param name="hit">The first hit, if any.</param>
        /// <param name="maxDistance">The ray's own length.</param>
        /// <param name="layerMask">The layers it hits.</param>
        /// <param name="triggers">Whether it hits triggers.</param>
        /// <returns>Whether it hit something.</returns>
        public bool Raycast(Vector3 origin, Vector3 direction, out RaycastHit hit, float maxDistance, int layerMask = Physics.DefaultRaycastLayers,
            QueryTriggerInteraction triggers = QueryTriggerInteraction.UseGlobal) =>
            PhysicsSceneAt(origin).Raycast(origin, direction, out hit, Mathf.Min(maxDistance, ClaimExit(origin, direction)), layerMask, triggers);

        /// <summary>
        /// A sphere cast in <see cref="PhysicsSceneAt"/> of <paramref name="origin"/>, bounded by
        /// <paramref name="maxDistance"/> and by <see cref="ClaimExit"/> less the radius: it sees only the cluster it starts in.
        /// </summary>
        /// <param name="origin">The centre of the sphere at the start, in simulation space.</param>
        /// <param name="radius">The sphere's radius.</param>
        /// <param name="direction">Its direction.</param>
        /// <param name="hit">The first hit, if any.</param>
        /// <param name="maxDistance">The cast's own length.</param>
        /// <param name="layerMask">The layers it hits.</param>
        /// <param name="triggers">Whether it hits triggers.</param>
        /// <returns>Whether it hit something.</returns>
        public bool SphereCast(Vector3 origin, float radius, Vector3 direction, out RaycastHit hit, float maxDistance, int layerMask = Physics.DefaultRaycastLayers,
            QueryTriggerInteraction triggers = QueryTriggerInteraction.UseGlobal) =>
            PhysicsSceneAt(origin).SphereCast(origin, radius, direction, out hit, Mathf.Max(0f, Mathf.Min(maxDistance, ClaimExit(origin, direction) - radius)), layerMask, triggers);

        /// <summary>The cluster a simulation-space position converts through: the current one, else the one whose claim holds it.</summary>
        /// <param name="position">A simulation-space position of this frame.</param>
        /// <param name="warn">Warn (once per game call site) when the position is in no claim: only for the public members.</param>
        /// <param name="arrive">A position in a light reservation's claim makes its cluster (something is about to be there).</param>
        internal FrameCluster ClusterForSimulation(Vector3 position, bool warn = false, bool arrive = false)
        {
            if (_clusters.Count == 1 && Reservations.Count == 0) return _clusters[0];
            var current = PhysicsFrames.CurrentFor(this);
            if (current != null) return current;
            if (ClaimUnit <= 0.0) return Primary;
            return PhysicsFrames.ClaimHolding(this, position, warn, arrive);
        }

        /// <summary>The offset a simulation-space position converts through (<see cref="ClusterForSimulation"/>), a light reservation's included.</summary>
        internal Double3 OffsetForSimulation(Vector3 position, bool warn)
        {
            if (_clusters.Count == 1 && Reservations.Count == 0) return OffsetOf(_clusters[0]);
            if (PhysicsFrames.CurrentFor(this) == null && ClaimUnit > 0.0 && PhysicsFrames.ReservationHolding(this, position, out var r))
                return PhysicsFrames.OffsetOf(r);
            return OffsetOf(ClusterForSimulation(position, warn));
        }

        /// <summary>
        /// The offset a frame-local position converts through: the current cluster's, else that of the cluster near it, of
        /// a place reserved for it, of a new light reservation (<paramref name="reserve"/>), or the primary's.
        /// </summary>
        internal Double3 OffsetForLocal(Double3 local, bool reserve)
        {
            if (TryOffsetForLocal(local, out var offset)) return offset;
            if (!reserve) return offset;
            return PhysicsFrames.OffsetForPlace(this, local);
        }

        /// <summary><see cref="OffsetForLocal"/> without reserving: false (and the primary's offset) when nothing owns the point.</summary>
        internal bool TryOffsetForLocal(Double3 local, out Double3 offset)
        {
            if (_clusters.Count == 1 && !PhysicsFrames.ClaimsFor(this)) { offset = OffsetOf(_clusters[0]); return true; }
            var current = PhysicsFrames.CurrentFor(this);
            if (current != null) { offset = OffsetOf(current); return true; }
            if (!PhysicsFrames.ClaimsFor(this) || !PhysicsFrames.InSimulationPose(Owner)) { offset = OffsetOf(Cluster); return true; }
            var near = PhysicsFrames.ClusterWithin(this, local);
            if (near != null) { offset = OffsetOf(near); return true; }
            if (PhysicsFrames.ReservedFor(this, local, out var r)) { offset = PhysicsFrames.OffsetOf(r); return true; }
            if (_clusters.Count == 1 && (_clusters[0].Root == null || _clusters[0].Root.childCount == 0)) { offset = OffsetOf(_clusters[0]); return true; }
            offset = OffsetOf(Cluster);
            return false;
        }


        /// <summary><see cref="LocalToSimulation(Vector3)"/> without reserving a place: a point near no cluster is read through the primary one.</summary>
        internal Vector3 LocalToSimulationNear(Vector3 local) => local + OffsetForLocal(Double3.From(local), false).ToVector3();

        /// <summary>
        /// Where frame-local zero sits in simulation space: minus the origin (the root at the identity, its members
        /// carrying the origin), on a worker and on a client while it predicts; zero in render space.
        /// </summary>
        internal Vector3 RootOffset => RootOffsetPrecise.ToVector3();

        /// <summary><see cref="RootOffset"/> in double.</summary>
        internal Double3 RootOffsetPrecise => OffsetOf(Cluster);

        /// <summary><see cref="RootOffsetPrecise"/> for one cluster's simulation space.</summary>
        internal Double3 OffsetOf(FrameCluster c) =>
            c.Root != null && PhysicsFrames.InSimulationPose(Owner) ? Double3.From(c.Root.position) - c.MemberOrigin : Double3.Zero;

        /// <summary>
        /// Where <paramref name="t"/> stands in this frame's own (frame-local, container-local) coordinates, in double.
        /// Composed from the local poses between it and the frame's root when it hangs under the root, as everything the
        /// frame holds does, so it is exact at any distance from the frame's centre and the same on a worker and on a
        /// client, at either pose of the root. Something not under the root is read through the frame's simulation
        /// pose, or its drawn pose on a client that is drawing the frame.
        /// </summary>
        public Double3 LocalOf(Transform t)
        {
            if (t == null) return Double3.Zero;
            var c = ClusterUnder(t);
            if (c != null) return c.MemberOrigin + PhysicsFrames.PointIn(t, Vector3.zero, c.Root);
            if (Owner != null && PhysicsFrames.InSimulationPose(Owner)) return SimulationToLocalQuiet(t.position);
            return RenderToLocalPrecise(Double3.From(t.position));
        }

        /// <summary>
        /// <paramref name="local"/>, a point in the local coordinates of <paramref name="t"/> (which hangs under the root,
        /// or is the root), in frame-local coordinates, composed in double from the local poses in between, plus the
        /// frame-local point the root's children are measured from (the floating origin).
        /// </summary>
        internal Double3 PointOf(Transform t, Vector3 local)
        {
            var c = ClusterUnder(t) ?? Cluster;
            return c.MemberOrigin + PhysicsFrames.PointIn(t, local, c.Root);
        }

        /// <summary>
        /// Where <paramref name="t"/>, a container hanging under the root, was placed in the frame: the exact point it was
        /// attached at (<see cref="Attach(Transform, Double3, Quaternion)"/>) while it still stands there, else
        /// <see cref="LocalOf(Transform)"/>. What its placement is written back from (a lease row re-created).
        /// </summary>
        internal Double3 PlacedPosition(Transform t)
        {
            var c = t != null ? ClusterOfRoot(t.parent) : null;
            return c != null ? c.PlacedPosition(t) : LocalOf(t);
        }

        /// <summary>The inverse of <see cref="PointOf"/>: a frame-local point in the local coordinates of <paramref name="t"/>, which hangs under the root.</summary>
        internal Vector3 PointFrom(Double3 frameLocal, Transform t)
        {
            var c = ClusterUnder(t) ?? Cluster;
            return PhysicsFrames.PointFrom(frameLocal - c.MemberOrigin, t, c.Root);
        }

        /// <summary>The cluster whose root <paramref name="t"/>'s parent is (a member's own cluster), else the current one.</summary>
        internal FrameCluster ClusterOfMember(Transform t) => (t != null ? ClusterOfRoot(t.parent) : null) ?? Cluster;

        /// <summary>A frame-local position as the <c>localPosition</c> of something standing there directly under the root.</summary>
        internal Vector3 ToMember(Vector3 frameLocal) => ToMember(Cluster, frameLocal);

        /// <summary><see cref="ToMember(Vector3)"/> for a member of <paramref name="cluster"/>.</summary>
        internal static Vector3 ToMember(FrameCluster cluster, Vector3 frameLocal)
        {
            var origin = cluster.MemberOrigin;
            return origin == Double3.Zero ? frameLocal : (Double3.From(frameLocal) - origin).ToVector3();
        }

        /// <summary><see cref="ToMember(Vector3)"/> from double.</summary>
        internal Vector3 ToMember(Double3 frameLocal) => Cluster.ToMember(frameLocal);

        /// <summary>The <c>localPosition</c> of something directly under the root as a frame-local position (narrowed).</summary>
        internal Vector3 FromMember(Vector3 memberLocal) => FromMember(Cluster, memberLocal);

        /// <summary><see cref="FromMember(Vector3)"/> for a member of <paramref name="cluster"/>.</summary>
        internal static Vector3 FromMember(FrameCluster cluster, Vector3 memberLocal)
        {
            var origin = cluster.MemberOrigin;
            return origin == Double3.Zero ? memberLocal : (origin + memberLocal).ToVector3();
        }

        /// <summary>
        /// Put <paramref name="t"/> in this frame at the frame-local point <paramref name="frameLocal"/>, turned by
        /// <paramref name="localRotation"/> in the frame's axes: it is parented under the frame's root (and moved into the
        /// frame's scene first when it is in another), as a member of the cluster that holds that place, and moves with it. This is
        /// what a game uses to put content into a frame, instead of parenting under <see cref="Root"/> and writing a
        /// frame-local <c>localPosition</c>, which is right only while the frame's origin is zero (a ship's frame): on a
        /// worker the root's direct children carry the floating origin (<c>docs/frame-clusters.md</c> D1). The point is
        /// kept exactly, so an origin shift puts <paramref name="t"/> back at it and <see cref="LocalOf(Transform)"/>
        /// reads it back exactly, as long as nothing else has moved <paramref name="t"/> since.
        /// </summary>
        /// <param name="t">What to put in the frame. Its children come with it.</param>
        /// <param name="frameLocal">Where, in the frame's own coordinates.</param>
        /// <param name="localRotation">Its rotation in the frame's axes.</param>
        public void Attach(Transform t, Double3 frameLocal, Quaternion localRotation)
        {
            if (t == null) throw new ArgumentNullException(nameof(t));
            if (Cluster.Root == null) throw new InvalidOperationException($"{this} has no root on this process");
            // The cluster that owns the point's cell, else one beside it, else a new one (docs/frame-clusters.md §3). A
            // member of another cluster of this frame moves there as a cluster change (bodies keep their motion).
            var cluster = PhysicsFrames.ClusterForMember(this, frameLocal, t);
            var root = cluster.Root;
            var from = ClusterOfRoot(t.parent);
            if (from != null && from != cluster) PhysicsFrames.MoveToCluster(this, t, cluster);
            if (t.parent != root)
            {
                var scene = root.gameObject.scene;
                if (scene.IsValid() && t.gameObject.scene != scene)
                {
                    t.SetParent(null, false);
                    SceneManager.MoveGameObjectToScene(t.gameObject, scene);
                }
                t.SetParent(root, false);
            }
            var written = cluster.ToMember(frameLocal);
            t.SetLocalPositionAndRotation(written, localRotation);
            cluster.Anchors[t] = new FrameCluster.Anchor { FrameLocal = frameLocal, Written = written };
            cluster.InfosDirty = true;
            PhysicsFrames.NoteCells(this, cluster, t, frameLocal);
        }

        /// <summary><see cref="Attach(Transform, Double3, Quaternion)"/> with the frame's own axes.</summary>
        public void Attach(Transform t, Double3 frameLocal) => Attach(t, frameLocal, Quaternion.identity);

        /// <summary>Whether <paramref name="t"/> stands in the frame exactly where <see cref="Attach(Transform, Double3, Quaternion)"/> put it at <paramref name="frameLocal"/>.</summary>
        internal bool IsAttachedAt(Transform t, Double3 frameLocal)
        {
            var c = t != null ? ClusterOfRoot(t.parent) : null;
            return c != null && c.Anchors.TryGetValue(t, out var a) && a.Written.Equals(t.localPosition) && a.FrameLocal == frameLocal;
        }

        internal PhysicsFrameState _state;
        private Vector3 _lastVelocity;
        private int _samples;
        /// <summary>
        /// The carrier's position at the last sample in double, which the rates are taken from: frame-local in the space
        /// around the frame on a worker, composed from the local poses up to the scene in the scope's own space, and the
        /// drawn position on a client inside another frame. A float world position millions of metres out is a quarter
        /// of a metre apart or more, so a carrier at 25 m/s read 15 or 30 m/s a tick from it (NEB-496).
        /// </summary>
        private Double3 _precise;
        /// <summary><see cref="_precise"/> is frame-local, so an origin shift of the space around the frame does not move it.</summary>
        private bool _preciseInFrame;
        /// <summary>The space the motion samples were taken in: the carrier's own <see cref="Container.Space"/> then (NEB-496).</summary>
        private Container _sampleSpace;
        internal readonly List<KeyValuePair<Collider, Collider>> Clones = new List<KeyValuePair<Collider, Collider>>();
        /// <summary>
        /// The copies whose source has moved since the frame was built, each with the kinematic body that now moves it
        /// (<c>docs/frame-bodies.md</c> D3). A copy that never moves is not in here and stays a static collider.
        /// </summary>
        internal readonly Dictionary<Collider, MovingClone> MovingClones = new Dictionary<Collider, MovingClone>();

        /// <summary>A copy that moves as a kinematic body, and the frame-local pose it was last sent to.</summary>
        internal struct MovingClone
        {
            public Rigidbody Body;
            public Vector3 Position;
            public Quaternion Rotation;
        }
        /// <summary>
        /// Every transform between a copy's source and the owner, each once and parents first (copies share their parents), with the
        /// local pose last read and the pose relative to the owner composed from it. The sync reads each link's local pose once a
        /// tick and composes again only below a link that changed, so a copy is re-posed only when its pose relative to the owner did.
        /// </summary>
        internal readonly List<ContentLink> Links = new List<ContentLink>();
        /// <summary>Per copy, in the order of <see cref="Clones"/>: its source's link, its source's GameObject and whether the copy is enabled.</summary>
        internal readonly List<CloneState> CloneStates = new List<CloneState>();

        internal struct ContentLink
        {
            public Transform Transform;
            public Transform Parent;
            /// <summary>The parent's index in <see cref="Links"/>, or -1 when the parent is the owner.</summary>
            public int Up;
            public Vector3 Position;
            public Quaternion Rotation;
            public Vector3 Scale;
            /// <summary>This transform's pose relative to the owner.</summary>
            public Matrix4x4 Relative;
            /// <summary>It, or a link above it, changed in this sync.</summary>
            public bool Changed;
        }

        internal struct CloneState
        {
            /// <summary>The source's index in <see cref="Links"/>, or -1 for a collider on the owner itself.</summary>
            public int Link;
            public GameObject Source;
            public bool Enabled;
        }
        internal GameObject Content;
        /// <summary>The first cluster's scene is the frame's own (it goes back to the pool when the frame is released).</summary>
        internal bool OwnsScene { get => _clusters[0].OwnsScene; set => _clusters[0].OwnsScene = value; }

        // ---- render pose and the client's origin (D11, D29)

        /// <summary>
        /// The transform <see cref="Root"/> hangs under: the frame's own top level. The root stays at the identity under
        /// it. On a worker, and on a client while the frame simulates, the pivot stays at the identity pose too, so the
        /// members' simulation poses are exact. On a client drawing the frame it carries the frame's drawn pose about its
        /// origin: the carrier's pose times the frame-local origin, composed in double (<c>docs/frame-clusters.md</c> D29).
        /// </summary>
        internal Transform Pivot;

        /// <summary>
        /// Whether a client may move this frame's origin (<see cref="Origin"/>) to follow its render anchor and what it
        /// predicts (<c>docs/frame-clusters.md</c> D29). On by default; with it off the client's origin stays at the frame's
        /// own (zero), and what stands far from it is drawn and predicted with a float's spacing at that distance (a
        /// centimetre 200 km out). A frame whose content stays near its own origin (a ship's) never moves it either way.
        /// </summary>
        public bool UseRenderOrigin { get; set; } = true;

        /// <summary>
        /// The frame-local point the frame is drawn about on a rendering client: its origin (<see cref="Origin"/>),
        /// narrowed, which a client keeps near its render anchor by the worker's rule
        /// (<see cref="PhysicsFrames.OriginShiftThreshold"/>, <see cref="PhysicsFrames.OriginShiftStep"/>,
        /// <c>docs/frame-clusters.md</c> D29). Always zero on a worker.
        /// </summary>
        public Vector3 RenderOrigin => PhysicsFrames.RendersFrames ? Cluster.Origin.ToVector3() : Vector3.zero;

        /// <summary>
        /// Where the frame is drawn: its carrier's position as <see cref="PhysicsFrames.PoseForRender()"/> last posed it
        /// (on a worker, and before the first pose, the carrier's current one). Read this rather than
        /// <c>Root.position</c>, which on a client is composed in float through the turned origin (D29).
        /// </summary>
        public Vector3 RenderPosition => _posed ? _renderPosition : Owner != null ? Owner.transform.position : Vector3.zero;

        /// <summary>The frame's orientation as drawn (see <see cref="RenderPosition"/>).</summary>
        public Quaternion RenderRotation => _posed ? _renderRotation : Owner != null ? Owner.transform.rotation : Quaternion.identity;

        /// <summary>The frame's scale as drawn (see <see cref="RenderPosition"/>): the carrier's lossy scale, normally one.</summary>
        public Vector3 RenderScale => _posed ? _renderScale : Owner != null ? Owner.transform.lossyScale : Vector3.one;

        internal Vector3 _renderPosition;
        /// <summary>The render position in double: a frame drawn inside another is composed through it without rounding.</summary>
        internal Double3 _renderPositionPrecise;
        /// <summary>Where the pivot is drawn, in double (the scene render origin places it from this, D25).</summary>
        internal Double3 _pivotScene;
        internal Quaternion _renderRotation = Quaternion.identity;
        internal Vector3 _renderScale = Vector3.one;
        internal bool _posed;

        // Where the frame stands in its scope's own space, worked out by the client's pose (D31): the scene is posed from it.
        internal Double3 _scopePosition;
        internal Quaternion _scopeRotation = Quaternion.identity;
        /// <summary>Where the pivot stands in the scope's own space, in double: the held frame's is the scene's origin there.</summary>
        internal Double3 _scopePivot;
        internal bool _scoped;

        /// <summary>A frame-local point in the scope's own space, through the frame's pose there (D31).</summary>
        internal Double3 LocalToScopePrecise(Double3 local)
        {
            var s = _renderScale;
            return _scopePosition + PhysicsFrames.Rotate(_scopeRotation, new Double3(local.X * s.x, local.Y * s.y, local.Z * s.z));
        }

        /// <summary>A point of the scope's own space in frame-local coordinates (<see cref="LocalToScopePrecise"/>'s inverse).</summary>
        internal Double3 ScopeToLocalPrecise(Double3 scope)
        {
            var r = _scopeRotation;
            var local = PhysicsFrames.Rotate(new Quaternion(-r.x, -r.y, -r.z, r.w), scope - _scopePosition);
            var s = _renderScale;
            return new Double3(s.x != 0f ? local.X / s.x : 0.0, s.y != 0f ? local.Y / s.y : 0.0, s.z != 0f ? local.Z / s.z : 0.0);
        }

        /// <summary>
        /// A frame-local point where it is drawn: <see cref="RenderPosition"/> + <see cref="RenderRotation"/> ×
        /// (<see cref="RenderScale"/> ∘ <paramref name="local"/>), composed in double, so a point 200 km from the frame's
        /// origin but near the camera comes out within a fraction of a millimetre.
        /// </summary>
        public Vector3 LocalToRender(Vector3 local) => LocalToRenderPrecise(Double3.From(local)).ToVector3();

        /// <summary><see cref="LocalToRender(Vector3)"/> from and to double.</summary>
        public Double3 LocalToRenderPrecise(Double3 local)
        {
            var s = RenderScale;
            var turned = PhysicsFrames.Rotate(RenderRotation, new Double3(local.X * s.x, local.Y * s.y, local.Z * s.z));
            return (_posed ? _renderPositionPrecise : Double3.From(RenderPosition)) + turned;
        }

        /// <summary>A point of the drawn scene in frame-local coordinates, in double (<see cref="LocalToRender(Vector3)"/>'s inverse).</summary>
        public Double3 RenderToLocalPrecise(Double3 scene)
        {
            var r = RenderRotation;
            var local = PhysicsFrames.Rotate(new Quaternion(-r.x, -r.y, -r.z, r.w), scene - (_posed ? _renderPositionPrecise : Double3.From(RenderPosition)));
            var s = RenderScale;
            return new Double3(s.x != 0f ? local.X / s.x : 0.0, s.y != 0f ? local.Y / s.y : 0.0, s.z != 0f ? local.Z / s.z : 0.0);
        }

        /// <summary><see cref="RenderToLocalPrecise"/> for a float scene point.</summary>
        public Vector3 RenderToLocal(Vector3 scene) => RenderToLocalPrecise(Double3.From(scene)).ToVector3();

        /// <summary>A frame-local rotation as drawn.</summary>
        public Quaternion LocalToRender(Quaternion local) => RenderRotation * local;

        /// <summary>A drawn rotation in frame-local terms.</summary>
        public Quaternion RenderToLocal(Quaternion scene) => Quaternion.Inverse(RenderRotation) * scene;

        /// <summary>A frame-local point in the space around the frame, from the owner's current transform.</summary>
        public Vector3 ToParent(Vector3 local) => Owner.transform.TransformPoint(local);
        /// <summary>A point of the space around the frame in frame-local coordinates.</summary>
        public Vector3 FromParent(Vector3 parent) => Owner.transform.InverseTransformPoint(parent);
        public Quaternion ToParent(Quaternion local) => Owner.transform.rotation * local;
        public Quaternion FromParent(Quaternion parent) => Quaternion.Inverse(Owner.transform.rotation) * parent;

        internal void Sample(uint tick, float dt)
        {
            var t = Owner.transform;
            // A carrier that changed space since the last sample (into or out of another frame) was converted with it by
            // Reframe; one placed there without a conversion starts its rates again rather than reading the jump between
            // the two spaces as one tick's motion.
            var space = Owner.Space;
            if (_samples > 0 && space != _sampleSpace) ResetMotion();
            _sampleSpace = space;
            Vector3 position;
            Quaternion rotation;
            Double3 precise;
            bool inFrame;
            if (space == null && PhysicsFrames.RendersFrames)
            {
                // A client may pose the scope's space about a held frame (D31): the carrier's motion is sampled in the scope's
                // own space, which is fixed to the stars, not in the scene, which turns with the held frame.
                ClientScene.ScopePoseOf(t, out precise, out rotation);
                position = precise.ToVector3();
                inFrame = false;
            }
            else
            {
                position = t.position;
                rotation = t.rotation;
                precise = PrecisePosition(space, out inFrame);
            }
            // The same pose sampled again in the same tick (two workers sharing one registry in a test, or a client
            // rendering twice within a tick while the carrier stands still) adds nothing; reading it as a sample would
            // report the frame at rest for a tick.
            if (_samples > 0 && tick == _state.Tick && position.Equals(_state.Position) && rotation.Equals(_state.Rotation)) return;
            if (_samples > 0 && dt > 0f)
            {
                var moved = precise - _precise;
                var velocity = new Vector3((float)(moved.X / dt), (float)(moved.Y / dt), (float)(moved.Z / dt));
                _state.Acceleration = _samples > 1 ? (velocity - _lastVelocity) / dt : Vector3.zero;
                _state.Velocity = velocity;
                _state.AngularVelocity = AngularVelocity(rotation, dt);
                _lastVelocity = velocity;
                _state.HasRates = true;
            }
            PushRotation(rotation, _samples > 0 && dt > 0f ? dt : 0f);
            _precise = precise;
            _preciseInFrame = inFrame;
            _state.Position = position;
            _state.Rotation = rotation;
            _state.Tick = tick;
            _samples++;
        }

        /// <summary>
        /// The carrier was moved by <paramref name="delta"/> in scene space by an origin shift, not by its own motion: the
        /// last sampled position moves with it, so the next sample reads the carrier's true velocity rather than the
        /// shift divided by one tick. Rotation is untouched by a shift, so the angular samples stand.
        /// </summary>
        internal void Rebase(Vector3 delta)
        {
            if (_samples == 0 || delta == Vector3.zero) return;
            _state.Position += delta;
            if (!_preciseInFrame) _precise += delta;
        }

        /// <summary>Where the carrier is now, as <see cref="_precise"/> holds it.</summary>
        private Double3 PrecisePosition(Container space, out bool inFrame)
        {
            var t = Owner.transform;
            inFrame = space != null && !PhysicsFrames.RendersFrames;
            if (space == null || inFrame)
            {
                PhysicsFrames.PoseInSpace(t, space, out var position, out _, out _);
                return position;
            }
            return Double3.From(t.position);
        }

        /// <summary>
        /// The carrier moved from space <paramref name="from"/> into space <paramref name="to"/> (it crossed into or out of
        /// another physics frame, NEB-496), converted through the frames' poses now: the motion sampled so far is converted
        /// with it, as its pose and velocity are, so the next sample reads the carrier's motion in its new space and not the
        /// distance between the two spaces divided by one tick. On a worker the sample was taken this tick, after everything
        /// moved, so the conversion is exact. The rotation history starts again from the converted rotation: its older
        /// samples were taken against a space that turned since.
        /// </summary>
        internal void Reframe(Container from, Container to)
        {
            _sampleSpace = to;
            if (_samples == 0 || from == to) return;
            var position = _state.Position;
            _state.Position = PhysicsFrames.Convert(position, from, to);
            _precise = PhysicsFrames.ConvertLocal(_precise, from, to);
            _preciseInFrame = to != null;
            _state.Rotation = PhysicsFrames.Convert(_state.Rotation, from, to);
            if (_state.HasRates)
            {
                _state.Velocity = PhysicsFrames.ConvertVelocity(_state.Velocity, position, from, to);
                _state.AngularVelocity = PhysicsFrames.ConvertAngularVelocity(_state.AngularVelocity, from, to);
                _state.Acceleration = PhysicsFrames.Convert(Quaternion.identity, from, to) * _state.Acceleration;
            }
            _lastVelocity = PhysicsFrames.ConvertVelocity(_lastVelocity, position, from, to);
            _rotationCount = 0;
            PushRotation(_state.Rotation, 0f);
        }

        /// <summary>
        /// The carrier was committed into another scope by a translation (NEB-497) and moved <paramref name="delta"/> in
        /// simulation space without moving at all: like an origin shift (<see cref="Rebase"/>), the last sample follows it
        /// when it was taken in the scope's own space, so the next sample reads the carrier's own motion and not the jump.
        /// A frame in another frame that came along was not moved in that frame's coordinates and needs nothing.
        /// </summary>
        internal void CarryAcrossScopes(Vector3 delta)
        {
            if (_sampleSpace == null && Owner.Space == null) Rebase(delta);
        }

        internal void ResetMotion()
        {
            _samples = 0;
            _rotationCount = 0;
            _state = new PhysicsFrameState { Position = Owner.transform.position, Rotation = Owner.transform.rotation };
            _precise = PrecisePosition(Owner.Space, out _preciseInFrame);
        }

        // ---- angular velocity (D14, NEB-390)
        //
        // A rotation is stored in floats, a few 1e-8 apart per component. A planet turning once in a few hours turns by
        // about 2e-6 rad in a 60 Hz tick: a one-tick difference taken through Quaternion.ToAngleAxis read exactly zero
        // (its w rounds to 1), and even taken in double it carries a few per cent of rounding. So the rate is taken
        // over as many recent samples as it takes to turn by RateAngle, up to RotationHistory of them, as long as that
        // longer baseline agrees with the newest tick's own reading (a frame that just stopped or changed its spin
        // reads its newest tick, not an average over the last second). Everything is computed in double.

        /// <summary>How many past rotations a frame keeps for its angular velocity: about four seconds at 60 Hz.</summary>
        internal const int RotationHistory = 256;
        /// <summary>The angle (radians) a baseline must turn through before it is long enough: rounding stays below 0.1% of it.</summary>
        internal const double RateAngle = 1e-3;
        /// <summary>
        /// How far (radians per sample) a longer baseline may read from the newest tick's own reading and still be used:
        /// above the rounding of one tick's difference, and small enough that a frame that stopped turning reads less
        /// than 1e-4 rad/s at 60 Hz.
        /// </summary>
        internal const double RateAgreement = 2e-6;

        private readonly Quaternion[] _rotations = new Quaternion[RotationHistory];
        private readonly double[] _rotationTimes = new double[RotationHistory];
        private int _rotationHead, _rotationCount;
        private double _rotationClock;

        private void PushRotation(Quaternion rotation, float dt)
        {
            _rotationClock = _rotationCount == 0 ? 0.0 : _rotationClock + dt;
            _rotationHead = (_rotationHead + 1) % RotationHistory;
            _rotations[_rotationHead] = rotation;
            _rotationTimes[_rotationHead] = _rotationClock;
            if (_rotationCount < RotationHistory) _rotationCount++;
        }

        /// <summary>The angular velocity from the stored rotations to <paramref name="rotation"/>, taken <paramref name="dt"/> after the newest of them.</summary>
        private Vector3 AngularVelocity(Quaternion rotation, float dt)
        {
            if (_rotationCount == 0) return Vector3.zero;
            double now = _rotationClock + dt;
            // The newest tick's own reading.
            var newest = Rate(_rotations[_rotationHead], rotation, dt, out double angle);
            var best = newest;
            if (angle >= RateAngle) return ToVector(best);
            // Longer baselines, doubling, while they agree with it, until one has turned far enough.
            for (int back = 1; back < _rotationCount; back = back * 2 + 1)
            {
                int i = (_rotationHead - back + RotationHistory) % RotationHistory;
                double span = now - _rotationTimes[i];
                if (span <= 0.0) break;
                var longer = Rate(_rotations[i], rotation, span, out angle);
                if (Distance(longer, newest) * dt > RateAgreement) break;
                best = longer;
                if (angle >= RateAngle) break;
            }
            return ToVector(best);
        }

        /// <summary>The steady angular velocity (rad/s, x/y/z) that turns <paramref name="from"/> into <paramref name="to"/> in <paramref name="seconds"/>.</summary>
        internal static (double x, double y, double z) Rate(Quaternion from, Quaternion to, double seconds, out double angle)
        {
            // to * inverse(from), in double. from is a unit quaternion, so its inverse is its conjugate.
            double ax = to.x, ay = to.y, az = to.z, aw = to.w;
            double bx = -from.x, by = -from.y, bz = -from.z, bw = from.w;
            double w = aw * bw - ax * bx - ay * by - az * bz;
            double x = aw * bx + ax * bw + ay * bz - az * by;
            double y = aw * by - ax * bz + ay * bw + az * bx;
            double z = aw * bz + ax * by - ay * bx + az * bw;
            if (w < 0.0) { w = -w; x = -x; y = -y; z = -z; } // the short way round
            double s = Math.Sqrt(x * x + y * y + z * z);
            angle = 2.0 * Math.Atan2(s, w);
            if (s <= 0.0 || seconds <= 0.0) { angle = 0.0; return (0.0, 0.0, 0.0); }
            double k = angle / (s * seconds);
            return (x * k, y * k, z * k);
        }

        private static double Distance((double x, double y, double z) a, (double x, double y, double z) b)
        {
            double dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static Vector3 ToVector((double x, double y, double z) v) => new Vector3((float)v.x, (float)v.y, (float)v.z);

        public override string ToString() => $"frame({(Owner != null ? Owner.ContainerId : "-")})";
    }

    /// <summary>
    /// The physics frames this process holds, one per container with <see cref="Container.OwnPhysicsFrame"/>
    /// (<c>docs/container-tree.md</c> §3): scene lifetime and pooling, interior colliders, frame state, conversion
    /// between spaces, the crossing policy, and — on a client — composing the frames into one rendered world.
    /// </summary>
    public static partial class PhysicsFrames
    {
        private static readonly List<PhysicsFrame> Frames = new List<PhysicsFrame>();
        private static readonly Stack<Scene> Pool = new Stack<Scene>();
        private static readonly List<PhysicsFrame> PoseOrder = new List<PhysicsFrame>();
        private static readonly Dictionary<Collider, Collider> CloneSources = new Dictionary<Collider, Collider>();
        private static PhysicsFrame _simulating;
        /// <summary>The frame in <see cref="_simulating"/> stays at its simulation pose after its step (<see cref="EndSimulation(bool)"/>).</summary>
        private static bool _held;
        private static int _sceneCounter;

        /// <summary>
        /// Makes a local-physics scene outside play mode. EditMode tests install
        /// <c>EditorSceneManager.NewPreviewScene</c>, which has a physics scene of its own; nothing sets it at runtime.
        /// </summary>
        internal static Func<Scene> SceneFactory;
        /// <summary>Disposes of a scene <see cref="SceneFactory"/> made (tests: <c>EditorSceneManager.ClosePreviewScene</c>).</summary>
        internal static Action<Scene> SceneDisposer;

        /// <summary>How many emptied frame scenes are kept for reuse, so a carrier spawning and despawning does not create and unload a scene each time (D13).</summary>
        public static int PoolSize = 32;

        /// <summary>
        /// The <see cref="PhysicsFrame.ClusterScenes"/> a frame starts with (<c>docs/frame-clusters.md</c> D20):
        /// <see cref="ClusterScenes.Separate"/> unless changed. Set it before frames are created; a frame created earlier
        /// keeps what it had.
        /// </summary>
        public static ClusterScenes DefaultClusterScenes = ClusterScenes.Separate;

        /// <summary>Every frame this process holds.</summary>
        public static IReadOnlyList<PhysicsFrame> All => Frames;

        /// <summary>The game's say over crossings (D16). Null allows every crossing.</summary>
        public static IFrameCrossingPolicy CrossingPolicy { get; set; }

        /// <summary>A frame was created (its container registered here). The game may add content to <see cref="PhysicsFrame.Root"/>.</summary>
        public static event Action<PhysicsFrame> Created;
        /// <summary>A frame is about to be released (its container is leaving this process).</summary>
        public static event Action<PhysicsFrame> Releasing;

        /// <summary>
        /// This process renders frames: a client, whose frame roots are posed at each frame's world pose outside
        /// its prediction step (D11). A worker never does, and converts poses itself when an entity changes space.
        /// </summary>
        public static bool RendersFrames => NebulaRuntime.IsClient && !NebulaRuntime.IsServer;

        /// <summary>
        /// Forget everything without touching any object: a new play session is starting in an Editor that did not
        /// reload the domain (see <see cref="NebulaStatics"/>).
        /// </summary>
        internal static void ResetForNewSession()
        {
            Frames.Clear();
            Pool.Clear();
            PoseOrder.Clear();
            CloneSources.Clear();
            _simulating = null;
            _held = false;
            _followHeld = false;
            _releaseHooked = false;
            CrossingPolicy = null;
            RenderAnchor = null;
            ContentAnchor = null;
            _drawing = false;
            SceneRenderOrigin.ResetForNewSession();
            ClientScene.ResetForNewSession();
            _heldNow = null;
            _inPass = false;
            Created = null;
            Releasing = null;
            SceneFactory = null;
            SceneDisposer = null;
        }

        /// <summary>
        /// Play has ended in an Editor that keeps its domain: put back anything moved for drawing and forget the anchors,
        /// so nothing from the session reaches edit mode (EditMode tests, editor tools). Settings are kept.
        /// </summary>
        internal static void ResetAfterPlay()
        {
            EndDrawing();
            _simulating = null;
            _held = false;
            RenderAnchor = null;
            ContentAnchor = null;
            SceneRenderOrigin.ResetAfterPlay();
            ClientScene.ResetForNewSession();
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void HookPlayExit()
        {
            UnityEditor.EditorApplication.playModeStateChanged += change =>
            {
                if (change == UnityEditor.PlayModeStateChange.EnteredEditMode) ResetAfterPlay();
            };
        }
#endif

        // ------------------------------------------------------------------------------------ lifetime

        /// <summary>Give <paramref name="owner"/> its frame (idempotent). Called by the registry when a framed container registers.</summary>
        internal static PhysicsFrame Create(Container owner)
        {
            if (owner == null) return null;
            if (owner.Frame != null) return owner.Frame;
            var frame = new PhysicsFrame { Owner = owner };
            frame.Cluster.Scene = TakeScene(out bool ownsScene);
            frame.OwnsScene = ownsScene;
            // The pivot is the frame's top level and the root hangs under it at the identity: on a client the pivot
            // carries the drawn pose about the frame's origin (docs/frame-clusters.md D29).
            var pivot = new GameObject("Frame pivot: " + owner.ContainerId);
            if (frame.Cluster.Scene.IsValid()) SceneManager.MoveGameObjectToScene(pivot, frame.Cluster.Scene);
            else if (owner.gameObject.scene.IsValid() && pivot.scene != owner.gameObject.scene) SceneManager.MoveGameObjectToScene(pivot, owner.gameObject.scene);
            var root = new GameObject("Frame: " + owner.ContainerId);
            root.transform.SetParent(pivot.transform, false);
            frame.Pivot = pivot.transform;
            frame.Cluster.Root = root.transform;
            owner.Frame = frame;
            BuildContent(frame);
            frame.ResetMotion();
            Frames.Add(frame);
            if (RendersFrames) PoseForRender(frame);
            ContainerRegistry.FrameChanged(); // what is fixed under the owner is hashed in the root's coordinates from now on
            try { Created?.Invoke(frame); }
            catch (Exception e) { NebulaLog.Error($"PhysicsFrames.Created threw: {e}"); }
            return frame;
        }

        /// <summary>
        /// Release <paramref name="owner"/>'s frame. Whatever the registry did not move out first (it evacuates entities
        /// and detaches child containers before calling this) is destroyed with the root; the scene goes back to the pool.
        /// </summary>
        internal static void Release(Container owner)
        {
            // The owner may already be destroyed (a carrier torn down without a despawn): its managed half still
            // holds the frame, and the frame still has to go.
            var frame = !ReferenceEquals(owner, null) ? owner.Frame : null;
            if (frame == null) return;
            Release(frame);
        }

        private static void Release(PhysicsFrame frame)
        {
            EndDrawing();
            try { Releasing?.Invoke(frame); }
            catch (Exception e) { NebulaLog.Error($"PhysicsFrames.Releasing threw: {e}"); }
            if (_simulating == frame)
            {
                _simulating = null;
                _held = false;
            }
            Frames.Remove(frame);
            var owner = frame.Owner;
            if (!ReferenceEquals(owner, null)) owner.Frame = null;
            // Nothing networked may go down with a root: an entity still under it would be destroyed without a despawn.
            var clusters = frame.Clusters;
            for (int c = clusters.Count - 1; c >= 0; c--)
            {
                var cluster = clusters[c];
                if (cluster.Root != null)
                {
                    var home = owner != null ? owner.gameObject.scene : SceneManager.GetActiveScene();
                    var stranded = cluster.Root.GetComponentsInChildren<NetworkIdentity>(true);
                    foreach (var e in stranded)
                    {
                        if (e == null || e.transform.parent == null) continue;
                        e.transform.SetParent(null, true);
                        if (home.IsValid() && e.gameObject.scene != home) SceneManager.MoveGameObjectToScene(e.gameObject, home);
                    }
                    Destroy(cluster.Root.gameObject);
                }
                cluster.Anchors.Clear();
                cluster.Cells.Clear();
                if (c > 0)
                {
                    if (cluster.OwnsScene) ReturnScene(cluster.Scene);
                    cluster.Scene = default;
                    cluster.Released = true;
                    frame.RemoveCluster(cluster);
                }
            }
            if (Current != null && Current.Frame == frame) Current = null;
            if (frame.Pivot != null) Destroy(frame.Pivot.gameObject);
            foreach (var pair in frame.Clones) if (!ReferenceEquals(pair.Value, null)) CloneSources.Remove(pair.Value);
            frame.Clones.Clear();
            frame.Links.Clear();
            frame.CloneStates.Clear();
            frame.MovingClones.Clear();
            if (frame.OwnsScene) ReturnScene(frame.Cluster.Scene);
            frame.Cluster.Scene = default;
            ContainerRegistry.FrameChanged();
        }

        /// <summary>Release every frame whose owner was destroyed without being unregistered (a scene torn down around it).</summary>
        private static void PruneDestroyed()
        {
            for (int i = Frames.Count - 1; i >= 0; i--)
                if (Frames[i].Owner == null) Release(Frames[i]);
        }

        internal static Scene TakeScene(out bool owns)
        {
            owns = true;
            while (Pool.Count > 0)
            {
                var pooled = Pool.Pop();
                if (pooled.IsValid() && pooled.isLoaded) return pooled;
            }
            if (Application.isPlaying)
                return SceneManager.CreateScene("Nebula frame " + (++_sceneCounter), new CreateSceneParameters(LocalPhysicsMode.Physics3D));
            if (SceneFactory != null) return SceneFactory();
            // The Editor outside play mode cannot create a runtime scene: the frame lives in its owner's scene. Its
            // coordinates still behave (the root stays at the identity pose); only the physics is not isolated.
            owns = false;
            return default;
        }

        internal static void ReturnScene(Scene scene)
        {
            if (!scene.IsValid()) return;
            // An emptied scene is only worth keeping while it is really empty.
            if (Pool.Count < PoolSize && scene.rootCount == 0) { Pool.Push(scene); return; }
            if (!Application.isPlaying) { SceneDisposer?.Invoke(scene); return; }
            if (scene.isLoaded) SceneManager.UnloadSceneAsync(scene);
        }

        /// <summary>Unload every pooled scene (a world unloaded, a test tearing down).</summary>
        public static void DrainPool()
        {
            while (Pool.Count > 0)
            {
                var s = Pool.Pop();
                if (!s.IsValid()) continue;
                if (!Application.isPlaying) SceneDisposer?.Invoke(s);
                else if (s.isLoaded) SceneManager.UnloadSceneAsync(s);
            }
        }

        private static void Destroy(GameObject go)
        {
            if (go == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(go);
            else UnityEngine.Object.DestroyImmediate(go);
        }

        // ------------------------------------------------------------------------------------ content (D12)

        /// <summary>
        /// The interior geometry: the container's <see cref="Container.FrameContent"/> prefab, or a static copy of
        /// the owner's colliders (every enabled non-trigger collider under the owner that does not belong to another
        /// entity), so a ship's floor and walls are in its frame with nothing authored.
        /// </summary>
        private static void BuildContent(PhysicsFrame frame)
        {
            var owner = frame.Owner;
            if (owner.FrameContent != null)
            {
                if (owner.FrameContent.GetComponentInChildren<NetworkIdentity>(true) != null)
                {
                    NebulaLog.Error($"FrameContent of {owner.ContainerId} contains a NetworkIdentity; frame content must be static geometry. Cloning the owner's colliders instead.");
                }
                else
                {
                    frame.Content = UnityEngine.Object.Instantiate(owner.FrameContent, frame.Cluster.Root, false);
                    frame.Content.name = owner.FrameContent.name;
                    // A member at its exact frame-local pose, so an origin shift puts it back there (D1).
                    var ct = frame.Content.transform;
                    frame.Attach(ct, Double3.From(ct.localPosition), ct.localRotation);
                    return;
                }
            }
            if (owner.IsRuntime) return; // a registered box has no geometry of its own
            var identity = owner.GetComponent<NetworkIdentity>();
            var colliders = owner.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                var source = colliders[i];
                if (source == null || source.isTrigger) continue;
                if (IsRider(source, identity)) continue; // another entity's collider: it moves itself
                var clone = CloneCollider(source, frame.Cluster.Root);
                if (clone == null) continue;
                frame.Clones.Add(new KeyValuePair<Collider, Collider>(source, clone));
                CloneSources[clone] = source;
            }
            SyncContent(frame, placing: true);
        }

        /// <summary>
        /// Whether <paramref name="source"/> belongs to an entity of its own riding under the carrier, rather than to the
        /// carrier's geometry. A <see cref="NetworkIdentity"/> nested in the carrier's prefab (one that a
        /// <see cref="NetworkBehaviour"/> on a door or a seat pulled in) is never spawned: the carrier's identity owns
        /// those behaviours, and their colliders are the carrier's.
        /// </summary>
        private static bool IsRider(Collider source, NetworkIdentity carrier)
        {
            for (var t = source.transform; t != null; t = t.parent)
            {
                var id = t.GetComponent<NetworkIdentity>();
                if (id == null) continue;
                if (id == carrier) return false;
                if (id.IsSpawned || id.Container != null) return true;
            }
            return false;
        }

        private static Collider CloneCollider(Collider source, Transform root)
        {
            var go = new GameObject("Frame collider: " + source.name) { layer = source.gameObject.layer };
            go.transform.SetParent(root, false);
            Collider clone;
            switch (source)
            {
                case BoxCollider b: { var c = go.AddComponent<BoxCollider>(); c.center = b.center; c.size = b.size; clone = c; break; }
                case SphereCollider s: { var c = go.AddComponent<SphereCollider>(); c.center = s.center; c.radius = s.radius; clone = c; break; }
                case CapsuleCollider k: { var c = go.AddComponent<CapsuleCollider>(); c.center = k.center; c.radius = k.radius; c.height = k.height; c.direction = k.direction; clone = c; break; }
                case MeshCollider m: { var c = go.AddComponent<MeshCollider>(); c.sharedMesh = m.sharedMesh; c.convex = m.convex; c.cookingOptions = m.cookingOptions; clone = c; break; }
                default: Destroy(go); return null;
            }
            clone.sharedMaterial = source.sharedMaterial;
            return clone;
        }

        /// <summary>
        /// Keep each cloned collider where its source is relative to the owner, and enabled as it is: a ramp that
        /// lowers or a door that opens on the hull does the same inside the frame. Called once per tick.
        /// <para>
        /// On a process that steps the frame's scene (a worker), a copy whose source moves becomes a kinematic body the
        /// first time it moves, and is moved with <see cref="Rigidbody.MovePosition"/> from then on, so PhysX gives it
        /// a velocity for the step and a crate on a moving ramp rides it rather than being pushed out of an overlap
        /// (<c>docs/frame-bodies.md</c> D3). A client renders its frames posed and does not step them, so its copies
        /// are placed through their transforms.
        /// </para>
        /// </summary>
        internal static void SyncContent(PhysicsFrame frame) => SyncContent(frame, placing: false);

        /// <param name="frame">The frame whose copies follow their sources.</param>
        /// <param name="placing">The frame is being built: every copy is put in place, and none counts as moving.</param>
        /// <summary>Copies visited and copies re-posed by <see cref="SyncAllContent"/> since the counters were last read (the worker's profile line).</summary>
        public static long ClonesVisited, ClonesReposed;

        private static readonly Dictionary<Transform, int> LinkIndex = new Dictionary<Transform, int>();

        private static void SyncContent(PhysicsFrame frame, bool placing)
        {
            if (frame.Clones.Count == 0 || frame.Owner == null) return;
            var owner = frame.Owner.transform;
            bool steps = !placing && !RendersFrames && frame.Cluster.Root != null;
            // A copy is composed and re-posed only when its source's pose relative to the owner changed: each transform between the
            // sources and the owner is read once (copies share their parents) and compared with what the last sync read. A ship's
            // interior has hundreds of copies; composing every one every tick cost a worker 0.2-0.3 ms a tick per ship, and the
            // owner's own motion (an NPC ship flying) sets Transform.hasChanged on all of them, so that flag cannot tell.
            bool all = placing;
            if (frame.CloneStates.Count != frame.Clones.Count || !ReadLinks(frame, force: false))
            {
                BuildLinks(frame, owner);
                ReadLinks(frame, force: true);
                all = true;
            }
            var links = frame.Links;
            var states = frame.CloneStates;
            for (int i = frame.Clones.Count - 1; i >= 0; i--)
            {
                var pair = frame.Clones[i];
                if (pair.Key == null || pair.Value == null)
                {
                    if (!ReferenceEquals(pair.Value, null)) { CloneSources.Remove(pair.Value); frame.MovingClones.Remove(pair.Value); }
                    if (pair.Value != null) Destroy(pair.Value.gameObject);
                    frame.Clones.RemoveAt(i);
                    states.RemoveAt(i);
                    continue;
                }
                ClonesVisited++;
                var state = states[i];
                if (all || (state.Link >= 0 && links[state.Link].Changed))
                {
                    ClonesReposed++;
                    var m = state.Link >= 0 ? links[state.Link].Relative : Matrix4x4.identity;
                    var t = pair.Value.transform;
                    var position = (Vector3)m.GetColumn(3);
                    var rotation = m.rotation;
                    var scale = m.lossyScale;
                    if (t.localScale != scale) t.localScale = scale;
                    if (frame.MovingClones.TryGetValue(pair.Value, out var moving) && moving.Body != null)
                    {
                        // A kinematic copy's transform reaches its target when the scene steps, and reads back from the
                        // body with rounding: compare with the target instead, exactly (the pose is composed from local
                        // poses, so it does not jitter), so a slow part moves every tick and a part at rest sleeps.
                        if (!moving.Position.Equals(position) || !moving.Rotation.Equals(rotation)) MoveKinematic(frame, pair.Value, position, rotation);
                    }
                    else
                    {
                        // A copy is a member of the frame: under its cluster's root it carries the floating origin on a
                        // worker (D1).
                        var cluster = frame.ClusterOfMember(t);
                        var member = PhysicsFrame.ToMember(cluster, position);
                        if (t.localPosition != member || t.localRotation != rotation)
                        {
                            if (steps && cluster.SceneSteps) MoveKinematic(frame, pair.Value, position, rotation);
                            else
                            {
                                t.localPosition = member;
                                t.localRotation = rotation;
                            }
                        }
                    }
                }
                bool enabled = pair.Key.enabled && state.Source.activeInHierarchy;
                if (state.Enabled != enabled)
                {
                    pair.Value.enabled = enabled;
                    state.Enabled = enabled;
                    states[i] = state;
                }
            }
        }

        /// <summary>The links of every copy's source chain, parents first, and each copy's link (a frame built, or its sources reparented).</summary>
        private static void BuildLinks(PhysicsFrame frame, Transform owner)
        {
            frame.Links.Clear();
            frame.CloneStates.Clear();
            LinkIndex.Clear();
            for (int i = 0; i < frame.Clones.Count; i++)
            {
                var pair = frame.Clones[i];
                var source = pair.Key;
                frame.CloneStates.Add(new PhysicsFrame.CloneState
                {
                    Link = source != null ? LinkOf(frame, source.transform, owner) : -1,
                    Source = source != null ? source.gameObject : null,
                    Enabled = pair.Value != null && pair.Value.enabled,
                });
            }
            LinkIndex.Clear();
        }

        private static int LinkOf(PhysicsFrame frame, Transform t, Transform owner)
        {
            if (t == null || t == owner) return -1;
            if (LinkIndex.TryGetValue(t, out int index)) return index;
            var parent = t.parent;
            int up = LinkOf(frame, parent, owner);
            index = frame.Links.Count;
            frame.Links.Add(new PhysicsFrame.ContentLink { Transform = t, Parent = parent, Up = up });
            LinkIndex[t] = index;
            return index;
        }

        /// <summary>
        /// Read every link's local pose, note which changed (or sit below one that did) and compose their poses relative to the owner
        /// again. False when a link's transform is gone or has another parent: the links are built again.
        /// </summary>
        private static bool ReadLinks(PhysicsFrame frame, bool force)
        {
            var links = frame.Links;
            for (int i = 0; i < links.Count; i++)
            {
                var link = links[i];
                var t = link.Transform;
                if (t == null || t.parent != link.Parent) return false;
                t.GetLocalPositionAndRotation(out var p, out var r);
                var s = t.localScale;
                bool above = link.Up >= 0 && links[link.Up].Changed;
                bool own = force || !p.Equals(link.Position) || !r.Equals(link.Rotation) || !s.Equals(link.Scale);
                link.Changed = own || above;
                if (link.Changed)
                {
                    link.Position = p;
                    link.Rotation = r;
                    link.Scale = s;
                    var local = Matrix4x4.TRS(p, r, s);
                    link.Relative = link.Up >= 0 ? links[link.Up].Relative * local : local;
                }
                links[i] = link;
            }
            return true;
        }

        /// <summary>Move a copy to a frame-local pose as a kinematic body, turning it into one the first time.</summary>
        private static void MoveKinematic(PhysicsFrame frame, Collider clone, Vector3 localPosition, Quaternion localRotation)
        {
            if (!frame.MovingClones.TryGetValue(clone, out var moving) || moving.Body == null)
            {
                var body = clone.GetComponent<Rigidbody>();
                if (body == null) body = clone.gameObject.AddComponent<Rigidbody>();
                body.isKinematic = true;
                body.useGravity = false;
                body.interpolation = RigidbodyInterpolation.None;
                moving.Body = body;
            }
            moving.Position = localPosition;
            moving.Rotation = localRotation;
            frame.MovingClones[clone] = moving;
            // In the copy's own cluster: the member's root and origin (docs/frame-clusters.md §5).
            var cluster = frame.ClusterOfMember(clone.transform);
            var root = cluster.Root;
            moving.Body.MovePosition(root.TransformPoint(PhysicsFrame.ToMember(cluster, localPosition)));
            moving.Body.MoveRotation(root.rotation * localRotation);
        }

        // ------------------------------------------------------------------------------------ per tick

        /// <summary>
        /// Bring every frame's interior colliders in line with their sources: on a worker before anything simulates,
        /// on a client every rendered frame, since a door animates there too and the pawn predicts against the copies.
        /// </summary>
        internal static void SyncAllContent()
        {
            PruneDestroyed();
            for (int i = 0; i < Frames.Count; i++) SyncContent(Frames[i]);
        }

        /// <summary>Every process holding frames: sample each frame's motion (D14).</summary>
        internal static void UpdateStates(uint tick, float dt)
        {
            PruneDestroyed();
            for (int i = 0; i < Frames.Count; i++)
                if (Frames[i].Owner != null) Frames[i].Sample(tick, dt);
        }

        /// <summary>Worker: step every frame's physics scene (a frame scene is never auto-simulated).</summary>
        internal static void Simulate(float dt)
        {
            for (int i = 0; i < Frames.Count; i++)
            {
                var clusters = Frames[i].Clusters;
                for (int c = 0; c < clusters.Count; c++)
                {
                    var s = clusters[c].Scene;
                    if (clusters[c].OwnsScene && s.IsValid() && s.isLoaded) s.GetPhysicsScene().Simulate(dt);
                }
            }
        }

        // ------------------------------------------------------------------------------------ spaces

        /// <summary>
        /// A point in space <paramref name="from"/> expressed in space <paramref name="to"/>. A space is a framed
        /// container (its frame's local coordinates) or null (the scope's own space). Walks up from
        /// <paramref name="from"/> to the space both share and down into <paramref name="to"/> through each frame
        /// owner's transform, so it is exact at this instant in simulation space — which is where a worker is, always.
        /// </summary>
        public static Vector3 Convert(Vector3 point, Container from, Container to)
        {
            if (from == to) return point;
            var common = CommonSpace(from, to);
            Container fromTop = null;
            for (var s = from; s != common && s != null; s = s.Space) { point = s.transform.TransformPoint(FromSimulation(s, point)); fromTop = s; }
            if (to == common) return point;
            // Through a scope's space simulated in clusters: from the origin of the cluster the point came up in to the one it goes down into (D26).
            if (common == null) point = (Double3.From(point) + ScopeClusters.Across(fromTop, TopOf(to), Double3.From(point))).ToVector3();
            Descend(ref point, to, common);
            return point;
        }

        /// <summary>
        /// A simulation-space point of a space's frame as a frame-local one: its floating origin (D19) taken off, that of
        /// the current cluster or, outside a callback, of the cluster whose region holds the point (<c>docs/frame-clusters.md</c> D12).
        /// </summary>
        private static Vector3 FromSimulation(Container space, Vector3 point) => space != null && space.Frame != null ? space.Frame.SimulationToLocalQuietFloat(point) : point;

        /// <summary>
        /// A frame-local point of a space's frame in simulation space: through the current cluster or, outside a callback,
        /// the one near the point (no place is reserved: a point near no cluster goes through the frame's primary one).
        /// </summary>
        private static Vector3 ToSimulation(Container space, Vector3 local) => space != null && space.Frame != null ? space.Frame.LocalToSimulationNear(local) : local;

        /// <summary>A rotation in space <paramref name="from"/> expressed in space <paramref name="to"/>.</summary>
        public static Quaternion Convert(Quaternion rotation, Container from, Container to)
        {
            if (from == to) return rotation;
            var common = CommonSpace(from, to);
            for (var s = from; s != common && s != null; s = s.Space) rotation = s.transform.rotation * rotation;
            if (to == common) return rotation;
            _chain.Clear();
            for (var s = to; s != common && s != null; s = s.Space) _chain.Add(s);
            for (int i = _chain.Count - 1; i >= 0; i--) rotation = Quaternion.Inverse(_chain[i].transform.rotation) * rotation;
            _chain.Clear();
            return rotation;
        }

        /// <summary>
        /// A velocity of a body at <paramref name="point"/> (in space <paramref name="from"/>) expressed in space
        /// <paramref name="to"/>: rotated, plus the motion of every frame left (its velocity and ω × r), minus the
        /// motion of every frame entered, from each frame's <see cref="PhysicsFrame.State"/>.
        /// </summary>
        public static Vector3 ConvertVelocity(Vector3 velocity, Vector3 point, Container from, Container to)
        {
            if (from == to) return velocity;
            var common = CommonSpace(from, to);
            for (var s = from; s != common && s != null; s = s.Space)
            {
                var state = s.Frame != null ? s.Frame.State : default;
                point = FromSimulation(s, point);
                velocity = s.transform.rotation * velocity;
                if (s.Frame != null && state.HasRates) velocity += state.Velocity + Vector3.Cross(state.AngularVelocity, s.transform.rotation * point);
                point = s.transform.TransformPoint(point);
            }
            if (to == common) return velocity;
            _chain.Clear();
            for (var s = to; s != common && s != null; s = s.Space) _chain.Add(s);
            for (int i = _chain.Count - 1; i >= 0; i--)
            {
                var s = _chain[i];
                var state = s.Frame != null ? s.Frame.State : default;
                if (s.Frame != null && state.HasRates) velocity -= state.Velocity + Vector3.Cross(state.AngularVelocity, point - s.transform.position);
                velocity = Quaternion.Inverse(s.transform.rotation) * velocity;
                point = ToSimulation(s, s.transform.InverseTransformPoint(point));
            }
            _chain.Clear();
            return velocity;
        }

        /// <summary>
        /// An angular velocity in space <paramref name="from"/> expressed in space <paramref name="to"/>: rotated, plus the
        /// spin of every frame left, minus the spin of every frame entered, from each frame's <see cref="PhysicsFrame.State"/>.
        /// </summary>
        internal static Vector3 ConvertAngularVelocity(Vector3 omega, Container from, Container to)
        {
            if (from == to) return omega;
            var common = CommonSpace(from, to);
            for (var s = from; s != common && s != null; s = s.Space)
            {
                omega = s.transform.rotation * omega;
                if (s.Frame != null && s.Frame.State.HasRates) omega += s.Frame.State.AngularVelocity;
            }
            if (to == common) return omega;
            _chain.Clear();
            for (var s = to; s != common && s != null; s = s.Space) _chain.Add(s);
            for (int i = _chain.Count - 1; i >= 0; i--)
            {
                var s = _chain[i];
                if (s.Frame != null && s.Frame.State.HasRates) omega -= s.Frame.State.AngularVelocity;
                omega = Quaternion.Inverse(s.transform.rotation) * omega;
            }
            _chain.Clear();
            return omega;
        }

        private static readonly List<Container> _chain = new List<Container>();

        private static void Descend(ref Vector3 point, Container to, Container common)
        {
            _chain.Clear();
            for (var s = to; s != common && s != null; s = s.Space) _chain.Add(s);
            for (int i = _chain.Count - 1; i >= 0; i--) point = ToSimulation(_chain[i], _chain[i].transform.InverseTransformPoint(point));
            _chain.Clear();
        }

        // ------------------------------------------------------------------------------------ floating origin (D19)

        /// <summary>
        /// How far, in metres, the entities a worker simulates in a frame may drift from the frame's origin before
        /// <see cref="AutoShift"/> moves the origin to them. Physics keeps millimetre precision well past this.
        /// </summary>
        public static float OriginShiftThreshold = 2048f;

        /// <summary>The grid a moved origin snaps to, in metres, so two workers that shift for the same crowd agree.</summary>
        public static float OriginShiftStep = 1024f;

        /// <summary>
        /// Move <paramref name="frame"/>'s floating origin to the frame-local point <paramref name="origin"/> (D19):
        /// everything in the frame moves in simulation space so that point sits at Unity's origin. The frame's root stays
        /// at the identity; each of its direct children is posed again about the new origin
        /// (<c>docs/frame-clusters.md</c> D1), from its exact frame-local point when it was placed with
        /// <see cref="PhysicsFrame.Attach(Transform, Double3, Quaternion)"/>. Frame-local coordinates do not change, so
        /// nothing on the wire does. The pose history and interpolation buffers of the entities in the frame are moved
        /// with it, and <see cref="PhysicsFrame.Shifted"/> reports the delta for anything else. A client moves its own
        /// origin as its render anchor travels (<c>docs/frame-clusters.md</c> D29); one moved here on a client is drawn
        /// about the new origin, and moved again by the client's rule once the anchor is beyond
        /// <see cref="OriginShiftThreshold"/> from it.
        /// </summary>
        public static void ShiftOrigin(PhysicsFrame frame, Vector3 origin) => ShiftOrigin(frame, Double3.From(origin));

        /// <summary><see cref="ShiftOrigin(PhysicsFrame, Vector3)"/> to an origin given in double.</summary>
        public static void ShiftOrigin(PhysicsFrame frame, Double3 origin)
        {
            if (frame == null || frame.Cluster.Root == null) return;
            var cluster = frame.Cluster;
            ShiftOrigin(cluster, origin);
            // A frame of several clusters keeps each in its claim (docs/frame-clusters.md D12): moved back into it if need be.
            if (frame.ClaimUnit > 0.0) FitClaim(frame, cluster);
        }

        /// <summary>Move one cluster's floating origin (<see cref="ShiftOrigin(PhysicsFrame, Double3)"/> names the current one).</summary>
        internal static void ShiftOrigin(FrameCluster cluster, Double3 origin)
        {
            var frame = cluster.Frame;
            if (cluster.Root == null) return;
            if (cluster.Origin == origin) return;
            var delta = (cluster.Origin - origin).ToVector3();
            var previous = Current;
            Current = cluster;
            try
            {
                // A body under a moved member wakes on the move; one that slept goes back to sleep (docs/frame-clusters.md §9).
                _sleepers.Clear();
                var root = cluster.Root;
                for (int i = 0; i < root.childCount; i++)
                {
                    root.GetChild(i).GetComponentsInChildren(true, _sleeperScratch);
                    for (int b = 0; b < _sleeperScratch.Count; b++) if (_sleeperScratch[b].IsSleeping()) _sleepers.Add(_sleeperScratch[b]);
                }
                _sleeperScratch.Clear();
                BeginRebase();
                if (!RendersFrames) ClusterOriginShifts++;
                cluster.Origin = origin;
                cluster.MoveMembers(origin);
                // A client's histories and buffers are container-local and its behaviours keep nothing in simulation space
                // across frames that Nebula hands them, so only the frame hears of a client's shift (D29).
                if (!RendersFrames) NetworkIdentity.ShiftFrameIn(frame.Owner, delta, frame.Clusters.Count > 1 ? cluster : null);
                ContainerRegistry.RefreshCaches();
                Physics.SyncTransforms();
                for (int i = 0; i < _sleepers.Count; i++) if (_sleepers[i] != null) _sleepers[i].Sleep();
                _sleepers.Clear();
                EndRebase();
                frame.RaiseShifted(delta);
            }
            finally { Current = previous; }
        }

        private static readonly List<Rigidbody> _sleepers = new List<Rigidbody>();
        private static readonly List<Rigidbody> _sleeperScratch = new List<Rigidbody>();

        // ---- motion samples across an origin shift
        //
        // A frame's velocity is the change in its carrier's scene position between ticks (PhysicsFrame.Sample). An
        // origin shift moves carriers in scene space without moving them at all: unless the last sample moves with the
        // carrier, the next tick reads the shift as a velocity (a 50,000 km shift reads as 3e9 m/s at 60 Hz), and
        // ConvertVelocity hands that to everything entering or leaving the frame on that tick.

        private static readonly List<Vector3> _rebaseBefore = new List<Vector3>();
        private static int _rebaseDepth;

        /// <summary>
        /// Record where every frame's carrier is before an origin shift; <see cref="EndRebase"/> then moves each frame's
        /// last motion sample by however far the shift moved its carrier. Pairs nest: only the outermost pair measures.
        /// </summary>
        internal static void BeginRebase()
        {
            if (_rebaseDepth++ > 0) return;
            _rebaseBefore.Clear();
            for (int i = 0; i < Frames.Count; i++)
                _rebaseBefore.Add(Frames[i].Owner != null ? Frames[i].Owner.transform.position : Vector3.zero);
        }

        /// <summary>The shift is done: each frame's motion sample follows its carrier (see <see cref="BeginRebase"/>).</summary>
        internal static void EndRebase()
        {
            if (_rebaseDepth == 0 || --_rebaseDepth > 0) return;
            int n = Mathf.Min(_rebaseBefore.Count, Frames.Count);
            for (int i = 0; i < n; i++)
            {
                var f = Frames[i];
                if (f.Owner != null) f.Rebase(f.Owner.transform.position - _rebaseBefore[i]);
            }
            _rebaseBefore.Clear();
        }

        /// <summary>
        /// The origin of scope frame <paramref name="scopeFrameId"/> (0 for the public frame) moved by
        /// <paramref name="delta"/> after the fact, so no carrier positions were recorded before it: every frame whose
        /// carrier stands in that scope's own space (not inside another physics frame) moved with it, and its last
        /// motion sample follows. Inside a <see cref="BeginRebase"/>/<see cref="EndRebase"/> pair this does nothing:
        /// the pair measures the move itself.
        /// </summary>
        internal static void Rebase(ulong scopeFrameId, Vector3 delta)
        {
            if (_rebaseDepth > 0 || delta == Vector3.zero) return;
            for (int i = 0; i < Frames.Count; i++)
            {
                var owner = Frames[i].Owner;
                if (owner == null || owner.Space != null) continue;
                if (Nebula.World.ScopeFrames.FrameIdOf(owner.InstanceId) != scopeFrameId) continue;
                Frames[i].Rebase(delta);
            }
        }

        /// <summary>
        /// Worker: keep each frame's origin near what this worker simulates in it. <paramref name="positions"/> is
        /// called for every frame and appends the frame-local positions of the entities simulated here; when their mean
        /// is more than <see cref="OriginShiftThreshold"/> from the origin, the origin moves to it, snapped to
        /// <see cref="OriginShiftStep"/>.
        /// </summary>
        internal static void AutoShift(Action<PhysicsFrame, List<Vector3>> positions)
        {
            if (RendersFrames || Frames.Count == 0 || positions == null) return;
            for (int i = 0; i < Frames.Count; i++)
            {
                var frame = Frames[i];
                _points.Clear();
                positions(frame, _points);
                if (_points.Count == 0) continue;
                double x = 0.0, y = 0.0, z = 0.0;
                for (int p = 0; p < _points.Count; p++) { x += _points[p].x; y += _points[p].y; z += _points[p].z; }
                int n = _points.Count;
                if (NextOrigin(frame, new Double3(x / n, y / n, z / n), out var snapped)) ShiftOrigin(frame, snapped);
            }
            _points.Clear();
        }

        /// <summary>
        /// Where <paramref name="frame"/>'s origin goes for what is simulated about the frame-local point
        /// <paramref name="near"/>: nowhere (false) while it is within <see cref="OriginShiftThreshold"/> of the origin,
        /// else <paramref name="near"/> snapped to <see cref="OriginShiftStep"/>, level with the origin for a frame that
        /// keeps it level. The worker's rule and the predicting client's, so both simulate about the same point.
        /// </summary>
        internal static bool NextOrigin(PhysicsFrame frame, Double3 near, out Double3 origin) => NextOrigin(frame.Cluster, near, out origin);

        /// <summary><see cref="NextOrigin(PhysicsFrame, Double3, out Double3)"/> for one cluster's origin.</summary>
        internal static bool NextOrigin(FrameCluster cluster, Double3 near, out Double3 origin) =>
            NextOrigin(cluster, near, OriginShiftThreshold, OriginShiftStep, out origin);

        /// <summary><see cref="NextOrigin(FrameCluster, Double3, out Double3)"/> by another rule (a client's held frame, D31).</summary>
        internal static bool NextOrigin(FrameCluster cluster, Double3 near, double threshold, double snap, out Double3 origin)
        {
            var frame = cluster.Frame;
            var current = cluster.Origin;
            origin = current;
            if (frame.KeepOriginLevel) near.Y = current.Y;
            var d = near - current;
            if (Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z) <= threshold) return false;
            double step = Math.Max(1.0, snap);
            origin = new Double3(Math.Round(near.X / step) * step, Math.Round(near.Y / step) * step, Math.Round(near.Z / step) * step);
            if (frame.KeepOriginLevel) origin.Y = current.Y;
            return true;
        }

        private static readonly List<Vector3> _points = new List<Vector3>();

        /// <summary>
        /// Put <paramref name="t"/> under <paramref name="parent"/>'s content root at <paramref name="local"/> in the
        /// parent's coordinates: through <see cref="PhysicsFrame.Attach(Transform, Double3, Quaternion)"/> when the parent
        /// has a frame (its content root is the frame's root, whose children carry the floating origin on a worker),
        /// as a plain local pose under its transform otherwise.
        /// </summary>
        internal static void PlaceIn(Container parent, Transform t, Double3 local, Quaternion localRotation)
        {
            var frame = parent.Frame;
            if (frame != null && frame.Cluster.Root != null)
            {
                frame.Attach(t, local, localRotation);
                return;
            }
            var root = parent.ContentRootNow;
            if (t.parent != root) t.SetParent(root, false); // a child takes its parent's scene
            t.SetLocalPositionAndRotation(local.ToVector3(), localRotation);
        }

        /// <summary>Whether <paramref name="t"/>, placed by <see cref="PlaceIn"/>, stands at <paramref name="local"/> in <paramref name="parent"/>'s coordinates (<paramref name="approximate"/>: the same narrowed, compared as Unity compares vectors).</summary>
        internal static bool IsPlacedAt(Container parent, Transform t, Double3 local, Vector3 approximate)
        {
            var frame = parent.Frame;
            var cluster = frame != null && t != null ? frame.ClusterOfRoot(t.parent) : null;
            if (cluster != null)
                return frame.IsAttachedAt(t, local) || PhysicsFrame.FromMember(cluster, t.localPosition) == approximate;
            return t.localPosition == approximate;
        }

        /// <summary>
        /// A fixed child container's centre in its parent's coordinates, in double, as its placement gives it: the exact
        /// point it was placed at in its parent's frame while it still stands there (<see cref="PhysicsFrame.Attach(Transform, Double3, Quaternion)"/>),
        /// its <c>localPosition</c> under a parent without a frame.
        /// </summary>
        internal static Double3 PlacedCenterOf(Container c)
        {
            var parent = c.FixedParent;
            var frame = parent != null ? parent.Frame : null;
            if (frame != null && frame.ClusterOfRoot(c.transform.parent) != null) return frame.PlacedPosition(c.transform);
            return Double3.From(c.transform.localPosition);
        }

        /// <summary>
        /// Where a container fixed in a frame stands in that frame's own coordinates (its frame-local position), in
        /// double; for a container in no frame, its <c>localPosition</c>.
        /// </summary>
        internal static Double3 FrameLocalOf(Container c)
        {
            var space = c.Space;
            var frame = space != null ? space.Frame : null;
            if (frame != null && frame.ClusterUnder(c.transform) != null) return frame.LocalOf(c.transform);
            return Double3.From(c.transform.localPosition);
        }

        /// <summary>The outermost space of a chain (the one standing directly in its scope's space), or null.</summary>
        private static Container TopOf(Container space)
        {
            int hops = 0;
            Container top = null;
            for (var s = space; s != null && hops <= ContainerRegistry.ChainBound; s = s.Space, hops++) top = s;
            return top;
        }

        /// <summary>The innermost space both lie in (null: the scope's own space).</summary>
        public static Container CommonSpace(Container a, Container b)
        {
            int hops = 0;
            for (var x = a; x != null && hops <= ContainerRegistry.ChainBound; x = x.Space, hops++)
            {
                int inner = 0;
                for (var y = b; y != null && inner <= ContainerRegistry.ChainBound; y = y.Space, inner++)
                    if (x == y) return x;
            }
            return null;
        }

        /// <summary>
        /// A position given in space <paramref name="space"/> as a position in the scope's own space: what a game
        /// uses to relate something inside a frame to something outside it (a shot fired out through a window, a
        /// distance for a sound). Simulation space; on a client in render space every position is already a scope
        /// position.
        /// </summary>
        public static Vector3 ToScope(Vector3 position, Container space) => InSimulationPose(space) ? Convert(position, space, null) : position;

        /// <summary>The inverse of <see cref="ToScope"/>.</summary>
        public static Vector3 FromScope(Vector3 position, Container space) => InSimulationPose(space) ? Convert(position, null, space) : position;

        /// <summary><see cref="ToScope(Vector3, Container)"/> for a direction (rotated only).</summary>
        public static Vector3 DirectionToScope(Vector3 direction, Container space) => InSimulationPose(space) ? Convert(Quaternion.identity, space, null) * direction : direction;

        /// <summary><see cref="FromScope(Vector3, Container)"/> for a direction (rotated only).</summary>
        public static Vector3 DirectionFromScope(Vector3 direction, Container space) => InSimulationPose(space) ? Convert(Quaternion.identity, null, space) * direction : direction;

        // ------------------------------------------------------------------------------------ frame-local, in double

        /// <summary>
        /// A point in <paramref name="from"/>'s frame-local coordinates expressed in <paramref name="to"/>'s, composed in
        /// double. Frame-local coordinates are a frame's own (<see cref="PhysicsFrame.SimulationToLocal"/>): what an entity
        /// standing directly in the frame sends on the wire, the same on every process whatever the frame's floating
        /// origin. Null is the scope's own space. Unlike <see cref="Convert(Vector3, Container, Container)"/>, the point
        /// never passes through a float in the scope's space on the way, so a frame whose carrier stands hundreds of
        /// thousands of kilometers from the scope's origin (a planet in its star system) converts to the millimeter.
        /// Each frame's pose is its carrier's transform as this process has it: on a worker, the simulated pose.
        /// </summary>
        public static Double3 ConvertLocal(Double3 point, Container from, Container to)
        {
            if (from == to) return point;
            var common = CommonSpace(from, to);
            Container fromTop = null;
            for (var s = from; s != common && s != null; s = s.Space)
            {
                PoseInSpace(s.transform, s.Space, out var position, out var rotation, out var scale);
                point = position + Rotate(rotation, Scaled(point, scale));
                fromTop = s;
            }
            if (to == common) return point;
            // Through a scope's space simulated in clusters: from the origin of the cluster the point came up in to the one it goes down into (D26).
            if (common == null) point += ScopeClusters.Across(fromTop, TopOf(to), point);
            var chain = SpacesDown(to, common);
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                PoseInSpace(chain[i].transform, chain[i].Space, out var position, out var rotation, out var scale);
                point = Unscaled(Rotate(Quaternion.Inverse(rotation), point - position), scale);
            }
            chain.Clear();
            return point;
        }

        /// <summary>A rotation in <paramref name="from"/>'s frame-local coordinates expressed in <paramref name="to"/>'s (see <see cref="ConvertLocal(Double3, Container, Container)"/>).</summary>
        public static Quaternion ConvertLocal(Quaternion rotation, Container from, Container to)
        {
            if (from == to) return rotation;
            var common = CommonSpace(from, to);
            for (var s = from; s != common && s != null; s = s.Space)
            {
                PoseInSpace(s.transform, s.Space, out _, out var turn, out _);
                rotation = turn * rotation;
            }
            if (to == common) return rotation;
            var chain = SpacesDown(to, common);
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                PoseInSpace(chain[i].transform, chain[i].Space, out _, out var turn, out _);
                rotation = Quaternion.Inverse(turn) * rotation;
            }
            chain.Clear();
            return rotation;
        }

        private static readonly List<Container> _localChain = new List<Container>();

        /// <summary>The spaces from <paramref name="to"/> up to, not including, <paramref name="common"/>, innermost first.</summary>
        private static List<Container> SpacesDown(Container to, Container common)
        {
            _localChain.Clear();
            int hops = 0;
            for (var s = to; s != common && s != null && hops <= ContainerRegistry.ChainBound; s = s.Space, hops++) _localChain.Add(s);
            return _localChain;
        }

        /// <summary>
        /// Where <paramref name="t"/> stands in <paramref name="space"/>'s frame-local coordinates (the scope's own space for
        /// null), in double: composed from the local poses between it and the frame's root when it hangs under the root, as
        /// everything a frame holds does; through its simulated or drawn pose otherwise.
        /// </summary>
        internal static void PoseInSpace(Transform t, Container space, out Double3 position, out Quaternion rotation, out Vector3 scale)
        {
            var frame = space != null ? space.Frame : null;
            var root = frame != null ? frame.Cluster.Root : null;
            if (frame == null)
            {
                // Composed in double from the local poses up to the scene, not Unity's float world position: a scope whose
                // scene coordinates are millions of metres out (a worker holding a system's space far from Unity's origin)
                // rounds that to a metre, while what an entity stands in and where it is in it are exact (NEB-496).
                position = LocalIn(t, null);
                rotation = t.rotation;
                scale = t.lossyScale;
                return;
            }
            var under = root != null ? frame.ClusterUnder(t) : null;
            if (under != null && t == under.Root)
            {
                // The root's own origin is frame-local MemberOrigin: the floating origin, which the members carry on a
                // worker and on a client alike (docs/frame-clusters.md D1, D29).
                position = under.MemberOrigin;
                rotation = Quaternion.identity;
                scale = Vector3.one;
                return;
            }
            if (under != null)
            {
                position = under.MemberOrigin + PointIn(t, Vector3.zero, under.Root);
                rotation = Quaternion.Inverse(under.Root.rotation) * t.rotation;
                scale = Divided(t.lossyScale, under.Root.lossyScale);
                return;
            }
            if (InSimulationPose(space))
            {
                position = Double3.From(frame.SimulationToLocalQuietFloat(t.position));
                rotation = t.rotation;
                scale = t.lossyScale;
                return;
            }
            position = frame.RenderToLocalPrecise(Double3.From(t.position));
            rotation = frame.RenderToLocal(t.rotation);
            scale = Divided(t.lossyScale, frame.RenderScale);
        }

        private static Double3 Scaled(Double3 v, Vector3 s) => s == Vector3.one ? v : new Double3(v.X * s.x, v.Y * s.y, v.Z * s.z);

        private static Double3 Unscaled(Double3 v, Vector3 s) => s == Vector3.one ? v :
            new Double3(s.x != 0f ? v.X / s.x : 0.0, s.y != 0f ? v.Y / s.y : 0.0, s.z != 0f ? v.Z / s.z : 0.0);

        private static Vector3 Divided(Vector3 a, Vector3 b) =>
            new Vector3(b.x != 0f ? a.x / b.x : a.x, b.y != 0f ? a.y / b.y : a.y, b.z != 0f ? a.z / b.z : a.z);

        /// <summary>
        /// The collider a frame's interior copy was made from (D12): a raycast inside a frame hits the copies, and game
        /// code that looks for components on what it hit (a seat, a door button) wants the original on the carrier.
        /// Returns <paramref name="hit"/> itself when it is not a copy.
        /// </summary>
        public static Collider SourceOf(Collider hit) => hit != null && CloneSources.TryGetValue(hit, out var source) && source != null ? source : hit;

        /// <summary>
        /// Whether <paramref name="space"/>'s frame root is at its simulation pose right now (the identity less the
        /// frame's floating origin, <see cref="PhysicsFrame.LocalToSimulation"/>): always on a worker, and on a client
        /// during a prediction step (<see cref="BeginSimulation(Container, Transform)"/>) and while the frame is held at that
        /// pose between steps (<see cref="EndSimulation(bool)"/>). False for the scope's own space.
        /// </summary>
        public static bool InSimulationPose(Container space) => space != null && space.Frame != null && (!RendersFrames || _simulating == space.Frame);

        /// <summary>
        /// Ask the crossing policy about one crossing (D16). An exception in the game's policy allows the crossing: a
        /// throwing hook must not trap an entity on one side for ever.
        /// </summary>
        internal static FrameCrossing Ask(NetworkIdentity entity, PhysicsFrame frame, bool leaving, Container from, Container to)
        {
            var policy = CrossingPolicy;
            if (policy == null) return FrameCrossing.Allow;
            try
            {
                using (Enter(entity)) return policy.Decide(entity, frame, leaving, from, to);
            }
            catch (Exception e)
            {
                NebulaLog.Error($"IFrameCrossingPolicy.Decide threw for {entity}: {e}");
                return FrameCrossing.Allow;
            }
        }

        // ------------------------------------------------------------------------------------ client composition (D11, D29)

        /// <summary>
        /// No longer used (NEB-509): a client's frame is drawn about its origin, which follows the render anchor by the
        /// worker's rule (<see cref="OriginShiftThreshold"/>, <c>docs/frame-clusters.md</c> D29). Setting it does nothing.
        /// </summary>
        [Obsolete("A client's frame is drawn about its origin, which follows the render anchor by OriginShiftThreshold (docs/frame-clusters.md D29). This does nothing.")]
        public static float RenderOriginThreshold = 256f;

        /// <summary>No longer used (NEB-509): see <see cref="OriginShiftStep"/>. Setting it does nothing.</summary>
        [Obsolete("A client's frame is drawn about its origin, which snaps to OriginShiftStep (docs/frame-clusters.md D29). This does nothing.")]
        public static float RenderOriginStep = 128f;

        /// <summary>
        /// What a client keeps each frame's origin near (<c>docs/frame-clusters.md</c> D29): once this transform is more
        /// than <see cref="OriginShiftThreshold"/> from a frame's origin, and inside the frame's container, the origin
        /// moves to it, snapped to <see cref="OriginShiftStep"/>, and the frame's members are posed again about it, so
        /// what is near it is drawn and predicted without rounding through a far offset. Set it to the camera when the
        /// camera can be far from the content anchor; null (the default) uses the client's content anchor
        /// (<c>NebulaClient.ActiveContentAnchor</c>: the local pawn, or whatever <c>NebulaClient.SetContentAnchor</c> was given).
        /// </summary>
        public static Transform RenderAnchor { get; set; }

        /// <summary>The client's content anchor, handed over by <see cref="NebulaClient"/> before it poses the frames.</summary>
        internal static Transform ContentAnchor { get; set; }

        private static Transform ActiveRenderAnchor => RenderAnchor != null ? RenderAnchor : ContentAnchor;

        /// <summary>
        /// Client: put every frame at its world pose, outermost frames first, so the camera sees one world. Called by
        /// <see cref="NebulaClient"/> every rendered frame after remote entities were interpolated, and after every origin
        /// shift of the scope (<c>RuntimeGrid.ShiftOrigin</c>, <c>RuntimeGrid.ShiftOriginTo</c>), so what stands in a
        /// frame moves with the origin at once. A frame that is simulating (a prediction step) is left at its simulation
        /// pose. Each frame's origin first follows the render anchor (<see cref="RenderAnchor"/>, D29), except right
        /// after a prediction step or a scope shift moved it, when the anchor (a camera placed in <c>LateUpdate</c>) may
        /// not have caught up: the origin moves at most once a frame (NEB-519).
        /// </summary>
        public static void PoseForRender()
        {
            // The origin follows the render anchor here, once a frame, unless something has moved it since the last
            // time or may have left the anchor stale (NEB-519): see _followHeld.
            bool follow = !_followHeld;
            _followHeld = false;
            PoseForRender(follow);
        }

        /// <summary>
        /// Client: <see cref="PoseForRender()"/> right after the scope's origin moved (<c>RuntimeGrid.ShiftOrigin</c>,
        /// <c>NebulaWorld</c>'s shift): every frame posed at once, its origin left where it is. A camera placed by the game
        /// later in the frame still stands where the shift found it, so following it now would move the origin the wrong
        /// way and back (NEB-519); the next per-frame pose does not follow either, and the one after reads the camera
        /// where the game has put it.
        /// </summary>
        internal static void PoseForRenderAfterShift()
        {
            _followHeld = true;
            PoseForRender(false);
        }

        /// <summary>
        /// Set when a frame's origin was moved for a prediction step or the scope's origin moved: the next
        /// <see cref="PoseForRender()"/> does not follow the render anchor, which may still be where it was before (a
        /// camera placed in <c>LateUpdate</c> after a teleport). The origin moves at most once a frame (NEB-519).
        /// </summary>
        private static bool _followHeld;

        /// <summary>Forget a pending <see cref="_followHeld"/> (tests: one test's last step must not hold the next test's first pose).</summary>
        internal static void ForgetFollowHold() => _followHeld = false;

        /// <summary>How many times a client has moved a frame's origin to follow the render anchor or what it predicts (tests).</summary>
        internal static long ClientOriginMoves;

        private static void PoseForRender(bool follow)
        {
            if (!RendersFrames) return;
            // The draw hooks carry the scene's render origin too (SceneRenderOrigin), which a client needs with no frames.
            InstallDrawHooks();
            if (Frames.Count == 0)
            {
                // Nothing to hold: what was posed with a held frame goes back to the scope's space (D31).
                if (ClientScene.Holding || ClientScene.Reason != ClientScene.FoldReason.NoFrames) FoldScene();
                return;
            }
            EndDrawing();
            // A frame held at its simulation pose since the last prediction step is drawn like any other (NEB-445).
            if (_held) Unhold(false);
            PoseOrder.Clear();
            // A frame whose owner was destroyed without being released is skipped: it has no pose, and nothing to sort by.
            for (int i = 0; i < Frames.Count; i++)
                if (Frames[i] != null && Frames[i].Owner != null) PoseOrder.Add(Frames[i]);
            PoseOrder.Sort(ByDepth);
            // D31: hold the frame with the most content in the anchor's chain at its simulation pose, or fold. Chosen
            // against the scene as the last pass left it; the scope's roots are read in the scope's space before anything
            // moves, every frame's pose is worked out there (outermost first), and only then is the scene posed about the
            // held frame, so everything is written once.
            var anchor = ActiveRenderAnchor;
            var held = ClientScene.Choose(PoseOrder, anchor, _simulating);
            ClientScene.Begin(held);
            ClientScene.Capture(held != null && held.Owner != null ? held.Owner.InstanceId : 0UL, held != null);
            _heldNow = held;
            _inPass = true;
            for (int i = 0; i < PoseOrder.Count; i++) ScopePose(PoseOrder[i], follow && PoseOrder[i] != _simulating);
            _heldNow = null;
            _inPass = false;
            if (held != null && held._scoped) ClientScene.Set(held, held._scopePivot, held._scopeRotation);
            else ClientScene.Set(null, Double3.Zero, Quaternion.identity);
            for (int i = 0; i < PoseOrder.Count; i++)
                if (PoseOrder[i] != _simulating) Place(PoseOrder[i]);
            ClientScene.PoseRoots();
            ClientScene.UpdateLighting();
            ClientScene.WarnUnposed(PoseOrder, anchor);
            PoseOrder.Clear();
            // Queries made while rendering (the crosshair's interaction ray) must meet the frames where they are drawn.
            Physics.SyncTransforms();
        }

        /// <summary>The frame this pass is about to hold (its origin follows the anchor by the client's own rule, D31); null outside the pass.</summary>
        private static PhysicsFrame _heldNow;

        /// <summary>Whether the per-frame pass is working out the frames' poses now (<see cref="_heldNow"/> is its answer, null when it folds).</summary>
        private static bool _inPass;

        /// <summary>The client has no frame left: fold, and put what was posed with the scope back in the scope's space.</summary>
        private static void FoldScene()
        {
            var none = ClientScene.Choose(PoseOrder, null, null);
            ClientScene.Begin(none);
            ClientScene.Capture(0UL, false);
            ClientScene.Set(null, Double3.Zero, Quaternion.identity);
            ClientScene.PoseRoots();
            ClientScene.UpdateLighting();
        }

        /// <summary>
        /// Pose one frame for drawing (D11, D29, D31) with the scene as it stands: its pose in the scope's own space first
        /// (<see cref="ScopePose"/>), then placed in the scene (<see cref="Place"/>).
        /// </summary>
        private static void PoseForRender(PhysicsFrame frame, bool follow = true)
        {
            ScopePose(frame, follow);
            Place(frame);
        }

        /// <summary>
        /// Work out where one frame stands in its scope's own space (D11, D29, D31). Its origin C first follows the render
        /// anchor (<see cref="FollowAnchor"/>). The members carry C, as a worker's do, so the root stays at the identity and
        /// the pivot alone goes to (T + R(S C), R, S), worked out in double: every offset Unity composes under the pivot is a
        /// member's few hundred metres from C, never the frame's 200 km. The carrier's pose is read in the scope's space
        /// (<see cref="ClientScene.ScopePoseOf"/>), or composed through the frame it stands in.
        /// </summary>
        private static void ScopePose(PhysicsFrame frame, bool follow)
        {
            if (frame.Cluster.Root == null || frame.Owner == null) return;
            var t = frame.Owner.transform;
            ScopePoseOfOwner(frame.Owner, out var precise, out var rotation);
            frame._scopePosition = precise;
            frame._scopeRotation = rotation;
            // The frame about to be held is unscaled (the client folds when its carrier is scaled), and is read so: a
            // turning carrier's lossyScale is one only to a float's noise, different each frame, which would move the
            // scene's origin by centimetres (its 200 km origin scaled) and write the held pivot, marking everything under
            // it as changed (D31).
            bool held = _inPass ? frame == _heldNow : frame == ClientScene.HeldFrame;
            frame._renderScale = held ? Vector3.one : t.lossyScale;
            frame._scoped = true;
            if (follow) FollowAnchor(frame);
            var origin = frame.Cluster.Origin;
            frame._scopePivot = origin == Double3.Zero ? precise : frame.LocalToScopePrecise(origin);
        }

        /// <summary>
        /// Put one frame in the scene from its pose in the scope's space (<see cref="ScopePose"/>): the held frame at its
        /// simulation pose, the identity (D31); a frame of the held scope about it (<see cref="ClientScene.ScopeToScene(Double3)"/>);
        /// any frame where it stands while the client folds. Its <see cref="PhysicsFrame.RenderPosition"/> and the
        /// conversions through it then answer in the scene.
        /// A transform already at its pose is not written (NEB-445): any write, even of the same value, marks every
        /// collider under it as moved, and the next <see cref="Physics.SyncTransforms"/> then rewrites all of them.
        /// </summary>
        private static void Place(PhysicsFrame frame)
        {
            if (frame.Cluster.Root == null || frame.Owner == null || !frame._scoped) return;
            var held = ClientScene.HeldFrame;
            Double3 position, pivotScene;
            Quaternion rotation;
            if (frame == held)
            {
                // Its simulation pose: the root at the identity, so the carrier stands at -C, unturned (D31).
                var o = frame.Cluster.Origin;
                position = new Double3(-o.X, -o.Y, -o.Z);
                rotation = Quaternion.identity;
                pivotScene = Double3.Zero;
            }
            else if (held != null && frame.Owner.InstanceId == ClientScene.HeldScope)
            {
                position = ClientScene.ScopeToScene(frame._scopePosition);
                rotation = ClientScene.ScopeToScene(frame._scopeRotation);
                pivotScene = ClientScene.ScopeToScene(frame._scopePivot);
            }
            else
            {
                position = frame._scopePosition;
                rotation = frame._scopeRotation;
                pivotScene = frame._scopePivot;
            }
            if (frame == held) frame._renderScale = Vector3.one;
            var scale = frame._renderScale;
            frame._renderPositionPrecise = position;
            frame._renderPosition = position.ToVector3();
            frame._renderRotation = rotation;
            frame._posed = true;
            frame._pivotScene = pivotScene;
            var pivot = frame.Pivot;
            if (pivot == null || frame.Cluster.Root.parent != pivot)
            {
                // A root someone else reparented: posed directly, at the pivot's pose.
                SetPose(frame.Cluster.Root, pivotScene.ToVector3(), rotation, scale);
                return;
            }
            SetPose(pivot, pivotScene.ToVector3(), rotation, scale);
            SetLocalPose(frame.Cluster.Root, Vector3.zero, Quaternion.identity, Vector3.one);
        }

        /// <summary>
        /// Put <paramref name="t"/> at this world position and rotation and this local scale, writing only what differs.
        /// Compared exactly (<c>Equals</c>, not <c>==</c>, which is approximate): a pose a few ulps off is still written.
        /// </summary>
        private static void SetPose(Transform t, Vector3 position, Quaternion rotation, Vector3 scale)
        {
            t.GetPositionAndRotation(out var p, out var r);
            if (!p.Equals(position) || !r.Equals(rotation)) t.SetPositionAndRotation(position, rotation);
            if (!t.localScale.Equals(scale)) t.localScale = scale;
        }

        /// <summary><see cref="SetPose"/> in <paramref name="t"/>'s parent's coordinates.</summary>
        private static void SetLocalPose(Transform t, Vector3 position, Quaternion rotation, Vector3 scale)
        {
            t.GetLocalPositionAndRotation(out var p, out var r);
            if (!p.Equals(position) || !r.Equals(rotation)) t.SetLocalPositionAndRotation(position, rotation);
            if (!t.localScale.Equals(scale)) t.localScale = scale;
        }

        /// <summary>
        /// Client: move <paramref name="frame"/>'s origin to follow the render anchor (D29), by the worker's rule
        /// (<see cref="NextOrigin(PhysicsFrame, Double3, out Double3)"/>): once the anchor is more than
        /// <see cref="OriginShiftThreshold"/> from the origin, the origin moves to it, snapped to
        /// <see cref="OriginShiftStep"/>, and the members are posed again about it (<see cref="ShiftOrigin(FrameCluster, Double3)"/>).
        /// The anchor is read in the frame's own coordinates: composed from the local poses when it stands under the
        /// frame's root, through the frame's drawn pose otherwise (a crew member in a ship's frame on the planet). One
        /// outside the frame's container (a camera in orbit around a planet's frame) moves nothing: what it sees of the
        /// frame is far enough away that a float's spacing at the origin does not show. Nor does an anchor inside a frame
        /// that is simulating, whose position is not a drawn one. With <see cref="PhysicsFrame.UseRenderOrigin"/> off the
        /// origin goes back to the frame's own.
        /// </summary>
        private static void FollowAnchor(PhysicsFrame frame)
        {
            var cluster = frame.Cluster;
            if (!frame.UseRenderOrigin)
            {
                if (cluster.Origin != Double3.Zero) ShiftOrigin(cluster, Double3.Zero);
                return;
            }
            var anchor = ActiveRenderAnchor;
            if (anchor == null) return;
            Double3 local;
            if (IsUnder(anchor, cluster.Root)) local = frame.PointOf(anchor, Vector3.zero);
            else if (_simulating != null && _simulating.Cluster.Root != null && IsUnder(anchor, _simulating.Cluster.Root)) return;
            else
            {
                // The anchor stands in the scene as the last pass posed it: read in the scope's space, then in the frame (D31).
                local = frame.ScopeToLocalPrecise(SceneToScopeOf(frame, Double3.From(anchor.position)));
                if (!Inside(frame.Owner, local)) return;
            }
            // The frame a client holds keeps its origin by the client's own rule (D31); every other by the worker's (D29).
            bool held = _inPass ? frame == _heldNow : frame == ClientScene.HeldFrame;
            if (held ? NextOrigin(frame.Cluster, local, ClientScene.OriginShiftThreshold, ClientScene.OriginShiftStep, out var origin)
                     : NextOrigin(frame, local, out origin))
            {
                ClientOriginMoves++;
                ShiftOrigin(cluster, origin);
            }
        }

        /// <summary>Whether a frame-local point is inside the frame's container (its size about its centre; an unsized container holds everything).</summary>
        private static bool Inside(Container owner, Double3 local)
        {
            var size = owner.Size;
            if (size.x <= 0f || size.y <= 0f || size.z <= 0f) return true;
            var c = owner.Center;
            return Math.Abs(local.X - c.x) <= size.x * 0.5 && Math.Abs(local.Y - c.y) <= size.y * 0.5 && Math.Abs(local.Z - c.z) <= size.z * 0.5;
        }

        internal static bool IsUnder(Transform t, Transform root)
        {
            int hops = 0;
            for (var p = t != null ? t.parent : null; p != null && hops < 256; p = p.parent, hops++)
                if (p == root) return true;
            return false;
        }

        /// <summary>
        /// Where <paramref name="owner"/> (a frame's carrier) stands in its scope's own space (D31). A carrier standing in
        /// another frame (a ship on a planet) is composed in double from its frame-local pose in that frame, through that
        /// frame's pose in the scope worked out earlier in the pass: Unity's own <c>position</c> would add its offset in its
        /// chunk to the chunk's offset (200 km on a planet) in float first, and round by a centimetre, differently every
        /// frame as it moves. A carrier in the scope's own space is read there (<see cref="ClientScene.ScopePoseOf"/>).
        /// </summary>
        private static void ScopePoseOfOwner(Container owner, out Double3 position, out Quaternion rotation)
        {
            var t = owner.transform;
            var outer = owner.Space != null ? owner.Space.Frame : null;
            if (outer != null && outer._scoped && (outer != _simulating || outer == ClientScene.HeldFrame) && outer.Cluster.Root != null && IsUnder(t, outer.Cluster.Root))
            {
                position = outer.LocalToScopePrecise(outer.PointOf(t, Vector3.zero));
                rotation = outer._scopeRotation * RotationIn(t, outer.Cluster.Root);
                return;
            }
            if (outer != null) { t.GetPositionAndRotation(out var p, out rotation); position = Double3.From(p); return; }
            ClientScene.ScopePoseOf(t, out position, out rotation);
        }

        /// <summary>A point of the scene in the scope's own space of <paramref name="frame"/>: through the held frame when the frame is of the scope the scene is posed for.</summary>
        private static Double3 SceneToScopeOf(PhysicsFrame frame, Double3 scene) =>
            ClientScene.Holding && frame.Owner != null && frame.Owner.InstanceId == ClientScene.HeldScope ? ClientScene.SceneToScope(scene) : scene;

        /// <summary>
        /// <paramref name="local"/>, a point in <paramref name="t"/>'s local coordinates, in <paramref name="root"/>'s, composed in
        /// double from the local poses in between: the same wherever the root stands (posed for drawing or for simulation).
        /// </summary>
        internal static Double3 PointIn(Transform t, Vector3 local, Transform root)
        {
            var p = Double3.From(local);
            int hops = 0;
            for (var x = t; x != null && x != root && hops < 256; x = x.parent, hops++)
            {
                var s = x.localScale;
                p = Rotate(x.localRotation, new Double3(p.X * s.x, p.Y * s.y, p.Z * s.z)) + x.localPosition;
            }
            return p;
        }

        /// <summary>
        /// <paramref name="t"/>'s rotation in <paramref name="root"/>'s local coordinates, composed in double from the local
        /// rotations in between: the same wherever the root stands. Read through the scene (<c>Inverse(root.rotation) *
        /// t.rotation</c>) it carries a float's noise that changes whenever either is written again, which a frame's
        /// 200 km origin turns into centimetres (D31).
        /// </summary>
        internal static Quaternion RotationIn(Transform t, Transform root)
        {
            double w = 1, x = 0, y = 0, z = 0;
            int hops = 0;
            for (var p = t; p != null && p != root && hops < 256; p = p.parent, hops++)
            {
                var q = p.localRotation;
                // q * (w, x, y, z), in double.
                double nw = q.w * w - q.x * x - q.y * y - q.z * z;
                double nx = q.w * x + q.x * w + q.y * z - q.z * y;
                double ny = q.w * y - q.x * z + q.y * w + q.z * x;
                double nz = q.w * z + q.x * y - q.y * x + q.z * w;
                w = nw; x = nx; y = ny; z = nz;
            }
            double m = Math.Sqrt(w * w + x * x + y * y + z * z);
            if (m < 1e-12) return Quaternion.identity;
            return new Quaternion((float)(x / m), (float)(y / m), (float)(z / m), (float)(w / m));
        }

        /// <summary>The inverse of <see cref="PointIn"/>: <paramref name="inRoot"/>, a point in <paramref name="root"/>'s local coordinates, in <paramref name="t"/>'s.</summary>
        internal static Vector3 PointFrom(Double3 inRoot, Transform t, Transform root)
        {
            var chain = new List<Transform>(8);
            for (var x = t; x != null && x != root && chain.Count < 256; x = x.parent) chain.Add(x);
            var p = inRoot;
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var x = chain[i];
                var s = x.localScale;
                p = Rotate(Quaternion.Inverse(x.localRotation), p - x.localPosition);
                p = new Double3(p.X / s.x, p.Y / s.y, p.Z / s.z);
            }
            return p.ToVector3();
        }

        /// <summary><paramref name="t"/>'s position in <paramref name="root"/>'s local coordinates, composed in double from the local poses in between.</summary>
        internal static Double3 LocalIn(Transform t, Transform root)
        {
            var p = Double3.Zero;
            int hops = 0;
            for (var x = t; x != null && x != root && hops < 256; x = x.parent, hops++)
            {
                var s = x.localScale;
                p = Rotate(x.localRotation, new Double3(p.X * s.x, p.Y * s.y, p.Z * s.z)) + x.localPosition;
            }
            return p;
        }

        // ---- drawing (D25, D29)

        /// <summary>
        /// No longer used (NEB-509): a client's frame members carry the frame's origin, as a worker's do, so nothing is
        /// moved under a frame while cameras draw (<c>docs/frame-clusters.md</c> D29). Setting it does nothing.
        /// </summary>
        [Obsolete("A client's frame members carry the frame's origin, so nothing under a frame moves while cameras draw (docs/frame-clusters.md D29). This does nothing.")]
        public static bool ShiftChildrenWhileDrawing = true;

        private static bool _drawing, _hooked;

        /// <summary>Whether cameras are drawing right now: the scene's render origin and the drawn scopes hold (between <see cref="BeginDrawing()"/> and <see cref="EndDrawing"/>).</summary>
        internal static bool Drawing => _drawing;

        /// <summary>Whether the camera callbacks that move frames and the scene for drawing are installed.</summary>
        internal static bool DrawHooksInstalled => _hooked;

        internal static void InstallDrawHooks()
        {
            if (_hooked) return;
            _hooked = true;
            // A scriptable render pipeline draws every camera of a frame inside one context; the built-in pipeline culls
            // and renders each camera. Either way the shift holds only while a camera draws.
            RenderPipelineManager.beginContextRendering += OnBeginContext;
            RenderPipelineManager.endContextRendering += OnEndContext;
            Camera.onPreCull += OnPreCull;
            Camera.onPostRender += OnPostRender;
        }

        /// <summary>Take the draw hooks out again (tests).</summary>
        internal static void RemoveDrawHooks()
        {
            if (!_hooked) return;
            _hooked = false;
            RenderPipelineManager.beginContextRendering -= OnBeginContext;
            RenderPipelineManager.endContextRendering -= OnEndContext;
            Camera.onPreCull -= OnPreCull;
            Camera.onPostRender -= OnPostRender;
        }

        private static void OnBeginContext(ScriptableRenderContext context, List<Camera> cameras) => BeginDrawing(cameras);
        private static void OnEndContext(ScriptableRenderContext context, List<Camera> cameras) => EndDrawing();
        private static void OnPreCull(Camera camera) { OneCamera[0] = camera; BeginDrawing(OneCamera); }
        private static void OnPostRender(Camera camera) => EndDrawing();

        /// <summary>
        /// Cameras start drawing: a frame held at its simulation pose goes back to its drawn pose, and the drawn scopes
        /// are posed (portals D41). Nothing under a frame moves (D29). Does nothing when already drawing or on a worker.
        /// </summary>
        internal static void BeginDrawing() => BeginDrawing(null);

        /// <summary>
        /// <see cref="BeginDrawing()"/> for <paramref name="cameras"/>, with the scene's render origin
        /// (<see cref="SceneRenderOrigin"/>) about the camera that leads them first.
        /// </summary>
        internal static void BeginDrawing(IReadOnlyList<Camera> cameras)
        {
            if (_drawing || !RendersFrames) return;
            using var marker = NebulaMarkers.DrawBegin.Auto();
            // A frame left at its simulation pose by a prediction step is drawn where it belongs (NEB-445). Drawing
            // queries nothing, so no sync is needed.
            if (_held) Unhold(false);
            _drawing = true;
            // The scene first, so a game placing its camera in SceneRenderOrigin.Shifted still reads frame-local poses.
            bool withCameras = cameras != null && cameras.Count > 0;
            if (withCameras) SceneRenderOrigin.Begin(cameras, Frames, _simulating);
            // Every drawn scope that is not the anchor posed against it, and the cameras when the view is not the anchor (portals D41).
            DrawnScopes.Begin(cameras, SceneRenderOrigin.Offset);
            if (withCameras) SceneRenderOrigin.RaiseDrawing();
        }

        private static readonly Camera[] OneCamera = new Camera[1];

        /// <summary>Put back exactly everything <see cref="BeginDrawing()"/> moved (the drawn scopes, the scene). Called as cameras finish drawing.</summary>
        internal static void EndDrawing()
        {
            if (!_drawing) return;
            using var marker = NebulaMarkers.DrawEnd.Auto();
            _drawing = false;
            DrawnScopes.End();
            SceneRenderOrigin.End();
            OneCamera[0] = null;
        }

        /// <summary>
        /// <paramref name="v"/> turned by the float rotation <paramref name="q"/>, in double. The quaternion is normalised
        /// in double first: a float one is a few 1e-8 off unit length, which would scale 200 km by a centimetre.
        /// </summary>
        internal static Double3 Rotate(Quaternion q, Double3 v) => PortalGeometry.Rotate(q, v);

        /// <summary>
        /// Client: put <paramref name="space"/>'s frame at its simulation pose for a prediction step, so the predicted
        /// pawn simulates exactly as its worker does (D11): the pivot at the identity, the root at the identity under
        /// it, the members about the frame's floating origin as they always are (D29). Pair with
        /// <see cref="EndSimulation()"/>. <see cref="BeginSimulation(Container, Transform)"/> first moves that origin near
        /// what is predicted.
        /// </summary>
        public static void BeginSimulation(Container space) => BeginSimulation(space, null);

        /// <summary>
        /// Client: <see cref="BeginSimulation(Container)"/> for <paramref name="predicted"/> (the pawn, or a vehicle the
        /// client drives), the frame's floating origin first following it by the worker's rule (D19,
        /// <see cref="NextOrigin"/>). A worker holds what it simulates far out in a large frame (a planet's ground, a
        /// few hundred kilometres from its centre) about an origin near it; at the frame's own coordinates floats are a
        /// centimetre or more apart, and a client predicting there drifted from its worker by centimetres every replay.
        /// The origin moves on the client's frame alone, as the worker's does (<see cref="ShiftOrigin(PhysicsFrame, Double3)"/>:
        /// the members are posed again about it and <see cref="PhysicsFrame.Shifted"/> is raised); what the client records
        /// is container-local, so no history moves, and <see cref="NetworkBehaviour.OnOriginShifted"/> is not raised. The
        /// origin is usually already near what is predicted: drawing keeps it near the render anchor (D29). The pivot goes
        /// to the identity, so the members' simulation poses are exact.
        /// <para>
        /// Moving a frame's pivot moves every collider under it, and the sync that follows rewrites each one, so its cost
        /// grows with everything loaded in the frame (NEB-445). A frame still at its simulation pose for the same origin,
        /// held there by <see cref="EndSimulation(bool)"/>, is not moved again; nor is any transform already where it goes.
        /// </para>
        /// </summary>
        public static void BeginSimulation(Container space, Transform predicted)
        {
            if (!RendersFrames) return;
            EndDrawing();
            var frame = space != null ? space.Frame : null;
            // Another frame held at its simulation pose goes back to its render pose first: one frame simulates at a time.
            if (_held && _simulating != frame) Unhold(false);
            _held = false;
            _simulating = frame;
            if (frame == null || frame.Cluster.Root == null)
            {
                Physics.SyncTransforms();
                return;
            }
            if (frame.Pivot != null && frame.Cluster.Root.parent == frame.Pivot)
            {
                SetPose(frame.Pivot, Vector3.zero, Quaternion.identity, Vector3.one);
                SetLocalPose(frame.Cluster.Root, Vector3.zero, Quaternion.identity, Vector3.one);
            }
            else SetPose(frame.Cluster.Root, Vector3.zero, Quaternion.identity, Vector3.one);
            // At the simulation pose already, so the shift's own sync is the step's.
            if (predicted != null && frame.UseRenderOrigin && (frame == ClientScene.HeldFrame
                    ? NextOrigin(frame.Cluster, LocalPositionIn(frame, predicted), ClientScene.OriginShiftThreshold, ClientScene.OriginShiftStep, out var origin)
                    : NextOrigin(frame, LocalPositionIn(frame, predicted), out origin)))
            {
                ClientOriginMoves++;
                ShiftOrigin(frame.Cluster, origin);
                // The render anchor may not have caught up yet (a camera placed in LateUpdate after a teleport): this
                // frame's pose does not move the origin back to it (NEB-519).
                _followHeld = true;
            }
            Physics.SyncTransforms();
        }

        /// <summary>
        /// <paramref name="t"/>'s position in <paramref name="frame"/>'s local coordinates, the same at either pose of the
        /// root: composed in double from the local poses in between when it hangs under the root, as a predicted entity
        /// does, and read through the root otherwise.
        /// </summary>
        private static Double3 LocalPositionIn(PhysicsFrame frame, Transform t) =>
            IsUnder(t, frame.Cluster.Root) ? frame.PointOf(t, Vector3.zero) : frame.Cluster.MemberOrigin + frame.Cluster.Root.InverseTransformPoint(t.position);

        /// <summary>Client: the prediction step is over; the frame goes back to its render pose.</summary>
        public static void EndSimulation() => EndSimulation(false);

        /// <summary>
        /// Client: the prediction step is over. With <paramref name="hold"/> false the frame goes back to its render pose,
        /// as <see cref="EndSimulation()"/>. With it true the frame stays at its simulation pose, and
        /// <see cref="InSimulationPose"/> stays true for it, until <see cref="ReleaseSimulationPose"/>,
        /// <see cref="PoseForRender()"/>, drawing, a step in another frame, or the start of the next <c>PreUpdate</c>
        /// (<see cref="HoldThroughFixedSteps"/>) puts it back (NEB-445). A client predicting
        /// several steps, or replaying several corrections, in a row holds the frame between them, so the frame is moved
        /// once for the batch instead of twice for each step; then releases it before anything else (game code, a ray
        /// from the camera) can expect the frame where it is drawn.
        /// </summary>
        public static void EndSimulation(bool hold)
        {
            var frame = _simulating;
            if (frame == null || !RendersFrames)
            {
                _simulating = null;
                _held = false;
                return;
            }
            if (hold)
            {
                _held = true;
                InstallReleaseHook();
                // What the step moved (the predicted entity) reaches the physics scene, as it did with the frame's return.
                Physics.SyncTransforms();
                return;
            }
            _held = true;
            Unhold();
        }

        /// <summary>
        /// Client: put a frame held at its simulation pose (<see cref="EndSimulation(bool)"/>) back at its render pose.
        /// Does nothing when no frame is held.
        /// </summary>
        public static void ReleaseSimulationPose()
        {
            if (_held && RendersFrames) Unhold();
        }

        /// <summary>
        /// Client: whether a frame held at its simulation pose by a prediction step in <c>FixedUpdate</c> stays there
        /// through the rest of the frame's fixed steps, and goes back to its render pose once, as the frame's
        /// <c>PreUpdate</c> starts (NEB-445). A client whose frame rate is below its tick rate runs several fixed steps a
        /// frame, and each moved the frame twice. While held, scripts' <c>FixedUpdate</c> and the physics step see the
        /// predicting frame at its simulation pose (<see cref="InSimulationPose"/> is true for it): what they read and
        /// cast in the frame through its own objects agrees, but a ray from the camera does not meet the frame where it
        /// is drawn. Turn this off if your game casts into a frame in render coordinates during <c>FixedUpdate</c>; the
        /// frame then goes back after each <c>NebulaClient.FixedUpdate</c>. <c>Update</c>, <c>LateUpdate</c> and drawing
        /// see every frame at its render pose either way. While it is on, <c>NebulaClient</c> also replays a correction of
        /// its pawn in a frame in the next fixed step's hold instead of in <c>Update</c>, so a frame moves at most once
        /// into its simulation pose and once back each rendered frame, whatever the correction rate.
        /// </summary>
        public static bool HoldThroughFixedSteps = true;

        private static bool _releaseHooked;

        /// <summary>The player-loop system that releases a held frame before the frame's <c>Update</c>.</summary>
        private struct ReleaseHeldFrame { }

        /// <summary>Put the release of a held frame at the start of <c>PreUpdate</c>, once (it runs after the last fixed step).</summary>
        private static void InstallReleaseHook()
        {
            if (_releaseHooked) return;
            _releaseHooked = true;
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var phases = loop.subSystemList;
            if (phases == null) return;
            for (int i = 0; i < phases.Length; i++)
            {
                if (phases[i].type != typeof(PreUpdate)) continue;
                var list = phases[i].subSystemList ?? Array.Empty<PlayerLoopSystem>();
                foreach (var s in list) if (s.type == typeof(ReleaseHeldFrame)) return;
                var result = new PlayerLoopSystem[list.Length + 1];
                result[0] = new PlayerLoopSystem { type = typeof(ReleaseHeldFrame), updateDelegate = ReleaseSimulationPose };
                Array.Copy(list, 0, result, 1, list.Length);
                phases[i].subSystemList = result;
                loop.subSystemList = phases;
                PlayerLoop.SetPlayerLoop(loop);
                return;
            }
        }

        /// <summary>The held frame back at its render pose, and the physics scene told when <paramref name="sync"/>.</summary>
        private static void Unhold(bool sync = true)
        {
            var frame = _simulating;
            _simulating = null;
            _held = false;
            if (frame == null) return;
            // Back to the drawn pose about the origin the step used: the origin follows the render anchor only in the
            // per-frame pose, after the game has placed its camera (NEB-519).
            PoseForRender(frame, false);
            if (sync) Physics.SyncTransforms();
        }

        private static readonly Comparison<PhysicsFrame> ByDepth = (a, b) => SpaceDepth(a.Owner).CompareTo(SpaceDepth(b.Owner));

        private static int SpaceDepth(Container c)
        {
            int depth = 0;
            for (var s = c != null ? c.Space : null; s != null && depth <= ContainerRegistry.ChainBound; s = s.Space) depth++;
            return depth;
        }
    }
}
