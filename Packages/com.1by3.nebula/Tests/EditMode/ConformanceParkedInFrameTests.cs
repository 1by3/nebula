using System;
using System.Collections.Generic;
using System.Reflection;
using Nebula.World;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    /// <summary>
    /// Conformance scenario 93 (<c>docs/frame-clusters.md</c> D34, NEB-522): an entity at rest in a planet's frame, high
    /// above its hosted ground grid, where no hosted chunk is leased, has the planet's carried box itself as its container.
    /// The planet is a carrier the game spawns again on every start (it is not persistent itself) and hosts its ground's
    /// grid. A persistent ship parked there 234 km from the planet's centre is saved, every process is restarted (the
    /// store stays), the game spawns the planet again under a new container id and hosts its grid again, and the ship
    /// must come back in the planet's box at the same frame-local pose. Run with the scope's space in clusters and with one
    /// origin (set before anything spawns, NEB-521). Tier B, one or two real workers on the <see cref="ConformanceMesh"/>.
    /// </summary>
    [Category("Conformance")]
    [TestFixture(true)]
    [TestFixture(false)]
    public sealed class ConformanceParkedInFrameTests
    {
        private readonly bool _clusters;

        /// <summary>The scope's space in clusters (D21 to D30), or with one origin.</summary>
        public ConformanceParkedInFrameTests(bool clusters) { _clusters = clusters; }

        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private const string Scope = "space/parked";
        private const string GridKey = "planet/parked/ground";
        private const float Cell = 2048f;
        private const float Side = 489_600f;

        /// <summary>The planet's centre: the centre of a space chunk near the scope's origin.</summary>
        private static readonly Double3 PlanetAbsolute = new Double3(Cell * 0.5, Cell * 0.5, Cell * 0.5);

        /// <summary>Where the ship is parked, frame-local: 11 km inside the +z face, 234 km from the centre.</summary>
        private static readonly Double3 Parked = new Double3(1_234.567891, 3_210.123457, 234_213.370123);
        private static readonly Quaternion ParkedTurn = Quaternion.Euler(3f, 47f, -2f);

        private ConformanceMesh _mesh;
        private RuntimeGrid _space;
        private Scene _scene;
        private LocalPersistenceStore _store;
        private readonly List<NebulaPersistence> _persistence = new List<NebulaPersistence>();
        private ushort _planetPrefab, _shipPrefab, _otherPrefab;
        private string _oldHost;
        private uint _tick = 1;
        private float _seconds;
        private int _passTicks;
        private float _bucketSize;
        private readonly Dictionary<Vector3Int, Container> _chunks = new Dictionary<Vector3Int, Container>();

        private ulong Id => _space.InstanceId;
        private static float Dt => NetworkTime.TickInterval;

        private static ChunkGridDefinition Ground => new ChunkGridDefinition
        {
            CellSize = new Vector3(Cell, Cell, Cell),
            Planar = false,
            Ring = 1,
        };

        [SetUp]
        public void SetUp()
        {
            _passTicks = PhysicsFrames.ClusterPassTicks;
            _bucketSize = ContainerRegistry.RuntimeBucketSize;
            ContainerRegistry.RuntimeBucketSize = Cell * 4f;
            PhysicsFrames.ClusterPassTicks = 2;
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            PhysicsFrames.Created += Configure;
            _store = new LocalPersistenceStore(); // memory backend
            _store.Connect();
            _seconds = 0f;
            _tick = 1;
        }

        [TearDown]
        public void TearDown()
        {
            PhysicsFrames.Created -= Configure;
            Stop();
            _store?.Dispose();
            _store = null;
            PhysicsFrames.ClusterPassTicks = _passTicks;
            ContainerRegistry.RuntimeBucketSize = _bucketSize;
            ScopeClusters.Enabled = true;
            PhysicsFrames.DrainPool();
            PhysicsFrames.SceneFactory = null;
            PhysicsFrames.SceneDisposer = null;
        }

        /// <summary>As a game sets a planet's frame up (scenario 90).</summary>
        private static void Configure(PhysicsFrame frame)
        {
            if (frame == null || frame.Owner == null || frame.Owner.ContainerId == null || !frame.Owner.ContainerId.StartsWith("planet")) return;
            frame.ClusterReach = 3072f;
            if (frame.Clusters.Count <= 1) frame.ClusterScenes = ClusterScenes.Shared;
        }

        // ------------------------------------------------------------------------------------ the processes

        /// <summary>Every process of the mesh starts: the scope's grid, clustered or not before anything spawns, the prefabs, persistence on each worker.</summary>
        private void Start(int workers)
        {
            ScopeClusters.Reset();
            ScopeClusters.Enabled = _clusters;
            _mesh = new ConformanceMesh(workers);
            _mesh.Config.PersistenceRestoreGraceSeconds = 0f;
            _scene = EditorSceneManager.NewPreviewScene();
            _space = new RuntimeGrid(Vector3.one * Cell, planar: false, scopeKey: Scope);
            NebulaChunks.Activate(_space, NebulaRoles.Worker, true, null);
            if (_clusters) ScopeClusters.SetReach(Id, 4096f);

            // The planet is the game's: spawned on every start, not persistent.
            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "planet";
            box.Size = Vector3.one * Side;
            box.Center = Vector3.zero;
            box.OwnPhysicsFrame = true;
            box.FrameInterest = FrameInterestMode.OwnRegions;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);

            var ship = new GameObject("ship-prefab");
            ship.AddComponent<NetworkIdentity>();
            ship.AddComponent<PersistentEntity>();
            ship.AddComponent<NetworkTransform>();
            _shipPrefab = _mesh.RegisterPrefab(ship);

            var other = new GameObject("other-prefab");
            other.AddComponent<NetworkIdentity>();
            _otherPrefab = _mesh.RegisterPrefab(other);

            foreach (var w in _mesh.Workers)
            {
                var p = new NebulaPersistence(w.Instance, _mesh.Config, _store);
                float start = Time.unscaledTime - _seconds;
                p.Now = () => start + _seconds;
                typeof(NebulaWorker).GetProperty(nameof(NebulaWorker.Persistence)).SetValue(w.Instance, p);
                _persistence.Add(p);
            }
        }

        /// <summary>Every process goes; the store stays.</summary>
        private void Stop()
        {
            foreach (var p in _persistence) p?.Shutdown();
            _persistence.Clear();
            _mesh?.Dispose();
            _mesh = null;
            foreach (var c in new List<Container>(ContainerRegistry.Runtime)) if (c != null) Object.DestroyImmediate(c.gameObject);
            ContainerRegistry.PruneRuntime(new HashSet<ulong>());
            ContainerRegistry.Rebuild();
            NebulaChunks.ResetForNewSession();
            ScopeClusters.Reset();
            ScopeFrames.Remove(Scope);
            _chunks.Clear();
            if (_scene.IsValid()) EditorSceneManager.ClosePreviewScene(_scene);
        }

        private static Vector3Int CoordOf(Double3 absolute) => new Vector3Int((int)Math.Floor(absolute.X / Cell), (int)Math.Floor(absolute.Y / Cell), (int)Math.Floor(absolute.Z / Cell));

        /// <summary>A space chunk leased to <paramref name="owner"/>, as the allocator leases it.</summary>
        private Container Chunk(Vector3Int coord, ConformanceMesh.Worker owner)
        {
            if (_chunks.TryGetValue(coord, out var existing) && existing != null) return existing;
            var info = new InstanceContainerInfo { InstanceId = Id, ScopeKey = Scope, PartId = _space.PartIdOf(coord) };
            var chunk = ContainerRegistry.RegisterRuntime(_space.IdOf(coord), _space.PlacementOf(coord), info);
            Assert.IsNotNull(chunk, $"chunk {coord} registers");
            ContainerRegistry.ApplyLease(chunk.ContainerId, owner.Id, owner.Index, 1);
            chunk.transform.SetParent(null, true);
            SceneManager.MoveGameObjectToScene(chunk.gameObject, _scene);
            ContainerRegistry.NotifyLeasesChanged();
            _chunks[coord] = chunk;
            return chunk;
        }

        /// <summary>The game spawns the planet's carrier in its chunk and hosts its ground's grid under the carrier's container.</summary>
        private NetworkIdentity SpawnPlanet(ConformanceMesh.Worker w)
        {
            var chunk = Chunk(CoordOf(PlanetAbsolute), w);
            var position = ContainerRegistry.ToFrame(PlanetAbsolute, Id);
            NetworkIdentity identity = null;
            w.Act(() =>
            {
                identity = NetworkPrefabs.Instantiate(_planetPrefab, position, Quaternion.identity, null);
                w.Instance.SpawnServerDriven(identity, chunk);
            });
            var grid = RuntimeGrid.Hosted(Ground, Scope, GridKey, identity.Carried.ContainerId);
            NebulaChunks.Activate(grid, NebulaRoles.Worker, true, null);
            return identity;
        }

        /// <summary>A tick of every worker, its physics, and every worker's persistence pass with the store pumped.</summary>
        private void Step(int ticks = 1)
        {
            for (int i = 0; i < ticks; i++)
            {
                _seconds += Dt;
                foreach (var w in _mesh.Workers) w.Tick(_tick);
                _tick++;
                _scene.GetPhysicsScene().Simulate(Dt);
                for (int k = 0; k < _persistence.Count; k++)
                {
                    var p = _persistence[k];
                    _mesh.Workers[k].Act(() => { p.Update(); _store.Tick(); p.Update(); });
                }
            }
        }

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        private PersistedEntityRecord Saved(string key)
        {
            PersistedEntityRecord saved = null;
            _store.Load(key, r => saved = r);
            _store.Tick();
            return saved;
        }

        private NetworkIdentity Park(ConformanceMesh.Worker w, NetworkIdentity planet)
        {
            NetworkIdentity ship = null;
            w.Act(() =>
            {
                ship = NetworkPrefabs.Instantiate(_shipPrefab, Parked.ToVector3(), ParkedTurn, planet.Carried.ContentRoot);
                w.Instance.SpawnServerDriven(ship, planet.Carried);
                ship.PlaceInFrame(planet.Carried, Parked, ParkedTurn);
            });
            return ship;
        }

        /// <summary>Restart with one worker; the game spawns its planet again; the ship must come back where it was.</summary>
        private void RestartAndExpect(string shipKey, Double3 framePosition, Quaternion frameTurn, string what)
        {
            Stop();
            Start(1);
            var w = _mesh[0];
            // Something spawns first, so the planet comes back under another net id and container id, as after a real restart.
            var shift = Chunk(CoordOf(PlanetAbsolute), w);
            w.Act(() =>
            {
                var other = NetworkPrefabs.Instantiate(_otherPrefab, shift.transform.position, Quaternion.identity, null);
                w.Instance.SpawnServerDriven(other, shift);
            });
            var planet = SpawnPlanet(w);
            Assert.AreNotEqual(_oldHost, planet.Carried.ContainerId, $"{what}: the planet came back under another container id");
            NetworkIdentity ship = null;
            for (int i = 0; i < 20 && ship == null; i++)
            {
                Step();
                ship = _persistence[0].Find(shipKey);
            }
            Assert.IsNotNull(ship, $"{what}: the ship comes back after the restart (restored {_persistence[0].RestoredCount})");
            Step(4);
            PhysicsFrames.PoseInSpace(ship.transform, ship.Space, out var at, out var turn, out _);
            double off = Distance(at, framePosition);
            float angle = Quaternion.Angle(turn, frameTurn);
            Debug.Log($"[parked] 93 {(_clusters ? "clusters" : "one origin")} {what}: back in {ship.Container?.ContainerId} (planet {planet.Carried.ContainerId}), {off * 1000:0.0000} mm from its frame-local position, turned {angle:0.0000} deg");
            Assert.AreSame(planet.Carried, ship.Container, $"{what}: in the planet's box");
            Assert.That(off, Is.LessThan(1e-4), $"{what}: at the same frame-local position");
            Assert.That(angle, Is.LessThan(0.01f), $"{what}: turned as it was");
        }

        // ------------------------------------------------------------------------------------ the tests

        /// <summary>One worker: parked, saved, restarted, back where it was.</summary>
        [Test]
        public void AShipParkedHighInAPlanetsFrameComesBackAfterARestart()
        {
            Start(1);
            var w = _mesh[0];
            var planet = SpawnPlanet(w);
            Step(4);
            var ship = Park(w, planet);
            Step(8);
            Assert.AreSame(planet.Carried, ship.Container, "parked in the planet's own box: no hosted chunk is leased up there");
            PhysicsFrames.PoseInSpace(ship.transform, ship.Space, out var at, out var turn, out _);
            // Where it was put, to the float a frame member stands at there (the frame's cluster about the planet's centre).
            Debug.Log($"[parked] 93 {(_clusters ? "clusters" : "one origin")} placed {Distance(at, Parked) * 1000:0.0000} mm from the asked frame-local point");
            Assert.That(Distance(at, Parked), Is.LessThan(0.02), "where it was put");
            _persistence[0].SaveNow(ship);
            string key = ship.Persistent.Key;
            var saved = Saved(key);
            Debug.Log($"[parked] 93 {(_clusters ? "clusters" : "one origin")} saved: container '{saved?.ContainerId}', part '{saved?.PartId}', carrier '{saved?.CarrierKey}', local {saved?.LocalPosition}");
            Assert.IsNotNull(saved);
            Assert.AreEqual(NebulaPersistence.HostedRiderKeyPrefix + GridKey, saved.CarrierKey, "saved with the planet, by the grid it hosts");
            Assert.That(PersistentStateCodec.TryReadFramePose(saved.State, out var savedAt, out _), Is.True, "with its frame-local pose in double");
            Assert.That(Distance(savedAt, at), Is.LessThan(1e-9));
            _oldHost = planet.Carried.ContainerId;
            RestartAndExpect(key, at, turn, "one worker");
        }

        /// <summary>
        /// Two workers: the planet, with the ship parked in it, is handed from one to the other, the new owner saves the
        /// ship, and after a restart it comes back where it was.
        /// </summary>
        [Test]
        public void AShipParkedHighInAPlanetsFrameComesBackAfterTheCarrierIsHandedOverAndARestart()
        {
            Start(2);
            var w1 = _mesh[0];
            var w2 = _mesh[1];
            var planet = SpawnPlanet(w1);
            Step(4);
            var ship = Park(w1, planet);
            Step(8);
            Assert.AreSame(planet.Carried, ship.Container);
            _persistence[0].SaveNow(ship);
            string key = ship.Persistent.Key;

            // The planet's chunk, and with it the planet and what it carries, goes to w2.
            var chunk = _chunks[CoordOf(PlanetAbsolute)];
            ulong planetId = planet.NetId, shipId = ship.NetId;
            w1.Transfer(planet, w2);
            ContainerRegistry.ApplyLease(chunk.ContainerId, w2.Id, w2.Index, 2);
            ContainerRegistry.NotifyLeasesChanged();
            _mesh.Pump();
            Step(4);
            var planet2 = w2.Find(planetId);
            var ship2 = w2.Find(shipId);
            Assert.IsNotNull(planet2, "the planet is on w2");
            Assert.IsTrue(planet2.HasAuthority, "with authority");
            Assert.IsNotNull(ship2, "and the ship came with it");
            Assert.IsTrue(ship2.HasAuthority, "with authority");
            Assert.AreSame(planet2.Carried, ship2.Container, "in the planet's box");
            PhysicsFrames.PoseInSpace(ship2.transform, ship2.Space, out var at, out var turn, out _);
            _persistence[1].SaveNow(ship2);
            var saved = Saved(key);
            Debug.Log($"[parked] 93 {(_clusters ? "clusters" : "one origin")} saved by {saved?.SavedBy}: container '{saved?.ContainerId}', carrier '{saved?.CarrierKey}'");
            Assert.AreEqual(w2.Id, saved.SavedBy, "the new owner saved it");
            Assert.AreEqual(NebulaPersistence.HostedRiderKeyPrefix + GridKey, saved.CarrierKey, "with the planet");
            _oldHost = planet2.Carried.ContainerId;
            RestartAndExpect(key, at, turn, "after a handover");
        }
    }
}
