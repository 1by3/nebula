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
    /// The measure for NEB-509 (<c>docs/frame-clusters.md</c> §8i): what a client pays, each rendered frame, to draw a
    /// large physics frame. A planet's frame with a few hundred to a few thousand members (chunks of ground, each with a
    /// collider and a few children), turning, with the pawn 205 km from its centre walking on it; every frame the client
    /// poses its frames, runs one prediction step in the planet's frame, and its cameras draw (the draw hooks, called as
    /// a camera would call them). Reports, per frame, the time of each part, the physics sync that follows drawing, and
    /// what is allocated; and the time of a frame in which the frame's origin moves. Measures only: it asserts nothing
    /// about time. Run it on its own; the numbers go to the test's output, each line tagged <c>[render-cost]</c>.
    /// </summary>
    [Category("Conformance")]
    [Category("Measure")]
    public sealed class FrameRenderCostTests
    {
        private const string Scope = "system/render-cost";
        private const float Cell = 32768f;
        private const float Omega = 8.5e-4f;
        private const float Dt = 1f / 60f;
        private const int Warmup = 30;
        private const int Frames = 300;

        private static readonly Vector3 ChunkLocal = new Vector3(0f, 117480f, 167760f);
        private static readonly Quaternion ChunkRotation = Quaternion.Euler(-55f, 0f, 0f);
        private static readonly Vector3 Axis = new Vector3(0.2f, 1f, 0.1f).normalized;

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private RuntimeGrid _grid;
        private Container _home;
        private NetworkIdentity _planet;
        private readonly List<GameObject> _objects = new List<GameObject>();

        private ConformanceMesh.Worker W1 => _mesh[0];
        private PhysicsFrame PlanetFrame => _planet.Carried.Frame;

        [SetUp]
        public void SetUp()
        {
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            _definition = ScriptableObject.CreateInstance<WorldDefinition>();
            _definition.CellSize = Vector3.one * Cell;
            NebulaWorld.LoadRuntime(_definition);
            _mesh = new ConformanceMesh(1);
            _grid = new RuntimeGrid(Vector3.one * Cell, planar: false, scopeKey: Scope);
            NebulaChunks.Activate(_grid, NebulaRoles.Worker, true, null);

            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "planet";
            box.Size = Vector3.one * 500_000f;
            box.OwnPhysicsFrame = true;
            planet.AddComponent<NetworkTransform>();
            var planetPrefab = _mesh.RegisterPrefab(planet);

            _home = ContainerRegistry.RegisterRuntime(_grid.IdOf(Vector3Int.zero), _grid.BoundsOf(Vector3Int.zero), new InstanceContainerInfo
            {
                InstanceId = _grid.InstanceId,
                ScopeKey = _grid.ScopeKey,
                PartId = ChunkKeys.PartId(Vector3Int.zero),
            });
            ContainerRegistry.ApplyLease(_home.ContainerId, W1.Id, W1.Index, 1);
            _planet = W1.SpawnServerDriven(planetPrefab, _home, _home.transform.position, Quaternion.identity);
            Assume.That(PlanetFrame, Is.Not.Null, "the planet has its frame");
        }

        [TearDown]
        public void TearDown()
        {
            PhysicsFrames.EndSimulation();
            PhysicsFrames.RenderAnchor = null;
            PhysicsFrames.ContentAnchor = null;
            PhysicsFrames.EndDrawing();
            SceneRenderOrigin.ResetForNewSession();
            NebulaRuntime.IsClient = false;
            NebulaRuntime.IsServer = true;
            foreach (var go in _objects) if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
            _mesh.Dispose();
            NebulaChunks.ResetForNewSession();
            foreach (var c in new List<Container>(ContainerRegistry.Runtime)) if (c != null) Object.DestroyImmediate(c.gameObject);
            ContainerRegistry.PruneRuntime(new HashSet<ulong>());
            ContainerRegistry.RuntimeBoundsInFrame = null;
            ContainerRegistry.Rebuild();
            NebulaWorld.Unload();
            Object.DestroyImmediate(_definition);
            PhysicsFrames.DrainPool();
            PhysicsFrames.SceneFactory = null;
            PhysicsFrames.SceneDisposer = null;
        }

        private static Quaternion Turn(int frame) => Quaternion.AngleAxis(23.4f + Omega * Mathf.Rad2Deg * frame * Dt, Axis);

        /// <summary>
        /// <paramref name="count"/> chunks of ground on a square about <see cref="ChunkLocal"/>, 64 m apart, in the planet's
        /// frame, each with a collider and three children; returns the one nearest the middle.
        /// </summary>
        private Transform Ground(int count)
        {
            var frame = PlanetFrame;
            int side = Mathf.CeilToInt(Mathf.Sqrt(count));
            Transform middle = null;
            for (int i = 0; i < count; i++)
            {
                int x = i % side - side / 2, z = i / side - side / 2;
                var chunk = new GameObject("chunk").transform;
                _objects.Add(chunk.gameObject);
                frame.Attach(chunk, Double3.From(ChunkLocal) + PhysicsFrames.Rotate(ChunkRotation, new Double3(x * 64.0, 0.0, z * 64.0)), ChunkRotation);
                var floor = new GameObject("floor");
                floor.transform.SetParent(chunk, false);
                floor.AddComponent<BoxCollider>().size = new Vector3(64f, 1f, 64f);
                for (int k = 0; k < 3; k++) new GameObject("prop").transform.SetParent(chunk, false);
                if (x == 0 && z == 0) middle = chunk;
            }
            return middle;
        }

        private static double Median(List<double> v)
        {
            v.Sort();
            return v.Count == 0 ? 0 : v[v.Count / 2];
        }

        private static double Mean(List<double> v)
        {
            double s = 0;
            foreach (var x in v) s += x;
            return v.Count == 0 ? 0 : s / v.Count;
        }

        private static double Len(Double3 v) => Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);

        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        /// <summary>
        /// The client's frame in a planet's frame of <paramref name="count"/> members: pose, one prediction step, draw,
        /// sync. Then the pawn moved 3 km along the ground in one frame, so the frame's origin (render or member) moves,
        /// and that frame timed on its own; then ten origin shifts timed on their own.
        /// </summary>
        [TestCase(300)]
        [TestCase(1000)]
        [TestCase(3000)]
        public void AClientFrameInALargePhysicsFrame(int count)
        {
            var middle = Ground(count);
            var pawn = new GameObject("pawn").transform;
            _objects.Add(pawn.gameObject);
            pawn.SetParent(middle, false);
            pawn.localPosition = new Vector3(3.25f, 0.9f, -6.5f);
            var cameraObject = new GameObject("player-camera");
            _objects.Add(cameraObject);
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled = false; // nothing draws in a test: the hooks are called as a camera calls them
            var cameras = new List<Camera> { camera };

            NebulaRuntime.IsServer = false;
            NebulaRuntime.IsClient = true;
            Assume.That(PhysicsFrames.RendersFrames);
            PhysicsFrames.ContentAnchor = pawn;
            var box = _planet.Carried;
            var frame = PlanetFrame;
            // The planet's centre where the pawn starts near Unity's origin, as the scope's origin keeps it.
            _planet.transform.SetPositionAndRotation(-(Turn(0) * ChunkLocal), Turn(0));

            var pose = new List<double>();
            var predict = new List<double>();
            var begin = new List<double>();
            var end = new List<double>();
            var sync = new List<double>();
            var total = new List<double>();
            long allocated = 0;
            var walk = new Vector3(1.5f, 0f, 0.4f) * Dt;
            var w = new Stopwatch();
            for (int i = 0; i < Warmup + Frames; i++)
            {
                _planet.transform.rotation = Turn(i);
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                PhysicsFrames.PoseForRender();
                camera.transform.position = pawn.position + pawn.rotation * new Vector3(0f, 1.7f, -3f);
                long t1 = Stopwatch.GetTimestamp();
                PhysicsFrames.BeginSimulation(box, pawn);
                pawn.localPosition += walk;
                PhysicsFrames.EndSimulation();
                long t2 = Stopwatch.GetTimestamp();
                PhysicsFrames.BeginDrawing(cameras);
                long t3 = Stopwatch.GetTimestamp();
                PhysicsFrames.EndDrawing();
                long t4 = Stopwatch.GetTimestamp();
                Physics.SyncTransforms();
                long t5 = Stopwatch.GetTimestamp();
                long after = GC.GetAllocatedBytesForCurrentThread();
                if (i < Warmup) continue;
                pose.Add(Ms(t1 - t0));
                predict.Add(Ms(t2 - t1));
                begin.Add(Ms(t3 - t2));
                end.Add(Ms(t4 - t3));
                sync.Add(Ms(t5 - t4));
                total.Add(Ms(t5 - t0));
                allocated += after - bytes;
            }

            // One frame in which the pawn has gone 3 km along the ground: the frame's origin follows it.
            var renderOrigin = frame.RenderOrigin;
            var origin = frame.Origin;
            pawn.localPosition += new Vector3(3000f, 0f, 0f);
            _planet.transform.rotation = Turn(Warmup + Frames);
            long s0 = Stopwatch.GetTimestamp();
            PhysicsFrames.PoseForRender();
            PhysicsFrames.BeginSimulation(box, pawn);
            PhysicsFrames.EndSimulation();
            PhysicsFrames.BeginDrawing(cameras);
            PhysicsFrames.EndDrawing();
            Physics.SyncTransforms();
            long s1 = Stopwatch.GetTimestamp();
            float renderMoved = Vector3.Distance(renderOrigin, frame.RenderOrigin);
            var moved = frame.Origin - origin;

            // One origin shift on its own, as the client makes it: every member posed again, one sync. Ten, alternating.
            var shifts = new List<double>();
            for (int k = 0; k < 10; k++)
            {
                var to = frame.Origin + new Double3(k % 2 == 0 ? 1024.0 : -1024.0, 0.0, 0.0);
                long h0 = Stopwatch.GetTimestamp();
                PhysicsFrames.ShiftOrigin(frame, to);
                long h1 = Stopwatch.GetTimestamp();
                shifts.Add(Ms(h1 - h0));
            }

            string line(string name, List<double> v) => $"{name} median {Median(new List<double>(v)):0.0000} ms, mean {Mean(v):0.0000} ms";
            TestContext.WriteLine($"[render-cost] {count} members, {Frames} frames: " +
                $"{line("pose", pose)}; {line("predict", predict)}; {line("draw begin", begin)}; {line("draw end", end)}; " +
                $"{line("sync after drawing", sync)}; {line("total", total)}; allocated {allocated / (double)Frames:0} B/frame; " +
                $"origin-move frame {Ms(s1 - s0):0.000} ms (render origin moved {renderMoved:0} m, origin {Len(moved):0} m); one shift {line("", shifts)}");
            Debug.Log($"[render-cost] {count}: total median {Median(new List<double>(total)):0.0000} ms");
        }
    }
}
