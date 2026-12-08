using Unity.Profiling;

namespace Nebula
{
    /// <summary>
    /// Unity Profiler markers around the parts of a client's and a worker's frame that apply what the mesh sent:
    /// they name those stretches in a capture, and a game can read them with a <c>ProfilerRecorder</c> (development
    /// builds and the Editor; a release build compiles them to nothing). Markers only: they change no behaviour.
    /// </summary>
    public static class NebulaMarkers
    {
        /// <summary>The client's transport poll: every message that arrived this frame, applied.</summary>
        public static readonly ProfilerMarker ClientPoll = new ProfilerMarker("nebula.client.poll");
        /// <summary>World, entity and owner state applied from snapshots.</summary>
        public static readonly ProfilerMarker ClientSnapshot = new ProfilerMarker("nebula.client.snapshot");
        /// <summary>Variable and map updates applied to replicas.</summary>
        public static readonly ProfilerMarker ClientVars = new ProfilerMarker("nebula.client.vars");
        /// <summary>Entity spawns applied: replicas created.</summary>
        public static readonly ProfilerMarker ClientSpawn = new ProfilerMarker("nebula.client.spawn");
        /// <summary>Entity despawns applied: replicas destroyed.</summary>
        public static readonly ProfilerMarker ClientDespawn = new ProfilerMarker("nebula.client.despawn");
        /// <summary>A container ownership message: runtime containers registered and pruned, retired replicas despawned, leases applied.</summary>
        public static readonly ProfilerMarker ClientOwnership = new ProfilerMarker("nebula.client.ownership");
        /// <summary>The client's handlers of a lease change (<c>ContainerOwnershipChanged</c>), inside <see cref="ClientOwnership"/>.</summary>
        public static readonly ProfilerMarker ClientOwnershipHandlers = new ProfilerMarker("nebula.client.ownership.handlers");
        /// <summary>Runtime containers named for the first time registered (their boxes and instance frames), inside <see cref="ClientOwnership"/>.</summary>
        public static readonly ProfilerMarker ClientOwnershipRegister = new ProfilerMarker("nebula.client.ownership.register");
        /// <summary>Spawns held for a container this client didn't have yet, applied as it registers (inside <see cref="ClientOwnershipRegister"/> when a lease row brings it).</summary>
        public static readonly ProfilerMarker ClientHeldSpawns = new ProfilerMarker("nebula.client.ownership.heldSpawns");
        /// <summary>Runtime containers no longer named pruned, their occupants moved to a neighbouring box, inside <see cref="ClientOwnership"/>.</summary>
        public static readonly ProfilerMarker ClientOwnershipPrune = new ProfilerMarker("nebula.client.ownership.prune");
        /// <summary>Replicas in pruned runtime containers despawned, inside <see cref="ClientOwnership"/>.</summary>
        public static readonly ProfilerMarker ClientOwnershipRetire = new ProfilerMarker("nebula.client.ownership.retire");
        /// <summary>Lease rows applied and forgotten, inside <see cref="ClientOwnership"/>.</summary>
        public static readonly ProfilerMarker ClientOwnershipLeases = new ProfilerMarker("nebula.client.ownership.leases");
        /// <summary>Every replica interpolated to the render tick.</summary>
        public static readonly ProfilerMarker ClientRemoteTick = new ProfilerMarker("nebula.client.remoteTick");
        /// <summary>Physics frames updated and posed for rendering.</summary>
        public static readonly ProfilerMarker ClientFrames = new ProfilerMarker("nebula.client.frames");
        /// <summary>The fixed step's prediction of the local pawn and what it drives.</summary>
        public static readonly ProfilerMarker ClientPredict = new ProfilerMarker("nebula.client.predict");
        /// <summary>
        /// A client's cameras starting to draw: the scene moved near the camera, the drawn scopes posed, and the game's
        /// <c>SceneRenderOrigin.Shifted</c> and <c>Drawing</c> handlers (<c>docs/container-tree.md</c> D25). Nothing under
        /// a physics frame moves (<c>docs/frame-clusters.md</c> D29).
        /// </summary>
        public static readonly ProfilerMarker DrawBegin = new ProfilerMarker("nebula.draw.begin");
        /// <summary>A client's cameras done drawing: the game's <c>SceneRenderOrigin.Restoring</c> handlers, and everything <see cref="DrawBegin"/> moved put back.</summary>
        public static readonly ProfilerMarker DrawEnd = new ProfilerMarker("nebula.draw.end");
        /// <summary>The game's <c>SceneRenderOrigin.Shifted</c>, <c>Drawing</c> and <c>Restoring</c> handlers, inside <see cref="DrawBegin"/> and <see cref="DrawEnd"/>.</summary>
        public static readonly ProfilerMarker DrawHandlers = new ProfilerMarker("nebula.draw.handlers");
        /// <summary>A prediction correction replayed: the ticks after the server's re-run from its state.</summary>
        public static readonly ProfilerMarker Replay = new ProfilerMarker("nebula.predict.replay");
        /// <summary>A runtime container being registered: moved into its scope's physics scene (a client; the scene made the first time).</summary>
        public static readonly ProfilerMarker ContainerPlace = new ProfilerMarker("nebula.containers.place");
        /// <summary>A runtime container being registered or moved: its neighbours found again.</summary>
        public static readonly ProfilerMarker ContainerRelink = new ProfilerMarker("nebula.containers.relink");
        /// <summary>A runtime container registered: its held lease, the <c>RuntimeRegistered</c> handlers, and its held children.</summary>
        public static readonly ProfilerMarker ContainerRegistered = new ProfilerMarker("nebula.containers.registered");
        /// <summary>A worker, gateway or orchestrator mirroring the runtime containers the control plane names.</summary>
        public static readonly ProfilerMarker RegistrySync = new ProfilerMarker("nebula.registry.syncRuntime");
        /// <summary>A worker taking the control plane's lease table: registration, leases, adoption.</summary>
        public static readonly ProfilerMarker WorkerRegistrationSync = new ProfilerMarker("nebula.worker.registrationSync");
        /// <summary>A worker spawning the entities a persistence restore read back.</summary>
        public static readonly ProfilerMarker PersistenceRestore = new ProfilerMarker("nebula.persistence.restore");
    }
}
