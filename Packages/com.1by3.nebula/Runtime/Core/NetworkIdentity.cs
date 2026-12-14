using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nebula
{
    /// <summary>Motion shared by scripted movement, prediction, physics, telemetry, and persistence.</summary>
    public sealed class NetworkMotionState
    {
        /// <summary>
        /// Linear velocity in the entity's own space: frame-local (relative to the ship) inside a physics frame
        /// (<see cref="NetworkIdentity.Space"/>), the scope's own space everywhere else. This is only streamed when a root
        /// NetworkTransform opts in. A change of space converts it (<see cref="PhysicsFrames.ConvertVelocity"/>).
        /// </summary>
        public Vector3 Velocity;
    }

    /// <summary>
    /// Marks a GameObject as a networked entity. Holds the entity's network identity (a 64-bit ID created by the
    /// worker that spawned it, never by a central allocator), its current container, its authority epoch and
    /// which worker/client owns it. Every <see cref="NetworkBehaviour"/> on the object hangs off this.
    /// Add <see cref="NetworkTransform"/> for ongoing transform replication and <see cref="NetworkRigidbody"/>
    /// for worker-simulated physics. An identity alone only synchronizes placement at spawn and container changes.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class NetworkIdentity : MonoBehaviour
    {
        [Tooltip("Set automatically from the NebulaConfig prefab list at spawn time.")]
        public ushort PrefabId = ushort.MaxValue;
        [Tooltip("Non-zero for an entity authored into a scene (assigned when the scene is saved). The worker owning its container spawns it; clients and neighbours bind to their own copy of the scene object. Leave 0 on prefabs.")]
        public uint SceneId;

        [Header("Interest")]
        [Tooltip("How far clients hear about this entity, in metres. 0 uses NebulaConfig.InterestRadius. Raise it for something players should see from far away (a dropship, a boss); the gateway clamps it to InterestMaxRadius. A radius above the mesh default costs more to evaluate, so use it sparingly.")]
        public float RelevanceRadius = 0f;
        [Tooltip("Send this entity to every client whatever the distance. For the few objects a game cannot cull: a match timer, a world boss, a weather driver.")]
        public bool AlwaysRelevant;
        [Tooltip("A number your interest policy can filter on (team markers, quest objects). Nebula only carries it; 0 means no group.")]
        public byte InterestGroup;
        [Tooltip("Far relevance tier, in metres (0, the default, is off). Clients whose focus is beyond this entity's normal radius but within this one see it as a marker: its pose at FarUpdateRate and its spawn facts, nothing else (no variables, no RPCs), through NebulaClient.FarEntities. Not clamped by InterestMaxRadius; each client holds at most InterestFarMaxEntities, nearest first. For what players must see from far away: ships in orbit, outposts. See docs/interest-management.md section 16.")]
        [Min(0f)] public float FarRelevanceRadius = 0f;
        [Tooltip("Far-tier pose updates per second (default 1). Only used when FarRelevanceRadius is set; clamped to 0.1..30.")]
        [Min(0f)] public float FarUpdateRate = 1f;
        [Tooltip("The far tier class this entity is counted in (0, the default class, budgeted by InterestFarMaxEntities). Classes are configured in NebulaConfig.InterestFarClasses, each with its own budget per client, rate, radius and priority, so a crowd of distant people never pushes ships out of a client's far tier. A class's rate and radius, when set, replace this entity's own; a class with a radius makes the entity far relevant even with FarRelevanceRadius 0. See docs/interest-management.md section 16 (D110).")]
        public byte FarClass;

        /// <summary><see cref="FarUpdateRate"/> clamped to <see cref="FarRelevance.MinRate"/>..<see cref="FarRelevance.MaxRate"/>.</summary>
        public float EffectiveFarUpdateRate => FarRelevance.ClampRate(FarUpdateRate);

        /// <summary>Whether this entity is in the far tier at all, once its class has had its say (<see cref="FarClassTable.Resolve"/>).</summary>
        public bool IsFarRelevant(FarClassTable classes)
        {
            if (FarRelevanceRadius > 0f) return true;
            return classes != null && FarClass != 0 && classes.Of(FarClass).Radius > 0f;
        }

        [Header("Relevance")]
        [Tooltip("Ticks between two updates of this entity on the worker that owns it: its NetworkTick, its container and seam checks, and its transform stream. 1 (the default) is every tick. 6 is 10 updates a second; 60 is one. For the many entities that do not need a player's rate: townsfolk, traffic, wildlife. See https://nebula.1by3.co/docs/guides/server-owned-entities")]
        [SerializeField, Range(1, MaxUpdateInterval)] private int _updateInterval = 1;
        [Tooltip("How much this entity's transform updates matter to clients, relative to its distance from them. Normal uses the distance tiers as configured; High is one tier better, Low one tier worse, and Background is updated only inside InterestNearRadius (further away a client sees it only where it comes to rest). See https://nebula.1by3.co/docs/guides/server-owned-entities")]
        [SerializeField] private RelevancePriority _relevancePriority = RelevancePriority.Normal;
        [Tooltip("Seconds without any gateway watching this server-owned entity after which the worker puts it to sleep (dormant: not ticked, not sent). It wakes as soon as a gateway watches its region again. 0 (the default) never puts it to sleep by itself. See https://nebula.1by3.co/docs/guides/server-owned-entities")]
        [SerializeField, Min(0f)] private float _sleepWhenUnobserved;

        /// <summary>The longest <see cref="UpdateInterval"/>: 255 ticks, a little over four seconds.</summary>
        public const int MaxUpdateInterval = 255;

        /// <summary>
        /// Ticks between two updates of this entity on the worker that has authority over it: 1 (the default) is every
        /// tick. On the other ticks Nebula leaves the entity alone: its behaviours' <see cref="NetworkBehaviour.NetworkTick"/>
        /// is not called, its container, handover and ghost band are not checked, and no transform entry is sent for it.
        /// On its update ticks <c>NetworkTick</c> gets the time since the previous one as its <c>deltaTime</c>. Entities
        /// with the same interval are spread over the ticks of the interval by net id, so a crowd does not update all at
        /// once.
        /// <para>
        /// Variables, maps, RPCs and sync-channel behaviours are still sent when they change, and a teleport or a
        /// change of container is sent at once. Set it on the authority, at spawn or at any time after; it travels with
        /// a handover. Clamped to 1..<see cref="MaxUpdateInterval"/>. See <c>docs/server-owned-entities.md</c> D1.
        /// </para>
        /// </summary>
        public int UpdateInterval
        {
            get => _updateInterval;
            set => _updateInterval = value < 1 ? 1 : value > MaxUpdateInterval ? MaxUpdateInterval : value;
        }

        /// <summary>
        /// Set <see cref="UpdateInterval"/> from a rate in updates per second: 60 is every tick, 10 every 6th tick,
        /// 0.5 every 120th. Rounded to whole ticks and clamped as <see cref="UpdateInterval"/> is.
        /// </summary>
        public void SetUpdateRate(float updatesPerSecond)
        {
            if (!(updatesPerSecond > 0f)) { UpdateInterval = MaxUpdateInterval; return; }
            UpdateInterval = Mathf.RoundToInt(NetworkTime.TickRate / updatesPerSecond);
        }

        /// <summary>
        /// How much this entity's transform updates matter to the clients that hold it, relative to its distance
        /// from each of them (<see cref="Nebula.RelevancePriority"/>). The gateway uses it to pick each client's update
        /// rate; it never changes who holds the entity. It travels with the entity's spawn, so a change on the
        /// authority re-announces the entity to the gateways that have it: change it when the entity's role changes,
        /// not every tick.
        /// </summary>
        public RelevancePriority RelevancePriority
        {
            get => _relevancePriority;
            set
            {
                if (_relevancePriority == value) return;
                _relevancePriority = value;
                if (IsSpawned && HasAuthority) RelevanceDirty = true;
            }
        }

        // ---- dormancy (docs/server-owned-entities.md §6) --------------------------------------------------

        /// <summary>
        /// True on the worker that has authority while the entity is dormant: asleep. A dormant entity keeps its
        /// authority, its state and its replicas, but the worker does not tick it (no <see cref="NetworkBehaviour.NetworkTick"/>),
        /// does not check its container or ghost band, and sends no transform updates for it. It is still handed to
        /// another worker when the lease of its container moves there, and stays dormant. False on ghosts and clients.
        /// </summary>
        public bool IsDormant { get; private set; }

        /// <summary>
        /// Worker (the containers pass): where this entity was when its container was last resolved to <see cref="Container"/>, and the registry's
        /// <see cref="ContainerRegistry.TopologyVersion"/> then. Unmoved, with the same boxes and no moving box near, the answer is the same.
        /// </summary>
        internal Vector3 ResolvedAt;
        internal Container ResolvedIn;
        internal uint ResolvedVersion;

        /// <summary>Whether this dormant entity wakes by itself as soon as a gateway watches it (see <see cref="Sleep"/>).</summary>
        public bool WakesOnInterest { get; private set; }

        /// <summary>
        /// Seconds without any gateway watching this entity (no client near enough for a gateway to subscribe its
        /// region) after which the worker puts it to sleep, waking on interest. 0 (the default) never does.
        /// Server-owned entities only; set it on the prefab or on the authority. It travels with a handover.
        /// </summary>
        public float SleepWhenUnobserved
        {
            get => _sleepWhenUnobserved;
            set => _sleepWhenUnobserved = value > 0f ? value : 0f;
        }

        /// <summary>
        /// Put this server-owned entity to sleep from the next tick (<see cref="IsDormant"/>). On that tick the worker
        /// sends one reliable transform entry with its pose and no velocity, so every client holds it where it
        /// rests, and calls <see cref="NetworkBehaviour.OnSleep"/>. With <paramref name="wakeOnInterest"/> it wakes by
        /// itself when a gateway starts to watch it; otherwise only <see cref="Wake"/> wakes it. Call it on the
        /// worker that has authority. An entity a client owns cannot sleep: the call is ignored with a warning.
        /// </summary>
        public void Sleep(bool wakeOnInterest = true)
        {
            if (OwnerClientId != 0)
            {
                NebulaLog.Warn($"{this}: a client owns it, so it cannot sleep; Sleep ignored");
                return;
            }
            if (DriverClientId != 0)
            {
                NebulaLog.Warn($"{this}: client {DriverClientId} drives it, so it cannot sleep; Sleep ignored");
                return;
            }
            if (IsSpawned && !HasAuthority)
            {
                NebulaLog.Warn($"{this}: Sleep called on a copy without authority; ignored");
                return;
            }
            _pendingDormancy = PendingDormancy.Sleep;
            _pendingWakeOnInterest = wakeOnInterest;
        }

        /// <summary>
        /// Wake this entity from the next tick: it is ticked, checked and sent again, from where it slept, and
        /// <see cref="NetworkBehaviour.OnWake"/> is called. Does nothing to an entity that is not asleep.
        /// </summary>
        public void Wake()
        {
            if (IsDormant || _pendingDormancy == PendingDormancy.Sleep) _pendingDormancy = PendingDormancy.Wake;
        }

        private enum PendingDormancy : byte { None, Sleep, Wake }
        private PendingDormancy _pendingDormancy;
        private bool _pendingWakeOnInterest;
        /// <summary>The tick it fell asleep: publish one reliable, settled entry where it rests.</summary>
        internal bool SettleThisTick;
        /// <summary>Whether no gateway watched it on the last publish, and since which tick (<see cref="SleepWhenUnobserved"/>).</summary>
        internal bool Unobserved;
        internal uint UnobservedSinceTick;

        /// <summary>Asleep, or falling asleep on the next tick: what a handover carries.</summary>
        internal bool DormantForHandover => _pendingDormancy == PendingDormancy.Sleep || (IsDormant && _pendingDormancy != PendingDormancy.Wake);

        /// <summary>Whether a handover carries "wakes on interest" with <see cref="DormantForHandover"/>.</summary>
        internal bool WakesOnInterestForHandover => _pendingDormancy == PendingDormancy.Sleep ? _pendingWakeOnInterest : WakesOnInterest;

        /// <summary>Take the dormancy that arrived with a handover, without calling any hook: the entity was already asleep.</summary>
        internal void ApplyCarriedDormancy(bool dormant, bool wakeOnInterest, float sleepWhenUnobserved)
        {
            IsDormant = dormant;
            WakesOnInterest = dormant && wakeOnInterest;
            _pendingDormancy = PendingDormancy.None;
            SleepWhenUnobserved = sleepWhenUnobserved;
            Unobserved = false;
            if (dormant) Motion.Velocity = Vector3.zero;
        }

        /// <summary>Apply a Sleep or Wake asked for since the last tick. Called by <see cref="BeginTick"/>.</summary>
        private void ApplyPendingDormancy()
        {
            var pending = _pendingDormancy;
            _pendingDormancy = PendingDormancy.None;
            if (pending == PendingDormancy.Sleep && !IsDormant)
            {
                IsDormant = true;
                WakesOnInterest = _pendingWakeOnInterest;
                SettleThisTick = true;
                Motion.Velocity = Vector3.zero;
                for (int b = 0; b < Behaviours.Length; b++)
                {
                    try { Behaviours[b].OnSleep(); }
                    catch (Exception ex) { NebulaLog.Error($"OnSleep on {this} threw: {ex}"); }
                }
            }
            else if (pending == PendingDormancy.Sleep) WakesOnInterest = _pendingWakeOnInterest;
            else if (pending == PendingDormancy.Wake && IsDormant)
            {
                IsDormant = false;
                WakesOnInterest = false;
                Unobserved = false;
                ResetUpdatePhase();
                for (int b = 0; b < Behaviours.Length; b++)
                {
                    try { Behaviours[b].OnWake(); }
                    catch (Exception ex) { NebulaLog.Error($"OnWake on {this} threw: {ex}"); }
                }
            }
        }

        /// <summary>Something changed on it that the per-entity publish pass must send (variables, maps, sync state, audiences, priority).</summary>
        internal bool HasPendingChanges => VarsDirty || MapsDirty || SyncDirty || AudienceChangedThisTick || RelevanceDirty || DriverDirty || SyncSettlesPending > 0;

        /// <summary>
        /// Distance-rated sync behaviors that changed and have not yet sent the reliable keyframe they owe once they
        /// settle (<see cref="NetworkBehaviour.SyncDistanceRating"/>). Keeps a sleeping entity in the publish pass
        /// until it has.
        /// </summary>
        internal int SyncSettlesPending;

        /// <summary>The priority changed on the authority and the gateways that hold the entity have not been told yet.</summary>
        internal bool RelevanceDirty;

        /// <summary>Take the priority that arrived with a ghost spawn or a handover, without announcing it again.</summary>
        internal void ApplyCarriedPriority(RelevancePriority priority) => _relevancePriority = priority;
        /// <summary>The tick this entity was last updated on its authority, when <see cref="HasUpdated"/>.</summary>
        internal uint LastUpdateTick;
        internal bool HasUpdated;
        /// <summary>Set by the worker at the start of each tick: whether this tick is one of the entity's update ticks.</summary>
        internal bool DueThisTick = true;
        /// <summary>With <see cref="DueThisTick"/>: the <c>deltaTime</c> this update's <c>NetworkTick</c> is given.</summary>
        internal float UpdateDelta;

        /// <summary>
        /// Decide, once at the start of a tick, whether the entity updates on it (<see cref="DueThisTick"/>) and, if it
        /// does, over how much time (<see cref="UpdateDelta"/>). Every pass of the worker's tick reads the answer.
        /// </summary>
        internal void BeginTick(uint tick, float tickInterval)
        {
            SettleThisTick = false;
            if (_pendingDormancy != PendingDormancy.None) ApplyPendingDormancy();
            // Asleep: nothing is due until it wakes (docs/server-owned-entities.md §6).
            if (IsDormant) { DueThisTick = false; return; }
            // A driven entity runs its driver's input every tick, whatever its interval (docs/driven-vehicles.md D4).
            if (_updateInterval <= 1 || DriverClientId != 0) { DueThisTick = true; UpdateDelta = tickInterval; LastUpdateTick = tick; HasUpdated = true; return; }
            DueThisTick = IsDueAt(tick);
            if (!DueThisTick) return;
            UpdateDelta = UpdateDeltaTime(tick, tickInterval);
            LastUpdateTick = tick;
            HasUpdated = true;
        }

        /// <summary>Forget the update phase: the next tick is an update tick. Called when authority arrives.</summary>
        internal void ResetUpdatePhase()
        {
            HasUpdated = false;
            DueThisTick = true;
        }

        /// <summary>
        /// Whether <paramref name="tick"/> is one of this entity's update ticks (<see cref="UpdateInterval"/>). An entity
        /// that has never been updated on this worker is due at once, so a spawn or a handover is never left waiting.
        /// </summary>
        internal bool IsDueAt(uint tick)
        {
            int interval = _updateInterval;
            if (interval <= 1 || !HasUpdated || DriverClientId != 0) return true;
            // A tick at or behind the last update (a clock step back) is not a new update; a gap as long as the
            // interval is one whatever the stagger says, so a late or re-phased entity catches up at once.
            if (tick <= LastUpdateTick) return false;
            if (tick - LastUpdateTick >= (uint)interval) return true;
            return (tick + (uint)(NetId % (ulong)interval)) % (uint)interval == 0;
        }

        /// <summary>Seconds of simulation this update stands for: the ticks since the previous update, at least one.</summary>
        internal float UpdateDeltaTime(uint tick, float tickInterval)
        {
            if (!HasUpdated || tick <= LastUpdateTick) return tickInterval * _updateInterval;
            uint elapsed = tick - LastUpdateTick;
            if (elapsed > MaxUpdateInterval) elapsed = MaxUpdateInterval;
            return tickInterval * elapsed;
        }

        [Header("Cohesion")]
        [Tooltip("Entities sharing a non-zero cohesion group must be simulated by one worker: a handover of any member takes the others with it, and the planner treats their containers as one item. Set it here for a group that is authored (a ragdoll, a turret and its mount) or call JoinCohesionGroup at runtime. 0 means no group. See https://nebula.1by3.co/docs/guides/cohesion")]
        [SerializeField] private uint _cohesionGroup;

        [Header("Cost")]
        [Tooltip("What this entity costs to simulate, as a multiplier on its category weight in NebulaConfig.CostWeights. 1 (the default) leaves balancing exactly as it was; 8 on a raid boss and 0.25 on an ambient critter tell the planner and the scaler that they are not the same machine. NebulaCost.EntityWeight can override it at spawn; NetworkIdentity.SetCostWeight overrides both.")]
        public float CostWeight = 1f;

        /// <summary>
        /// The multiplier this entity actually carries right now (see <see cref="NebulaCost"/> for how it is
        /// chosen). It is computed at spawn, travels with the entity through ghosting and handover, and only
        /// changes when the game calls <see cref="SetCostWeight"/>: never per tick. Multiply it by the entity's
        /// category weight in <see cref="CostWeights"/> to get what the mesh thinks it costs.
        /// </summary>
        public float EffectiveCostWeight { get; private set; } = 1f;

        /// <summary>
        /// Say what this entity costs from now on, overruling both <see cref="CostWeight"/> and
        /// <see cref="NebulaCost.EntityWeight"/>. The value is clamped to [0, <see cref="NebulaCost.MaxWeight"/>]
        /// and travels with the entity: the worker it hands over to reports the same cost for it.
        /// </summary>
        public void SetCostWeight(float weight)
        {
            EffectiveCostWeight = NebulaCost.Clamp(weight);
            _costWeightPinned = true;
        }

        /// <summary>Re-ask <see cref="NebulaCost"/> for this entity's weight, unless the game pinned one with <see cref="SetCostWeight"/>.</summary>
        internal void RecomputeCostWeight()
        {
            if (_costWeightPinned) return;
            EffectiveCostWeight = NebulaCost.Evaluate(this);
        }

        /// <summary>
        /// Take the weight that arrived with the entity's state (a ghost spawn or a handover). It is pinned: the
        /// receiving worker does not re-ask the callback, so an entity reports the same cost wherever it is
        /// simulated (docs/cost-telemetry.md, D4).
        /// </summary>
        internal void ApplyCarriedCostWeight(float weight)
        {
            EffectiveCostWeight = NebulaCost.Clamp(weight);
            _costWeightPinned = true;
        }

        private bool _costWeightPinned;

        [Header("Ghost band")]
        [Tooltip("How the ghost band measures this entity. None (the default) measures from the entity's root position. Explicit measures from the Extent box. Colliders measures from a box around the entity's own colliders. Give a large entity (a building, a structure, a big ship) an extent so that every worker whose container its body comes near holds a ghost of it. See https://nebula.1by3.co/docs/concepts/containers-and-handover")]
        [SerializeField] private EntityExtentSource _extentSource;
        [Tooltip("The extent box in the entity's local space, used when the source is Explicit. The root's rotation and scale apply to it, as they do to a BoxCollider on the root.")]
        [SerializeField] private Bounds _extent = new Bounds(Vector3.zero, Vector3.one);

        /// <summary>
        /// With <see cref="EntityExtentSource.Colliders"/>, the box is computed again at least this often, in ticks
        /// of the worker that holds authority: once a second. Nothing tells Nebula that a collider deeper than a direct
        /// child changed; call <see cref="RefreshExtent"/> when a change must count sooner.
        /// </summary>
        public static int ColliderExtentRefreshTicks => NetworkTime.SecondsToTicks(1.0);

        private Bounds _colliderExtent;
        private bool _hasColliderExtent;
        private bool _colliderExtentStale = true;
        private uint _colliderExtentTick;

        /// <summary>
        /// Where this entity's extent comes from (<c>docs/entity-extents.md</c>). With
        /// <see cref="EntityExtentSource.None"/>, the default, the ghost band measures from the entity's root
        /// position, as it always has. With an extent it measures from the extent's box, so the entity is ghosted to
        /// every worker whose container the box comes within <see cref="NebulaConfig.GhostBandMargin"/> of. An
        /// extent never changes which worker has authority: that still follows the root position.
        /// </summary>
        public EntityExtentSource ExtentSource => _extentSource;

        /// <summary>
        /// The extent was set at runtime (<see cref="SetExtent"/>, <see cref="UseColliderExtent"/>,
        /// <see cref="ClearExtent"/>, or received with a handover or a restore) rather than authored. Only such an
        /// extent is carried by a handover and saved by a <see cref="PersistentEntity"/>; an authored one comes with
        /// the prefab on every process.
        /// </summary>
        public bool ExtentChangedAtRuntime { get; private set; }

        /// <summary>
        /// The extent box in the entity's local space: the authored or set box for
        /// <see cref="EntityExtentSource.Explicit"/>, the box around the colliders for
        /// <see cref="EntityExtentSource.Colliders"/> (computed now if it never was), and an empty box at the origin
        /// when there is none. Use <see cref="TryGetExtent"/> to tell "no extent" apart.
        /// </summary>
        public Bounds Extent => TryGetExtent(out var box) ? box : default;

        /// <summary>
        /// The extent box in the entity's local space, if the entity has one: always for
        /// <see cref="EntityExtentSource.Explicit"/>, and for <see cref="EntityExtentSource.Colliders"/> when at least
        /// one collider counts (enabled, not a trigger, and not under another <see cref="NetworkIdentity"/>).
        /// </summary>
        public bool TryGetExtent(out Bounds localBounds)
        {
            switch (_extentSource)
            {
                case EntityExtentSource.Explicit:
                    localBounds = _extent;
                    return true;
                case EntityExtentSource.Colliders:
                    if (_colliderExtentStale) ComputeColliderExtent(_colliderExtentTick);
                    localBounds = _colliderExtent;
                    return _hasColliderExtent;
                default:
                    localBounds = default;
                    return false;
            }
        }

        /// <summary>
        /// Give the entity an explicit extent: a box in its local space (the root's rotation and scale apply to it).
        /// Call it on the authority when the entity's shape changes, for example after a structure is edited; the next
        /// tick's ghost band uses it. The box travels with a handover and is saved by a <see cref="PersistentEntity"/>.
        /// A negative size is taken as its absolute value.
        /// </summary>
        public void SetExtent(Bounds localBounds)
        {
            var size = localBounds.size;
            localBounds.size = new Vector3(Mathf.Abs(size.x), Mathf.Abs(size.y), Mathf.Abs(size.z));
            _extentSource = EntityExtentSource.Explicit;
            _extent = localBounds;
            ChangedAtRuntime();
        }

        /// <summary>
        /// Measure the entity by its own colliders from now on: every enabled, non-trigger collider on an active
        /// object under it whose nearest <see cref="NetworkIdentity"/> is this one. The box is computed when it is next
        /// needed, then again every <see cref="ColliderExtentRefreshTicks"/> ticks, when a direct child is added or
        /// removed, and after <see cref="RefreshExtent"/> is called.
        /// </summary>
        public void UseColliderExtent()
        {
            _extentSource = EntityExtentSource.Colliders;
            _colliderExtentStale = true;
            ChangedAtRuntime();
        }

        /// <summary>Remove the entity's extent: the ghost band measures from its root position again, as for any entity.</summary>
        public void ClearExtent()
        {
            _extentSource = EntityExtentSource.None;
            ChangedAtRuntime();
        }

        /// <summary>
        /// Compute a <see cref="EntityExtentSource.Colliders"/> extent again now, after the game added, removed,
        /// resized or switched a collider. Does nothing for another source.
        /// </summary>
        public void RefreshExtent()
        {
            if (_extentSource == EntityExtentSource.Colliders) _colliderExtentStale = true;
        }

        private void ChangedAtRuntime()
        {
            ExtentChangedAtRuntime = true;
            Persistent?.MarkDirty();
        }

        /// <summary>
        /// The ghost band's read of the extent on the authority at <paramref name="tick"/>: a collider extent is
        /// computed again when it is stale or <see cref="ColliderExtentRefreshTicks"/> old.
        /// </summary>
        internal bool TryGetExtentForBand(uint tick, out Bounds localBounds)
        {
            if (_extentSource == EntityExtentSource.None) { localBounds = default; return false; }
            if (_extentSource == EntityExtentSource.Colliders && (_colliderExtentStale || tick - _colliderExtentTick >= ColliderExtentRefreshTicks))
                ComputeColliderExtent(tick);
            return TryGetExtent(out localBounds);
        }

        private void ComputeColliderExtent(uint tick)
        {
            _hasColliderExtent = EntityExtents.TryComputeColliderExtent(this, out _colliderExtent);
            _colliderExtentStale = false;
            _colliderExtentTick = tick;
        }

        /// <summary>
        /// Take an extent that arrived with the entity (a handover, a restore): the sender's runtime extent replaces
        /// the prefab's. It counts as set at runtime, so it travels on, but it does not mark the entity dirty.
        /// </summary>
        internal void ApplyCarriedExtent(EntityExtentSource source, Bounds localBounds)
        {
            _extentSource = source;
            if (source == EntityExtentSource.Explicit) _extent = localBounds;
            _colliderExtentStale = true;
            ExtentChangedAtRuntime = true;
        }

        // A direct child came or went: a Colliders extent is computed again at the next ghost band.
        private void OnTransformChildrenChanged() => _colliderExtentStale = true;

        /// <summary>Authored into a scene rather than spawned from a prefab: the object belongs to its scene and is bound, never instantiated or destroyed, by the network (see <see cref="SceneEntities"/>).</summary>
        public bool IsSceneEntity => SceneId != 0;

        /// <summary>
        /// A worker holds this ghost only to pose a proxy of it through a portal (<c>docs/portals.md</c> D29): its colliders are off, so it is no body in its
        /// scope's physics scene on this worker, and <see cref="PortalProxy"/>s of it stand in the scene of the side the worker holds.
        /// </summary>
        public bool IsPortalGhost { get; internal set; }

        public ulong NetId { get; internal set; }
        public ulong OwnerClientId { get; internal set; }
        /// <summary>
        /// The owning player's identity across sessions (<see cref="PlayerIdentity"/>): the same string every time
        /// that player connects, on every worker and client. Empty for entities no player owns. Key player records
        /// on it (for example a <see cref="PersistentEntity.Key"/>); <see cref="OwnerClientId"/> changes every session.
        /// </summary>
        public string OwnerIdentity { get; internal set; } = "";
        /// <summary>
        /// Workers only: the claims of the owning player's verified sign-in token that the mesh forwards
        /// (<see cref="NebulaConfig.ForwardedClaims"/>), by claim name, with every value as a string (<c>"true"</c>,
        /// <c>"42"</c>, <c>"alice"</c>). Gate game features on them, for example an admin role:
        /// <c>entity.OwnerClaims.TryGetValue("is_admin", out var v) &amp;&amp; v == "true"</c>.
        /// <para>
        /// Empty, never null, for entities no player owns, for anonymous players, for claims the token lacks and on
        /// clients, which are never sent claims. Like <see cref="OwnerIdentity"/> it travels with the entity through
        /// ghosting and handover, and it is refreshed when the player reconnects with a newer token. Only claims
        /// from a token the gateway verified are ever here, so a client cannot forge them.
        /// </para>
        /// </summary>
        public IReadOnlyDictionary<string, string> OwnerClaims { get; internal set; } = PlayerClaims.Empty;

        /// <summary>The owning player's forwarded claim <paramref name="name"/> (<see cref="OwnerClaims"/>); false when there is none.</summary>
        public bool TryGetOwnerClaim(string name, out string value)
        {
            value = null;
            return name != null && OwnerClaims.TryGetValue(name, out value);
        }
        /// <summary>The owning client is a headless bot. Informational (dashboard/overlay); carried through handover.</summary>
        public bool OwnerIsBot { get; internal set; }
        /// <summary>
        /// No client owns this entity: whichever worker is authoritative drives it (a <see cref="PredictedBehaviour{TInput}"/>
        /// gets its input from <c>GatherServerInput</c>). What the game calls it (NPC, monster, vehicle) is up to the
        /// game; it costs no client process and no gateway connection. Carried through ghosting and handover.
        /// </summary>
        public bool IsServerDriven { get; internal set; }
        /// <summary>
        /// For a player's pawn: whether the player who owns it is connected. False from the moment the player's link
        /// drops, or the gateway's link to the worker does, while the worker keeps the pawn for
        /// <see cref="NebulaConfig.SessionReclaimSeconds"/>; true again when the player reconnects within that time.
        /// Always true for an entity no client owns. Replicated: the worker that owns the pawn, every worker holding
        /// a ghost of it and every client holding it see the same value, and it travels with the pawn in a handover.
        /// Use it to mark players who are away; <see cref="OwnerConnectedChanged"/> says when it changes. The
        /// worker's own hooks are <see cref="NebulaGameMode.OnPlayerDisconnected"/> and
        /// <see cref="NebulaGameMode.OnPlayerReconnected"/>.
        /// </summary>
        public bool IsOwnerConnected { get; private set; } = true;
        /// <summary>
        /// <see cref="IsOwnerConnected"/> changed on this copy; the argument is the new value. Raised on the owning
        /// worker, on workers holding a ghost, and on clients, each when its copy learns of the change.
        /// </summary>
        public event Action<bool> OwnerConnectedChanged;

        /// <summary>Set <see cref="IsOwnerConnected"/>, raising <see cref="OwnerConnectedChanged"/> when it changes.</summary>
        internal void SetOwnerConnected(bool connected)
        {
            if (IsOwnerConnected == connected) return;
            IsOwnerConnected = connected;
            try { OwnerConnectedChanged?.Invoke(connected); }
            catch (Exception e) { NebulaLog.Error($"OwnerConnectedChanged handler on {this} threw: {e}"); }
        }
        /// <summary>Monotonic authority epoch; bumped on every authority change. Stale-epoch messages are dropped everywhere.</summary>
        public uint Epoch { get; internal set; }
        /// <summary>
        /// The cohesion group this entity belongs to, or 0 for none: the game's promise that every member is
        /// simulated by one worker and moves between workers as a unit (<see cref="CohesionGroups"/>,
        /// <c>docs/cohesion-hints.md</c>). Authored in the inspector or set at runtime with
        /// <see cref="JoinCohesionGroup"/>; it travels with the entity in the spawn, ghost and handover messages,
        /// so every worker holding a copy knows it. The ids are the game's own - any non-zero number both sides of
        /// an interaction agree on.
        /// </summary>
        public uint CohesionGroup => _cohesionGroup;

        /// <summary>
        /// Put this entity in a cohesion group, leaving the one it was in. The authority's value is the one that
        /// counts: it is what a handover expands and what the worker reports to the orchestrator. Ghosts and client
        /// replicas learn the new value with the next spawn, ghost spawn or handover of the entity, so join before
        /// the interaction that needs the group rather than in the middle of it (<c>docs/cohesion-hints.md</c>, D3).
        /// </summary>
        /// <param name="group">A non-zero group id. 0 is <see cref="LeaveCohesionGroup"/>.</param>
        public void JoinCohesionGroup(uint group)
        {
            if (_cohesionGroup == group) return;
            CohesionGroups.Unregister(this, _cohesionGroup);
            _cohesionGroup = group;
            if (Initialized) CohesionGroups.Register(this);
        }

        /// <summary>Leave the cohesion group this entity is in, if any. Nothing else about the entity changes.</summary>
        public void LeaveCohesionGroup() => JoinCohesionGroup(0);

        /// <summary>The grid keys this entity said it needs no chunks of (<see cref="SetChunkInterest"/>); null while there are none.</summary>
        private List<string> _chunkOptOuts;

        /// <summary>
        /// Say whether this entity needs the chunks of one chunk grid around it right now.
        /// An entity that needs none of grid <paramref name="gridKey"/> (a <see cref="Nebula.World.RuntimeGrid.GridKey"/>)
        /// leases none on its worker (<see cref="Nebula.World.RuntimeGridAllocator"/> does not count it as a pawn of that
        /// grid), and the client it belongs to is sent no window of that grid's chunks around it; it is filed where Nebula
        /// files any entity with no chunk under it. Everyone riding in a carrier this entity is, at any depth, follows it:
        /// set it on a ship and its crew lease nothing of that grid either. Setting it back to wanted leases the ring and
        /// lead again, nearest first and paced by <see cref="Nebula.World.RuntimeGridAllocator.RequestsPerTick"/>.
        /// <para>
        /// The state is local to this process and does not replicate: the worker that has the entity's authority sets it for
        /// its leases, and the owning client sets it on its own copy (its pawn, or a carrier its pawn rides in) for the rows
        /// it is sent. Both usually apply the same rule to the same state, such as a vehicle's height over the ground.
        /// </para>
        /// </summary>
        /// <param name="gridKey">The grid's key: a scope's root grid is keyed by its scope key, a hosted grid by its own.</param>
        /// <param name="wanted">False: this entity needs none of the grid's chunks now. True (the default state): it does.</param>
        public void SetChunkInterest(string gridKey, bool wanted)
        {
            if (gridKey == null) return;
            if (wanted)
            {
                if (_chunkOptOuts == null || !_chunkOptOuts.Remove(gridKey)) return;
                if (_chunkOptOuts.Count == 0) _chunkOptOuts = null;
            }
            else
            {
                if (_chunkOptOuts == null) _chunkOptOuts = new List<string>(1);
                else if (_chunkOptOuts.Contains(gridKey)) return;
                _chunkOptOuts.Add(gridKey);
            }
        }

        /// <summary>Whether this entity itself (not a carrier it rides in) said it needs no chunks of <paramref name="gridKey"/>.</summary>
        public bool OptsOutOfChunks(string gridKey) => _chunkOptOuts != null && gridKey != null && _chunkOptOuts.Contains(gridKey);

        /// <summary>
        /// Whether this entity needs the chunks of grid <paramref name="gridKey"/> around it: false when it, or any carrier it
        /// rides in, said it needs none (<see cref="SetChunkInterest"/>).
        /// </summary>
        public bool WantsChunksOf(string gridKey)
        {
            if (gridKey == null) return true;
            var e = this;
            // A carrier chain is a few links deep; the bound only guards a malformed cycle.
            for (int hops = 0; hops < 32 && e != null; hops++)
            {
                if (e.OptsOutOfChunks(gridKey)) return false;
                var c = e.Container;
                while (c != null && !c.IsDynamic) c = c.Parent;
                e = c != null ? c.Carrier : null;
            }
            return true;
        }

        /// <summary>The grid keys this entity itself opted out of (<see cref="SetChunkInterest"/>); empty while there are none.</summary>
        public IReadOnlyList<string> ChunkOptOuts => (IReadOnlyList<string>)_chunkOptOuts ?? System.Array.Empty<string>();

        public Container Container { get; internal set; }
        /// <summary>
        /// The entity is fixed to <see cref="Container"/> (<see cref="FrameAttachment"/>): its authority's tick does not
        /// re-resolve its container from its position, and no <see cref="Portal"/> moves it. The owner check
        /// still runs, so it is handed to whichever worker owns the container. Local to the authority; a handover or a
        /// restore sets it again (<c>docs/frame-bodies.md</c> D8).
        /// </summary>
        internal bool ContainerPinned;
        /// <summary>
        /// Nebula's own bookkeeping entity (the carrier of a chunk's <see cref="Nebula.World.ChunkState"/>), not
        /// something the game simulates: worker telemetry leaves it out of a container's occupancy and cost, so it
        /// never keeps a scope from looking idle (docs/chunk-state.md D7).
        /// </summary>
        internal bool ExcludeFromOccupancy;
        /// <summary>The entity's simulation scope. Zero is the public world.</summary>
        public ulong InstanceId => Container != null ? Container.InstanceId : 0;
        /// <summary>
        /// The opaque scope key of the entity's simulation scope (<see cref="Container.ScopeKey"/> of the current
        /// container): <see cref="EntityLocation.PublicScope"/> (empty) in the public world or in no container, the
        /// instance key inside an instance. Never null.
        /// </summary>
        public string ScopeKey => Container != null ? Container.ScopeKey : EntityLocation.PublicScope;
        /// <summary>
        /// Where the entity durably is right now (<see cref="EntityLocation"/>): its scope key, its container's id
        /// and its pose in that container's local space (<see cref="LocalPosition"/>, <see cref="LocalRotation"/>).
        /// The same value on every process that holds the entity, and the value <see cref="PersistedEntityRecord.Location"/>
        /// saves for a persistent entity in a static or runtime container; it does not change on a handover.
        /// </summary>
        public EntityLocation Location => EntityLocation.Of(Container, LocalPosition, LocalRotation);
        /// <summary>Use this scene for raycasts and overlap tests to exclude entities in other instances.</summary>
        public PhysicsScene PhysicsScene => gameObject.scene.GetPhysicsScene();

        /// <summary>
        /// The physics frame this entity lives in (<see cref="Nebula.Container.InnerSpace"/> of its container), or null in
        /// its scope's own space. Inside a frame its transform reads frame-local coordinates in simulation space
        /// (<c>docs/container-tree.md</c> D11).
        /// </summary>
        public Container Space => Container != null ? Container.InnerSpace : null;

        /// <summary>A position in this entity's space as a position in its scope's own space (<see cref="PhysicsFrames.ToScope"/>).</summary>
        public Vector3 ToScope(Vector3 position) => PhysicsFrames.ToScope(position, Space);

        /// <summary>A position in the scope's own space (a part of a ship, a door, a quest giver) in this entity's space.</summary>
        public Vector3 FromScope(Vector3 position) => PhysicsFrames.FromScope(position, Space);

        /// <summary>
        /// Authority: put the entity at a pose given in its scope's own space (a respawn point, a warp target), leaving
        /// any physics frame it is in first. Writing such a pose straight onto the transform of an entity inside a
        /// frame would put it at those numbers in the frame's coordinates. When the target is inside a frame (a ship's
        /// interior), the entity lands in that frame at the matching frame-local pose. Outside frames this is a plain
        /// assignment; the next tick resolves the container as usual.
        /// </summary>
        public void PlaceInScope(Vector3 position, Quaternion rotation)
        {
            if (Space != null && !PhysicsFrames.RendersFrames)
            {
                var target = ContainerRegistry.Find(position, null, InstanceId, this);
                SetContainer(target);
            }
            SetScopePose(position, rotation);
        }

        /// <summary>
        /// Authority: put the entity at a pose given in <paramref name="frame"/>'s frame-local coordinates (a pad on a
        /// planet whose carrier is a framed container, a seat in a ship's interior), in the deepest container of that
        /// frame holding the point: one of the frame's own fixed or carried boxes (a ship's interior in it is entered as
        /// <see cref="ContainerRegistry.Resolve"/> enters it), or the framed container itself. The pose goes from the frame
        /// to the container the entity lands in composed in double (<see cref="PhysicsFrames.ConvertLocal(Double3, Container, Container)"/>),
        /// never through the scope's own space, so it is exact however far the frame's carrier stands from the scope's
        /// origin; <see cref="PlaceInScope"/> rounds a pose there to a float's spacing at that distance (32 m at 300,000 km).
        /// What clients receive is the container-local pose this leaves on the entity.
        /// <para>
        /// <paramref name="frame"/> must have a physics frame of its own on this process and be in the entity's scope;
        /// to move it into another scope, prepare a transfer and commit it with
        /// <see cref="NebulaWorker.TryCommitTransfer(InstanceTransfer, Container, Double3, Quaternion)"/>. Null is the
        /// scope's own space: the same as <see cref="PlaceInScope"/>. On a client, where frames are drawn rather than
        /// simulated, the container is left as it is and only the pose is written.
        /// </para>
        /// </summary>
        /// <param name="frame">The framed container (<see cref="Container.OwnPhysicsFrame"/>) whose coordinates the pose is in, or null for the scope's own space.</param>
        /// <param name="localPosition">The position in the frame's own coordinates (<see cref="PhysicsFrame.SimulationToLocal"/>, independent of its floating origin).</param>
        /// <param name="localRotation">The rotation in the frame's coordinates.</param>
        public void PlaceInFrame(Container frame, Double3 localPosition, Quaternion localRotation)
        {
            if (frame == null) { PlaceInScope(localPosition.ToVector3(), localRotation); return; }
            if (!frame.OwnPhysicsFrame || frame.Frame == null)
                throw new ArgumentException($"{frame.ContainerId} has no physics frame on this process", nameof(frame));
            if (frame.InstanceId != InstanceId)
                throw new InvalidOperationException($"{frame.ContainerId} is in another scope than {this}: commit a transfer into it instead");
            if (!PhysicsFrames.RendersFrames)
            {
                // Only to find the box, in the simulation space of the cluster that owns the place: the pose itself stays in double.
                Container into;
                using (PhysicsFrames.Enter(frame.Frame.ClusterAt(localPosition) ?? frame.Frame.Cluster))
                {
                    var point = frame.Frame.LocalToSimulation(localPosition);
                    var found = ContainerRegistry.FindInSpace(point, null, InstanceId, this, frame) ?? frame;
                    into = ContainerRegistry.EnterFrames(found, frame, point, InstanceId, this);
                }
                SetContainer(into);
            }
            SetFramePose(frame, localPosition, localRotation);
        }

        /// <summary>
        /// Authority: put the entity at an absolute point of its scope (a warp drop-out, a respawn, a saved place), in the
        /// deepest container holding it, frames entered (<c>docs/frame-clusters.md</c> D33). The container is set before the
        /// pose is written, and the pose goes in composed in double, so it is exact however far the point is from where the
        /// entity stood. In a scope simulated in clusters the point is read about the cluster that owns it (the claim that
        /// holds it, or one reserved there), where <see cref="PlaceInScope"/> with a point from
        /// <see cref="ContainerRegistry.ToFrame(Double3, ulong)"/> would read it about the entity's own cluster and land
        /// somewhere else. False when no container holds the point (no chunk leased there yet): the entity is left as it
        /// was; lease the place and try again. On a client, where frames are drawn rather than simulated, only the pose is
        /// written and the answer is true.
        /// </summary>
        /// <param name="absolute">The point in the scope's absolute coordinates.</param>
        /// <param name="rotation">The rotation in the scope's own space.</param>
        /// <returns>Whether the entity was placed.</returns>
        public bool PlaceAtAbsolute(Double3 absolute, Quaternion rotation)
        {
            if (PhysicsFrames.RendersFrames)
            {
                PlaceInScope(ContainerRegistry.ToScopeSpace(absolute, InstanceId), rotation);
                return true;
            }
            var into = ContainerRegistry.FindAtAbsolute(absolute, InstanceId, this, out var frame, out var local, ref rotation);
            if (into == null) return false;
            SetContainer(into);
            SetFramePose(frame, local, rotation);
            return true;
        }

        /// <summary><see cref="PlaceInFrame(Container, Double3, Quaternion)"/> with a float position.</summary>
        public void PlaceInFrame(Container frame, Vector3 localPosition, Quaternion localRotation) =>
            PlaceInFrame(frame, Double3.From(localPosition), localRotation);

        /// <summary>
        /// Where the entity stands in its scope's own space, composed in double from its pose in its frame and the frames'
        /// poses (<see cref="PhysicsFrames.ConvertLocal(Double3, Container, Container)"/>): <see cref="ToScope"/> of its
        /// position without the float rounding of a frame far from the scope's origin. What a translation between two
        /// scopes is worked out from (<see cref="NebulaWorker.TryCommitTransfers(IReadOnlyList{InstanceTransfer}, Double3)"/>).
        /// </summary>
        public Double3 ScopePositionPrecise => PhysicsFrames.ConvertLocal(FramePositionPrecise, Space, null);

        /// <summary>
        /// Where the entity stands in its <see cref="Space"/>'s frame, in that frame's own (frame-local) coordinates, in
        /// double (<see cref="PhysicsFrame.LocalOf(Transform)"/>): composed from the local poses under the frame's root, so
        /// it is exact however far from the frame's centre the entity is (a player in a chunk 200 km out on a planet), and
        /// the same on a worker and on a client. An entity in no frame reads its position in its scope's own space,
        /// composed the same way from the local poses up to its scene.
        /// </summary>
        public Double3 FramePosition
        {
            get
            {
                PhysicsFrames.PoseInSpace(transform, Space, out var position, out _, out _);
                return position;
            }
        }

        /// <summary><see cref="FramePosition"/> (its name before it was public).</summary>
        internal Double3 FramePositionPrecise => FramePosition;

        /// <summary>
        /// Write a pose given in <paramref name="frame"/>'s frame-local coordinates (the scope's own space for null) onto
        /// the transform, converted in double into the space the entity is in now and then into its container's content
        /// root: an entity hanging under that root gets its local pose written directly, so neither the frame's distance
        /// from the scope's origin nor a chunk's distance from the frame's origin rounds it.
        /// </summary>
        internal void SetFramePose(Container frame, Double3 localPosition, Quaternion localRotation)
        {
            var space = Space;
            var position = PhysicsFrames.ConvertLocal(localPosition, frame, space);
            var rotation = PhysicsFrames.ConvertLocal(localRotation, frame, space);
            var root = Container != null ? Container.ContentRootNow : null;
            var t = transform;
            // Directly in a frame: under the root of whichever cluster owns the place (docs/frame-clusters.md §3).
            var own = Container != null && Container.Frame != null ? Container.Frame.ClusterOfRoot(t.parent) : null;
            if (own != null)
            {
                if (Container == space)
                {
                    PhysicsFrames.PlaceMember(Container.Frame, t, position, rotation);
                    return;
                }
                root = own.Root;
            }
            if (root != null && t.parent == root)
            {
                PhysicsFrames.PoseInSpace(root, space, out var rootPosition, out var rootRotation, out var rootScale);
                var inverse = Quaternion.Inverse(rootRotation);
                var local = PhysicsFrames.Rotate(inverse, position - rootPosition);
                t.localPosition = new Vector3(
                    (float)(rootScale.x != 0f ? local.X / rootScale.x : local.X),
                    (float)(rootScale.y != 0f ? local.Y / rootScale.y : local.Y),
                    (float)(rootScale.z != 0f ? local.Z / rootScale.z : local.Z));
                t.localRotation = inverse * rotation;
                return;
            }
            // Not under its container (a scene entity, or in no container): through the space's simulated or drawn pose.
            var frameOfSpace = space != null ? space.Frame : null;
            // In the scope's own space: a position converted through the carriers, which stand in the scene (D31).
            if (frameOfSpace == null) ClientScene.PlaceEntityInScene(this, position.ToVector3(), rotation);
            else if (PhysicsFrames.InSimulationPose(space)) t.SetPositionAndRotation(frameOfSpace.LocalToSimulation(position.ToVector3()), rotation);
            else t.SetPositionAndRotation(frameOfSpace.LocalToRenderPrecise(position).ToVector3(), frameOfSpace.LocalToRender(rotation));
        }

        /// <summary>
        /// Write a pose given in the scope's own space onto the transform, converted into the space the entity is in
        /// now (<see cref="Space"/>). Called after a container change, so a target inside a physics frame lands at
        /// the frame-local pose that matches it, not at the scope pose's numbers in the frame's coordinates.
        /// </summary>
        internal void SetScopePose(Vector3 position, Quaternion rotation)
        {
            var space = Space;
            if (PhysicsFrames.InSimulationPose(space))
            {
                position = PhysicsFrames.FromScope(position, space);
                rotation = PhysicsFrames.Convert(rotation, null, space);
                transform.SetPositionAndRotation(position, rotation);
                return;
            }
            // A pose of the scope's own space: into the scene a client poses about a held frame (D31).
            ClientScene.PlaceEntity(this, Double3.From(position), rotation);
        }
        /// <summary>Wire index of the current container (<see cref="ContainerRef.DynamicIndex"/> inside a dynamic one, <see cref="ushort.MaxValue"/> in none). Prefer <see cref="ContainerRef"/>.</summary>
        public ushort ContainerIndex => Container != null ? Container.Index : ushort.MaxValue;
        /// <summary>How the current container is named on the wire (see <see cref="Nebula.ContainerRef"/>).</summary>
        public ContainerRef ContainerRef => ContainerRef.Of(Container);
        /// <summary>
        /// The container this entity carries: the <see cref="Nebula.Container"/> on its root, which registers when the
        /// entity spawns on this process and unregisters when it despawns (a ship's interior, a lift). Null when the root
        /// has none, or while it is switched off (<see cref="SetCarriedActive"/>). Not to be confused with
        /// <see cref="Container"/>, the container this entity is in.
        /// </summary>
        public Container Carried => _carried;
        private Container _carried;

        /// <summary>
        /// Raised on this process when <see cref="SetCarriedActive"/> registers or unregisters the carried box of a
        /// spawned entity (the entity, its box, then whether the box is now carried). The worker keeps the control-plane
        /// lease row of the box in step; nothing else listens.
        /// </summary>
        internal static event Action<NetworkIdentity, Container, bool> CarriedActivationChanged;

        /// <summary>
        /// Switch the <see cref="Nebula.Container"/> on this entity's root on or off while the entity lives, without
        /// respawning it. A container whose component is disabled in the prefab is not carried: it never registers,
        /// <see cref="Carried"/> is null, it costs no lease row and no interest, and nothing can be placed in it.
        /// Switching it on registers it as the box carried by this entity, exactly as a spawn would; switching it off
        /// unregisters it and puts whatever rides in it down in the container around the entity.
        /// <para>
        /// This is local to the process: Nebula does not replicate the switch. Replicate your own flag (a
        /// <see cref="NetworkVariable{T}"/> with <c>[Persist]</c>) and call this on every process that holds the
        /// entity, from the variable's <c>OnValueChanged</c> and from <see cref="NetworkBehaviour.OnNetworkSpawn"/>,
        /// which sees the value a spawn snapshot, a handover or a persistence restore applied. Change the box's
        /// <c>Size</c>, <c>Center</c> and <c>OwnPhysicsFrame</c> while it is off, and on every process before it goes
        /// on. A box that names itself in the wire before its carrier does (a rider's update) waits for it, as for any
        /// carrier that arrives late. Returns false when the root has no <see cref="Nebula.Container"/>.
        /// </para>
        /// </summary>
        public bool SetCarriedActive(bool active)
        {
            var box = GetComponent<Container>();
            if (box == null) return false;
            if (active == (_carried != null) && box.enabled == active) return true;
            if (active)
            {
                box.enabled = true;
                _carried = box;
                if (IsSpawned)
                {
                    RegisterCarried();
                    CarriedActivationChanged?.Invoke(this, box, true);
                }
            }
            else
            {
                if (IsSpawned)
                {
                    UnregisterCarried();
                    CarriedActivationChanged?.Invoke(this, box, false);
                }
                _carried = null;
                box.enabled = false;
            }
            return true;
        }
        // The carrier's Rigidbody while its box is registered, so Container.OfRigidbody finds the box from a hit collider.
        private Rigidbody _carriedBody;
        public bool IsSpawned { get; internal set; }
        /// <summary>Worker side: this process is authoritative. Client side: always false.</summary>
        public bool HasAuthority { get; internal set; }
        /// <summary>Client side: owned by the local client.</summary>
        public bool IsLocalPlayer { get; internal set; }

        // ---- driving (docs/driven-vehicles.md) ------------------------------------------------------------

        /// <summary>
        /// The client whose input drives this server-owned entity, 0 when nobody does. Set it on the worker with
        /// <see cref="SetDriver"/>. While it is set the entity's <see cref="PredictedBehaviour{TInput}"/> runs on that
        /// client's input instead of <c>GatherServerInput</c>, and the driver's client predicts it the way it predicts
        /// its own pawn. Every copy knows it: the worker's, its ghosts' (after a handover), and every client's, so a
        /// game can show who is at the wheel.
        /// </summary>
        public ulong DriverClientId { get; internal set; }

        /// <summary>Client side: this client drives the entity and predicts it (<see cref="DriverClientId"/> is this client).</summary>
        public bool IsLocallyDriven { get; internal set; }

        /// <summary>Client side: this client simulates the entity itself, as its own pawn or as the vehicle it drives, instead of interpolating the worker's stream.</summary>
        internal bool IsLocallyPredicted => Predicted != null && (IsLocalPlayer || IsLocallyDriven);

        /// <summary>The driver changed on the authority and the gateways that hold the entity have not been told yet.</summary>
        internal bool DriverDirty;

        /// <summary>
        /// Hand the controls of this server-owned entity to a client (a player sits in a vehicle's driving seat), or
        /// take them back with 0. Call it on the worker that has authority. From the next tick the entity's
        /// <see cref="PredictedBehaviour{TInput}"/> simulates that client's input, and the client predicts it and is
        /// reconciled to the worker's state, as it is for its own pawn; with 0 it goes back to
        /// <see cref="PredictedBehaviour{TInput}.GatherServerInput"/>. The change is announced to the gateways and
        /// travels with a handover. <see cref="PredictedBehaviourBase.OnDriverChanged"/> is called on the worker and
        /// on every client that holds the entity.
        /// <para>
        /// Only an entity with a <see cref="PredictedBehaviour{TInput}"/> that no client owns can be driven; the call
        /// is refused with a warning otherwise, and returns false. A driven entity is updated every tick whatever its
        /// <see cref="UpdateInterval"/>, and it cannot sleep: a sleeping one is woken.
        /// </para>
        /// </summary>
        public bool SetDriver(ulong clientId)
        {
            if (IsSpawned && !HasAuthority)
            {
                NebulaLog.Warn($"{this}: SetDriver called on a copy without authority; ignored");
                return false;
            }
            if (clientId != 0 && Predicted == null)
            {
                NebulaLog.Warn($"{this}: it has no PredictedBehaviour to run a driver's input; SetDriver ignored");
                return false;
            }
            if (clientId != 0 && OwnerClientId != 0)
            {
                NebulaLog.Warn($"{this}: client {OwnerClientId} owns it, so nobody else can drive it; SetDriver ignored");
                return false;
            }
            if (DriverClientId == clientId) return true;
            ulong previous = DriverClientId;
            DriverClientId = clientId;
            if (clientId != 0) Wake();
            DriverDirty = IsSpawned;
            Predicted?.DriverChanged(previous, clientId, authority: true);
            return true;
        }

        /// <summary>Take the controls back from whoever drives this entity: <see cref="SetDriver"/> with 0.</summary>
        public bool ClearDriver() => SetDriver(0);
        /// <summary>Index of the worker currently authoritative (as last heard). Debug/overlay only.</summary>
        public ushort OwnerWorkerIndex { get; internal set; }
        /// <summary>Velocity as reported by the authority; used for extrapolation and carried through handover.</summary>
        [Obsolete("Use Motion.Velocity, NetworkTransform.Velocity, or NetworkRigidbody.SetVelocity instead.")]
        public Vector3 Velocity { get => Motion.Velocity; set => Motion.Velocity = value; }
        public NetworkMotionState Motion { get; } = new NetworkMotionState();
        public NetworkTransform RootTransform { get; private set; }
        internal EntityStateEntry ReplicationState;
        internal bool HasReplicationState;
        internal uint LastStateTick;
        internal bool HasStateTick;
        /// <summary>
        /// On a client, how far apart this entity's state arrives and the extra render delay that buys it
        /// (<see cref="NebulaConfig.SlowUpdateMaxDelayTicks"/>): an entity sent slower than the render delay is drawn
        /// that much further behind, so it interpolates across its own gap. <see cref="UpdateGapDelay.DelayTicks"/>
        /// is 0 for an entity sent every tick or two.
        /// </summary>
        public UpdateGapDelay UpdateGap { get; } = new UpdateGapDelay();
        private ContainerRef _publishedContainer;
        private uint _publishedEpoch;
        private bool _publishedLocation;
        private EntityStateEntry _pendingState;
        private uint _pendingStateTick;
        private ushort _pendingStateWorker;
        private bool _hasPendingState;

        internal void ReplayPendingState()
        {
            if (!_hasPendingState) return;
            var entry = _pendingState;
            _hasPendingState = false;
            ReceiveState(_pendingStateTick, _pendingStateWorker, entry);
        }

        /// <summary>
        /// Decide this tick's transform entry. <paramref name="due"/> is false on a tick that is not one of the entity's
        /// update ticks (<see cref="UpdateInterval"/>): the root transform is not captured then, unless a teleport is
        /// waiting, and only a change of container or epoch is published.
        /// </summary>
        internal void PrepareReplication(uint tick, bool due = true)
        {
            bool capture = due || SettleThisTick || (RootTransform != null && RootTransform.TeleportPending);
            HasReplicationState = capture && RootTransform != null && RootTransform.isActiveAndEnabled && RootTransform.CaptureRoot(tick, out ReplicationState, settle: SettleThisTick);
            if (!_publishedLocation || _publishedContainer != ContainerRef || _publishedEpoch != Epoch)
            {
                ReplicationState = EntityStateEntry.Snapshot(this);
                ReplicationState.Fields |= TransformFields.Location | TransformFields.Reliable;
                HasReplicationState = true;
                _publishedLocation = true;
                _publishedContainer = ContainerRef;
                _publishedEpoch = Epoch;
            }
        }

        internal bool ReceiveState(uint tick, ushort worker, in EntityStateEntry entry)
        {
            if (entry.NetId != NetId) return false;
            if (entry.Epoch < Epoch || (entry.Epoch == Epoch && HasStateTick && tick <= LastStateTick)) return false;
            var container = ContainerRegistry.Resolve(entry.Container);
            // Held for a container this process cannot resolve, whatever its kind: placing the entity at the world root with coordinates local to it
            // would be about 1.2 km off for a crate that crossed out of an instance (docs/portals.md D20).
            if (container == null && entry.Container.NamesAContainer)
            {
                if (!_hasPendingState || entry.Epoch > _pendingState.Epoch || (entry.Epoch == _pendingState.Epoch && tick > _pendingStateTick))
                { _pendingState = entry; _pendingStateTick = tick; _pendingStateWorker = worker; _hasPendingState = true; }
                return false;
            }
            Epoch = entry.Epoch;
            OwnerWorkerIndex = worker;
            LastStateTick = tick;
            HasStateTick = true;
            UpdateGap.Observe(tick);
            if (RootTransform != null && RootTransform.IsOwnerAuthoritative && RootTransform.IsOwner)
            {
                // The owner never consumes the root interpolation buffer. Adopt the worker's
                // container/epoch while preserving the more recent locally simulated world pose.
                SetContainer(container);
                if (NebulaRuntime.IsServer) RecordGhostState(tick, container);
                return true;
            }
            bool location = (entry.Fields & TransformFields.Location) != 0;
            // An interpolating root transform carries a container change through its buffer (see
            // NetworkTransform.ReceiveRoot); placing the object here as well would jump it to the newest sample.
            bool smoothed = RootTransform != null && RootTransform.Interpolate && (entry.Fields & TransformFields.Teleport) == 0;
            if ((location && !smoothed) || RootTransform == null)
            {
                SetContainer(container);
                if (!IsLocallyPredicted && !(RootTransform != null && RootTransform.IsSyncAuthority))
                {
                    SetLocalPose(container, entry.LocalPosition, entry.LocalRotation);
                    transform.localScale = entry.LocalScale;
                    Motion.Velocity = entry.Velocity;
                }
                Interpolator?.Clear();
            }
            RootTransform?.ReceiveRoot(tick, container, entry);
            // The stream says what the owner had at its tick, so the entry is tagged with that tick, not with ours.
            if (NebulaRuntime.IsServer) RecordGhostState(tick, container);
            return true;
        }

        public NetworkBehaviour[] Behaviours { get; private set; } = Array.Empty<NetworkBehaviour>();
        internal NetworkVariableBase[] AllVars = Array.Empty<NetworkVariableBase>();
        /// <summary>The <see cref="SyncHistoryAttribute"/> subset of <see cref="AllVars"/>, in the same order, snapshotted by <see cref="StateHistory"/>.</summary>
        internal NetworkVariableBase[] HistoryVars = Array.Empty<NetworkVariableBase>();
        internal bool VarsDirty;
        /// <summary>
        /// The <see cref="NetworkMapBase"/> subset of <see cref="AllVars"/>, in the same order; a map's position here is
        /// its index on the wire. Maps are never in <see cref="WriteVars"/> (docs/replicated-collections.md D1).
        /// </summary>
        internal NetworkMapBase[] Maps = Array.Empty<NetworkMapBase>();
        /// <summary>A map changed on the authority since the last send.</summary>
        internal bool MapsDirty;
        internal bool SyncDirty;
        internal bool Initialized;
        /// <summary>Behaviours that replicate through the sync channel (<see cref="NetworkBehaviour.HasSyncState"/>).</summary>
        internal NetworkBehaviour[] SyncBehaviours = Array.Empty<NetworkBehaviour>();

        /// <summary>
        /// Every this many ticks a dirty sync behavior writes a keyframe instead of a delta, and an unreliable one
        /// writes a keyframe whether it is dirty or not. Keyframes heal lost packets and are what the gateway hands to
        /// late joiners. Half a second: 30 ticks at 60 Hz, 15 at 30.
        /// </summary>
        public static uint SyncKeyframeInterval => (uint)NetworkTime.SecondsToTicks(0.5);

        /// <summary>
        /// Ticks a distance-rated sync behavior (<see cref="NetworkBehaviour.SyncDistanceRating"/>) must go without a
        /// change before it sends the reliable keyframe every client that holds the entity is given, near or far.
        /// </summary>
        public static uint SyncSettleTicks => SyncKeyframeInterval;

        public PredictedBehaviourBase Predicted { get; private set; }
        public RemoteInterpolator Interpolator { get; internal set; }

        /// <summary>
        /// The <see cref="PersistentEntity"/> on this entity, or null when it is transient. Cached during
        /// initialization; see <see cref="NebulaPersistence"/> for checkpoint and restore behavior.
        /// </summary>
        public PersistentEntity Persistent { get; private set; }

        // ---- state history (worker side): what this entity looked like N ticks ago, for lag-compensated hit
        // tests and time-sensitive validation. A shooter aims at what its screen showed, which is interpolation
        // delay + transit + input lead in the past; a worker records every copy it holds per tick - its own after
        // the tick's simulation, a ghost when the owner's stream is applied - so game code can test a claim against
        // where the entity was at the claimed tick instead of where it is now. Design: docs/state-history.md.

        private StateHistory _history;

        /// <summary>
        /// The recorded ticks of this entity on this process, or null when nothing has been recorded (recording is
        /// off, this is a client, or the entity is too young). See <see cref="StateAt"/>.
        /// </summary>
        public StateHistory History => _history;

        /// <summary>The oldest tick <see cref="StateAt"/> can answer for, or 0 when nothing is recorded.</summary>
        public uint OldestAvailableTick => _history != null && _history.HasEntries ? _history.OldestAvailableTick : 0u;

        /// <summary>The newest tick <see cref="StateAt"/> can answer for, or 0 when nothing is recorded.</summary>
        public uint NewestAvailableTick => _history != null && _history.HasEntries ? _history.NewestAvailableTick : 0u;

        /// <summary>
        /// What this entity looked like at server tick <paramref name="tick"/>: its world pose, velocity, container,
        /// epoch and the <see cref="SyncHistoryAttribute"/> variables. Answered on the worker that has authority and
        /// on any worker holding a ghost of it; a ghost's newest tick is one behind the owner's (the tick the
        /// owner's stream was built on). Outside the recorded window the result's
        /// <see cref="HistoricalState.Available"/> is false and nothing is extrapolated.
        /// </summary>
        public HistoricalState StateAt(uint tick)
        {
            TryGetStateAt(tick, out var state);
            return state;
        }

        /// <summary>As <see cref="StateAt"/>, in the try-pattern.</summary>
        public bool TryGetStateAt(uint tick, out HistoricalState state)
        {
            if (_history != null) return _history.TryGetStateAt(tick, out state);
            state = default;
            return false;
        }

        /// <summary>
        /// The pose recorded for <paramref name="tick"/>, or the nearest one within
        /// <see cref="StateHistory.GapToleranceTicks"/>. False (with the entity's current pose) when nothing usable
        /// was recorded. A thin wrapper over <see cref="StateAt"/>.
        /// </summary>
        public bool TryGetPoseAt(uint tick, out Vector3 position, out Quaternion rotation)
        {
            if (TryGetStateAt(tick, out var state))
            {
                position = state.Position;
                rotation = state.Rotation;
                return true;
            }
            position = transform.position;
            rotation = transform.rotation;
            return false;
        }

        /// <summary>The ring for this entity, created on demand. Null when recording is off (window of 0 ticks).</summary>
        private StateHistory EnsureHistory()
        {
            int window = StateHistory.WindowTicks;
            if (window <= 0) return null;
            if (_history == null) _history = new StateHistory(window, HistoryVars);
            else if (_history.Capacity != Mathf.Min(window, StateHistory.MaxWindowTicks)) _history = new StateHistory(window, HistoryVars);
            return _history;
        }

        /// <summary>
        /// Record this tick from the authoritative copy, after its simulation. Called once per tick per
        /// authoritative entity by <see cref="NebulaWorker"/>.
        /// </summary>
        internal void RecordAuthoritativeState(uint tick)
        {
            var history = EnsureHistory();
            history?.Record(tick, transform.position, transform.rotation, Motion.Velocity, Container, Epoch, true, PhysicsFrames.SimulationClusterOf(this));
        }

        /// <summary>
        /// Record the tick a replicated entry belongs to on a ghost holder, from the pose the stream just delivered
        /// rather than from the transform (an interpolating ghost has not moved there yet). <paramref name="tick"/>
        /// is the owner's tick, carried by <see cref="WorldStateMsg"/>.
        /// </summary>
        internal void RecordGhostState(uint tick, Container container)
        {
            var history = EnsureHistory();
            if (history == null) return;
            var localPosition = LocalPosition;
            var localRotation = LocalRotation;
            var velocity = Motion.Velocity;
            var frame = Container;
            if (Interpolator != null && Interpolator.HasSamples && Interpolator.LatestTick == tick)
            {
                frame = Interpolator.LatestContainer;
                localPosition = Interpolator.LatestLocalPosition;
                localRotation = Interpolator.LatestLocalRotation;
                velocity = Interpolator.LatestVelocity;
            }
            else if (container != null || Container == null)
            {
                frame = container;
                if (container != Container)
                {
                    localPosition = container != null ? container.ToLocal(transform.position) : transform.position;
                    localRotation = container != null ? container.InverseRotation * transform.rotation : transform.rotation;
                }
            }
            var position = frame != null ? frame.ToWorld(localPosition) : localPosition;
            var rotation = frame != null ? frame.Rotation * localRotation : localRotation;
            history.Record(tick, position, rotation, velocity, frame, Epoch, false, PhysicsFrames.SimulationClusterOf(this));
        }

        public event Action<Container, Container> ContainerChanged;

        /// <summary>Every initialised identity in this process (worker and client alike), for frame-wide operations such as origin shifts.</summary>
        internal static readonly HashSet<NetworkIdentity> Live = new HashSet<NetworkIdentity>();

        /// <summary>
        /// The floating origin moved by <paramref name="delta"/>: entities under a container were moved with it, but
        /// cached frame positions (pose history, interpolation buffers, game-side state) must follow by hand.
        /// </summary>
        internal static void ShiftFrameAll(Vector3 delta) => ShiftFrameAll(0UL, delta);

        /// <summary>
        /// One origin frame moved: only the entities of that frame follow it. <paramref name="frameId"/> is 0 for
        /// the public frame, which is also where every entity whose scope has no frame of its own lives
        /// (<c>docs/scope-frames.md</c>). An entity inside a physics frame is not moved: its simulation-space pose, its
        /// history entries and what its behaviours cache belong to the frame's own floating origin
        /// (<c>docs/container-tree.md</c> D19), which a scope's shift leaves where it is. Only the history entries it
        /// recorded in the scope's own space, before it entered the frame, follow the shift.
        /// </summary>
        internal static void ShiftFrameAll(ulong frameId, Vector3 delta)
        {
            foreach (var e in Live)
            {
                if (e == null || Nebula.World.ScopeFrames.FrameIdOf(e.InstanceId) != frameId) continue;
                if (e.Space != null) e._history?.Shift(delta, null);
                else e.ShiftFrame(delta, null);
            }
        }

        /// <summary>
        /// The root container this entity stands under moved in its scope's simulation space by <paramref name="delta"/>
        /// (a scope cluster's re-pose, <c>docs/frame-clusters.md</c> D25), the entity with it: its cached positions follow,
        /// as for an origin shift. One inside a physics frame keeps its frame's pose; only its history in scope space moves.
        /// </summary>
        internal void ShiftScopeSpace(Vector3 delta)
        {
            if (Space != null) _history?.Shift(delta, null);
            else ShiftFrame(delta, null);
        }

        /// <summary>
        /// A physics frame's floating origin moved (<c>docs/container-tree.md</c> D19): the entities in that frame were
        /// moved with its root; their cached simulation-space positions follow here. Another entity's history entries
        /// recorded in that frame (before it left it) follow too.
        /// </summary>
        internal static void ShiftFrameIn(Container frame, Vector3 delta) => ShiftFrameIn(frame, delta, null);

        /// <summary>
        /// <see cref="ShiftFrameIn(Container, Vector3)"/> for one cluster of the frame (<c>docs/frame-clusters.md</c>):
        /// only the entities simulated in <paramref name="cluster"/>, and the history entries recorded in it, follow. Null
        /// is the whole frame (a frame with one cluster).
        /// </summary>
        internal static void ShiftFrameIn(Container frame, Vector3 delta, FrameCluster cluster)
        {
            if (cluster == null)
            {
                foreach (var e in Live)
                {
                    if (e == null) continue;
                    if (e.Space == frame) e.ShiftFrame(delta, frame);
                    else e._history?.Shift(delta, frame);
                }
                return;
            }
            foreach (var e in Live)
            {
                if (e == null) continue;
                if (e.Space == frame && PhysicsFrames.SimulationClusterOf(e) == cluster)
                {
                    if (e.Container == null && !e.IsSceneEntity) ClientScene.Shift(e.transform, delta);
                    e._history?.Shift(delta, frame, cluster, untagged: true);
                    e.Interpolator?.Shift(delta);
                    e.RaiseOriginShifted(delta);
                }
                else e._history?.Shift(delta, frame, cluster, untagged: false);
            }
        }

        /// <summary>Tell every behaviour the origin of its simulation space moved by <paramref name="delta"/>, with its cluster current.</summary>
        private void RaiseOriginShifted(Vector3 delta)
        {
            using (PhysicsFrames.Enter(this))
                for (int i = 0; i < Behaviours.Length; i++)
                {
                    try { Behaviours[i].OnOriginShifted(delta); }
                    catch (Exception ex) { NebulaLog.Error($"OnOriginShifted on {Behaviours[i].GetType().Name} of {SafeName} threw: {ex.Message}"); }
                }
        }

        /// <summary>
        /// The worker tick at which this entity last moved from one cluster of its frame to another
        /// (<c>docs/frame-clusters.md</c> D10): its bodies changed physics scene, and Unity reports their contacts again on
        /// the next step. Meaningful once <see cref="HasChangedCluster"/> is true; <see cref="PhysicsFrames.IsReentry"/>
        /// reads it.
        /// </summary>
        public uint ChangedClusterAtTick { get; private set; }

        /// <summary>Whether this entity has ever changed cluster on this process (<see cref="ChangedClusterAtTick"/>).</summary>
        public bool HasChangedCluster { get; private set; }

        /// <summary>The last cluster change moved the entity to another physics scene (not one within a shared scene, D20).</summary>
        internal bool ChangedClusterScene { get; private set; }

        /// <summary>
        /// Worker: the entity was moved from cluster <paramref name="from"/> to cluster <paramref name="to"/> of its frame,
        /// which moved it <paramref name="delta"/> in simulation space without moving it in the frame: its cached
        /// simulation-space positions follow, and its behaviours hear an origin shift, and a change of physics scene.
        /// </summary>
        internal void ChangedCluster(FrameCluster from, FrameCluster to, Vector3 delta, uint tick)
        {
            ChangedClusterAtTick = tick;
            HasChangedCluster = true;
            var space = Space;
            _history?.ChangeCluster(delta, space, from, to);
            Interpolator?.Shift(delta);
            bool sceneChanged = from.Scene != to.Scene;
            ChangedClusterScene = sceneChanged;
            using (PhysicsFrames.Enter(to))
                for (int i = 0; i < Behaviours.Length; i++)
                {
                    try
                    {
                        Behaviours[i].OnOriginShifted(delta);
                        if (sceneChanged) Behaviours[i].OnPhysicsSceneChanged();
                    }
                    catch (Exception ex) { NebulaLog.Error($"A cluster change on {Behaviours[i].GetType().Name} of {SafeName} threw: {ex.Message}"); }
                }
        }

        /// <param name="delta">How far the space moved.</param>
        /// <param name="space">The space that moved: a framed container, or null for the scope's own space. Only the
        /// history entries recorded in it move.</param>
        internal void ShiftFrame(Vector3 delta, Container space)
        {
            // A scene entity was moved with its scene's roots by the streamer, a contained one with its container.
            if (Container == null && !IsSceneEntity) ClientScene.Shift(transform, delta);
            _history?.Shift(delta, space);
            Interpolator?.Shift(delta);
            RaiseOriginShifted(delta);
        }

        /// <summary>
        /// Authority: the entity was committed from scope <paramref name="fromScope"/> into another by a transfer, which
        /// moved it (or the carrier it rides in) <paramref name="delta"/> in simulation space (NEB-497). Its history and,
        /// for a carrier, its frame's motion sample follow, as they follow an origin shift.
        /// </summary>
        internal void CarryAcrossScopes(ulong fromScope, Vector3 delta)
        {
            _history?.CarryAcrossScopes(fromScope, delta, Container);
            if (_carried != null && _carried.Frame != null) _carried.Frame.CarryAcrossScopes(delta);
        }

        private void Awake()
        {
            // A prefab instance initialises when it is instantiated through NetworkPrefabs; a scene object has no
            // such moment, so it initialises here and announces itself. It stays unspawned until a worker spawns it
            // or a spawn for its id arrives.
            if (!IsSceneEntity || Initialized) return;
            Initialize();
            SceneEntities.Register(this);
        }

        private void OnDestroy()
        {
            // Destroyed without a despawn (scene torn down, play mode stopped): leave nothing of the carried box behind in
            // the registry. The Container on the same object may be destroyed first, so it is tested as a managed reference.
            if (!ReferenceEquals(_carried, null) && _carried.IsDynamic && _carried.Carrier == this) ContainerRegistry.UnregisterDynamic(_carried);
            Container.UnregisterBody(_carriedBody);
            _carriedBody = null;
            if (IsSceneEntity) SceneEntities.Unregister(this);
            CohesionGroups.Unregister(this, _cohesionGroup);
            Live.Remove(this);
        }

        /// <summary>
        /// A scene entity leaves the network (despawned, or its process lost track of it) without leaving its scene:
        /// back to the unspawned state it loaded in, keeping its last replicated values.
        /// </summary>
        internal void Unbind()
        {
            if (IsSpawned) InvokeDespawn();
            NetId = 0;
            Epoch = 0;
            OwnerClientId = 0;
            OwnerIdentity = "";
            OwnerClaims = PlayerClaims.Empty;
            OwnerIsBot = false;
            IsServerDriven = false;
            IsOwnerConnected = true;
            HasAuthority = false;
            IsLocalPlayer = false;
            DriverClientId = 0;
            IsLocallyDriven = false;
            DriverDirty = false;
            EffectiveCostWeight = NebulaCost.Clamp(CostWeight);
            _costWeightPinned = false;
            OwnerWorkerIndex = 0;
            Motion.Velocity = Vector3.zero;
            HasStateTick = false;
            UpdateGap.Reset();
            _publishedLocation = false;
            _hasPendingState = false;
            ContainerPinned = false;
            SetContainer(null, reparent: false);
            if (Interpolator != null)
            {
                Destroy(Interpolator);
                Interpolator = null;
            }
            _history = null;
            SyncAudienceGeneration = 0;
            AudienceChangedThisTick = false;
            foreach (var b in SyncBehaviours) { ResetAudience(b); b.SyncSettlePending = false; b.SyncSettleWrittenThisTick = false; }
            SyncSettlesPending = 0;
            ClearDirty();
        }

        internal void Initialize()
        {
            if (Initialized) return;
            Initialized = true;
            Live.Add(this);
            CohesionGroups.Register(this);

            var found = GetComponentsInChildren<NetworkBehaviour>(true);
            // Deterministic order on every process: the same prefab yields the same component order.
            Behaviours = found;
            RootTransform = GetComponent<NetworkTransform>();
            var carriedBox = GetComponent<Container>();
            _carried = carriedBox != null && carriedBox.enabled ? carriedBox : null; // a switched-off box is not carried (SetCarriedActive)
            var vars = new List<NetworkVariableBase>();
            for (int i = 0; i < Behaviours.Length; i++)
            {
                var b = Behaviours[i];
                b.Identity = this;
                b.BehaviourIndex = (byte)i;
                b.Vars = DiscoverVars(b);
                foreach (var v in b.Vars) vars.Add(v);
                if (b is PredictedBehaviourBase p)
                {
                    if (Predicted != null) NebulaLog.Warn($"{name}: more than one PredictedBehaviour; only the first drives input");
                    else Predicted = p;
                }
                if (b is PersistentEntity pe && Persistent == null) Persistent = pe;
            }
            AllVars = vars.ToArray();
            var maps = new List<NetworkMapBase>();
            foreach (var v in AllVars)
            {
                if (!(v is NetworkMapBase map)) continue;
                if (maps.Count == byte.MaxValue)
                {
                    NebulaLog.Error($"{name}: more than {byte.MaxValue} NetworkMaps; {map.Name} does not replicate");
                    continue;
                }
                if (map.SyncHistory)
                {
                    // A per-tick snapshot of a collection is not what state history is for (docs/replicated-collections.md D13).
                    NebulaLog.Warn($"{name}: [SyncHistory] is not supported on NetworkMap {map.Name}; ignored");
                    map.SyncHistory = false;
                }
                map.MapIndex = (byte)maps.Count;
                maps.Add(map);
            }
            Maps = maps.Count > 0 ? maps.ToArray() : Array.Empty<NetworkMapBase>();
            var history = new List<NetworkVariableBase>();
            foreach (var v in AllVars) if (v.SyncHistory) history.Add(v);
            HistoryVars = history.Count > 0 ? history.ToArray() : Array.Empty<NetworkVariableBase>();
            _history?.Rebind(HistoryVars);
            var sync = new List<NetworkBehaviour>();
            HasCustomAudience = false;
            HasRestrictedAudience = false;
            foreach (var b in Behaviours)
            {
                if (!b.HasSyncState) continue;
                sync.Add(b);
                // Read once: the audience is configuration, and every process must agree on it for the whole life
                // of the entity (docs/sync-audience.md D3).
                var audience = SyncAudience.Everyone;
                try { audience = b.SyncAudience; }
                catch (Exception ex) { NebulaLog.Error($"SyncAudience on {b.GetType().Name} of {SafeName} threw: {ex.Message}; using Everyone"); }
                if (b == RootTransform && audience != SyncAudience.Everyone)
                {
                    // The root pose is the entity's place in the world: interest, carriers and every client's view
                    // of the entity are built on it, so it cannot be private.
                    NebulaLog.Warn($"{name}: the root NetworkTransform replicates to everyone; its SyncAudience {audience} is ignored");
                    audience = SyncAudience.Everyone;
                }
                b.Audience = audience;
                if (audience == SyncAudience.Custom) HasCustomAudience = true;
                if (audience != SyncAudience.Everyone) HasRestrictedAudience = true;
                // Also configuration, read once (docs/server-owned-entities.md D11). The root transform has its own
                // stream, rated by the gateway already.
                var rating = SyncDistanceRating.Off;
                try { rating = b.SyncDistanceRating; }
                catch (Exception ex) { NebulaLog.Error($"SyncDistanceRating on {b.GetType().Name} of {SafeName} threw: {ex.Message}; using Off"); }
                b.DistanceRating = b == RootTransform ? SyncDistanceRating.Off : rating;
            }
            SyncBehaviours = sync.ToArray();
        }

        private static NetworkVariableBase[] DiscoverVars(NetworkBehaviour b)
        {
            var list = new List<(int token, NetworkVariableBase v, string name, bool persist, bool history)>();
            string typeName = b.GetType().Name;
            for (var t = b.GetType(); t != null && t != typeof(NetworkBehaviour); t = t.BaseType)
            {
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!typeof(NetworkVariableBase).IsAssignableFrom(f.FieldType)) continue;
                    var v = (NetworkVariableBase)f.GetValue(b);
                    if (v == null)
                    {
                        v = (NetworkVariableBase)Activator.CreateInstance(f.FieldType);
                        f.SetValue(b, v);
                    }
                    // The name is what a persisted value is keyed by; it is cheap, so every variable gets one.
                    list.Add((f.MetadataToken, v, $"{typeName}.{f.Name}", f.IsDefined(typeof(PersistAttribute), true),
                        f.IsDefined(typeof(SyncHistoryAttribute), true)));
                }
            }
            var ordered = list.OrderBy(x => x.token).ToArray();
            var vars = new NetworkVariableBase[ordered.Length];
            for (int i = 0; i < ordered.Length; i++)
            {
                var v = ordered[i].v;
                v.Owner = b;
                v.Index = i;
                v.Name = ordered[i].name;
                v.Persist = ordered[i].persist;
                v.SyncHistory = ordered[i].history;
                vars[i] = v;
            }
            return vars;
        }

        internal void MarkVarsDirty() => VarsDirty = true;
        internal void MarkMapsDirty() => MapsDirty = true;
        /// <summary>The entity declares at least one <see cref="NetworkMap{TKey, TValue}"/>.</summary>
        public bool HasMaps => Maps.Length > 0;
        internal void MarkSyncDirty() => SyncDirty = true;
        public bool HasSyncState => SyncBehaviours.Length > 0;

        public void WriteVars(NetworkWriter writer)
        {
            for (int i = 0; i < AllVars.Length; i++) if (!(AllVars[i] is NetworkMapBase)) AllVars[i].Write(writer);
        }

        public void ReadVars(NetworkReader reader)
        {
            for (int i = 0; i < AllVars.Length; i++) if (!(AllVars[i] is NetworkMapBase)) AllVars[i].Read(reader);
        }

        // ---- maps (docs/replicated-collections.md) ----------------------------------------------------------

        /// <summary>Every map in full, as a <see cref="NetworkMapCodec"/> section: what rides a spawn. Nothing when the entity has none.</summary>
        public void WriteMapsFull(NetworkWriter writer)
        {
            if (Maps.Length == 0) return;
            int countAt = NetworkMapCodec.BeginSection(writer);
            for (int i = 0; i < Maps.Length; i++)
            {
                int at = NetworkMapCodec.BeginMap(writer, Maps[i].MapIndex);
                Maps[i].WriteFull(writer);
                NetworkMapCodec.EndMap(writer, at);
            }
            NetworkMapCodec.EndSection(writer, countAt, (byte)Maps.Length);
        }

        /// <summary>
        /// The keys changed since the last send, of every map that has any, as a section. Returns the number of maps
        /// written; when zero the writer has been left untouched.
        /// </summary>
        public int WriteMapsDelta(NetworkWriter writer)
        {
            if (!MapsDirty || Maps.Length == 0) return 0;
            int rewind = writer.Length;
            int countAt = NetworkMapCodec.BeginSection(writer);
            byte n = 0;
            for (int i = 0; i < Maps.Length; i++)
            {
                if (!Maps[i].Dirty) continue;
                int at = NetworkMapCodec.BeginMap(writer, Maps[i].MapIndex);
                Maps[i].WriteDelta(writer);
                NetworkMapCodec.EndMap(writer, at);
                n++;
            }
            if (n == 0) { writer.Rewind(rewind); return 0; }
            NetworkMapCodec.EndSection(writer, countAt, n);
            return n;
        }

        /// <summary>Apply a section (full or delta) from the authority. Maps this build does not have are skipped.</summary>
        public void ReadMaps(byte[] section)
        {
            if (section == null || section.Length == 0 || Maps.Length == 0) return;
            try
            {
                NetworkMapCodec.ReadSection(new ArraySegment<byte>(section), (index, body) =>
                {
                    if (index >= Maps.Length) return;
                    try { Maps[index].ApplyBody(new NetworkReader(body)); }
                    catch (Exception ex) { NebulaLog.Error($"NetworkMap {Maps[index].Name} of {name}: unreadable update ({ex.Message}); keeping its contents"); }
                });
            }
            catch (Exception ex) { NebulaLog.Error($"{name}: unreadable map section ({ex.Message})"); }
        }

        /// <summary>The next send of every map is its full contents: a record was restored onto the live authority.</summary>
        internal void ResendAllMaps()
        {
            for (int i = 0; i < Maps.Length; i++) Maps[i].MarkResendAll();
        }

        /// <summary>Handover-only state from every behavior (see <see cref="NetworkBehaviour.WriteHandoverState"/>).</summary>
        public void WriteHandoverState(NetworkWriter writer)
        {
            writer.WriteByte((byte)Behaviours.Length);
            for (int i = 0; i < Behaviours.Length; i++)
            {
                int at = writer.ReserveUShort();
                int start = writer.Length;
                Behaviours[i].WriteHandoverState(writer);
                writer.PatchUShort(at, (ushort)(writer.Length - start));
            }
        }

        private static readonly NetworkReader ChunkReader = new NetworkReader(Array.Empty<byte>());

        /// <summary>
        /// Each behavior reads from a reader bounded to its own chunk, so one that reads too much throws (and is
        /// logged) instead of eating the next behavior's bytes, and one that reads too little leaves no residue.
        /// </summary>
        /// <summary>True while an incoming handover blob is applied: authority lands right after, so variable writes are the new owner's.</summary>
        public bool ReceivingHandover { get; private set; }

        public void ReadHandoverState(NetworkReader reader)
        {
            ReceivingHandover = true;
            try { ReadHandoverBehaviours(reader); }
            finally { ReceivingHandover = false; }
        }

        private void ReadHandoverBehaviours(NetworkReader reader)
        {
            int count = reader.ReadByte();
            for (int i = 0; i < count; i++)
            {
                var chunk = reader.ReadSegment(reader.ReadUShort());
                if (i >= Behaviours.Length) continue;
                ChunkReader.Set(chunk);
                try { Behaviours[i].ReadHandoverState(ChunkReader); }
                catch (Exception ex) { NebulaLog.Error($"ReadHandoverState on {Behaviours[i].GetType().Name} of {SafeName} threw: {ex.Message}"); }
            }
        }

        public void ClearDirty()
        {
            VarsDirty = false;
            MapsDirty = false;
            SyncDirty = false;
            for (int i = 0; i < AllVars.Length; i++) AllVars[i].Dirty = false;
            for (int i = 0; i < Maps.Length; i++) Maps[i].ClearChanges();
            for (int i = 0; i < SyncBehaviours.Length; i++)
            {
                var b = SyncBehaviours[i];
                if (b.SyncDirty) b.OnSyncStateSent();
                // A rated behavior owes one reliable keyframe once it stops changing (D11): a change that went out
                // opens the debt, the settle keyframe pays it.
                if (b.SyncSettleWrittenThisTick)
                {
                    b.SyncSettleWrittenThisTick = false;
                    if (b.SyncSettlePending) { b.SyncSettlePending = false; SyncSettlesPending--; }
                }
                else if (b.SyncDirty && b.SyncWrittenThisTick && b.DistanceRating != SyncDistanceRating.Off && !b.SyncSettlePending)
                {
                    b.SyncSettlePending = true;
                    SyncSettlesPending++;
                }
                b.SyncDirty = false;
                // Only now, after every destination got this tick's chunk, does the stream count as opened.
                if (b.SyncWrittenThisTick) { b.SyncEverSent = true; b.SyncWrittenThisTick = false; b.AudienceKeyframe = false; }
            }
            AudienceChangedThisTick = false;
        }

        // ---- sync channel ---------------------------------------------------------------------------------

        /// <summary>A keyframe from every sync behavior: what rides the spawn/handover message.</summary>
        public void WriteSyncSnapshot(NetworkWriter writer) => WriteSyncSnapshot(writer, forGateway: false);

        /// <summary>
        /// A keyframe from every sync behavior, each chunk flagged with its behavior's audience. For a gateway
        /// (<paramref name="forGateway"/>), <see cref="SyncAudience.WorkersOnly"/> behaviors are left out: no client
        /// may have them, so the gateway is not sent them at all.
        /// </summary>
        public void WriteSyncSnapshot(NetworkWriter writer, bool forGateway)
        {
            int at = SyncStateCodec.BeginEnvelope(writer);
            byte n = 0;
            for (int i = 0; i < SyncBehaviours.Length; i++)
            {
                var b = SyncBehaviours[i];
                if (b == RootTransform) continue; // root snapshots live in EntitySpawnMsg
                if (forGateway && b.Audience == SyncAudience.WorkersOnly) continue;
                SyncStateCodec.WriteChunk(writer, b.BehaviourIndex, SyncStateCodec.ChunkFlags.Full | SyncStateCodec.FlagsOf(b.Audience), b, true);
                n++;
            }
            SyncStateCodec.EndEnvelope(writer, at, n);
        }

        // ---- sync audience --------------------------------------------------------------------------------

        /// <summary>
        /// Raised every time the member set of one of this entity's <see cref="SyncAudience.Custom"/> behaviors
        /// changes on its authority. It travels with the entity through ghosting and handover, so it only ever goes up,
        /// and it stamps every sync message (<see cref="EntitySyncMsg.AudienceGeneration"/>) so a gateway can tell a
        /// chunk written under member sets it has not received yet (docs/sync-audience.md D6).
        /// </summary>
        public uint SyncAudienceGeneration { get; internal set; }

        /// <summary>At least one sync behavior has the <see cref="SyncAudience.Custom"/> audience.</summary>
        public bool HasCustomAudience { get; private set; }

        /// <summary>At least one sync behavior has an audience other than <see cref="SyncAudience.Everyone"/>.</summary>
        public bool HasRestrictedAudience { get; private set; }

        /// <summary>A Custom member set changed this tick: the gateways are sent a <see cref="SyncAudienceMsg"/> before the tick's chunks.</summary>
        internal bool AudienceChangedThisTick;

        /// <summary>The member sets of the Custom behaviors (<see cref="SyncAudienceCodec"/>).</summary>
        internal void WriteAudienceSets(NetworkWriter writer)
        {
            _audienceSets.Clear();
            for (int i = 0; i < SyncBehaviours.Length; i++)
            {
                var b = SyncBehaviours[i];
                if (b.Audience == SyncAudience.Custom) _audienceSets.Add(new KeyValuePair<byte, ulong[]>(b.BehaviourIndex, b.AudienceMembers));
            }
            SyncAudienceCodec.Write(writer, _audienceSets);
            _audienceSets.Clear();
        }

        private static readonly List<KeyValuePair<byte, ulong[]>> _audienceSets = new List<KeyValuePair<byte, ulong[]>>();

        /// <summary>
        /// Take the audience state that arrived with the entity (a ghost spawn, a handover): the generation, and the
        /// member sets its previous authority chose. A new authority starts from them, so if it reaches the same
        /// answer nothing changes for any client.
        /// </summary>
        internal void ApplyCarriedAudience(uint generation, byte[] sets)
        {
            if (generation > SyncAudienceGeneration) SyncAudienceGeneration = generation;
            if (!HasCustomAudience || sets == null || sets.Length == 0) return;
            Dictionary<byte, ulong[]> carried;
            try { carried = SyncAudienceCodec.Read(sets); }
            catch (Exception ex) { NebulaLog.Error($"{name}: unreadable audience sets ({ex.Message}); keeping the current ones"); return; }
            foreach (var kv in carried)
            {
                if (kv.Key >= Behaviours.Length) continue;
                var b = Behaviours[kv.Key];
                if (b.Audience == SyncAudience.Custom) b.AudienceMembers = kv.Value;
            }
        }

        /// <summary>
        /// Authority, once per tick before anything is written: evaluate every <see cref="SyncAudience.Custom"/>
        /// behavior that is due (marked dirty, or its <see cref="NetworkBehaviour.SyncAudienceRefreshTicks"/> ran out)
        /// against <paramref name="candidates"/>, the pawns this worker holds by session id. A behavior whose set
        /// changed writes a keyframe this tick, and the entity's generation goes up once. Returns whether anything
        /// changed. The cost is one predicate call per candidate per due behavior.
        /// </summary>
        internal bool EvaluateSyncAudiences(uint tick, Dictionary<ulong, NetworkIdentity> candidates, List<ulong> scratch)
        {
            if (!HasCustomAudience || !AnyAudienceDue(tick)) return false;
            _candidateScratch.Clear();
            if (candidates != null) foreach (var kv in candidates) _candidateScratch.Add(kv);
            return EvaluateSyncAudiences(tick, _candidateScratch, scratch);
        }

        private static readonly List<KeyValuePair<ulong, NetworkIdentity>> _candidateScratch = new List<KeyValuePair<ulong, NetworkIdentity>>();

        /// <summary>Whether any Custom behaviour of this entity is due for an evaluation on <paramref name="tick"/> (so the caller can skip gathering candidates).</summary>
        internal bool AnyAudienceDue(uint tick)
        {
            if (!HasCustomAudience) return false;
            for (int i = 0; i < SyncBehaviours.Length; i++)
            {
                var b = SyncBehaviours[i];
                if (b.Audience != SyncAudience.Custom) continue;
                uint refresh = 0;
                try { refresh = b.SyncAudienceRefreshTicks; } catch { }
                if (b.AudienceDirty || (refresh != 0 && tick >= b.AudienceNextTick)) return true;
            }
            return false;
        }

        /// <summary>
        /// As <see cref="EvaluateSyncAudiences(uint, Dictionary{ulong, NetworkIdentity}, List{ulong})"/>, with the candidates already narrowed
        /// by the caller (the worker passes the pawns within <see cref="NebulaConfig.SyncAudienceCellMetres"/> of this entity, and every pawn in
        /// another space): the cost was one predicate call per pawn per due behaviour, players x items on a worker full of crates and pouches.
        /// </summary>
        internal bool EvaluateSyncAudiences(uint tick, List<KeyValuePair<ulong, NetworkIdentity>> candidates, List<ulong> scratch)
        {
            if (!HasCustomAudience) return false;
            bool changed = false;
            for (int i = 0; i < SyncBehaviours.Length; i++)
            {
                var b = SyncBehaviours[i];
                if (b.Audience != SyncAudience.Custom) continue;
                uint refresh = 0;
                try { refresh = b.SyncAudienceRefreshTicks; }
                catch (Exception ex) { NebulaLog.Error($"SyncAudienceRefreshTicks on {b.GetType().Name} of {SafeName} threw: {ex.Message}"); }
                if (!b.AudienceDirty && (refresh == 0 || tick < b.AudienceNextTick)) continue;
                b.AudienceDirty = false;
                b.AudienceNextTick = refresh > 0 ? tick + refresh : 0;
                scratch.Clear();
                if (candidates != null)
                {
                    for (int c = 0; c < candidates.Count; c++)
                    {
                        var kv = candidates[c];
                        if (kv.Key == 0 || kv.Value == null) continue;
                        if (b.EvaluateAudienceMember(kv.Key, kv.Value)) scratch.Add(kv.Key);
                    }
                }
                scratch.Sort();
                if (scratch.Count > SyncAudienceCodec.MaxMembers)
                {
                    if (!b.AudienceCapWarned)
                    {
                        b.AudienceCapWarned = true;
                        NebulaLog.Warn($"{b.GetType().Name} of {name}: IsInSyncAudience chose {scratch.Count} clients, more than the {SyncAudienceCodec.MaxMembers} an audience can hold; the rest do not receive its state");
                    }
                    scratch.RemoveRange(SyncAudienceCodec.MaxMembers, scratch.Count - SyncAudienceCodec.MaxMembers);
                }
                if (SameMembers(b.AudienceMembers, scratch)) continue;
                b.AudienceMembers = scratch.ToArray();
                // Everyone who has the behaviour now, the new members included, gets a fresh keyframe this tick.
                b.AudienceKeyframe = true;
                b.SyncDirty = true;
                SyncDirty = true;
                changed = true;
            }
            if (!changed) return false;
            SyncAudienceGeneration++;
            AudienceChangedThisTick = true;
            return true;
        }

        private static bool SameMembers(ulong[] current, List<ulong> next)
        {
            if (current.Length != next.Count) return false;
            for (int i = 0; i < current.Length; i++) if (current[i] != next[i]) return false;
            return true;
        }

        /// <summary>
        /// Authority: the client <paramref name="clientId"/> came back (a reclaimed session). Every restricted behavior
        /// it is in the audience of writes a keyframe this tick, so the new connection starts from current state and
        /// not only from the gateway's newest cached keyframe.
        /// </summary>
        internal void ForceAudienceKeyframes(ulong clientId)
        {
            if (!HasRestrictedAudience || clientId == 0) return;
            for (int i = 0; i < SyncBehaviours.Length; i++)
            {
                var b = SyncBehaviours[i];
                bool member = b.Audience == SyncAudience.Owner ? OwnerClientId == clientId
                    : b.Audience == SyncAudience.Custom && SyncAudienceCodec.Contains(b.AudienceMembers, clientId);
                if (!member) continue;
                b.AudienceKeyframe = true;
                b.SyncDirty = true;
                SyncDirty = true;
            }
        }

        private static void ResetAudience(NetworkBehaviour b)
        {
            b.AudienceMembers = Array.Empty<ulong>();
            b.AudienceDirty = true;
            b.AudienceNextTick = 0;
            b.AudienceKeyframe = false;
            b.SyncCleared = false;
            b.SyncClearedTick = 0;
        }

        /// <summary>
        /// Authority, once per tick per delivery class and per destination: the chunks due this tick. A behavior is
        /// written when it is dirty, or (unreliable only) when a keyframe is due. The keyframe decision depends only
        /// on the tick and on state that <see cref="ClearDirty"/> advances, so every destination written in the same
        /// tick gets identical chunks: the first tick after gaining authority is a keyframe for all of them. Returns
        /// the number of chunks written; when zero the writer has been left untouched.
        /// </summary>
        public int WriteSyncState(NetworkWriter writer, uint tick, Delivery delivery) => WriteSyncState(writer, tick, delivery, forGateway: false);

        /// <summary>
        /// As <see cref="WriteSyncState(NetworkWriter, uint, Delivery)"/>, with each chunk flagged with its behavior's
        /// audience. For a gateway (<paramref name="forGateway"/>), <see cref="SyncAudience.WorkersOnly"/> behaviors
        /// are left out. A behavior whose audience just changed, or whose owner just came back, writes a keyframe.
        /// </summary>
        public int WriteSyncState(NetworkWriter writer, uint tick, Delivery delivery, bool forGateway)
        {
            int rewind = writer.Length;
            int at = SyncStateCodec.BeginEnvelope(writer);
            byte n = 0;
            bool keyframeTick = tick % SyncKeyframeInterval == 0;
            for (int i = 0; i < SyncBehaviours.Length; i++)
            {
                var b = SyncBehaviours[i];
                if (b == RootTransform) continue; // batched spatial stream, not opaque component chunks
                if (forGateway && b.Audience == SyncAudience.WorkersOnly) continue;
                var rating = b.DistanceRating;
                var ratedFlag = rating != SyncDistanceRating.Off ? SyncStateCodec.ChunkFlags.DistanceRated : SyncStateCodec.ChunkFlags.None;
                // A rated behavior that changed and has been still for SyncSettleTicks sends one reliable keyframe,
                // whatever its own delivery, and the gateway gives it to every holder (D11). Decided from state only
                // ClearDirty advances, so every destination of this tick gets it.
                if (b.SyncSettlePending && !b.SyncDirty && tick - b.SyncLastChangeTick >= SyncSettleTicks)
                {
                    if (delivery != Delivery.ReliableOrdered) continue;
                    SyncStateCodec.WriteChunk(writer, b.BehaviourIndex,
                        SyncStateCodec.ChunkFlags.Full | SyncStateCodec.ChunkFlags.Settled | ratedFlag | SyncStateCodec.FlagsOf(b.Audience), b, true);
                    b.SyncWrittenThisTick = true;
                    b.SyncSettleWrittenThisTick = true;
                    n++;
                    continue;
                }
                if (b.SyncDelivery != delivery) continue;
                bool periodic = keyframeTick || !b.SyncEverSent || b.AudienceKeyframe || (b is NetworkTransform && delivery == Delivery.ReliableOrdered);
                bool send = b.SyncDirty || (periodic && delivery == Delivery.Sequenced);
                if (!send) continue;
                bool keyframe = periodic || rating == SyncDistanceRating.WholeState;
                var flags = (keyframe ? SyncStateCodec.ChunkFlags.Full : SyncStateCodec.ChunkFlags.None) | ratedFlag | SyncStateCodec.FlagsOf(b.Audience);
                SyncStateCodec.WriteChunk(writer, b.BehaviourIndex, flags, b, keyframe);
                b.SyncWrittenThisTick = true;
                if (b.SyncDirty) b.SyncLastChangeTick = tick;
                n++;
            }
            if (n == 0) { writer.Rewind(rewind); return 0; }
            SyncStateCodec.EndEnvelope(writer, at, n);
            return n;
        }

        private static readonly NetworkReader SyncChunkReader = new NetworkReader(Array.Empty<byte>());

        /// <summary>
        /// The container the sync chunks currently being read were expressed in (world-space NetworkTransform values
        /// are container-local on the wire). Valid only inside <see cref="NetworkBehaviour.ReadSyncState"/>.
        /// </summary>
        public Container SyncContainer { get; internal set; }

        /// <summary>Non-authoritative copies: hand each chunk to its behavior. Chunks for unknown indices are skipped.</summary>
        public void ReadSyncState(NetworkReader reader, uint tick, Container container) => ReadSyncState(reader, tick, container, reliable: true);

        /// <summary>
        /// As <see cref="ReadSyncState(NetworkReader, uint, Container)"/>. <paramref name="reliable"/> says whether the
        /// chunks came on the reliable stream. A <see cref="SyncStateCodec.ChunkFlags.Cleared"/> chunk calls
        /// <see cref="NetworkBehaviour.OnSyncStateCleared"/> instead of <see cref="NetworkBehaviour.ReadSyncState"/>.
        /// After it, chunks of that behavior from sequenced packets no newer than the clear are dropped: they were
        /// sent before the client left the audience and overtook nothing but the notice.
        /// </summary>
        public void ReadSyncState(NetworkReader reader, uint tick, Container container, bool reliable)
        {
            SyncContainer = container;
            SyncStateCodec.ReadEnvelope(reader, (index, flags, chunk) =>
            {
                if (index >= Behaviours.Length) return;
                var b = Behaviours[index];
                if ((flags & SyncStateCodec.ChunkFlags.Cleared) != 0)
                {
                    b.SyncCleared = true;
                    b.SyncClearedTick = tick;
                    try { b.OnSyncStateCleared(); }
                    catch (Exception ex) { NebulaLog.Error($"OnSyncStateCleared on {b.GetType().Name} of {SafeName} threw: {ex.Message}"); }
                    return;
                }
                bool full = (flags & SyncStateCodec.ChunkFlags.Full) != 0;
                if (b.SyncCleared)
                {
                    if (!reliable && tick <= b.SyncClearedTick) return;
                    if (full) b.SyncCleared = false;
                }
                SyncChunkReader.Set(chunk);
                try { b.ReadSyncState(SyncChunkReader, tick, full); }
                catch (Exception ex) { NebulaLog.Error($"ReadSyncState on {b.GetType().Name} of {SafeName} threw: {ex.Message}"); }
            });
        }

        /// <summary>Present the tick <paramref name="renderTick"/> on every behavior (ghosts and remote client copies).</summary>
        public void RemoteTick(double renderTick)
        {
            // An identity whose object was destroyed without a despawn has nothing left to present. Its holder drops
            // it; this keeps a caller that has not checked from throwing for every behaviour on every tick.
            if (this == null) return;
            ReplayPendingState();
            for (int i = 0; i < Behaviours.Length; i++)
            {
                try { Behaviours[i].RemoteTick(renderTick); }
                catch (Exception ex) { NebulaLog.Error($"RemoteTick on {Behaviours[i].GetType().Name} of {SafeName} threw: {ex.Message}"); }
            }
        }

        /// <summary>A refused carrier cycle was already reported for this entity (cleared by the next placement that succeeds).</summary>
        private bool _carrierCycleWarned;
        /// <summary>
        /// This object moved into <paramref name="scene"/>, a root object. A scene Unity is unloading (leaving play mode, or a
        /// scope's physics scene released) takes nothing: the object stays where it is, as it is about to go too.
        /// </summary>
        private void MoveToScene(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded) return;
            try { SceneManager.MoveGameObjectToScene(gameObject, scene); }
            catch (ArgumentException) { } // "Destination scene is being unloaded": Unity says so only by throwing
        }

        /// <summary>
        /// Move the entity into <paramref name="container"/>. A dynamic container this entity carries, directly or
        /// through any chain of carriers (<see cref="Nebula.Container.IsCarriedBy"/>), is refused and the entity
        /// stays where it was: two ships whose interiors overlap may not each end up inside the other, and a ship
        /// may not sit in the hangar of a shuttle it is itself carrying. The resolver never proposes such a
        /// container; a refusal here means a placement came off the wire from a peer that decided differently.
        /// </summary>
        internal void SetContainer(Container container, bool reparent = true)
        {
            var previous = Container;
            if (previous == container) return;
            if (container != null && container.IsCarriedBy(this))
            {
                if (!_carrierCycleWarned)
                {
                    _carrierCycleWarned = true;
                    NebulaLog.Warn(container.Carrier == this
                        ? $"{this} cannot be inside the container it carries; ignored"
                        : $"{this} cannot be inside {container.ContainerId}: that container rides inside {this} itself, so the carriers would contain each other; ignored");
                }
                return;
            }
            _carrierCycleWarned = false;
            if (container != null && container.InstanceId != 0 && !InstanceScenes.Complete(container))
                throw new InvalidOperationException("Instance content is unavailable: " + container.ContainerId);
            // A copy this process does not simulate changing scope through a portal: its pose, velocity and history go through the link
            // with the container change, in this step (docs/portals.md D18). The authority carries them itself, at the commit.
            bool carrying = false;
            PortalMap carryMap = default;
            Double3 carryAbsolute = default;
            Quaternion carryRotation = default;
            Vector3 carryVelocity = default;
            if (reparent && !HasAuthority && !IsSceneEntity && previous != null && container != null && previous.InstanceId != container.InstanceId &&
                Portals.TryCarryReplica(this, previous, container, out carryMap, out carryAbsolute))
            {
                carrying = true;
                var space = previous.InnerSpace;
                carryRotation = PhysicsFrames.InSimulationPose(space) ? PhysicsFrames.Convert(transform.rotation, space, null) : transform.rotation;
                carryVelocity = PhysicsFrames.InSimulationPose(space) ? PhysicsFrames.ConvertVelocity(Motion.Velocity, transform.position, space, null) : Motion.Velocity;
            }
            // Changing space (into or out of a physics frame, docs/container-tree.md §3): the pose and velocity are
            // converted through the frames' current poses. Only where frames are simulated at the identity pose (a
            // worker); a client renders every frame at its world pose, so a world pose there needs no conversion.
            var fromSpace = previous != null ? previous.InnerSpace : null;
            var toSpace = container != null ? container.InnerSpace : null;
            // A first placement (a spawn) takes the pose as given, in the space of the container it is placed in.
            bool convert = reparent && !IsSceneEntity && previous != null && fromSpace != toSpace && !PhysicsFrames.RendersFrames;
            Double3 position = default;
            Quaternion rotation = default;
            if (convert)
            {
                // The pose in double, from the frame-local pose (or the scope-space pose composed from local poses) through
                // each frame's pose, and written below as a local pose under the new container: through Unity's float world
                // positions it rounded to the float spacing of the scene coordinates, a metre in a scope held millions of
                // metres from Unity's origin, at every crossing (NEB-496).
                PhysicsFrames.PoseInSpace(transform, fromSpace, out var fromPosition, out var fromRotation, out _);
                position = PhysicsFrames.ConvertLocal(fromPosition, fromSpace, toSpace);
                // Out of a frame into a box of another cluster of a clustered scope (open space beside a planet): about that
                // box's cluster's origin, so the pose is written exactly where it is (docs/frame-clusters.md D30).
                if (toSpace == null && fromSpace != null && container != null) position += ScopeClusters.OutOf(fromSpace, container, position);
                // Into a frame nothing stands in yet (the first ship into a planet's frame, 200 km from its centre): the
                // frame's one cluster has its origin moved to the place first, so the arrival is written about a near
                // origin rather than at a float's spacing that far out (NEB-518, docs/frame-clusters.md D30).
                if (toSpace != null && toSpace.Frame != null) PhysicsFrames.OriginToArrival(toSpace.Frame, position);
                rotation = PhysicsFrames.ConvertLocal(fromRotation, fromSpace, toSpace);
                var p = transform.position;
                Motion.Velocity = PhysicsFrames.ConvertVelocity(Motion.Velocity, p, fromSpace, toSpace);
                var body = GetComponent<Rigidbody>();
                if (body != null && !body.isKinematic)
                {
                    body.linearVelocity = PhysicsFrames.ConvertVelocity(body.linearVelocity, p, fromSpace, toSpace);
                    // The spin of every frame left is added and of every frame entered taken off, as the velocity's ω × r is:
                    // a body turning with a turning frame stands still in it (NEB-496).
                    body.angularVelocity = PhysicsFrames.ConvertAngularVelocity(body.angularVelocity, fromSpace, toSpace);
                }
                // A carrier with a frame of its own takes the frame's sampled motion into the new space too (NEB-496): a
                // ship landing in a moving carrier's frame would otherwise read the jump between the two spaces as one
                // tick of its own motion, and hand it to whatever crosses out of it or feels its inertia on that tick.
                if (_carried != null && _carried.Frame != null) _carried.Frame.Reframe(fromSpace, toSpace);
            }
            Container = container;
            if (previous != null) previous.Entities.Remove(this);
            if (container != null) container.Entities.Add(this);
            // Which cluster a frame of several answers for depends on where its entities are: counted again on the next ask.
            if (previous != null && previous.InnerSpace != null && previous.InnerSpace.Frame != null) previous.InnerSpace.Frame._primary = null;
            if (container != null && container.InnerSpace != null && container.InnerSpace.Frame != null) container.InnerSpace.Frame._primary = null;
            // A scene object stays in its scene's hierarchy (the streamer moves the scene, not the container).
            if (reparent && !IsSceneEntity)
            {
                // Under the container's content root: its physics frame's root when it has one, its transform otherwise.
                var root = container != null ? container.ContentRootNow : null;
                // A frame simulated in several clusters (docs/frame-clusters.md): the root of the cluster that owns where
                // the entity will stand, and a move within the frame between two clusters keeps its frame-local pose.
                var frameOfTo = toSpace != null ? toSpace.Frame : null;
                FrameCluster fromCluster = null, toCluster = null;
                Double3 keepPosition = default;
                Quaternion keepRotation = default;
                if (frameOfTo != null && container != null && !PhysicsFrames.RendersFrames && PhysicsFrames.MayChangeCluster(frameOfTo))
                {
                    fromCluster = fromSpace == toSpace ? frameOfTo.ClusterUnder(transform) : null;
                    Double3 at;
                    if (convert) at = position;
                    else
                    {
                        PhysicsFrames.PoseInSpace(transform, toSpace, out at, out keepRotation, out _);
                        keepPosition = at;
                    }
                    if (container == toSpace)
                    {
                        toCluster = PhysicsFrames.ClusterForMember(frameOfTo, at, frameOfTo.ClusterOfRoot(transform.parent) != null ? transform : null);
                        root = toCluster.Root;
                    }
                    else toCluster = frameOfTo.ClusterUnder(container.transform);
                    if (fromCluster == toCluster || toCluster == null) fromCluster = null;
                }
                var bodies = fromCluster != null ? GetComponentsInChildren<Rigidbody>(true) : null;
                var linear = bodies != null ? new Vector3[bodies.Length] : null;
                var angular = bodies != null ? new Vector3[bodies.Length] : null;
                var sleeping = bodies != null ? new bool[bodies.Length] : null;
                for (int i = 0; bodies != null && i < bodies.Length; i++)
                {
                    if (!bodies[i].isKinematic) { linear[i] = bodies[i].linearVelocity; angular[i] = bodies[i].angularVelocity; }
                    sleeping[i] = bodies[i].IsSleeping();
                }
                if (root != null && gameObject.scene != root.gameObject.scene)
                {
                    transform.SetParent(null, true);
                    MoveToScene(root.gameObject.scene);
                }
                if (root != null) transform.SetParent(root, true);
                else if (previous != null && (previous.IsDynamic || previous.IsRuntime || fromSpace != null))
                {
                    // Out of a departing carrier, a retiring runtime box or a frame's scene, whose objects are about to go.
                    transform.SetParent(null, true);
                    var home = fromSpace != null ? fromSpace.gameObject.scene : default;
                    if (home.IsValid() && gameObject.scene != home) MoveToScene(home);
                }
                if (convert) SetFramePose(toSpace, position, rotation);
                else if (fromCluster != null)
                {
                    // The same frame, another cluster: the same frame-local pose, in the other cluster's scene and space.
                    SetFramePose(toSpace, keepPosition, keepRotation);
                    Physics.SyncTransforms();
                    for (int i = 0; i < bodies.Length; i++)
                    {
                        if (bodies[i] == null) continue;
                        if (!bodies[i].isKinematic) { bodies[i].linearVelocity = linear[i]; bodies[i].angularVelocity = angular[i]; }
                        if (sleeping[i]) bodies[i].Sleep();
                    }
                    var landed = frameOfTo.ClusterUnder(transform) ?? toCluster;
                    if (landed != fromCluster) ChangedCluster(fromCluster, landed, (fromCluster.MemberOrigin - landed.MemberOrigin).ToVector3(), NetworkTime.Tick);
                }
            }
            if (carrying) CarryReplicaThroughPortal(previous, container, in carryMap, carryAbsolute, carryRotation, carryVelocity);
            foreach (var b in Behaviours) b.OnContainerChanged(previous, container);
            ContainerChanged?.Invoke(previous, container);
            if (IsLocalPlayer) InstanceScenes.SetView(InstanceId);
            if (ScopeLayers.Enabled && (_layerRenderers == null || (previous != null ? previous.InstanceId : 0UL) != InstanceId)) StampRenderingLayer(refresh: false);
        }

        // ---- rendering-layer slots (docs/portals.md D42)

        /// <summary>This entity's renderers, found when it spawned (or first stamped) and kept; null before.</summary>
        private Renderer[] _layerRenderers;

        /// <summary>Stamp the entity's renderers with its scope's slot bit (<see cref="ScopeLayers"/>); <paramref name="refresh"/> finds the renderers again first.</summary>
        internal void StampRenderingLayer(bool refresh)
        {
            uint reserved = ScopeLayers.Mask;
            if (reserved == 0) return;
            if (refresh) _layerRenderers = null;
            StampRenderingLayer(ScopeLayers.BitOf(InstanceId), reserved);
        }

        /// <summary>Set the renderers' bits of <paramref name="reserved"/> to <paramref name="bit"/>, nothing else.</summary>
        internal void StampRenderingLayer(uint bit, uint reserved)
        {
            if (_layerRenderers == null) _layerRenderers = GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < _layerRenderers.Length; i++) ScopeLayers.Stamp(_layerRenderers[i], bit, reserved);
        }

        // ---- portals (docs/portals.md D18): what an entity carries in time goes through the link with it

        /// <summary>An entity's pose and velocities in its scope's own axes, read before a portal moves it (and before its carrier does).</summary>
        internal struct PortalCarry
        {
            /// <summary>The root, absolute in the scope it is leaving.</summary>
            public Double3 Absolute;
            public Quaternion Rotation;
            public Vector3 MotionVelocity;
            /// <summary>The entity's dynamic body, or null (a kinematic body is moved by its pose alone).</summary>
            public Rigidbody Body;
            public Vector3 BodyVelocity, BodyAngular;
        }

        internal PortalCarry CapturePortalState()
        {
            var space = Space;
            bool framed = PhysicsFrames.InSimulationPose(space);
            var t = transform;
            var carry = new PortalCarry
            {
                Absolute = ContainerRegistry.ToAbsolutePrecise(ScopePositionPrecise, InstanceId),
                Rotation = framed ? PhysicsFrames.Convert(t.rotation, space, null) : t.rotation,
                MotionVelocity = framed ? PhysicsFrames.ConvertVelocity(Motion.Velocity, t.position, space, null) : Motion.Velocity,
            };
            var body = GetComponent<Rigidbody>();
            if (body != null && !body.isKinematic)
            {
                carry.Body = body;
                carry.BodyVelocity = framed ? PhysicsFrames.ConvertVelocity(body.linearVelocity, t.position, space, null) : body.linearVelocity;
                carry.BodyAngular = framed ? PhysicsFrames.Convert(Quaternion.identity, space, null) * body.angularVelocity : body.angularVelocity;
            }
            return carry;
        }

        /// <summary>Authority: put the entity into <paramref name="destination"/> at the pose it captured, carried through the link, in double.</summary>
        internal void MoveThroughPortal(Container destination, in PortalMap map, in PortalCarry carry)
        {
            SetContainer(destination);
            var origin = ContainerRegistry.ToAbsolutePrecise(Double3.Zero, map.ToScope);
            SetFramePose(null, map.Point(carry.Absolute) - origin, map.Rotation(carry.Rotation));
        }

        /// <summary>
        /// Authority: the entity is in its destination (it moved there, or rides in a carrier that did). Its velocities, its recorded history
        /// and its epoch go through the link; every copy takes the next state as a location.
        /// </summary>
        internal void FinishThroughPortal(in PortalMap map, in PortalCarry carry)
        {
            var space = Space;
            bool framed = PhysicsFrames.InSimulationPose(space);
            var scopePosition = PhysicsFrames.ToScope(transform.position, space);
            var turn = map.Turn;
            Vector3 Velocity(Vector3 scopeVelocity)
            {
                var turned = turn * scopeVelocity;
                return framed ? PhysicsFrames.ConvertVelocity(turned, scopePosition, null, space) : turned;
            }
            Motion.Velocity = Velocity(carry.MotionVelocity);
            if (carry.Body != null)
            {
                carry.Body.linearVelocity = Velocity(carry.BodyVelocity);
                var angular = map.Direction(carry.BodyAngular);
                carry.Body.angularVelocity = framed ? PhysicsFrames.Convert(Quaternion.identity, null, space) * angular : angular;
            }
            _history?.CarryThroughPortal(in map, Container, everything: true);
            Epoch++;
            HasStateTick = false;
        }

        /// <summary>
        /// A copy this process does not simulate has changed scope through a portal (<see cref="SetContainer"/>): put it at the pose carried
        /// through the link in the same step as the container change, turn its velocity, and rewrite what it buffered in time (the
        /// interpolation buffer, the prediction history, a ghost's recorded history) into the destination's space and container.
        /// </summary>
        private void CarryReplicaThroughPortal(Container from, Container to, in PortalMap map, Double3 absolute, Quaternion rotation, Vector3 velocity)
        {
            var origin = ContainerRegistry.ToAbsolutePrecise(Double3.Zero, map.ToScope);
            SetFramePose(null, map.Point(absolute) - origin, map.Rotation(rotation));
            var turned = map.Direction(velocity);
            var space = Space;
            Motion.Velocity = PhysicsFrames.InSimulationPose(space)
                ? PhysicsFrames.ConvertVelocity(turned, PhysicsFrames.ToScope(transform.position, space), null, space)
                : turned;
            Interpolator?.CarryThroughPortal(in map, to);
            Predicted?.CarryThroughPortal(in map, to);
            if (NebulaRuntime.IsServer) _history?.CarryThroughPortal(in map, to, everything: false);
            Portals.RaiseCrossed(this, map.PortalId, map.FromScope, map.ToScope);
        }

        internal void InvokeSpawn()
        {
            IsSpawned = true;
            // The carried box registers once the entity is placed in the container around it (SetContainer runs before
            // the spawn), and before any behaviour hears of the spawn, so a behaviour's OnNetworkSpawn finds it.
            RegisterCarried();
            if (ScopeLayers.Enabled) StampRenderingLayer(refresh: true);
            using (PhysicsFrames.Enter(this))
                foreach (var b in Behaviours) b.OnNetworkSpawn();
        }

        internal void InvokeDespawn()
        {
            // The carried box goes first, putting whatever rides in it down in the container around the entity, while
            // the entity is still here to be evacuated from.
            UnregisterCarried();
            using (PhysicsFrames.Enter(this))
                foreach (var b in Behaviours) b.OnNetworkDespawn();
            IsSpawned = false;
        }

        private void RegisterCarried()
        {
            if (_carried == null)
            {
                var box = GetComponent<Container>();
                if (box == null || !box.enabled) return;
                _carried = box;
            }
            ContainerRegistry.RegisterDynamic(_carried, this);
            if (!_carried.IsDynamic) return; // refused (no net id yet)
            _carriedBody = GetComponent<Rigidbody>();
            Container.RegisterBody(_carriedBody, _carried);
        }

        private void UnregisterCarried()
        {
            Container.UnregisterBody(_carriedBody);
            _carriedBody = null;
            if (_carried != null && _carried.IsDynamic && _carried.Carrier == this) ContainerRegistry.UnregisterDynamic(_carried);
        }

        internal void SetAuthority(bool authority)
        {
            if (HasAuthority == authority) return;
            HasAuthority = authority;
            // A new authority (new epoch) opens its stream with keyframes so the gateway cache and ghosts restart clean.
            if (authority) foreach (var b in SyncBehaviours) { b.SyncEverSent = false; b.SyncWrittenThisTick = false; b.SyncDirty = true; SyncDirty = true; b.SyncSettlePending = false; b.SyncSettleWrittenThisTick = false; }
            if (authority) SyncSettlesPending = 0;
            // A new authority asks its own pawns: the answer can differ from the previous worker's (docs/sync-audience.md D7).
            if (authority) foreach (var b in SyncBehaviours) if (b.Audience == SyncAudience.Custom) b.AudienceDirty = true;
            // Dormancy belongs to the authority: a copy that becomes a ghost is not asleep (docs/server-owned-entities.md §6).
            if (!authority) ApplyCarriedDormancy(false, false, SleepWhenUnobserved);
            if (authority) foreach (var b in Behaviours) b.OnGainedAuthority();
            else foreach (var b in Behaviours) b.OnLostAuthority();
        }

        /// <summary>
        /// Position in the current container's local space (what goes on the wire). An entity parented under its
        /// container reads its local transform directly, which is exact even when the container moved this tick.
        /// </summary>
        public Vector3 LocalPosition
        {
            get
            {
                if (Container == null) return transform.position;
                // Directly under a frame's root (any cluster's) the local position carries that cluster's floating origin
                // on a worker (docs/frame-clusters.md D1); the frame-local one is the origin plus it, taken in double.
                var cluster = Container.Frame != null ? Container.Frame.ClusterOfRoot(transform.parent) : null;
                if (cluster != null) return PhysicsFrame.FromMember(cluster, transform.localPosition);
                var root = Container.ContentRootNow;
                bool framed = root != Container.transform;
                if (transform.parent == root) return transform.localPosition;
                // Not parented (a scene entity): a framed container's contents are already in its local coordinates
                // in simulation space; anything else goes through the box's transform.
                return framed ? Container.Frame.FromMember(root.InverseTransformPoint(transform.position)) : Container.ToLocal(transform.position);
            }
        }

        public Quaternion LocalRotation
        {
            get
            {
                if (Container == null) return transform.rotation;
                var root = Container.ContentRootNow;
                if (transform.parent == root || (Container.Frame != null && Container.Frame.ClusterOfRoot(transform.parent) != null)) return transform.localRotation;
                return root != Container.transform ? Quaternion.Inverse(root.rotation) * transform.rotation : Container.InverseRotation * transform.rotation;
            }
        }

        /// <summary>
        /// Place the entity at a pose expressed in <paramref name="container"/>'s space (world space when null). An
        /// entity parented under the container's transform is moved through its local pose, so where it ends up
        /// this frame follows wherever the container is this frame, whichever of the two is updated first: this is
        /// what keeps passengers glued to a moving ship on every process.
        /// </summary>
        public void SetLocalPose(Container container, Vector3 localPosition, Quaternion localRotation)
        {
            if (container != null)
            {
                var t = transform;
                var root = container.ContentRootNow;
                var cluster = container.Frame != null ? container.Frame.ClusterOfRoot(t.parent) : null;
                if (cluster != null)
                {
                    // Directly under a frame's root: the local position carries its cluster's floating origin on a worker
                    // (D1), and a place far from the cluster is another cluster's (docs/frame-clusters.md §3).
                    if (PhysicsFrames.MayChangeCluster(container.Frame))
                        PhysicsFrames.PlaceMember(container.Frame, t, Double3.From(localPosition), localRotation);
                    else
                    {
                        t.localPosition = PhysicsFrame.ToMember(cluster, localPosition);
                        t.localRotation = localRotation;
                    }
                }
                else if (t.parent == root)
                {
                    t.localPosition = localPosition;
                    t.localRotation = localRotation;
                }
                else if (root != container.transform) t.SetPositionAndRotation(root.TransformPoint(container.Frame.ToMember(localPosition)), root.rotation * localRotation);
                // A box of the scope's own space keeps its cache there (D31): the pose goes into the scene from there.
                else if (container.Space == null) ClientScene.PlaceEntity(this, Double3.From(container.ToWorld(localPosition)), container.Rotation * localRotation);
                else t.SetPositionAndRotation(container.ToWorld(localPosition), container.Rotation * localRotation);
            }
            else
            {
                ClientScene.PlaceEntity(this, Double3.From(localPosition), localRotation);
            }
        }

        /// <summary>
        /// The object's name for a log line, safe on a destroyed object. <c>name</c> throws once Unity has destroyed the
        /// object, and a catch block that throws escapes the loop it was protecting.
        /// </summary>
        private string SafeName => this == null ? $"destroyed#{NetId}" : name;

        public override string ToString()
        {
            string role = NebulaRuntime.IsServer ? (HasAuthority ? "auth" : "ghost") : (IsLocalPlayer ? "local" : "remote");
            string scene = IsSceneEntity ? $",scene {SceneId}" : "";
            return $"{name}#{NetId}(e{Epoch},{(Container != null ? Container.ContainerId : "-")},{role}{scene})";
        }
    }
}
