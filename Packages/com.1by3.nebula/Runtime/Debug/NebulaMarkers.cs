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
        public static readonly ProfilerMarker ClientSpawn = new ProfilerMarker("nebula.client.spawn");
        public static readonly ProfilerMarker ClientDespawn = new ProfilerMarker("nebula.client.despawn");
        /// <summary>A container ownership message: runtime containers registered and pruned, retired replicas despawned, leases applied.</summary>
        public static readonly ProfilerMarker ClientOwnership = new ProfilerMarker("nebula.client.ownership");
        /// <summary>The client's handlers of a lease change (<c>ContainerOwnershipChanged</c>), inside <see cref="ClientOwnership"/>.</summary>
        public static readonly ProfilerMarker ClientOwnershipHandlers = new ProfilerMarker("nebula.client.ownership.handlers");
        /// <summary>Every replica interpolated to the render tick.</summary>
        public static readonly ProfilerMarker ClientRemoteTick = new ProfilerMarker("nebula.client.remoteTick");
        /// <summary>Physics frames updated and posed for rendering.</summary>
        public static readonly ProfilerMarker ClientFrames = new ProfilerMarker("nebula.client.frames");
        /// <summary>The fixed step's prediction of the local pawn and what it drives.</summary>
        public static readonly ProfilerMarker ClientPredict = new ProfilerMarker("nebula.client.predict");
        /// <summary>A prediction correction replayed: the ticks after the server's re-run from its state.</summary>
        public static readonly ProfilerMarker Replay = new ProfilerMarker("nebula.predict.replay");
        /// <summary>A worker, gateway or orchestrator mirroring the runtime containers the control plane names.</summary>
        public static readonly ProfilerMarker RegistrySync = new ProfilerMarker("nebula.registry.syncRuntime");
        /// <summary>A worker taking the control plane's lease table: registration, leases, adoption.</summary>
        public static readonly ProfilerMarker WorkerRegistrationSync = new ProfilerMarker("nebula.worker.registrationSync");
        /// <summary>A worker spawning the entities a persistence restore read back.</summary>
        public static readonly ProfilerMarker PersistenceRestore = new ProfilerMarker("nebula.persistence.restore");
    }
}
