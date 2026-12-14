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
    /// Conformance scenario 49 (<c>docs/container-tree.md</c> D11, D19, D25; <c>docs/frame-clusters.md</c> D29): how a
    /// client draws a large physics frame that turns, and how a scope's origin shift reaches what stands in a frame.
    /// <list type="bullet">
    /// <item>A scope's origin shift on a client poses the frames again at once, so an origin rule run later in the same
    /// frame reads what stands in a frame where the shift put it, and never shifts back.</item>
    /// <item>A scope's shift leaves the simulation history of what stands in a frame alone: it belongs to the frame's own
    /// origin.</item>
    /// <item>A frame whose content is drawn far from its own origin (a planet's ground, 205 km from its centre) is held
    /// about an origin near the camera, its members carrying it as a worker's do (D29), so the ground holds still against
    /// the camera to well under a millimetre while the planet turns; the frame's world pose is unchanged, prediction runs
    /// in the worker's own layout, a frame inside it (a ship on the planet) is drawn through it, nothing under a frame
    /// moves while cameras draw, and nothing tears or jumps as the origin follows the camera.</item>
    /// </list>
    /// Tier B (<see cref="ConformanceMesh"/>, one worker); the client half switches the process to a rendering client, as
    /// the other client scenarios do.
    /// </summary>
    [Category("Conformance")]
    public sealed class ConformanceFrameRenderOriginTests
    {
        private const string Scope = "system/render-origin";
        private const float Cell = 32768f;
        /// <summary>A slow planet's turn: about two hours a revolution.</summary>
        private const float Omega = 8.5e-4f;
        private const float Dt = 1f / 60f;
        private const int Frames = 1000;

        /// <summary>A chunk of the planet's ground 204.8 km from its centre, tilted as a sphere's are.</summary>
        private static readonly Vector3 ChunkLocal = new Vector3(0f, 117480f, 167760f);
        private static readonly Quaternion ChunkRotation = Quaternion.Euler(-55f, 0f, 0f);
        private static readonly Vector3 Axis = new Vector3(0.2f, 1f, 0.1f).normalized;

        private ConformanceMesh _mesh;
        private WorldDefinition _definition;
        private RuntimeGrid _grid;
        private Container _home;
        private ushort _planetPrefab, _shipPrefab, _thingPrefab;
        private NetworkIdentity _planet;
        private int _historyWindow;
        private readonly List<GameObject> _objects = new List<GameObject>();

        private ConformanceMesh.Worker W1 => _mesh[0];
        private PhysicsFrame PlanetFrame => _planet.Carried.Frame;

        [SetUp]
        public void SetUp()
        {
            PhysicsFrames.ForgetFollowHold();
            // The folded model (D29), which a client keeps as its fallback where no frame can be held (D31): scenario 91
            // covers the held frame.
            ClientScene.ResetForNewSession();
            ClientScene.ForceFolded = true;
            PhysicsFrames.SceneFactory = () => EditorSceneManager.NewPreviewScene();
            PhysicsFrames.SceneDisposer = s => EditorSceneManager.ClosePreviewScene(s);
            _definition = ScriptableObject.CreateInstance<WorldDefinition>();
            _definition.CellSize = Vector3.one * Cell;
            NebulaWorld.LoadRuntime(_definition);
            _mesh = new ConformanceMesh(1);
            _grid = new RuntimeGrid(Vector3.one * Cell, planar: false, scopeKey: Scope);
            NebulaChunks.Activate(_grid, NebulaRoles.Worker, true, null);
            _historyWindow = StateHistory.WindowTicks;
            StateHistory.WindowTicks = 8;

            var planet = new GameObject("planet-prefab");
            planet.AddComponent<NetworkIdentity>();
            var box = planet.AddComponent<Container>();
            box.ContainerId = "planet";
            box.Size = Vector3.one * 500_000f;
            box.OwnPhysicsFrame = true;
            planet.AddComponent<NetworkTransform>();
            _planetPrefab = _mesh.RegisterPrefab(planet);

            var ship = new GameObject("ship-prefab");
            ship.AddComponent<NetworkIdentity>();
            var shipBox = ship.AddComponent<Container>();
            shipBox.ContainerId = "ship";
            shipBox.Size = new Vector3(10f, 6f, 20f);
            shipBox.Center = new Vector3(0f, 3f, 0f);
            shipBox.OwnPhysicsFrame = true;
            ship.AddComponent<NetworkTransform>();
            var floor = new GameObject("floor");
            floor.transform.SetParent(ship.transform, false);
            floor.AddComponent<BoxCollider>().size = new Vector3(10f, 0.2f, 20f);
            _shipPrefab = _mesh.RegisterPrefab(ship);

            var thing = new GameObject("thing-prefab");
            thing.AddComponent<NetworkIdentity>();
            _thingPrefab = _mesh.RegisterPrefab(thing);

            _home = Chunk(Vector3Int.zero);
            _planet = W1.SpawnServerDriven(_planetPrefab, _home, _home.transform.position, Quaternion.identity);
            Assume.That(_planet.Carried, Is.Not.Null);
            Assume.That(PlanetFrame, Is.Not.Null, "the planet has its frame");
        }

        [TearDown]
        public void TearDown()
        {
            PhysicsFrames.EndSimulation();
            PhysicsFrames.ForgetFollowHold();
            ClientScene.ResetForNewSession();
            PhysicsFrames.RenderAnchor = null;
            PhysicsFrames.ContentAnchor = null;
            PhysicsFrames.EndDrawing();
            SceneRenderOrigin.ResetForNewSession();
            SceneRenderOrigin.Enabled = true;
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
            StateHistory.WindowTicks = _historyWindow;
        }

        // ------------------------------------------------------------------------------------ helpers

        /// <summary>One chunk of the scoped grid, registered from the lease row the control plane would have written.</summary>
        private Container Chunk(Vector3Int coord)
        {
            var container = ContainerRegistry.RegisterRuntime(_grid.IdOf(coord), _grid.BoundsOf(coord), new InstanceContainerInfo
            {
                InstanceId = _grid.InstanceId,
                ScopeKey = _grid.ScopeKey,
                PartId = ChunkKeys.PartId(coord),
            });
            ContainerRegistry.ApplyLease(container.ContainerId, W1.Id, W1.Index, 1);
            return container;
        }

        /// <summary>An entity spawned in <paramref name="box"/>'s frame at the frame-local pose given.</summary>
        private NetworkIdentity SpawnInFrame(ushort prefab, Container box, Vector3 local, Quaternion rotation)
        {
            NetworkIdentity e = null;
            W1.Act(() =>
            {
                e = NetworkPrefabs.Instantiate(prefab, Vector3.zero, Quaternion.identity, box.ContentRoot);
                e.transform.SetLocalPositionAndRotation(local, rotation);
                W1.Instance.SpawnServerDriven(e, box);
            });
            Assume.That(e.Container, Is.SameAs(box));
            if (e.transform.parent == box.ContentRoot) e.transform.SetLocalPositionAndRotation(local, rotation);
            return e;
        }

        /// <summary>A plain object (ground, a rock) under <paramref name="parent"/> at a local pose.</summary>
        private Transform Under(Transform parent, string name, Vector3 local, Quaternion rotation)
        {
            var go = new GameObject(name);
            _objects.Add(go);
            go.transform.SetParent(parent, false);
            go.transform.SetLocalPositionAndRotation(local, rotation);
            return go.transform;
        }

        /// <summary>
        /// A plain object (a chunk of ground, a rock) standing directly in <paramref name="frame"/> at a frame-local pose,
        /// put there as a game puts content into a frame (<see cref="PhysicsFrame.Attach(Transform, Double3, Quaternion)"/>):
        /// the root's children carry the frame's origin, on a worker and on a client (<c>docs/frame-clusters.md</c> D29).
        /// </summary>
        private Transform InFrame(PhysicsFrame frame, string name, Vector3 local, Quaternion rotation)
        {
            var go = new GameObject(name);
            _objects.Add(go);
            frame.Attach(go.transform, Double3.From(local), rotation);
            return go.transform;
        }

        private static float Length(Double3 v) => (float)System.Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);

        private Quaternion Turn(int frame) => Quaternion.AngleAxis(23.4f + Omega * Mathf.Rad2Deg * frame * Dt, Axis);

        private static void AsClient()
        {
            NebulaRuntime.IsServer = false;
            NebulaRuntime.IsClient = true;
            Assume.That(PhysicsFrames.RendersFrames);
        }

        // ------------------------------------------------------------------------------------ origin shifts

        /// <summary>
        /// A pawn standing in a framed planet's frame, 205 km from its centre, on a client. Each frame a game's own origin
        /// rule moves the scope's origin to the pawn's chunk, then Nebula's <c>KeepOriginNear</c> runs, then the client
        /// poses its frames, as <c>NebulaClient</c> does at the end of its update. The shift poses the frames at once, so
        /// <c>KeepOriginNear</c> finds the pawn next to the origin and never moves it back: before, it read the pawn a
        /// whole shift away and the origin flipped about 1,000 km each way every frame.
        /// </summary>
        [Test]
        public void AScopeShiftMovesWhatStandsInAFrameAtOnce()
        {
            var pawn = SpawnInFrame(_thingPrefab, _planet.Carried, ChunkLocal + new Vector3(3.2f, -4.7f, -2.2f), Quaternion.identity);
            AsClient();
            PhysicsFrames.RenderAnchor = pawn.transform;
            _planet.transform.rotation = Turn(0);
            PhysicsFrames.PoseForRender();
            Assume.That(pawn.transform.position.magnitude, Is.GreaterThan(4f * Cell), "the pawn starts far from the origin");

            int gameShifts = 0, ruleShifts = 0;
            string firstRuleShift = null;
            for (int i = 0; i < Frames; i++)
            {
                _planet.transform.rotation = Turn(i);
                // The game's own rule, early in the frame: the origin goes to the pawn's chunk.
                var target = _grid.CoordOf(pawn);
                if (target != _grid.Frame.Cell)
                {
                    _grid.ShiftOrigin(target);
                    gameShifts++;
                }
                // Nebula's rule later in the same frame (NebulaChunkedWorld, before NebulaClient's render pose).
                int count = _grid.Frame.ShiftCount;
                var before = _grid.Frame.Cell;
                _grid.KeepOriginNear(pawn, 4);
                if (_grid.Frame.ShiftCount != count)
                {
                    ruleShifts++;
                    firstRuleShift ??= $"frame {i}: {before} to {_grid.Frame.Cell}, pawn at {pawn.transform.position}";
                    break; // a flipping origin runs away: stop at the first
                }
                PhysicsFrames.PoseForRender();
            }
            TestContext.WriteLine($"{Frames} frames: {gameShifts} shift(s) by the game's rule, {ruleShifts} by KeepOriginNear; origin {_grid.Frame.Cell}, pawn drawn at {pawn.transform.position}");
            Assert.AreEqual(0, ruleShifts, "KeepOriginNear never moved the origin back: " + firstRuleShift);
            Assert.That(gameShifts, Is.InRange(1, 3), "the game's rule moved it once, and again only as the turning planet carried the pawn on");
            Assert.That(pawn.transform.position.magnitude, Is.LessThan(2f * Cell), "the pawn is drawn next to the origin");
        }

        /// <summary>
        /// A worker: a scope's shift moves the history of what stands in the scope's own space, and leaves alone the history
        /// of what stands in a physics frame, which belongs to the frame's own origin (D19).
        /// </summary>
        [Test]
        public void AScopeShiftLeavesTheHistoryOfWhatStandsInAFrameAlone()
        {
            var pawn = SpawnInFrame(_thingPrefab, _planet.Carried, new Vector3(10f, 2f, 20f), Quaternion.identity);
            var rock = W1.SpawnServerDriven(_thingPrefab, _home, _home.transform.position + new Vector3(5f, 0f, 5f), Quaternion.identity);
            W1.Act(() =>
            {
                pawn.RecordAuthoritativeState(1);
                rock.RecordAuthoritativeState(1);
            });
            Assume.That(pawn.StateAt(1).Available && rock.StateAt(1).Available);
            var pawnRecorded = pawn.StateAt(1).Position;
            var pawnAt = pawn.transform.position;
            var rockRecorded = rock.StateAt(1).Position;
            var rockAt = rock.transform.position;

            _grid.ShiftOrigin(new Vector3Int(3, 0, -2));

            var delta = rock.transform.position - rockAt;
            Assume.That(delta.magnitude, Is.GreaterThan(Cell), "the rock moved with its chunk");
            Assert.That(Vector3.Distance(rockRecorded + delta, rock.StateAt(1).Position), Is.LessThan(0.01f), "the rock's history moved with it");
            Assert.AreEqual(pawnAt, pawn.transform.position, "the pawn's simulation pose is the frame's, which did not move");
            Assert.AreEqual(pawnRecorded, pawn.StateAt(1).Position, "and so is its history");
        }

        // ------------------------------------------------------------------------------------ render origin

        /// <summary>
        /// Run <see cref="Frames"/> frames of the planet turning with a camera riding the ground (placed through the frame's
        /// render pose, as a game places it), and return how far two points of ground near it, in two chunks, move against
        /// the camera beyond the planet's own turn: the worst over the run against where the first frame drew them, and the
        /// worst from one frame to the next. (Where a child 205 km out is drawn at all is rounded once, statically, where
        /// its offset is added to its chunk's in float; that is the float spacing of frame-local coordinates, D24, and does
        /// not move.)
        /// </summary>
        private float WorstAgainstTheCamera(out float worstStep)
        {
            var frame = PlanetFrame;
            var chunkA = InFrame(frame, "chunk-a", ChunkLocal, ChunkRotation);
            var chunkB = InFrame(frame, "chunk-b", ChunkLocal + new Vector3(0f, 270f, -380f), ChunkRotation * Quaternion.Euler(0.4f, 0f, 0f));
            var groundA = Under(chunkA, "ground-a", new Vector3(12.5f, 0.3f, -40.25f), Quaternion.identity);
            var groundB = Under(chunkB, "ground-b", new Vector3(-80.75f, 1.1f, 230.5f), Quaternion.identity);
            var camera = new GameObject("camera").transform;
            _objects.Add(camera.gameObject);
            PhysicsFrames.RenderAnchor = camera;
            var cameraLocal = frame.LocalOf(chunkA) + PhysicsFrames.Rotate(ChunkRotation, new Double3(3.25, 1.75, -6.5));
            // The planet's centre where its ground near the camera starts at Unity's origin, as the scope's origin keeps it.
            _planet.transform.SetPositionAndRotation(-(Turn(0) * cameraLocal.ToVector3()), Turn(0));
            camera.position = frame.LocalToRender(cameraLocal.ToVector3());
            var points = new[] { groundA, groundB };
            var first = new Double3[2];
            var last = new Vector3[2];
            float worst = 0f;
            worstStep = 0f;
            for (int i = 0; i < Frames; i++)
            {
                var turn = Turn(i);
                var unturn = Quaternion.Inverse(turn);
                _planet.transform.rotation = turn;
                PhysicsFrames.PoseForRender();
                camera.position = frame.LocalToRenderPrecise(cameraLocal).ToVector3();
                for (int p = 0; p < points.Length; p++)
                {
                    var shown = points[p].position - camera.position;
                    // The offset from the camera in the frame's own axes: it should never change.
                    var local = PhysicsFrames.Rotate(unturn, Double3.From(shown));
                    if (i == 0) first[p] = local;
                    worst = Mathf.Max(worst, Length(local - first[p]));
                    if (i > 0) worstStep = Mathf.Max(worstStep, Length(local - PhysicsFrames.Rotate(Quaternion.Inverse(Turn(i - 1)), Double3.From(last[p]))));
                    last[p] = shown;
                }
            }
            return worst;
        }

        /// <summary>
        /// Ground 205 km from a planet's centre, under a frame turning at about 8.5e-4 rad/s, against a camera standing on
        /// it, over 1,000 frames: drawn within a millimetre of where it belongs, every frame. Without the render origin
        /// the same ground rounds through the turn times 205 km in float, and shakes by centimetres.
        /// </summary>
        [Test]
        public void GroundFarOutOnATurningFrameHoldsStillAgainstTheCamera()
        {
            AsClient();
            float worst = WorstAgainstTheCamera(out float worstStep);
            var origin = PlanetFrame.RenderOrigin;
            PlanetFrame.UseRenderOrigin = false;
            float without = WorstAgainstTheCamera(out float withoutStep);
            TestContext.WriteLine($"{Frames} frames at {Omega} rad/s, 205 km out: worst drift against the camera {worst * 1000f:0.000} mm (frame to frame {worstStep * 1000f:0.000} mm) about render origin {origin}; without a render origin {without * 1000f:0.0} mm (frame to frame {withoutStep * 1000f:0.0} mm)");
            Assert.That(origin.magnitude, Is.GreaterThan(200_000f), "the frame was drawn about a render origin near the camera");
            Assert.That(worst, Is.LessThan(0.001f), "the ground holds within a millimetre against the camera over the run");
            Assert.That(worstStep, Is.LessThan(0.001f), "and it never moves a millimetre from one frame to the next");
            Assert.That(without, Is.GreaterThan(0.002f), "without the render origin the same ground shakes by millimetres or more");
            Assert.AreEqual(Vector3.zero, PlanetFrame.RenderOrigin, "turned off for the frame, it is not used");
        }

        /// <summary>
        /// Drawn about an origin C near the camera the frame's world pose is the carrier's: <see cref="PhysicsFrame.RenderPosition"/>
        /// and <see cref="PhysicsFrame.RenderRotation"/> exactly, the root drawn where C is (D29) to float precision, and
        /// the frame-local helpers agree with the carrier's transform. A frame near its own origin is drawn about it, and a
        /// worker's root is at the identity.
        /// </summary>
        [Test]
        public void TheFramesWorldPoseIsUnchanged()
        {
            var frame = PlanetFrame;
            var ground = InFrame(frame, "ground", ChunkLocal, ChunkRotation);
            Assert.AreEqual(Vector3.zero, frame.Root.position, "a worker's root at its simulation pose");

            AsClient();
            var camera = new GameObject("camera").transform;
            _objects.Add(camera.gameObject);
            PhysicsFrames.RenderAnchor = camera;
            _planet.transform.SetPositionAndRotation(new Vector3(-1250.5f, -117000f, -167500f), Turn(77));
            camera.position = _planet.transform.TransformPoint(ChunkLocal);
            PhysicsFrames.PoseForRender();

            var t = _planet.transform;
            Assert.That(frame.RenderOrigin.magnitude, Is.GreaterThan(200_000f), "a render origin is in use");
            Assert.IsTrue(frame.RenderPosition.Equals(t.position), "the render position is the carrier's, exactly");
            Assert.IsTrue(frame.RenderRotation.Equals(t.rotation), "the render rotation is the carrier's, exactly");
            Assert.AreEqual(t.lossyScale, frame.RenderScale);
            Assert.That(Quaternion.Angle(t.rotation, frame.Root.rotation), Is.LessThan(1e-3f), "the root's rotation is the carrier's");
            Assert.That(Vector3.Distance(frame.LocalToRender(frame.RenderOrigin), frame.Root.position), Is.LessThan(0.05f), "the root is drawn where the frame's origin is (D29), to float precision");
            Assert.IsTrue(frame.Root.localPosition.Equals(Vector3.zero), "the root at the identity under the pivot");
            Assert.IsTrue(ground.localPosition.Equals((Double3.From(ChunkLocal) - frame.Origin).ToVector3()), "the members carry the origin, as on a worker");
            Assert.That((frame.Root.lossyScale - Vector3.one).magnitude, Is.LessThan(1e-5f));
            Assert.That(Vector3.Distance(t.TransformPoint(ChunkLocal), ground.position), Is.LessThan(0.05f), "a child is where the carrier's pose puts it");
            Assert.That(Vector3.Distance(t.TransformPoint(ChunkLocal), frame.LocalToRender(ChunkLocal)), Is.LessThan(0.05f), "LocalToRender agrees with the carrier's transform");
            var back = frame.RenderToLocalPrecise(frame.LocalToRenderPrecise(Double3.From(ChunkLocal)));
            Assert.That(Length(back - ChunkLocal), Is.LessThan(1e-6f), "RenderToLocal undoes LocalToRender");
            Assert.That(Vector3.Distance(frame.RenderToLocal(ground.position), ChunkLocal), Is.LessThan(0.05f));
            Assert.That(Quaternion.Angle(frame.LocalToRender(ChunkRotation), ground.rotation), Is.LessThan(1e-3f));
            Assert.That(Quaternion.Angle(frame.RenderToLocal(ground.rotation), ChunkRotation), Is.LessThan(1e-3f));

            // The camera back near the planet's own origin: the origin follows it there.
            camera.position = _planet.transform.TransformPoint(new Vector3(40f, 120f, -60f));
            PhysicsFrames.PoseForRender();
            Assert.AreEqual(Vector3.zero, frame.RenderOrigin, "back at the frame's own origin");
            Assert.IsTrue(frame.Root.position.Equals(t.position), "and the root is at the carrier's pose exactly");
            Assert.IsTrue(frame.Root.rotation.Equals(t.rotation));
        }

        /// <summary>
        /// Prediction about the client's origin: every step puts the pivot at the identity (the root is there already),
        /// so a predicted body's pose is bit for bit what the worker's layout gives it about the same origin (D1, D29), and
        /// the frame goes back to its turned drawn pose after. Over many frames of a turning planet.
        /// </summary>
        /// <summary>
        /// NEB-519: a client's frame origin moves at most once in a rendered frame, though its two anchors disagree for a
        /// frame. The pawn is predicted in the planet's frame and the camera, the render anchor, is a scene root the game
        /// places in <c>LateUpdate</c>, so after a teleport (the pawn 3 km on) and after a scope shift (the scope's origin
        /// moved in <c>Update</c>, the camera not yet) the camera stands where it was for the rest of that frame. Before,
        /// the prediction step moved the origin to the pawn and the release of the step, or the scope shift's own pose,
        /// moved it back toward the stale camera, and the next step moved it again: three moves for one teleport, each
        /// one re-posing every member.
        /// </summary>
        [Test]
        public void TheClientsOriginMovesAtMostOnceAFrameWhenItsAnchorsDisagree()
        {
            var frame = PlanetFrame;
            var box = _planet.Carried;
            var chunk = InFrame(frame, "chunk", ChunkLocal, ChunkRotation);
            var pawn = Under(chunk, "pawn", new Vector3(3.25f, 0.9f, -6.5f), Quaternion.identity);
            var cameraObject = new GameObject("player-camera");
            _objects.Add(cameraObject);
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled = false;
            var cameras = new List<Camera> { camera };
            AsClient();
            PhysicsFrames.RenderAnchor = camera.transform;
            _planet.transform.SetPositionAndRotation(-(Turn(0) * ChunkLocal), Turn(0));
            int moves = 0;
            frame.Shifted += _ => moves++;
            var walk = new Vector3(1.5f, 0f, 0.4f) * Dt;
            var perFrame = new List<int>();
            void Frame(Action fixedUpdate, Action update)
            {
                int before = moves;
                // FixedUpdate: what arrived (a teleport, a correction), then a prediction step, the frame held at its
                // simulation pose (HoldThroughFixedSteps).
                fixedUpdate?.Invoke();
                PhysicsFrames.BeginSimulation(box, pawn);
                pawn.localPosition += walk;
                PhysicsFrames.EndSimulation(true);
                // PreUpdate: the held frame released.
                PhysicsFrames.ReleaseSimulationPose();
                // Update: the game's own work, then NebulaClient poses its frames.
                update?.Invoke();
                PhysicsFrames.PoseForRender();
                // LateUpdate: the game's camera rig.
                camera.transform.position = pawn.position + pawn.rotation * new Vector3(0f, 1.7f, -3f);
                PhysicsFrames.BeginDrawing(cameras);
                PhysicsFrames.EndDrawing();
                perFrame.Add(moves - before);
            }
            for (int i = 0; i < 10; i++) Frame(null, null);
            Assume.That(perFrame.GetRange(5, 5).TrueForAll(n => n == 0), "settled before the teleport");
            moves = 0;

            // A teleport: the pawn 3 km on along its chunk, before the step.
            var origin = frame.Origin;
            perFrame.Clear();
            Frame(() => pawn.localPosition += new Vector3(3000f, 0f, 0f), null);
            for (int i = 0; i < 5; i++) Frame(null, null);
            var teleport = string.Join(", ", perFrame);
            int teleportMoves = moves;
            var moved = frame.Origin - origin;

            // The scope's origin moved in Update (a game's origin rule), the camera still where it was drawn.
            moves = 0;
            perFrame.Clear();
            var cell = _grid.Frame.Cell;
            Frame(null, () => _grid.ShiftOrigin(cell + new Vector3Int(1, 0, -1)));
            for (int i = 0; i < 5; i++) Frame(null, null);
            var scopeShift = string.Join(", ", perFrame);
            TestContext.WriteLine($"teleport: origin moves per frame {teleport}, origin moved {Length(moved):0} m; scope shift: {scopeShift}");
            Assert.That(teleportMoves, Is.EqualTo(1), $"a teleport moves the origin once (per frame: {teleport})");
            Assert.That(Length(moved), Is.GreaterThan(2000f), "to the pawn's new place");
            Assert.That(moves, Is.EqualTo(0), $"a scope shift with the camera not yet placed moves no frame's origin (per frame: {scopeShift})");
            Assert.That(Length(frame.LocalOf(pawn) - frame.Origin), Is.LessThan(PhysicsFrames.OriginShiftThreshold), "the origin is near the pawn");
        }

        [Test]
        public void PredictionStaysExactUnderARenderOrigin()
        {
            var frame = PlanetFrame;
            var box = _planet.Carried;
            var chunk = InFrame(frame, "chunk", ChunkLocal, ChunkRotation);
            var pawn = Under(chunk, "pawn", new Vector3(3.25f, 0.9f, -6.5f), Quaternion.Euler(0f, 31f, 0f));
            var probe = Under(chunk, "probe", new Vector3(-150.125f, 2.5f, 377.75f), Quaternion.Euler(0f, -12f, 0f));
            // The same hierarchy under a plain root at the identity, the way a worker holds it: the chunk at its frame-local
            // position less the origin, worked out in double.
            var reference = new GameObject("reference-root").transform;
            _objects.Add(reference.gameObject);
            var refChunk = Under(reference, "ref-chunk", ChunkLocal, ChunkRotation);
            var refPawn = Under(refChunk, "ref-pawn", pawn.localPosition, pawn.localRotation);
            var refProbe = Under(refChunk, "ref-probe", probe.localPosition, probe.localRotation);

            AsClient();
            PhysicsFrames.RenderAnchor = pawn;
            _planet.transform.position = -(Turn(0) * ChunkLocal);
            int split = 0;
            for (int i = 0; i < 120; i++)
            {
                _planet.transform.rotation = Turn(i * 50);
                PhysicsFrames.PoseForRender();
                if (frame.RenderOrigin != Vector3.zero) split++;
                var drawn = pawn.position;

                PhysicsFrames.BeginSimulation(box, pawn);
                Assert.IsTrue(PhysicsFrames.InSimulationPose(box));
                Assert.IsTrue(frame.Root.position.Equals(Vector3.zero), "the root at the identity, exactly: the members carry the origin");
                Assert.IsTrue(frame.Root.rotation.Equals(Quaternion.identity));
                Assert.IsTrue(frame.Root.lossyScale.Equals(Vector3.one));
                refChunk.localPosition = (Double3.From(ChunkLocal) - frame.Origin).ToVector3();
                Assert.IsTrue(pawn.position.Equals(refPawn.position), $"frame {i}: the pawn simulates where the worker's layout puts it, bit for bit");
                Assert.IsTrue(pawn.rotation.Equals(refPawn.rotation));
                Assert.IsTrue(probe.position.Equals(refProbe.position));
                Assert.IsTrue(frame.LocalToSimulation(ChunkLocal).Equals(chunk.position), "frame-local to simulation agrees with the root");
                PhysicsFrames.EndSimulation();

                Assert.IsFalse(PhysicsFrames.InSimulationPose(box));
                Assert.That(Vector3.Distance(drawn, pawn.position), Is.LessThan(1e-4f), "back where it was drawn");
            }
            Assert.That(frame.Origin.magnitude, Is.GreaterThan(200_000f), "the simulation origin followed the pawn");
            Assert.AreEqual(120, split, "every frame was drawn about a render origin");
        }

        /// <summary>
        /// Run <see cref="Frames"/> frames of a body moving at 100 m/s inside a chunk 205 km out on the turning planet, with
        /// a camera riding it (placed through the frame's render pose, as a game places it), measured while the cameras
        /// draw. Returns the worst change of the body's offset from the camera, in the frame's own axes, from one frame
        /// to the next (it never really changes), and the worst error of that offset against the truth.
        /// </summary>
        private float WorstMovingAgainstTheCamera(out float worstError)
        {
            var frame = PlanetFrame;
            var chunk = InFrame(frame, "moving-chunk", ChunkLocal, ChunkRotation);
            var body = Under(chunk, "body", new Vector3(-830.37f, 0.62f, 12.25f), Quaternion.identity);
            var camera = new GameObject("rider-camera").transform;
            _objects.Add(camera.gameObject);
            PhysicsFrames.RenderAnchor = camera;
            var seat = new Vector3(1.5f, 1.2f, -3.75f); // the camera's place on the body, in the chunk's axes
            Double3 CameraLocal() => frame.LocalOf(body) + PhysicsFrames.Rotate(ChunkRotation, Double3.From(seat));
            var truth = PhysicsFrames.Rotate(ChunkRotation, Double3.From(-seat));
            _planet.transform.SetPositionAndRotation(-(Turn(0) * CameraLocal().ToVector3()), Turn(0));
            var velocity = new Vector3(100f, 0f, 3f) * Dt;
            Double3 last = default;
            float worstStep = 0f;
            worstError = 0f;
            for (int i = 0; i < Frames; i++)
            {
                var turn = Turn(i);
                _planet.transform.rotation = turn;
                body.localPosition += velocity;
                var before = body.localPosition;
                PhysicsFrames.PoseForRender();
                camera.position = frame.LocalToRenderPrecise(CameraLocal()).ToVector3();
                if (camera.position.magnitude > 1024f)
                {
                    // The game keeps its scene's origin near the camera (its scope's floating origin): a float 4 km out is
                    // a quarter of a millimetre apart, and the camera and the body round to that grid each on its own.
                    var shift = new Vector3(Mathf.Round(camera.position.x / 1024f), Mathf.Round(camera.position.y / 1024f), Mathf.Round(camera.position.z / 1024f)) * 1024f;
                    _planet.transform.position -= shift;
                    PhysicsFrames.PoseForRender();
                    camera.position = frame.LocalToRenderPrecise(CameraLocal()).ToVector3();
                }
                PhysicsFrames.BeginDrawing();
                var local = PhysicsFrames.Rotate(Quaternion.Inverse(turn), Double3.From(body.position - camera.position));
                PhysicsFrames.EndDrawing();
                Assert.IsTrue(body.localPosition.Equals(before), "drawing puts the body back exactly");
                worstError = Mathf.Max(worstError, Length(local - truth));
                if (i > 0) worstStep = Mathf.Max(worstStep, Length(local - last));
                last = local;
            }
            return worstStep;
        }

        /// <summary>
        /// A body moving at 100 m/s inside a chunk 205 km from the centre of a planet turning at about 8.5e-4 rad/s, with a
        /// camera riding it: the frame's members carry an origin near the camera (D29), so the body's offset in its chunk
        /// never meets the chunk's 205 km in float, and the origin follows the camera on the way without a jump. It holds
        /// within half a millimetre a frame against the camera. With the origin left at the frame's centre, the same body
        /// shakes by millimetres.
        /// </summary>
        [Test]
        public void ABodyMovingInAFarChunkHoldsStillAgainstACameraRidingIt()
        {
            AsClient();
            float step = WorstMovingAgainstTheCamera(out float error);
            var origin = PlanetFrame.RenderOrigin;
            PlanetFrame.UseRenderOrigin = false;
            float stepAtCentre = WorstMovingAgainstTheCamera(out float errorAtCentre);
            PlanetFrame.UseRenderOrigin = true;
            TestContext.WriteLine($"a body at 100 m/s in a chunk 205 km out, {Frames} frames at {Omega} rad/s: worst step against the camera {step * 1000f:0.000} mm, worst error {error * 1000f:0.000} mm; with the origin at the frame's centre {stepAtCentre * 1000f:0.0} mm and {errorAtCentre * 1000f:0.0} mm; origin {origin}");
            Assert.That(origin.magnitude, Is.GreaterThan(200_000f), "drawn about an origin near the camera");
            Assert.That(step, Is.LessThan(0.0005f), "the body holds within half a millimetre a frame against the camera riding it");
            Assert.That(error, Is.LessThan(0.001f), "and within a millimetre of where it is");
            Assert.That(stepAtCentre, Is.GreaterThan(0.002f), "with the origin at the frame's centre it shakes by millimetres");
        }

        /// <summary>
        /// Nothing under a frame moves while cameras draw (D29; before NEB-509 every child of the root was moved by the render
        /// origin and back, twice a rendered frame): the root stays at the identity under the pivot, each member carries the
        /// frame's origin, and a prediction step started while drawing ends drawing first and finds the same member poses.
        /// </summary>
        [Test]
        public void NothingUnderAFrameMovesWhileCamerasDraw()
        {
            var frame = PlanetFrame;
            var chunk = InFrame(frame, "chunk", ChunkLocal, ChunkRotation);
            var rock = InFrame(frame, "rock", ChunkLocal + new Vector3(10.5f, -3.25f, 7f), Quaternion.identity);
            var pawn = Under(chunk, "pawn", new Vector3(3.25f, 0.9f, -6.5f), Quaternion.identity);
            AsClient();
            PhysicsFrames.RenderAnchor = pawn;
            _planet.transform.SetPositionAndRotation(-(Turn(5) * ChunkLocal), Turn(5));
            PhysicsFrames.PoseForRender();
            Assume.That(frame.RenderOrigin, Is.Not.EqualTo(Vector3.zero));
            var chunkLocal = chunk.localPosition;
            var rockLocal = rock.localPosition;
            var drawnPawn = pawn.position;
            Assert.IsTrue(frame.Root.localPosition.Equals(Vector3.zero), "the root at the identity under the pivot");
            Assert.IsTrue(chunkLocal.Equals((Double3.From(ChunkLocal) - frame.Origin).ToVector3()), "the chunk carries the frame's origin, as on a worker");

            PhysicsFrames.BeginDrawing();
            Assert.IsTrue(PhysicsFrames.Drawing);
            Assert.IsTrue(frame.Root.localPosition.Equals(Vector3.zero), "the root does not move for drawing");
            Assert.IsTrue(chunk.localPosition.Equals(chunkLocal), "nor does any member");
            Assert.IsTrue(rock.localPosition.Equals(rockLocal));
            Assert.IsTrue(pawn.position.Equals(drawnPawn), "drawn where it was posed");
            PhysicsFrames.EndDrawing();
            Assert.IsFalse(PhysicsFrames.Drawing);
            Assert.IsTrue(chunk.localPosition.Equals(chunkLocal));
            Assert.IsTrue(pawn.position.Equals(drawnPawn));

            PhysicsFrames.BeginDrawing();
            PhysicsFrames.BeginSimulation(_planet.Carried, pawn);
            Assert.IsFalse(PhysicsFrames.Drawing, "a prediction step ends drawing first");
            Assert.IsTrue(chunk.localPosition.Equals(chunkLocal), "the same member pose at the simulation pose");
            Assert.IsTrue(frame.Root.position.Equals(Vector3.zero), "and the frame at its simulation pose: the pivot at the identity");
            PhysicsFrames.EndSimulation();
            Assert.That(Vector3.Distance(drawnPawn, pawn.position), Is.LessThan(1e-4f), "back where it is drawn");
        }

        /// <summary>
        /// <see cref="SceneRenderOrigin.Drawing"/> comes once everything is placed for drawing, so a game queuing its own
        /// instanced draws there reads every transform where it is drawn: a frame's members where they always are (D29). It
        /// is raised with a zero offset too (the camera near Unity's origin), when <see cref="SceneRenderOrigin.Shifted"/>
        /// is not.
        /// </summary>
        [Test]
        public void DrawingIsRaisedOnceEverythingIsPlaced()
        {
            var frame = PlanetFrame;
            var chunk = InFrame(frame, "chunk", ChunkLocal, ChunkRotation);
            var pawn = Under(chunk, "pawn", new Vector3(3.25f, 0.9f, -6.5f), Quaternion.identity);
            var cameraObject = new GameObject("player-camera");
            _objects.Add(cameraObject);
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled = false;
            AsClient();
            PhysicsFrames.RenderAnchor = pawn;
            _planet.transform.SetPositionAndRotation(-(Turn(5) * ChunkLocal), Turn(5));
            PhysicsFrames.PoseForRender();
            Assume.That(frame.RenderOrigin, Is.Not.EqualTo(Vector3.zero));
            camera.transform.position = pawn.position;
            var chunkLocal = chunk.localPosition;
            var drawnPawn = pawn.position;

            int shifted = 0, drawing = 0;
            bool placed = false;
            Vector3 offset = Vector3.one;
            Action<Vector3> onShifted = _ => shifted++;
            Action<Vector3> onDrawing = o =>
            {
                drawing++;
                offset = o;
                placed = chunk.localPosition.Equals(chunkLocal) && pawn.position.Equals(drawnPawn) && frame.Root.localPosition == Vector3.zero;
            };
            SceneRenderOrigin.Shifted += onShifted;
            SceneRenderOrigin.Drawing += onDrawing;
            try
            {
                PhysicsFrames.BeginDrawing(new List<Camera> { camera });
                PhysicsFrames.EndDrawing();
            }
            finally
            {
                SceneRenderOrigin.Shifted -= onShifted;
                SceneRenderOrigin.Drawing -= onDrawing;
            }
            Assert.AreEqual(1, drawing, "raised once as the cameras start drawing");
            Assert.IsTrue(placed, "with the frame where it is drawn");
            Assert.AreEqual(Vector3.zero, offset, "with the scene's offset: zero, the camera being near Unity's origin");
            Assert.AreEqual(0, shifted, "Shifted is raised only when the scene is moved");
            Assert.IsTrue(chunk.localPosition.Equals(chunkLocal), "nothing under the frame moved");
        }

        /// <summary>
        /// A frame whose owner was destroyed without its frame being released (a carrier torn down by game code) is
        /// skipped when the frames are posed, and the others are still posed.
        /// </summary>
        [Test]
        public void ADestroyedOwnerIsSkippedWhenPosing()
        {
            var go = new GameObject("torn-down-carrier");
            _objects.Add(go);
            var owner = go.AddComponent<Container>();
            owner.ContainerId = "torn-down";
            owner.OwnPhysicsFrame = true;
            var torn = PhysicsFrames.Create(owner);
            Assume.That(torn, Is.Not.Null);
            AsClient();
            Object.DestroyImmediate(go);
            Assume.That(PhysicsFrames.All, Has.Member(torn), "the frame outlives its owner");
            try
            {
                var turn = Turn(7);
                _planet.transform.SetPositionAndRotation(new Vector3(12.5f, -3f, 40f), turn);
                Assert.DoesNotThrow(() => PhysicsFrames.PoseForRender());
                Assert.That(Quaternion.Angle(PlanetFrame.Pivot.rotation, turn), Is.LessThan(0.01f), "the other frames are still posed");
            }
            finally
            {
                PhysicsFrames.Release(owner);
            }
            Assert.That(PhysicsFrames.All, Has.No.Member(torn));
        }

        /// <summary>
        /// Run <see cref="Frames"/> frames of a pawn walking in a chunk 205 km out on the turning planet, holding a tool
        /// 0.4 m in front of its camera, with the camera about 20 km from Unity's origin (where a scope with large origin
        /// cells can leave it). The camera is composed in double from the pawn's frame-local pose, as a game composes it;
        /// with the scene render origin on, the game places it again at its position less the offset as the scene is
        /// moved (<see cref="SceneRenderOrigin.Shifted"/>). Returns the worst change, from one frame to the next, of the
        /// tool's offset from the camera in the frame's own axes, measured while the cameras draw.
        /// </summary>
        private float WorstHeldAgainstTheCamera(bool sceneOrigin, out float worstError)
        {
            var frame = PlanetFrame;
            var chunk = InFrame(frame, "held-chunk", ChunkLocal, ChunkRotation);
            var pawn = Under(chunk, "pawn", new Vector3(-40.37f, 0.62f, 12.25f), Quaternion.identity);
            var heldLocal = new Vector3(0.12f, 1.55f, 0.4f);
            var held = Under(pawn, "multitool", heldLocal, Quaternion.identity);
            var eye = new Vector3(0f, 1.7f, 0f);
            var cameraObject = new GameObject("player-camera");
            _objects.Add(cameraObject);
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled = false; // nothing draws in a test: the hooks are called by hand
            var cameras = new List<Camera> { camera };
            PhysicsFrames.RenderAnchor = camera.transform;
            Double3 CameraLocal() => frame.LocalOf(pawn) + PhysicsFrames.Rotate(ChunkRotation, Double3.From(eye));
            var truth = PhysicsFrames.Rotate(ChunkRotation, Double3.From(heldLocal - eye));
            var cameraScene = new Vector3(-17998.37f, 3756.2f, -7990.6f);
            _planet.transform.SetPositionAndRotation(cameraScene - Turn(0) * CameraLocal().ToVector3(), Turn(0));
            camera.transform.position = cameraScene; // where the game's camera already is when the run starts

            Action<Vector3> place = offset => camera.transform.position = (frame.LocalToRenderPrecise(CameraLocal()) - offset).ToVector3();
            SceneRenderOrigin.Enabled = sceneOrigin;
            if (sceneOrigin) SceneRenderOrigin.Shifted += place;
            var walk = new Vector3(5f, 0f, 0.5f) * Dt;
            Double3 last = default;
            float worstStep = 0f;
            worstError = 0f;
            try
            {
                for (int i = 0; i < Frames; i++)
                {
                    var turn = Turn(i);
                    _planet.transform.rotation = turn;
                    pawn.localPosition += walk;
                    PhysicsFrames.PoseForRender();
                    camera.transform.position = frame.LocalToRenderPrecise(CameraLocal()).ToVector3();
                    var cameraAt = camera.transform.position;
                    var pawnAt = pawn.localPosition;
                    PhysicsFrames.BeginDrawing(cameras);
                    if (sceneOrigin) Assert.That(SceneRenderOrigin.Offset.magnitude, Is.GreaterThan(15_000f), "the scene is moved near the camera");
                    if (sceneOrigin) Assert.That(camera.transform.position.magnitude, Is.LessThan(SceneRenderOrigin.Step), "the camera is drawn near Unity's origin");
                    var local = PhysicsFrames.Rotate(Quaternion.Inverse(turn), Double3.From(held.position - camera.transform.position));
                    PhysicsFrames.EndDrawing();
                    Assert.IsTrue(camera.transform.position.Equals(cameraAt), "the camera is put back exactly");
                    Assert.IsTrue(pawn.localPosition.Equals(pawnAt), "and the pawn");
                    Assert.AreEqual(Vector3.zero, SceneRenderOrigin.Offset);
                    worstError = Mathf.Max(worstError, Length(local - truth));
                    if (i > 0) worstStep = Mathf.Max(worstStep, Length(local - last));
                    last = local;
                }
            }
            finally
            {
                SceneRenderOrigin.Shifted -= place;
                SceneRenderOrigin.Enabled = true;
            }
            _heldReach = chunk.localPosition.magnitude;
            return worstStep;
        }

        /// <summary>How far the held tool's chunk hangs from the frame's origin, as a member (D29), in the last run.</summary>
        private float _heldReach;

        /// <summary>
        /// A tool held 0.4 m in front of a camera that sits 20 km from Unity's origin, the pawn walking in a chunk 205 km
        /// out on a turning planet: with the scene render origin, the scene and the camera are drawn near Unity's origin and
        /// the tool holds within 0.2 mm a frame against the camera. What stands in the frame hangs from the frame's origin,
        /// which follows the camera (D29), so its float pose is good to the grid of a float within
        /// <see cref="PhysicsFrames.OriginShiftThreshold"/> of it. Without the scene render origin, the camera and the
        /// tool each round to the 2 mm grid of a float 20 km out.
        /// </summary>
        [Test]
        public void AHeldToolTwentyKilometresOutHoldsStillAgainstTheCamera()
        {
            AsClient();
            float step = WorstHeldAgainstTheCamera(true, out float error);
            float reach = _heldReach;
            float stepWithout = WorstHeldAgainstTheCamera(false, out float errorWithout);
            TestContext.WriteLine($"[m6] a tool 0.4 m in front of a camera 20 km from the origin, through a frame 205 km out turning at {Omega} rad/s, {Frames} frames, its chunk {reach:0} m from the frame's origin: worst step {step * 1000f:0.0000} mm, worst error {error * 1000f:0.0000} mm; without the scene render origin {stepWithout * 1000f:0.000} mm and {errorWithout * 1000f:0.000} mm");
            Assert.That(step, Is.LessThan(0.0002f), "within 0.2 mm a frame against the camera (about a fifth of a 1080p pixel at 0.4 m)");
            Assert.That(error, Is.LessThan(0.0002f), "and within 0.2 mm of where it is held");
            Assert.That(stepWithout, Is.GreaterThan(0.0003f), "without it, the 20 km float grid shows");
        }

        /// <summary>
        /// A ship standing on the turning planet, 205 km from its centre, with a crew member aboard in the ship's own frame.
        /// The planet is drawn about an origin near the crew member; the ship's frame, posed from the ship as it is drawn,
        /// is near its own origin and keeps it. The crew member holds still against the ground beside the ship to
        /// within a millimetre.
        /// </summary>
        [Test]
        public void AShipOnAPlanetIsDrawnThroughThePlanetsRenderOrigin()
        {
            var frame = PlanetFrame;
            var shipLocal = ChunkLocal + new Vector3(4f, -3f, 2f);
            var shipRotation = ChunkRotation * Quaternion.Euler(0f, 40f, 0f);
            var ship = SpawnInFrame(_shipPrefab, _planet.Carried, shipLocal, shipRotation);
            var shipFrame = ship.Carried != null ? ship.Carried.Frame : null;
            Assume.That(shipFrame, Is.Not.Null, "the ship has its frame");
            var crewLocal = new Vector3(1.25f, 1f, 2.5f);
            var crew = Under(shipFrame.Root, "crew", crewLocal, Quaternion.identity);
            var rock = InFrame(frame, "rock", shipLocal + ChunkRotation * new Vector3(30f, 0f, 12f), Quaternion.identity);

            AsClient();
            PhysicsFrames.RenderAnchor = crew;
            _planet.transform.SetPositionAndRotation(-(Turn(0) * shipLocal), Turn(0));
            var crewInPlanet = Double3.From(shipLocal) + PhysicsFrames.Rotate(shipRotation, Double3.From(crewLocal));
            var rockInPlanet = frame.LocalOf(rock);
            float worst = 0f;
            for (int i = 0; i < Frames; i++)
            {
                var turn = Turn(i);
                _planet.transform.rotation = turn;
                PhysicsFrames.PoseForRender();
                PhysicsFrames.BeginDrawing();
                var shown = rock.position - crew.position;
                PhysicsFrames.EndDrawing();
                var truth = PhysicsFrames.Rotate(turn, rockInPlanet - crewInPlanet);
                worst = Mathf.Max(worst, Length(Double3.From(shown) - truth));
            }
            TestContext.WriteLine($"a ship 205 km out on a planet turning at {Omega} rad/s: worst error of the ground against the crew {worst * 1000f:0.000} mm over {Frames} frames; planet's origin {frame.RenderOrigin}, ship's {shipFrame.RenderOrigin}");
            Assert.That(frame.RenderOrigin.magnitude, Is.GreaterThan(200_000f), "the planet is drawn about an origin near the crew");
            Assert.AreEqual(Vector3.zero, shipFrame.RenderOrigin, "the ship's frame keeps its own");
            Assert.That(Vector3.Distance(ship.transform.position, shipFrame.RenderPosition), Is.LessThan(0.02f), "the ship's frame is drawn at the ship (composed in double through the planet's render pose)");
            Assert.That(worst, Is.LessThan(0.001f), "the crew member holds still against the ground beside the ship");
        }

        // ------------------------------------------------------------------------------------ the client's origin (D29)

        /// <summary>
        /// A camera riding a ship at 300 m/s, 2.5 m over the ground of a planet turning at about 8.5e-4 rad/s, 205 km from
        /// its centre, for 1,200 frames (6 km): the frame's origin follows the camera several times on the way (D29). Each
        /// frame, while the cameras draw, every marker on the ground within 400 m of the camera is drawn where it is against
        /// the camera, in the frame's own axes, to under half a millimetre, in the frames where the origin moved as in every
        /// other: nothing tears or jumps at a shift. And a member is written only when the origin moves, never for drawing.
        /// </summary>
        [Test]
        public void NothingTearsOrJumpsAsTheOriginFollowsAShipOverTheGround()
        {
            var frame = PlanetFrame;
            const float Speed = 300f;
            const int Run = 1200;
            var markers = new List<Transform>();
            var truths = new List<Double3>();
            Transform first = null;
            for (int k = 0; k < 32; k++)
            {
                var at = ChunkLocal + ChunkRotation * new Vector3(k * 256f - 512f, 0f, 0f);
                var track = InFrame(frame, "track", at, ChunkRotation);
                if (first == null) first = track;
                var markerLocal = new Vector3(0.5f, 0.2f, -1.25f);
                markers.Add(Under(track, "marker", markerLocal, Quaternion.identity));
                truths.Add(Double3.From(at) + PhysicsFrames.Rotate(ChunkRotation, Double3.From(markerLocal)));
            }
            var camera = new GameObject("ship-camera").transform;
            _objects.Add(camera.gameObject);
            Double3 CameraLocal(int i) => Double3.From(ChunkLocal) + PhysicsFrames.Rotate(ChunkRotation, new Double3(-500.0 + Speed * Dt * i, 2.5, 1.0));
            AsClient();
            PhysicsFrames.RenderAnchor = camera;
            _planet.transform.SetPositionAndRotation(-(Turn(0) * CameraLocal(0).ToVector3()), Turn(0));
            camera.position = frame.LocalToRenderPrecise(CameraLocal(0)).ToVector3();
            int shifts = 0;
            bool shifted = false;
            Action<Vector3> onShifted = _ => { shifts++; shifted = true; };
            frame.Shifted += onShifted;
            float worstAtShift = 0f, worstElsewhere = 0f;
            int writes = 0, measured = 0;
            var firstLocal = first.localPosition;
            try
            {
                for (int i = 0; i < Run; i++)
                {
                    var turn = Turn(i);
                    shifted = false;
                    _planet.transform.rotation = turn;
                    PhysicsFrames.PoseForRender();
                    var cameraLocal = CameraLocal(i);
                    camera.position = frame.LocalToRenderPrecise(cameraLocal).ToVector3();
                    if (camera.position.magnitude > 1024f)
                    {
                        // The game keeps its scene's origin near the camera (its scope's floating origin).
                        var shift = new Vector3(Mathf.Round(camera.position.x / 1024f), Mathf.Round(camera.position.y / 1024f), Mathf.Round(camera.position.z / 1024f)) * 1024f;
                        _planet.transform.position -= shift;
                        PhysicsFrames.PoseForRender();
                        camera.position = frame.LocalToRenderPrecise(cameraLocal).ToVector3();
                    }
                    if (!first.localPosition.Equals(firstLocal)) { writes++; firstLocal = first.localPosition; }
                    PhysicsFrames.BeginDrawing();
                    var unturn = Quaternion.Inverse(turn);
                    for (int m = 0; m < markers.Count; m++)
                    {
                        var truth = truths[m] - cameraLocal;
                        if (truth.X * truth.X + truth.Y * truth.Y + truth.Z * truth.Z > 400.0 * 400.0) continue;
                        var shown = PhysicsFrames.Rotate(unturn, Double3.From(markers[m].position - camera.position));
                        float error = Length(shown - truth);
                        if (shifted) worstAtShift = Mathf.Max(worstAtShift, error);
                        else worstElsewhere = Mathf.Max(worstElsewhere, error);
                        measured++;
                    }
                    PhysicsFrames.EndDrawing();
                    Assert.IsTrue(first.localPosition.Equals(firstLocal), "drawing writes no member");
                }
            }
            finally { frame.Shifted -= onShifted; }
            TestContext.WriteLine($"[m6] a camera at {Speed} m/s over ground 205 km out, {Run} frames at {Omega} rad/s: {shifts} origin shift(s), {writes} member write(s); worst error against the camera {worstAtShift * 1000f:0.0000} mm in shift frames, {worstElsewhere * 1000f:0.0000} mm elsewhere ({measured} samples); origin {frame.RenderOrigin}");
            Assert.That(shifts, Is.GreaterThanOrEqualTo(2), "the origin followed the camera on the way");
            Assert.AreEqual(shifts, writes, "a member is written once per shift and never for drawing");
            Assert.That(worstAtShift, Is.LessThan(0.0005f), "no tear or jump in the frames where the origin moved");
            Assert.That(worstElsewhere, Is.LessThan(0.0005f), "and none anywhere else");
        }

        private struct PredictedStep
        {
            public uint Tick;
            public Vector3 Input;
            public byte[] State;
            public Double3 InFrame;
            public Quaternion Turn;
        }

        /// <summary>
        /// A pawn walking at 250 m/s over the ground of the turning planet, 205 km from its centre, for 6 km, is predicted
        /// by its own client with the inputs it sent, three ticks ahead of its worker, and reconciled with the worker's owner
        /// state as <c>NebulaClient</c> does. The client's origin follows the pawn several times on the way (D29), each
        /// shift re-posing the pawn as a member; the worker's origin moves by its own rule. No correction, and the pawn is
        /// drawn where its worker has it at every step.
        /// </summary>
        [Test]
        public void APawnPredictedAcrossTheClientsOriginShiftsNeedsNoCorrection()
        {
            var walkerPrefab = new GameObject("walker-prefab");
            walkerPrefab.AddComponent<NetworkIdentity>();
            walkerPrefab.AddComponent<ConformanceNestedFramedCarrierTests.FrameWalker>();
            var prefab = _mesh.RegisterPrefab(walkerPrefab);
            var box = _planet.Carried;
            var frame = PlanetFrame;
            var start = ChunkLocal + ChunkRotation * new Vector3(-3000f, 1f, 0f);
            var walker = SpawnInFrame(prefab, box, start, ChunkRotation);
            var legs = walker.GetComponent<ConformanceNestedFramedCarrierTests.FrameWalker>();
            legs.Reference = box;
            var velocity = ChunkRotation * new Vector3(250f, 0f, 0f);
            legs.Script = _ => velocity;
            float dt = NetworkTime.TickInterval;
            int ticks = Mathf.CeilToInt(6000f / 250f / dt);
            var steps = new List<PredictedStep>();
            uint tick = 1;
            for (int n = 0; n < ticks; n++, tick++)
            {
                _planet.transform.rotation = Turn(n);
                W1.Tick(tick);
                _mesh.Pump();
                // The worker keeps its origin near what it simulates, as a game's streaming does (AutoShift, KeepOriginNear).
                if (PhysicsFrames.NextOrigin(frame, walker.FramePosition, out var workerOrigin)) PhysicsFrames.ShiftOrigin(frame.Cluster, workerOrigin);
                var state = new NetworkWriter(64);
                walker.Predicted.WriteOwnerState(state);
                steps.Add(new PredictedStep { Tick = tick, Input = velocity, State = state.ToArray(), InFrame = walker.FramePosition, Turn = _planet.transform.rotation });
            }
            Assume.That(walker.Container, Is.SameAs(box), "the walker stayed on the planet");

            AsClient();
            var go = new GameObject("walker-on-its-client");
            _objects.Add(go);
            var mine = go.AddComponent<ConformanceNestedFramedCarrierTests.FrameWalker>();
            mine.Reference = box;
            var pawn = go.GetComponent<NetworkIdentity>();
            pawn.Initialize();
            pawn.NetId = 990;
            pawn.Epoch = 1;
            pawn.IsLocalPlayer = true;
            pawn.InvokeSpawn();
            pawn.SetContainer(box);
            PhysicsFrames.RenderAnchor = pawn.transform;
            int shifts = 0;
            Action<Vector3> onShifted = _ => shifts++;
            frame.Shifted += onShifted;
            const int Lag = 3;
            var input = new NetworkWriter(32);
            float worstDrawn = 0f;
            string worstAt = "";
            try
            {
                for (int n = 0; n < steps.Count; n++)
                {
                    var s = steps[n];
                    _planet.transform.rotation = s.Turn;
                    PhysicsFrames.PoseForRender();
                    if (n == 0) pawn.SetLocalPose(box, start, ChunkRotation);
                    NetworkTime.Tick = s.Tick;
                    PhysicsFrames.BeginSimulation(box, pawn.transform);
                    mine.Hands = s.Input;
                    input.Reset();
                    pawn.Predicted.ClientPredictTick(s.Tick, input);
                    PhysicsFrames.EndSimulation();
                    if (n >= Lag)
                    {
                        var r = steps[n - Lag];
                        PhysicsFrames.BeginSimulation(box, pawn.transform);
                        pawn.Predicted.ClientReconcile(r.Tick, new NetworkReader(r.State));
                        PhysicsFrames.EndSimulation();
                    }
                    PhysicsFrames.PoseForRender();
                    var drawn = frame.LocalOf(pawn.transform);
                    float error = Length(drawn - s.InFrame);
                    if (error > worstDrawn) { worstDrawn = error; worstAt = $"t{s.Tick}: drawn {drawn}, worker {s.InFrame}, origin {frame.RenderOrigin}"; }
                }
            }
            finally { frame.Shifted -= onShifted; }
            TestContext.WriteLine($"[m6] a pawn at 250 m/s for 6 km, 205 km out on the turning planet: {steps.Count} steps, {shifts} client origin shift(s), corrections {pawn.Predicted.Corrections}, largest {pawn.Predicted.MaxCorrectionMagnitude * 1000f:0.000} mm; worst drawn error {worstDrawn * 1000f:0.000} mm at {worstAt}");
            Assert.That(shifts, Is.GreaterThanOrEqualTo(2), "the client's origin followed the pawn on the way");
            Assert.AreEqual(0, pawn.Predicted.Corrections, "no correction: the prediction agrees with the worker across every shift");
            Assert.That(worstDrawn, Is.LessThan(0.001f), "standing where its worker has it at every step: " + worstAt);
        }

        /// <summary>
        /// A client's entity crosses about a client origin far from the frame's centre, as <c>NebulaClient</c> applies a
        /// container change (the container named, then the pose in it): from the planet's frame into a ship's frame standing
        /// on it, back to the planet, out into the scope's own space and back in. At each step it hangs where its container's
        /// layout puts it (a member of the planet carries the planet's origin, D29) and is drawn where it is, to a millimetre.
        /// </summary>
        [Test]
        public void AClientEntityCrossesBetweenFramesAndScopeSpaceAboutTheClientsOrigin()
        {
            var frame = PlanetFrame;
            var shipLocal = ChunkLocal + new Vector3(4f, -3f, 2f);
            var shipRotation = ChunkRotation * Quaternion.Euler(0f, 40f, 0f);
            var ship = SpawnInFrame(_shipPrefab, _planet.Carried, shipLocal, shipRotation);
            Assume.That(ship.Carried != null ? ship.Carried.Frame : null, Is.Not.Null, "the ship has its frame");
            var thing = SpawnInFrame(_thingPrefab, _planet.Carried, ChunkLocal + new Vector3(20f, 1f, -15f), Quaternion.identity);
            AsClient();
            var anchor = new GameObject("camera").transform;
            _objects.Add(anchor.gameObject);
            PhysicsFrames.RenderAnchor = anchor;
            _planet.transform.SetPositionAndRotation(-(Turn(3) * ChunkLocal), Turn(3));
            anchor.position = frame.LocalToRender(ChunkLocal);
            PhysicsFrames.PoseForRender();
            Assume.That(frame.RenderOrigin.magnitude, Is.GreaterThan(200_000f), "the client's origin is near the camera, far from the frame's centre");
            var planet = _planet.Carried;
            var shipBox = ship.Carried;

            void InPlanet(Vector3 local, string step)
            {
                thing.SetContainer(planet);
                thing.SetLocalPose(planet, local, Quaternion.identity);
                PhysicsFrames.PoseForRender();
                Assert.AreSame(frame.Root, thing.transform.parent, step + ": a member of the planet's frame");
                Assert.IsTrue(thing.transform.localPosition.Equals((Double3.From(local) - frame.Origin).ToVector3()), step + ": carrying the planet's origin");
                Assert.That(Vector3.Distance(local, thing.LocalPosition), Is.LessThan(0.02f), step + ": its frame-local position reads back");
                Assert.That(Length(frame.LocalToRenderPrecise(Double3.From(local)) - Double3.From(thing.transform.position)), Is.LessThan(0.001f), step + ": drawn where it is");
            }

            InPlanet(ChunkLocal + new Vector3(20f, 1f, -15f), "on the planet");

            var seat = new Vector3(1.25f, 1f, 2.5f);
            thing.SetContainer(shipBox);
            thing.SetLocalPose(shipBox, seat, Quaternion.identity);
            PhysicsFrames.PoseForRender();
            Assert.AreSame(shipBox.Frame.Root, thing.transform.parent, "in the ship's frame");
            var seatInPlanet = Double3.From(shipLocal) + PhysicsFrames.Rotate(shipRotation, Double3.From(seat));
            Assert.That(Length(frame.LocalToRenderPrecise(seatInPlanet) - Double3.From(thing.transform.position)), Is.LessThan(0.001f), "drawn at its seat, through both frames");

            InPlanet(ChunkLocal + new Vector3(-35f, 1f, 8f), "back on the planet");

            var outside = frame.LocalToRenderPrecise(Double3.From(ChunkLocal + new Vector3(0f, 900f, 0f)));
            thing.SetContainer(_home);
            thing.SetLocalPose(_home, _home.ToLocal(outside.ToVector3()), Quaternion.identity);
            PhysicsFrames.PoseForRender();
            Assert.AreSame(_home, thing.Container);
            Assert.That(Length(outside - Double3.From(thing.transform.position)), Is.LessThan(0.001f), "in the scope's space, where it is");

            InPlanet(ChunkLocal + new Vector3(60f, 1f, 30f), "into the planet again");

            // The camera 3 km on: the origin follows it, and the entity with it.
            anchor.position = frame.LocalToRender(ChunkLocal + ChunkRotation * new Vector3(3000f, 0f, 0f));
            var before = frame.Origin;
            PhysicsFrames.PoseForRender();
            Assert.AreNotEqual(before, frame.Origin, "the origin moved");
            Assert.That(Length(frame.LocalToRenderPrecise(Double3.From(ChunkLocal + new Vector3(60f, 1f, 30f))) - Double3.From(thing.transform.position)), Is.LessThan(0.002f), "the entity drawn where it was");
            Assert.That(Vector3.Distance(ChunkLocal + new Vector3(60f, 1f, 30f), thing.LocalPosition), Is.LessThan(0.02f), "and reads back where it was");
        }

        /// <summary>
        /// The scene render origin moves every root of the scene by -offset while cameras draw, a world-space canvas
        /// included, leaves a screen-space overlay canvas where it is, and puts every root back exactly.
        /// </summary>
        [Test]
        public void TheSceneShiftMovesEveryRootButAnOverlayCanvasAndPutsThemBack()
        {
            var plain = new GameObject("plain-root");
            _objects.Add(plain);
            plain.transform.position = new Vector3(20_003.25f, 11.5f, -7_000.125f);
            var world = new GameObject("world-canvas");
            _objects.Add(world);
            world.AddComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            world.transform.position = new Vector3(19_990f, 4f, -7_010f);
            var overlay = new GameObject("overlay-canvas");
            _objects.Add(overlay);
            overlay.AddComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            var overlayAt = overlay.transform.position;
            var cameraObject = new GameObject("player-camera");
            _objects.Add(cameraObject);
            var camera = cameraObject.AddComponent<Camera>();
            camera.enabled = false;
            camera.transform.position = new Vector3(20_000f, 10f, -7_000f);
            var plainAt = plain.transform.position;
            var worldAt = world.transform.position;
            AsClient();

            PhysicsFrames.BeginDrawing(new List<Camera> { camera });
            var offset = SceneRenderOrigin.Offset;
            Assert.AreEqual(SceneRenderOrigin.OffsetFor(new Vector3(20_000f, 10f, -7_000f)), offset, "the scene is moved by the camera's position on the step grid");
            Assert.AreNotEqual(Vector3.zero, offset);
            Assert.IsTrue(plain.transform.position.Equals(plainAt - offset), "a root moves by -offset");
            Assert.IsTrue(world.transform.position.Equals(worldAt - offset), "a world-space canvas moves too");
            Assert.IsTrue(overlay.transform.position.Equals(overlayAt), "a screen-space overlay canvas does not");
            Assert.That(camera.transform.position.magnitude, Is.LessThan(SceneRenderOrigin.Step), "the camera is drawn near Unity's origin");
            PhysicsFrames.EndDrawing();

            Assert.AreEqual(Vector3.zero, SceneRenderOrigin.Offset);
            Assert.IsTrue(plain.transform.position.Equals(plainAt), "put back exactly");
            Assert.IsTrue(world.transform.position.Equals(worldAt), "put back exactly");
            Assert.IsTrue(camera.transform.position.Equals(new Vector3(20_000f, 10f, -7_000f)), "the camera put back exactly");
        }
    }
}
