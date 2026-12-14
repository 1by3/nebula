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
    /// Conformance scenario 87 (<c>docs/conformance-suite.md</c> §4, <c>docs/frame-clusters.md</c> D20, NEB-513): a frame's
    /// clusters in one physics scene. Run in both modes (<see cref="ClusterScenes"/>). Measured here: what Unity does to
    /// contacts and Enter/Exit callbacks when a resting stack on a mesh ground is re-claimed and merged (no woken sleeper,
    /// no jump, no fall-through, nothing raised again in a shared scene, <see cref="PhysicsFrames.IsReentry"/> truthful,
    /// <see cref="NetworkBehaviour.OnPhysicsSceneChanged"/> only when the scene changed); the isolation guarantee by
    /// distance through merges, splits, a re-claim and a reservation, and <see cref="PhysicsFrame.ClaimExit"/>; the
    /// once-per-call-site warning keyed on game frames; and the cost of both modes with the NEB-503 spike's content.
    /// <para>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker): a planet-sized framed carrier, its ground in leased runtime
    /// chunks, physics in preview scenes (<see cref="PhysicsFrames.SceneFactory"/>).
    /// </para>
    /// </summary>
    [Category("Conformance")]
    [TestFixture(ClusterScenes.Separate)]
    [TestFixture(ClusterScenes.Shared)]
    public sealed class ConformanceFrameSharedSceneTests
    {
        private const float PlanetSize = 500_000f;
        private const float ChunkWidth = 512f;
        private const float Top = 204_800f;

        private readonly ClusterScenes _mode;

        public ConformanceFrameSharedSceneTests(ClusterScenes mode) { _mode = mode; }

        private bool Shared => _mode == ClusterScenes.Shared;

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private Container _scope;
        private PhysicsMaterial _material;
        private ushort _planetPrefab, _cratePrefab, _stackPrefab, _moverPrefab;
        private NetworkIdentity _planet;
        private uint _tick = 1;
        private Mesh _groundMesh;
        private ConformanceMesh.Worker W1 => _mesh[0];

        /// <summary>Counts what Unity and Nebula tell a body (EditMode needs <see cref="ExecuteAlways"/> for the physics messages).</summary>
        [ExecuteAlways]
        private sealed class ContactProbe : NetworkBehaviour
        {
            public int CollisionEnter, CollisionExit, TriggerEnter, TriggerExit, SceneChanges, Shifts;

            private void OnCollisionEnter(Collision c) => CollisionEnter++;
            private void OnCollisionExit(Collision c) => CollisionExit++;
            private void OnTriggerEnter(Collider c) => TriggerEnter++;
            private void OnTriggerExit(Collider c) => TriggerExit++;
            public override void OnPhysicsSceneChanged() => SceneChanges++;
            public override void OnOriginShifted(Vector3 delta) => Shifts++;

            public string Counts => $"collision enter {CollisionEnter} exit {CollisionExit}, trigger enter {TriggerEnter} exit {TriggerExit}";
        }

        [SetUp]
        public void SetUp()
        {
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
            box.ContainerId = "shared-planet";
            box.Size = Vector3.one * PlanetSize;
            box.Center = Vector3.zero;
            box.OwnPhysicsFrame = true;
            box.FrameInterest = FrameInterestMode.OwnRegions;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);
            _cratePrefab = _mesh.RegisterPrefab(ConformanceFrameBodiesTests.CratePrefab("crate", 1f, 60f, _material));
            var stacked = ConformanceFrameBodiesTests.CratePrefab("stacked", 1f, 60f, _material);
            stacked.AddComponent<ContactProbe>();
            _stackPrefab = _mesh.RegisterPrefab(stacked);
            var mover = ConformanceFrameBodiesTests.CratePrefab("mover", 1f, 60f, _material);
            mover.AddComponent<ContactProbe>();
            _moverPrefab = _mesh.RegisterPrefab(mover);
            _groundMesh = GroundMesh(65, 64f);

            _planet = W1.SpawnServerDriven(_planetPrefab, _scope, _scope.transform.position, Quaternion.identity);
            Assert.IsNotNull(_planet.Carried?.Frame, "the planet has its frame");
            Assert.AreEqual(_mode, Frame.ClusterScenes, "the frame took the default mode");
        }

        [TearDown]
        public void TearDown()
        {
            PhysicsFrames.WarnWalkInterval = 0.5f;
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
            if (_groundMesh != null) Object.DestroyImmediate(_groundMesh);
        }

        private PhysicsFrame Frame => _planet.Carried.Frame;
        private float Reach => Frame.ClusterReach;

        /// <summary>A flat non-convex mesh ground, <paramref name="n"/> by <paramref name="n"/> vertices over <paramref name="size"/> metres, centred, facing up (the NEB-503 spike's).</summary>
        private static Mesh GroundMesh(int n, float size)
        {
            var vertices = new Vector3[n * n];
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    vertices[i * n + j] = new Vector3(size * i / (n - 1) - size * 0.5f, 0.02f * Mathf.Sin(i * 0.7f) * Mathf.Cos(j * 0.9f), size * j / (n - 1) - size * 0.5f);
            var triangles = new int[(n - 1) * (n - 1) * 6];
            int t = 0;
            for (int i = 0; i < n - 1; i++)
                for (int j = 0; j < n - 1; j++)
                {
                    int v00 = i * n + j, v01 = v00 + 1, v10 = v00 + n, v11 = v10 + 1;
                    triangles[t++] = v00; triangles[t++] = v01; triangles[t++] = v10;
                    triangles[t++] = v01; triangles[t++] = v11; triangles[t++] = v10;
                }
            var mesh = new Mesh { name = "ground", vertices = vertices, triangles = triangles };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private Container AddChunk(ulong runtimeId, Vector3 center)
        {
            var chunk = ContainerRegistry.RegisterRuntime(runtimeId,
                ContainerPlacement.Child(_planet.Carried.ContainerId, center, new Vector3(ChunkWidth, ChunkWidth, ChunkWidth), ContainerAuthority.Leased));
            Assert.IsNotNull(chunk);
            ContainerRegistry.ApplyLease(chunk.ContainerId, W1.Id, W1.Index, 1);
            return chunk;
        }

        /// <summary>A leased chunk with a 200 m slab of ground on its centre plane, tilted by 3 degrees.</summary>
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

        private static Vector3Int CellOf(Double3 p, double reach) =>
            new Vector3Int((int)Math.Floor(p.X / reach), (int)Math.Floor(p.Y / reach), (int)Math.Floor(p.Z / reach));

        private static Vector3 CellCentre(Vector3Int cell, float reach) => ((Vector3)cell + Vector3.one * 0.5f) * reach;

        // ------------------------------------------------------------------------------------ 1: contacts and callbacks

        [Test]
        public void ARestingStackOnAMeshGroundKeepsItsContactsThroughAReclaimAndAMerge()
        {
            float reach = Reach;
            // The heavy place (13 colliders) and, far away, the light one: a mesh ground, a trigger, a stack of three.
            var heavy = AddGroundChunk(8700, new Vector3(1_024f, 0f, 1_024f));
            for (int i = 0; i < 12; i++) CrateOnGround(heavy, -24f + 4f * i, 0f);
            var lightAt = CellCentre(new Vector3Int(0, 0, 30), reach);
            var light = AddChunk(8701, lightAt);
            var ground = new GameObject("mesh ground");
            ground.transform.SetParent(light.transform, false);
            ground.AddComponent<MeshCollider>().sharedMesh = _groundMesh;
            var zone = new GameObject("zone");
            zone.transform.SetParent(light.transform, false);
            zone.transform.localPosition = new Vector3(0f, 1.5f, 0f);
            var trigger = zone.AddComponent<BoxCollider>();
            trigger.isTrigger = true;
            trigger.size = new Vector3(6f, 3f, 6f);
            var stack = new[]
            {
                ConformanceFrameBodiesTests.SpawnIn(W1, _stackPrefab, light, new Vector3(0f, 0.52f, 0f)),
                ConformanceFrameBodiesTests.SpawnIn(W1, _stackPrefab, light, new Vector3(0.05f, 1.54f, 0f)),
                ConformanceFrameBodiesTests.SpawnIn(W1, _stackPrefab, light, new Vector3(-0.05f, 2.56f, 0.05f)),
            };
            var probes = Array.ConvertAll(stack, s => s.GetComponent<ContactProbe>());
            var bodies = Array.ConvertAll(stack, s => s.GetComponent<Rigidbody>());
            Tick(NetworkTime.SecondsToTicks(3.0));
            foreach (var b in bodies) Assume.That(b.IsSleeping(), Is.True, $"{b.name} settled");
            int landed = 0;
            foreach (var p in probes) landed += p.CollisionEnter + p.TriggerEnter;
            Assume.That(landed, Is.GreaterThan(0), "Unity raised the landing's Enter callbacks in this test run (else nothing below is measured)");
            var lightCluster = Frame.ClusterOf(stack[0]);
            Assume.That(Frame.ClusterOf(heavy), Is.Not.SameAs(lightCluster), "two clusters");

            var rest = Array.ConvertAll(stack, s => s.FramePosition);
            var report = new List<string>();
            void Hold(string phase, int ticks, out bool woke, out double moved, out int enters, out int exits)
            {
                var before = Array.ConvertAll(probes, p => (p.CollisionEnter + p.TriggerEnter, p.CollisionExit + p.TriggerExit));
                woke = false;
                moved = 0.0;
                for (int t = 0; t < ticks; t++)
                {
                    Tick(1);
                    for (int i = 0; i < stack.Length; i++)
                    {
                        if (!bodies[i].IsSleeping()) woke = true;
                        moved = Math.Max(moved, Distance(rest[i], stack[i].FramePosition));
                    }
                }
                enters = exits = 0;
                for (int i = 0; i < probes.Length; i++)
                {
                    enters += probes[i].CollisionEnter + probes[i].TriggerEnter - before[i].Item1;
                    exits += probes[i].CollisionExit + probes[i].TriggerExit - before[i].Item2;
                }
            }

            // 1. A re-claim: the light cluster grows towards the heavy one's claim until it takes a new one (an in-scene
            // origin shift in both modes). Grown sideways in the frame, far from the heavy place.
            var lo = lightCluster.ClaimLo;
            var d = (Vector3)(2 * Frame.ClusterOf(heavy).ClaimLo + Frame.ClusterOf(heavy).ClaimSize - 2 * lo - lightCluster.ClaimSize);
            var growth = Math.Abs(d.x) >= Math.Abs(d.y) && Math.Abs(d.x) >= Math.Abs(d.z) ? new Vector3(Math.Sign(d.x), 0f, 0f)
                : Math.Abs(d.y) >= Math.Abs(d.z) ? new Vector3(0f, Math.Sign(d.y), 0f) : new Vector3(0f, 0f, Math.Sign(d.z));
            bool reclaimed = false;
            int shiftsBefore = probes[0].Shifts;
            var simBefore = stack[0].transform.position;
            for (int i = 1; i <= 12 && !reclaimed; i++)
            {
                var claimLo = lightCluster.ClaimLo;
                AddChunk(8710UL + (ulong)i, lightAt + growth * (reach * i));
                Tick(PhysicsFrames.ClusterPassTicks);
                reclaimed = lightCluster.ClaimLo != claimLo && (stack[0].transform.position - simBefore).sqrMagnitude > 1f;
            }
            Assert.IsTrue(reclaimed, "the light cluster took a new claim");
            Assert.AreSame(lightCluster, Frame.ClusterOf(stack[0]), "still its cluster");
            Hold("re-claim", NetworkTime.SecondsToTicks(2.0), out bool wokeR, out double movedR, out int entersR, out int exitsR);
            report.Add($"re-claim (in-scene shift by {stack[0].transform.position - simBefore}, {probes[0].Shifts - shiftsBefore} OnOriginShifted): woke {wokeR}, moved {movedR * 1000:0.0000} mm, Enter raised again {entersR}, Exit {exitsR}");
            Assert.IsFalse(wokeR, "re-claim: no sleeper woke");
            Assert.That(movedR, Is.LessThan(1e-4), "re-claim: no jump, no fall-through");
            Assert.AreEqual(0, entersR, "re-claim: nothing raised again");
            Assert.AreEqual(0, exitsR, "re-claim: no exit");

            // 2. A merge: a heavier place two cells off the light one's (sideways from the growth), then a chunk between.
            var side = growth.x != 0f ? new Vector3(0f, 0f, 1f) : new Vector3(1f, 0f, 0f);
            var neighbour = AddGroundChunk(8730, lightAt + side * (2f * reach));
            for (int i = 0; i < 12; i++) CrateOnGround(neighbour, -24f + 4f * i, 10f);
            Tick(NetworkTime.SecondsToTicks(2.0));
            var target = Frame.ClusterOf(neighbour);
            Assume.That(target, Is.Not.SameAs(lightCluster), "the neighbour is a cluster of its own");
            int sceneChanges = 0;
            foreach (var p in probes) sceneChanges += p.SceneChanges;
            AddChunk(8731, lightAt + side * reach);
            bool merged = false;
            for (int t = 0; t < 2 * PhysicsFrames.ClusterPassTicks && !merged; t++)
            {
                Tick(1);
                merged = Frame.ClusterOf(stack[0]) == target;
            }
            Assert.IsTrue(merged, "the light place merged into the heavier one's cluster");
            bool reentry = PhysicsFrames.IsReentry(stack[0]);
            foreach (var p in probes) sceneChanges -= p.SceneChanges;
            Hold("merge", NetworkTime.SecondsToTicks(2.0), out bool wokeM, out double movedM, out int entersM, out int exitsM);
            report.Add($"merge: woke {wokeM}, moved {movedM * 1000:0.0000} mm, Enter raised again {entersM}, Exit {exitsM}, OnPhysicsSceneChanged {-sceneChanges}, IsReentry {reentry}");
            report.Add($"totals: {string.Join("; ", Array.ConvertAll(probes, p => p.Counts))}");
            foreach (var line in report) TestContext.WriteLine($"{_mode}: {line}");
            Assert.IsFalse(wokeM, "merge: no sleeper woke");
            Assert.That(movedM, Is.LessThan(1e-4), "merge: no jump, no fall-through");
            Assert.AreEqual(0, exitsM, "merge: no exit");
            if (Shared)
            {
                Assert.AreEqual(0, entersM, "a merge in a shared scene raises nothing again");
                Assert.AreEqual(0, -sceneChanges, "and is no change of physics scene");
                Assert.IsFalse(reentry, "so IsReentry is false");
            }
            else
            {
                Assert.AreEqual(3, -sceneChanges, "a merge into another scene is a change of physics scene for each body");
                Assert.IsTrue(reentry, "and IsReentry is true on the tick of it");
            }
        }

        // ------------------------------------------------------------------------------------ 2: isolation by distance

        private readonly Collider[] _hits = new Collider[8192];

        /// <summary>
        /// The isolation guarantee after a pass: from anywhere in a cluster's cells, a box reaching the cluster reach less
        /// the largest overhang touches only the cluster's own colliders; every collider of another cluster is at least the
        /// reach less its own overhang from the cells (box distance); a ray cast to infinity clamped by ClaimExit from each
        /// entity hits only its own cluster. Returns (the largest overhang, the closest gap) in metres.
        /// </summary>
        private string _worstOverhang = "none";
        private double _worstOverhangValue;

        private (double overhang, double gap) CheckIsolation(string when)
        {
            var frame = Frame;
            var clusters = frame.Clusters;
            if (clusters.Count < 2) return (0.0, double.MaxValue);
            double reach = Reach;
            var colliders = new List<(FrameCluster c, Bounds b, Collider k)>();
            foreach (var c in clusters)
                foreach (var m in new List<Transform>(c.Members))
                    foreach (var k in m.GetComponentsInChildren<Collider>()) colliders.Add((c, k.bounds, k));
            Bounds CellBox(FrameCluster c, Vector3Int cell)
            {
                var lo = new Double3(cell.x * reach, cell.y * reach, cell.z * reach) - c.MemberOrigin;
                return new Bounds(lo.ToVector3() + Vector3.one * (float)(reach * 0.5), Vector3.one * (float)reach);
            }
            double BoxGap(Bounds a, Bounds b)
            {
                double gx = Math.Max(0.0, Math.Max(a.min.x - b.max.x, b.min.x - a.max.x));
                double gy = Math.Max(0.0, Math.Max(a.min.y - b.max.y, b.min.y - a.max.y));
                double gz = Math.Max(0.0, Math.Max(a.min.z - b.max.z, b.min.z - a.max.z));
                return Math.Max(gx, Math.Max(gy, gz));
            }
            // Each collider's overhang: how far its bounds reach past its cluster's cells (Chebyshev).
            double overhang = 0.0;
            var over = new Dictionary<Collider, double>();
            foreach (var (c, b, k) in colliders)
            {
                double worst = 0.0;
                for (int corner = 0; corner < 8; corner++)
                {
                    var p = new Vector3((corner & 1) == 0 ? b.min.x : b.max.x, (corner & 2) == 0 ? b.min.y : b.max.y, (corner & 4) == 0 ? b.min.z : b.max.z);
                    double nearest = double.MaxValue;
                    foreach (var cell in c.Cells) nearest = Math.Min(nearest, BoxGap(new Bounds(p, Vector3.zero), CellBox(c, cell)));
                    worst = Math.Max(worst, nearest);
                }
                over[k] = worst;
                if (worst > _worstOverhangValue) { _worstOverhangValue = worst; } else { overhang = Math.Max(overhang, worst); continue; }
                _worstOverhang = $"{k.name} under {k.transform.parent?.name} ({k.GetType().Name}, bounds {b.size}) in cluster {frame.IndexOfCluster(c)}, {when}";
                overhang = Math.Max(overhang, worst);
            }
            double gap = double.MaxValue;
            foreach (var c in clusters)
            {
                if (c.Members.Count == 0) continue;
                var scene = c.PhysicsScene;
                foreach (var cell in c.Cells)
                {
                    var box = CellBox(c, cell);
                    foreach (var (o, b, k) in colliders)
                    {
                        if (o == c) continue;
                        double g = BoxGap(box, b);
                        gap = Math.Min(gap, g);
                        Assert.That(g, Is.GreaterThanOrEqualTo(reach - over[k] - 1e-2), $"{when}: {k.name} of cluster {frame.IndexOfCluster(o)} is {g:0.00} m from a cell of cluster {frame.IndexOfCluster(c)} (overhang {over[k]:0.00} m)");
                    }
                    float half = (float)(reach * 0.5 + reach - overhang - 0.05);
                    int n = scene.OverlapBox(box.center, Vector3.one * half, _hits, Quaternion.identity, ~0, QueryTriggerInteraction.Collide);
                    Assert.That(n, Is.LessThan(_hits.Length), "the buffer held every hit");
                    for (int i = 0; i < n; i++)
                        Assert.AreSame(c, frame.ClusterOf(_hits[i]), $"{when}: a query reaching {half - reach * 0.5:0} m from a cell of cluster {frame.IndexOfCluster(c)} touched {_hits[i].name} of another");
                }
                // Rays to infinity, clamped to the claim, from every entity in it.
                foreach (var m in c.Members)
                    foreach (var id in m.GetComponentsInChildren<NetworkIdentity>())
                    {
                        var origin = id.transform.position + Vector3.up * 2f;
                        for (int dir = 0; dir < 26; dir++)
                        {
                            var v = new Vector3(dir % 3 - 1, dir / 3 % 3 - 1, dir / 9 - 1);
                            if (v == Vector3.zero) v = new Vector3(1f, 1f, 1f);
                            float exit = frame.ClaimExit(origin, v);
                            Assert.That(exit, Is.GreaterThan(0f).And.LessThan(float.PositiveInfinity), $"{when}: a bounded exit from inside a claim");
                            if (frame.Raycast(origin, v, out var hit, float.PositiveInfinity, ~0, QueryTriggerInteraction.Collide))
                                Assert.AreSame(c, frame.ClusterOf(hit.collider), $"{when}: a clamped ray from {id.name} hit {hit.collider.name} of another cluster");
                        }
                    }
            }
            return (overhang, gap);
        }

        [Test]
        public void NoQueryWithinTheReachCrossesIntoAnotherClusterThroughMergesSplitsAReclaimAndAReservation()
        {
            const float span = 12_288f;
            var a = AddGroundChunk(8740, new Vector3(1_024f, 0f, 0f));
            var b = AddGroundChunk(8741, new Vector3(1_024f + span, 0f, 0f));
            var c = AddGroundChunk(8742, new Vector3(1_024f, 0f, span));
            for (int i = 0; i < 10; i++) CrateOnGround(a, -20f + 4f * i, 0f);
            for (int i = 0; i < 3; i++) CrateOnGround(b, -4f + 4f * i, 0f);
            CrateOnGround(c, 0f, 0f);
            Tick(NetworkTime.SecondsToTicks(1.0));
            Assert.That(Frame.Clusters.Count, Is.GreaterThanOrEqualTo(3));
            double overhang = 0.0, gap = double.MaxValue;
            int checks = 0;
            void Check(string when)
            {
                var (o, g) = CheckIsolation(when);
                overhang = Math.Max(overhang, o);
                gap = Math.Min(gap, g);
                checks++;
            }
            Check("after the layout");

            // A mover from A through B and on: merges and splits.
            NetworkIdentity mover = null;
            W1.Act(() =>
            {
                mover = NetworkPrefabs.Instantiate(_moverPrefab, Vector3.zero, Quaternion.identity, _planet.Carried.ContentRoot);
                W1.Instance.SpawnServerDriven(mover, _planet.Carried);
                mover.PlaceInFrame(_planet.Carried, new Double3(1_024.0 + 300.0, 50.0, 600.0), Quaternion.identity);
            });
            var body = mover.GetComponent<Rigidbody>();
            body.useGravity = false;
            body.linearDamping = 0f;
            body.position = mover.transform.position;
            body.linearVelocity = new Vector3(800f, 0f, 0f);
            int changes = 0;
            var cluster = Frame.ClusterOf(mover);
            int flight = NetworkTime.SecondsToTicks((span + 8_000.0) / 800.0);
            for (int t = 0; t < flight; t++)
            {
                Tick(1);
                var now = Frame.ClusterOf(mover);
                if (now != cluster) { changes++; cluster = now; }
                if (Frame.SincePass == 0) Check($"pass at tick {_tick - 1}");
            }
            Assert.That(changes, Is.GreaterThanOrEqualTo(3), "the mover joined and left clusters");

            // A reservation, and a crate spawned there.
            var far = new Double3(-30_000.0, 0.0, 40_000.0);
            var s = Frame.LocalToSimulation(far);
            W1.Act(() =>
            {
                var spawned = NetworkPrefabs.Instantiate(_cratePrefab, s, Quaternion.identity, null);
                W1.Instance.SpawnServerDriven(spawned, _planet.Carried);
                spawned.GetComponent<Rigidbody>().isKinematic = true;
            });
            Tick(PhysicsFrames.ClusterPassTicks);
            Check("after a reservation was taken");

            // C grows towards A's claim until one of them re-claims.
            var ca = Frame.ClusterOf(a);
            var cc = Frame.ClusterOf(c);
            var dv = (Vector3)(2 * ca.ClaimLo + ca.ClaimSize - 2 * cc.ClaimLo - cc.ClaimSize);
            var growth = Math.Abs(dv.x) >= Math.Abs(dv.y) && Math.Abs(dv.x) >= Math.Abs(dv.z) ? new Vector3(Math.Sign(dv.x), 0f, 0f)
                : Math.Abs(dv.y) >= Math.Abs(dv.z) ? new Vector3(0f, Math.Sign(dv.y), 0f) : new Vector3(0f, 0f, Math.Sign(dv.z));
            for (int i = 1; i <= 8; i++)
            {
                AddChunk(8750UL + (ulong)i, new Vector3(1_024f, 0f, span) + growth * (2_048f * i));
                Tick(PhysicsFrames.ClusterPassTicks);
                Check($"growth {i}");
            }
            TestContext.WriteLine($"{_mode}: {checks} passes checked, {Frame.Clusters.Count} clusters at the end; the largest overhang of a collider past its cluster's cells {overhang:0.00} m ({_worstOverhang}); " +
                                  $"the closest any collider came to another cluster's cells {gap:0.0} m (reach {Reach} m)");
        }

        [Test]
        public void ClaimExitIsTheDistanceToTheClaimsEdgeAndAllocatesNothing()
        {
            var a = AddGroundChunk(8760, new Vector3(1_024f, 0f, 0f));
            var crate = CrateOnGround(a, 0f, 0f);
            Assert.AreEqual(float.PositiveInfinity, Frame.ClaimExit(crate.transform.position, Vector3.right), "one cluster: no claims, no bound");
            var b = AddGroundChunk(8761, new Vector3(1_024f, 0f, 60_000f));
            CrateOnGround(b, 0f, 0f);
            Tick(NetworkTime.SecondsToTicks(1.0));
            var c = Frame.ClusterOf(crate);
            Assume.That(c.HasClaim, Is.True);
            var p = crate.transform.position;
            double unit = Frame.ClaimUnit;
            double hiX = (c.ClaimLo.x + c.ClaimSize.x) * unit, loY = c.ClaimLo.y * unit;
            Assert.That(Frame.ClaimExit(p, Vector3.right), Is.EqualTo(hiX - p.x).Within(0.01), "along +x: to the claim's +x face");
            Assert.That(Frame.ClaimExit(p, Vector3.down * 7f), Is.EqualTo(p.y - loY).Within(0.01), "down, any length of direction: to its floor");
            var diagonal = new Vector3(1f, -1f, 0f);
            Assert.That(Frame.ClaimExit(p, diagonal), Is.EqualTo(Math.Min(hiX - p.x, p.y - loY) * Math.Sqrt(2.0)).Within(0.01), "a diagonal: the nearer face, in metres along it");
            Assert.That(Frame.ClaimExit(p, Vector3.zero), Is.EqualTo(0f), "no direction: zero");
            Assert.That(Frame.ClaimExit(new Vector3(1e7f, 0f, 0f), Vector3.right), Is.EqualTo(0f), "far outside every claim: zero");
            Assert.That(() => { Frame.ClaimExit(p, diagonal); }, UnityEngine.TestTools.Constraints.ConstraintExtensions.AllocatingGCMemory(Is.Not), "no allocation");
            Assert.IsTrue(Frame.Raycast(p, Vector3.down, out var hit, float.PositiveInfinity), "the clamped ray finds the ground under it");
            Assert.AreEqual("ground", hit.collider.name);
        }

        // ------------------------------------------------------------------------------------ 3: warnings per call site

        private const string AmbiguityText = "none is current here";

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void ReadRoot() => _ = Frame.Root;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void FromHere() => ReadRoot();
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void FromThere() => ReadRoot();

        [Test]
        public void AHelperCalledFromTwoPlacesWarnsForEach()
        {
            var a = AddGroundChunk(8770, new Vector3(0f, Top, 0f));
            var b = AddGroundChunk(8771, new Vector3(100_000f, Top, 0f));
            CrateOnGround(a, 0f, 0f);
            CrateOnGround(b, 0f, 0f);
            Tick(NetworkTime.SecondsToTicks(1.0));
            Assume.That(Frame.Clusters.Count, Is.GreaterThanOrEqualTo(2));
            PhysicsFrames.WarnWalkInterval = 0f;
            PhysicsFrames.ResetWarnings();
            var warnings = new List<string>();
            void Listen(string message, string stack, LogType type)
            {
                if (type == LogType.Warning && message.Contains(AmbiguityText)) warnings.Add(message);
            }
            Application.logMessageReceived += Listen;
            try
            {
                for (int i = 0; i < 3; i++) FromHere();
                Assert.AreEqual(1, warnings.Count, "once for the helper called from one place three times");
                FromThere();
                Assert.AreEqual(2, warnings.Count, "once more for the same helper called from another place");
                StringAssert.Contains(nameof(ReadRoot), warnings[1]);
                StringAssert.Contains(nameof(FromThere), warnings[1], "the site names the caller too");
                TestContext.WriteLine(warnings[1]);
            }
            finally
            {
                Application.logMessageReceived -= Listen;
            }
        }

        // ------------------------------------------------------------------------------------ 4: the cost of both modes

        /// <summary>One place of the NEB-503 spike's content: a 65 x 65 mesh ground, five boxes resting on it, one body kept awake.</summary>
        private GameObject SpikePlace(out Rigidbody awake)
        {
            var place = new GameObject("place");
            var ground = new GameObject("ground");
            ground.transform.SetParent(place.transform, false);
            ground.AddComponent<MeshCollider>().sharedMesh = _groundMesh;
            for (int i = 0; i < 5; i++)
            {
                var box = new GameObject("box");
                box.transform.SetParent(place.transform, false);
                box.transform.localPosition = new Vector3(-8f + 4f * i, 0.52f, 0f);
                box.AddComponent<BoxCollider>();
                box.AddComponent<Rigidbody>();
            }
            var spinner = new GameObject("awake");
            spinner.transform.SetParent(place.transform, false);
            spinner.transform.localPosition = new Vector3(0f, 6f, 10f);
            spinner.AddComponent<BoxCollider>();
            awake = spinner.AddComponent<Rigidbody>();
            awake.useGravity = false;
            awake.angularDamping = 0f;
            awake.sleepThreshold = 0f;
            return place;
        }

        private static (double median, double p95) Stats(List<double> ms)
        {
            ms.Sort();
            return (ms[ms.Count / 2], ms[Math.Min(ms.Count - 1, (int)Math.Ceiling(ms.Count * 0.95) - 1)]);
        }

        private static int ScenesOf(PhysicsFrame frame)
        {
            var scenes = new HashSet<UnityEngine.SceneManagement.Scene>();
            foreach (var c in frame.Clusters) if (c.Scene.IsValid()) scenes.Add(c.Scene);
            return scenes.Count;
        }

        [Test]
        public void TheCostOfEachModeWithTheSpikesContent()
        {
            var frame = Frame;
            float reach = Reach;
            const float dt = 1f / 30f;
            var lines = new List<string>();
            foreach (int n in new[] { 1, 25, 100, 198 })
            {
                var made = new List<GameObject>();
                var awake = new List<Rigidbody>();
                var places = new List<Double3>();
                try
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    long heapBefore = GC.GetTotalMemory(true);
                    long nativeBefore = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
                    int side = (int)Math.Ceiling(Math.Pow(n, 1.0 / 3.0) - 1e-9);
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < n; i++)
                    {
                        var go = SpikePlace(out var spinner);
                        made.Add(go);
                        awake.Add(spinner);
                        int x = i % side, y = i / side % side, z = i / (side * side);
                        var at = new Double3((x - side / 2) * 24_576.0 + reach * 0.5, Top + (y - side / 2) * 24_576.0 + reach * 0.5, (z - side / 2) * 24_576.0 + reach * 0.5);
                        places.Add(at);
                        frame.Attach(go.transform, at);
                    }
                    double attach = watch.Elapsed.TotalMilliseconds;
                    watch.Restart();
                    PhysicsFrames.PassOver(frame);
                    double first = watch.Elapsed.TotalMilliseconds;
                    PhysicsFrames.PassOver(frame);
                    foreach (var r in awake) r.angularVelocity = new Vector3(0f, 1f, 0f);
                    for (int i = 0; i < 90; i++) PhysicsFrames.Simulate(dt); // the boxes settle and sleep
                    int sleeping = 0;
                    foreach (var go in made) foreach (var r in go.GetComponentsInChildren<Rigidbody>()) if (r.IsSleeping()) sleeping++;

                    var steps = new List<double>();
                    for (int i = 0; i < 60; i++)
                    {
                        watch.Restart();
                        PhysicsFrames.Simulate(dt);
                        steps.Add(watch.Elapsed.TotalMilliseconds);
                    }
                    var (median, p95) = Stats(steps);

                    const int passes = 20;
                    watch.Restart();
                    for (int i = 0; i < passes; i++) PhysicsFrames.PassOver(frame);
                    double unchanged = watch.Elapsed.TotalMilliseconds / passes;

                    // 1 % of the places (at least one) step a cell along x and back, a pass after each move.
                    int k = Math.Max(1, n / 100);
                    const int rounds = 10;
                    double changed = 0.0;
                    for (int round = 0; round < rounds; round++)
                    {
                        double dx = round % 2 == 0 ? reach : 0.0;
                        for (int i = 0; i < k; i++) frame.Attach(made[i].transform, places[i] + new Double3(dx, 0.0, 0.0));
                        watch.Restart();
                        PhysicsFrames.PassOver(frame);
                        changed += watch.Elapsed.TotalMilliseconds;
                    }
                    changed /= rounds;

                    // The claim check over the awake bodies as entities standing directly in the frame.
                    var entities = new List<NetworkIdentity>();
                    foreach (var r in awake)
                    {
                        var id = r.gameObject.AddComponent<NetworkIdentity>();
                        id.Container = _planet.Carried;
                        entities.Add(id);
                    }
                    PhysicsFrames.KeepInClaims(entities);
                    watch.Restart();
                    for (int i = 0; i < 200; i++) PhysicsFrames.KeepInClaims(entities);
                    double claims = watch.Elapsed.TotalMilliseconds / 200;
                    foreach (var id in entities) id.Container = null;

                    long heap = GC.GetTotalMemory(true) - heapBefore;
                    long native = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() - nativeBefore;
                    lines.Add($"| {_mode} | {n} | {frame.Clusters.Count} | {ScenesOf(frame)} | {median:0.000} / {p95:0.000} ms | {attach:0.0} ms | {first:0.00} ms | {unchanged:0.000} ms | {changed:0.00} ms | {claims:0.0000} ms | {heap / 1024.0:0} KiB | {native / 1024.0:0} KiB | {sleeping} |");
                    Assert.That(frame.Clusters.Count, Is.EqualTo(n), $"{n} places, {n} clusters");
                    Assert.AreEqual(Shared ? 1 : n, ScenesOf(frame), Shared ? "one scene" : "a scene each");
                }
                finally
                {
                    foreach (var go in made) if (go != null) Object.DestroyImmediate(go);
                    PhysicsFrames.PassOver(frame);
                    PhysicsFrames.PassOver(frame);
                    PhysicsFrames.DrainPool();
                }
            }
            TestContext.WriteLine("| mode | places | clusters | scenes | Simulate median / p95 | attach all | first pass | unchanged pass | 1 % changed pass | claim check | managed growth | native growth | sleeping bodies |");
            foreach (var line in lines) TestContext.WriteLine(line);
        }

        /// <summary>A chunk of the spike's moving case: a mesh ground, 100 box colliders on child objects, 10 bodies resting on it.</summary>
        private GameObject SpikeChunk()
        {
            var chunk = new GameObject("chunk");
            var ground = new GameObject("ground");
            ground.transform.SetParent(chunk.transform, false);
            ground.AddComponent<MeshCollider>().sharedMesh = _groundMesh;
            for (int i = 0; i < 100; i++)
            {
                var rock = new GameObject("rock");
                rock.transform.SetParent(chunk.transform, false);
                rock.transform.localPosition = new Vector3(-27f + 6f * (i % 10), -0.6f, -27f + 6f * (i / 10));
                rock.AddComponent<BoxCollider>();
            }
            for (int i = 0; i < 10; i++)
            {
                var box = new GameObject("body");
                box.transform.SetParent(chunk.transform, false);
                box.transform.localPosition = new Vector3(-20f + 4f * i, 0.52f, 3f);
                box.AddComponent<BoxCollider>();
                box.AddComponent<Rigidbody>();
            }
            return chunk;
        }

        [Test]
        public void TheCostOfMergingAFiftyChunkGroup() => MergeFiftyChunks("the project's broadphase");

        /// <summary>The broadphase a new physics scene gets (the project's Physics settings; 0 sweep and prune, 2 automatic box pruning).</summary>
        private static int Broadphase
        {
            get => new UnityEditor.SerializedObject(UnityEditor.AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/DynamicsManager.asset")[0]).FindProperty("m_BroadphaseType").intValue;
            set
            {
                var settings = new UnityEditor.SerializedObject(UnityEditor.AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/DynamicsManager.asset")[0]);
                settings.FindProperty("m_BroadphaseType").intValue = value;
                settings.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        /// <summary>
        /// Both measures with the Automatic Box Pruning broadphase. Explicit: it changes the project's Physics settings for
        /// its run, and Unity may write them back to <c>ProjectSettings/DynamicsManager.asset</c> on exit (revert it).
        /// </summary>
        [Test, Explicit("changes the project's Physics settings for its run")]
        public void TheCostsWithBoxPruning()
        {
            int was = Broadphase;
            try
            {
                TearDown();
                Broadphase = 2;
                SetUp();
                TheCostOfEachModeWithTheSpikesContent();
                TearDown();
                SetUp();
                MergeFiftyChunks("automatic box pruning");
            }
            finally
            {
                Broadphase = was;
            }
        }

        private void MergeFiftyChunks(string broadphase)
        {
            var frame = Frame;
            float reach = Reach;
            const float dt = 1f / 30f;
            var made = new List<GameObject>();
            try
            {
                // The group: 50 chunks 300 m apart in a 5 x 10 patch, cells 0..1 along x.
                var group = new List<Transform>();
                for (int i = 0; i < 50; i++)
                {
                    var go = SpikeChunk();
                    made.Add(go);
                    group.Add(go.transform);
                    frame.Attach(go.transform, new Double3(100.0 + 300.0 * (i % 5), Top + 100.0, 100.0 + 300.0 * (i / 5)));
                }
                // The heavier town two cells along x (one empty cell between their cells): 6,000 box colliders.
                var town = new GameObject("town");
                made.Add(town);
                for (int i = 0; i < 6000; i++)
                {
                    var rock = new GameObject("rock");
                    rock.transform.SetParent(town.transform, false);
                    rock.transform.localPosition = new Vector3(2f * (i % 80) - 80f, 0f, 2f * (i / 80) - 75f);
                    rock.AddComponent<BoxCollider>();
                }
                frame.Attach(town.transform, new Double3(2.5 * reach, Top + 100.0, 0.5 * reach));
                PhysicsFrames.PassOver(frame);
                PhysicsFrames.PassOver(frame);
                var groupCluster = frame.ClusterOf(group[0]);
                var townCluster = frame.ClusterOf(town.transform);
                Assume.That(groupCluster, Is.Not.SameAs(townCluster), "two clusters");
                foreach (var t in group) Assume.That(frame.ClusterOf(t), Is.SameAs(groupCluster), "the group is one cluster");
                for (int i = 0; i < 90; i++) PhysicsFrames.Simulate(dt);
                int asleep = 0;
                foreach (var t in group) foreach (var r in t.GetComponentsInChildren<Rigidbody>()) if (r.IsSleeping()) asleep++;
                Assume.That(asleep, Is.EqualTo(500), "the group's bodies sleep");
                var rest = new Double3[group.Count];
                for (int i = 0; i < group.Count; i++) rest[i] = frame.LocalOf(group[i]);

                var before = group[0].position;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                PhysicsFrames.Simulate(dt);
                double stepBefore = timer.Elapsed.TotalMilliseconds;
                // A bridge in the empty cell: the next pass merges the group into the town's cluster.
                var bridge = new GameObject("bridge");
                made.Add(bridge);
                frame.Attach(bridge.transform, new Double3(1.5 * reach, Top + 100.0, 0.5 * reach));
                var watch = System.Diagnostics.Stopwatch.StartNew();
                PhysicsFrames.PassOver(frame);
                double merge = watch.Elapsed.TotalMilliseconds;
                foreach (var t in group) Assert.AreSame(townCluster, frame.ClusterOf(t), "the group merged into the town's cluster");
                int awake = 0;
                foreach (var t in group) foreach (var r in t.GetComponentsInChildren<Rigidbody>()) if (!r.IsSleeping()) awake++;
                var simulated = group[0].position;
                watch.Restart();
                PhysicsFrames.Simulate(dt);
                double step = watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                PhysicsFrames.Simulate(dt);
                double second = watch.Elapsed.TotalMilliseconds;
                double moved = 0.0;
                for (int i = 0; i < group.Count; i++) moved = Math.Max(moved, Distance(rest[i], frame.LocalOf(group[i])));
                TestContext.WriteLine($"{_mode}, {broadphase}: merging 50 chunks (5,550 colliders, 500 sleeping bodies) into a 6,000-collider cluster, {(simulated - before).magnitude:0} m in simulation space: the pass {merge:0.00} ms; {awake} bodies awake after it; " +
                                      $"the first step after {step:0.00} ms, the second {second:0.00} ms (before the merge {stepBefore:0.00} ms); chunks moved {moved * 1000:0.000} mm in the frame");
                Assert.AreEqual(0, awake, "no sleeper woke");
                Assert.That(moved, Is.LessThan(1e-3));
            }
            finally
            {
                foreach (var go in made) if (go != null) Object.DestroyImmediate(go);
                PhysicsFrames.PassOver(frame);
                PhysicsFrames.PassOver(frame);
            }
        }
    }
}
