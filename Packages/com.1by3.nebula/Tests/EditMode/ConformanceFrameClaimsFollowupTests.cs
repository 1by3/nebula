using System;
using System.Collections.Generic;
using Nebula.World;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nebula.Tests
{
    /// <summary>
    /// Conformance scenario 85 (<c>docs/conformance-suite.md</c> §4, <c>docs/frame-clusters.md</c> 8e, NEB-512): what a
    /// game's adoption of claims found. Nebula's own look-ups (the gateway's window) never warn; a member written far
    /// inside its callback moves to the cluster that owns its new place before the physics step; many far points
    /// converted in one tick make light reservations, capped, that do not push populated clusters out; and
    /// <see cref="PhysicsFrame.TryLocalToSimulation"/> asks without reserving.
    /// <para>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker): a planet-sized framed carrier, its ground in leased runtime
    /// chunks, physics in preview scenes (<see cref="PhysicsFrames.SceneFactory"/>).
    /// </para>
    /// </summary>
    [Category("Conformance")]
    [TestFixture(ClusterScenes.Separate)]
    [TestFixture(ClusterScenes.Shared)]
    public sealed class ConformanceFrameClaimsFollowupTests
    {
        /// <summary>Where the frame's clusters simulate: the fixture runs in both (NEB-513, D20).</summary>
        private readonly ClusterScenes _mode;

        public ConformanceFrameClaimsFollowupTests(ClusterScenes mode) { _mode = mode; }

        private bool Shared => _mode == ClusterScenes.Shared;

        private const float PlanetSize = 500_000f;
        private const float ChunkWidth = 512f;
        private const float Top = 204_800f;

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private Container _scope;
        private PhysicsMaterial _material;
        private ushort _planetPrefab, _cratePrefab, _moverPrefab;
        private NetworkIdentity _planet;
        private uint _tick = 1;
        private int _passTicks;
        private ConformanceMesh.Worker W1 => _mesh[0];

        /// <summary>Writes a position to its entity's transform once, inside its NetworkTick, as a game teleporting it would.</summary>
        private sealed class Writer : NetworkBehaviour
        {
            public Func<Vector3> Write;
            public Double3 Written;
            public bool Done;

            public override void NetworkTick(uint tick, float deltaTime)
            {
                if (Write == null) return;
                transform.position = Write();
                Write = null;
                // What the write means in frame-local terms: read exactly while the entity still hangs where it was.
                Written = Container.InnerSpace.Frame.LocalOf(transform);
                Done = true;
            }
        }

        [SetUp]
        public void SetUp() => Build();

        private void Build()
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
            _scope = ContainerRegistry.RegisterRuntime(950, ContainerPlacement.Root(new Double3(0.0, 0.0, 0.0), new Vector3(200f, 200f, 200f)));
            ContainerRegistry.ApplyLease(_scope.ContainerId, W1.Id, W1.Index, 1);

            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "claims2-planet";
            box.Size = Vector3.one * PlanetSize;
            box.Center = Vector3.zero;
            box.OwnPhysicsFrame = true;
            box.FrameInterest = FrameInterestMode.OwnRegions;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);
            _cratePrefab = _mesh.RegisterPrefab(ConformanceFrameBodiesTests.CratePrefab("crate", 1f, 60f, _material));
            var mover = ConformanceFrameBodiesTests.CratePrefab("mover", 1f, 60f, _material);
            mover.AddComponent<Writer>();
            _moverPrefab = _mesh.RegisterPrefab(mover);

            _planet = W1.SpawnServerDriven(_planetPrefab, _scope, _scope.transform.position, Quaternion.identity);
            Assert.IsNotNull(_planet.Carried?.Frame, "the planet has its frame");
        }

        [TearDown]
        public void TearDown() => Teardown();

        private void Teardown()
        {
            PhysicsFrames.ClaimsEnabled = true;
            PhysicsFrames.LightReservations = true;
            PhysicsFrames.WarnWalkInterval = 0.5f;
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

        private PhysicsFrame Frame => _planet.Carried.Frame;
        private float Reach => Frame.ClusterReach;

        private Container AddChunk(ulong runtimeId, Vector3 center)
        {
            var chunk = ContainerRegistry.RegisterRuntime(runtimeId,
                ContainerPlacement.Child(_planet.Carried.ContainerId, center, new Vector3(ChunkWidth, ChunkWidth, ChunkWidth), ContainerAuthority.Leased));
            Assert.IsNotNull(chunk);
            ContainerRegistry.ApplyLease(chunk.ContainerId, W1.Id, W1.Index, 1);
            return chunk;
        }

        /// <summary>A leased chunk at <paramref name="center"/>, with a 200 m slab of ground on its centre plane, tilted by 3 degrees.</summary>
        private Container AddGroundChunk(ulong runtimeId, Vector3 center)
        {
            var chunk = AddChunk(runtimeId, center);
            var ground = new GameObject("ground");
            ground.transform.SetParent(chunk.transform, false);
            ground.transform.localPosition = new Vector3(0f, -0.5f, 0f);
            ground.transform.localRotation = Quaternion.Euler(0f, 0f, 3f);
            ground.AddComponent<BoxCollider>().size = new Vector3(200f, 1f, 200f);
            return chunk;
        }

        private NetworkIdentity CrateOnGround(Container chunk, float x, float z, ushort prefab = 0) =>
            ConformanceFrameBodiesTests.SpawnIn(W1, prefab == 0 ? _cratePrefab : prefab, chunk, new Vector3(x, 0.56f + x * Mathf.Tan(3f * Mathf.Deg2Rad), z), Quaternion.Euler(0f, 0f, 3f));

        private void Tick(int ticks)
        {
            for (int i = 0; i < ticks; i++) W1.Tick(_tick++);
        }

        private static double Distance(Double3 a, Double3 b)
        {
            double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        /// <summary>
        /// The invariants after a pass: claims are disjoint and hold every member of their cluster; members (and the
        /// entities under them) of different clusters are at least the reach apart in simulation space. The closest pair.
        /// </summary>
        private double CheckClaims(string when)
        {
            var frame = Frame;
            var clusters = frame.Clusters;
            if (clusters.Count < 2) return double.MaxValue;
            double unit = frame.ClaimUnit;
            Assert.That(unit, Is.GreaterThan(0.0), $"{when}: a frame of {clusters.Count} clusters has claims");
            int cells = 0;
            var points = new List<(FrameCluster, Vector3, string)>();
            foreach (var c in clusters)
            {
                if (c.Members.Count == 0) continue;
                Assert.IsTrue(c.HasClaim, $"{when}: cluster {frame.IndexOfCluster(c)} with members holds a claim");
                cells += c.ClaimSize.x * c.ClaimSize.y * c.ClaimSize.z;
                for (int x = c.ClaimLo.x; x < c.ClaimLo.x + c.ClaimSize.x; x++)
                    for (int y = c.ClaimLo.y; y < c.ClaimLo.y + c.ClaimSize.y; y++)
                        for (int z = c.ClaimLo.z; z < c.ClaimLo.z + c.ClaimSize.z; z++)
                            Assert.AreSame(c, frame.ClaimCells[new Vector3Int(x, y, z)], $"{when}: the lattice cell is the claim's");
                foreach (var m in new List<Transform>(c.Members))
                {
                    var p = m.position;
                    var lo = (Vector3)c.ClaimLo * (float)unit;
                    var hi = (Vector3)(c.ClaimLo + c.ClaimSize) * (float)unit;
                    Assert.IsTrue(p.x >= lo.x && p.y >= lo.y && p.z >= lo.z && p.x <= hi.x && p.y <= hi.y && p.z <= hi.z,
                        $"{when}: {m.name} at {p} is inside its cluster's claim {lo}..{hi}");
                    points.Add((c, p, m.name));
                    foreach (var id in m.GetComponentsInChildren<NetworkIdentity>()) points.Add((c, id.transform.position, id.name));
                }
            }
            Assert.AreEqual(cells, frame.ClaimCells.Count, $"{when}: no lattice cell is held twice or by a cluster without members");
            double closest = double.MaxValue;
            for (int i = 0; i < points.Count; i++)
                for (int j = i + 1; j < points.Count; j++)
                {
                    if (points[i].Item1 == points[j].Item1) continue;
                    double d = (points[i].Item2 - points[j].Item2).magnitude;
                    closest = Math.Min(closest, d);
                    Assert.That(d, Is.GreaterThanOrEqualTo(Reach), $"{when}: {points[i].Item3} and {points[j].Item3} of different clusters are {d:0} m apart in simulation space");
                }
            return closest;
        }

        /// <summary>The frame-local direction from <paramref name="from"/>'s claim to <paramref name="to"/>'s along their farthest-apart axis: growing that way, one meets the other.</summary>
        private static Vector3 Toward(FrameCluster from, FrameCluster to)
        {
            var d = (Vector3)(2 * to.ClaimLo + to.ClaimSize - 2 * from.ClaimLo - from.ClaimSize);
            if (Math.Abs(d.x) >= Math.Abs(d.y) && Math.Abs(d.x) >= Math.Abs(d.z)) return new Vector3(Math.Sign(d.x), 0f, 0f);
            if (Math.Abs(d.y) >= Math.Abs(d.z)) return new Vector3(0f, Math.Sign(d.y), 0f);
            return new Vector3(0f, 0f, Math.Sign(d.z));
        }

        /// <summary>The farthest corner of a claim from Unity's origin, in metres.</summary>
        private double FarCorner(FrameCluster c)
        {
            var lo = c.ClaimLo;
            var hi = c.ClaimLo + c.ClaimSize;
            double fx = Math.Max(Math.Abs(lo.x), Math.Abs(hi.x)), fy = Math.Max(Math.Abs(lo.y), Math.Abs(hi.y)), fz = Math.Max(Math.Abs(lo.z), Math.Abs(hi.z));
            return Math.Sqrt(fx * fx + fy * fy + fz * fz) * Frame.ClaimUnit;
        }

        // ------------------------------------------------------------------------------------ 1: Nebula's own look-ups are quiet

        private const string NoRegionText = "is in no cluster's region";

        [Test]
        public void TheGatewaysWindowLookUpNeverWarnsEvenFarFromEveryCluster()
        {
            var home = AddGroundChunk(8500, new Vector3(0f, Top, 0f));
            var away = AddGroundChunk(8501, new Vector3(100_000f, Top, 0f));
            CrateOnGround(home, 0f, 0f);
            CrateOnGround(away, 0f, 0f);
            Tick(NetworkTime.SecondsToTicks(1.0));
            Assume.That(Frame.Clusters.Count, Is.GreaterThanOrEqualTo(2), "two clusters: a position outside every claim is ambiguous");
            PhysicsFrames.WarnWalkInterval = 0f;
            PhysicsFrames.ResetWarnings();
            var warnings = new List<string>();
            void Listen(string message, string stack, LogType type)
            {
                if (type == LogType.Warning && message.Contains(NoRegionText)) warnings.Add(message);
            }
            Application.logMessageReceived += Listen;
            try
            {
                var found = new List<Container>();
                // A client's window 13,000 km and 74,000 km out (the game's report), and one over the planet but in no claim.
                foreach (var centre in new[] { new Vector3(13_000_000f, 0f, 0f), new Vector3(0f, -74_000_000f, 0f), new Vector3(0f, Top + 40_000f, 0f) })
                {
                    found.Clear();
                    ContainerRegistry.Overlapping(new Bounds(centre, Vector3.one * 4_000f), found, _scope.InstanceId);
                }
                Tick(PhysicsFrames.ClusterPassTicks);
                Assert.AreEqual(0, warnings.Count, "Nebula's own look-ups do not warn: " + string.Join(" | ", warnings));

                // The listener hears the warning: a game's own read of the same place still gets it.
                Frame.SimulationToLocal(new Vector3(0f, Top + 40_000f, 0f));
                Assert.AreEqual(1, warnings.Count, "a game's read outside every claim still warns");
                StringAssert.Contains(nameof(TheGatewaysWindowLookUpNeverWarnsEvenFarFromEveryCluster), warnings[0], "at the game's call site");
            }
            finally
            {
                Application.logMessageReceived -= Listen;
            }
        }

        // ------------------------------------------------------------------------------------ 2: a member written out of its claim

        private (NetworkIdentity mover, Container home, NetworkIdentity there) MoverAndAPlace(float distance)
        {
            var home = AddGroundChunk(8510, new Vector3(0f, Top, 0f));
            var away = AddGroundChunk(8511, new Vector3(distance, Top, 0f));
            var mover = CrateOnGround(home, 0f, 0f, _moverPrefab);
            mover.GetComponent<Rigidbody>().isKinematic = true;
            var there = CrateOnGround(away, 0f, 0f);
            Tick(NetworkTime.SecondsToTicks(1.0));
            Assume.That(Frame.ClusterOf(mover), Is.Not.SameAs(Frame.ClusterOf(there)), "two places, two clusters");
            return (mover, home, there);
        }

        [Test]
        public void AnEntityWrittenFiftyKilometresAwayInItsTickIsInTheClusterThereBeforeThePhysicsStep()
        {
            var (mover, _, there) = MoverAndAPlace(50_000f);
            var destination = Frame.ClusterOf(there);
            var target = there.FramePosition + new Double3(12.0, 3.0, 0.0);
            var writer = mover.GetComponent<Writer>();
            // Inside the callback the frame converts through the mover's own cluster: 50 km out in its simulation space.
            writer.Write = () => Frame.LocalToSimulation(target);
            long kept = PhysicsFrames.KeptInClaims;
            Tick(1);
            Assert.IsTrue(writer.Done);
            Assert.AreEqual(kept + 1, PhysicsFrames.KeptInClaims, "the claim check moved it, between the callbacks and the physics step");
            Assert.AreSame(destination, Frame.ClusterOf(mover), "in the cluster that owns the place");
            Assert.AreEqual(destination.Scene, mover.gameObject.scene, "in that cluster's scene");
            double kept_ = Distance(mover.FramePosition, writer.Written);
            TestContext.WriteLine($"written {Distance(writer.Written, target) * 1000:0.000} mm from the target (float, 50 km out); after the move {kept_ * 1000:0.000} mm from what was written; cluster {Frame.IndexOfCluster(destination)} of {Frame.Clusters.Count}");
            Assert.That(Distance(writer.Written, target), Is.LessThan(0.02), "the write itself is float precision 50 km out");
            Assert.That(kept_, Is.LessThan(1e-3), "and the move keeps the frame position it was written at");
            var p = mover.transform.position;
            Assert.AreSame(destination, Frame.ClaimCells[new Vector3Int((int)Math.Floor(p.x / Frame.ClaimUnit), (int)Math.Floor(p.y / Frame.ClaimUnit), (int)Math.Floor(p.z / Frame.ClaimUnit))], "inside its new cluster's claim");
            Tick(PhysicsFrames.ClusterPassTicks * 2);
            Assert.That(Distance(mover.FramePosition, writer.Written), Is.LessThan(1e-3), "and stays there through passes");
            CheckClaims("after the move");
        }

        [Test]
        public void AnEntityThatMovedTenMetresIsLeftAlone()
        {
            var (mover, _, _) = MoverAndAPlace(50_000f);
            var cluster = Frame.ClusterOf(mover);
            var writer = mover.GetComponent<Writer>();
            writer.Write = () => mover.transform.position + new Vector3(10f, 0f, 0f);
            long kept = PhysicsFrames.KeptInClaims;
            Tick(1);
            Assert.IsTrue(writer.Done);
            Assert.AreEqual(kept, PhysicsFrames.KeptInClaims, "nothing moved");
            Assert.AreSame(cluster, Frame.ClusterOf(mover));
            Assert.That(Distance(mover.FramePosition, writer.Written), Is.LessThan(1e-3));
        }

        [Test]
        public void AFastMoverOverItsClaimsEdgeDoesNotJump()
        {
            var (mover, _, _) = MoverAndAPlace(-60_000f);
            var frame = Frame;
            var cluster = frame.ClusterOf(mover);
            Assume.That(cluster.HasClaim);
            // 200 m inside the claim's +x face, then 300 m/s along +x for 40 s: 12 km out over bare frame, past every
            // claim the cluster held when it set off; its origin follows it and its claim grows pass by pass.
            double edge = (cluster.ClaimLo.x + cluster.ClaimSize.x) * frame.ClaimUnit;
            var start = mover.FramePosition + new Double3(edge - mover.transform.position.x - 200.0, 30.0, 0.0);
            W1.Act(() => mover.PlaceInFrame(_planet.Carried, start, Quaternion.identity));
            var body = mover.GetComponent<Rigidbody>();
            body.isKinematic = false;
            body.useGravity = false;
            body.linearDamping = 0f;
            body.angularDamping = 0f;
            body.position = mover.transform.position;
            body.linearVelocity = new Vector3(300f, 0f, 0f);
            long kept = PhysicsFrames.KeptInClaims;
            double dt = 1.0 / NetworkTime.SecondsToTicks(1.0);
            var last = mover.FramePosition;
            double worst = 0.0;
            int outside = 0, changes = 0;
            var now_ = frame.ClusterOf(mover);
            int ticks = NetworkTime.SecondsToTicks(40.0);
            for (int t = 0; t < ticks; t++)
            {
                Tick(1);
                var now = mover.FramePosition;
                worst = Math.Max(worst, Math.Abs(Distance(now, last) - 300.0 * dt));
                last = now;
                var c = frame.ClusterOf(mover);
                if (c != now_) { changes++; now_ = c; }
                var p = mover.transform.position;
                var cell = new Vector3Int((int)Math.Floor(p.x / frame.ClaimUnit), (int)Math.Floor(p.y / frame.ClaimUnit), (int)Math.Floor(p.z / frame.ClaimUnit));
                if (!frame.ClaimCells.TryGetValue(cell, out var holder) || holder != c) outside++;
                if (frame.SincePass == 0) CheckClaims($"pass at tick {_tick - 1}");
            }
            double past = last.X - (start.X + 200.0);
            TestContext.WriteLine($"{ticks} ticks at 300 m/s: {Distance(last, start):0.0} m flown, {past:0.0} m past the claim's edge it set off from; each step within {worst * 1000:0.000} mm of 300 m/s; " +
                                  $"{outside} ticks ended outside its cluster's claim; {changes} cluster changes, {PhysicsFrames.KeptInClaims - kept} by the claim check; {frame.Clusters.Count} clusters");
            Assert.That(past, Is.GreaterThan(frame.ClaimUnit), "it went more than a claim cell past the edge it set off from");
            Assert.That(worst, Is.LessThan(0.05), "no step jumped");
            Assert.That(Distance(last, start), Is.EqualTo(300.0 * dt * ticks).Within(1.0), "it flew the whole way");
        }

        // ------------------------------------------------------------------------------------ 4: asking without reserving

        [Test]
        public void TryLocalToSimulationAnswersNearAClusterAndNeverReserves()
        {
            var (mover, _, there) = MoverAndAPlace(50_000f);
            var frame = Frame;
            int clusters = frame.Clusters.Count, reservations = frame.ReservationCount;
            var near = there.FramePosition + new Double3(40.0, 2.0, 0.0);
            Assert.IsTrue(frame.TryLocalToSimulation(near, out var s), "a point beside a cluster has an owner");
            Assert.AreSame(frame.ClusterOf(there), frame.ClusterAtSimulation(s), "in that cluster's space");
            Assert.That(Distance(frame.SimulationToLocalPrecise(s), near), Is.LessThan(0.01), "and reads back");
            var far = new Double3(0.0, -Top, 0.0);
            Assert.IsFalse(frame.TryLocalToSimulation(far, out _), "a point near no cluster has none");
            Assert.AreEqual(clusters, frame.Clusters.Count, "no cluster made");
            Assert.AreEqual(reservations, frame.ReservationCount, "nothing reserved");
            using (PhysicsFrames.Near(mover))
            {
                Assert.IsTrue(frame.TryLocalToSimulation(far, out var through), "with a current cluster, through it");
                Assert.That((through - mover.transform.position).magnitude, Is.EqualTo((float)Distance(far, mover.FramePosition)).Within(1f));
            }
            Assert.AreEqual(reservations, frame.ReservationCount, "still nothing reserved");
        }

        // ------------------------------------------------------------------------------------ 3: many far points in one tick

        private string FarPoints(bool light, out int scenes, out int reserved, out int readBack, out double farBefore, out double farLater, out double ms, out long bytes)
        {
            PhysicsFrames.LightReservations = light;
            var frame = Frame;
            var random = new System.Random(512);
            var made = new List<GameObject>();
            try
            {
                Double3 OnSphere(double radius)
                {
                    double u = random.NextDouble() * 2.0 - 1.0, phi = random.NextDouble() * 2.0 * Math.PI, r = Math.Sqrt(1.0 - u * u);
                    return new Double3(radius * r * Math.Cos(phi), radius * u, radius * r * Math.Sin(phi));
                }
                void Populate(Double3 at)
                {
                    var go = new GameObject("populated");
                    made.Add(go);
                    frame.Attach(go.transform, at);
                }
                for (int i = 0; i < 20; i++) Populate(OnSphere(Top));
                PhysicsFrames.PassOver(frame);
                PhysicsFrames.PassOver(frame);
                int populated = frame.Clusters.Count;
                farBefore = 0.0;
                foreach (var c in frame.Clusters) if (c.HasClaim) farBefore = Math.Max(farBefore, FarCorner(c));

                // 200 distinct far points, converted in one tick outside any callback.
                var points = new List<Double3>();
                for (int i = 0; i < 200; i++) points.Add(OnSphere(Top + 3_000.0));
                var positions = new Vector3[points.Count];
                int clustersBefore = frame.Clusters.Count;
                // GC.GetAllocatedBytesForCurrentThread reads 0 under Unity's Mono: the managed heap's growth, collected first.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                long heapBefore = GC.GetTotalMemory(true);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < points.Count; i++) positions[i] = frame.LocalToSimulation(points[i]);
                watch.Stop();
                bytes = GC.GetTotalMemory(false) - heapBefore;
                ms = watch.Elapsed.TotalMilliseconds;
                scenes = frame.Clusters.Count - clustersBefore;
                reserved = light ? frame.ReservationCount : scenes;

                // The most recent ones still read back to their place.
                readBack = 0;
                for (int i = points.Count - 32; i < points.Count; i++)
                    if (Distance(frame.SimulationToLocalPrecise(positions[i]), points[i]) < 1e-3) readBack++;

                // Five places populated later: where do their claims land?
                for (int i = 0; i < 5; i++) Populate(OnSphere(Top - 50_000.0));
                PhysicsFrames.PassOver(frame);
                PhysicsFrames.PassOver(frame);
                farLater = 0.0;
                foreach (var c in frame.Clusters) if (c.HasClaim && c.Root != null && c.Root.childCount > 0) farLater = Math.Max(farLater, FarCorner(c));
                return $"{(light ? "light" : "as before")}: {populated} populated clusters (farthest claim corner {farBefore / 1000.0:0.0} km); 200 far points converted in {ms:0.00} ms, about {bytes / 1024.0:0} KiB, " +
                       $"{scenes} clusters (scenes) made, {reserved} reservations live; {readBack} of the last 32 read back to their place; 5 places populated later: the farthest populated claim corner {farLater / 1000.0:0.0} km";
            }
            finally
            {
                foreach (var go in made) if (go != null) Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void ManyFarPointsInOneTickMakeLightReservationsThatDoNotPushPopulatedClustersOut()
        {
            var before = FarPoints(false, out int heavyScenes, out _, out _, out _, out double heavyLater, out double heavyMs, out _);
            Teardown();
            _tick = 1;
            Build();
            var after = FarPoints(true, out int scenes, out int reserved, out int readBack, out double farBefore, out double farLater, out double ms, out _);
            TestContext.WriteLine(before);
            TestContext.WriteLine(after);
            Assert.That(heavyScenes, Is.GreaterThan(0), "as before, each far point made a cluster and a scene (the comparison is real)");
            Assert.AreEqual(32, readBack, "a position from a live reservation reads back to its place");
            Assert.AreEqual(0, scenes, "a reservation makes no cluster and no scene");
            Assert.That(reserved, Is.LessThanOrEqualTo(PhysicsFrames.ReservationCap), "live reservations are capped");
            Assert.That(farLater, Is.LessThan(farBefore + 6.0 * Frame.ClaimUnit), "reservations did not push the populated clusters out");
            Assert.That(ms, Is.LessThan(heavyMs), "and it is cheaper than a cluster each");
        }

        [Test]
        public void ARecycledReservationReadsThroughTheNearestClaim()
        {
            var (_, _, _) = MoverAndAPlace(50_000f);
            var frame = Frame;
            int cap = PhysicsFrames.ReservationCap;
            try
            {
                PhysicsFrames.ReservationCap = 4;
                var points = new List<Double3>();
                var positions = new List<Vector3>();
                for (int i = 0; i < 6; i++)
                {
                    var p = new Double3(-40_000.0 * (i + 1), Top, 30_000.0);
                    points.Add(p);
                    positions.Add(frame.LocalToSimulation(p));
                }
                Assert.AreEqual(4, frame.ReservationCount, "capped");
                for (int i = 2; i < 6; i++)
                    Assert.That(Distance(frame.SimulationToLocalPrecise(positions[i]), points[i]), Is.LessThan(1e-3), $"live reservation {i} reads back");
                PhysicsFrames.WarnWalkInterval = 0f;
                PhysicsFrames.ResetWarnings();
                var warnings = new List<string>();
                void Listen(string message, string stack, LogType type)
                {
                    if (type == LogType.Warning && message.Contains(NoRegionText)) warnings.Add(message);
                }
                Application.logMessageReceived += Listen;
                try
                {
                    var back = frame.SimulationToLocalPrecise(positions[0]);
                    Assert.That(Distance(back, points[0]), Is.GreaterThan(1.0), "the least recently used went: its position is read elsewhere");
                }
                finally
                {
                    Application.logMessageReceived -= Listen;
                }
                // Read through the nearest claim with the warning, or through a newer reservation that took the freed place.
                TestContext.WriteLine($"cap 4, 6 places reserved: {frame.ReservationCount} live; the oldest position now reads {Distance(frame.SimulationToLocalPrecise(positions[0]), points[0]) / 1000.0:0.0} km from its place, {warnings.Count} warning(s)");
                Assert.That(warnings.Count, Is.LessThanOrEqualTo(1), "at most the one warning for its call site");
            }
            finally
            {
                PhysicsFrames.ReservationCap = cap;
            }
        }
    }
}
