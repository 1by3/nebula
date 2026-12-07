using System;
using System.Collections.Generic;
using System.Diagnostics;
#if NEBULA_SERVICE
using Nebula.ServicePrimitives;
#else
using UnityEngine;
#endif

namespace Nebula
{
    /// <summary>
    /// Why a gateway holds a link to a worker. A link with no reason left is dropped after
    /// <see cref="InterestSettings.LinkLingerSeconds"/>; the reasons are reported in
    /// <see cref="GatewayStats.WorkerLinkReasons"/> because "why am I talking to 40 workers" is the first
    /// question anyone asks of a mesh that is not scoping.
    /// </summary>
    [Flags]
    public enum InterestLinkReason : byte
    {
        None = 0,
        /// <summary>It owns a container overlapping a region some client needs.</summary>
        Region = 1,
        /// <summary>It owns a container within <see cref="InterestSettings.MaxRadius"/> of a focus, so its wide entities could reach us.</summary>
        Foci = 2,
        /// <summary>Its heartbeat says it holds always-relevant entities.</summary>
        Global = 4,
        /// <summary>A policy asked for an entity by id and we do not know yet who owns it.</summary>
        Explicit = 8,
        /// <summary>A client of ours is waiting for a pawn and this worker owns somewhere to put it.</summary>
        Spawn = 16,
        /// <summary>It is authoritative for an entity one of our clients owns.</summary>
        Owned = 32,
        /// <summary>Its heartbeat says it holds far-relevant entities, which it matches against our foci (NEB-388).</summary>
        Far = 64,
    }

    public sealed partial class NebulaGateway
    {
        /// <summary>
        /// The gateway's end of one worker link. The subscription state machine is the shared
        /// <see cref="RegionSubscriptionSender"/>, so the messages a gateway sends and the set a worker keeps
        /// cannot drift apart over a bug in one of two implementations.
        /// </summary>
        private sealed class WorkerLink
        {
            public string WorkerId = "";
            public ushort Index = ushort.MaxValue;
            public RegionSubscriptionSender Sub;
            public InterestLinkReason Reasons;
            /// <summary>When the last reason went away; the link is dropped <see cref="InterestSettings.LinkLingerSeconds"/> later.</summary>
            public double UnneededSince = double.PositiveInfinity;
            /// <summary>The worker incarnation the subscription was built against; a change forces a Full snapshot.</summary>
            public uint Incarnation;
            public bool Linked;
            /// <summary>When the current dial started (<see cref="InterestNow"/>), or NaN when none is in flight.</summary>
            public double DialStartedAt = double.NaN;
            /// <summary>The earliest time another dial may start, so a worker that refuses is not dialled every frame.</summary>
            public double NextDialAt;
        }

        /// <summary>A dial that has not finished its Hello by then is abandoned and tried again.</summary>
        private const double WorkerDialTimeoutSeconds = 10;
        /// <summary>The wait before dialling a worker again after a link was lost or a dial failed.</summary>
        private const double WorkerRedialSeconds = 2;

        /// <summary>
        /// The bridge between the gateway's entity records and the shared evaluation in
        /// <see cref="ClientInterest{T,TSource}"/>. A struct, so an evaluation of thousands of candidates makes no
        /// virtual call and no allocation.
        /// </summary>
        private readonly struct InterestSource : IInterestSource<EntityRecord>
        {
            private readonly NebulaGateway _gateway;
            public InterestSource(NebulaGateway gateway) { _gateway = gateway; }

            public void Describe(ulong id, in EntityRecord value, out InterestEntity entity)
            {
                var root = _gateway.RootOf(value);
                entity = new InterestEntity
                {
                    NetId = id,
                    PrefabId = value.LastSpawn.PrefabId,
                    OwnerClientId = value.OwnerClientId,
                    Container = value.Container,
                    // The decision is made on the root carrier: a ship and everything riding in it enter and
                    // leave as one unit (design D3).
                    X = root.AbsX, Y = root.AbsY, Z = root.AbsZ,
                    Space = root.FrameKey,
                    // Radius and always-relevance come from the root carrier too, not just the position: design
                    // D3 says a carrier and its contents enter and leave as one unit, and a passenger judged at
                    // its own (smaller or larger) radius would cross the boundary on its own tick instead.
                    RelevanceRadius = root.RelevanceRadius,
                    AlwaysRelevant = root.AlwaysRelevant,
                    InterestGroup = value.InterestGroup,
                    CarrierNetId = _gateway.CarrierOf(value.Container),
                    // The scope is resolved through the whole carrier chain, exactly as CanObserve resolves it:
                    // a crate in a ship in a private instance is in that instance, and a policy that filtered on
                    // a zero here would have been filtering on "the public world" for everything carried.
                    InstanceId = _gateway.ScopeContainer(value.Container)?.InstanceId ?? 0,
                };
            }

            public bool Authorize(in InterestClient client, in InterestEntity entity) => _gateway.AuthorizeEntity(client, entity);
        }

        // ------------------------------------------------------------------------------------------- state

        private InterestSettings _interest = InterestSettings.Default;
        /// <summary>Each priority's distance tiers, resolved once from <see cref="_interest"/> and indexed by <see cref="RelevancePriority"/>.</summary>
        private RelevanceTierBands[] _tiers = ResolveTiers(InterestSettings.Default);

        private static RelevanceTierBands[] ResolveTiers(in InterestSettings settings)
        {
            var tiers = new RelevanceTierBands[4];
            for (int p = 0; p < tiers.Length; p++) tiers[p] = settings.TiersFor((RelevancePriority)p);
            return tiers;
        }
        private InterestGrid _interestGrid = InterestGrid.Resolve(InterestSettings.Default);
        private readonly InterestIndex<EntityRecord> _index = new InterestIndex<EntityRecord>();
        /// <summary>Region → the clients whose subscribe discs cover it, so an arriving entity is tested against those and nobody else.</summary>
        private readonly Dictionary<ulong, List<ClientConn>> _regionClients = new Dictionary<ulong, List<ClientConn>>();
        private readonly Dictionary<string, WorkerLink> _links = new Dictionary<string, WorkerLink>();
        private readonly FocusHintFilter _hintFilter = new FocusHintFilter();
        private IInterestPolicy _policy = DefaultInterestPolicy.Instance;
        /// <summary><see cref="_policy"/> when it also decides focus hints; resolved once per assignment, not per hint.</summary>
        private IFocusHintPolicy _hintPolicy;
        /// <summary>Whose turn it is to be evaluated: routine work spread over ticks, dirty clients first.</summary>
        private readonly InterestSchedule _schedule = new InterestSchedule();
        private readonly List<ulong> _dueClients = new List<ulong>();
        /// <summary>Cached so the per-tick dirty scan does not allocate a delegate.</summary>
        private Func<ulong, bool> _isClientDirty;
        private double _lastInterestTickAt = -1;

        /// <summary>Resolved once per control-plane change: which workers a region's entities could live on.</summary>
        private readonly Dictionary<ulong, List<string>> _regionWorkers = new Dictionary<ulong, List<string>>();
        /// <summary>
        /// Salted region key → the scope it belongs to (<see cref="RegionKeys"/>). A key is opaque, and resolving
        /// one to its owning workers needs both its coordinates and the scope to ask the registry in, so the pair
        /// is recorded where the key is made (<c>docs/scope-frames.md</c> D7). Entries are never removed: the map
        /// is bounded by the regions this gateway's clients have covered, exactly like <see cref="_regionWorkers"/>.
        /// </summary>
        private readonly Dictionary<ulong, (ulong Instance, ulong Frame)> _regionScope = new Dictionary<ulong, (ulong, ulong)>();
        /// <summary>Regions at least one link subscribes; a record outside every one of them is evicted.</summary>
        private readonly HashSet<ulong> _subscribedRegions = new HashSet<ulong>();
        private readonly Dictionary<string, ContainerOwnershipEntry> _ownershipById = new Dictionary<string, ContainerOwnershipEntry>();

        // Scratch. Interest runs several times a second over everything near every client, so none of it allocates.
        private readonly List<ulong> _entered = new List<ulong>();
        private readonly List<ulong> _leftIds = new List<ulong>();
        private readonly List<ulong> _regionScratch = new List<ulong>();
        private readonly List<ulong> _fociRegions = new List<ulong>();
        private readonly List<ulong> _explicitIds = new List<ulong>();
        private readonly List<ulong> _alwaysScratch = new List<ulong>();
        private readonly List<Container> _containerScratch = new List<Container>();
        private readonly List<InterestSubscribeMsg> _subOutbox = new List<InterestSubscribeMsg>();
        private readonly List<string> _linkScratch = new List<string>();
        private readonly List<ulong> _evictScratch = new List<ulong>();
        /// <summary>A carrier's subtree while its records' cached placement is brought in line with the index.</summary>
        private readonly List<ulong> _placementScratch = new List<ulong>();
        /// <summary>The same walk for the "who should hear about this now" pass; never the placement list, which may be in use.</summary>
        private readonly List<ulong> _arrivedScratch = new List<ulong>();
        /// <summary>Passengers of a carrier being taken out of the index, so their own placement can be read back.</summary>
        private readonly List<ulong> _orphanScratch = new List<ulong>();
        /// <summary>Entities already reported for a refused carrier link, so a cycle is logged once and not per tick.</summary>
        private readonly HashSet<ulong> _carrierCycleWarned = new HashSet<ulong>();
        /// <summary>The revocation pass has scratch of its own: it can run inside a tick, between evaluations.</summary>
        private readonly List<ulong> _revokeLeft = new List<ulong>();
        /// <summary>Never written to; <see cref="ApplyInterestChanges"/> wants an "entered" list and a revocation has none.</summary>
        private readonly List<ulong> _noEntered = new List<ulong>();
        private readonly List<ClientConn> _revalidateScratch = new List<ClientConn>();
        private bool _revalidating;
        private readonly List<string> _containerIdScratch = new List<string>();
        private readonly List<string> _preparedScratch = new List<string>();
        /// <summary>The same ids as a set: foci overlap, and a linear scan of a few hundred rows per focus is not free.</summary>
        private readonly HashSet<string> _containerIdSeen = new HashSet<string>();
        private readonly List<ContainerOwnershipEntry> _upsertScratch = new List<ContainerOwnershipEntry>();
        private readonly List<string> _removeScratch = new List<string>();
        private readonly NetworkWriter _interestWriter = new NetworkWriter(1024);

        /// <summary>
        /// Seconds the gateway spends asking every worker for a client's pawn by name before deciding it is
        /// really gone and starting the join over. Long enough for a dial, a Hello and a subscription round
        /// trip on a busy mesh; short enough that a player is not left watching an empty world.
        /// </summary>
        private const double PawnRecoverySeconds = 5;

        /// <summary>
        /// How long an owner that only an <see cref="EntityRedirectMsg"/> has named may stay unconfirmed before
        /// the gateway treats the pawn as lost and starts asking for it by name. A handover confirms itself in
        /// a round trip; anything slower than this is the chain that outran the dialling.
        /// </summary>
        private const double PawnHandoverGraceSeconds = 0.75;

        private double _nextSubscriptionAt;
        private long _spawnsSent, _despawnsSent;
        private long _containerBudgetHits;
        private double _evalMsSum, _evalMsMax;
        private long _evalCount;
        private bool _subscriptionsDirty = true;

        /// <summary>
        /// The game's say in what each client hears about. Defaults to
        /// <see cref="DefaultInterestPolicy"/>: one focus at the pawn plus the client's validated hint. Compose
        /// several with <see cref="InterestPolicies.Combine"/>. If the policy also implements
        /// <see cref="IFocusHintPolicy"/> it gets the say over focus hints too.
        /// <para>
        /// Install it before the gateway's first tick — a policy is a security filter, and one installed while
        /// clients are already connected has not been asked about what they can already see. Assigning it is
        /// the next best thing, and it fails closed: every client's current set is re-authorized against the
        /// new policy <b>synchronously, inside this assignment</b> (<see cref="RevalidateAllInterest"/>), so
        /// nothing the new policy refuses is relayed to anybody afterwards. What the new policy newly allows
        /// arrives at the clients' next evaluations, which are still spread over the following ticks.
        /// </para>
        /// </summary>
        public IInterestPolicy InterestPolicy
        {
            get => _policy;
            set
            {
                _policy = value ?? DefaultInterestPolicy.Instance;
                _hintPolicy = _policy as IFocusHintPolicy;
                RevalidateAllInterest();
            }
        }

        /// <summary>Focus hints from clients that survived validation and moved a set (<see cref="FocusHintFilter"/>).</summary>
        public long FocusHintsAccepted => _hintFilter.Accepted;
        /// <summary>Accepted hints that were pulled back to <see cref="InterestSettings.HintMaxDistance"/> of the pawn.</summary>
        public long FocusHintsClamped => _hintFilter.Clamped;
        /// <summary>
        /// Hints dropped for being over <see cref="InterestSettings.HintMaxHz"/>. Counted per <i>attempt</i>, so
        /// a client whose hints are all refused for some other reason still shows up here rather than nowhere.
        /// </summary>
        public long FocusHintsDroppedByRate => _hintFilter.DroppedRate;
        /// <summary>Hints dropped for being NaN, infinite, or further out than any world (<see cref="FocusHintFilter.MaxMagnitude"/>).</summary>
        public long FocusHintsDroppedMalformed => _hintFilter.DroppedMalformed;
        /// <summary>
        /// Hints dropped because this client may not have one: no pawn to clamp to in
        /// <see cref="FocusMode.PawnClamped"/>, <see cref="FocusMode.Disabled"/>, or an
        /// <see cref="IFocusHintPolicy"/> that refused it.
        /// </summary>
        public long FocusHintsDroppedUnauthorized => _hintFilter.DroppedUnauthorized;

        /// <summary>The resolved interest knobs this gateway runs on (clamped; see <see cref="InterestSettings.Validate"/>).</summary>
        public InterestSettings InterestSettingsInUse => _interest;
        /// <summary>The region grid both ends must agree on; it travels in every subscription message.</summary>
        public InterestGrid InterestGridInUse => _interestGrid;
        /// <summary>Entity records cached: what this gateway's clients' subscriptions bring in, not the world.</summary>
        public int CachedEntityCount => _entities.Count;

        /// <summary>
        /// Whether this gateway holds a record for one entity. The count above says how much is cached; this says
        /// <i>what</i>, which is the only way to tell "never sent here" from "sent and filtered out per client" —
        /// a distinction a client-side set cannot answer.
        /// </summary>
        public bool IsEntityCached(ulong netId) => _entities.ContainsKey(netId);

        /// <summary>
        /// Where this gateway currently has an entity bucketed: its <i>effective</i> placement, which for a
        /// carried entity is its root carrier's and not what its own prefab asked for. For tests
        /// and for the debug tooling; false when no record is held.
        /// </summary>
        public bool TryGetCachedPlacement(ulong netId, out InterestPlacement placement, out ulong region)
        {
            if (_entities.TryGetValue(netId, out var rec)) { placement = rec.Placement; region = rec.Region; return true; }
            placement = InterestPlacement.Region;
            region = 0;
            return false;
        }
        /// <summary>Distinct regions subscribed across every worker link.</summary>
        public int SubscribedRegionCount => _subscribedRegions.Count;
        /// <summary>Worker links currently held, for a test or an operator that wants the number without the heartbeat.</summary>
        public int WorkerLinkCount => _links.Count;

        /// <summary>
        /// Most container rows one of this gateway's clients may be told about in one evaluation
        /// (<see cref="InterestSettings.MaxContainerRows"/> at the world's cell size). Derived from the interest
        /// settings, not configured separately.
        /// </summary>
        public int ContainerRowCap => _interest.MaxContainerRows(Config.ResolveWorldCellSize());

        /// <summary>
        /// Evaluations in which a client's foci asked for more container rows than <see cref="ContainerRowCap"/>
        /// allows, so the far ones were withheld. A number that keeps climbing means a policy is handing out
        /// more or wider foci than the mesh is sized for; it is never a correctness problem, because the rows
        /// entities stand in are collected before the cap applies.
        /// </summary>
        public long ContainerBudgetHits => _containerBudgetHits;

        /// <summary>
        /// A byte the game attaches to a client for its policy to filter on (team, faction, party). It is server
        /// state: the client never sends it, which is what makes a team filter a security boundary rather than a
        /// suggestion. Changing it revokes at once and reveals shortly after: everything the policy no longer
        /// authorizes under the new tag is despawned inside this call (<see cref="RevalidateInterest"/>), and
        /// what the new tag newly allows arrives at the client's next evaluation.
        /// </summary>
        public void SetClientTag(ulong clientId, byte team)
        {
            if (!_clientsById.TryGetValue(clientId, out var c) || c.Team == team) return;
            c.Team = team;
            // The server has just changed what this client is allowed; its hint budget should not still be
            // spent on the refusals it collected under the old tag.
            _hintFilter.ResetBudget(clientId);
            RevalidateInterest(c);
        }

        /// <summary>What <see cref="SetClientTag"/> last set for this client (0 by default).</summary>
        public byte GetClientTag(ulong clientId) => _clientsById.TryGetValue(clientId, out var c) ? c.Team : (byte)0;

        /// <summary>
        /// Sixty-four more bits of the same thing (<see cref="InterestClient.Tags"/>): alliances a faction is in,
        /// roles a player holds, fronts a commander is watching — anything a policy wants to test that does not
        /// fit in <see cref="SetClientTag"/>'s single byte. Server state, like the tag, and with the same
        /// timing: what the new tags no longer authorize is despawned inside this call, and what they newly
        /// reveal arrives at the client's next evaluation.
        /// </summary>
        public void SetClientTags(ulong clientId, ulong tags)
        {
            if (!_clientsById.TryGetValue(clientId, out var c) || c.Tags == tags) return;
            c.Tags = tags;
            _hintFilter.ResetBudget(clientId);
            RevalidateInterest(c);
        }

        /// <summary>What <see cref="SetClientTags"/> last set for this client (0 by default).</summary>
        public ulong GetClientTags(ulong clientId) => _clientsById.TryGetValue(clientId, out var c) ? c.Tags : 0;

        /// <summary>
        /// How far this client's own focus hint may move its interest. The default is
        /// <see cref="FocusMode.PawnClamped"/>, so a hint is worth at most
        /// <see cref="InterestSettings.HintMaxDistance"/> of the pawn and a client with no pawn has no hint at
        /// all; <see cref="FocusMode.Free"/> is what gives a strategy camera or a spectator the run of the world.
        /// Only the server may set it — the client cannot ask for it, and cannot tell that it has it except by
        /// what it is sent.
        /// <para>
        /// Instance isolation is unaffected in every mode: a free focus is a wider view of the world the client
        /// is already in, never a way into another one.
        /// </para>
        /// Changing the mode drops the hint the gateway is holding, because a hint accepted under one mode is
        /// not an input the next one ever validated; the client's next hint (within 1/<see
        /// cref="InterestSettings.HintMaxHz"/> s) is judged afresh.
        /// </summary>
        public void SetClientFocusMode(ulong clientId, FocusMode mode)
        {
            if (!_clientsById.TryGetValue(clientId, out var c) || c.FocusMode == mode) return;
            c.FocusMode = mode;
            c.HasHint = false;
            // A client the server has just freed cannot know it, and would otherwise have to wait out the
            // attempt budget it spent while its hints were being refused before its camera answered.
            _hintFilter.ResetBudget(clientId);
            // Dropping the hint only narrows the foci, which is a distance and not a boundary: the entities it
            // was holding leave through the usual hysteresis at the next evaluation.
            c.InterestDirty = true;
        }

        /// <summary>What <see cref="SetClientFocusMode"/> last set for this client (<see cref="FocusMode.PawnClamped"/> by default).</summary>
        public FocusMode GetClientFocusMode(ulong clientId) =>
            _clientsById.TryGetValue(clientId, out var c) ? c.FocusMode : FocusMode.PawnClamped;

        /// <summary>
        /// Put this client at the front of the evaluation queue: a <b>reveal</b>, and additive work generally
        /// (a party joined, a unit was given to the player, a fog cell was uncovered). The gateway calls it
        /// itself when the pawn, instance, carrier, focus mode or focus region changed.
        /// <para>
        /// The timing is honest about what it is: dirty clients jump the routine rotation but are still
        /// bounded per tick (<see cref="InterestSchedule.MinDirtyPerTick"/>,
        /// <see cref="InterestSchedule.DirtyBurst"/>), so on a busy gateway a client may wait a few ticks for
        /// its turn. That is the right trade for showing something <i>more</i>, and the wrong one for taking
        /// something away: for a change that <b>tightens</b> what may be seen call
        /// <see cref="RevalidateInterest"/>, which revokes before this call would even have run.
        /// </para>
        /// </summary>
        public void MarkInterestDirty(ulong clientId)
        {
            if (_clientsById.TryGetValue(clientId, out var c)) c.InterestDirty = true;
        }

        /// <summary>
        /// The same for every client: a world-wide reveal. The evaluations are spread over the following ticks
        /// rather than all run on the next one — see <see cref="InterestSchedule"/> — so this is cheap to call
        /// on a live gateway, and for the same reason it is <b>not</b> how a revocation is applied. Use
        /// <see cref="RevalidateAllInterest"/> when a sweep can take visibility away.
        /// </summary>
        public void MarkAllInterestDirty()
        {
            foreach (var c in _clientsById.Values) c.InterestDirty = true;
        }

        /// <summary>
        /// Re-authorize everything this client can already see, <b>now</b>, and despawn whatever
        /// <see cref="IInterestPolicy.Authorize"/> no longer allows before any further traffic about it is
        /// relayed. This is the immediate half of <see cref="MarkInterestDirty"/> and the call to make whenever
        /// a change can take visibility away: a team or alliance change, a stealth roll, fog closing over a
        /// region, an access rule revoked.
        /// <para>
        /// It costs one authorization per entity the client already holds — no grid query, no candidate scan —
        /// and allocates nothing. It never <i>adds</i> anything: the client is also marked dirty, so what the
        /// same change reveals arrives at its next evaluation, within an eval interval.
        /// </para>
        /// <para>
        /// Safe to call from a policy callback: a nested call falls back to marking the client dirty rather
        /// than re-entering the pass.
        /// </para>
        /// </summary>
        public void RevalidateInterest(ulong clientId)
        {
            if (_clientsById.TryGetValue(clientId, out var c)) RevalidateInterest(c);
        }

        /// <summary>
        /// <see cref="RevalidateInterest"/> for every client: a world-wide tightening (a new policy, a war
        /// declared, a fog sweep that can close as well as open). Every unauthorized replica on this gateway is
        /// gone by the time the call returns.
        /// <para>
        /// The cost is one authorization per replica the gateway is currently serving — about what one round of
        /// evaluation costs, concentrated into this call instead of spread over an eval interval. That is
        /// affordable for the events this is for, and it is the reason the routine rotation is still staggered:
        /// this is not a per-tick path, and nothing calls it for ordinary movement or camera updates.
        /// </para>
        /// </summary>
        public void RevalidateAllInterest()
        {
            // The clients are copied out first: an authorization callback is game code, and a collection
            // modified under a foreach would turn a policy that disconnects somebody into an exception here.
            _revalidateScratch.Clear();
            foreach (var c in _clientsById.Values) _revalidateScratch.Add(c);
            for (int i = 0; i < _revalidateScratch.Count; i++) RevalidateInterest(_revalidateScratch[i]);
            _revalidateScratch.Clear();
        }

        private void RevalidateInterest(ClientConn client)
        {
            // Whatever else happens, the additive half is scheduled: a revocation pass adds nothing, and a
            // caller that tightened one rule and loosened another must still see the loosening.
            client.InterestDirty = true;
            if (!client.Welcomed || client.Interest == null || _revalidating) return;
            _revalidating = true;
            try
            {
                // The snapshot is retaken here and not reused: the tag, the mode or the pawn is exactly what
                // just changed, and authorizing against the stale one would answer the previous question. So are
                // the windows: a link that just closed, or a pawn that just crossed, changes what may be seen through them.
                RefreshWindows(client, false);
                client.Interest.Client = SnapshotClient(client);
                _revokeLeft.Clear();
                client.Interest.Revalidate(_index, _revokeLeft);
                // ApplyInterestChanges keeps design §8's order: the despawns, then the container rows that
                // nothing needs any more.
                if (_revokeLeft.Count > 0) ApplyInterestChanges(client, _noEntered, _revokeLeft);
                _revokeLeft.Clear();
            }
            finally { _revalidating = false; }
        }

        /// <summary>
        /// A client the gateway has admitted, as the server-side surface reports it. A snapshot taken on the
        /// gateway loop: nothing in it is a live reference.
        /// </summary>
        public readonly struct GatewayClientInfo
        {
            /// <summary>The mesh-wide session id; the same across a reconnection with a session token.</summary>
            public readonly ulong ClientId;
            /// <summary>The authenticated subject (<c>PlayerIdentity</c>), "" when there is none.</summary>
            public readonly string Identity;
            public readonly string Name;
            /// <summary>The simulation scope the client's pawn is in; 0 is the public world (and a client with no pawn yet).</summary>
            public readonly ulong InstanceId;
            public readonly bool IsBot;
            /// <summary>The session was reclaimed (a reconnection), not started fresh.</summary>
            public readonly bool Reclaimed;
            /// <summary>The verified token's forwarded claims (<see cref="NebulaConfig.ForwardedClaims"/>); empty, never null, for an anonymous player.</summary>
            public IReadOnlyDictionary<string, string> Claims => _claims ?? PlayerClaims.Empty;
            private readonly IReadOnlyDictionary<string, string> _claims;

            public GatewayClientInfo(ulong clientId, string identity, string name, ulong instanceId, bool isBot, bool reclaimed)
                : this(clientId, identity, name, instanceId, isBot, reclaimed, null) { }

            public GatewayClientInfo(ulong clientId, string identity, string name, ulong instanceId, bool isBot, bool reclaimed, IReadOnlyDictionary<string, string> claims)
            {
                ClientId = clientId; Identity = identity ?? ""; Name = name ?? "";
                InstanceId = instanceId; IsBot = isBot; Reclaimed = reclaimed;
                _claims = claims ?? PlayerClaims.Empty;
            }
        }

        /// <summary>
        /// An authenticated client has been welcomed: it has a session id and an identity, and its interest is
        /// about to be evaluated for the first time. This is where a server extension gives it its tags and its
        /// focus mode, because both are read by the very first evaluation.
        /// <para>
        /// Raised on the gateway loop, synchronously, and the gateway is mid-welcome: a handler may call the
        /// <c>SetClient…</c>/<c>MarkInterestDirty</c> methods and read the gateway's own state, but it must not
        /// block, and it must not throw (an exception is caught and logged, never passed to the client).
        /// </para>
        /// </summary>
        public event Action<GatewayClientInfo> ClientJoined;

        /// <summary>
        /// A welcomed client is gone from this gateway: it disconnected, was rejected, or its session was taken
        /// over somewhere else (in which case another gateway raises its own <see cref="ClientJoined"/>). Raised
        /// on the gateway loop under the same rules as <see cref="ClientJoined"/>; by the time it runs the
        /// client's interest state has already been let go, so its id no longer resolves.
        /// </summary>
        public event Action<GatewayClientInfo> ClientLeft;

        private void RaiseClientEvent(Action<GatewayClientInfo> handler, ClientConn client, string what)
        {
            if (handler == null) return;
            ulong instance = 0;
            if (client.PawnNetId != 0 && _entities.TryGetValue(client.PawnNetId, out var pawn))
                instance = ScopeContainer(pawn.Container)?.InstanceId ?? 0;
            try { handler(new GatewayClientInfo(client.ClientId, client.Identity, client.Name, instance, client.IsBot, client.Reclaimed, client.Claims)); }
            catch (Exception e) { NebulaLog.Error($"a {what} handler threw: {e.Message}"); }
        }

        /// <summary>Entities in one client's set right now (-1 when there is no such client). For tests and tooling.</summary>
        public int InterestSetSize(ulong clientId) => _clientsById.TryGetValue(clientId, out var c) ? c.Visible.Count : -1;

        // ------------------------------------------------------------------------------------------- set-up

        private void InitializeInterest()
        {
            var issues = new List<ConfigIssue>();
            Config.Validate(issues);
            foreach (var issue in issues)
            {
                if (issue.Severity == ConfigSeverity.Error) NebulaLog.Error($"config: {issue.Field}: {issue.Message}");
                else if (issue.Severity == ConfigSeverity.Warning) NebulaLog.Warn($"config: {issue.Field}: {issue.Message}");
            }
            _interest = Config.ToInterestSettings();
            _tiers = ResolveTiers(_interest);
            _interestGrid = Config.ToInterestGrid();
            _hintFilter.Settings = _interest;
            NebulaLog.Info($"interest: radius {_interest.Radius} m (+{_interest.ExitMargin} exit, +{_interest.SubscribeMargin} subscribe), {_interestGrid}, eval {_interest.EvalHz} Hz");
            for (int p = 1; p < _tiers.Length; p++)
                if (_tiers[p].Override) NebulaLog.Info($"interest: {(RelevancePriority)p} entities use their own tiers: {_tiers[p]}");
        }

        private double InterestNow => _clock.Elapsed.TotalSeconds;

        // ------------------------------------------------------------------------------------------- positions

        /// <summary>
        /// The record's absolute world position, cached on the record and refreshed only when a pose or container
        /// actually changes. The gateway shifts no floating origin of its own, and a position it reads through a
        /// container shared with a worker in the same process has that scope's origin added back
        /// (<see cref="AbsoluteOf"/>), so a region key computed here is absolute and never moves under a client.
        /// </summary>
        private void RefreshAbsolute(EntityRecord rec)
        {
            // In its region space: absolute in the scope, or frame-local on a planet with regions of its own (D18).
            var position = RegionSpaceOf(rec.Container, rec.LastSpawn.LocalPosition, out ulong frameKey);
            rec.AbsX = position.X;
            rec.AbsY = position.Y;
            rec.AbsZ = position.Z;
            rec.FrameKey = frameKey;
        }

        /// <summary>
        /// The entity the interest decision is made on: itself, or the outermost carrier it rides in. Carried
        /// entities inherit their root carrier's decision so a passenger cannot pop separately from its ship.
        /// <para>
        /// The walk goes all the way up, however deep the chain. Stopping at a constant would make
        /// a deep passenger judged at its own position rather than its ship's, which is the pop D3 exists to
        /// prevent. Container references arrive on the wire rather than through the cycle-refusing index, so the
        /// bound is the number of records held — a chain longer than that has revisited one.
        /// </para>
        /// </summary>
        private EntityRecord RootOf(EntityRecord rec)
        {
            for (int hops = 0; hops <= _entities.Count && TryCarrierOf(rec.Container, out ulong carrierNetId, out _); hops++)
            {
                if (!_entities.TryGetValue(carrierNetId, out var carrier) || carrier == rec) break;
                rec = carrier;
            }
            return rec;
        }

        /// <summary>
        /// The region key a record is bucketed under: its root carrier's absolute position, packed, and salted with
        /// the scope that carrier chain resolves to (<see cref="RegionKeys"/>). Two scopes may occupy exactly the
        /// same absolute coordinates once each has its own origin frame, so the salt is what keeps their regions —
        /// and therefore their subscriptions — apart (<c>docs/scope-frames.md</c> D7).
        /// </summary>
        private ulong RegionOf(EntityRecord rec)
        {
            var root = RootOf(rec);
            return RegionKeys.Salt(_interestGrid.RegionOf(root.AbsX, root.AbsY, root.AbsZ), InstanceOf(root), root.FrameKey);
        }

        /// <summary>The isolation id an entity's carrier chain resolves to; 0 for the public world.</summary>
        private ulong InstanceOf(EntityRecord rec) => ScopeContainer(rec.Container)?.InstanceId ?? 0UL;

        /// <summary>
        /// The scope a client's region keys are salted with: the one its pawn actually stands in, and the key it
        /// asked for in its <c>Hello</c> while it has no pawn yet, so a client's window is in its own world from
        /// the first evaluation rather than from the first spawn. While the pawn's carrier chain cannot be
        /// resolved it is the scope the client was last in (<see cref="ScopeOfClient"/>).
        /// </summary>
        private ulong InstanceOf(ClientConn client) => ScopeOfClient(client);

        // ------------------------------------------------------------------------------------------- the index

        /// <summary>
        /// Put a record where the scans will find it. The three lines below are the record's <b>own</b> placement —
        /// the global list when its prefab is always relevant, the wide list when its own radius outreaches a region
        /// scan, otherwise its region. Where it <i>actually</i> sits is the index's answer, which is read back by
        /// <see cref="SyncCarriedPlacement"/>: while an entity rides in something it sits exactly where its root
        /// carrier sits, and every gateway-side decision made from the cached placement has to agree.
        /// </summary>
        private void IndexEntity(EntityRecord rec)
        {
            RefreshAbsolute(rec);
            if (rec.AlwaysRelevant) _index.AddGlobal(rec.NetId, rec);
            else if (rec.RelevanceRadius > _interest.Radius) _index.AddWide(rec.NetId, rec);
            else _index.Add(rec.NetId, RegionOf(rec), rec);
            // The item is in the index, so the link can only be Linked, Detached, Unchanged or Cycle here.
            LinkCarrier(rec);
            SyncCarriedPlacement(rec);
        }

        /// <summary>
        /// The record's carrier changed — it boarded, it was put ashore, or the ship it rides in was itself moved
        /// into another one. Re-link it and read the whole subtree's placement back, because a link moves
        /// everything riding in the item as well as the item itself.
        /// </summary>
        private void RelinkCarrier(EntityRecord rec)
        {
            // A record with no index entry at all: put it back rather than leave a cached row no scan can find.
            // IndexEntity links the carrier itself, so there is nothing more to do here.
            if (LinkCarrier(rec) == CarrierLink.UnknownItem) { IndexEntity(rec); return; }
            SyncCarriedPlacement(rec);
        }

        /// <summary>
        /// Point the index at this record's carrier (0 when its container is not a dynamic one), reporting a
        /// refused link. A cycle ("this crate is inside itself") is a bug in whatever decided the parenting; the
        /// index keeps the link it had rather than accept a subtree it could not walk, and saying so once per
        /// entity is the only way it is ever noticed.
        /// </summary>
        private CarrierLink LinkCarrier(EntityRecord rec)
        {
            ulong carrier = CarrierOf(rec.Container);
            var result = _index.SetCarrier(rec.NetId, carrier);
            if (result == CarrierLink.Cycle)
            {
                if (_carrierCycleWarned.Add(rec.NetId))
                    NebulaLog.Error($"entity #{rec.NetId} cannot be carried by #{carrier}: that would put it inside itself. The link is refused and #{rec.NetId} keeps carrier #{_index.CarrierOf(rec.NetId)}; fix whatever parented these containers on the worker that published it.");
            }
            else _carrierCycleWarned.Remove(rec.NetId);
            return result;
        }

        /// <summary>
        /// Copy the index's answer onto one record. <see cref="EntityRecord.Placement"/> and
        /// <see cref="EntityRecord.Region"/> are a cache of where the entity sits, read by the eviction sweep and
        /// by the region → clients fan-out; taking them from the entity's own prefab flags instead would keep an
        /// always-relevant crate cached on a gateway its ship is nowhere near, and offer it to every client.
        /// </summary>
        private void ReadPlacement(EntityRecord rec)
        {
            if (!_index.TryGetPlacement(rec.NetId, out var placement, out ulong region)) return;
            rec.Placement = placement;
            rec.Region = region;
        }

        /// <summary>
        /// <see cref="ReadPlacement"/> for a record and everything riding in it, to any depth. Called after
        /// anything that can move a root: an index placement, a carrier link, a rebucket, a carrier arriving
        /// after its passengers. There is no cap: the whole subtree moves or none of it does.
        /// </summary>
        private void SyncCarriedPlacement(EntityRecord rec)
        {
            ReadPlacement(rec);
            if (!_index.HasCarried(rec.NetId)) return;
            _placementScratch.Clear();
            int count = _index.CollectCarried(rec.NetId, _placementScratch);
            for (int i = 0; i < count; i++)
                if (_entities.TryGetValue(_placementScratch[i], out var passenger)) ReadPlacement(passenger);
            _placementScratch.Clear();
        }

        /// <summary>
        /// <see cref="OnEntityArrived"/> for a record and everything riding in it: a ship that arrives somewhere
        /// new brings its passengers with it, and they are not offered to that region's clients by anything else
        /// until their own next state entry turns up.
        /// </summary>
        private void ConsiderCarried(EntityRecord rec)
        {
            // The ids are taken before anything is considered: an evaluation can evict a record, and the walk
            // must not be reading the index while that happens.
            _arrivedScratch.Clear();
            int count = _index.HasCarried(rec.NetId) ? _index.CollectCarried(rec.NetId, _arrivedScratch) : 0;
            OnEntityArrived(rec);
            for (int i = 0; i < count; i++)
                if (_entities.TryGetValue(_arrivedScratch[i], out var passenger)) OnEntityArrived(passenger);
            _arrivedScratch.Clear();
        }

        /// <summary>Recompute the key only when the pose moved it: one multiply and floor per axis, then nothing.</summary>
        private void RebucketIfMoved(EntityRecord rec)
        {
            RefreshAbsolute(rec);
            // Carried, or not bucketed by region at all: the index decides where it sits, and Move would refuse.
            // The placement is still read back, because the carrier's own move may have just reseated it.
            if (rec.Placement != InterestPlacement.Region || _index.CarrierOf(rec.NetId) != 0)
            {
                _index.SetValue(rec.NetId, rec);
                ReadPlacement(rec);
                return;
            }
            ulong region = RegionOf(rec);
            if (region == rec.Region) return;
            if (!_index.Move(rec.NetId, region)) { ReadPlacement(rec); return; }
            SyncCarriedPlacement(rec);
            ConsiderCarried(rec);
        }

        /// <summary>
        /// Take a record out of the index. Removing a carrier orphans its passengers, and the index puts each of
        /// them back on its own placement: their cached rows have to follow, or a passenger that outlives its
        /// ship would stay addressed to the region the ship took away with it.
        /// </summary>
        private void UnindexEntity(EntityRecord rec)
        {
            _orphanScratch.Clear();
            int orphans = _index.HasCarried(rec.NetId) ? _index.CollectCarried(rec.NetId, _orphanScratch) : 0;
            _index.Remove(rec.NetId);
            _carrierCycleWarned.Remove(rec.NetId);
            for (int i = 0; i < orphans; i++)
                if (_entities.TryGetValue(_orphanScratch[i], out var passenger)) ReadPlacement(passenger);
            _orphanScratch.Clear();
        }

        /// <summary>
        /// An entity spawned into, or rebucketed into, a region: test it against the clients whose subscribe discs
        /// cover that region and nobody else. This is the whole point of the region → clients map — without it
        /// every spawn in the world would cost one test per connected client.
        /// <para>
        /// The placement is the effective one, so a carried always-relevant or wide passenger costs the clients
        /// of its carrier's region and no others: its own prefab settings do not make every client a candidate
        /// for a crate in somebody else's ship.
        /// </para>
        /// </summary>
        private void OnEntityArrived(EntityRecord rec)
        {
            double now = InterestNow;
            if (rec.Placement != InterestPlacement.Region)
            {
                // Wide and global entities are not in any one region; every client is a candidate for them.
                foreach (var client in _clientsById.Values) ConsiderFor(client, rec, now);
                return;
            }
            // The clients that already hold a replica are re-tested wherever it went. A region key is per scope
            // (docs/scope-frames.md D7), so an entity that crossed from the public world into a scope — or between
            // two scopes — lands in a bucket whose clients are a different set entirely, and without this nothing
            // would tell the ones it left until their next scheduled evaluation. ConsiderOne is idempotent, so a
            // client in both lists is simply tested twice.
            for (int i = rec.Observers.Count - 1; i >= 0; i--) ConsiderFor(rec.Observers[i], rec, now);
            if (!_regionClients.TryGetValue(rec.Region, out var list)) return;
            for (int i = list.Count - 1; i >= 0; i--) ConsiderFor(list[i], rec, now);
        }

        private void ConsiderFor(ClientConn client, EntityRecord rec, double now)
        {
            if (!client.Welcomed || client.Interest == null) return;
            _entered.Clear();
            _leftIds.Clear();
            client.Interest.ConsiderOne(_index, rec.NetId, now, _entered, _leftIds);
            ApplyInterestChanges(client, _entered, _leftIds);
        }

        // ------------------------------------------------------------------------------------------- observers

        private void AddObserver(EntityRecord rec, ClientConn client)
        {
            if (!rec.Observers.Contains(client)) rec.Observers.Add(client);
        }

        private void RemoveObserver(EntityRecord rec, ClientConn client) => rec.Observers.Remove(client);

        /// <summary>
        /// Drop the client from every entity that had it as an observer (it disconnected, or its session moved).
        /// Every path that removes a client goes through here, so it is also where the rotation lets go of it
        /// and where <see cref="ClientLeft"/> is raised.
        /// </summary>
        private void ForgetClientInterest(ClientConn client)
        {
            bool welcomed = client.Welcomed;
            // Only if the session id really is gone: a takeover removes the old link *after* the replacement has
            // claimed the same id, and taking that id out of the rotation would stop evaluating the new client.
            if (!_clientsById.ContainsKey(client.ClientId)) _schedule.Remove(client.ClientId);
            if (client.Interest != null)
            {
                foreach (ulong netId in client.Interest.Ids)
                    if (_entities.TryGetValue(netId, out var rec)) RemoveObserver(rec, client);
                client.Interest.Clear();
            }
            foreach (ulong region in client.Regions)
                if (_regionClients.TryGetValue(region, out var list) && list.Remove(client) && list.Count == 0) _regionClients.Remove(region);
            client.Regions.Clear();
            client.Visible.Clear();
            client.ViewSeq.Clear();
            client.KnownContainers.Clear();
            client.KnownPortals.Clear();
            client.KnownPortalLinks.Clear();
            client.PreparedRows.Clear();
            client.RowsLeaving.Clear();
            client.Windows.Clear();
            client.WindowCarriers.Clear();
            client.FrameWindows.Clear();
            ReleaseFar(client, sendGone: false);
            _hintFilter.Forget(client.ClientId);
            _subscriptionsDirty = true;
            if (welcomed) RaiseClientEvent(ClientLeft, client, nameof(ClientLeft));
        }

        // ------------------------------------------------------------------------------------------- evaluation

        /// <summary>
        /// Everything interest does once per tick: evaluate the clients whose turn it is, then bring the worker
        /// subscriptions in line.
        /// <para>
        /// Whose turn it is comes from <see cref="InterestSchedule"/> and not from a per-client deadline. A
        /// deadline staggers nothing: clients evaluated together are given the same next deadline and stay in
        /// lockstep for the rest of the session, which is how a hundred-client gateway ends up doing all its
        /// interest work on one tick in four and nothing on the other three. The schedule spreads the routine
        /// share over the ticks of one interval and still lets a dirty client — a new pawn, another instance, a
        /// changed focus mode, a policy that said so — be evaluated on the next tick.
        /// </para>
        /// </summary>
        private void TickInterest()
        {
            double now = InterestNow;
            double dt = _lastInterestTickAt >= 0 ? now - _lastInterestTickAt : 0;
            _lastInterestTickAt = now;
            if (dt < 0) dt = 0;
            ExpireFarRecords(now);
            if (_schedule.Count > 0)
            {
                _isClientDirty ??= IsClientInterestDirty;
                _schedule.Collect(dt, _interest.EvalHz, _isClientDirty, _dueClients);
                for (int i = 0; i < _dueClients.Count; i++)
                {
                    // A client can leave between the slice being taken and being walked (a policy handler, an
                    // eviction): look it up rather than holding a reference to something already forgotten.
                    if (_clientsById.TryGetValue(_dueClients[i], out var client) && client.Welcomed) EvaluateClient(client, now);
                }
            }
            if (now >= _nextSubscriptionAt || _subscriptionsDirty)
            {
                _nextSubscriptionAt = now + Math.Max(0.05, _interest.EvalInterval);
                _subscriptionsDirty = false;
                UpdateSubscriptions(now);
            }
        }

        /// <summary>
        /// Say once per client that it ran into one of the interest limits. Once, because every one of them is
        /// re-tested four times a second and a log line per evaluation would bury the mesh's own messages.
        /// </summary>
        private void WarnOnce(ClientConn client, string what)
        {
            if (client.InterestLimitWarned) return;
            client.InterestLimitWarned = true;
            NebulaLog.Warn($"client {client.ClientId} '{client.Name}': {what}");
        }

        private bool IsClientInterestDirty(ulong clientId) =>
            _clientsById.TryGetValue(clientId, out var client) && client.Welcomed && client.InterestDirty;

        private void EvaluateClient(ClientConn client, double now)
        {
            long started = Stopwatch.GetTimestamp();
            client.InterestDirty = false;
            client.Interest ??= new ClientInterest<EntityRecord, InterestSource>(new InterestSource(this));
            client.Interest.Settings = _interest;
            client.Interest.Grid = _interestGrid;
            // Before the scan, not after it: the index is bucketed per scope, so a client whose salt was still the
            // public world's would find nothing in its own world on this pass (docs/scope-frames.md D7).
            client.Interest.ScopeSalt = RegionKeys.SaltOf(InstanceOf(client));
            client.Query ??= new InterestQuery();

            // The windows first: they decide what the client may see beyond its own scope, and the snapshot reports them.
            RefreshWindows(client, true);
            var snapshot = SnapshotClient(client);
            client.Interest.Client = snapshot;
            client.Query.Reset(_interest);
            _policy.Collect(snapshot, client.Query);
            AddPortalWindows(client, client.Query);
            AddEnclosingSpaceFoci(client, snapshot, client.Query);
            AddFrameApproachFoci(client, snapshot, client.Query);
            AddLeadFocus(client, snapshot, client.Query);
            if (client.Query.Overflowed) WarnOnce(client, $"its policy asked for more than {_interest.MaxFoci} foci or {_interest.MaxExplicitPerClient} explicit entities; the rest are dropped.");
            if (client.Query.BoxesClamped) WarnOnce(client, $"a box focus was wider than InterestMaxRadius ({_interest.MaxRadius} m) and was shrunk to it about its center.");

            client.Interest.SetFoci(client.Query.Foci);
            _alwaysScratch.Clear();
            if (client.PawnNetId != 0) _alwaysScratch.Add(client.PawnNetId);
            // Everything this client owns is in its set at full rate, wherever it is: it is the thing the client's
            // own prediction reconciles against.
            // So is what it drives, for the same reason (docs/driven-vehicles.md D3).
            foreach (var rec in _entities.Values) if (rec.OwnerClientId == client.ClientId || rec.DriverClientId == client.ClientId) _alwaysScratch.Add(rec.NetId);
            var extras = client.Query.Entities;
            for (int i = 0; i < extras.Count; i++) _alwaysScratch.Add(extras[i]);
            foreach (ulong carrier in client.WindowCarriers) _alwaysScratch.Add(carrier);
            client.Interest.SetAlways(_alwaysScratch);

            _entered.Clear();
            _leftIds.Clear();
            client.Interest.Evaluate(_index, now, _entered, _leftIds);
            UpdateClientRegions(client);
            ApplyInterestChanges(client, _entered, _leftIds);
            // After the replica set, so what just left it can drop to a marker and what just entered it leaves the far tier.
            EvaluateFar(client, snapshot);
            // What the client can *see* has been dealt with; what it must be able to *build* has not. A camera
            // over empty terrain changes no entity at all, so the container window is brought in line here and
            // not only when something entered or left the set (design D60).
            SyncOwnershipWindow(client);
            SyncPortals(client);

            double ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            _evalMsSum += ms;
            _evalCount++;
            if (ms > _evalMsMax) _evalMsMax = ms;
        }

        /// <summary>The facts a policy is given about a client. A snapshot: a policy can never reach into live gateway state.</summary>
        private InterestClient SnapshotClient(ClientConn client)
        {
            var snapshot = new InterestClient
            {
                ClientId = client.ClientId,
                Identity = client.Identity,
                Name = client.Name,
                PawnNetId = client.PawnNetId,
                Team = client.Team,
                Tags = client.Tags,
                FocusMode = client.FocusMode,
                PortalWindows = client.Windows.Count,
            };
            if (client.PawnNetId != 0 && _entities.TryGetValue(client.PawnNetId, out var pawn))
            {
                var root = RootOf(pawn);
                snapshot.HasPawn = true;
                snapshot.PawnX = root.AbsX; snapshot.PawnY = root.AbsY; snapshot.PawnZ = root.AbsZ;
                snapshot.PawnSpace = root.FrameKey;
                // The scope comes from the pawn's own container chain, not from the root it resolved to: they
                // are the same container by construction, and asking the pawn keeps this line and CanObserve's
                // reading the same thing.
                snapshot.InstanceId = ScopeOfClient(client);
                snapshot.PawnCarrierNetId = root != pawn ? root.NetId : 0;
            }
            if (client.HasHint)
            {
                snapshot.HasHint = true;
                snapshot.HintX = client.HintX; snapshot.HintY = client.HintY; snapshot.HintZ = client.HintZ;
            }
            return snapshot;
        }

        /// <summary>
        /// A pawn on a planet with regions of its own (<c>docs/container-tree.md</c> D18) is looked at in the planet's
        /// regions by the policy's focus; this adds a focus at the same place in every space around it, out to the
        /// scope's own, so the ships overhead and the planet next door stay in view.
        /// </summary>
        private void AddEnclosingSpaceFoci(ClientConn client, in InterestClient snapshot, InterestQuery query)
        {
            if (!snapshot.HasPawn || snapshot.PawnSpace == 0 || !_entities.TryGetValue(client.PawnNetId, out var pawn)) return;
            var root = RootOf(pawn);
            ulong key = root.FrameKey;
            var frame = FrameOfRecordSpace(root.Container, key);
            var position = new Double3(root.AbsX, root.AbsY, root.AbsZ);
            for (int hops = 0; hops < 8 && TryLiftOut(ref frame, ref position, ref key); hops++)
                query.AddFocus(InterestFocus.Point(position.X, position.Y, position.Z, 1f, client.PawnNetId, key));
        }

        /// <summary>
        /// A pawn moving fast enough gets a second focus <see cref="InterestSettings.FocusLeadSeconds"/> of travel ahead of it,
        /// in its own space (<see cref="InterestSettings.LeadOffset"/>): entities ahead join its set, and their regions are
        /// subscribed, before it gets there, instead of up to an evaluation interval plus a spawn round trip late. The velocity
        /// is the pawn's root's (the ship it rides), as last reported.
        /// </summary>
        private void AddLeadFocus(ClientConn client, in InterestClient snapshot, InterestQuery query)
        {
            if (!snapshot.HasPawn || _interest.FocusLeadSeconds <= 0f || !_entities.TryGetValue(client.PawnNetId, out var pawn)) return;
            var root = RootOf(pawn);
            var v = root.LastSpawn.Velocity;
            var lead = _interest.LeadOffset(new Double3(v.x, v.y, v.z));
            if (lead.X == 0 && lead.Y == 0 && lead.Z == 0) return;
            query.AddFocus(InterestFocus.Point(root.AbsX + lead.X, root.AbsY + lead.Y, root.AbsZ + lead.Z, 1f, client.PawnNetId, root.FrameKey));
        }

        private readonly ulong[] _chainKeys = new ulong[10];
        private readonly Double3[] _chainPositions = new Double3[10];
        /// <summary>The box (frame-local min and max) of each frame with regions of its own, by frame key; see <see cref="FrameExtent"/>.</summary>
        private readonly Dictionary<ulong, (Vector3 Min, Vector3 Max)> _frameExtents = new Dictionary<ulong, (Vector3, Vector3)>();

        /// <summary>
        /// The mirror of <see cref="AddEnclosingSpaceFoci"/>: a pawn in the space around a frame with regions of its own
        /// (a planet, a station) that opted in and is within the frame's own <see cref="Container.FrameApproachMargin"/> of its box
        /// also gets a focus <i>in</i> that frame, so a pilot over a planet sees the outposts and players standing on it
        /// (<c>docs/container-tree.md</c> D18, D23). The focus is at the point of the frame's box nearest the pawn, in the
        /// frame's coordinates: a focus at the pawn's own place would be at the pawn's true distance from the ground, further
        /// than any entity's radius reaches from a few kilometres up, so the planet would be invisible from where a pilot
        /// wants to see it. The margin bounds how far off the box the pawn looks in (and the regions a planar grid would
        /// otherwise subscribe from any height). Every space around the pawn is tried; the frames the pawn is already in,
        /// or rides in, are skipped because the policy's focus and the enclosing foci cover them.
        /// The same focus is what links the frame's workers to this gateway and tells them the client's regions
        /// (<see cref="LinkNearbyOwners"/>, <see cref="UpdateClientRegions"/>), so there is no second rule on the workers.
        /// </summary>
        private void AddFrameApproachFoci(ClientConn client, in InterestClient snapshot, InterestQuery query)
        {
            if (_ownRegionFrames.Count == 0 || !snapshot.HasPawn || !_entities.TryGetValue(client.PawnNetId, out var pawn)) return;
            var root = RootOf(pawn);
            ulong key = root.FrameKey;
            var space = FrameOfRecordSpace(root.Container, key);
            var position = new Double3(root.AbsX, root.AbsY, root.AbsZ);
            int levels = 0;
            _chainKeys[levels] = key; _chainPositions[levels++] = position;
            for (int hops = 0; hops < 8 && TryLiftOut(ref space, ref position, ref key); hops++)
            {
                _chainKeys[levels] = key; _chainPositions[levels++] = position;
            }
            ulong instance = InstanceOf(client);
            foreach (string id in _ownRegionFrames)
            {
                var frame = RefOfId(id);
                // A frame fixed inside a carrier's frame (an octant) is lifted out through its parent's placement, not here.
                if (frame.IsNone || frame.IsRuntime) continue;
                ulong frameKey = RegionKeys.FrameKeyOf(frame);
                // Off unless the container opted in: looking into a frame from outside widens every near client's interest.
                float margin = ApproachMarginOf(id, frame);
                if (margin <= 0f) { client.ApproachFrames.Remove(frameKey); continue; }
                int inside = -1;
                for (int i = 0; i < levels && inside < 0; i++) if (_chainKeys[i] == frameKey) inside = i;
                if (inside >= 0) { client.ApproachFrames.Remove(frameKey); continue; }
                // Where the frame is in the space around it, and which of the pawn's spaces that is.
                var origin = Double3.Zero;
                ulong outerKey = frameKey;
                var lifted = frame;
                if (!TryLiftOut(ref lifted, ref origin, ref outerKey)) continue;
                int level = -1;
                for (int i = 0; i < levels && level < 0; i++) if (_chainKeys[i] == outerKey) level = i;
                if (level < 0) continue;
                // Two worlds standing on the same ground are two sets of regions: only the client's own scope.
                ulong frameInstance = ulong.MaxValue;
                if (frame.IsDynamic) { if (_entities.TryGetValue(frame.NetId, out var carrier)) frameInstance = InstanceOf(carrier); }
                else { var fixedBox = ContainerRegistry.Resolve(frame); if (fixedBox != null) frameInstance = fixedBox.InstanceId; }
                if (frameInstance != instance) continue;
                // The frame's axes in that space: a point maps to origin + M * point, and the pawn is mapped back by the inverse. The origin
                // stays in double and only offsets from it are floats: a planet stands 10^8 m out, where a float is 8 m apart.
                if (!FrameAxes(frame, frameKey, origin, out var map)) continue;
                var relative = (_chainPositions[level] - origin).ToVector3();
                var inFrame = map.inverse.MultiplyPoint3x4(relative);
                FrameExtent(frame, frameKey, out var min, out var max);
                var nearest = Vector3.Max(min, Vector3.Min(max, inFrame));
                float distance = Vector3.Distance(relative, map.MultiplyPoint3x4(nearest));
                bool held = client.ApproachFrames.Contains(frameKey);
                if (distance > (held ? margin + Math.Max(_interest.ExitMargin, margin * 0.1f) : margin)) { client.ApproachFrames.Remove(frameKey); continue; }
                client.ApproachFrames.Add(frameKey);
                query.AddFocus(InterestFocus.Point(nearest.x, nearest.y, nearest.z, 1f, client.PawnNetId, frameKey));
            }
        }

        /// <summary>The approach margin a frame opted into (<see cref="Container.FrameApproachMargin"/>): its lease row's, else the registry's container's; 0 is off.</summary>
        private float ApproachMarginOf(string id, ContainerRef frame)
        {
            if (_approachMargins.TryGetValue(id, out float margin)) return margin;
            var box = ContainerRegistry.Resolve(frame);
            return box != null ? box.FrameApproachMargin : 0f;
        }

        /// <summary>A point of a frame in the region space around it (<see cref="TryLiftOut"/> for one point).</summary>
        private bool LiftPoint(ContainerRef frame, ulong frameKey, Vector3 local, out Double3 outer)
        {
            outer = Double3.From(local);
            return TryLiftOut(ref frame, ref outer, ref frameKey);
        }

        /// <summary>
        /// A frame's axes in the region space around it, as a matrix with no translation: a frame-local point p is <paramref name="origin"/> + M p
        /// there. Sampled over a long step, so float rounding stays negligible; the origin is kept apart, in double. False for a degenerate frame.
        /// </summary>
        private bool FrameAxes(ContainerRef frame, ulong frameKey, Double3 origin, out Matrix4x4 map)
        {
            const float Step = 1024f;
            map = Matrix4x4.identity;
            if (!LiftPoint(frame, frameKey, new Vector3(Step, 0f, 0f), out var ex)
                || !LiftPoint(frame, frameKey, new Vector3(0f, Step, 0f), out var ey)
                || !LiftPoint(frame, frameKey, new Vector3(0f, 0f, Step), out var ez)) return false;
            map.SetColumn(0, (ex - origin).ToVector3() / Step);
            map.SetColumn(1, (ey - origin).ToVector3() / Step);
            map.SetColumn(2, (ez - origin).ToVector3() / Step);
            return Mathf.Abs(map.determinant) >= 1e-9f;
        }

        /// <summary>
        /// The box of a frame with regions of its own, in the frame's coordinates, as far as this gateway can know it.
        /// A container the registry holds (a baked one, or any when a worker shares the process) gives its own box. A
        /// carried one is not on the gateway, whose lease rows carry no box for it, so the boxes of the runtime
        /// containers fixed in it stand for it: where a planet has ground, which is where anything can stand. With
        /// neither it is the frame's origin, and only a pawn right over that point is near it.
        /// </summary>
        private void FrameExtent(ContainerRef frame, ulong frameKey, out Vector3 min, out Vector3 max)
        {
            if (_frameExtents.TryGetValue(frameKey, out var known)) { min = known.Min; max = known.Max; return; }
            min = max = Vector3.zero;
            var c = ContainerRegistry.Resolve(frame);
            if (c != null)
            {
                min = c.Center - c.Size * 0.5f;
                max = c.Center + c.Size * 0.5f;
            }
            else
            {
                bool any = false;
                foreach (var kv in _ownershipById)
                {
                    var entry = kv.Value;
                    if (!entry.HasBounds || !entry.HasPlacement || !kv.Key.StartsWith("rt_", StringComparison.Ordinal)) continue;
                    var center = Vector3.zero;
                    if (!TryOwnRegionsAncestor(RefOfId(kv.Key), ref center, out var owner) || RegionKeys.FrameKeyOf(owner) != frameKey) continue;
                    var half = entry.Placement.Size * 0.5f;
                    min = any ? Vector3.Min(min, center - half) : center - half;
                    max = any ? Vector3.Max(max, center + half) : center + half;
                    any = true;
                }
            }
            _frameExtents[frameKey] = (min, max);
        }

        /// <summary>
        /// Authorization checks the instance rules first (an unknown container is never
        /// observable, a scope is isolated except through the window of an open portal link, <c>docs/portals.md</c> D21), then the game's policy. A failure here removes the entity
        /// at once with no hysteresis, because this is a boundary and not a distance.
        /// </summary>
        private bool AuthorizeEntity(in InterestClient client, in InterestEntity entity)
        {
            if (!_clientsById.TryGetValue(client.ClientId, out var conn)) return false;
            if (!_entities.TryGetValue(entity.NetId, out var rec)) return false;
            return CanObserve(conn, rec) && _policy.Authorize(client, entity);
        }

        /// <summary>
        /// The regions this client's foci cover at the subscribe radius: what the gateway asks workers for, and
        /// the key of the region → clients map that makes an arriving entity cheap.
        /// </summary>
        /// <summary>One region key this client wants this pass, remembering which scope resolves it.</summary>
        private void Want(ClientConn client, ulong region, ulong instanceId, ref bool changed, ulong frameKey = 0)
        {
            _regionScope[region] = (instanceId, frameKey);
            if (!client.NextRegions.Add(region)) return;
            if (client.Regions.Contains(region)) return;
            changed = true;
            if (!_regionClients.TryGetValue(region, out var list)) _regionClients[region] = list = new List<ClientConn>(4);
            list.Add(client);
        }

        /// <summary>The region space of each entry of <see cref="_regionScratch"/> (0: the scope's own).</summary>
        private readonly List<ulong> _regionSpaceScratch = new List<ulong>();
        /// <summary>The scope of each entry of <see cref="_regionScratch"/>: the client's own, or the far side's of a window (<c>docs/portals.md</c> D23).</summary>
        private readonly List<ulong> _regionScopeScratch = new List<ulong>();
        private readonly List<string> _ownerScratch = new List<string>();

        private void UpdateClientRegions(ClientConn client)
        {
            _regionScratch.Clear();
            _regionSpaceScratch.Clear();
            _regionScopeScratch.Clear();
            ulong instance = InstanceOf(client);
            var foci = client.Interest.Foci;
            for (int i = 0; i < foci.Count; i++)
            {
                var focus = foci[i];
                double reach = focus.Scaled(_interest.SubscribeRadius);
                int from = _regionScratch.Count;
                if (focus.IsBox)
                    _interestGrid.CollectBox(focus.X - focus.HalfX - reach, focus.Y - focus.HalfY - reach, focus.Z - focus.HalfZ - reach,
                        focus.X + focus.HalfX + reach, focus.Y + focus.HalfY + reach, focus.Z + focus.HalfZ + reach, _regionScratch);
                else _interestGrid.CollectDisc(focus.X, focus.Y, focus.Z, reach, _regionScratch);
                // Which region space each collected region is in: a focus on a planet collects the planet's (D18).
                for (int r = from; r < _regionScratch.Count; r++) { _regionSpaceScratch.Add(focus.Space); _regionScopeScratch.Add(focus.HasScope ? focus.Scope : instance); }
            }
            bool changed = false;
            // A client is in one scope, so its regions are salted with that scope: it asks its workers for the regions
            // of its own world and never for another's (docs/scope-frames.md D7). The one exception is a window onto
            // another scope through an open portal link: its regions are salted with the far side's scope and subscribed
            // beside the client's own, and the window rule of CanObserve decides what reaches it (docs/portals.md D23).
            client.NextRegions.Clear();
            for (int i = 0; i < _regionScratch.Count; i++)
            {
                ulong frameKey = _regionSpaceScratch[i];
                ulong scope = _regionScopeScratch[i];
                if (frameKey != 0) { Want(client, RegionKeys.Salt(_regionScratch[i], scope, frameKey), scope, ref changed, frameKey); continue; }
                Want(client, _regionScratch[i] ^ RegionKeys.SaltOf(scope), scope, ref changed);
            }
            foreach (ulong region in client.Regions)
            {
                if (client.NextRegions.Contains(region)) continue;
                changed = true;
                if (_regionClients.TryGetValue(region, out var list) && list.Remove(client) && list.Count == 0) _regionClients.Remove(region);
            }
            if (!changed) return;
            client.Regions.Clear();
            foreach (ulong region in client.NextRegions) client.Regions.Add(region);
            _subscriptionsDirty = true;
        }

        /// <summary>
        /// Turn what the evaluation decided into what goes on the wire, in the one order a client can act on:
        /// the containers a spawn will name, then the spawns (carriers first), then the despawns, then the
        /// containers nothing needs any more.
        /// </summary>
        private void ApplyInterestChanges(ClientConn client, List<ulong> entered, List<ulong> left)
        {
            if (entered.Count == 0 && left.Count == 0) return;
            if (entered.Count > 0) SendOwnershipUpserts(client, entered);
            // The carriers the rows of a window are fixed in come first, whatever their depth: a row's frame cannot be built without them (docs/portals.md D20).
            if (client.WindowCarriers.Count > 0)
                for (int i = 0; i < entered.Count; i++)
                {
                    if (!client.WindowCarriers.Contains(entered[i]) || !_entities.TryGetValue(entered[i], out var carrier)) continue;
                    client.Visible.Add(carrier.NetId);
                    PromoteFromFar(client, carrier.NetId);
                    AddObserver(carrier, client);
                    SendSpawn(client, carrier);
                }
            for (int i = 0; i < entered.Count; i++)
            {
                if (!_entities.TryGetValue(entered[i], out var rec)) continue;
                if (client.WindowCarriers.Count > 0 && client.WindowCarriers.Contains(rec.NetId)) continue; // sent above
                client.Visible.Add(rec.NetId);
                PromoteFromFar(client, rec.NetId);
                AddObserver(rec, client);
                SendSpawn(client, rec);
            }
            for (int i = 0; i < left.Count; i++)
            {
                ulong netId = left[i];
                client.Visible.Remove(netId);
                uint epoch = 0;
                if (_entities.TryGetValue(netId, out var rec)) { RemoveObserver(rec, client); epoch = rec.Epoch; }
                // Its far marker first, so the client never holds neither (D112).
                DemoteToFar(client, netId);
                SendDespawn(client, netId, epoch);
            }
            if (left.Count > 0) SendOwnershipRemoves(client);
        }

        /// <summary>
        /// A spawn carries the newest pose and the newest keyframe of every behavior the client may have (its
        /// audience, docs/sync-audience.md D4), plus a fresh view sequence.
        /// </summary>
        private void SendSpawn(ClientConn client, EntityRecord rec)
        {
            ushort seq = client.ViewSeq.TryGetValue(rec.NetId, out ushort previous) ? (ushort)(previous + 1) : (ushort)1;
            client.ViewSeq[rec.NetId] = seq;
            var msg = rec.LastSpawn.ForClient();
            msg.State = CachedStateFor(rec, client);
            ResetSyncBehind(rec, client);
            // The maps as they are now, not as the spawn had them (docs/replicated-collections.md D6).
            if (rec.Maps != null) msg.Maps = rec.Maps.Encode();
            msg.ViewSeq = seq;
            _interestWriter.Reset();
            msg.Write(_interestWriter, MsgId.EntitySpawn);
            AppendReliable(client, _interestWriter.ToSegment());
            _spawnsSent++;
        }

        private void SendDespawn(ClientConn client, ulong netId, uint epoch)
        {
            client.ViewSeq.TryGetValue(netId, out ushort seq);
            client.SyncBehind?.Remove(netId);
            _interestWriter.Reset();
            new EntityDespawnMsg { NetId = netId, Epoch = epoch, ViewSeq = seq }.Write(_interestWriter, MsgId.EntityDespawn);
            AppendReliable(client, _interestWriter.ToSegment());
            _despawnsSent++;
        }

        /// <summary>Every client that had this entity is told it is gone; the record's observer list is the exact audience.</summary>
        /// <param name="toFar">The entity is alive and only out of this gateway's reach on its worker: hand it to each client's far tier first (D112).</param>
        private void DespawnFromObservers(EntityRecord rec, bool toFar = false)
        {
            for (int i = rec.Observers.Count - 1; i >= 0; i--)
            {
                var client = rec.Observers[i];
                client.Visible.Remove(rec.NetId);
                client.Interest?.Remove(rec.NetId, null);
                if (toFar) DemoteToFar(client, rec.NetId);
                SendDespawn(client, rec.NetId, rec.Epoch);
            }
            rec.Observers.Clear();
        }

        // ------------------------------------------------------------------------------------------- chunk interest

        /// <summary>
        /// The chunk grids a client's pawn needs no chunks of now (<see cref="ClientChunkInterestMsg"/>): its windows leave their rows
        /// out from the next sync on, and a grid it wants again is sent at once, nearest the foci first as the windows always are.
        /// Only this client's own rows are affected, so it is taken as sent. A message that repeats the set it already has changes
        /// nothing and recomputes nothing.
        /// </summary>
        private void OnClientChunkInterest(ClientConn client, in ClientChunkInterestMsg msg)
        {
            int count = 0;
            bool same = true;
            if (msg.OptedOut != null)
                foreach (var key in msg.OptedOut)
                {
                    if (key == null) continue;
                    count++;
                    if (!client.ChunkOptOuts.Contains(key)) same = false;
                }
            if (same && count == client.ChunkOptOuts.Count) return;
            client.ChunkOptOuts.Clear();
            if (msg.OptedOut != null) foreach (var key in msg.OptedOut) if (key != null) client.ChunkOptOuts.Add(key);
            SyncOwnershipWindow(client);
        }

        /// <summary>
        /// Whether the row <paramref name="id"/> is a chunk of a grid <paramref name="client"/> opted out of: a hosted chunk names its grid
        /// in its part id, and a root chunk's grid is keyed by its scope.
        /// </summary>
        private bool OptedOutRow(ClientConn client, string id)
        {
            if (client.ChunkOptOuts.Count == 0 || !_ownershipById.TryGetValue(id, out var row) || row.Instance == null) return false;
            string part = row.Instance.PartId;
            if (ChunkKeys.TryParseHostedPartId(part, out var gridKey, out _)) return client.ChunkOptOuts.Contains(gridKey);
            return ChunkKeys.TryParsePartId(part, out _) && client.ChunkOptOuts.Contains(row.Instance.ScopeKey ?? "");
        }

        // ------------------------------------------------------------------------------------------- focus hints

        /// <summary>
        /// A client told us where it is looking, in absolute world coordinates. It is an input: malformed
        /// values are dropped before anything reads them, the rate of attempts is capped before any game code
        /// runs, and what the point may then do is the server's decision and
        /// never the client's — the per-client <see cref="FocusMode"/> (<see cref="SetClientFocusMode"/>), which
        /// an <see cref="IFocusHintPolicy"/> may narrow or widen for this one hint. By default the point is
        /// clamped to <see cref="InterestSettings.HintMaxDistance"/> of the pawn, and a client with no pawn has
        /// its hint refused outright rather than being handed the world it has no body in. A client cannot make
        /// the gateway stream it the map by claiming to look at it.
        /// </summary>
        private void OnClientFocusHint(ClientConn client, in ClientFocusHintMsg msg)
        {
            // Hints are sequenced and the clear is reliable, so they can cross: anything from before the newest
            // generation is a late arrival and must not re-establish a focus the client already gave up.
            if (!client.HintGenerationKnown) { client.HintGenerationKnown = true; client.HintGeneration = (byte)(msg.Generation - (msg.Clear ? 1 : 0)); }
            if (ClientFocusHintMsg.IsStale(msg.Generation, client.HintGeneration)) return;
            if (msg.Clear)
            {
                // A clear for the generation we already hold was overtaken by a hint of that same generation:
                // the client has set a new focus since, and that one stands.
                if (msg.Generation == client.HintGeneration) return;
                client.HintGeneration = msg.Generation;
                // Narrowing interest is never an attack, so a clear bypasses the rate limit — dropping it
                // would leave the client paying for a view it no longer has.
                if (client.HasHint) { client.HasHint = false; client.InterestDirty = true; }
                return;
            }
            // The generation advances for every hint we saw, including the ones dropped below. A dropped hint
            // is still evidence of where the client is up to, and leaving the fence behind would let an older
            // hint arriving after it win — the exact thing the sequence exists to prevent.
            client.HintGeneration = msg.Generation;

            // Malformed first, before the snapshot and before any game code: a NaN that reached an
            // IFocusHintPolicy would be the gateway handing an extension a value it cannot defend against
            // (design D80).
            if (_hintFilter.Malformed(msg.X, msg.Y, msg.Z)) return;
            double now = InterestNow;
            // Then the rate limit, on the *attempt* and not on the acceptance. Everything after this line is
            // work a client could otherwise ask for as fast as it can send — the snapshot, and the game's own
            // hint policy — and a hint that is going to be refused anyway must pay for the asking, or a
            // pawn-less client would have an unlimited path into extension code.
            if (_hintFilter.ThrottledAttempt(client.ClientId, now)) return;

            bool hasPawn = false;
            double px = 0, py = 0, pz = 0;
            if (client.PawnNetId != 0 && _entities.TryGetValue(client.PawnNetId, out var pawn))
            {
                var root = RootOf(pawn);
                hasPawn = true; px = root.AbsX; py = root.AbsY; pz = root.AbsZ;
            }
            var decision = new FocusHintDecision { Mode = client.FocusMode, X = msg.X, Y = msg.Y, Z = msg.Z };
            if (_hintPolicy != null) decision = _hintPolicy.AuthorizeFocusHint(SnapshotClient(client), decision);
            if (!_hintFilter.Authorizes(decision.Mode, hasPawn))
            {
                // A refusal revokes. A policy that has just said no — or a free camera whose pawn has gone —
                // must not leave the last hint it was allowed standing for the rest of the session, and the
                // client is sending again within 1/HintMaxHz s if it is still allowed anything.
                if (client.HasHint) { client.HasHint = false; client.InterestDirty = true; }
                return;
            }
            if (!_hintFilter.TryAccept(client.ClientId, now, decision.X, decision.Y, decision.Z, decision.Mode,
                hasPawn, px, py, pz, out double x, out double y, out double z)) return;
            bool first = !client.HasHint;
            ulong before = first ? 0 : _interestGrid.RegionOf(client.HintX, client.HintY, client.HintZ);
            client.HasHint = true;
            client.HintX = x; client.HintY = y; client.HintZ = z;
            // Only a hint that crossed a region edge can change what the client should hear about right now;
            // the rest is answered by its next scheduled evaluation, which is what keeps a 5 Hz hint cheap.
            if (first || before != _interestGrid.RegionOf(x, y, z)) client.InterestDirty = true;
        }

        // ------------------------------------------------------------------------------------------- subscriptions

        /// <summary>
        /// Bring every worker link in line with what the clients need: resolve the needed regions to
        /// their owning workers, dial the workers that have a reason and let go of the ones that do not, send the
        /// subscription deltas, and evict records in regions nobody subscribes any more.
        /// </summary>
        private void UpdateSubscriptions(double now)
        {
            foreach (var link in _links.Values)
            {
                link.Reasons = InterestLinkReason.None;
                link.Sub.BeginPass();
            }
            _fociRegions.Clear();
            _explicitIds.Clear();
            _explicitSet.Clear();
            bool unreachablePawn = false;

            foreach (var client in _clientsById.Values)
            {
                if (!client.Welcomed) continue;
                // Every region id this client contributes is its own scope's, or a window's far scope (docs/scope-frames.md D7, docs/portals.md D23).
                ulong instance = InstanceOf(client);
                foreach (ulong region in client.Regions)
                {
                    var owners = WorkersForRegion(region);
                    for (int i = 0; i < owners.Count; i++) NeedRegion(owners[i], region);
                }
                if (client.Interest != null)
                {
                    var foci = client.Interest.Foci;
                    for (int i = 0; i < foci.Count; i++)
                    {
                        ulong focusScope = foci[i].HasScope ? foci[i].Scope : instance;
                        ulong key = RegionKeys.Salt(_interestGrid.RegionOf(foci[i].X, foci[i].Y, foci[i].Z), focusScope, foci[i].Space);
                        if (!_fociRegions.Contains(key)) _fociRegions.Add(key);
                        LinkNearbyOwners(foci[i]);
                    }
                    if (client.Query != null)
                    {
                        var extras = client.Query.Entities;
                        for (int i = 0; i < extras.Count; i++) AddExplicit(extras[i]);
                    }
                }
                // The carriers of the ground a window shows it, wherever their workers are (NEB-426, docs/portals.md D20).
                foreach (ulong carrier in client.WindowCarriers) AddExplicit(carrier);
                // A client that owns an entity must hear about it wherever it is, so its worker is linked. The
                // worker is resolved through the control plane, not through the links we already hold: after a
                // handover the owner may be one we have never dialled, and this is where we dial it.
                if (client.PawnNetId != 0)
                {
                    bool placed = false;
                    if (_entities.TryGetValue(client.PawnNetId, out var pawn))
                    {
                        // The ship it rides in decides which world it is in, so it is followed wherever it goes.
                        FollowCarriers(pawn);
                        string ownerId = WorkerIdOfIndex(pawn.OwnerWorkerIndex);
                        // The link is held even while the owner is only a redirect's word, because dialling it
                        // is how the announcement that confirms it can arrive at all.
                        if (!string.IsNullOrEmpty(ownerId) && EnsureLink(ownerId) != null)
                        {
                            Reason(ownerId, InterestLinkReason.Owned);
                            placed = !pawn.OwnerUnconfirmed;
                        }
                    }
                    if (placed) { client.PawnLostSince = 0; client.PawnRecovering = false; }
                    else if (RecoverPawn(client, now)) unreachablePawn = true;
                }
                // Somewhere to put a client that has no pawn yet: without this the gateway would have no link to
                // ask for a spawn, and a first join into an empty mesh could never complete.
                if (client.PawnNetId == 0 && client.DisconnectAt == 0) LinkSpawnCandidates();
            }
            // Whatever rides in those carriers is followed with them (docs/scope-activation.md D21).
            FollowPassengers();

            // An explicit id we cannot place yet: link every live worker until one of them answers (design D5).
            bool unresolved = unreachablePawn;
            for (int i = 0; i < _explicitIds.Count && !unresolved; i++) unresolved = !_entities.ContainsKey(_explicitIds[i]);
            foreach (var w in ControlPlane.Workers)
            {
                if (w.Status == WorkerStatus.Dead || !ControlPlane.IsWorkerAlive(w, Config.WorkerTimeoutSeconds)) continue;
                if (w.HasGlobalEntities) Reason(w.WorkerId, InterestLinkReason.Global);
                if (w.HasFarEntities && FarClasses.AnyBudget) Reason(w.WorkerId, InterestLinkReason.Far);
                if (unresolved) Reason(w.WorkerId, InterestLinkReason.Explicit);
            }

            _subscribedRegions.Clear();
            _linkScratch.Clear();
            foreach (var link in _links.Values)
            {
                link.Sub.EndPass(now);
                link.Sub.Grid = _interestGrid;
                link.Sub.LingerSeconds = _interest.RegionLingerSeconds;
                link.Sub.ResyncSeconds = _interest.ResyncSeconds;
                link.Sub.SetFoci(_fociRegions);
                link.Sub.SetEntities(_explicitIds);
                foreach (ulong region in link.Sub) _subscribedRegions.Add(region);
                if (link.Reasons == InterestLinkReason.None)
                {
                    if (double.IsPositiveInfinity(link.UnneededSince)) link.UnneededSince = now;
                    if (now - link.UnneededSince >= _interest.LinkLingerSeconds) { _linkScratch.Add(link.WorkerId); continue; }
                }
                else link.UnneededSince = double.PositiveInfinity;
                FlushSubscription(link);
            }
            for (int i = 0; i < _linkScratch.Count; i++) DropLink(_linkScratch[i], "no client needs it any more");
            EvictUnsubscribedRecords();
        }

        /// <summary>
        /// A client whose pawn the gateway cannot place: there is no record for it, or the record names a worker
        /// that is gone, or only a redirect said who owns it and nobody has confirmed. Everything downstream of
        /// interest is derived from the pawn — the client's only focus, the link that keeps the pawn published,
        /// its own prediction — so sitting on this would leave the client connected and permanently pawn-less,
        /// which is exactly what it looks like in a chunked world under fast travel.
        /// <para>
        /// To repair this, subscribe to the pawn <b>by name</b> on every live
        /// worker (the caller links them all), so whichever worker holds it announces it and the record is
        /// rebuilt wherever it went. Only if nobody answers within <see cref="PawnRecoverySeconds"/> is the pawn
        /// really gone, and then the client starts the join over rather than staying a spectator for ever.
        /// </para>
        /// <returns>Whether every live worker should be linked for this client.</returns>
        /// </summary>
        private bool RecoverPawn(ClientConn client, double now)
        {
            if (client.DisconnectAt != 0) return false;
            if (client.PawnLostSince == 0) { client.PawnLostSince = now; return false; }
            // An ordinary handover is unconfirmed for a moment; only an episode that outlasts the grace is a
            // problem, and linking every worker for every crossing would be its own kind of bug.
            double waited = now - client.PawnLostSince;
            if (waited < PawnHandoverGraceSeconds) return false;
            if (!client.PawnRecovering)
            {
                client.PawnRecovering = true;
                NebulaLog.Warn($"client {client.ClientId} '{client.Name}': cannot place pawn #{client.PawnNetId} after {waited:0.00}s; asking every worker for it by name");
            }
            if (waited < PawnRecoverySeconds)
            {
                AddExplicit(client.PawnNetId);
                return true;
            }
            // Nobody owns it any more. Drop what we think we know and let the client be placed again; a stale
            // record here would keep the client out of its own world for the rest of the session.
            ulong lost = client.PawnNetId;
            NebulaLog.Warn($"client {client.ClientId} '{client.Name}': pawn #{lost} was not claimed by any worker; starting the join again");
            client.PawnLostSince = 0;
            client.PawnRecovering = false;
            BeginRecovery(client);
            if (_entities.ContainsKey(lost)) ForgetEntity(lost);
            client.NextSpawnAttempt = 0;
            return false;
        }

        /// <summary>
        /// Which workers could hold an entity bucketed in this region: the owners of every container overlapping
        /// the region box grown by the meshing band, or the nearest container's owner when the region sits in the
        /// gaps between boxes (the rule <see cref="ContainerRegistry.Find"/> already uses for entities).
        /// </summary>
        private List<string> WorkersForRegion(ulong region)
        {
            if (_regionWorkers.TryGetValue(region, out var cached)) return cached;
            var owners = new List<string>(2);
            _regionScope.TryGetValue(region, out var space);
            ulong instanceId = space.Instance;
            if (space.Frame != 0)
            {
                // A region of a frame with regions of its own: whoever holds any part of that frame (D18).
                FrameOwners(space.Frame, owners);
                _regionWorkers[region] = owners;
                return owners;
            }
            // The key is per scope; the arithmetic is on the plain packing, and the container query is asked in
            // the same scope, so a region of one world never resolves to the owner of another's box.
            _interestGrid.BoundsOf(RegionKeys.Unsalt(region, instanceId), out double minX, out double minY, out double minZ, out double maxX, out double maxY, out double maxZ);
            float margin = Config.GhostBandMargin + Config.HandoverHysteresis;
            // A planar region is an infinite column; a finite box tall enough to hold any world is what a
            // container query can answer, and the exact per-entity test happens on the gateway anyway.
            if (double.IsInfinity(minY)) { minY = -10000; maxY = 10000; }
            var center = new Vector3((float)((minX + maxX) / 2), (float)((minY + maxY) / 2), (float)((minZ + maxZ) / 2));
            var size = new Vector3((float)(maxX - minX) + 2 * margin, (float)(maxY - minY) + 2 * margin, (float)(maxZ - minZ) + 2 * margin);
            // Absolute, like every region; the registry is asked in its own frame for that scope (NEB-337).
            ContainerRegistry.Overlapping(InRegistryFrame(new Bounds(center, size), instanceId), _containerScratch, instanceId);
            for (int i = 0; i < _containerScratch.Count; i++)
            {
                string id = _containerScratch[i].OwnerWorkerId;
                if (!string.IsNullOrEmpty(id) && !owners.Contains(id)) owners.Add(id);
            }
            if (owners.Count == 0)
            {
                var nearest = ContainerRegistry.Find(InRegistryFrame(new Bounds(center, Vector3.zero), instanceId).center, null, instanceId);
                if (nearest != null && !string.IsNullOrEmpty(nearest.OwnerWorkerId)) owners.Add(nearest.OwnerWorkerId);
            }
            _regionWorkers[region] = owners;
            return owners;
        }

        private void NeedRegion(string workerId, ulong region)
        {
            var link = EnsureLink(workerId);
            if (link == null) return;
            link.Reasons |= InterestLinkReason.Region;
            link.Sub.Need(region);
        }

        /// <summary>
        /// Owners of containers within <see cref="InterestSettings.MaxRadius"/> of a focus get the foci but no
        /// regions: that is all a worker needs to decide whether one of its wide entities reaches this gateway.
        /// </summary>
        private void LinkNearbyOwners(in InterestFocus focus)
        {
            if (focus.Space != 0)
            {
                // A focus in a frame with regions of its own: the frame's owners are the ones whose wide entities could reach it.
                _ownerScratch.Clear();
                FrameOwners(focus.Space, _ownerScratch);
                for (int i = 0; i < _ownerScratch.Count; i++) Reason(_ownerScratch[i], InterestLinkReason.Foci);
                return;
            }
            float reach = _interest.MaxRadius;
            var box = new Bounds(new Vector3((float)focus.X, (float)focus.Y, (float)focus.Z), new Vector3(2 * reach, 2 * reach, 2 * reach));
            // A window's focus is in the far scope's space, and the owners of its boxes are the ones whose wide entities could reach it.
            ulong scope = focus.HasScope ? focus.Scope : 0UL;
            ContainerRegistry.Overlapping(InRegistryFrame(box, scope), _containerScratch, scope);
            for (int i = 0; i < _containerScratch.Count; i++) Reason(_containerScratch[i].OwnerWorkerId, InterestLinkReason.Foci);
        }

        private void LinkSpawnCandidates()
        {
            for (int i = 0; i < ContainerRegistry.All.Count; i++) Reason(ContainerRegistry.All[i].OwnerWorkerId, InterestLinkReason.Spawn);
            for (int i = 0; i < ContainerRegistry.Runtime.Count; i++) Reason(ContainerRegistry.Runtime[i].OwnerWorkerId, InterestLinkReason.Spawn);
        }

        private void Reason(string workerId, InterestLinkReason reason)
        {
            var link = EnsureLink(workerId);
            if (link != null) link.Reasons |= reason;
        }

        /// <summary>
        /// Hold a link to this worker, dialling it if we are not already talking to it. A held link whose connection
        /// was lost, or whose dial failed or never finished, is dialled again (CLOUD-11): a link kept alive by a
        /// waiting client's spawn reason used to stay unconnected for good, holding every join at ScopeNotReady
        /// while the worker reported ready.
        /// </summary>
        private WorkerLink EnsureLink(string workerId)
        {
            if (string.IsNullOrEmpty(workerId)) return null;
            if (_links.TryGetValue(workerId, out var link))
            {
                if (!_workersById.ContainsKey(workerId)) Redial(link);
                return link;
            }
            var info = ControlPlane.FindWorker(workerId);
            if (info == null || info.Status == WorkerStatus.Dead) return null;
            link = new WorkerLink { WorkerId = workerId, Index = (ushort)info.WorkerIndex, Sub = new RegionSubscriptionSender(() => InterestNow) };
            link.Sub.Grid = _interestGrid;
            _links[workerId] = link;
            if (!_workersById.ContainsKey(workerId) && !_dialing.Contains(workerId)) Dial(link, info.Address, info.Port, info.WorkerIndex, "interest");
            return link;
        }

        private void Dial(WorkerLink link, string address, int port, uint workerIndex, string why)
        {
            int peerId = _transport.Connect(address, port);
            _workersByPeer[peerId] = new WorkerConn { PeerId = peerId, WorkerId = link.WorkerId, Index = (ushort)workerIndex, Outbound = true };
            _dialing.Add(link.WorkerId);
            link.Index = (ushort)workerIndex;
            link.DialStartedAt = InterestNow;
            link.NextDialAt = InterestNow + WorkerRedialSeconds;
            NebulaLog.Info($"dialing worker {link.WorkerId} at {address}:{port} ({why})");
        }

        /// <summary>A held link with no connection: abandon a dial that has hung, then dial again once the backoff has passed.</summary>
        private void Redial(WorkerLink link)
        {
            double now = InterestNow;
            if (_dialing.Contains(link.WorkerId))
            {
                if (double.IsNaN(link.DialStartedAt) || now - link.DialStartedAt < WorkerDialTimeoutSeconds) return;
                NebulaLog.Warn($"dial to worker {link.WorkerId} did not finish in {WorkerDialTimeoutSeconds:0} s; abandoning it");
                int stale = -1;
                foreach (var pair in _workersByPeer)
                    if (pair.Value.Outbound && !pair.Value.Ready && pair.Value.WorkerId == link.WorkerId) { stale = pair.Key; break; }
                if (stale >= 0) { _workersByPeer.Remove(stale); _transport.Disconnect(stale); }
                _dialing.Remove(link.WorkerId);
            }
            if (now < link.NextDialAt) return;
            var info = ControlPlane.FindWorker(link.WorkerId);
            if (info == null || info.Status == WorkerStatus.Dead) { link.NextDialAt = now + WorkerRedialSeconds; return; }
            Dial(link, info.Address, info.Port, info.WorkerIndex, "the link was lost");
        }

        private void DropLink(string workerId, string why)
        {
            if (!_links.TryGetValue(workerId, out var link)) return;
            // Belt and braces over the Owned reason: never let go of the worker that is authoritative for a
            // connected client's pawn. Its state is what that client's own prediction reconciles against.
            foreach (var rec in _entities.Values)
                if (rec.OwnerWorkerIndex == link.Index && IsLiveClientsPawn(rec)) { link.UnneededSince = double.PositiveInfinity; return; }
            _links.Remove(workerId);
            NebulaLog.Debugf($"dropping worker link {workerId}: {why}");
            if (_workersById.TryGetValue(workerId, out var conn))
            {
                // An empty Full snapshot tells the worker to stop sending before the link goes; a link that just
                // vanishes would leave the worker publishing into a socket for as long as its own timeout.
                link.Sub.Clear();
                FlushSubscription(link);
                _transport.Flush();
                _transport.Disconnect(conn.PeerId);
            }
            _dialing.Remove(workerId);
            DropWorkerRecords(link.Index);
        }

        private void FlushSubscription(WorkerLink link)
        {
            if (!_workersById.TryGetValue(link.WorkerId, out var conn) || !conn.Ready) return;
            if (!link.Linked)
            {
                link.Linked = true;
                link.Incarnation = conn.Incarnation;
                link.Sub.Reset();
            }
            else if (link.Incarnation != conn.Incarnation)
            {
                // The worker restarted behind the same id: it holds no set of ours, so the next message is Full.
                link.Incarnation = conn.Incarnation;
                link.Sub.Reset();
            }
            _subOutbox.Clear();
            if (!link.Sub.Build(_subOutbox, InterestNow)) return;
            for (int i = 0; i < _subOutbox.Count; i++)
            {
                _interestWriter.Reset();
                _subOutbox[i].Write(_interestWriter);
                Send(conn.PeerId, Delivery.ReliableOrdered, _interestWriter.ToSegment());
            }
        }

        /// <summary>
        /// A region nobody subscribes any more: the gateway drops its own records there, because the worker sends
        /// nothing on unsubscribe (it would be a per-gateway per-entity "known" set on the worker, which is
        /// exactly the memory interest management must not grow).
        /// <para>
        /// The placement read here is the <b>effective</b> one, so a carried passenger is evicted with its root
        /// carrier: an always-relevant crate riding in an ordinary ship is a region record in the ship's region,
        /// and leaving it out of this sweep because of its own prefab flag is how a gateway on the other side of
        /// the world ends up caching it for the rest of the session.
        /// </para>
        /// </summary>
        private void EvictUnsubscribedRecords()
        {
            _evictScratch.Clear();
            foreach (var rec in _entities.Values)
            {
                if (rec.Placement != InterestPlacement.Region) continue;
                if (rec.OwnerClientId != 0 && _clientsById.ContainsKey(rec.OwnerClientId)) continue;
                if (_subscribedRegions.Contains(rec.Region)) continue;
                // Followed by name (a policy's explicit entity, a pawn's carrier, what rides in that carrier): the
                // worker keeps publishing it wherever it is, so its region being unsubscribed says nothing about
                // whether we still want it.
                if (_explicitSet.Contains(rec.NetId)) continue;
                // A record a window still authorises survives its scope change: it was re-filed under its new region key in place, and the
                // regions of the window that holds it are subscribed at the client's next evaluation. Evicting it and fetching it again blinked
                // a crossing crate out for 0.3 s in two of six crossings of the HVR-683 spike (docs/portals.md D23, §18).
                if (rec.Observers.Count > 0 && HeldThroughWindow(rec)) continue;
                _evictScratch.Add(rec.NetId);
            }
            for (int i = 0; i < _evictScratch.Count; i++) ForgetEntity(_evictScratch[i]);
            _evictScratch.Clear();
        }

        /// <summary>Whether a client that holds this record holds it through a window (<c>docs/portals.md</c> D23).</summary>
        private bool HeldThroughWindow(EntityRecord rec)
        {
            ulong scope = InstanceOf(rec);
            for (int i = 0; i < rec.Observers.Count; i++)
            {
                var client = rec.Observers[i];
                if (client.Windows.Count > 0 && ObservableThroughWindow(client, rec, scope)) return true;
            }
            return false;
        }

        /// <summary>Forget one record entirely: out of the index, out of every set, despawned from every observer.</summary>
        private void ForgetEntity(ulong netId, bool toFar = false)
        {
            _held.Remove(netId);
            if (!_entities.TryGetValue(netId, out var rec)) return;
            _entities.Remove(netId);
            UnindexEntity(rec);
            DespawnFromObservers(rec, toFar);
        }

        /// <summary>
        /// Let go of every record a worker we are no longer linked to gave us. A connected client's own pawn is
        /// not dropped: unlike a worker dying (<see cref="OnWorkerLost"/>) the pawn is alive, we simply stopped
        /// listening, and dropping it here is how a player ends up connected to a world it has no body in. The
        /// link is not dropped in that case either — see <see cref="DropLink"/>.
        /// </summary>
        private void DropWorkerRecords(ushort workerIndex)
        {
            _evictScratch.Clear();
            foreach (var rec in _entities.Values)
                if (rec.OwnerWorkerIndex == workerIndex && !IsLiveClientsPawn(rec)) _evictScratch.Add(rec.NetId);
            for (int i = 0; i < _evictScratch.Count; i++) ForgetEntity(_evictScratch[i]);
            _evictScratch.Clear();
        }

        // ------------------------------------------------------------------------------------------- worker messages

        private void OnInterestResync(WorkerConn w, in InterestResyncMsg msg)
        {
            if (!_links.TryGetValue(w.WorkerId, out var link)) return;
            NebulaLog.Warn($"worker {w.WorkerId} could not apply our subscription (it holds seq {msg.HaveSeq}); sending a full snapshot");
            link.Sub.OnResync(msg.HaveSeq);
            FlushSubscription(link);
        }

        /// <summary>An entity left every region we subscribe on that worker: drop it, and despawn it from whoever had it.</summary>
        private void OnEntityForget(WorkerConn w, in EntityForgetMsg msg)
        {
            // Held updates only (its spawn is waiting for a row): the worker has let go of it for us.
            if (!_entities.TryGetValue(msg.NetId, out var rec)) { _held.Remove(msg.NetId); return; }
            if (rec.OwnerWorkerIndex != w.Index) return;
            if (msg.Epoch < rec.Epoch) return;
            // A client's own pawn is sticky on the worker (design D22) and must never be forgotten here: a
            // worker that sends one anyway has lost track of the session, and obeying it would take a player's
            // body out of its own set. Anything else it owns is forgotten as usual - keeping a record nobody
            // publishes any more would freeze it, and a frozen record is its own kind of wrong answer.
            if (IsLiveClientsPawn(rec)) return;
            // Alive, only out of our reach on its worker: its far marker, if it has one, takes over (D112).
            ForgetEntity(msg.NetId, toFar: true);
        }

        /// <summary>
        /// Whether this record is the pawn of a client still connected here. The gateway never lets go of one
        /// on its own initiative: it is the client's only focus and the thing its prediction reconciles
        /// against, and there is no way back from dropping it except starting the join over.
        /// </summary>
        private bool IsLiveClientsPawn(EntityRecord rec) =>
            rec.OwnerClientId != 0 && _clientsById.TryGetValue(rec.OwnerClientId, out var owner) &&
            owner.DisconnectAt == 0 && owner.PawnNetId == rec.NetId;

        /// <summary>
        /// An entity we follow (by id, or because we speak for its owner) moved to another worker: point the
        /// record at the new owner straight away and link it.
        /// <para>
        /// Following it at once matters for two reasons. Every owner-index check — the <see cref="InterestLinkReason.Owned"/>
        /// link reason, world state, <see cref="OnEntityForget"/>, <see cref="DropWorkerRecords"/> — is derived
        /// from the record, so a record still naming the previous owner both fails to hold the link that keeps
        /// the pawn and lets the previous owner's stale messages through. The new owner is marked unconfirmed
        /// until its own spawn arrives, because a redirect is a promise and not an announcement.
        /// </para>
        /// </summary>
        private void OnEntityRedirect(WorkerConn from, in EntityRedirectMsg msg)
        {
            if (_entities.TryGetValue(msg.NetId, out var rec) && rec.OwnerWorkerIndex == from.Index)
            {
                rec.OwnerWorkerIndex = msg.NewWorkerIndex;
                rec.OwnerUnconfirmed = true;
            }
            _subscriptionsDirty = true;
            string workerId = WorkerIdOfIndex(msg.NewWorkerIndex);
            if (!string.IsNullOrEmpty(workerId)) Reason(workerId, InterestLinkReason.Explicit);
        }

        /// <summary>
        /// The worker holding an index, whether or not this gateway has a link to it. Resolving through the
        /// control plane rather than through <c>_workersByIndex</c> is what lets the gateway <i>dial</i> the
        /// owner of an entity it must keep: the live-connection map only knows the workers it already talks to.
        /// </summary>
        private string WorkerIdOfIndex(ushort index)
        {
            if (_workersByIndex.TryGetValue(index, out var conn)) return conn.WorkerId;
            foreach (var w in ControlPlane.Workers)
                if (w.WorkerIndex == index && w.Status != WorkerStatus.Dead) return w.WorkerId;
            return null;
        }

        // ------------------------------------------------------------------------------------------- ownership

        /// <summary>
        /// The containers this client is told about: the ones overlapping the <c>NearCells</c>
        /// window of <b>every focus its last evaluation authorized</b> — its pawn, the focus hint the gateway
        /// accepted, and the point and box foci its policy added — plus its own instance and the dynamic
        /// containers of entities in its set. Everything else is another part of the world and would be the
        /// unbounded lease table v16 broadcast to everybody.
        /// <para>
        /// The pawn alone was enough for a shooter, where the camera <i>is</i> the pawn. A strategy camera is a
        /// focus somewhere else entirely, and a chunk it is looking at that happens to hold no entity is named
        /// by no spawn: the client was given no lease row for it and so could not build the terrain under its
        /// own camera. Every authorized focus now gets the same window, deduplicated where they overlap.
        /// </para>
        /// <para>
        /// A focus that was never authorized contributes nothing, because this reads the evaluated foci and not
        /// the raw hint: a refused hint is not among them, and a pawn-less client the server has not given
        /// <see cref="FocusMode.Free"/> has no foci at all. Only public containers and the client's own scope
        /// are collected, so no instance ever sees another's rows, and an id with no lease row is never sent.
        /// </para>
        /// <para>
        /// The rows entities in the set stand in are collected <i>first</i> and are never budgeted; the windows
        /// are, at <see cref="InterestSettings.MaxContainerRows"/> per client per evaluation. That order is what
        /// makes the budget safe: exhausting it can only ever withhold empty terrain, never the row a spawn
        /// names.
        /// </para>
        /// </summary>
        private void CollectNeededContainers(ClientConn client, List<ulong> entering)
        {
            _containerIdScratch.Clear();
            _containerIdSeen.Clear();
            float cell = Config.ResolveWorldCellSize();
            float reach = cell > 0 ? _interest.NearCells(cell) * cell : _interest.ExitRadius;
            int budget = _interest.MaxContainerRows(cell);
            bool truncated = false;

            // A spawn names its container; the client must already hold the lease row for it.
            foreach (ulong netId in client.Visible) AddOf(netId);
            if (entering != null) for (int i = 0; i < entering.Count; i++) AddOf(entering[i]);

            ulong pawnNetId = 0;
            // Which scope's rows this client may hold. A scoped grid (NEB-239) is a whole world of containers at
            // coordinates another scope also uses, so a window must be queried in the client's own scope. Both directions
            // fail closed: a public client is never told about a scope's chunks, and a scoped client is never told about
            // the public world's, except through the window of an open portal link (docs/portals.md D20), which is
            // queried in the scope on its other side.
            ulong scopeInstance = 0;
            if (client.PawnNetId != 0 && _entities.TryGetValue(client.PawnNetId, out var pawn))
            {
                var root = RootOf(pawn);
                pawnNetId = client.PawnNetId;
                var scope = ScopeContainer(pawn.Container);
                // An unresolvable carrier chain keeps the client in the scope it was last in, and a scope nobody
                // can describe does not look out at the public world (docs/scope-activation.md D16).
                scopeInstance = ScopeOfClient(client);
                // The pawn's own window first: whatever a camera is doing, the player's body must be able to
                // stand on the ground, and this is the one focus that exists before any evaluation has run. The
                // window is in the scope's own space, which a pawn on a planet with regions of its own is not.
                double px = root.AbsX, py = root.AbsY, pz = root.AbsZ;
                if (root.FrameKey != 0)
                {
                    var world = WorldPosition(root.Container, root.LastSpawn.LocalPosition);
                    px = world.X; py = world.Y; pz = world.Z;
                }
                AddWindow(px, py, pz, 0, 0, 0, reach);
                // And in the frame it stands in, when that frame has regions of its own (a planet that is a carrier):
                // the runtime containers fixed in it (its hosted ground, D22) are boxes in its coordinates, which no
                // query in the scope's space finds (NEB-394).
                if (root.FrameKey != 0) AddFrameWindow(root.FrameKey, root.AbsX, root.AbsY, root.AbsZ, 0, 0, 0, reach);
                if (scope != null) Add(scope.ContainerId);
            }
            var foci = client.Interest?.Foci;
            if (foci != null)
            {
                // Points before boxes: a point window is one near-window wide and is what a camera, a hint or an
                // owned unit is, while a box can legitimately be a district. If the budget runs out it runs out
                // on the expensive one, and the cheap ones are already in.
                for (int pass = 0; pass < 2; pass++)
                    for (int i = 0; i < foci.Count; i++)
                    {
                        var focus = foci[i];
                        if (focus.IsBox != (pass == 1)) continue;
                        // The pawn's focus is the window above; a policy naming it again must not pay twice.
                        // A focus in a frame's region space (D18, D23) is in that frame's coordinates: its window is there,
                        // and the pawn's own window above does not cover it, even when the pawn is its source (an approach focus).
                        if (focus.Space == 0 && !focus.IsBox && focus.SourceNetId != 0 && focus.SourceNetId == pawnNetId) continue;
                        // A window onto a planet's ground is a focus in the planet's frame (the first branch), and one onto another scope's space is
                        // queried in that scope: the window rows come after the client's own, so the budget withholds only ground it is not standing on (docs/portals.md D23).
                        if (focus.Space != 0) AddFrameWindow(focus.Space, focus.X, focus.Y, focus.Z, focus.HalfX, focus.HalfY, focus.HalfZ, (float)focus.Scaled(reach));
                        else if (focus.HasScope) AddWindowRows(focus.Scope, focus.X, focus.Y, focus.Z, focus.HalfX, focus.HalfY, focus.HalfZ, (float)focus.Scaled(reach));
                        else AddWindow(focus.X, focus.Y, focus.Z, focus.HalfX, focus.HalfY, focus.HalfZ, (float)focus.Scaled(reach));
                    }
            }
            // A destination a worker asked this client to prepare (D14): pinned for the life of the crossing, whatever
            // the window says, so the client can still resolve it when the commit names it.
            if (client.PreparedRows.Count > 0)
            {
                double now = InterestNow;
                _preparedScratch.Clear();
                foreach (var id in client.PreparedRows.Keys) _preparedScratch.Add(id);
                for (int i = 0; i < _preparedScratch.Count; i++)
                    if (IsPrepared(client, _preparedScratch[i], now)) Add(_preparedScratch[i]);
                _preparedScratch.Clear();
            }
            // The far rows of the links this client is a member of (docs/portals.md D10): it prepares the far window before the link opens.
            if (_memberLinks.Count > 0 && _memberLinks.TryGetValue(client.ClientId, out var memberLinks))
                foreach (ulong linkId in memberLinks)
                    if (_portalLinks.TryGetValue(linkId, out var memberLink))
                    {
                        Add(memberLink.Record.FarEntryId);
                        // Every container of the far window a member must hold before the link opens (docs/portals.md D16).
                        var rowIds = memberLink.Record.FarRowIds;
                        if (rowIds != null) for (int r = 0; r < rowIds.Count; r++) Add(rowIds[r]);
                    }
            if (truncated)
            {
                _containerBudgetHits++;
                WarnOnce(client, $"its foci cover more than {_interest.MaxContainerRows(cell)} container rows; the far ones are withheld. Use fewer or smaller foci, or a larger world cell size.");
            }

            // Every container overlapping one focus's window, up to what is left of the budget.
            void AddWindow(double x, double y, double z, double halfX, double halfY, double halfZ, float window)
            {
                if (budget <= 0) { truncated = true; return; }
                // A box focus is already clamped to InterestMaxRadius per axis by InterestQuery (design D61), so
                // this query can never walk an unbounded range of cells.
                var size = new Vector3((float)(2 * (halfX + window)), (float)(2 * (halfY + window)), (float)(2 * (halfZ + window)));
                var box = new Bounds(new Vector3((float)x, (float)y, (float)z), size);
                if (scopeInstance != 0)
                {
                    ContainerRegistry.Overlapping(InRegistryFrame(box, scopeInstance), _containerScratch, scopeInstance);
                    for (int i = 0; i < _containerScratch.Count; i++)
                    {
                        if (budget <= 0) { truncated = true; return; }
                        if (AddWindowRow(_containerScratch[i].ContainerId)) budget--;
                    }
                    return;
                }
                ContainerRegistry.Overlapping(InRegistryFrame(box, 0UL), _containerScratch);
                for (int i = 0; i < _containerScratch.Count; i++)
                {
                    if (budget <= 0) { truncated = true; return; }
                    if (AddWindowRow(_containerScratch[i].ContainerId)) budget--;
                }
            }
            // Every runtime container fixed in a carried frame (a row whose parent is the carrier with frame key
            // frameKey) whose box, in the carrier's coordinates, overlaps the window there. Read from the lease rows,
            // so a gateway with no copy of the carrier finds them too.
            void AddFrameWindow(ulong frameKey, double x, double y, double z, double halfX, double halfY, double halfZ, float window)
            {
                if (budget <= 0) { truncated = true; return; }
                var box = new Bounds(new Vector3((float)x, (float)y, (float)z),
                    new Vector3((float)(2 * (halfX + window)), (float)(2 * (halfY + window)), (float)(2 * (halfZ + window))));
                foreach (var kv in _ownershipById)
                {
                    var row = kv.Value;
                    if (!row.HasPlacement || row.Placement.IsRoot || !ContainerRegistry.IsDynamicId(row.Placement.ParentId)) continue;
                    if (RegionKeys.FrameKeyOf(ContainerRef.Dynamic(ContainerRegistry.CarrierNetIdOf(row.Placement.ParentId))) != frameKey) continue;
                    if (!box.Intersects(new Bounds(row.Placement.Center.ToVector3(), row.Placement.Size))) continue;
                    if (budget <= 0) { truncated = true; return; }
                    if (AddWindowRow(kv.Key)) budget--;
                }
            }
            // The rows of a portal's window, queried in the scope on its other side only, after the client's own windows and foci have used
            // what they need: the budget can only ever withhold ground the client is not standing on (docs/portals.md D23).
            void AddWindowRows(ulong windowScope, double x, double y, double z, double halfX, double halfY, double halfZ, float window)
            {
                if (budget <= 0) { truncated = true; return; }
                var box = InRegistryFrame(new Double3(x, y, z),
                    new Vector3((float)(2 * (halfX + window)), (float)(2 * (halfY + window)), (float)(2 * (halfZ + window))), windowScope);
                ContainerRegistry.Overlapping(box, _containerScratch, windowScope);
                for (int i = 0; i < _containerScratch.Count; i++)
                {
                    if (budget <= 0) { truncated = true; return; }
                    if (AddWindowRow(_containerScratch[i].ContainerId)) budget--;
                }
            }
            void AddOf(ulong netId)
            {
                if (!_entities.TryGetValue(netId, out var rec)) return;
                // Every container up the chain, however deep: the rows a client needs to build what it is being
                // sent are the whole chain's or they are not enough (design D71). Bounded by the records held,
                // which a chain can only exceed by revisiting one.
                for (int hops = 0; hops <= _entities.Count; hops++)
                {
                    // The container tree as it is, whatever interest buckets by (D18): a runtime box, its parents up to
                    // a root or a carrier's box, then that carrier's own row and on outwards from the carrier.
                    var at = rec.Container;
                    ulong carrierNetId = at.IsDynamic ? at.NetId : 0;
                    if (at.IsRuntime)
                    {
                        string id = ContainerRegistry.RuntimeContainerId(at.RuntimeId);
                        for (int up = 0; up <= _ownershipById.Count && _ownershipById.TryGetValue(id, out var row); up++)
                        {
                            Add(id);
                            if (!row.HasPlacement || row.Placement.IsRoot) break;
                            if (ContainerRegistry.IsDynamicId(row.Placement.ParentId)) { carrierNetId = ContainerRegistry.CarrierNetIdOf(row.Placement.ParentId); break; }
                            id = row.Placement.ParentId;
                        }
                    }
                    if (carrierNetId != 0)
                    {
                        foreach (var kv in _ownershipById)
                            if (ContainerRegistry.CarrierNetIdOf(kv.Key) == carrierNetId) Add(kv.Key);
                        if (!_entities.TryGetValue(carrierNetId, out var carrier)) return;
                        rec = carrier;
                        continue;
                    }
                    if (!at.IsRuntime)
                    {
                        var c = ContainerRegistry.Resolve(at);
                        if (c != null) Add(c.ContainerId);
                    }
                    return;
                }
            }
            // A window's row, unless it is a chunk of a grid this client's pawn needs none of now (ClientChunkInterestMsg).
            bool AddWindowRow(string id) => !OptedOutRow(client, id) && Add(id);
            bool Add(string id)
            {
                if (string.IsNullOrEmpty(id) || !_ownershipById.ContainsKey(id) || !_containerIdSeen.Add(id)) return false;
                _containerIdScratch.Add(id);
                return true;
            }
        }

        /// <summary>
        /// Bring a client's container rows in line with its foci even though nothing entered or left its set
        /// Without this refresh, a strategy camera panning over empty terrain would never be told about the
        /// chunks it is looking at: <see cref="ApplyInterestChanges"/> is the only other place rows are sent,
        /// and it does nothing when no entity changed. Runs once per evaluation, on the evaluation's own foci,
        /// and sends nothing at all when the window has not moved.
        /// </summary>
        private void SyncOwnershipWindow(ClientConn client)
        {
            if (!client.Welcomed) return;
            CollectNeededContainers(client, null);
            // The same order §8 requires everywhere else: upserts, then the removes they may have replaced.
            FlushOwnershipUpserts(client);
            FlushOwnershipRemoves(client);
        }

        /// <summary>Upserts go out before the spawns that name them, on the same reliable batch.</summary>
        private void SendOwnershipUpserts(ClientConn client, List<ulong> entering)
        {
            CollectNeededContainers(client, entering);
            FlushOwnershipUpserts(client);
        }

        /// <summary>The rows in <see cref="_containerIdScratch"/> this client has not been sent yet.</summary>
        private void FlushOwnershipUpserts(ClientConn client)
        {
            _upsertScratch.Clear();
            for (int i = 0; i < _containerIdScratch.Count; i++)
            {
                string id = _containerIdScratch[i];
                if (!client.KnownContainers.Add(id)) continue;
                if (_ownershipById.TryGetValue(id, out var entry)) _upsertScratch.Add(entry);
            }
            if (_upsertScratch.Count == 0) return;
            _interestWriter.Reset();
            ContainerOwnershipMsg.Write(_interestWriter, _upsertScratch, false, null);
            AppendReliable(client, _interestWriter.ToSegment());
        }

        /// <summary>
        /// An entity that is already in a client's set has moved into a different container: make sure that
        /// client holds the container's lease row before the state entry naming it arrives.
        /// <para>
        /// <see cref="SendOwnershipUpserts"/> only runs for entities <i>entering</i> a set, which is enough in a
        /// baked world where an entity spends its life in one cell. In a chunked world a walking pawn changes
        /// container every few seconds without ever leaving anyone's set, and the observers were never told
        /// about the new chunk: they kept the replica, could not resolve its frame, and so froze it at its last
        /// known pose for ever. That shows up in <c>InterestProbe</c> as a permanent <c>orphans=1</c> and a
        /// <c>beyond</c> distance growing at exactly the observer's own walking speed.
        /// </para>
        /// </summary>
        private void SendOwnershipForContainerChange(EntityRecord rec)
        {
            if (rec.Observers.Count == 0) return;
            var container = ContainerRegistry.Resolve(rec.Container);
            string id = container != null ? container.ContainerId : null;
            if (string.IsNullOrEmpty(id) || !_ownershipById.TryGetValue(id, out var entry)) return;
            for (int i = rec.Observers.Count - 1; i >= 0; i--)
            {
                var client = rec.Observers[i];
                if (!client.Welcomed || !client.KnownContainers.Add(id)) continue;
                _upsertScratch.Clear();
                _upsertScratch.Add(entry);
                _interestWriter.Reset();
                ContainerOwnershipMsg.Write(_interestWriter, _upsertScratch, false, null);
                AppendReliable(client, _interestWriter.ToSegment());
            }
        }

        /// <summary>And removes only afterwards, once the entities that lived in them have been despawned.</summary>
        private void SendOwnershipRemoves(ClientConn client)
        {
            CollectNeededContainers(client, null);
            FlushOwnershipRemoves(client);
        }

        /// <summary>
        /// The rows this client holds that <see cref="_containerIdScratch"/> no longer asks for. A row whose lease is
        /// gone goes at once — the container is retired and whatever stood in it has been despawned. A row that only
        /// left the window lingers for <see cref="ContainerRowLingerSeconds"/> first: a replica that has just moved
        /// out of it (a fast ship, or a whole crew whose scope just changed) is still gliding out of that box
        /// through its interpolation buffer, and a client despawns whatever stands in a row it is told to drop
        /// (docs/scope-activation.md D17).
        /// </summary>
        private void FlushOwnershipRemoves(ClientConn client)
        {
            _removeScratch.Clear();
            double now = InterestNow;
            foreach (string id in client.KnownContainers)
            {
                if (_containerIdSeen.Contains(id)) { client.RowsLeaving.Remove(id); continue; }
                if (_ownershipById.ContainsKey(id))
                {
                    if (!client.RowsLeaving.TryGetValue(id, out double since)) { client.RowsLeaving[id] = now; continue; }
                    if (now - since < ContainerRowLingerSeconds) continue;
                }
                _removeScratch.Add(id);
            }
            if (_removeScratch.Count == 0) return;
            for (int i = 0; i < _removeScratch.Count; i++) client.RowsLeaving.Remove(_removeScratch[i]);
            for (int i = 0; i < _removeScratch.Count; i++) client.KnownContainers.Remove(_removeScratch[i]);
            _interestWriter.Reset();
            ContainerOwnershipMsg.Write(_interestWriter, Array.Empty<ContainerOwnershipEntry>(), false, _removeScratch);
            AppendReliable(client, _interestWriter.ToSegment());
        }

        /// <summary>A client that just joined gets a Full snapshot of the containers it needs, and nothing else.</summary>
        private void SendOwnershipFull(ClientConn client)
        {
            // A client that joins inside a window, or reconnects there, is sent what it looks at from the link records alone.
            RefreshWindows(client, true);
            CollectNeededContainers(client, null);
            client.KnownContainers.Clear();
            client.RowsLeaving.Clear();
            _upsertScratch.Clear();
            for (int i = 0; i < _containerIdScratch.Count; i++)
            {
                client.KnownContainers.Add(_containerIdScratch[i]);
                if (_ownershipById.TryGetValue(_containerIdScratch[i], out var entry)) _upsertScratch.Add(entry);
            }
            _interestWriter.Reset();
            ContainerOwnershipMsg.Write(_interestWriter, _upsertScratch, true, null);
            AppendReliable(client, _interestWriter.ToSegment());
            // A new connection knows no portals: they follow the rows it was just sent.
            client.KnownPortals.Clear();
            client.KnownPortalLinks.Clear();
            SyncPortals(client);
        }

        /// <summary>A lease changed: re-send the rows the clients that hold them already have.</summary>
        private void RefreshOwnership()
        {
            foreach (var client in _clientsById.Values)
            {
                if (!client.Welcomed) continue;
                _upsertScratch.Clear();
                foreach (string id in client.KnownContainers)
                    if (_ownershipById.TryGetValue(id, out var entry)) _upsertScratch.Add(entry);
                if (_upsertScratch.Count == 0) continue;
                _interestWriter.Reset();
                ContainerOwnershipMsg.Write(_interestWriter, _upsertScratch, false, null);
                AppendReliable(client, _interestWriter.ToSegment());
            }
        }

        // ------------------------------------------------------------------------------------------- stats

        /// <summary>The interest half of <see cref="GatewayStats"/>; the counters then start over.</summary>
        private void FillInterestStats(ref GatewayStats stats, double interval)
        {
            long sum = 0;
            uint max = 0, clients = 0;
            foreach (var c in _clientsById.Values)
            {
                if (!c.Welcomed) continue;
                clients++;
                sum += c.Visible.Count;
                if (c.Visible.Count > max) max = (uint)c.Visible.Count;
            }
            stats.InterestSetAvg = clients > 0 ? (float)sum / clients : 0f;
            stats.InterestSetMax = max;
            stats.CachedEntities = (uint)_entities.Count;
            stats.SubscribedRegions = (uint)_subscribedRegions.Count;
            stats.WorkerLinks = (uint)_links.Count;
            stats.WorkerLinkReasons = DescribeLinkReasons();
            stats.SpawnsPerSecond = (float)(_spawnsSent / interval);
            stats.DespawnsPerSecond = (float)(_despawnsSent / interval);
            stats.InterestEvalMsAvg = _evalCount > 0 ? (float)(_evalMsSum / _evalCount) : 0f;
            stats.InterestEvalMsMax = (float)_evalMsMax;
            // Clients x EvalHz when the rotation is keeping up. Well below it means evaluations are being
            // starved; well above it means something is marking clients dirty far more often than it should.
            stats.InterestEvalsPerSecond = interval > 0 ? (float)(_evalCount / interval) : 0f;
            stats.BytesPerClientAvg = clients > 0 ? (float)(_clientBytesOut / interval / clients) : 0f;
            stats.BytesPerClientMax = clients > 0 ? (float)(_maxClientBytesOut / interval) : 0f;
            _spawnsSent = _despawnsSent = 0;
            _evalMsSum = _evalMsMax = 0;
            _evalCount = 0;
        }

        private string DescribeLinkReasons()
        {
            int region = 0, foci = 0, global = 0, explicitId = 0, spawn = 0, owned = 0;
            foreach (var link in _links.Values)
            {
                if ((link.Reasons & InterestLinkReason.Region) != 0) region++;
                if ((link.Reasons & InterestLinkReason.Foci) != 0) foci++;
                if ((link.Reasons & InterestLinkReason.Global) != 0) global++;
                if ((link.Reasons & InterestLinkReason.Explicit) != 0) explicitId++;
                if ((link.Reasons & InterestLinkReason.Spawn) != 0) spawn++;
                if ((link.Reasons & InterestLinkReason.Owned) != 0) owned++;
            }
            return $"region={region},foci={foci},global={global},explicit={explicitId},spawn={spawn},owned={owned}";
        }
    }
}
