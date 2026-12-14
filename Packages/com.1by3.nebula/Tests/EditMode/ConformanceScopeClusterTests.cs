using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// Conformance scenario 88 (<c>docs/frame-clusters.md</c> D21 to D27, M5 as option B, NEB-508): a worker simulates a
    /// scope's space in clusters of its root containers, each about its own origin in the scope's one physics scene.
    /// Tier B, one real worker on the <see cref="ConformanceMesh"/>; the scope's scene is a preview scene stepped here, as
    /// <c>InstanceScenes</c> steps it in play mode.
    /// </summary>
    [Category("Conformance")]
    public sealed class ConformanceScopeClusterTests
    {
        private const string Scope = "space/clusters";
        private const float Cell = 2048f;
        private const float Dt = 1f / 30f;
        private const double Millimetre = 1e-3;

        private ConformanceMesh _mesh;
        private RuntimeGrid _space;
        private Scene _scene;
        private PhysicsMaterial _material;
        private ushort _cratePrefab, _shipPrefab, _planetPrefab;
        private uint _tick = 1;
        private int _passTicks;
        private float _bucketSize;
        private readonly Dictionary<Vector3Int, Container> _chunks = new Dictionary<Vector3Int, Container>();

        private ConformanceMesh.Worker W => _mesh[0];
        private ulong Id => _space.InstanceId;

        /// <summary>Moves its entity by <see cref="Velocity"/> in simulation space every tick, as a kinematic ship would.</summary>
        private sealed class Cruise : NetworkBehaviour
        {
            public Vector3 Velocity;
            public int Shifts;
            public float LastDt;
            public override void NetworkTick(uint tick, float deltaTime)
            {
                LastDt = deltaTime;
                transform.position += Velocity * deltaTime;
            }
            public override void OnOriginShifted(Vector3 delta) => Shifts++;
        }

        [SetUp]
        public void SetUp() => Build(true);

        [TearDown]
        public void TearDown() => Teardown();

        private void Build(bool clusters)
        {
            _passTicks = PhysicsFrames.ClusterPassTicks;
            // As a chunked world sets it (NebulaChunkedWorld): a few buckets per chunk.
            _bucketSize = ContainerRegistry.RuntimeBucketSize;
            ContainerRegistry.RuntimeBucketSize = Cell * 4f;
            ScopeClusters.Reset();
            ScopeClusters.Enabled = clusters;
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            _material = new PhysicsMaterial("crate") { staticFriction = 0.6f, dynamicFriction = 0.6f, bounciness = 0f };
            _mesh = new ConformanceMesh(1);
            _scene = EditorSceneManager.NewPreviewScene();
            _space = new RuntimeGrid(Vector3.one * Cell, planar: false, scopeKey: Scope);
            NebulaChunks.Activate(_space, NebulaRoles.Worker, true, null);
            _cratePrefab = _mesh.RegisterPrefab(ConformanceFrameBodiesTests.CratePrefab("crate", 1f, 60f, _material));
            var ship = ConformanceFrameBodiesTests.CratePrefab("ship", 4f, 2000f, _material);
            var body = ship.GetComponent<Rigidbody>();
            body.isKinematic = true;
            ship.AddComponent<Cruise>();
            _shipPrefab = _mesh.RegisterPrefab(ship);
            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "scope-cluster-planet";
            box.Size = Vector3.one * 400f;
            box.Center = Vector3.zero;
            box.OwnPhysicsFrame = true;
            box.FrameInterest = FrameInterestMode.OwnRegions;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);
            _tick = 1;
        }

        private void Teardown()
        {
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
            ScopeFrames.Remove(InstanceKey);
            _chunks.Clear();
            if (_scene.IsValid()) EditorSceneManager.ClosePreviewScene(_scene);
            if (_material != null) Object.DestroyImmediate(_material);
        }

        // ------------------------------------------------------------------------------------ helpers

        /// <summary>A chunk of the scope leased to the worker, registered from its lease row, in the scope's scene.</summary>
        private Container Chunk(Vector3Int coord, bool ground = false)
        {
            if (_chunks.TryGetValue(coord, out var existing) && existing != null) return existing;
            var info = new InstanceContainerInfo { InstanceId = Id, ScopeKey = Scope, PartId = _space.PartIdOf(coord) };
            var chunk = ContainerRegistry.RegisterRuntime(_space.IdOf(coord), _space.PlacementOf(coord), info);
            Assert.IsNotNull(chunk, $"chunk {coord} registers");
            ContainerRegistry.ApplyLease(chunk.ContainerId, W.Id, W.Index, 1);
            // In the scope's scene, a root of it, as InstanceScenes puts a scope's root container in play mode.
            chunk.transform.SetParent(null, true);
            SceneManager.MoveGameObjectToScene(chunk.gameObject, _scene);
            if (ground)
            {
                var g = new GameObject("ground");
                g.transform.SetParent(chunk.transform, false);
                g.transform.localPosition = new Vector3(0f, -0.5f, 0f);
                g.AddComponent<BoxCollider>().size = new Vector3(200f, 1f, 200f);
            }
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

        private Vector3Int CoordOf(Double3 absolute) => new Vector3Int((int)Math.Floor(absolute.X / Cell), (int)Math.Floor(absolute.Y / Cell), (int)Math.Floor(absolute.Z / Cell));

        private static Double3 ChunkAbs(Vector3Int c) => new Double3((c.x + 0.5) * Cell, (c.y + 0.5) * Cell, (c.z + 0.5) * Cell);

        private NetworkIdentity Crate(Container chunk, Vector3 local) => ConformanceFrameBodiesTests.SpawnIn(W, _cratePrefab, chunk, local);

        private void Step(int ticks = 1)
        {
            for (int i = 0; i < ticks; i++)
            {
                W.Tick(_tick++);
                _scene.GetPhysicsScene().Simulate(Dt);
            }
        }

        private Double3 Absolute(Component c) => ContainerRegistry.ToAbsolutePrecise(Double3.From(c.transform.position), Id);

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        /// <summary>A body resting on a chunk's ground: its largest step, whether it slept, and how far it moved after settling, in its chunk's coordinates.</summary>
        private struct Rest
        {
            public double LargestStep, Drift, Placement;
            public bool Slept;
            public Vector3 Sim;
        }

        private Rest Settle(NetworkIdentity crate, Container chunk, int settle, int hold, Vector3 placedAt = default)
        {
            var body = crate.GetComponent<Rigidbody>();
            Step(settle);
            var r = new Rest { Slept = body.IsSleeping() };
            var settled = chunk.transform.InverseTransformPoint(crate.transform.position);
            r.Placement = new Vector2(settled.x - placedAt.x, settled.z - placedAt.z).magnitude;
            var start = chunk.transform.InverseTransformPoint(crate.transform.position);
            var last = start;
            for (int i = 0; i < hold; i++)
            {
                Step();
                var now = chunk.transform.InverseTransformPoint(crate.transform.position);
                r.LargestStep = Math.Max(r.LargestStep, (now - last).magnitude);
                r.Drift = Math.Max(r.Drift, (now - start).magnitude);
                r.Slept |= body.IsSleeping();
                last = now;
            }
            r.Sim = crate.transform.position;
            return r;
        }

        // ------------------------------------------------------------------------------------ the headline

        [Test]
        public void TwoBodiesTenToTheNineMetresApartEachRestSleepAndHoldUnderAMillimetre()
        {
            var far = new Double3(1_000_000_000.0 + 512.37, 0.0, 300_000.61);
            var homeChunk = Chunk(Vector3Int.zero, ground: true);
            var farChunk = Chunk(CoordOf(far), ground: true);
            var home = Crate(homeChunk, new Vector3(0.37f, 0.5f, 0.61f));
            var away = Crate(farChunk, new Vector3(0.37f, 0.5f, 0.61f));
            ScopeClusters.Pass();
            Assert.AreEqual(2, ScopeClusters.ClustersOf(Id).Count, "two groups 10^9 m apart are two clusters");
            Assert.AreNotSame(ScopeClusters.ClusterOf(home), ScopeClusters.ClusterOf(away));
            var placed = new Vector3(0.37f, 0.5f, 0.61f);
            var near = Settle(home, homeChunk, 60, 150, placed);
            var after = Settle(away, farChunk, 60, 150, placed);
            Debug.Log($"[scope-clusters] headline, with clusters: home step {near.LargestStep * 1000:0.000} mm, drift {near.Drift * 1000:0.000} mm, slept {near.Slept}; " +
                      $"10^9 m out step {after.LargestStep * 1000:0.000} mm, drift {after.Drift * 1000:0.000} mm, placed within {after.Placement * 1000:0.000} mm of where it was put, slept {after.Slept}, at {after.Sim} in simulation space");
            foreach (var r in new[] { near, after })
            {
                Assert.That(r.LargestStep, Is.LessThan(Millimetre), "each step under a millimetre");
                Assert.That(r.Drift, Is.LessThan(Millimetre), "and it holds");
                Assert.IsTrue(r.Slept, "and sleeps");
                Assert.That(r.Placement, Is.LessThan(Millimetre), "where it was put, to the millimetre");
                Assert.That(r.Sim.magnitude, Is.LessThan(20_000f), "simulated near Unity's origin");
            }
            var awayAbs = ChunkAbs(CoordOf(far)) + Double3.From(farChunk.transform.InverseTransformPoint(away.transform.position));
            Assert.That(Distance(Absolute(away), awayAbs), Is.LessThan(Millimetre), "and its absolute position reads back by position");

            // Before: the same, one origin for the scope (today's code path), held at the home chunk.
            Teardown();
            Build(false);
            homeChunk = Chunk(Vector3Int.zero, ground: true);
            farChunk = Chunk(CoordOf(far), ground: true);
            home = Crate(homeChunk, new Vector3(0.37f, 0.5f, 0.61f));
            away = Crate(farChunk, new Vector3(0.37f, 0.5f, 0.61f));
            ScopeClusters.Pass();
            Assert.AreEqual(0, ScopeClusters.ClustersOf(Id).Count, "off: one origin");
            var before = Settle(away, farChunk, 60, 150, placed);
            // A body pushed along the ground: one origin 10^9 m away steps it in multiples of 64 m, or not at all.
            var body = away.GetComponent<Rigidbody>();
            var x0 = body.position.x;
            body.WakeUp();
            body.linearVelocity = new Vector3(3f, 0f, 0f);
            Step();
            float pushed = body.position.x - x0;
            Debug.Log($"[scope-clusters] headline, before (one origin): 10^9 m out step {before.LargestStep:0.000} m, drift {before.Drift:0.000} m, placed {before.Placement:0.000} m from where it was put, slept {before.Slept}, at {before.Sim}; a step at 3 m/s moved it {pushed:0.000} m (0.100 m expected)");
            Assert.That(Math.Max(before.Placement, Math.Abs(pushed - 0.1)), Is.GreaterThan(0.01), "one origin 10^9 m away cannot place or step a body to a centimetre");
        }

        // ------------------------------------------------------------------------------------ one cluster is today's

        [Test]
        public void AScopeOfOneClusterIsBitIdenticalWithTheFeatureOnAndOff()
        {
            var on = Record();
            Assert.AreEqual(0, ScopeClusters.ClustersOf(Id).Count, "one group: no clusters");
            Assert.AreEqual(0, ScopeClusters.Reposes, "nothing re-posed");
            Teardown();
            Build(false);
            var off = Record();
            Assert.AreEqual(off.Count, on.Count);
            for (int i = 0; i < on.Count; i++) Assert.AreEqual(off[i], on[i], $"sample {i} is bit for bit the same");
        }

        private List<Vector3> Record()
        {
            var a = Chunk(new Vector3Int(3, 0, -2), ground: true);
            var b = Chunk(new Vector3Int(4, 0, -2), ground: true);
            var crates = new List<NetworkIdentity>
            {
                Crate(a, new Vector3(0.3f, 2f, 0.1f)), Crate(a, new Vector3(5.3f, 1f, -3.1f)), Crate(b, new Vector3(-20f, 3f, 7f)),
            };
            crates[2].GetComponent<Rigidbody>().linearVelocity = new Vector3(3f, 0f, 1f);
            var samples = new List<Vector3>();
            for (int i = 0; i < 90; i++)
            {
                Step();
                foreach (var c in crates) { samples.Add(c.transform.position); samples.Add(c.transform.eulerAngles); }
            }
            return samples;
        }

        // ------------------------------------------------------------------------------------ a ship flown between groups

        [Test]
        public void AShipFlownFromOneGroupToTheOtherMergesThemWithNoJump()
        {
            PhysicsFrames.ClusterPassTicks = 2;
            var start = Chunk(Vector3Int.zero);
            Chunk(new Vector3Int(8, 0, 0)); // 16 km on: a group of its own
            var ship = ConformanceFrameBodiesTests.SpawnIn(W, _shipPrefab, start, new Vector3(10f, 0f, 0f));
            var v = new Vector3(600f, 0f, 0f);
            var cruise = ship.GetComponent<Cruise>();
            cruise.Velocity = v;
            ScopeClusters.Pass();
            Assert.AreEqual(2, ScopeClusters.ClustersOf(Id).Count, "two groups to begin with");
            var last = Absolute(ship);
            double worst = 0.0;
            int merged = -1;
            for (int i = 0; i < 60 * 60 && merged < 0; i++)
            {
                // Lease ahead, as the allocator would: the chunk the ship is about to enter.
                var next = last + new Double3(v.x * Dt * 2, 0, 0);
                Chunk(CoordOf(next));
                Step();
                var now = Absolute(ship);
                worst = Math.Max(worst, Math.Abs(now.X - last.X - v.x * cruise.LastDt));
                Assert.That(Math.Abs(now.Y - last.Y) + Math.Abs(now.Z - last.Z), Is.LessThan(Millimetre), $"tick {i}: no sideways jump");
                last = now;
                if (ScopeClusters.ClustersOf(Id).Count == 0) merged = i;
            }
            Debug.Log($"[scope-clusters] ship between groups: merged at tick {merged}, worst step error {worst * 1000:0.000} mm, re-poses {ScopeClusters.Reposes}");
            Assert.That(merged, Is.GreaterThanOrEqualTo(0), "the groups joined into one");
            Assert.That(worst, Is.LessThan(Millimetre), "the ship's absolute position advanced by its speed every tick, to the millimetre");
            Assert.AreEqual(v, ship.GetComponent<Cruise>().Velocity);
        }

        // ------------------------------------------------------------------------------------ a planet's frame in a far cluster

        [Test]
        public void LeavingAndEnteringAPlanetsFrameInAFarClusterKeepsTheAbsolutePosition()
        {
            PhysicsFrames.ClusterPassTicks = 2;
            Chunk(Vector3Int.zero, ground: true);
            var farAt = new Double3(40_000_000.0 + 1024.0, 1024.0, -7_000_000.0 + 1024.0);
            var chunk = Chunk(CoordOf(farAt));
            var planet = W.SpawnServerDriven(_planetPrefab, chunk, chunk.transform.position, Quaternion.identity);
            Assume.That(planet.Carried?.Frame, Is.Not.Null);
            ScopeClusters.Pass();
            Assert.AreEqual(2, ScopeClusters.ClustersOf(Id).Count);
            Assert.IsFalse(ScopeClusters.ClusterOf(planet).IsPrimary, "the planet is in the far cluster");
            // A body in the planet's frame, 150 m from its centre, flying out at 40 m/s.
            var ship = ConformanceFrameBodiesTests.SpawnIn(W, _shipPrefab, planet.Carried, new Vector3(150f, 0f, 0f));
            var cruise = ship.GetComponent<Cruise>();
            Double3 AbsoluteOf(NetworkIdentity e)
            {
                PhysicsFrames.PoseInSpace(e.transform, e.Space, out var p, out _, out _);
                return ContainerRegistry.ToAbsolutePrecise(PhysicsFrames.ConvertLocal(p, e.Space, null), Id);
            }
            var expected = AbsoluteOf(ship);
            // In frame coordinates the ship moves 40 m/s along +x; out of the frame, the same velocity in scope space.
            cruise.Velocity = new Vector3(40f, 0f, 0f);
            bool left = false, back = false;
            double worst = 0.0;
            for (int i = 0; i < 300 && !back; i++)
            {
                Step();
                expected += new Double3(cruise.Velocity.x * cruise.LastDt, 0, 0);
                var now = AbsoluteOf(ship);
                worst = Math.Max(worst, Distance(now, expected));
                if (!left && ship.Space == null) { left = true; cruise.Velocity = -cruise.Velocity; }
                else if (left && ship.Space == planet.Carried) back = true;
            }
            Debug.Log($"[scope-clusters] planet frame in a far cluster: left {left}, back {back}, worst {worst * 1000:0.000} mm");
            Assert.IsTrue(left, "the ship left the planet's frame into scope space");
            Assert.IsTrue(back, "and entered it again");
            Assert.That(worst, Is.LessThan(Millimetre), "its absolute position never jumped");
            Assert.AreSame(ScopeClusters.ClusterOf(planet), ScopeClusters.ClusterOf(ship), "both stand in the far cluster");
        }

        // ------------------------------------------------------------------------------------ a lone fast mover

        [Test]
        public void ALoneMoverAtAMillionMetresASecondKeepsOneClusterAndItsPrecision()
        {
            Chunk(Vector3Int.zero, ground: true); // the scope's home, a cluster of its own throughout
            var at = new Double3(100_000_000.0 + 7.25, 512.5, 3.75);
            var chunk = Chunk(CoordOf(at));
            var ship = ConformanceFrameBodiesTests.SpawnIn(W, _shipPrefab, chunk, (at - ChunkAbs(CoordOf(at))).ToVector3());
            var v = new Vector3(1_000_000f, 0f, 0f);
            ScopeClusters.Pass();
            var cluster = ScopeClusters.ClusterOf(ship);
            Assert.IsNotNull(cluster);
            var cruise = ship.GetComponent<Cruise>();
            Step(); // the worker's tick length
            float dt = cruise.LastDt;
            Assume.That(dt, Is.GreaterThan(0f));
            int ticks = (int)Math.Round(10.0 / dt);
            cruise.Velocity = v;
            var last = Absolute(ship);
            double worst = 0.0, farthest = 0.0;
            var watch = new Stopwatch();
            for (int i = 0; i < ticks; i++)
            {
                // Lease the chunk the ship is about to enter, as the allocator's lead would; the rest go.
                var next = last + new Double3(v.x * dt, 0, 0);
                var nextCoord = CoordOf(next);
                Chunk(nextCoord);
                foreach (var coord in new List<Vector3Int>(_chunks.Keys))
                    if (coord != Vector3Int.zero && coord != nextCoord && _chunks[coord] != ship.Container) Release(coord);
                watch.Start();
                Step();
                watch.Stop();
                var now = Absolute(ship);
                double err = Math.Abs(now.X - last.X - v.x * cruise.LastDt) + Math.Abs(now.Y - last.Y) + Math.Abs(now.Z - last.Z);
                worst = Math.Max(worst, err);
                farthest = Math.Max(farthest, ship.transform.position.magnitude);
                Assert.AreSame(cluster, ScopeClusters.ClusterOf(ship), $"tick {i}: one cluster throughout");
                last = now;
            }
            Debug.Log($"[scope-clusters] lone mover at 10^6 m/s for 10 s: worst step error {worst * 1000:0.000} mm, farthest from Unity's origin {farthest:0} m, " +
                      $"followed {ScopeClusters.Followed}, {watch.Elapsed.TotalMilliseconds / ticks:0.000} ms a tick (with the physics step)");
            Assert.That(worst, Is.LessThan(Millimetre), "every step to the millimetre");
            Assert.That(farthest, Is.LessThan(60_000.0), "it never strays far from Unity's origin");
        }

        // ------------------------------------------------------------------------------------ conversions and casts

        [Test]
        public void OutsideACallbackConversionsAndCastsAnswerByPosition()
        {
            var homeChunk = Chunk(Vector3Int.zero, ground: true);
            var farAbs = new Double3(10_000_000.0 + 1024.0, 1024.0, 1024.0);
            var farChunk = Chunk(CoordOf(farAbs), ground: true);
            var home = Crate(homeChunk, new Vector3(0.25f, 0.5f, 0.75f));
            var away = Crate(farChunk, new Vector3(0.25f, 0.5f, 0.75f));
            ScopeClusters.Pass();
            Step(30);
            var awayCluster = ScopeClusters.ClusterOf(away);
            Assert.IsFalse(awayCluster.IsPrimary);
            var awayAbs = ChunkAbs(CoordOf(farAbs)) + Double3.From(farChunk.transform.InverseTransformPoint(away.transform.position));
            Assert.That(Distance(Absolute(away), awayAbs), Is.LessThan(Millimetre), "ToAbsolutePrecise answers by the cluster whose claim holds the position");
            var back = ContainerRegistry.ToFrame(awayAbs, Id);
            Assert.That((back - away.transform.position).magnitude, Is.LessThan(1e-3f), "ToFrame answers by the cluster that owns the absolute point");
            var homeBack = ContainerRegistry.ToFrame(Absolute(home), Id);
            Assert.That((homeBack - home.transform.position).magnitude, Is.LessThan(1e-3f));
            // A ray down onto each crate, from where ToFrame puts a point 5 m above it, hits that crate.
            var ps = _scene.GetPhysicsScene();
            foreach (var crate in new[] { home, away })
            {
                var above = ContainerRegistry.ToFrame(Absolute(crate) + new Double3(0, 5, 0), Id);
                Assert.IsTrue(ps.Raycast(above, Vector3.down, out var hit, 10f), $"a ray down onto {crate.name}");
                Assert.AreSame(crate.gameObject, hit.collider.gameObject, "hits that crate, in its own cluster");
            }
            // ScopeFrame.Cell inside an entity's scope (as in its callbacks) is its cluster's; outside, the primary's.
            var frame = ScopeFrames.Of(Id);
            using (PhysicsFrames.Near(away)) Assert.AreEqual(awayCluster.Cell, frame.Cell, "near the far crate, its cluster's cell");
            Assert.AreEqual(ScopeClusters.ClustersOf(Id)[0].Space.Primary.Cell, frame.Cell, "outside, the primary's (warned)");
        }

        [Test]
        public void OffsetAndDistanceBetweenAPlanetsClusterAndAFarClusterAreExact()
        {
            var planetChunk = Chunk(Vector3Int.zero);
            var planet = W.SpawnServerDriven(_planetPrefab, planetChunk, planetChunk.transform.position, Quaternion.identity);
            var rider = ConformanceFrameBodiesTests.SpawnIn(W, _cratePrefab, planet.Carried, new Vector3(12.5f, 3.25f, -7.75f));
            rider.GetComponent<Rigidbody>().isKinematic = true;
            var farAbs = new Double3(50_000_000.0 + 1024.0, 1024.0, -20_000_000.0 + 1024.0);
            var farChunk = Chunk(CoordOf(farAbs));
            var crate = Crate(farChunk, new Vector3(0.5f, 0.25f, -0.125f));
            crate.GetComponent<Rigidbody>().isKinematic = true;
            ScopeClusters.Pass();
            Assert.AreEqual(2, ScopeClusters.ClustersOf(Id).Count);
            var riderAbs = ChunkAbs(Vector3Int.zero) + new Double3(12.5, 3.25, -7.75);
            var crateAbs = ChunkAbs(CoordOf(farAbs)) + new Double3(0.5, 0.25, -0.125);
            double truth = Distance(riderAbs, crateAbs);
            double measured = PhysicsFrames.Distance(rider, crate);
            Debug.Log($"[scope-clusters] distance between a planet's rider and a crate {truth / 1000:0} km away in another cluster: error {Math.Abs(measured - truth) * 1000:0.000} mm");
            Assert.That(Math.Abs(measured - truth), Is.LessThan(Millimetre), "Distance is exact across scope clusters");
            Assert.That(Math.Abs(PhysicsFrames.Distance(crate, rider) - truth), Is.LessThan(Millimetre), "both ways");
            var offset = PhysicsFrames.Offset(crate, rider);
            var dir = (riderAbs - crateAbs);
            double len = Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y + dir.Z * dir.Z);
            Assert.That(Vector3.Angle(offset, new Vector3((float)(dir.X / len), (float)(dir.Y / len), (float)(dir.Z / len))), Is.LessThan(1e-3f), "Offset points the true way");
        }

        // ------------------------------------------------------------------------------------ instance scopes (D28)

        private const string InstanceKey = "instance/clusters";

        /// <summary>A part of an instance scope, registered from its lease row (a root placement), leased here, with ground, in the scope's scene.</summary>
        private Container Part(string part, Double3 at)
        {
            ulong scope = ScopeKeys.Hash(InstanceKey);
            var info = new InstanceContainerInfo { InstanceId = scope, ScopeKey = InstanceKey, PartId = part };
            var c = ContainerRegistry.RegisterRuntime(ScopeKeys.Hash(InstanceKey + "/" + part), ContainerPlacement.Root(at, new Vector3(200f, 40f, 200f)), info);
            Assert.IsNotNull(c, $"part {part} registers");
            ContainerRegistry.ApplyLease(c.ContainerId, W.Id, W.Index, 1);
            c.transform.SetParent(null, true);
            SceneManager.MoveGameObjectToScene(c.gameObject, _scene);
            var g = new GameObject("ground");
            g.transform.SetParent(c.transform, false);
            g.transform.localPosition = new Vector3(0f, -0.5f, 0f);
            g.AddComponent<BoxCollider>().size = new Vector3(200f, 1f, 200f);
            return c;
        }

        [Test]
        public void AnInstanceWhosePartsAreTenToTheNineMetresApartIsSimulatedInClustersAboutItsPin()
        {
            ulong scope = ScopeKeys.Hash(InstanceKey);
            var hallAbs = new Double3(-69_812_950.423, -287_858.949, -89_203_063.320);
            var vaultAbs = hallAbs + new Double3(1_000_000_000.0, 0.0, 250_000.5);
            var hall = Part("hall", hallAbs);
            var frame = ScopeFrames.Of(scope);
            Assert.IsTrue(frame.IsPinned, "the instance's first part pinned its frame");
            var pin = frame.PrimaryCell;
            // The far part arrives while the instance has one origin: placed about the pin, 10^9 m out, where a float is 64 m apart.
            var vault = Part("vault", vaultAbs);
            var placed = new Vector3(0.37f, 0.5f, 0.61f);
            var inHall = Crate(hall, placed);
            ScopeClusters.Pass();
            Assert.AreEqual(2, ScopeClusters.ClustersOf(scope).Count, "two parts 10^9 m apart are two clusters");
            Assert.AreEqual(pin, frame.PrimaryCell, "the hall's cluster keeps the pin");
            Assert.IsTrue(ScopeClusters.ClusterOf(hall).IsPrimary);
            Assert.That(vault.transform.position.magnitude, Is.LessThan(20_000f), "the vault stands near Unity's origin now");
            var vaultBack = ContainerRegistry.ToAbsolutePrecise(Double3.From(vault.transform.position), scope);
            Assert.That(Distance(vaultBack, vaultAbs), Is.LessThan(Millimetre), "placed from its row's centre in double, exactly, though it arrived 64 m-coarse");
            var inVault = Crate(vault, placed);
            var near = Settle(inHall, hall, 60, 150, placed);
            var after = Settle(inVault, vault, 60, 150, placed);
            Debug.Log($"[scope-clusters] instance scope, parts 10^9 m apart: hall step {near.LargestStep * 1000:0.000} mm, drift {near.Drift * 1000:0.000} mm; " +
                      $"vault step {after.LargestStep * 1000:0.000} mm, drift {after.Drift * 1000:0.000} mm, placed within {after.Placement * 1000:0.000} mm, slept {after.Slept}, at {after.Sim}; vault read back {Distance(vaultBack, vaultAbs) * 1000:0.000} mm off");
            foreach (var r in new[] { near, after })
            {
                Assert.That(r.LargestStep, Is.LessThan(Millimetre));
                Assert.That(r.Drift, Is.LessThan(Millimetre));
                Assert.IsTrue(r.Slept);
                Assert.That(r.Placement, Is.LessThan(Millimetre));
            }
            // Inside the vault's callbacks the frame answers for the vault's cluster; outside, for the pin's.
            using (PhysicsFrames.Near(inVault)) Assert.AreEqual(ScopeClusters.ClusterOf(vault).Cell, frame.Cell);
            Assert.AreEqual(pin, frame.Cell);

            // The vault leaves this worker: one group again, about the pin, and nothing in the hall moved.
            var hallBefore = inHall.transform.position;
            Object.DestroyImmediate(inVault.gameObject);
            Assert.IsTrue(ContainerRegistry.UnregisterRuntime(vault.RuntimeId));
            ScopeClusters.Pass();
            Assert.IsFalse(ScopeClusters.IsClustered(scope), "one origin again");
            Assert.AreEqual(pin, frame.PrimaryCell, "the pin's");
            Assert.AreEqual(hallBefore, inHall.transform.position);
            // And the frame goes with the instance's last part, its clusters with it.
            Object.DestroyImmediate(inHall.gameObject);
            Assert.IsTrue(ContainerRegistry.UnregisterRuntime(hall.RuntimeId));
            Assert.IsFalse(ScopeFrames.HasFrame(scope), "the pinned frame goes with the instance's last part");
        }

        [Test]
        public void AGridTakingOverAClusteredInstanceFrameStandsEveryPartAboutOneOrigin()
        {
            ulong scope = ScopeKeys.Hash(InstanceKey);
            var hallAbs = new Double3(1024.0 * 3 + 10.0, 0.0, 0.0);
            var vaultAbs = hallAbs + new Double3(50_000_000.0, 0.0, 0.0);
            var hall = Part("hall", hallAbs);
            var vault = Part("vault", vaultAbs);
            ScopeClusters.Pass();
            Assert.IsTrue(ScopeClusters.IsClustered(scope));
            // A grid names the scope: the pinned frame gives way, and its clusters with it, every part back about the pin's cell.
            ScopeFrames.Ensure(InstanceKey, scope, new Vector3(1024f, 1024f, 1024f));
            Assert.IsFalse(ScopeClusters.IsClustered(scope), "the clusters went with the pinned frame");
            // The grid's activation re-places every container about its frame (docs/scope-frames.md D5); until then they stand
            // about one origin, the pin's: the vault is where it is from the hall, to a float 50,000 km out.
            var apart = Double3.From(vault.transform.position) - Double3.From(hall.transform.position);
            double error = Distance(apart, vaultAbs - hallAbs);
            Debug.Log($"[scope-clusters] a grid took over a clustered instance frame: the vault stands {error:0.000} m from where it is from the hall (one origin, 50,000 km apart)");
            Assert.That(error, Is.LessThan(8.0), "both parts about one origin again");
            ContainerRegistry.UnregisterRuntime(hall.RuntimeId);
            ContainerRegistry.UnregisterRuntime(vault.RuntimeId);
            ScopeFrames.Remove(InstanceKey);
        }

        // ------------------------------------------------------------------------------------ chunk rows (NEB-524)

        /// <summary>
        /// NEB-524: the lease row of a chunk the allocator asks for around a far cluster (a ship dropped out of a warp
        /// 51,000 km away) carries the chunk's true absolute centre, whichever cluster the chunk stands about, so every
        /// process that registers the chunk from its row (a client, the first frame it draws it) puts it where it is.
        /// Before the fix the row's centre was the chunk's centre in one cluster's simulation space, taken back to absolute
        /// through whichever cluster's claim lies nearest that point, which can be another one: whole cells off.
        /// </summary>
        [TestCase(false, TestName = "AChunkRowBesideAFarClusterCarriesItsTrueAbsoluteCentre(a cluster with members)")]
        [TestCase(true, TestName = "AChunkRowBesideAFarClusterCarriesItsTrueAbsoluteCentre(a place only reserved, as a drop-out's)")]
        public void AChunkRowBesideAFarClusterCarriesItsTrueAbsoluteCentre(bool reservedOnly)
        {
            var far = new Double3(3_667_968.0 + 512.37, 423_936.0 - 22.0, 10_817_536.0 + 300.61);
            var homeChunk = Chunk(Vector3Int.zero, ground: true);
            Crate(homeChunk, new Vector3(0.37f, 0.5f, 0.61f));
            var farCoord = CoordOf(far);
            if (reservedOnly)
            {
                // A second group elsewhere, so the scope is already simulated in clusters when the ship drops out.
                Crate(Chunk(CoordOf(new Double3(-1_000_000_000.0, 0.0, 0.0)), ground: true), new Vector3(0.37f, 0.5f, 0.61f));
                ScopeClusters.Pass();
                // What placing an entity at an absolute point does first: the place is converted, reserving a cluster there (D26).
                ContainerRegistry.ToFramePrecise(far, Id);
            }
            else
            {
                Crate(Chunk(farCoord, ground: true), new Vector3(0.37f, 0.5f, 0.61f));
                ScopeClusters.Pass();
            }
            Assume.That(ScopeClusters.ClustersOf(Id).Count, Is.GreaterThanOrEqualTo(2), "a cluster 11 million metres from home");
            int wrong = 0, total = 0;
            double worst = 0;
            Vector3Int worstCoord = default;
            foreach (var around in new[] { Vector3Int.zero, farCoord })
                for (int x = -6; x <= 6; x++)
                for (int y = -6; y <= 6; y++)
                for (int z = -6; z <= 6; z++)
                {
                    var coord = around + new Vector3Int(x, y, z);
                    var row = RuntimeGridAllocator.RowPlacement(_space, coord);
                    double error = Distance(row.Center, ChunkAbs(coord));
                    total++;
                    if (error > Millimetre) wrong++;
                    if (error > worst) { worst = error; worstCoord = coord - around; }
                }
            Debug.Log($"[scope-clusters] chunk rows: {wrong} of {total} off their true centre, worst {worst:0.000} m (at {worstCoord} from its cluster's chunk)");
            Assert.AreEqual(0, wrong, $"every row at its chunk's true centre (worst {worst:0.000} m at {worstCoord})");
        }

        // ------------------------------------------------------------------------------------ costs

        [Test]
        public void ThePassAndTickCostWithThousandsOfRootChunks()
        {
            // About 1,300 chunks leased around one boosting ship (11 x 11 x 11), and 1,700 more in 34 far groups of 50.
            for (int x = -5; x <= 5; x++) for (int y = -5; y <= 5; y++) for (int z = -5; z <= 5; z++) Chunk(new Vector3Int(1000 + x, y, z));
            for (int g = 0; g < 34; g++)
                for (int i = 0; i < 50; i++) Chunk(new Vector3Int(g * 100, 50 + i / 10, i % 10));
            int roots = _chunks.Count;
            var watch = Stopwatch.StartNew();
            ScopeClusters.Pass();
            double first = watch.Elapsed.TotalMilliseconds;
            int clusters = ScopeClusters.ClustersOf(Id).Count;
            var unchanged = new List<double>();
            for (int i = 0; i < 20; i++) { watch.Restart(); ScopeClusters.Pass(); unchanged.Add(watch.Elapsed.TotalMilliseconds); }
            var changed = new List<double>();
            for (int i = 0; i < 20; i++)
            {
                // One per cent of the chunks change: the ship moves a chunk on, 30 leased ahead, 30 released behind.
                for (int k = 0; k < 30; k++) Chunk(new Vector3Int(1006 + i, k / 6 - 2, k % 6 - 3));
                for (int k = 0; k < 30; k++) Release(new Vector3Int(995 + i, k / 6 - 2, k % 6 - 3));
                watch.Restart();
                ScopeClusters.Pass();
                changed.Add(watch.Elapsed.TotalMilliseconds);
            }
            unchanged.Sort();
            changed.Sort();
            // The per-tick part: the keep over 200 entities, none out of its claim.
            var crates = new List<NetworkIdentity>();
            int n = 0;
            foreach (var c in _chunks.Values) { if (n++ % 15 == 0) crates.Add(Crate(c, Vector3.zero)); if (crates.Count >= 200) break; }
            ScopeClusters.Pass();
            var keep = new List<double>();
            for (int i = 0; i < 20; i++) { watch.Restart(); ScopeClusters.KeepInClaims(crates); keep.Add(watch.Elapsed.TotalMilliseconds); }
            keep.Sort();
            long before = GC.GetAllocatedBytesForCurrentThread();
            ScopeClusters.Pass();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            // What any re-pose pays on top of moving its own members: the runtime broad phase rebuilt whole, here over every
            // root chunk, in buckets of four cells as a chunked world sets them (the case for making it incremental).
            var rehash = new List<double>();
            for (int i = 0; i < 20; i++) { watch.Restart(); ContainerRegistry.RehashRuntimeInternal(); rehash.Add(watch.Elapsed.TotalMilliseconds); }
            rehash.Sort();
            Debug.Log($"[scope-clusters] {roots} root chunks in {clusters} clusters: first pass {first:0.00} ms, unchanged pass median {unchanged[10]:0.000} ms, " +
                      $"1 % changed median {changed[10]:0.00} ms (p95 {changed[18]:0.00}), keep over 200 entities median {keep[10]:0.000} ms, unchanged pass allocates {allocated} B, " +
                      $"a re-pose's full rehash of {ContainerRegistry.Runtime.Count} runtime containers median {rehash[10]:0.000} ms (p95 {rehash[18]:0.000})");
            Assert.That(clusters, Is.EqualTo(35), "the ship's cloud and 34 groups");
            Assert.That(unchanged[10], Is.LessThan(2.0), "an unchanged pass only checks its digest");
        }

        [Test]
        public void TheCostOfMergingAFiftyChunkGroupUnderEachBroadphase() => MergeCost("the project's broadphase");

        /// <summary>The same with Automatic Box Pruning: switches the project's broadphase for its run, so it is explicit.</summary>
        [Test, Explicit("switches ProjectSettings/DynamicsManager.asset's broadphase for its run")]
        public void TheCostOfMergingAFiftyChunkGroupWithBoxPruning()
        {
            var assets = UnityEditor.AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/DynamicsManager.asset");
            var so = new UnityEditor.SerializedObject(assets[0]);
            var type = so.FindProperty("m_BroadphaseType");
            int was = type.intValue;
            type.intValue = 2;
            so.ApplyModifiedPropertiesWithoutUndo();
            try { MergeCost("Automatic Box Pruning"); }
            finally
            {
                type.intValue = was;
                so.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        private void MergeCost(string broadphase)
        {
            PhysicsFrames.ClusterPassTicks = 1;
            // A scene made after the broadphase was chosen: a scene takes the setting when it is made.
            EditorSceneManager.ClosePreviewScene(_scene);
            _scene = EditorSceneManager.NewPreviewScene();
            // A cluster of 6,000 colliders (60 chunks of 100) and a group of 50 chunks (5,000) 8 km off, joined by a chunk between.
            for (int i = 0; i < 60; i++) Colliders(Chunk(new Vector3Int(i % 10, 0, i / 10)), 100);
            for (int i = 0; i < 50; i++) Colliders(Chunk(new Vector3Int(14 + i % 10, 0, i / 10)), 100);
            ScopeClusters.Pass();
            Assert.AreEqual(2, ScopeClusters.ClustersOf(Id).Count);
            var ps = _scene.GetPhysicsScene();
            for (int i = 0; i < 5; i++) ps.Simulate(Dt);
            var watch = new Stopwatch();
            var steady = new List<double>();
            for (int i = 0; i < 10; i++) { watch.Restart(); ps.Simulate(Dt); steady.Add(watch.Elapsed.TotalMilliseconds); }
            steady.Sort();
            for (int x = 10; x < 14; x++) Chunk(new Vector3Int(x, 0, 0));
            long reposes = ScopeClusters.Reposes;
            watch.Restart();
            ScopeClusters.Pass();
            double pass = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            ps.Simulate(Dt);
            double first = watch.Elapsed.TotalMilliseconds;
            Debug.Log($"[scope-clusters] merge of a 50-chunk group (5,000 colliders) into a 6,000-collider cluster, {broadphase}: the pass {pass:0.00} ms, " +
                      $"{ScopeClusters.Reposes - reposes} chunks re-posed, the first step after {first:0.00} ms (steady {steady[5]:0.000} ms)");
            Assert.AreEqual(0, ScopeClusters.ClustersOf(Id).Count, "one group again: one origin");
        }

        private static void Colliders(Container chunk, int count)
        {
            for (int i = 0; i < count; i++)
            {
                var go = new GameObject("rock");
                go.transform.SetParent(chunk.transform, false);
                go.transform.localPosition = new Vector3((i % 10) * 150f - 700f, 0f, (i / 10) * 150f - 700f);
                go.AddComponent<BoxCollider>().size = new Vector3(4f, 4f, 4f);
            }
        }
    }
}
