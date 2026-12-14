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
    /// The measure for NEB-519: what a client pays each rendered frame to move a large physics frame for drawing and
    /// back for simulation, with members as a game has them (deep hierarchies, renderers and colliders under each), a
    /// camera that really renders, and a prediction step each frame. FrameRenderCostTests (NEB-509) used flat members and
    /// read the writes alone; what a write costs is what it dirties below it. Each configuration runs the same scene, and
    /// a cost is the difference in the whole frame's time with a move on and off. Measures only; numbers go to the test's
    /// output tagged <c>[draw-cost]</c>.
    /// </summary>
    [Category("Conformance")]
    [Category("Measure")]
    [Explicit("A measure: run on its own")]
    public sealed class FrameDrawCostTests
    {
        private const string Scope = "system/draw-cost";
        private const float Cell = 32768f;
        private const float Omega = 8.5e-4f;
        private const float Dt = 1f / 60f;
        private const int Warmup = 30;
        private const int Frames = 200;

        private static readonly Vector3 ChunkLocal = new Vector3(0f, 117480f, 167760f);
        private static readonly Quaternion ChunkRotation = Quaternion.Euler(-55f, 0f, 0f);
        private static readonly Vector3 Axis = new Vector3(0.2f, 1f, 0.1f).normalized;
        /// <summary>Where the pawn stands in the scene, as a scope's origin cells leave it: 3 km out, so the scene render origin moves.</summary>
        private static readonly Vector3 PawnScene = new Vector3(2900f, 0f, 1200f);

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private RuntimeGrid _grid;
        private Container _home;
        private Vector3 _homeAt;
        private NetworkIdentity _planet;
        private Mesh _cube;
        private Material _material;
        private RenderTexture _target;
        private readonly List<GameObject> _objects = new List<GameObject>();

        private ConformanceMesh.Worker W1 => _mesh[0];
        private PhysicsFrame PlanetFrame => _planet.Carried.Frame;

        [SetUp]
        public void SetUp()
        {
            ClientScene.ResetForNewSession();
            ClientScene.TestDeltaTime = Dt;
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
            _homeAt = _home.transform.position;

            var primitive = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _cube = primitive.GetComponent<MeshFilter>().sharedMesh;
            Object.DestroyImmediate(primitive);
            _material = new Material(Shader.Find("Standard"));
            _target = new RenderTexture(1280, 720, 24);
        }

        [TearDown]
        public void TearDown()
        {
            SceneRenderOrigin.Enabled = true;
            PhysicsFrames.EndSimulation();
            ClientScene.ForceFolded = true;
            if (NebulaRuntime.IsClient) PhysicsFrames.PoseForRender();
            ClientScene.ResetForNewSession();
            PhysicsFrames.RenderAnchor = null;
            PhysicsFrames.ContentAnchor = null;
            PhysicsFrames.EndDrawing();
            PhysicsFrames.RemoveDrawHooks();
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
            Object.DestroyImmediate(_material);
            _target.Release();
            Object.DestroyImmediate(_target);
            PhysicsFrames.DrainPool();
            PhysicsFrames.SceneFactory = null;
            PhysicsFrames.SceneDisposer = null;
        }

        private static Quaternion Turn(int frame) => Quaternion.AngleAxis(23.4f + Omega * Mathf.Rad2Deg * frame * Dt, Axis);

        private int _transforms, _renderers, _colliders;

        /// <summary>
        /// <paramref name="members"/> chunks of a town on a square 64 m apart in the planet's frame, each as a game's: six
        /// buildings of ten parts of ten pieces (667 transforms), a renderer on every fourth piece and a collider on every
        /// ninth. Returns the one nearest the middle.
        /// </summary>
        private Transform Town(int members)
        {
            var frame = PlanetFrame;
            _transforms = _renderers = _colliders = 0;
            int side = Mathf.CeilToInt(Mathf.Sqrt(members));
            var random = new System.Random(519);
            Transform middle = null;
            for (int i = 0; i < members; i++)
            {
                int x = i % side - side / 2, z = i / side - side / 2;
                var chunk = new GameObject("chunk").transform;
                _objects.Add(chunk.gameObject);
                frame.Attach(chunk, Double3.From(ChunkLocal) + PhysicsFrames.Rotate(ChunkRotation, new Double3(x * 64.0, 0.0, z * 64.0)), ChunkRotation);
                _transforms++;
                var floor = new GameObject("floor");
                floor.transform.SetParent(chunk, false);
                floor.AddComponent<BoxCollider>().size = new Vector3(64f, 1f, 64f);
                _transforms++;
                _colliders++;
                int piece = 0;
                for (int b = 0; b < 6; b++)
                {
                    var building = new GameObject("building").transform;
                    building.SetParent(chunk, false);
                    building.localPosition = new Vector3((float)random.NextDouble() * 56f - 28f, 0f, (float)random.NextDouble() * 56f - 28f);
                    _transforms++;
                    for (int p = 0; p < 10; p++)
                    {
                        var part = new GameObject("part").transform;
                        part.SetParent(building, false);
                        part.localPosition = new Vector3((float)random.NextDouble() * 8f - 4f, p * 0.6f, (float)random.NextDouble() * 8f - 4f);
                        _transforms++;
                        for (int l = 0; l < 10; l++, piece++)
                        {
                            var leaf = new GameObject("piece");
                            leaf.transform.SetParent(part, false);
                            leaf.transform.localPosition = new Vector3((float)random.NextDouble() * 2f - 1f, (float)random.NextDouble(), (float)random.NextDouble() * 2f - 1f);
                            leaf.transform.localScale = Vector3.one * 0.4f;
                            _transforms++;
                            if (piece % 4 == 0)
                            {
                                leaf.AddComponent<MeshFilter>().sharedMesh = _cube;
                                leaf.AddComponent<MeshRenderer>().sharedMaterial = _material;
                                _renderers++;
                            }
                            if (piece % 9 == 0)
                            {
                                leaf.AddComponent<BoxCollider>();
                                _colliders++;
                            }
                        }
                    }
                }
                if (x == 0 && z == 0) middle = chunk;
            }
            return middle;
        }

        private static readonly List<Transform> Scratch = new List<Transform>();

        /// <summary>Clear the changed flag of the frame's pivot and every transform under its root.</summary>
        private static void MarkClean(PhysicsFrame frame)
        {
            Scratch.Clear();
            frame.Cluster.Root.GetComponentsInChildren(true, Scratch);
            for (int i = 0; i < Scratch.Count; i++) Scratch[i].hasChanged = false;
            if (frame.Pivot != null) frame.Pivot.hasChanged = false;
            Scratch.Clear();
        }

        /// <summary>How many transforms under the frame's root (the pivot counted) changed since <see cref="MarkClean"/>, the pawn's own left out.</summary>
        private static int CountDirtied(PhysicsFrame frame, Transform pawn)
        {
            Scratch.Clear();
            frame.Cluster.Root.GetComponentsInChildren(true, Scratch);
            int n = 0;
            for (int i = 0; i < Scratch.Count; i++)
                if (Scratch[i].hasChanged && Scratch[i] != pawn && !Scratch[i].IsChildOf(pawn)) n++;
            if (frame.Pivot != null && frame.Pivot.hasChanged) n++;
            Scratch.Clear();
            return n;
        }

        private static double Median(List<double> v)
        {
            var s = new List<double>(v);
            s.Sort();
            return s.Count == 0 ? 0 : s[s.Count / 2];
        }

        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        private struct Mode
        {
            public string Name;
            public bool SimulationPose;   // the pivot to the identity for the prediction step and back
            public bool SceneOrigin;      // SceneRenderOrigin moves the scene roots while drawing
            public bool Turning;          // the planet turns: its drawn pose changes every frame
            public bool Held;             // the client holds the frame (D31) rather than folding (forced for the others)
        }

        private struct Result
        {
            public double Frame, Step, Pose, Render, Sync;
        }

        /// <summary>
        /// The client's frames in a town of <paramref name="scale"/> x 25 members: each frame one prediction step of the
        /// pawn (in the simulation pose when the mode says so, held, as <see cref="PhysicsFrames.HoldThroughFixedSteps"/>),
        /// the frames posed for drawing, the camera placed behind the pawn and rendered (the draw hooks run as Unity calls
        /// them), and the physics sync that a query after drawing would pay. Then origin shifts timed on their own.
        /// </summary>
        [TestCase(1)]
        [TestCase(4)]
        public void AClientFrameInATownOfDeepMembers(int scale)
        {
            var middle = Town(25 * scale);
            var pawn = new GameObject("pawn").transform;
            _objects.Add(pawn.gameObject);
            pawn.SetParent(middle, false);
            pawn.localPosition = new Vector3(3.25f, 0.9f, -6.5f);
            var cameraObject = new GameObject("player-camera");
            _objects.Add(cameraObject);
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled = false;
            camera.targetTexture = _target;
            camera.farClipPlane = 5000f;
            camera.scene = PlanetFrame.Cluster.Scene;

            NebulaRuntime.IsServer = false;
            NebulaRuntime.IsClient = true;
            Assume.That(PhysicsFrames.RendersFrames);
            PhysicsFrames.InstallDrawHooks();
            PhysicsFrames.ContentAnchor = pawn;
            var box = _planet.Carried;
            var frame = PlanetFrame;

            var modes = new[]
            {
                new Mode { Name = "today (sim pose, scene origin, turning)", SimulationPose = true, SceneOrigin = true, Turning = true },
                new Mode { Name = "today, planet still", SimulationPose = true, SceneOrigin = true, Turning = false },
                new Mode { Name = "no sim pose, scene origin, still", SimulationPose = false, SceneOrigin = true, Turning = false },
                new Mode { Name = "sim pose, no scene origin, still", SimulationPose = true, SceneOrigin = false, Turning = false },
                new Mode { Name = "nothing moves (held, still)", SimulationPose = false, SceneOrigin = false, Turning = false },
                new Mode { Name = "held, turning (pivot written once a frame)", SimulationPose = false, SceneOrigin = false, Turning = true },
                // D31 as built: the client holds the planet's frame; the prediction step and the scene origin run as a client runs them.
                new Mode { Name = "D31 held, still", SimulationPose = true, SceneOrigin = true, Turning = false, Held = true },
                new Mode { Name = "D31 held, turning", SimulationPose = true, SceneOrigin = true, Turning = true, Held = true },
            };
            var dirtied = new Dictionary<string, int>();
            var results = new Dictionary<string, Result>();
            var walk = new Vector3(1.5f, 0f, 0.4f) * Dt;
            int f = 0;
            foreach (var mode in modes)
            {
                SceneRenderOrigin.Enabled = mode.SceneOrigin;
                ClientScene.ForceFolded = !mode.Held;
                var frameMs = new List<double>();
                var step = new List<double>();
                var pose = new List<double>();
                var render = new List<double>();
                var sync = new List<double>();
                // The planet's centre where the pawn stands 3 km from Unity's origin, as a scope's origin leaves it.
                for (int i = 0; i < Warmup + Frames; i++, f++)
                {
                    var turn = Turn(mode.Turning ? f : 0);
                    var pawnFrame = PhysicsFrames.LocalIn(pawn, frame.Cluster.Root) + frame.Cluster.MemberOrigin;
                    // Written as the client's interpolation writes a replica: under its chunk, in the scope's space.
                    if (i == 0 || mode.Turning)
                        _planet.transform.SetLocalPositionAndRotation((Double3.From(PawnScene) - PhysicsFrames.Rotate(turn, pawnFrame) - Double3.From(_homeAt)).ToVector3(), turn);
                    if (i == Warmup + Frames - 1) MarkClean(frame);
                    long t0 = Stopwatch.GetTimestamp();
                    // FixedUpdate: one prediction step, the frame held at its simulation pose until drawing.
                    if (mode.SimulationPose) PhysicsFrames.BeginSimulation(box, pawn);
                    pawn.localPosition += walk;
                    if (mode.SimulationPose) PhysicsFrames.EndSimulation(true);
                    else Physics.SyncTransforms();
                    long t1 = Stopwatch.GetTimestamp();
                    // Update/LateUpdate: the frames posed for drawing, the camera behind the pawn.
                    PhysicsFrames.PoseForRender();
                    camera.transform.SetPositionAndRotation(pawn.position + pawn.rotation * new Vector3(0f, 1.7f, -3f), pawn.rotation);
                    long t2 = Stopwatch.GetTimestamp();
                    camera.Render();
                    long t3 = Stopwatch.GetTimestamp();
                    // A query after drawing (the next frame's crosshair ray, the next step).
                    Physics.SyncTransforms();
                    long t4 = Stopwatch.GetTimestamp();
                    if (i == Warmup + Frames - 1) dirtied[mode.Name] = CountDirtied(frame, pawn);
                    if (i < Warmup) continue;
                    step.Add(Ms(t1 - t0));
                    pose.Add(Ms(t2 - t1));
                    render.Add(Ms(t3 - t2));
                    sync.Add(Ms(t4 - t3));
                    frameMs.Add(Ms(t4 - t0));
                }
                var r = new Result { Frame = Median(frameMs), Step = Median(step), Pose = Median(pose), Render = Median(render), Sync = Median(sync) };
                results[mode.Name] = r;
                TestContext.WriteLine($"[draw-cost] x{scale} {mode.Name}: frame {r.Frame:0.000} ms (step {r.Step:0.000}, pose {r.Pose:0.000}, render with hooks {r.Render:0.000}, sync after {r.Sync:0.000}); " +
                    $"{dirtied[mode.Name]} transform(s) under the frame's root changed in the last frame; path {(ClientScene.Holding ? "held" : "folded: " + ClientScene.Reason)}");
                if (mode.Held) Assert.IsTrue(ClientScene.Holding, $"{mode.Name}: the client holds the planet ({ClientScene.Reason})");
            }

            // Origin shifts on their own, as the client makes them: every member posed again, one sync.
            SceneRenderOrigin.Enabled = true;
            var shifts = new List<double>();
            for (int k = 0; k < 10; k++)
            {
                var to = frame.Origin + new Double3(k % 2 == 0 ? 1024.0 : -1024.0, 0.0, 0.0);
                long h0 = Stopwatch.GetTimestamp();
                PhysicsFrames.ShiftOrigin(frame, to);
                Physics.SyncTransforms();
                camera.Render();
                long h1 = Stopwatch.GetTimestamp();
                shifts.Add(Ms(h1 - h0));
            }
            ClientScene.ForceFolded = true;
            var held = results["nothing moves (held, still)"].Frame;
            TestContext.WriteLine($"[draw-cost] x{scale}: {25 * scale} members, {_transforms} transforms, {_renderers} renderers, {_colliders} colliders. " +
                $"Against nothing moving ({held:0.000} ms): today {results["today (sim pose, scene origin, turning)"].Frame - held:+0.000;-0.000} ms, " +
                $"today still {results["today, planet still"].Frame - held:+0.000;-0.000}, the sim pose alone {results["sim pose, no scene origin, still"].Frame - held:+0.000;-0.000}, " +
                $"the scene origin alone {results["no sim pose, scene origin, still"].Frame - held:+0.000;-0.000}, a turning pivot alone {results["held, turning (pivot written once a frame)"].Frame - held:+0.000;-0.000}; " +
                $"one origin shift with its render {Median(shifts):0.000} ms (a render alone {held - results["nothing moves (held, still)"].Step - results["nothing moves (held, still)"].Pose - results["nothing moves (held, still)"].Sync:0.000} ms)");
            TestContext.WriteLine($"[draw-cost] x{scale} D31 as built against nothing moving: held still {results["D31 held, still"].Frame - held:+0.000;-0.000} ms, held turning {results["D31 held, turning"].Frame - held:+0.000;-0.000} ms; " +
                $"against today {results["D31 held, turning"].Frame - results["today (sim pose, scene origin, turning)"].Frame:+0.000;-0.000} ms. Changed under the root in a frame: today {dirtied["today (sim pose, scene origin, turning)"]}, D31 still {dirtied["D31 held, still"]}, D31 turning {dirtied["D31 held, turning"]} (the pawn's own excluded)");
            Debug.Log($"[draw-cost] x{scale} done");
        }
    }
}
