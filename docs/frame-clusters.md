# Frame clusters: one worker simulates far-apart places in a frame precisely

Status: **design; M1 built (NEB-504, §8a)**. Decisions made without asking are marked **D#**. Builds on `docs/container-tree.md`
(D11, D17, D19, D22, D24, D25) and reverses the last sentence of `docs/scope-frames.md` "Within-scope precision"
("the answer to it is more workers, not more frames"). The measured problem is in §0; the Unity facts the design
rests on are in §9 and come from a spike (NEB-503; a throwaway PlayMode test, not kept in the package).

## 0. Problem

A worker simulates each physics frame (container-tree §3) in one Unity physics scene about one floating origin (D19).
`PhysicsFrames.AutoShift` moves that origin to the mean of every entity the worker simulates in the frame. That is
right while everything the worker simulates in the frame is in one place. It is wrong as soon as it is not, because
PhysX holds positions in 32-bit floats and one scene has one coordinate system.

Measured in a game with a 204.8 km radius planet, one worker, two players (the game's issue HVR-2242):

| Situation | Far player's distance from the origin | Float spacing there |
|---|---|---|
| Together in a town | 1.2 km | 0.06 mm |
| 10 km apart | 10.8 km | 1 mm |
| 100 km apart | 90 km | 7.8 mm |
| Opposite sides of the planet | 374 km | 31 mm |
| One player alone at the pole | 139 km | 7.8 mm |

- The mean is taken over every authoritative entity, so 60 town characters hold the origin at the town and a lone
  player far away gets no precision at all.
- A crate at rest on the far side moved 73 mm peak to peak and never slept.
- A second effect is there even with everyone together: a hosted chunk container's `localPosition` is its
  frame-local centre (about 200 km on a planet), and Unity composes a child's position from the leaf up, so
  `transform.position` and `transform.localPosition` of anything standing in a chunk step by 8 to 16 mm on the
  worker. D25 describes the same effect on a client and fixed it only while cameras drew (until M6, §8i).

The alternative, a worker for each place people gather, is what the cost model cannot afford: worker count would
follow where players stand instead of how many there are. **How far apart the players of one worker are must never
force worker count.** A game leases every chunk of a planet to one worker on purpose (an affinity group), so this is
the normal case, not a corner.

## 1. What a cluster is

A frame on a worker is simulated in one or more **clusters**. A cluster is a group of things that are near each
other, with:

- its own Unity scene, created with `LocalPhysicsMode.Physics3D`, and so its own `PhysicsScene`;
- its own **origin**: the frame-local point (a `Double3`) that sits at Unity's origin in that scene;
- its own **root**: a scene root at the identity pose, which the cluster's members hang under.

A **member** is a direct child of a cluster's root: a hosted chunk container, a fixed child container, an entity
standing directly in the frame, the frame's content (D12), or something the game put there. Whatever hangs under a
member (the entities in a chunk, a chunk's content) goes where the member goes.

A member's frame-local position is `cluster.Origin + member.localPosition`, added in double.

```
Frame pivot: planet            (identity on a worker)
  scene "Nebula frame 7"   cluster 0, origin (12288, 204800, -3072)
    Frame: planet [0]          root, identity
      chunk (3, 9)             localPosition = centre - origin   (a few hundred metres)
        content, entities
      ship                     an entity directly in the frame
  scene "Nebula frame 12"  cluster 1, origin (-9216, -204800, 1024)
    Frame: planet [1]
      chunk (-7, 2) ...
```

A frame that is small (a ship, a station, a building interior) has one cluster with origin zero for its whole life,
and nothing about it changes: `Root`, `Scene`, `PhysicsScene` and every child's `localPosition` are what they are
today.

**D1 Members carry the origin; the root stays at the identity.** Today the root sits at `-Origin` and every child
keeps its frame-local `localPosition`. That is what makes the 8 to 16 mm floor: a leaf's position is composed as
(leaf offset + 200 km) before the -200 km is met. With the root at the identity and each member at
`centre - origin`, worked out in double, every number Unity composes is small. This is D25's draw-time trick made
the worker's permanent pose. An origin shift re-poses each member instead of moving one root; shifts are rare (once
per `OriginShiftStep` travelled) and the cost is the same `SyncTransforms` the root move already paid.

**D2 The client is not changed in the first pass.** *Superseded by D29 (M6, §8i): the client now holds D1's layout.* A client holds one frame at a time at its simulation pose, about
one origin near its pawn, and has D25 for drawing. It keeps the root at `-Origin`. The helpers that read a member's
frame-local position (§4) hide the difference. Moving the client to D1's pose is its own milestone (§8, M6): it would
remove the draw-time child shift, which costs a client a re-pose of every child of the root twice a rendered frame.

## 2. Which cluster a member is in

**D3 The rule is distance, on a grid.** Each frame has a `ClusterReach` (default 2,048 m; a game sets it per frame).
Frame-local space is cut into cubes of that size. A cell is occupied when a member's position is in it. Two occupied
cells that touch (faces, edges or corners) are connected. **Each connected group of occupied cells is one cluster.**

What that guarantees:

- Two members closer than `ClusterReach` are always in the same cluster. Everything a body can touch, a ray can
  reach or a sensor can see within that distance is in its physics scene, exactly as today.
- A cluster's origin is the centre of its members' bounds, snapped to `OriginShiftStep` and moved by the existing
  `NextOrigin` rule (not the mean: a crowd in one corner must not pull the origin away from a lone member in
  another). *Superseded by D43 (NEB-525):* the per-axis median of what it simulates, so the crowd keeps the origin
  and the lone member stands its distance from the crowd away; a leaving member no longer moves every other one.
- Members in different clusters are at least one empty cell apart.

`ClusterReach` is the game's longest physical interaction: the longest ray it casts, the longest lag-compensated
shot, the farthest thing a sensor sweeps for in the physics scene. A game with 6 km ship guns sets 8,192 m.
Precision follows from it: a cluster of a few cells keeps everything within a few `ClusterReach` of its origin, so
at the default the float spacing stays under 1 mm (0.5 mm within 8 km).

**D4 Clusters merge early and split late.** The pass (§3) merges two clusters as soon as their cells connect, which
is while their nearest members are still between one and two cells apart, so nothing is in contact across the gap
when the merge happens. It splits a cluster only when two of its parts have at least two empty cells between them.
The hysteresis keeps a ship circling a town at 3 km from merging and splitting every pass.

**D5 A cluster may grow; it is never cut.** A chain of members closer than `ClusterReach` to each other (players
strung along 40 km of road) is one cluster 40 km long, and its ends are simulated 20 km from its origin at 2 mm
spacing. Precision degrades smoothly with a cluster's size, back towards today's behaviour in the worst case. The
alternative, cutting the chain, puts a seam between two members that can touch each other, where a body would fall
through the ground of the other side. A wrong millimetre is better than a missing collision.
`PhysicsFrames.LargestClusterExtent` and a rate-limited warning past 16 km make the case visible.

**D6 Members are counted whatever they are.** Chunks, ghosts of entities other workers simulate, server-driven
characters and static content all occupy cells. A simpler rule (clusters around authoritative entities only, statics
assigned to the nearest) would let a chunk sit in a scene none of its neighbours are in.

**Rejected:**

- **Fixed sectors, each a scene.** A town built across a sector boundary is cut in two for ever. Contact across the
  boundary needs proxies of the other side's bodies, which are one-sided (portals D31), so every sector boundary on a
  planet becomes a worker seam.
- **A physics scene per chunk.** The same seam at every 256 m.
- **More workers.** §0.
- **Shifting one shared scene between places** each tick. Tried in the game and rejected: it cancelled queued
  `MovePosition` calls and woke sleeping bodies.

## 3. The cluster pass

Runs on the worker where `AutoShift` runs today: after `PhysicsFrames.Simulate` and `UpdateStates`, before
`RecordAuthoritativeState`. Nothing is queued in PhysX at that point, which is what makes moving bodies safe (§9).

Every `ClusterPassTicks` (default 8) for each frame with more than one occupied cell group, or whose only cluster is
farther than `OriginShiftThreshold` across:

1. Hash every member's frame-local position to its cell. Label connected groups (for merging: touching cells; for
   keeping a cluster whole: within two cells).
2. Map groups to clusters. A group that holds members of one cluster is that cluster. A group that holds members of
   several is a **merge**: the cluster with the most collider GameObjects stays, the others' members move into it
   (D11). A cluster whose members fall into several groups is a **split**: the group with the most stays, each
   other group moves to a new cluster.
3. Move members (below), release clusters left empty (their scenes go back to the pool, D13; `PoolSize` rises to 32).
4. For each cluster, `NextOrigin` about its bounds centre; shift it if told to.

A frame whose members all fall in one cell group and near its origin skips steps 2 to 4. That is every small frame,
every tick, for the price of a bounds check.

Between passes, a new member (a chunk the allocator just created, an entity that just entered the frame, a
`PlaceInFrame` to somewhere far) goes to the cluster that owns its cell, else a cluster that owns a touching cell,
else a new cluster. The next pass tidies up.

**Moving a member to another cluster** (one member, or every member of a merge or a split, as one batch):

1. Record, for every `Rigidbody` under the members: linear and angular velocity, and whether it sleeps.
2. `BeginRebase` (carriers among the members keep their motion samples, D14).
3. For each member: unparent, `SceneManager.MoveGameObjectToScene`, parent under the new root,
   `localPosition = (oldOrigin + localPosition) - newOrigin` in double.
4. `Physics.SyncTransforms` once.
5. Put back each body's velocities; `Sleep()` the ones that slept (handover already does this,
   `NetworkRigidbody.ReadHandover`).
6. For each entity under the members: shift its pose history and interpolation buffers by the delta, and call
   `OnOriginShifted(delta)` on its behaviours, the hook a game already has for an origin shift. A behaviour that
   caches a `PhysicsScene` also gets `OnPhysicsSceneChanged()` (new, empty by default).
7. `EndRebase`, `ContainerRegistry.RefreshCaches`, raise `PhysicsFrame.ClusterChanged`.

To a behaviour, changing cluster looks like an origin shift.

Steps 1 and 5 are not a precaution. Unity wakes every body it moves to another scene, and a stack of three boxes
moved without the `Sleep()` slid 8.7 mm before it slept again; with it, nothing moved at all (§9). The pass's place in
the tick is not a precaution either: a `MovePosition` queued before a scene move is dropped.

**D10 Unity reports a moved body's contacts again.** No `OnCollisionExit` or `OnTriggerExit` fires for the move, but
on the first step in the new scene every moved body gets `OnCollisionEnter` and `OnTriggerEnter` for what it was
already touching. Nebula cannot stop Unity raising them. `NetworkIdentity.ChangedClusterAtTick` holds the tick of an
entity's last cluster change, and `PhysicsFrames.IsReentry(Component)` is true during the step that follows one, so
a handler that must act once per real entry (a damage zone, a pickup) can ignore the repeat. In a frame whose
clusters share one scene (D20) a cluster change is a re-pose within the scene: Unity raises nothing again, and
`IsReentry` stays false. The analyzer (D9) flags
an `OnTriggerEnter` or `OnCollisionEnter` in worker code that does not check it.

## 4. Positions and the game

Simulation space is now per cluster. The contract in container-tree D11 becomes: **`NetworkTick` runs in the
simulation space of the entity's cluster.** A simulation-space `Vector3` means something only together with the
cluster it was read in. Each cluster has its own region of simulation space (D12), so two entities in different
clusters never have nearby positions, and a member's position says which cluster it is in.

Said plainly: **things in different clusters are at least `ClusterReach` apart in raw positions.** So
`(a.position - b.position).sqrMagnitude < r * r` with `r` under `ClusterReach` gives the right answer for any two things:
true only for two in one cluster that are within `r`, false for two in different clusters, which are not near. Only the
direction to something in another cluster, or the exact distance to it, needs `Offset` or `Distance` (D8, 8d). A far
position a game writes to its entity inside its callback moves the entity to the cluster that owns the place before the
physics step (8e). To ask where a frame-local point is without reserving a place for it, use
`TryLocalToSimulation` (8e).

What does not change, because none of it is in simulation space: the wire (container-local, D24), persistence, region
keys, the gateway's absolute records, ghosts' poses, client prediction.

**D7 Nebula names the current cluster; game code does not pass it around.** The worker sets
`PhysicsFrames.Current` (a cluster per frame) around every callback it makes for an entity: `NetworkTick`,
`RemoteTick`, an RPC's handler, `OnOriginShifted`, spawn and despawn, the crossing policy. The frame-wide members
that exist today answer for the current cluster:

| Member today | With clusters |
|---|---|
| `frame.Root`, `Scene`, `PhysicsScene`, `Origin` | the current cluster's |
| `frame.LocalToSimulation(v)`, `SimulationToLocal(v)` | about the current cluster's origin; with none, by position (D12) |
| `PhysicsFrames.Convert`, `ConvertVelocity`, `ToScope`, `FromScope` | through the current cluster; with none, by position (D12) |
| `NetworkIdentity.PhysicsScene` | unchanged: it reads the entity's own scene |

So a behaviour that works on its own entity and what is near it, which is nearly all game simulation code, is
correct without a change. Code that runs outside an entity's callback (a manager on `NebulaWorker.Ticked`, a
spawner) names what it works near:

```csharp
using (PhysicsFrames.Near(entity))            // or Near(frame, Double3 frameLocal)
{
    var scene = planet.Frame.PhysicsScene;    // the scene entity is in
    var here = planet.Frame.LocalToSimulation(target);
}
```

Outside any callback and any `Near`, a frame with several clusters answers by position where the call has one (D12)
and otherwise for its cluster with the most authoritative entities, which in the Editor and development builds logs
one warning per call site saying the call is ambiguous (`Root`, `Scene`, `PhysicsScene`, `Origin` and
`Container.ContentRoot`, 8d). With one cluster there is nothing to warn about.

**D12 Each cluster has its own region of simulation space.** Added after M2, from the audit of the first game with a
planet-sized frame: about fifty of its services run outside an entity's callback, and about twenty-five of its loops
compare the scene positions of every player, NPC or ship. With every cluster at Unity's origin, two things 100 km
apart both have small positions, so a distance test between them reads as near, and a position alone does not say
which cluster it is in. So each cluster takes a **claim**: a box of simulation space, the bounds of its cells padded
by half a `ClusterReach` on every side, placed on a lattice as near Unity's origin as there is room. Claims never
intersect. Clusters keep their own physics scenes; only where each sits changes.

- **Members of different clusters are at least `ClusterReach` apart in simulation coordinates.** A distance test
  under `ClusterReach` between two positions read from transforms gives the right answer whatever clusters they are
  in: not near.
- **Without a current cluster, the frame answers by position.** `SimulationToLocal(s)` and `PhysicsSceneAt(s)` go
  through the claim that contains `s`. `LocalToSimulation(p)` goes through the cluster that has a cell within half a
  reach of `p`; for a `p` near no cluster a claim is reserved, so a thing placed at the returned position is at `p`,
  and a reservation nothing uses is dropped. A manager that reads a member's `transform.position` and converts it, or
  casts a ray from it, is right without naming a cluster.
- **With a current cluster (D7), nothing changes.** Everything converts through it, both ways, so a point 50 km from
  the entity has the right direction and distance. What is wrong there, as before, is the raw `transform.position`
  of a member of another cluster: D9's lint flags it, and `LocalOf` and `Offset` are the answer. A manager that
  steers one entity towards a far point does it inside `Near(entity)`.
- **A frame that never has a second cluster is as it was.** It takes no claim at all. When a second cluster appears,
  the first claims the place where it already is if that is about as near Unity's origin as the nearest free place
  (its origin followed its members, so it usually is), else the nearest free place (§8c).
- **A claim that would meet another moves one of them.** When a cluster grows that far, the one with fewer collider
  GameObjects (D11) takes a new claim. For its members that is an origin shift (`OnOriginShifted`), and sleepers stay
  asleep. A freed claim is reused; no cluster moves to close a gap.

The price is precision. A cluster's float step is that of where its claim sits, not of Unity's origin: 0.5 mm from
4 to 8 km, 1 mm to 16 km, 2 mm to 32 km. A one-cell cluster's claim is two lattice cells a side, so as measured
(§8c) 80 one-cell clusters reach 13.4 km at a reach of 2,048 m (1 mm) and 20.1 km at 3,072 m (2 mm), and 216 reach
18.7 km and 28.0 km (2 mm). Against that, a planet's single origin today gives 8 to 16 mm at 205 km.

**D8 Positions that leave a cluster go in double, frame-local.** New, and the same on worker and client:

- `PhysicsFrame.LocalOf(Transform)` / `NetworkIdentity.FramePosition`: where something is in its frame, `Double3`,
  composed from local poses. Exact at any distance.
- `PhysicsFrame.LocalToSimulation(Double3)` / `SimulationToLocal(Vector3) -> Double3`: the precise forms. The
  `Vector3` forms stay and round at the frame's size, as they do today (1.6 cm at 205 km).
- `PhysicsFrames.Offset(a, b)` and `Distance(a, b)` for two components anywhere in one scope: the difference taken
  in double, returned as a `Vector3` in `a`'s simulation space (`Distance` as a `double`), and to a frame-local point
  (8d). This is what "how far is that player" should call.
- `PhysicsFrame.ClusterOf(Component)`, `ClusterAt(Double3)`, `Clusters`, and on a cluster `Root`, `Scene`,
  `PhysicsScene`, `Origin`, `Members`.
- `PhysicsFrame.Attach(Transform, Double3 frameLocal)`: put game content in the frame at a frame-local point. It
  becomes a member of the right cluster and moves with it. This replaces parenting under `frame.Root` at a
  frame-local `localPosition`, which is only right for a small frame.

**D9 A lint ships with the package.** A Roslyn analyzer (`Runtime/Analyzers/Nebula.Analyzers.dll`, asset label
`RoslynAnalyzer`; rules in `docs/frame-analyzer.md`) applies to every assembly that references `Nebula.Runtime` except
Nebula's own, in projects that have a `PhysicsFrame`. As built (8d), five rules:

- NEB0001, a stored `PhysicsScene` (field, auto-property or collection) in a type without `OnPhysicsSceneChanged`;
- NEB0002, content parented under `frame.Root` (use `Attach` or `ContentRootAt`);
- NEB0003, arithmetic with `frame.Origin` (use `LocalToSimulation` and `SimulationToLocalPrecise`);
- NEB0004, `frame.Root`, `Scene`, `PhysicsScene` or `Origin` read outside a `NetworkBehaviour` and outside a
  `PhysicsFrames.Near` scope (D7's ambiguity, found at compile time);
- NEB0005, off by default: two objects' positions subtracted or measured (use `Offset` or `Distance`);
- NEB0006 (NEB-513, D20), a `Raycast`, `SphereCast`, `CapsuleCast` or `BoxCast` of `PhysicsScene` or `Physics` with
  no maximum distance or an infinite one (bound it, or clamp it with `ClaimExit`).

NEB0001 to NEB0004 are warnings. The rule on two objects' positions, first planned as a warning, is off by default
because D12 made the common case safe: members of different clusters are at least `ClusterReach` apart in simulation
space, so a near-test on raw positions never reads two far things as near; what stays wrong is the direction or exact
distance to something far, which a game turns the rule on for. The planned rule on a container's
`transform.localPosition` read as a frame position is not among the five; the guide points to `LocalOf` instead.

**What a game must change** (measured against the one game that has a planet-sized frame):

- its own frame conversion helpers, if they walk `frame.Root`'s transforms by hand, call §4's precise forms;
- content parented under a planet's `frame.Root` uses `Attach`;
- with a scene per cluster (the default): a cached `PhysicsScene` is read live or refreshed in
  `OnPhysicsSceneChanged`, and "the planet's physics scene" looked up by place rather than by entity takes a position;
- with one shared scene (D20): every cast is bounded (NEB0006), by its own length or by `ClaimExit`, and the project's
  broadphase is Automatic Box Pruning.

## 5. Inside Nebula

Each of these reads one origin, root or scene per frame today and becomes per cluster:

| Where | Change |
|---|---|
| `PhysicsFrame` (`Root`, `Scene`, `Origin`, `RootOffset`) | a list of clusters; the frame-wide members answer for the current one |
| `PhysicsFrames.Create` / `Release` / `TakeScene` | cluster 0 at creation; scenes per cluster; pool of 32 |
| `PhysicsFrames.Simulate` | steps every cluster's scene |
| `AutoShift`, `ShiftOrigin`, `NextOrigin` | per cluster, inside the pass; `ShiftOrigin(frame, v)` stays and shifts the current cluster |
| `BuildContent`, collider copies, `MoveKinematic` | the content is a member at frame-local zero, in whichever cluster owns that cell |
| `ContainerRegistry` (baked and runtime children, lines 287, 652-706) | `Attach` at the placement's `Double3` centre instead of `SetParent(Root)` plus a float `localPosition` |
| `NetworkIdentity.SetContainer`, `SetFramePose`, `PlaceInFrame`, `LocalPosition`, `SetLocalPose` | a member's local pose is `frameLocal - origin`; a move to a container in another cluster is a scene move with no space conversion |
| `NetworkIdentity.ShiftFrameIn`, `StateHistory.Shift` | by cluster: history entries are tagged with the cluster they were recorded in |
| `Container.InnerLocal`, cached bounds, `FrameHash` | through `LocalOf`; the hash stays in frame-local coordinates |
| `PortalSpaces.SceneOf`, `FaceFrame`, portal proxies and queries | the scene and offset of the cluster the portal's face is in |
| `HistoryRewind` | rewinds the cluster the query is made in |
| `RuntimeGrid` hosted frame (`Shifted`, `HostOffset`), `NebulaChunks.Claims`, `RuntimeGridAllocator` | through `LocalOf` and the current cluster |
| `WorkerInterest.ToAbsolute`, telemetry | `cluster.Origin + position` in double |
| `FrameInertia` | the body's own cluster |

## 6. Costs

- **Per tick:** one `PhysicsScene.Simulate` per cluster, 30 to 65 µs for each cluster that holds a rigidbody,
  whatever is in it, and nothing measurable for one that holds only static colliders (§9). The worst case is every
  player alone: 200 clusters cost 6 to 13 ms a tick. That is the price a frame per ship already pays today, one
  scene each. Players in towns and crews cost one cluster per group.
- **The pass:** one hash insert per member every 8 ticks. A planet with 200 players has about 5,000 chunk members.
- **A merge or a split:** moving one side's members between scenes, about 3 µs for each GameObject with a collider
  under them; a mesh collider is not cooked again. A chunk with a ground mesh, 100 box colliders and 10 bodies moves
  in 0.44 ms, so a ship arriving at a town with 50 chunks around it costs the worker about 20 ms once. It happens
  when two groups come within reach of each other or part, not per tick. **D11 The side with fewer collider
  GameObjects moves**, counted when the pass decides: that count, not the number of bodies, is what a move costs.
  If a game's chunks are heavy enough for this to show (thousands of colliders each), the next step is to move the
  static chunks that no body is within reach of over several ticks before the rest; not built until measured in a
  game (M4).
- **`Physics.SyncTransforms`** is process-wide and already called several times a tick. Clusters add none.
- **Scenes** are cheap to make and to unload (0.1 ms and under 0.1 ms each); 1,000 at once raise nothing.

Not done, and worth knowing: a cluster whose bodies all sleep could skip its step. Unity gives no cheap way to know
that nothing in the scene needs one (a collider moved by a transform write wakes what it touches only on a step), so
every cluster with a body steps every tick.

## 7. What is not solved here

- **The scope's own space.** Open space in a star system has one origin per scope per worker (`ScopeFrames`), which
  follows the centroid of the worker's cells. Two ships a million kilometres apart on one worker have the same
  problem at a larger scale. The cluster pass is written against "members with a `Double3` position under a root" so
  the scope's space can use it (§8, M5).
- **Wire precision of an entity directly in a large frame** (a ship above the chunks) stays container-local float,
  1.6 cm at 205 km (D24). Simulation is exact; what is sent is rounded.
- **A member larger than `ClusterReach`.** A member occupies the cell of its position only.
- **Two workers in one process** share `PhysicsFrames`' static state (container-tree, tier limit). Unchanged.

## 8. Milestones

| | What | Proven by |
|---|---|---|
| M0 | Spike: Unity's cost and behaviour for many physics scenes and for moving bodies between them (done) | §9 |
| M1 | Members carry the origin (D1) on the worker, one cluster; `LocalOf`, `Attach`, the precise conversions | a conformance scenario: a body in a chunk 200 km out steps under 0.1 mm; every existing scenario passes |
| M2 | Several clusters: the pass, merge, split, moving members, the current cluster, §5 | scenarios: two crates on opposite sides of a 205 km frame both sleep within 2 s and hold to 0.1 mm; a body flown from one to the other merges and splits without a velocity change or a woken sleeper |
| M2b | Claims: each cluster in its own region of simulation space, and answers by position without a current cluster (D12) | scenarios: members of different clusters stay `ClusterReach` apart through merges, splits and growth; a member's position converts and finds its scene outside a callback; a frame with one cluster is unchanged |
| M3 | `Near`, `Offset`, the ambiguity warning, the analyzer, user docs (`guides/physics-frames.mdx`) | analyzer tests; docs build |
| M4 | The game adopts it; scale check | the game's two-player precision test repeated; 200 scattered bots on one worker within tick budget |
| M5 | Clusters for a scope's own space | a scenario: two bodies 10^9 m apart in one scope on one worker |
| M6 | The client holds its frame as D1 does, and the draw-time child shift goes (done, §8i, D29) | scenario 49 passes without `ShiftChildrenWhileDrawing` |
| M7 | The client holds the lead camera's frame at its simulation pose and poses the world about it (done, §8k, D31) | scenario 91; `FrameDrawCostTests` writes nothing under a held root on foot |

## 8a. As built (M1, NEB-504)

D1 and D2 are built for one cluster per frame, with the helpers of D8 that M1 needs. What differs from the text above,
and why:

- **One value tells the two layouts apart.** `FrameCluster.MemberOrigin` (internal) is the frame-local point a member's
  `localPosition` is measured from: the cluster's origin on a worker, zero on a client (since M6, the origin on both,
  D29). The root's simulation pose is `MemberOrigin - Origin` (the identity on a worker, minus the origin on a
  predicting client; the identity on both since M6), and every helper
  (`LocalOf`, `Attach`, `RootOffset`, `LocalToSimulation`, `SimulationToLocalPrecise`, `PoseInSpace`, the registry's
  frame hash, `NetworkIdentity.LocalPosition` and `SetLocalPose`) reads it. Only `ShiftOrigin` asks the role
  (`FrameCluster.MembersCarryOrigin`, true where frames are not rendered; gone since M6); a stored value rather than a role check
  everywhere means a frame never changes layout under its members.
- **Anchors.** `Attach` remembers the exact `Double3` it put a member at, with the `localPosition` it wrote. An origin
  shift poses an anchored member again from that point; any other member, or an anchored one that has moved since, is
  moved by the delta in double. Poses are composed from the transforms themselves (`LocalOf` reads `MemberOrigin +
  localPosition`, not the anchor), so what Nebula computes agrees with where Unity has the object; only a container's
  written-back placement (`ContainerRegistry.PlacementOf`, a detached child's row) reads the anchor, so a lease row
  re-created after shifts carries its exact centre.
- **`LocalOf` of something not under the root** reads it through the frame's simulation pose
  (`SimulationToLocalPrecise`), or its drawn pose on a client drawing the frame.
- **`NetworkIdentity.FramePosition` of an entity in no frame** is its position in its scope's own space, composed in
  double from the local poses up to its scene (what the internal `FramePositionPrecise` already returned).
- **`PhysicsFrame.Origin` stays a public `Vector3`** (narrowed, origins are multiples of `OriginShiftStep`, so exact);
  `FrameCluster.Origin` is the `Double3`. `ShiftOrigin` gained a `Double3` overload; `NextOrigin` takes and returns
  `Double3` and averages the worker's positions in double. The `AutoShift` callback still lists `Vector3` frame-local
  positions: their mean is only snapped to 1,024 m.
- **The registry's frame hash** stays in frame-local coordinates: a box's centre is composed in double from its local
  poses (so adding and removing it always hit the same buckets whatever the origin), queries add `MemberOrigin`.
- **Not changed:** `NetworkTransform`'s child transforms (`InLocalSpace`) sync the `localPosition` relative to their own
  parent, which is part of the entity, so they never see the root's layout. A root `NetworkTransform` goes through
  `NetworkIdentity.LocalPosition`/`SetLocalPose`. The client's drawing (D25) and prediction poses are untouched (M6
  changed them, §8i).

For M2: `PhysicsFrame.Cluster` (internal) is the one cluster every call site uses; each becomes "the cluster of this
member" or "the current cluster". Anchors are per cluster and must move with a member that changes cluster. The frame
hash is per frame, in frame-local coordinates, so it does not care which cluster a box is in. `PoseInSpace`,
`PointOf` and `LocalOf` find the root by walking up from the transform; with several roots they must find which
cluster's root a transform hangs under.

## 8b. As built (M2, NEB-505 and NEB-506)

§2, §3 and §5 are built on the worker, with the rules above. What differs, and why:

- **A member container occupies every cell its box overlaps**, not only its centre's (at most 4,096 cells; a larger
  box occupies only its centre's). A planet's leased octants, 10 km boxes whose centres are 10 km apart, touch along
  their faces; hashed by their centres they fell into eight clusters, and a ship crossing from one octant into the
  next changed physics scene where two members touch. D3's guarantee ("two members closer than `ClusterReach` share a
  cluster") holds for a box only if the box's cells count. A runtime container gets its size after it is placed, so
  the registry asks the frame again once it has one (`FitMember`).
- **A member container is never split, and a large one chains.** Everything inside a member container (its
  entities, its children, a whole region) is always in the container's one cluster, simulated about that cluster's
  origin. A container up to 16 cells a side (4,096 cells: 32 km at the default reach) occupies every cell of its box,
  so it also joins every cluster within a cell of its faces: a 10 km octant grid, or a 50 km region box at a reach of
  4,096 m, chains everything near it into one cluster. A larger box (a 50 km region at the default reach, a 200 km
  octant) is grouped by its centre alone, a one-time warning names it, and its contents are still one cluster about
  one origin: at 100 km from the origin, about 8 mm, as before M2. **Rule for games:** in a frame that needs clusters
  (a planet), put the ground in as chunks or containers no wider than a few `ClusterReach`; a container wider than
  about 4 x `ClusterReach` directly in such a frame makes everything in it and beside it one cluster. The extent
  warning (`ClusterExtentWarning`, `LargestClusterExtent`) catches the case where the contents are spread out: a
  cluster's extent is measured over its authoritative entities.
- **A cluster's origin follows its authoritative entities when it has any**, the members' bounds otherwise, and this
  step runs every tick, between passes too; only the regrouping waits for the pass. Before clusters the origin
  followed what the worker simulated, every tick, and a member container (an octant) holds entities kilometres from
  its own position. Since D43 the median of what it simulates on each axis (the box's centre for one or two): the
  crowd keeps the origin, and a lone entity at the far end stands its distance from the crowd away
  (`AClustersOriginFollowsTheBulkOfWhatItSimulates`: twenty crates at one end of a 6 km cluster and one at the other;
  the origin by the crowd, within `OriginShiftStep`; before D43 it was at the box's centre, 3 km from the crowd).
- **The primary cluster** (what the frame-wide members answer for with no current cluster) has the most authoritative
  entities, then the most entities, then the most members. It is counted again on the first ask after a worker tick,
  after a cluster is added or members move, and after an entity enters or leaves one of the frame's containers: a
  test or a tool that spawns an entity and at once converts through the frame gets the entity's cluster.
- **A member alone in its cluster joins the cluster beside it when it is placed there**, not at the next pass; it
  still keeps its own cluster while nothing is near. Merging is the same test either way (touching cells).
- **Cluster 0 is never released**: it holds the frame's pivot in its scene. It may be empty, or hold a lone far member
  while the content is in another cluster.
- **No physics scenes, no second cluster.** A frame on a process that cannot take a scene (outside play mode without a
  `SceneFactory`, or a client) keeps one cluster whatever its size: precision there is what it was before M2.
- **Pose history entries are tagged with their cluster.** An origin shift moves only that cluster's entries; a cluster
  change shifts and retags the entity's own. `HistoryRewind` rewinds only the entities of the query's cluster, and a
  target that merged into the shooter's cluster since the rewound tick is posed where it was, in the shooter's scene.
- **The pass skips the regrouping when nothing changed.** Each cluster keeps what it knows of its members
  (`FrameCluster.Infos`: their container, their entity, their place at the last pass), rebuilt only when Nebula moved
  members or a root's child count changed. A pass hashes every member's cluster, identity and cells into a digest; the
  same digest as at the last pass that moved nothing means no union-find, no dictionaries and no allocation. The
  origin step every tick reads the authoritative entities and the cached places, and allocates nothing.
- **Re-entry.** `PhysicsFrames.IsReentry` is true on the tick of a cluster change and the tick after it (Unity raises
  `OnCollisionEnter` and `OnTriggerEnter` again on the first step after a body changes scene).
- **`ClusterChanged`** is `(from, to)`, raised once per source cluster after a batch has moved.
- **A frame's copies** (a portal's proxies, a floor's copy) stay individual members, placed in the cluster that owns
  their place; they are not grouped with what they copy.

Measured (`ConformanceFrameClusterPassTests`, scenario 82): two crates on ground 204.8 km either side of a 500 km
planet's centre each sit 0.5 m from their own cluster's origin, sleep by tick 25, and move 0.0000 mm in 5 s (before
M2 the far one never slept); a body flown from one group to another 20 km away changes cluster 3 times (1 merge, 3,077
m from the other group's nearest member at a reach of 2,048 m; 2 splits) with a worst frame-local step error of
0.163 mm, no unreported jump, and no woken sleeper; a ship changing cluster at 300 m/s keeps its frame velocity to
0.0074 m/s. Over 5,000 members in 198 clusters, on a development machine in the Editor: the first pass 4.2 ms, an
unchanged pass 0.72 ms and 0 bytes, a pass where 1 % of the members changed cell 3.8 ms, the origin step 0.23 ms a
tick. A rewind for a shooter poses a target in its cluster to 0.000 mm and leaves a body 100 km away in another
cluster alone; a target that merged into the shooter's cluster 10 ticks after the rewound tick is posed to 0.12 mm.
The worker's interest record and its far-tier position are right in both clusters to 0.1 mm and 5 mm (the float step
of the scope's space at 100 km) and stay so across an origin shift of either.

**For M3:** `Near` and `Offset` can be built on `ClusterOf`, `ClusterAt` and `Current`. The ambiguity warning belongs
where the frame-wide members fall back to the primary cluster while the frame has several
(`PhysicsFrame.Cluster` with no current cluster). The user guide must say what a game changes (below), and the rule
for large containers above.

**What a game must change for M2:**

- Put content into a frame with `PhysicsFrame.Attach` (or under `Container.ContentRootAt` for something placed by
  where it is), not by parenting under `frame.Root` and writing a position.
- Read a body's `PhysicsScene` from its own scene, or refresh a cached one in `NetworkBehaviour.OnPhysicsSceneChanged`.
- Ignore `OnTriggerEnter` and `OnCollisionEnter` while `PhysicsFrames.IsReentry` is true.
- Outside an entity's callbacks, where no position says which cluster is meant, convert through the cluster of the
  thing converted (`ClusterOf`). Since M2b (§8c) a conversion that carries a position answers by that position by
  itself; what still needs a cluster is moving a member that stays in a cluster other than the one owning the target
  point.
- `RuntimeGrid`'s host offset and `Shifted` answer for the current cluster.

A behaviour that works only on its own entity and things near it needs no change: Nebula sets the current cluster
around every callback it makes for an entity on a worker.

## 8c. As built (M2b, NEB-510)

D12 is built on the worker (`PhysicsFrames.Claims.cs`). A client keeps one cluster and no claims. What differs from
D12 as written, and why:

- **The lattice is `ClusterReach` cells, and a claim is the cluster's cells plus half a cell each side, rounded out to
  the lattice.** A one-cell cluster's claim is two lattice cells a side (4,096 m at the default reach). A member's
  cell corner sits half a cell in from its claim's corner (`MemberOrigin`, which is also the cluster's `Origin`: the
  frame-local point at Unity's origin in the cluster's scene). No separate claim centre is kept: `Origin` keeps its
  meaning, and a cluster away from the middle simply has an `Origin` farther from its members.
- **With several clusters, the origin no longer follows; the claim does.** A cluster's mapping stays fixed while its
  cells stay inside its claim, so the origin step between passes costs nothing for a frame of several clusters. When a
  cluster's cells leave its claim, the pass (or the placement, between passes) lays it out again, in this order: a
  cluster whose cells still fit its claim moves within it (a lone ship crossing a cell: an origin shift, as the
  frame's origin following was); a cluster that grew takes the grown box where it is when that room is free (no
  move); when it is not, the cluster with fewer collider GameObjects (D11) takes a new claim, the free place nearest
  Unity's origin: this one, or every cluster in the way. Claims shrink to their cells at every pass that changed
  them. A frame back to one cluster drops its claims, and its origin follows again.
- **The first claim is where the first cluster already is**, when that is about as near Unity's origin as the nearest
  free place (its origin followed its members, so it usually is); else the cluster moves to the nearest free place.
  So it is not exactly centred on Unity's origin, only near it. A frame of one cluster never has a claim: it is bit
  for bit as in M2.
- **An empty cluster holds no claim**, so an empty cluster 0 never keeps the best place. A new cluster made in the
  pass takes its claim before its members move in, so they move once.
- **Fill outward by distance:** places on the lattice sorted by the distance of their centre from Unity's origin (16
  lattice cells out, then past the last claim along x with a warning).
- **Answers by position**, with no current cluster: `SimulationToLocal`, `SimulationToLocalPrecise`,
  `ClusterAtSimulation` and `PhysicsSceneAt` go through the claim that holds the position (one dictionary lookup on the
  lattice cell, no allocation), or for a position in no claim the nearest claim's cluster, with a warning once per
  call site in development builds. `LocalToSimulation` goes through the cluster with a cell within half a reach of
  the point, else reserves a place: an empty cluster that owns the point's cell and holds a claim for it, released
  after 4 passes (32 ticks) if nothing comes. Inside an entity's callback all of these go through the current cluster,
  as in M2; `ClusterAtSimulation` and `PhysicsSceneAt` then answer the current cluster too (the position is in its
  space).
- **Nebula's own position-carrying reads follow the same rule:** `PhysicsFrames.Convert`, `ToScope`, `FromScope` and
  `ConvertVelocity` through each frame on the way, the runtime-container broad phase (`ContainerRegistry` `InRoot`),
  and a hosted `RuntimeGrid`'s `CoordOf` and `CenterOf`. The frame-local to simulation direction of these never
  reserves a place: a point near no cluster goes through the primary. `NetworkIdentity.PlaceInFrame` finds the box
  for the point inside the cluster that owns it.
- **`PhysicsFrames.ShiftOrigin(frame, origin)`** with several clusters still shifts the primary cluster, then puts it
  back inside its claim if the shift took it out.

Measured (`ConformanceFrameClaimsTests`, scenario 83): through a run with a merge, two splits and a cluster that
grew into another's claim and took a new one (191 passes), members and entities of different clusters were never
closer than 3,120 m in simulation space at a reach of 2,048 m, by their raw `transform.position`, and every member
stood inside its claim. A frame of one cluster gave the same 5,506 poses and conversions bit for bit over 400 ticks of
origin following, with claims on and off. Outside a callback, for crates in 4 clusters,
`SimulationToLocalPrecise(transform.position)` was their frame position to 0.000 mm, `PhysicsSceneAt` their scene,
and a ray down through it hit their ground. Inside a callback, a point 20 km away where another cluster sits
converted with 0.0000 % error and back. A crate spawned at `LocalToSimulation(p)` for a `p` 30 km from both clusters
stood at `p` to 0.000 mm in a cluster of its own; so did an object under `ContentRootAt` and one `Attach`ed beside
it; an unused reservation was gone after 6 passes. A re-claim (a light cluster growing into a heavy one's claim)
moved its members 8.7 km in simulation space, reported once by `OnOriginShifted` with that delta, with the sleeper
still asleep, velocities kept and frame positions kept to 0.0000 mm.

The layout of one-cell clusters (measured; the farthest corner of the farthest claim from Unity's origin, and the
float step there):

| Clusters | Reach 2,048 m | Reach 3,072 m |
|---|---|---|
| 27 | 10.6 km, 0.98 mm | 16.0 km, 0.98 mm |
| 80 | 13.4 km, 0.98 mm | 20.1 km, 1.95 mm |
| 216 | 18.7 km, 1.95 mm | 28.0 km, 1.95 mm |

Cost, over 5,000 members in 198 clusters (`ThePassOverFiveThousandMembersIsCheap`): an unchanged pass 0.73 ms and 0
bytes allocated (M2: 0.72 ms, 0 bytes); a pass where 1 % changed cell 3.96 ms (M2: 3.8 ms); the origin step 0.003 ms
a tick, against M2's 0.23 ms, since a frame of several clusters no longer follows; the first pass, which claims all
198 places, 29.8 ms. The lookup by position is one dictionary read on the lattice cell.

**What a game must change for M2b**, on top of M2's list:

- Outside a callback, a position read from a member's `transform.position` converts and finds its scene by itself:
  `frame.SimulationToLocal(t.position)`, `frame.PhysicsSceneAt(t.position)`. Name a cluster (`ClusterOf`, or
  `PhysicsFrames.Near` once M3 has it) only where no position is involved.
- Writing `transform.position = frame.LocalToSimulation(p)` outside a callback is right for something being put at
  `p` (it lands in the cluster that owns `p`), but not for moving a member that stays in another cluster: move that
  one inside its entity's callback, or with `Attach` / `PlaceInFrame`. Several of Nebula's tests did this and were
  changed.
- `frame.Origin` of a frame of several clusters is the primary cluster's mapping, not where its members are; game code
  that computed `frameLocal - frame.Origin` by hand uses `LocalToSimulation`.
- Precision: a cluster's float step is that of its claim, about 1 mm at 10 to 16 km, 2 mm to 32 km. A test that
  checked a position to 0.01 mm near the frame's centre sees a few hundredths of a millimetre.

## 8d. As built (M3, NEB-507)

- **`PhysicsFrames.Near(Component)` and `Near(PhysicsFrame, Double3)`** return a public `PhysicsFrames.NearScope`, a
  struct that sets `Current` and puts the previous one back on `Dispose` (a second `Dispose` does nothing); scopes nest
  and allocate nothing. The worker's own callback scope is the same type. `Near(component)` names the cluster the thing
  is simulated in (`ClusterOf`, through its outermost carrier in the frame), found from its entity, else its container,
  else the cluster root it hangs under. **For something in no frame, and on a client, the scope does nothing** rather
  than throwing: a manager that wraps every entity it visits need not test which are in frames, and a client has one
  cluster. `Near(frame, point)` names the owner of the point by `LocalToSimulation`'s rule, reserving a place for a
  point near no cluster.
- **`PhysicsFrames.Offset(Component, Component)`, `Offset(Component, PhysicsFrame, Double3)`, `Distance(...)`** (D8):
  each side's pose in its own space's frame-local coordinates (`PoseInSpace`, composed in double from the local poses
  under its cluster root), the target carried into the first side's space with `ConvertLocal`, the difference turned
  into the first side's simulation space by its cluster root's rotation (the identity on a worker). So they work across
  frames of one scope as well as across clusters, and across scopes not at all. `Distance` returns `double`.
- **The ambiguity warning** (D7): `PhysicsFrame.Root`, `Scene`, `PhysicsScene`, `Origin` and `Container.ContentRoot`
  read with several clusters and no current one log a warning once per call site, naming `PhysicsSceneAt`,
  `SimulationToLocalPrecise`, `ClusterOf` and `PhysicsFrames.Near`. The check is a `[Conditional("UNITY_EDITOR"),
  Conditional("DEVELOPMENT_BUILD")]` call after the one-cluster and current-cluster tests, so a release build and a
  frame of one cluster pay nothing. The call site is the first stack frame outside Nebula, found by a stack walk
  throttled to one per 0.5 s and 64 sites, shared with D12's nearest-claim warning; a read made by Nebula alone is not
  warned. Before M3 nothing warned. Nebula's own code reads the internal `Cluster` and `ContentRootNow`, so only game
  code is reported (51 internal reads moved).
- **The analyzer** (D9) built separately, five rules; checked in a Unity batch compile with a throwaway assembly
  outside the `Nebula*` names, which reported NEB0001 and NEB0003 and nothing else.

Measured (`ConformanceFrameNearTests`, scenario 84): crates in two clusters 100 km apart, `Distance` 0.0000 mm from the
exact value and `Offset`'s direction 0 rad off (the difference of their raw positions is not their offset: each
cluster has its own region, so it is 94 km short of the true one, while still more than the reach, D12); within one cluster
`Offset` equals the raw difference (0.000 mm); to something outside the frame 55 km away, 0.000 mm. 1,000 calls each of
`Offset`, `Distance` and `Near` allocate 0 bytes; `Offset` costs about 1.6 µs in the Editor. `Near(entity)` from outside
a callback makes `Root`, `Scene`, `PhysicsScene`, `LocalToSimulation` and `SimulationToLocal` answer for the entity's
cluster, nested and restored; `Near(frame, p)` 30 km from any cluster reserves a place, and something put there under
its `Root` stands 0.000 mm from `p`. The warning fires once for a call site read five times, once more for each other
site, not inside `Near`, not for reads by position or Nebula's own reads during ticks and passes, and not with one
cluster.

## 8e. As built (NEB-512, what the first game's adoption found)

- **Nebula's own look-ups are quiet.** The nearest-claim warning (D12) is for game code: the public
  `SimulationToLocal`, `SimulationToLocalPrecise`, `ClusterAtSimulation` and `PhysicsSceneAt` warn; Nebula's callers
  use internal quiet forms (`SimulationToLocalQuiet`, `ClusterForSimulation(position)` with `warn` off). Nine internal
  callers moved (the gateway's window through `ContainerRegistry.Overlapping` and `InRoot`, `Container.InnerLocal`,
  `FrameInertia`, `WorkerInterest`, `NebulaChunks`, `RuntimeGrid` twice, `LocalOf`, `FromSimulation`, `PoseInSpace`),
  found by marking the public forms obsolete-as-error and compiling. The warning's stack walk also stays silent when
  no frame outside Nebula is on the stack. `ContainerRegistry.CollectRuntimeIn` skips a frame whose owner's box the
  window comes nowhere near (a sphere test), so a client window 13,000 km out does not look into a planet at all.
- **A member written out of its claim moves at once.** After the entity callbacks and `Ticked`, before the scenes
  step, `PhysicsFrames.KeepInClaims` checks each authoritative entity in a frame with claims: one whose
  `transform.position` is in its own cluster's claim (one look-up) is done. Otherwise, unless it is still inside a
  member container around it (a container too large to claim more than its centre cell) or still within half the
  reach of its own cluster's cells (an ordinary walk or a fast mover over the claim's edge: the next pass grows the
  claim), it is placed where it now is in frame-local terms (`PoseInSpace`, exact while it still hangs under its old
  root) with `PlaceInFrame`, so the cluster that owns the place takes it, or a reservation arrives for it. History
  and velocity go as for any cluster change. Members that are not entities (things put in with `Attach`) are not
  checked: they are placed by `Attach`. With no frame holding claims the check returns at once.
- **Reservations are light.** A point near no cluster converted outside a callback reserves a claim entry only: the
  lattice box and the mapping a cluster there will have (`Reservation`), with no cluster and no scene until something
  arrives in it (`Arrive`: a spawn or `SetContainer` there, `ContentRootAt`, `Near(frame, point)`, a position read
  back with `ClusterAtSimulation`). Reservations take places beyond the populated claims, so populated clusters'
  later claims are not pushed outward, and a populated claim growing over one drops it. A frame holds at most
  `PhysicsFrames.ReservationCap` (64); past it, the least recently used goes, and a position converted for it reads
  through the nearest claim with the D12 warning (or through a newer reservation that took its place). A frame of one
  cluster, or one that keeps its origin level, still reserves an empty cluster as before.
- **`PhysicsFrame.TryLocalToSimulation(Double3, out Vector3)`** asks without reserving: true through the current
  cluster, a cluster with a cell within half the reach, or a live reservation; false otherwise.

Measured (scenario 85, `ConformanceFrameClaimsFollowupTests`; Editor, one worker):

| | Before (a cluster each) | After (light) |
|---|---|---|
| 200 far points converted in one tick, 20 populated clusters | 98 ms | 1.0 ms |
| Managed heap growth | about 4.8 MB | about 72 KB |
| Clusters (scenes) made | 200 (Unity ran out of scene culling masks) | 0 |
| Reservations live | 200 | 64 |
| Farthest populated claim corner after 5 more places | 18.7 km (from 10.6) | 10.6 km |

The claim check over 5,000 entities in 198 clusters, none out of its claim: 0.78 ms a tick in the Editor, 0 bytes,
about half of it reading their `transform.position`. An entity written 50 km away in its `NetworkTick` is in the
destination cluster's scene before that tick's physics step, 0.000 mm from where it was written (the write itself,
in float 50 km out, is 0.98 mm from the target); one moved 10 m is untouched; one flying 300 m/s for 12 km from 200 m
inside its claim's edge steps within 0.06 mm of 300 m/s every tick, its cluster's origin and claim following it.

## Where a cluster's origin sits (NEB-515)

The game's third verification round (a pawn standing in town, nudged by its rest probe at a float step that grew with
its distance from Unity's origin) found three ways a cluster's origin moved away from what it simulates. Fixed, and
pinned by scenario 89 (`ConformanceFrameOriginKeepTests`, both scene modes):

- **A claim refit keeps the origin of members that did not move.** When a cluster's cells change but the box they
  need where they are now is free, `FitClaim` takes that box as the claim, with no origin shift, as long as it is no
  more than one claim unit further from Unity's origin than the old claim or the place inside it that the refit would
  otherwise choose. Only past that are the members moved (as before: inside the old claim, else a new place). Before,
  a claim that shrank on one side and grew on the other was laid out again from its cell corner, an origin shift of
  kilometres for a town nobody moved. In the scenario the claim went from (-2, -2, -2)+(4, 3, 3) to (-3, -2, -2)+(4, 3,
  3) with no origin shift and the standing crate still to 0.000 mm in simulation space.
- **With one cluster, loaded containers alone do not pull the origin.** The origin follows the authoritative entities
  among and in its members (D19, unchanged); with none, the entities standing directly in the frame; with neither, it
  stays where it is. Before, a cluster with nothing simulated followed the centre of every member's bounds, so chunks
  left loaded after a merge pulled it. What a one-cluster frame does differs from before only there, when nothing in
  it is simulated by this worker: then nothing there needs precision, and an origin that stays is safe. When it does
  shift, it is announced through `OnOriginShifted` as ever. The pull simulated things can still add is bounded: each
  stands at most half the extent of what the cluster simulates from the origin, and clusters wider than
  `ClusterExtentWarning` are warned about.
- **An empty first cluster takes over another.** The first cluster carries the frame's pivot and content, so it is
  never released. When it holds nothing (no members, nothing pending) and others do, it takes the origin and claim of
  the one with the most collider GameObjects, and that one's members at the same simulation pose; that one is then
  released. A frame back to one group is back to one cluster with no claims (and its origin then follows what it
  simulates, an announced shift). Before, it kept an empty first cluster and claims until a restart.

Scope clusters (M5, §8g) share none of the three faults: a scope cluster keeps its origin while its claim fits about
it (it is placed again only when the claim no longer fits, or has drifted past `RecentreDistance`), a scope with one
group has no clusters at all, and an empty primary is handed over to the largest group at the next pass.

## 8f. D20 and as built (NEB-513): one physics scene for a frame's clusters

D13 to D19 are M5 as option A (a scope's open space as a frame), designed on the parked `feat/frame-clusters-space`
branch. M5 is built as option B instead (§8g, D21 to D27); of A, D14 (the space reach, a per-scope setting) and D15
(a lone entity takes its cluster with it) are brought over, and the other numbers stay free.

**D20 A frame's clusters may share its one physics scene.** From the game's scale check: 200 bodies each alone in a
cluster cost a 24.5 to 25.1 ms tick against 6.0 to 6.9 ms in one cluster, 13.4 ms of it stepping scenes (about 66 µs a
cluster, as §9 measured). Since D12, clusters never overlap in simulation space, so they no longer need a scene each.
`PhysicsFrame.ClusterScenes` says which: `Separate` (a scene each, as before, and the default) or `Shared` (every
cluster in the frame's scene, each in its claim). `PhysicsFrames.DefaultClusterScenes` is what a frame starts with; a
frame's own value may be changed while it has one cluster (in `PhysicsFrames.Created`, say), and a change after that
is ignored with a warning. A frame of one cluster is the same in both. Which mode is the default is the owner's call
once both are measured (below).

In a shared frame a cluster is a root and a claim in the frame's scene:

- `NewCluster` takes no scene: the cluster's `Scene` is the first cluster's, and it does not own it, so
  `ReleaseCluster` returns none and `Simulate` steps the scene once, through the first cluster. A kinematic collider
  copy of a cluster after the first moves by `MoveKinematic` as in the first (`FrameCluster.SceneSteps`).
- A member that changes cluster (a merge, a split, a re-claim of its place, `KeepInClaims`, `Attach`) is re-parented
  under the new root and re-posed; it is never moved to another scene (`MoveToCluster` detaches it only for a scene
  move). Velocities are kept and sleepers are put back to sleep as before; history and interpolation shift as before.
- `ChangedCluster` calls `OnOriginShifted`, never `OnPhysicsSceneChanged` (it compares the scenes, which are equal).
  `PhysicsFrame.ClusterChanged` is raised as before. `NetworkIdentity.ChangedClusterAtTick` still records the change;
  `IsReentry` is true only when the change moved the entity to another scene.
- `frame.Scene`, `frame.PhysicsScene` and `frame.PhysicsSceneAt(position)` answer the one scene from anywhere, with no
  ambiguity warning; a cluster's `Scene` and `PhysicsScene` are the same scene. `Root` and `Origin` still answer for
  the current cluster and warn as before (D7).
- Claims are always laid out for a shared frame of several clusters (`ClaimsFor`), even with the test switch
  `ClaimsEnabled` off: they are all that keeps the clusters apart. The pass lays out a new cluster's claim before
  its members move into it (as since D12), so no member stands in another cluster's region while behaviours hear of
  the change.
- `HistoryRewind` already rewinds only the current cluster's entities (§5); in a shared scene the others stay where
  they are, beyond reach.
- Portals look up the scene of the cluster a face is in (`PortalSpaces.SceneOf`), which is the shared scene.

**Isolation is by distance.** A claim holds its cluster's cells padded by half a reach, and claims never meet, so any
two clusters' cells are at least `ClusterReach` (R) apart along some axis. What that gives, as proven by scenario 87:

- A query that starts inside a cluster's cells and reaches less than R minus h touches no other cluster's colliders,
  where h is how far a collider of the other cluster stands out past its own member's cells. A member container
  occupies every cell its box meets (up to `MaxMemberCells`), so a chunk's ground inside its box adds nothing; an
  entity adds its size; an entity moving between passes adds how far it went since the last one (its cluster's cells
  are worked out at the pass), at most half a reach before `KeepInClaims` moves it; a member container too large to
  claim more than its centre cell (warned, 8b) has no bound. In the scenario, through 200 passes with merges, splits,
  a reservation taken and a re-claim, the closest any collider came to another cluster's cells was 1,998 m at a reach
  of 2,048 m: a mover at 800 m/s, 49.9 m past its cells between passes. An overlap box reaching R minus the largest
  overhang from every cell of every cluster found only the cluster's own colliders.
- A query clamped to the claim it starts in never leaves it. `PhysicsFrame.ClaimExit(origin, direction)` is the
  distance to that claim's edge along the direction (a slab test, no allocation): the current cluster's claim inside a
  callback, else the claim that holds `origin`, else the nearest one; from a point outside its claim (a fast mover
  before the next pass), the claim widened by half a reach, whose edge is the nearest any other cluster's cells come;
  0 from a point far from every claim; infinity for a frame with one cluster. `PhysicsFrame.Raycast` and
  `SphereCast` clamp a cast by it. Clamped this way, a collider of another cluster is touched only if it stands out
  more than half a reach past its member's cells.
- Analyzer rule NEB0006 reports a cast with no maximum distance or an infinite one (D9).

**What Unity does on an in-scene re-pose** (scenario 87, a stack of three boxes resting on a 65 x 65 mesh ground, the
lowest in a trigger; Editor, EditMode, `PhysicsScene.Simulate`):

| | Separate | Shared |
|---|---|---|
| Re-claim (an origin shift in the scene, both modes) | nothing raised again, no exit; asleep; 0.0000 mm | the same |
| Merge into another cluster | `OnCollisionEnter`/`OnTriggerEnter` raised again for each box (3), no exit; `OnPhysicsSceneChanged` 3; `IsReentry` true | nothing raised again, no exit; `OnPhysicsSceneChanged` 0; `IsReentry` false |
| Sleepers, position, fall-through | asleep, 0.0000 mm, none | asleep, 0.0000 mm, none |

Moving a whole cluster's content by the same delta in one scene keeps every contact pair: the pairs are among the
moved colliders, and their relative poses do not change.

**The broadphase.** Under Sweep and Prune, Unity's default (`ProjectSettings/DynamicsManager.asset`,
`m_BroadphaseType: 0`, in Nebula's test project and in the first game), the first step after a re-pose sorts every
moved collider past every collider it crossed. In a scene of its own a cluster moves as one, so nothing is crossed;
in a shared scene a merge or a re-claim moves colliders kilometres past other clusters'. Measured: 50 chunks (5,550
colliders) merged 8.4 km into a cluster of 6,000 colliders cost 321 to 465 ms in that step with Sweep and Prune, 1.0
to 1.3 ms with Automatic Box Pruning (the separate mode's step: 2.6 to 4.2 ms either way). Shared mode therefore wants
Automatic Box Pruning; in the Editor, Nebula warns once when a frame's clusters first share a scene under Sweep and
Prune. With Automatic Box Pruning the steady step costs the same as with Sweep and Prune in both modes (within noise).

**Measured** (scenario 87, Editor, one worker, dt 1/30 s; each place a 65 x 65 mesh ground, five boxes asleep on it,
one body kept awake, as §9; places 24.6 km apart, one cluster each; Sweep and Prune unless said):

| | Separate | Shared |
|---|---|---|
| `PhysicsFrames.Simulate`, 1 cluster, median / p95 | 0.07 / 0.12 ms | 0.04 / 0.11 ms |
| 25 clusters | 1.5 / 2.0 ms | 0.05 to 0.10 / 0.11 to 0.15 ms |
| 100 clusters | 8.2 / 9.5 ms | 0.16 to 0.18 / 0.22 ms |
| 198 clusters | 16.5 to 17.1 / 17.4 to 18.0 ms | 0.24 to 0.28 / 0.36 ms |
| Scenes loaded at 198 clusters | 198 (the Editor runs out of scene culling masks past about 64 preview scenes and logs it; physics is unaffected) | 1 |
| Attaching 198 places (cluster and scene creation) | 165 to 175 ms | 45 ms |
| First pass, 198 places | 0.6 ms | 0.7 to 0.8 ms |
| Unchanged pass, 198 clusters | 0.06 to 0.08 ms | 0.06 to 0.07 ms |
| Pass with 1 % of places changed (2 of 198) | 0.5 ms | 0.5 to 0.6 ms |
| `KeepInClaims`, 198 entities, none out | 0.04 to 0.05 ms | 0.04 to 0.05 ms |
| Merge of 50 chunks into a 6,000-collider cluster: the pass | 33 to 39 ms | 9 to 10 ms |
| The first step after it, Sweep and Prune | 3.9 to 4.2 ms | 321 to 465 ms |
| The first step after it, Automatic Box Pruning | 2.6 to 2.7 ms | 1.0 to 1.3 ms |
| Managed heap growth, 198 places | about 1.2 MB | about 0.2 MB |
| Native memory growth, 198 places (`Profiler.GetTotalAllocatedMemoryLong`, noisy) | 39 to 129 MB | 8 to 10 MB |

A frame of one cluster steps, passes and allocates the same in both modes; it is bit for bit the same (scenario 83's
one-cluster comparison runs in both).

**Warnings are keyed on three game frames.** The once-per-call-site warnings (D7's ambiguity, D12's nearest claim)
key a site on the nearest three stack frames outside Nebula, so one helper called from many places warns for each
caller; a call Nebula made alone keys on the nearest frame outside the type that called it (`PhysicsFrames.SiteOf`).
The throttle (one walk per 0.5 s, 64 sites) is unchanged.

**Tests.** Scenarios 82 to 85 run in both modes (each fixture is parametrised by `ClusterScenes`); the assertions that
differ are the scene of a lone cluster, `OnPhysicsSceneChanged`, `IsReentry` and the ambiguity warning for `Scene` and
`PhysicsScene`. Scenario 87 (`ConformanceFrameSharedSceneTests`, both modes) holds the measures above; its
`TheCostsWithBoxPruning` is explicit, because it switches the project's broadphase for its run.

## 8g. M5 as option B (NEB-508): a scope's space in clusters, on a worker

M5 gives a scope's open space what §1 to §8f gave a physics frame, without making it a frame: on a worker, the root
containers of a scope are simulated in clusters, each about its own origin, in the one scene they already share (D20's
shared mode, applied to a scope). A client, the wire, the lease rows and what is saved are unchanged: everything that
leaves the worker is absolute (scope cells and frame-local doubles), and the clusters are the worker's own business.

**D14 (brought over from A) The reach is a per-scope setting.** `ScopeClusters.SetReach(instanceId, metres)`, default
`ScopeClusters.DefaultReach`, 4,096 m. It is the scope's `ClusterReach` (D3): two root containers closer than it are
in one cluster.

**D15 (brought over from A) A lone entity takes its cluster with it.** In a physics frame and in a scope's space, an
authoritative entity alone in its cluster that `KeepInClaims` finds out of its claim moves the cluster's origin
instead of moving to another cluster (`FollowWithClaim`; the test switch `PhysicsFrames.FollowClaims`). A fast mover
in empty space is never re-posed and keeps one cluster.

**D21 Members are the root containers a worker holds in the scope, grouped by the grid rule at the scope's reach.**
A root container is one with no fixed parent that does not move and stands in the scope's own space (a chunk of the
scope's grid, a placed room; not a chunk hosted in a planet's frame), in a scope whose `ScopeFrame` is not
following or public (a pinned instance frame too, since phase 2: D28). Its box is its own: the carriers standing in it
(a planet in its chunk) are not counted (D30 replaced "counted whole", which was never applied). `ScopeClusters.Pass` (every
`PhysicsFrames.ClusterPassTicks`, after the frames' pass) groups them by the cells of the reach their absolute boxes
meet (D3, up to `MaxMemberCells`), merging early and splitting late as D4. A pass whose roots did not change (a digest
of their ids) costs a digest. Entities are not members: they stand in a member and go where it goes (but see D24).

**D22 A member is posed at its absolute position minus its cluster's offset, inside a claim, in the scene it already
shares.** Each cluster has an origin cell (`ScopeCluster.Cell`; simulation = absolute + `OriginOffset`, and
`OriginOffset` = -Cell x CellSize) and a claim (D12): its members' boxes padded by half a reach, in whole reaches of
simulation space, never meeting another claim. A new or moved cluster is placed in the free region nearest Unity's
origin, one reach larger than it needs. The primary cluster carries the `ScopeFrame`'s own cell; with one group there
are no clusters at all, and when the scope comes back to one group it adopts that group's cell (`AdoptCell`), moving
nothing. Clusters are in one scene, so isolation is by distance (D20): the members of two clusters are at least a reach
apart. A conversion that names an absolute point no claim holds reserves an empty cluster there, kept four passes, or until
a group stands over it: one absolute point has one cluster, and a cluster with members answers for a point before a
reservation does. When the scope's last runtime container on the worker goes, its clusters go with it.

**D23 The worker keeps each cluster's origin near its members; nobody else moves it.** This replaces, for a
clustered scope, `FollowOwnedCells`, `RuntimeGrid.ShiftOrigin` and `KeepOriginNear`: `ShiftOrigin` is ignored with a
warning, `KeepOriginNear` returns at once, and the pass places a cluster again when its claim's far corner is more than
`ScopeClusters.RecentreDistance` (8,192 m) from Unity's origin (or half its size plus a reach, for a larger claim) and
its centre has moved more than a reach from where it was placed. A cluster a lone entity leads (D15, D24) is not
recentred while its claim fits.

**D24 Entities directly in a root container are kept in their cluster's claim.** After the callbacks, an authoritative
entity standing directly in a clustered scope's root container (not inside a frame) more than half a reach out of its
claim goes to the cluster whose claim holds where it is, or to a reservation made there, its absolute position,
velocity and history kept (`NetworkIdentity.ShiftScopeSpace`). One alone in its cluster takes the cluster with it
instead (D15), absorbing an empty cluster where it went, and the pass counts its container as reaching to it.

**D25 A re-pose moves containers, entities, carriers and the registry together.** The pass and the keep move a
cluster's members by `AboutCell` (a chunk's centre about its new cell, the same arithmetic as `RuntimeGrid.CenterOf`),
inside `PhysicsFrames.BeginRebase`/`EndRebase`, so a planet's carrier and every frame it carries rebase by its own
delta (D7's carrier rule, per cluster). Character controllers are suspended across it, entities in a moved root shift
their history and interpolation, the runtime hash is rebuilt once, and `ScopeClusters.Reposed` (cluster, delta,
containers) is raised for each cluster whose members moved. A chunk registered from its placement lands about the
cluster that owns its position; `RuntimeGrid.CenterOf`/`CoordOf` and the hosted lattice's centre answer per cluster,
in double where it matters (`ContainerPlacement.Child(string, Double3, ...)`).

**D26 Inside a callback a position answers for the entity's cluster; outside one, by position.** The worker makes the
ticking entity's scope cluster current (`ScopeClusters.Current`), as D7 does for frames, and `PhysicsFrames.Near`
does the same. Public members that change meaning in a scope of several clusters on a worker:

- `ScopeFrame.Cell`, `OriginOffset`, `OriginOffsetPrecise`: the current cluster's; with none current, the primary's,
  with a once-per-site warning naming the by-position calls. A scope of one cluster answers as before.
- `ContainerRegistry.ToFrame(Double3, instanceId)`, `ToFramePrecise`: about the cluster whose claim holds the
  absolute point (reserving one if none does). `ToAbsolutePrecise(position, instanceId)`: about the cluster whose
  claim holds the simulation point, else the nearest.
- `ToFrame(Bounds)`/`ToAbsolute(Bounds)`: the whole box about the cluster of its centre; a box spanning two clusters
  is not split (it is at least a reach across), and code that needs each part converts each.
- `ScopeFrame.Shifted`/`AnyShifted` fire for the primary's origin only; the others' moves are `ScopeClusters.Reposed`.
- `PhysicsFrames.Convert`/`ConvertLocal` through scope space carry a point from the cluster it came up in to the one it
  goes down into; `Offset`/`Distance` between things in two clusters (a planet's rider and a far crate) are true
  absolute offsets. A scope-space double from `ConvertLocal(..., null)` is about the from-side's cluster.

**D27 One cluster is today's, bit for bit; clustering wants Automatic Box Pruning.** `ScopeClusters.Enabled` (on) is a
test switch: a scope of one group is identical with it on and off (scenario 88). Re-poses happen in the scope's one
scene, so under Sweep and Prune the first step after one re-sorts what it crossed; Nebula warns once in the Editor
when a scope first goes into clusters under Sweep and Prune.

**Measured** (scenario 88, `ConformanceScopeClusterTests`, Editor, one worker, tick 1/60 s, physics 1/30 s; chunk
cell 2,048 m, reach 4,096 m, runtime bucket 8,192 m as a chunked world sets it):

| | |
|---|---|
| Two crates resting 10^9 m apart in one scope, clustered | each step 0.000 mm, drift 0.000 mm, asleep, placed within 0.37 mm, simulated 9.7 km from Unity's origin |
| The same with one origin (today) | placed 0.37 m off; a 3 m/s push moves it 0.000 m (0.100 m expected) |
| A ship flown 16 km from one group into the other | merged, no step off by more than 0.001 mm, 8 re-poses |
| Leaving a far planet's frame into scope space and back | worst 0.38 mm against the absolute path |
| A lone mover at 10^6 m/s for 10 s | one cluster throughout, worst step error 0.43 mm, never more than 11 km from Unity's origin, 0.16 ms a tick with the step |
| 3,031 root chunks (1,331 around one ship, 34 far groups of 50), 35 clusters | first pass 14 ms; unchanged pass 0.19 to 0.21 ms, no allocation; 1 % changed (the ship moves a chunk on) 4.3 ms median, 7.2 ms p95 |
| `ScopeClusters.KeepInClaims`, 200 entities, none out | 0.04 ms |
| Merging a 50-chunk group (5,000 colliders) into a 6,000-collider cluster | the pass 1.7 ms; the first step after, Sweep and Prune 171 to 178 ms, Automatic Box Pruning 0.46 to 0.58 ms |

## 8h. M5 phase 2 (NEB-508): the mesh, instance scopes and NEB0007

Phase 2 takes §8g out of the one worker: what the gateway, a second worker and a client make of a scope in clusters.
Nothing on the wire, in the lease rows or in what is saved changed for it.

**Interest is filed by absolute position, through the entity's own cluster.** A worker's region key for an entity in a
scope's space was made from `ScopeFrame.Cell`, which outside a callback is the primary cluster's (D26): an entity in a
far cluster was filed 10^9 m from where it is, and a client next to it was never sent it. `WorkerInterest` now reads
the cell with the entity's cluster current (`PhysicsFrames.Enter(entity)`), as its frame-local branch already did. A
gateway needed no change: its region of a root chunk's entity is the lease row's absolute centre plus the entity's
chunk-local position, and anything else converts by position (`ContainerRegistry.ToAbsolutePrecise`, which answers per
cluster); in the dev loop's shape (gateway and worker in one process, one registry) it files every entity where the
worker does.

**Between workers only the wire crosses, and it carries nothing a cluster decides.** A handover, a ghost and a spawn
carry container-local poses; a chunk's absolute place is its lease row's. So a worker that receives an entity stands it
about whatever origin its own cluster of that chunk has, which need not be the sender's. The mesh tests run two workers
in one process (they share one set of clusters), so they check the wire, not two independent cluster states; nothing a
worker sends names a cluster, so there is nothing for two states to disagree about.

**D28 An instance scope is clustered as a scoped grid is; a root placed from its row is re-posed from its absolute
centre.** A pinned instance frame (`docs/scope-frames.md` D11) is clusterable: its parts near the pin form the primary
cluster, which keeps the pin's cell while it is the largest group, and a part far from it gets an origin of its own.
When the instance is one group again the frame adopts that group's cell, as a grid's does; the frame still never
shifts, because nothing moves when it adopts. A grid that later takes over the scope's frame (`ScopeFrames.Ensure`)
first stands every part back about the pin's cell and forgets the clusters (`IClusterCells.Forget`), so the
activation's re-place (scope-frames D5) finds one origin. A root runtime container registered from a placement keeps
the row's absolute centre in double (`Container.PlacedCenter`), and a re-pose stands it at that centre plus the new
cluster's offset rather than moving it by a delta: a part that arrived while the instance had one origin, placed about
the pin 10^9 m away where a float is 64 m apart, lands exactly when the pass gives it its own cluster.

**NEB0007 reports a bare scope origin read.** `ScopeFrame.Cell`, `ScopeFrame.OriginOffset` and
`ScopeFrame.OriginOffsetPrecise` read in game code outside a `NetworkBehaviour` and outside
`using (PhysicsFrames.Near(...))` are warned at compile time (`docs/frame-analyzer.md`), as the runtime already warns
once per call site.

**The re-pose's rehash stays whole.** A re-pose rebuilds the runtime broad phase from every runtime container. With
3,031 root chunks in buckets of four cells (8,192 m, as a chunked world sets them) that costs 0.47 to 0.52 ms median
(p95 0.63 ms, one run 3.3 ms), once per re-pose, not per tick: a lone mover that re-poses every tick in such a world
would pay it every tick, under a millisecond against a 16 ms tick. Not worth an incremental rehash today.

**Measured** (scenario 88, `ConformanceScopeClusterMeshTests` and `ConformanceScopeClusterTests`, Editor, tick 1/60 s,
chunk cell 2,048 m, reach 4,096 m):

| | |
|---|---|
| Dev loop: a rock 10^9 m out, in the second cluster, its gateway in the worker's process | worker and gateway file it under its absolute position's region (the primary's origin would have put it elsewhere); the client 2 m away subscribes it from its worker and is sent it; the gateway's absolute is 0.001 mm off, the spawn's chunk-local position 0.001 mm |
| A far cluster's chunk dealt from w1 to w2, three rocks in it | all handed over, chunk-local positions bit for bit, absolute 0.000 mm, as a client places them 0.015 mm |
| A ship at 600 m/s across a seam between w1 and w2, 10^9 m out | handed over at tick 33 of 120; never off its line by 0.001 mm, never off its tick lattice by more than 0.063 mm, the client's view and the worker's 0.000 mm apart, simulated 3.3 km from Unity's origin on w2 |
| An instance's two parts 10^9 m apart, crates resting on each | two clusters, the hall's about the pin; each step 0.000 mm, asleep, placed within 0.35 mm; the vault, placed 64 m-coarse on arrival, read back 0.32 mm from its row |
| A grid taking over that instance's frame (parts 50,000 km apart) | every part about one origin again, the vault 2 m off its offset from the hall (a float 50,000 km out) |

## 8i. M6 (NEB-509): the client holds its frame as the worker does

Until M6 a client kept the root at minus its origin and every member at its frame-local position (D2), and drew a
large frame about a render origin near the camera (`docs/container-tree.md` D25): the pivot at the carrier's pose
times the render origin, the root at minus it, and, while cameras drew, the render origin moved from the root down to
each of its direct children and back (`ShiftChildrenWhileDrawing`). That was every member of every frame written twice
a rendered frame, and the transforms it dirtied synced again before the next query. M6 gives the client D1's layout,
so the draw-time shift has nothing left to do. Nothing on the wire, in what is saved, or in the protocol changed for
it: frame-local coordinates are the same numbers on every process, and the layout under the root is each process's
own.

**D29 A client's frame is laid out as a worker's: members carry one origin, which follows the render anchor.**

- *Where things sit.* A client keeps one cluster per frame (as before). Its root stays at the identity under the
  pivot, and each member sits at its frame-local position less the cluster's origin C, worked out in double, exactly
  as on a worker (`FrameCluster.MemberOrigin` is C on both; the old `MembersCarryOrigin` switch is gone). `LocalOf`,
  `PointOf`, `PlacedPosition`, `Attach`, `NetworkIdentity.LocalPosition` and `SetLocalPose` read and write through
  that one value, so none of them asks which role it is in any more.
- *How the frame is placed for drawing.* The pivot alone carries the drawn pose: at (T + R(S C), R, S), where (T, R, S)
  is the carrier's pose and the sum is worked out in double (`PhysicsFrame.LocalToRenderPrecise(C)`, the carrier
  itself composed in double through an outer drawn frame as before). A planet's frame that turns with its carrier turns
  its pivot; nothing under the pivot is written for it. What Unity composes under the pivot is a member's offset from C
  (at most about 2.6 km, see below) turned by R: a float rotation turns 2.6 km with about 0.2 mm of rounding, against
  the centimetres that 200 km turned in float would cost. `SceneRenderOrigin` places the pivot from the same double
  pose less its offset, as before.
- *How it simulates.* A prediction step puts the pivot at the identity (the root is there already), so the members'
  simulation poses are the worker's own layout about C: the only switch between the two roles is the pivot's pose, one
  transform.
- *Where C sits and when it moves.* By the worker's rule (`NextOrigin`: once the anchor is more than
  `OriginShiftThreshold`, 2,048 m, from C, C moves to the anchor snapped to `OriginShiftStep`, 1,024 m). The anchor is
  `PhysicsFrames.RenderAnchor`, else the content anchor (the pawn), read in the frame's coordinates (composed in
  double when it stands under the root, through the frame's drawn pose when it stands in a frame inside it, a crew
  member in a ship on the planet). `PoseForRender` moves C as it poses the frame; a prediction step moves it to what it
  predicts when that is beyond the threshold (it rarely is: drawing keeps C near the anchor, and the anchor is the
  pawn or its camera). An anchor outside the frame's container (a camera in orbit around a planet's frame) moves
  nothing: what it sees of the frame is far enough away that a float's spacing at C does not show. With
  `PhysicsFrame.UseRenderOrigin` off C goes back to, and stays at, the frame's own origin. A worker and a client may
  hold different origins for the same frame; nothing that crosses between them names one.
- *What a shift does.* The worker's own `ShiftOrigin`: every member posed again about the new C once (an anchored
  member from its exact frame-local point), sleeping bodies put back to sleep, one `Physics.SyncTransforms`, and
  `PhysicsFrame.Shifted` raised with the delta. Prediction and reconciliation state, interpolation buffers and the
  owner's history are container-local and do not move (the history ring of a worker's lag compensation is not kept on
  a client), so the entities' part of a worker's shift (`ShiftFrameIn`) is skipped, and `NetworkBehaviour.OnOriginShifted`
  stays a worker's callback: a game's handlers were written for the caches its authority keeps, and a client moving a
  frame's origin changed nothing a behaviour was handed. (Before M6 a client's prediction step moved the origin too, by
  moving the root, and raised nothing either.) Physics bodies in the client's frame scene move with their
  members, velocities untouched. Anything a game caches in member or simulation coordinates moves by the delta in
  `Shifted`; anything it caches in frame-local or drawn coordinates does not move. The shift happens in `PoseForRender`
  before the pivot is placed, or inside a prediction step, so the frame is never drawn half-shifted: scenario 49 checks
  the drawn offsets from the camera across the shift frame, sub-millimetre.
- *How often.* After a shift the anchor is within about 900 m of C (half a step on each axis), so the next comes after
  about 1.2 to 2.9 km of travel: a pawn walking at 1.5 m/s shifts about every 13 to 30 minutes, a buggy at 20 m/s about
  every 60 to 150 s, a ship at 200 m/s about every 6 to 15 s, something in low orbit inside a planet's frame at 7 km/s
  about every 0.2 to 0.4 s. At most one shift per frame per frame. The threshold is twice the step, which is the
  hysteresis: an anchor moving back and forth across a boundary does not shift again.
- *What a shift costs.* One write per member plus the sync, once per shift, instead of two writes per member every
  rendered frame (measured below).
- *What it gives up.* Before M6 a member was drawn at its offset from a render origin that sat at the camera, so a
  tool held in front of a camera held within 0.05 mm a frame. Now it is drawn at its offset from C, up to about 2.6 km,
  so the float pose Unity composes under the pivot is good to a few hundredths of a millimetre, and turned through the
  planet's rotation each frame it jitters by up to about 0.2 mm (scenario 49 measures 0.07 mm; a fifth of a 1080p
  pixel at 0.4 m). A game holding its first-person items under the camera, which it places in double, sees none of
  it. A game that needs more can lower `OriginShiftThreshold` and `OriginShiftStep`, which shifts the client (and the
  worker) more often.
- *Things a game put under `Root` or a `ContentRoot`.* As on a worker: a direct child of the root carries C, so put
  it there with `Attach` (or `PlaceIn`, or by spawning) and read it with `LocalOf`. One written with its frame-local
  numbers as its `localPosition` is right only while C is zero, which on a client is no longer always. Anything deeper
  (under a member, a chunk's ground, a ship's interior) is unchanged.
- *`Root.position` on a client* is the drawn position of C, not of the frame's origin. `PhysicsFrame.RenderPosition`,
  `RenderRotation`, `LocalToRender` and `RenderToLocal` are what to read.

**Measured** (`FrameRenderCostTests`, Editor, a client, a planet's frame turning, members in a ring around the pawn,
300 frames each; median ms of a client's frame, the posing, one prediction step, the draw hooks and the sync after):

| Members | Before: pose / predict / draw begin / draw end / sync / total | After: pose / predict / draw begin / draw end / sync / total | One shift |
|---|---|---|---|
| 300 | total 0.585 | 0.128 / 0.242 / 0.001 / 0.000 / 0.001 / 0.370 | 0.23 |
| 1,000 | total 1.635 | 0.318 / 0.611 / 0.002 / 0.000 / 0.001 / 0.933 | 0.69 |
| 3,000 | 1.08 / 2.03 / 1.139 / 0.345 / 0.806 / 5.414 | 0.923 / 1.725 / 0.004 / 0.000 / 0.001 / 2.685 | 2.70 |

No allocation either way. The draw hooks and the sync after them went from about 2.3 ms to under 0.01 ms at 3,000
members, which is the saving. A shift costs about as much as one frame's draw-time shift did, once every few seconds
at most for a ship and every 13 minutes or more for a walking pawn, instead of every rendered frame. The frame in which
the origin moves (a pawn moved 3 km) took 6.2 ms at 3,000 members (posing, a prediction step and the shift). Scenario
49: a camera at 300 m/s over ground 205 km out moves the origin 3 times in 1,200 frames, each a single write per
member, and the ground holds within 0.14 mm against the camera in the shift frames, 0.20 mm in the others; a pawn
predicted at 250 m/s across 3 client shifts is never corrected and stands where its worker has it to under 0.001 mm; a
tool held 0.4 m in front of a camera 20 km from Unity's origin holds within 0.073 mm a frame (under 0.05 mm before M6,
about 4 mm without the scene render origin).

**Public members.** `PhysicsFrames.ShiftChildrenWhileDrawing`, `RenderOriginThreshold` and `RenderOriginStep` are
`[Obsolete]` and do nothing (a pinned game still compiles). `PhysicsFrame.RenderOrigin` is now C narrowed (it was the
render origin; both are "the point the frame is drawn about"). `UseRenderOrigin` keeps its meaning (off: the client
does not move the frame's origin). `BeginDrawing` and `EndDrawing` (internal, which a game may call by reflection
around its own skinning pass) still move the scene near the camera and pose the drawn scopes; they move nothing under
a frame. `PhysicsFrames.ShiftOrigin` may now be called on a client too.

**What still costs every frame.** A planet that turns moves its pivot every rendered frame, and a prediction step
moves the pivot to the identity and back: each pivot move dirties every collider in the frame, and the next
`Physics.SyncTransforms` rewrites them all (NEB-445's hold already makes that once per rendered frame, not once per
fixed step). That is the remaining part of a client's per-frame cost in a large turning frame, and it is the pose of
the frame itself, not a shift: removing it would take a frame whose physics scene is never turned (drawing it with a
turned camera instead), which is not M6.

**The origin moves at most once a frame (NEB-519).** A client follows two anchors, the predicted entity (in
`BeginSimulation`) and the render anchor (in `PoseForRender`), and for one frame they can disagree. That happens after a
teleport, or after the scope's origin moved in `Update`, because a camera the game places in `LateUpdate` still stands
where it was. The release of a prediction step, and the scope shift's own pose, then followed that stale camera and
moved the origin back, and the next step moved it again: three re-poses of every member for one teleport. Now the
origin follows the render anchor only in the per-frame `PoseForRender()`. It does not follow there either when a
prediction step has moved it, or the scope's origin has moved, since the last one: the anchor is read again once the
game has placed it. Releasing a held frame (`Unhold`) and the pose after a scope shift (`PoseForRenderAfterShift`,
called by `RuntimeGrid.ShiftOrigin` and the world's shift) leave the origin where it is. Scenario 49,
`TheClientsOriginMovesAtMostOnceAFrameWhenItsAnchorsDisagree`: one move for a teleport (2 and 1 before) and none for a
scope shift with the camera not yet placed (1 and 1 before).

## 8j. Carriers in a clustered scope (NEB-518)

**What hung.** A game's star system on one worker: five planet carriers of 390 to 550 km, 10^7 to 10^8 m apart, each
in its own chunk of one scope. Each chunk was a cluster, and every cluster stands near Unity's origin in the one scene,
so the planets' 490 km boxes overlapped there. Resolving a container in scope space was not cluster-aware on entry: the
worker tick put planet A into planet B's frame (`Resolve` found B's box around A's scene position), and `SetContainer`,
converting correctly across clusters, put A at its true place in B's frame: 10^7 to 10^8 m frame-local. That logged the
"member of a physics frame ... more than 4096 cells" warnings (it is why carriers went through `CellsOfMember`, and it
was the hang's first half), and a frame cluster whose members stood 10^8 m apart needed a claim of about (3 x 10^4)^3
lattice cells, which `FitClaim` searched for (`NearestFree`, then `Free`) without end. Found with a watchdog in
scenario 90, which aborts the stuck thread and prints its stack and every frame's claims. The scope's own `NearestFree`
(size to the fourth power) was not the hang there (299 regions tested), but it was unbounded too.

**D30 A carrier takes part in a clustered scope as a box of its cluster, nothing more.**

- *Grouped:* chunks and placed rooms only (D21); a carrier's box is not counted, and nothing is chained through it.
- *Where a carrier is posed:* about its own chunk's cluster, at its absolute position plus that cluster's offset, as
  any entity in the chunk. A cluster that needs the carrier (a ship beside the planet in another cluster) does not get
  a copy: a carried box of another cluster answers for a scope-space point by translating the point into its cluster in
  double (`ScopeClusters.Into`, in `Find`, `StillAlone` and `AnyMovingBoxMightHold`), so A is never resolved into B.
- *The door:* nothing from scope-space claims. A carrier's frame is simulated in its own scene, and moving in or out
  is a conversion in double (`ConvertLocal` with `Across`). Leaving a frame goes into the cluster whose claim holds the
  absolute point (`ScopeClusters.TryOutOf` in `Resolve`), and `SetContainer` writes the pose about that box's cluster
  (`ScopeClusters.OutOf`). An entity entering a clustered frame that nothing stands in yet (the first ship into a
  planet's frame, 200 km out) moves the frame's one empty cluster's origin to its place first
  (`PhysicsFrames.OriginToArrival`), so the arrival is written about a near origin.
- *What a thing in open space must be near:* its own chunk's cluster, so the chunks a ship stands in must be leased
  around it (ahead of a fast one). It is exact to its cluster's float, not to any planet's.
- *Bounds:* a frame cluster whose claim or need is over `MaxClaimCells` (32^3) holds none and warns once, naming its
  members; a frame claim over 64 cells is placed beyond every claim, not searched. A scope claim longer than
  `MaxSearchedClaimSide` (16 reaches, a member that ran 400 km ahead of its chunk in one tick) is placed at the first
  free place along +x past the claims' edges; a search walks shells' surfaces and stops after `MaxSearchSteps` (20,000)
  with a warning naming the member. No input makes a pass or a reservation search without end.

**What a game must do.** A point converted out of a frame into scope space is about the carrier's cluster; code that
reads a scope position by position (`ContainerRegistry.ToAbsolutePrecise`) can be ambiguous for a point far outside
every claim, so convert with the entity's cluster (`PhysicsFrames.Near(entity)`) instead. Lease chunks ahead of a ship
fast enough to leave its 3 x 3 x 3 in one tick. Nothing on the wire, in the lease rows or in what is saved changed.

**Measured (scenario 90, the game's five planets).** Alone: 5 clusters, each claim 3 reaches, 0 member warnings, an
unchanged pass 0.0005 ms (median of 200; no search, no re-pose). A ship 250 m outside Cinder's frame, coasting at 150
m/s and thrusting at 15 m/s^2, 300 ticks: worst step 0.057 mm, its crate asleep and 0.000 mm from rest, in a cluster of
its own. Two ships on opposite sides of Tessera at once: 0.060 and 0.239 mm, both crates asleep. Out of Tessera's frame
and back at 200 m/s: 0.021 mm. Across 1.22 x 10^8 m to Doormat at up to 24,383 km/s (406 km a tick), every fast step
within 0.59 of a float's grain where it was taken, then 20 km at 3 km/s and into Doormat's frame: worst 0.73 mm.

## 8k. The client holds the lead camera's frame and poses the world about it (NEB-519 phase 2)

**Why.** After M6 (D29) nothing under a frame moved while cameras drew, but a turning planet still cost a write a
frame: its pivot carried the carrier's turn, so every transform under the root changed its world pose, and Unity
synced and re-culled the planet's whole hierarchy each frame. D31 turns the problem around: the frame the player
stands in stays still and the rest of the world turns about it.

**D31 A rendering client holds one frame at its simulation pose for good, and the scene is that frame's simulation
space.** Jesse, 2026-12-09: approved (HVR-2250, option 1: hold the planet still and turn the sky about it). Agent,
2026-12-08: within that model, scope roots are posed persistently, the game's own objects take a marker, and an
unmarked root is warned about once and otherwise left as it was.

- *The held frame H.* Of the frames in the render anchor's chain (the frame whose root it is under, that frame's
  carrier's frame, and so on), the one with the most transforms under its root (`hierarchyCount`); the one held keeps
  its place unless another has twice as many. Its pivot and root stay at the identity, its members about its own
  floating origin, exactly as a worker simulates them (D1, D29): nothing under H's root is written to draw, predict or
  turn it.
- *The scene and the scope's space.* Call the scope's own space f (the space of the scope's containers and the wire:
  what the client's scene was before D31) and the scene S. P maps S into f: f = T + R s, with (T, R) H's pivot pose
  in f, worked out in double as before (`LocalToRenderPrecise`, composed through an outer frame).
  `ClientScene.SceneToScope` and `ScopeToScene` (points, rotations, directions) convert;
  `ClientScene.SceneOriginInScope` and `SceneRotationInScope` are T and R.
- *What Nebula poses, once a frame, in `PhysicsFrames.PoseForRender`:* every other frame's pivot at P^-1 times its
  carrier's pose in f; the scope's posed roots at P^-1 times their f pose. Posed roots are the replicas of the held scope
  that stand at the top of the scene in its own space (not predicted here, not a scene entity), the scope's runtime
  containers at the top (a chunk; what hangs under it goes with it), under the registry's runtime root or a root of the
  scope's own scene where `InstanceScenes` moved it, and every enabled
  `ScopeAnchored` object. Each root's f pose is kept in double (`ClientScene`), so the scene is written from double
  and never accumulates. A write to a posed root by anyone else (a game teleporting a replica) is taken as a scene
  pose and converted into f on the next pass.
- *The poses hold all frame long.* They are written in the client's update after interpolation (`NebulaClient`, as
  before) and left in place: `Update`, `LateUpdate`, `FixedUpdate`, physics queries and drawing read the same scene,
  and no Nebula API returns a pose that is only true while cameras draw. `ContainerRegistry.ToFrame(Double3, id)` and
  `ToAbsolutePrecise` answer in the scene for the held scope; `PhysicsFrames.Near`, `Offset` and `Distance`,
  `PhysicsFrame.LocalToRenderPrecise` and `RenderToLocalPrecise` answer in the scene for every frame.
- *Nebula's own placement stays in f.* What the wire carries, what interpolation and the registry compute, and what a
  container caches (its world matrix, through `ClientScene.TryScopeMatrix`) are in f; Nebula converts at the
  transform. `NetworkIdentity.SetScopePose`, `SetFramePose` and `SetLocalPose` go through `ClientScene.PlaceEntity` (an
  f pose) or `PlaceEntityInScene` (a pose converted through the carriers, which stand in the scene).
- *`ScopeAnchored`.* A game's object authored in the scope's space (a sun light, a sky dome, a far planet's impostor)
  takes the component and is posed with the scope: on enable its transform is read as its f pose, `SetScopePose`
  moves it in f, and a later direct transform write is taken as a scene pose. A scope shift moves its f pose with the
  scope (Nebula does it; the game no longer moves it in `OnOriginShifted`), so it never moves in the scene for a
  shift. Disabling it puts it back at its f pose.
- *An unmarked root.* A top-level object of a loaded scene (not a frame's scene) with a renderer or a light that
  nothing poses (no `ScopeAnchored`, not an entity or container, not a camera rig or canvas, not the anchor's own
  root) keeps its transform, which is now about the held frame rather than where it was in the scope. The client
  warns once per object, by name, at most one scan a second (`ClientScene.WarnUnposed`).
- *The held frame's origin.* On a client H's origin follows the render anchor by its own rule:
  `ClientScene.OriginShiftThreshold` (1,024 m) and `OriginShiftStep` (512 m), tunable; the worker's statics
  (`PhysicsFrames.OriginShiftThreshold` and its step) are untouched, and the client keeps them for every other frame.
  A move writes H's members (as D29), raises `PhysicsFrame.Shifted` once, and changes T, so everything posed about H
  moves with it in the same pass: no tear. The ping-pong guard of 8i (f9ab90ca, one move a frame per frame) holds.
- *Scope shifts while holding.* `NetworkBehaviour.OnOriginShifted` is raised as before, with the same delta, for the
  same entities: their scope coordinates moved. The posed roots' and anchored objects' f poses move by the delta
  (`ClientScene.Shift`, `ShiftAnchored`) and T moves with H's carrier, so nothing moves in the scene. `Shifted` on
  the held frame is not raised for it (its origin did not move).

**When each path runs.** Every pose counts on exactly one path: `ClientScene.HeldPoses` or
`ClientScene.FoldedPoses`, the folded ones by reason (`FoldedPosesFor(reason)`; the last in `ClientScene.Reason`).
The client *folds*, posing as M6 did (each frame's pivot at its carrier's pose, the scope's space the scene; the
scope's posed roots are written back at their f poses once and are no longer posed), when:

| Reason | When | Why not hold |
|---|---|---|
| `NoFrames` | the client has no physics frame | nothing to hold |
| `NoAnchor` | `PhysicsFrames.RenderAnchor` (or the content anchor) is null | no lead camera to keep still |
| `OpenSpace` | the anchor is under no frame's root | the anchor is in f, and f is the scene already |
| `PredictsInScopeSpace` | the client predicts an entity of the held scope standing in f (a ship it pilots, its pawn on a space walk) | its prediction would run in a turning scene |
| `Portals` | `DrawnScopes` poses another scope through a portal | the portal model draws other scopes about the viewer's scope space (`docs/portals.md` D41) |
| `Scaled` | H's carrier is scaled | the scene would be scaled |
| `FastMotion` | the anchor's speed through H (smoothed over 0.25 s) is over `OriginShiftThreshold / FastMotionSeconds` (512 m/s by default); it holds again under half that, and a jump over the threshold in one frame is a teleport, not speed | H's origin would move, and write every member, more often than every 2 s |
| `Forced` | tests (`ClientScene.ForceFolded`, internal) | scenario 49 pins the folded model |
| `NotRendering` | a worker or gateway, or before the first pose | never holds |

There is no opt-in for the old model besides these. A change of H (planet to ship), or between holding and folding,
is one pass: the frames' and roots' f poses are all known in double, so the pass writes them about the new scene and
nothing near the camera jumps (scenario 91 (b)).

**Prediction.** A predicted step runs in the server's pose: `BeginSimulation` puts the simulated frame's pivot at the
identity. For H that is where it is already: no write. A predicted entity in another frame (a ship whose frame is not
H, standing on a held planet) still moves that frame's pivot to the identity and back, as M6 did: two pivot writes and
that frame's hierarchy synced twice per step, nothing of H's. A frame's members are in its own physics scene, so that
frame standing at the identity over H's ground for the step touches nothing of H. An entity predicted in f folds
(`PredictsInScopeSpace`).

**Lighting.**

- *Ambient probe.* While holding, `RenderSettings.ambientProbe` is the game's probe (taken as lit in f) turned by
  R^-1, fitted again once the scene has turned `AmbientProbeStepDegrees` (0.05 degrees) since the last fit; folding
  restores the game's probe, unless the game set another since. The turn is a least-squares fit of the order-2
  harmonics over 26 directions (`ClientScene.Rotate`), exact for the probe's band limit. `RotateAmbientProbe = false`
  leaves the probe alone. A game that sets the probe while holding sets it in f, as before.
- *Reflections.* Not touched by default. `ReflectionRefreshDegrees` (0, off) raises `ReflectionRefreshDue(turn)`
  once the scene has turned that far since the last time, with the accumulated turn in degrees, for a game that
  wants to render its reflection probe again.
- *Shadows.* Nothing to do: the sun light is a `ScopeAnchored` object, so its direction turns in the scene as the
  planet turns. Cascades follow the camera as always, and the shadow map is rendered every frame either way.

**What a game must do.** Mark its sun, sky and far objects `ScopeAnchored` and stop moving them in
`OnOriginShifted`; set the ambient probe in the scope's space (or turn `RotateAmbientProbe` off); write a replica's
pose through Nebula, or know that a transform write is a scene pose; convert positions it keeps in the scope's space
with `ClientScene.SceneToScope` and `ScopeToScene` before comparing them with a transform. Nothing on the wire, in
what is saved, or in the protocol changed.

**Limits.**

- Only the lead camera is near Unity's origin. A second camera far from it (a mast camera 30 km across the planet)
  sees a consistent scene, to a float's step at its distance from the anchor, as any camera far from the origin did
  before.
- `ContainerRegistry.Find` and `Resolve`, and the `Bounds` forms of `ToFrame` and `ToAbsolute`, take and answer
  scope-space (f) points, as the registry's boxes are in f; convert with `ClientScene.SceneToScope` first.
- Authored cell scenes of the public world (`NebulaWorld`'s streamer) and baked containers are not posed: they keep
  their f transforms and are warned about if drawn. A game that holds frames over a streamed world should put those in
  a frame or mark their roots.
- A non-root `NetworkTransform` that syncs in world space on a replica in f interpolates in the scene, which turns
  slowly under it.
- A replica the game parents under another object is not a posed root: it goes where its parent goes.
- A turning frame that is not held (the planet, seen from a ship flying off it) is drawn through its carrier's
  rotation, a float from the wire: 205 km from its centre the rotation's grain is a few centimetres from one frame to
  the next, as it was for every frame before D31. Holding the frame the camera is in keeps that grain away from what
  is near the camera.
- A client crossing (an entity changing container on a client) keeps its world pose through Unity's float
  re-parenting about the new box: when that box stands a kilometre off in the scene, a millimetre or so (1.4 mm at
  972 m in scenario 91), as before D31.
- A top-level object the game places in the scene itself, through Nebula's conversions, every frame or as it plays
  (far ground, pooled effects, telegraphs) is drawn where it belongs but would be warned about as unposed. A game
  marks it with a `PosedInScene` component or `ClientScene.MarkPosedInScene(root)`: Nebula writes nothing to it and
  does not warn. Unlike `ScopeAnchored`, it says the transform is a scene pose, not a scope-space one. The warning
  names both markers (NEB-519 follow-up; scenario 91).
- A ship held in open space (a passenger standing aboard; the anchor on the pawn) poses the scope's chunks about it
  wherever they live. Until this fix a chunk counted as a posed root only under the registry's runtime root, so in a
  game with instance scenes, which makes each chunk a root of the scope's own scene, no chunk was posed: the ship's
  body under its chunk was drawn at its scope pose, kilometres from the passenger (28.6 km in scenario 91 (f); 1.2 km
  in Holoverse). After it: the hull, a replica beside it and the next chunk within 0.6, 0.5 and 1.3 mm of the double
  truth while the ship flies and turns. Holding a ship in open space is correct now, but it is not cheaper than
  folding: every frame the ship moves or turns, every posed root of the scope is written (27 roots of 667 transforms
  each: the writes 0.04 ms, and 18,009 transforms left for Unity to sync and draw again, about what
  `FrameDrawCostTests` prices at 2.4 ms for 16,700), where folding writes the ship's own frame alone. The same fix
  poses a game's space chunks about a held planet (they were left at their scope pose; harmless 240 km off, wrong
  nearer), and writes them each frame the planet turns. `ClientScene.AnchorSpeed` reads the fast-motion rule's
  measure: it folds above 512 m/s of the anchor's motion through the held frame, smoothed over 0.25 s; frame and
  tick aliasing reads that motion 4 to 6 % high, and noise across the direction of travel (a prediction correction,
  a camera rig) reads it higher still, since the rule averages the length of each frame's step.

**Analyzer.** No new NEB rule. What D31 asks of a game (mark an object, convert a stored scope-space position) is
not visible in source: whether a root is drawn in the held scope, and whether a stored position means f or the scene,
are runtime facts. The once-per-object warning and the counters cover them; NEB0003 to NEB0005 and NEB0007 still apply.

**Measured.** `FrameDrawCostTests` (a town in the planet's frame, a pawn walking in it, one prediction step, the pose,
a render and the sync after, median of the run; the "today" rows are the folded model, forced):

| | x1 (16,700 transforms) | x4 (66,800 transforms) |
|---|---|---|
| Nothing moving (the floor) | 0.986 ms | 2.596 ms |
| Today, planet turning | 3.340 ms, 16,702 changed under the root a frame | 11.674 ms, 66,802 changed |
| Today, planet still | 3.008 ms, 16,702 changed | 10.426 ms, 66,802 changed |
| D31 held, still | 0.973 ms, **0** changed | 2.554 ms, **0** changed |
| D31 held, turning | 0.938 ms, **0** changed | 2.554 ms, **0** changed |

On foot, the held frame does no transform write below its root, turning or not (the target; measured 0 at both
sizes), and its frame costs what a frame with nothing moving costs. What still moves a frame: the held frame's own
origin moving (once per kilometre the camera travels, every member written once: 1.9 ms at x1, 10.2 ms at x4, as
under D29), other frames' pivots (one transform each, once a frame, while they move about the held one), the scope's
posed roots (one write each, only when their scene pose changed), and a prediction step in a frame that is not held
(two pivot writes). Three float traps were found on the way and fixed: a turning carrier's `lossyScale` (one to 1e-7,
different each frame) wrote the held pivot's scale and moved T by centimetres, so the held frame is read unscaled;
a descendant's rotation read through scene rotations, and a posed root's `lossyScale`, carried the same noise into
scope-space poses 200 km out, so they are composed from local poses (`PhysicsFrames.RotationIn`,
`ClientScene.RootScale`).

Scenario 91 (`ConformanceHeldFrameTests`): a day of a planet turning under a player on its ground, in 360 steps: the
pivot at the identity and nothing under the root written at every step; the sun's direction off the double truth by
3.0e-7 rad and a second planet's by 3.0e-7 rad; the ambient probe within 1.4e-6 of the probe lit from the turned
sun (and exact to 1e-4 for an arbitrary turn). Planet, ship, open space: held planet@1, ship@121, folded
(OpenSpace)@180; what stands in the ship moves at most 0.031 mm a frame against the camera across both changes; the
planet's rock, against its double truth from the same float inputs, at most 0.132 mm, held or not (drawn through
the planet's float turn once the planet is not held it steps by up to 83 mm a frame, the grain above); the pawn
stepping out of the ship into open space lands 1.4 mm from where it stood, Unity's float re-parenting under a chunk
972 m away (a limit, as before D31). A pawn walking 1.5 km on a held planet: the origin moved once, by 1,024 m on
the 512 m grid, `Shifted` raised once, no tear and no correction (0.000 mm). A mast camera 3.9 km from the scene's
origin sees a post 1.1 mm off its truth, a hull camera 30 km away 2.1 mm (float at their distance). A scope shift of
(-65,536, 0, 32,768) m: `OnOriginShifted` raised once with that delta, scope poses moved by it exactly, nothing in the
scene moved (0.000 mm), the held frame's origin untouched. The folds: `NoAnchor`, `OpenSpace` and `FastMotion` (600
m/s) each counted, held again once it slows, every pose counted on one path. An unmarked drawn root is warned about
once; a marked one is not. Scenario 49 runs the folded model (`ForceFolded`) and is unchanged.

## 8l. Leaving a frame where nothing is leased, and placing by absolute point (NEB-520)

**What a game found** (Holoverse, on one worker, its system in clusters at 4,096 m). A ship flew out of a planet's
frame where no chunk was leased at the exit. No claim held the point, so `Resolve` fell back to a box of the carrier's
cluster: the planet's own chunk, with the ship posed about it 245 km away. From there the next resolve found the
planet's box again and took it back into the frame, and so on every tick (438 crossings in 900 steps, the client
flickering between the two). Two things kept the exit unleased: nothing stood there but the ship, and the allocator
read a pawn in a frame at the cell of its scope-space point taken about whichever claim lay there in the shared
simulation space, not about the planet's cluster, so it leased another place altogether. Separately, a placement by
absolute point (`PlaceInScope(ToFrame(absolute))`) did no container search for an entity standing directly in a root
chunk and wrote a point about the owning cluster onto an entity read about its own: a warp drop-out 9,900 km along
landed 20 km from where it started, another inside a planet's frame.

**D32 Leaving a frame into a clustered scope's space never falls back across clusters.** The exit point is the
cluster's whose claim holds it, or a cluster is reserved there (`ScopeClusters.TryOutOf(reserve: true)`, as
`ToFrame` reserves one for a lease row), and only a box of that cluster can take the entity. Until one holds the point
the entity stays in the frame, past its face, stepping in frame-local coordinates as before; it leaves, once, when a
chunk is registered there (it joins the reserved cluster), and from that chunk the planet's box is read in double
about its own cluster (D30), so it is not re-entered. `ContainerRegistry.HeldAtExit` counts the resolves that kept an
entity in: one that keeps growing means nothing leases the space at a frame's edge. The grid reads an entity standing
in a frame (or on a carrier) at its true cell, from its scope-space position about its root's cluster
(`RuntimeGrid.CoordOf(NetworkIdentity)`, and the allocator's lead line), so a pawn's ring and lead line are leased where
it is, and a pilot's ship leaving a planet's frame finds the chunks ahead of it. The alternative, falling back into the
carrier's chunk but marking it so the next resolve does not re-enter, would leave the entity 245 km from its box,
owned by the wrong cluster and simulated 245 km from Unity's origin.

**D33 `NetworkIdentity.PlaceAtAbsolute(Double3, Quaternion)` places by absolute point.** On a worker it finds the
deepest container holding the point about the cluster that owns it (the claim that holds it, or one reserved there),
where only a box of that cluster, or a carried box of another (a planet's, D30), can hold it; enters frames; sets the
container; and writes the pose composed in double from the outermost frame's carrier pose about its own cluster. It
answers false and moves nothing when no container holds the point: lease the place and try again. On a client it writes
the pose only. `PlaceInScope` is unchanged (a scope-space pose, about the entity's own cluster).

**What a game can drop.** A pin of the space chunks at a ship nearing its frame's edge from inside, kept only to stop
the exit falling back: the exit no longer falls back, and the allocator leases at the pilot's true cell (keep the pin
if a ship with nobody aboard must leave promptly: it is held in the frame until something leases the exit). A rewrite
of an absolute point about the entity's own cluster before `PlaceInScope`: call `PlaceAtAbsolute`, which sets the
container first. Nothing on the wire, in the lease rows or in what is saved changed.

**Measured (scenario 92, in `ConformanceScopeCarrierTests`).** A ship flying out of Tessera's frame at 200 m/s with no
chunk at the exit: before, 135 container changes in 180 ticks, alternating between the frame and the planet's chunk;
after, none, held in the frame 450 m past its face with a worst step of 0.021 mm, and the grid reading its true cell
every tick (before: never, 180 of 180). With chunks leased there: one change, into the chunk where it is, worst step
0.082 mm, and no return. `PlaceAtAbsolute` 9,900 km along: in the chunk that holds the point at once, 0.000 mm off,
still there after the keep, its crate carried along (before: 9,900 km off, in its old chunk). Into Doormat's frame 100
km from its centre, where no claim holds the point: in the frame at once, 0.000 mm off the frame-local point. Where no
box is: false, and nothing moved.

## 8m. What rests in a planet's frame comes back after a restart (NEB-522)

**What a game found** (Holoverse, after NEB-520). A ship that flew into a planet's frame and came to rest high above
the planet's hosted ground grid, 11 km and 33 km inside the face and 210 km over the ground, had the planet's carried
box itself as its container: no hosted chunk is leased up there, so `EnterFrames` answers the frame (`?? space`). Its
record had an empty `ContainerId`, part id and `CarrierKey`, because a carried box is saved by its carrier's
persistence key and the planet is not persistent (the game spawns it on every start). After a restart nothing loaded
it (records come back by container, or with a persistent carrier) and the game had nothing to place it by.

**Not new with clusters.** Persistence is the same on main (`git diff main -- Runtime/Persistence` is empty), and so are
`EnterFrames` and the entering branch of `Resolve`. The line that decides it is `BuildRecord`'s carried branch: a
carrier with no `PersistentEntity` saves "its pose only". Scenario 93 loses the ship before the fix with the scope's
space in clusters and with one origin alike. The ship Holoverse once saw in a space chunk 2.4 km inside the face was put
there by the old drop-out placement (D33), not kept out of the frame by anything.

**D34 What rests in a carried box whose carrier is not persistent is saved with the box, under a rider key.** The key
is the box's `Container.RiderKey`, or, when it hosts a chunk grid, `"host:" + gridKey`; the record's `CarrierKey` holds
it, as it holds a persistent carrier's key. A carrier spawned with authority whose box has a rider key within
`NebulaPersistence.RiderKeyWaitSeconds` (30 s) of its spawn has what rests in it read back with the carriers due
(`LoadCarried`) and restored into the box. A carrier handed to another worker brings its riders alive, and the new owner
saves them under the same key. An entity resting directly in a carried frame also saves its frame-local pose in double,
in the state blob's `nebula#frame-pose` entry (`PersistentStateCodec.FramePoseEntry`), and the restore writes it
(`SetFramePose`). The record's float `LocalPosition` alone is a centimetre's grain 234 km from a planet's centre (up to
7.8 mm off).

- *Why with the carrier:* it is right for anything adrift in any carrier's frame (a station's), it needs no ground
  chunk under a high ship (a game's sky tier leases none), and it does not change where entering a frame happens. The
  other two ways, leasing a hosted chunk wherever an entity stands in a frame or leaving it in the space chunk until it
  is low enough, change what is leased or where a frame begins for every game.
- *Saves:* additive only. Nothing in the record's fields, the store's columns or the wire changed: a new value in
  `CarrierKey` and a named entry in the blob. A save written before the fix loads as before (such a record has nothing
  to load it by, as it never had). An older build skips the blob entry by name, and files a record with a `host:` key
  as carried (`RestorePlan.SkipCarried`) and waits for a carrier of that key, which never comes, so it does not load
  that entity (as before) and everything else loads unchanged.

**What a game must do.** Nothing, when the box hosts a chunk grid (a planet's ground). A carrier that hosts none and is
not persistent sets `RiderKey` to the same value on every start, before anything in its box is saved. To find such an
entity in a record it loaded (a ship locator), read `CarrierKey` (`NebulaPersistence.HostedRiderKeyPrefix` and the grid
key for a hosted grid's box) and `PersistentStateCodec.TryReadFramePose(record.State, ...)` for its frame-local pose.

**Measured (scenario 93, `ConformanceParkedInFrameTests`).** A persistent ship parked 234 km from a 490 km planet's
centre, 11 km inside its face, in the planet's own box: before, saved with no container and no carrier key, and lost
after a restart, with clusters and with one origin, on one worker and after the planet was handed to a second; after,
saved under `host:` and the grid's key with its frame-local pose, and back after the restart in the planet's box (under
its new container id) 0.0000 mm from its frame-local position and turned 0.0000 degrees, in all four cases.

## 8n. A drop-out's landing chunk, and where a game moves its origin (NEB-524)

**What a game found** (Holoverse, M6 traces `fixb_dropc_1` and `fixa_dropc_1`). A ship dropping out of a warp 51,000 km
away was drawn 216 km off for one frame: the landing chunk stood (3, 29, 44) × 4,096 m from where it is, whole
multiples of the scope's reach, and the camera jumped 216,144 m. Two faults met there.

**D35 A root grid's chunk row carries the chunk's true absolute centre.** The allocator built a root chunk's row from
the chunk's box in simulation space (`grid.BoundsOf`) taken back to absolute by position (`RootPlacement`,
`ToAbsolutePrecise`). In a scope a worker simulates in clusters, that box stands about its own cluster's origin, and
the conversion back picks the cluster whose claim lies nearest the point in simulation space, which can be another
cluster: the row's centre came out whole cluster offsets off (cluster origins are whole cells of the reach apart). Every
process that registers the chunk from its row (a client, the first frame it draws it) put it there. The row is now
`RuntimeGrid.PlacementOf(coord)`, the centre in double from the coordinate (`RuntimeGridAllocator.RowPlacement`), the
same placement a hosted grid's rows already used. Nothing on the wire or in a save changed; a row written before the
fix keeps its centre until the chunk is retired.

**D36 `NebulaClient.StateApplied`: the point where a game that owns a scope's origin moves it.** The client raises it
once a frame after the frame's state is applied (poll, correction replay, remote interpolation, the local scope
followed) and before anything is posed for drawing (`PhysicsFrames.PoseForRender`, `ClientScene`, the scope-anchored
roots). A game's origin rule run from its own `Update` ordered before the client's (Holoverse's `SpaceOrigin` at -900)
reads the positions the last frame left, so on the frame a far placement arrives it has not moved yet and the frame is
drawn about the old origin. In the handler a game may read state and shift origins (`RuntimeGrid.ShiftOrigin`,
`KeepOriginNear`); it must not spawn, despawn, send or change ownership. A handler that throws is logged and the frame
goes on.

- *Why a hook and not Nebula's own rule:* `RuntimeGrid.KeepOriginNear` is Nebula's policy and could run here by itself,
  but a large-world game's rule is its own (Holoverse keeps the origin by the ship's absolute position in double, with
  its own hysteresis), so the game keeps the rule and Nebula gives it the moment. Moving the game's existing call into
  the handler is the whole migration.

**Measured.** Scenario 94 (a), `ConformanceScopeClusterTests.AChunkRowBesideAFarClusterCarriesItsTrueAbsoluteCentre`:
the rows of 4,394 chunks within six cells of two clusters 11,000 km apart, and of a place only reserved (as a
drop-out's), against their true centres: before, 1,404 and 1,709 rows off, by up to 11,421,860 m and 1,003,725,902 m;
after, 0 off. Scenario 94 (b), `ConformanceClientStateAppliedTests`, a real client frame loop: a ship arriving
51,000 km out with the game's rule in `StateApplied` is drawn 0.015 mm from truth and 1.3 km from the scene's origin
from its first frame, one shift; with the rule in an `Update` before the client's, the first frame is drawn
52,387,656 m out and 1,686 mm off, the next 0.015 mm.

## 8o. Nothing simulates far from its cluster's origin (NEB-525)

**What a game found** (Holoverse, M6 recordings `k1d`, `k2f`, `k3`; reach 3,072 m). A ship that dropped out 50 km
above a town and flew down to it, leasing ground chunks on the way, ended up simulated about 49 km from Unity's origin
in its cluster: with several clusters an origin did not follow its members (D12), and each claim refit took the box
where the members were as long as it was "no more than one claim unit further from Unity's origin than the claim it
had" (NEB-515), a bound that ratchets one unit a refit. At the merge the ship's cluster had more colliders (its chunks),
so it kept the group (D11) and the town's players, buggies and crates were placed again 49.3 km out (12.6 km in
another run), stepping 1 to 2.7 mm. When the ship left, the town kept that origin for as long as the frame had several
clusters.

**D37 The invariant, and what is held.** On a worker, a body this worker simulates in a clustered frame stands in its
cluster's simulation space no farther from Unity's origin than:

- with one cluster: `OriginShiftThreshold` plus half the extent of what the cluster simulates (D19: the origin follows
  the centre of the box around it; D5: a cluster is never cut, so a chain's ends are that far out);
- with several, for the cluster that simulates the most (the anchor, D42): the same, always, plus what its bodies
  moved since the last cluster pass (its origin follows at each pass, every `ClusterPassTicks`);
- with several, for any other: the same, plus the distance of its cluster's place in the layout: at most `ClaimSlack`
  (`OriginShiftThreshold` in lattice cells, at least one) beyond the free place nearest Unity's origin that would hold
  its claim, two lattice cells out in a frame of two, a few cells out in a frame of many (the table under D42).

That is what scenario 95 asserts for every body every tick. The bound is not a flat 2,048 m, for two reasons, and both
are design: a frame of several clusters lays them side by side in simulation space so a distance test across clusters
reads far (D12), so every cluster but one sits a few cells out (0.5 mm of float spacing to 8 km, 1 mm to 16 km); and a
cluster is as long as its chain (D5), with its ends half that length out. A cluster is placed again, an origin shift
of every member, when its claim is more than the slack beyond that nearest free place (`Drifted`): a refit no longer
takes "where the members are" past it, a claim no longer shrinks in place past it, and growing in place stops there.
A town nobody moved still keeps its origin through a refit (scenario 89).

`PhysicsFrame.FarthestSimulated` (and `PhysicsFrames.FarthestSimulated`, the largest over the worker's frames) is the
counter: at each cluster pass, how far from Unity's origin the farthest body this worker simulates in the frame stands
in its cluster's simulation space, the number a body's precision follows. A game can show it in a dev command.

**D38 A merge is kept by the cluster that brings the most simulated entities.** Then, on a tie, the one with the most
collider GameObjects (D11, which decided alone before). So a ship that comes to a town joins the town's cluster, and
the town's bodies are not placed again at all: no step, no wake. What moves is the ship and its chunks, placed again
from their exact frame-local points (composed in double, §3) about an origin near Unity's.

- *Cost, and why it is acceptable:* with a scene per cluster (`Separate`) the colliders that move are now the lighter
  side's in simulated entities, not in colliders, so a ship with many chunks moves more colliders into the town's
  scene than the town would have moved into its. A move is a re-parent and a pose (§3); measured in scenario 95's
  cost case, a tick with a move took 0.3 to 0.5 ms against 0.1 to 0.2 ms without.

**D39 A split keeps the part with the most simulated entities, and the cluster re-centres on it.** Then, on a tie,
the largest by colliders (D11). Before its claim is laid out, the splitting cluster's origin moves to the centre of
what the part it keeps simulates (D19's rule, by `OriginShiftThreshold`): with one cluster its origin followed the
whole, half-way to the part that is leaving. The part that leaves gets a new cluster, placed as any new one.

**D40 A claimed cluster's origin follows what it simulates when there is room.** At each pass, when the centre of
what a cluster simulates is more than `OriginShiftThreshold` from its origin (D19's rule) and the claim its cells need
about the new origin is free and no farther out, the origin moves and the claim with it (`FollowInClaims`). With no
room it stays where the layout put it (D37's bound).

**D41 The cluster that simulates the most is laid out first.** `FitClaims` lays clusters out by simulated entities,
then collider GameObjects (D11): a town takes the middle before a ship with a trail of chunks. D42 makes that hold
after the first layout too.

**Travelling clusters.** A lone entity takes its cluster with it (D15, unchanged). A cluster that travels with other
members (a ship and the chunks leased under it) refits as its cells change; the first refit that would put its claim
past the slack places it again at the nearest free place, one origin shift (sleepers stay asleep, velocities are kept,
`OnOriginShifted` is heard, §3). Contacts across a shift are kept: every member moves by the same delta in one
`SyncTransforms`.

**Chains (NEB-517).** Not cut (D5 stands). D38 to D41 remove the far origin a merge or a split could leave a town on,
which is half of what NEB-517 saw; what remains is D5's: in a chain of groups closer than the reach to each other, the
ends are half the chain's length from its origin. The worst case is half the chain's extent plus `OriginShiftThreshold`,
warned past `ClusterExtentWarning` (16 km). Closing it needs either cutting chains (a seam where two members can touch)
or an origin that weighs where most bodies are rather than the box's centre; neither is done here.

**Clients and scope clusters.** Nothing a client is told changes: a client keeps one cluster and no claims (§8b), and
cluster origins are a worker's simulation space, which never goes on the wire (D24). Scenarios 91 and 94 pass
unchanged. A scope's clusters (D21 to D27) keep their own rule, D23's `RecentreDistance` (8,192 m), unchanged here.

**What a game found next** (Holoverse, M6 recordings `e8`, after D37 to D41). The merge and the split behaved, but on
a ship's second approach the town's cluster origin walked away from the town, twice, by whole lattice cells (3,072 m
and then 6,144 m), while the cluster held only the resting town, and stayed there: the town was simulated 10.7 km from
Unity's origin through the next merge and split and at rest afterwards. The cause was the layout, not the bounds:
`Bounds` reads member-container entities at `transform.position`, which is right, as a worker's cluster root is at the
identity in every scene mode and a claim's place is carried by `MemberOrigin`, not by the root. What moved the town
was its claim: when the approaching ship's cluster grew into the town's claim, `Evict` let the side with more collider
GameObjects (the ship and its chunks) take the room, and the town, with no claim, was placed again at the nearest free
place, a cell or two out, an origin shift by whole cells. D40 could not bring it back while the middle was held, and
D37's slack let it stay. Scenario 95 had one pass in a frame of two clusters, where the ship's claim never grew into
the town's, and no check that an origin stays put while nothing in its cluster moves.

**D42 The cluster that simulates the most holds the middle (the anchor).** On a worker, in a frame with claims, the
cluster that simulates the most entities (`SimulatedOf`: its authoritative member entities and the authoritative
entities standing in its member containers) is the frame's anchor (`PhysicsFrame.Anchor`). It keeps the role until
another cluster simulates strictly more; with none, the first such cluster in the frame's order.

- Its claim is always the box its cells need where its members are (`FitClaim`), about an origin that follows what it
  simulates by D19's rule at each pass (`FollowAnchor`), as one cluster's does. The layout never places it (no
  `Place`, no `Drifted`, no first-claim search), and nothing evicts it.
- Whoever stands in its way loses its claim and is laid out again at the nearest free place (`TakeClaim`), one origin
  shift of its members.
- Any other eviction goes by simulated entities, then collider GameObjects (D41, D11), as merges and splits do (D38,
  D39); it went by colliders alone.
- *When the anchor changes* (another cluster comes to simulate strictly more, say a ship with ten players beside a
  town of three crates): the new anchor's origin follows its bodies to the middle at the next pass, and the old one,
  in its way, is placed at the nearest free place. Two origin shifts, once; ties never switch it.
- *Cost:* counting each cluster's simulated entities at each pass (a walk over its members, as `CountAuthoritative`
  already does); an eviction or an anchor change is one origin shift of the cluster that moves.

So the promise is plain: **the cluster that simulates the most stays within `OriginShiftThreshold` plus half the extent
of what it simulates of Unity's origin, always** (plus what its bodies moved since the last pass, a few hundred metres
for a ship at 1,000 m/s); the others sit at their places in the layout. `PhysicsFrame.FarthestInAnchor` reads the
anchor's farthest body, the number to check against that promise; `FarthestSimulated` reads every cluster's.

**What the layout gives the other clusters** (explicit measure in `ConformanceClusterOriginTests`, reach 3,072 m, both
scene modes alike): a town of three crates (the anchor) and one-crate yards 12 km apart in the frame, at rest.

| Clusters in the frame | Town (anchor) from Unity's origin | Yards: nearest / median / farthest |
|---|---|---|
| 4 | 3 m | 6,700 / 9,343 / 9,669 m |
| 20 | 3 m | 6,700 / 10,142 / 12,467 m |
| 200 | 3 m | 6,700 / 19,554 / 24,679 m |

A one-cell cluster's claim is two lattice cells a side, and places fill outward by distance, so the nearest a small
cluster's box centre can be beside the anchor's box is two cells (6,144 m), and its members stand anywhere in their
cell, up to 2,660 m (half a cell's diagonal) from that centre: a far one-cell cluster in a frame of four is 6.1 to
about 11 km out by construction, so a game's 9,921 m is expected. Nearer needs claims padded about the members'
positions rather than their frame cells (D12's lattice), which this change does not do.

**Measured** (scenario 96, `ConformanceClusterOriginTests.ATownKeepsTheMiddleThroughThreePassesInAFrameOfFourClusters`,
both scene modes):

| | Before | After |
|---|---|---|
| Town from Unity's origin at the drop-out (four clusters and the ship) | 2,234 m | 3 m |
| Town, worst against D42's bound, any tick it simulates the most | +7,598 m (9,649 m out) | under it by 119 m or more |
| Town's origin moves while nothing in its cluster moved | 6 | 0 |
| Town after each split, at rest | 7,849 / 9,647 / 3 m | 3 / 3 / 3 m |
| Resting crates woken | 0 | 0 |

While the ship is in the town's cluster, the cluster's origin follows the box around both (D19, D5), so the town sits
up to half that box out and a resting crate's float pose rounds by up to 0.24 mm as the origin moves out with a
leaving ship; at the split the town's cluster re-centres on it (D39). A ship's farthest from Unity's origin on the tick
before it splits away is `OriginShiftThreshold` plus half its cluster's length: 7.2 to 8.5 km measured here (the
cluster 9.2 to 10.2 km long at a split at two empty cells), more along a chain of leased chunks (D5). Clients are
unchanged; scenario 91's second-camera check now scales its float bound by the mast's distance in the frame from the
lead camera as well as in the scene, since D42 put the mast's cluster nearer the scene's origin (932 m, was 3,893 m)
with the same 1.118 mm of rounding.

**What a game found third** (Holoverse, M6 recordings `p1` to `p3`, after D42). The anchor held: its origin moved only
while a ship was a member of its cluster. But a ship that leaves a town is a member of the town's cluster for a while:
the chunks leased under it touch, and a cluster is never cut (D5). Meanwhile the anchor's origin followed the centre of
the box around everything it simulated (D19), so the town's 68 bodies were moved, in several origin shifts, up to
7.7 km out as the ship flew off, and back at the split. Every arrival and departure disturbed every body in the town.

**D43 A cluster's origin follows the bulk of what it simulates.** The point the origin centres on (`Bounds`, then D19's
rule with `OriginShiftThreshold` and its 1,024 m step) is the median, on each axis, of the positions of what the cluster
simulates, not the centre of the box around them. For one or two positions, and for a cluster that simulates nothing
(centred on its other entities), it is still the box's centre. One member leaving a crowd does not move the median, so:

- the bulk (any half or more of what a cluster simulates, gathered within its own extent) stays within
  `OriginShiftThreshold` plus half its own extent of Unity's origin;
- a straggler (the leaving ship) stands at `OriginShiftThreshold` plus its distance from the bulk, until the chain lets
  it go: the cost moves from the town's many bodies to the one that is leaving;
- a merged ship that rests beside a town costs the town nothing, and the town's bodies receive no origin shift across a
  whole arrival and departure (scenario 97);
- for every cluster, with or without claims. `PhysicsFrames.FollowBulk` (internal) switches it off for tests.

So D37's and D42's "half the extent of what it simulates" now reads: half the bulk's extent for the bulk, and its
distance from the bulk for a straggler (at most the cluster's extent).

**D44 What a lone ship's cluster does (no change).** A ship alone in its cluster with leased chunks under it is not alone
among the cluster's members (the chunks are members), so D15 does not apply, and with an anchor in the middle D40 never
finds the middle free. Its claim still follows its members wherever the room is free and not past the slack (D37), so
the ship stays near its claim's centre: in scenario 97 at most 3.2 km from it, before and after this change. Holoverse's
reading fits: the ship stood about 2.6 km from its claim's centre, and the claim, 3 by 3 by 4 cells because of the chunks
under and around the ship, sat 4.5 cells (13.8 km) out, the nearest such a box fits beside the anchor and the other
clusters. The claim cannot be smaller than its chunks: every member's cells are in its cluster's claim, so no other
cluster's bodies are laid out over that ground (D12; in a shared scene they would collide with it). What makes it
smaller is fewer chunks in the ship's cluster, which is D45.

**D45 Bare ground does not chain.** When a pass groups cells (§3), a cell that holds only bare containers (no entity in
or among them, and nothing else) joins:

- every group with something in a cell it touches (anything there may reach it before the next pass, a pass moving
  nothing far);
- otherwise, the bare cells it is joined to by the usual rules; and each such run of bare ground joins one group it
  reaches, the one whose cluster already holds it when there is one. Two bare cells that each touch a different group
  are not joined: nothing in either group stands within a cell of the other's ground.

So a trail of leased ground between a town and a leaving ship no longer keeps them one cluster; a split comes when no
cell is shared between the ground near the town and the ground near the ship (a chunk that straddles two cells shares
one with its neighbour). A member's own cells always stay together. `PhysicsFrames.CutBridges` (internal) switches it
off; `BridgesCut` counts the cuts.

- *Safety:* the cut never separates two things that could touch before the next pass: a body's cell and every cell
  touching it stay in one group, as D4 always kept them; only ground that nothing stands within a cell of is cut.
- *NEB-517:* this is the part of the chain question that was about bare ground. A chain of occupied cells (a convoy, a
  line of buildings) is still never cut (D5): its ends are still half its length from the bulk. Not closed.

**What a ship's distance before it splits away is.** `OriginShiftThreshold` plus its distance from the bulk when the last
shared cell lets go. With D5 alone that was the whole chain of leased ground; Holoverse's 10.8 and 11.6 km were that,
with the box centre between ship and town. With D43 the ship carries all of it, so D45 is needed with it.

**Measured** (scenario 97, `ConformanceClusterOriginTests.ATownIsNotMovedByAShipThatComesAndGoesAndALoneShipStaysNearItsClaim`,
both scene modes alike: a town of twenty resting crates, three far yards, one ship that comes from 18 km with chunks
leased under it, rests, leaves 18 km, comes back at 250 m/s and leaves again):

| | Before (4d9e8510) | D43 only | D43 and D45 |
|---|---|---|---|
| Town's farthest from Unity's origin | 5,126 m | 8 m | 8 m |
| Town against its own bound (threshold plus half its extent) | +3,071 m | under | under |
| Origin shifts the town's bodies received, whole run | 10 (2 an arrival, 3 a departure) | 0 | 0 |
| Ship on the last tick in the town's cluster | 5.3 km | 15.4 km | 12.35 km |
| Lone ship from its claim's centre, at most | 3.2 km | 3.2 km | 3.2 km |
| Lone ship from Unity's origin, at most | 11.6 km | 11.6 km | 11.6 km |
| Resting crates woken, stepped | 0, 0 mm | 0, 0 mm | 0, 0 mm |

Small clusters in frames of 4, 20 and 200 sit where D42's table says (measured again: the same to the metre).

**Measured** (scenario 95, `ConformanceClusterOriginTests`, both scene modes; a planet frame, reach 3,072 m; a town
of three resting crates; a ship dropping in 50 km away at 1,000 m/s, leasing a chunk with six colliders under it every
reach, resting beside the town, then leaving 25 km):

| | Before | After |
|---|---|---|
| Ship during the 50 km travel, from Unity's origin | 37,602 m | 10,415 m |
| Town bodies after the merge (at most, during travel) | 48,107 m | 5,123 m (one cluster 6 km long, D37's bound 5,125 m) |
| Town bodies after the split | 6,037 m | 3 m |
| Resting crates' worst step, any phase | 0.049 mm | 0.000 mm |
| Resting crates woken | 0 | 0 |

Cost (explicit case, `Separate` and `Shared`): a ship with its trail flying 20 km had 5 ticks with an origin shift or a
member move at 300 m/s (of 4,000, 0.13 %) and 5 at 600 m/s (of 2,000, 0.25 %); those ticks took 0.28 to 0.50 ms
against 0.12 to 0.20 ms. One origin shift of a cluster holding 200 resting bodies took 0.25 to 0.29 ms, all 200 still
asleep, against M2's planet tick with 200 scattered bodies of 8.4 ms.

## 9. Unity facts (from the spike)

Unity 6000.6.0f1, PlayMode, batch mode, `Physics.simulationMode = Script`, dt 1/30 s, three runs within 5% of each
other on a machine with other Editors open (treat absolute times as ±10%). NEB-503.

**Stepping many scenes.** Each scene: a 65 x 65 non-convex mesh ground, five sleeping boxes, one awake.

| Scenes | `Simulate` over all, median / p95 | Per scene |
|---|---|---|
| 1 | 0.05 / 0.13 ms | 47 µs |
| 25 | 1.2 / 1.8 ms | 49 µs |
| 100 | 6.3 / 7.7 ms | 63 µs |
| 200 | 13.0 / 14.6 ms | 65 µs |
| 1 scene holding 100 times that content | 0.15 / 0.34 ms | |

- The cost is per scene, not per body: about 30 µs for any scene with one rigidbody in it, asleep or awake; 0.3 µs
  for a scene that is empty or holds only static colliders.
- `Physics.SyncTransforms` after the loop: under 1 µs at every count.
- `CreateScene`: 0.1 ms. Unload: under 0.1 ms each in a batch, over one to three frames. 1,000 empty scenes: created
  in 97 ms, about 36 KB each, no warning, stepped in 0.5 ms a tick, unloaded in 8 ms.

**Moving a body to another physics scene** (`MoveGameObjectToScene` on its root, the root's position changed in the
same step, then `SyncTransforms`):

| Case | Result |
|---|---|
| A body in free fall, velocity (3, 0, 4), spin (0, 2, 0) | Both velocities are exactly what they were, and stay equal to an unmoved control's for 20 ticks. Moved by 0 m it follows the control to 0.0000 mm; moved by 3,000 m it is 2 mm off after 20 ticks, which is the float spacing 3 km out. |
| A sleeping box | Awake after the move. Asleep again within 60 ticks, 0.11 mm from where it was. |
| A sleeping box, `Sleep()` called after the move | Stays asleep. 0.0000 mm. |
| A sleeping stack of three | All awake; the stack moves 8.7 mm and turns 0.26 degrees before it sleeps again. |
| A sleeping stack of three, `Sleep()` after the move | Stays asleep. 0.0000 mm. |
| A kinematic body with a `MovePosition` queued before the move | The queued move is dropped. |
| A body resting on the ground | Has its contacts on the first step in the new scene: it does not sink or bounce (0.005 mm). |
| `OnCollisionExit`, `OnTriggerExit` | Not raised by the move. |
| `OnCollisionEnter`, `OnTriggerEnter` | Raised again on the first step after the move, for everything the body already touched. |

**Cost of moving content.** 50 chunks moved in one batch with one `SyncTransforms` at the end:

| Chunk | To build | To move |
|---|---|---|
| Mesh ground, 100 box colliders on child objects, 10 sleeping bodies | 3.1 ms | 0.44 ms |
| Mesh ground only | 1.8 ms | 0.013 ms |
| 100 box colliders only | 0.9 ms | 0.39 ms |

The mesh is not cooked again. The cost is about 3 µs for each GameObject that carries a collider. The first step
in the destination scene after 50 full chunks arrive costs 2.4 ms.

**The transform floor.** A leaf under a parent whose `localPosition` is about 200 km reads back in steps of
15.6 mm, in `position` and in `localPosition`, even when its world position is 500 m from Unity's origin and
whether the 200 km is cancelled by a root at -200 km or not. With the parent's `localPosition` at a few hundred
metres the leaf steps by 0.03 mm. This is D1's reason.
