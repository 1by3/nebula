using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Nebula.World;
using UnityEngine;

namespace Nebula
{
    /// <summary>
    /// The container graph of the loaded level: every static <see cref="Container"/>, indexed deterministically so
    /// all processes agree on indices, plus adjacency (adjacent = bounds touch or overlap), plus the dynamic
    /// containers currently carried by entities on this process, resolved by their carrier's net id, plus the
    /// runtime containers the game registered while the mesh runs, resolved by the id the game gave them.
    /// <para>Two ways to populate the static part: <see cref="Rebuild"/> scans the loaded scene and sorts by id
    /// (single-scene games), or <see cref="Load"/> takes an already ordered list built from a
    /// <see cref="WorldContainerManifest"/> (partitioned worlds), in which case lookups go through a grid of cells
    /// instead of a linear scan. Dynamic containers come and go with their carriers
    /// (<see cref="RegisterDynamic"/> / <see cref="UnregisterDynamic"/>, called by <see cref="NetworkIdentity"/> when an entity with a container on its root spawns and despawns).
    /// Runtime containers come and go with their control-plane lease (<see cref="RegisterRuntime"/> /
    /// <see cref="UnregisterRuntime"/>, called by every role from <see cref="SyncRuntime"/>); a world whose shape
    /// is decided at runtime (a chunked landscape) has no baked set at all and lives entirely in them.</para>
    /// </summary>
    public static class ContainerRegistry
    {
        /// <summary>
        /// Raised every time a container's recorded owner changes. A worker compares it between ticks to know when the
        /// entities it does not re-resolve on a tick (asleep, or between their updates) may have to follow a lease
        /// (<c>docs/server-owned-entities.md</c> §6), instead of asking every one of them every tick.
        /// </summary>
        internal static uint OwnershipVersion;
        /// <summary>Bumped when a box is registered or forgotten, or the runtime hash is rebuilt: what a remembered resolve (NebulaWorker) depends on besides the point and the moving boxes.</summary>
        internal static uint TopologyVersion;

        private static readonly List<Container> Containers = new List<Container>();
        private static readonly Dictionary<string, Container> ById = new Dictionary<string, Container>();
        private static Dictionary<Vector3Int, List<Container>> _grid;
        private static readonly List<Container> Candidates = new List<Container>();
        private static readonly List<Container> DynamicList = new List<Container>();
        private static readonly Dictionary<ulong, Container> DynamicByNetId = new Dictionary<ulong, Container>();
        // Carried containers move every tick, so they cannot live in the static grid. They get a coarse hash of
        // their own instead, rebuilt whenever the caches are refreshed (once per tick on a worker) and whenever one
        // is registered or forgotten. It is a broad phase only: every candidate is still tested against the exact
        // box. Footprints and queries are padded by a whole bucket, so a carrier that moves between the rebuild and
        // the query is still found - at 256 m buckets that is far more than anything moves in a tick.
        private static readonly Dictionary<Vector3Int, List<Container>> DynamicHash = new Dictionary<Vector3Int, List<Container>>();
        private static readonly List<Container> DynamicCandidates = new List<Container>();
        private static readonly HashSet<Container> DynamicSeen = new HashSet<Container>();
        /// <summary>
        /// Carried boxes too big to hash (more than <see cref="MaxHashedBuckets"/> buckets, such as a planet's), which
        /// every query returns as candidates instead of entering them into millions of buckets.
        /// </summary>
        private static readonly List<Container> OversizedDynamic = new List<Container>();
        private static bool _dynamicHashDirty = true;
        /// <summary>A box spanning more buckets than this is not entered into a hash bucket by bucket.</summary>
        private const long MaxHashedBuckets = 4096;
        /// <summary>Below this many carried containers the exact linear scan is cheaper than hashing them.</summary>
        private const int DynamicHashThreshold = 16;
        private static readonly List<NetworkIdentity> EntityScratch = new List<NetworkIdentity>();
        private struct PendingLease { public string WorkerId; public ushort WorkerIndex; public ulong Epoch; public string State; }
        /// <summary>Leases for dynamic or runtime containers that are not here yet, by container id; applied on registration.</summary>
        private static readonly Dictionary<string, PendingLease> PendingLeases = new Dictionary<string, PendingLease>();

        // Runtime containers: a flat list plus a coarse spatial hash, so a world of thousands of chunks still
        // resolves a point by visiting a handful of buckets. Buckets are keyed in the current frame; a box is
        // entered into every bucket it overlaps.
        private static readonly List<Container> RuntimeList = new List<Container>();
        private static readonly Dictionary<ulong, Container> RuntimeById = new Dictionary<ulong, Container>();
        private static readonly Dictionary<Vector3Int, List<Container>> RuntimeHash = new Dictionary<Vector3Int, List<Container>>();
        private static readonly List<Container> RuntimeCandidates = new List<Container>();
        private static readonly HashSet<Container> RuntimeSeen = new HashSet<Container>();
        private static readonly HashSet<ulong> RuntimeKeep = new HashSet<ulong>();
        private static readonly List<ulong> RuntimeScratchIds = new List<ulong>();
        private static Transform _runtimeRoot;
        /// <summary>The object every runtime container of a scope's own space hangs under (null until the first registers).</summary>
        internal static Transform RuntimeRoot => _runtimeRoot;
        // Runtime containers that move without being re-registered (fixed children of a carried container that has
        // no physics frame of its own) cannot live in the spatial hash: their boxes change every tick. They are few,
        // and scanned linearly like carried containers.
        private static readonly List<Container> MovingRuntime = new List<Container>();
        /// <summary>Runtime boxes that move on their own (fixed in a carrier): the resolve shortcut asks each of them (profiling).</summary>
        internal static int MovingRuntimeCount => MovingRuntime.Count;
        // Runtime containers fixed inside a physics frame (a planet's chunks: hundreds, and most of what stands
        // anywhere stands in one) are hashed per frame in the frame root's own coordinates, which never change
        // however the root is shifted on a worker or posed on a client. Keyed by the framed container, then by bucket.
        private static readonly Dictionary<Container, Dictionary<Vector3Int, List<Container>>> FrameHash = new Dictionary<Container, Dictionary<Vector3Int, List<Container>>>();
        private struct PendingChild { public ContainerPlacement Placement; public InstanceContainerInfo Instance; }
        /// <summary>Runtime rows whose parent is not resolvable here yet, by runtime id; registered when it arrives (D2).</summary>
        private static readonly Dictionary<ulong, PendingChild> PendingChildren = new Dictionary<ulong, PendingChild>();
        private static readonly List<ulong> PendingScratch = new List<ulong>();

        /// <summary>
        /// Upper bound on the length of any legitimate container chain (parents, carriers): every link is a registered
        /// container, so a chain longer than the registry holds has revisited one. What every chain walk is bounded by.
        /// </summary>
        internal static int ChainBound => Containers.Count + RuntimeList.Count + DynamicList.Count + 1;

        /// <summary>Runtime rows waiting for their parent to become resolvable on this process.</summary>
        public static int PendingRuntimeCount => PendingChildren.Count;

        /// <summary>
        /// Whether the runtime container <paramref name="runtimeId"/> has a row here held for a parent that is a carried
        /// container this process does not hold (a chunk of a grid hosted by a planet whose carrier this client has not
        /// been sent, <c>docs/container-tree.md</c> D22). Its content is that carrier's scope's, which arrives with the
        /// carrier once the process is in that scope.
        /// </summary>
        public static bool IsHeldForCarrier(ulong runtimeId) =>
            PendingChildren.TryGetValue(runtimeId, out var pending) && IsDynamicId(pending.Placement.ParentId);

        /// <summary>The parent a runtime row held here is waiting for (see <see cref="PendingRuntimeCount"/>); false when the row is not held.</summary>
        internal static bool TryGetHeldParent(ulong runtimeId, out string parentId)
        {
            parentId = PendingChildren.TryGetValue(runtimeId, out var pending) ? pending.Placement.ParentId : null;
            return parentId != null;
        }

        /// <summary>The ids of the runtime rows waiting for their parent (see <see cref="PendingRuntimeCount"/>).</summary>
        public static IEnumerable<ulong> PendingRuntimeIds => PendingChildren.Keys;

        /// <summary>The static containers, in wire order.</summary>
        public static IReadOnlyList<Container> All => Containers;
        public static int Count => Containers.Count;
        /// <summary>The dynamic containers present on this process (their carriers are resident here), in registration order.</summary>
        public static IReadOnlyList<Container> Dynamic => DynamicList;
        /// <summary>The runtime containers registered on this process, in registration order.</summary>
        public static IReadOnlyList<Container> Runtime => RuntimeList;
        /// <summary>A partitioned world's manifest is loaded: containers know their cell and lookups use the grid.</summary>
        public static bool IsGridded => _grid != null;
        /// <summary>
        /// Edge length, in meters, of the buckets runtime containers are hashed into. Set it before the first
        /// <see cref="RegisterRuntime"/> (a chunk size or a small multiple of it is right); changing it later rehashes.
        /// </summary>
        public static float RuntimeBucketSize
        {
            get => _runtimeBucketSize;
            set
            {
                value = Mathf.Max(1f, value);
                if (Mathf.Approximately(value, _runtimeBucketSize)) return;
                _runtimeBucketSize = value;
                RehashRuntime();
            }
        }
        private static float _runtimeBucketSize = 256f;

        public static event Action Rebuilt;
        /// <summary>Raised after a batch of leases was applied (the worker and client do this whenever the control plane changes).</summary>
        public static event Action LeasesChanged;
        /// <summary>A dynamic container became resolvable here (its carrier spawned). Messages that were waiting for it can be applied.</summary>
        public static event Action<Container> DynamicRegistered;
        /// <summary>A dynamic container is about to go (its carrier is despawning). Its contents are moved to the container around it right after.</summary>
        public static event Action<Container> DynamicUnregistering;
        /// <summary>A runtime container became resolvable here. The game loads whatever content belongs in that box (terrain, colliders, visuals).</summary>
        public static event Action<Container> RuntimeRegistered;
        /// <summary>A runtime container is about to go. The game unloads its content; entities still inside are moved to the container around them right after.</summary>
        public static event Action<Container> RuntimeUnregistering;

        /// <summary>
        /// How a worker index maps to a worker id, for the derived ownership of dynamic containers
        /// (<see cref="Container.OwnerWorkerId"/>). The worker installs one that knows its peers; elsewhere the
        /// default only recognises this process's own worker id.
        /// </summary>
        public static Func<ushort, string> WorkerIdByIndex = index => NebulaRuntime.IsServer && index == NebulaRuntime.LocalWorkerIndex ? NebulaRuntime.LocalWorkerId : "";

        /// <summary>
        /// Forget everything, subscribers included, without touching any object: a new play session is starting in
        /// an Editor that did not reload the domain, and whatever is still referenced here was destroyed with the
        /// previous one (see <see cref="NebulaStatics"/>).
        /// </summary>
        internal static void ResetForNewSession()
        {
            Containers.Clear();
            ById.Clear();
            _grid = null;
            DynamicList.Clear();
            DynamicByNetId.Clear();
            DynamicHash.Clear();
            OversizedDynamic.Clear();
            _dynamicHashDirty = true;
            PendingLeases.Clear();
            RuntimeList.Clear();
            RuntimeById.Clear();
            RuntimeHash.Clear();
            MovingRuntime.Clear();
            FrameHash.Clear();
            PendingChildren.Clear();
            _runtimeRoot = null;
            Rebuilt = null;
            LeasesChanged = null;
            DynamicRegistered = null;
            DynamicUnregistering = null;
            RuntimeRegistered = null;
            RuntimeUnregistering = null;
            RuntimeBoundsInFrame = null;
            RuntimeClaims = null;
            InstancePoses.Clear();
            WorkerIdByIndex = index => NebulaRuntime.IsServer && index == NebulaRuntime.LocalWorkerIndex ? NebulaRuntime.LocalWorkerId : "";
        }

        /// <summary>Scan the loaded scene(s) for static containers and index them by id. Containers carried by entities (on an entity's root, <see cref="Container.IsEntityObject"/>) and runtime containers are skipped.</summary>
        public static void Rebuild()
        {
            var found = UnityEngine.Object.FindObjectsByType<Container>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(c => !Container.IsEntityObject(c.gameObject) && !c.IsRuntime)
                .OrderBy(c => c.ContainerId, StringComparer.Ordinal)
                .ToList();
            Load(found, gridded: false);
        }

        /// <summary>
        /// Index <paramref name="ordered"/> as given (position = wire index). With <paramref name="gridded"/> every
        /// container must carry its <see cref="Container.Cell"/>; adjacency is then only tested between containers
        /// of neighboring cells and <see cref="Find"/> only visits the cells around the point. Dynamic and runtime
        /// containers registered earlier are forgotten: this is a boot-time operation.
        /// </summary>
        public static void Load(IList<Container> ordered, bool gridded)
        {
            UnregisterAllRuntime();
            for (int i = 0; i < Containers.Count; i++) if (Containers[i] != null && Containers[i].Frame != null) PhysicsFrames.Release(Containers[i]);
            PendingChildren.Clear(); // children detached above wait for parents that are not coming back
            MovingRuntime.Clear();
            FrameHash.Clear();
            for (int i = 0; i < DynamicList.Count; i++) PhysicsFrames.Release(DynamicList[i]);
            Containers.Clear();
            ById.Clear();
            DynamicList.Clear();
            DynamicByNetId.Clear();
            DynamicHash.Clear();
            OversizedDynamic.Clear();
            _dynamicHashDirty = true;
            PendingLeases.Clear();
            _grid = gridded ? new Dictionary<Vector3Int, List<Container>>() : null;
            for (int i = 0; i < ordered.Count; i++)
            {
                var c = ordered[i];
                if (ById.ContainsKey(c.ContainerId))
                    throw new InvalidOperationException($"Duplicate container id '{c.ContainerId}'");
                c.Index = (ushort)i;
                c.IsDynamic = false;
                c.IsRuntime = false;
                c.RuntimeId = 0;
                c.Carrier = null;
                c.FixedParent = null;
                c.FixedChildren.Clear();
                c.RefreshCache();
                c.Neighbors.Clear();
                Containers.Add(c);
                TopologyVersion++;
                ById[c.ContainerId] = c;
                if (_grid != null)
                {
                    if (!_grid.TryGetValue(c.Cell, out var list)) _grid[c.Cell] = list = new List<Container>();
                    list.Add(c);
                }
            }
            const float touch = 0.05f;
            for (int i = 0; i < Containers.Count; i++)
            {
                var ci = Containers[i];
                var a = ci.WorldBounds;
                a.Expand(touch);
                if (_grid == null)
                {
                    for (int j = 0; j < Containers.Count; j++)
                    {
                        if (i == j) continue;
                        if (a.Intersects(Containers[j].WorldBounds)) ci.Neighbors.Add(Containers[j]);
                    }
                }
                else
                {
                    CollectAround(ci.Cell, Candidates);
                    foreach (var cj in Candidates)
                    {
                        if (cj == ci) continue;
                        if (a.Intersects(cj.WorldBounds)) ci.Neighbors.Add(cj);
                    }
                }
            }
            AssignBakedParents();
            CreateBakedFrames();
            Rebuilt?.Invoke();
        }

        /// <summary>
        /// A baked container with a physics frame of its own gets it now, and its baked children move under the frame
        /// root keeping their pose relative to it: from here on they live in its frame (docs/container-tree.md §3).
        /// </summary>
        private static void CreateBakedFrames()
        {
            for (int i = 0; i < Containers.Count; i++)
            {
                var c = Containers[i];
                if (!c.OwnPhysicsFrame) continue;
                var frame = PhysicsFrames.Create(c);
                if (frame == null) continue;
                foreach (var child in c.FixedChildren)
                {
                    var local = c.transform.InverseTransformPoint(child.transform.position);
                    var rotation = Quaternion.Inverse(c.transform.rotation) * child.transform.rotation;
                    child.transform.SetParent(null, true);
                    // A member of the frame at its frame-local pose (docs/frame-clusters.md D1).
                    frame.Attach(child.transform, Double3.From(local), rotation);
                    child.RefreshCache();
                }
            }
        }

        /// <summary>
        /// The baked tree (docs/container-tree.md D2): every baked container's parent is the smallest baked box of its
        /// own scope that encloses it. Enclosing boxes always touch, so the candidates are the neighbours computed
        /// above. The boxes are identical on every process, so every process builds the same tree.
        /// </summary>
        private static void AssignBakedParents()
        {
            // Scopes first, while every box is still a root: a scope is read through the parent chain afterwards.
            var scopes = new ulong[Containers.Count];
            for (int i = 0; i < Containers.Count; i++) scopes[i] = Containers[i].Instance?.InstanceId ?? 0UL;
            var indexOf = new Dictionary<Container, int>(Containers.Count);
            for (int i = 0; i < Containers.Count; i++) indexOf[Containers[i]] = i;
            for (int i = 0; i < Containers.Count; i++)
            {
                var c = Containers[i];
                Container best = null;
                float bestVolume = float.MaxValue;
                foreach (var n in c.Neighbors)
                {
                    if (!indexOf.TryGetValue(n, out int j) || scopes[j] != scopes[i]) continue;
                    if (!n.Encloses(c) || n.Volume >= bestVolume) continue;
                    best = n;
                    bestVolume = n.Volume;
                }
                c.FixedParent = best;
            }
            foreach (var c in Containers) if (c.FixedParent != null) c.FixedParent.FixedChildren.Add(c);
        }

        /// <summary>Containers of <paramref name="cell"/> and the 26 cells around it.</summary>
        private static void CollectAround(Vector3Int cell, List<Container> result)
        {
            result.Clear();
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                        if (_grid.TryGetValue(new Vector3Int(cell.x + x, cell.y + y, cell.z + z), out var list)) result.AddRange(list);
        }

        /// <summary>
        /// Every container whose box overlaps <paramref name="box"/>, appended to <paramref name="result"/>
        /// (cleared first). This is the query interest management uses to resolve a region to its owning workers,
        /// so it must never walk the whole world: a gridded world is answered from the cell grid, a
        /// runtime world from the spatial hash, and only the dynamic list — which is small by construction — is
        /// scanned linearly. An ungridded static set is scanned linearly too, which is bounded because an
        /// ungridded world is a handful of hand-placed containers.
        /// </summary>
        public static void Overlapping(Bounds box, List<Container> result, ulong instanceId = 0)
        {
            result.Clear();
            if (_grid != null)
            {
                var min = WorldOrigin.CellOf(box.min);
                var max = WorldOrigin.CellOf(box.max);
                for (int x = min.x - 1; x <= max.x + 1; x++)
                    for (int y = min.y - 1; y <= max.y + 1; y++)
                        for (int z = min.z - 1; z <= max.z + 1; z++)
                        {
                            if (!_grid.TryGetValue(new Vector3Int(x, y, z), out var list)) continue;
                            for (int i = 0; i < list.Count; i++)
                                if (list[i].InstanceId == instanceId && box.Intersects(list[i].WorldBounds) && !result.Contains(list[i])) result.Add(list[i]);
                        }
            }
            else
            {
                for (int i = 0; i < Containers.Count; i++)
                    if (Containers[i].InstanceId == instanceId && box.Intersects(Containers[i].WorldBounds)) result.Add(Containers[i]);
            }
            if (RuntimeList.Count > 0)
            {
                CollectRuntimeIn(box, RuntimeCandidates);
                for (int i = 0; i < RuntimeCandidates.Count; i++)
                    if (RuntimeCandidates[i].InstanceId == instanceId && box.Intersects(RuntimeCandidates[i].WorldBounds)) result.Add(RuntimeCandidates[i]);
            }
            for (int i = 0; i < DynamicList.Count; i++)
                if (DynamicList[i].InstanceId == instanceId && box.Intersects(DynamicList[i].WorldBounds)) result.Add(DynamicList[i]);
        }

        /// <summary>Containers whose cell is <paramref name="cell"/> (the cell container and its nested ones). Empty when not gridded.</summary>
        public static IReadOnlyList<Container> InCell(Vector3Int cell)
        {
            return _grid != null && _grid.TryGetValue(cell, out var list) ? list : (IReadOnlyList<Container>)Array.Empty<Container>();
        }

        /// <summary>The static container with this wire index, or null (also null for <see cref="ContainerRef.DynamicIndex"/> and <see cref="ContainerRef.RuntimeIndex"/>: use <see cref="Resolve(ContainerRef)"/>).</summary>
        public static Container Get(ushort index) => index < Containers.Count ? Containers[index] : null;

        /// <summary>The container a wire reference names, static, dynamic or runtime, or null when it is not known on this process (a dynamic container whose carrier has not arrived yet, a runtime container whose lease has not).</summary>
        public static Container Resolve(ContainerRef r)
        {
            if (r.IsDynamic) return DynamicByNetId.TryGetValue(r.NetId, out var c) ? c : null;
            if (r.IsRuntime) return RuntimeById.TryGetValue(r.NetId, out var rt) ? rt : null;
            return Get(r.Index);
        }

        /// <summary>The dynamic container carried by entity <paramref name="carrierNetId"/>, or null.</summary>
        public static Container FindDynamic(ulong carrierNetId) => DynamicByNetId.TryGetValue(carrierNetId, out var c) ? c : null;

        /// <summary>Re-read every container's transform (the worker does this once per tick; see <see cref="Container.RefreshCache"/>).</summary>
        public static void RefreshCaches()
        {
            for (int i = 0; i < Containers.Count; i++) Containers[i].RefreshCache();
            for (int i = 0; i < RuntimeList.Count; i++) RuntimeList[i].RefreshCache();
            for (int i = 0; i < DynamicList.Count; i++) DynamicList[i].RefreshCache();
            _dynamicHashDirty = true; // the boxes just moved: the broad phase is rebuilt on the next query
        }

        /// <summary>
        /// <see cref="RefreshCaches"/> for the boxes that can have moved since the last tick: carried containers and
        /// what is fixed in them. A box fixed inside a physics frame moves only with the frame's root, which is
        /// refreshed where it is shifted; it is read again on first use in a frame anyway (<see cref="Container.WorldBounds"/>),
        /// so the eager read is spared for the hundreds of chunks nobody stands in this tick.
        /// </summary>
        public static void RefreshMovingCaches()
        {
            for (int i = 0; i < RuntimeList.Count; i++)
            {
                var c = RuntimeList[i];
                if (c != null && c.FixedParent != null && !c.FixedInFrame) c.RefreshCache();
            }
            for (int i = 0; i < DynamicList.Count; i++) DynamicList[i].RefreshCache();
            _dynamicHashDirty = true;
        }

        /// <summary>A physics frame was created or released: what is fixed under it is hashed in its coordinates from now on, or no longer.</summary>
        internal static void FrameChanged()
        {
            if (RuntimeList.Count > 0) RehashRuntime();
        }

        /// <summary>The static or runtime container with this id, or the dynamic container currently registered under it (<c>label#netId</c>), or null.</summary>
        public static Container FindById(string id)
        {
            if (id == null) return null;
            if (ById.TryGetValue(id, out var c)) return c;
            for (int i = 0; i < DynamicList.Count; i++) if (DynamicList[i].ContainerId == id) return DynamicList[i];
            return null;
        }

        /// <summary>Whether a container id names a dynamic container (<c>label#netId</c>): static ids never contain '#'.</summary>
        public static bool IsDynamicId(string id) => id != null && id.IndexOf('#') >= 0;

        /// <summary>The carrier net id a dynamic container id names, or 0.</summary>
        public static ulong CarrierNetIdOf(string id)
        {
            int hash = id != null ? id.LastIndexOf('#') : -1;
            return hash >= 0 && ulong.TryParse(id.Substring(hash + 1), out var netId) ? netId : 0;
        }

        // ---------------------------------------------------------------------------------------- dynamic containers

        /// <summary>
        /// Make <paramref name="container"/> the dynamic container carried by <paramref name="carrier"/>, resolvable
        /// by the carrier's net id from now on. <see cref="NetworkIdentity"/> calls this when an entity with a container
        /// on its root spawns on any process; game code does not normally need to. The authored <see cref="Container.ContainerId"/> becomes
        /// a label: the runtime id is <c>label#netId</c>, unique across the mesh.
        /// </summary>
        public static void RegisterDynamic(Container container, NetworkIdentity carrier)
        {
            if (container == null || carrier == null) throw new ArgumentNullException(container == null ? nameof(container) : nameof(carrier));
            if (carrier.NetId == 0) { NebulaLog.Error($"dynamic container on '{carrier.name}' registered before the entity has a net id; ignored"); return; }
            if (container.IsDynamic && container.Carrier == carrier && DynamicByNetId.TryGetValue(carrier.NetId, out var same) && same == container) return;
            if (DynamicByNetId.TryGetValue(carrier.NetId, out var existing) && existing != container)
            {
                NebulaLog.Warn($"entity #{carrier.NetId} already carries container '{existing.ContainerId}'; replacing it");
                UnregisterDynamic(existing);
            }
            string label = string.IsNullOrEmpty(container.ContainerId) || container.ContainerId == "container" ? carrier.name.Replace("(Clone)", "").Trim() : container.ContainerId;
            int hash = label.IndexOf('#');
            if (hash >= 0) label = label.Substring(0, hash);
            container.ContainerId = $"{label}#{carrier.NetId}";
            container.IsDynamic = true;
            container.Carrier = carrier;
            container.Index = ContainerRef.DynamicIndex;
            container.Neighbors.Clear();
            container.RefreshCache();
            DynamicList.Add(container);
            TopologyVersion++;
            DynamicByNetId[carrier.NetId] = container;
            _dynamicHashDirty = true;
            if (container.OwnPhysicsFrame) PhysicsFrames.Create(container);
            if (PendingLeases.TryGetValue(container.ContainerId, out var lease))
            {
                PendingLeases.Remove(container.ContainerId);
                ApplyLease(container.ContainerId, lease.WorkerId, lease.WorkerIndex, lease.Epoch, lease.State);
            }
            DynamicRegistered?.Invoke(container);
            RegisterPendingChildrenOf(container.ContainerId);
        }

        /// <summary>
        /// Forget a dynamic container. Whatever is still inside it is moved to the container around it (resolved
        /// from each entity's world position, ignoring the departing box, among the boxes of the box's own scope) and
        /// re-parented, so a client destroying a despawned ship does not take the passengers' objects with it. The
        /// authority decides what actually happens to them on the next tick; despawn the contents first if they
        /// should not survive the carrier.
        /// </summary>
        public static void UnregisterDynamic(Container container)
        {
            if (container == null || !container.IsDynamic) return;
            // Read while the box is still registered: its scope is found through the carrier chain.
            ulong scope = container.InstanceId;
            ulong netId = container.CarrierNetId;
            if (!DynamicList.Remove(container)) return;
            TopologyVersion++;
            _dynamicHashDirty = true;
            if (netId != 0 && DynamicByNetId.TryGetValue(netId, out var same) && same == container) DynamicByNetId.Remove(netId);
            DynamicUnregistering?.Invoke(container);
            DetachChildren(container);
            EvacuateEntities(container, scope);
            PhysicsFrames.Release(container);
            PendingLeases.Remove(container.ContainerId);
            container.IsDynamic = false;
            container.Carrier = null;
            container.Index = ushort.MaxValue;
            container.LeaseState = "";
            container.OwnerWorkerId = "";
            container.OwnerWorkerIndex = ushort.MaxValue;
        }

        /// <summary>
        /// Move every entity still inside <paramref name="container"/> to the container around it, ignoring the
        /// departing box and looking only among the boxes of <paramref name="scope"/>, the departing box's own: the
        /// smallest one holding the entity, or the scope's nearest box when none does. An entity in an instance or a
        /// scoped grid never lands in a public container this way, however close one is; crossing a scope is
        /// <see cref="Portal"/>'s job.
        /// </summary>
        private static void EvacuateEntities(Container container, ulong scope)
        {
            EntityScratch.Clear();
            EntityScratch.AddRange(container.Entities);
            foreach (var e in EntityScratch)
            {
                if (e == null) continue;
                // Looked up in the space the box itself lives in: an entity inside a frame is in frame-local
                // coordinates, and leaves them for the space around the frame (SetContainer converts the pose).
                var position = e.transform.position;
                var space = container.InnerSpace;
                // (A box destroyed without being unregistered has no transform left to convert through.)
                if (space != container.Space && !PhysicsFrames.RendersFrames && container != null) position = PhysicsFrames.Convert(position, space, container.Space);
                var outer = FindInSpace(position, container, scope, e, container.Space) ?? Find(position, container, scope, e);
                if (outer == container) outer = null;
                e.SetContainer(outer);
            }
            container.Entities.Clear();
        }

        // ---------------------------------------------------------------------------------------- runtime containers

        /// <summary>Prefix of a runtime container's string id (<c>rt_&lt;id&gt;</c>), the form leases and persistence records use.</summary>
        public const string RuntimeIdPrefix = "rt_";

        /// <summary>The string id a runtime container registered as <paramref name="id"/> has: <c>rt_&lt;id&gt;</c>.</summary>
        public static string RuntimeContainerId(ulong id) => RuntimeIdPrefix + id.ToString(CultureInfo.InvariantCulture);

        /// <summary>Whether a container id names a runtime container (<c>rt_&lt;id&gt;</c>).</summary>
        public static bool IsRuntimeId(string id) => TryParseRuntimeId(id, out _);

        /// <summary>The 64-bit id a runtime container id (<c>rt_&lt;id&gt;</c>) names.</summary>
        public static bool TryParseRuntimeId(string id, out ulong runtimeId)
        {
            runtimeId = 0;
            if (id == null || id.Length <= RuntimeIdPrefix.Length || !id.StartsWith(RuntimeIdPrefix, StringComparison.Ordinal)) return false;
            // Read in place (as ulong.TryParse with NumberStyles.None, without the substring): the worker asks for every lease row it walks.
            ulong v = 0;
            for (int i = RuntimeIdPrefix.Length; i < id.Length; i++)
            {
                int d = id[i] - '0';
                if (d < 0 || d > 9) return false;
                if (v > (ulong.MaxValue - (ulong)d) / 10UL) return false;
                v = v * 10UL + (ulong)d;
            }
            runtimeId = v;
            return true;
        }

        /// <summary>The runtime container registered as <paramref name="id"/> on this process, or null.</summary>
        public static Container GetRuntime(ulong id) => RuntimeById.TryGetValue(id, out var c) ? c : null;

        /// <summary>
        /// Optional mapping from a public runtime container's stable ID to bounds in the current origin frame.
        /// Called during registration and origin shifts. Calculate the center from precise coordinates before
        /// converting to floats. Origin shifts use only the returned center; container sizes remain unchanged.
        /// Clear this callback when its world unloads. It is reset when a new play session starts.
        /// </summary>
        public static Func<ulong, Bounds, Bounds> RuntimeBoundsInFrame { get; set; }

        /// <summary>
        /// Optional say over whether a runtime container placed inside another (a chunk of a hosted grid,
        /// <c>docs/container-tree.md</c> D22) holds a point that its box holds: given the container and the point in its
        /// space, false keeps the container out of resolution (D3) for that point. A grid whose cells' boxes overlap,
        /// such as a curved surface's, decides membership by the cell instead of the box. Null, or true, keeps the box's
        /// answer. <see cref="Nebula.World.NebulaChunks"/> installs it. Reset when a new play session starts.
        /// </summary>
        public static Func<Container, Vector3, bool> RuntimeClaims { get; set; }

        /// <summary>
        /// Register a static box that is not in the baked set, named by a 64-bit id the game chose (a chunk
        /// coordinate hash, a plot number) and axis-aligned in this process's frame. Legal at any time after boot,
        /// on any role; every process that should resolve the container has to register it under the same id with
        /// the same box, which is what <see cref="SyncRuntime"/> does from the control-plane leases. Registering an
        /// id that is already here returns the existing container (its box is updated if it changed). Adjacency to
        /// baked and runtime containers whose boxes touch is computed at once, so ghosting and handover across the
        /// seam work like between baked containers.
        /// </summary>
        public static Container RegisterRuntime(ulong id, Bounds frameBounds, InstanceContainerInfo instance = null) =>
            RegisterRuntime(id, frameBounds, instance, default, fromPlacement: false);

        /// <summary>
        /// Register a runtime container from its placement (<see cref="ContainerPlacement"/>, what a lease row carries):
        /// a root is brought into this process's frame from its absolute centre in double, so a root far from the
        /// origin is placed exactly; a child is placed in its parent's frame and moves with the parent. A child whose
        /// parent is not resolvable here yet is held and registered as soon as the parent is (null is returned until
        /// then). Authority, physics frame and interest mode come from the placement.
        /// <para>
        /// A leased child of a moving parent that has no physics frame of its own breaks the rule of
        /// <c>docs/container-tree.md</c> D7; it is registered, logged, and simulated as inherited
        /// (<see cref="Container.AuthorityDemoted"/>).
        /// </para>
        /// </summary>
        public static Container RegisterRuntime(ulong id, ContainerPlacement placement, InstanceContainerInfo instance = null)
        {
            if (placement.IsRoot)
            {
                // A turned instance (D12): every process learns its pose from the rows, before it is drawn or crossed.
                if (instance != null && instance.InstanceId != 0 && instance.HasPose) InstancePoses.Learn(instance);
                // An instance scope's first root container here pins the scope's own origin frame near it, so the
                // instance is simulated near Unity's origin however far out it is (docs/scope-frames.md D11). A scope
                // that already has a frame (a scoped grid's, or the pin of an earlier part) keeps it.
                if (instance != null && instance.InstanceId != 0 && !ScopeFrames.HasFrame(instance.InstanceId) && !ScopeFrames.IsShared(instance.InstanceId))
                    ScopeFrames.Pin(instance.ScopeKey, instance.InstanceId, placement.Center.X, placement.Center.Y, placement.Center.Z);
                var root = RegisterRuntime(id, new Bounds(ToScopeSpace(placement.Center, instance?.InstanceId ?? 0UL), placement.Size), instance, placement, fromPlacement: true);
                if (root != null)
                {
                    // Kept in double: a scope cluster stands it about another origin from it, exactly (docs/frame-clusters.md D28).
                    root.PlacedCenter = placement.Center;
                    root.HasPlacedCenter = true;
                    // In a scope simulated in clusters, it stands in the cluster ToFrame placed it about (D25).
                    ScopeClusters.Registered(root, placement.Center);
                }
                return root;
            }
            var parent = FindById(placement.ParentId);
            if (parent == null)
            {
                PendingChildren[id] = new PendingChild { Placement = placement, Instance = instance?.Copy() };
                return null;
            }
            PendingChildren.Remove(id);
            return RegisterRuntime(id, new Bounds(placement.Center.ToVector3(), placement.Size), instance, placement, fromPlacement: true, parent);
        }

        private static Container RegisterRuntime(ulong id, Bounds frameBounds, InstanceContainerInfo instance, ContainerPlacement placement, bool fromPlacement, Container parent = null)
        {
            if (parent == null && instance == null && RuntimeBoundsInFrame != null) frameBounds = RuntimeBoundsInFrame(id, frameBounds);
            if (RuntimeById.TryGetValue(id, out var existing) && existing != null && existing.FixedParent != parent)
            {
                // Re-parented (the row changed): register it afresh under the new parent.
                UnregisterRuntime(id);
                existing = null;
            }
            // A child's centre in its parent's coordinates, in double: the placement's own when it came from one.
            var localCenter = fromPlacement ? placement.Center : Double3.From(frameBounds.center);
            if (existing != null && parent != null)
            {
                if (!PhysicsFrames.IsPlacedAt(parent, existing.transform, localCenter, frameBounds.center) || existing.Size != frameBounds.size)
                {
                    RemoveFromHash(existing);
                    PhysicsFrames.PlaceIn(parent, existing.transform, localCenter, existing.transform.localRotation);
                    existing.Size = frameBounds.size;
                    PhysicsFrames.FitMember(parent.Frame, existing.transform); // its box may reach another cluster
                    existing.RefreshCache();
                    AddToHash(existing);
                    RelinkRuntimeNeighbors(existing);
                }
                return existing;
            }
            if (existing != null)
            {
                if (existing.WorldBounds != frameBounds)
                {
                    RemoveFromHash(existing);
                    ClientScene.PlaceContainer(existing, Double3.From(frameBounds.center));
                    existing.Size = frameBounds.size;
                    existing.RefreshCache();
                    AddToHash(existing);
                    RelinkRuntimeNeighbors(existing);
                }
                return existing;
            }
            if (_runtimeRoot == null)
            {
                var root = new GameObject("RuntimeContainers");
                if (Application.isPlaying) UnityEngine.Object.DontDestroyOnLoad(root);
                _runtimeRoot = root.transform;
            }
            var go = new GameObject(RuntimeContainerId(id));
            if (parent != null)
            {
                // In the parent's frame: the box is axis-aligned there and moves and turns with it. Placed from the
                // centre in double: under a frame's root it carries the floating origin (docs/frame-clusters.md D1).
                PhysicsFrames.PlaceIn(parent, go.transform, localCenter, Quaternion.identity);
            }
            else
            {
                go.transform.SetParent(_runtimeRoot, false);
                go.transform.position = frameBounds.center;
            }
            var c = go.AddComponent<Container>();
            c.ContainerId = RuntimeContainerId(id);
            c.Size = frameBounds.size;
            c.Center = Vector3.zero;
            // In a frame of several clusters, its box decides which: it may reach one its centre does not (D3).
            if (parent != null) PhysicsFrames.FitMember(parent.Frame, go.transform);
            c.IsRuntime = true;
            c.RuntimeId = id;
            c.Instance = instance?.Copy();
            c.Index = ContainerRef.RuntimeIndex;
            if (fromPlacement)
            {
                c.Authority = placement.Authority;
                c.OwnPhysicsFrame = placement.OwnPhysicsFrame;
                c.FrameInterest = placement.FrameInterest;
                c.FrameApproachMargin = placement.FrameApproachMargin;
            }
            if (parent != null)
            {
                c.FixedParent = parent;
                parent.FixedChildren.Add(c);
                if (c.AuthorityDemoted)
                    NebulaLog.Warn($"runtime container {c.ContainerId} is leased but its parent {parent.ContainerId} moves and has no physics frame of its own; it is simulated as inherited (docs/container-tree.md D7)");
            }
            // A client holds a scope's root container in the scope's physics scene from the moment it exists, empty or not: what a
            // game builds under it (a chunk's colliders) must not collide with the public world's, which is the default scene (NEB-308).
            if (parent == null && NebulaRuntime.IsClient)
                using (NebulaMarkers.ContainerPlace.Auto()) InstanceScenes.Place(c);
            c.RefreshCache();
            if (c.OwnPhysicsFrame) PhysicsFrames.Create(c);
            RuntimeList.Add(c);
            RuntimeById[id] = c;
            TopologyVersion++;
            ById[c.ContainerId] = c;
            AddToHash(c);
            using (NebulaMarkers.ContainerRelink.Auto()) RelinkRuntimeNeighbors(c);
            using (NebulaMarkers.ContainerRegistered.Auto())
            {
                if (PendingLeases.TryGetValue(c.ContainerId, out var lease))
                {
                    PendingLeases.Remove(c.ContainerId);
                    ApplyLease(c.ContainerId, lease.WorkerId, lease.WorkerIndex, lease.Epoch, lease.State);
                }
                RuntimeRegistered?.Invoke(c);
                RegisterPendingChildrenOf(c.ContainerId);
            }
            return c;
        }

        /// <summary>
        /// The placement a runtime container was registered with, as its lease row carries it: a root's absolute centre
        /// in double, a child's parent id and parent-local centre. What a worker writes when it re-creates a row it lost.
        /// </summary>
        public static ContainerPlacement PlacementOf(Container c)
        {
            var parent = c.FixedParent;
            return new ContainerPlacement
            {
                ParentId = parent != null ? parent.ContainerId : "",
                Center = parent != null ? PhysicsFrames.PlacedCenterOf(c) : ScopeSpaceToAbsolute(Double3.From(c.WorldBounds.center), c.InstanceId),
                Size = c.Size,
                Authority = c.Authority,
                OwnPhysicsFrame = c.OwnPhysicsFrame,
                FrameInterest = c.FrameInterest,
                FrameApproachMargin = c.FrameApproachMargin,
            };
        }

        /// <summary>Register every held runtime row whose parent is <paramref name="parentId"/>, now that it is here.</summary>
        private static void RegisterPendingChildrenOf(string parentId)
        {
            if (PendingChildren.Count == 0) return;
            PendingScratch.Clear();
            foreach (var kv in PendingChildren) if (kv.Value.Placement.ParentId == parentId) PendingScratch.Add(kv.Key);
            if (PendingScratch.Count == 0) return;
            var ids = PendingScratch.ToArray();
            PendingScratch.Clear();
            foreach (var id in ids)
                if (PendingChildren.TryGetValue(id, out var p)) RegisterRuntime(id, p.Placement, p.Instance);
        }

        /// <summary>
        /// A container is leaving this process: its runtime children go back to waiting for it (their rows still name
        /// it), so they are registered again the moment it returns. Their contents are evacuated like any runtime box's.
        /// </summary>
        private static void DetachChildren(Container parent)
        {
            if (parent.FixedChildren.Count == 0) return;
            // A copy per call: detaching a child detaches its own children first, which re-enters here.
            var children = parent.FixedChildren.ToArray();
            foreach (var child in children)
            {
                if (child == null || !child.IsRuntime) continue;
                var placement = new ContainerPlacement
                {
                    ParentId = parent.ContainerId,
                    Center = PhysicsFrames.PlacedCenterOf(child),
                    Size = child.Size,
                    Authority = child.Authority,
                    OwnPhysicsFrame = child.OwnPhysicsFrame,
                    FrameInterest = child.FrameInterest,
                    FrameApproachMargin = child.FrameApproachMargin,
                };
                ulong id = child.RuntimeId;
                var instance = child.Instance?.Copy();
                UnregisterRuntime(id, force: true);
                PendingChildren[id] = new PendingChild { Placement = placement, Instance = instance };
            }
            parent.FixedChildren.Clear();
        }

        /// <summary>
        /// Forget a runtime container and destroy its object. Whatever is still inside is moved to the container
        /// around it first; the game normally retires a container only once it is empty, and persists or despawns
        /// the rest before calling this. Neighbours drop their adjacency to it.
        /// </summary>
        public static bool UnregisterRuntime(ulong id) => UnregisterRuntime(id, force: false);

        private static bool UnregisterRuntime(ulong id, bool force)
        {
            PendingChildren.Remove(id);
            if (!RuntimeById.TryGetValue(id, out var c)) return false;
            // A removed lease cannot silently move private occupants into the public world. An entity whose object was
            // destroyed without a despawn is no occupant: counting it would keep the box registered forever.
            if (c != null) c.Entities.RemoveAll(e => e == null);
            if (!force && c != null && c.InstanceId != 0 && c.Entities.Count > 0) return false;
            if (c == null)
            {
                // Its object is already gone (a scene unload took it, or its parent's): just forget it.
                RuntimeById.Remove(id);
                RuntimeList.RemoveAll(x => x == null);
                MovingRuntime.RemoveAll(x => x == null);
                RehashRuntime();
                return true;
            }
            RuntimeUnregistering?.Invoke(c);
            DetachChildren(c);
            if (c.FixedParent != null) c.FixedParent.FixedChildren.Remove(c);
            InstanceScenes.Release(c);
            RuntimeById.Remove(id);
            RuntimeList.Remove(c);
            TopologyVersion++;
            ById.Remove(c.ContainerId);
            RemoveFromHash(c);
            foreach (var n in c.Neighbors) n.Neighbors.Remove(c);
            c.Neighbors.Clear();
            EvacuateEntities(c, c.InstanceId);
            PhysicsFrames.Release(c);
            // Nothing networked may go down with the box: an entity that is still parented here (a ghost, a scene
            // object moved by hand) would be destroyed with it and leave a dead reference in every list that holds it.
            EntityScratch.Clear();
            c.GetComponentsInChildren(true, EntityScratch);
            foreach (var e in EntityScratch) if (e != null && e.transform.parent != null && e.transform.IsChildOf(c.transform)) e.transform.SetParent(null, true);
            EntityScratch.Clear();
            PendingLeases.Remove(c.ContainerId);
            c.IsRuntime = false;
            c.Index = ushort.MaxValue;
            c.FixedParent = null;
            UnpinIfLast(c.InstanceId);
            if (c.gameObject != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(c.gameObject);
                else UnityEngine.Object.DestroyImmediate(c.gameObject);
            }
            return true;
        }

        private static void UnregisterAllRuntime()
        {
            RuntimeScratchIds.Clear();
            RuntimeScratchIds.AddRange(RuntimeById.Keys);
            foreach (var id in RuntimeScratchIds) UnregisterRuntime(id);
            RuntimeScratchIds.Clear();
        }

        /// <summary>
        /// Mirror the runtime containers the control plane names: register every lease that carries a box and is
        /// not here yet, forget every runtime container whose lease is gone. Boxes on the row are absolute; they are
        /// brought into this process's frame. Workers, the gateway and the orchestrator call this whenever the
        /// control plane changes, before applying the leases; clients do the same from the ownership message.
        /// </summary>
        public static void SyncRuntime(IReadOnlyList<LeaseInfo> leases)
        {
            using var marker = NebulaMarkers.RegistrySync.Auto();
            RuntimeKeep.Clear();
            for (int i = 0; i < leases.Count; i++)
            {
                var l = leases[i];
                if (!l.HasBounds || !TryParseRuntimeId(l.ContainerId, out ulong id)) continue;
                RuntimeKeep.Add(id);
                if (!RuntimeById.ContainsKey(id)) RegisterRuntime(id, l.Placement, l.Instance);
            }
            PruneRuntime(RuntimeKeep);
            RuntimeKeep.Clear();
        }

        /// <summary>Forget every runtime container whose id is not in <paramref name="keep"/>.</summary>
        public static void PruneRuntime(HashSet<ulong> keep)
        {
            RuntimeScratchIds.Clear();
            foreach (var id in RuntimeById.Keys) if (!keep.Contains(id)) RuntimeScratchIds.Add(id);
            foreach (var id in PendingChildren.Keys) if (!keep.Contains(id)) RuntimeScratchIds.Add(id);
            foreach (var id in RuntimeScratchIds) UnregisterRuntime(id);
            RuntimeScratchIds.Clear();
        }

        /// <summary>An instance scope's pinned frame goes with the scope's last container here (docs/scope-frames.md D11).</summary>
        private static void UnpinIfLast(ulong instanceId)
        {
            if (instanceId == 0) return;
            bool last = true;
            foreach (var other in RuntimeList) if (other != null && other.InstanceId == instanceId) { last = false; break; }
            if (last) InstancePoses.Forget(instanceId);
            // Its clusters on this worker go with it too (docs/frame-clusters.md D21).
            if (last) ScopeClusters.Forget(instanceId);
            bool shared = ScopeFrames.IsShared(instanceId);
            if (!shared && (!ScopeFrames.HasFrame(instanceId) || !ScopeFrames.Of(instanceId).IsPinned)) return;
            foreach (var other in RuntimeList) if (other != null && other.InstanceId == instanceId) return;
            ScopeFrames.Unpin(instanceId);
        }

        /// <summary>An absolute box (as leases and telemetry carry it) in the public world's frame.</summary>
        public static Bounds ToFrame(Bounds absolute) => ToFrame(absolute, 0UL);

        /// <summary>
        /// An absolute box in the frame of the scope that owns it. A scope with a frame of its own (a scoped chunk
        /// grid) has its own origin cell, so its boxes are brought in relative to <i>that</i> origin; every other
        /// scope, and the public world, use <see cref="WorldOrigin"/> exactly as before (<c>docs/scope-frames.md</c>).
        /// </summary>
        public static Bounds ToFrame(Bounds absolute, ulong instanceId)
        {
            // A scope simulated in clusters (docs/frame-clusters.md D26): the box goes about the origin of the cluster that
            // owns its centre, or the nearest; a box that spans clusters is in neither whole, and answers for its centre's.
            if (ScopeClusters.TryOffsetForAbsolute(instanceId, Double3.From(absolute.center), false, out var clustered))
                return new Bounds((Double3.From(absolute.center) + clustered).ToVector3(), absolute.size);
            if (ScopeFrames.HasFrame(instanceId)) return new Bounds(absolute.center + ScopeFrames.Of(instanceId).OriginOffsetQuiet(), absolute.size);
            var world = WorldOrigin.Definition;
            if (world == null) return absolute;
            var origin = world.FrameOrigin(Vector3Int.zero, WorldOrigin.Cell); // where absolute (0,0,0) sits in this frame
            return new Bounds(absolute.center + origin, absolute.size);
        }

        /// <summary>
        /// An absolute position, kept in double, in the frame of the scope that owns it: the origin is taken off in
        /// double and only the small remainder is narrowed to float, so a root container 10,000 km out lands exactly
        /// where it belongs in this process's frame (<c>docs/container-tree.md</c> D5). On a client holding a frame of
        /// that scope (<see cref="ClientScene"/>, <c>docs/frame-clusters.md</c> D31) the answer is in the scene as it
        /// stands: the scope's space seen from the held frame.
        /// </summary>
        public static Vector3 ToFrame(Double3 absolute, ulong instanceId)
        {
            if (ClientScene.Holding && instanceId == ClientScene.HeldScope)
                return ClientScene.ScopeToScene(ToFramePrecise(absolute, instanceId)).ToVector3();
            return ToScopeSpace(absolute, instanceId);
        }

        /// <summary>
        /// <see cref="ToFrame(Double3, ulong)"/> in the scope's own space, whatever a client's scene is posed about: the space of
        /// the scope's containers and of the wire (D31).
        /// </summary>
        internal static Vector3 ToScopeSpace(Double3 absolute, ulong instanceId)
        {
            var origin = OriginFor(instanceId, absolute);
            return new Vector3((float)(absolute.X + origin.X), (float)(absolute.Y + origin.Y), (float)(absolute.Z + origin.Z));
        }

        /// <summary>
        /// <see cref="ToFrame(Double3, ulong)"/> kept in double: an absolute position as a position of the scope's own space, which a physics frame's
        /// <see cref="PhysicsFrames.ConvertLocal(Double3, Container, Container)"/> takes without narrowing it to float first.
        /// </summary>
        internal static Double3 ToFramePrecise(Double3 absolute, ulong instanceId)
        {
            var origin = OriginFor(instanceId, absolute);
            return new Double3(absolute.X + origin.X, absolute.Y + origin.Y, absolute.Z + origin.Z);
        }

        /// <summary>
        /// The inverse of <see cref="ToFrame(Double3, ulong)"/>: a frame position as an absolute one, in double. On a client
        /// holding a frame of that scope (D31) the position is one of the scene as it stands.
        /// </summary>
        public static Double3 ToAbsolutePrecise(Vector3 frame, ulong instanceId) => ToAbsolutePrecise(Double3.From(frame), instanceId);

        /// <summary>
        /// <see cref="ToAbsolutePrecise(Vector3, ulong)"/> for a frame position already held in double, so a position far
        /// from the frame's origin (a planet carrier's ground) is never narrowed to float on the way.
        /// </summary>
        public static Double3 ToAbsolutePrecise(Double3 frame, ulong instanceId)
        {
            if (ClientScene.Holding && instanceId == ClientScene.HeldScope) frame = ClientScene.SceneToScope(frame);
            return ScopeSpaceToAbsolute(frame, instanceId);
        }

        /// <summary><see cref="ToAbsolutePrecise(Double3, ulong)"/> from the scope's own space, whatever a client's scene is posed about (D31).</summary>
        internal static Double3 ScopeSpaceToAbsolute(Double3 frame, ulong instanceId)
        {
            var origin = OriginAt(instanceId, frame);
            return new Double3(frame.X - origin.X, frame.Y - origin.Y, frame.Z - origin.Z);
        }

        /// <summary>
        /// Where absolute (0,0,0) sits in the simulation space an absolute point of a scope goes to: on a worker that
        /// simulates the scope in clusters, the cluster that owns the point, or a new one made for it (a lease row far from
        /// every cluster, a teleport; <c>docs/frame-clusters.md</c> D26); the scope's one origin otherwise.
        /// </summary>
        private static Double3 OriginFor(ulong instanceId, Double3 absolute) =>
            ScopeClusters.TryOffsetForAbsolute(instanceId, absolute, true, out var offset) ? offset : OriginOf(instanceId);

        /// <summary>Where absolute (0,0,0) sits for a simulation-space point of a scope: the cluster whose claim holds it, or the scope's one origin.</summary>
        private static Double3 OriginAt(ulong instanceId, Double3 frame) =>
            ScopeClusters.TryOffsetForSimulation(instanceId, frame, out var offset) ? offset : OriginOf(instanceId);

        /// <summary>Where absolute (0,0,0) sits in a scope's frame, in double (its primary cluster's, for a scope in clusters).</summary>
        private static Double3 OriginOf(ulong instanceId)
        {
            if (ScopeFrames.HasFrame(instanceId))
            {
                ScopeFrames.Of(instanceId).OriginOffsetPreciseQuiet(out double x, out double y, out double z);
                return new Double3(x, y, z);
            }
            var world = WorldOrigin.Definition;
            if (world == null) return Double3.Zero;
            var cell = WorldOrigin.Cell;
            var size = world.CellSize;
            return new Double3(-(long)cell.x * (double)size.x, -(long)cell.y * (double)size.y, -(long)cell.z * (double)size.z);
        }

        /// <summary>A box in the public world's frame as an absolute box: the inverse of <see cref="ToFrame(Bounds)"/>.</summary>
        public static Bounds ToAbsolute(Bounds frame) => ToAbsolute(frame, 0UL);

        /// <summary>A box in a scope's own frame as an absolute box: the inverse of <see cref="ToFrame(Bounds,ulong)"/>.</summary>
        public static Bounds ToAbsolute(Bounds frame, ulong instanceId)
        {
            if (ScopeClusters.TryOffsetForSimulation(instanceId, Double3.From(frame.center), out var clustered))
                return new Bounds((Double3.From(frame.center) - clustered).ToVector3(), frame.size);
            if (ScopeFrames.HasFrame(instanceId)) return new Bounds(frame.center - ScopeFrames.Of(instanceId).OriginOffsetQuiet(), frame.size);
            var world = WorldOrigin.Definition;
            if (world == null) return frame;
            var origin = world.FrameOrigin(Vector3Int.zero, WorldOrigin.Cell);
            return new Bounds(frame.center - origin, frame.size);
        }

        /// <summary>The public world's floating origin moved: every container in the public frame moves with it.</summary>
        public static void ShiftRuntime(Vector3 delta) => ShiftRuntime(0UL, delta);

        /// <summary>
        /// One frame's origin moved by <paramref name="delta"/>: only the runtime containers of that frame move, and
        /// the runtime hash is rebuilt. <paramref name="frameId"/> is 0 for the public frame — which is where every
        /// container whose scope has no frame of its own still lives — and a scope's isolation id for a scope that
        /// owns its origin (<c>docs/scope-frames.md</c> D2).
        /// </summary>
        public static void ShiftRuntime(ulong frameId, Vector3 delta)
        {
            if (RuntimeList.Count == 0) return;
            bool moved = false;
            for (int i = 0; i < RuntimeList.Count; i++)
            {
                var c = RuntimeList[i];
                if (c == null || c.FixedParent != null || ScopeFrames.FrameIdOf(c.InstanceId) != frameId) continue;
                // Resolve scoped grids from the container's isolation id: the public grid can unpack any id,
                // including an ordinary instance interior's hash. Custom public bounds hooks still apply.
                // In the scope's own space: a client may have posed the box about a held frame (D31).
                ClientScene.ScopePoseOf(c.transform, out var at, out _);
                var shifted = new Bounds(at.ToVector3() + delta, c.WorldBounds.size);
                var grid = c.InstanceId != 0 ? NebulaChunks.GridOf(c) : null;
                ClientScene.PlaceContainer(c, Double3.From(grid != null ? grid.BoundsOfId(c.RuntimeId, shifted).center
                    : c.InstanceId == 0 && RuntimeBoundsInFrame != null
                        ? RuntimeBoundsInFrame(c.RuntimeId, shifted).center
                        : shifted.center));
                c.RefreshCache();
                moved = true;
            }
            if (moved) RehashRuntime();
        }

        private static Vector3Int BucketOf(Vector3 p)
        {
            float s = _runtimeBucketSize;
            return new Vector3Int(Mathf.FloorToInt(p.x / s), Mathf.FloorToInt(p.y / s), Mathf.FloorToInt(p.z / s));
        }

        /// <summary>How many buckets the range <paramref name="min"/> to <paramref name="max"/> spans, as a long: a planet-sized box spans hundreds of millions.</summary>
        private static long BucketSpan(Vector3Int min, Vector3Int max) =>
            (long)(max.x - min.x + 1) * (max.y - min.y + 1) * (max.z - min.z + 1);

        /// <summary>
        /// Distinct containers of <paramref name="hash"/> in any bucket from <paramref name="min"/> to <paramref name="max"/>,
        /// appended to <paramref name="result"/>. Visits whichever is fewer: the buckets the range spans, or the buckets
        /// the hash holds. A query box as big as a planet would otherwise look up every bucket inside it, tens of
        /// millions of empty ones, on every call.
        /// </summary>
        private static void CollectHashed(Dictionary<Vector3Int, List<Container>> hash, HashSet<Container> seen, Vector3Int min, Vector3Int max, List<Container> result)
        {
            if (BucketSpan(min, max) > hash.Count)
            {
                foreach (var kv in hash)
                {
                    var k = kv.Key;
                    if (k.x < min.x || k.x > max.x || k.y < min.y || k.y > max.y || k.z < min.z || k.z > max.z) continue;
                    var list = kv.Value;
                    for (int i = 0; i < list.Count; i++) if (seen.Add(list[i])) result.Add(list[i]);
                }
                return;
            }
            for (int x = min.x; x <= max.x; x++)
                for (int y = min.y; y <= max.y; y++)
                    for (int z = min.z; z <= max.z; z++)
                    {
                        if (!hash.TryGetValue(new Vector3Int(x, y, z), out var list)) continue;
                        for (int i = 0; i < list.Count; i++) if (seen.Add(list[i])) result.Add(list[i]);
                    }
        }

        private static void AddToHash(Container c)
        {
            if (c.MayMove)
            {
                var hash = FrameHashOf(c, out var inFrame);
                if (hash == null)
                {
                    if (!MovingRuntime.Contains(c)) MovingRuntime.Add(c);
                    return;
                }
                AddToHash(hash, c, inFrame);
                return;
            }
            AddToHash(RuntimeHash, c, c.WorldBounds);
        }

        private static void AddToHash(Dictionary<Vector3Int, List<Container>> hash, Container c, Bounds b)
        {
            var min = BucketOf(b.min);
            var max = BucketOf(b.max);
            for (int x = min.x; x <= max.x; x++)
                for (int y = min.y; y <= max.y; y++)
                    for (int z = min.z; z <= max.z; z++)
                    {
                        var key = new Vector3Int(x, y, z);
                        if (!hash.TryGetValue(key, out var list)) hash[key] = list = new List<Container>();
                        list.Add(c);
                    }
        }

        private static void RemoveFromHash(Container c)
        {
            if (MovingRuntime.Remove(c)) return;
            if (c.MayMove)
            {
                // Hashed in its frame's coordinates, which it still has (the frame is released after this).
                var hash = FrameHashOf(c, out var inFrame);
                if (hash != null) RemoveFromHash(hash, c, inFrame);
                else foreach (var kv in FrameHash) RemoveFromHash(kv.Value, c, default, everywhere: true);
                return;
            }
            RemoveFromHash(RuntimeHash, c, c.WorldBounds);
        }

        private static void RemoveFromHash(Dictionary<Vector3Int, List<Container>> hash, Container c, Bounds b, bool everywhere = false)
        {
            if (everywhere)
            {
                foreach (var list in hash.Values) list.Remove(c);
                return;
            }
            var min = BucketOf(b.min);
            var max = BucketOf(b.max);
            for (int x = min.x; x <= max.x; x++)
                for (int y = min.y; y <= max.y; y++)
                    for (int z = min.z; z <= max.z; z++)
                    {
                        var key = new Vector3Int(x, y, z);
                        if (!hash.TryGetValue(key, out var list)) continue;
                        list.Remove(c);
                        if (list.Count == 0) hash.Remove(key);
                    }
        }

        /// <summary>Rebuild the runtime hash after root containers moved (a scope cluster's re-pose, <c>docs/frame-clusters.md</c> D25).</summary>
        internal static void RehashRuntimeInternal() => RehashRuntime();

        private static void RehashRuntime()
        {
            TopologyVersion++;
            RuntimeHash.Clear();
            MovingRuntime.Clear();
            FrameHash.Clear();
            for (int i = 0; i < RuntimeList.Count; i++) if (RuntimeList[i] != null) AddToHash(RuntimeList[i]);
        }

        /// <summary>
        /// The per-frame hash a box fixed inside a physics frame belongs in, and its box in the frame root's
        /// coordinates (<paramref name="inFrame"/>), or null for a box that moves on its own or whose frame has no
        /// root on this process (then it is scanned linearly, as before).
        /// </summary>
        private static Dictionary<Vector3Int, List<Container>> FrameHashOf(Container c, out Bounds inFrame)
        {
            inFrame = default;
            if (!c.FixedInFrame) return null;
            var space = c.Space;
            var root = space != null && space.Frame != null ? space.Frame.Cluster.Root : null;
            if (root == null) return null;
            // The root of the cluster the box hangs under (docs/frame-clusters.md): its turn and scale are what the box's
            // size is measured against.
            var cluster = space.Frame.ClusterUnder(c.transform);
            if (cluster != null) root = cluster.Root;
            inFrame = InRoot(root.worldToLocalMatrix, c.transform.localToWorldMatrix, c.Center, c.Size);
            // Hashed in frame-local coordinates, which an origin shift and a change of cluster do not change (on a worker
            // the root's children carry the origin, docs/frame-clusters.md D1): the centre composed in double from the
            // local poses, so the same box always lands in the same buckets, whatever the origin when it was added or removed.
            if (cluster != null) inFrame.center = space.Frame.PointOf(c.transform, c.Center).ToVector3();
            if (!FrameHash.TryGetValue(space, out var hash)) FrameHash[space] = hash = new Dictionary<Vector3Int, List<Container>>();
            return hash;
        }

        /// <summary>A box (<paramref name="center"/>, <paramref name="size"/> in its own coordinates) as a box in a frame root's coordinates: exact when it is not turned there, its enclosing sphere otherwise.</summary>
        private static Bounds InRoot(Matrix4x4 worldToRoot, Matrix4x4 localToWorld, Vector3 center, Vector3 size)
        {
            var m = worldToRoot * localToWorld;
            var c = m.MultiplyPoint3x4(center);
            var s = Vector3.Scale(size, m.lossyScale);
            s = new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
            if (Mathf.Abs(m.rotation.w) > 0.99999f) return new Bounds(c, s);
            float d = s.magnitude; // the sphere about the centre that holds the box however it is turned
            return new Bounds(c, new Vector3(d, d, d));
        }

        /// <summary>
        /// Whether a box of scope (simulation) coordinates comes near the framed container <paramref name="space"/>: within
        /// the sphere about its box's centre that holds the box however it is turned. A frame whose carrier is itself in a
        /// frame is always near (its box is in another space).
        /// </summary>
        private static bool Near(Container space, Bounds bounds)
        {
            if (space.Space != null) return true;
            var t = space.transform;
            var centre = t.TransformPoint(space.Center);
            var scale = t.lossyScale;
            float s = Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
            float radius = 0.5f * space.Size.magnitude * s;
            return bounds.SqrDistance(centre) <= radius * radius;
        }

        /// <summary>A box of world (simulation) coordinates as the box of a frame's own coordinates that holds it (the world box's corners, mapped).</summary>
        private static Bounds InRoot(PhysicsFrame frame, Bounds world)
        {
            // Through the cluster current, else the one whose region holds the box's centre (docs/frame-clusters.md D12);
            // a library look-up, so never the warning meant for game code.
            var cluster = frame.ClusterForSimulation(world.center);
            var root = cluster.Root != null ? cluster.Root : frame.Cluster.Root;
            var m = root.worldToLocalMatrix;
            var c = PhysicsFrame.FromMember(cluster, m.MultiplyPoint3x4(world.center));
            var e = world.extents;
            // The extents along each root axis: the absolute values of the matrix rows, applied to the world extents.
            var r0 = m.GetRow(0); var r1 = m.GetRow(1); var r2 = m.GetRow(2);
            var ext = new Vector3(
                Mathf.Abs(r0.x) * e.x + Mathf.Abs(r0.y) * e.y + Mathf.Abs(r0.z) * e.z,
                Mathf.Abs(r1.x) * e.x + Mathf.Abs(r1.y) * e.y + Mathf.Abs(r1.z) * e.z,
                Mathf.Abs(r2.x) * e.x + Mathf.Abs(r2.y) * e.y + Mathf.Abs(r2.z) * e.z);
            return new Bounds(c, ext * 2f);
        }

        /// <summary>
        /// Rebuild the carried-container broad phase from the cached boxes, each padded by one bucket so a carrier
        /// that moves between this rebuild and a query is still found. O(carried containers); called at most once
        /// per tick, and only when something changed.
        /// </summary>
        private static void RehashDynamic()
        {
            _dynamicHashDirty = false;
            foreach (var list in DynamicHash.Values) list.Clear();
            OversizedDynamic.Clear();
            for (int i = 0; i < DynamicList.Count; i++)
            {
                var c = DynamicList[i];
                var b = c.WorldBounds;
                var min = BucketOf(b.min - Vector3.one * _runtimeBucketSize);
                var max = BucketOf(b.max + Vector3.one * _runtimeBucketSize);
                if (BucketSpan(min, max) > MaxHashedBuckets) { OversizedDynamic.Add(c); continue; }
                for (int x = min.x; x <= max.x; x++)
                    for (int y = min.y; y <= max.y; y++)
                        for (int z = min.z; z <= max.z; z++)
                        {
                            var key = new Vector3Int(x, y, z);
                            if (!DynamicHash.TryGetValue(key, out var list)) DynamicHash[key] = list = new List<Container>();
                            list.Add(c);
                        }
            }
        }

        /// <summary>
        /// Distinct carried containers that could overlap <paramref name="bounds"/>, into <paramref name="result"/>
        /// (cleared first). A broad phase: the caller still tests each candidate against the exact box. Below
        /// <see cref="DynamicHashThreshold"/> containers the whole list is returned, which is both cheaper and
        /// exactly what the pre-hash code did.
        /// </summary>
        private static void CollectDynamicIn(Bounds bounds, List<Container> result)
        {
            result.Clear();
            if (DynamicList.Count == 0) return;
            if (DynamicList.Count <= DynamicHashThreshold) { result.AddRange(DynamicList); return; }
            if (_dynamicHashDirty) RehashDynamic();
            DynamicSeen.Clear();
            for (int i = 0; i < OversizedDynamic.Count; i++) if (OversizedDynamic[i] != null && DynamicSeen.Add(OversizedDynamic[i])) result.Add(OversizedDynamic[i]);
            CollectHashed(DynamicHash, DynamicSeen, BucketOf(bounds.min), BucketOf(bounds.max), result);
            DynamicSeen.Clear();
        }

        /// <summary>
        /// Distinct runtime containers hashed into any bucket <paramref name="bounds"/> overlaps, into <paramref name="result"/>
        /// (cleared first), plus every runtime box that moves on its own. <paramref name="bounds"/> and
        /// <paramref name="space"/> are the box and the space it is measured in (null: the scope's own space): the
        /// scope's hash is searched for the scope's space, a frame's hash in the frame root's coordinates for a frame.
        /// </summary>
        private static void CollectRuntimeIn(Bounds bounds, Container space, List<Container> result)
        {
            result.Clear();
            for (int i = 0; i < MovingRuntime.Count; i++) if (MovingRuntime[i] != null) result.Add(MovingRuntime[i]);
            if (space == null)
            {
                if (RuntimeHash.Count == 0) return;
                RuntimeSeen.Clear();
                CollectHashed(RuntimeHash, RuntimeSeen, BucketOf(bounds.min), BucketOf(bounds.max), result);
                RuntimeSeen.Clear();
                return;
            }
            if (!FrameHash.TryGetValue(space, out var hash) || hash.Count == 0) return;
            var root = space.Frame != null ? space.Frame.Cluster.Root : null;
            if (root == null) return;
            var local = InRoot(space.Frame, bounds);
            RuntimeSeen.Clear();
            CollectHashed(hash, RuntimeSeen, BucketOf(local.min), BucketOf(local.max), result);
            RuntimeSeen.Clear();
        }

        /// <summary>
        /// <see cref="CollectRuntimeIn(Bounds, Container, List{Container})"/> for a box whose space is not known: the
        /// scope's hash and every frame's, each asked in its own coordinates. A broad phase only, as before: the
        /// caller tests each candidate's box exactly.
        /// </summary>
        private static void CollectRuntimeIn(Bounds bounds, List<Container> result)
        {
            CollectRuntimeIn(bounds, null, result);
            if (FrameHash.Count == 0) return;
            RuntimeSeen.Clear();
            for (int i = 0; i < result.Count; i++) RuntimeSeen.Add(result[i]);
            foreach (var kv in FrameHash)
            {
                var space = kv.Key;
                var root = space != null && space.Frame != null ? space.Frame.Cluster.Root : null;
                if (root == null || kv.Value.Count == 0) continue;
                // A window that comes nowhere near the framed container's box has nothing of its frame in it.
                if (!Near(space, bounds)) continue;
                var local = InRoot(space.Frame, bounds);
                CollectHashed(kv.Value, RuntimeSeen, BucketOf(local.min), BucketOf(local.max), result);
            }
            RuntimeSeen.Clear();
        }

        /// <summary>Runtime containers of <paramref name="space"/> hashed into the bucket holding <paramref name="p"/> and the 26 around it, and the moving ones.</summary>
        private static void CollectRuntimeAround(Vector3 p, Container space, List<Container> result)
        {
            float s = _runtimeBucketSize;
            CollectRuntimeIn(new Bounds(p, new Vector3(2f * s, 2f * s, 2f * s)), space, result);
        }

        /// <summary>Recompute the adjacency of a runtime container to every baked and runtime container whose box touches it, both ways.</summary>
        private static void RelinkRuntimeNeighbors(Container c)
        {
            foreach (var n in c.Neighbors) n.Neighbors.Remove(c);
            c.Neighbors.Clear();
            var a = c.WorldBounds;
            a.Expand(0.05f);
            if (_grid != null)
            {
                var min = WorldOrigin.CellOf(a.min);
                var max = WorldOrigin.CellOf(a.max);
                for (int x = min.x - 1; x <= max.x + 1; x++)
                    for (int y = min.y - 1; y <= max.y + 1; y++)
                        for (int z = min.z - 1; z <= max.z + 1; z++)
                        {
                            if (!_grid.TryGetValue(new Vector3Int(x, y, z), out var list)) continue;
                            for (int i = 0; i < list.Count; i++) if (a.Intersects(list[i].WorldBounds)) Link(c, list[i]);
                        }
            }
            else
            {
                for (int i = 0; i < Containers.Count; i++) if (a.Intersects(Containers[i].WorldBounds)) Link(c, Containers[i]);
            }
            CollectRuntimeIn(a, c.Space, RuntimeCandidates);
            for (int i = 0; i < RuntimeCandidates.Count; i++)
            {
                var o = RuntimeCandidates[i];
                if (o != c && a.Intersects(o.WorldBounds)) Link(c, o);
            }
        }

        private static void Link(Container a, Container b)
        {
            if (a.InstanceId != b.InstanceId || a.Space != b.Space) return;
            if (!a.Neighbors.Contains(b)) a.Neighbors.Add(b);
            if (!b.Neighbors.Contains(a)) b.Neighbors.Add(a);
        }

        /// <summary>
        /// Every container adjacent to <paramref name="container"/> right now, into <paramref name="result"/>
        /// (cleared first): its static <see cref="Container.Neighbors"/> (baked and runtime) plus every dynamic
        /// container whose box currently touches it, and, for a dynamic container, the container its carrier sits in
        /// and every container its box touches. This is what the ghost band walks; use it instead of
        /// <see cref="Container.Neighbors"/> wherever a vehicle could be parked next door.
        /// </summary>
        public static void NeighborsOf(Container container, List<Container> result)
        {
            result.Clear();
            if (container == null) return;
            var bounds = container.WorldBounds;
            bounds.Expand(0.05f);
            var space = container.Space;
            if (!container.MayMove || container.FixedInFrame)
            {
                // A static box, or one fixed in a physics frame: its static neighbours are kept by registration.
                result.AddRange(container.Neighbors);
                // Only the carriers whose broad-phase buckets reach this box: a world with hundreds of vehicles
                // used to cost every static container a full scan of all of them, every tick, per entity. A box of
                // another space is measured in other coordinates and cannot touch this one.
                CollectDynamicIn(bounds, DynamicCandidates);
                for (int i = 0; i < DynamicCandidates.Count; i++)
                {
                    var d = DynamicCandidates[i];
                    if (d != container && d.InstanceId == container.InstanceId && d.Space == space && bounds.Intersects(d.WorldBounds)) result.Add(d);
                }
                return;
            }
            var enclosing = container.Parent;
            if (enclosing != null) result.Add(enclosing);
            if (_grid != null)
            {
                CollectAround(WorldOrigin.CellOf(bounds.center), Candidates);
                foreach (var c in Candidates) if (c != enclosing && c.InstanceId == container.InstanceId && c.Space == space && bounds.Intersects(c.WorldBounds)) result.Add(c);
            }
            else
            {
                for (int i = 0; i < Containers.Count; i++)
                {
                    var c = Containers[i];
                    if (c != enclosing && c.InstanceId == container.InstanceId && c.Space == space && bounds.Intersects(c.WorldBounds)) result.Add(c);
                }
            }
            if (RuntimeList.Count > 0)
            {
                CollectRuntimeIn(bounds, space, RuntimeCandidates);
                for (int i = 0; i < RuntimeCandidates.Count; i++)
                {
                    var c = RuntimeCandidates[i];
                    if (c != enclosing && c != container && c.InstanceId == container.InstanceId && c.Space == space && bounds.Intersects(c.WorldBounds)) result.Add(c);
                }
            }
            CollectDynamicIn(bounds, DynamicCandidates);
            for (int i = 0; i < DynamicCandidates.Count; i++)
            {
                var d = DynamicCandidates[i];
                if (d == container || d == enclosing || d.InstanceId != container.InstanceId || d.Space != space) continue;
                if (bounds.Intersects(d.WorldBounds)) result.Add(d);
            }
        }

        // ---------------------------------------------------------------------------------------- lookups

        /// <summary>
        /// The container whose volume holds the point; if none does, the nearest one. Containers may nest (an
        /// "outdoor" box enclosing per-building boxes, a ship inside the outdoor box): when several hold the point
        /// the smallest volume wins, so the most specific container is chosen. Pure geometry, so every process
        /// agrees. <paramref name="exclude"/> leaves one container out of the search.
        /// <para>
        /// <paramref name="subject"/> is the entity being placed, when there is one. The containers it carries,
        /// directly or through any chain of carriers (<see cref="Container.IsCarriedBy"/>), are skipped: its own
        /// box (its origin is inside it), and the box of a ship whose interior overlaps its own and which already
        /// rides inside it. The next smallest box holding the point wins instead, so two carriers whose interiors
        /// overlap end up one inside the other at most, never each inside the other.
        /// </para>
        /// </summary>
        public static Container Find(Vector3 worldPosition, Container exclude = null, ulong instanceId = 0, NetworkIdentity subject = null) =>
            Find(worldPosition, exclude, instanceId, subject, null, nearestFallback: true);

        /// <summary>
        /// The deepest container of space <paramref name="space"/> holding the point (a space is a framed container,
        /// whose frame-local coordinates the point is in, or null for the scope's own space), or null when none holds
        /// it: no nearest-box fallback. A framed container's own box is in the space around it, so it is a candidate
        /// there and never in its own space (see <see cref="Container.SignedDistanceInner"/> for that face).
        /// </summary>
        public static Container FindInSpace(Vector3 position, Container exclude, ulong instanceId, NetworkIdentity subject, Container space) =>
            Find(position, exclude, instanceId, subject, space, nearestFallback: false);

        private static Container Find(Vector3 worldPosition, Container exclude, ulong instanceId, NetworkIdentity subject, Container space, bool nearestFallback, ScopeCluster about = null)
        {
            Container inside = null, nearest = null;
            float insideVolume = float.MaxValue, nearestDist = float.MaxValue;
            if (_grid != null && space == null)
            {
                CollectAround(WorldOrigin.CellOf(worldPosition), Candidates);
                FindAmong(Candidates, worldPosition, exclude, instanceId, null, space, ref inside, ref insideVolume, ref nearest, ref nearestDist);
            }
            else FindAmong(Containers, worldPosition, exclude, instanceId, null, space, ref inside, ref insideVolume, ref nearest, ref nearestDist);
            if (RuntimeList.Count > 0)
            {
                CollectRuntimeAround(worldPosition, space, RuntimeCandidates);
                // A runtime box can be in the subject's subtree too (a room fixed in a ship): same check.
                FindAmong(RuntimeCandidates, worldPosition, exclude, instanceId, subject, space, ref inside, ref insideVolume, ref nearest, ref nearestDist);
            }
            // A carried box (a planet's) of another cluster of a clustered scope answers for where the point really is (D30).
            var from = space == null ? about ?? ScopeClusters.FromOf(instanceId, subject != null ? subject.Container : null, worldPosition) : null;
            FindAmong(DynamicList, worldPosition, exclude, instanceId, subject, space, ref inside, ref insideVolume, ref nearest, ref nearestDist, from);
            if (!nearestFallback) return inside;
            if (inside == null && nearest == null)
            {
                // Nothing near the point: fall back to the whole set so a far-away point still gets its nearest box.
                if (_grid != null) FindAmong(Containers, worldPosition, exclude, instanceId, null, space, ref inside, ref insideVolume, ref nearest, ref nearestDist);
                if (RuntimeList.Count > 0) FindAmong(RuntimeList, worldPosition, exclude, instanceId, subject, space, ref inside, ref insideVolume, ref nearest, ref nearestDist);
            }
            return inside ?? nearest;
        }

        private static void FindAmong(List<Container> list, Vector3 worldPosition, Container exclude, ulong instanceId, NetworkIdentity subject, Container space, ref Container inside, ref float insideVolume, ref Container nearest, ref float nearestDist, ScopeCluster from = null)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                if (c == null || c == exclude || c.InstanceId != instanceId) continue;
                // Boxes inside a physics frame are in that frame's coordinates, which overlap everybody else's.
                if (c.Space != space) continue;
                float d = c.SignedDistance(from != null ? ScopeClusters.Into(from, c, worldPosition) : worldPosition);
                // A box that holds the point may still not be the cell the point belongs to (D22): overlapping cells.
                if (d <= 0f && c.FixedParent != null && c.IsRuntime && RuntimeClaims != null && !RuntimeClaims(c, worldPosition)) continue;
                if (d <= 0f)
                {
                    // The deepest box on the branch wins, the smaller one breaking ties (docs/container-tree.md D3).
                    // For properly nested boxes that is the old smallest-volume answer; a ship parked across the
                    // corner of a smaller room is where it differs, and the tree is right there.
                    float volume = c.Volume;
                    if (inside != null)
                    {
                        int depth = c.Depth, best = inside.Depth;
                        if (depth < best || (depth == best && volume >= insideVolume)) continue;
                    }
                    // The chain walk only for a box that would win: most candidates lose first.
                    if (subject == null || (!c.IsCarriedBy(subject) && !InvertsNesting(c, subject)))
                    {
                        insideVolume = volume;
                        inside = c;
                    }
                }
                else if (d < nearestDist && (subject == null || (!c.IsCarriedBy(subject) && !InvertsNesting(c, subject))))
                {
                    nearestDist = d;
                    nearest = c;
                }
            }
        }

        /// <summary>
        /// A carrier with a physics frame of its own never goes inside a carried, framed box smaller than its own
        /// (<c>docs/container-tree.md</c> D26, NEB-496). Two framed carriers in one space, one docking in the other: when
        /// the small one's box holds the large one's origin (a ship set down over a carrier's deck), the large one would
        /// otherwise resolve into the ship, and the ship then be refused entry into the carrier it is standing in. The
        /// small one goes inside the large one instead, whichever of the two is resolved first.
        /// </summary>
        private static bool InvertsNesting(Container c, NetworkIdentity subject)
        {
            if (!c.OwnPhysicsFrame || !c.IsDynamic) return false;
            var own = subject.Carried;
            return own != null && own.OwnPhysicsFrame && c.Volume < own.Volume;
        }

        /// <summary>
        /// The container the entity should belong to after applying hysteresis: it must be at least
        /// <paramref name="hysteresis"/> meters inside a different container, and more than
        /// <paramref name="hysteresis"/> meters outside its current one, before we consider it moved.
        /// <paramref name="subject"/> is the entity being placed, as in <see cref="Find"/>: no container it carries,
        /// directly or through a chain of carriers, is ever the answer. A current container that is one (only
        /// possible from corrupt state) is left at once, with no hysteresis.
        /// </summary>
        /// <para>
        /// Physics frames (<c>docs/container-tree.md</c> §3): <paramref name="worldPosition"/> is in the space the
        /// entity lives in (<paramref name="current"/>'s <see cref="Container.InnerSpace"/>: frame-local coordinates
        /// inside a frame, the scope's own space otherwise), which is what its transform reads in simulation space.
        /// Past the frame's inner box by the hysteresis the answer is a container of the space around the frame (the
        /// entity is leaving it); a framed box in this space that takes the entity yields the deepest container of
        /// that frame (it is entering). Either way <see cref="NetworkIdentity.SetContainer"/> converts the pose, and
        /// the worker only lets the frame's pose owner do it (D15).
        /// </para>
        /// </summary>
        public static Container Resolve(Vector3 worldPosition, Container current, float hysteresis, NetworkIdentity subject = null)
        {
            if (current != null && subject != null && current.IsCarriedBy(subject))
                return Find(worldPosition, current, current.InstanceId, subject, current.Space, nearestFallback: true);
            if (current == null) { FullResolves++; RefusedNoCurrent++; return EnterFrames(Find(worldPosition, null, 0, subject), null, worldPosition, 0, subject); }
            if (!DisableFastResolve && StillAlone(worldPosition, current, hysteresis)) { FastResolves++; return current; }
            FullResolves++;
            ulong instanceId = current.InstanceId;
            var space = current.InnerSpace;
            if (space != null && space.SignedDistanceInner(worldPosition) > hysteresis)
            {
                // Leaving the frame: resolve at the same point seen from the space around it.
                var outerSpace = space.Space;
                var outer = PhysicsFrames.Convert(worldPosition, space, outerSpace);
                // Out into a scope's space simulated in clusters, where the point is another cluster's (open space beside a
                // planet): a box of that cluster, found where the point is about its origin (D30). SetContainer writes the
                // pose about the new box's cluster. A point no claim holds gets a cluster reserved there, the one the chunk
                // later registered at it joins; until a box of that cluster holds the point the entity stays in the frame,
                // past its face (D32, NEB-520). A box of the carrier's cluster, the fallback below, would hold it hundreds
                // of kilometres from that box, from where the next resolve takes it into the frame again.
                if (outerSpace == null && ScopeClusters.TryOutOf(TopOf(space), outer, true, out var there, out var thereAt))
                {
                    var across = Find(thereAt, space, instanceId, subject, null, nearestFallback: false);
                    if (across != null && ScopeClusters.In(there, across)) return across;
                    HeldAtExit++;
                    return current;
                }
                var found = outerSpace == null
                    ? Find(outer, space, instanceId, subject, null, nearestFallback: true)
                    : FindInSpace(outer, space, instanceId, subject, outerSpace) ?? outerSpace;
                // Out into a scope's space simulated in clusters: the point is about the carrier's cluster, so only a box of
                // that cluster can hold it; the scope's keep moves the entity to the cluster that owns where it is (D24).
                if (outerSpace == null) found = ScopeClusters.WithinClusterOf(found, space);
                return found ?? current;
            }
            var candidate = space == null
                ? Find(worldPosition, null, instanceId, subject, null, nearestFallback: true)
                : FindInSpace(worldPosition, null, instanceId, subject, space) ?? space;
            var resolved = ResolveAmong(worldPosition, current, candidate, hysteresis, space);
            return resolved == current ? current : EnterFrames(resolved, space, worldPosition, instanceId, subject);
        }

        /// <summary>Resolves that took the shortcut of <see cref="StillAlone"/>, and those that searched (<see cref="Resolve"/>); for tests and profiling.</summary>
        internal static int FastResolves, FullResolves;
        /// <summary>
        /// Resolves that kept an entity in the frame it was leaving because no box of the clustered scope's space holds
        /// the exit point yet (<c>docs/frame-clusters.md</c> D32): it leaves once a chunk is registered there. A count that
        /// keeps growing means nothing leases the space at a frame's edge.
        /// </summary>
        public static long HeldAtExit { get; private set; }
        /// <summary>Why a full search ran: no current box, a frame / moving / not-scope-space current box, the point outside it, a neighbour or a moving or carried box that might hold the point.</summary>
        internal static int RefusedNoCurrent, RefusedFrame, RefusedOutside, RefusedNeighbour, RefusedMoving;
        internal static void ResetResolveCounters() { FastResolves = FullResolves = RefusedNoCurrent = RefusedFrame = RefusedOutside = RefusedNeighbour = RefusedMoving = 0; }
        /// <summary>Tests: take the full search every time, the reference the shortcut must agree with.</summary>
        internal static bool DisableFastResolve;

        /// <summary>
        /// The point is inside <paramref name="current"/>, a box that stays where it is in the scope's own space, and
        /// no other box can hold it: then <see cref="Find"/> would answer <paramref name="current"/> and
        /// <see cref="Resolve"/> keeps it, whatever the hysteresis, so the search is skipped. Why hysteresis and
        /// overlap priority cannot matter: the search picks the deepest, then smallest, box holding the point and
        /// <c>ResolveAmong</c> only lets it replace the current box when it is another one; with no other box holding
        /// the point that candidate is the current box. A box that does hold the point, whether it would win the
        /// priority or not, makes this refuse, so every such case takes the search. Another box can hold
        /// the point only if it touches this one (its static <see cref="Container.Neighbors"/>, kept by registration)
        /// or it moves (carried or fixed in a carrier, scanned linearly like <see cref="Find"/> does); each is
        /// rejected by the sphere around its bounds (<see cref="MightHold"/>), which encloses the box however it is rotated. Anything unusual (a frame, a
        /// moving current box, the point outside it) takes the full search.
        /// <para>
        /// A box fixed inside a physics frame (a planet's chunk) is static in the frame's coordinates, which is what
        /// the point is in: it takes the shortcut too, as long as the point is not leaving the frame by the
        /// hysteresis (then the search decides where in the space around it goes), and only boxes of the same
        /// space, measured in the same coordinates, are asked whether they might hold the point.
        /// </para>
        /// </summary>
        private static bool StillAlone(Vector3 p, Container current, float hysteresis)
        {
            if (current.Index == ushort.MaxValue || current.OwnPhysicsFrame) { RefusedFrame++; return false; }
            Container space = null;
            if (current.MayMove)
            {
                if (!current.FixedInFrame) { RefusedFrame++; return false; }
                space = current.Space;
                if (space == null || space.Frame == null) { RefusedFrame++; return false; }
            }
            if (!current.Contains(p)) { RefusedOutside++; return false; }
            // A cell of a curved grid whose boxes overlap its neighbours' (D22): the point is its only while it claims it, and a
            // neighbour whose box holds the point can take it only when that neighbour claims it, as the search decides (FindAmong).
            if (!Claims(current, p)) { RefusedOutside++; return false; }
            if (space != null && space.SignedDistanceInner(p) > hysteresis) { RefusedFrame++; return false; }
            var neighbors = current.Neighbors;
            for (int i = 0; i < neighbors.Count; i++)
            {
                var n = neighbors[i];
                // A neighbour is static in these coordinates, its cached box exact: asked whether it holds the point, as Find asks
                // (the enclosing sphere of a turned cube-sphere chunk holds most points near its edges, and each sent the point to
                // the dearer claims test).
                if (n != null && n.Contains(p) && Claims(n, p)) { RefusedNeighbour++; return false; }
            }
            for (int i = 0; i < MovingRuntime.Count; i++)
            {
                var m = MovingRuntime[i];
                if (m != null && m != current && m.Space == space && MightHold(m, p) && Claims(m, p)) { RefusedMoving++; return false; }
            }
            // The carriers near the point only, from the carried-box broad phase (padded by a bucket for what moved since it was built, as
            // NeighborsOf uses it): every resolve scanned every carrier, and the carriers grow with the players (their ships and vehicles).
            List<Container> carriers = DynamicList;
            if (DynamicList.Count > DynamicHashThreshold) { CollectDynamicIn(new Bounds(p, Vector3.zero), AloneCandidates); carriers = AloneCandidates; }
            // A carried box of another cluster of a clustered scope, at where the point really is (D30). The broad phase above is
            // in the shared scene's coordinates, so with clusters every carrier is asked.
            var from = space == null ? ScopeClusters.FromOf(current.InstanceId, current, p) : null;
            if (from != null) carriers = DynamicList;
            for (int i = 0; i < carriers.Count; i++)
            {
                var d = carriers[i];
                if (d != null && d != current && d.Space == space && MightHold(d, from != null ? ScopeClusters.Into(from, d, p) : p)) { RefusedMoving++; return false; }
            }
            return true;
        }

        private static readonly List<Container> AloneCandidates = new List<Container>();

        /// <summary>The top container of a space's chain: the one standing in the scope's own space.</summary>
        private static Container TopOf(Container space)
        {
            var top = space;
            for (int i = 0; top != null && top.Space != null && i <= ChainBound; i++) top = top.Space;
            return top;
        }

        /// <summary>Whether a runtime cell placed inside another container claims a point its box holds (<see cref="RuntimeClaims"/>, D22); true for every other box.</summary>
        private static bool Claims(Container c, Vector3 p) =>
            RuntimeClaims == null || !c.IsRuntime || c.FixedParent == null || RuntimeClaims(c, p);

        /// <summary>
        /// Whether the point could be in the box. An axis-aligned box is its <see cref="Container.WorldBounds"/>,
        /// so the answer is exact (a chunk of a grid is, and a point in the next chunk is no candidate). A turned box
        /// is not: the bounds are its size about its centre, not turned with it, so a rotated ship's real box reaches
        /// outside them, and the answer is the sphere that encloses it however it is turned: conservative.
        /// </summary>
        private static bool MightHold(Container c, Vector3 p) => c.MightHold(p);

        /// <summary>The carried and moving runtime boxes as they stand now (bounds, axis flag), for <see cref="AnyMovingBoxMightHold"/>.</summary>
        internal static void SnapshotMovingBoxes()
        {
            MovingSnapshot.Clear();
            for (int i = 0; i < DynamicList.Count; i++) { var d = DynamicList[i]; if (d != null) MovingSnapshot.Add((d, d.Space, d.WorldBounds, d.IsAxisAligned)); }
            for (int i = 0; i < MovingRuntime.Count; i++) { var m = MovingRuntime[i]; if (m != null) MovingSnapshot.Add((m, m.Space, m.WorldBounds, m.IsAxisAligned)); }
        }

        /// <summary>
        /// Whether a carried or moving runtime box of space <paramref name="space"/> other than <paramref name="except"/> might hold the point (in
        /// that space's coordinates), as <see cref="SnapshotMovingBoxes"/> took them.
        /// </summary>
        internal static bool AnyMovingBoxMightHold(Vector3 p, Container except, Container space)
        {
            var from = space == null && except != null ? ScopeClusters.FromOf(except.InstanceId, except, p) : null;
            for (int i = 0; i < MovingSnapshot.Count; i++)
            {
                var (c, s, b, axis) = MovingSnapshot[i];
                if (c == except || s != space) continue;
                // A carried box of another cluster, at where the point really is (D30).
                var q = from != null ? ScopeClusters.Into(from, c, p) : p;
                if (axis ? b.Contains(q) : (q - b.center).sqrMagnitude <= b.extents.sqrMagnitude) return true;
            }
            return false;
        }

        private static readonly List<(Container, Container, Bounds, bool)> MovingSnapshot = new List<(Container, Container, Bounds, bool)>();

        /// <summary>The hysteresis rule between the current box and the best candidate, both measured in <paramref name="space"/>.</summary>
        private static Container ResolveAmong(Vector3 p, Container current, Container candidate, float hysteresis, Container space)
        {
            if (candidate == null || candidate == current) return current;
            if (current.ContainsIn(p, space))
            {
                // Still inside the current box but a nested (smaller) container now claims the point: enter it once
                // we are past the hysteresis band.
                return DistanceIn(candidate, p, space) <= -hysteresis ? candidate : current;
            }
            // Outside the current box: stay until clearly out of it, through any face. Depth inside a box ignores the
            // floor (see Container.SignedDistance), so entering a nested box through its floor - a pawn at the top of
            // a ship's ramp - has no band on that side; without this one on the way out, an entity standing at the
            // floor would flip every tick, and every flip is a handover when the box belongs to another worker.
            if (DistanceIn(current, p, space) <= hysteresis) return current;
            return DistanceIn(candidate, p, space) <= -hysteresis ? candidate : current;
        }

        /// <summary>A box's signed distance to a point of <paramref name="space"/>: the frame's own inner face when the box owns that space.</summary>
        private static float DistanceIn(Container c, Vector3 p, Container space) => c == space ? c.SignedDistanceInner(p) : c.SignedDistance(p);

        /// <summary>
        /// The answer took the entity into a framed box: it is entering that frame, so the deepest container of the
        /// frame holding the converted point is the real answer (the frame itself when none does). Repeats for a
        /// frame inside a frame; bounded by the chain bound like every other walk.
        /// </summary>
        internal static Container EnterFrames(Container resolved, Container space, Vector3 p, ulong instanceId, NetworkIdentity subject)
        {
            for (int hops = 0; resolved != null && resolved.OwnPhysicsFrame && resolved.Space == space && hops <= ChainBound; hops++)
            {
                if (subject != null && resolved.IsCarriedBy(subject)) return resolved;
                p = PhysicsFrames.Convert(p, space, resolved);
                space = resolved;
                resolved = FindInSpace(p, null, instanceId, subject, space) ?? space;
            }
            return resolved;
        }

        /// <summary>
        /// Where an entity placed at an absolute point of its scope goes (<see cref="NetworkIdentity.PlaceAtAbsolute"/>,
        /// <c>docs/frame-clusters.md</c> D33): the deepest container holding the point, frames entered, or null when none
        /// does. In a scope simulated in clusters the point is read about the cluster that owns it (the claim that holds it,
        /// or one reserved there, as <see cref="ToFrame(Double3, ulong)"/> reserves), and only a box of that cluster, or a
        /// carried box of another (a planet's, D30), can hold it. <paramref name="frame"/> is the outermost frame entered
        /// (null for none) and <paramref name="local"/> the point in its coordinates (the scope's own space for null),
        /// composed in double from the carrier's pose about its own cluster; <paramref name="rotation"/> is turned the same way.
        /// </summary>
        internal static Container FindAtAbsolute(Double3 absolute, ulong instanceId, NetworkIdentity subject, out Container frame, out Double3 local, ref Quaternion rotation)
        {
            frame = null;
            var cluster = ScopeClusters.ForAbsolute(instanceId, absolute, reserve: true);
            local = cluster != null ? absolute + cluster.OriginOffset : ToFramePrecise(absolute, instanceId);
            var p = local.ToVector3();
            var found = Find(p, null, instanceId, subject, null, nearestFallback: false, cluster);
            if (found == null) return null;
            if (cluster != null && !ScopeClusters.In(cluster, found))
            {
                // Only a carried box of another cluster answers for a point about this one (D30): it is about the box's cluster.
                var its = ScopeClusters.ClusterOf(found);
                if (!found.IsDynamic || its == null) return null;
                local = absolute + its.OriginOffset;
                p = local.ToVector3();
            }
            var into = EnterFrames(found, null, p, instanceId, subject);
            for (var s = into != null ? into.InnerSpace : null; s != null; s = s.Space) if (s.Space == null) frame = s;
            if (frame == null) return into;
            // Into the outermost frame from its carrier's pose in the scope's space, both about the carrier's cluster: a
            // conversion from the scope's space would guess the point's cluster from the claim it falls in.
            PhysicsFrames.PoseInSpace(frame.transform, null, out var at, out var turn, out var scale);
            var inverse = Quaternion.Inverse(turn);
            var d = PhysicsFrames.Rotate(inverse, local - at);
            local = new Double3(scale.x != 0f ? d.X / scale.x : d.X, scale.y != 0f ? d.Y / scale.y : d.Y, scale.z != 0f ? d.Z / scale.z : d.Z);
            rotation = inverse * rotation;
            return into;
        }

        /// <summary>
        /// Every container whose box (grown by <paramref name="margin"/>) the segment <paramref name="a"/>-<paramref name="b"/>
        /// passes through, appended to <paramref name="result"/>. Nested containers are all reported: an entity in a
        /// building is in the building's box and in the outdoor box around it. This is what a hitscan or a line of
        /// sight uses to find out which workers, besides itself, could own something along the ray. In a gridded
        /// world only the cells the segment's bounds touch are visited; runtime containers are found through their
        /// hash and dynamic containers are always tested.
        /// </summary>
        public static void Along(Vector3 a, Vector3 b, float margin, List<Container> result, ulong instanceId = 0)
        {
            for (int i = 0; i < DynamicList.Count; i++)
                if (DynamicList[i].InstanceId == instanceId && DynamicList[i].IntersectsSegment(a, b, margin, out _, out _)) result.Add(DynamicList[i]);
            if (RuntimeList.Count > 0)
            {
                var box = new Bounds();
                box.SetMinMax(Vector3.Min(a, b) - Vector3.one * margin, Vector3.Max(a, b) + Vector3.one * margin);
                CollectRuntimeIn(box, RuntimeCandidates);
                for (int i = 0; i < RuntimeCandidates.Count; i++)
                    if (RuntimeCandidates[i].InstanceId == instanceId && RuntimeCandidates[i].IntersectsSegment(a, b, margin, out _, out _)) result.Add(RuntimeCandidates[i]);
            }
            if (_grid == null)
            {
                for (int i = 0; i < Containers.Count; i++)
                    if (Containers[i].InstanceId == instanceId && Containers[i].IntersectsSegment(a, b, margin, out _, out _)) result.Add(Containers[i]);
                return;
            }
            var min = WorldOrigin.CellOf(Vector3.Min(a, b) - Vector3.one * margin);
            var max = WorldOrigin.CellOf(Vector3.Max(a, b) + Vector3.one * margin);
            for (int x = min.x - 1; x <= max.x + 1; x++)
                for (int y = min.y - 1; y <= max.y + 1; y++)
                    for (int z = min.z - 1; z <= max.z + 1; z++)
                    {
                        if (!_grid.TryGetValue(new Vector3Int(x, y, z), out var list)) continue;
                        for (int i = 0; i < list.Count; i++)
                            if (list[i].InstanceId == instanceId && list[i].IntersectsSegment(a, b, margin, out _, out _)) result.Add(list[i]);
                    }
        }

        /// <summary>
        /// Record a control-plane lease on its container. A lease for a dynamic or runtime container that is not
        /// resident yet is kept and applied when it registers. <paramref name="state"/> is the lease state
        /// (<see cref="LeaseState"/>); for a dynamic container only <see cref="LeaseState.Pinned"/> changes who owns it.
        /// </summary>
        public static void ApplyLease(string containerId, string workerId, ushort workerIndex, ulong epoch, string state = LeaseState.Active)
        {
            var c = FindById(containerId);
            if (c == null)
            {
                if (IsDynamicId(containerId) || IsRuntimeId(containerId)) PendingLeases[containerId] = new PendingLease { WorkerId = workerId ?? "", WorkerIndex = workerIndex, Epoch = epoch, State = state ?? "" };
                return;
            }
            c.OwnerWorkerId = workerId ?? "";
            c.OwnerWorkerIndex = workerIndex;
            c.LeaseEpoch = epoch;
            c.LeaseState = state ?? "";
        }

        /// <summary>A lease row went away (a carrier despawned, a runtime container was retired): forget whatever was recorded for it.</summary>
        public static void ForgetLease(string containerId)
        {
            PendingLeases.Remove(containerId);
            var c = FindById(containerId);
            if (c == null || (!c.IsDynamic && !c.IsRuntime)) return;
            c.OwnerWorkerId = "";
            c.OwnerWorkerIndex = ushort.MaxValue;
            c.LeaseState = "";
        }

        /// <summary>Tell listeners (world streaming, overlays) that a batch of <see cref="ApplyLease"/> calls is complete.</summary>
        public static void NotifyLeasesChanged() => LeasesChanged?.Invoke();
    }
}
