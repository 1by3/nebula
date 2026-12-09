using System;
using System.Collections.Generic;
using UnityEngine;

namespace Nebula.World
{
    /// <summary>
    /// Opt-in worker-side allocator for a game built on <see cref="RuntimeGrid"/>: keeps a ring of cells requested
    /// around every player-owned authoritative entity (and any fixed anchor coordinates, e.g. the origin),
    /// re-touches them every tick so a neighbor's owner does not retire them, and retires cells this worker owns
    /// once nobody has wanted them for a while and nothing occupies them. This packages the allocation policy that
    /// procedural-world games otherwise implement themselves; a game adopting <see cref="RuntimeGrid"/> can use it
    /// instead of writing the same logic again.
    /// <para>
    /// A cell counts as occupied while a client owns an entity anywhere inside it, including one riding in a
    /// vehicle's carried container (a pilot in a ship parked in the cell, or a passenger in a shuttle
    /// inside that ship). A cell is also kept while an authoritative entity still assigned to it stands in another
    /// cell that this allocator wants, or whose lease row any worker touched within
    /// <see cref="RetireAfterSeconds"/>. This happens when a fast vehicle leaves every leased cell behind: the
    /// vehicle stays in the last cell it left until a cell is registered where it is.
    /// </para>
    /// <para>
    /// With <c>NebulaConfig.ChunkedWorld</c> enabled, <see cref="NebulaChunkedWorld"/> constructs and updates
    /// the allocator. For a custom allocation workflow, construct this class and call <see cref="Tick"/>
    /// from your worker's update loop.
    /// </para>
    /// <para>
    /// With <see cref="LeadSeconds"/> set, a moving pawn also has a ring leased around every cell on the line to where
    /// its velocity takes it in that time: a capsule ahead of it rather than a wider ring all round. The velocity is
    /// measured from the pawn's position in the grid's own coordinates between two policy ticks, so it is the same
    /// for a pawn on foot, a pilot aboard a ship and a ship crossing into or out of a physics frame.
    /// </para>
    /// <para>
    /// For a grid hosted by a container (<see cref="RuntimeGrid.IsHosted"/>, <c>docs/container-tree.md</c> D22) the ring
    /// is computed in the host's own coordinates, every chunk is requested as a leased child of the host, and only
    /// pawns inside the host's box, or within <see cref="Reach"/> metres of it, count. Nothing is requested while the
    /// host is not in this process.
    /// </para>
    /// <para>
    /// A pawn that said it needs none of this grid's chunks now (<see cref="NetworkIdentity.SetChunkInterest"/>), itself or through a
    /// carrier it rides in, does not count. With <see cref="RequestsPerTick"/> set, the chunks wanted for the first time are asked for
    /// nearest first, that many a tick.
    /// </para>
    /// </summary>
    public sealed class RuntimeGridAllocator
    {
        private readonly NebulaWorker worker;
        private readonly RuntimeGrid grid;
        private readonly List<Vector3Int> anchors = new List<Vector3Int>();
        private readonly List<Vector3Int> pins = new List<Vector3Int>();
        private readonly HashSet<ulong> wanted = new HashSet<ulong>();
        /// <summary><see cref="wanted"/> in the order the ids were first added this tick: anchors, then each pawn's own ring, then its lead line, nearest first.</summary>
        private readonly List<ulong> wantedOrder = new List<ulong>();
        /// <summary>Ids this allocator has asked for and not forgotten: re-touching them is free of the <see cref="RequestsPerTick"/> budget.</summary>
        private readonly HashSet<ulong> requested = new HashSet<ulong>();
        /// <summary>Ids in <see cref="wanted"/> only because they are pinned: kept leased, never re-stamped.</summary>
        private readonly HashSet<ulong> pinnedOnly = new HashSet<ulong>();
        private readonly Dictionary<ulong, float> lastWanted = new Dictionary<ulong, float>();
        private readonly List<ulong> scratch = new List<ulong>();
        private readonly List<Vector3Int> ring = new List<Vector3Int>();
        private readonly List<NetworkIdentity> contents = new List<NetworkIdentity>();
        /// <summary>Each pawn's position in the grid's absolute coordinates at the last policy tick, and when, for its velocity.</summary>
        private readonly Dictionary<ulong, (Vector3 Position, float Time)> lastSeen = new Dictionary<ulong, (Vector3, float)>();
        private readonly List<ulong> seenScratch = new List<ulong>();
        private readonly HashSet<ulong> seenThisTick = new HashSet<ulong>();
        /// <summary>The scope blob each chunk's lease row is born with; null (and never built) for the public world.</summary>
        private readonly Dictionary<ulong, InstanceContainerInfo> instances;
        private float next;
        private bool hasSeenScope;
        private string observedDefinition;
        private bool definitionChanged;
        private bool warnedDefinitionChanged;

        /// <summary>Ring radius (Chebyshev distance in cells) requested around every anchor and owned entity.</summary>
        public int Ring { get; set; } = 1;
        /// <summary>
        /// How long an owned, unwanted, unoccupied cell sits idle before it is released. Also how recently another
        /// cell's lease row must have been touched for an entity standing in that cell to keep its own cell leased.
        /// </summary>
        public float RetireAfterSeconds { get; set; } = 60f;
        /// <summary>How often <see cref="Tick"/> actually recomputes interest; calls between are no-ops.</summary>
        public float TickIntervalSeconds { get; set; } = 0.25f;
        /// <summary>
        /// Seconds of travel leased ahead of a moving pawn (<see cref="ChunkGridDefinition.LeadSeconds"/>): a ring of
        /// <see cref="Ring"/> around every cell on the line from the pawn to its position this many seconds ahead. 0 (the
        /// default) leases the ring around the pawn alone, as before.
        /// </summary>
        public float LeadSeconds { get; set; }
        /// <summary>
        /// Speeds above this, in metres per second, are read as a jump (a teleport, a respawn) rather than travel, and
        /// lead nothing. <see cref="DefaultMaxLeadSpeed"/> unless the grid's definition sets
        /// <see cref="ChunkGridDefinition.MaxLeadSpeed"/>.
        /// </summary>
        public float MaxLeadSpeed { get; set; } = DefaultMaxLeadSpeed;
        /// <summary>The <see cref="MaxLeadSpeed"/> of a grid whose definition sets none: 2,000 m/s.</summary>
        public const float DefaultMaxLeadSpeed = 2000f;
        /// <summary>
        /// A hosted grid only (<see cref="ChunkGridDefinition.Reach"/>): how far outside the host's box, in metres, a
        /// pawn (or the point its lead reaches) still counts. 0 counts pawns inside the box only. The pawn must also be
        /// within this distance of the box of the cell it is over (<see cref="IChunkGridGeometry.BoundsOf"/>): where the
        /// cells' boxes fill the host, as a lattice's columns do, that is the same rule; where they don't, as a sphere's
        /// cells inside its bounding cube, a pawn high over the cells leases nothing.
        /// </summary>
        public float Reach { get; set; }
        /// <summary>
        /// How many chunks this allocator asks for for the first time per policy tick (<see cref="ChunkGridDefinition.RequestsPerTick"/>),
        /// nearest to its pawns first; the rest stay wanted and are asked for on the following ticks. Chunks already asked for,
        /// already registered or pinned are touched every tick whatever the budget. 0 (the default) asks for every wanted chunk at
        /// once, as before. It paces a burst: a pawn arriving, a teleport, or one that wants chunks again after
        /// <see cref="NetworkIdentity.SetChunkInterest"/> said it needed none, so the leases, registrations and loads behind
        /// them arrive over a few ticks instead of in one frame.
        /// </summary>
        public int RequestsPerTick { get; set; }
        /// <summary>
        /// The affinity group every chunk this allocator asks for is dealt in (<see cref="ChunkGridDefinition.AffinityGroup"/>), or empty
        /// for none (the default). Each request carries it, so the chunk's row is born in the group and leased to the group's owner,
        /// whichever worker asked.
        /// </summary>
        public string AffinityGroup { get; set; } = "";
        /// <summary>Wanted chunks left for a later tick by <see cref="RequestsPerTick"/> at the last <see cref="Tick"/> (diagnostics).</summary>
        public int DeferredRequests { get; private set; }

        public RuntimeGridAllocator(NebulaWorker worker, RuntimeGrid grid)
        {
            this.worker = worker ?? throw new ArgumentNullException(nameof(worker));
            this.grid = grid ?? throw new ArgumentNullException(nameof(grid));
            if (!grid.IsPublic) instances = new Dictionary<ulong, InstanceContainerInfo>();
            ReadScope();
        }

        /// <summary>The grid this allocator works in.</summary>
        public RuntimeGrid Grid => grid;

        /// <summary>The scope this allocator leases chunks in (<c>""</c> for the public world).</summary>
        public string ScopeKey => grid.ScopeKey;

        /// <summary>
        /// What a scoped chunk's lease row is born carrying, cached per chunk. The public world's chunks carry
        /// nothing, exactly as before scoped grids existed, so their rows are byte for byte what they always were.
        /// </summary>
        private InstanceContainerInfo InstanceOf(ulong id, Vector3Int coord)
        {
            if (instances == null) return null;
            if (instances.TryGetValue(id, out var info)) return info;
            info = new InstanceContainerInfo
            {
                InstanceId = grid.InstanceId,
                ScopeKey = grid.ScopeKey,
                // A hosted chunk's part id names its grid as well (docs/container-tree.md D22).
                PartId = grid.PartIdOf(coord),
            };
            instances[id] = info;
            return info;
        }

        /// <summary>Fixed coordinates kept wanted regardless of where entities are, e.g. the origin cell(s).</summary>
        public void AddAnchor(Vector3Int coord)
        {
            coord = grid.Normalize(coord);
            if (!anchors.Contains(coord)) anchors.Add(coord);
        }
        public void RemoveAnchor(Vector3Int coord) => anchors.Remove(grid.Normalize(coord));
        public void ClearAnchors() => anchors.Clear();

        /// <summary>
        /// Keep one chunk wanted without a ring around it: a scope's anchor chunk, which must not be retired
        /// because it is where a client routed by key arrives, but which does not need its neighbours leased on
        /// every worker that has ever seen the scope.
        /// </summary>
        public void AddPin(Vector3Int coord)
        {
            coord = grid.Normalize(coord);
            if (!pins.Contains(coord)) pins.Add(coord);
        }
        public void RemovePin(Vector3Int coord) => pins.Remove(grid.Normalize(coord));

        /// <summary>The interest set as of the last <see cref="Tick"/>: every cell id currently requested.</summary>
        public IReadOnlyCollection<ulong> WantedIds => wanted;
        public bool IsWanted(Vector3Int coord) => wanted.Contains(grid.IdOf(coord));
        public bool IsWanted(ulong id) => wanted.Contains(id);

        /// <summary>
        /// Recompute interest and touch/retire containers accordingly. Cheap to call every frame: the actual work
        /// only runs every <see cref="TickIntervalSeconds"/>. <paramref name="unscaledTime"/> is the caller's own
        /// clock (e.g. <c>Time.unscaledTime</c>); passed in rather than read here so this stays testable without
        /// a running player loop.
        /// </summary>
        public void Tick(float unscaledTime)
        {
            if (!worker.IsRegistered || unscaledTime < next) return;
            next = unscaledTime + TickIntervalSeconds;

            wanted.Clear();
            wantedOrder.Clear();
            pinnedOnly.Clear();
            var scope = ReadScope();
            if (definitionChanged) return;
            bool retiring = scope?.State == ScopeState.Retiring;
            seenThisTick.Clear();
            MarkPawns.Begin();
            // A hosted grid's coordinates are its host's: with the host not here, nothing can be placed in them.
            var host = grid.IsHosted ? grid.Host : null;
            if (MayAllocate(scope) && (!grid.IsHosted || host != null))
            {
                foreach (var a in anchors) AddRing(a);
                foreach (var entity in worker.Authoritative)
                    // Only this grid's own pawns: a player standing in another scope must not drag this world's
                    // chunks into being at the coordinate he happens to occupy over there.
                    // And only one that needs this grid's chunks now: an entity (or the carrier it rides in) that said it needs
                    // none leases none, and is filed where any entity with no chunk under it is (SetChunkInterest).
                    if (entity != null && entity.OwnerClientId != 0 && entity.InstanceId == grid.InstanceId && entity.WantsChunksOf(grid.GridKey)) AddPawn(entity, host, unscaledTime);
                for (int i = 0; i < pins.Count; i++)
                {
                    ulong pinned = grid.IdOf(pins[i]);
                    if (wanted.Add(pinned)) { pinnedOnly.Add(pinned); wantedOrder.Add(pinned); }
                }
            }

            // Forget the velocity of pawns that are gone (or no longer count) so a returning one does not lead from stale data.
            seenScratch.Clear();
            foreach (var entry in lastSeen) if (!seenThisTick.Contains(entry.Key)) seenScratch.Add(entry.Key);
            foreach (var id in seenScratch) lastSeen.Remove(id);

            MarkPawns.End();
            MarkRequest.Begin();
            // Nearest first (the order they were wanted in); a chunk asked for before, registered or pinned is touched whatever the
            // budget, and a new one only while the tick's budget lasts (RequestsPerTick).
            int budget = RequestsPerTick > 0 ? RequestsPerTick : int.MaxValue;
            int deferred = 0;
            for (int i = 0; i < wantedOrder.Count; i++)
            {
                ulong id = wantedOrder[i];
                lastWanted[id] = unscaledTime;
                if (!grid.TryCoordOf(id, out var coord)) continue;
                bool pinned = pinnedOnly.Contains(id);
                if (!pinned && !requested.Contains(id) && ContainerRegistry.GetRuntime(id) == null)
                {
                    if (budget <= 0) { deferred++; continue; }
                    budget--;
                }
                requested.Add(id);
                Request(id, coord, pinned);
            }
            DeferredRequests = deferred;

            MarkRequest.End();
            MarkRetire.Begin();
            scratch.Clear();
            foreach (var c in ContainerRegistry.Runtime)
            {
                // Only this grid's chunks: another scope's allocator owns its own, and retiring a box that is not
                // ours would empty somebody else's world.
                if (!grid.Owns(c)) continue;
                // A retiring scope's chunks belong to the lifecycle, every one of them and not only the anchor: each
                // gets the before-retire window, the forced checkpoint and the acknowledgement the orchestrator waits
                // for (docs/scope-lifecycle.md D4). Releasing one here would skip all three.
                if (retiring) continue;
                if (!c.IsOwnedBy(worker.WorkerId) || wanted.Contains(c.RuntimeId)) continue;
                if (!lastWanted.TryGetValue(c.RuntimeId, out var last)) { lastWanted[c.RuntimeId] = unscaledTime; continue; }
                if (unscaledTime - last < RetireAfterSeconds || worker.RuntimeContainerIdleSeconds(c.RuntimeId) < RetireAfterSeconds) continue;
                if (!MustKeep(c)) scratch.Add(c.RuntimeId);
            }
            foreach (var id in scratch) if (worker.ReleaseRuntimeContainer(id)) { lastWanted.Remove(id); instances?.Remove(id); }

            scratch.Clear();
            foreach (var entry in lastWanted) if (!wanted.Contains(entry.Key) && ContainerRegistry.GetRuntime(entry.Key) == null) scratch.Add(entry.Key);
            foreach (var id in scratch) { lastWanted.Remove(id); instances?.Remove(id); }
            // A chunk no longer wanted and not registered is new again the next time it is wanted (it counts against the budget).
            scratch.Clear();
            foreach (var id in requested) if (!wanted.Contains(id) && ContainerRegistry.GetRuntime(id) == null) scratch.Add(id);
            foreach (var id in scratch) requested.Remove(id);
            MarkRetire.End();
        }

        // The parts of a tick, named for a capture (NebulaChunkedWorld.Update was 1.4 ms a frame at 125 players with nothing inside it named).
        private static readonly Unity.Profiling.ProfilerMarker MarkPawns = new Unity.Profiling.ProfilerMarker("nebula.alloc.pawns");
        private static readonly Unity.Profiling.ProfilerMarker MarkRequest = new Unity.Profiling.ProfilerMarker("nebula.alloc.request");
        private static readonly Unity.Profiling.ProfilerMarker MarkRetire = new Unity.Profiling.ProfilerMarker("nebula.alloc.retire");

        /// <summary>
        /// Whether releasing <paramref name="chunk"/>, an owned chunk nobody has wanted for long enough, would still
        /// unload something that must stay (<c>docs/dynamic-worlds.md</c>, "Retiring a chunk under a carrier"):
        /// <list type="bullet">
        /// <item>A client owns something in it at any carrier depth: a player standing in it, or the pilot of a ship
        /// parked in it, or a passenger of a shuttle in that ship's hangar. A rider is not in the chunk's own
        /// <see cref="Container.Entities"/>, so looking only there retired the ship under its crew.</item>
        /// <item>An authoritative entity filed under it stands in live space somewhere else. Container resolution
        /// keeps an entity in the nearest box when no box holds it yet, so a ship that outran the leased chunks is
        /// still filed under a chunk it left kilometres ago. Where it actually is decides: a cell this allocator wants,
        /// or one whose lease row somebody touched within <see cref="RetireAfterSeconds"/>, is being loaded, and the
        /// entity moves into it as soon as it is registered; releasing the old chunk first would unload it from the
        /// middle of the loaded world. Content standing in space nobody wants is unloaded with the chunk as usual.</item>
        /// <item>Another worker still simulates an entity filed under it: a ghost here whose container is this chunk.
        /// Its authority is on its way to this worker (a handover in flight, or a peer not yet connected). Releasing
        /// now would empty the chunk without it, and the other worker would move the live entity into another box
        /// instead of it being checkpointed with this one. The chunk is kept until the entity arrives.</item>
        /// </list>
        /// </summary>
        private bool MustKeep(Container chunk)
        {
            contents.Clear();
            chunk.CollectContents(contents, throughAuthoritativeCarriersOnly: false);
            bool keep = false;
            for (int i = 0; i < contents.Count && !keep; i++)
            {
                var e = contents[i];
                if (e == null) continue;
                if (e.OwnerClientId != 0) keep = true;
                else if (!e.HasAuthority && e.Container == chunk) keep = true;
                else if (e.HasAuthority && e.Container == chunk && StandsInLiveSpaceOutside(e, chunk)) keep = true;
            }
            contents.Clear();
            return keep;
        }

        private bool StandsInLiveSpaceOutside(NetworkIdentity entity, Container chunk)
        {
            if (!grid.TryCoordOf(chunk.RuntimeId, out var own)) return false;
            var at = grid.Normalize(grid.CoordOf(entity));
            // Inside its own box it stands in this chunk, which nobody wants: that is ordinary unloading.
            if (at == grid.Normalize(own) || !RuntimeGrid.IsValid(at)) return false;
            ulong id = grid.IdOf(at);
            return wanted.Contains(id) || worker.RuntimeContainerIdleSeconds(id) < RetireAfterSeconds;
        }

        /// <summary>
        /// The placement a root grid's chunk row is created with: the chunk's absolute centre, computed in double from
        /// its coordinate (<see cref="RuntimeGrid.PlacementOf"/>). Never its box in simulation space taken back to
        /// absolute: in a scope simulated in clusters that box stands about its own cluster's origin, and converting it
        /// back by position picks whichever cluster's claim lies nearest it, which can be another one, so the row (and
        /// every client that registers the chunk from it) was whole cells off (NEB-524).
        /// </summary>
        internal static ContainerPlacement RowPlacement(RuntimeGrid grid, Vector3Int coord) =>
            grid.PlacementOf(coord);

        /// <summary>
        /// Ask for one wanted chunk. A pin only keeps the row in existence: every worker that knows a scope pins its
        /// anchor, and if each re-stamped it the scope's idle clock would never run (docs/scope-lifecycle.md D4).
        /// Anything else is requested, which touches existing foreign leases too: their owner must not retire our
        /// neighbours.
        /// </summary>
        private void Request(ulong id, Vector3Int coord, bool pinned)
        {
            if (!grid.IsHosted)
            {
                var instance = InstanceOf(id, coord);
                var root = RowPlacement(grid, coord);
                // The group rides on the row (docs/cohesion-hints.md).
                if (!string.IsNullOrEmpty(AffinityGroup)) root.AffinityGroup = AffinityGroup;
                if (pinned) worker.EnsureRuntimeContainer(id, root, instance);
                else worker.RequestRuntimeContainer(id, root, instance);
                return;
            }
            // A row left under a host that is no longer here (a carrier that came back with another id after a
            // restart) would wait for that parent for ever: it is dropped and asked for again under the host we have
            // (at once on a local control plane; on a remote one, whose rows lag our writes, on the next tick).
            var plane = worker.ControlPlane;
            var lease = plane != null && plane.IsConnected ? plane.FindLease(ContainerRegistry.RuntimeContainerId(id)) : null;
            if (lease != null && !string.Equals(lease.ParentId, grid.HostContainerId, StringComparison.Ordinal)
                && (string.IsNullOrEmpty(lease.ParentId) || ContainerRegistry.FindById(lease.ParentId) == null))
            {
                plane.RemoveContainer(lease.ContainerId);
            }
            var placement = grid.PlacementOf(coord);
            if (!string.IsNullOrEmpty(AffinityGroup)) placement.AffinityGroup = AffinityGroup;
            if (pinned) worker.EnsureRuntimeContainer(id, placement, InstanceOf(id, coord));
            else worker.RequestRuntimeContainer(id, placement, InstanceOf(id, coord));
        }

        /// <summary>
        /// The cells one pawn wants: the ring around its cell and, with <see cref="LeadSeconds"/> set, a ring around
        /// every cell on the line to where it will be. For a hosted grid only a pawn inside the host's box, or within
        /// <see cref="Reach"/> of it at either end of the line, counts, and only within <see cref="Reach"/> of the box of
        /// the cell it is over.
        /// </summary>
        private void AddPawn(NetworkIdentity entity, Container host, float now)
        {
            Vector3 position;
            if (grid.IsHosted)
            {
                if (!grid.TryHostPosition(entity, out position)) return;
            }
            // Absolute, about the origin of the cluster the pawn stands in when its scope is simulated in clusters (D26).
            // In a frame, about the cluster of the frame's carrier, not the claim the point falls in (NEB-520).
            else if (LeadSeconds > 0f)
                position = (ScopeClusters.TryAbsoluteOf(entity, entity.ScopePositionPrecise, out var absolute)
                    ? absolute
                    : ContainerRegistry.ToAbsolutePrecise(entity.ToScope(entity.transform.position), grid.InstanceId)).ToVector3();
            else { AddRing(grid.CoordOf(entity)); return; }

            var ahead = position;
            if (LeadSeconds > 0f)
            {
                seenThisTick.Add(entity.NetId);
                if (lastSeen.TryGetValue(entity.NetId, out var last) && now > last.Time)
                {
                    var velocity = (position - last.Position) / (now - last.Time);
                    if (velocity.sqrMagnitude <= MaxLeadSpeed * MaxLeadSpeed) ahead = position + velocity * LeadSeconds;
                }
                lastSeen[entity.NetId] = (position, now);
            }

            if (grid.IsHosted && !NearHost(host, position) && !NearHost(host, ahead)) return;
            var from = grid.CoordOf(entity);
            AddRing(from);
            if (ahead == position) return;
            // Sample the line every half cell, so no cell it passes through is stepped over.
            float step = Mathf.Max(0.01f, grid.LeadStep);
            float length = Vector3.Distance(position, ahead);
            int samples = Mathf.Min(256, Mathf.CeilToInt(length / step));
            var previous = from;
            for (int i = 1; i <= samples; i++)
            {
                var cell = grid.Normalize(grid.CoordOfAbsolute(Vector3.Lerp(position, ahead, (float)i / samples)));
                if (cell == previous) continue;
                previous = cell;
                AddRing(cell);
            }
        }

        /// <summary>
        /// Whether a point in the host's coordinates is inside the host's box grown by <see cref="Reach"/>, and inside the
        /// box of the cell it is over grown by as much.
        /// </summary>
        private bool NearHost(Container host, Vector3 local)
        {
            if (!Within(local, host.Center, host.Size * 0.5f)) return false;
            var cell = grid.Geometry.BoundsOf(grid.Normalize(grid.CoordOfAbsolute(local)));
            return Within(local, cell.center, cell.extents);
        }

        private bool Within(Vector3 local, Vector3 center, Vector3 half)
        {
            var d = local - center;
            return Mathf.Abs(d.x) <= half.x + Reach && Mathf.Abs(d.y) <= half.y + Reach && Mathf.Abs(d.z) <= half.z + Reach;
        }

        private void AddRing(Vector3Int center)
        {
            // Through the grid, not the static helper: a planar grid must not want a layer of cells above and
            // below the one that exists, and the list overload keeps the policy tick allocation-free.
            ring.Clear();
            grid.Neighborhood(center, Ring, ring);
            // Nearest first, so a RequestsPerTick budget asks for the centre before the rim: by Chebyshev distance from the
            // centre, and last any cell a geometry names in other coordinates (across a cube-sphere's face edge).
            for (int d = 0; d <= Ring + 1; d++)
                for (int i = 0; i < ring.Count; i++)
                {
                    var o = ring[i] - center;
                    int distance = Mathf.Min(Ring + 1, Mathf.Max(Mathf.Abs(o.x), Mathf.Max(Mathf.Abs(o.y), Mathf.Abs(o.z))));
                    if (distance != d) continue;
                    ulong id = grid.IdOf(ring[i]);
                    if (wanted.Add(id)) wantedOrder.Add(id);
                }
        }

        private ScopeInfo ReadScope()
        {
            var scope = grid.IsPublic ? null : worker.ControlPlane?.FindScope(grid.ScopeKey);
            if (scope != null)
            {
                string definition = ScopeJson.WriteDefinition(scope.Definition);
                if (!hasSeenScope) observedDefinition = definition;
                hasSeenScope = true;
                // Removing a scope releases its key for different content, but this allocator still owns the
                // original grid arithmetic and pins. Do not create or retire leases using that stale layout.
                definitionChanged = !string.Equals(observedDefinition, definition, StringComparison.Ordinal);
                if (definitionChanged && !warnedDefinitionChanged)
                {
                    warnedDefinitionChanged = true;
                    NebulaLog.Warn($"chunk allocator for scope '{grid.ScopeKey}' stopped because its definition changed; restart the worker or use a new scope key to load the new grid definition");
                }
            }
            return scope;
        }

        private bool MayAllocate(ScopeInfo scope) =>
            !definitionChanged && (scope != null || !hasSeenScope) && scope?.State != ScopeState.Retiring && scope?.State != ScopeState.Retired;

        /// <summary>
        /// Request the container at <paramref name="coord"/> and call <paramref name="onReady"/> once it is
        /// registered (immediately, if it already is). Event-driven, not polling: replaces the
        /// request-then-poll-every-0.1s loops a game otherwise writes by hand at every call site that needs a
        /// container to exist before acting on it. <see cref="ContainerRegistry.RuntimeRegistered"/> is a static,
        /// mesh-wide event, so this fires for a container any worker or the control plane registers, not only ones
        /// this allocator itself requested.
        /// </summary>
        public void EnsureContainer(Vector3Int coord, Action<Container> onReady)
        {
            if (onReady == null) return;
            if (!MayAllocate(ReadScope())) return;
            coord = grid.Normalize(coord);
            ulong id = grid.IdOf(coord);
            var existing = ContainerRegistry.GetRuntime(id);
            if (existing != null) { onReady(existing); return; }
            Request(id, coord, pinned: false);
            Action<Container> handler = null;
            handler = c =>
            {
                if (c.RuntimeId != id) return;
                ContainerRegistry.RuntimeRegistered -= handler;
                if (!MayAllocate(ReadScope())) return;
                onReady(c);
            };
            ContainerRegistry.RuntimeRegistered += handler;
        }
    }
}
