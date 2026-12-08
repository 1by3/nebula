using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace Nebula
{
    /// <summary>
    /// Runs authoritative game simulation for the containers assigned to this worker. It creates ghost copies near
    /// boundaries, transfers entities when they cross into another worker's container, and sends entity state to the
    /// gateway. One worker can control any number of containers. A transfer between two containers on the same worker
    /// does not use the network.
    /// </summary>
    public sealed partial class NebulaWorker : MonoBehaviour, IRpcSink, IWorkerMessaging
    {
        private sealed class Peer
        {
            public int PeerId;
            public PeerRole Role;
            public string Id = "";
            public uint Index;
            public uint Incarnation;
            /// <summary>Gateways: id + incarnation (<see cref="PlayerSessions.GatewayKey"/>), what sessions are keyed on.</summary>
            public string Key = "";
            public bool HelloReceived;
            public bool Outbound;
            /// <summary>Gateways: this link's bit in the <see cref="RegionPublisher"/> mask, or -1 when no bit was free.</summary>
            public int GatewayBit = -1;
            /// <summary>Gateways: the region set this link subscribes here. Null until the link is registered.</summary>
            public RegionSubscriptionReceiver Subscription;
            /// <summary>Gateways: state entries and bytes sent to this link since it came up, for interest statistics.</summary>
            public long EntriesSent;
            public long BytesSent;
        }

        /// <summary>
        /// Byte budget for one Sequenced world/ghost-state packet. Sequenced delivery cannot fragment, and a peer's
        /// MTU starts at LiteNetLib's floor (508 bytes) until discovery finishes, so batches are cut by size rather
        /// than by entry count. Entry size depends on the transform's selected axes and precision.
        /// </summary>
        public const int StateBatchBytes = WorldStateMsg.BatchBytes;

        public NebulaConfig Config { get; private set; }
        public IControlPlane ControlPlane { get; private set; }
        /// <summary>
        /// Long-term storage for the entities that opted into it (<see cref="PersistentEntity"/>): checkpoints of
        /// what this worker owns, and restores of what the containers it leases held. Null when persistence is off
        /// (<c>-nebula-persistence-mode off</c>, or no store handed to <see cref="Initialize"/>).
        /// </summary>
        public NebulaPersistence Persistence { get; private set; }

        /// <summary>
        /// This worker's half of the scope lifecycle: the idle clock of the scope parts it owns, the retire
        /// sequence for a scope the orchestrator is retiring, and the restore acknowledgement a restored scope
        /// waits on. See <c>docs/scope-lifecycle.md</c>.
        /// </summary>
        public WorkerScopeLifecycle ScopeLifecycleAgent => _scopeLifecycle ??= new WorkerScopeLifecycle(this);
        public string WorkerId { get; private set; }
        /// <summary>This start of the process (<see cref="HelloMsg.Incarnation"/>), so peers can tell a restart from a reconnect.</summary>
        public uint Incarnation { get; private set; }
        /// <summary>Player sessions this worker knows about and which gateway currently speaks for each.</summary>
        public PlayerSessions Sessions => _sessions;
        public ushort WorkerIndex { get; private set; }
        public ushort Port { get; private set; }
        public bool IsListening { get; private set; }
        /// <summary>
        /// The worker could not start, most often because another process holds its port. A failed worker does
        /// nothing: it never registers and never simulates. <see cref="FailureReason"/> says why.
        /// </summary>
        public bool Failed => FailureReason != null;
        /// <summary>Why the worker could not start, or null while it is fine.</summary>
        public string FailureReason { get; private set; }
        public uint CurrentTick { get; private set; }

        // stats
        public ulong TickCount { get; private set; }
        public float TickMs { get; private set; }
        public int HandoversOut { get; private set; }
        public int HandoversIn { get; private set; }
        public int LocalHandovers { get; private set; }
        /// <summary>Entities this worker moved across a physics frame's boundary as the frame's pose owner (<c>docs/container-tree.md</c> D15).</summary>
        public int FrameCrossings { get; private set; }
        /// <summary>Entities this worker handed to a frame's pose owner so it could cross them (D15).</summary>
        public int CrossingHandoffs { get; private set; }
        /// <summary>How long an entity handed over for a crossing stays with the pose owner before it may be handed back, in ticks: half a second.</summary>
        public static int CrossingHoldTicks => NetworkTime.SecondsToTicks(0.5);
        /// <summary>Entities received for a crossing, by net id: the tick until which they are not handed back.</summary>
        private readonly Dictionary<ulong, uint> _crossingHold = new Dictionary<ulong, uint>();
        /// <summary>The entity the transfer being written is a crossing for (D15); its contents travel as ordinary followers.</summary>
        private NetworkIdentity _crossingEntity;
        /// <summary>
        /// AuthorityRpc sends this process discarded because the caller held neither an authoritative nor a ghost
        /// copy of the target (see <see cref="NebulaDiagnostics.RejectedAuthorityRpcSends"/>). Reported as
        /// <c>rpcRejected</c> on the profile log line.
        /// </summary>
        public int RejectedAuthorityRpcSends => NebulaDiagnostics.RejectedAuthorityRpcSends;
        public int GhostsSent { get; private set; }
        public int GhostsHeld { get; private set; }
        /// <summary>
        /// Entities this worker has authority over that are asleep (<see cref="NetworkIdentity.IsDormant"/>), as of the
        /// start of the last tick. They are part of the authoritative count and cost almost nothing a tick.
        /// </summary>
        public int DormantCount { get; private set; }
        public int AuthoritativeCount => _authoritative.Count;
        public int EntityCount => _entities.Count;
        /// <summary>AuthorityRpc calls from other workers this worker has applied since it started (see the cross-worker call contract).</summary>
        public long AuthorityCallsApplied => _callRouter?.Applied ?? 0;
        /// <summary>AuthorityRpc calls this worker has forwarded to the entity's new owner since it started.</summary>
        public long AuthorityCallsForwarded => _callRouter?.Forwarded ?? 0;
        /// <summary>AuthorityRpc calls this worker has rejected (stale epoch, unknown entity, hop limit, duplicate, unreachable) since it started.</summary>
        public long AuthorityCallsRejected => _callRouter?.Rejected ?? 0;
        /// <summary>AuthorityRpc calls this worker sent with a reply requested and is still waiting on.</summary>
        public int AuthorityCallsPending => _callTracker?.PendingCount ?? 0;
        /// <summary>Authoritative entities owned by human clients / by bot clients / by nobody (server-driven), as of the last heartbeat.</summary>
        public int PlayerCount { get; private set; }
        public int BotCount { get; private set; }
        public int ServerDrivenCount { get; private set; }

        private ITransport _transport;
        private readonly Dictionary<int, Peer> _peers = new Dictionary<int, Peer>();
        private readonly Dictionary<string, Peer> _workerPeersById = new Dictionary<string, Peer>();
        private readonly Dictionary<uint, Peer> _workerPeersByIndex = new Dictionary<uint, Peer>();
        private readonly List<Peer> _gateways = new List<Peer>();
        /// <summary>Which gateway speaks for each player session, and since which generation (see <see cref="PlayerSessions"/>).</summary>
        private readonly PlayerSessions _sessions = new PlayerSessions();
        private readonly List<ulong> _expiredSessions = new List<ulong>();
        private byte[] _peerKey;
        private readonly HashSet<string> _dialing = new HashSet<string>();

        private readonly Dictionary<ulong, NetworkIdentity> _entities = new Dictionary<ulong, NetworkIdentity>();
        private readonly List<NetworkIdentity> _authoritative = new List<NetworkIdentity>();
        private readonly Dictionary<ulong, object> _pendingPlayerSpawns = new Dictionary<ulong, object>();
        private readonly Dictionary<ulong, NetworkIdentity> _players = new Dictionary<ulong, NetworkIdentity>();
        /// <summary>Clients the gateway told us are bots, so Spawn() can tag their pawns without a game-code API change.</summary>
        private readonly HashSet<ulong> _botClients = new HashSet<ulong>();
        /// <summary>Client id -> the player's identity across sessions, as the gateway told us in SpawnPlayer.</summary>
        private readonly Dictionary<ulong, string> _playerIdentities = new Dictionary<ulong, string>();
        /// <summary>
        /// Client id -> the player's forwarded token claims (<see cref="PlayerClaims"/>) and the session generation they
        /// came with: from SpawnPlayer, or from a handover of the player's pawn. A newer generation replaces them.
        /// </summary>
        private readonly Dictionary<ulong, (ulong Generation, IReadOnlyDictionary<string, string> Claims)> _playerClaims = new Dictionary<ulong, (ulong, IReadOnlyDictionary<string, string>)>();
        /// <summary>netId -> (workerId -> time last seen inside that worker's band)</summary>
        private readonly Dictionary<ulong, Dictionary<string, float>> _ghostTargets = new Dictionary<ulong, Dictionary<string, float>>();
        private readonly Dictionary<ulong, HashSet<string>> _inheritedGhosts = new Dictionary<ulong, HashSet<string>>();
        /// <summary>Entities we handed off recently: netId -> new owner. Inputs that still arrive here are forwarded.</summary>
        private readonly Dictionary<ulong, string> _handedOff = new Dictionary<ulong, string>();
        /// <summary>
        /// The cross-worker call contract (docs/cross-worker-calls.md): the rules that apply, forward or reject an
        /// incoming AuthorityRpc and the ledger of call ids applied here, and the calls this worker sent with a
        /// reply requested. Created in <see cref="Initialize"/>, once the worker index and incarnation are known.
        /// </summary>
        private AuthorityCallRouter _callRouter;
        private AuthorityCallTracker _callTracker;
        private readonly List<NetworkIdentity> _scratchEntities = new List<NetworkIdentity>();
        private readonly List<string> _scratchStrings = new List<string>();

        // Scene entities (see SceneEntities): spawns and handovers that arrived for a scene object whose cell is not
        // loaded here yet wait by scene id, and are applied when the object registers. Containers this worker leases
        // are dated so a freshly leased one gets its grace period before its unspawned scene entities are spawned.
        private struct PendingTransfer { public Peer From; public AuthorityTransferMsg Msg; }
        private readonly Dictionary<uint, EntitySpawnMsg> _pendingSceneGhosts = new Dictionary<uint, EntitySpawnMsg>();
        private readonly Dictionary<uint, PendingTransfer> _pendingSceneTransfers = new Dictionary<uint, PendingTransfer>();
        private readonly Dictionary<Container, float> _ownedSince = new Dictionary<Container, float>();
        private const float ScenePassSeconds = 0.25f;
        private float _nextScenePass;

        // Dynamic and runtime containers: a ghost or a handover for an entity inside a carrier that has not arrived
        // here yet, or in a runtime container whose lease has not, waits by the container reference and is applied
        // when that container registers. Reliable ordering normally delivers the carrier first; this covers a
        // carrier that was never ghosted here, and a runtime container the control plane is still delivering.
        private readonly Dictionary<ContainerRef, List<EntitySpawnMsg>> _pendingGhostsByCarrier = new Dictionary<ContainerRef, List<EntitySpawnMsg>>();
        private readonly Dictionary<ContainerRef, List<PendingTransfer>> _pendingTransfersByCarrier = new Dictionary<ContainerRef, List<PendingTransfer>>();
        /// <summary>The tick each container a handover waits for (<see cref="_pendingTransfersByCarrier"/>) was first waited on.</summary>
        private readonly Dictionary<ContainerRef, uint> _waitingSince = new Dictionary<ContainerRef, uint>();
        /// <summary>The waits <see cref="ReportUnresolvedContainers"/> has already warned about.</summary>
        private readonly HashSet<ContainerRef> _waitReported = new HashSet<ContainerRef>();
        /// <summary>Runtime containers this worker leases but cannot register (their parent is not here), and since which tick.</summary>
        private readonly Dictionary<ulong, uint> _heldLeaseSince = new Dictionary<ulong, uint>();
        private readonly HashSet<ulong> _heldLeaseReported = new HashSet<ulong>();
        private readonly List<ContainerRef> _waitScratch = new List<ContainerRef>();
        /// <summary>
        /// How long a handover may wait for its container, or a leased container for its parent, before it is reported:
        /// long enough for a carrier's copy to arrive over a slow link, short enough to be read beside the cause.
        /// </summary>
        internal const float ContainerWaitWarnSeconds = 5f;
        /// <summary>
        /// Carried boxes that host containers other workers lease (a planet's hosted ground, <c>docs/container-tree.md</c>
        /// D22), by the box's id, with those workers; rebuilt from the lease rows whenever the leases change.
        /// </summary>
        private readonly Dictionary<string, List<string>> _hostedLeaseOwners = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        private readonly Dictionary<string, LeaseInfo> _leaseScratch = new Dictionary<string, LeaseInfo>(StringComparer.Ordinal);
        private bool _hostedLeaseOwnersRead;
        private uint _hostedLeaseOwnersTick;
        private static uint HostedLeaseRereadTicks => (uint)Math.Max(1, NetworkTime.TickRate / 4);
        private readonly List<Container> _neighborScratch = new List<Container>();
        /// <summary>
        /// Snapshots of one container's contents for the recursive whole-subtree walks (a handoff, an
        /// evacuation). One shared scratch list cannot serve those: the recursion would refill the list the
        /// caller is still walking. Pooled, so a nested ship costs one list per level once and nothing after.
        /// </summary>
        private readonly Stack<List<NetworkIdentity>> _contentsPool = new Stack<List<NetworkIdentity>>();
        private readonly HashSet<string> _seenLeases = new HashSet<string>();
        private readonly List<ulong> _scratchIds = new List<ulong>();
        /// <summary>Runtime containers asked for before this worker was registered (a game mode's OnWorkerStarted); sent once it is.</summary>
        private readonly Dictionary<ulong, (ContainerPlacement Placement, ContainerHint Hint, bool WriteHint, InstanceContainerInfo Instance)> _pendingRuntimeRequests = new Dictionary<ulong, (ContainerPlacement, ContainerHint, bool, InstanceContainerInfo)>();

        /// <summary>netId -> the entities ghosted to each worker this tick, rebuilt in <see cref="UpdateGhostBand"/>; lists are pooled.</summary>
        private readonly Dictionary<string, List<NetworkIdentity>> _ghostByWorker = new Dictionary<string, List<NetworkIdentity>>();
        private readonly Stack<List<NetworkIdentity>> _ghostListPool = new Stack<List<NetworkIdentity>>();
        /// <summary>Workers to re-ghost to, reused by <see cref="ResumeInheritedGhosts"/> so a handover allocates no list.</summary>
        private readonly List<ulong> _resumeCompleted = new List<ulong>();
        /// <summary>An extent's corners in its container's space, and the containers it may reach (docs/entity-extents.md D4); reused every tick.</summary>
        private readonly Vector3[] _extentCorners = new Vector3[8];
        private readonly List<Container> _extentCandidates = new List<Container>();

        private readonly NetworkWriter _writer = new NetworkWriter(4096);
        /// <summary>The ghost band's sequenced batch, separate from <see cref="_writer"/> so a reliable message mid-batch needs no copy.</summary>
        private readonly NetworkWriter _ghostBatch = new NetworkWriter(1024);
        private readonly NetworkWriter _scratch = new NetworkWriter(1024);
        private readonly NetworkReader _reader = new NetworkReader();
        private readonly Stopwatch _tickWatch = new Stopwatch();

        // Tick profile: where the tick goes, logged every ProfileIntervalSeconds (see NebulaProfiler).
        private const float ProfileIntervalSeconds = 5f;
        private static readonly ProfileSection ProfPoll = NebulaProfiler.Section("poll");
        private static readonly ProfileSection ProfGhosts = NebulaProfiler.Section("ghosts");
        private static readonly ProfileSection ProfSyncTransforms = NebulaProfiler.Section("physics.sync");
        private static readonly ProfileSection ProfSimulate = NebulaProfiler.Section("simulate");
        /// <summary>NEB-501: the simulation batches flushed at the end of each depth (nested in 'simulate', like sim.*).</summary>
        private static readonly ProfileSection ProfBatches = NebulaProfiler.Section("sim.batches");
        /// <summary>The handlers of <see cref="Ticked"/> (nested in 'simulate', like sim.*): what a game's once-per-tick work costs.</summary>
        private static readonly ProfileSection ProfTicked = NebulaProfiler.Section("sim.ticked");
        private static readonly ProfileSection ProfRecordPose = NebulaProfiler.Section("poses");
        private static readonly ProfileSection ProfContainers = NebulaProfiler.Section("containers");
        // What the containers pass spends, per entity gathered in locals and added once per pass; they add up to "containers".
        private static readonly ProfileSection ProfCCopy = NebulaProfiler.Section("c.copy");
        private static readonly ProfileSection ProfCResolve = NebulaProfiler.Section("c.resolve");
        private static readonly ProfileSection ProfCBoundary = NebulaProfiler.Section("c.boundary");
        private static readonly ProfileSection ProfCLease = NebulaProfiler.Section("c.lease");
        private static readonly ProfileSection ProfCHandover = NebulaProfiler.Section("c.handover");
        private static readonly ProfileSection ProfCLoop = NebulaProfiler.Section("c.loop");
        private long _passVisited, _passDue, _passPinned, _passRemembered;
        private static readonly ProfileSection ProfBand = NebulaProfiler.Section("band");
        private static readonly ProfileSection ProfPublish = NebulaProfiler.Section("publish");
        private static readonly ProfileSection ProfGap = NebulaProfiler.Section("gap");
        // The passes between the sections above, so the sections add up to the tick; 'untimed' is what is still left.
        private static readonly ProfileSection ProfBegin = NebulaProfiler.Section("begin");
        // The parts of 'begin' (nested, like c.*): the entities' BeginTick, the container caches (and instance preparations), the portals, the frames' content.
        private static readonly ProfileSection ProfBEntities = NebulaProfiler.Section("b.entities");
        private static readonly ProfileSection ProfBCaches = NebulaProfiler.Section("b.caches");
        private static readonly ProfileSection ProfBPortals = NebulaProfiler.Section("b.portals");
        private static readonly ProfileSection ProfBContent = NebulaProfiler.Section("b.content");
        private static readonly ProfileSection ProfFrameSim = NebulaProfiler.Section("frames.sim");
        // The parts of 'frames.sim' (nested): portal proxies, the instance scenes' step, the physics frames' step, the frames' state sampling and origin shift.
        private static readonly ProfileSection ProfFPortals = NebulaProfiler.Section("f.portals");
        private static readonly ProfileSection ProfFInstances = NebulaProfiler.Section("f.instances");
        private static readonly ProfileSection ProfFFrames = NebulaProfiler.Section("f.frames");
        private static readonly ProfileSection ProfFStates = NebulaProfiler.Section("f.states");
        private static readonly ProfileSection ProfReplicate = NebulaProfiler.Section("replicate");
        private static readonly ProfileSection ProfUntimed = NebulaProfiler.Section("untimed");
        private long _lastTickEnd;
        private float _nextProfileReport;
        private int _profileTicks;
        private int _profileFrames;
        private float _profileMaxMs;
        private double _profileTotalMs;
        private int _profileDuplicateTicks;
        private int _profileSkippedTicks;
        private uint _lastSimulatedTick;
        private int _lastGcCount;
        /// <summary>The last profile window's frame figures and section values, sent on every heartbeat until the next window replaces them.</summary>
        private FrameReport _lastFrame;
        private string _lastFrameSplit = "";
        private string _lastProfileSections = "";

        private ulong _nextSequence;
        /// <summary>
        /// The control-plane row for this worker, and the rule that puts it back when the control plane comes
        /// back without it (<see cref="WorkerRegistration"/>, docs/control-plane-availability.md D1).
        /// </summary>
        private readonly WorkerRegistration _registration = new WorkerRegistration();
        private bool _registered => _registration.IsRegistered;
        /// <summary>What <see cref="IsFenced"/> said on the last frame, so the change is logged once.</summary>
        private bool _wasFenced;
        /// <summary>Set while this worker drops what it lost to a death verdict: those despawns write nothing to the store.</summary>
        private bool _abandoning;
        /// <summary>Which peers the orchestrator has declared dead (docs/persistence-durability.md D11).</summary>
        private readonly WorkerRoster _roster = new WorkerRoster();
        private readonly List<string> _declaredDead = new List<string>();
        private float _nextHeartbeat;
        private float _nextUnownedWarning;
        private NebulaGameMode _gameMode;
        private WorkerTelemetry _telemetry;
        private WorkerScopeLifecycle _scopeLifecycle;
        /// <summary>What this worker reports to the dashboard's World map; null when telemetry is off (see <see cref="WorkerTelemetry.Create"/>).</summary>
        public WorkerTelemetry Telemetry => _telemetry;
        private readonly ContainerCostMeter _costMeter = new ContainerCostMeter();
        /// <summary>
        /// What each container this worker leases costs it, measured per tick (see <see cref="ContainerCostMeter"/>).
        /// Always on: it is two stopwatch reads and a field add per authoritative entity per tick, and the rows it
        /// produces are what the scaler and the dashboard explain a hot container with (docs/cost-telemetry.md).
        /// </summary>
        public ContainerCostMeter CostMeter => _costMeter;
        public IEnumerable<NetworkIdentity> Entities => _entities.Values;
        /// <summary>The entities as the dictionary's own collection, which enumerates without allocating (a query walks them).</summary>
        internal Dictionary<ulong, NetworkIdentity>.ValueCollection EntityValues => _entities.Values;
        public IReadOnlyList<NetworkIdentity> Authoritative => _authoritative;

        public event Action<NetworkIdentity> EntitySpawned;
        public event Action<NetworkIdentity> EntityDespawned;
        public event Action<NetworkIdentity, string> AuthorityHandedOff;
        public event Action<NetworkIdentity, string> AuthorityReceived;

        /// <summary>
        /// Raised once per simulation tick on a worker, with the tick number and the tick's length in seconds
        /// (<see cref="NetworkTime.TickInterval"/>). Use it for work that belongs to the worker as a whole instead of
        /// to one entity: a scheduler that shares a time budget between many entities, a spatial index, a queue to drain.
        /// <para>
        /// Order within a tick: every authoritative entity that is due has had its <see cref="NetworkBehaviour.NetworkTick"/>
        /// and the simulation batches have been flushed; the physics scenes have not stepped yet, and nothing of this tick
        /// has been recorded, handed over or sent. What a handler moves or writes is therefore part of this tick, exactly as
        /// if a <c>NetworkTick</c> had done it. Handlers run in the order they subscribed.
        /// </para>
        /// <para>
        /// It is raised exactly once for every tick the worker simulates, including each tick of a catch-up after a slow
        /// frame, and not for tick numbers the worker skips when it has fallen too far behind (<see cref="MaxLagTicks"/>).
        /// It is raised on the main thread, on workers only: never on a client, a gateway or an orchestrator.
        /// </para>
        /// <para>
        /// The event is static, like <see cref="NebulaLifecycle"/>'s hooks: subscribe once at boot, before a worker exists.
        /// A handler that throws is logged and ignored, and the other handlers still run. Every handler is forgotten when
        /// a play session starts, so subscribe from a <c>[RuntimeInitializeOnLoadMethod]</c> or a component's <c>Awake</c>,
        /// not from a static constructor.
        /// </para>
        /// </summary>
        public static event Action<uint, float> Ticked;

        /// <summary>The handlers of <see cref="Ticked"/> as an array, rebuilt only when a handler was added or removed, so a tick allocates nothing for it.</summary>
        private static Action<uint, float> _tickedSource;
        private static Delegate[] _tickedHandlers;

        private static void RaiseTicked(uint tick, float deltaTime)
        {
            var handlers = Ticked;
            if (handlers == null) return;
            if (!ReferenceEquals(handlers, _tickedSource))
            {
                _tickedSource = handlers;
                _tickedHandlers = handlers.GetInvocationList();
            }
            var list = _tickedHandlers;
            for (int i = 0; i < list.Length; i++)
            {
                try { ((Action<uint, float>)list[i])(tick, deltaTime); }
                catch (Exception e) { NebulaLog.Error($"a NebulaWorker.Ticked handler threw on tick {tick}: {e}"); }
            }
        }

        /// <summary>
        /// Forget every <see cref="Ticked"/> handler. Called when a play session starts (<c>NebulaStatics</c>), because with
        /// "enter play mode without domain reload" the static event would otherwise still hold the previous session's
        /// subscribers, and by tests that register one.
        /// </summary>
        public static void ResetTicked()
        {
            Ticked = null;
            _tickedSource = null;
            _tickedHandlers = null;
        }

        // ---------------------------------------------------------------------------------------- worker messages
        //
        // Entities are the unit of authority, and AuthorityRpc reaches whichever worker owns one. Some things a game
        // wants to say to a neighbour are not about an entity this worker holds: "does this ray hit anything you
        // own", "is anyone standing in that room". Worker messages are the raw lateral channel for those: a game
        // picks a kind, registers a handler, and sends a payload it writes itself to a worker by id or index.

        /// <summary>Handler for a game-defined worker message. <paramref name="reader"/> is positioned at the payload.</summary>
        public delegate void WorkerMessageHandler(string fromWorkerId, ushort fromWorkerIndex, NetworkReader reader);

        private readonly Dictionary<ushort, WorkerMessageHandler> _messageHandlers = new Dictionary<ushort, WorkerMessageHandler>();
        private readonly NetworkWriter _messageWriter = new NetworkWriter(1024);

        /// <summary>
        /// Reaches whichever worker has authority over a <see cref="PersistentEntity"/> key, with a reply - even
        /// when this worker holds no ghost of the entity. See <see cref="EntityRequests"/>.
        /// </summary>
        private EntityRequests _entityRequests;

        private Nebula.World.ChunkStateService _chunkStates;

        /// <summary>
        /// Changes to the sparse per-object state of procedurally placed objects (<see cref="Nebula.World.ChunkState"/>),
        /// routed to the worker that holds each chunk's lease. Created with the worker, so every worker in a mesh
        /// answers the changes other workers send it.
        /// </summary>
        public Nebula.World.ChunkStateService ChunkStates => _chunkStates ??= new Nebula.World.ChunkStateService(this);

        /// <summary>Answer entity requests of <paramref name="kind"/> whenever this worker has authority over the target key. See <see cref="EntityRequests.RegisterHandler"/>.</summary>
        public void RegisterEntityRequestHandler(ushort kind, EntityRequests.Handler handler) => _entityRequests.RegisterHandler(kind, handler);

        /// <summary>Ask whichever worker has authority over <paramref name="persistentKey"/> and get a reply. See <see cref="EntityRequests.Request"/>.</summary>
        public uint RequestEntity(string persistentKey, ushort kind, byte[] payload, Action<EntityRequestResult> onDone, float timeoutSeconds = 5f) =>
            _entityRequests.Request(persistentKey, kind, payload, onDone, timeoutSeconds);

        /// <summary>Receive worker messages of <paramref name="kind"/>. One handler per kind; registering again replaces it.</summary>
        public void RegisterMessageHandler(ushort kind, WorkerMessageHandler handler)
        {
            if (handler == null) _messageHandlers.Remove(kind);
            else _messageHandlers[kind] = handler;
        }

        public void UnregisterMessageHandler(ushort kind) => _messageHandlers.Remove(kind);

        /// <summary>Whether the direct connection to <paramref name="workerId"/> is ready.</summary>
        public bool IsWorkerConnected(string workerId) => !string.IsNullOrEmpty(workerId) && _workerPeersById.TryGetValue(workerId, out var p) && p.HelloReceived;

        /// <summary>IDs of the workers that currently have a direct connection to this worker.</summary>
        public IEnumerable<string> ConnectedWorkerIds
        {
            get { foreach (var p in _workerPeersById.Values) if (p.HelloReceived) yield return p.Id; }
        }

        /// <summary>Indices of the workers that currently have a direct connection to this worker.</summary>
        public IEnumerable<ushort> ConnectedWorkerIndices
        {
            get { foreach (var p in _workerPeersById.Values) if (p.HelloReceived) yield return (ushort)p.Index; }
        }

        /// <summary>
        /// Send a game-defined message to <paramref name="workerId"/>. <paramref name="write"/> serialises the payload;
        /// the handler registered for <paramref name="kind"/> on the other side reads it back. False (and nothing
        /// sent) when that worker is not connected. Sending to this worker's own id invokes the handler directly.
        /// </summary>
        public bool SendToWorker(string workerId, ushort kind, Action<NetworkWriter> write, Delivery delivery = Delivery.ReliableOrdered)
        {
            if (write == null) throw new ArgumentNullException(nameof(write));
            if (workerId == WorkerId)
            {
                if (!_messageHandlers.TryGetValue(kind, out var local)) return false;
                _messageWriter.Reset();
                write(_messageWriter);
                _reader.Set(_messageWriter.ToSegment());
                try { local(WorkerId, WorkerIndex, _reader); }
                catch (Exception ex) { NebulaLog.Error($"worker message {kind} handler threw: {ex}"); }
                return true;
            }
            if (!_workerPeersById.TryGetValue(workerId, out var peer) || !peer.HelloReceived) return false;
            _messageWriter.Reset();
            _messageWriter.WriteByte((byte)MsgId.WorkerMessage);
            _messageWriter.WriteUShort(kind);
            write(_messageWriter);
            _transport.Send(peer.PeerId, delivery, _messageWriter.ToSegment());
            return true;
        }

        /// <summary>As <see cref="SendToWorker(string, ushort, Action{NetworkWriter}, Delivery)"/>, addressed by worker index.</summary>
        public bool SendToWorker(ushort workerIndex, ushort kind, Action<NetworkWriter> write, Delivery delivery = Delivery.ReliableOrdered)
        {
            if (workerIndex == WorkerIndex) return SendToWorker(WorkerId, kind, write, delivery);
            return _workerPeersByIndex.TryGetValue(workerIndex, out var peer) && SendToWorker(peer.Id, kind, write, delivery);
        }

        private void OnWorkerMessage(Peer from, NetworkReader r)
        {
            ushort kind = r.ReadUShort();
            if (!_messageHandlers.TryGetValue(kind, out var handler))
            {
                NebulaLog.Warn($"worker message {kind} from {from.Id} has no handler");
                return;
            }
            try { handler(from.Id, (ushort)from.Index, r); }
            catch (Exception ex) { NebulaLog.Error($"worker message {kind} handler threw: {ex}"); }
        }

        // ---------------------------------------------------------------------------------------- lifecycle

        public void Initialize(NebulaConfig config, IControlPlane controlPlane)
        {
            Initialize(config, controlPlane, null);
        }

        /// <summary>
        /// Start the worker with a persistence store: entities carrying a <see cref="PersistentEntity"/> are
        /// checkpointed into it and restored from it (see <see cref="Persistence"/>). A null store turns persistence
        /// off; an unreachable one only delays the saves, it never stops the simulation.
        /// </summary>
        public void Initialize(NebulaConfig config, IControlPlane controlPlane, IPersistenceStore persistenceStore)
        {
            Config = config;
            ControlPlane = controlPlane;
            WorkerIndex = (ushort)CommandLine.GetInt("nebula-worker-index", 1);
            WorkerId = CommandLine.Get("nebula-worker-id", $"w{WorkerIndex}");
            Incarnation = SessionIds.NewIncarnation();
            _peerKey = string.IsNullOrEmpty(config.MeshToken) ? null : MeshPeerAuth.DeriveKey(config.MeshToken);
            // Only the worker reads PORT: a host that runs one worker per machine can choose the port through it.
            var listenPort = WorkerListenPort.Resolve(CommandLine.Get("nebula-port"), Environment.GetEnvironmentVariable(WorkerListenPort.EnvironmentVariable), config.WorkerBasePort, WorkerIndex);
            if (listenPort.Warning != null) NebulaLog.Warn(listenPort.Warning);
            Port = listenPort.Port;
            NebulaRuntime.LocalWorkerId = WorkerId;
            NebulaRuntime.LocalWorkerIndex = WorkerIndex;
            NebulaRuntime.RpcSink = this;
            StateHistory.WindowTicks = Mathf.Clamp(config.StateHistoryTicks, 0, StateHistory.MaxWindowTicks); // seconds at the running rate
            _callRouter = new AuthorityCallRouter(config.AuthorityCallMaxHops);
            _callTracker = new AuthorityCallTracker(WorkerIndex, AuthorityCallId.InitialSequence(Incarnation));
            InitializeInterest();

            _gameMode = FindFirstObjectByType<NebulaGameMode>();
            if (_gameMode == null) NebulaLog.Warn("No NebulaGameMode in the scene; players cannot be spawned");

            _transport = new LiteNetTransport($"worker:{WorkerId}");
            try { _transport.Listen(Port); }
            catch (InvalidOperationException)
            {
                // A clean failed state: one error, no per-frame exceptions, and a flag the bootstrap can report.
                FailureReason = NebulaGateway.BindFailure(Port);
                NebulaLog.Error($"worker {WorkerId}: {FailureReason}");
                enabled = false;
                return;
            }
            IsListening = true;
            FrameProfiler.Install();
            _entityRequests = new EntityRequests(this, key => Persistence?.Find(key), () => ConnectedWorkerIndices);
            _ = ChunkStates; // registers the chunk state message handlers before any peer can send one
            // The row this worker asks the control plane for, settled before anything can read the document: the
            // port is known only now, and OnControlPlaneChanged may fire before the first Update.
            _registration.WorkerId = WorkerId;
            _registration.WorkerIndex = WorkerIndex;
            _registration.Address = Config.WorkerAdvertiseAddress;
            _registration.Port = Port;
            ControlPlane.Changed += OnControlPlaneChanged;
            ContainerRegistry.LeasesChanged += OnLeasesChanged;
            ContainerRegistry.DynamicRegistered += OnLateContainerRegistered;
            ContainerRegistry.RuntimeRegistered += OnLateContainerRegistered;
            NetworkIdentity.CarriedActivationChanged += OnCarriedActivationChanged;
            ContainerRegistry.RuntimeUnregistering += OnRuntimeUnregistering;
            ContainerRegistry.WorkerIdByIndex = ResolveWorkerId;
            SceneEntities.Registered += OnSceneEntityRegistered;
            SceneEntities.Unregistering += OnSceneEntityUnregistering;
            OnLeasesChanged();
            if (persistenceStore != null)
            {
                Persistence = new NebulaPersistence(this, config, persistenceStore);
                // A scope's parts do not restore before the game has been told the scope is coming to life
                // (NebulaLifecycle.OnScopeActivating); the gate is free when nothing is listening.
                Persistence.RestoreGate = ScopeLifecycleAgent.MayRestore;
                NebulaLog.Info($"persistence: {persistenceStore.Backend} store, checkpoint every {config.PersistenceCheckpointSeconds:0.#}s");
            }
            var boot = NebulaBootstrap.Instance;
            _telemetry = WorkerTelemetry.Create(boot != null && boot.Orchestrator != null ? boot.Orchestrator.Telemetry : null);
            NebulaLog.Info($"worker {WorkerId} (index {WorkerIndex}) listening on udp/{Port} (from {listenPort.Describe}); telemetry {(_telemetry == null ? "off" : _telemetry.Url == "" ? "to the orchestrator in this process" : "to " + _telemetry.Url)}");
            _gameMode?.OnWorkerStarted(this);
        }

        /// <summary>
        /// Keep the control-plane lease of every carried container this worker's carriers hold in step: a dynamic
        /// container's lease follows its carrier (this worker assigns it to itself) unless the orchestrator has
        /// pinned it to a worker of its own, in which case the row is left alone. Called when authority over a
        /// carrier is gained and whenever the control plane changes; a no-op when nothing is out of date.
        /// </summary>
        private void SyncCarriedLeases()
        {
            if (!_registered || !ControlPlane.IsConnected) return;
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var carried = _authoritative[i].Carried;
                if (carried == null || !carried.IsDynamic) continue;
                var lease = ControlPlane.FindLease(carried.ContainerId);
                // A carried container authored leased has a lease of its own from the start: pinned to the worker
                // that holds its carrier when it appears, then dealt by the orchestrator (docs/container-tree.md D6).
                bool leased = carried.Authority == ContainerAuthority.Leased;
                if (lease == null)
                {
                    ControlPlane.EnsureContainer(carried.ContainerId, carried.Authority, carried.OwnPhysicsFrame, carried.FrameInterest, carried.FrameApproachMargin);
                    if (leased) ControlPlane.PinContainer(carried.ContainerId, WorkerId);
                    else ControlPlane.AssignContainer(carried.ContainerId, WorkerId);
                    continue;
                }
                if (lease.State == LeaseState.Pinned) continue;
                if (leased) { ControlPlane.PinContainer(carried.ContainerId, WorkerId); continue; }
                if (lease.WorkerId != WorkerId || lease.State != LeaseState.Active) ControlPlane.AssignContainer(carried.ContainerId, WorkerId);
            }
        }

        // ---------------------------------------------------------------------------------------- runtime containers

        /// <summary>
        /// Ask the mesh for a runtime container: a static box, named by an id the game chose, that is not in the baked
        /// set (a chunk of a landscape that is decided at runtime). <paramref name="frameBounds"/> is the box in this
        /// process's frame. The lease row is created already assigned to this worker, so the container is simulated
        /// here from the first change anyone sees; if another worker asked first, its row stands and this call is a
        /// no-op. Every process registers the container from the row (<see cref="ContainerRegistry.SyncRuntime"/>),
        /// and <see cref="ContainerRegistry.RuntimeRegistered"/> fires here once it has. Idempotent: call it every
        /// time an entity approaches the box.
        /// <para>
        /// This overload says nothing about the hint, so it never touches one: a hint set from the dashboard or by
        /// the three-argument overload survives every later approach. Use that overload to change it.
        /// </para>
        /// </summary>
        public void RequestRuntimeContainer(ulong id, Bounds frameBounds) => Request(id, RootPlacement(frameBounds, null), ContainerHint.Default, writeHint: false, instance: null);

        /// <summary>
        /// Ask the mesh for a runtime container described by a <see cref="ContainerPlacement"/>: a root placed exactly
        /// in its scope (its centre in double), or a child placed in a parent container's frame (an octant of a
        /// planet, a base inside an octant, a room inside a ship), with its authority (leased or inherited) and
        /// whether it gets a physics frame of its own. The rest is exactly <see cref="RequestRuntimeContainer(ulong, Bounds)"/>:
        /// the row is created assigned to this worker when the container is leased (an inherited one is simulated by
        /// its parent's owner and never assigned), every process registers the box from the row, and the call is
        /// idempotent. See <c>docs/container-tree.md</c>.
        /// </summary>
        public void RequestRuntimeContainer(ulong id, ContainerPlacement placement, InstanceContainerInfo instance = null) =>
            Request(id, placement, ContainerHint.Default, writeHint: false, instance: instance);

        /// <summary>A root placement from a box in this process's frame: the origin comes off in double.</summary>
        internal static ContainerPlacement RootPlacement(Bounds frameBounds, InstanceContainerInfo instance) =>
            ContainerPlacement.Root(ContainerRegistry.ToAbsolutePrecise(frameBounds.center, instance?.InstanceId ?? 0UL), frameBounds.size);

        /// <summary>
        /// Ask for a runtime container that belongs to a scope rather than to the public world: a chunk of a scoped
        /// grid (<c>docs/scoped-chunk-grids.md</c>). <paramref name="instance"/> is what makes the lease row carry
        /// the scope — its isolation id, its key and the part id the coordinate is — so every role that mirrors the
        /// row registers the container in that scope and nothing in it ever ghosts, spawns or is announced across
        /// the scope boundary. It is written only when the row is created; a row that exists keeps the scope it was
        /// born with.
        /// </summary>
        public void RequestRuntimeContainer(ulong id, Bounds frameBounds, InstanceContainerInfo instance) =>
            Request(id, RootPlacement(frameBounds, instance), ContainerHint.Default, writeHint: false, instance: instance);

        /// <summary>
        /// Ask for a runtime container and tell the planner what kind of box it is in the same breath
        /// (<see cref="ContainerHint"/>): a chunk holding a boss arena is <c>Dedicated</c>, the rooms of one dungeon
        /// share an <c>AffinityGroup</c>. The hint is written to the lease row, so every orchestrator sees it and a
        /// restart does not lose it. A default hint writes nothing. Idempotent like the two-argument overload; the
        /// hint is re-applied when it differs from the row, so a game may raise and lower it as the box heats up.
        /// </summary>
        public void RequestRuntimeContainer(ulong id, Bounds frameBounds, in ContainerHint hint) => Request(id, RootPlacement(frameBounds, null), hint, writeHint: true, instance: null);

        /// <summary>
        /// Should this approach write the hint row? Only a caller that actually named a hint may, and only when what
        /// the row says differs from what was asked for - the call is made every time an entity comes near the box,
        /// and a write per tick would be a control-plane write per tick. A caller that named none leaves the row
        /// alone whatever is in it, so the dashboard's hint (or an earlier explicit one) is not erased by the next
        /// approach. Pure function.
        /// </summary>
        /// <param name="explicitHint">The caller passed a hint (the three-argument overload), rather than defaulting.</param>
        /// <param name="rowHasHint">The lease row carries a hint today.</param>
        /// <param name="rowHint">What the row says (ignored when <paramref name="rowHasHint"/> is false).</param>
        /// <param name="wanted">The hint the caller asked for.</param>
        public static bool ShouldWriteHint(bool explicitHint, bool rowHasHint, in ContainerHint rowHint, in ContainerHint wanted)
        {
            if (!explicitHint) return false;
            if (rowHasHint != !wanted.IsDefault) return true;
            return rowHasHint && rowHint != wanted;
        }

        /// <summary>
        /// Make sure the runtime container <paramref name="id"/> has a lease row, without saying that anything here
        /// wants it: the row is created when it is missing, and never re-stamped. For a box that must exist but must
        /// not keep its scope from going idle, like the anchor chunk every worker that knows a grid scope pins
        /// (<see cref="Nebula.World.RuntimeGridAllocator.AddPin"/>). Re-stamping it from every such worker would keep
        /// the scope's idle clock at zero for as long as two workers knew the scope.
        /// </summary>
        internal void EnsureRuntimeContainer(ulong id, Bounds frameBounds, InstanceContainerInfo instance) =>
            Request(id, RootPlacement(frameBounds, instance), ContainerHint.Default, writeHint: false, instance: instance, touch: false);

        /// <summary><see cref="EnsureRuntimeContainer(ulong, Bounds, InstanceContainerInfo)"/> from a placement: a pinned chunk of a hosted grid.</summary>
        internal void EnsureRuntimeContainer(ulong id, ContainerPlacement placement, InstanceContainerInfo instance) =>
            Request(id, placement, ContainerHint.Default, writeHint: false, instance: instance, touch: false);

        private void Request(ulong id, ContainerPlacement placement, in ContainerHint hint, bool writeHint, InstanceContainerInfo instance, bool touch = true)
        {
            if (!_registered || !ControlPlane.IsConnected)
            {
                _pendingRuntimeRequests[id] = (placement, hint, writeHint, instance); // OnWorkerStarted runs before registration; ask as soon as we can
                return;
            }
            string containerId = ContainerRegistry.RuntimeContainerId(id);
            var lease = ControlPlane.FindLease(containerId);
            if (lease == null)
            {
                // A root's box on the lease row is absolute, converted in double through the frame of its scope
                // (docs/scope-frames.md D4, docs/container-tree.md D5); a child's is local to its parent.
                ControlPlane.EnsureRuntimeContainer(containerId, placement, WorkerId, instance);
                if (writeHint && !hint.IsDefault) ControlPlane.SetContainerHint(containerId, hint);
                return;
            }
            if (ShouldWriteHint(writeHint, lease.HasHint, lease.Hint, hint)) ControlPlane.SetContainerHint(containerId, hint);
            // A row that exists without the group the request names (another caller created it first): the group is added to
            // its hint, and the planner then brings it to the group's owner (docs/cohesion-hints.md).
            else if (NeedsGroup(lease, placement.AffinityGroup))
            {
                var grouped = lease.HasHint ? lease.Hint : ContainerHint.Default;
                grouped.AffinityGroup = placement.AffinityGroup;
                ControlPlane.SetContainerHint(containerId, grouped);
            }
            // We still want it: say so now and then. When somebody else owns it, so the owner's idle clock does not
            // run out. When it is a scope's chunk, even one we own, so the scope's idle clock (the youngest lease row
            // of its live parts, docs/scope-lifecycle.md D4) does not either: the orchestrator judges a grid scope
            // over every chunk leased under its key, and only these rows say when a chunk was last wanted.
            if (!touch) return;
            bool scoped = !string.IsNullOrEmpty(lease.Instance?.ScopeKey);
            if ((lease.WorkerId != WorkerId || scoped) && (ControlPlane.Now - lease.UpdatedAt).TotalSeconds >= RuntimeTouchSeconds) ControlPlane.TouchContainer(containerId);
        }

        /// <summary>Whether a lease row lacks the affinity group a request names (none named: never). Pure.</summary>
        internal static bool NeedsGroup(LeaseInfo lease, string group) =>
            !string.IsNullOrEmpty(group) && lease != null && lease.State != LeaseState.Inherited && (!lease.HasHint || lease.Hint.Group != group);

        /// <summary>How often a worker re-stamps a runtime container it wants but does not own (see <see cref="RuntimeContainerIdleSeconds"/>).</summary>
        public const float RuntimeTouchSeconds = 15f;

        /// <summary>
        /// Seconds since anyone in the mesh last asked for or changed a runtime container: its lease row's age.
        /// Every worker that wants the box re-stamps the row while an entity of its is near it, so the owner can
        /// retire a box only once this exceeds its grace period. Infinity when the container is unknown.
        /// </summary>
        public double RuntimeContainerIdleSeconds(ulong id)
        {
            var lease = ControlPlane.FindLease(ContainerRegistry.RuntimeContainerId(id));
            return lease == null ? double.PositiveInfinity : (ControlPlane.Now - lease.UpdatedAt).TotalSeconds;
        }

        private void FlushRuntimeRequests()
        {
            if (_pendingRuntimeRequests.Count == 0 || !_registered || !ControlPlane.IsConnected) return;
            foreach (var kv in _pendingRuntimeRequests) Request(kv.Key, kv.Value.Placement, kv.Value.Hint, kv.Value.WriteHint, kv.Value.Instance);
            _pendingRuntimeRequests.Clear();
        }

        /// <summary>
        /// Retire a runtime container this worker owns: its lease row is deleted, so every process forgets the box.
        /// Persistent entities still inside are checkpointed and despawned (they come back when the box is asked
        /// for again); anything else inside is despawned for good. That includes everything riding in a vehicle in
        /// the box (see <see cref="EmptyContainer"/>). Returns false when the container is not here or belongs to
        /// another worker.
        /// </summary>
        public bool ReleaseRuntimeContainer(ulong id)
        {
            var c = ContainerRegistry.GetRuntime(id);
            if (c == null || !c.IsOwnedBy(WorkerId)) return false;
            if (!_registered || !ControlPlane.IsConnected) return false;
            if (IsFenced) return false; // nothing could be saved on the way out (docs/persistence-durability.md D8)
            EmptyContainer(c);
            // Inherited children are simulated here and go with their parent (EmptyContainer opened them); their rows
            // would otherwise wait for a parent that is never coming back. A leased child is its owner's to retire.
            RemoveInheritedChildRows(c);
            ControlPlane.RemoveContainer(c.ContainerId);
            return true;
        }

        private void RemoveInheritedChildRows(Container parent)
        {
            for (int i = 0; i < parent.Children.Count; i++)
            {
                var child = parent.Children[i];
                if (child == null || !child.IsRuntime || child.IsLeased) continue;
                RemoveInheritedChildRows(child);
                ControlPlane.RemoveContainer(child.ContainerId);
            }
        }

        /// <summary>
        /// Despawn everything this worker is authoritative for inside <paramref name="container"/>, keeping the
        /// records of persistent entities (they come back when the box is asked for again) and losing everything
        /// else. The contents half of <see cref="ReleaseRuntimeContainer"/>, split out because the scope lifecycle
        /// empties a part without deleting its lease row — the orchestrator deletes the rows, and only once every
        /// part has reported its checkpoint done (<c>docs/scope-lifecycle.md</c>).
        /// <para>
        /// A vehicle's cargo leaves with the vehicle. Entities riding in the carried container (<see cref="NetworkIdentity.Carried"/>) of an
        /// entity in the box, at any depth, are despawned too, riders before their carrier. A persistent rider is
        /// checkpointed while it is still aboard, so its record names the carrier and it is restored with the carrier.
        /// Riders another worker owns (an interior pinned to it, a rider whose handover has not happened yet) are
        /// taken too: that worker despawns and saves them aboard the same way when it hears that the carrier left
        /// (<c>docs/dynamic-worlds.md</c>, "Retiring a chunk under a carrier", D5).
        /// </para>
        /// </summary>
        public void EmptyContainer(Container container)
        {
            if (container == null) return;
            var contents = CollectCarriersFirst(container);
            try
            {
                // Backwards: the walk lists every carrier before what rides in it, so riders go first and each is saved
                // aboard its carrier rather than set down in the box by the carrier's own despawn.
                for (int i = contents.Count - 1; i >= 0; i--)
                {
                    var e = contents[i];
                    if (e == null || !e.IsSpawned || !e.HasAuthority) continue;
                    Despawn(e, keepPersisted: e.Persistent != null, takesRiders: true);
                }
            }
            finally { ReturnContents(contents); }
        }

        /// <summary>
        /// Everything in <paramref name="box"/> and, through the carriers this worker simulates, in their boxes at any
        /// depth, every carrier listed before what rides in it: the walk <see cref="EmptyContainer"/> and
        /// <see cref="CargoPolicy.Stow"/> share. A pooled list, safe while a despawn in the walk empties another box;
        /// give it back with <see cref="ReturnContents"/>.
        /// </summary>
        private List<NetworkIdentity> CollectCarriersFirst(Container box)
        {
            var list = _contentsPool.Count > 0 ? _contentsPool.Pop() : new List<NetworkIdentity>(8);
            list.Clear();
            box.CollectContents(list, throughAuthoritativeCarriersOnly: true);
            return list;
        }

        /// <summary>
        /// The physics frame whose boundary a move from <paramref name="from"/> to <paramref name="to"/> crosses, or null
        /// when both are in one space. Leaving when the entity goes out to the space around the frame, entering otherwise.
        /// </summary>
        internal static Container CrossedFrame(Container from, Container to, out bool leaving)
        {
            leaving = false;
            var a = from != null ? from.InnerSpace : null;
            var b = to != null ? to.InnerSpace : null;
            if (a == b) return null;
            // Entering when the destination's space lies inside the one the entity is in; leaving otherwise.
            for (var s = b; s != null; s = s.Space)
            {
                if (s.Space == a) return s;
                if (s == a) break;
            }
            leaving = true;
            return a ?? b;
        }

        /// <summary>
        /// Whether this worker knows <paramref name="frame"/>'s pose exactly this tick: a fixed frame's pose is known
        /// everywhere, a carried one's only by the carrier's authority.
        /// </summary>
        private bool IsPoseOwner(Container frame)
        {
            if (frame == null || !frame.IsDynamic) return true;
            // This worker's own copy of the carrier, by net id: the one it simulates if anyone here does.
            return frame.CarrierNetId != 0 && _entities.TryGetValue(frame.CarrierNetId, out var carrier) && carrier != null && carrier.HasAuthority;
        }

        /// <summary>
        /// Hand <paramref name="e"/> to the worker simulating <paramref name="frame"/>'s carrier, flagged as a crossing,
        /// in the coordinates it has now: the pose owner crosses it at its exact pose and hands it on if the
        /// destination is leased elsewhere. One extra handover, no error (D15).
        /// </summary>
        private void HandToPoseOwner(NetworkIdentity e, Container frame)
        {
            var carrier = frame.CarrierNetId != 0 && _entities.TryGetValue(frame.CarrierNetId, out var mine) ? mine : frame.Carrier;
            string ownerId = carrier != null ? ResolveWorkerId(carrier.OwnerWorkerIndex) : "";
            if (string.IsNullOrEmpty(ownerId) || ownerId == WorkerId) return;
            if (!_workerPeersById.TryGetValue(ownerId, out var peer) || !peer.HelloReceived) return;
            _crossingEntity = e;
            try { TransferAuthority(e, peer); }
            finally { _crossingEntity = null; }
            CrossingHandoffs++;
        }

        /// <summary>Worker id for a worker index: this worker, or a connected peer. Dynamic containers derive their owner through this.</summary>
        private string ResolveWorkerId(ushort index)
        {
            if (index == WorkerIndex) return WorkerId;
            return _workerPeersByIndex.TryGetValue(index, out var p) ? p.Id : "";
        }

        private void OnDestroy()
        {
            _pendingPlayerSpawns.Clear();
            _portalPhysics?.Dispose();
            _entityRequests?.Dispose();
            _chunkStates?.Dispose();
            // Save what we own before anything is torn down; the records stay, the entities come back elsewhere.
            Persistence?.Shutdown();
            ContainerRegistry.LeasesChanged -= OnLeasesChanged;
            ContainerRegistry.DynamicRegistered -= OnLateContainerRegistered;
            ContainerRegistry.RuntimeRegistered -= OnLateContainerRegistered;
            NetworkIdentity.CarriedActivationChanged -= OnCarriedActivationChanged;
            ContainerRegistry.RuntimeUnregistering -= OnRuntimeUnregistering;
            SceneEntities.Registered -= OnSceneEntityRegistered;
            SceneEntities.Unregistering -= OnSceneEntityUnregistering;
            if (ControlPlane != null)
            {
                ControlPlane.Changed -= OnControlPlaneChanged;
                if (_registered && ControlPlane.IsConnected)
                {
                    try { ControlPlane.UnregisterWorker(WorkerId); } catch (Exception e) { NebulaLog.Warn($"unregister failed: {e.Message}"); }
                }
                _registration.Forget();
            }
            _transport?.Dispose();
            _telemetry?.Dispose();
        }

        private void Update()
        {
            if (!IsListening) return;
            ProfPoll.Begin();
            _transport.Poll(HandleTransportEvent);
            ProfPoll.End();
            _profileFrames++;
            if (Time.unscaledTime >= _nextProfileReport)
            {
                _nextProfileReport = Time.unscaledTime + ProfileIntervalSeconds;
                ReportProfile();
            }

            MarkControlPlane.Begin();
            UpdateControlPlane();
            MarkControlPlane.End();
            UpdateUpkeep();
        }

        private static readonly Unity.Profiling.ProfilerMarker MarkControlPlane = new Unity.Profiling.ProfilerMarker("nebula.update.controlPlane");

        private void UpdateControlPlane()
        {
            if (_registration.Register(ControlPlane))
            {
                _nextHeartbeat = 0f;
                NebulaLog.Info($"registered with control plane as {WorkerId}");
                FlushRuntimeRequests();
            }
            if (_registered && Time.unscaledTime >= _nextHeartbeat)
            {
                _nextHeartbeat = Time.unscaledTime + Config.WorkerHeartbeatSeconds;
                ControlPlane.HeartbeatWorker(WorkerId, WorkerStatus.Ready, CollectStats());
            }
            bool fenced = IsFenced;
            if (fenced != _wasFenced)
            {
                _wasFenced = fenced;
                if (fenced) NebulaLog.Warn($"worker {WorkerId} is fenced: no control-plane heartbeat for over {Config.WorkerTimeoutSeconds:0.#} s, so its containers may be dealt elsewhere; not saving, restoring or handing over until one lands");
                else NebulaLog.Info($"worker {WorkerId} is no longer fenced: its control-plane heartbeat landed");
            }
        }

        private void UpdateUpkeep()
        {
            bool fenced = _wasFenced;
            // The parts of the worker's Update, named for a capture (its self time was 1.2 ms a frame at 75 players with nothing inside it named).
            MarkTelemetry.Begin();
            if (_registered) _telemetry?.Update(this);
            MarkTelemetry.End();
            MarkScopes.Begin();
            if (_registered) ScopeLifecycleAgent.Update();
            ExpireSessions(Time.unscaledTime);
            MarkScopes.End();
            // A fenced worker spawns no scene entities either: the container may be spawning them elsewhere (D8).
            if (_registered && !fenced && Time.unscaledTime >= _nextScenePass)
            {
                _nextScenePass = Time.unscaledTime + ScenePassSeconds;
                MarkScenePass.Begin();
                SpawnSceneEntities();
                MarkScenePass.End();
            }
            // Checkpoints and restores run here, off the tick, bounded per frame.
            MarkPersistence.Begin();
            Persistence?.Update();
            MarkPersistence.End();
            MarkRequests.Begin();
            _entityRequests?.Update();
            _chunkStates?.Update();
            _callRouter?.Ledger.Expire(CurrentTick);
            _callTracker?.Expire(CurrentTick);
            MarkRequests.End();
        }

        private static readonly Unity.Profiling.ProfilerMarker MarkTelemetry = new Unity.Profiling.ProfilerMarker("nebula.update.telemetry");
        private static readonly Unity.Profiling.ProfilerMarker MarkScopes = new Unity.Profiling.ProfilerMarker("nebula.update.scopes");
        private static readonly Unity.Profiling.ProfilerMarker MarkScenePass = new Unity.Profiling.ProfilerMarker("nebula.update.scenePass");
        private static readonly Unity.Profiling.ProfilerMarker MarkPersistence = new Unity.Profiling.ProfilerMarker("nebula.update.persistence");
        private static readonly Unity.Profiling.ProfilerMarker MarkRequests = new Unity.Profiling.ProfilerMarker("nebula.update.requests");

        // ---------------------------------------------------------------------------------------- scene entities

        private void OnLeasesChanged()
        {
            float now = Time.unscaledTime;
            DateOwned(ContainerRegistry.All, now);
            DateOwned(ContainerRegistry.Runtime, now);
            RebuildHostedLeaseOwners();
        }

        /// <summary>
        /// Which other workers lease a container fixed, at any depth, in a carried box (<see cref="_hostedLeaseOwners"/>):
        /// read from the rows' placements, so it needs no copy of the box or the container here.
        /// </summary>
        private void RebuildHostedLeaseOwners()
        {
            _hostedLeaseOwners.Clear();
            var leases = ControlPlane?.Leases;
            if (leases == null) return;
            _leaseScratch.Clear();
            foreach (var l in leases) if (l.HasBounds && !string.IsNullOrEmpty(l.ContainerId)) _leaseScratch[l.ContainerId] = l;
            foreach (var l in leases)
            {
                if (!l.HasBounds || l.IsRoot || !LeaseState.IsOwning(l.State) || string.IsNullOrEmpty(l.WorkerId) || l.WorkerId == WorkerId) continue;
                string parent = l.ParentId;
                for (int hops = 0; hops <= _leaseScratch.Count && !string.IsNullOrEmpty(parent); hops++)
                {
                    if (ContainerRegistry.IsDynamicId(parent))
                    {
                        if (!_hostedLeaseOwners.TryGetValue(parent, out var owners)) _hostedLeaseOwners[parent] = owners = new List<string>(2);
                        if (!owners.Contains(l.WorkerId)) owners.Add(l.WorkerId);
                        break;
                    }
                    if (!_leaseScratch.TryGetValue(parent, out var up) || up.IsRoot) break;
                    parent = up.ParentId;
                }
            }
            _leaseScratch.Clear();
        }

        private void DateOwned(IReadOnlyList<Container> containers, float now)
        {
            for (int i = 0; i < containers.Count; i++)
            {
                var c = containers[i];
                if (c.IsOwnedBy(WorkerId)) { if (!_ownedSince.ContainsKey(c)) _ownedSince[c] = now; }
                else _ownedSince.Remove(c);
            }
        }

        /// <summary>
        /// Spawn the resident scene entities standing in containers this worker leases and nobody has spawned yet.
        /// A lease must be <see cref="NebulaConfig.SceneEntityGraceSeconds"/> old first: when a lease moves, the
        /// previous owner hands the entity over (or its ghost is already here), and that binding must win over a
        /// second life. Nothing is spawned into an unloaded cell: the object is not here to spawn.
        /// </summary>
        private void SpawnSceneEntities()
        {
            if (SceneEntities.Count == 0) return;
            float now = Time.unscaledTime;
            foreach (var e in SceneEntities.All)
            {
                if (e.IsSpawned || e.NetId != 0) continue;
                if (_pendingSceneTransfers.ContainsKey(e.SceneId) || _pendingSceneGhosts.ContainsKey(e.SceneId)) continue;
                var c = ContainerRegistry.Find(e.transform.position);
                if (c == null || !c.IsOwnedBy(WorkerId)) continue;
                if (!_ownedSince.TryGetValue(c, out float since) || now - since < Config.SceneEntityGraceSeconds) continue;
                // A persistent scene object comes back as it was saved, at the epoch after the one that saved it.
                uint epoch = Persistence != null ? Persistence.PrepareSceneEntity(e) : 0;
                if (epoch != 0) Spawn(e, c, 0, false, epoch);
                else Spawn(e, c);
            }
        }

        /// <summary>A scene object became resident: apply the handover or ghost that was waiting for it.</summary>
        private void OnSceneEntityRegistered(NetworkIdentity e)
        {
            if (_pendingSceneTransfers.TryGetValue(e.SceneId, out var transfer))
            {
                _pendingSceneTransfers.Remove(e.SceneId);
                _pendingSceneGhosts.Remove(e.SceneId);
                OnAuthorityTransfer(transfer.From, transfer.Msg);
                return;
            }
            if (_pendingSceneGhosts.TryGetValue(e.SceneId, out var ghost))
            {
                _pendingSceneGhosts.Remove(e.SceneId);
                InstantiateGhost(ghost);
            }
        }

        /// <summary>
        /// A bound scene object is leaving with its scene. The authority despawns it for the mesh (a re-lease spawns
        /// it again); a ghost is simply forgotten.
        /// </summary>
        private void OnSceneEntityUnregistering(NetworkIdentity e)
        {
            if (e.NetId == 0 || !_entities.ContainsKey(e.NetId)) return;
            if (e.HasAuthority)
            {
                NebulaLog.Info($"scene entity {e} unloaded with its cell; despawning");
                Despawn(e, keepPersisted: true); // the cell left, the object did not cease to exist
            }
            else RemoveLocal(e);
        }

        /// <summary>
        /// The resident scene object a spawn refers to, ready to bind. Null, and the spawn remembered, while its
        /// scene is not loaded here. A stale binding to another id (a duplicate we spawned because the previous
        /// owner's handover outran the grace period, or a ghost of a life that ended) is dropped first: the incoming
        /// one is the life the rest of the mesh knows.
        /// </summary>
        private NetworkIdentity BindSceneEntity(EntitySpawnMsg msg)
        {
            var identity = SceneEntities.Find(msg.SceneId);
            if (identity == null)
            {
                _pendingSceneGhosts[msg.SceneId] = msg;
                return null;
            }
            if (identity.NetId != 0 && identity.NetId != msg.NetId)
            {
                NebulaLog.Warn($"scene entity {identity} is being rebound to #{msg.NetId}; dropping the local life");
                if (identity.HasAuthority) Despawn(identity); else RemoveLocal(identity);
            }
            return identity;
        }

        private void DropPendingScene(ulong netId)
        {
            uint sceneId = 0;
            foreach (var kv in _pendingSceneGhosts) if (kv.Value.NetId == netId) { sceneId = kv.Key; break; }
            if (sceneId != 0) _pendingSceneGhosts.Remove(sceneId);
            sceneId = 0;
            foreach (var kv in _pendingSceneTransfers) if (kv.Value.Msg.Entity.NetId == netId) { sceneId = kv.Key; break; }
            if (sceneId != 0) _pendingSceneTransfers.Remove(sceneId);
        }

        /// <summary>
        /// Every container's owner is connected to this worker (or is this worker). Game code that spawns into
        /// containers it does not own should wait for this: the immediate handover needs a target.
        /// </summary>
        public bool MeshReady
        {
            get
            {
                return OwnersConnected(ContainerRegistry.All) && OwnersConnected(ContainerRegistry.Runtime);
            }
        }

        private bool OwnersConnected(IReadOnlyList<Container> containers)
        {
            for (int i = 0; i < containers.Count; i++)
            {
                string owner = containers[i].OwnerWorkerId;
                if (string.IsNullOrEmpty(owner)) return false;
                if (owner != WorkerId && !(_workerPeersById.TryGetValue(owner, out var p) && p.HelloReceived)) return false;
            }
            return true;
        }

        /// <summary>Registered with the control plane; the mesh knows about this worker.</summary>
        public bool IsRegistered => _registered;

        /// <summary>
        /// This worker cannot currently prove it is alive to the control plane: its own row, as its mirror shows it,
        /// has had no heartbeat for more than <see cref="NebulaConfig.WorkerTimeoutSeconds"/>, or the row is gone
        /// because the orchestrator declared it dead. The orchestrator applies the same test before it deals a
        /// worker's containers to someone else, so while this is true those containers may already be restored on
        /// another worker. A fenced worker keeps simulating, but it saves nothing, restores nothing and hands no
        /// entity over, so it cannot overwrite or duplicate the new owner's copy; it is unfenced when its next
        /// heartbeat lands. See <c>docs/persistence-durability.md</c> D8.
        /// </summary>
        public bool IsFenced => _registration.IsFenced(ControlPlane, Config != null ? Config.WorkerTimeoutSeconds : 5f);

        private WorkerStats CollectStats()
        {
            int players = 0, bots = 0, serverDriven = 0;
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                if (e.IsServerDriven) serverDriven++;
                else if (e.OwnerClientId == 0) continue;
                else if (e.OwnerIsBot) bots++;
                else players++;
            }
            PlayerCount = players;
            BotCount = bots;
            ServerDrivenCount = serverDriven;
            var stats = new WorkerStats
            {
                TickCount = TickCount,
                TickMs = TickMs,
                EntityCount = (uint)_entities.Count,
                AuthoritativeCount = (uint)_authoritative.Count,
                GhostCount = (uint)(_entities.Count - _authoritative.Count),
                PlayerCount = (uint)players,
                BotCount = (uint)bots,
                ServerDrivenCount = (uint)serverDriven,
                HasGlobalEntities = HasGlobalEntities,
                HasFarEntities = HasFarEntities,
                OldestDirtySeconds = Persistence?.OldestDirtyAgeSeconds ?? 0f,
                FrameAvgMs = _lastFrame.AvgMs,
                FrameP90Ms = _lastFrame.P90Ms,
                FrameMaxMs = _lastFrame.MaxMs,
                FrameSections = _lastFrameSplit,
                ProfileSections = _lastProfileSections,
            };
            WorkerMemorySampler.Sample(ref stats);
            _lastMemory = stats;
            return stats;
        }

        /// <summary>The memory figures of the last heartbeat, so the profile line reads them without sampling again.</summary>
        private WorkerStats _lastMemory;

        /// <summary>
        /// Most ticks the loop simulates in one FixedUpdate to catch up with the wall clock. What is left over is
        /// simulated by the next FixedUpdates (Unity runs several after a long frame), so a slow frame costs no tick;
        /// only a worker more than <see cref="MaxLagTicks"/> behind skips tick numbers.
        /// </summary>
        public const int MaxCatchUpTicks = 2;

        /// <summary>
        /// Most ticks the worker may run behind the wall clock before it skips the missing tick numbers (everything
        /// runs a little slow for a moment) rather than simulate them back-to-back, which would only push the next
        /// frame further behind. A skipped tick is one an owner's client predicted and the worker never ran, so its
        /// entity ends that tick's step short of where its owner has it and is corrected (NEB-479). A quarter of a
        /// second (<see cref="MaxLagSeconds"/>): 15 ticks at 60 Hz, 8 at 30.
        /// </summary>
        public static int MaxLagTicks => NetworkTime.SecondsToTicks(MaxLagSeconds);

        /// <summary>How far behind the wall clock, in seconds, a worker may run before it skips tick numbers (<see cref="MaxLagTicks"/>).</summary>
        public const float MaxLagSeconds = 0.25f;

        /// <summary>
        /// Default for <see cref="NebulaConfig.WorkerCatchUpBudgetMs"/>: about two and a half tick periods at 60 Hz. It is
        /// wall time a frame may spend, so it stays 40 ms at any tick rate (at 30 Hz about one and a quarter periods,
        /// with <see cref="MaxCatchUpTicks"/> still two ticks per FixedUpdate).
        /// </summary>
        public const float DefaultCatchUpBudgetMs = 40f;

        /// <summary>The clock the catch-up budget reads, in <see cref="Stopwatch.Frequency"/> units. A test replaces it.</summary>
        internal Func<long> BudgetClock = Stopwatch.GetTimestamp;

        /// <summary>Replaces the tick's simulation. A test uses it to run the catch-up loop on a worker that was never initialized, with ticks that cost whatever it says.</summary>
        internal Action<uint> TickForTest;

        private int _budgetFrame = -1;
        private long _budgetSpent;
        private int _profileBudgetCuts;

        private long CatchUpBudgetTimestamps
        {
            get
            {
                float ms = Config != null ? Config.WorkerCatchUpBudgetMs : DefaultCatchUpBudgetMs;
                return ms <= 0f ? long.MaxValue : (long)(ms / 1000.0 * Stopwatch.Frequency);
            }
        }

        private void FixedUpdate()
        {
            if (IsListening) PollForTick(Time.frameCount);
            CatchUp(NetworkTime.DerivedTick, Time.frameCount);
        }

        private int _polledFrame = -1;

        /// <summary>
        /// Poll the transport before a frame's first tick (<see cref="NebulaConfig.WorkerPollBeforeTick"/>). The loop
        /// polls in Update, which runs after FixedUpdate, so without this an input that arrives between two Updates
        /// waits for the next frame before the tick that could use it (and before
        /// <c>PredictedBehaviour.OnServerInputReceived</c> reports it). Once per rendered frame: a catch-up burst of
        /// FixedUpdates polls once.
        /// </summary>
        internal void PollForTick(int frame)
        {
            if (frame == _polledFrame) return;
            _polledFrame = frame;
            if (_transport == null || (Config != null && !Config.WorkerPollBeforeTick)) return;
            ProfPoll.Begin();
            _transport.Poll(HandleTransportEvent);
            ProfPoll.End();
        }

        /// <summary>
        /// Simulate the tick numbers that have elapsed up to <paramref name="derived"/>, at most
        /// <see cref="MaxCatchUpTicks"/> per call and within the frame's wall-time budget (NEB-483).
        /// <paramref name="frame"/> identifies the rendered frame: Unity runs several FixedUpdates in one frame after
        /// a long one, and they share one budget.
        /// </summary>
        internal void CatchUp(uint derived, int frame)
        {
            // The tick number comes from the wall clock, not from counting FixedUpdates (see NetworkTime): every
            // worker agrees on it with no tick master. So this loop simulates the tick numbers that have elapsed
            // since the last one, never one twice, which used to move every NPC two steps under one label and push
            // two samples with the same tick to every ghost: at most MaxCatchUpTicks of them now, the rest on the
            // next FixedUpdates. NEB-479: dropping the rest here skipped a tick on every 50 ms frame: its first
            // FixedUpdate saw three ticks elapsed, ran two and dropped the third, and the two after it found nothing.
            //
            // NEB-483: Unity runs up to maximumDeltaTime / fixedDeltaTime FixedUpdates (about 20) after a long frame,
            // so a worker whose ticks cost 4x their period simulated 40 of them in one frame (a second or two), fell
            // further behind and did it again. Once a frame has spent the catch-up budget on ticks it simulates no
            // more: the rest carries to the next frames while the worker is within MaxLagTicks of the wall clock and
            // is skipped beyond it, so a frame stays short enough to poll the network and heartbeat.
            if (frame != _budgetFrame) { _budgetFrame = frame; _budgetSpent = 0; }
            if (_lastSimulatedTick == 0) { RunBudgeted(derived); return; }
            if (derived <= _lastSimulatedTick) { _profileDuplicateTicks++; return; }
            uint behind = derived - _lastSimulatedTick;
            uint maxLag = (uint)MaxLagTicks;
            if (behind > maxLag)
            {
                _profileSkippedTicks += (int)(behind - maxLag);
                _lastSimulatedTick = derived - maxLag;
                _previousSkipAt = _lastSkipAt;
                _lastSkipAt = _lastSimulatedTick; // the tick the worker resumes from: the ticks it simulates next come after it
            }
            long budget = CatchUpBudgetTimestamps;
            for (int n = 0; n < MaxCatchUpTicks && _lastSimulatedTick < derived; n++)
            {
                if (_budgetSpent >= budget) { _profileBudgetCuts++; break; }
                RunBudgeted(_lastSimulatedTick + 1);
            }
        }

        private void RunBudgeted(uint tick)
        {
            long start = BudgetClock();
            RunTick(tick);
            _budgetSpent += BudgetClock() - start;
        }

        /// <summary>The wall-clock ticks at which the last two catch-ups skipped tick numbers (0: never).</summary>
        private uint _lastSkipAt, _previousSkipAt;
        private int _profileReplaysWithheld;
        private uint _lastRanTick;

        /// <summary>
        /// Skips closer together than this (a second) mean the worker is overloaded rather than past a hitch: predicted entities
        /// then are not stepped through the ticks it skipped (<see cref="PredictedBehaviourBase.ReplaySkippedTicks"/>), and their owners
        /// are corrected instead, so the work the worker could not afford is not added back on top of the next tick.
        /// </summary>
        public static uint SustainedSkipTicks => (uint)NetworkTime.SecondsToTicks(1.0);

        /// <summary>Whether the worker is skipping ticks again and again: twice within <see cref="SustainedSkipTicks"/>, the last of them that recently.</summary>
        internal bool SkippingSustained(uint tick) =>
            _previousSkipAt != 0 && _lastSkipAt - _previousSkipAt <= SustainedSkipTicks && tick >= _lastSkipAt && tick - _lastSkipAt <= SustainedSkipTicks;

        private void RunTick(uint tick)
        {
            bool replay = !SkippingSustained(tick);
            if (!replay && _lastRanTick != 0 && tick > _lastRanTick + 1) _profileReplaysWithheld++;
            _lastRanTick = tick;
            PredictedBehaviourBase.ReplaySkippedTicks = replay;
            // Everything between two ticks that is not ours: the physics step, Update (transport poll, control
            // plane), the engine's own frame work. Reported as 'gap' so the tick's share of the core is visible.
            long start = Stopwatch.GetTimestamp();
            if (_lastTickEnd != 0) ProfGap.Elapsed += start - _lastTickEnd;
            ProfGap.Calls++;
            _tickWatch.Restart();
            if (TickForTest != null) TickForTest(tick); else Tick(tick);
            _tickWatch.Stop();
            _lastTickEnd = Stopwatch.GetTimestamp();
            _lastSimulatedTick = tick;
            float ms = (float)_tickWatch.Elapsed.TotalMilliseconds;
            TickMs = TickMs <= 0f ? ms : Mathf.Lerp(TickMs, ms, 0.05f);
            _profileTicks++;
            _profileTotalMs += ms;
            if (ms > _profileMaxMs) _profileMaxMs = ms;
        }

        /// <summary>
        /// One line every few seconds with the tick budget and where it went: ticks simulated in the window (60/s
        /// when keeping up), average and worst tick, how many FixedUpdates found no new tick to simulate ('dup':
        /// Unity catching up after a slow frame) and how many tick numbers were skipped ('skip': the process fell
        /// further behind the wall clock than <see cref="MaxLagTicks"/>), how many times the frame's catch-up budget ended a FixedUpdate's catch-up early ('budget': ticks left for later frames, see <see cref="NebulaConfig.WorkerCatchUpBudgetMs"/>), and every profiler section in ms per
        /// tick (see <see cref="NebulaProfiler"/>), including 'untimed', the part of the tick no section covers. After
        /// the sections comes the Unity frame itself: its average, p90 and max wall time and its split in ms per
        /// frame (see <see cref="FrameProfiler"/>); the split adds up to the average, with 'idle' the remainder.
        /// </summary>
        /// <summary>The containers pass's counts for the window, per tick, and the registry's shortcut counters (reset here).</summary>
        private string ResolveCounters(int ticks)
        {
            double t = Math.Max(1, ticks);
            var s = $"visited={_passVisited / t:0.0} due={_passDue / t:0.0} pinned={_passPinned / t:0.0} remembered={_passRemembered / t:0.0} fast={ContainerRegistry.FastResolves / t:0.0} full={ContainerRegistry.FullResolves / t:0.0} (nocur={ContainerRegistry.RefusedNoCurrent / t:0.0} frame={ContainerRegistry.RefusedFrame / t:0.0} outside={ContainerRegistry.RefusedOutside / t:0.0} neighbour={ContainerRegistry.RefusedNeighbour / t:0.0} moving={ContainerRegistry.RefusedMoving / t:0.0}) content frames={PhysicsFrames.All.Count} clones={PhysicsFrames.ClonesVisited / t:0.0} reposed={PhysicsFrames.ClonesReposed / t:0.0} boxes runtime={ContainerRegistry.Runtime.Count} dynamic={ContainerRegistry.Dynamic.Count} movingRuntime={ContainerRegistry.MovingRuntimeCount}";
            _passVisited = _passDue = _passPinned = _passRemembered = 0;
            PhysicsFrames.ClonesVisited = PhysicsFrames.ClonesReposed = 0;
            ContainerRegistry.ResetResolveCounters();
            return s;
        }

        private void ReportProfile()
        {
            if (_profileTicks == 0) return;
            float avg = (float)(_profileTotalMs / _profileTicks);
            int gc = GC.CollectionCount(0);
            int gcs = gc - _lastGcCount;
            _lastGcCount = gc;
            var frame = FrameProfiler.Take(_profileTotalMs);
            _lastFrame = frame;
            _lastFrameSplit = frame.Frames > 0 ? frame.Split() : "";
            // What the tick spent outside every section above, so the sections add up to the tick (a game's own
            // sections may nest inside 'simulate', so only Nebula's are summed).
            long accounted = ProfGhosts.Elapsed + ProfSyncTransforms.Elapsed + ProfSimulate.Elapsed + ProfRecordPose.Elapsed + ProfContainers.Elapsed + ProfBand.Elapsed + ProfInterest.Elapsed + ProfPublish.Elapsed + ProfBegin.Elapsed + ProfFrameSim.Elapsed + ProfReplicate.Elapsed;
            ProfUntimed.Elapsed = Math.Max(0L, (long)(_profileTotalMs / 1000.0 * Stopwatch.Frequency) - accounted);
            ProfUntimed.Calls = _profileTicks;
            string frameText = frame.Frames > 0 ? $" | frame avg {frame.AvgMs:0.0}ms p90 {frame.P90Ms:0.0}ms max {frame.MaxMs:0.0}ms: {_lastFrameSplit}" : "";
            string sections = NebulaProfiler.ReportAndReset(_profileTicks, out _lastProfileSections);
            NebulaLog.Info($"profile {_profileTicks} ticks/{ProfileIntervalSeconds:0}s {_profileFrames} frames avg {avg:0.0}ms max {_profileMaxMs:0.0}ms dup {_profileDuplicateTicks} skip {_profileSkippedTicks} budget {_profileBudgetCuts} noreplay {_profileReplaysWithheld} gc {gcs} auth {_authoritative.Count} ghosts {_entities.Count - _authoritative.Count} dormant {DormantCount} resolve {ResolveCounters(_profileTicks)} rpcRejected {NebulaDiagnostics.RejectedAuthorityRpcSends} mem rss={WorkerMemorySampler.Mb(_lastMemory.ResidentBytes)}MB native={WorkerMemorySampler.Mb(_lastMemory.NativeAllocatedBytes)}MB managed={WorkerMemorySampler.Mb(_lastMemory.ManagedBytes)}MB | {sections}{frameText}");
            _profileTicks = 0;
            _profileFrames = 0;
            _profileMaxMs = 0f;
            _profileTotalMs = 0;
            _profileDuplicateTicks = 0;
            _profileSkippedTicks = 0;
            _profileBudgetCuts = 0;
            _profileReplaysWithheld = 0;
        }

        // ---------------------------------------------------------------------------------------- the tick

        private void Tick(uint tick)
        {
            CurrentTick = tick;
            NetworkTime.Tick = tick;
            TickCount++;
            _costMeter.CountTick();
            float dt = NetworkTime.TickInterval;
            ProfBegin.Begin();
            // Which entities update on this tick (NetworkIdentity.UpdateInterval), decided once for every pass below,
            // and which fall asleep or wake on it (docs/server-owned-entities.md §6).
            int dormant = 0;
            long tb0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                if (e == null) continue;
                e.BeginTick(tick, dt);
                if (e.IsDormant) dormant++;
            }
            DormantCount = dormant;
            long tb1 = Stopwatch.GetTimestamp();
            UpdateInstancePreparations();
            ContainerRegistry.RefreshMovingCaches();
            long tb2 = Stopwatch.GetTimestamp();
            UpdatePortals();
            long tb3 = Stopwatch.GetTimestamp();
            // Interior colliders of every physics frame follow their sources (a ramp lowering, a door opening).
            PhysicsFrames.SyncAllContent();
            long tb4 = Stopwatch.GetTimestamp();
            ProfBEntities.Add(tb1 - tb0);
            ProfBCaches.Add(tb2 - tb1);
            ProfBPortals.Add(tb3 - tb2);
            ProfBContent.Add(tb4 - tb3);
            ProfBegin.End();

            // 1. Ghosts follow the stream they are driven by (kinematic: no solve of their own).
            ProfGhosts.Begin();
            double renderTick = tick - 1.0;
            NetworkTime.RenderTick = renderTick;
            bool anyDestroyed = false;
            foreach (var e in _entities.Values)
            {
                // An object destroyed without a despawn (it went down with a destroyed parent, say) is dropped once
                // below instead of throwing here on every tick.
                if (e == null) { anyDestroyed = true; continue; }
                if (e.HasAuthority) continue;
                using (PhysicsFrames.Enter(e)) e.RemoteTick(renderTick);
            }
            if (anyDestroyed) PurgeDestroyed();
            ProfGhosts.End();
            // Ghost colliders must be where the stream says before anyone raycasts against them this tick.
            ProfSyncTransforms.Begin();
            Physics.SyncTransforms();
            ProfSyncTransforms.End();

            // 2. Simulate what we own: carriers before their contents (by nesting depth), with the physics scene
            // brought up to date in between. A pawn standing in a ship casts against the hull's colliders, and those
            // have to be where the hull moved to this tick: otherwise the cockpit of a ship at speed sweeps through
            // the pawn a tick late and the depenetration shoves the pawn out of the ship.
            ProfSimulate.Begin();
            SimulationBatches.Deferring = true; // NEB-501: steps may be batched and flushed at the end of each depth
            try {
            // However deep the nesting goes (design D71): a constant here would tick the bottom of a deep ship
            // out of order, or - worse - in the same pass as the hull it is standing on. There cannot be more
            // distinct depths than entities, so the set we own is the bound, and the loop leaves as soon as
            // nothing deeper is left.
            for (int depth = 0; depth <= _authoritative.Count; depth++)
            {
                bool deeper = false, carrierTicked = false;
                for (int i = 0; i < _authoritative.Count; i++)
                {
                    var e = _authoritative[i];
                    int d = e.Container != null ? e.Container.NestingDepth : 0;
                    if (d > depth) { deeper = true; continue; }
                    if (d < depth) continue;
                    // Not one of its update ticks: a lighter-tier entity is left alone (docs/server-owned-entities.md D1).
                    if (!e.DueThisTick) continue;
                    var behaviours = e.Behaviours;
                    float delta = e.UpdateDelta;
                    // Two stopwatch reads per entity per tick, so what a container costs is measured rather than
                    // guessed from what is standing in it (docs/cost-telemetry.md, D5).
                    long simStart = Stopwatch.GetTimestamp();
                    // The entity's cluster is current: its frame's Root, Scene and Origin answer for it (docs/frame-clusters.md D7).
                    using var inCluster = PhysicsFrames.Enter(e);
                    for (int b = 0; b < behaviours.Length; b++)
                    {
                        // Per behaviour type, nested in 'simulate' (sim.<Type> on the profile line and in a Unity capture): what each kind of
                        // entity costs the tick, which the game's own spans do not add up to.
                        var section = SimSectionOf(behaviours[b]);
                        section.Begin();
                        try { behaviours[b].NetworkTick(tick, delta); }
                        catch (Exception ex) { NebulaLog.Error($"NetworkTick on {e} threw: {ex}"); }
                        section.End();
                    }
                    _costMeter.AddSimulation(e.Container, Stopwatch.GetTimestamp() - simStart);
                    if (e.Carried != null) carrierTicked = true;
                }
                // NEB-501: what this depth's entities batched runs now, before the scene is synced for the depth below.
                ProfBatches.Begin();
                SimulationBatches.FlushAll(tick);
                ProfBatches.End();
                if (!deeper) break;
                if (carrierTicked)
                {
                    ProfSyncTransforms.Begin();
                    Physics.SyncTransforms();
                    ProfSyncTransforms.End();
                    ProfSimulate.Elapsed -= ProfSyncTransforms.LastSpan; // counted under physics.sync, not twice
                }
            }
            } finally { SimulationBatches.Deferring = false; }
            // The game's once-per-tick work (NebulaWorker.Ticked): after every entity's NetworkTick, before the scenes step.
            if (Ticked != null)
            {
                ProfTicked.Begin();
                RaiseTicked(tick, dt);
                ProfTicked.End();
            }
            // An entity a callback moved out of its cluster's claim goes to the cluster that owns where it now is, before
            // the scenes step (docs/frame-clusters.md §8e).
            PhysicsFrames.KeepInClaims(_authoritative);
            // The same for an entity standing directly in a root container of a scope simulated in clusters (D24).
            ScopeClusters.KeepInClaims(_authoritative);
            ProfSimulate.End();
            ProfFrameSim.Begin();
            // Proxies across portals are posed before the scenes step (docs/portals.md D26), so contacts get their velocity.
            long tf0 = Stopwatch.GetTimestamp();
            if (_portalPhysics != null || Portals.All.Count > 0) PortalPhysics.Step(tick);
            long tf1 = Stopwatch.GetTimestamp();
            InstanceScenes.Simulate(dt);
            long tf2 = Stopwatch.GetTimestamp();
            // Every physics frame is its own scene, still in its own coordinates; and every frame's motion is sampled
            // once the carriers have moved this tick (docs/container-tree.md D14).
            PhysicsFrames.Simulate(dt);
            long tf3 = Stopwatch.GetTimestamp();
            PhysicsFrames.UpdateStates(tick, dt);
            // Each frame's members are grouped into clusters of things near each other, and each cluster's floating origin
            // stays near its members (docs/frame-clusters.md §3, docs/container-tree.md D19).
            PhysicsFrames.ClusterPass();
            // Each scope's root containers are grouped into clusters, each about its own origin (docs/frame-clusters.md D21).
            ScopeClusters.Tick();
            long tf4 = Stopwatch.GetTimestamp();
            ProfFPortals.Add(tf1 - tf0);
            ProfFInstances.Add(tf2 - tf1);
            ProfFFrames.Add(tf3 - tf2);
            ProfFStates.Add(tf4 - tf3);
            ProfFrameSim.End();

            // Remember where what we simulate ended up this tick, for lag-compensated hit tests and time-sensitive
            // validation (docs/state-history.md). Ghosts record themselves when the owner's stream is applied, with
            // the owner's tick, so a ghost entry is never tagged with a tick this worker invented. An identity whose
            // object was destroyed behind our back (game code, a scene unload) is dropped here rather than allowed to
            // throw: an exception at this point would skip the publish below and blind every client.
            ProfRecordPose.Begin();
            _scratchEntities.Clear(); // step 3 below reuses it for the authoritative snapshot
            foreach (var e in _entities.Values)
            {
                if (e == null) { _scratchEntities.Add(e); continue; }
                if (e.HasAuthority) e.RecordAuthoritativeState(tick);
            }
            if (_scratchEntities.Count > 0) PurgeDestroyed();
            ProfRecordPose.End();

            // 3. Container membership (with hysteresis) and authority transfers.
            ProfContainers.Begin();
            long passStart = System.Diagnostics.Stopwatch.GetTimestamp();
            long tCopy, tResolve = 0, tBoundary = 0, tLease = 0, tHandover = 0, ts;
            _scratchEntities.Clear();
            _scratchEntities.AddRange(_authoritative);
            tCopy = System.Diagnostics.Stopwatch.GetTimestamp() - passStart;
            // A fenced worker hands nothing over: its view of who owns what may be stale, and the receiver would hold
            // a copy of something that is being restored elsewhere (docs/persistence-durability.md D8).
            bool fenced = IsFenced;
            ContainerRegistry.SnapshotMovingBoxes();
            // Entities not resolved on this tick (asleep, or between their updates) are asked whether their container's
            // owner is still this worker only when an owner changed since the last pass, or a handover was left
            // waiting: most ticks they cost nothing here.
            uint ownership = ContainerRegistry.OwnershipVersion;
            bool followLeases = ownership != _followedOwnership || _followLeasesAgain;
            bool leasePending = false;
            foreach (var e in _scratchEntities)
            {
                if (!e.HasAuthority) continue; // handed over as the contents of a carrier earlier in this pass
                _passVisited++;
                // Its position is read and resolved in the simulation space of its own cluster (docs/frame-clusters.md D7).
                using var inCluster = PhysicsFrames.Enter(e);
                // Its container is resolved on its update ticks only (NetworkIdentity.UpdateInterval). In between,
                // and while it sleeps, it does not move: only the lease of the container it is in can have moved, and
                // it follows the lease (a dormant entity is handed over too, and stays asleep).
                if (!e.DueThisTick)
                {
                    if (followLeases && !fenced)
                    {
                        ts = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (FollowLease(e, tick)) leasePending = true;
                        tLease += System.Diagnostics.Stopwatch.GetTimestamp() - ts;
                    }
                    continue;
                }
                _passDue++;
                ts = System.Diagnostics.Stopwatch.GetTimestamp();
                _gameMode?.PrepareSpatialFrame(e);
                Portals.Tick(this, e);
                tBoundary += System.Diagnostics.Stopwatch.GetTimestamp() - ts;
                // A carrier never resolves into a container it carries: its own box (its origin is inside it), nor
                // the box of another carrier riding inside it, which is how two overlapping ships would each end up
                // inside the other.
                // An entity fixed to its container (FrameAttachment) keeps it, wherever its origin is: it is never
                // moved into a neighbouring container or across a frame's boundary. The owner check below still runs,
                // so it follows its container to whichever worker owns it (docs/frame-bodies.md D8).
                ts = System.Diagnostics.Stopwatch.GetTimestamp();
                if (e.ContainerPinned) _passPinned++;
                Container resolved;
                if (e.ContainerPinned) resolved = e.Container;
                else
                {
                    // An entity that has not moved since its container was resolved to the one it is in, with the same boxes registered and no
                    // carried or moving box near it, resolves to it again: Resolve is a function of the point, the current box and the boxes.
                    // At 75 players at 30 Hz the pass resolved 800 entities a tick at ~4.7 us each, most of them standing still.
                    var at = e.transform.position;
                    if (e.ResolvedIn != null && e.ResolvedIn == e.Container && e.ResolvedVersion == ContainerRegistry.TopologyVersion && e.ResolvedAt.Equals(at)
                        && !ContainerRegistry.AnyMovingBoxMightHold(at, e.Container, e.Container != null ? e.Container.InnerSpace : null))
                    {
                        resolved = e.Container;
                        _passRemembered++;
                    }
                    else
                    {
                        resolved = ContainerRegistry.Resolve(at, e.Container, Config.HandoverHysteresis, e);
                        e.ResolvedIn = resolved == e.Container ? resolved : null;
                        e.ResolvedAt = at;
                        e.ResolvedVersion = ContainerRegistry.TopologyVersion;
                    }
                }
                tResolve += System.Diagnostics.Stopwatch.GetTimestamp() - ts;
                if (resolved != e.Container)
                {
                    ts = System.Diagnostics.Stopwatch.GetTimestamp();
                    var previous = e.Container;
                    // Crossing a physics frame's boundary needs the frame's pose at this tick, which only its pose
                    // owner knows exactly: anyone else hands the entity to it, unconverted (docs/container-tree.md D15).
                    var frame = CrossedFrame(previous, resolved, out bool leaving);
                    if (frame != null && !IsPoseOwner(frame))
                    {
                        if (!fenced) HandToPoseOwner(e, frame);
                        tHandover += System.Diagnostics.Stopwatch.GetTimestamp() - ts;
                        continue;
                    }
                    if (frame != null && PhysicsFrames.Ask(e, frame.Frame, leaving, previous, resolved) != FrameCrossing.Allow) resolved = previous;
                    if (resolved != previous)
                    {
                        e.SetContainer(resolved);
                        if (frame != null)
                        {
                            FrameCrossings++;
                            NebulaLog.Debugf($"frame crossing {e} {(leaving ? "out of" : "into")} {frame.ContainerId} ({previous?.ContainerId} -> {resolved?.ContainerId})");
                        }
                        if (resolved != null && (resolved.OwnerWorkerId == WorkerId))
                        {
                            LocalHandovers++;
                            NebulaLog.Debugf($"local handover {e} {previous?.ContainerId} -> {resolved.ContainerId}");
                        }
                    }
                    tHandover += System.Diagnostics.Stopwatch.GetTimestamp() - ts;
                }
                var owner = e.Container != null ? e.Container.OwnerWorkerId : "";
                if (_crossingHold.Count > 0 && _crossingHold.TryGetValue(e.NetId, out uint holdUntil))
                {
                    // Just received for a crossing: the pose owner keeps it for a moment even if its own reading says
                    // the entity is still on the other side, so a lagging ghost pose cannot bounce it straight back.
                    if (tick < holdUntil && owner != WorkerId) continue;
                    _crossingHold.Remove(e.NetId);
                }
                if (string.IsNullOrEmpty(owner) || owner == WorkerId) continue;
                if (fenced) continue;
                if (_workerPeersById.TryGetValue(owner, out var peer) && peer.HelloReceived)
                {
                    ts = System.Diagnostics.Stopwatch.GetTimestamp();
                    TransferAuthority(e, peer);
                    tHandover += System.Diagnostics.Stopwatch.GetTimestamp() - ts;
                }
                else if (Time.unscaledTime >= _nextUnownedWarning)
                {
                    _nextUnownedWarning = Time.unscaledTime + 5f;
                    NebulaLog.Warn($"{e} is in {e.Container.ContainerId} owned by '{owner}' but that worker is not connected; keeping authority");
                }
            }
            if (followLeases)
            {
                _followedOwnership = ownership;
                _followLeasesAgain = leasePending || fenced;
            }
            ProfContainers.End();
            long passTotal = System.Diagnostics.Stopwatch.GetTimestamp() - passStart;
            ProfCCopy.Add(tCopy);
            ProfCResolve.Add(tResolve);
            ProfCBoundary.Add(tBoundary);
            ProfCLease.Add(tLease);
            ProfCHandover.Add(tHandover);
            ProfCLoop.Add(passTotal - tCopy - tResolve - tBoundary - tLease - tHandover);

            ProfReplicate.Begin();
            foreach (var e in _authoritative) e.PrepareReplication(tick, e.DueThisTick);
            // Who may see each Custom behaviour, decided before anything of this tick is written to anyone.
            EvaluateSyncAudiences(tick);
            ProfReplicate.End();

            // 4. Ghost band: create neighboring copies before an entity can cross.
            ProfBand.Begin();
            UpdateGhostBand(tick);
            if (tick % (uint)NetworkTime.TickRate == 0) ReportUnresolvedContainers(tick);
            ProfBand.End();

            // 5. Decide who hears about what (interest management), stream to the gateway(s), clear dirty state.
            ProfInterest.Begin();
            _filterWatch.Restart();
            CacheOrigin();
            UpdateInterestIndex();
            float unscaled = Time.unscaledTime;
            EvaluateWideEntities(unscaled);
            _publisher.BuildGroups(_index);
            BuildPublishMasks();
            _filterWatch.Stop();
            float filterMs = (float)_filterWatch.Elapsed.TotalMilliseconds;
            InterestFilterMs = InterestFilterMs <= 0f ? filterMs : Mathf.Lerp(InterestFilterMs, filterMs, 0.05f);
            CheckPartitionWarning(unscaled);
            ProfInterest.End();

            ProfPublish.Begin();
            PublishToGateways(tick);
            // Timed by ticks, not the wall clock: the far rate is a rate of simulation, and a stalled worker should not burst.
            PublishFar(tick / (double)NetworkTime.TickRate);
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                // A sleeping entity with nothing changed has nothing to clear; skipping it is most of what it saves here.
                if (e.IsDormant && !e.HasPendingChanges) continue;
                e.ClearDirty();
            }
            _transport.Flush();
            ProfPublish.End();
        }

        private static readonly Dictionary<Type, ProfileSection> SimSections = new Dictionary<Type, ProfileSection>();

        /// <summary>The 'sim.&lt;Type&gt;' section of a behaviour's type (one per type, made on first use).</summary>
        private static ProfileSection SimSectionOf(NetworkBehaviour behaviour)
        {
            var type = behaviour.GetType();
            if (!SimSections.TryGetValue(type, out var s)) SimSections[type] = s = NebulaProfiler.Section("sim." + type.Name);
            return s;
        }

        /// <summary>Forget identities in <see cref="_scratchEntities"/> whose objects were destroyed without a despawn.</summary>
        private void PurgeDestroyed()
        {
            _scratchIds.Clear();
            foreach (var kv in _entities) if (kv.Value == null) _scratchIds.Add(kv.Key);
            if (_scratchIds.Count > 0) NebulaLog.Warn($"{_scratchIds.Count} entity object(s) were destroyed without a despawn; forgetting them");
            foreach (var id in _scratchIds) { _entities.Remove(id); InterestRemove(id); _handedOff.Remove(id); }
            _authoritative.RemoveAll(e => e == null);
            _scratchEntities.Clear();
            _scratchIds.Clear();
        }

        // ---------------------------------------------------------------------------------------- spawning API

        /// <summary>Allocate an id and make <paramref name="identity"/> live on this worker. Call after instantiating a network prefab.</summary>
        public void Spawn(NetworkIdentity identity, Container container, ulong ownerClientId = 0)
        {
            Spawn(identity, container, ownerClientId, false);
        }

        /// <summary>
        /// Spawn a server-driven entity: one with no owning client whose <see cref="PredictedBehaviour{TInput}"/>
        /// (if any) gets its input from <c>GatherServerInput</c> on whichever worker holds authority. It ghosts and
        /// hands over like any other entity and costs nothing beyond the entity itself. The container need not be
        /// owned by this worker: the mesh hands the entity to its owner on the next tick (see <see cref="MeshReady"/>).
        /// </summary>
        public void SpawnServerDriven(NetworkIdentity identity, Container container)
        {
            Spawn(identity, container, 0, true);
        }

        private void Spawn(NetworkIdentity identity, Container container, ulong ownerClientId, bool serverDriven)
        {
            Spawn(identity, container, ownerClientId, serverDriven, 1);
        }

        /// <summary>
        /// Spawn an entity being brought back from the persistence store, at the epoch that follows the one the
        /// record was saved with, so anything still holding the old epoch is stale everywhere.
        /// </summary>
        internal void SpawnRestored(NetworkIdentity identity, Container container, PersistedEntityRecord record)
        {
            Spawn(identity, container, 0, record.ServerDriven, record.Epoch + 1);
        }

        /// <summary>
        /// The one spawn path. <paramref name="epoch"/> is 1 for a new entity and <c>record.Epoch + 1</c> for one
        /// restored from the store. An entity the game applied a record to before spawning it
        /// (<see cref="NebulaPersistence.Apply"/>) spawns at that record's epoch + 1 as well, whichever spawn call
        /// made it (<see cref="PersistentEntity.AdoptedEpoch"/>).
        /// </summary>
        private void Spawn(NetworkIdentity identity, Container container, ulong ownerClientId, bool serverDriven, uint epoch)
        {
            if (identity == null) throw new ArgumentNullException(nameof(identity));
            if (identity.IsSpawned) throw new InvalidOperationException($"{identity} is already spawned");
            if (identity.PrefabId == ushort.MaxValue && !identity.IsSceneEntity)
            {
                NebulaLog.Error($"{identity.name} has no prefab id; instantiate it through NetworkPrefabs or register the prefab in NebulaConfig");
            }
            identity.Initialize();
            identity.NetId = ((ulong)WorkerIndex << 48) | (++_nextSequence);
            identity.Epoch = epoch == 0 ? 1 : epoch;
            var persistent = identity.Persistent;
            if (persistent != null)
            {
                // A record applied before the spawn: continue its lineage, or its saves would be refused (NEB-325).
                if (persistent.AdoptedEpoch > identity.Epoch) identity.Epoch = persistent.AdoptedEpoch;
                persistent.AdoptedEpoch = 0;
            }
            identity.OwnerClientId = ownerClientId;
            identity.OwnerIdentity = ownerClientId != 0 && _playerIdentities.TryGetValue(ownerClientId, out var playerIdentity) ? playerIdentity : "";
            identity.OwnerClaims = GetPlayerClaims(ownerClientId);
            identity.OwnerIsBot = ownerClientId != 0 && _botClients.Contains(ownerClientId);
            identity.IsServerDriven = serverDriven && ownerClientId == 0;
            identity.OwnerWorkerIndex = WorkerIndex;
            identity.RecomputeCostWeight(); // once, here: never per tick (see NebulaCost)
            identity.HasAuthority = true;
            identity.SetContainer(container ?? ContainerRegistry.Find(identity.transform.position, subject: identity));
            _entities[identity.NetId] = identity;
            _authoritative.Add(identity);
            if (ownerClientId != 0) _players[ownerClientId] = identity;
            if (!identity.gameObject.activeSelf) identity.gameObject.SetActive(true);
            identity.InvokeSpawn();
            foreach (var b in identity.Behaviours) b.OnGainedAuthority();
            identity.ClearDirty();
            PhysicsIslands.CheckOnAuthority(identity);
            if (identity.Carried != null) SyncCarriedLeases();

            // Index it before announcing: which gateways hear about a spawn is decided from where it landed.
            // If passengers were already waiting for this id, their reseating is published after the announce.
            InterestAddAndAnnounce(identity, null);
            EntitySpawned?.Invoke(identity);
            if (ownerClientId != 0) NebulaLog.Info($"spawned player {identity} for client {ownerClientId} in {identity.Container?.ContainerId}");
            else NebulaLog.Debugf($"spawned {identity}");
        }

        public NetworkIdentity SpawnPrefab(GameObject prefab, Vector3 position, Quaternion rotation, Container container, ulong ownerClientId = 0)
        {
            var id = NetworkPrefabs.IdOf(prefab);
            var identity = NetworkPrefabs.Instantiate(id, position, rotation, container != null ? container.transform : null);
            Spawn(identity, container, ownerClientId);
            return identity;
        }

        /// <summary>
        /// Remove an entity from the mesh. A persistent entity (<see cref="PersistentEntity"/>) is also forgotten by
        /// the store: this is the entity ceasing to exist, not merely leaving this process. Pass
        /// <paramref name="keepPersisted"/> true when the world should keep it (a player disconnecting, a cell
        /// unloading): its record is checkpointed one last time and left in place.
        /// <para>
        /// Whatever still rides in the entity's carried container (<see cref="NetworkIdentity.Carried"/>) is put down in the container the entity
        /// was in, here and on every worker that holds a ghost of it. To take the cargo along, despawn the riders
        /// first, or empty the box around the vehicle with <see cref="EmptyContainer"/>.
        /// </para>
        /// </summary>
        public void Despawn(NetworkIdentity identity, bool keepPersisted = false) => Despawn(identity, keepPersisted, takesRiders: false);

        /// <summary>
        /// <see cref="Despawn(NetworkIdentity, bool)"/>, saying what becomes of the entities riding in its carried
        /// container. <see cref="CargoPolicy.SetDown"/> puts them down where the carrier stood, as the two-argument
        /// overload does. <see cref="CargoPolicy.Stow"/> keeps the persistent cargo aboard: each persistent rider this
        /// worker simulates (not a player's pawn) is checkpointed aboard and despawned before the carrier, so it comes
        /// back with the carrier when the carrier's record is restored. Use it to put a ship away in a hangar or an
        /// inventory with its hold full. Stowing needs <paramref name="keepPersisted"/> and a persistent carrier;
        /// without them the cargo is set down, with a warning (<c>docs/frame-bodies.md</c> D5).
        /// </summary>
        public void Despawn(NetworkIdentity identity, bool keepPersisted, CargoPolicy cargo)
        {
            if (cargo == CargoPolicy.Stow) StowCargo(identity, keepPersisted);
            Despawn(identity, keepPersisted, takesRiders: false);
        }

        /// <summary>
        /// Despawn, saved aboard, the riders <see cref="CargoPolicy.Stow"/> keeps with <paramref name="carrier"/>: a
        /// rider is stowed when this worker is its authority, it is persistent and no client owns it, and it sits
        /// directly in the box of the carrier or of a rider that is stowed itself. Riders go before their carriers.
        /// </summary>
        private void StowCargo(NetworkIdentity carrier, bool keepPersisted)
        {
            if (carrier == null || !carrier.HasAuthority || !_entities.ContainsKey(carrier.NetId)) return;
            var box = carrier.Carried;
            if (box == null || !box.IsDynamic || box.Entities.Count == 0) return;
            if (!keepPersisted || carrier.Persistent == null)
            {
                NebulaLog.Warn($"Despawn({carrier}, CargoPolicy.Stow) needs a persistent carrier despawned with keepPersisted: its cargo could never come back, so it is set down instead");
                return;
            }
            var contents = CollectCarriersFirst(box);
            try
            {
                // Forwards, carriers before their riders, to decide; backwards to despawn, riders first.
                _stowed.Clear();
                _stowed.Add(carrier);
                for (int i = 0; i < contents.Count; i++)
                {
                    var e = contents[i];
                    if (e == null || !e.IsSpawned || !e.HasAuthority || e.Persistent == null || e.OwnerClientId != 0) { contents[i] = null; continue; }
                    var c = e.Container;
                    if (c == null || !c.IsDynamic || !_stowed.Contains(c.Carrier)) { contents[i] = null; continue; }
                    _stowed.Add(e);
                }
                for (int i = contents.Count - 1; i >= 0; i--)
                    if (contents[i] != null && contents[i].IsSpawned) Despawn(contents[i], keepPersisted: true, takesRiders: false);
            }
            finally
            {
                _stowed.Clear();
                ReturnContents(contents);
            }
        }

        private readonly HashSet<NetworkIdentity> _stowed = new HashSet<NetworkIdentity>();

        /// <summary>
        /// <see cref="Despawn(NetworkIdentity, bool)"/>, telling the workers that hold a ghost of a carrier whether
        /// its riders leave with it (<see cref="EntityDespawnMsg.TakesRiders"/>): true when this worker is emptying
        /// the box the carrier is in and has already despawned its own riders aboard it.
        /// </summary>
        private void Despawn(NetworkIdentity identity, bool keepPersisted, bool takesRiders)
        {
            if (identity == null || !_entities.ContainsKey(identity.NetId)) return;
            if (!identity.HasAuthority)
            {
                NebulaLog.Warn($"Despawn({identity}) called on a ghost; only the authority can despawn");
                return;
            }
            // An abandoned entity neither saves nor deletes: its record belongs to the worker the container went to.
            if (!_abandoning) Persistence?.OnDespawning(identity, keepPersisted);
            var despawn = new EntityDespawnMsg { NetId = identity.NetId, Epoch = identity.Epoch };
            // Everyone who could know it: its region's subscribers, its owner's gateway, explicit subscribers, and
            // every link when it is global. A gateway that never heard of it simply ignores the despawn.
            // The gateways holding it in their far tier are told too (NEB-388): a despawn is also a far "gone".
            ulong despawnMask = PublishMaskOf(identity) | FarMaskOf(identity.NetId);
            _writer.Reset();
            despawn.Write(_writer, MsgId.EntityDespawn);
            SendToMask(despawnMask, Delivery.ReliableOrdered);
            var carried = identity.Carried;
            if (carried != null && carried.IsDynamic && _registered && ControlPlane.IsConnected) ControlPlane.RemoveContainer(carried.ContainerId);
            if (_ghostTargets.TryGetValue(identity.NetId, out var targets))
            {
                // A carrier leaving with its cargo tells the ghosts so, with the key its riders' records must name
                // (read after OnDespawning, whose checkpoint gives a never-saved entity its key).
                var ghostDespawn = despawn;
                if (takesRiders && carried != null)
                {
                    ghostDespawn.TakesRiders = true;
                    ghostDespawn.CarrierKey = identity.Persistent != null ? identity.Persistent.Key : "";
                }
                foreach (var workerId in targets.Keys)
                {
                    if (_workerPeersById.TryGetValue(workerId, out var p)) { _writer.Reset(); ghostDespawn.Write(_writer, MsgId.GhostDespawn); Send(p, Delivery.ReliableOrdered); }
                }
                _ghostTargets.Remove(identity.NetId);
            }
            RemoveLocal(identity);
        }

        /// <summary>A snapshot of a container's contents from the pool, safe to walk while the walk recurses.</summary>
        private List<NetworkIdentity> BorrowContents(Container box)
        {
            var list = _contentsPool.Count > 0 ? _contentsPool.Pop() : new List<NetworkIdentity>(8);
            list.Clear();
            list.AddRange(box.Entities);
            return list;
        }

        private void ReturnContents(List<NetworkIdentity> list)
        {
            list.Clear();
            _contentsPool.Push(list);
        }

        /// <summary>
        /// Put down everything still riding in an entity that is leaving the world, in the container the entity
        /// itself sat in and at the pose it is standing in right now (<c>SetContainer</c> reparents with the world
        /// position kept). A passenger survives its carrier — an always-relevant crate whose ship is destroyed is
        /// global on its own account again — and the placement it gets back is published by
        /// <see cref="InterestRemove"/>, so this has to happen first: a spawn that still named the carrier would
        /// give every gateway a container reference that no longer resolves, and <c>ScopeContainer</c> fails
        /// closed, so the gateway would cache a record no client could ever be shown (design D86).
        /// <para>
        /// Only the direct contents are reparented. Anything deeper names a carrier that is still there, so every
        /// spawn in a surviving subtree names an existing container and the carrier-first order still holds.
        /// </para>
        /// </summary>
        private void EvacuateCarried(NetworkIdentity identity)
        {
            var box = identity.Carried;
            if (box == null || box.Entities.Count == 0) return;
            var replacement = identity.Container;
            var contents = BorrowContents(box);
            try
            {
                for (int i = 0; i < contents.Count; i++)
                {
                    var inner = contents[i];
                    if (inner == null || inner == identity) continue;
                    try { inner.SetContainer(replacement); }
                    catch (Exception ex) { NebulaLog.Error($"could not put {inner} down while {identity} left the world: {ex.Message}"); }
                }
            }
            finally { ReturnContents(contents); }
        }

        private void RemoveLocal(NetworkIdentity identity)
        {
            _entities.Remove(identity.NetId);
            _authoritative.Remove(identity);
            if (identity.IsPortalGhost) { _portalGhosts.Remove(identity); _portalGhostColliders.Remove(identity.NetId); }
            EvacuateCarried(identity);
            InterestRemove(identity.NetId);
            _handedOff.Remove(identity.NetId);
            if (identity.OwnerClientId != 0 && _players.TryGetValue(identity.OwnerClientId, out var p) && p == identity) _players.Remove(identity.OwnerClientId);
            identity.InvokeDespawn();
            EntityDespawned?.Invoke(identity);
            // Out of its box's list now, not whenever the object is destroyed: a carrier despawned in the same pass
            // would otherwise set a dead rider down in the box around it, and a scope's box that still lists a
            // departed entity cannot be forgotten (ContainerRegistry.UnregisterRuntime).
            identity.SetContainer(null, reparent: false);
            if (identity.IsSceneEntity) { identity.Unbind(); return; } // the object belongs to its scene
            // Nothing else networked may go down with this object: an identity still parented under it (one that
            // EvacuateCarried did not reach) would be destroyed without a despawn and leave a dead reference here.
            StrandDescendants(identity);
            if (Application.isPlaying) Destroy(identity.gameObject);
            else DestroyImmediate(identity.gameObject); // a worker driven from edit mode (tools, tests)
        }

        private static readonly List<NetworkIdentity> _strandScratch = new List<NetworkIdentity>();

        /// <summary>Lift every other identity out of <paramref name="identity"/>'s hierarchy, keeping world poses, before the object is destroyed.</summary>
        private static void StrandDescendants(NetworkIdentity identity)
        {
            _strandScratch.Clear();
            identity.GetComponentsInChildren(true, _strandScratch);
            for (int i = 0; i < _strandScratch.Count; i++)
            {
                var e = _strandScratch[i];
                if (e == null || e == identity) continue;
                NebulaLog.Warn($"{e} was still parented under {identity} as it left the world; moved out so it is not destroyed with it");
                e.transform.SetParent(null, true);
            }
            _strandScratch.Clear();
        }

        public NetworkIdentity Find(ulong netId) => _entities.TryGetValue(netId, out var e) ? e : null;

        /// <summary>
        /// What the entity <paramref name="netId"/> looked like at server tick <paramref name="tick"/>, from this
        /// worker's own recorded history (<see cref="NetworkIdentity.StateAt"/>). Answers for anything this worker
        /// holds, authoritative or ghosted; false when it holds no copy or the tick is outside the recorded window
        /// (<see cref="NebulaConfig.StateHistoryTicks"/>). Nothing is extrapolated. See
        /// <c>docs/state-history.md</c>.
        /// </summary>
        public bool TryGetStateAt(ulong netId, uint tick, out HistoricalState state)
        {
            var e = Find(netId);
            if (e != null) return e.TryGetStateAt(tick, out state);
            state = default;
            return false;
        }

        public NetworkIdentity FindPlayer(ulong clientId) => _players.TryGetValue(clientId, out var e) ? e : null;

        /// <summary>
        /// The claims of a player's verified sign-in token that the mesh forwards (<see cref="NebulaConfig.ForwardedClaims"/>),
        /// by session id, every value a string. This worker knows them for players whose gateway claimed the session
        /// here and for players whose pawn was handed over to it; for any entity, <see cref="NetworkIdentity.OwnerClaims"/>
        /// gives its owner's. Empty, never null, for anonymous players and players this worker does not know.
        /// </summary>
        public IReadOnlyDictionary<string, string> GetPlayerClaims(ulong clientId)
        {
            if (clientId != 0 && _playerClaims.TryGetValue(clientId, out var known)) return known.Claims;
            var pawn = FindPlayer(clientId);
            return pawn != null ? pawn.OwnerClaims : PlayerClaims.Empty;
        }

        /// <summary>
        /// Remember a player's claims as of session generation <paramref name="generation"/>, unless newer ones are
        /// known. Returns the claims this worker now holds for the player.
        /// </summary>
        private IReadOnlyDictionary<string, string> RememberPlayerClaims(ulong clientId, ulong generation, IReadOnlyDictionary<string, string> claims)
        {
            claims ??= PlayerClaims.Empty;
            if (clientId == 0) return claims;
            if (_playerClaims.TryGetValue(clientId, out var known) && known.Generation > generation) return known.Claims;
            _playerClaims[clientId] = (generation, claims);
            return claims;
        }

        /// <summary>
        /// The player reconnected, possibly with a newer token: give every entity of theirs this worker simulates the
        /// claims now held, and send the change to the workers holding ghosts of them (a spawn for a known net id is
        /// an update there).
        /// </summary>
        private void RefreshOwnerClaims(ulong clientId, IReadOnlyDictionary<string, string> claims)
        {
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                if (e == null || e.OwnerClientId != clientId || PlayerClaims.SameAs(e.OwnerClaims, claims)) continue;
                e.OwnerClaims = claims;
                if (!_ghostTargets.TryGetValue(e.NetId, out var targets)) continue;
                foreach (var worker in targets.Keys)
                    if (_workerPeersById.TryGetValue(worker, out var peer) && peer.HelloReceived)
                        SendSpawn(peer, EntitySpawnMsg.From(e, _scratch), MsgId.GhostSpawn);
            }
        }

        // ---------------------------------------------------------------------------------------- ghost band

        private void UpdateGhostBand(uint tick)
        {
            ResumeInheritedGhosts();
            float now = Time.unscaledTime;
            float margin = Config.GhostBandMargin;
            // Carriers whose boxes host containers other workers lease, before anything rides on their targets below.
            // The rows are read again a few times a second as well as on every lease change, so a row the registry
            // holds for a missing parent (which changes no owner here) is seen promptly.
            if (!_hostedLeaseOwnersRead || tick - _hostedLeaseOwnersTick >= HostedLeaseRereadTicks) { RebuildHostedLeaseOwners(); _hostedLeaseOwnersRead = true; _hostedLeaseOwnersTick = tick; }
            if (margin >= 0f && _hostedLeaseOwners.Count > 0) GhostHostsToHostedLeases(now);

            // Entities in static containers first, then the contents of carriers by nesting depth: whatever is
            // inside a ship is ghosted wherever the ship is ghosted, so the neighbour holds the whole subtree warm
            // before the ship can cross, and that needs the ship's targets decided first.
            // Bounded by the set we own rather than by a constant (design D71): a shuttle nine deep must still
            // be held warm by the neighbour before the carrier it is in can cross.
            // A worker with no peer worker connected has nobody to ghost to (Ghost sends to a connected peer only): the pass, every due
            // entity's neighbours and a seam distance each, is skipped. 0.5 ms a tick at 50 players on a one-worker mesh.
            int depths = _workerPeersById.Count > 0 ? _authoritative.Count : -1;
            for (int depth = 0; depth <= depths; depth++)
            {
                bool deeper = false;
                for (int i = 0; i < _authoritative.Count; i++)
                {
                    var e = _authoritative[i];
                    var c = e.Container;
                    if (c == null) continue;
                    int d = c.NestingDepth;
                    if (d > depth) { deeper = true; continue; }
                    if (d < depth) continue;
                    // Measured on its update ticks only; the ghosts it has linger for its interval as well (below).
                    if (!e.DueThisTick) continue;
                    var pos = e.transform.position;
                    Dictionary<string, float> targets = null;
                    ContainerRegistry.NeighborsOf(c, _neighborScratch);
                    foreach (var n in _neighborScratch)
                    {
                        var owner = n.OwnerWorkerId;
                        if (string.IsNullOrEmpty(owner) || owner == WorkerId) continue;
                        if (SeamDistance(c, pos, n) > margin) continue;
                        Ghost(e, owner, ref targets, now);
                    }
                    // A body in the band of a portal face is ghosted to the worker that owns the other side, to be held there as a proxy only
                    // (docs/portals.md D29, D30). Never a neighbour in the registry's sense: the relation is the portal's.
                    if (_portalPhysics != null) GhostAcrossPortals(e, ref targets, now);
                    // A large entity is measured by its body too: ghosted wherever its extent comes within the margin
                    // of a container another worker owns, in addition to wherever its root does (docs/entity-extents.md).
                    if (e.TryGetExtentForBand(tick, out var extent)) GhostByExtent(e, c, extent, margin, ref targets, now);
                    // Inside a carrier (or a room fixed in one): follow the carrier's ghosts. Not out of a container leased in
                    // its own right in the carrier's box (a chunk of a planet's hosted ground): what stands in it follows
                    // that lease, its neighbours' band covers it, and following the planet would send the whole ground to
                    // every worker that holds a copy of the planet (NEB-400).
                    var carrierBox = CarrierBoxOf(c);
                    if (carrierBox != null && carrierBox.Carrier != null && carrierBox.CarrierNetId != e.NetId && !LeasedWithin(c, carrierBox) && _ghostTargets.TryGetValue(carrierBox.Carrier.NetId, out var carrierTargets))
                    {
                        foreach (var kv in carrierTargets) Ghost(e, kv.Key, ref targets, now);
                    }
                }
                if (!deeper) break;
            }

            // Expire ghosts that left the band a while ago, and index what is left by target worker. Indexing is
            // what keeps this pass proportional to the ghosts that exist rather than to peers x ghosts: the stream
            // loop below then walks one list per peer instead of the whole table per peer.
            foreach (var list in _ghostByWorker.Values) { list.Clear(); _ghostListPool.Push(list); }
            _ghostByWorker.Clear();
            _scratchIds.Clear();
            float linger = Config.GhostLingerSeconds;
            foreach (var kv in _ghostTargets)
            {
                var e = Find(kv.Key);
                bool authoritative = e != null && e.HasAuthority;
                _scratchStrings.Clear();
                foreach (var t in kv.Value)
                {
                    if (GhostTargetExpired(authoritative, _workerPeersById.ContainsKey(t.Key), now, t.Value, linger + UpdateSpanSeconds(e))) _scratchStrings.Add(t.Key);
                    else if (_workerPeersById.TryGetValue(t.Key, out var live) && live.HelloReceived) Index(t.Key, e);
                }
                foreach (var w in _scratchStrings)
                {
                    kv.Value.Remove(w);
                    if (authoritative && _workerPeersById.TryGetValue(w, out var p) && p.HelloReceived)
                    {
                        _writer.Reset();
                        new EntityDespawnMsg { NetId = e.NetId, Epoch = e.Epoch }.Write(_writer, MsgId.GhostDespawn);
                        Send(p, Delivery.ReliableOrdered);
                    }
                }
                _scratchStrings.Clear();
                if (kv.Value.Count == 0) _scratchIds.Add(kv.Key); // net ids, not their decimal strings
            }
            for (int i = 0; i < _scratchIds.Count; i++) _ghostTargets.Remove(_scratchIds[i]);
            _scratchIds.Clear();

            // Stream state and vars to each target worker. The sequenced batch is built in its own writer, so a
            // reliable message in the middle of it does not have to copy the batch out and back (which allocated a
            // byte[] per entity per peer per tick).
            foreach (var peer in _workerPeersById.Values)
            {
                if (!peer.HelloReceived || !_ghostByWorker.TryGetValue(peer.Id, out var targets)) continue;
                int slot = -1;
                ushort count = 0;
                for (int i = 0; i < targets.Count; i++)
                {
                    var e = targets[i];
                    if (e == null || !e.HasAuthority) continue;
                    // Variables before the state entry of the same tick: applying the entry is what makes the
                    // receiving worker record the tick in its state history (docs/state-history.md), and a
                    // [SyncHistory] variable should be snapshotted with the value this tick's stream carries, not
                    // with the previous one. On a reliable link that ordering holds; the unreliable batch travels on
                    // another channel and can still cross, which is why the bound is stated as one tick.
                    if (e.VarsDirty)
                    {
                        _scratch.Reset();
                        e.WriteVars(_scratch);
                        _writer.Reset();
                        new EntityVarsMsg { NetId = e.NetId, Epoch = e.Epoch, Vars = _scratch.ToArray() }.Write(_writer, MsgId.GhostVars);
                        Send(peer, Delivery.ReliableOrdered);
                    }
                    // Changed map entries, on the same ordered channel as the ghost spawn that carried the full copy
                    // (docs/replicated-collections.md D8).
                    if (e.MapsDirty) SendMapsDelta(e, MsgId.GhostMaps, peer);
                    if (e.HasReplicationState)
                    {
                        var entry = e.ReplicationState;
                        if (entry.Reliable)
                        {
                            _writer.Reset();
                            int one = WorldStateMsg.Begin(_writer, MsgId.GhostState, tick, WorkerIndex);
                            entry.Write(_writer);
                            WorldStateMsg.End(_writer, one, 1);
                            Send(peer, Delivery.ReliableOrdered);
                        }
                        else
                        {
                            if (slot < 0) { _ghostBatch.Reset(); slot = WorldStateMsg.Begin(_ghostBatch, MsgId.GhostState, tick, WorkerIndex); }
                            entry.Write(_ghostBatch);
                            count++;
                            if (_ghostBatch.Length + EntityStateEntry.WireSize > StateBatchBytes)
                            {
                                WorldStateMsg.End(_ghostBatch, slot, count);
                                Send(peer, Delivery.Sequenced, _ghostBatch);
                                slot = -1; count = 0;
                            }
                        }
                    }
                    if (e.HasSyncState)
                    {
                        // The keyframe decision is per tick, not per destination (SyncEverSent only advances in
                        // ClearDirty), so this peer gets the same chunks the gateways get; a ghost that joined late
                        // got its keyframe in GhostSpawn anyway.
                        SendSyncState(e, tick, MsgId.GhostSyncState, peer);
                    }
                }
                if (slot >= 0)
                {
                    WorldStateMsg.End(_ghostBatch, slot, count);
                    Send(peer, Delivery.Sequenced, _ghostBatch);
                }
            }

            GhostsHeld = _entities.Count - _authoritative.Count;

            void Index(string workerId, NetworkIdentity entity)
            {
                if (entity == null) return;
                if (!_ghostByWorker.TryGetValue(workerId, out var list))
                {
                    list = _ghostListPool.Count > 0 ? _ghostListPool.Pop() : new List<NetworkIdentity>(32);
                    _ghostByWorker[workerId] = list;
                }
                list.Add(entity);
            }
        }

        /// <summary>
        /// How far an entity at <paramref name="pos"/> (in the space it lives in) is from the seam between its container
        /// <paramref name="c"/> and <paramref name="n"/>, measured in the space <paramref name="c"/>'s box lives in: an
        /// entity inside a frame is converted out of it first, the frame around a box is a seam at the box's own surface,
        /// and a box of another space has no seam with this one (docs/container-tree.md §3).
        /// </summary>
        internal static float SeamDistance(Container c, Vector3 pos, Container n)
        {
            if (c.OwnPhysicsFrame && c.InnerSpace == c) pos = PhysicsFrames.Convert(pos, c, c.Space);
            if (n == c.Space) return -c.SignedDistance(pos);
            if (n.Space != c.Space) return float.MaxValue;
            return c.DistanceToSeam(pos, n);
        }

        /// <summary>
        /// Ghost <paramref name="e"/> to the owner of every container its extent comes within <paramref name="margin"/>
        /// of (<c>docs/entity-extents.md</c> D4): the containers next to its own, and any other the registry finds near
        /// the extent in the same scope and space, however far from the entity's own container.
        /// </summary>
        private void GhostByExtent(NetworkIdentity e, Container c, Bounds extent, float margin, ref Dictionary<string, float> targets, float now)
        {
            ExtentCornersInSpaceOf(e, c, extent, _extentCorners);
            var reach = BoundsOf(_extentCorners);
            reach.Expand(2f * margin);
            ContainerRegistry.Overlapping(reach, _extentCandidates, c.InstanceId);
            for (int i = 0; i < _neighborScratch.Count; i++)
                if (!_extentCandidates.Contains(_neighborScratch[i])) _extentCandidates.Add(_neighborScratch[i]);
            for (int i = 0; i < _extentCandidates.Count; i++)
            {
                var n = _extentCandidates[i];
                if (n == c) continue;
                var owner = n.OwnerWorkerId;
                if (string.IsNullOrEmpty(owner) || owner == WorkerId) continue;
                if (n.IsCarriedBy(e)) continue; // its own box, or a shuttle in its hangar
                if (ExtentSeamDistance(c, _extentCorners, n) > margin) continue;
                Ghost(e, owner, ref targets, now);
            }
            _extentCandidates.Clear();
        }

        /// <summary>
        /// The corners of <paramref name="e"/>'s extent in the space <paramref name="c"/>'s box lives in, where the seams
        /// of <see cref="SeamDistance"/> are measured: the entity's own simulation space, converted out of the frame
        /// when <paramref name="c"/> owns the frame the entity is in (<c>docs/entity-extents.md</c> D8).
        /// </summary>
        internal static void ExtentCornersInSpaceOf(NetworkIdentity e, Container c, Bounds extent, Vector3[] corners)
        {
            EntityExtents.Corners(e.transform.localToWorldMatrix, extent, corners);
            if (c.OwnPhysicsFrame && c.InnerSpace == c)
                for (int i = 0; i < corners.Length; i++) corners[i] = PhysicsFrames.Convert(corners[i], c, c.Space);
        }

        /// <summary>
        /// <see cref="SeamDistance"/> for an extent: how far the box spanned by <paramref name="corners"/> (in the space
        /// <paramref name="c"/>'s box lives in) is from the seam between <paramref name="c"/> and <paramref name="n"/>.
        /// For a neighbour that encloses <paramref name="c"/>, or the frame around it, the seam is <paramref name="c"/>'s
        /// own surface and the answer is how far the extent is from leaving it; for any other box it is the gap between
        /// the extent and that box. A box of another space has no seam with this one.
        /// </summary>
        internal static float ExtentSeamDistance(Container c, Vector3[] corners, Container n)
        {
            if (n == c.Space) return -c.MaxSignedDistance(corners, corners.Length);
            if (n.Space != c.Space) return float.MaxValue;
            if (n.Encloses(c)) return -c.MaxSignedDistance(corners, corners.Length);
            return n.DistanceToCorners(corners, corners.Length);
        }

        private static Bounds BoundsOf(Vector3[] points)
        {
            var b = new Bounds(points[0], Vector3.zero);
            for (int i = 1; i < points.Length; i++) b.Encapsulate(points[i]);
            return b;
        }

        /// <summary>
        /// Say, once each, what has been waiting for a container for <see cref="ContainerWaitWarnSeconds"/>: handovers in
        /// for a container that never registered here, and containers this worker leases but cannot register because
        /// their parent is not in its process. Both used to wait in silence (NEB-400). Runs once a second.
        /// </summary>
        private void ReportUnresolvedContainers(uint tick)
        {
            uint threshold = (uint)Mathf.CeilToInt(ContainerWaitWarnSeconds * NetworkTime.TickRate);
            if (_waitingSince.Count > 0)
            {
                _waitScratch.Clear();
                foreach (var kv in _waitingSince)
                {
                    if (!_pendingTransfersByCarrier.TryGetValue(kv.Key, out var waiting) || waiting.Count == 0) { _waitScratch.Add(kv.Key); continue; }
                    if (tick - kv.Value < threshold || !_waitReported.Add(kv.Key)) continue;
                    NebulaLog.Warn($"{waiting.Count} handover(s) in, the first #{waiting[0].Msg.Entity.NetId} <- {waiting[0].From?.Id}, have waited {(tick - kv.Value) / (float)NetworkTime.TickRate:0} s for container {kv.Key}: {WhyUnresolved(kv.Key)}");
                }
                for (int i = 0; i < _waitScratch.Count; i++) { _waitingSince.Remove(_waitScratch[i]); _waitReported.Remove(_waitScratch[i]); }
                _waitScratch.Clear();
            }
            if (ContainerRegistry.PendingRuntimeCount == 0 && _heldLeaseSince.Count == 0) return;
            _scratchIds.Clear();
            foreach (ulong id in _heldLeaseSince.Keys) _scratchIds.Add(id);
            for (int i = 0; i < _scratchIds.Count; i++)
                if (!ContainerRegistry.TryGetHeldParent(_scratchIds[i], out _)) { _heldLeaseSince.Remove(_scratchIds[i]); _heldLeaseReported.Remove(_scratchIds[i]); }
            _scratchIds.Clear();
            if (ControlPlane == null) return;
            foreach (ulong id in ContainerRegistry.PendingRuntimeIds)
            {
                if (!_heldLeaseSince.TryGetValue(id, out uint since))
                {
                    var lease = ControlPlane.FindLease(ContainerRegistry.RuntimeContainerId(id));
                    if (lease != null && lease.WorkerId == WorkerId && LeaseState.IsOwning(lease.State)) _heldLeaseSince[id] = tick;
                    continue;
                }
                if (tick - since < threshold || !_heldLeaseReported.Add(id)) continue;
                NebulaLog.Warn($"{WorkerId} leases {ContainerRegistry.RuntimeContainerId(id)} but has not been able to register it for {(tick - since) / (float)NetworkTime.TickRate:0} s: {WhyUnresolved(ContainerRef.Runtime(id))}");
            }
        }

        /// <summary>Why a container is not resolvable here, for <see cref="ReportUnresolvedContainers"/>.</summary>
        private string WhyUnresolved(ContainerRef container)
        {
            if (container.IsDynamic)
                return $"the carrier #{container.NetId} whose box it is was never sent to {WorkerId}";
            if (container.IsRuntime && ContainerRegistry.TryGetHeldParent(container.RuntimeId, out string parent))
                return ContainerRegistry.IsDynamicId(parent)
                    ? $"its row names parent {parent}, the box of carrier #{ContainerRegistry.CarrierNetIdOf(parent)}, which {WorkerId} holds no copy of"
                    : $"its row names parent {parent}, which is not registered on {WorkerId}";
            if (container.IsRuntime) return $"{WorkerId} has no lease row for it";
            return "it is not registered here";
        }

        /// <summary>
        /// Give every worker that leases a container in a carrier's box a copy of the carrier (<c>docs/container-tree.md</c>
        /// D22): it simulates that container in the carrier's frame, and cannot even register the container until the
        /// carrier's box is in its process, so a handover into it would wait for ever. The copy is kept for as long as the
        /// lease is, however far the worker's other containers are from the carrier (NEB-400).
        /// </summary>
        private void GhostHostsToHostedLeases(float now)
        {
            foreach (var kv in _hostedLeaseOwners)
            {
                var carrier = Find(ContainerRegistry.CarrierNetIdOf(kv.Key));
                if (carrier == null || !carrier.HasAuthority || carrier.Carried == null || carrier.Carried.ContainerId != kv.Key) continue;
                Dictionary<string, float> targets = null;
                for (int i = 0; i < kv.Value.Count; i++) Ghost(carrier, kv.Value[i], ref targets, now);
            }
        }

        /// <summary>Whether a container from <paramref name="c"/> up to (not including) <paramref name="carrierBox"/> is leased in its own right.</summary>
        internal static bool LeasedWithin(Container c, Container carrierBox)
        {
            int hops = 0;
            for (var x = c; x != null && x != carrierBox && hops <= ContainerRegistry.ChainBound; x = x.FixedParent, hops++)
                if (x.IsLeased) return true;
            return false;
        }

        /// <summary>The nearest carried box at or above <paramref name="c"/> through fixed parents: the ship a room is fixed in.</summary>
        internal static Container CarrierBoxOf(Container c)
        {
            int hops = 0;
            for (var x = c; x != null && hops <= ContainerRegistry.ChainBound; x = x.FixedParent, hops++)
                if (x.IsDynamic) return x;
            return null;
        }

        /// <summary>
        /// The seconds between two band checks of <paramref name="e"/> beyond one tick: an entity checked only every
        /// <see cref="NetworkIdentity.UpdateInterval"/> ticks refreshes its ghosts' band timestamps that much less
        /// often, so their linger is lengthened by as much, or a slow entity's ghost would lapse between two checks.
        /// </summary>
        internal static float UpdateSpanSeconds(NetworkIdentity e)
        {
            if (e == null) return 0f;
            // A sleeping entity is not measured at all, and keeps the ghosts it had: its neighbours still hold it
            // where it rests (docs/server-owned-entities.md §6). They go if it is handed away or the peer is lost.
            if (e.IsDormant) return float.PositiveInfinity;
            return e.UpdateInterval > 1 ? (e.UpdateInterval - 1) * NetworkTime.TickInterval : 0f;
        }

        /// <summary>
        /// Hand <paramref name="e"/> to the owner of the container it is in, if that is another worker: what the
        /// container pass does for an entity it does not resolve on this tick, one between its updates or asleep, so
        /// it still follows a lease that moved (a rebalance, a drained worker). A crossing just received is held here
        /// as it is in the full pass.
        /// </summary>
        /// <returns>True when the entity belongs to another worker but could not be handed to it yet (the peer is
        /// not connected, or a crossing just received is held): the next tick asks again.</returns>
        private bool FollowLease(NetworkIdentity e, uint tick)
        {
            var c = e.Container;
            if (c == null) return false;
            var owner = c.OwnerWorkerId;
            if (string.IsNullOrEmpty(owner) || owner == WorkerId) return false;
            if (_crossingHold.Count > 0 && _crossingHold.TryGetValue(e.NetId, out uint holdUntil) && tick < holdUntil) return true;
            if (!_workerPeersById.TryGetValue(owner, out var peer) || !peer.HelloReceived) return true;
            TransferAuthority(e, peer);
            return false;
        }

        /// <summary><see cref="ContainerRegistry.OwnershipVersion"/> as the last lease-following pass saw it.</summary>
        private uint _followedOwnership;
        /// <summary>A handover the last lease-following pass could not make yet: ask again next tick.</summary>
        private bool _followLeasesAgain;

        /// <summary>
        /// Whether a ghost target has lapsed: the entity is not ours any more, the peer holding it is gone, or it
        /// has been out of the band for longer than the linger. Pure, so the bookkeeping is testable without a mesh.
        /// </summary>
        internal static bool GhostTargetExpired(bool authoritative, bool peerKnown, float now, float lastSeen, float lingerSeconds) =>
            !authoritative || !peerKnown || now - lastSeen > lingerSeconds;

        /// <summary>Make sure <paramref name="owner"/> holds a ghost of <paramref name="e"/> and refresh its band timestamp.</summary>
        private void Ghost(NetworkIdentity e, string owner, ref Dictionary<string, float> targets, float now, bool viaPortal = false)
        {
            if (!_workerPeersById.TryGetValue(owner, out var peer) || !peer.HelloReceived) return;
            if (targets == null && !_ghostTargets.TryGetValue(e.NetId, out targets))
            {
                targets = new Dictionary<string, float>();
                _ghostTargets[e.NetId] = targets;
            }
            if (!targets.ContainsKey(owner))
            {
                var spawn = EntitySpawnMsg.From(e, _scratch);
                if (viaPortal) spawn.Flags |= EntityFlags.PortalGhost;
                SendSpawn(peer, spawn, MsgId.GhostSpawn);
                GhostsSent++;
                NebulaLog.Debugf($"ghost {e} -> {owner}{(viaPortal ? " (across a portal)" : "")}");
            }
            targets[owner] = now;
        }

        /// <summary>
        /// Refresh the band timestamp of every inherited ghost target we already have an entry for, so the first
        /// <see cref="UpdateGhostBand"/> after a handover cannot expire (and immediately re-create) a copy the
        /// neighbor never lost. Targets we have no entry for are left alone: <see cref="ResumeInheritedGhosts"/>
        /// creates them, and creating one here would suppress the snapshot spawn that opens the new owner's stream.
        /// </summary>
        private void SeedInheritedTargets(ulong netId, HashSet<string> inherited, float now)
        {
            if (inherited == null || inherited.Count == 0) return;
            if (!_ghostTargets.TryGetValue(netId, out var targets)) return;
            foreach (var worker in inherited) if (targets.ContainsKey(worker)) targets[worker] = now;
        }

        private void ResumeInheritedGhosts()
        {
            if (_inheritedGhosts.Count == 0) return;
            _resumeCompleted.Clear();
            float now = Time.unscaledTime;
            foreach (var pending in _inheritedGhosts)
            {
                var entity = Find(pending.Key);
                if (entity == null || !entity.HasAuthority) { _resumeCompleted.Add(pending.Key); continue; }
                Dictionary<string, float> targets = null;
                foreach (var peer in _workerPeersById.Values)
                    if (peer.HelloReceived && pending.Value.Remove(peer.Id)) Ghost(entity, peer.Id, ref targets, now);
                if (pending.Value.Count == 0) _resumeCompleted.Add(pending.Key);
            }
            for (int i = 0; i < _resumeCompleted.Count; i++) _inheritedGhosts.Remove(_resumeCompleted[i]);
            _resumeCompleted.Clear();
        }

        // ---------------------------------------------------------------------------------------- handover

        /// <summary>Members of cohesion groups still to hand to the same target this handoff (<see cref="CollectCohesionMembers"/>).</summary>
        private readonly List<NetworkIdentity> _cohesionPending = new List<NetworkIdentity>();
        /// <summary>Groups already expanded this handoff, so a group is collected once however many members move.</summary>
        private readonly HashSet<uint> _cohesionExpanded = new HashSet<uint>();
        /// <summary>True while the queue is being drained, so a member's own transfer does not start a second drain.</summary>
        private bool _cohesionDraining;

        /// <summary>
        /// Record everything that will follow <paramref name="carrier"/> to the new owner: its authoritative
        /// contents, to any depth, unless an interior is pinned to a worker of its own — those stay here, are
        /// really orphaned by the handoff, and get their own placement back like any other survivor. The walk
        /// mirrors the transfer's own recursion exactly, so the set is what actually leaves.
        /// </summary>
        private void CollectHandoverFollowers(NetworkIdentity carrier)
        {
            var box = carrier.Carried;
            if (box == null || box.Entities.Count == 0 || box.IsPinned) return;
            for (int i = 0; i < box.Entities.Count; i++)
            {
                var inner = box.Entities[i];
                if (inner == null || !inner.HasAuthority || !_handover.Add(inner.NetId)) continue;
                CollectHandoverFollowers(inner);
            }
        }

        /// <summary>
        /// Hand one entity, and everything riding in it, to <paramref name="target"/>.
        /// <para>
        /// Taking this entity out of the interest index is not an orphaning when its passengers are coming too:
        /// they are still aboard and follow on the same ordered stream, so the set they are in keeps
        /// <see cref="InterestRemove"/> from publishing their own placement in between (design D85). The set is
        /// held by a scope frame rather than by a counter the happy path decrements, because persistence, a
        /// subscriber of <see cref="AuthorityHandedOff"/> and a nested transfer can all throw: a depth left
        /// standing would make the <i>next</i> top-level handoff skip its own collection and republish its
        /// passengers as orphans that never existed (design D87). The exception itself is not swallowed.
        /// </para>
        /// </summary>
        private void TransferAuthority(NetworkIdentity e, Peer target)
        {
            bool outermost = _handover.Depth == 0 && !_cohesionDraining;
            try
            {
                // Collect before authority changes, and keep collection and the first transfer inside cleanup:
                // persistence or a handoff subscriber may throw before the queue starts draining.
                if (e.CohesionGroup != 0 && _cohesionExpanded.Add(e.CohesionGroup)) CollectCohesionMembers(e, target);
                using (var frame = _handover.Begin())
                {
                    if (frame.IsOutermost) CollectHandoverFollowers(e);
                    TransferAuthorityInScope(e, target);
                }
                // A queued carrier opens its own handover scope so its passengers are collected too.
                if (!outermost) return;
                _cohesionDraining = true;
                // Grows while it is walked: a member of one group may belong to another that is expanded in turn.
                for (int i = 0; i < _cohesionPending.Count; i++)
                {
                    var member = _cohesionPending[i];
                    if (member != null && member.HasAuthority) TransferAuthority(member, target);
                }
            }
            finally
            {
                if (outermost)
                {
                    _cohesionDraining = false;
                    _cohesionPending.Clear();
                    _cohesionExpanded.Clear();
                }
            }
        }

        /// <summary>
        /// Queue the other members of <paramref name="e"/>'s cohesion group that this worker owns, so they leave with
        /// it. A member this worker holds only as a ghost cannot be included: the group is about to be split across
        /// two workers, which is a reported failure of the transfer and never a silent split
        /// (<see cref="NebulaDiagnostics.SplitCohesionGroups"/>, <c>docs/cohesion-hints.md</c> D4). The transfer
        /// itself still goes ahead: refusing it would strand the entity in a container this worker no longer leases.
        /// </summary>
        private void CollectCohesionMembers(NetworkIdentity e, Peer target)
        {
            var members = CohesionGroups.Members(e.CohesionGroup);
            string foreign = null;
            int split = 0;
            for (int i = 0; i < members.Count; i++)
            {
                var member = members[i];
                if (member == null || member == e) continue;
                // The group table is process-wide, so in a test mesh that runs two workers in one process it also
                // holds the other worker's copies. This worker only ever deals with the copy it knows under that
                // net id; in a live mesh, which has one copy per process, the check always passes.
                if (Find(member.NetId) != member) continue;
                if (member.HasAuthority && _authoritative.Contains(member))
                {
                    if (!_cohesionPending.Contains(member)) _cohesionPending.Add(member);
                    continue;
                }
                // A ghost whose owner is the worker the entity is going to is not a split: the group is meeting up.
                if (member.OwnerWorkerIndex == target.Index) continue;
                split++;
                if (foreign == null) foreign = member.ToString();
            }
            if (split == 0) return;
            NebulaDiagnostics.SplitCohesionGroups++;
            NebulaLog.Warn($"cohesion group {e.CohesionGroup} cannot be handed over as a unit: {e} leaves, but {split} member(s) of the group are not owned here (for example {foreign}). The group is split across workers until they meet again; keep a group inside one worker's containers or use a container hold (https://nebula.1by3.co/docs/guides/cohesion).");
        }

        /// <summary>One transfer's work, always inside the handover scope <see cref="TransferAuthority"/> opened.</summary>
        private void TransferAuthorityInScope(NetworkIdentity e, Peer target)
        {
            // A persistent entity is checkpointed one last time while this worker is still its authority.
            Persistence?.OnHandoverOut(e);
            // Create a ghost if the neighboring worker has not seen this entity yet.
            if (!_ghostTargets.TryGetValue(e.NetId, out var targets) || !targets.ContainsKey(target.Id))
            {
                SendSpawn(target, EntitySpawnMsg.From(e, _scratch), MsgId.GhostSpawn);
            }
            _ghostTargets.Remove(e.NetId);

            uint newEpoch = e.Epoch + 1;
            var entity = EntitySpawnMsg.From(e, _scratch);
            entity.Epoch = newEpoch;
            entity.OwnerWorkerIndex = (ushort)target.Index;
            var ghostWorkers = targets != null ? new List<string>(targets.Keys) : new List<string>();
            if (_inheritedGhosts.TryGetValue(e.NetId, out var stillPending))
            {
                foreach (var worker in stillPending) if (!ghostWorkers.Contains(worker)) ghostWorkers.Add(worker);
                _inheritedGhosts.Remove(e.NetId);
            }
            if (!ghostWorkers.Contains(WorkerId)) ghostWorkers.Add(WorkerId);
            byte[] pending = Array.Empty<byte>();
            if (e.Predicted != null)
            {
                _scratch.Reset();
                e.Predicted.WritePendingInputs(_scratch);
                pending = _scratch.ToArray();
            }
            _scratch.Reset();
            using (PhysicsFrames.Enter(e)) e.WriteHandoverState(_scratch);
            var handoverState = _scratch.ToArray();
            // Gateways that follow this entity by name or by session must not lose it when it changes worker: they
            // ride along in the transfer so the new owner announces to them, and they are redirected from here so
            // they link the new owner before the old link goes quiet (design §5).
            ulong followMask = StickyMask(e);
            var transfer = new AuthorityTransferMsg
            {
                Entity = entity,
                NewEpoch = newEpoch,
                PendingInputs = pending,
                HandoverState = handoverState,
                GhostWorkers = ghostWorkers.ToArray(),
                InterestGateways = InterestGatewayKeys(followMask),
                Crossing = e == _crossingEntity,
                // The next authority updates it as often as this one did (docs/server-owned-entities.md D1), and
                // keeps it asleep if it sleeps here (§6).
                UpdateInterval = (byte)e.UpdateInterval,
                Dormancy = (e.DormantForHandover ? AuthorityTransferMsg.DormancyFlags.Dormant : 0)
                           | (e.DormantForHandover && e.WakesOnInterestForHandover ? AuthorityTransferMsg.DormancyFlags.WakesOnInterest : 0),
                SleepWhenUnobserved = e.SleepWhenUnobserved,
            };
            if (e.ExtentChangedAtRuntime)
            {
                // A runtime extent (a structure edited since it spawned) is the next authority's to measure by; an
                // authored one comes with its own copy of the prefab (docs/entity-extents.md D6).
                e.TryGetExtent(out var extent);
                transfer.CarriesExtent = true;
                transfer.ExtentSource = e.ExtentSource;
                transfer.ExtentCenter = extent.center;
                transfer.ExtentSize = extent.size;
            }
            if (e.OwnerClientId != 0 && _sessions.TryGet(e.OwnerClientId, out var session))
            {
                transfer.SessionGeneration = session.Generation;
                transfer.SessionGateway = session.Gateway;
                // A pawn whose player is gone keeps its countdown across the handover, or the next worker would
                // take the player for connected and keep the pawn, and the chunk it stands in, forever.
                transfer.SessionOrphan = session.Orphan;
                transfer.SessionReclaimRemaining = (float)PlayerSessions.ReclaimRemaining(session, Time.unscaledTime, Config.SessionReclaimSeconds);
            }
            _writer.Reset();
            transfer.Write(_writer);
            Send(target, Delivery.ReliableOrdered);
            SendRedirect(e, (ushort)target.Index, followMask);
            InterestRemove(e.NetId);

            // Become the ghost. The object stays; its transform will now be driven by the new owner's stream.
            e.Epoch = newEpoch;
            e.OwnerWorkerIndex = (ushort)target.Index;
            _authoritative.Remove(e);
            e.SetAuthority(false);
            EnsureInterpolator(e).Push(CurrentTick, e.Container, e.LocalPosition, e.LocalRotation, e.Motion.Velocity);
            SetGhostPhysics(e, true);
            _handedOff[e.NetId] = target.Id;
            HandoversOut++;
            AuthorityHandedOff?.Invoke(e, target.Id);
            NebulaLog.Info($"handover OUT {e} -> {target.Id} (epoch {newEpoch}, tick {CurrentTick})");

            // A carrier takes its contents with it, in the same tick and on the same ordered channel, so the
            // receiver applies the ship before the passengers and nobody aboard is ever simulated apart from it.
            // Unless the interior is pinned to a worker of its own: then the contents stay where the lease says.
            var carried = e.Carried;
            if (carried != null && carried.Entities.Count > 0 && !carried.IsPinned)
            {
                var contents = BorrowContents(carried);
                // A nested transfer that throws must still give the snapshot back, or a deep ship that fails
                // once leaks one list per level for the lifetime of the worker.
                try
                {
                    for (int i = 0; i < contents.Count; i++)
                        if (contents[i] != null && contents[i].HasAuthority) TransferAuthority(contents[i], target);
                }
                finally { ReturnContents(contents); }
            }
        }

        private void OnAuthorityTransfer(Peer from, AuthorityTransferMsg msg)
        {
            var e = Find(msg.Entity.NetId);
            if (e == null && msg.Entity.SceneId != 0 && SceneEntities.Find(msg.Entity.SceneId) == null)
            {
                // The lease that sent this also made the streamer load the cell; the object arrives shortly.
                _pendingSceneTransfers[msg.Entity.SceneId] = new PendingTransfer { From = from, Msg = msg };
                _pendingSceneGhosts.Remove(msg.Entity.SceneId);
                NebulaLog.Info($"handover IN  scene entity {msg.Entity.SceneId} #{msg.Entity.NetId} <- {from.Id} waits for its cell");
                return;
            }
            if (e == null && msg.Entity.Container.MayArriveLater && ContainerRegistry.Resolve(msg.Entity.Container) == null)
            {
                Pend(_pendingTransfersByCarrier, msg.Entity.Container, new PendingTransfer { From = from, Msg = msg });
                if (!_waitingSince.ContainsKey(msg.Entity.Container)) _waitingSince[msg.Entity.Container] = CurrentTick;
                NebulaLog.Info($"handover IN  #{msg.Entity.NetId} <- {from.Id} waits for container {msg.Entity.Container}");
                return;
            }
            if (e == null) e = InstantiateGhost(msg.Entity);
            if (e == null) return;
            if (msg.NewEpoch < e.Epoch || (msg.NewEpoch == e.Epoch && e.HasAuthority))
            {
                NebulaLog.Warn($"stale authority transfer for {e} (epoch {msg.NewEpoch} <= {e.Epoch}); ignored");
                return;
            }
            ApplySpawnData(e, msg.Entity, msg.NewEpoch);
            if (e.Predicted != null && msg.PendingInputs != null && msg.PendingInputs.Length > 0)
            {
                _reader.Set(new ArraySegment<byte>(msg.PendingInputs));
                e.Predicted.ReadPendingInputs(_reader);
            }
            if (msg.CarriesExtent) e.ApplyCarriedExtent(msg.ExtentSource, new Bounds(msg.ExtentCenter, msg.ExtentSize));
            // Its update interval comes with it, and its first tick here is an update tick whatever the phase was.
            e.UpdateInterval = msg.UpdateInterval == 0 ? 1 : msg.UpdateInterval;
            e.ResetUpdatePhase();
            e.ApplyCarriedDormancy((msg.Dormancy & AuthorityTransferMsg.DormancyFlags.Dormant) != 0,
                (msg.Dormancy & AuthorityTransferMsg.DormancyFlags.WakesOnInterest) != 0, msg.SleepWhenUnobserved);
            if (msg.HandoverState != null && msg.HandoverState.Length > 0)
            {
                _reader.Set(new ArraySegment<byte>(msg.HandoverState));
                using (PhysicsFrames.Enter(e)) e.ReadHandoverState(_reader);
            }
            e.OwnerWorkerIndex = WorkerIndex;
            e.Interpolator?.Clear();
            SetGhostPhysics(e, false);
            _handedOff.Remove(e.NetId);
            if (msg.Crossing) _crossingHold[e.NetId] = CurrentTick + (uint)CrossingHoldTicks;
            if (!_authoritative.Contains(e)) _authoritative.Add(e);
            if (e.OwnerClientId != 0)
            {
                _players[e.OwnerClientId] = e;
                // The session came with the pawn: the owner's gateway is trusted here from the first input. A session
                // waiting for a reclaim keeps waiting, for the time it had left, unless all it lost was the old
                // worker's link to a gateway this worker still has.
                var orphan = msg.SessionOrphan;
                if (orphan == PlayerSessions.OrphanKind.GatewayLost && IsGatewayLinked(msg.SessionGateway)) orphan = PlayerSessions.OrphanKind.None;
                _sessions.Adopt(e.OwnerClientId, msg.SessionGeneration, msg.SessionGateway, orphan, msg.SessionReclaimRemaining,
                    Time.unscaledTime, Config.SessionReclaimSeconds);
                // The player comes with the pawn: what they are and hold is known here from now on, so entities this
                // worker spawns for them later get the same identity and claims. A reclaim this worker heard before
                // the handover arrived is newer than what the sender knew, and wins.
                if (!string.IsNullOrEmpty(e.OwnerIdentity)) _playerIdentities[e.OwnerClientId] = e.OwnerIdentity;
                e.OwnerClaims = RememberPlayerClaims(e.OwnerClientId, msg.SessionGeneration, e.OwnerClaims);
                if (_sessions.TryGet(e.OwnerClientId, out var adopted) && adopted.Orphaned)
                    NebulaLog.Info($"session {e.OwnerClientId} came with {e} waiting for a reclaim; the pawn is kept for " +
                                   $"{PlayerSessions.ReclaimRemaining(adopted, Time.unscaledTime, Config.SessionReclaimSeconds):0.#} s more");
            }
            e.SetAuthority(true);
            PhysicsIslands.CheckOnAuthority(e);
            // The owner's connection as this worker sees it: a drop or a return the previous owner did not hear of is
            // this worker's to report. Before the inherited ghosts are resumed, so the spawns that open them carry it,
            // and the gateways hear of it in the announcement at the end.
            SyncOwnerConnected(e, announce: false);
            // Inherit the previous owner's subscribers. The new owner opens each ordered stream with a snapshot,
            // including for motionless entities that will never emit another pose update.
            if (msg.GhostWorkers != null)
            {
                var inherited = new HashSet<string>();
                foreach (var worker in msg.GhostWorkers)
                    if (worker != WorkerId) inherited.Add(worker);
                // Seed the band bookkeeping with a fresh timestamp before anything can expire it: without this the
                // first UpdateGhostBand after a handover could find an entity with no (or a stale) target time,
                // despawn the neighbour's ghost and immediately respawn it - a one-tick hole in a copy the
                // neighbour is about to need.
                SeedInheritedTargets(e.NetId, inherited, Time.unscaledTime);
                _inheritedGhosts[e.NetId] = inherited;
                ResumeInheritedGhosts();
            }
            HandoversIn++;
            AuthorityReceived?.Invoke(e, from.Id);
            NebulaLog.Info($"handover IN  {e} <- {from.Id} (epoch {msg.NewEpoch}, tick {CurrentTick})");
            if (e.Carried != null) SyncCarriedLeases();

            // Tell the gateways that want it that we own it now (a spawn for a known id is an update): the ones
            // subscribing the region it landed in, the ones following it by name or session here, and the ones the
            // previous owner said were following it. Not every gateway, as before v17.
            InterestAddAndAnnounce(e, msg.InterestGateways);
        }

        /// <summary>Fallback for a bare Rigidbody with no <see cref="NetworkRigidbody"/> (which does this itself, plus velocity).</summary>
        private void SetGhostPhysics(NetworkIdentity e, bool ghost)
        {
            // A ghost held across a portal is no body here; once it is this worker's own it is one again.
            if (!ghost && e.IsPortalGhost) ReleaseFromPortalProxy(e);
            if (e.GetComponent<NetworkRigidbody>() != null) return;
            var rb = e.GetComponent<Rigidbody>();
            if (rb != null) rb.isKinematic = ghost;
        }

        private static RemoteInterpolator EnsureInterpolator(NetworkIdentity e)
        {
            if (e.Interpolator == null)
            {
                e.Interpolator = e.GetComponent<RemoteInterpolator>() ?? e.gameObject.AddComponent<RemoteInterpolator>();
            }
            return e.Interpolator;
        }

        // ---------------------------------------------------------------------------------------- ghosts (receiving)

        private static void Pend<T>(Dictionary<ContainerRef, List<T>> pending, ContainerRef container, T item)
        {
            if (!pending.TryGetValue(container, out var list)) pending[container] = list = new List<T>();
            list.Add(item);
        }

        /// <summary>A carrier's or a runtime container is resolvable now: apply the ghosts and handovers that were waiting for it.</summary>
        /// <summary>
        /// A runtime container's lease row is gone and the box is about to be forgotten here. Its owner emptied it
        /// first (<see cref="ReleaseRuntimeContainer"/>), so a persistent entity this worker is still authoritative
        /// for inside it was never checkpointed with the box: it is about to be moved into whatever box is nearest and
        /// live on. That is only possible when the owner released the box while the entity's authority was on
        /// another worker (a handover in flight, or a peer that never connected). Said loudly, because it is the
        /// one way an entity survives its box's release, and a later restore of that box would find its old record.
        /// </summary>
        private void OnRuntimeUnregistering(Container container)
        {
            if (container == null || container.OwnerWorkerId == WorkerId) return;
            for (int i = 0; i < container.Entities.Count; i++)
            {
                var e = container.Entities[i];
                if (e == null || !e.IsSpawned || !e.HasAuthority || e.Persistent == null) continue;
                NebulaLog.Warn($"{e} ({e.Persistent.Key}) is authoritative here but filed in {container.ContainerId}, which {container.OwnerWorkerId} released; it was not checkpointed with the box and moves to the nearest container instead");
            }
        }

        /// <summary>
        /// A carrier this worker simulates switched its box on or off while it lived (<see cref="NetworkIdentity.SetCarriedActive"/>):
        /// the box's lease row appears or goes, as it would have at the spawn or the despawn.
        /// </summary>
        private void OnCarriedActivationChanged(NetworkIdentity identity, Container box, bool active)
        {
            if (identity == null || !identity.HasAuthority || !ReferenceEquals(Find(identity.NetId), identity)) return;
            if (!_registered || !ControlPlane.IsConnected) return;
            if (active) SyncCarriedLeases();
            else ControlPlane.RemoveContainer(box.ContainerId);
        }

        private void OnLateContainerRegistered(Container container)
        {
            var key = container.Ref;
            if (_pendingGhostsByCarrier.TryGetValue(key, out var ghosts))
            {
                _pendingGhostsByCarrier.Remove(key);
                foreach (var msg in ghosts) OnGhostSpawn(null, msg);
            }
            if (_pendingTransfersByCarrier.TryGetValue(key, out var transfers))
            {
                _pendingTransfersByCarrier.Remove(key);
                if (_waitingSince.TryGetValue(key, out uint since) && _waitReported.Remove(key))
                    NebulaLog.Info($"container {container.ContainerId} registered after {(CurrentTick - since) / (float)NetworkTime.TickRate:0.0} s; {transfers.Count} handover(s) waiting for it go ahead");
                _waitingSince.Remove(key);
                foreach (var t in transfers) OnAuthorityTransfer(t.From, t.Msg);
            }
        }

        private NetworkIdentity InstantiateGhost(EntitySpawnMsg msg)
        {
            var container = ContainerRegistry.Resolve(msg.Container);
            if (container == null && msg.Container.MayArriveLater)
            {
                Pend(_pendingGhostsByCarrier, msg.Container, msg);
                return null;
            }
            var identity = msg.SceneId != 0
                ? BindSceneEntity(msg)
                : NetworkPrefabs.Instantiate(msg.PrefabId, Vector3.zero, Quaternion.identity, container != null ? container.transform : null);
            if (identity == null) return null;
            identity.NetId = msg.NetId;
            identity.HasAuthority = false;
            ApplySpawnData(identity, msg, msg.Epoch);
            EnsureInterpolator(identity).Push(CurrentTick, identity.Container, identity.LocalPosition, identity.LocalRotation, identity.Motion.Velocity);
            SetGhostPhysics(identity, true);
            if ((msg.Flags & EntityFlags.PortalGhost) != 0) HoldAsPortalProxy(identity);
            _entities[identity.NetId] = identity;
            if (msg.OwnerClientId != 0 && !_players.ContainsKey(msg.OwnerClientId)) _players[msg.OwnerClientId] = identity;
            identity.gameObject.SetActive(true);
            identity.InvokeSpawn();
            identity.ClearDirty();
            EntitySpawned?.Invoke(identity);
            return identity;
        }

        private void ApplySpawnData(NetworkIdentity e, EntitySpawnMsg msg, uint epoch)
        {
            e.Epoch = epoch;
            e.OwnerClientId = msg.OwnerClientId;
            // The driver travels with a driven entity: the worker that takes it runs the same driver's input (D5).
            e.DriverClientId = msg.OwnerClientId == 0 ? msg.DriverClientId : 0;
            e.OwnerIdentity = msg.OwnerIdentity ?? "";
            e.OwnerClaims = msg.OwnerClientId != 0 && msg.OwnerClaims != null ? msg.OwnerClaims : PlayerClaims.Empty;
            e.OwnerIsBot = (msg.Flags & EntityFlags.OwnerIsBot) != 0;
            e.IsServerDriven = (msg.Flags & EntityFlags.ServerDriven) != 0;
            e.SetOwnerConnected((msg.Flags & EntityFlags.OwnerDisconnected) == 0);
            e.OwnerWorkerIndex = msg.OwnerWorkerIndex;
            // The cohesion group travels with the entity, so this worker expands the same group the previous owner
            // did when it hands the entity on (docs/cohesion-hints.md, D3).
            e.JoinCohesionGroup(msg.CohesionGroup);
            // So does its audience state: the generation never goes back, and a new authority starts from the
            // member sets its predecessor chose (docs/sync-audience.md D7).
            e.ApplyCarriedAudience(msg.AudienceGeneration, msg.Audience);
            // The cost weight travels with the entity, so a boss costs the same on the worker it hands over to
            // (docs/cost-telemetry.md, D4). Zero is valid; a negative value means the field was absent.
            if (msg.CostWeight >= 0f) e.ApplyCarriedCostWeight(msg.CostWeight);
            // And its relevance priority, so the next authority announces it to gateways with the same one.
            e.ApplyCarriedPriority(RelevanceTiers.PriorityOf(msg.InterestFlags));
            var container = ContainerRegistry.Resolve(msg.Container);
            if (container == null && msg.Container.MayArriveLater)
            {
                // Its container is not here (yet): keep the pose in the container we last knew, rather than a wrong one.
                NebulaLog.Warn($"{e}: spawn data names container {msg.Container}, unknown here; keeping its current container");
                container = e.Container;
            }
            e.SetContainer(container);
            e.SetLocalPose(container, msg.LocalPosition, msg.LocalRotation);
            e.transform.localScale = msg.LocalScale;
            e.HasStateTick = false;
            e.Motion.Velocity = msg.Velocity;
            if (msg.Vars != null && msg.Vars.Length > 0)
            {
                _reader.Set(new ArraySegment<byte>(msg.Vars));
                e.ReadVars(_reader);
            }
            e.ReadMaps(msg.Maps);
            if (msg.State != null && msg.State.Length > 0)
            {
                _reader.Set(new ArraySegment<byte>(msg.State));
                e.ReadSyncState(_reader, 0, e.Container);
            }
            e.ClearDirty();
        }

        private void OnGhostSpawn(Peer from, EntitySpawnMsg msg)
        {
            var e = Find(msg.NetId);
            if (e == null)
            {
                InstantiateGhost(msg);
                return;
            }
            if (e.HasAuthority)
            {
                if (msg.Epoch > e.Epoch)
                {
                    NebulaLog.Warn($"{(from != null ? from.Id : "a peer")} claims {e} at epoch {msg.Epoch} > ours {e.Epoch}; yielding authority");
                    _authoritative.Remove(e);
                    InterestRemove(e.NetId);
                    e.SetAuthority(false);
                    SetGhostPhysics(e, true);
                }
                else return;
            }
            if (msg.Epoch < e.Epoch) return;
            ApplySpawnData(e, msg, msg.Epoch);
            EnsureInterpolator(e).Push(CurrentTick, e.Container, e.LocalPosition, e.LocalRotation, e.Motion.Velocity);
        }

        private void OnGhostState(Peer from, NetworkReader r)
        {
            WorldStateMsg.ReadHeader(r, out uint tick, out ushort workerIndex, out ushort count);
            for (int i = 0; i < count; i++)
            {
                var entry = EntityStateEntry.Read(r);
                var e = Find(entry.NetId);
                if (e == null || e.HasAuthority || entry.Epoch < e.Epoch) continue;
                e.ReceiveState(tick, workerIndex, entry);
            }
        }

        /// <summary>
        /// One EntitySyncMsg per delivery class that has chunks due this tick. Deltas ride the behavior's own channel;
        /// keyframes are decided per tick inside <see cref="NetworkIdentity.WriteSyncState"/>, so calling this once
        /// per destination in the same tick sends every destination the same chunks.
        /// </summary>
        private void SendSyncState(NetworkIdentity e, uint tick, MsgId id, Peer to)
        {
            // A gateway is never sent a WorkersOnly chunk: nothing past it may have one (docs/sync-audience.md D2).
            bool forGateway = id == MsgId.EntityState;
            for (int d = 0; d < 2; d++)
            {
                var delivery = d == 0 ? Delivery.ReliableOrdered : Delivery.Sequenced;
                _scratch.Reset();
                if (e.WriteSyncState(_scratch, tick, delivery, forGateway) == 0) continue;
                _writer.Reset();
                new EntitySyncMsg
                {
                    NetId = e.NetId,
                    Epoch = e.Epoch,
                    Tick = tick,
                    Container = e.ContainerRef,
                    Reliable = delivery == Delivery.ReliableOrdered,
                    Chunks = _scratch.ToArray(),
                    // Only entities with a restricted audience pay the four bytes (docs/sync-audience.md D6).
                    AudienceGeneration = e.HasRestrictedAudience ? e.SyncAudienceGeneration : 0,
                }.Write(_writer, id);
                _costMeter.AddReplication(e.Container, _writer.Length); // once per destination: this is what it costs
                Send(to, delivery);
            }
        }

        private readonly List<ulong> _audienceScratch = new List<ulong>();

        /// <summary>
        /// Evaluate the due <see cref="SyncAudience.Custom"/> audiences of everything this worker simulates. The
        /// candidates are the pawns this worker holds, simulated or ghosted (<see cref="_players"/>), which is every
        /// client near enough to interact with anything here. Nothing is asked for an entity without a Custom
        /// behaviour, and a behaviour is asked only when it is due (docs/sync-audience.md D5).
        /// </summary>
        private void EvaluateSyncAudiences(uint tick)
        {
            // Perf: the candidates of an entity are the pawns within one cell of it (NebulaConfig.SyncAudienceCellMetres) in its own
            // space, plus every pawn in another space (aboard a ship: few, and their distance needs the full conversion anyway).
            // Evaluating every pawn for every crate and pouch cost a worker players x items predicate calls: 3.3 ms a tick at 75 players.
            bool bucketed = false;
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                if (e == null || !e.HasCustomAudience || !e.AnyAudienceDue(tick)) continue;
                if (!bucketed) { BucketPlayersForAudiences(); bucketed = true; }
                GatherAudienceCandidates(e, _audienceCandidates);
                e.EvaluateSyncAudiences(tick, _audienceCandidates, _audienceScratch);
            }
        }

        private sealed class AudienceSpace
        {
            public readonly List<KeyValuePair<ulong, NetworkIdentity>> All = new List<KeyValuePair<ulong, NetworkIdentity>>();
            public readonly Dictionary<long, List<KeyValuePair<ulong, NetworkIdentity>>> Cells = new Dictionary<long, List<KeyValuePair<ulong, NetworkIdentity>>>();
        }

        private readonly Dictionary<Container, AudienceSpace> _audienceSpaces = new Dictionary<Container, AudienceSpace>();
        private AudienceSpace _audienceRootSpace;
        private readonly List<KeyValuePair<ulong, NetworkIdentity>> _audienceCandidates = new List<KeyValuePair<ulong, NetworkIdentity>>();
        private readonly Stack<List<KeyValuePair<ulong, NetworkIdentity>>> _audienceListPool = new Stack<List<KeyValuePair<ulong, NetworkIdentity>>>();

        private float AudienceCell => Config != null && Config.SyncAudienceCellMetres > 0f ? Config.SyncAudienceCellMetres : 64f;

        private static long AudienceCellKey(Vector3 p, float cell)
        {
            long x = (long)Math.Floor(p.x / cell), y = (long)Math.Floor(p.y / cell), z = (long)Math.Floor(p.z / cell);
            return ((x & 0x1FFFFF) << 42) | ((y & 0x1FFFFF) << 21) | (z & 0x1FFFFF);
        }

        private AudienceSpace SpaceBucket(Container space)
        {
            if (space == null)
            {
                _audienceRootSpace ??= new AudienceSpace();
                return _audienceRootSpace;
            }
            if (!_audienceSpaces.TryGetValue(space, out var s)) _audienceSpaces[space] = s = new AudienceSpace();
            return s;
        }

        private void BucketPlayersForAudiences()
        {
            _audienceTrees.Clear();
            foreach (var s in _audienceSpaces.Values) ResetSpace(s);
            if (_audienceRootSpace != null) ResetSpace(_audienceRootSpace);
            float cell = AudienceCell;
            foreach (var kv in _players)
            {
                if (kv.Key == 0 || kv.Value == null) continue;
                var s = SpaceBucket(kv.Value.Space);
                s.All.Add(kv);
                long key = AudienceCellKey(kv.Value.transform.position, cell);
                if (!s.Cells.TryGetValue(key, out var list)) s.Cells[key] = list = _audienceListPool.Count > 0 ? _audienceListPool.Pop() : new List<KeyValuePair<ulong, NetworkIdentity>>();
                list.Add(kv);
            }
        }

        private void ResetSpace(AudienceSpace s)
        {
            s.All.Clear();
            foreach (var list in s.Cells.Values) { list.Clear(); _audienceListPool.Push(list); }
            s.Cells.Clear();
        }

        private void GatherAudienceCandidates(NetworkIdentity e, List<KeyValuePair<ulong, NetworkIdentity>> into)
        {
            into.Clear();
            var own = e.Space;
            var ownBucket = own == null ? _audienceRootSpace : (_audienceSpaces.TryGetValue(own, out var sb) ? sb : null);
            if (ownBucket != null && ownBucket.Cells.Count > 0)
            {
                float cell = AudienceCell;
                var p = e.transform.position;
                long cx = (long)Math.Floor(p.x / cell), cy = (long)Math.Floor(p.y / cell), cz = (long)Math.Floor(p.z / cell);
                for (long dx = -1; dx <= 1; dx++)
                    for (long dy = -1; dy <= 1; dy++)
                        for (long dz = -1; dz <= 1; dz++)
                        {
                            long key = (((cx + dx) & 0x1FFFFF) << 42) | (((cy + dy) & 0x1FFFFF) << 21) | ((cz + dz) & 0x1FFFFF);
                            if (ownBucket.Cells.TryGetValue(key, out var list)) into.AddRange(list);
                        }
            }
            // Pawns in another space (aboard a carrier, or on the ground while this entity rides one): the predicate converts their place itself.
            // Perf: not those of an unrelated frame tree of the same scope (another planet, a ship out in space far from this entity's): every
            // crate on one planet asked every player on the other planets, with the dear cross-space conversion each time (replicate 0.8 -> 4.7 ms
            // a tick from 50 to 125 players over four planets). A frame tree is the outermost framed container a space hangs under; two trees
            // whose outer boxes come within AudienceTreeSlack of each other (a ship beside a station) still see each other's pawns, and a pawn
            // of another scope is always a candidate, as before.
            var ownTree = AudienceTreeOf(own);
            if (_audienceRootSpace != null && own != null) into.AddRange(_audienceRootSpace.All);
            foreach (var kv in _audienceSpaces)
            {
                if (kv.Key == own) continue;
                var tree = AudienceTreeOf(kv.Key);
                if (tree == ownTree || ownTree == null || tree == null || TreesNear(ownTree, tree)) { into.AddRange(kv.Value.All); continue; }
                var list = kv.Value.All;
                for (int i = 0; i < list.Count; i++) if (list[i].Value != null && list[i].Value.InstanceId != e.InstanceId) into.Add(list[i]);
            }
        }

        /// <summary>Metres two frame trees' outer boxes may be apart and still share audiences (rounding of large coordinates included).</summary>
        private const float AudienceTreeSlack = 512f;

        private readonly Dictionary<Container, Container> _audienceTrees = new Dictionary<Container, Container>();

        /// <summary>The outermost framed container <paramref name="space"/> hangs under (itself when it is outermost); null for the scope's own space. Cached for the tick's audiences.</summary>
        private Container AudienceTreeOf(Container space)
        {
            if (space == null) return null;
            if (_audienceTrees.TryGetValue(space, out var tree)) return tree;
            tree = space;
            int hops = 0;
            for (var s = space.Space; s != null && hops <= ContainerRegistry.ChainBound; s = s.Space, hops++) tree = s;
            _audienceTrees[space] = tree;
            return tree;
        }

        private static bool TreesNear(Container a, Container b)
        {
            var ba = a.WorldBounds;
            ba.Expand(2f * AudienceTreeSlack);
            return ba.Intersects(b.WorldBounds);
        }

        private void OnGhostSyncState(Peer from, EntitySyncMsg msg)
        {
            var e = Find(msg.NetId);
            if (e == null || e.HasAuthority || msg.Epoch < e.Epoch) return;
            _reader.Set(new ArraySegment<byte>(msg.Chunks));
            e.ReadSyncState(_reader, msg.Tick, ContainerRegistry.Resolve(msg.Container) ?? e.Container);
        }

        private void OnGhostVars(Peer from, EntityVarsMsg msg)
        {
            var e = Find(msg.NetId);
            if (e == null || e.HasAuthority || msg.Epoch < e.Epoch) return;
            _reader.Set(new ArraySegment<byte>(msg.Vars));
            e.ReadVars(_reader);
            e.ClearDirty();
        }

        private void OnGhostMaps(Peer from, EntityMapsMsg msg)
        {
            var e = Find(msg.NetId);
            if (e == null)
            {
                PatchPendingGhostMaps(msg);
                return;
            }
            if (e.HasAuthority || msg.Epoch < e.Epoch) return;
            e.ReadMaps(msg.Maps);
            e.ClearDirty();
        }

        /// <summary>
        /// A ghost spawn waiting for its carrier or its scene cell keeps a full copy of the maps; a delta for it is
        /// folded into that copy, since it will not be sent again (docs/replicated-collections.md D8).
        /// </summary>
        private void PatchPendingGhostMaps(EntityMapsMsg msg)
        {
            foreach (var list in _pendingGhostsByCarrier.Values)
                for (int i = 0; i < list.Count; i++)
                    if (list[i].NetId == msg.NetId && msg.Epoch >= list[i].Epoch) { var held = list[i]; held.Maps = NetworkMapCache.Fold(held.Maps, msg.Maps); list[i] = held; }
            uint sceneId = 0;
            foreach (var kv in _pendingSceneGhosts) if (kv.Value.NetId == msg.NetId && msg.Epoch >= kv.Value.Epoch) { sceneId = kv.Key; break; }
            if (sceneId == 0) return;
            var scene = _pendingSceneGhosts[sceneId];
            scene.Maps = NetworkMapCache.Fold(scene.Maps, msg.Maps);
            _pendingSceneGhosts[sceneId] = scene;
        }

        /// <summary>Send an entity's changed map entries to one peer.</summary>
        private void SendMapsDelta(NetworkIdentity e, MsgId id, Peer peer)
        {
            _scratch.Reset();
            if (e.WriteMapsDelta(_scratch) == 0) return;
            _writer.Reset();
            new EntityMapsMsg { NetId = e.NetId, Epoch = e.Epoch, Maps = _scratch.ToArray() }.Write(_writer, id);
            Send(peer, Delivery.ReliableOrdered);
        }

        private void OnGhostDespawn(Peer from, EntityDespawnMsg msg)
        {
            _pendingGhostsByCarrier.Remove(ContainerRef.Dynamic(msg.NetId));
            _pendingTransfersByCarrier.Remove(ContainerRef.Dynamic(msg.NetId));
            _waitingSince.Remove(ContainerRef.Dynamic(msg.NetId));
            _waitReported.Remove(ContainerRef.Dynamic(msg.NetId));
            var e = Find(msg.NetId);
            if (e == null) { DropPendingScene(msg.NetId); return; }
            if (e.HasAuthority || msg.Epoch < e.Epoch) return;
            if (msg.TakesRiders) TakeRidersWith(e, msg.CarrierKey);
            RemoveLocal(e);
        }

        /// <summary>
        /// A carrier this worker holds as a ghost left the world with its cargo: its owner emptied the box the
        /// carrier was in (a chunk retired, a scope part checkpointed) and despawned its own riders first. The
        /// riders this worker owns aboard go the same way, at every depth, riders before their carriers, so none
        /// is set down in a box that is being unloaded, and each persistent one is saved aboard the carrier
        /// (<c>docs/dynamic-worlds.md</c>, "Retiring a chunk under a carrier", D5).
        /// </summary>
        private void TakeRidersWith(NetworkIdentity carrier, string carrierKey)
        {
            var box = carrier.Carried;
            if (box == null || box.Entities.Count == 0) return;
            // A ghost does not know its entity's key. Without the owner's, a rider's record would name a key made up
            // here, and the carrier's restore would never bring the rider back.
            var pe = carrier.Persistent;
            if (pe != null && !string.IsNullOrEmpty(carrierKey) && !pe.HasBeenSaved) pe.Key = carrierKey;
            EmptyContainer(box);
        }

        // ---------------------------------------------------------------------------------------- gateway traffic

        /// <summary>
        /// Send this tick's state to the gateways, filtered by interest. Entities are grouped by the
        /// exact set of gateways that hear about them, each group's batches are written once and sent to every
        /// gateway in that set, and netvars, sync state and owner state use the same mask lookup: the work is
        /// O(entities + batches × subscribers) rather than O(entities × gateways). Nothing here allocates.
        /// </summary>
        private void PublishToGateways(uint tick)
        {
            if (_gateways.Count == 0) return;
            for (int d = 0; d < 2; d++)
            {
                bool reliable = d == 1;
                var delivery = reliable ? Delivery.ReliableOrdered : Delivery.Sequenced;
                GroupDirtyByMask(reliable);
                for (int m = 0; m < _maskOrder.Count; m++)
                {
                    ulong mask = _maskOrder[m];
                    var group = _byMask[mask];
                    int slot = -1;
                    ushort count = 0;
                    for (int i = 0; i < group.Count; i++)
                    {
                        var e = group[i];
                        if (slot < 0) { _writer.Reset(); slot = WorldStateMsg.Begin(_writer, MsgId.WorldState, tick, WorkerIndex); }
                        e.ReplicationState.Write(_writer);
                        count++;
                        CountEntry(e, mask);
                        if (_writer.Length + EntityStateEntry.WireSize > StateBatchBytes)
                        {
                            WorldStateMsg.End(_writer, slot, count);
                            SendToMask(mask, delivery);
                            slot = -1; count = 0;
                        }
                    }
                    if (slot >= 0)
                    {
                        WorldStateMsg.End(_writer, slot, count);
                        SendToMask(mask, delivery);
                    }
                }
            }
            ReleaseMaskLists();

            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                // A sleeping entity sends only what the game changed on it while it sleeps, to whoever watches it now.
                if (e.IsDormant && !e.HasPendingChanges) continue;
                ulong mask = e.IsDormant ? PublishMaskOf(e) : MaskOfEntity(e.NetId);
                if (e.RelevanceDirty || e.DriverDirty)
                {
                    // Its priority or its driver changed: the gateways that have it take the new one from a fresh
                    // spawn, which they apply in place (docs/server-owned-entities.md D3, docs/driven-vehicles.md D3).
                    e.RelevanceDirty = false;
                    e.DriverDirty = false;
                    SendSpawnToMask(e, mask);
                }
                if (e.VarsDirty && (mask != 0 || _unmaskedGateways.Count > 0))
                {
                    _scratch.Reset();
                    e.WriteVars(_scratch);
                    _writer.Reset();
                    new EntityVarsMsg { NetId = e.NetId, Epoch = e.Epoch, Vars = _scratch.ToArray() }.Write(_writer, MsgId.EntityVars);
                    _costMeter.AddReplication(e.Container, (long)_writer.Length * SubscriberCount(mask));
                    SendToMask(mask, Delivery.ReliableOrdered);
                }
                if (e.MapsDirty && (mask != 0 || _unmaskedGateways.Count > 0))
                {
                    // Only the entries that changed; the gateway keeps the rest for late joiners (docs/replicated-collections.md D6).
                    _scratch.Reset();
                    if (e.WriteMapsDelta(_scratch) > 0)
                    {
                        _writer.Reset();
                        new EntityMapsMsg { NetId = e.NetId, Epoch = e.Epoch, Maps = _scratch.ToArray() }.Write(_writer, MsgId.EntityMaps);
                        _costMeter.AddReplication(e.Container, (long)_writer.Length * SubscriberCount(mask));
                        SendToMask(mask, Delivery.ReliableOrdered);
                    }
                }
                if (e.AudienceChangedThisTick && (mask != 0 || _unmaskedGateways.Count > 0))
                {
                    // Reliable and ahead of this tick's chunks, so the gateway filters them by the new sets. A gateway
                    // that subscribes later gets the sets in the entity's spawn.
                    _scratch.Reset();
                    e.WriteAudienceSets(_scratch);
                    _writer.Reset();
                    new SyncAudienceMsg { NetId = e.NetId, Epoch = e.Epoch, Generation = e.SyncAudienceGeneration, Sets = _scratch.ToArray() }.Write(_writer);
                    _costMeter.AddReplication(e.Container, (long)_writer.Length * SubscriberCount(mask));
                    SendToMask(mask, Delivery.ReliableOrdered);
                }
                if (e.HasSyncState)
                {
                    // The keyframe decision is per tick, not per destination, so every gateway in the mask gets the
                    // same chunks; a gateway that has just subscribed got its keyframe in the spawn.
                    for (int bit = 0; bit < RegionPublisher.MaxGateways && mask != 0; bit++)
                        if ((mask & (1UL << bit)) != 0 && _gatewayBits[bit] != null) SendSyncState(e, tick, MsgId.EntityState, _gatewayBits[bit]);
                    for (int u = 0; u < _unmaskedGateways.Count; u++) SendSyncState(e, tick, MsgId.EntityState, _unmaskedGateways[u]);
                }
                // Every tick, even when the owner's input for it had not arrived and the last one was repeated: the
                // owner must still see what the worker actually simulated, and the lead report is what lets it fix
                // late inputs. (Sending only on consumed ticks left a late owner blind until it got lucky.)
                // The client in control: a pawn's owner, or a driven entity's driver (docs/driven-vehicles.md D2).
                ulong controller = e.OwnerClientId != 0 ? e.OwnerClientId : e.DriverClientId;
                if (controller != 0 && e.Predicted != null)
                {
                    // Owner state is for one client, so it goes to that client's gateway only. A driver whose session
                    // this worker does not know (its pawn lives on another worker) is reached through every gateway
                    // linked here: only the one that has that client passes it on.
                    var session = SessionGatewayOf(controller);
                    if (session == null && (e.OwnerClientId != 0 || _gateways.Count == 0)) continue;
                    _scratch.Reset();
                    e.Predicted.WriteOwnerState(_scratch);
                    _writer.Reset();
                    uint droppedFrom = 0, droppedTo = 0;
                    bool dropped = (Config == null || Config.ReportDroppedTicks) && e.Predicted.TryGetDroppedTicks(tick, out droppedFrom, out droppedTo); // NEB-484
                    new OwnerStateMsg
                    {
                        NetId = e.NetId,
                        Epoch = e.Epoch,
                        Tick = tick,
                        LastInputTick = e.Predicted.LastProcessedInputTick,
                        InputLead = e.Predicted.TakeInputLead(),
                        OwnerClientId = controller,
                        Container = e.ContainerRef,
                        State = _scratch.ToArray(),
                        Events = e.Predicted.TakeServerEventsForReport(),
                        DroppedFrom = dropped ? droppedFrom : 0,
                        DroppedTo = dropped ? droppedTo : 0,
                    }.Write(_writer);
                    // Owner state has exactly one destination client, so it is the gateway's relay cost rather
                    // than replication: it grows with players in the container, not with entities in it.
                    _costMeter.AddGateway(e.Container, _writer.Length);
                    if (session != null) Send(session, Delivery.Sequenced);
                    else for (int g = 0; g < _gateways.Count; g++) Send(_gateways[g], Delivery.Sequenced);
                }
            }
        }

        private void OnSpawnPlayer(Peer gateway, SpawnPlayerMsg msg)
        {
            if (_heldKicks.Count > 0 && RefuseKickedClaim(gateway, msg)) return;
            var claim = _sessions.Register(msg.ClientId, msg.Generation, gateway.Key, out string lostBy);
            if (claim == PlayerSessions.Claim.Stale)
            {
                NebulaLog.Warn($"stale claim of session {msg.ClientId} by gateway {gateway.Id} (generation {msg.Generation}); ignored");
                return;
            }
            if (claim == PlayerSessions.Claim.Reclaimed)
            {
                NebulaLog.Info($"session {msg.ClientId} '{msg.Name}' now speaks through gateway {gateway.Id}");
                // The gateway that held it may still have the old link open (the player connected again elsewhere
                // instead of leaving first): it has to let that client go, and must not despawn the pawn.
                if (lostBy.Length > 0 && lostBy != gateway.Key) EndSessionOnGateway(lostBy, msg.ClientId, msg.Generation, SingleSessionReason);
            }
            if (msg.IsBot) _botClients.Add(msg.ClientId); else _botClients.Remove(msg.ClientId);
            if (!string.IsNullOrEmpty(msg.Identity)) _playerIdentities[msg.ClientId] = msg.Identity; else _playerIdentities.Remove(msg.ClientId);
            var claims = RememberPlayerClaims(msg.ClientId, msg.Generation, msg.Claims);
            RefreshOwnerClaims(msg.ClientId, claims);
            if (_players.TryGetValue(msg.ClientId, out var existing) && existing != null)
            {
                if (existing.HasAuthority)
                {
                    // The player is back within the grace (or was never away): tell the game and every copy.
                    SyncOwnerConnected(existing);
                    // Re-announce; the gateway may have lost track of it.
                    SendSpawn(gateway, EntitySpawnMsg.From(existing, _scratch, forGateway: true), MsgId.EntitySpawn);
                    // A new connection for the same session: what it is in the audience of starts from a fresh
                    // keyframe this tick, not only from the gateway's cached one (docs/sync-audience.md D8).
                    for (int i = 0; i < _authoritative.Count; i++) _authoritative[i].ForceAudienceKeyframes(msg.ClientId);
                    return;
                }
            }
            var container = ContainerRegistry.Resolve(msg.Container)
                ?? (ContainerRegistry.Count > 0 ? ContainerRegistry.All[0] : ContainerRegistry.Runtime.Count > 0 ? ContainerRegistry.Runtime[0] : null);
            if (_gameMode == null || container == null)
            {
                NebulaLog.Error($"cannot spawn player {msg.ClientId}: gameMode={(_gameMode != null)} container={container}");
                return;
            }
            if (claim == PlayerSessions.Claim.Repeat && _pendingPlayerSpawns.ContainsKey(msg.ClientId)) return;
            var pending = new object();
            _pendingPlayerSpawns[msg.ClientId] = pending;
            _gameMode.BeginSpawnPlayer(this, new PlayerInfo(msg.ClientId, msg.Name, msg.Identity, msg.IsBot, claims), container,
                create => CompletePlayerSpawn(msg.ClientId, pending, container, create));
        }

        private void CompletePlayerSpawn(ulong clientId, object pending, Container container, Func<NetworkIdentity> create)
        {
            if (this == null || !_pendingPlayerSpawns.TryGetValue(clientId, out var current) || current != pending) return;
            _pendingPlayerSpawns.Remove(clientId);
            if (!_sessions.TryGet(clientId, out var session) || session.Orphaned) return;
            var identity = create?.Invoke();
            if (identity == null) NebulaLog.Error($"game mode returned no entity for client {clientId}");
            else if (!identity.IsSpawned) Spawn(identity, identity.GetComponentInParent<Container>() ?? container, clientId);
            else if (identity.OwnerClientId != clientId) NebulaLog.Error($"game mode spawned {identity} but not for client {clientId}");
        }

        private void OnDespawnPlayer(Peer gateway, DespawnPlayerMsg msg)
        {
            // A goodbye or a kick ends the session; a lost link only releases it for the reclaim grace.
            bool current = msg.EndNow ? _sessions.End(msg.ClientId, msg.Generation, Time.unscaledTime) : _sessions.Release(msg.ClientId, msg.Generation, Time.unscaledTime);
            if (!current)
            {
                NebulaLog.Info($"stale despawn of session {msg.ClientId} from gateway {gateway.Id} (generation {msg.Generation}); the session moved on");
                return;
            }
            _pendingPlayerSpawns.Remove(msg.ClientId);
            var e = FindPlayer(msg.ClientId);
            if (e == null || !e.HasAuthority)
            {
                _playerIdentities.Remove(msg.ClientId);
                _playerClaims.Remove(msg.ClientId);
                if (e != null && _handedOff.TryGetValue(e.NetId, out var to) && _workerPeersById.TryGetValue(to, out var peer))
                {
                    _sessions.Remove(msg.ClientId);
                    _writer.Reset();
                    msg.Write(_writer);
                    Send(peer, Delivery.ReliableOrdered);
                    return;
                }
                // Not ours, and not handed on by us: the pawn may be on its way here (the gateway followed the
                // redirect before the handover arrived), or still being created. The release is kept for the grace,
                // and an end at least as long (PlayerSessions.EndedWithoutPawnSeconds), so the handover cannot undo
                // it; ExpireSessions forgets it if nothing arrives, and removes a pawn that arrives for an ended session.
                return;
            }
            if (msg.EndNow)
            {
                // The player left on purpose: nobody is coming back for this pawn.
                NebulaLog.Info($"session {msg.ClientId} ended (the player left or was removed); despawning {e}");
                DespawnPlayer(msg.ClientId);
                return;
            }
            // The pawn stays for the reclaim grace (SessionReclaimSeconds): the player may be reconnecting, here or
            // through another gateway. ExpireSessions despawns it when nobody came back.
            if (Config.SessionReclaimSeconds <= 0) DespawnPlayer(msg.ClientId);
            else SyncOwnerConnected(e);
        }

        /// <summary>
        /// Bring a pawn's <see cref="NetworkIdentity.IsOwnerConnected"/> in line with its session on this worker and,
        /// when it changes, tell every copy (the gateways that hear of the pawn, the workers holding a ghost) and the
        /// game (<see cref="NebulaGameMode.OnPlayerDisconnected"/>, <see cref="NebulaGameMode.OnPlayerReconnected"/>).
        /// Only the worker that owns the pawn decides. A session that ended on purpose is not a disconnection: the
        /// pawn is removed on the next pass without the hook. <paramref name="announce"/> false leaves the gateways'
        /// announcement to the caller (a handover announces the pawn anyway); ghost workers are told either way.
        /// </summary>
        private void SyncOwnerConnected(NetworkIdentity e, bool announce = true)
        {
            if (e == null || !e.HasAuthority || e.OwnerClientId == 0) return;
            bool orphaned = _sessions.TryGet(e.OwnerClientId, out var session) && session.Orphaned;
            if (orphaned && session.Ended) return;
            bool connected = !orphaned;
            if (e.IsOwnerConnected == connected) return;
            e.SetOwnerConnected(connected);
            NebulaLog.Info($"session {e.OwnerClientId}: player {(connected ? "reconnected to" : "disconnected from")} {e}");
            if (announce) AnnounceOwnerConnection(e);
            else AnnounceOwnerConnectionToGhosts(e);
            try
            {
                if (connected) _gameMode?.OnPlayerReconnected(this, e);
                else _gameMode?.OnPlayerDisconnected(this, e);
            }
            catch (Exception ex) { NebulaLog.Error($"{(connected ? "OnPlayerReconnected" : "OnPlayerDisconnected")} threw for {e}: {ex}"); }
        }

        /// <summary><see cref="SyncOwnerConnected"/> for every pawn this worker owns: a gateway's link came or went.</summary>
        private void SyncOwnersConnected()
        {
            _ownerSyncScratch.Clear();
            foreach (var e in _players.Values) if (e != null && e.HasAuthority) _ownerSyncScratch.Add(e);
            for (int i = 0; i < _ownerSyncScratch.Count; i++) SyncOwnerConnected(_ownerSyncScratch[i]);
            _ownerSyncScratch.Clear();
        }

        private readonly List<NetworkIdentity> _ownerSyncScratch = new List<NetworkIdentity>();

        /// <summary>
        /// Announce the pawn again, in place, so every copy reads the new <see cref="EntityFlags.OwnerDisconnected"/>:
        /// the gateways that hear of it relay it to their clients, and each ghost worker applies it to its ghost.
        /// </summary>
        private void AnnounceOwnerConnection(NetworkIdentity e)
        {
            SendSpawnToMask(e, PublishMaskOf(e));
            AnnounceOwnerConnectionToGhosts(e);
        }

        /// <summary>The ghost half of <see cref="AnnounceOwnerConnection"/>: a GhostSpawn, in place, to every worker holding a ghost.</summary>
        private void AnnounceOwnerConnectionToGhosts(NetworkIdentity e)
        {
            if (!_ghostTargets.TryGetValue(e.NetId, out var targets) || targets.Count == 0) return;
            foreach (var target in targets.Keys)
                if (_workerPeersById.TryGetValue(target, out var peer)) SendSpawn(peer, EntitySpawnMsg.From(e, _scratch), MsgId.GhostSpawn);
        }

        /// <summary>
        /// Remove a player from the game: the client is told why (<paramref name="code"/>, a number of the game's own
        /// that Nebula passes through unchanged, and <paramref name="reason"/>, fit to show the player), its link is
        /// closed, and the session ends at once, with no reclaim grace. The pawn is despawned the way a player who
        /// left is (<see cref="NebulaGameMode.OnPlayerDespawn"/>, then the despawn; a persistent pawn keeps its
        /// record). The client raises <see cref="NebulaClient.Disconnected"/> with
        /// <see cref="DisconnectReason.Kicked"/> and does not reconnect by itself.
        /// <para>
        /// Call it on any worker that knows the session: the one that owns the pawn, or one the pawn was handed
        /// on from. The worker tells the gateway that speaks for the session, which ends the session wherever the
        /// pawn is now. When that gateway cannot be told right now (its link to this worker is down, or the player is
        /// away), the session still ends here at once and the kick is held for the reclaim grace: it is sent when
        /// that gateway links again, and a claim of the session through any gateway in that time is answered with
        /// the kick instead of a pawn. Returns false when this worker has no session for <paramref name="clientId"/>
        /// and does not own its pawn (a worker that holds only a ghost of the pawn cannot kick). A kick is
        /// not a ban: the player can connect again, as a new session. Keep a ban list in your own admission code
        /// (<see cref="NebulaAdmission"/>, or your sign-in service).
        /// </para>
        /// </summary>
        public bool Kick(ulong clientId, ushort code, string reason)
        {
            if (clientId == 0) return false;
            bool known = _sessions.TryGet(clientId, out var session);
            var pawn = FindPlayer(clientId);
            // A ghost of a pawn another worker owns is not enough: only the owner, or a worker the pawn was handed on
            // from, knows which gateway speaks for the player.
            if (!known && (pawn == null || !pawn.HasAuthority)) return false;
            reason = reason ?? "";
            NebulaLog.Info($"kicking session {clientId} (code {code}): {reason}");
            ulong generation = known ? session.Generation : 0;
            if (known && !session.Orphaned && GatewayByKey(session.Gateway) is Peer gateway) SendKick(gateway, clientId, generation, code, reason);
            else
            {
                // Nobody can be told now: the gateway's link to this worker is down, or the player is away. Hold the
                // kick for the grace, so the gateway hears of it when it links again and a reclaim cannot bring the
                // player back in the meantime.
                _heldKicks[clientId] = new HeldKick
                {
                    Gateway = known ? session.Gateway : "", Generation = generation, Code = code, Reason = reason, Since = Time.unscaledTime,
                };
                NebulaLog.Info($"kick of session {clientId} held until its gateway can be told");
            }
            // The session ends here as well, so the kick holds even if the gateway never hears of it.
            if (pawn != null && pawn.HasAuthority)
            {
                DespawnPlayer(clientId);
                return true;
            }
            _pendingPlayerSpawns.Remove(clientId);
            _sessions.End(clientId, generation, Time.unscaledTime);
            if (pawn != null && _handedOff.TryGetValue(pawn.NetId, out var to) && _workerPeersById.TryGetValue(to, out var next))
            {
                // The pawn moved on: its new owner ends the session there.
                _sessions.Remove(clientId);
                _writer.Reset();
                new DespawnPlayerMsg { ClientId = clientId, Generation = generation, EndNow = true }.Write(_writer);
                Send(next, Delivery.ReliableOrdered);
            }
            return true;
        }

        /// <summary>A kick nobody could be told of yet (<see cref="Kick(ulong, ushort, string)"/>), by session.</summary>
        private sealed class HeldKick
        {
            public string Gateway;
            public ulong Generation;
            public ushort Code;
            public string Reason;
            public double Since;
        }

        private readonly Dictionary<ulong, HeldKick> _heldKicks = new Dictionary<ulong, HeldKick>();

        private void SendKick(Peer gateway, ulong clientId, ulong generation, ushort code, string reason)
        {
            _writer.Reset();
            new KickPlayerMsg { ClientId = clientId, Generation = generation, Code = code, Reason = reason }.Write(_writer);
            Send(gateway, Delivery.ReliableOrdered);
        }

        /// <summary>A gateway linked here: tell it of the kicks held for sessions it spoke for.</summary>
        private void DeliverHeldKicks(Peer gateway)
        {
            foreach (var kv in _heldKicks)
                if (kv.Value.Gateway == gateway.Key) SendKick(gateway, kv.Key, kv.Value.Generation, kv.Value.Code, kv.Value.Reason);
        }

        /// <summary>
        /// A gateway claims a session this worker kicked while nobody could be told: the kick goes to that gateway,
        /// at the claim's generation, instead of a pawn. True when the claim was answered that way.
        /// </summary>
        private bool RefuseKickedClaim(Peer gateway, SpawnPlayerMsg msg)
        {
            if (!_heldKicks.TryGetValue(msg.ClientId, out var held) || msg.Generation < held.Generation) return false;
            NebulaLog.Info($"session {msg.ClientId} was kicked while away; telling gateway {gateway.Id} instead of spawning a pawn");
            _heldKicks.Remove(msg.ClientId);
            _sessions.Register(msg.ClientId, msg.Generation, gateway.Key);
            _sessions.End(msg.ClientId, msg.Generation, Time.unscaledTime);
            SendKick(gateway, msg.ClientId, msg.Generation, held.Code, held.Reason);
            return true;
        }

        /// <summary>Forget held kicks older than the grace: by then the session they were about is over anyway.</summary>
        private void ExpireHeldKicks(double now)
        {
            if (_heldKicks.Count == 0) return;
            double keep = Math.Max(Config.SessionReclaimSeconds, PlayerSessions.EndedWithoutPawnSeconds);
            _scratchIds.Clear();
            foreach (var kv in _heldKicks) if (now - kv.Value.Since >= keep) _scratchIds.Add(kv.Key);
            for (int i = 0; i < _scratchIds.Count; i++) _heldKicks.Remove(_scratchIds[i]);
            _scratchIds.Clear();
        }

        /// <summary>
        /// <see cref="Kick(ulong, ushort, string)"/> the player who owns <paramref name="player"/>. False for an entity
        /// no client owns.
        /// </summary>
        public bool Kick(NetworkIdentity player, ushort code, string reason) =>
            player != null && player.OwnerClientId != 0 && Kick(player.OwnerClientId, code, reason);

        /// <summary>What a replaced connection is told, here and at the gateway.</summary>
        private const string SingleSessionReason = "this player connected again somewhere else";

        /// <summary>Tell a gateway that a session is not its to speak for any more (<see cref="EndSessionMsg"/>).</summary>
        private void EndSessionOnGateway(string gatewayKey, ulong clientId, ulong generation, string reason)
        {
            if (string.IsNullOrEmpty(gatewayKey)) return;
            foreach (var g in _gateways)
            {
                if (g.Key != gatewayKey) continue;
                _writer.Reset();
                new EndSessionMsg { ClientId = clientId, Generation = generation, Reason = reason }.Write(_writer);
                Send(g, Delivery.ReliableOrdered);
                return;
            }
        }

        /// <summary>Is a gateway with this key (<see cref="PlayerSessions.GatewayKey"/>) linked to this worker right now?</summary>
        private bool IsGatewayLinked(string gatewayKey)
        {
            if (string.IsNullOrEmpty(gatewayKey)) return false;
            foreach (var g in _gateways) if (g.Key == gatewayKey) return true;
            return false;
        }

        /// <summary>The player is gone for good: tell the game, drop the pawn (a persistent pawn keeps its record for the next connection).</summary>
        private void DespawnPlayer(ulong clientId)
        {
            _pendingPlayerSpawns.Remove(clientId);
            _sessions.Remove(clientId);
            ReleaseDriverSeats(clientId);
            _playerIdentities.Remove(clientId);
            _playerClaims.Remove(clientId);
            var e = FindPlayer(clientId);
            if (e == null || !e.HasAuthority) return;
            _gameMode?.OnPlayerDespawn(this, e);
            // A client disconnecting is not the entity ceasing to exist: a persistent pawn keeps its record so
            // the player finds it again on the next connection.
            Despawn(e, keepPersisted: e.Persistent != null);
        }

        /// <summary>Sessions nobody reclaimed within <see cref="NebulaConfig.SessionReclaimSeconds"/> (their gateway went away, or their client left) lose their pawn.</summary>
        /// <summary>Whether this worker owns a session's pawn, for <see cref="PlayerSessions.Expire(double, double, List{ulong}, Func{ulong, bool})"/>.</summary>
        private Func<ulong, bool> _holdsPawn;

        private void ExpireSessions(double now)
        {
            _expiredSessions.Clear();
            ExpireHeldKicks(now);
            _sessions.Expire(now, Config.SessionReclaimSeconds, _expiredSessions, _holdsPawn ??= id => FindPlayer(id) is NetworkIdentity p && p != null && p.HasAuthority);
            foreach (var id in _expiredSessions)
            {
                if (FindPlayer(id) is NetworkIdentity e && e.HasAuthority) NebulaLog.Info($"session {id} was not reclaimed; despawning {e}");
                DespawnPlayer(id);
            }
        }

        private void OnClientInput(Peer from, ClientInputMsg msg)
        {
            if (from.Role == PeerRole.Gateway && !_sessions.Accept(msg.ClientId, from.Key)) return;
            var e = FindPlayer(msg.ClientId);
            if (e == null) return;
            if (e.HasAuthority)
            {
                if (e.Predicted == null) return;
                uint newest = 0;
                foreach (var f in msg.Frames)
                {
                    _reader.Set(new ArraySegment<byte>(f.Payload));
                    e.Predicted.ServerReceiveInput(f.Tick, _reader);
                    if (f.Tick > newest) newest = f.Tick;
                }
                // How early the owner's newest input landed relative to the tick we last simulated. Older frames in
                // the packet are redundancy against loss and say nothing about the owner's lead. Received in Update,
                // so an input needs a lead of at least 1 to be picked up by the next FixedUpdate.
                if (newest != 0) e.Predicted.NoteInputLead((long)newest - CurrentTick);
            }
            else if (_handedOff.TryGetValue(e.NetId, out var to) && _workerPeersById.TryGetValue(to, out var peer) && peer != from)
            {
                _writer.Reset();
                msg.Write(_writer, MsgId.ForwardInput);
                Send(peer, Delivery.Sequenced);
            }
        }

        /// <summary>
        /// A driver's inputs for an entity it drives (docs/driven-vehicles.md): simulated here when this worker has
        /// authority and the sender is the driver it knows, forwarded to the worker it handed the entity to otherwise.
        /// A gateway only forwards them from the driver its spawn named, so a sender that is not the driver here is one
        /// the seat changed hands from a moment ago: dropped.
        /// </summary>
        private void OnDriveInput(Peer from, DriveInputMsg msg)
        {
            // The session is not claimed here (this worker may never hold the driver's pawn); a known one must still
            // speak through the gateway that sent this.
            if (from.Role == PeerRole.Gateway && _sessions.TryGet(msg.ClientId, out var session) && session.Gateway != from.Key) return;
            var e = Find(msg.NetId);
            if (e == null || msg.Frames == null) return;
            if (e.HasAuthority)
            {
                if (e.Predicted == null || e.DriverClientId != msg.ClientId || e.OwnerClientId != 0) return;
                uint newest = 0;
                foreach (var f in msg.Frames)
                {
                    _reader.Set(new ArraySegment<byte>(f.Payload));
                    e.Predicted.ServerReceiveInput(f.Tick, _reader);
                    if (f.Tick > newest) newest = f.Tick;
                }
                if (newest != 0) e.Predicted.NoteInputLead((long)newest - CurrentTick);
            }
            else if (_handedOff.TryGetValue(e.NetId, out var to) && _workerPeersById.TryGetValue(to, out var peer) && peer != from)
            {
                _writer.Reset();
                msg.Write(_writer);
                Send(peer, Delivery.Sequenced);
            }
        }

        /// <summary>A player left: whatever it drove on this worker goes back to the worker's own input.</summary>
        private void ReleaseDriverSeats(ulong clientId)
        {
            if (clientId == 0) return;
            for (int i = 0; i < _authoritative.Count; i++)
            {
                var e = _authoritative[i];
                if (e != null && e.DriverClientId == clientId)
                {
                    NebulaLog.Info($"session {clientId} ended; {e} is no longer driven");
                    e.SetDriver(0);
                }
            }
        }

        private void OnServerRpc(Peer from, EntityRpcMsg msg)
        {
            if (from.Role == PeerRole.Gateway && !_sessions.Accept(msg.ClientId, from.Key)) return;
            var e = Find(msg.NetId);
            if (e == null) return;
            if (e.HasAuthority)
            {
                if (e.OwnerClientId != msg.ClientId)
                {
                    NebulaLog.Warn($"ServerRpc on {e} from client {msg.ClientId} which does not own it");
                    return;
                }
                InvokeRpc(e, msg, RpcKind.Server);
            }
            else if (_handedOff.TryGetValue(e.NetId, out var to) && _workerPeersById.TryGetValue(to, out var peer) && peer != from)
            {
                _writer.Reset();
                msg.Write(_writer, MsgId.ServerRpc);
                Send(peer, Delivery.ReliableOrdered);
            }
        }

        /// <summary>
        /// An AuthorityRpc from another worker, decided by the call contract (<see cref="AuthorityCallRouter"/>):
        /// applied here once when this worker has authority, forwarded (hop + 1) to the worker this one believes has
        /// it now, or rejected with a reason that is logged and, when the sender asked, sent back to it.
        /// </summary>
        private void OnAuthorityRpc(Peer from, AuthorityCallMsg msg)
        {
            var e = Find(msg.NetId);
            Peer next = null;
            AuthorityCallTarget target;
            if (e == null) target = AuthorityCallTarget.Unknown;
            else if (e.HasAuthority) target = AuthorityCallTarget.Authoritative(e.Epoch);
            else
            {
                next = ForwardPeerFor(e, from);
                target = AuthorityCallTarget.Ghost(e.Epoch, next != null);
            }
            var decision = _callRouter.Decide(msg.CallId, msg.Epoch, msg.Hops, target, CurrentTick);
            switch (decision.Action)
            {
                case AuthorityCallAction.Apply:
                    InvokeRpc(e, msg.BehaviourIndex, msg.MethodHash, msg.Args, RpcKind.Authority);
                    if (msg.WantsReply) ReplyToCall(msg.CallId, AuthorityCallOutcome.Accepted, e.Epoch, msg.Hops);
                    break;
                case AuthorityCallAction.Forward:
                    msg.Hops++;
                    _writer.Reset();
                    msg.Write(_writer);
                    Send(next, Delivery.ReliableOrdered);
                    break;
                default:
                    NebulaLog.Warn($"AuthorityRpc {msg.CallId:x} for #{msg.NetId} from {from.Id} rejected: {decision.Outcome} (call epoch {msg.Epoch}, entity {(e != null ? e.ToString() : "unknown here")}, {msg.Hops} hops)");
                    if (msg.WantsReply) ReplyToCall(msg.CallId, decision.Outcome, e != null ? e.Epoch : 0, msg.Hops);
                    break;
            }
        }

        /// <summary>
        /// Where a call for the ghost <paramref name="e"/> goes next: the worker we handed it to if we were its
        /// last authority, else the worker our ghost names as owner. Never back to <paramref name="from"/>, and
        /// only over a link that has said hello. Null when there is no such worker.
        /// </summary>
        private Peer ForwardPeerFor(NetworkIdentity e, Peer from)
        {
            Peer next = null;
            if (_handedOff.TryGetValue(e.NetId, out var to)) _workerPeersById.TryGetValue(to, out next);
            if (next == null) _workerPeersByIndex.TryGetValue(e.OwnerWorkerIndex, out next);
            if (next == null || next == from || !next.HelloReceived) return null;
            return next;
        }

        /// <summary>Tell the worker that minted <paramref name="callId"/> what became of its call; settled in-process when that worker is this one.</summary>
        private void ReplyToCall(ulong callId, AuthorityCallOutcome outcome, uint epoch, byte hops)
        {
            var reply = new AuthorityCallReplyMsg { CallId = callId, Outcome = outcome, Epoch = epoch, Hops = hops };
            ushort origin = AuthorityCallId.WorkerIndexOf(callId);
            if (origin == WorkerIndex)
            {
                _callTracker.Complete(callId, reply.ToResult());
                return;
            }
            if (!_workerPeersByIndex.TryGetValue(origin, out var peer) || !peer.HelloReceived) return; // the sender times out
            _writer.Reset();
            reply.Write(_writer);
            Send(peer, Delivery.ReliableOrdered);
        }

        private void OnAuthorityRpcReply(Peer from, AuthorityCallReplyMsg msg)
        {
            if (!_callTracker.Complete(msg.CallId, msg.ToResult()))
                NebulaLog.Info($"late AuthorityRpc reply {msg.CallId:x} ({msg.Outcome}) from {from.Id}; the call had already settled");
        }

        private void InvokeRpc(NetworkIdentity e, EntityRpcMsg msg, RpcKind expected) => InvokeRpc(e, msg.BehaviourIndex, msg.MethodHash, msg.Args, expected);

        private void InvokeRpc(NetworkIdentity e, byte behaviourIndex, uint methodHash, byte[] args, RpcKind expected)
        {
            if (behaviourIndex >= e.Behaviours.Length) return;
            _reader.Set(new ArraySegment<byte>(args));
            using (PhysicsFrames.Enter(e)) RpcRegistry.Invoke(e.Behaviours[behaviourIndex], methodHash, _reader, expected);
        }

        // ---------------------------------------------------------------------------------------- IRpcSink

        /// <summary>
        /// Largest EntityRpc message sent on the sequenced channel. Sequenced delivery cannot fragment and a link's MTU
        /// starts at 508 bytes, so a bigger call goes reliable instead of being dropped by the transport.
        /// </summary>
        public const int MaxSequencedRpcBytes = 400;

        /// <summary>ClientRpcs that asked for a sequenced delivery but were too large for one packet and went reliable.</summary>
        public long SequencedRpcsSentReliable { get; private set; }

        void IRpcSink.SendClientRpc(NetworkIdentity identity, byte behaviourIndex, uint methodHash, ArraySegment<byte> args, ulong targetClientId, float radius)
            => ((IRpcSink)this).SendClientRpc(identity, behaviourIndex, methodHash, args, targetClientId, radius, Delivery.ReliableOrdered);

        void IRpcSink.SendClientRpc(NetworkIdentity identity, byte behaviourIndex, uint methodHash, ArraySegment<byte> args, ulong targetClientId, float radius, Delivery delivery)
        {
            var msg = new EntityRpcMsg { NetId = identity.NetId, Epoch = identity.Epoch, BehaviourIndex = behaviourIndex, MethodHash = methodHash, ClientId = targetClientId, Radius = radius, Args = ToArray(args) };
            _writer.Reset();
            msg.Write(_writer, MsgId.EntityRpc);
            if (delivery == Delivery.Sequenced && _writer.Length > MaxSequencedRpcBytes)
            {
                if ((++SequencedRpcsSentReliable & (SequencedRpcsSentReliable - 1)) == 0)
                    NebulaLog.Warn($"sequenced ClientRpc {methodHash:x} is {_writer.Length} bytes, over the {MaxSequencedRpcBytes} a sequenced packet may carry; sent reliable ({SequencedRpcsSentReliable} so far)");
                delivery = Delivery.ReliableOrdered;
            }
            else if (delivery != Delivery.Sequenced) delivery = Delivery.ReliableOrdered;
            // Targeted at one client: its gateway alone. Otherwise the gateways that hear about the entity at all —
            // an RPC for an entity a gateway has never been told about has nowhere to land.
            if (targetClientId != 0)
            {
                var session = SessionGatewayOf(targetClientId);
                if (session != null)
                {
                    Send(session, delivery);
                    // A call to one client (an owner's hit marker) is waiting for a person: do not hold it for the
                    // end of the tick or the transport's own timer (NEB-475).
                    if (Config == null || Config.FlushRpcsImmediately) _transport.Flush();
                }
                return;
            }
            SendToMask(PublishMaskOf(identity), delivery);
            if (delivery == Delivery.Sequenced && (Config == null || Config.FlushRpcsImmediately)) _transport.Flush();
        }

        void IRpcSink.SendServerRpc(NetworkIdentity identity, byte behaviourIndex, uint methodHash, ArraySegment<byte> args)
        {
            NebulaLog.Warn("ServerRpc sent from a worker; ignored");
        }

        void IRpcSink.SendAuthorityRpc(NetworkIdentity identity, byte behaviourIndex, uint methodHash, ArraySegment<byte> args)
        {
            SendAuthorityCall(identity, behaviourIndex, methodHash, args, null, 0f);
        }

        ulong IRpcSink.SendAuthorityRpc(NetworkIdentity identity, byte behaviourIndex, uint methodHash, ArraySegment<byte> args, Action<AuthorityCallResult> onDone, float timeoutSeconds)
        {
            return SendAuthorityCall(identity, behaviourIndex, methodHash, args, onDone, timeoutSeconds);
        }

        /// <summary>
        /// Mint a call id and send the call to the worker this one believes has authority. With
        /// <paramref name="onDone"/> the call asks for a reply and is tracked until one arrives or
        /// <paramref name="timeoutSeconds"/> passes; without it the outcome is only logged where it is decided.
        /// </summary>
        private ulong SendAuthorityCall(NetworkIdentity identity, byte behaviourIndex, uint methodHash, ArraySegment<byte> args, Action<AuthorityCallResult> onDone, float timeoutSeconds)
        {
            var target = ForwardPeerFor(identity, null);
            if (target == null)
            {
                NebulaLog.Warn($"AuthorityRpc on {identity} rejected: {AuthorityCallOutcome.RejectedUnreachable} (owner worker {identity.OwnerWorkerIndex} not connected)");
                onDone?.Invoke(new AuthorityCallResult(0, AuthorityCallOutcome.RejectedUnreachable, identity.Epoch, 0));
                return 0;
            }
            ulong callId = _callTracker.Mint();
            var msg = new AuthorityCallMsg
            {
                CallId = callId,
                Hops = 0,
                Flags = onDone != null ? AuthorityCallFlags.WantsReply : AuthorityCallFlags.None,
                NetId = identity.NetId,
                Epoch = identity.Epoch,
                BehaviourIndex = behaviourIndex,
                MethodHash = methodHash,
                Args = ToArray(args),
            };
            if (onDone != null)
            {
                uint ticks = (uint)Math.Max(1, Math.Ceiling(timeoutSeconds * NetworkTime.TickRate));
                _callTracker.Track(callId, CurrentTick + ticks, onDone);
            }
            _writer.Reset();
            msg.Write(_writer);
            Send(target, Delivery.ReliableOrdered);
            return callId;
        }

        private static byte[] ToArray(ArraySegment<byte> seg)
        {
            var arr = new byte[seg.Count];
            if (seg.Array != null) Buffer.BlockCopy(seg.Array, seg.Offset, arr, 0, seg.Count);
            return arr;
        }

        // ---------------------------------------------------------------------------------------- peers & control plane

        private void OnControlPlaneChanged()
        {
            // Read before anything below can put the row back: a document this worker was listed in no longer lists
            // it, so the orchestrator declared it dead and may already have dealt its containers to someone else
            // (docs/persistence-durability.md D10). What it lost is dropped once the new leases are applied.
            bool declaredDead = _registration.IsDeclaredDead(ControlPlane);
            // The control plane came back without this worker (a restarted orchestrator with no document, a
            // database restored from a backup taken before this mesh, a failover to a replica that never had it).
            // Nothing else in the mesh knows this process exists or what it simulates, so say both again — before
            // the lease sweep below, which would otherwise read a document that has just been emptied and forget
            // the very ownership the reclaim is derived from.
            if (_registration.RegisterAgainIfForgotten(ControlPlane))
            {
                _nextHeartbeat = 0f;
                NebulaLog.Warn($"worker {WorkerId} is no longer on the control plane; registering again");
            }
            if (_registered)
            {
                int reclaimed = _registration.ReclaimContainers(ControlPlane);
                if (reclaimed > 0) NebulaLog.Warn($"worker {WorkerId} re-claimed {reclaimed} container(s) the control plane had no row for");
            }
            // Runtime containers come and go with their lease rows; register them before their leases are applied.
            _registration.SyncRuntime(ControlPlane);
            // Leases -> container ownership.
            _seenLeases.Clear();
            foreach (var lease in ControlPlane.Leases)
            {
                ushort idx = ushort.MaxValue;
                var w = ControlPlane.FindWorker(lease.WorkerId);
                if (w != null) idx = (ushort)w.WorkerIndex;
                string owner = LeaseState.IsOwning(lease.State) ? lease.WorkerId : "";
                ContainerRegistry.ApplyLease(lease.ContainerId, owner, idx, lease.Epoch, lease.State);
                _seenLeases.Add(lease.ContainerId);
            }
            foreach (var c in ContainerRegistry.Dynamic) if (!_seenLeases.Contains(c.ContainerId)) ContainerRegistry.ForgetLease(c.ContainerId);
            ContainerRegistry.NotifyLeasesChanged();
            if (declaredDead) AbandonLostContainers();
            SyncCarriedLeases();
            // A peer the orchestrator declared dead is dropped even if its link is still up: its containers are being
            // restored here or elsewhere, and its ghosts would stand in for entities that are coming back (D11).
            _declaredDead.Clear();
            _roster.Observe(ControlPlane, _declaredDead);
            for (int i = 0; i < _declaredDead.Count; i++) if (_declaredDead[i] != WorkerId) DropDeclaredDeadPeer(_declaredDead[i]);
            // Peers: the lower index dials the higher one so each pair has exactly one link.
            foreach (var w in ControlPlane.Workers)
            {
                if (w.WorkerId == WorkerId || w.Status == WorkerStatus.Dead) continue;
                if (!ControlPlane.IsWorkerAlive(w, Config.WorkerTimeoutSeconds)) continue;
                if (_workerPeersById.ContainsKey(w.WorkerId) || _dialing.Contains(w.WorkerId)) continue;
                if (WorkerIndex < w.WorkerIndex)
                {
                    int peerId = _transport.Connect(w.Address, w.Port);
                    _peers[peerId] = new Peer { PeerId = peerId, Role = PeerRole.Worker, Id = w.WorkerId, Index = w.WorkerIndex, Outbound = true };
                    _dialing.Add(w.WorkerId);
                    NebulaLog.Info($"dialing peer {w.WorkerId} at {w.Address}:{w.Port}");
                }
            }
        }

        /// <summary>
        /// This worker was declared dead while it was still running, and some of the containers it simulates now
        /// belong to other workers, which restore them from their last checkpoint. Everything this worker holds in
        /// them is despawned: without a save, because the new owner's copy is the one the mesh goes on with and a
        /// save from here could only overwrite it, and without a handover, because the new owner may have restored
        /// the same entity already (<c>docs/persistence-durability.md</c> D10). What changed here since that
        /// checkpoint is lost; that is the price of the verdict, and exactly what a crash would have cost. Containers
        /// the verdict left unassigned are kept: whoever gets them next is handed them in the ordinary way.
        /// </summary>
        private void AbandonLostContainers()
        {
            var lost = new List<Container>();
            foreach (var e in _authoritative)
            {
                var root = e != null && e.Container != null ? e.Container.ScopeRoot : null;
                if (root == null || root.IsDynamic || lost.Contains(root)) continue;
                string owner = root.OwnerWorkerId;
                if (!string.IsNullOrEmpty(owner) && owner != WorkerId) lost.Add(root);
            }
            if (lost.Count == 0) return;
            int before = _authoritative.Count;
            _abandoning = true;
            try { foreach (var c in lost) EmptyContainer(c); }
            finally { _abandoning = false; }
            NebulaLog.Warn($"worker {WorkerId} was declared dead while still running; dropped {before - _authoritative.Count} entities in {lost.Count} container(s) now dealt to other workers, without saving them");
        }

        /// <summary>
        /// The orchestrator declared <paramref name="workerId"/> dead while this worker may still be linked to it.
        /// Drop the link as if it had broken: its ghosts go, so a restore here is not mistaken for a second copy of
        /// an entity that is still alive, and nothing more is handed to it. It is dialled again when it registers.
        /// </summary>
        private void DropDeclaredDeadPeer(string workerId)
        {
            if (!_workerPeersById.TryGetValue(workerId, out var found))
                foreach (var p in _peers.Values) if (p.Role == PeerRole.Worker && p.Id == workerId) { found = p; break; }
            if (found == null) { _dialing.Remove(workerId); return; }
            NebulaLog.Warn($"peer worker {workerId} was declared dead by the control plane; dropping its link");
            _peers.Remove(found.PeerId);
            _transport.Disconnect(found.PeerId);
            OnPeerLost(found);
        }

        private void HandleTransportEvent(TransportEvent ev)
        {
            switch (ev.Type)
            {
                case TransportEvent.Kind.Connected:
                {
                    if (!_peers.TryGetValue(ev.PeerId, out var peer))
                    {
                        peer = new Peer { PeerId = ev.PeerId };
                        _peers[ev.PeerId] = peer;
                    }
                    // Both sides introduce themselves; the inbound side learns who this is from the Hello.
                    _writer.Reset();
                    new HelloMsg { Role = PeerRole.Worker, Id = WorkerId, Index = WorkerIndex, Incarnation = Incarnation, Token = MeshPeerAuth.Issue(Config.MeshToken, PeerRole.Worker, WorkerId, Incarnation) }.Write(_writer);
                    Send(peer, Delivery.ReliableOrdered);
                    break;
                }
                case TransportEvent.Kind.Disconnected:
                {
                    if (_peers.TryGetValue(ev.PeerId, out var peer))
                    {
                        _peers.Remove(ev.PeerId);
                        OnPeerLost(peer);
                    }
                    break;
                }
                case TransportEvent.Kind.Data:
                {
                    if (!_peers.TryGetValue(ev.PeerId, out var peer)) return;
                    _reader.Set(ev.Data);
                    try { Dispatch(peer, _reader); }
                    catch (Exception e) { NebulaLog.Error($"bad packet from {peer.Role}/{peer.Id}: {e}"); }
                    break;
                }
            }
        }

        private void OnPeerLost(Peer peer)
        {
            if (peer.Role == PeerRole.Gateway)
            {
                _gateways.Remove(peer);
                RemoveGatewayLink(peer);
                // Its sessions wait for a reclaim (the same gateway coming back, or another one the clients moved to).
                bool stillHere = false;
                foreach (var g in _gateways) if (g.Key == peer.Key) stillHere = true;
                if (!stillHere) _sessions.GatewayLost(peer.Key, Time.unscaledTime);
                NebulaLog.Warn($"gateway {peer.Id} disconnected" + (stillHere ? "" : "; its players' pawns are kept for " + Config.SessionReclaimSeconds + " s"));
                if (!stillHere && Config.SessionReclaimSeconds > 0) SyncOwnersConnected();
            }
            else if (peer.Role == PeerRole.Worker)
            {
                _workerPeersById.Remove(peer.Id);
                _workerPeersByIndex.Remove(peer.Index);
                _dialing.Remove(peer.Id);
                NebulaLog.Warn($"peer worker {peer.Id} disconnected");
                // Ghosts it was driving are orphans now; their authority went with the process.
                _scratchEntities.Clear();
                foreach (var e in _entities.Values) if (!e.HasAuthority && e.OwnerWorkerIndex == peer.Index) _scratchEntities.Add(e);
                foreach (var e in _scratchEntities) RemoveLocal(e);
                foreach (var kv in _ghostTargets) kv.Value.Remove(peer.Id);
                _scratchIds.Clear();
                foreach (var kv in _handedOff) if (kv.Value == peer.Id) _scratchIds.Add(kv.Key);
                for (int i = 0; i < _scratchIds.Count; i++) _handedOff.Remove(_scratchIds[i]);
                _scratchIds.Clear();
            }
        }

        private void Dispatch(Peer peer, NetworkReader r)
        {
            var id = (MsgId)r.ReadByte();
            if (id == MsgId.Hello)
            {
                var hello = HelloMsg.Read(r);
                // Gateway-to-worker and worker-to-worker links are an exact match, not a window: these processes
                // are upgraded together, and a half-upgraded mesh is a deployment mistake to report, not to
                // absorb (docs/compatibility-policy.md D2).
                if (hello.Version != HelloMsg.ProtocolVersion)
                {
                    NebulaLog.Warn($"{hello.Role} '{hello.Id}' refused: protocol {hello.Version} != this worker's {HelloMsg.ProtocolVersion}; " +
                                   "every gateway and worker of a mesh must run the same build");
                    _transport.Disconnect(peer.PeerId);
                    return;
                }
                if (hello.Role != PeerRole.Gateway && hello.Role != PeerRole.Worker)
                {
                    NebulaLog.Warn($"peer '{hello.Id}' with role {hello.Role} refused: workers only talk to gateways and workers");
                    _transport.Disconnect(peer.PeerId);
                    return;
                }
                if (_peerKey != null && !MeshPeerAuth.Verify(_peerKey, hello.Role, hello.Id, hello.Incarnation, hello.Token, JsonWebToken.UnixNow(), out string authError))
                {
                    NebulaLog.Warn($"{hello.Role} '{hello.Id}' refused: {authError}");
                    _transport.Disconnect(peer.PeerId);
                    return;
                }
                peer.Role = hello.Role;
                peer.Id = hello.Id;
                peer.Index = hello.Index;
                peer.Incarnation = hello.Incarnation;
                peer.HelloReceived = true;
                if (hello.Role == PeerRole.Gateway)
                {
                    peer.Key = PlayerSessions.GatewayKey(hello.Id, hello.Incarnation);
                    _gateways.Add(peer);
                    _sessions.GatewayReturned(peer.Key);
                    SyncOwnersConnected();
                    DeliverHeldKicks(peer);
                    // Nothing is announced here beyond the always-relevant entities and the pawns of the sessions
                    // this gateway speaks for: it is told what it subscribes, and it has not subscribed yet.
                    AddGatewayLink(peer);
                    NebulaLog.Info($"gateway {peer.Id} (incarnation {hello.Incarnation:x8}) connected as interest link {peer.GatewayBit}");
                }
                else if (hello.Role == PeerRole.Worker)
                {
                    _workerPeersById[peer.Id] = peer;
                    _workerPeersByIndex[peer.Index] = peer;
                    _dialing.Remove(peer.Id);
                    NebulaLog.Info($"peer worker {peer.Id} (index {peer.Index}) connected");
                }
                return;
            }
            if (!peer.HelloReceived) return;

            switch (id)
            {
                case MsgId.SpawnPlayer: OnSpawnPlayer(peer, SpawnPlayerMsg.Read(r)); break;
                case MsgId.InstancePrepare: OnInstancePrepare(peer, InstancePreparationMsg.Read(r)); break;
                case MsgId.InstanceReady: OnInstanceReady(peer, InstancePreparationMsg.Read(r)); break;
                case MsgId.PortalWarm: OnPortalWarm(peer, PortalWarmMsg.Read(r)); break;
                case MsgId.PortalAdjacency: OnPortalAdjacency(peer, PortalAdjacencyMsg.Read(r)); break;
                case MsgId.PortalHandoff: OnPortalHandoff(peer, PortalHandoffMsg.Read(r)); break;
                case MsgId.DespawnPlayer: OnDespawnPlayer(peer, DespawnPlayerMsg.Read(r)); break;
                case MsgId.ClientInput:
                case MsgId.ForwardInput: OnClientInput(peer, ClientInputMsg.Read(r)); break;
                case MsgId.DriveInput: OnDriveInput(peer, DriveInputMsg.Read(r)); break;
                case MsgId.ServerRpc: OnServerRpc(peer, EntityRpcMsg.Read(r)); break;
                case MsgId.ClientRequestRouted: OnClientRequestRouted(peer, ClientRequestRoutedMsg.Read(r)); break;
                case MsgId.InterestSubscribe: OnInterestSubscribe(peer, InterestSubscribeMsg.Read(r)); break;
                case MsgId.GhostSpawn: OnGhostSpawn(peer, EntitySpawnMsg.Read(r)); break;
                case MsgId.GhostState: OnGhostState(peer, r); break;
                case MsgId.GhostVars: OnGhostVars(peer, EntityVarsMsg.Read(r)); break;
                case MsgId.GhostMaps: OnGhostMaps(peer, EntityMapsMsg.Read(r)); break;
                case MsgId.GhostSyncState: OnGhostSyncState(peer, EntitySyncMsg.Read(r)); break;
                case MsgId.GhostDespawn: OnGhostDespawn(peer, EntityDespawnMsg.Read(r)); break;
                case MsgId.AuthorityTransfer: OnAuthorityTransfer(peer, AuthorityTransferMsg.Read(r)); break;
                case MsgId.AuthorityRpc: if (peer.Role == PeerRole.Worker) OnAuthorityRpc(peer, AuthorityCallMsg.Read(r)); break;
                case MsgId.AuthorityRpcReply: if (peer.Role == PeerRole.Worker) OnAuthorityRpcReply(peer, AuthorityCallReplyMsg.Read(r)); break;
                case MsgId.WorkerMessage: if (peer.Role == PeerRole.Worker) OnWorkerMessage(peer, r); break;
                case MsgId.Ping:
                {
                    var ping = PingMsg.Read(r);
                    _writer.Reset();
                    new PongMsg { ClientTime = ping.ClientTime, ServerTick = CurrentTick }.Write(_writer);
                    Send(peer, Delivery.Sequenced);
                    break;
                }
                default:
                    NebulaLog.Warn($"worker got unexpected message {id} from {peer.Role}/{peer.Id}");
                    break;
            }
        }

        private void SendSpawn(Peer to, EntitySpawnMsg msg, MsgId id)
        {
            _writer.Reset();
            msg.Write(_writer, id);
            Send(to, Delivery.ReliableOrdered);
        }

        private void Send(Peer to, Delivery delivery)
        {
            _transport.Send(to.PeerId, delivery, _writer.ToSegment());
        }

        /// <summary>Send what <paramref name="from"/> holds, for the paths that build a batch in a writer of their own.</summary>
        private void Send(Peer to, Delivery delivery, NetworkWriter from)
        {
            _transport.Send(to.PeerId, delivery, from.ToSegment());
        }
    }
}
