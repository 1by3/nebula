using System;
using System.Collections.Generic;
using UnityEngine;

namespace Nebula
{
    // Claims (docs/frame-clusters.md D12, M2b): on a worker, each cluster of a frame with several takes its own region of
    // simulation space, a box on a lattice of the frame's ClusterReach that holds every member, padded by half the reach
    // beyond the cells they occupy, and meets no other cluster's. Two members of different clusters are then at least the
    // reach apart in simulation space, as they are in the frame, and a simulation-space position names one cluster.
    public static partial class PhysicsFrames
    {
        /// <summary>Claims are laid out (tests switch them off to compare with M2's layout).</summary>
        internal static bool ClaimsEnabled = true;

        /// <summary>Passes an empty cluster reserved for a place is kept waiting for something to stand there.</summary>
        internal const int ReservedPasses = 4;

        /// <summary>
        /// Whether <paramref name="frame"/>'s clusters take claims on this process: a worker that may give it more than
        /// one. Always, there, for a frame whose clusters share a scene (D20): the claims are all that keeps them apart.
        /// </summary>
        internal static bool ClaimsFor(PhysicsFrame frame) => (ClaimsEnabled || frame.SharesScene) && CanAddClusters(frame);

        /// <summary>Re-entry guard: a claim being laid out moves members, whose behaviours may place more.</summary>
        private static int _fitting;

        // ---- lookups

        /// <summary>The cluster whose claim holds <paramref name="position"/>, else the nearest claim's (with a warning once per call site).</summary>
        internal static FrameCluster ClaimHolding(PhysicsFrame frame, Vector3 position, bool warn = false, bool arrive = false)
        {
            var p = Double3.From(position);
            var cell = CellOf(p, frame.ClaimUnit);
            if (frame.ClaimCells.TryGetValue(cell, out var c)) return c;
            if (frame.ReservedClaims.TryGetValue(cell, out var r))
            {
                if (arrive) return Arrive(frame, r);
                Touch(frame, r);
            }
            FrameCluster best = null;
            double bestDistance = double.MaxValue;
            var clusters = frame.Clusters;
            for (int i = 0; i < clusters.Count; i++)
            {
                var k = clusters[i];
                if (!k.HasClaim) continue;
                double d = BoxDistance(p, k.ClaimLo, k.ClaimLo + k.ClaimSize, frame.ClaimUnit);
                if (d < bestDistance) { bestDistance = d; best = k; }
            }
            if (best == null) return frame.Primary;
            if (!warn) return best;
            WarnOnce($"{frame}: the simulation-space position {position} is in no cluster's region, read in the nearest cluster's ({frame.IndexOfCluster(best)}). Convert positions of things outside the frame's clusters inside a callback for an entity, or through FrameCluster (docs/frame-clusters.md D12).", false);
            return best;
        }

        /// <summary>
        /// The cluster a frame-local place converts through with no current cluster: the one with a cell within half the
        /// reach of it, else the first cluster of an empty frame, else a cluster reserved for the place.
        /// </summary>
        internal static FrameCluster ClusterForPlace(PhysicsFrame frame, Double3 local)
        {
            var near = ClusterWithin(frame, local);
            if (near != null) return near;
            if (ReservedFor(frame, local, out var r)) return Arrive(frame, r);
            var clusters = frame.Clusters;
            if (clusters.Count == 1 && (clusters[0].Root == null || clusters[0].Root.childCount == 0)) return clusters[0];
            return Reserve(frame, local);
        }

        /// <summary><see cref="PhysicsFrame.ClaimExit"/>: a slab test against the claim (D20).</summary>
        internal static float ClaimExit(PhysicsFrame frame, Vector3 origin, Vector3 direction)
        {
            double unit = frame.ClaimUnit;
            if (unit <= 0.0) return float.PositiveInfinity;
            double length = Math.Sqrt((double)direction.x * direction.x + (double)direction.y * direction.y + (double)direction.z * direction.z);
            if (length <= 0.0) return 0f;
            var p = Double3.From(origin);
            Vector3Int lo, size;
            var current = CurrentFor(frame);
            if (current != null && current.HasClaim) { lo = current.ClaimLo; size = current.ClaimSize; }
            else
            {
                var cell = CellOf(p, unit);
                if (frame.ClaimCells.TryGetValue(cell, out var held)) { lo = held.ClaimLo; size = held.ClaimSize; }
                else if (frame.ReservedClaims.TryGetValue(cell, out var r)) { lo = r.ClaimLo; size = r.ClaimSize; }
                else
                {
                    FrameCluster best = null;
                    double bestDistance = double.MaxValue;
                    var clusters = frame.Clusters;
                    for (int i = 0; i < clusters.Count; i++)
                    {
                        var k = clusters[i];
                        if (!k.HasClaim) continue;
                        double d = BoxDistance(p, k.ClaimLo, k.ClaimLo + k.ClaimSize, unit);
                        if (d < bestDistance) { bestDistance = d; best = k; }
                    }
                    if (best == null) return float.PositiveInfinity;
                    lo = best.ClaimLo;
                    size = best.ClaimSize;
                }
            }
            double x0 = lo.x * unit, y0 = lo.y * unit, z0 = lo.z * unit;
            double x1 = (lo.x + size.x) * unit, y1 = (lo.y + size.y) * unit, z1 = (lo.z + size.z) * unit;
            // Outside the claim (a fast mover before the next pass grows it): the claim widened by half the reach, whose
            // edge is the nearest any other cluster's cells come.
            if (p.X < x0 || p.Y < y0 || p.Z < z0 || p.X > x1 || p.Y > y1 || p.Z > z1)
            {
                double half = ReachOf(frame) * 0.5;
                x0 -= half; y0 -= half; z0 -= half;
                x1 += half; y1 += half; z1 += half;
                if (p.X < x0 || p.Y < y0 || p.Z < z0 || p.X > x1 || p.Y > y1 || p.Z > z1) return 0f;
            }
            double dx = direction.x / length, dy = direction.y / length, dz = direction.z / length;
            double t = double.MaxValue;
            if (dx > 0.0) t = Math.Min(t, (x1 - p.X) / dx); else if (dx < 0.0) t = Math.Min(t, (x0 - p.X) / dx);
            if (dy > 0.0) t = Math.Min(t, (y1 - p.Y) / dy); else if (dy < 0.0) t = Math.Min(t, (y0 - p.Y) / dy);
            if (dz > 0.0) t = Math.Min(t, (z1 - p.Z) / dz); else if (dz < 0.0) t = Math.Min(t, (z0 - p.Z) / dz);
            // Rounded down a little, so a float query of this length ends inside the region.
            return (float)Math.Max(0.0, t - 1e-3);
        }

        // ---- light reservations (docs/frame-clusters.md 8e)

        /// <summary>
        /// A place reserved for a frame-local point near no cluster: a claim and the mapping a cluster there will have,
        /// but no cluster and no scene until something arrives (<see cref="Arrive"/>).
        /// </summary>
        internal sealed class Reservation
        {
            /// <summary>The cluster-grid cell of the place.</summary>
            internal Vector3Int Cell;
            internal Vector3Int ClaimLo, ClaimSize;
            /// <summary>The cluster's <see cref="FrameCluster.MemberOrigin"/> once it is made.</summary>
            internal Double3 MemberOrigin;
            internal long LastUsed;
            internal int PassesLeft;
        }

        /// <summary>
        /// The most reservations a frame holds at once (<see cref="PhysicsFrame.LocalToSimulation(Double3)"/> for points
        /// near no cluster). Past it, the least recently used one goes, and a position converted for it is then read
        /// through the nearest claim, with the warning for a position in no cluster's region. 64 by default.
        /// </summary>
        public static int ReservationCap = 64;

        private static readonly Stack<Reservation> _reservationPool = new Stack<Reservation>();

        /// <summary>The offset of simulation space from frame-local for a light reservation: a worker's root is at the identity.</summary>
        internal static Double3 OffsetOf(Reservation r) => new Double3(-r.MemberOrigin.X, -r.MemberOrigin.Y, -r.MemberOrigin.Z);

        /// <summary>The live reservation whose place is <paramref name="local"/>'s cluster-grid cell.</summary>
        internal static bool ReservedFor(PhysicsFrame frame, Double3 local, out Reservation r)
        {
            r = null;
            if (frame.Reservations.Count == 0) return false;
            if (!frame.ReservedPlaces.TryGetValue(CellOf(local, ReachOf(frame)), out r)) return false;
            Touch(frame, r);
            return true;
        }

        /// <summary>The live reservation whose claim holds a simulation-space position.</summary>
        internal static bool ReservationHolding(PhysicsFrame frame, Vector3 position, out Reservation r)
        {
            r = null;
            if (frame.Reservations.Count == 0) return false;
            var cell = CellOf(Double3.From(position), frame.ClaimUnit);
            if (frame.ClaimCells.ContainsKey(cell)) return false;
            if (!frame.ReservedClaims.TryGetValue(cell, out r)) return false;
            Touch(frame, r);
            return true;
        }

        private static void Touch(PhysicsFrame frame, Reservation r)
        {
            r.LastUsed = ++frame.ReservationClock;
            r.PassesLeft = ReservedPasses;
        }

        /// <summary>Off: every reservation is a cluster with its scene, as before NEB-512 (for tests measuring the difference).</summary>
        internal static bool LightReservations = true;

        /// <summary>
        /// The offset for a frame-local point near no cluster and no reservation, reserving a place for it: a light
        /// reservation once the frame has claims, else (a frame of one cluster, or one that keeps its origin level) an
        /// empty cluster as before.
        /// </summary>
        internal static Double3 OffsetForPlace(PhysicsFrame frame, Double3 local)
        {
            if (!LightReservations || frame.ClaimUnit <= 0.0 || frame.KeepOriginLevel || frame.ClaimUnit != ReachOf(frame)) return frame.OffsetOf(Reserve(frame, local));
            return OffsetOf(ReserveLight(frame, local));
        }

        private static readonly List<Reservation> _droppedScratch = new List<Reservation>();

        /// <summary>A light reservation for <paramref name="local"/>'s cell, from the places beyond the populated claims.</summary>
        private static Reservation ReserveLight(PhysicsFrame frame, Double3 local)
        {
            double reach = ReachOf(frame);
            var cell = CellOf(local, reach);
            if (frame.Reservations.Count >= Math.Max(1, ReservationCap))
            {
                Reservation oldest = null;
                for (int i = 0; i < frame.Reservations.Count; i++)
                    if (oldest == null || frame.Reservations[i].LastUsed < oldest.LastUsed) oldest = frame.Reservations[i];
                DropReservation(frame, oldest);
            }
            var size = new Vector3Int(2, 2, 2);
            var lo = FreeBeyondPopulated(frame, size);
            var r = _reservationPool.Count > 0 ? _reservationPool.Pop() : new Reservation();
            r.Cell = cell;
            r.ClaimLo = lo;
            r.ClaimSize = size;
            double unit = frame.ClaimUnit;
            r.MemberOrigin = new Double3(cell.x * reach - (lo.x * unit + reach * 0.5), cell.y * reach - (lo.y * unit + reach * 0.5), cell.z * reach - (lo.z * unit + reach * 0.5));
            frame.Reservations.Add(r);
            frame.ReservedPlaces[cell] = r;
            for (int x = lo.x; x < lo.x + size.x; x++)
                for (int y = lo.y; y < lo.y + size.y; y++)
                    for (int z = lo.z; z < lo.z + size.z; z++)
                        frame.ReservedClaims[new Vector3Int(x, y, z)] = r;
            Touch(frame, r);
            return r;
        }

        /// <summary>Give a light reservation back (unused, recycled, or made into a cluster).</summary>
        private static void DropReservation(PhysicsFrame frame, Reservation r)
        {
            if (r == null || !frame.Reservations.Remove(r)) return;
            if (frame.ReservedPlaces.TryGetValue(r.Cell, out var o) && o == r) frame.ReservedPlaces.Remove(r.Cell);
            for (int x = r.ClaimLo.x; x < r.ClaimLo.x + r.ClaimSize.x; x++)
                for (int y = r.ClaimLo.y; y < r.ClaimLo.y + r.ClaimSize.y; y++)
                    for (int z = r.ClaimLo.z; z < r.ClaimLo.z + r.ClaimSize.z; z++)
                    {
                        var k = new Vector3Int(x, y, z);
                        if (frame.ReservedClaims.TryGetValue(k, out var q) && q == r) frame.ReservedClaims.Remove(k);
                    }
            frame.PlaceCursor.Clear();
            frame.ReservationCursor = -1;
            _reservationPool.Push(r);
        }

        private static void ClearReservations(PhysicsFrame frame)
        {
            for (int i = frame.Reservations.Count - 1; i >= 0; i--) _reservationPool.Push(frame.Reservations[i]);
            frame.Reservations.Clear();
            frame.ReservedPlaces.Clear();
            frame.ReservedClaims.Clear();
            frame.ReservationCursor = -1;
        }

        /// <summary>Something arrives at a light reservation: it becomes a cluster with that claim and mapping, pending as before.</summary>
        internal static FrameCluster Arrive(PhysicsFrame frame, Reservation r)
        {
            var cell = r.Cell;
            var lo = r.ClaimLo;
            var size = r.ClaimSize;
            var origin = r.MemberOrigin;
            DropReservation(frame, r);
            var c = NewCluster(frame, origin);
            c.Origin = origin;
            c.MemberOrigin = origin;
            c.Pending = ReservedPasses;
            c.ReservedCell = cell;
            c.Cells.Add(cell);
            frame.CellOwnersDirty = true;
            SetClaim(frame, c, lo, size);
            return c;
        }

        /// <summary>
        /// The free lattice box of <paramref name="size"/> nearest Unity's origin among those beyond every populated
        /// claim, so reservations never take the places populated clusters would grow into.
        /// </summary>
        private static Vector3Int FreeBeyondPopulated(PhysicsFrame frame, Vector3Int size)
        {
            var places = PlacesFor(size);
            int from = frame.ReservationCursor;
            if (from < 0)
            {
                double far = 0.0;
                var clusters = frame.Clusters;
                for (int i = 0; i < clusters.Count; i++)
                {
                    var c = clusters[i];
                    if (!c.HasClaim) continue;
                    double hx = c.ClaimSize.x * 0.5, hy = c.ClaimSize.y * 0.5, hz = c.ClaimSize.z * 0.5;
                    far = Math.Max(far, CentreDistance(c.ClaimLo, c.ClaimSize) + Math.Sqrt(hx * hx + hy * hy + hz * hz));
                }
                // Doubled centres: a 2-cell box's centre sits beyond the populated ones by its own half-diagonal and a cell.
                double edge = 2.0 * (far + Math.Sqrt(3.0) + 1.0);
                long edge2 = (long)Math.Ceiling(edge * edge);
                int a = 0, b = places.Count;
                while (a < b)
                {
                    int m = (a + b) / 2;
                    var d = places[m];
                    if ((long)d.x * d.x + (long)d.y * d.y + (long)d.z * d.z < edge2) a = m + 1; else b = m;
                }
                from = a;
            }
            for (int i = from; i < places.Count; i++)
            {
                var d = places[i];
                var lo = new Vector3Int((d.x - size.x) / 2, (d.y - size.y) / 2, (d.z - size.z) / 2);
                if (!Free(frame, lo, size, null)) continue;
                frame.ReservationCursor = i;
                return lo;
            }
            frame.ReservationCursor = places.Count;
            return NearestFree(frame, size, null, null);
        }

        /// <summary>The cluster with a cell within half of <see cref="PhysicsFrame.ClusterReach"/> of <paramref name="local"/> (the nearest), or null.</summary>
        internal static FrameCluster ClusterWithin(PhysicsFrame frame, Double3 local)
        {
            double reach = ReachOf(frame);
            RefreshCellOwners(frame);
            var cell = CellOf(local, reach);
            FrameCluster best = null;
            double bestDistance = reach * 0.5;
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                    {
                        var k = new Vector3Int(cell.x + x, cell.y + y, cell.z + z);
                        if (!frame.CellOwners.TryGetValue(k, out var c)) continue;
                        double d = BoxDistance(local, k, k + Vector3Int.one, reach);
                        if (d < bestDistance || (best == null && d <= bestDistance)) { bestDistance = d; best = c; }
                    }
            return best;
        }

        private static void RefreshCellOwners(PhysicsFrame frame)
        {
            if (!frame.CellOwnersDirty) return;
            frame.CellOwnersDirty = false;
            var owners = frame.CellOwners;
            owners.Clear();
            var clusters = frame.Clusters;
            for (int i = 0; i < clusters.Count; i++)
            {
                EnsureCells(clusters[i]);
                foreach (var cell in clusters[i].Cells) owners.TryAdd(cell, clusters[i]);
            }
        }

        /// <summary>Distance from <paramref name="p"/> to the box of lattice cells <paramref name="lo"/> (inclusive) to <paramref name="hi"/> (exclusive) of side <paramref name="unit"/>.</summary>
        private static double BoxDistance(Double3 p, Vector3Int lo, Vector3Int hi, double unit)
        {
            double dx = Math.Max(0.0, Math.Max(lo.x * unit - p.X, p.X - hi.x * unit));
            double dy = Math.Max(0.0, Math.Max(lo.y * unit - p.Y, p.Y - hi.y * unit));
            double dz = Math.Max(0.0, Math.Max(lo.z * unit - p.Z, p.Z - hi.z * unit));
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static readonly HashSet<string> _warnedSites = new HashSet<string>();
        private static float _lastWalk = float.NegativeInfinity;

        /// <summary>The least time, in seconds, between two stack walks of <see cref="WarnOnce"/>. Tests set it to zero.</summary>
        internal static float WarnWalkInterval = 0.5f;

        /// <summary>Forget the call sites warned about (tests).</summary>
        internal static void ResetWarnings()
        {
            _warnedSites.Clear();
            _lastWalk = float.NegativeInfinity;
        }

        /// <summary>
        /// A frame-wide member was read with several clusters and no current one (D7): warn the call site once. Called
        /// only from the Editor and development builds (<see cref="PhysicsFrame.Answering"/>).
        /// </summary>
        internal static void WarnAmbiguousRead(PhysicsFrame frame) =>
            WarnOnce($"{frame} has {frame.Clusters.Count} clusters and none is current here, so a frame-wide member (Root, Scene, PhysicsScene, Origin, ContentRoot) answered for its primary cluster, which may not be where this code works. Use frame.PhysicsSceneAt(position) or frame.SimulationToLocalPrecise(position) for a position, frame.ClusterOf(component) for a thing, or wrap the code in using (PhysicsFrames.Near(entity)) (docs/frame-clusters.md D7).", false);

        /// <summary>
        /// Warn once per call site outside Nebula (development builds and the Editor only). With
        /// <paramref name="nebulaSites"/> false, a call made by Nebula alone (no game frame on the stack) is not warned.
        /// </summary>
        internal static void WarnOnce(string message, bool nebulaSites = true)
        {
            if (!Debug.isDebugBuild && !Application.isEditor) return;
            // A stack walk costs tens of microseconds: at most one every half second, and none after 64 sites.
            float now = Time.realtimeSinceStartup;
            if (_warnedSites.Count >= 64 || now - _lastWalk < WarnWalkInterval) return;
            _lastWalk = now;
            var trace = new System.Diagnostics.StackTrace(2, false);
            string site = SiteOf(trace, typeof(PhysicsFrames).Assembly, SiteFrames, nebulaSites);
            if (site == null) return;
            if (!_warnedSites.Add(site)) return;
            NebulaLog.Warn($"{message} (at {site})");
        }

        /// <summary>How many frames of game code name a call site of <see cref="WarnOnce"/>: one helper called from many places is warned for each.</summary>
        internal const int SiteFrames = 3;

        /// <summary>
        /// A call site for a once-per-site warning: the nearest <paramref name="depth"/> frames outside
        /// <paramref name="library"/>, innermost first; with none (a call Nebula made alone), null unless
        /// <paramref name="librarySites"/>, and then the nearest frame outside the type that called the library.
        /// </summary>
        internal static string SiteOf(System.Diagnostics.StackTrace trace, System.Reflection.Assembly library, int depth, bool librarySites)
        {
            System.Text.StringBuilder site = null;
            int found = 0;
            for (int i = 0; i < trace.FrameCount && found < depth; i++)
            {
                var frame = trace.GetFrame(i);
                var method = frame.GetMethod();
                if (method == null || method.DeclaringType == null || method.DeclaringType.Assembly == library) continue;
                site = site == null ? new System.Text.StringBuilder() : site.Append(" < ");
                site.Append(method.DeclaringType.FullName).Append('.').Append(method.Name).Append('@').Append(frame.GetILOffset());
                found++;
            }
            if (site != null) return site.ToString();
            if (!librarySites || trace.FrameCount == 0) return null;
            var caller = trace.GetFrame(0).GetMethod()?.DeclaringType;
            for (int i = 0; i < trace.FrameCount; i++)
            {
                var frame = trace.GetFrame(i);
                var method = frame.GetMethod();
                if (method == null || method.DeclaringType == caller) continue;
                return $"{method.DeclaringType?.FullName}.{method.Name}@{frame.GetILOffset()}";
            }
            var first = trace.GetFrame(0).GetMethod();
            return first != null ? $"{first.DeclaringType?.FullName}.{first.Name}@{trace.GetFrame(0).GetILOffset()}" : "?";
        }

        // ---- reservations

        /// <summary>
        /// An empty cluster reserved for the frame-local place <paramref name="local"/> near no cluster: it owns the
        /// place's cell and claims room for it, so a position converted through it and put back stands at the place.
        /// Released after <see cref="ReservedPasses"/> passes unless something comes.
        /// </summary>
        private static FrameCluster Reserve(PhysicsFrame frame, Double3 local)
        {
            var c = NewCluster(frame, local);
            c.Pending = ReservedPasses;
            c.ReservedCell = CellOf(local, ReachOf(frame));
            c.Cells.Add(c.ReservedCell);
            frame.CellOwnersDirty = true;
            Claim(frame, c);
            return c;
        }

        /// <summary>How many entities <see cref="KeepInClaims"/> has moved into another cluster (for tests and profiling).</summary>
        internal static long KeptInClaims;

        /// <summary>
        /// After the entity callbacks and before the scenes step: an authoritative entity whose simulation position is
        /// outside its cluster's claim (a game wrote a far position inside its callback) is placed where it now is in
        /// frame-local terms, in the cluster that owns that point (reserving one if none), as
        /// <see cref="NetworkIdentity.PlaceInFrame(Container, Double3, Quaternion)"/> would. One that is still within half
        /// the reach of its own cluster's cells (an ordinary walk or a fast mover over the claim's edge) stays: the next
        /// pass grows the claim. Nothing to do when no frame has claims; otherwise one claim look-up an entity, and no
        /// allocation unless something moves (docs/frame-clusters.md §8e).
        /// </summary>
        internal static void KeepInClaims(IReadOnlyList<NetworkIdentity> entities)
        {
            if (RendersFrames) return;
            bool any = false;
            for (int i = 0; i < Frames.Count && !any; i++) any = Frames[i].ClaimCells.Count > 0;
            if (!any) return;
            for (int i = 0; i < entities.Count; i++)
            {
                // Reference tests, not Unity's overloaded ==: this runs for every entity every tick.
                var e = entities[i];
                if (e == null) continue; // destroyed this tick: its transform would throw
                var container = e.Container;
                if (ReferenceEquals(container, null)) continue;
                var space = container.InnerSpace;
                var frame = !ReferenceEquals(space, null) && space.OwnPhysicsFrame ? space.Frame : null;
                if (ReferenceEquals(frame, null) || frame.ClaimCells.Count == 0) continue;
                var t = e.transform;
                var p = t.position;
                if (frame.ClaimCells.TryGetValue(CellOf(Double3.From(p), frame.ClaimUnit), out var held))
                {
                    var root = held.Root;
                    if (!ReferenceEquals(root, null))
                    {
                        var parent = t.parent;
                        if (ReferenceEquals(parent, root) || (!ReferenceEquals(parent, null) && IsUnder(parent, root))) continue;
                    }
                }
                if (container == null) continue; // its container destroyed this tick
                var own = frame.ClusterUnder(t);
                if (own == null) continue; // not under a cluster's root: a scene entity, posed through the frame
                // Inside a container of its own that is still around it (one too large to claim more than its centre cell).
                if (container != space && container.Contains(p)) continue;
                PoseInSpace(t, space, out var local, out var rotation, out _);
                var near = ClusterWithin(frame, local);
                if (near == own) continue;
                // Alone in its cluster and nobody's place: the claim goes with it, an origin shift of its cluster (D15).
                if (near == null && FollowClaims && FollowWithClaim(own, t, p))
                {
                    FollowedClaims++;
                    continue;
                }
                KeptInClaims++;
                e.PlaceInFrame(space, local, rotation);
            }
        }

        /// <summary>Off: a lone member out of its claim is moved like any other, as before NEB-508 (for tests comparing the two).</summary>
        internal static bool FollowClaims = true;

        /// <summary>How many times <see cref="KeepInClaims"/> moved a lone member's cluster with it instead of moving the member (D15).</summary>
        internal static long FollowedClaims;

        /// <summary>
        /// When the member <paramref name="t"/> hangs under is the only member of <paramref name="cluster"/>, shift the
        /// cluster's origin so that <paramref name="p"/>, where <paramref name="t"/> stands in simulation space, is at the
        /// centre of the cluster's claim again: a ship alone at 10^6 m/s keeps one cluster and one scene however far it
        /// goes between passes (<c>docs/frame-clusters.md</c> D15). False, and nothing done, otherwise.
        /// </summary>
        private static bool FollowWithClaim(FrameCluster cluster, Transform t, Vector3 p)
        {
            if (!cluster.HasClaim || cluster.Root == null || cluster.Members.Count != 1) return false;
            var member = cluster.Members[0];
            if (member == null || (member != t && !IsUnder(t, member))) return false;
            double unit = cluster.Frame.ClaimUnit;
            var centre = new Double3((cluster.ClaimLo.x + cluster.ClaimSize.x * 0.5) * unit, (cluster.ClaimLo.y + cluster.ClaimSize.y * 0.5) * unit,
                (cluster.ClaimLo.z + cluster.ClaimSize.z * 0.5) * unit);
            var away = Double3.From(p) - centre;
            ShiftOrigin(cluster, cluster.Origin + away);
            return true;
        }

        /// <summary>Count down the reservations; one something stands in is an ordinary cluster from here on.</summary>
        private static void AgeReservations(PhysicsFrame frame)
        {
            for (int i = frame.Reservations.Count - 1; i >= 0; i--)
                if (--frame.Reservations[i].PassesLeft <= 0) DropReservation(frame, frame.Reservations[i]);
            var clusters = frame.Clusters;
            for (int i = 0; i < clusters.Count; i++)
            {
                var c = clusters[i];
                if (c.Pending == 0) continue;
                if (c.Root != null && c.Root.childCount > 0) c.Pending = 0;
                else c.Pending--;
            }
        }

        /// <summary>A pending cluster keeps its reserved cell when the cells are worked out again from the members.</summary>
        private static void KeepReserved(PhysicsFrame frame)
        {
            var clusters = frame.Clusters;
            for (int i = 0; i < clusters.Count; i++)
                if (clusters[i].Pending > 0 && clusters[i].Root != null && clusters[i].Root.childCount == 0) clusters[i].Cells.Add(clusters[i].ReservedCell);
        }

        // ---- laying out claims

        /// <summary>
        /// Bring the frame's claims in line with its clusters: none with one cluster; with several, each cluster with
        /// members or a reserved place holds one (taken when the frame gets its second cluster, kept on the lattice of the
        /// reach at the time). False when the frame has no claims.
        /// </summary>
        private static bool EnsureClaims(PhysicsFrame frame)
        {
            if (!ClaimsFor(frame) || frame.Clusters.Count < 2)
            {
                if (frame.ClaimUnit > 0.0) ClearClaims(frame);
                return false;
            }
            double reach = ReachOf(frame);
            if (frame.ClaimUnit == reach) return true;
            ClearClaims(frame);
            frame.ClaimUnit = reach;
            FitClaims(frame);
            return true;
        }

        private static void ClearClaims(PhysicsFrame frame)
        {
            frame.ClaimUnit = 0.0;
            frame.ClaimCells.Clear();
            ClearReservations(frame);
            frame.PlaceCursor.Clear();
            var clusters = frame.Clusters;
            for (int i = 0; i < clusters.Count; i++) clusters[i].HasClaim = false;
        }

        /// <summary>Give <paramref name="c"/> the claim its cells need now (entering claims first when the frame has none).</summary>
        private static void Claim(PhysicsFrame frame, FrameCluster c)
        {
            if (frame.ClaimUnit <= 0.0)
            {
                EnsureClaims(frame); // lays every cluster out, c too
                return;
            }
            if (EnsureClaims(frame)) FitClaim(frame, c);
        }

        private static readonly List<FrameCluster> _toFit = new List<FrameCluster>();
        private static readonly List<long> _toFitWeight = new List<long>();

        /// <summary>
        /// Lay out every cluster's claim for its cells: first each claim that still holds its cluster's cells shrinks to
        /// them; then the rest, the clusters that simulate the most entities first (D41), then the most collider
        /// GameObjects (D11), and empty ones last, grow in place, move within their claim, or take a new one.
        /// </summary>
        internal static void FitClaims(PhysicsFrame frame)
        {
            if (frame.ClaimUnit <= 0.0) return;
            var clusters = frame.Clusters;
            // The anchor first: its claim is where its members are, whoever stood there (D42).
            var anchor = ChooseAnchor(frame);
            if (anchor != null) FitClaim(frame, anchor);
            _toFit.Clear();
            _toFitWeight.Clear();
            for (int i = 0; i < clusters.Count; i++)
            {
                var c = clusters[i];
                if (c == anchor) continue;
                if (!NeedOf(frame, c, out var cLo, out var cHi, out var nLo, out var nHi))
                {
                    DropClaim(frame, c);
                    continue;
                }
                if (c.HasClaim && Inside(nLo, nHi, c.ClaimLo, c.ClaimLo + c.ClaimSize) && !Drifted(frame, c, nLo, nHi - nLo))
                {
                    if (nLo != c.ClaimLo || nHi - nLo != c.ClaimSize) SetClaim(frame, c, nLo, nHi - nLo);
                    continue;
                }
                bool members = c.Root != null && c.Root.childCount > 0;
                long weight = members ? LayoutWeight(c) : -1;
                int at = 0;
                while (at < _toFit.Count && _toFitWeight[at] >= weight) at++;
                _toFit.Insert(at, c);
                _toFitWeight.Insert(at, weight);
            }
            for (int i = 0; i < _toFit.Count; i++) FitClaim(frame, _toFit[i]);
            _toFit.Clear();
            _toFitWeight.Clear();
        }

        /// <summary>
        /// The cells <paramref name="c"/> occupies (<paramref name="cLo"/> to <paramref name="cHi"/>, inclusive) and the
        /// lattice box its members need where they are now (<paramref name="nLo"/> inclusive to <paramref name="nHi"/>
        /// exclusive): the cells in simulation space, padded by half the reach. False for a cluster with no cells.
        /// </summary>
        private static bool NeedOf(PhysicsFrame frame, FrameCluster c, out Vector3Int cLo, out Vector3Int cHi, out Vector3Int nLo, out Vector3Int nHi)
        {
            cLo = cHi = nLo = nHi = default;
            if (c.Root == null) return false;
            EnsureCells(c);
            if (c.Cells.Count == 0) return false;
            bool first = true;
            foreach (var cell in c.Cells)
            {
                if (first) { cLo = cHi = cell; first = false; continue; }
                cLo = Vector3Int.Min(cLo, cell);
                cHi = Vector3Int.Max(cHi, cell);
            }
            NeedAbout(frame, c.MemberOrigin, cLo, cHi, out nLo, out nHi);
            return true;
        }

        /// <summary>The lattice box cells <paramref name="cLo"/> to <paramref name="cHi"/> need with the origin at <paramref name="a"/>.</summary>
        private static void NeedAbout(PhysicsFrame frame, Double3 a, Vector3Int cLo, Vector3Int cHi, out Vector3Int nLo, out Vector3Int nHi)
        {
            double reach = ReachOf(frame), unit = frame.ClaimUnit, half = reach * 0.5;
            nLo = new Vector3Int(Down((cLo.x * reach - a.X - half) / unit), Down((cLo.y * reach - a.Y - half) / unit), Down((cLo.z * reach - a.Z - half) / unit));
            nHi = new Vector3Int(Up(((cHi.x + 1) * reach - a.X + half) / unit), Up(((cHi.y + 1) * reach - a.Y + half) / unit), Up(((cHi.z + 1) * reach - a.Z + half) / unit));
        }

        /// <summary>
        /// A claimed cluster's origin follows what it simulates, as one cluster's does (D19), when the claim its cells need
        /// about the new origin is free (<c>docs/frame-clusters.md</c> D40): the origin moves, and the claim with it. With no
        /// room there it stays, and the cluster keeps its place in the layout. True when it moved.
        /// </summary>
        internal static bool FollowInClaims(PhysicsFrame frame, FrameCluster c, Double3 origin)
        {
            if (frame.ClaimUnit <= 0.0 || !c.HasClaim || !NeedOf(frame, c, out var cLo, out var cHi, out _, out _)) return false;
            NeedAbout(frame, origin, cLo, cHi, out var nLo, out var nHi);
            var size = nHi - nLo;
            if (Volume(size) > MaxClaimCells || !Free(frame, nLo, size, c)) return false;
            // Only towards Unity's origin's side of the layout: never to a place farther out than the claim it has.
            if (CentreDistance(nLo, size) > CentreDistance(c.ClaimLo, c.ClaimSize) + ClaimSlack(frame)) return false;
            ShiftOrigin(c, origin);
            SetClaim(frame, c, nLo, size);
            FollowedInClaims++;
            return true;
        }

        /// <summary>How many times a claimed cluster's origin followed what it simulates (D40; tests and profiling).</summary>
        internal static long FollowedInClaims;

        // ---- the anchor (docs/frame-clusters.md D42)

        /// <summary>
        /// The frame's anchor, chosen again: the cluster with members that simulates the most entities on this worker. The
        /// one that has the role keeps it until another simulates strictly more; with none, the first such cluster in the
        /// frame's order. Null when no cluster has members.
        /// </summary>
        internal static FrameCluster ChooseAnchor(PhysicsFrame frame)
        {
            var clusters = frame.Clusters;
            var held = frame.Anchor;
            if (held != null && (held.Released || held.Root == null || held.Root.childCount == 0 || frame.IndexOfCluster(held) < 0)) held = null;
            var best = held;
            int most = held != null ? SimulatedOf(held) : -1;
            for (int i = 0; i < clusters.Count; i++)
            {
                var c = clusters[i];
                if (c == held || c.Root == null || c.Root.childCount == 0) continue;
                int n = SimulatedOf(c);
                if (n > most) { best = c; most = n; }
            }
            if (held != null && best != held) AnchorChanges++;
            frame.Anchor = best;
            return best;
        }

        /// <summary>How many times a frame's anchor passed to another cluster (D42; tests and profiling).</summary>
        internal static long AnchorChanges;

        /// <summary>The entities this worker simulates in a cluster: its members that are, and those standing in its member containers.</summary>
        internal static int SimulatedOf(FrameCluster c)
        {
            EnsureInfos(c);
            var infos = c.Infos;
            int n = 0;
            for (int i = 0; i < infos.Count; i++)
            {
                var info = infos[i];
                if (info.T == null) continue;
                if (info.Id != null && info.Id.HasAuthority) n++;
                if (info.Box == null) continue;
                var entities = info.Box.Entities;
                for (int e = 0; e < entities.Count; e++) if (entities[e] != null && entities[e].HasAuthority) n++;
            }
            return n;
        }

        /// <summary>
        /// The anchor's origin follows what it simulates (D19's rule, as one cluster's does), and its claim goes with it
        /// to the box its cells need about the new origin, whoever stood there: those clusters take new places (D42).
        /// False, with nothing done, when that box is larger than a claim may be.
        /// </summary>
        internal static bool FollowAnchor(PhysicsFrame frame, FrameCluster c, Double3 origin)
        {
            if (frame.ClaimUnit <= 0.0 || !NeedOf(frame, c, out var cLo, out var cHi, out _, out _)) return false;
            NeedAbout(frame, origin, cLo, cHi, out var nLo, out var nHi);
            var size = nHi - nLo;
            if (Volume(size) > MaxClaimCells) return false;
            _fitting++;
            try { ShiftOrigin(c, origin); }
            finally { _fitting--; }
            TakeClaim(frame, c, nLo, size);
            FollowedAnchor++;
            return true;
        }

        /// <summary>How many times an anchor's origin moved with what it simulates (D42; tests and profiling).</summary>
        internal static long FollowedAnchor;

        /// <summary>
        /// Give <paramref name="c"/> the claim at <paramref name="lo"/>: every other cluster whose claim meets it loses its
        /// claim and is laid out again, at the nearest free place (an origin shift of its members).
        /// </summary>
        private static void TakeClaim(PhysicsFrame frame, FrameCluster c, Vector3Int lo, Vector3Int size)
        {
            List<FrameCluster> moved = null;
            for (int x = lo.x; x < lo.x + size.x; x++)
                for (int y = lo.y; y < lo.y + size.y; y++)
                    for (int z = lo.z; z < lo.z + size.z; z++)
                        if (frame.ClaimCells.TryGetValue(new Vector3Int(x, y, z), out var o) && o != c && (moved == null || !moved.Contains(o)))
                            (moved ??= new List<FrameCluster>()).Add(o);
            if (moved != null) for (int i = 0; i < moved.Count; i++) DropClaim(frame, moved[i]);
            SetClaim(frame, c, lo, size);
            if (moved == null) return;
            _fitting++;
            try { for (int i = 0; i < moved.Count; i++) FitClaim(frame, moved[i]); }
            finally { _fitting--; }
        }

        private static int Down(double v) => (int)Math.Floor(v + 1e-9);
        private static int Up(double v) => (int)Math.Ceiling(v - 1e-9);

        private static bool Inside(Vector3Int lo, Vector3Int hi, Vector3Int boxLo, Vector3Int boxHi) =>
            lo.x >= boxLo.x && lo.y >= boxLo.y && lo.z >= boxLo.z && hi.x <= boxHi.x && hi.y <= boxHi.y && hi.z <= boxHi.z;

        /// <summary>
        /// Give one cluster a claim that holds its cells (<see cref="FitClaims"/>' rules): keep or shrink the one it has;
        /// move within it when its cells still fit it (a lone member that crossed a cell: an origin shift, as the frame's
        /// origin following was); grow where it is when that room is free; when it is not, the cluster that simulates
        /// fewer entities (D41, then D11's colliders) takes a new claim, the free place nearest Unity's origin, this one or
        /// those in the way. The anchor's claim is always where its members are (D42). A cluster's first claim is where its members are when that is about as near as the nearest free place.
        /// Moving to a place is an origin shift for the members.
        /// </summary>
        internal static void FitClaim(PhysicsFrame frame, FrameCluster c)
        {
            if (frame.ClaimUnit <= 0.0) return;
            if (!NeedOf(frame, c, out var cLo, out var cHi, out var nLo, out var nHi))
            {
                DropClaim(frame, c);
                return;
            }
            var need = nHi - nLo;
            bool members0 = c.Root != null && c.Root.childCount > 0;
            // The anchor's claim is where its members are, about the origin that follows them: never placed by the layout,
            // never evicted; whoever stands in the way moves (D42).
            if (members0 && c == frame.Anchor && Volume(need) <= MaxClaimCells)
            {
                if (!c.HasClaim || nLo != c.ClaimLo || need != c.ClaimSize) TakeClaim(frame, c, nLo, need);
                return;
            }
            // Where its members are, inside the claim it has, while that is no farther out than the slack (D37).
            if (c.HasClaim && Inside(nLo, nHi, c.ClaimLo, c.ClaimLo + c.ClaimSize) && !(members0 && Drifted(frame, c, nLo, need)))
            {
                if (nLo != c.ClaimLo || need != c.ClaimSize) SetClaim(frame, c, nLo, need);
                return;
            }
            bool members = c.Root != null && c.Root.childCount > 0;
            bool level = frame.KeepOriginLevel;
            // The size the cells need when placed on the lattice (a half cell of padding each side); across only, in a
            // frame that keeps its origin level, whose claims sit at the height the members are at.
            var size = cHi - cLo + new Vector3Int(2, 2, 2);
            if (level) size.y = need.y;
            // A cluster whose members stand far apart between passes (until the pass splits it) would need a claim of
            // millions of cells, each written and searched: it gets none until it is split, with a warning (NEB-518).
            if (Volume(size) > MaxClaimCells || Volume(need) > MaxClaimCells)
            {
                if (!c.WarnedLargeClaim)
                {
                    c.WarnedLargeClaim = true;
                    NebulaLog.Warn($"{frame}: a cluster's members ({MembersOf(c)}) stand {size.x} x {size.y} x {size.z} lattice cells of {frame.ClaimUnit:0} m apart, more than a claim may hold ({MaxClaimCells} cells): it has no claim until the cluster pass splits it (docs/frame-clusters.md D30).");
                }
                DropClaim(frame, c);
                return;
            }
            if (members && c.HasClaim)
            {
                // Within its own claim, when the cells fit it.
                if (size.x <= c.ClaimSize.x && size.z <= c.ClaimSize.z && (level || size.y <= c.ClaimSize.y))
                {
                    var lo = c.ClaimLo + new Vector3Int((c.ClaimSize.x - size.x) / 2, (c.ClaimSize.y - size.y) / 2, (c.ClaimSize.z - size.z) / 2);
                    if (level) lo.y = nLo.y;
                    // Where the members are, with no move at all, when that room is free and no farther from Unity's origin
                    // than the slack beyond the nearest free place: a refit does not move members that still fit from where
                    // they are (NEB-515), and a travelling cluster does not creep away from Unity's origin one refit at a time
                    // (D37; the bound was "one unit further than the claim it had", which ratchets).
                    if (Free(frame, nLo, need, c) && !Drifted(frame, c, nLo, need))
                    {
                        SetClaim(frame, c, nLo, need);
                        return;
                    }
                    if (Free(frame, lo, size, c) && !Drifted(frame, c, lo, size))
                    {
                        Place(frame, c, lo, size, cLo);
                        return;
                    }
                }
                // Grown where it is: no move at all when the room is free; else whichever has fewer colliders moves.
                if (Overlaps(nLo, nHi, c.ClaimLo, c.ClaimLo + c.ClaimSize) && !Drifted(frame, c, nLo, need))
                {
                    if (Free(frame, nLo, need, c))
                    {
                        SetClaim(frame, c, nLo, need);
                        return;
                    }
                    if (Evict(frame, c, nLo, need))
                    {
                        SetClaim(frame, c, nLo, need);
                        var evicted = new List<FrameCluster>(_evicted); // FitClaim may evict again
                        _evicted.Clear();
                        for (int i = 0; i < evicted.Count; i++) FitClaim(frame, evicted[i]);
                        return;
                    }
                }
            }
            else if (members)
            {
                // A first claim: where the members are when that is about as near Unity's origin as the nearest free
                // place (the frame's first cluster, whose origin followed them), else the nearest free place.
                var nearest = NearestFree(frame, size, level ? nLo.y : (int?)null, c);
                if (Free(frame, nLo, need, c) && CentreDistance(nLo, need) <= CentreDistance(nearest, size) + 1.0)
                    SetClaim(frame, c, nLo, need);
                else Place(frame, c, nearest, size, cLo);
                return;
            }
            // A new place, the free one nearest Unity's origin.
            DropClaim(frame, c);
            Place(frame, c, NearestFree(frame, size, level ? nLo.y : (int?)null, c), size, cLo);
        }

        /// <summary>
        /// How far, in lattice cells, a cluster's claim may sit beyond the free place nearest Unity's origin that would hold
        /// it before the cluster is placed there again (D37): <see cref="OriginShiftThreshold"/>, and at least one cell.
        /// The hysteresis that keeps a refit from moving a town that did not move (NEB-515).
        /// </summary>
        internal static double ClaimSlack(PhysicsFrame frame) => Math.Max(1.0, OriginShiftThreshold / Math.Max(1.0, frame.ClaimUnit));

        /// <summary>
        /// Whether a claim box for <paramref name="c"/> at <paramref name="lo"/> (size <paramref name="size"/>) sits more
        /// than <see cref="ClaimSlack"/> farther from Unity's origin than the free place nearest it that a box of that
        /// size could take (<c>docs/frame-clusters.md</c> D37): then the cluster is placed there instead, an origin shift.
        /// A box within one slack of Unity's origin is never drifted, so a cluster near the middle costs no search.
        /// </summary>
        private static bool Drifted(PhysicsFrame frame, FrameCluster c, Vector3Int lo, Vector3Int size)
        {
            double slack = ClaimSlack(frame);
            double at = CentreDistance(lo, size);
            if (at <= slack) return false;
            if (Volume(size) > MaxSearchedClaimCells) return false; // a large claim is placed beyond the others anyway
            var nearest = NearestFree(frame, size, frame.KeepOriginLevel ? lo.y : (int?)null, c);
            return at > CentreDistance(nearest, size) + slack;
        }

        /// <summary>The distance from Unity's origin to the centre of a lattice box, in lattice cells.</summary>
        private static double CentreDistance(Vector3Int lo, Vector3Int size)
        {
            double x = lo.x + size.x * 0.5, y = lo.y + size.y * 0.5, z = lo.z + size.z * 0.5;
            return Math.Sqrt(x * x + y * y + z * z);
        }

        private static bool Overlaps(Vector3Int lo, Vector3Int hi, Vector3Int boxLo, Vector3Int boxHi) =>
            lo.x < boxHi.x && hi.x > boxLo.x && lo.y < boxHi.y && hi.y > boxLo.y && lo.z < boxHi.z && hi.z > boxLo.z;

        private static readonly List<FrameCluster> _evicted = new List<FrameCluster>();

        /// <summary>
        /// The clusters whose claims meet the box lose them when none is the anchor and each simulates fewer entities than
        /// <paramref name="c"/>, or as many and has fewer collider GameObjects (D42, D41, D11): true, and they wait in
        /// <see cref="_evicted"/> to take new ones. Else nothing changes.
        /// </summary>
        private static bool Evict(PhysicsFrame frame, FrameCluster c, Vector3Int lo, Vector3Int size)
        {
            _evicted.Clear();
            for (int x = lo.x; x < lo.x + size.x; x++)
                for (int y = lo.y; y < lo.y + size.y; y++)
                    for (int z = lo.z; z < lo.z + size.z; z++)
                        if (frame.ClaimCells.TryGetValue(new Vector3Int(x, y, z), out var o) && o != c && !_evicted.Contains(o)) _evicted.Add(o);
            long weight = LayoutWeight(c);
            for (int i = 0; i < _evicted.Count; i++)
            {
                var o = _evicted[i];
                bool oMembers = o.Root != null && o.Root.childCount > 0;
                // The anchor is never evicted, and nor is a cluster that simulates as much (D42, D41; D11 on a tie).
                if (o == frame.Anchor || (oMembers && LayoutWeight(o) >= weight))
                {
                    _evicted.Clear();
                    return false;
                }
            }
            for (int i = 0; i < _evicted.Count; i++) DropClaim(frame, _evicted[i]);
            return true;
        }

        /// <summary>
        /// Put <paramref name="c"/>'s claim at lattice cells <paramref name="lo"/> (size <paramref name="size"/>) and its
        /// members in it: cell <paramref name="cLo"/>'s corner half a cell in from the claim's (level frames keep their
        /// height). An origin shift for the members when that moves them (sleepers stay asleep, velocities are kept, and
        /// their entities hear <see cref="NetworkBehaviour.OnOriginShifted"/>); a cluster with no members just takes it.
        /// </summary>
        private static void Place(PhysicsFrame frame, FrameCluster c, Vector3Int lo, Vector3Int size, Vector3Int cLo)
        {
            double reach = ReachOf(frame), unit = frame.ClaimUnit;
            var origin = new Double3(
                cLo.x * reach - (lo.x * unit + reach * 0.5),
                cLo.y * reach - (lo.y * unit + reach * 0.5),
                cLo.z * reach - (lo.z * unit + reach * 0.5));
            if (frame.KeepOriginLevel) origin.Y = c.MemberOrigin.Y;
            SetClaim(frame, c, lo, size);
            if (origin == c.MemberOrigin) return;
            if (c.Root != null && c.Root.childCount > 0)
            {
                _fitting++;
                try { ShiftOrigin(c, origin); }
                finally { _fitting--; }
            }
            else
            {
                c.Origin = origin;
                c.MemberOrigin = origin;
            }
        }

        private static void SetClaim(PhysicsFrame frame, FrameCluster c, Vector3Int lo, Vector3Int size)
        {
            DropClaim(frame, c);
            // A populated claim always wins over a light reservation in its way (a position from it then reads through
            // the nearest claim, with the warning).
            if (frame.ReservedClaims.Count > 0)
            {
                _droppedScratch.Clear();
                for (int x = lo.x; x < lo.x + size.x; x++)
                    for (int y = lo.y; y < lo.y + size.y; y++)
                        for (int z = lo.z; z < lo.z + size.z; z++)
                            if (frame.ReservedClaims.TryGetValue(new Vector3Int(x, y, z), out var r) && !_droppedScratch.Contains(r)) _droppedScratch.Add(r);
                for (int i = 0; i < _droppedScratch.Count; i++) DropReservation(frame, _droppedScratch[i]);
                _droppedScratch.Clear();
            }
            c.HasClaim = true;
            c.ClaimLo = lo;
            c.ClaimSize = size;
            for (int x = lo.x; x < lo.x + size.x; x++)
                for (int y = lo.y; y < lo.y + size.y; y++)
                    for (int z = lo.z; z < lo.z + size.z; z++)
                        frame.ClaimCells[new Vector3Int(x, y, z)] = c;
        }

        private static void DropClaim(PhysicsFrame frame, FrameCluster c)
        {
            if (!c.HasClaim) return;
            c.HasClaim = false;
            frame.PlaceCursor.Clear(); // room was freed: searches start from the nearest place again
            var lo = c.ClaimLo;
            var size = c.ClaimSize;
            for (int x = lo.x; x < lo.x + size.x; x++)
                for (int y = lo.y; y < lo.y + size.y; y++)
                    for (int z = lo.z; z < lo.z + size.z; z++)
                    {
                        var k = new Vector3Int(x, y, z);
                        if (frame.ClaimCells.TryGetValue(k, out var o) && o == c) frame.ClaimCells.Remove(k);
                    }
        }

        private static bool Free(PhysicsFrame frame, Vector3Int lo, Vector3Int size, FrameCluster except)
        {
            for (int x = lo.x; x < lo.x + size.x; x++)
                for (int y = lo.y; y < lo.y + size.y; y++)
                    for (int z = lo.z; z < lo.z + size.z; z++)
                    {
                        var k = new Vector3Int(x, y, z);
                        if (frame.ClaimCells.TryGetValue(k, out var o) && o != except) return false;
                        if (frame.ReservedClaims.Count > 0 && frame.ReservedClaims.ContainsKey(k)) return false;
                    }
            return true;
        }

        /// <summary>
        /// Which cluster is laid out first, nearest Unity's origin (D41): the one with the most entities this worker
        /// simulates, then the most collider GameObjects (D11).
        /// </summary>
        private static long LayoutWeight(FrameCluster c)
        {
            if (c.Root == null) return 0;
            long simulated = 0;
            for (int i = 0; i < c.Root.childCount; i++) simulated += SimulatedIn(c.Root.GetChild(i));
            return simulated * (1L << 32) + CollidersOf(c);
        }

        private static long CollidersOf(FrameCluster c)
        {
            long n = 0;
            if (c.Root == null) return 0;
            for (int i = 0; i < c.Root.childCount; i++)
            {
                c.Root.GetChild(i).GetComponentsInChildren(true, _colliderScratch);
                n += _colliderScratch.Count;
            }
            _colliderScratch.Clear();
            return n;
        }

        /// <summary>How far out, in lattice cells, the sorted list of places reaches; past it, places are found by search.</summary>
        private const int PlacesReach = 16;

        /// <summary>Places on the lattice by distance from Unity's origin, one list per parity of a claim's size (doubled centres).</summary>
        private static readonly List<Vector3Int>[] _places = new List<Vector3Int>[8];

        private static List<Vector3Int> PlacesFor(Vector3Int size)
        {
            int parity = (size.x & 1) | ((size.y & 1) << 1) | ((size.z & 1) << 2);
            var list = _places[parity];
            if (list != null) return list;
            list = new List<Vector3Int>();
            int px = size.x & 1, py = size.y & 1, pz = size.z & 1;
            int r = 2 * PlacesReach + 1;
            for (int x = -r; x <= r; x++)
            {
                if (((x & 1) != px)) continue;
                for (int y = -r; y <= r; y++)
                {
                    if (((y & 1) != py)) continue;
                    for (int z = -r; z <= r; z++)
                    {
                        if (((z & 1) != pz)) continue;
                        list.Add(new Vector3Int(x, y, z));
                    }
                }
            }
            list.Sort((a, b) =>
            {
                int da = a.x * a.x + a.y * a.y + a.z * a.z, db = b.x * b.x + b.y * b.y + b.z * b.z;
                if (da != db) return da.CompareTo(db);
                if (a.x != b.x) return a.x.CompareTo(b.x);
                if (a.y != b.y) return a.y.CompareTo(b.y);
                return a.z.CompareTo(b.z);
            });
            _places[parity] = list;
            return list;
        }

        /// <summary>
        /// The free lattice box of <paramref name="size"/> whose centre is nearest Unity's origin (fill outward by
        /// distance); at lattice height <paramref name="levelY"/> when given.
        /// </summary>
        private static Vector3Int NearestFree(PhysicsFrame frame, Vector3Int size, int? levelY, FrameCluster except)
        {
            // A large claim is placed beyond every claim at once: testing it at each of the sorted places costs its volume
            // each time (NEB-518).
            if (Volume(size) > MaxSearchedClaimCells) return Beyond(frame, size, levelY);
            var places = PlacesFor(size);
            // Every place before the cursor was taken at the last search for this size, and nothing was freed since.
            bool cursored = !levelY.HasValue && (except == null || !except.HasClaim);
            int from = cursored && frame.PlaceCursor.TryGetValue(size, out int cursor) ? cursor : 0;
            for (int i = from; i < places.Count; i++)
            {
                var d = places[i]; // doubled centre: 2 lo + size
                var lo = new Vector3Int((d.x - size.x) / 2, (d.y - size.y) / 2, (d.z - size.z) / 2);
                if (levelY.HasValue && lo.y != levelY.Value) continue;
                if (!Free(frame, lo, size, except)) continue;
                if (cursored) frame.PlaceCursor[size] = i;
                return lo;
            }
            // Past the list: beyond every claim along +x.
            var far = Beyond(frame, size, levelY);
            NebulaLog.Warn($"{frame} has claims beyond {PlacesReach} lattice cells of Unity's origin: a cluster takes one at {far} (docs/frame-clusters.md D12).");
            return far;
        }

        /// <summary>A lattice box of <paramref name="size"/> beyond every claim and reservation along +x: free by construction.</summary>
        private static Vector3Int Beyond(PhysicsFrame frame, Vector3Int size, int? levelY)
        {
            int maxX = 0;
            var clusters = frame.Clusters;
            for (int i = 0; i < clusters.Count; i++)
                if (clusters[i].HasClaim) maxX = Math.Max(maxX, clusters[i].ClaimLo.x + clusters[i].ClaimSize.x);
            foreach (var k in frame.ReservedClaims.Keys) maxX = Math.Max(maxX, k.x + 1);
            return new Vector3Int(maxX, levelY ?? -size.y / 2, -size.z / 2);
        }

        /// <summary>The most lattice cells one cluster's claim may hold; a larger need gets no claim (NEB-518).</summary>
        internal const long MaxClaimCells = 32 * 32 * 32;

        /// <summary>The most lattice cells a claim may hold and still be placed by searching the sorted places; a larger one goes beyond every claim.</summary>
        private const long MaxSearchedClaimCells = 64;

        private static long Volume(Vector3Int size) => (long)Math.Max(0, size.x) * Math.Max(0, size.y) * Math.Max(0, size.z);

        /// <summary>The names of a cluster's first few members, for a warning.</summary>
        private static string MembersOf(FrameCluster c)
        {
            if (c.Root == null || c.Root.childCount == 0) return "none";
            var sb = new System.Text.StringBuilder();
            int n = Math.Min(3, c.Root.childCount);
            for (int i = 0; i < n; i++) { if (i > 0) sb.Append(", "); sb.Append(c.Root.GetChild(i).name); }
            if (c.Root.childCount > n) sb.Append($" and {c.Root.childCount - n} more");
            return sb.ToString();
        }

        /// <summary>
        /// After a member was placed between passes: when its cells reach past its cluster's claim, the claim is laid
        /// out again now, so the member never stands in another cluster's region.
        /// </summary>
        internal static void ClaimMember(PhysicsFrame frame, FrameCluster cluster, Transform member, Double3 frameLocal)
        {
            if (frame.ClaimUnit <= 0.0 || _fitting > 0 || cluster == null) return;
            if (cluster.HasClaim)
            {
                double reach = ReachOf(frame), unit = frame.ClaimUnit, half = reach * 0.5;
                CellsOfMember(member, frameLocal, reach, _memberCells);
                bool inside = true;
                var a = cluster.MemberOrigin;
                var boxLo = cluster.ClaimLo;
                var boxHi = cluster.ClaimLo + cluster.ClaimSize;
                for (int i = 0; i < _memberCells.Count && inside; i++)
                {
                    var k = _memberCells[i];
                    var lo = new Vector3Int(Down((k.x * reach - a.X - half) / unit), Down((k.y * reach - a.Y - half) / unit), Down((k.z * reach - a.Z - half) / unit));
                    var hi = new Vector3Int(Up(((k.x + 1) * reach - a.X + half) / unit), Up(((k.y + 1) * reach - a.Y + half) / unit), Up(((k.z + 1) * reach - a.Z + half) / unit));
                    inside = Inside(lo, hi, boxLo, boxHi);
                }
                _memberCells.Clear();
                if (inside) return;
            }
            _fitting++;
            try { FitClaim(frame, cluster); }
            finally { _fitting--; }
        }
    }
}
