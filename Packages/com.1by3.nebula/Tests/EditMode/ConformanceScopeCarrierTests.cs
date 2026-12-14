using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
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
    /// Conformance scenario 90 (<c>docs/frame-clusters.md</c> D30, NEB-518): planet-sized carriers in a clustered scope's
    /// space, on one worker. Five framed carriers 393.6 to 553.6 km across, 5x10^7 to 2x10^8 m apart, each in its own chunk
    /// of a system scope's root grid (a game's star system), with ships in open space beside them. A carrier is not
    /// grouped by its box: what stands near a planet in open space has an origin of its own, and a carried box of another
    /// cluster answers for where a point really is, in double. Tier B, one real worker on the <see cref="ConformanceMesh"/>;
    /// the scope's scene is a preview scene stepped here. Every test runs under a watchdog that fails it, with the stack,
    /// instead of letting a spin hang the run.
    /// </summary>
    [Category("Conformance")]
    public sealed class ConformanceScopeCarrierTests
    {
        private const string Scope = "space/carriers";
        private const float Cell = 2048f;
        private const double Millimetre = 1e-3;

        // As a game's system has them (Tessera, Cinder, Doormat, Hollowmere, Farewell): absolute centres and box sides.
        private static readonly Double3[] Planets =
        {
            new Double3(-3_636_224.0, -424_783.0, -10_564_610.0),
            new Double3(-9_772_032.0, -424_783.0, -61_701_120.0),
            new Double3(90_213_380.0, -341_644.0, 67_980_290.0),
            new Double3(141_397_000.0, -363_814.0, 81_636_350.0),
            new Double3(204_534_800.0, -480_208.0, -62_530_560.0),
        };

        private static readonly float[] Sides = { 489_600f, 489_600f, 393_600f, 419_200f, 553_600f };

        private ConformanceMesh _mesh;
        private RuntimeGrid _space;
        private Scene _scene;
        private PhysicsMaterial _material;
        private ushort _cratePrefab, _shipPrefab, _planetPrefab;
        private uint _tick = 1;
        private int _passTicks;
        private float _bucketSize;
        private readonly Dictionary<Vector3Int, Container> _chunks = new Dictionary<Vector3Int, Container>();
        private readonly HashSet<Vector3Int> _kept = new HashSet<Vector3Int>();
        /// <summary>Every ship and crate spawned: the chunks they stand in stay leased.</summary>
        private readonly List<NetworkIdentity> _riders = new List<NetworkIdentity>();
        private readonly List<NetworkIdentity> _carriers = new List<NetworkIdentity>();
        private int _largeMemberWarnings;

        private ConformanceMesh.Worker W => _mesh[0];
        private ulong Id => _space.InstanceId;
        private static float Dt => NetworkTime.TickInterval;

        /// <summary>Flies its entity: every tick the velocity takes the acceleration, then the position the velocity, in the space it is in.</summary>
        private sealed class Thrust : NetworkBehaviour
        {
            public Vector3 Velocity, Acceleration;
            public float LastDt;
            public override void NetworkTick(uint tick, float deltaTime)
            {
                LastDt = deltaTime;
                Velocity += Acceleration * deltaTime;
                transform.position += Velocity * deltaTime;
            }
        }

        [SetUp]
        public void SetUp()
        {
            _passTicks = PhysicsFrames.ClusterPassTicks;
            _bucketSize = ContainerRegistry.RuntimeBucketSize;
            ContainerRegistry.RuntimeBucketSize = Cell * 4f;
            ScopeClusters.Reset();
            ScopeClusters.Enabled = true;
            PhysicsFrames.ClusterPassTicks = 2;
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            _material = new PhysicsMaterial("crate") { staticFriction = 0.6f, dynamicFriction = 0.6f, bounciness = 0f };
            _mesh = new ConformanceMesh(1);
            _scene = EditorSceneManager.NewPreviewScene();
            _space = new RuntimeGrid(Vector3.one * Cell, planar: false, scopeKey: Scope);
            NebulaChunks.Activate(_space, NebulaRoles.Worker, true, null);
            ScopeClusters.SetReach(Id, 4096f);
            _cratePrefab = _mesh.RegisterPrefab(ConformanceFrameBodiesTests.CratePrefab("crate", 1f, 60f, _material));
            var ship = ConformanceFrameBodiesTests.HoldPrefab("ship-prefab");
            ship.AddComponent<Thrust>();
            _shipPrefab = _mesh.RegisterPrefab(ship);
            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "planet";
            box.Size = Vector3.one * Sides[0];
            box.Center = Vector3.zero;
            box.OwnPhysicsFrame = true;
            box.FrameInterest = FrameInterestMode.OwnRegions;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);
            PhysicsFrames.Created += Configure;
            Application.logMessageReceived += Count;
            _largeMemberWarnings = 0;
            _tick = 1;
        }

        private void Count(string message, string stack, LogType type)
        {
            if (message.Contains("is a member of a physics frame")) _largeMemberWarnings++;
        }

        /// <summary>As a game sets a planet's frame up: clusters of 3,072 m sharing the frame's one scene.</summary>
        private static void Configure(PhysicsFrame frame)
        {
            if (frame == null || frame.Owner == null || frame.Owner.ContainerId == null || !frame.Owner.ContainerId.StartsWith("planet")) return;
            frame.ClusterReach = 3072f;
            if (frame.Clusters.Count <= 1) frame.ClusterScenes = ClusterScenes.Shared;
        }

        [TearDown]
        public void TearDown()
        {
            Application.logMessageReceived -= Count;
            PhysicsFrames.Created -= Configure;
            PhysicsFrames.ClusterPassTicks = _passTicks;
            ContainerRegistry.RuntimeBucketSize = _bucketSize;
            ScopeClusters.Enabled = true;
            _mesh.Dispose();
            PhysicsFrames.DrainPool();
            PhysicsFrames.SceneFactory = null;
            PhysicsFrames.SceneDisposer = null;
            foreach (var c in new List<Container>(ContainerRegistry.Runtime)) if (c != null) Object.DestroyImmediate(c.gameObject);
            ContainerRegistry.PruneRuntime(new HashSet<ulong>());
            ContainerRegistry.Rebuild();
            NebulaChunks.ResetForNewSession();
            ScopeClusters.Reset();
            ScopeFrames.Remove(Scope);
            _chunks.Clear();
            _kept.Clear();
            _riders.Clear();
            _carriers.Clear();
            if (_scene.IsValid()) EditorSceneManager.ClosePreviewScene(_scene);
            if (_material != null) Object.DestroyImmediate(_material);
        }

        // ------------------------------------------------------------------------------------ helpers

        private Container Chunk(Vector3Int coord)
        {
            if (_chunks.TryGetValue(coord, out var existing) && existing != null) return existing;
            var info = new InstanceContainerInfo { InstanceId = Id, ScopeKey = Scope, PartId = _space.PartIdOf(coord) };
            var chunk = ContainerRegistry.RegisterRuntime(_space.IdOf(coord), _space.PlacementOf(coord), info);
            Assert.IsNotNull(chunk, $"chunk {coord} registers");
            ContainerRegistry.ApplyLease(chunk.ContainerId, W.Id, W.Index, 1);
            chunk.transform.SetParent(null, true);
            SceneManager.MoveGameObjectToScene(chunk.gameObject, _scene);
            _chunks[coord] = chunk;
            return chunk;
        }

        private void Release(Vector3Int coord)
        {
            if (!_chunks.TryGetValue(coord, out var chunk)) return;
            _chunks.Remove(coord);
            ContainerRegistry.UnregisterRuntime(chunk.RuntimeId);
            if (chunk != null) Object.DestroyImmediate(chunk.gameObject);
        }

        /// <summary>Lease the chunks around an absolute point, as the allocator leases ahead of a ship; release the rest that nothing stands in.</summary>
        private void LeaseAround(Double3 absolute, params NetworkIdentity[] riders)
        {
            var at = CoordOf(absolute);
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                        Chunk(at + new Vector3Int(x, y, z));
            var holding = new HashSet<Container>();
            foreach (var r in riders) for (var c = r.Container; c != null; c = c.Parent) holding.Add(c.ScopeRoot ?? c);
            foreach (var r in _riders) for (var c = r.Container; c != null; c = c.Parent) holding.Add(c.ScopeRoot ?? c);
            foreach (var coord in new List<Vector3Int>(_chunks.Keys))
            {
                if (_kept.Contains(coord) || Math.Abs(coord.x - at.x) <= 2 && Math.Abs(coord.y - at.y) <= 2 && Math.Abs(coord.z - at.z) <= 2) continue;
                if (holding.Contains(_chunks[coord])) continue;
                Release(coord);
            }
        }

        private static Vector3Int CoordOf(Double3 absolute) => new Vector3Int((int)Math.Floor(absolute.X / Cell), (int)Math.Floor(absolute.Y / Cell), (int)Math.Floor(absolute.Z / Cell));

        private static Double3 ChunkAbs(Vector3Int c) => new Double3((c.x + 0.5) * Cell, (c.y + 0.5) * Cell, (c.z + 0.5) * Cell);

        private void Step(int ticks = 1)
        {
            for (int i = 0; i < ticks; i++)
            {
                W.Tick(_tick++);
                _scene.GetPhysicsScene().Simulate(Dt);
            }
        }

        /// <summary>Where an entity really is in the scope, in double: its pose in its space, up to the scope's space about its cluster, less that cluster's offset.</summary>
        private Double3 AbsoluteOf(NetworkIdentity e)
        {
            PhysicsFrames.PoseInSpace(e.transform, e.Space, out var p, out _, out _);
            var scope = PhysicsFrames.ConvertLocal(p, e.Space, null);
            var cluster = ScopeClusters.ClusterOf(e);
            if (cluster != null) return scope - cluster.OriginOffset;
            ScopeFrames.Of(Id).OriginOffsetPreciseQuiet(out double x, out double y, out double z);
            return scope - new Double3(x, y, z);
        }

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        /// <summary>
        /// Run <paramref name="body"/> with a watchdog: past <paramref name="seconds"/> the main thread is aborted, so a
        /// spin fails the test with the stack it was spinning in instead of hanging the run.
        /// </summary>
        private static void Watched(string what, double seconds, Action body)
        {
            var main = Thread.CurrentThread;
            var done = new ManualResetEventSlim(false);
            bool fired = false;
            var dog = new Thread(() =>
            {
                if (done.Wait(TimeSpan.FromSeconds(seconds))) return;
                fired = true;
#pragma warning disable 618
                main.Abort();
#pragma warning restore 618
            }) { IsBackground = true, Name = "scope-carrier-watchdog" };
            dog.Start();
            try
            {
                body();
            }
            catch (ThreadAbortException e) when (fired)
            {
                Thread.ResetAbort();
                var sb = new System.Text.StringBuilder();
                foreach (var f in PhysicsFrames.All)
                {
                    sb.Append($"\n  {f}: unit {f.ClaimUnit}, claim cells {f.ClaimCells.Count}");
                    foreach (var c in f.Clusters) sb.Append($"\n    cluster origin {c.Origin} claim {c.HasClaim} {c.ClaimLo}+{c.ClaimSize} members {(c.Root != null ? c.Root.childCount : -1)}");
                }
                TestContext.WriteLine("[carriers] frames at the abort:" + sb);
                Assert.Fail($"{what} did not finish within {seconds} s; it was in:\n{e.StackTrace}");
            }
            finally
            {
                done.Set();
            }
        }

        /// <summary>Spawn planet <paramref name="i"/>'s carrier as a game does: at its absolute origin converted by position, in its space chunk.</summary>
        private NetworkIdentity Planet(int i)
        {
            var coord = CoordOf(Planets[i]);
            _kept.Add(coord);
            var chunk = Chunk(coord);
            var position = ContainerRegistry.ToFrame(Planets[i], Id);
            NetworkIdentity identity = null;
            // Instantiated at the converted position with no parent, then spawned into its chunk (a game's PlanetCarriers).
            W.Act(() =>
            {
                identity = NetworkPrefabs.Instantiate(_planetPrefab, position, Quaternion.identity, null);
                var box = identity.GetComponent<Container>();
                box.Size = Vector3.one * Sides[i];
                box.RefreshCache();
                W.Instance.SpawnServerDriven(identity, chunk);
            });
            return identity;
        }

        /// <summary>The five planets' chunks leased, then their carriers spawned, as a game deals a system to a worker.</summary>
        private void System()
        {
            for (int i = 0; i < Planets.Length; i++) { _kept.Add(CoordOf(Planets[i])); Chunk(CoordOf(Planets[i])); }
            Step(4);
            for (int i = 0; i < Planets.Length; i++) _carriers.Add(Planet(i));
            Step(4);
        }

        /// <summary>A ship in open space at an absolute point, in the chunk there, with a loose crate resting on its hold's floor.</summary>
        private NetworkIdentity Ship(Double3 absolute, out NetworkIdentity crate)
        {
            var at = CoordOf(absolute);
            for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) for (int z = -1; z <= 1; z++) Chunk(at + new Vector3Int(x, y, z));
            var chunk = Chunk(CoordOf(absolute));
            var ship = W.SpawnServerDriven(_shipPrefab, chunk, ContainerRegistry.ToFrame(absolute, Id), Quaternion.identity);
            crate = ConformanceFrameBodiesTests.SpawnIn(W, _cratePrefab, ship.Carried, new Vector3(0.5f, 0.5f, -1.25f));
            _riders.Add(ship);
            _riders.Add(crate);
            return ship;
        }

        // ------------------------------------------------------------------------------------ the hang (d)

        [Test]
        public void FiveCarriersAloneCostADigestLayOutNoPlanetClaimAndNestInNoFrame()
        {
            Watched("five planet carriers in a clustered scope", 60.0, () =>
            {
                System();
                Step(20);
                for (int i = 0; i < _carriers.Count; i++)
                {
                    var c = _carriers[i];
                    Assert.AreSame(_chunks[CoordOf(Planets[i])], c.Container, $"planet {i} stands in its own chunk, in no other planet's frame");
                    Assert.IsNull(c.Space, $"planet {i} is in the scope's own space");
                    Assert.That(Distance(AbsoluteOf(c), Planets[i]), Is.LessThan(Millimetre), $"planet {i} is where it was put");
                }
                var clusters = ScopeClusters.ClustersOf(Id);
                Assert.AreEqual(Planets.Length, clusters.Count, "one cluster for each planet's chunk");
                foreach (var c in clusters)
                    Assert.That(Math.Max(c.ClaimSize.x, Math.Max(c.ClaimSize.y, c.ClaimSize.z)), Is.LessThanOrEqualTo(3), $"{c}: a chunk's claim, not a planet's");
                Assert.AreEqual(0, _largeMemberWarnings, "no carrier went through the frame-cluster member code");
                // The pass, with nothing joining or leaving: a digest.
                long steps = ScopeClusters.SearchSteps, reposes = ScopeClusters.Reposes;
                var times = new List<double>();
                var watch = new Stopwatch();
                for (int i = 0; i < 200; i++)
                {
                    watch.Restart();
                    ScopeClusters.Pass();
                    watch.Stop();
                    times.Add(watch.Elapsed.TotalMilliseconds);
                }
                times.Sort();
                Assert.AreEqual(steps, ScopeClusters.SearchSteps, "an unchanged pass searches for nothing");
                Assert.AreEqual(reposes, ScopeClusters.Reposes, "and moves nothing");
                Debug.Log($"[carriers] five carriers alone: {clusters.Count} clusters, largest claim {ScopeClusters.LargestPlaced} reaches, {ScopeClusters.SearchSteps} regions tested in all, member warnings {_largeMemberWarnings}; an unchanged pass median {times[100]:0.0000} ms, p95 {times[190]:0.0000} ms");
                Assert.That(times[100], Is.LessThan(0.1), "an unchanged pass costs a digest");
            });
        }

        // ------------------------------------------------------------------------------------ (a) and (b)

        /// <summary>
        /// Fly <paramref name="ships"/> (each starting at <paramref name="starts"/>) in open space: coast at
        /// <paramref name="velocity"/> for <paramref name="coast"/> ticks, then thrust at <paramref name="acceleration"/>
        /// for <paramref name="thrust"/> ticks. Returns each ship's worst error against its commanded path.
        /// </summary>
        private double[] Fly(NetworkIdentity[] ships, NetworkIdentity[] crates, Vector3[] velocity, Vector3[] acceleration, int coast, int thrust, out bool[] slept, out double[] crateDrift, out float farthest)
        {
            int n = ships.Length;
            var worst = new double[n];
            slept = new bool[n];
            crateDrift = new double[n];
            farthest = 0f;
            var expected = new Double3[n];
            var v = new Double3[n];
            var crateStart = new Vector3[n];
            var thrusts = new Thrust[n];
            for (int i = 0; i < n; i++)
            {
                thrusts[i] = ships[i].GetComponent<Thrust>();
                expected[i] = AbsoluteOf(ships[i]);
                v[i] = Double3.From(velocity[i]);
                thrusts[i].Velocity = velocity[i];
                thrusts[i].Acceleration = Vector3.zero;
                crateStart[i] = crates[i].LocalPosition;
            }
            for (int t = 0; t < coast + thrust; t++)
            {
                for (int i = 0; i < n; i++)
                {
                    if (t == coast) thrusts[i].Acceleration = acceleration[i];
                    LeaseAroundAll(expected, ships, crates);
                }
                Step();
                for (int i = 0; i < n; i++)
                {
                    float dt = thrusts[i].LastDt;
                    // The behaviour's own arithmetic, in double: the velocity is a float, as the behaviour keeps it.
                    v[i] = Double3.From(thrusts[i].Velocity);
                    expected[i] += new Double3(v[i].X * dt, v[i].Y * dt, v[i].Z * dt);
                    var now = AbsoluteOf(ships[i]);
                    worst[i] = Math.Max(worst[i], Distance(now, expected[i]));
                    expected[i] = now; // each step against its own command
                    Assert.IsNull(ships[i].Space, $"tick {t}: ship {i} stayed in open space");
                    Assert.AreSame(ships[i].Carried, crates[i].Container, $"tick {t}: crate {i} stayed in the hold");
                    crateDrift[i] = Math.Max(crateDrift[i], (crates[i].LocalPosition - crateStart[i]).magnitude);
                    farthest = Mathf.Max(farthest, ships[i].transform.position.magnitude);
                }
            }
            for (int i = 0; i < n; i++) slept[i] = crates[i].GetComponent<Rigidbody>().IsSleeping();
            return worst;
        }

        private void LeaseAroundAll(Double3[] at, NetworkIdentity[] ships, NetworkIdentity[] riders)
        {
            var keep = new List<NetworkIdentity>(ships);
            keep.AddRange(riders);
            var near = new HashSet<Vector3Int>();
            foreach (var p in at)
            {
                var c = CoordOf(p);
                for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) for (int z = -1; z <= 1; z++) near.Add(c + new Vector3Int(x, y, z));
            }
            foreach (var c in near) Chunk(c);
            var holding = new HashSet<Container>();
            keep.AddRange(_riders);
            foreach (var r in keep) for (var c = r.Container; c != null; c = c.Parent) holding.Add(c.ScopeRoot ?? c);
            foreach (var coord in new List<Vector3Int>(_chunks.Keys))
            {
                if (_kept.Contains(coord) || holding.Contains(_chunks[coord])) continue;
                bool close = false;
                foreach (var c in near) if (Math.Abs(coord.x - c.x) <= 1 && Math.Abs(coord.y - c.y) <= 1 && Math.Abs(coord.z - c.z) <= 1) { close = true; break; }
                if (!close) Release(coord);
            }
        }

        [Test]
        public void AShipBesideAPlanetAndTwoOnOppositeSidesStepExactlyWithTheirCargoAsleep()
        {
            Watched("ships beside 490 km carriers", 120.0, () =>
            {
                System();
                double half = Sides[1] * 0.5;
                // (a) One ship 250 m outside Cinder's frame, flying along its face.
                var aAt = Planets[1] + new Double3(half + 250.0, 3.0, 0.0);
                var a = Ship(aAt, out var aCrate);
                Step(60); // the crate settles
                var worstA = Fly(new[] { a }, new[] { aCrate }, new[] { new Vector3(0f, 0f, 150f) }, new[] { new Vector3(0f, 0f, 15f) }, 150, 150, out var sleptA, out var driftA, out var farA);
                Debug.Log($"[carriers] (a) a ship 250 m outside a 490 km planet's frame, coasting at 150 m/s for 150 ticks then thrusting at 15 m/s^2 for 150: worst step error {worstA[0] * 1000:0.0000} mm, crate drift {driftA[0] * 1000:0.000} mm, asleep {sleptA[0]}, simulated within {farA:0} m of Unity's origin, cluster {ScopeClusters.ClusterOf(a)} (the planet's {ScopeClusters.ClusterOf(_carriers[1])})");
                Assert.That(worstA[0], Is.LessThan(Millimetre), "(a) every step within a millimetre of the command");
                Assert.IsTrue(sleptA[0], "(a) the crate in the hold is asleep");
                Assert.That(driftA[0], Is.LessThan(Millimetre), "(a) and at rest");
                Assert.AreNotSame(ScopeClusters.ClusterOf(_carriers[1]), ScopeClusters.ClusterOf(a), "the ship has an origin of its own, not the planet's");
                Assert.That(farA, Is.LessThan(20_000f), "simulated near Unity's origin");

                // (b) Two ships on opposite sides of Tessera, at once.
                double halfT = Sides[0] * 0.5;
                var east = Ship(Planets[0] + new Double3(halfT + 300.0, 0.0, 0.0), out var eastCrate);
                var west = Ship(Planets[0] - new Double3(halfT + 300.0, 0.0, 0.0), out var westCrate);
                Step(60);
                var worstB = Fly(new[] { east, west }, new[] { eastCrate, westCrate }, new[] { new Vector3(0f, 120f, 0f), new Vector3(0f, -120f, 30f) }, new[] { new Vector3(0f, 0f, 10f), new Vector3(10f, 0f, 0f) * -1f }, 150, 150, out var sleptB, out var driftB, out var farB);
                Debug.Log($"[carriers] (b) two ships on opposite sides of a 490 km planet, 490 km apart: worst step error {worstB[0] * 1000:0.0000} mm and {worstB[1] * 1000:0.0000} mm, crate drift {driftB[0] * 1000:0.000} / {driftB[1] * 1000:0.000} mm, asleep {sleptB[0]} / {sleptB[1]}, within {farB:0} m of Unity's origin; clusters {ScopeClusters.ClusterOf(east)} and {ScopeClusters.ClusterOf(west)}");
                for (int i = 0; i < 2; i++)
                {
                    Assert.That(worstB[i], Is.LessThan(Millimetre), $"(b) ship {i}: every step within a millimetre");
                    Assert.IsTrue(sleptB[i], $"(b) ship {i}: its crate is asleep");
                    Assert.That(driftB[i], Is.LessThan(Millimetre), $"(b) ship {i}: and at rest");
                }
                Assert.AreNotSame(ScopeClusters.ClusterOf(east), ScopeClusters.ClusterOf(west), "two ships 490 km apart are not one cluster");
                Assert.That(farB, Is.LessThan(20_000f), "each simulated near Unity's origin");
                Assert.AreEqual(0, _largeMemberWarnings);
            });
        }

        // ------------------------------------------------------------------------------------ (c)

        [Test]
        public void AShipLeavesAPlanetsFrameComesBackAndCrossesToAnotherPlanetWithNoJump()
        {
            Watched("a ship between 490 km carriers", 120.0, () =>
            {
                System();
                var tessera = _carriers[0];
                double half = Sides[0] * 0.5;
                // In Tessera's frame, 150 m inside its +x face, flying out at 200 m/s.
                var start = new Vector3((float)(half - 150.0), 0f, 0f);
                NetworkIdentity ship = null;
                W.Act(() =>
                {
                    ship = NetworkPrefabs.Instantiate(_shipPrefab, start, Quaternion.identity, tessera.Carried.ContentRoot);
                    W.Instance.SpawnServerDriven(ship, tessera.Carried);
                });
                ship.SetLocalPose(tessera.Carried, start, Quaternion.identity);
                _riders.Add(ship);
                // The frame clusters it on its next pass; until then it stands 245 km from its frame's scene origin.
                Step(4);
                var thrust = ship.GetComponent<Thrust>();
                var expected = AbsoluteOf(ship);
                Assert.That(Distance(expected, Planets[0] + Double3.From(start)), Is.LessThan(Millimetre), "it starts where it was put");
                thrust.Velocity = new Vector3(200f, 0f, 0f);
                bool left = false, back = false;
                double worst = 0.0;
                var lastV = Double3.From(thrust.Velocity);
                for (int t = 0; t < 600 && !back; t++)
                {
                    LeaseAround(expected, ship);
                    Step();
                    var v = Double3.From(thrust.Velocity);
                    expected += new Double3(v.X * thrust.LastDt, v.Y * thrust.LastDt, v.Z * thrust.LastDt);
                    var now = AbsoluteOf(ship);
                    double err = Distance(now, expected);
                    if (err > 0.0005) Debug.Log($"[carriers] (c) tick {t}: step error {err * 1000:0.0000} mm, space {(ship.Space != null ? ship.Space.ContainerId : "scope")}, container {ship.Container?.ContainerId}, scene position {ship.transform.position}, cluster {ScopeClusters.ClusterOf(ship)}");
                    worst = Math.Max(worst, err);
                    expected = now;
                    if (!left && ship.Space == null) { left = true; thrust.Velocity = -thrust.Velocity; }
                    else if (left && ship.Space == tessera.Carried) back = true;
                }
                Debug.Log($"[carriers] (c) out of a 490 km planet's frame into open space and back at 200 m/s: left {left}, back {back}, worst step error {worst * 1000:0.0000} mm");
                Assert.IsTrue(left, "the ship left the planet's frame into open space");
                Assert.IsTrue(back, "and entered it again");
                Assert.That(worst, Is.LessThan(Millimetre), "no jump on the way out or in");

                // Out again, then across to Doormat, 1.2x10^8 m away: a fast transit, a slower approach, into its frame.
                var doormat = _carriers[2];
                var target = Planets[2];
                thrust.Velocity = new Vector3(200f, 0f, 0f);
                for (int t = 0; t < 600 && ship.Space != null; t++)
                {
                    LeaseAround(AbsoluteOf(ship), ship);
                    Step();
                }
                Assume.That(ship.Space, Is.Null, "out in open space again");
                var from = AbsoluteOf(ship);
                var toward = target - from;
                double length = Math.Sqrt(toward.X * toward.X + toward.Y * toward.Y + toward.Z * toward.Z);
                var dir = new Double3(toward.X / length, toward.Y / length, toward.Z / length);
                // Where the ray first meets Doormat's box (an axis-aligned cube about its centre): the slab test.
                double halfD = Sides[2] * 0.5, enter = 0.0;
                double[] o = { from.X, from.Y, from.Z }, d = { dir.X, dir.Y, dir.Z }, c = { target.X, target.Y, target.Z };
                for (int k = 0; k < 3; k++)
                    if (Math.Abs(d[k]) > 1e-12) enter = Math.Max(enter, Math.Min((c[k] - halfD - o[k]) / d[k], (c[k] + halfD - o[k]) / d[k]));
                // Fast until 20 km short of its face, then 3 km/s (50 m a tick) in.
                const double approach = 20_000.0, slow = 3_000.0;
                const int fastTicks = 300, settle = 4;
                double fast = (enter - approach) / (fastTicks * Dt);
                thrust.Velocity = new Vector3((float)(dir.X * fast), (float)(dir.Y * fast), (float)(dir.Z * fast));
                worst = 0.0;
                expected = from;
                double fastest = 0.0, worstFast = 0.0, worstSettle = 0.0;
                float farthestScene = 0f;
                bool entered = false;
                int enteredAt = -1;
                for (int t = 0; t < fastTicks + 800 && !entered; t++)
                {
                    if (t == fastTicks) thrust.Velocity = new Vector3((float)(dir.X * slow), (float)(dir.Y * slow), (float)(dir.Z * slow));
                    // The allocator leases ahead of a fast ship: the chunks where this step ends.
                    var ahead = Double3.From(thrust.Velocity);
                    LeaseAround(expected + new Double3(ahead.X * Dt, ahead.Y * Dt, ahead.Z * Dt), ship);
                    float before = ship.transform.position.magnitude;
                    Step();
                    var v = Double3.From(thrust.Velocity);
                    fastest = Math.Max(fastest, Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z));
                    expected += new Double3(v.X * thrust.LastDt, v.Y * thrust.LastDt, v.Z * thrust.LastDt);
                    var now = AbsoluteOf(ship);
                    // A step is one float add in the scene: exact to the float's grain where it is taken (2^-24 of the
                    // larger of the place and the step, each way), so the fast steps and the few after them, still
                    // taken in the place laid out for a 4x10^5 m step, are held to that; every other step to a millimetre.
                    double step = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z) * thrust.LastDt;
                    float scene = Mathf.Max(before, ship.transform.position.magnitude);
                    double grain = Millimetre + 1.2e-7 * (scene + step);
                    double error = Distance(now, expected);
                    if (t < fastTicks + settle) farthestScene = Mathf.Max(farthestScene, scene);
                    if (t < fastTicks) worstFast = Math.Max(worstFast, error / grain);
                    else if (t < fastTicks + settle) worstSettle = Math.Max(worstSettle, error / grain);
                    else worst = Math.Max(worst, error);
                    if (t < fastTicks + settle ? error > grain : error > 0.0005) Debug.Log($"[carriers] (c) transit tick {t}: step {step:0.0} m, error {error * 1000:0.0000} mm, space {(ship.Space != null ? ship.Space.ContainerId : "scope")}, scene position {ship.transform.position}, cluster {ScopeClusters.ClusterOf(ship)}");
                    expected = now;
                    if (ship.Space == doormat.Carried) { entered = true; enteredAt = t; }
                }
                var inFrame = ship.LocalPosition;
                Debug.Log($"[carriers] (c) a transit of {length / 1e6:0.0}x10^6 m at up to {fastest / 1000:0} km/s ({fastest * Dt / 1000:0} km a tick), then 20 km at {slow / 1000:0} km/s into another planet's frame: entered {entered} at tick {enteredAt}; fast steps within {worstFast:0.00} of a float's grain where taken (up to {farthestScene:0} m from Unity's origin), the {settle} after them within {worstSettle:0.00}; worst approach and entry step error {worst * 1000:0.0000} mm; frame-local {inFrame}");
                Assert.IsTrue(entered, "the ship entered Doormat's frame");
                Assert.That(enteredAt, Is.GreaterThan(fastTicks + settle + 100), "on the slow approach");
                Assert.That(worstFast, Is.LessThan(1.0), "the fast transit steps as exactly as a float step of that length can");
                Assert.That(worstSettle, Is.LessThan(1.0), "and so do the steps it slows in");
                Assert.That(worst, Is.LessThan(Millimetre), "no jump on the approach and into the frame");
                Assert.That(Distance(AbsoluteOf(ship), Planets[2] + Double3.From(inFrame)), Is.LessThan(0.01), "where the frame has it");
                Assert.AreEqual(0, _largeMemberWarnings);
            });
        }

        // ------------------------------------------------------------------------------------ scenario 92 (NEB-520)

        /// <summary>
        /// Scenario 92 (a), <c>docs/frame-clusters.md</c> D32: a ship flies out of a planet's frame where no chunk is leased
        /// at the exit. It stays in the frame, past its face, with no step off, and the grid reads its true cell (what the
        /// allocator leases); once a chunk is registered there it leaves into it once and never comes back. Before D32 the
        /// fallback put it in the planet's own chunk, from where the next resolve took it into the frame again, every tick.
        /// </summary>
        [Test]
        public void AShipLeavingAPlanetsFrameWhereNoChunkIsStaysInItUntilOneIsThenLeavesOnce()
        {
            Watched("a ship leaving a planet's frame where no chunk is", 120.0, () =>
            {
                System();
                var tessera = _carriers[0];
                double half = Sides[0] * 0.5;
                var start = new Vector3((float)(half - 150.0), 0f, 0f);
                NetworkIdentity ship = null;
                W.Act(() =>
                {
                    ship = NetworkPrefabs.Instantiate(_shipPrefab, start, Quaternion.identity, tessera.Carried.ContentRoot);
                    W.Instance.SpawnServerDriven(ship, tessera.Carried);
                });
                ship.SetLocalPose(tessera.Carried, start, Quaternion.identity);
                _riders.Add(ship);
                Step(4);
                var thrust = ship.GetComponent<Thrust>();
                thrust.Velocity = new Vector3(200f, 0f, 0f);
                var expected = AbsoluteOf(ship);
                var last = ship.Container;
                int changes = 0, wrongCell = 0;
                double worst = 0.0;
                var path = new System.Text.StringBuilder();
                // 3 s at 200 m/s: 600 m, out through the face 150 m ahead, with nothing leased beyond it.
                int outTicks = Mathf.CeilToInt(3f / Dt);
                for (int t = 0; t < outTicks; t++)
                {
                    Step();
                    var v = Double3.From(thrust.Velocity);
                    expected += new Double3(v.X * thrust.LastDt, v.Y * thrust.LastDt, v.Z * thrust.LastDt);
                    var now = AbsoluteOf(ship);
                    worst = Math.Max(worst, Distance(now, expected));
                    expected = now;
                    if (ship.Container != last) { changes++; last = ship.Container; if (path.Length < 400) path.Append($" {t}:{last?.ContainerId}"); }
                    if (_space.CoordOf(ship) != CoordOf(now)) wrongCell++;
                }
                var past = Distance(AbsoluteOf(ship), Planets[0]) - half;
                Debug.Log($"[carriers] 92 (a) out of a planet's frame with no chunk at the exit: {changes} container changes over {outTicks} ticks ({path}), {past:0} m past the face, space {(ship.Space != null ? ship.Space.ContainerId : "scope")}, worst step error {worst * 1000:0.0000} mm, ticks the grid read another cell {wrongCell}");
                Assert.That(past, Is.GreaterThan(100.0), "the ship is well past the frame's face");
                Assert.AreEqual(0, changes, "it never left the frame to come back: no chunk holds the exit");
                Assert.AreEqual(tessera.Carried, ship.Space, "it is held in the frame");
                Assert.That(worst, Is.LessThan(Millimetre), "with no step off");
                Assert.AreEqual(0, wrongCell, "the grid reads the cell it really is in, where the allocator leases");

                // A chunk is leased where it is: it leaves into it, once, and stays out.
                changes = 0;
                worst = 0.0;
                path.Clear();
                for (int t = 0; t < outTicks; t++)
                {
                    LeaseAround(expected, ship);
                    Step();
                    var v = Double3.From(thrust.Velocity);
                    expected += new Double3(v.X * thrust.LastDt, v.Y * thrust.LastDt, v.Z * thrust.LastDt);
                    var now = AbsoluteOf(ship);
                    worst = Math.Max(worst, Distance(now, expected));
                    expected = now;
                    if (ship.Container != last) { changes++; last = ship.Container; if (path.Length < 400) path.Append($" {t}:{last?.ContainerId}"); }
                }
                Debug.Log($"[carriers] 92 (a) a chunk leased at the exit: {changes} container changes ({path}), space {(ship.Space != null ? ship.Space.ContainerId : "scope")}, worst step error {worst * 1000:0.0000} mm");
                Assert.AreEqual(1, changes, "it left the frame once");
                Assert.IsNull(ship.Space, "into open space");
                Assert.AreEqual(_chunks[CoordOf(AbsoluteOf(ship))], ship.Container, "in the chunk where it is");
                Assert.That(worst, Is.LessThan(Millimetre), "with no step off");
                Assert.AreEqual(0, _largeMemberWarnings);
            });
        }

        /// <summary>
        /// Scenario 92 (b), <c>docs/frame-clusters.md</c> D33: <see cref="NetworkIdentity.PlaceAtAbsolute"/> on a worker puts
        /// an entity at an absolute point in the box of the cluster that owns it, at once and exactly: 9,900 km along into
        /// another cluster's chunk, into a planet's frame 100 km from its centre where no claim holds the point, and not at
        /// all where no box holds it. Before D33 a game converted the point and wrote it with
        /// <see cref="NetworkIdentity.PlaceInScope"/>, which read it about the entity's own cluster.
        /// </summary>
        [Test]
        public void APlacementByAbsolutePointLandsInTheBoxOfTheClusterThatOwnsIt()
        {
            Watched("placements by absolute point", 120.0, () =>
            {
                System();
                var a = Planets[0] + new Double3(Sides[0] * 0.5 + 300_000.0, 0.0, 0.0);
                var ship = Ship(a, out var crate);
                Step(4);
                Assume.That(Distance(AbsoluteOf(ship), a), Is.LessThan(Millimetre), "the ship starts where it was put");
                var aboard = AbsoluteOf(crate) - AbsoluteOf(ship);

                // 9,900 km along, where chunks are leased: another cluster's.
                var b = a + new Double3(0.0, 0.0, 9_900_000.0);
                LeaseAround(b, ship);
                Step(4);
                var turn = Quaternion.Euler(0f, 30f, 0f);
                bool placed = false;
                W.Act(() => placed = ship.PlaceAtAbsolute(b, turn));
                double offB = Distance(AbsoluteOf(ship), b);
                var inB = ship.Container;
                Step(4);
                double offBLater = Distance(AbsoluteOf(ship), b);
                Debug.Log($"[carriers] 92 (b) placed 9,900 km along: placed {placed}, container {inB?.ContainerId} (expected {_chunks[CoordOf(b)].ContainerId}), off {offB * 1000:0.0000} mm at once, {offBLater * 1000:0.0000} mm 4 ticks later, cluster {ScopeClusters.ClusterOf(ship)}");
                Assert.IsTrue(placed);
                Assert.AreEqual(_chunks[CoordOf(b)], inB, "in the chunk that holds the point, at once");
                Assert.That(offB, Is.LessThan(Millimetre), "exactly where asked, at once");
                Assert.That(offBLater, Is.LessThan(Millimetre), "and still there after the keep");
                Assert.That(Distance(AbsoluteOf(crate) - AbsoluteOf(ship), Double3.From(turn * aboard.ToVector3())), Is.LessThan(0.05), "the hold's crate came along, turned with the ship");

                // Into Doormat's frame, 100 km from its centre: no claim holds the point, its carried box does.
                var doormat = _carriers[2];
                var local = new Double3(100_000.0, 50.0, -20_000.0);
                var c = Planets[2] + local;
                W.Act(() => placed = ship.PlaceAtAbsolute(c, Quaternion.identity));
                var spaceC = ship.Space;
                double offC = Distance(ship.FramePosition, local);
                Step(4);
                double offCLater = Distance(AbsoluteOf(ship), c);
                Debug.Log($"[carriers] 92 (b) placed in a planet's frame 100 km from its centre: placed {placed}, space {(spaceC != null ? spaceC.ContainerId : "scope")}, frame-local off {offC * 1000:0.0000} mm at once, absolute off {offCLater * 1000:0.0000} mm 4 ticks later");
                Assert.IsTrue(placed);
                Assert.AreEqual(doormat.Carried, spaceC, "in the planet's frame, at once");
                Assert.That(offC, Is.LessThan(Millimetre), "at the frame-local point");
                Assert.That(offCLater, Is.LessThan(0.01), "and still there after a few ticks");

                // Where no box holds the point: nothing moves.
                var before = AbsoluteOf(ship);
                var beforeIn = ship.Container;
                var nowhere = Planets[4] + new Double3(0.0, 30_000_000.0, 0.0);
                W.Act(() => placed = ship.PlaceAtAbsolute(nowhere, Quaternion.identity));
                Debug.Log($"[carriers] 92 (b) placed where no box is: placed {placed}, moved {Distance(AbsoluteOf(ship), before) * 1000:0.0000} mm");
                Assert.IsFalse(placed, "no box holds the point");
                Assert.AreEqual(beforeIn, ship.Container);
                Assert.That(Distance(AbsoluteOf(ship), before), Is.LessThan(Millimetre), "nothing moved");
                Assert.AreEqual(0, _largeMemberWarnings);
            });
        }
    }
}
