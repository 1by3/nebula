using System;
using System.Collections.Generic;
using UnityEngine;

namespace Nebula.World
{
    /// <summary>
    /// One scope's floating origin: which cell of <i>that scope's</i> grid currently sits at Unity's (0,0,0), and
    /// the delta every frame position of that scope gets when it moves. The public world's frame is
    /// <see cref="ScopeFrames.Public"/>, which is <see cref="WorldOrigin"/> itself, so a project with no scopes
    /// behaves exactly as it always did.
    /// <para>
    /// A worker may hold containers of many scopes whose coordinates have nothing to do with each other. Each of
    /// them keeps its own origin cell, so two scopes can both sit near Unity's origin on one worker without
    /// interfering: they are already in separate physics scenes (<c>InstanceScenes</c>) and separate
    /// container graphs. Design record: <c>docs/scope-frames.md</c>.
    /// </para>
    /// </summary>
    public sealed class ScopeFrame
    {
        /// <summary>The opaque scope key (<c>""</c> is the public world).</summary>
        public string ScopeKey { get; }

        /// <summary>The 64-bit isolation id of <see cref="ScopeKey"/>; 0 for the public world.</summary>
        public ulong InstanceId { get; }

        /// <summary>Whether this is the public world's frame, which is <see cref="WorldOrigin"/>.</summary>
        public bool IsPublic => InstanceId == 0;

        private Vector3Int _cell;
        private Vector3 _cellSize;
        private int _shiftCount;
        /// <summary>A hosted grid's frame: where its host's coordinates (0,0,0) sit right now, read from the host.</summary>
        private readonly Func<Vector3> _follow;

        internal ScopeFrame(string scopeKey, ulong instanceId, Vector3 cellSize)
        {
            ScopeKey = scopeKey ?? "";
            InstanceId = instanceId;
            _cellSize = cellSize;
        }

        /// <summary>
        /// The frame of a hosted grid (<c>docs/container-tree.md</c> D22): it has no origin cell of its own but follows
        /// the floating origin of the container that hosts the grid, which <paramref name="offset"/> reads. Not
        /// registered in <see cref="ScopeFrames"/>; the grid holds it.
        /// </summary>
        internal ScopeFrame(string scopeKey, ulong instanceId, Vector3 cellSize, Func<Vector3> offset) : this(scopeKey, instanceId, cellSize)
        {
            _follow = offset;
        }

        /// <summary>
        /// Whether this is an instance scope's frame (<c>docs/scope-frames.md</c> D11): an origin cell chosen once, near
        /// the instance's origin, when the instance's first container turned up here, and never shifted. A scoped grid
        /// that later names the same scope replaces it (<see cref="ScopeFrames.Ensure"/>).
        /// <para>
        /// On a worker whose part of the instance is far apart, the instance's space is simulated in clusters as a scoped
        /// grid's is (<c>docs/frame-clusters.md</c> D21, D28): its parts near the pin stand about the pin, and a part far
        /// from it about an origin of its own. When every part is one group again the frame takes that group's cell, as
        /// a scoped grid's does; the frame is still never shifted (nothing moves when it does).
        /// </para>
        /// </summary>
        public bool IsPinned { get; private set; }

        /// <summary>An instance scope's pinned frame: <paramref name="cell"/> of a lattice of <paramref name="cellSize"/> sits at Unity's origin.</summary>
        internal static ScopeFrame Pinned(string scopeKey, ulong instanceId, Vector3 cellSize, Vector3Int cell) =>
            new ScopeFrame(scopeKey, instanceId, cellSize) { _cell = cell, IsPinned = true };

        /// <summary>
        /// Whether this frame follows the floating origin of a host container instead of keeping an origin cell (a
        /// hosted grid's frame, <c>docs/container-tree.md</c> D22). Its absolute coordinates are the host's own.
        /// </summary>
        public bool IsFollowing => _follow != null;

        /// <summary>
        /// The cell of this scope's grid that sits at Unity's origin. A following frame reports the cell its origin
        /// falls in, which it never chose.
        /// <para>
        /// On a worker whose part of this scope is simulated in several clusters (<c>docs/frame-clusters.md</c> D21), each
        /// cluster has an origin cell of its own: inside an entity's callback this is the cell of the cluster the entity
        /// is in; anywhere else it is the primary cluster's, and the read is warned once per call site, as reading a
        /// frame-wide member of a physics frame is (D7), and the analyzer's NEB0007 reports it in game code. Convert a
        /// position by position instead (<c>ContainerRegistry.ToFrame</c>, <c>ContainerRegistry.ToAbsolutePrecise</c>).
        /// </para>
        /// </summary>
        public Vector3Int Cell
        {
            get
            {
                if (IsPublic) return WorldOrigin.Cell;
                if (_follow == null) return Clusters != null && Clusters.TryCell(this, out var cell) ? cell : _cell;
                var offset = _follow();
                return new Vector3Int(
                    Mathf.FloorToInt(-offset.x / _cellSize.x),
                    Mathf.FloorToInt(-offset.y / _cellSize.y),
                    Mathf.FloorToInt(-offset.z / _cellSize.z));
            }
        }

        /// <summary>
        /// The cell of this scope's grid at Unity's origin for the scope's primary cluster (or its only one), without
        /// asking which cluster the caller means: what Nebula itself reads where the answer is the scope frame's own.
        /// </summary>
        internal Vector3Int PrimaryCell => IsPublic ? WorldOrigin.Cell : _follow == null ? _cell : Cell;

        /// <summary>
        /// The clusters a worker simulates a scope's space in (<c>docs/frame-clusters.md</c> D21), as the runtime assembly
        /// answers for them: null until it sets itself here.
        /// </summary>
        internal static IClusterCells Clusters;

        /// <summary>What a scope frame asks of the clusters its scope is simulated in.</summary>
        internal interface IClusterCells
        {
            /// <summary>The origin cell <paramref name="frame"/>'s members answer for right now, when its scope has several clusters; false otherwise.</summary>
            bool TryCell(ScopeFrame frame, out Vector3Int cell);

            /// <summary>The frame of <paramref name="instanceId"/> is being replaced or forgotten: drop its clusters, keeping the primary's origin.</summary>
            void Forget(ulong instanceId);
        }

        /// <summary>
        /// Make <paramref name="cell"/> this scope's origin cell without moving anything or telling anyone: every member
        /// already stands about it (the scope's last cluster took over, <c>docs/frame-clusters.md</c> D21).
        /// </summary>
        internal void AdoptCell(Vector3Int cell)
        {
            if (!IsPublic && _follow == null) _cell = cell;
        }

        /// <summary><see cref="OriginOffset"/> of the primary cluster, unwarned (what Nebula reads where the answer is the scope frame's own).</summary>
        internal Vector3 OriginOffsetQuiet() => _follow != null ? _follow() : new Vector3(
            (float)(-(long)PrimaryCell.x * (double)CellSize.x),
            (float)(-(long)PrimaryCell.y * (double)CellSize.y),
            (float)(-(long)PrimaryCell.z * (double)CellSize.z));

        /// <summary><see cref="OriginOffsetPrecise"/> of the primary cluster, unwarned.</summary>
        internal void OriginOffsetPreciseQuiet(out double x, out double y, out double z)
        {
            if (_follow != null) { OriginOffsetPrecise(out x, out y, out z); return; }
            var cell = PrimaryCell;
            x = -(long)cell.x * (double)CellSize.x;
            y = -(long)cell.y * (double)CellSize.y;
            z = -(long)cell.z * (double)CellSize.z;
        }

        /// <summary>Size of one cell of this scope's grid, in metres. The public frame's is the world definition's.</summary>
        public Vector3 CellSize
        {
            get
            {
                if (!IsPublic) return _cellSize;
                var world = WorldOrigin.Definition;
                return world != null ? world.CellSize : Vector3.zero;
            }
            internal set { if (!IsPublic) _cellSize = value; }
        }

        /// <summary>How many times this scope's origin has moved.</summary>
        public int ShiftCount => IsPublic ? WorldOrigin.ShiftCount : _shiftCount;

        /// <summary>
        /// Raised after this scope's containers were moved: the delta to add to any other frame position of this
        /// scope (cached positions, history buffers, world-space effects). The public frame re-raises
        /// <see cref="WorldOrigin.Shifted"/>.
        /// </summary>
        public event Action<Vector3> Shifted;

        /// <summary>
        /// Where absolute (0,0,0) sits in this scope's frame: what turns an absolute box into a frame box. For a
        /// following frame, where the host's (0,0,0) sits in simulation space. Of one cluster, as <see cref="Cell"/> is.
        /// </summary>
        public Vector3 OriginOffset => _follow != null ? _follow() : new Vector3(
            (float)(-(long)Cell.x * (double)CellSize.x),
            (float)(-(long)Cell.y * (double)CellSize.y),
            (float)(-(long)Cell.z * (double)CellSize.z));

        /// <summary>
        /// <see cref="OriginOffset"/> in double, per axis: what an absolute position kept in double is shifted by before
        /// it is narrowed to float, so a placement far from the origin keeps its precision. Of one cluster, as <see cref="Cell"/> is.
        /// </summary>
        public void OriginOffsetPrecise(out double x, out double y, out double z)
        {
            if (_follow != null)
            {
                var offset = _follow();
                x = offset.x;
                y = offset.y;
                z = offset.z;
                return;
            }
            x = -(long)Cell.x * (double)CellSize.x;
            y = -(long)Cell.y * (double)CellSize.y;
            z = -(long)Cell.z * (double)CellSize.z;
        }

        /// <summary>Delta every frame position of this scope gets when its origin moves from <paramref name="from"/> to <paramref name="to"/>.</summary>
        public Vector3 ShiftDelta(Vector3Int from, Vector3Int to) => ShiftDelta(CellSize, from, to);

        /// <summary>Pure form of <see cref="ShiftDelta(Vector3Int,Vector3Int)"/>; the same arithmetic <see cref="WorldOrigin.ShiftDelta"/> does.</summary>
        public static Vector3 ShiftDelta(Vector3 cellSize, Vector3Int from, Vector3Int to) => new Vector3(
            (float)(((long)from.x - to.x) * (double)cellSize.x),
            (float)(((long)from.y - to.y) * (double)cellSize.y),
            (float)(((long)from.z - to.z) * (double)cellSize.z));

        /// <summary>
        /// Record the move and tell this scope's listeners. The caller has already moved the scope's containers and
        /// entities; the public frame is moved through <see cref="WorldOrigin"/> instead and only re-raises here.
        /// </summary>
        internal void Apply(Vector3Int cell, Vector3 delta)
        {
            if (!IsPublic)
            {
                _cell = cell;
                _shiftCount++;
            }
            Shifted?.Invoke(delta);
            ScopeFrames.RaiseShifted(this, delta);
        }

        internal void Raise(Vector3 delta) => Shifted?.Invoke(delta);

        /// <summary>A following frame's host moved its origin: count it and tell this frame's listeners and <see cref="ScopeFrames.AnyShifted"/>.</summary>
        internal void RaiseFollowed(Vector3 delta)
        {
            _shiftCount++;
            Shifted?.Invoke(delta);
            ScopeFrames.RaiseShifted(this, delta);
        }

        public override string ToString() => $"frame({(IsPublic ? "public" : ScopeKey)} @ {PrimaryCell}, cell {CellSize})";
    }

    /// <summary>
    /// The origin frames this process holds, one per scope. The public world's frame always exists and is
    /// <see cref="WorldOrigin"/>; a scope gets one the first time this process names it, which on a worker is the
    /// first time one of its containers turns up here (<c>docs/scoped-chunk-grids.md</c> D7).
    /// <para>
    /// A container or an entity whose scope has <b>no</b> frame here is in the public frame. A scoped chunk grid takes
    /// a frame of its own (<see cref="Ensure"/>), and an instance scope (a room, a dungeon) a pinned one near its origin
    /// (<see cref="Pin"/>, <c>docs/scope-frames.md</c> D11).
    /// </para>
    /// </summary>
    public static class ScopeFrames
    {
        private static readonly Dictionary<ulong, ScopeFrame> ByInstance = new Dictionary<ulong, ScopeFrame>();
        private static readonly Dictionary<string, ScopeFrame> ByScope = new Dictionary<string, ScopeFrame>(StringComparer.Ordinal);

        /// <summary>The public world's frame. Its cell, shift count and event are <see cref="WorldOrigin"/>'s.</summary>
        public static ScopeFrame Public { get; } = new ScopeFrame("", 0UL, Vector3.zero);

        /// <summary>Every frame this process holds, the public one first.</summary>
        public static IEnumerable<ScopeFrame> All
        {
            get
            {
                yield return Public;
                foreach (var frame in ByInstance.Values) yield return frame;
            }
        }

        /// <summary>Scoped frames only (the public one is always there and is not one of these).</summary>
        public static int ScopedCount => ByInstance.Count;

        /// <summary>Raised after any frame moved: the frame and its delta. The public frame reports here too.</summary>
        public static event Action<ScopeFrame, Vector3> AnyShifted;

        internal static void RaiseShifted(ScopeFrame frame, Vector3 delta) => AnyShifted?.Invoke(frame, delta);

        static ScopeFrames()
        {
            WorldOrigin.Shifted += delta => { Public.Raise(delta); AnyShifted?.Invoke(Public, delta); };
        }

        /// <summary>Whether <paramref name="instanceId"/> has a frame of its own here (false for the public world and for any scope that shares it).</summary>
        public static bool HasFrame(ulong instanceId)
        {
            instanceId = Resolve(instanceId);
            return instanceId != 0 && ByInstance.ContainsKey(instanceId);
        }

        /// <summary>Instance scopes that share another scope's frame here (a client's instance shares its host's, D11).</summary>
        private static readonly Dictionary<ulong, ulong> SharedWith = new Dictionary<ulong, ulong>();

        /// <summary>The scope whose frame <paramref name="instanceId"/> lives in: itself, or the host it shares a frame with.</summary>
        public static ulong Resolve(ulong instanceId)
        {
            for (int hops = 0; hops < 8 && instanceId != 0 && SharedWith.Count > 0 && SharedWith.TryGetValue(instanceId, out var host); hops++)
                instanceId = host;
            return instanceId;
        }

        /// <summary>Whether <paramref name="instanceId"/> shares the frame of the scope it was entered from (<see cref="Share"/>).</summary>
        public static bool IsShared(ulong instanceId) => instanceId != 0 && SharedWith.ContainsKey(instanceId);

        /// <summary>
        /// Make an instance scope live in <paramref name="hostInstanceId"/>'s frame (0: the public frame), and move with it,
        /// as every instance did before NEB-426. A client does this for an instance entered from a scope it is in, so the
        /// instance is drawn exactly where it is relative to that world (a doorway looks through to the right place, both
        /// ways) and a crossing does not move the pawn in Unity; the client keeps that frame's origin near its pawn, so
        /// it stays precise (<c>docs/scope-frames.md</c> D11). Ignored for a scope that already has or shares a frame.
        /// <para>
        /// NEB-438: it shares the frame of the scope that owns it (<see cref="Resolve"/> of the host), not the host itself, so an
        /// instance entered from an instance entered from a world keeps the world's frame when the instance between them leaves
        /// this process: a chain of shares would stop at the one that left, which has no frame, and put the rest in the public one.
        /// </para>
        /// </summary>
        public static void Share(ulong instanceId, ulong hostInstanceId)
        {
            if (instanceId == 0 || instanceId == hostInstanceId || ByInstance.ContainsKey(instanceId) || SharedWith.ContainsKey(instanceId)) return;
            ulong owner = Resolve(hostInstanceId);
            if (owner == instanceId) return; // never a loop
            SharedWith[instanceId] = owner;
        }

        /// <summary>
        /// The frame <paramref name="instanceId"/>'s containers live in: its own when it has one, the public frame
        /// otherwise. Never null, so every caller has one answer to convert with.
        /// </summary>
        public static ScopeFrame Of(ulong instanceId)
        {
            instanceId = Resolve(instanceId);
            return instanceId != 0 && ByInstance.TryGetValue(instanceId, out var frame) ? frame : Public;
        }

        /// <summary>The frame of a scope key; the public frame for <c>""</c> and for a scope with none of its own.</summary>
        public static ScopeFrame Of(string scopeKey) =>
            !string.IsNullOrEmpty(scopeKey) && ByScope.TryGetValue(scopeKey, out var frame) ? frame : Public;

        /// <summary>
        /// The id of the frame a scope's containers move with: the scope's own id when it has a frame, 0 (the public
        /// frame) otherwise. This is the key an origin shift is addressed to.
        /// </summary>
        public static ulong FrameIdOf(ulong instanceId)
        {
            instanceId = Resolve(instanceId);
            return instanceId != 0 && ByInstance.ContainsKey(instanceId) ? instanceId : 0UL;
        }

        /// <summary>
        /// Give a scope a frame of its own, or return the one it has. The public world's is <see cref="Public"/> and
        /// is never created here. The cell size is the scope's grid's; a later call with a different one updates it
        /// (a definition is validated once at activation, so this only ever refines a frame made from an inference).
        /// </summary>
        public static ScopeFrame Ensure(string scopeKey, ulong instanceId, Vector3 cellSize)
        {
            if (instanceId == 0 || string.IsNullOrEmpty(scopeKey)) return Public;
            // An instance frame pinned before this process knew the scope has a grid gives way to the grid's own
            // (docs/scope-frames.md D11); the activation's zero-delta shift re-places the containers (D5).
            if (ByInstance.TryGetValue(instanceId, out var pinned) && pinned.IsPinned)
            {
                // Its clusters stood about the pinned frame's cells; the activation's shift re-places every container about the grid's.
                ScopeFrame.Clusters?.Forget(instanceId);
                Unpin(instanceId);
            }
            SharedWith.Remove(instanceId);
            if (ByInstance.TryGetValue(instanceId, out var frame))
            {
                if (cellSize.x > 0f && cellSize.y > 0f && cellSize.z > 0f) frame.CellSize = cellSize;
                return frame;
            }
            frame = new ScopeFrame(scopeKey, instanceId, cellSize);
            ByInstance[instanceId] = frame;
            ByScope[scopeKey] = frame;
            return frame;
        }

        /// <summary>
        /// The cell size of an instance scope's pinned frame when the public world has no definition to borrow one from.
        /// Any value works; this one keeps the instance within about 900 m of Unity's origin.
        /// </summary>
        public const float PinnedCellSize = 1024f;

        /// <summary>
        /// Give an instance scope (a room, a dungeon, an interior: anything that is not a scoped grid) a frame of its own,
        /// pinned so that the absolute point (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>), in double, sits near Unity's origin, or return the frame it already has
        /// (<c>docs/scope-frames.md</c> D11). The pin is a cell of the public world's lattice (its cell size, or
        /// <see cref="PinnedCellSize"/> without a world definition), rounded to the nearest: so while this process's public
        /// origin is at that same cell, the instance's frame and the public one coincide exactly and nothing about where
        /// the instance appears relative to the public world changes. A pinned frame never shifts. Frames are local to a
        /// process, so a worker and a client may pin the same instance differently and still agree on every absolute
        /// coordinate (D4).
        /// </summary>
        public static ScopeFrame Pin(string scopeKey, ulong instanceId, double x, double y, double z)
        {
            if (instanceId == 0) return Public;
            if (ByInstance.TryGetValue(instanceId, out var existing)) return existing;
            if (SharedWith.ContainsKey(instanceId)) return Of(instanceId);
            var world = WorldOrigin.Definition;
            var size = world != null ? world.CellSize : Vector3.zero;
            if (!(size.x > 0f && size.y > 0f && size.z > 0f)) size = new Vector3(PinnedCellSize, PinnedCellSize, PinnedCellSize);
            var cell = new Vector3Int(PinAxis(x, size.x), PinAxis(y, size.y), PinAxis(z, size.z));
            var frame = ScopeFrame.Pinned(scopeKey ?? "", instanceId, size, cell);
            ByInstance[instanceId] = frame;
            if (!string.IsNullOrEmpty(scopeKey)) ByScope[scopeKey] = frame;
            return frame;
        }

        private static int PinAxis(double origin, float cellSize)
        {
            double c = Math.Round(origin / cellSize);
            return c > int.MaxValue ? int.MaxValue : c < int.MinValue ? int.MinValue : (int)c;
        }

        /// <summary>Forget an instance scope's pinned frame (its last container here went away). Any other frame is left alone.</summary>
        public static void Unpin(ulong instanceId)
        {
            if (SharedWith.Remove(instanceId)) return;
            if (!ByInstance.TryGetValue(instanceId, out var frame) || !frame.IsPinned) return;
            ByInstance.Remove(instanceId);
            if (!string.IsNullOrEmpty(frame.ScopeKey) && ByScope.TryGetValue(frame.ScopeKey, out var named) && named == frame) ByScope.Remove(frame.ScopeKey);
        }

        /// <summary>Forget a scope's frame (its last container went away). The public frame cannot be removed.</summary>
        public static void Remove(string scopeKey)
        {
            if (string.IsNullOrEmpty(scopeKey) || !ByScope.TryGetValue(scopeKey, out var frame)) return;
            ByScope.Remove(scopeKey);
            ByInstance.Remove(frame.InstanceId);
        }

        /// <summary>New play session, or the world was unloaded: every scoped frame goes, the public one is reset by <see cref="WorldOrigin.Reset"/>.</summary>
        internal static void Clear()
        {
            SharedWith.Clear();
            ByInstance.Clear();
            ByScope.Clear();
        }
    }
}
