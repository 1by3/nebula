using System;
using System.Collections.Generic;
using UnityEngine;

namespace Nebula
{
    /// <summary>
    /// The worker's persistence service: it checkpoints every authoritative entity carrying a
    /// <see cref="PersistentEntity"/> into an <see cref="IPersistenceStore"/>, and brings those entities back when
    /// this worker gains the lease of a container they were saved in. Owned by <see cref="NebulaWorker"/> and reached
    /// as <c>worker.Persistence</c>; null when persistence is off.
    /// <para>
    /// It is never on the per-tick path. Checkpoints run from the worker's <c>Update</c>, at most
    /// <see cref="MaxSavesPerFrame"/> of them per frame, and a store that is unreachable only means the saves are
    /// retried later: the mesh keeps simulating either way.
    /// </para><para>
    /// Restores are deliberately timid, because a persisted entity coming back must never become a second copy of one
    /// that is still alive somewhere. A freshly leased container waits
    /// <see cref="NebulaConfig.PersistenceRestoreGraceSeconds"/> so the previous owner's handover wins; a record whose
    /// key is already alive here is skipped; a record written moments ago by a worker that is still alive waits
    /// another grace period, in case that worker is about to hand the entity over; and if a handover arrives after a
    /// restore anyway, the incoming entity wins and the restored duplicate is despawned <i>without</i> deleting the
    /// record.
    /// </para><para>
    /// A worker that was declared dead but is still running is the case those rules cannot see, so two more hold
    /// the line there (<c>docs/persistence-durability.md</c> D8–D10). A worker whose own control-plane heartbeat is
    /// older than <see cref="NebulaConfig.WorkerTimeoutSeconds"/> is fenced: it saves and restores nothing until the
    /// heartbeat lands. And a restored entity's first checkpoint is taken straight away, so the record carries the
    /// new epoch and the store refuses whatever the previous owner still had queued.
    /// </para><para>
    /// Restores are also bounded in how hard they ask. A worker can gain hundreds of containers at once (a re-deal
    /// after another worker died, a rebalance, a burst of runtime chunks), and each frame the containers that are due
    /// are read in batches of at most <see cref="MaxContainersPerRestoreLoad"/> through
    /// <see cref="IPersistenceStore.LoadContainers"/>, with at most <see cref="MaxRestoreLoadsInFlight"/> of those
    /// batches waiting on the store at a time. The rest wait for a later frame. Nothing about a lease change can make
    /// the worker send an unbounded burst of requests to the orchestrator, which serves the control plane's
    /// heartbeats from the same address.
    /// </para><para>
    /// What rode in a carrier comes back with the carrier, and those reads are batched the same way. A carrier that
    /// spawns with authority is marked due; each frame the due carriers are read together through
    /// <see cref="IPersistenceStore.LoadCarried"/>, at most <see cref="MaxCarriersPerRestoreLoad"/> per read and at
    /// most <see cref="MaxRestoreLoadsInFlight"/> of those reads waiting at a time, so a restore that brings back a
    /// hangar full of vehicles costs one read rather than one per vehicle.
    /// </para>
    /// </summary>
    public sealed class NebulaPersistence
    {
        /// <summary>Most saves issued in one frame, so a container full of dirty entities cannot spike the frame.</summary>
        public const int MaxSavesPerFrame = 64;

        /// <summary>Tracked entities a frame's checkpoint pass looks at, at most (it carries on from there the next frame).</summary>
        internal const int MaxExaminedPerFrame = 256;
        /// <summary>An entity saves at most this often, however often it changes.</summary>
        public const float MinSaveIntervalSeconds = 0.5f;
        /// <summary>Metres an entity must move since its last save before the move alone is worth a checkpoint.</summary>
        public const float PoseMoveThreshold = 0.25f;
        /// <summary>Degrees an entity must turn since its last save before the turn alone is worth a checkpoint.</summary>
        public const float PoseTurnThresholdDegrees = 5f;
        /// <summary>Most containers one restore read asks the store for (<see cref="IPersistenceStore.LoadContainers"/>).</summary>
        public const int MaxContainersPerRestoreLoad = PersistenceHost.MaxContainersPerLoad;
        /// <summary>
        /// Most restore reads waiting on the store at once, counted separately for container reads and carrier reads.
        /// Containers or carriers that are due beyond that wait for a later frame.
        /// </summary>
        public const int MaxRestoreLoadsInFlight = 2;
        /// <summary>Most carriers one read of their cargo asks the store for (<see cref="IPersistenceStore.LoadCarried"/>).</summary>
        public const int MaxCarriersPerRestoreLoad = PersistenceHost.MaxCarriersPerLoad;

        private readonly NebulaWorker _worker;
        private readonly NebulaConfig _config;
        private readonly IPersistenceStore _store;

        /// <summary>
        /// Seconds on a monotonic clock, sampled once per <see cref="Update"/> pass. Defaults to
        /// <c>UnityEngine.Time.unscaledTime</c>; a conformance test injects its own so the checkpoint scheduler
        /// (<see cref="MinSaveIntervalSeconds"/>, <see cref="MaxSavesPerFrame"/>, the checkpoint interval) can be
        /// driven deterministically without waiting on the wall clock. See docs/persistence-durability.md.
        /// </summary>
        internal Func<float> Now = () => UnityEngine.Time.unscaledTime;

        /// <summary>
        /// Asked before a leased container's records are read: false holds the restore for another frame. The worker
        /// points this at <see cref="WorkerScopeLifecycle.MayRestore"/>, which keeps a scope's parts back until
        /// <c>NebulaLifecycle.OnScopeActivating</c> has been raised for the scope (<c>docs/lifecycle-hooks.md</c>).
        /// Null — the default — restores as soon as the grace period is over.
        /// </summary>
        internal Func<string, bool> RestoreGate;

        /// <summary>Every persistent entity alive in this process, authoritative or ghost, by key.</summary>
        private readonly Dictionary<string, NetworkIdentity> _byKey = new Dictionary<string, NetworkIdentity>();
        /// <summary>Checkpoint candidates, in spawn order; the cursor walks them across frames.</summary>
        private readonly List<PersistentEntity> _tracked = new List<PersistentEntity>();
        /// <summary>Entities this worker restored rather than received: they lose against a handover for the same key.</summary>
        private readonly HashSet<PersistentEntity> _restored = new HashSet<PersistentEntity>();
        /// <summary>Static containers this worker leases, and when the lease appeared.</summary>
        private readonly Dictionary<string, float> _leasedSince = new Dictionary<string, float>();
        /// <summary>
        /// Containers whose records have been asked for, so a lease that stays put is loaded once, and the batch that
        /// asked: an answer is used only when its batch is still the one on record (the lease did not move on and come
        /// back meanwhile).
        /// </summary>
        private readonly Dictionary<string, object> _loadRequested = new Dictionary<string, object>();
        /// <summary>Restore reads issued and not answered yet (at most <see cref="MaxRestoreLoadsInFlight"/>).</summary>
        private int _restoreLoadsInFlight;
        /// <summary>Carriers spawned with authority whose cargo is still to be asked for, in spawn order (<see cref="PumpCarried"/>).</summary>
        private readonly List<string> _carriersDue = new List<string>();
        /// <summary>
        /// Carriers whose cargo is due (null) or has been asked for (the batch that asked). An answer is used only
        /// when its batch is still the one on record: the carrier did not despawn, or spawn again, meanwhile.
        /// </summary>
        private readonly Dictionary<string, object> _carriedRequested = new Dictionary<string, object>();
        /// <summary>Carrier reads issued and not answered yet (at most <see cref="MaxRestoreLoadsInFlight"/>).</summary>
        private int _carriedLoadsInFlight;
        /// <summary>
        /// Carried boxes of carriers that are not persistent, by rider key (<see cref="Container.RiderKey"/>, or their hosted
        /// grid's): what the records filed under the key rest in (D34).
        /// </summary>
        private readonly Dictionary<string, Container> _riderBoxes = new Dictionary<string, Container>();
        /// <summary>Carriers that are not persistent, spawned here with authority, whose box has no rider key yet (<see cref="PumpRiderBoxes"/>).</summary>
        private readonly List<NetworkIdentity> _riderCandidates = new List<NetworkIdentity>();
        /// <summary>When each of <see cref="_riderCandidates"/> spawned: one that has no rider key <see cref="RiderKeyWaitSeconds"/> after is dropped.</summary>
        private readonly List<float> _riderCandidateSince = new List<float>();

        /// <summary>
        /// How long after a carrier that is not persistent spawns its box may still get a rider key (the game hosting a grid
        /// in it, or setting <see cref="Container.RiderKey"/>) for what rests in it to be read back (D34).
        /// </summary>
        public const float RiderKeyWaitSeconds = 30f;
        /// <summary>Containers whose load came back and was judged, and how many entities each one brought back (see <see cref="ContainerRestored"/>).</summary>
        private readonly Dictionary<string, int> _restoreComplete = new Dictionary<string, int>();
        /// <summary>Records held back because their saver may still hand the entity over; re-judged after another grace.</summary>
        private readonly Dictionary<string, PersistedEntityRecord> _waiting = new Dictionary<string, PersistedEntityRecord>();
        private readonly Dictionary<string, float> _waitingUntil = new Dictionary<string, float>();
        /// <summary>Records of scene entities whose object is here but unspawned: applied by the worker's scene pass.</summary>
        private readonly Dictionary<uint, PersistedEntityRecord> _sceneRecords = new Dictionary<uint, PersistedEntityRecord>();
        private readonly List<string> _scratchKeys = new List<string>();
        private readonly NetworkWriter _stateWriter = new NetworkWriter(512);

        private int _cursor;

        internal NebulaPersistence(NebulaWorker worker, NebulaConfig config, IPersistenceStore store)
        {
            _worker = worker;
            _config = config;
            _store = store;
            _worker.EntitySpawned += OnEntitySpawned;
            _worker.EntityDespawned += OnEntityDespawned;
            _worker.AuthorityReceived += OnAuthorityReceived;
            ContainerRegistry.LeasesChanged += OnLeasesChanged;
            OnLeasesChanged();
        }

        /// <summary>The store behind the service, for game code that wants to read or write records directly.</summary>
        public IPersistenceStore Store => _store;
        /// <summary>The store is reachable. When false the mesh keeps running and saves are retried.</summary>
        public bool IsConnected => _store != null && _store.IsConnected;
        /// <summary>Persistent entities alive in this process (authoritative and ghosts).</summary>
        public int TrackedCount => _byKey.Count;
        /// <summary>Records this service has written since the process started.</summary>
        public int SavedCount { get; private set; }
        /// <summary>Entities this service has brought back since the process started.</summary>
        public int RestoredCount { get; private set; }
        /// <summary>Restore reads (<see cref="IPersistenceStore.LoadContainers"/>) waiting on the store right now.</summary>
        public int RestoreLoadsInFlight => _restoreLoadsInFlight;
        /// <summary>Reads of what carriers hold (<see cref="IPersistenceStore.LoadCarried"/>) waiting on the store right now.</summary>
        public int CarriedLoadsInFlight => _carriedLoadsInFlight;

        /// <summary>
        /// How long the oldest currently-dirty tracked entity has been waiting for its next checkpoint, in seconds;
        /// 0 when nothing is dirty. A live reading of how much of the documented durability window
        /// (docs/persistence-durability.md) is in use on this worker right now; reported per worker on the
        /// heartbeat (<see cref="WorkerInfo.OldestDirtySeconds"/>) for the orchestrator dashboard.
        /// </summary>
        public float OldestDirtyAgeSeconds
        {
            get
            {
                float now = Now();
                float oldest = 0f;
                for (int i = 0; i < _tracked.Count; i++)
                {
                    var pe = _tracked[i];
                    if (pe == null || !pe.IsDirty || pe.DirtySince <= 0f) continue;
                    float age = now - pe.DirtySince;
                    if (age > oldest) oldest = age;
                }
                return oldest;
            }
        }

        /// <summary>An entity was brought back from the store and spawned on this worker.</summary>
        public event Action<NetworkIdentity> EntityRestored;

        /// <summary>
        /// Every persisted record of a container this worker has just gained has been read and dealt with: the
        /// container id, and how many entities were actually brought back (0 when there was nothing saved). Raised
        /// once per lease, on the main thread, after the grace period and the load. This is the seam the scope
        /// lifecycle waits on before a restored scope admits clients (<c>docs/scope-lifecycle.md</c>); NEB-242
        /// exposes it to games as <c>OnContainerRestored</c>.
        /// </summary>
        public event Action<string, int> ContainerRestored;

        /// <summary>The container's records have been read and restored since this worker gained its lease.</summary>
        public bool IsContainerRestored(string containerId) => !string.IsNullOrEmpty(containerId) && _restoreComplete.ContainsKey(containerId);

        /// <summary>How many entities that restore brought back; 0 when it has not finished or there was nothing saved.</summary>
        public int RestoredCountFor(string containerId) =>
            !string.IsNullOrEmpty(containerId) && _restoreComplete.TryGetValue(containerId, out int n) ? n : 0;

        /// <summary>
        /// Save every authoritative persistent entity in <paramref name="containerId"/> right now, whatever the
        /// checkpoint schedule says, and return how many were saved. The forced checkpoint of the retire sequence:
        /// the saves are issued here and <see cref="IPersistenceStore.WhenWritten"/> is the barrier that says they
        /// reached the store. Does not despawn anything. An entity riding in a vehicle in the container, at any depth,
        /// is in it too: emptying the container takes it (<see cref="NebulaWorker.EmptyContainer"/>), so it is
        /// saved here with everything else, aboard its carrier.
        /// </summary>
        public int CheckpointContainer(string containerId)
        {
            if (string.IsNullOrEmpty(containerId) || _store == null) return 0;
            int saved = 0;
            for (int i = 0; i < _tracked.Count; i++)
            {
                var pe = _tracked[i];
                var identity = pe != null ? pe.Identity : null;
                if (identity == null || !identity.IsSpawned || !identity.HasAuthority) continue;
                var container = identity.Container != null ? identity.Container.ScopeRoot : null;
                if (container == null || !string.Equals(container.ContainerId, containerId, StringComparison.Ordinal)) continue;
                SaveNow(identity);
                saved++;
            }
            return saved;
        }

        /// <summary>
        /// A record under <paramref name="key"/> came back with a container this worker leases, but its saver is
        /// still alive and may yet hand the entity over (<see cref="RestorePlan.Wait"/>). Anything that would create
        /// an entity under that key must wait, or it would become a second copy of the one on its way.
        /// </summary>
        internal bool IsAwaitingHandover(string key) => !string.IsNullOrEmpty(key) && _waiting.ContainsKey(key);

        /// <summary>The live entity saving under <paramref name="key"/> in this process, or null.</summary>
        public NetworkIdentity Find(string key)
        {
            return !string.IsNullOrEmpty(key) && _byKey.TryGetValue(key, out var e) && e != null ? e : null;
        }

        /// <summary>Read one record. <paramref name="onLoaded"/> runs on the main thread with null when there is none.</summary>
        public void Load(string key, Action<PersistedEntityRecord> onLoaded) => _store.Load(key, onLoaded);

        /// <summary>Delete the record for <paramref name="key"/>. The live entity, if any, keeps running unsaved.</summary>
        public void Delete(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            _store.Delete(key);
            _waiting.Remove(key);
            _waitingUntil.Remove(key);
        }

        // ---------------------------------------------------------------------------------------- saving

        /// <summary>
        /// Build the record for <paramref name="identity"/> as it is right now: prefab or scene id, container and
        /// pose, and the state blob (<see cref="PersistentStateCodec"/>). Null when the entity is not persistent.
        /// </summary>
        public PersistedEntityRecord BuildRecord(NetworkIdentity identity)
        {
            if (identity == null) return null;
            var pe = identity.Persistent;
            if (pe == null) return null;

            var record = new PersistedEntityRecord
            {
                Key = pe.EnsureKey(),
                PrefabId = identity.PrefabId,
                PrefabName = PrefabNameOf(identity),
                SceneId = identity.SceneId,
                ScopeKey = identity.ScopeKey,
                Epoch = identity.Epoch,
                ServerDriven = identity.IsServerDriven,
                Owned = identity.OwnerClientId != 0,
                Name = identity.name,
                SavedBy = _worker.WorkerId,
            };

            var container = identity.Container;
            (Double3 Position, Quaternion Rotation)? framePose = null;
            if (container != null && container.IsDynamic)
            {
                // Inside a ship: the record rides its carrier, so the pair comes back together wherever the ship is. A
                // carrier that is not persistent (a planet the game spawns on every start) is named by its box's rider
                // key, and what rests in it comes back when the box is here again (D34).
                var carrier = container.Carrier != null ? container.Carrier.Persistent : null;
                string riders = carrier == null ? RiderKeyOf(container) : "";
                if (carrier != null) record.CarrierKey = carrier.EnsureKey();
                else if (riders.Length > 0) { record.CarrierKey = riders; _riderBoxes[riders] = container; }
                else NebulaLog.Debugf($"persistence: {identity} is inside {container.ContainerId}, whose carrier is not persistent and which has no rider key; saving its pose only");
                // Resting directly in a carried frame, possibly hundreds of km from its centre: the pose in double too.
                if (container.OwnPhysicsFrame && identity.Space == container && pe.PersistPose)
                {
                    PhysicsFrames.PoseInSpace(identity.transform, container, out var at, out var turn, out _);
                    framePose = (at, turn);
                }
            }
            else if (container != null)
            {
                record.ContainerId = container.ContainerId;
                // The part id the container's lease row carries: for a scoped chunk its coordinate, which its hashed
                // container id cannot give back (ChunkKeys.TryCoordOf(record)).
                record.PartId = container.Instance?.PartId ?? "";
            }

            if (pe.PersistPose)
            {
                record.LocalPosition = identity.LocalPosition;
                record.LocalRotation = identity.LocalRotation;
            }
            if (pe.PersistVelocity) record.Velocity = identity.Motion.Velocity;

            _stateWriter.Reset();
            PersistentStateCodec.Write(_stateWriter, identity, framePose);
            record.State = _stateWriter.ToArray();
            return record;
        }

        /// <summary>
        /// Checkpoint <paramref name="identity"/> now, whatever its timer says. Use it at a moment the game knows is
        /// worth saving (a player logging out, a quest completed); the periodic checkpoint covers everything else.
        /// Nothing is written while the worker is fenced (<see cref="NebulaWorker.IsFenced"/>): the entity keeps its
        /// changes and is saved once the worker's heartbeat lands again.
        /// </summary>
        public void SaveNow(NetworkIdentity identity)
        {
            if (identity == null) return;
            var pe = identity.Persistent;
            if (pe == null) return;
            if (!identity.HasAuthority)
            {
                NebulaLog.Warn($"persistence: SaveNow({identity}) on a copy this worker does not own; ignored");
                return;
            }
            // A fenced worker may already have been declared dead and its containers restored elsewhere: a save from
            // it now would be queued and could land after the new owner's (docs/persistence-durability.md D8). The
            // entity stays dirty and is saved once the fence lifts, if this worker still holds it then.
            if (_worker != null && _worker.IsFenced)
            {
                if (!pe.IsDirty) { pe.IsDirty = true; pe.DirtySince = Now(); }
                return;
            }
            if (pe.DiscardRecord)
            {
                // Nothing worth keeping (an emptied chunk state): the checkpoint is a delete, so no empty record is
                // left behind for a restore to bring back (docs/chunk-state.md D5).
                string key = pe.EnsureKey();
                _store.Delete(key);
                _waiting.Remove(key);
                _waitingUntil.Remove(key);
                pe.StampPending = false;
                pe.IsDirty = false;
                pe.DirtySince = 0f;
                pe.LastSavedAt = Now();
                if (!_byKey.ContainsKey(key)) _byKey[key] = identity;
                return;
            }
            var record = BuildRecord(identity);
            if (record == null) return;
            _store.Save(record);
            SavedCount++;
            pe.StampPending = false;
            pe.HasBeenSaved = true;
            pe.IsDirty = false;
            pe.DirtySince = 0f;
            pe.LastSavedAt = Now();
            pe.LastSavedPosition = identity.transform.position;
            pe.LastSavedRotation = identity.transform.rotation;
            if (!_byKey.ContainsKey(record.Key)) _byKey[record.Key] = identity;
        }

        private static string PrefabNameOf(NetworkIdentity identity)
        {
            if (identity.IsSceneEntity) return "";
            var prefab = NetworkPrefabs.Get(identity.PrefabId);
            return prefab != null ? prefab.name : "";
        }

        // ---------------------------------------------------------------------------------------- applying

        /// <summary>
        /// Put a record's state back onto <paramref name="identity"/>. Works both before the entity is spawned (the
        /// restore path) and on an entity this worker already owns, which is what a rejoining player's pawn wants:
        /// the game spawns the pawn, asks for the record with <see cref="Load"/> and applies it when the answer
        /// arrives. Pass <paramref name="applyPose"/> false to keep the entity where it is and take only its state.
        /// A spawned entity also keeps its current pose when this process has not registered the record's container
        /// or carrier, such as an unloaded chunk, because the saved position is relative to that container.
        /// <para>
        /// The entity also continues the record's epoch, as a restored one does (see <see cref="Restore"/>). An
        /// entity this worker owns moves to <c>record.Epoch + 1</c> if its epoch is lower, and one that is not
        /// spawned yet spawns at that epoch, whichever spawn call the game uses. Either way its next checkpoint is
        /// taken at the next opportunity. Without this, a pawn spawned at epoch 1 and given a record saved at a later
        /// epoch would have every save refused by the store. A copy this worker does not own takes the state only.
        /// </para>
        /// </summary>
        public void Apply(PersistedEntityRecord record, NetworkIdentity identity, bool applyPose = true)
        {
            if (record == null || identity == null) return;
            identity.Initialize();
            var pe = identity.Persistent;
            if (pe != null)
            {
                pe.Key = record.Key;
                pe.HasBeenSaved = true;
                pe.LastSavedVersion = record.Version;
                pe.LastSavedAt = Now();
                pe.IsDirty = false;
                pe.DirtySince = 0f;
                AdoptEpoch(record, identity, pe);
            }
            PersistentStateCodec.Read(record.State, identity);
            if (identity.IsSpawned && identity.HasAuthority)
            {
                // Reading a blob does not dirty the variables (a fresh spawn sends them all anyway); on a live entity
                // the restored values still have to reach the gateway and the ghosts.
                var vars = identity.AllVars;
                for (int i = 0; i < vars.Length; i++)
                {
                    if (!vars[i].Persist) continue;
                    // A map sends only what changed; after a restore that is everything (docs/replicated-collections.md D9).
                    if (vars[i] is NetworkMapBase map) map.MarkResendAll();
                    else vars[i].Dirty = true;
                }
                identity.MarkVarsDirty();
            }
            bool poseApplies = applyPose && (pe == null || pe.PersistPose);
            var container = poseApplies ? ResolveContainer(record) : null;
            string savedIn = !string.IsNullOrEmpty(record.CarrierKey) ? record.CarrierKey : record.ContainerId;
            if (poseApplies && container == null && identity.IsSpawned && !string.IsNullOrEmpty(savedIn))
            {
                // Its position is relative to a box this process does not have: applying it would leave a live
                // entity in no container at a meaningless spot. It stays where it is.
                NebulaLog.Warn($"persistence: {record.Key} was saved in {savedIn}, which is not here; keeping {identity} where it is");
                poseApplies = false;
            }
            if (poseApplies)
            {
                identity.SetContainer(container);
                identity.SetLocalPose(container, record.LocalPosition, record.LocalRotation);
                // Saved resting directly in a carried frame: the frame-local pose in double (D34).
                if (container != null && container.OwnPhysicsFrame && identity.Space == container
                    && PersistentStateCodec.TryReadFramePose(record.State, out var framePosition, out var frameRotation))
                    identity.SetFramePose(container, framePosition, frameRotation);
                if (pe != null)
                {
                    pe.LastSavedPosition = identity.transform.position;
                    pe.LastSavedRotation = identity.transform.rotation;
                }
            }
            if (pe == null || pe.PersistVelocity) identity.Motion.Velocity = record.Velocity;
            if (!string.IsNullOrEmpty(record.Key)) _byKey[record.Key] = identity;
        }

        /// <summary>
        /// Make <paramref name="identity"/> continue the lineage of <paramref name="record"/>, as a restore does: an
        /// epoch of at least <c>record.Epoch + 1</c> and a checkpoint at the next opportunity
        /// (<c>docs/persistence-durability.md</c> D9, D13).
        /// <para>
        /// This cannot weaken the epoch rule. Only a worker that holds authority over the entity, or is about to
        /// spawn it with authority, gets here, and it has just read the record. The new epoch outranks saves at the
        /// record's epoch or below, that is, saves from lives of the entity older than the one it read, which are
        /// exactly the saves D9 refuses after a restore. A life that saved after the read, at a higher epoch, still
        /// wins: this entity's saves are then refused, and the store warns.
        /// </para>
        /// </summary>
        private static void AdoptEpoch(PersistedEntityRecord record, NetworkIdentity identity, PersistentEntity pe)
        {
            uint next = record.Epoch == uint.MaxValue ? uint.MaxValue : record.Epoch + 1;
            if (!identity.IsSpawned)
            {
                // The spawn takes it, whichever spawn call the game uses; a restore passes the same epoch, so it is not
                // raised twice.
                if (next > pe.AdoptedEpoch) pe.AdoptedEpoch = next;
                pe.StampPending = true;
                return;
            }
            if (!identity.HasAuthority) return; // a ghost: its owner's epoch is the one that counts
            if (identity.Epoch < next)
            {
                // Replicas take the higher epoch from the next state they receive, as after a handover.
                NebulaLog.Info($"persistence: {identity} continues {record.Key} from epoch {record.Epoch}; now at epoch {next}");
                identity.Epoch = next;
            }
            pe.StampPending = true;
        }

        /// <summary>
        /// Instantiate and spawn the entity a record describes, on this worker, with authority. Null when the prefab
        /// is unknown to this build or the scene object is not resident. The entity comes back at
        /// <c>record.Epoch + 1</c>, so anything still holding the old epoch is stale everywhere, and its first
        /// checkpoint is taken at the next opportunity rather than on the schedule: once the record carries the new
        /// epoch, the store refuses a late save from whoever held the previous life.
        /// </summary>
        public NetworkIdentity Restore(PersistedEntityRecord record)
        {
            if (record == null || string.IsNullOrEmpty(record.Key)) return null;
            var existing = Find(record.Key);
            if (existing != null) return existing;

            var container = ResolveContainer(record);
            NetworkIdentity identity;
            if (record.SceneId != 0)
            {
                identity = SceneEntities.Find(record.SceneId);
                if (identity == null) return null;
                if (identity.IsSpawned || identity.NetId != 0) return null;
            }
            else
            {
                identity = InstantiateFor(record, container);
                if (identity == null) return null;
            }

            Apply(record, identity);
            if (identity.Persistent != null)
            {
                _restored.Add(identity.Persistent);
                identity.Persistent.StampPending = true;
            }
            _worker.SpawnRestored(identity, container, record);
            RestoredCount++;
            EntityRestored?.Invoke(identity);
            return identity;
        }

        private static NetworkIdentity InstantiateFor(PersistedEntityRecord record, Container container)
        {
            ushort id = record.PrefabId;
            var prefab = NetworkPrefabs.Get(id);
            if (prefab == null || (record.PrefabName != "" && prefab.name != record.PrefabName))
            {
                // The prefab list was reordered since the save; the name is what the record really meant.
                ushort byName = FindPrefabByName(record.PrefabName);
                if (byName == ushort.MaxValue)
                {
                    NebulaLog.Warn($"persistence: cannot restore {record.Key}: no prefab '{record.PrefabName}' (id {record.PrefabId}) in this build");
                    return null;
                }
                id = byName;
            }
            return NetworkPrefabs.Instantiate(id, Vector3.zero, Quaternion.identity, container != null ? container.transform : null);
        }

        private static ushort FindPrefabByName(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return ushort.MaxValue;
            for (int i = 0; i < NetworkPrefabs.Count; i++)
            {
                var p = NetworkPrefabs.Get((ushort)i);
                if (p != null && p.name == prefabName) return (ushort)i;
            }
            return ushort.MaxValue;
        }

        private Container ResolveContainer(PersistedEntityRecord record)
        {
            if (!string.IsNullOrEmpty(record.CarrierKey)) return CarriedBox(record.CarrierKey);
            return string.IsNullOrEmpty(record.ContainerId) ? null : ContainerRegistry.FindById(record.ContainerId);
        }

        /// <summary>The carried box a record's <see cref="PersistedEntityRecord.CarrierKey"/> names here: a persistent carrier's, or a box with that rider key (D34).</summary>
        private Container CarriedBox(string key)
        {
            var carrier = Find(key);
            if (carrier != null) return carrier.Carried;
            return _riderBoxes.TryGetValue(key, out var box) && box != null && box.Carrier != null ? box : null;
        }

        /// <summary>The prefix of the rider key a carried box takes from the chunk grid it hosts: <c>"host:" + gridKey</c>.</summary>
        public const string HostedRiderKeyPrefix = "host:";

        /// <summary>
        /// The key what rests in a carried box whose carrier is not persistent is saved under (<c>docs/frame-clusters.md</c>
        /// D34): its <see cref="Container.RiderKey"/>, or <see cref="HostedRiderKeyPrefix"/> and the key of the chunk grid it
        /// hosts; empty when it has neither.
        /// </summary>
        public static string RiderKeyOf(Container box)
        {
            if (box == null || !box.IsDynamic) return "";
            if (!string.IsNullOrEmpty(box.RiderKey)) return box.RiderKey;
            var hosted = Nebula.World.NebulaChunks.HostedGridsIn(box.ScopeKey);
            for (int i = 0; i < hosted.Count; i++)
                if (hosted[i] != null && hosted[i].HostContainerId == box.ContainerId) return HostedRiderKeyPrefix + hosted[i].GridKey;
            return "";
        }

        /// <summary>
        /// Carriers that are not persistent, spawned here with authority: once a box has a rider key (the game set one, or
        /// hosted a grid in it), what rests in it is read back with the carriers due (<see cref="PumpCarried"/>). A carrier
        /// handed here keeps what it carries alive and is not read for (its riders came with it).
        /// </summary>
        private void PumpRiderBoxes(float now)
        {
            for (int i = _riderCandidates.Count - 1; i >= 0; i--)
            {
                var carrier = _riderCandidates[i];
                bool gone = carrier == null || !carrier.IsSpawned || !carrier.HasAuthority || carrier.Carried == null;
                string key = gone ? "" : RiderKeyOf(carrier.Carried);
                if (!gone && key.Length == 0 && now - _riderCandidateSince[i] < RiderKeyWaitSeconds) continue;
                _riderCandidates.RemoveAt(i);
                _riderCandidateSince.RemoveAt(i);
                if (key.Length == 0) continue;
                _riderBoxes[key] = carrier.Carried;
                if (!_carriedRequested.TryGetValue(key, out var asked) || asked != null)
                {
                    _carriedRequested[key] = null;
                    _carriersDue.Add(key);
                }
            }
        }

        // ---------------------------------------------------------------------------------------- restore planning

        /// <summary>What the service decided to do with one record when a container's records came back.</summary>
        public enum RestorePlan
        {
            /// <summary>Bring it back here and now.</summary>
            Restore,
            /// <summary>A client owned it: there is no client to own the result, so the game restores it on demand.</summary>
            SkipOwned,
            /// <summary>An entity with that key is already alive in this process.</summary>
            SkipAlive,
            /// <summary>It lives inside a carrier and comes back with it, not with the container.</summary>
            SkipCarried,
            /// <summary>Its saver is still alive and the record is fresh: it may yet arrive by handover.</summary>
            Wait,
        }

        /// <summary>
        /// Whether a record should be restored, given what is alive here and whether the worker that wrote it is
        /// still running. A pure decision, so the rule that keeps a persisted entity from becoming a second copy of a
        /// live one can be reasoned about (and tested) on its own.
        /// </summary>
        public static RestorePlan Plan(PersistedEntityRecord record, bool aliveHere, bool saverAlive, double recordAgeSeconds, float checkpointSeconds)
        {
            if (record == null) return RestorePlan.SkipAlive;
            if (!string.IsNullOrEmpty(record.CarrierKey)) return RestorePlan.SkipCarried;
            if (record.Owned) return RestorePlan.SkipOwned;
            if (aliveHere) return RestorePlan.SkipAlive;
            if (saverAlive && recordAgeSeconds < 2.0 * Mathf.Max(0.1f, checkpointSeconds)) return RestorePlan.Wait;
            return RestorePlan.Restore;
        }

        // ---------------------------------------------------------------------------------------- the frame pass

        /// <summary>Called once per frame by the worker: restores what is due, then checkpoints what is dirty.</summary>
        internal void Update()
        {
            float now = Now();
            // A worker that cannot show the control plane a recent heartbeat may already have been declared dead, and
            // its containers dealt to someone who is restoring them. It neither reads nor writes the store until its
            // heartbeat lands again (docs/persistence-durability.md D8); what changes meanwhile stays dirty.
            if (_worker != null && _worker.IsFenced) return;
            PumpRestores(now);
            PumpRiderBoxes(now);
            PumpCarried();
            PumpWaiting(now);
            PumpCheckpoints(now);
        }

        private void PumpRestores(float now)
        {
            if (!_store.IsConnected) return;
            while (_restoreLoadsInFlight < MaxRestoreLoadsInFlight)
            {
                List<string> batch = null;
                foreach (var kv in _leasedSince)
                {
                    if (now - kv.Value < _config.PersistenceRestoreGraceSeconds) continue;
                    if (_loadRequested.ContainsKey(kv.Key)) continue;
                    // The scope's activation hook comes first when there is one (docs/lifecycle-hooks.md D4). The gate
                    // is asked again every frame and opens on its own deadline, so nothing can wedge a restore here.
                    if (RestoreGate != null && !RestoreGate(kv.Key)) continue;
                    (batch ?? (batch = new List<string>())).Add(kv.Key);
                    if (batch.Count >= MaxContainersPerRestoreLoad) break;
                }
                if (batch == null) return;
                var request = new object();
                for (int i = 0; i < batch.Count; i++) _loadRequested[batch[i]] = request;
                _restoreLoadsInFlight++;
                _store.LoadContainers(batch, loaded => OnRestoreLoaded(batch, request, loaded));
            }
        }

        /// <summary>A restore read came back: judge each container it asked for whose lease is still the one that asked.</summary>
        private void OnRestoreLoaded(List<string> batch, object request, IReadOnlyDictionary<string, IReadOnlyList<PersistedEntityRecord>> loaded)
        {
            using var marker = NebulaMarkers.PersistenceRestore.Auto();
            _restoreLoadsInFlight--;
            for (int i = 0; i < batch.Count; i++)
            {
                string containerId = batch[i];
                if (!_loadRequested.TryGetValue(containerId, out var current) || !ReferenceEquals(current, request)) continue;
                IReadOnlyList<PersistedEntityRecord> records = null;
                loaded?.TryGetValue(containerId, out records);
                // One container's trouble (a prefab that throws on spawn, a hook) must not cost the rest of the batch.
                try { OnContainerRecords(containerId, records); }
                catch (Exception e) { NebulaLog.Error($"persistence: restoring {containerId} failed: {e}"); }
            }
        }

        /// <summary>
        /// Read what the carriers that are due hold: together, at most <see cref="MaxCarriersPerRestoreLoad"/> per
        /// read and at most <see cref="MaxRestoreLoadsInFlight"/> reads waiting. The rest wait for a later frame.
        /// </summary>
        private void PumpCarried()
        {
            if (_carriersDue.Count == 0 || !_store.IsConnected) return;
            while (_carriedLoadsInFlight < MaxRestoreLoadsInFlight && _carriersDue.Count > 0)
            {
                List<string> batch = null;
                int taken = 0;
                while (taken < _carriersDue.Count && (batch == null || batch.Count < MaxCarriersPerRestoreLoad))
                {
                    string key = _carriersDue[taken++];
                    // Despawned, or already asked for since (a stale entry left behind by a despawn and respawn).
                    if (!_carriedRequested.TryGetValue(key, out var asked) || asked != null) continue;
                    var box = CarriedBox(key);
                    if (box == null || box.Carrier == null || !box.Carrier.HasAuthority) { _carriedRequested.Remove(key); continue; }
                    (batch ?? (batch = new List<string>())).Add(key);
                }
                _carriersDue.RemoveRange(0, taken);
                if (batch == null) continue;
                var request = new object();
                for (int i = 0; i < batch.Count; i++) _carriedRequested[batch[i]] = request;
                _carriedLoadsInFlight++;
                _store.LoadCarried(batch, loaded => OnCarriedLoaded(batch, request, loaded));
            }
        }

        /// <summary>A carrier read came back: bring back the cargo of each carrier it asked for that is still the one that asked.</summary>
        private void OnCarriedLoaded(List<string> batch, object request, IReadOnlyDictionary<string, IReadOnlyList<PersistedEntityRecord>> loaded)
        {
            _carriedLoadsInFlight--;
            for (int i = 0; i < batch.Count; i++)
            {
                string key = batch[i];
                if (!_carriedRequested.TryGetValue(key, out var current) || !ReferenceEquals(current, request)) continue;
                _carriedRequested.Remove(key);
                IReadOnlyList<PersistedEntityRecord> records = null;
                loaded?.TryGetValue(key, out records);
                // One carrier's trouble must not cost the rest of the batch.
                try { OnCarriedRecords(key, records); }
                catch (Exception e) { NebulaLog.Error($"persistence: restoring what {key} carries failed: {e}"); }
            }
        }

        private void OnContainerRecords(string containerId, IReadOnlyList<PersistedEntityRecord> records)
        {
            if (records == null || records.Count == 0) { CompleteRestore(containerId, 0); return; }
            var container = ContainerRegistry.FindById(containerId);
            if (container == null || !container.IsOwnedBy(_worker.WorkerId)) return; // the lease moved on while we asked
            int restored = 0;
            float now = Now();
            for (int i = 0; i < records.Count; i++)
            {
                var record = records[i];
                if (record == null || string.IsNullOrEmpty(record.Key)) continue;
                switch (Judge(record, now))
                {
                    case RestorePlan.Restore:
                        // A scene object is never instantiated: its record waits for the worker's scene pass to spawn it.
                        if (record.SceneId != 0) { _sceneRecords[record.SceneId] = record; break; }
                        if (Restore(record) != null) restored++;
                        break;
                    case RestorePlan.Wait:
                        _waiting[record.Key] = record;
                        _waitingUntil[record.Key] = now + _config.PersistenceRestoreGraceSeconds;
                        break;
                }
            }
            if (restored > 0) NebulaLog.Info($"persistence: restored {restored} persisted entities into {containerId}");
            CompleteRestore(containerId, restored);
        }

        /// <summary>
        /// The container's records have been read and judged. Records held back for a handover that may still
        /// arrive (<see cref="RestorePlan.Wait"/>) do not delay this: the restore of what is saved has happened,
        /// and a record that is waiting is one the mesh is about to hand over anyway.
        /// </summary>
        private void CompleteRestore(string containerId, int restored)
        {
            if (string.IsNullOrEmpty(containerId) || _restoreComplete.ContainsKey(containerId)) return;
            _restoreComplete[containerId] = restored;
            try { ContainerRestored?.Invoke(containerId, restored); }
            catch (Exception e) { NebulaLog.Error($"ContainerRestored handler threw: {e}"); }
            // The game's hook, raised from the same call: after the restore, and before the worker's next pass turns
            // this into the scope's Restored acknowledgement (docs/lifecycle-hooks.md D2).
            NebulaLifecycle.RaiseContainerRestored(ContainerRegistry.FindById(containerId), restored);
        }

        private RestorePlan Judge(PersistedEntityRecord record, float now)
        {
            bool aliveHere = Find(record.Key) != null;
            double age = Math.Max(0.0, (DateTime.UtcNow - record.SavedAt).TotalSeconds);
            return Plan(record, aliveHere, IsSaverAlive(record), age, CheckpointSecondsFor(null));
        }

        private bool IsSaverAlive(PersistedEntityRecord record)
        {
            if (string.IsNullOrEmpty(record.SavedBy) || record.SavedBy == _worker.WorkerId) return false;
            var cp = _worker.ControlPlane;
            if (cp == null || !cp.IsConnected) return false;
            var row = cp.FindWorker(record.SavedBy);
            return row != null && cp.IsWorkerAlive(row, _config.WorkerTimeoutSeconds);
        }

        private void PumpWaiting(float now)
        {
            if (_waiting.Count == 0) return;
            _scratchKeys.Clear();
            foreach (var kv in _waitingUntil) if (now >= kv.Value) _scratchKeys.Add(kv.Key);
            for (int i = 0; i < _scratchKeys.Count; i++)
            {
                string key = _scratchKeys[i];
                _waitingUntil.Remove(key);
                if (!_waiting.TryGetValue(key, out var record)) continue;
                _waiting.Remove(key);
                if (Find(key) != null) continue; // it arrived by handover after all: nothing to do
                var container = ResolveContainer(record);
                if (container == null || !container.IsOwnedBy(_worker.WorkerId)) continue;
                if (record.SceneId != 0) { _sceneRecords[record.SceneId] = record; continue; }
                if (Restore(record) != null) NebulaLog.Info($"persistence: restored {record.Key} into {record.ContainerId} after its saver did not hand it over");
            }
            _scratchKeys.Clear();
        }

        private void PumpCheckpoints(float now)
        {
            if (_tracked.Count == 0) return;
            int budget = MaxSavesPerFrame;
            int examined = 0;
            // At most MaxExaminedPerFrame looked at a frame, from where the last frame stopped: with nothing due, every tracked entity was
            // looked at every frame (its dirty variables, its pose against the last save), 1.3 ms a frame at 1,600 entities. A full sweep
            // now takes a few frames, a fraction of a second against checkpoints seconds apart.
            int limit = Math.Min(_tracked.Count, MaxExaminedPerFrame);
            while (examined < limit && budget > 0)
            {
                if (_cursor >= _tracked.Count) _cursor = 0;
                var pe = _tracked[_cursor];
                examined++;
                if (pe == null)
                {
                    _tracked.RemoveAt(_cursor);
                    continue;
                }
                _cursor++;
                var identity = pe.Identity;
                if (identity == null || !identity.IsSpawned || !identity.HasAuthority) continue;
                if (!IsDue(pe, identity, now)) continue;
                SaveNow(identity);
                budget--;
            }
        }

        private bool IsDue(PersistentEntity pe, NetworkIdentity identity, float now)
        {
            float since = now - pe.LastSavedAt;
            if (pe.StampPending) return true; // restored at a new epoch: put the epoch in the store first (D9)
            if (!pe.HasBeenSaved && pe.LastSavedAt == 0f) return true;
            if (since >= CheckpointSecondsFor(pe)) return true;
            if (since < MinSaveIntervalSeconds) return false;
            if (pe.IsDirty || PersistentStateCodec.HasDirtyVars(identity)) return true;
            if (!pe.PersistPose) return false;
            var t = identity.transform;
            if ((t.position - pe.LastSavedPosition).sqrMagnitude >= PoseMoveThreshold * PoseMoveThreshold) return true;
            return Quaternion.Angle(t.rotation, pe.LastSavedRotation) >= PoseTurnThresholdDegrees;
        }

        private float CheckpointSecondsFor(PersistentEntity pe)
        {
            float configured = _config != null ? _config.PersistenceCheckpointSeconds : 5f;
            if (configured <= 0f) configured = 5f;
            return pe != null && pe.CheckpointSeconds > 0f ? pe.CheckpointSeconds : configured;
        }

        // ---------------------------------------------------------------------------------------- worker hooks

        private void OnLeasesChanged()
        {
            // SyncRuntime removes retired boxes before this event. Clear their lease bookkeeping even when
            // the old container no longer exists in either registry list.
            var lost = new List<string>();
            foreach (var id in _leasedSince.Keys)
            {
                var container = ContainerRegistry.FindById(id);
                if (container == null || !container.IsOwnedBy(_worker.WorkerId)) lost.Add(id);
            }
            foreach (var id in lost)
            {
                _leasedSince.Remove(id);
                _loadRequested.Remove(id);
                _restoreComplete.Remove(id);
            }
            float now = Now();
            DateLeases(ContainerRegistry.All, now);
            DateLeases(ContainerRegistry.Runtime, now); // runtime boxes are leased like baked ones; carried containers come back with their carrier
        }

        private void DateLeases(IReadOnlyList<Container> containers, float now)
        {
            for (int i = 0; i < containers.Count; i++)
            {
                var c = containers[i];
                if (c.IsDynamic) continue;
                if (c.IsOwnedBy(_worker.WorkerId))
                {
                    if (!_leasedSince.ContainsKey(c.ContainerId)) _leasedSince[c.ContainerId] = now;
                }
                else if (_leasedSince.Remove(c.ContainerId)) { _loadRequested.Remove(c.ContainerId); _restoreComplete.Remove(c.ContainerId); }
            }
        }

        private void OnEntitySpawned(NetworkIdentity identity)
        {
            var pe = identity != null ? identity.Persistent : null;
            // A carrier that is not persistent, spawned here with authority (a planet the game spawns on every start):
            // what rests in its box comes back once the box has a rider key (D34, PumpRiderBoxes).
            if (pe == null && identity != null && identity.HasAuthority && identity.Carried != null && !_riderCandidates.Contains(identity))
            {
                _riderCandidates.Add(identity);
                _riderCandidateSince.Add(Now());
            }
            if (pe == null) return;
            string key = pe.Key;
            if (string.IsNullOrEmpty(key) && identity.HasAuthority) key = pe.EnsureKey();
            if (string.IsNullOrEmpty(key)) return;

            if (_byKey.TryGetValue(key, out var other) && other != null && other != identity)
            {
                // Two lives of one key: the copy this worker restored loses against the one the mesh handed it.
                var otherPe = other.Persistent;
                if (otherPe != null && _restored.Contains(otherPe) && !_restored.Contains(pe))
                {
                    NebulaLog.Warn($"persistence: {key} arrived as {identity} while the restored {other} was alive; despawning the restored copy");
                    _worker.Despawn(other, keepPersisted: true);
                }
                else if (_restored.Contains(pe))
                {
                    NebulaLog.Warn($"persistence: {key} was restored as {identity} but {other} is already here; despawning the restored copy");
                    _worker.Despawn(identity, keepPersisted: true);
                    return;
                }
            }
            _byKey[key] = identity;
            if (!_tracked.Contains(pe)) _tracked.Add(pe);
            _waiting.Remove(key);
            _waitingUntil.Remove(key);

            // A carrier brings its cargo back with it: read with the other carriers due (PumpCarried). A carrier
            // that spawns again while its read is out is asked for again, and the older answer is dropped.
            if (identity.HasAuthority && identity.Carried != null)
            {
                if (!_carriedRequested.TryGetValue(key, out var asked) || asked != null)
                {
                    _carriedRequested[key] = null;
                    _carriersDue.Add(key);
                }
            }
        }

        private void OnCarriedRecords(string carrierKey, IReadOnlyList<PersistedEntityRecord> records)
        {
            if (records == null || records.Count == 0) return;
            var box = CarriedBox(carrierKey);
            if (box == null || box.Carrier == null || !box.Carrier.HasAuthority) return;
            int restored = 0;
            for (int i = 0; i < records.Count; i++)
            {
                var record = records[i];
                if (record == null || record.Owned || string.IsNullOrEmpty(record.Key)) continue;
                if (Find(record.Key) != null) continue;
                if (Restore(record) != null) restored++;
            }
            if (restored > 0) NebulaLog.Info($"persistence: restored {restored} persisted entities into {box.ContainerId}");
        }

        private void OnEntityDespawned(NetworkIdentity identity)
        {
            int candidate = identity != null ? _riderCandidates.IndexOf(identity) : -1;
            if (candidate >= 0) { _riderCandidates.RemoveAt(candidate); _riderCandidateSince.RemoveAt(candidate); }
            if (identity != null && identity.Carried != null)
            {
                _scratchKeys.Clear();
                foreach (var kv in _riderBoxes) if (kv.Value == null || kv.Value == identity.Carried) _scratchKeys.Add(kv.Key);
                for (int i = 0; i < _scratchKeys.Count; i++) { _riderBoxes.Remove(_scratchKeys[i]); _carriedRequested.Remove(_scratchKeys[i]); }
                _scratchKeys.Clear();
            }
            var pe = identity != null ? identity.Persistent : null;
            if (pe == null) return;
            _tracked.Remove(pe);
            _restored.Remove(pe);
            string key = pe.Key;
            if (!string.IsNullOrEmpty(key) && _byKey.TryGetValue(key, out var held) && held == identity)
            {
                _byKey.Remove(key);
                _carriedRequested.Remove(key); // its cargo is no longer wanted here, whether it was due or asked for
            }
        }

        /// <summary>
        /// Authority is about to leave for another worker: the last word on this entity while we still hold it, so
        /// the next owner's first checkpoint is an update of ours rather than a save racing an older one.
        /// </summary>
        internal void OnHandoverOut(NetworkIdentity identity)
        {
            if (identity != null && identity.Persistent != null && identity.HasAuthority) SaveNow(identity);
        }

        private void OnAuthorityReceived(NetworkIdentity identity, string fromWorkerId)
        {
            var pe = identity != null ? identity.Persistent : null;
            if (pe == null) return;
            pe.LastSavedAt = Now();
            pe.LastSavedPosition = identity.transform.position;
            pe.LastSavedRotation = identity.transform.rotation;
            if (!_tracked.Contains(pe)) _tracked.Add(pe);
            if (!string.IsNullOrEmpty(pe.Key)) _byKey[pe.Key] = identity;
        }

        /// <summary>The worker is about to hand authority over, or about to despawn an entity for good.</summary>
        internal void OnDespawning(NetworkIdentity identity, bool keepPersisted)
        {
            var pe = identity != null ? identity.Persistent : null;
            if (pe == null) return;
            if (keepPersisted)
            {
                if (identity.HasAuthority) SaveNow(identity);
                return;
            }
            if (!string.IsNullOrEmpty(pe.Key))
            {
                _store.Delete(pe.Key);
                _waiting.Remove(pe.Key);
                _waitingUntil.Remove(pe.Key);
                NebulaLog.Debugf($"persistence: forgot {pe.Key}");
            }
        }

        /// <summary>
        /// The worker is about to spawn an unspawned scene entity: if a record for it came back with the container's
        /// lease, apply it first and spawn at the saved epoch + 1. Returns 0 when there is nothing saved for it.
        /// </summary>
        internal uint PrepareSceneEntity(NetworkIdentity identity)
        {
            if (identity == null || identity.SceneId == 0) return 0;
            if (!_sceneRecords.TryGetValue(identity.SceneId, out var record)) return 0;
            _sceneRecords.Remove(identity.SceneId);
            if (identity.Persistent == null) return 0;
            Apply(record, identity);
            _restored.Add(identity.Persistent);
            identity.Persistent.StampPending = true;
            RestoredCount++;
            NebulaLog.Info($"persistence: scene entity {record.Key} restored from its saved state (epoch {record.Epoch + 1})");
            return record.Epoch + 1;
        }

        /// <summary>
        /// The worker is going away: save everything dirty and give the store a few ticks to get the writes out.
        /// Nothing is deleted - the entities live on in the store and come back wherever their containers land.
        /// </summary>
        internal void Shutdown()
        {
            _worker.EntitySpawned -= OnEntitySpawned;
            _worker.EntityDespawned -= OnEntityDespawned;
            _worker.AuthorityReceived -= OnAuthorityReceived;
            ContainerRegistry.LeasesChanged -= OnLeasesChanged;
            // Cargo still due or on its way is not brought back into a worker that is going away.
            _carriersDue.Clear();
            _carriedRequested.Clear();

            if (_worker != null && _worker.IsFenced)
            {
                // Its containers may be restored elsewhere already; a save now could only race the new owner's.
                NebulaLog.Warn("persistence: shutting down while fenced (no recent control-plane heartbeat); nothing saved");
                return;
            }
            int saved = 0;
            for (int i = 0; i < _tracked.Count; i++)
            {
                var pe = _tracked[i];
                var identity = pe != null ? pe.Identity : null;
                if (identity == null || !identity.IsSpawned || !identity.HasAuthority) continue;
                SaveNow(identity);
                saved++;
            }
            for (int i = 0; i < 4; i++) _store.Tick();
            if (saved > 0) NebulaLog.Info($"persistence: saved {saved} entities on shutdown");
        }
    }
}
