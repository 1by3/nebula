using System;
using System.Collections.Generic;
using System.Diagnostics;
using Nebula.World;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    /// <summary>
    /// Conformance scenario 95 (<c>docs/frame-clusters.md</c> 8o, D37 to D41, NEB-525): nothing a worker simulates in a
    /// clustered frame sits far from Unity's origin in its cluster's simulation space. A ship drops in 50 km from a town
    /// resting on a planet, flies to it leasing ground chunks under it (so it is never alone in its cluster), rests beside
    /// it, and leaves. Every tick: each simulated body's distance from Unity's origin in its cluster's simulation space;
    /// each resting crate's step in the frame and whether it woke; the clusters' origin moves.
    /// <para>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker): a planet-sized framed carrier, its ground in leased runtime
    /// chunks, physics in preview scenes. Both scene modes. The reach is Holoverse's, 3,072 m.
    /// </para>
    /// </summary>
    [Category("Conformance")]
    [TestFixture(ClusterScenes.Separate)]
    [TestFixture(ClusterScenes.Shared)]
    public sealed class ConformanceClusterOriginTests
    {
        private readonly ClusterScenes _mode;

        public ConformanceClusterOriginTests(ClusterScenes mode) { _mode = mode; }

        private const float PlanetSize = 500_000f;
        private const float ChunkWidth = 512f;
        private const float Top = 204_800f;
        private const float Reach = 3072f;
        private const double Millimetre = 1e-3;

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private Container _scope;
        private PhysicsMaterial _material;
        private ushort _planetPrefab, _cratePrefab, _shipPrefab;
        private NetworkIdentity _planet;
        private uint _tick = 1;
        private int _passTicks;
        private ulong _nextChunk = 9500;
        private readonly Dictionary<int, Container> _trail = new Dictionary<int, Container>();
        private ConformanceMesh.Worker W1 => _mesh[0];
        private PhysicsFrame Frame => _planet.Carried.Frame;

        /// <summary>Moves its entity by <see cref="Velocity"/> in simulation space every tick, as a kinematic ship would.</summary>
        private sealed class Cruise : NetworkBehaviour
        {
            public Vector3 Velocity;
            public override void NetworkTick(uint tick, float deltaTime) => transform.position += Velocity * deltaTime;
        }

        [SetUp]
        public void SetUp()
        {
            _passTicks = PhysicsFrames.ClusterPassTicks;
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.DefaultClusterScenes = _mode;
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            _material = new PhysicsMaterial("crate") { staticFriction = 0.6f, dynamicFriction = 0.6f, bounciness = 0f };
            _definition = ScriptableObject.CreateInstance<WorldDefinition>();
            _definition.CellSize = Vector3.one * 1000f;
            NebulaWorld.LoadRuntime(_definition);
            _mesh = new ConformanceMesh(1);
            _scope = ContainerRegistry.RegisterRuntime(961, ContainerPlacement.Root(new Double3(0.0, 0.0, 0.0), new Vector3(200f, 200f, 200f)));
            ContainerRegistry.ApplyLease(_scope.ContainerId, W1.Id, W1.Index, 1);
            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "cluster-origin-planet";
            box.Size = Vector3.one * PlanetSize;
            box.Center = Vector3.zero;
            box.OwnPhysicsFrame = true;
            box.FrameInterest = FrameInterestMode.OwnRegions;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);
            _cratePrefab = _mesh.RegisterPrefab(ConformanceFrameBodiesTests.CratePrefab("crate", 1f, 60f, _material));
            var ship = ConformanceFrameBodiesTests.CratePrefab("ship", 8f, 20000f, _material);
            ship.GetComponent<Rigidbody>().isKinematic = true;
            ship.AddComponent<Cruise>();
            _shipPrefab = _mesh.RegisterPrefab(ship);
            _planet = W1.SpawnServerDriven(_planetPrefab, _scope, _scope.transform.position, Quaternion.identity);
            Assert.IsNotNull(_planet.Carried?.Frame, "the planet has its frame");
            Frame.ClusterReach = Reach;
            _trail.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            PhysicsFrames.ClusterPassTicks = _passTicks;
            _mesh.Dispose();
            PhysicsFrames.DrainPool();
            PhysicsFrames.SceneFactory = null;
            PhysicsFrames.DefaultClusterScenes = ClusterScenes.Separate;
            PhysicsFrames.SceneDisposer = null;
            foreach (var c in new List<Container>(ContainerRegistry.Runtime)) if (c != null) Object.DestroyImmediate(c.gameObject);
            ContainerRegistry.PruneRuntime(new HashSet<ulong>());
            ContainerRegistry.Rebuild();
            NebulaWorld.Unload();
            Object.DestroyImmediate(_definition);
            if (_material != null) Object.DestroyImmediate(_material);
        }

        // ------------------------------------------------------------------------------------ helpers

        private Container Chunk(Vector3 center, int colliders)
        {
            var chunk = ContainerRegistry.RegisterRuntime(_nextChunk++,
                ContainerPlacement.Child(_planet.Carried.ContainerId, center, new Vector3(ChunkWidth, ChunkWidth, ChunkWidth), ContainerAuthority.Leased));
            Assert.IsNotNull(chunk);
            ContainerRegistry.ApplyLease(chunk.ContainerId, W1.Id, W1.Index, 1);
            for (int i = 0; i < colliders; i++)
            {
                var slab = new GameObject("ground");
                slab.transform.SetParent(chunk.transform, false);
                slab.transform.localPosition = new Vector3(i * 60f - 60f, -0.5f, 0f);
                slab.AddComponent<BoxCollider>().size = new Vector3(i == 0 ? 200f : 50f, 1f, i == 0 ? 200f : 50f);
            }
            return chunk;
        }

        /// <summary>
        /// The ground chunks a ship leases on its way, as an allocator would: the one under it and the next ahead, each
        /// with a few colliders, released two reaches behind it. They make the ship's cluster heavier than the town's.
        /// </summary>
        private void KeepTrail(double x)
        {
            int at = (int)Math.Round(x / Reach);
            for (int k = at - 1; k <= at + 1; k++)
            {
                if (Math.Abs(k) <= 1 || _trail.ContainsKey(k)) continue; // the town's own ground stands at k = 0
                _trail[k] = Chunk(new Vector3(k * Reach, Top, 0f), 6);
            }
            foreach (var k in new List<int>(_trail.Keys))
            {
                if (Math.Abs(k - x / Reach) <= 2.0) continue;
                var chunk = _trail[k];
                _trail.Remove(k);
                ContainerRegistry.UnregisterRuntime(chunk.RuntimeId);
                if (chunk != null) Object.DestroyImmediate(chunk.gameObject);
            }
        }

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        /// <summary>
        /// Where a body really is in the frame: its body's pose in its cluster's simulation space (a float there) plus the
        /// cluster's origin, in double. Unlike <see cref="NetworkIdentity.FramePosition"/>, composed from local poses, it
        /// shows the float rounding a re-placement far from Unity's origin gives a body.
        /// </summary>
        private Double3 Physical(NetworkIdentity e) => Frame.ClusterOf(e).MemberOrigin + Double3.From(e.GetComponent<Rigidbody>().position);

        /// <summary>What one phase of the flight measured.</summary>
        private sealed class Phase
        {
            public string Name;
            public double TownFarthest, ShipFarthest, CrateStep, WorstOver = double.MinValue;
            public string WorstOverAt;
            public int Woken, Ticks;
            public long OriginShifts, Moves;
            public override string ToString() =>
                $"{Name}: {Ticks} ticks, town bodies at most {TownFarthest:0} m from Unity's origin, ship {ShipFarthest:0} m, worst against the bound {WorstOver:0} m ({WorstOverAt}), worst resting-crate step {CrateStep * 1000:0.0000} mm, woken {Woken}, origin shifts {OriginShifts}, member moves {Moves}";
        }

        private sealed class Flight
        {
            public NetworkIdentity Ship;
            public List<NetworkIdentity> Crates = new List<NetworkIdentity>();
            public Double3[] Last;
            public bool[] Slept;
        }

        private Phase Fly(Flight f, string name, Vector3 velocity, double untilX, int restTicks = 0)
        {
            var p = new Phase { Name = name };
            var cruise = f.Ship.GetComponent<Cruise>();
            long shifts = PhysicsFrames.ClusterOriginShifts, moves = PhysicsFrames.ClusterMemberMoves;
            int guard = 0;
            while (true)
            {
                double x = f.Ship.FramePosition.X;
                bool moving = velocity != Vector3.zero && (velocity.x < 0f ? x > untilX : x < untilX);
                if (!moving && p.Ticks >= restTicks) break;
                cruise.Velocity = moving ? velocity : Vector3.zero;
                if (moving) KeepTrail(x);
                W1.Tick(_tick++);
                p.Ticks++;
                Assert.Less(++guard, 200_000, "the flight ends");
                p.ShipFarthest = Math.Max(p.ShipFarthest, f.Ship.transform.position.magnitude);
                Check(f, f.Ship, p);
                foreach (var crate in f.Crates) Check(f, crate, p);
                for (int i = 0; i < f.Crates.Count; i++)
                {
                    var crate = f.Crates[i];
                    p.TownFarthest = Math.Max(p.TownFarthest, crate.transform.position.magnitude);
                    var now = Physical(crate);
                    p.CrateStep = Math.Max(p.CrateStep, Distance(now, f.Last[i]));
                    f.Last[i] = now;
                    bool asleep = crate.GetComponent<Rigidbody>().IsSleeping();
                    if (f.Slept[i] && !asleep) p.Woken++;
                    f.Slept[i] = asleep;
                }
            }
            p.OriginShifts = PhysicsFrames.ClusterOriginShifts - shifts;
            p.Moves = PhysicsFrames.ClusterMemberMoves - moves;
            cruise.Velocity = Vector3.zero;
            Debug.Log($"[cluster-origin] {_mode}: {p}; clusters {Frame.Clusters.Count}, FarthestSimulated {Frame.FarthestSimulated:0} m");
            return p;
        }

        /// <summary>
        /// D37's bound for one body: <see cref="PhysicsFrames.OriginShiftThreshold"/> plus half the extent of what its
        /// cluster simulates (D5: a cluster is never cut), plus, in a frame of several clusters, the distance of the place
        /// its claim may take: the cluster that held the frame's origin keeps where it is, any other sits at most
        /// <see cref="PhysicsFrames.ClaimSlack"/> beyond the free place nearest Unity's origin, two claim cells out in a
        /// frame of two. Records how far under (negative) or over the bound the body is.
        /// </summary>
        private void Check(Flight f, NetworkIdentity body, Phase p)
        {
            var cluster = Frame.ClusterOf(body);
            var lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var hi = -lo;
            foreach (var e in f.Crates) Grow(e);
            Grow(f.Ship);
            void Grow(NetworkIdentity e)
            {
                if (Frame.ClusterOf(e) != cluster) return;
                lo = Vector3.Min(lo, e.transform.position);
                hi = Vector3.Max(hi, e.transform.position);
            }
            double bound = PhysicsFrames.OriginShiftThreshold + (hi - lo).magnitude * 0.5;
            if (Frame.ClaimUnit > 0.0 && cluster != Frame.Clusters[0]) bound += (2.0 + PhysicsFrames.ClaimSlack(Frame)) * Frame.ClaimUnit;
            double over = body.transform.position.magnitude - bound;
            if (over > p.WorstOver) { p.WorstOver = over; p.WorstOverAt = $"{body.name} at tick {p.Ticks}, bound {bound:0} m"; }
        }

        // ------------------------------------------------------------------------------------ the scenario

        [Test]
        public void ATownStaysNearItsOriginWhileAShipTravelsMergesRestsAndSplits()
        {
            // The town: its ground, three crates at rest, alone in the frame (one cluster, its origin on it).
            var home = Chunk(new Vector3(0f, Top, 0f), 1);
            var f = new Flight();
            for (int i = 0; i < 3; i++) f.Crates.Add(ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, home, new Vector3(i * 3f - 3f, 0.5f, 0.2f)));
            for (int i = 0; i < NetworkTime.SecondsToTicks(3.0); i++) W1.Tick(_tick++);
            f.Last = new Double3[f.Crates.Count];
            f.Slept = new bool[f.Crates.Count];
            for (int i = 0; i < f.Crates.Count; i++)
            {
                f.Last[i] = Physical(f.Crates[i]);
                f.Slept[i] = f.Crates[i].GetComponent<Rigidbody>().IsSleeping();
                Assume.That(f.Slept[i], Is.True, "the town's crates rest and sleep");
            }
            // A ship drops out 50 km east, 150 m up, and the chunk under it is leased.
            KeepTrail(50_000.0);
            f.Ship = ConformanceFrameBodiesTests.SpawnIn(W1, _shipPrefab, _planet.Carried, new Vector3(50_000f, Top + 150f, 0f));
            var arrive = Fly(f, "arrival", Vector3.zero, 0.0, NetworkTime.SecondsToTicks(1.0));
            Assume.That(Frame.Clusters.Count, Is.EqualTo(2), "two clusters, claims on");
            var travel = Fly(f, "travel 50 km at 1,000 m/s", new Vector3(-1000f, 0f, 0f), 400.0);
            var merge = Fly(f, "merge and rest", Vector3.zero, 0.0, NetworkTime.SecondsToTicks(3.0));
            Assert.AreEqual(1, Frame.Clusters.Count, "the ship and the town merged");
            var leave = Fly(f, "leave 25 km", new Vector3(1000f, 0f, 0f), 25_000.0);
            var split = Fly(f, "split and rest", Vector3.zero, 0.0, NetworkTime.SecondsToTicks(3.0));
            Assert.AreEqual(2, Frame.Clusters.Count, "the ship split off");

            foreach (var p in new[] { arrive, travel, merge, leave, split })
            {
                Assert.That(p.WorstOver, Is.LessThanOrEqualTo(0.0), $"{p.Name}: every simulated body within D37's bound every tick ({p.WorstOverAt})");
                Assert.That(p.CrateStep, Is.LessThan(0.1 * Millimetre), $"{p.Name}: no resting crate stepped 0.1 mm");
                Assert.AreEqual(0, p.Woken, $"{p.Name}: no resting crate woke");
            }
            Assert.That(split.TownFarthest, Is.LessThan(PhysicsFrames.OriginShiftThreshold), "the town, alone again, within OriginShiftThreshold of Unity's origin");
            Assert.That(merge.TownFarthest, Is.LessThan(PhysicsFrames.OriginShiftThreshold), "and with the ship resting beside it");
            Assert.That(Frame.FarthestSimulated, Is.EqualTo(Math.Max(split.ShipFarthest, split.TownFarthest)).Within(Reach), "the runtime counter reads the same");
        }

        // ------------------------------------------------------------------------------------ cost (explicit)

        /// <summary>
        /// What following costs: a ship with its trail of chunks flying 20 km through the frame at 300 and 600 m/s (how
        /// many ticks carry an origin shift or a member move, and those ticks' time against the others'), and one
        /// cluster origin shift with 200 resting bodies in the cluster.
        /// </summary>
        [Test, Explicit("a measure, not a check")]
        public void TheCostOfFollowingAtThreeAndSixHundredMetresASecond()
        {
            var home = Chunk(new Vector3(0f, Top, 0f), 1);
            ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, home, new Vector3(0f, 0.5f, 0f));
            for (int i = 0; i < 60; i++) W1.Tick(_tick++);
            foreach (float speed in new[] { 300f, 600f })
            {
                double start = 30_000.0 + (speed > 400f ? 30_000.0 : 0.0);
                KeepTrail(start);
                var ship = ConformanceFrameBodiesTests.SpawnIn(W1, _shipPrefab, _planet.Carried, new Vector3((float)start, Top + 150f, 0f));
                for (int i = 0; i < 30; i++) W1.Tick(_tick++);
                var cruise = ship.GetComponent<Cruise>();
                cruise.Velocity = new Vector3(speed, 0f, 0f);
                var watch = new Stopwatch();
                int ticks = 0, withShift = 0;
                double shiftMs = 0, plainMs = 0;
                while (ship.FramePosition.X < start + 20_000.0)
                {
                    KeepTrail(ship.FramePosition.X);
                    long before = PhysicsFrames.ClusterOriginShifts + PhysicsFrames.ClusterMemberMoves;
                    watch.Restart();
                    W1.Tick(_tick++);
                    double ms = watch.Elapsed.TotalMilliseconds;
                    ticks++;
                    if (PhysicsFrames.ClusterOriginShifts + PhysicsFrames.ClusterMemberMoves != before) { withShift++; shiftMs += ms; }
                    else plainMs += ms;
                }
                cruise.Velocity = Vector3.zero;
                Debug.Log($"[cluster-origin] cost {speed:0} m/s over 20 km: {ticks} ticks, {withShift} with an origin shift or member move ({withShift * 100.0 / ticks:0.00} %), " +
                          $"{(withShift > 0 ? shiftMs / withShift : 0):0.000} ms a tick with one against {plainMs / Math.Max(1, ticks - withShift):0.000} ms without; ship {ship.transform.position.magnitude:0} m from Unity's origin at the end, FarthestSimulated {Frame.FarthestSimulated:0} m");
                W1.Act(() => W1.Instance.Despawn(ship));
                foreach (var k in new List<int>(_trail.Keys)) { var c = _trail[k]; ContainerRegistry.UnregisterRuntime(c.RuntimeId); if (c != null) Object.DestroyImmediate(c.gameObject); }
                _trail.Clear();
                for (int i = 0; i < 30; i++) W1.Tick(_tick++);
            }
            // One origin shift of a cluster holding 200 resting bodies.
            var yard = Chunk(new Vector3(-60_000f, Top, 0f), 1);
            var crates = new List<NetworkIdentity>();
            for (int i = 0; i < 200; i++) crates.Add(ConformanceFrameBodiesTests.SpawnIn(W1, _cratePrefab, yard, new Vector3((i % 20) * 4f - 40f, 0.5f, (i / 20) * 4f - 20f)));
            for (int i = 0; i < 180; i++) W1.Tick(_tick++);
            var cluster = Frame.ClusterOf(crates[0]);
            var origin = cluster.Origin;
            var w = new Stopwatch();
            double total = 0;
            for (int i = 0; i < 20; i++)
            {
                w.Restart();
                PhysicsFrames.ShiftOrigin(cluster, origin + new Double3((i & 1) == 0 ? 1024.0 : 0.0, 0.0, 0.0));
                total += w.Elapsed.TotalMilliseconds;
            }
            int asleep = 0;
            foreach (var c in crates) if (c.GetComponent<Rigidbody>().IsSleeping()) asleep++;
            Debug.Log($"[cluster-origin] cost one cluster origin shift with 200 bodies: {total / 20:0.000} ms ({asleep} of 200 still asleep), {Frame.Clusters.Count} clusters");
        }
    }
}
