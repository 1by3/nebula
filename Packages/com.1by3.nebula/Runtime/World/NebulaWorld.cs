using System.Collections.Generic;
using Nebula.World;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nebula
{
    /// <summary>
    /// Nebula's floating-origin world state. A baked world (<see cref="WorldDefinition"/> +
    /// <see cref="WorldContainerManifest"/>) instantiates the manifest's container tree, streams authored cell scenes,
    /// and strips their authoring <see cref="Container"/> components. A runtime world owns the same origin frame but
    /// leaves container registration and procedural content to the game. Both modes keep containers and every entity's
    /// cached positions in step with origin shifts. <see cref="IsActive"/> specifically reports authored scene streaming.
    /// </summary>
    public static class NebulaWorld
    {
        public static WorldContainerManifest Manifest { get; private set; }
        public static WorldDefinition Definition => Streamer != null ? Streamer.Definition : null;
        public static WorldStreamer Streamer { get; private set; }
        public static bool IsActive => Manifest != null && Streamer != null;
        public static GameObject Root { get; private set; }

        private static readonly Dictionary<Vector3Int, Container> CellContainers = new Dictionary<Vector3Int, Container>();
        private static readonly List<Container> Scratch = new List<Container>();

        /// <summary>Instantiate the manifest and populate <see cref="ContainerRegistry"/>. Call once at boot, before any role starts.</summary>
        public static void Load(WorldContainerManifest manifest)
        {
            Unload();
            if (manifest == null || manifest.World == null)
            {
                NebulaLog.Error("world manifest has no WorldDefinition; running as a single scene");
                return;
            }
            Manifest = manifest;
            WorldOrigin.Reset(manifest.World);
            Root = new GameObject("Nebula World");
            if (Application.isPlaying) Object.DontDestroyOnLoad(Root);
            Streamer = Root.AddComponent<WorldStreamer>();
            Streamer.Definition = manifest.World;
            Streamer.AutoShiftOrigin = false; // NebulaWorldStreaming decides when to shift, per role
            Streamer.CellLoaded += OnCellLoaded;
            Streamer.CellUnloaded += coord => NebulaLog.Info($"cell {coord} unloaded; {Streamer.LoadedCount} cell(s) resident");
            WorldOrigin.Shifted += OnOriginShifted;

            var ordered = new List<Container>(manifest.Entries.Count);
            foreach (var e in manifest.Entries)
            {
                if (!e.IsCell) continue;
                var go = new GameObject(e.Id);
                go.transform.SetParent(Root.transform, false);
                go.transform.position = WorldOrigin.ToFrame(e.Cell, Vector3.zero);
                var c = go.AddComponent<Container>();
                Fill(c, e);
                CellContainers[e.Cell] = c;
            }
            foreach (var e in manifest.Entries)
            {
                Container c;
                if (e.IsCell) c = CellContainers[e.Cell];
                else
                {
                    if (!CellContainers.TryGetValue(e.Cell, out var cell))
                    {
                        NebulaLog.Error($"world manifest: container '{e.Id}' is in cell {e.Cell} which has no cell container; rebake the manifest");
                        continue;
                    }
                    var go = new GameObject(e.Id);
                    go.transform.SetParent(cell.transform, false);
                    go.transform.localPosition = e.LocalPosition;
                    go.transform.localRotation = e.LocalRotation;
                    go.transform.localScale = e.LocalScale;
                    c = go.AddComponent<Container>();
                    Fill(c, e);
                }
                ordered.Add(c);
            }
            ContainerRegistry.Load(ordered, gridded: true);
            NebulaLog.Info($"world '{manifest.World.WorldName}': {manifest.World.Cells.Count} cells, {ordered.Count} containers, cell size {manifest.World.CellSize}");
        }

        /// <summary>
        /// Replace the current world with a procedural world that supports origin shifts without authored cell scenes.
        /// The game registers runtime containers and calls <see cref="WorldStreamer.ShiftOrigin"/> before local simulation.
        /// <see cref="Definition"/> returns this definition; <see cref="IsActive"/> remains false because no authored
        /// scene loading is active. The definition must not be null.
        /// </summary>
        public static void LoadRuntime(WorldDefinition definition)
        {
            Unload();
            if (definition == null) throw new System.ArgumentNullException(nameof(definition));
            WorldOrigin.Reset(definition);
            Root = new GameObject("Nebula Runtime World");
            if (Application.isPlaying) Object.DontDestroyOnLoad(Root);
            Streamer = Root.AddComponent<WorldStreamer>();
            Streamer.Definition = definition;
            Streamer.AutoShiftOrigin = false;
            Streamer.Passive = true;
            WorldOrigin.Shifted += OnOriginShifted;
        }
        private static void Fill(Container c, WorldContainerManifest.Entry e)
        {
            c.ContainerId = e.Id;
            c.Size = e.Size;
            c.Center = e.Center;
            c.Cell = e.Cell;
            c.IsCell = e.IsCell;
            c.Hint = e.Hint;
            c.Authority = e.Authority;
            c.OwnPhysicsFrame = e.OwnPhysicsFrame;
            c.FrameInterest = e.FrameInterest;
            c.FrameApproachMargin = e.FrameApproachMargin;
        }

        /// <summary>New play session without a domain reload: drop references to the previous session's objects without touching them.</summary>
        internal static void ResetForNewSession()
        {
            Streamer = null;
            Root = null;
            Manifest = null;
            WorldOrigin.Reset(null);
            CellContainers.Clear();
            Scratch.Clear();
        }

        public static void Unload()
        {
            if (Streamer != null) Streamer.CellLoaded -= OnCellLoaded;
            WorldOrigin.Shifted -= OnOriginShifted;
            if (Root != null) { if (Application.isPlaying) Object.Destroy(Root); else Object.DestroyImmediate(Root); }
            Root = null;
            Streamer = null;
            Manifest = null;
            WorldOrigin.Reset(null);
            CellContainers.Clear();
        }

        /// <summary>The container spanning <paramref name="cell"/>, or null.</summary>
        public static Container CellContainer(Vector3Int cell) => CellContainers.TryGetValue(cell, out var c) ? c : null;

        /// <summary>Whether the content of the cell holding <paramref name="container"/> is loaded in this process.</summary>
        public static bool IsContentLoaded(Container container)
        {
            return !IsActive || (container != null && Streamer.IsLoaded(container.Cell));
        }

        private static void OnCellLoaded(Vector3Int coord, Scene scene)
        {
            NebulaLog.Info($"cell {coord} loaded ({scene.name}); {Streamer.LoadedCount} cell(s) resident");
            // The authoring copies of the containers are already represented by the manifest's virtual ones.
            Scratch.Clear();
            foreach (var root in scene.GetRootGameObjects())
                Scratch.AddRange(root.GetComponentsInChildren<Container>(true));
            foreach (var authored in Scratch)
            {
                var live = ContainerRegistry.FindById(authored.ContainerId);
                if (live == null)
                    NebulaLog.Warn($"cell {coord}: container '{authored.ContainerId}' is not in the world manifest (rebake it); ignoring the authored box");
                else if (live.Cell != coord)
                    NebulaLog.Warn($"cell {coord}: container '{authored.ContainerId}' is baked into cell {live.Cell}; ignoring the authored box");
                Object.Destroy(authored);
            }
        }

        private static void OnOriginShifted(Vector3 delta)
        {
            // Cell scenes were moved by the streamer; the virtual containers (and the entities under them) follow.
            foreach (var kv in CellContainers) kv.Value.transform.position += delta;
            // The public frame only: a scope with an origin of its own moves through RuntimeGrid.ShiftOrigin and
            // must not be dragged along by this one (docs/scope-frames.md D2).
            ContainerRegistry.ShiftRuntime(0UL, delta);
            ContainerRegistry.RefreshCaches();
            NetworkIdentity.ShiftFrameAll(0UL, delta);
            ClientScene.ShiftAnchored(0UL, delta);
            // The carriers of physics frames in the public space moved with it: their motion samples follow, so the
            // next tick does not read the shift as the frames' velocity.
            PhysicsFrames.Rebase(0UL, delta);
            Physics.SyncTransforms();
            // A client's physics frames are posed at their carriers, which just moved: pose them now (container-tree D11).
            PhysicsFrames.PoseForRenderAfterShift();
            NebulaLog.Debugf($"origin shifted to cell {WorldOrigin.Cell} (delta {delta})");
        }
    }
}
