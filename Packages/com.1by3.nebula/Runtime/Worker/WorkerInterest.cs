using System;
using System.Collections.Generic;
using System.Diagnostics;
using Nebula.World;
using UnityEngine;

namespace Nebula
{
    /// <summary>
    /// The worker's half of interest management: an index of the entities this worker owns keyed by
    /// region, one subscription set per gateway link, and the mask arithmetic that decides which gateways hear about
    /// each entity.
    /// <para>
    /// Before v17 a worker announced every authoritative entity to every gateway on <c>Hello</c> and streamed all of
    /// them every tick, so a gateway's ingest grew with the world rather than with its clients. Now a gateway is told
    /// only what it subscribed: the regions its clients' foci cover, the entities it named explicitly, the pawns of
    /// the sessions it speaks for, and the always-relevant ones. Everything here is keyed by <b>absolute</b> world
    /// position in double, so a floating-origin shift changes no key and never causes a mass rebucket.
    /// </para>
    /// </summary>
    public sealed partial class NebulaWorker
    {
        /// <summary>What a gateway link is told about one entity, accumulated once per tick in <see cref="_entityMask"/>.</summary>
        private readonly Dictionary<ulong, ulong> _entityMask = new Dictionary<ulong, ulong>();
        /// <summary>Authoritative entities by region (or in the wide / global lists). Keys are absolute; see <see cref="RegionOf"/>.</summary>
        private readonly InterestIndex<NetworkIdentity> _index = new InterestIndex<NetworkIdentity>();
        private readonly RegionPublisher _publisher = new RegionPublisher();
        /// <summary>Gateway peer per mask bit; null where the bit is free.</summary>
        private readonly Peer[] _gatewayBits = new Peer[RegionPublisher.MaxGateways];
        /// <summary>
        /// Gateways past <see cref="RegionPublisher.MaxGateways"/>: there is no bit left for them, so they cannot be
        /// filtered and receive everything (correct, but unfiltered). Loudly reported once per link.
        /// </summary>
        private readonly List<Peer> _unmaskedGateways = new List<Peer>();
        /// <summary>netId → gateways that named it in <c>InterestSubscribe.Entities</c>. Rebuilt on every committed apply.</summary>
        private readonly Dictionary<ulong, ulong> _explicitMask = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, ulong> _explicitPrevious = new Dictionary<ulong, ulong>();
        /// <summary>netId → gateways a wide entity currently reaches. Re-evaluated at <see cref="InterestSettings.EvalHz"/>, with the exit margin as hysteresis.</summary>
        private readonly Dictionary<ulong, ulong> _wideMask = new Dictionary<ulong, ulong>();
        private readonly List<ulong> _wideScratch = new List<ulong>();
        /// <summary>
        /// Scratch for publishing a carrier's subtree when it changes bucket. Reused, so a ship that
        /// crosses a region edge allocates nothing and one that carries nothing costs a single list entry.
        /// </summary>
        private readonly CarriedTransition _carried = new CarriedTransition();
        /// <summary>Cached delegate for <see cref="CarriedTransition"/>, so a rebucket allocates no closure.</summary>
        private Func<ulong, ulong> _wideMaskOf;
        /// <summary>Entities whose carried subtree has to leave <see cref="_wideMask"/> once a transition is published.</summary>
        private readonly List<ulong> _wideStale = new List<ulong>();
        /// <summary>Entities already reported for a refused carrier link, so a cycle is logged once and not per tick.</summary>
        private readonly HashSet<ulong> _carrierCycleWarned = new HashSet<ulong>();
        /// <summary>
        /// The handoff in flight, if any: how deep the recursive transfer is and which passengers are leaving with
        /// the carrier being handed to another worker right now. A handoff moves the whole subtree — the carrier
        /// first, then its contents, on the same ordered stream — so taking the carrier out of the index in
        /// between is not an orphaning and must publish nothing for them. Populated by
        /// <see cref="CollectHandoverFollowers"/> for the duration of the outermost transfer and empty otherwise,
        /// so no steady-state path pays for it.
        /// </summary>
        private readonly HandoverScope _handover = new HandoverScope();
        /// <summary>This tick's entities grouped by the exact set of gateways they go to, so one batch serves them all.</summary>
        private readonly Dictionary<ulong, List<NetworkIdentity>> _byMask = new Dictionary<ulong, List<NetworkIdentity>>();
        private readonly Stack<List<NetworkIdentity>> _maskListPool = new Stack<List<NetworkIdentity>>();
        private readonly List<ulong> _maskOrder = new List<ulong>();
        private readonly List<NetworkIdentity> _spawnOrder = new List<NetworkIdentity>();
        /// <summary>Carrier depth per <see cref="_spawnOrder"/> entry, so ordering a snapshot costs one index walk each.</summary>
        private readonly List<int> _spawnDepth = new List<int>();
        private readonly Dictionary<Container, int> _containerCounts = new Dictionary<Container, int>();

        private InterestSettings _interest = InterestSettings.Default;
        private InterestGrid _interestGrid;
        private Vector3Int _originCell;
        private Vector3 _originCellSize;
        private float _nextWideEval;
        private float _nextPartitionCheck;
        private float _nextPartitionLog;
        private bool _interestCountMismatchLogged;
        private readonly Stopwatch _filterWatch = new Stopwatch();
        private static readonly ProfileSection ProfInterest = NebulaProfiler.Section("interest");

        /// <summary>Seconds between two "partition this container" log lines, however often the condition holds.</summary>
        private const float PartitionWarnLogSeconds = 60f;

        // ------------------------------------------------------------------------------------------- public state

        /// <summary>The grid this worker makes region ids with; a gateway subscribing with a different one is rejected.</summary>
        public InterestGrid InterestGrid => _interestGrid;
        /// <summary>Regions at least one gateway subscribes here.</summary>
        public int SubscribedRegions => _publisher.SubscribedRegions;
        /// <summary>Authoritative entities that are in every client's set, so gateways must link this worker to hear them.</summary>
        public bool HasGlobalEntities => _index.GlobalCount > 0;
        /// <summary>Whether this worker is authoritative for an entity with a far relevance radius (reported in the heartbeat, NEB-388).</summary>
        public bool HasFarEntities { get; private set; }
        /// <summary>Far-tier entries sent to gateways (one per entity per gateway mask send), for diagnostics and tests.</summary>
        public long FarEntriesSent { get; private set; }
        /// <summary>State entries actually sent to gateways since start-up, and what an unfiltered worker would have sent.</summary>
        public long InterestEntriesSent { get; private set; }
        public long InterestEntriesTotal { get; private set; }
        /// <summary>Bytes of world state actually sent, and what the same tick would have cost sent to every gateway.</summary>
        public long InterestBytesSent { get; private set; }
        public long InterestBytesUnfiltered { get; private set; }
        /// <summary>Smoothed milliseconds per tick spent deciding who hears about what.</summary>
        public float InterestFilterMs { get; private set; }
        /// <summary>Non-empty while this worker wants the world partitioned; shown on the dashboard and logged once a minute.</summary>
        public string PartitionWarning { get; private set; } = "";

        /// <summary>Per gateway link, what interest management is doing for it. For telemetry and the debug overlay.</summary>
        public struct GatewayInterest
        {
            public string GatewayId;
            public int Regions;
            public int Foci;
            public int ExplicitEntities;
            public long EntriesSent;
            public long BytesSent;
        }

        /// <summary>Snapshot the per-gateway interest counters into <paramref name="result"/> (cleared first). Main thread.</summary>
        public void CopyGatewayInterest(List<GatewayInterest> result)
        {
            result.Clear();
            for (int i = 0; i < _gateways.Count; i++)
            {
                var g = _gateways[i];
                var receiver = g.Subscription;
                result.Add(new GatewayInterest
                {
                    GatewayId = g.Id,
                    Regions = receiver != null ? receiver.Count : 0,
                    Foci = receiver != null ? receiver.FociRegions.Count : 0,
                    ExplicitEntities = receiver != null ? receiver.Entities.Count : 0,
                    EntriesSent = g.EntriesSent,
                    BytesSent = g.BytesSent,
                });
            }
        }

        // ------------------------------------------------------------------------------------------- set-up

        /// <summary>Resolve the interest settings and the grid from the config. Called once, from <see cref="Initialize"/>.</summary>
        private void InitializeInterest()
        {
            _interest = Config.ToInterestSettings();
            _interestGrid = Config.ToInterestGrid();
            _wideMaskOf = WideMaskOf;
            CacheOrigin();
            // The issues themselves are logged once by NebulaBootstrap; this line is what the worker actually runs on.
            NebulaLog.Info($"interest: radius {_interest.Radius} m (+{_interest.ExitMargin} exit), {_interestGrid}, eval {_interest.EvalHz} Hz");
        }

        // ------------------------------------------------------------------------------------------- keys

        /// <summary>
        /// Cache the floating origin for this tick. Keys are made from absolute coordinates, so the conversion has to
        /// use the same origin for every entity in a tick even if the streamer shifts in the middle of a frame.
        /// </summary>
        private void CacheOrigin()
        {
            var world = WorldOrigin.Definition;
            _originCell = world != null ? WorldOrigin.Cell : Vector3Int.zero;
            _originCellSize = world != null ? world.CellSize : Vector3.zero;
        }

        /// <summary>A frame position as absolute world coordinates, in double: the only input a region key is made from.</summary>
        private void ToAbsolute(Vector3 frame, out double x, out double y, out double z) =>
            ToAbsolute(_originCell, _originCellSize, frame, out x, out y, out z);

        /// <summary>
        /// Frame position plus floating origin as an absolute position, in double. Pure: this is the whole reason
        /// a region key does not move when the origin does, so it is worth being able to test on its own.
        /// </summary>
        internal static void ToAbsolute(Vector3Int originCell, Vector3 cellSize, Vector3 frame, out double x, out double y, out double z)
        {
            x = (double)originCell.x * cellSize.x + frame.x;
            y = (double)originCell.y * cellSize.y + frame.y;
            z = (double)originCell.z * cellSize.z + frame.z;
        }

        /// <summary>The region a frame position falls in for a given origin. Pure counterpart of <see cref="RegionOf"/>.</summary>
        internal static ulong RegionOfFrame(in InterestGrid grid, Vector3Int originCell, Vector3 cellSize, Vector3 frame)
        {
            ToAbsolute(originCell, cellSize, frame, out double x, out double y, out double z);
            return grid.RegionOf(x, y, z);
        }

        /// <summary>
        /// A frame position of a given scope as absolute world coordinates. Every scope with an origin frame of its
        /// own converts through <i>its</i> origin (<c>docs/scope-frames.md</c> D4); the public world, and every
        /// scope that shares its frame, uses the origin cached for this tick exactly as before. A scoped frame is
        /// read live rather than cached: a scope's origin only moves in <c>NebulaChunkedWorld.Update</c>, which runs
        /// at execution order −500, before any tick work.
        /// </summary>
        private void ToAbsolute(NetworkIdentity e, out double x, out double y, out double z) => ToAbsolute(e, out x, out y, out z, out _);

        /// <summary>
        /// The same, and the region space the position is in (<see cref="RegionSpaceOf"/>): inside a physics frame with
        /// regions of its own the position is frame-local (the frame's own origin taken off, D19), elsewhere it is
        /// absolute in the entity's scope.
        /// </summary>
        private void ToAbsolute(NetworkIdentity e, out double x, out double y, out double z, out ulong frameKey)
        {
            var position = RegionSpaceOf(e, out var space);
            frameKey = space != null ? RegionKeys.FrameKeyOf(space.Ref) : 0UL;
            if (space != null)
            {
                // Frame-local, in double: the frame's origin taken off (D19; on a worker it sits in the root's children, D1).
                // Through the entity's own cluster when the frame has several (docs/frame-clusters.md §5).
                Double3 local;
                using (PhysicsFrames.Enter(e)) local = space.Frame != null && space.Frame.Cluster.Root != null ? space.Frame.SimulationToLocalQuiet(position) : Double3.From(position);
                x = local.X; y = local.Y; z = local.Z;
                return;
            }
            var frame = Nebula.World.ScopeFrames.Of(e.InstanceId);
            if (frame.IsPublic) { ToAbsolute(position, out x, out y, out z); return; }
            // Through the origin of the scope cluster the entity stands in when its scope has several (frame-clusters.md D26):
            // the frame's cell answers for the current cluster, which Enter makes the entity's.
            Vector3Int cell;
            using (PhysicsFrames.Enter(e)) cell = frame.Cell;
            ToAbsolute(cell, frame.CellSize, position, out x, out y, out z);
        }

        /// <summary>
        /// Where an entity is for interest management and in which region space: the innermost physics frame with
        /// regions of its own (<see cref="FrameInterestMode.OwnRegions"/>) that it is in, or its scope. Frames in
        /// between that publish with their carrier are converted out of, so a crate on the deck of a ship with a frame
        /// of its own is bucketed where the ship is (<c>docs/container-tree.md</c> D18).
        /// </summary>
        internal static Vector3 RegionSpaceOf(NetworkIdentity e, out Container space)
        {
            var position = e.transform.position;
            space = e.Space;
            int hops = 0;
            while (space != null && space.FrameInterest != FrameInterestMode.OwnRegions && hops++ <= ContainerRegistry.ChainBound)
            {
                position = PhysicsFrames.Convert(position, space, space.Space);
                space = space.Space;
            }
            return position;
        }

        /// <summary>
        /// The region an entity belongs in: its absolute position in its own scope's frame, packed, and salted with
        /// that scope (<see cref="RegionKeys"/>) so two scopes standing on the same ground are two sets of regions.
        /// Origin-shift invariant by construction. Inside a physics frame with regions of its own, the frame's local
        /// position and the frame's salt (docs/container-tree.md D18).
        /// </summary>
        private ulong RegionOf(NetworkIdentity e)
        {
            ToAbsolute(e, out double x, out double y, out double z, out ulong frameKey);
            return RegionKeys.Salt(_interestGrid.RegionOf(x, y, z), e.InstanceId, frameKey);
        }

        /// <summary>The salt an entity's wide-match foci are unsalted with: its scope's, and its frame's when it is in one with regions of its own.</summary>
        private static ulong RegionSaltOf(NetworkIdentity e)
        {
            RegionSpaceOf(e, out var space);
            return RegionKeys.SaltOf(e.InstanceId, space != null ? RegionKeys.FrameKeyOf(space.Ref) : 0UL);
        }

        /// <summary>
        /// Where an entity belongs in the index and how far it reaches: always-relevant prefabs are global, a prefab
        /// whose own relevance radius exceeds the mesh radius is wide (a client's region scan would never find it),
        /// everything else is bucketed by region. Pure, so the decision is testable without a mesh.
        /// </summary>
        internal static InterestPlacement PlacementOf(bool alwaysRelevant, float relevanceRadius, in InterestSettings settings, out float radius)
        {
            radius = relevanceRadius > 0 ? Math.Min(relevanceRadius, settings.MaxRadius) : settings.Radius;
            if (alwaysRelevant) return InterestPlacement.Global;
            return radius > settings.Radius ? InterestPlacement.Wide : InterestPlacement.Region;
        }

        /// <summary>
        /// Which gateways hear about one entity: the ones subscribing its region (or reached by it, when it is wide,
        /// or every link, when it is global), plus the ones that named it explicitly, plus the gateway speaking for
        /// its owner. Pure: the four inputs are looked up once per tick and combined here.
        /// </summary>
        internal static ulong EffectiveMask(InterestPlacement placement, ulong regionMask, ulong wideMask, ulong linkedMask, ulong stickyMask)
        {
            ulong spatial = placement switch
            {
                InterestPlacement.Global => linkedMask,
                InterestPlacement.Wide => wideMask,
                _ => regionMask,
            };
            return spatial | stickyMask;
        }

        /// <summary>
        /// An entity moved from one region to another: which gateways have never heard of it and need a spawn, and
        /// which subscribed only the region it left and are told to forget it. <paramref name="stickyMask"/> is the
        /// set that keeps it regardless of region (its owner's gateway, explicit subscribers), which must never be
        /// sent a forget: the entity is still theirs. Pure.
        /// </summary>
        internal static void RebucketBits(ulong fromMask, ulong toMask, ulong stickyMask, out ulong spawn, out ulong forget)
        {
            spawn = toMask & ~fromMask & ~stickyMask;
            forget = fromMask & ~toMask & ~stickyMask;
        }

        // ------------------------------------------------------------------------------------------- index upkeep

        /// <summary>
        /// This worker gained authority over an entity: index it, and link it to its carrier. The
        /// placement decided here is the entity's <b>own</b>; while it rides in something,
        /// <see cref="InterestIndex{T}"/> publishes it exactly where its root carrier is published,
        /// so a crate's own <c>AlwaysRelevant</c> never reaches a gateway on the other side of the world.
        /// </summary>
        private void InterestAdd(NetworkIdentity e)
        {
            if (e == null || e.NetId == 0) return;
            CacheOrigin(); // a spawn can happen outside the tick, before this frame's origin was cached
            var placement = PlacementOf(e.AlwaysRelevant, e.RelevanceRadius, _interest, out _);
            // A carrier stays a region entity: InterestIndex moves a carrier's subtree only when the carrier is
            // bucketed by region (design D3), so a ship in the wide or global list would leave everything riding in it
            // bucketed wherever it was boarded. Its own radius (or always-relevance) is honoured as a *reach* on top of
            // its region instead (NEB-391): the gateways it reaches are sent the ship and its whole subtree, and keep
            // getting its state, exactly as the subscribers of its region do.
            if (placement != InterestPlacement.Region && IsCarrier(e))
            {
                _index.Add(e.NetId, RegionOf(e), e);
                _reach[e.NetId] = 0UL;
                LinkCarrier(e, CarrierOf(e));
                _reach[e.NetId] = ReachMatch(e, 0UL);
                return;
            }
            _reach.Remove(e.NetId);
            switch (placement)
            {
                case InterestPlacement.Global: _index.AddGlobal(e.NetId, e); break;
                case InterestPlacement.Wide: _index.AddWide(e.NetId, e); break;
                default: _index.Add(e.NetId, RegionOf(e), e); break;
            }
            LinkCarrier(e, CarrierOf(e));
        }

        /// <summary>
        /// <see cref="InterestAdd"/>, the entity's own announcement, and — when passengers were already waiting
        /// for it — the transition its arrival caused for them. This is how an entity this worker has just
        /// gained joins the publication, and the three steps are in this order for a reason.
        /// <para>
        /// A passenger can be indexed before the carrier its container names: until the carrier exists the
        /// index has nowhere to seat it, so it sits on its own placement and is published from there. Adding
        /// the carrier re-seats the <b>whole</b> pending subtree into the carrier's placement, and
        /// nothing else would ever tell the gateways: an always-relevant passenger that every gateway in the
        /// mesh holds has to be forgotten by the ones the carrier is nowhere near, or they cache it for ever.
        /// Capturing before the placement and resolving after it turns that implicit reseating into the same
        /// spawns and forgets a rebucket would send — and the carrier is announced in between, so a gateway
        /// hearing about a passenger for the first time has already been given the container it names.
        /// </para>
        /// </summary>
        private void InterestAddAndAnnounce(NetworkIdentity e, string[] followers)
        {
            if (e == null || e.NetId == 0) return;
            bool pending = _index.HasCarried(e.NetId);
            if (pending) _carried.Capture(_index, e.NetId, _publisher, _wideMaskOf, _reachMaskOf);
            InterestAdd(e);
            AnnounceToRelevantGateways(e, followers);
            if (pending) PublishCarried();
        }

        /// <summary>
        /// Link an entity to its carrier, reporting a refused link. A cycle ("this crate is inside itself") is a
        /// bug in whatever decides what is inside what, and the index keeps the link it had rather than accept a
        /// subtree it could not walk; saying so once per entity is the only way it is ever noticed.
        /// </summary>
        private CarrierLink LinkCarrier(NetworkIdentity e, ulong carrier)
        {
            var result = _index.SetCarrier(e.NetId, carrier);
            if (result == CarrierLink.Cycle && _carrierCycleWarned.Add(e.NetId))
                NebulaLog.Error($"entity #{e.NetId} cannot be carried by #{carrier}: that would put it inside itself. The link is refused and #{e.NetId} keeps carrier #{_index.CarrierOf(e.NetId)}; fix whatever parented these containers.");
            else if (result != CarrierLink.Cycle) _carrierCycleWarned.Remove(e.NetId);
            return result;
        }

        /// <summary>
        /// Whether this entity is itself a container other entities ride in for interest (a ship, a lift): a
        /// <see cref="Container"/> on its root, which is what makes a container carried (<c>docs/container-tree.md</c> D21),
        /// read from the object rather than from the registration so a copy whose box another copy registered still
        /// counts. A carrier whose frame has regions of its own (a planet) is not one: what is on it is bucketed in its regions.
        /// </summary>
        private static bool IsCarrier(NetworkIdentity e)
        {
            var box = e.GetComponent<Container>();
            return box != null && !OwnsRegions(box);
        }

        private static bool OwnsRegions(Container c) => c.OwnPhysicsFrame && c.FrameInterest == FrameInterestMode.OwnRegions;

        // ------------------------------------------------------------------------------------------- carrier reach (NEB-391)

        /// <summary>
        /// Carriers whose own relevance radius is over the mesh radius (or that are always relevant), with the gateways
        /// that radius reaches: matched at the interest rate against each gateway's foci, as a wide entity is. The carrier
        /// stays bucketed by region, and everything riding in it is published to its region's subscribers <b>and</b> to
        /// these, so a ship and its crew are seen together out to the ship's radius (NEB-391).
        /// </summary>
        private readonly Dictionary<ulong, ulong> _reach = new Dictionary<ulong, ulong>();
        private readonly List<NetworkIdentity> _reachSubtree = new List<NetworkIdentity>();
        private readonly List<ulong> _reachIds = new List<ulong>();
        private Func<ulong, ulong> _reachMaskOfCached;
        private Func<ulong, ulong> _reachMaskOf => _reachMaskOfCached ??= ReachOfRoot;

        /// <summary>The reach of the root carrier an entity rides in (or of the entity itself, when it is one); 0 when it has none.</summary>
        private ulong ReachOfRoot(ulong netId)
        {
            if (_reach.Count == 0) return 0;
            ulong root = _index.RootOf(netId);
            return _reach.TryGetValue(root, out ulong mask) ? mask : 0;
        }

        /// <summary>Whether this worker holds the reach of a carrier (for tests and diagnostics).</summary>
        internal bool TryGetCarrierReach(ulong netId, out ulong mask) => _reach.TryGetValue(netId, out mask);

        /// <summary>
        /// The gateways a reaching carrier reaches now: every link when it is always relevant, else the ones with a focus
        /// within its radius (and, for those that already have it, its radius plus the exit margin).
        /// </summary>
        private ulong ReachMatch(NetworkIdentity carrier, ulong before)
        {
            if (carrier.AlwaysRelevant) return _publisher.LinkedMask;
            PlacementOf(false, carrier.RelevanceRadius, _interest, out float radius);
            ToAbsolute(carrier, out double x, out double y, out double z);
            ulong salt = RegionSaltOf(carrier);
            ulong enter = _publisher.WideMaskSalted(_interestGrid, salt, x, y, z, radius);
            ulong stay = before == 0 ? 0 : _publisher.WideMaskSalted(_interestGrid, salt, x, y, z, radius + _interest.ExitMargin);
            return enter | (before & stay);
        }

        /// <summary>
        /// Re-match every reaching carrier that rides in nothing, and publish what changed to the carrier and its whole
        /// subtree: spawns carrier first to the gateways gained, forgets contents first to the ones lost. A gateway that
        /// keeps any of them for another reason (its region, its owner, an explicit subscription) is told nothing.
        /// </summary>
        private void EvaluateReach()
        {
            _reachIds.Clear();
            foreach (var kv in _reach) _reachIds.Add(kv.Key);
            for (int k = 0; k < _reachIds.Count; k++)
            {
                ulong id = _reachIds[k];
                if (_index.RootOf(id) != id || !_index.TryGetValue(id, out var carrier) || carrier == null) continue;
                ulong before = _reach[id];
                ulong after = ReachMatch(carrier, before);
                if (after == before) continue;
                _reach[id] = after;
                PublishReachChange(carrier, before, after);
            }
            _reachIds.Clear();
        }

        private void PublishReachChange(NetworkIdentity carrier, ulong before, ulong after)
        {
            _reachSubtree.Clear();
            _reachSubtree.Add(carrier);
            if (_index.HasCarried(carrier.NetId))
            {
                _wideScratch.Clear();
                _index.CollectCarried(carrier.NetId, _wideScratch);
                for (int i = 0; i < _wideScratch.Count; i++)
                    if (_index.TryGetValue(_wideScratch[i], out var rider) && rider != null) _reachSubtree.Add(rider);
                _wideScratch.Clear();
            }
            for (int i = 0; i < _reachSubtree.Count; i++)
            {
                var e = _reachSubtree[i];
                ulong spawn = after & ~before & ~KeepMask(e);
                if (spawn != 0) SendSpawnToMask(e, spawn);
            }
            for (int i = _reachSubtree.Count - 1; i >= 0; i--)
            {
                var e = _reachSubtree[i];
                ulong forget = before & ~after & ~KeepMask(e);
                if (forget != 0) SendForgetToMask(e, forget);
            }
            _reachSubtree.Clear();
        }

        /// <summary>The gateways that hold an entity whatever its carrier's reach: its region's subscribers, its owner's, its explicit subscribers.</summary>
        private ulong KeepMask(NetworkIdentity e)
        {
            ulong mask = StickyMask(e);
            if (_index.TryGetPlacement(e.NetId, out var placement, out ulong region) && placement == InterestPlacement.Region) mask |= _publisher.MaskOf(region);
            return mask;
        }

        /// <summary>
        /// A gateway stopped subscribing regions. Nothing is sent for an ordinary region entity (the gateway drops its own
        /// copies), but a gateway files a reaching carrier and its riders by the carrier's radius, not by region, and
        /// would keep them frozen: the ones in those regions that its reach does not cover either are forgotten,
        /// contents first.
        /// </summary>
        private void ForgetUnreachedCarriers(IReadOnlyList<ulong> removed, ulong bit)
        {
            _spawnOrder.Clear();
            for (int r = 0; r < removed.Count; r++)
            {
                foreach (var entry in _index.Region(removed[r]))
                {
                    var e = entry.Value;
                    if (e == null) continue;
                    ulong root = _index.RootOf(entry.Id);
                    if (!_reach.TryGetValue(root, out ulong reach)) continue;
                    if (((reach | StickyMask(e) | _publisher.MaskOf(removed[r])) & bit) != 0) continue;
                    _spawnOrder.Add(e);
                }
            }
            if (_spawnOrder.Count == 0) return;
            _spawnDepth.Clear();
            int deepest = 0;
            for (int i = 0; i < _spawnOrder.Count; i++) { int d = _index.DepthOf(_spawnOrder[i].NetId); _spawnDepth.Add(d); if (d > deepest) deepest = d; }
            for (int depth = deepest; depth >= 0; depth--)
                for (int i = 0; i < _spawnOrder.Count; i++)
                    if (_spawnDepth[i] == depth) SendForgetToMask(_spawnOrder[i], bit);
            _spawnDepth.Clear();
            _spawnOrder.Clear();
        }

        /// <summary>
        /// The net id of the entity carrying this one for interest: the carrier of its box, or of the box a room it is in
        /// is fixed in. 0 when it rides in nothing, and 0 inside a frame with regions of its own, whose contents are
        /// bucketed by their own position in the frame (<c>docs/container-tree.md</c> D18).
        /// </summary>
        internal static ulong CarrierOf(NetworkIdentity e)
        {
            int hops = 0;
            for (var c = e.Container; c != null && hops <= ContainerRegistry.ChainBound; c = c.FixedParent, hops++)
            {
                if (OwnsRegions(c)) return 0;
                if (c.IsDynamic) return c.Carrier != null ? c.Carrier.NetId : c.CarrierNetId;
            }
            return 0;
        }

        /// <summary>
        /// Authority was lost or the entity is gone: it leaves the index. Its own despawn or forget is sent
        /// separately and is not duplicated here.
        /// <para>
        /// What <b>is</b> published here is what its leaving does to anything riding in it. Removing a carrier
        /// orphans its passengers and gives each of them its own placement back: a surviving
        /// always-relevant crate is global again, a wide one is matched on its own reach again, and a region
        /// one stays in the bucket the carrier left it in. Gateways that only heard about a passenger through
        /// the carrier have to be told to forget it, and gateways its restored placement newly reaches have to
        /// be sent it — neither of which any other path sends, because nothing about the passenger itself
        /// changed. Captured before the removal, resolved after it, published contents-first on the way out.
        /// </para>
        /// <para>
        /// A passenger that is <b>following</b> the carrier to another worker is not orphaned by any of that and
        /// is skipped (<see cref="_handover"/>): the subtree is moving as one unit, and publishing the
        /// intermediate state would send an always-relevant crate to gateways that then get neither a redirect
        /// nor a forget and cache it for ever. Contents that really stay behind — a pinned interior — are not in
        /// that set and are published exactly as a despawned carrier's survivors are.
        /// </para>
        /// </summary>
        private void InterestRemove(ulong netId)
        {
            bool carried = _index.HasCarried(netId);
            if (carried) _carried.Capture(_index, netId, _publisher, _wideMaskOf, _reachMaskOf);
            _index.Remove(netId);
            _reach.Remove(netId);
            // The removed carrier's own slot resolves to "gone" and publishes nothing, so only the passengers
            // it orphaned are announced or forgotten here.
            if (carried) PublishCarried();
            _wideMask.Remove(netId);
            // Handed over (the new owner takes the tier over) or despawned (its despawn went to the far mask too).
            _far.Forget(netId);
            _carrierCycleWarned.Remove(netId);
            // It is not ours any more, so there is nothing to announce to a gateway that has yet to link here.
            if (_awaitedByGateway.Count > 0) foreach (var ids in _awaitedByGateway.Values) ids.Remove(netId);
        }

        /// <summary>
        /// Rebucket what moved, once per tick per authoritative entity and only when the key actually changed, and
        /// tell the gateways that gained or lost the entity as a result. A carried entity is never moved by itself:
        /// <see cref="InterestIndex{T}"/> moves a carrier's whole subtree with it, so a passenger cannot pop out of
        /// a client's set separately from the ship it rides in.
        /// </summary>
        private void UpdateInterestIndex()
        {
            // Every path that gains or loses authority maintains the index; this is the safety net. A stale entry
            // would be spawned to the next gateway that subscribes its region, so the index is rebuilt outright
            // rather than left to drift - it costs one pass over what this worker owns, and only when it happens.
            if (_index.Count != _authoritative.Count)
            {
                if (!_interestCountMismatchLogged)
                {
                    _interestCountMismatchLogged = true;
                    NebulaLog.Warn($"interest index holds {_index.Count} entities but this worker owns {_authoritative.Count}; rebuilding it");
                }
                _index.Clear();
                _wideMask.Clear();
                _reach.Clear();
                for (int i = 0; i < _authoritative.Count; i++) InterestAdd(_authoritative[i]);
                // Carrier links need every entity present, so they are re-applied after the whole set is back.
                for (int i = 0; i < _authoritative.Count; i++)
                {
                    var carried = _authoritative[i];
                    if (carried != null) LinkCarrier(carried, CarrierOf(carried));
                }
            }
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                if (e == null) continue;
                if (!_index.TryGetPlacement(e.NetId, out var placement, out ulong from))
                {
                    // The index lost track of an entity we own: put it back and re-announce it, so the gateways
                    // that should hear about it (and about anything that was waiting to ride in it) do.
                    InterestAddAndAnnounce(e, null);
                    continue;
                }
                // Rebucketed on its update ticks only (NetworkIdentity.UpdateInterval): it is not moved in between.
                if (!e.DueThisTick) continue;
                // A carrier change is rare but real (a pawn boards a ship, a crate is dropped off one): re-link
                // before deciding the key. Boarding rebuckets the entity into the carrier's region there and
                // then, so it is a publication in its own right, not just a link.
                ulong carrier = CarrierOf(e);
                if (_index.CarrierOf(e.NetId) != carrier)
                {
                    SetCarrierAndPublish(e, carrier);
                    if (!_index.TryGetPlacement(e.NetId, out placement, out from)) continue;
                }
                if (placement != InterestPlacement.Region || carrier != 0) continue;
                ulong to = RegionOf(e);
                if (to == from) continue;
                MoveAndPublish(e, to);
            }
        }

        /// <summary>
        /// Rebucket an entity into <paramref name="to"/> and publish what that changes — for it <b>and</b> for
        /// everything riding in it, to any depth. <see cref="InterestIndex{T}"/> moves a carrier's
        /// subtree as one unit; without this a gateway subscribing only the destination would be sent the ship
        /// and none of its passengers, and one subscribing only the origin would keep them for ever.
        /// </summary>
        private void MoveAndPublish(NetworkIdentity e, ulong to)
        {
            _carried.Capture(_index, e.NetId, _publisher, _wideMaskOf, _reachMaskOf);
            _index.Move(e.NetId, to);
            PublishCarried();
        }

        /// <summary>
        /// Link (or unlink) an entity's carrier and publish what that changes. Boarding pulls the entity, and
        /// whatever it is itself carrying, into the carrier's publication — its region, and its always-relevance
        /// or reach; disembarking gives the entity back its own, and leaves a region entity where
        /// the carrier was until its own position rebuckets it, which is the caller's next step.
        /// </summary>
        private void SetCarrierAndPublish(NetworkIdentity e, ulong carrier)
        {
            _carried.Capture(_index, e.NetId, _publisher, _wideMaskOf, _reachMaskOf);
            LinkCarrier(e, carrier);
            PublishCarried();
        }

        /// <summary>
        /// Send the transition <see cref="_carried"/> captured: spawns forwards (a carrier before its contents, so
        /// a gateway never receives an entity whose container it has not been given) and forgets backwards
        /// (contents before their carrier, for the same reason in reverse). A gateway that keeps the entity for a
        /// non-spatial reason — it owns it, or named it — is in the sticky set and is never told to forget it.
        /// </summary>
        private void PublishCarried()
        {
            // The handoff in flight, if any, collapses its passengers' slots to "nothing changed" here: that is
            // the one place follower suppression lives, so both this and every other host of the shared interest
            // core get it, and a test of the core notices if it goes away (design D87).
            _carried.Resolve(_index, _publisher, _wideMaskOf, _handover);
            for (int i = 0; i < _carried.Count; i++)
            {
                var slot = _carried[i];
                if (slot.Before == slot.After || !_index.TryGetValue(slot.Id, out var moved) || moved == null) continue;
                RebucketBits(slot.Before, slot.After, StickyMask(moved), out ulong spawn, out _);
                if (spawn != 0) SendSpawnToMask(moved, spawn);
            }
            for (int i = _carried.Count - 1; i >= 0; i--)
            {
                var slot = _carried[i];
                if (slot.Before == slot.After || !_index.TryGetValue(slot.Id, out var moved) || moved == null) continue;
                RebucketBits(slot.Before, slot.After, StickyMask(moved), out _, out ulong forget);
                if (forget != 0) SendForgetToMask(moved, forget);
            }
            // An entity that stopped being wide - a searchlight that boarded a ship - must not keep the mask it
            // had: the gateways in it have just been told to forget it, and a stale entry would make the next
            // evaluation think they still hold it and skip the spawn.
            _wideStale.Clear();
            for (int i = 0; i < _carried.Count; i++)
            {
                var slot = _carried[i];
                if (slot.To != InterestPlacement.Wide && _wideMask.ContainsKey(slot.Id)) _wideStale.Add(slot.Id);
            }
            for (int i = 0; i < _wideStale.Count; i++) _wideMask.Remove(_wideStale[i]);
            _wideStale.Clear();
        }

        /// <summary>Gateways an entity reaches whatever region it is in: its owner's session gateway and any explicit subscriber.</summary>
        private ulong StickyMask(NetworkIdentity e)
        {
            ulong mask = OwnerBit(e);
            if (_explicitMask.Count > 0 && _explicitMask.TryGetValue(e.NetId, out ulong explicitBits)) mask |= explicitBits;
            return mask;
        }

        /// <summary>The bit of the gateway currently speaking for an entity's owner (0 for an unowned entity).</summary>
        private ulong OwnerBit(NetworkIdentity e)
        {
            if (e.OwnerClientId == 0 || !_sessions.TryGet(e.OwnerClientId, out var session)) return 0;
            var peer = GatewayByKey(session.Gateway);
            return peer != null ? RegionPublisher.Bit(peer.GatewayBit) : 0;
        }

        /// <summary>The gateway currently speaking for an entity's owner, or null (unowned, or its gateway is gone).</summary>
        private Peer SessionGatewayOf(NetworkIdentity e) =>
            e.OwnerClientId != 0 && _sessions.TryGet(e.OwnerClientId, out var session) ? GatewayByKey(session.Gateway) : null;

        /// <summary>The gateway speaking for a client, or null.</summary>
        private Peer SessionGatewayOf(ulong clientId) =>
            clientId != 0 && _sessions.TryGet(clientId, out var session) ? GatewayByKey(session.Gateway) : null;

        /// <summary>
        /// Count one state entry against every gateway in the mask for the "entries sent vs total" statistic, and
        /// charge what that entry costs on the wire to the container <paramref name="e"/> is in
        /// (<see cref="ContainerCostMeter"/>). An entry is a fixed <see cref="EntityStateEntry.WireSize"/> and goes
        /// to every gateway in the mask, so the per-container replication cost is exact, not apportioned.
        /// </summary>
        private void CountEntry(NetworkIdentity e, ulong mask)
        {
            InterestEntriesSent++;
            int subscribers = 0;
            for (int bit = 0; bit < RegionPublisher.MaxGateways && mask != 0; bit++)
            {
                if ((mask & (1UL << bit)) == 0) continue;
                var peer = _gatewayBits[bit];
                if (peer != null) { peer.EntriesSent++; subscribers++; }
            }
            for (int i = 0; i < _unmaskedGateways.Count; i++) { _unmaskedGateways[i].EntriesSent++; subscribers++; }
            if (subscribers > 0) _costMeter.AddReplication(e.Container, (long)EntityStateEntry.WireSize * subscribers);
        }

        /// <summary>How many gateway links a mask actually reaches right now (the unmasked ones always count).</summary>
        private int SubscriberCount(ulong mask)
        {
            int subscribers = _unmaskedGateways.Count;
            for (int bit = 0; bit < RegionPublisher.MaxGateways && mask != 0; bit++)
                if ((mask & (1UL << bit)) != 0 && _gatewayBits[bit] != null) subscribers++;
            return subscribers;
        }

        private Peer GatewayByKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            for (int i = 0; i < _gateways.Count; i++) if (_gateways[i].Key == key) return _gateways[i];
            return null;
        }

        // ------------------------------------------------------------------------------------------- gateway links

        /// <summary>
        /// A gateway link came up: give it a mask bit and a subscription set. Nothing is announced here beyond the
        /// entities that are relevant without a subscription — the always-relevant ones and the pawns of sessions it
        /// speaks for. The v16 behavior of announcing every authoritative entity is exactly what interest
        /// management exists to remove.
        /// </summary>
        private void AddGatewayLink(Peer gateway)
        {
            // Portals are not region-bound (docs/portals.md D45): a gateway that connects is told every one this worker publishes.
            PublishPortalsTo(gateway);
            gateway.GatewayBit = -1;
            for (int bit = 0; bit < RegionPublisher.MaxGateways; bit++)
            {
                if (_gatewayBits[bit] != null) continue;
                gateway.GatewayBit = bit;
                _gatewayBits[bit] = gateway;
                break;
            }
            if (gateway.GatewayBit < 0)
            {
                _unmaskedGateways.Add(gateway);
                NebulaLog.Error($"more than {RegionPublisher.MaxGateways} gateway links on worker {WorkerId}: gateway {gateway.Id} cannot be interest-filtered and will receive every authoritative entity. Split the mesh or raise RegionPublisher.MaxGateways.");
                return;
            }
            var receiver = new RegionSubscriptionReceiver { Grid = _interestGrid };
            receiver.Changed += OnSubscriptionChanged;
            gateway.Subscription = receiver;
            _publisher.AddGateway(gateway.GatewayBit, receiver);
            ulong bitMask = RegionPublisher.Bit(gateway.GatewayBit);
            foreach (var entry in _index.Global) SendSpawnToMask(entry.Value, bitMask);
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                if (e != null && e.OwnerClientId != 0 && (OwnerBit(e) & bitMask) != 0) SendSpawnToMask(e, bitMask);
            }
            AnnounceAwaited(gateway);
        }

        /// <summary>A gateway link went away: its bit leaves every region and is free for the next link.</summary>
        private void RemoveGatewayLink(Peer gateway)
        {
            _unmaskedGateways.Remove(gateway);
            if (gateway.GatewayBit < 0) return;
            _publisher.RemoveGateway(gateway.GatewayBit);
            if (_gatewayBits[gateway.GatewayBit] == gateway) _gatewayBits[gateway.GatewayBit] = null;
            if (gateway.Subscription != null) gateway.Subscription.Changed -= OnSubscriptionChanged;
            gateway.Subscription = null;
            ulong bit = RegionPublisher.Bit(gateway.GatewayBit);
            _far.RemoveGateway(gateway.GatewayBit);
            gateway.GatewayBit = -1;
            RebuildExplicitMask(announce: false);
            _wideScratch.Clear();
            foreach (var kv in _wideMask) if ((kv.Value & bit) != 0) _wideScratch.Add(kv.Key);
            for (int i = 0; i < _wideScratch.Count; i++) _wideMask[_wideScratch[i]] &= ~bit;
            _wideScratch.Clear();
            foreach (var kv in _reach) if ((kv.Value & bit) != 0) _wideScratch.Add(kv.Key);
            for (int i = 0; i < _wideScratch.Count; i++) _reach[_wideScratch[i]] &= ~bit;
            _wideScratch.Clear();
        }

        /// <summary>
        /// Apply a gateway's subscription update. A message built with a different grid, a delta against
        /// a sequence this worker does not hold, or a set that does not verify is refused loudly and answered with
        /// <see cref="InterestResyncMsg"/>: filtering with ids the gateway did not mean would show up as entities
        /// that never spawn rather than as an error.
        /// </summary>
        private void OnInterestSubscribe(Peer gateway, in InterestSubscribeMsg msg)
        {
            if (gateway.Role != PeerRole.Gateway) return;
            var receiver = gateway.Subscription;
            if (receiver == null)
            {
                NebulaLog.Warn($"interest subscription from gateway {gateway.Id} which has no link slot on {WorkerId}; ignored");
                return;
            }
            if (receiver.Apply(msg, out string rejection)) return;
            NebulaLog.Error($"gateway {gateway.Id}: {rejection}; asking for a full snapshot");
            _writer.Reset();
            new InterestResyncMsg { HaveSeq = receiver.Seq }.Write(_writer);
            Send(gateway, Delivery.ReliableOrdered);
        }

        /// <summary>
        /// A subscription was committed: fold the region change into the masks and send a spawn for everything
        /// already bucketed in the regions that were added (carriers before their contents, so an entity never
        /// arrives at a gateway before the container it rides in). Nothing is sent for removed regions: the gateway
        /// drops its own cache and despawns them from its clients.
        /// </summary>
        private void OnSubscriptionChanged(RegionSubscriptionReceiver receiver)
        {
            var gateway = GatewayOf(receiver);
            if (gateway == null || gateway.GatewayBit < 0) return;
            _publisher.ApplyChanges(gateway.GatewayBit, receiver);
            RebuildExplicitMask(announce: true);
            _nextWideEval = 0f; // new foci: re-match the wide list on the next publish rather than at the next interval
            _far.EvaluateSoon();
            ulong bit = RegionPublisher.Bit(gateway.GatewayBit);
            if (_reach.Count > 0 && receiver.Removed.Count > 0) ForgetUnreachedCarriers(receiver.Removed, bit);
            var added = receiver.Added;
            if (added.Count == 0) return;
            _spawnOrder.Clear();
            for (int i = 0; i < added.Count; i++)
            {
                var bucket = _index.Region(added[i]);
                foreach (var entry in bucket) if (entry.Value != null) _spawnOrder.Add(entry.Value);
            }
            SendSpawnsInCarrierOrder(bit);
        }

        private Peer GatewayOf(RegionSubscriptionReceiver receiver)
        {
            for (int i = 0; i < _gateways.Count; i++) if (_gateways[i].Subscription == receiver) return _gateways[i];
            return null;
        }

        /// <summary>
        /// Send <see cref="_spawnOrder"/> to one gateway shallowest carrier first: a ship standing in the world
        /// is depth 0 and its passengers depth 1, so walking depths in order puts every carrier ahead of what it
        /// carries and a gateway never receives an entity whose container it has not been given.
        /// <para>
        /// The depth comes from <see cref="InterestIndex{T}"/>, which refuses cyclic links, and the walk goes as
        /// deep as the deepest entity in the list rather than to a constant: a snapshot that stopped
        /// at a fixed depth would silently leave the bottom of a deep ship out of the gateway's subscription and
        /// out of every client's set, with nothing downstream able to tell.
        /// </para>
        /// </summary>
        private void SendSpawnsInCarrierOrder(ulong mask)
        {
            int deepest = 0;
            _spawnDepth.Clear();
            for (int i = 0; i < _spawnOrder.Count; i++)
            {
                int d = _index.DepthOf(_spawnOrder[i].NetId);
                _spawnDepth.Add(d);
                if (d > deepest) deepest = d;
            }
            for (int depth = 0; depth <= deepest; depth++)
                for (int i = 0; i < _spawnOrder.Count; i++)
                    if (_spawnDepth[i] == depth) SendSpawnToMask(_spawnOrder[i], mask);
            _spawnDepth.Clear();
            _spawnOrder.Clear();
        }

        /// <summary>
        /// Recompute netId → explicit subscribers from every link's entity list. When <paramref name="announce"/>,
        /// a gateway that has just named an entity this worker owns is sent its spawn at once: an explicit
        /// subscription (a party member, a quest target) is not spatial and would otherwise wait for a rebucket.
        /// </summary>
        private void RebuildExplicitMask(bool announce)
        {
            _explicitPrevious.Clear();
            foreach (var kv in _explicitMask) _explicitPrevious[kv.Key] = kv.Value;
            _explicitMask.Clear();
            for (int i = 0; i < _gateways.Count; i++)
            {
                var g = _gateways[i];
                if (g.GatewayBit < 0 || g.Subscription == null) continue;
                ulong bit = RegionPublisher.Bit(g.GatewayBit);
                var ids = g.Subscription.Entities;
                for (int j = 0; j < ids.Count; j++)
                {
                    _explicitMask.TryGetValue(ids[j], out ulong mask);
                    _explicitMask[ids[j]] = mask | bit;
                }
            }
            if (!announce) return;
            foreach (var kv in _explicitMask)
            {
                _explicitPrevious.TryGetValue(kv.Key, out ulong before);
                ulong fresh = kv.Value & ~before;
                if (fresh == 0 || !_index.TryGetValue(kv.Key, out var e) || e == null) continue;
                SendSpawnToMask(e, fresh);
            }
        }

        // ------------------------------------------------------------------------------------------- wide entities

        /// <summary>
        /// Match the wide list against each gateway's foci at <see cref="InterestSettings.EvalHz"/>. A
        /// wide entity is too large for a region scan to find, so it is tested directly instead. The exit margin is
        /// the hysteresis — a gateway that already has it keeps it until the entity is a margin further away — so a
        /// dirigible hovering on the boundary is not spawned and forgotten four times a second.
        /// </summary>
        private void EvaluateWideEntities(float now)
        {
            if (now < _nextWideEval) return;
            _nextWideEval = now + _interest.EvalInterval;
            if (_reach.Count > 0) EvaluateReach();
            if (_index.WideCount == 0)
            {
                if (_wideMask.Count > 0) _wideMask.Clear();
                return;
            }
            foreach (var entry in _index.Wide)
            {
                var e = entry.Value;
                if (e == null) continue;
                var subject = WideSubjectOf(entry.Id, e);
                PlacementOf(subject.AlwaysRelevant, subject.RelevanceRadius, _interest, out float radius);
                ToAbsolute(subject, out double x, out double y, out double z);
                ulong salt = RegionSaltOf(subject);
                _wideMask.TryGetValue(entry.Id, out ulong before);
                ulong enter = _publisher.WideMaskSalted(_interestGrid, salt, x, y, z, radius);
                ulong stay = before == 0 ? 0 : _publisher.WideMaskSalted(_interestGrid, salt, x, y, z, radius + _interest.ExitMargin);
                ulong after = enter | (before & stay);
                if (after == before) continue;
                _wideMask[entry.Id] = after;
                ulong sticky = StickyMask(e);
                RebucketBits(before, after, sticky, out ulong spawn, out ulong forget);
                if (spawn != 0) SendSpawnToMask(e, spawn);
                if (forget != 0) SendForgetToMask(e, forget);
            }
        }

        /// <summary>
        /// Whose position and radius a wide entity is matched by: its root carrier's, so a subtree
        /// in the wide list is one set of gateways rather than one per passenger. <see cref="InterestAdd"/>
        /// keeps a carrier a region entity (its radius is a reach, <see cref="_reach"/>), so in practice the root is the
        /// entity itself; this is what keeps the guarantee true if it ever is not.
        /// </summary>
        private NetworkIdentity WideSubjectOf(ulong netId, NetworkIdentity self)
        {
            ulong root = _index.RootOf(netId);
            if (root == netId) return self;
            return _index.TryGetValue(root, out var carrier) && carrier != null ? carrier : self;
        }

        /// <summary>
        /// The gateways that hold a wide entity right now: what the last evaluation published, or a fresh match
        /// for one that has only just become wide (a searchlight that got off a ship). Used by
        /// <see cref="CarriedTransition"/>, which cannot know either.
        /// </summary>
        private ulong WideMaskOf(ulong netId)
        {
            if (_wideMask.TryGetValue(netId, out ulong known)) return known;
            if (!_index.TryGetValue(netId, out var e) || e == null) return 0;
            var subject = WideSubjectOf(netId, e);
            PlacementOf(subject.AlwaysRelevant, subject.RelevanceRadius, _interest, out float radius);
            ToAbsolute(subject, out double x, out double y, out double z);
            ulong mask = _publisher.WideMaskSalted(_interestGrid, RegionSaltOf(subject), x, y, z, radius);
            _wideMask[netId] = mask;
            return mask;
        }

        // ------------------------------------------------------------------------------------------- masks per tick

        /// <summary>
        /// Decide once per tick which gateways hear about each authoritative entity, and group the entities that go
        /// to exactly the same set so one serialization serves all of them. Everything downstream —
        /// world state, netvars, sync state, RPCs, despawns — reads <see cref="_entityMask"/> instead of iterating
        /// gateways, so the per-tick cost is O(entities + batches × subscribers) rather than O(entities × gateways).
        /// </summary>
        private void BuildPublishMasks()
        {
            _entityMask.Clear();
            ReleaseMaskLists();
            ulong linked = _publisher.LinkedMask;
            uint tick = CurrentTick;
            int sweep = WakeSweepTicks;
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                if (e == null) continue;
                if (e.IsDormant)
                {
                    // Asleep: no row (it publishes nothing a tick). A slice of the sleepers that wake on interest is
                    // asked each tick whether a gateway watches them now, so each is asked once per interest
                    // evaluation (docs/server-owned-entities.md §6).
                    if (e.WakesOnInterest && (uint)i % (uint)sweep == tick % (uint)sweep && PublishMaskOf(e) != 0) e.Wake();
                    continue;
                }
                if (!_index.TryGetPlacement(e.NetId, out var placement, out ulong region)) { placement = InterestPlacement.Region; region = 0; }
                ulong regionMask = placement == InterestPlacement.Region ? _publisher.MaskOf(region) | ReachOfRoot(e.NetId) : 0;
                _wideMask.TryGetValue(e.NetId, out ulong wide);
                ulong mask = EffectiveMask(placement, regionMask, wide, linked, StickyMask(e));
                _entityMask[e.NetId] = mask;
                if (e.SleepWhenUnobserved > 0f && e.OwnerClientId == 0) TrackObservation(e, mask, tick);
            }
        }

        /// <summary>Ticks over which the sleepers are swept for interest: one interest evaluation (InterestEvalHz).</summary>
        private int WakeSweepTicks => Math.Max(1, (int)Math.Round(NetworkTime.TickRate / Math.Max(0.1f, _interest.EvalHz)));

        /// <summary>
        /// <see cref="NetworkIdentity.SleepWhenUnobserved"/>: put an entity to sleep, waking on interest, once no gateway
        /// has watched it (its publish mask was empty) for that many seconds of ticks.
        /// </summary>
        private static void TrackObservation(NetworkIdentity e, ulong mask, uint tick)
        {
            if (mask != 0) { e.Unobserved = false; return; }
            if (!e.Unobserved) { e.Unobserved = true; e.UnobservedSinceTick = tick; return; }
            if (tick - e.UnobservedSinceTick >= (uint)Math.Ceiling(e.SleepWhenUnobserved * NetworkTime.TickRate)) e.Sleep(wakeOnInterest: true);
        }

        /// <summary>The gateways that currently hear about an entity; 0 when nobody does.</summary>
        private ulong MaskOfEntity(ulong netId) => _entityMask.TryGetValue(netId, out ulong mask) ? mask : 0;

        /// <summary>
        /// Which gateways could know about an entity right now, computed rather than read from this tick's table:
        /// used outside the publish pass (a spawn, a despawn, a handover) where the table is stale or has no row
        /// for the entity yet.
        /// </summary>
        private ulong PublishMaskOf(NetworkIdentity e)
        {
            if (e == null) return 0;
            if (!_index.TryGetPlacement(e.NetId, out var placement, out ulong region)) { placement = InterestPlacement.Region; region = 0; }
            ulong regionMask = placement == InterestPlacement.Region ? _publisher.MaskOf(region) | ReachOfRoot(e.NetId) : 0;
            _wideMask.TryGetValue(e.NetId, out ulong wide);
            return EffectiveMask(placement, regionMask, wide, _publisher.LinkedMask, StickyMask(e));
        }

        /// <summary>Bucket this tick's dirty state entries by their mask; <paramref name="reliable"/> picks the channel.</summary>
        private void GroupDirtyByMask(bool reliable)
        {
            ReleaseMaskLists();
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                if (e == null || !e.HasReplicationState || e.ReplicationState.Reliable != reliable) continue;
                // An entity that has just fallen asleep has no row this tick; its settling entry still goes to whoever watches it.
                ulong mask = _entityMask.TryGetValue(e.NetId, out ulong row) ? row : PublishMaskOf(e);
                InterestEntriesTotal++;
                if (mask == 0 && _unmaskedGateways.Count == 0) continue;
                if (!_byMask.TryGetValue(mask, out var list))
                {
                    list = _maskListPool.Count > 0 ? _maskListPool.Pop() : new List<NetworkIdentity>(32);
                    _byMask[mask] = list;
                    _maskOrder.Add(mask);
                }
                list.Add(e);
            }
        }

        private void ReleaseMaskLists()
        {
            for (int i = 0; i < _maskOrder.Count; i++)
            {
                if (!_byMask.TryGetValue(_maskOrder[i], out var list)) continue;
                list.Clear();
                _maskListPool.Push(list);
            }
            _byMask.Clear();
            _maskOrder.Clear();
        }

        // ------------------------------------------------------------------------------------------- sending

        /// <summary>Send whatever is in <see cref="_writer"/> to every gateway in <paramref name="mask"/>, counting what it cost each of them.</summary>
        private void SendToMask(ulong mask, Delivery delivery)
        {
            int bytes = _writer.Length;
            // What the same message would have cost before v17: one copy to every gateway link.
            InterestBytesUnfiltered += (long)bytes * _gateways.Count;
            for (int bit = 0; bit < RegionPublisher.MaxGateways && mask != 0; bit++)
            {
                if ((mask & (1UL << bit)) == 0) continue;
                var peer = _gatewayBits[bit];
                if (peer == null) continue;
                peer.BytesSent += bytes;
                InterestBytesSent += bytes;
                Send(peer, delivery);
            }
            for (int i = 0; i < _unmaskedGateways.Count; i++)
            {
                _unmaskedGateways[i].BytesSent += bytes;
                InterestBytesSent += bytes;
                Send(_unmaskedGateways[i], delivery);
            }
        }

        private void SendSpawnToMask(NetworkIdentity e, ulong mask)
        {
            if (mask == 0 && _unmaskedGateways.Count == 0) return;
            _writer.Reset();
            EntitySpawnMsg.From(e, _scratch, forGateway: true).Write(_writer, MsgId.EntitySpawn);
            SendToMask(mask, Delivery.ReliableOrdered);
        }

        /// <summary>
        /// Tell gateways to forget an entity that left every region they subscribe here. This is not a
        /// despawn: the entity is alive, it is simply no longer in anything this gateway asked for, and the gateway
        /// decides what its clients are told.
        /// </summary>
        private void SendForgetToMask(NetworkIdentity e, ulong mask)
        {
            if (mask == 0) return;
            _writer.Reset();
            new EntityForgetMsg { NetId = e.NetId, Epoch = e.Epoch }.Write(_writer);
            SendToMask(mask, Delivery.ReliableOrdered);
        }

        /// <summary>
        /// An entity this worker owns moved to another worker: the gateways that were following it by name (an
        /// explicit subscription) or because they speak for its owner are told where it went, so they can link the
        /// new owner instead of losing it.
        /// </summary>
        private void SendRedirect(NetworkIdentity e, ushort newWorkerIndex, ulong mask)
        {
            if (mask == 0) return;
            _writer.Reset();
            new EntityRedirectMsg { NetId = e.NetId, NewWorkerIndex = newWorkerIndex }.Write(_writer);
            SendToMask(mask, Delivery.ReliableOrdered);
        }

        /// <summary>The gateway keys that follow an entity by name or by session, for <see cref="AuthorityTransferMsg.InterestGateways"/>.</summary>
        private string[] InterestGatewayKeys(ulong mask)
        {
            if (mask == 0) return Array.Empty<string>();
            _scratchStrings.Clear();
            for (int bit = 0; bit < RegionPublisher.MaxGateways; bit++)
            {
                if ((mask & (1UL << bit)) == 0) continue;
                var peer = _gatewayBits[bit];
                if (peer != null && peer.Key.Length > 0) _scratchStrings.Add(peer.Key);
            }
            var keys = _scratchStrings.Count == 0 ? Array.Empty<string>() : _scratchStrings.ToArray();
            _scratchStrings.Clear();
            return keys;
        }

        /// <summary>
        /// This worker just took authority over an entity: announce it to the gateways that are linked here and
        /// actually want it (its region, an explicit subscription, its owner's session, or a global entity), plus
        /// the ones the previous owner said were following it. Announcing to every gateway is what v16 did.
        /// </summary>
        private void AnnounceToRelevantGateways(NetworkIdentity e, string[] followers)
        {
            ulong mask = PublishMaskOf(e);
            if (followers != null)
            {
                for (int i = 0; i < followers.Length; i++)
                {
                    var peer = GatewayByKey(followers[i]);
                    // A follower we have no link to cannot be told anything: gateways dial workers, never the
                    // other way round. Remember it instead and announce the moment that link arrives, which is
                    // what keeps a pawn alive across a handover onto a worker its own gateway has never used.
                    if (peer == null) Remember(followers[i], e.NetId);
                    else mask |= RegionPublisher.Bit(peer.GatewayBit);
                }
            }
            // The gateway speaking for the owner is the one that must never miss this, and it may be a gateway
            // we are not linked to either (the session travelled with the pawn, the link did not).
            if (e.OwnerClientId != 0 && _sessions.TryGet(e.OwnerClientId, out var session) &&
                !string.IsNullOrEmpty(session.Gateway) && GatewayByKey(session.Gateway) == null)
                Remember(session.Gateway, e.NetId);
            SendSpawnToMask(e, mask);

            void Remember(string key, ulong netId)
            {
                if (string.IsNullOrEmpty(key)) return;
                if (!_awaitedByGateway.TryGetValue(key, out var ids)) _awaitedByGateway[key] = ids = new List<ulong>(2);
                if (!ids.Contains(netId)) ids.Add(netId);
            }
        }

        /// <summary>
        /// Entities a gateway must be told about as soon as it links here, because it was following them when
        /// they arrived and we had nowhere to send the announcement. Keyed by gateway key, so a link that never
        /// comes costs one short list and nothing else.
        /// </summary>
        private readonly Dictionary<string, List<ulong>> _awaitedByGateway = new Dictionary<string, List<ulong>>();

        /// <summary>Flush what <see cref="AnnounceToRelevantGateways"/> could not send this gateway when it took authority.</summary>
        private void AnnounceAwaited(Peer gateway)
        {
            if (_awaitedByGateway.Count == 0 || gateway.Key.Length == 0) return;
            if (!_awaitedByGateway.Remove(gateway.Key, out var ids)) return;
            ulong bit = gateway.GatewayBit >= 0 ? RegionPublisher.Bit(gateway.GatewayBit) : 0;
            _spawnOrder.Clear();
            for (int i = 0; i < ids.Count; i++)
            {
                // Still ours, and not already sent by the owned-entity pass just above.
                if (!_index.TryGetValue(ids[i], out var e) || e == null || (OwnerBit(e) & bit) != 0) continue;
                _spawnOrder.Add(e);
            }
            if (_spawnOrder.Count == 0) return;
            SendSpawnsInCarrierOrder(bit);
        }

        // ------------------------------------------------------------------------------------------- far tier

        private readonly FarPublisher _far = new FarPublisher();
        private Action<ulong> _sendFar;
        private FarClassTable _farClasses;
        private FarClass[] _farClassesFrom;

        /// <summary>The gateways that hold an entity in their far tier (also told when it despawns).</summary>
        private ulong FarMaskOf(ulong netId) => _far.MaskOf(netId);

        /// <summary>
        /// The far relevance tier (<c>docs/interest-management.md</c> §16, NEB-388): every entity this worker is
        /// authoritative for that declares a <see cref="NetworkIdentity.FarRelevanceRadius"/> and rides in nothing is matched
        /// against each gateway's foci of its scope's own space at the interest rate, and its pose, absolute in its scope
        /// and in double, is sent to the gateways it reaches at its <see cref="NetworkIdentity.FarUpdateRate"/>. Passengers
        /// are not far entities of their own: what a marker stands for is the ship.
        /// </summary>
        private void PublishFar(double now)
        {
            _sendFar ??= mask => SendToMask(mask, Delivery.ReliableOrdered);
            _far.EvalInterval = _interest.EvalInterval;
            _far.ExitMargin = _interest.ExitMargin;
            if (_farClasses == null || !ReferenceEquals(_farClassesFrom, _interest.FarClasses))
            {
                _farClasses = FarClassTable.From(_interest);
                _farClassesFrom = _interest.FarClasses;
            }
            _far.Begin(now);
            bool any = false;
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                if (e == null || e.NetId == 0 || !e.IsFarRelevant(_farClasses)) continue;
                if (_index.CarrierOf(e.NetId) != 0) continue;
                any = true;
                if (!_far.IsDue(e.NetId)) { _far.Keep(e.NetId); continue; }
                var entry = FarEntryOf(e, _farClasses);
                _far.Offer(entry, RegionKeys.SaltOf(e.InstanceId), _publisher, _interestGrid);
            }
            _far.End();
            HasFarEntities = any;
            if (_far.Out.Count == 0) return;
            for (int i = 0; i < _far.Out.Count; i++) if (_far.Out[i].Entry.Kind == FarEntryKind.State) FarEntriesSent++;
            _far.Flush(_writer, _sendFar);
        }

        /// <summary>
        /// An entity's far-tier entry: its pose converted out of every physics frame it stands in into its scope's own
        /// space, then made absolute in double (<see cref="ContainerRegistry.ToAbsolutePrecise"/>), the space the gateway's
        /// foci are in. The conversion out of a frame happens in this worker's simulation space, in float, so the position
        /// is good to that float's step there (a centimetre or two a few hundred kilometres from this worker's origin); the
        /// wire adds nothing to that.
        /// </summary>
        internal static FarEntityEntry FarEntryOf(NetworkIdentity e, FarClassTable classes = null)
        {
            float radius = e.FarRelevanceRadius, rate = e.EffectiveFarUpdateRate;
            classes?.Resolve(e.FarClass, e.FarRelevanceRadius, e.FarUpdateRate, out radius, out rate);
            var t = e.transform;
            Vector3 position = t.position;
            Quaternion rotation = t.rotation;
            Vector3 velocity = e.Motion.Velocity;
            var space = e.Space;
            // Out of the simulation space of the entity's own cluster when its frame has several (docs/frame-clusters.md §5).
            using var inCluster = PhysicsFrames.Enter(e);
            if (space != null)
            {
                velocity = PhysicsFrames.ConvertVelocity(velocity, position, space, null);
                rotation = PhysicsFrames.Convert(rotation, space, null);
                position = PhysicsFrames.Convert(position, space, null);
            }
            var absolute = ContainerRegistry.ToAbsolutePrecise(position, e.InstanceId);
            return new FarEntityEntry
            {
                NetId = e.NetId,
                Epoch = e.Epoch,
                Kind = FarEntryKind.State,
                PrefabId = e.PrefabId,
                InterestGroup = e.InterestGroup,
                Radius = radius,
                UpdateRate = rate,
                FarClass = e.FarClass,
                OwnerClientId = e.OwnerClientId,
                InstanceId = e.InstanceId,
                X = absolute.X, Y = absolute.Y, Z = absolute.Z,
                Rotation = rotation,
                Velocity = velocity,
            };
        }

        // ------------------------------------------------------------------------------------------- warnings

        /// <summary>
        /// Interest management bounds who <b>hears</b> about an entity, not who simulates it. One
        /// container is still one worker's budget, so a container that outgrows a worker, or filtering that costs
        /// more than the game can afford per tick, is a call to partition the world — not something a bigger radius
        /// or a smaller cell will fix. Logged at most once a minute and raised as a telemetry flag.
        /// </summary>
        private void CheckPartitionWarning(float now)
        {
            if (now < _nextPartitionCheck) return;
            _nextPartitionCheck = now + _interest.EvalInterval;
            string warning = "";
            if (_interest.PartitionWarnEntities > 0)
            {
                _containerCounts.Clear();
                for (int i = 0; i < _authoritative.Count; i++)
                {
                    var c = _authoritative[i] != null ? _authoritative[i].Container : null;
                    if (c == null) continue;
                    _containerCounts.TryGetValue(c, out int count);
                    _containerCounts[c] = count + 1;
                }
                foreach (var kv in _containerCounts)
                {
                    if (kv.Value <= _interest.PartitionWarnEntities) continue;
                    warning = $"container '{kv.Key.ContainerId}' holds {kv.Value} authoritative entities (over PartitionWarnEntities={_interest.PartitionWarnEntities}). Interest management bounds who hears about entities, not who simulates them: partition this container.";
                    break;
                }
            }
            if (warning.Length == 0 && _interest.PartitionWarnFilterMs > 0 && InterestFilterMs > _interest.PartitionWarnFilterMs)
            {
                warning = $"per-gateway filtering costs {InterestFilterMs:0.00} ms per tick (over PartitionWarnFilterMs={_interest.PartitionWarnFilterMs}). Interest management bounds who hears about entities, not who simulates them: partition this container.";
            }
            PartitionWarning = warning;
            if (warning.Length == 0 || now < _nextPartitionLog) return;
            _nextPartitionLog = now + PartitionWarnLogSeconds;
            NebulaLog.Warn($"{WorkerId}: {warning}");
        }
    }
}
