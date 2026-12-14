# Per-scope origin frames — design

Status: design of record for **NEB-241**, protocol **v18**, and **NEB-426** (instance frames, D11, no protocol change) (no message, field or version changed; see §6). Decisions
made without asking are marked **D#**. Builds directly on `docs/scoped-chunk-grids.md` (NEB-239) and closes its D12.
User-facing pages: `website/content/docs/guides/infinite-runtime-world.mdx` (§"Two worlds on one worker") and
`website/content/docs/guides/scopes.mdx`. Conformance: scenario 14 of `docs/conformance-suite.md`
(`Tests/EditMode/ConformanceScopeFrameTests.cs`, tier A, also compiled into the service tests; and
`Tests/EditMode/ConformanceScopeFrameWorkerTests.cs`, tier B). §7's travel non-goal and D12's client drawing are
superseded in part by `docs/portals.md` (NEB-427).

## 0. Problem

A floating origin is not optional at planet scale, and it is Nebula's to provide: a game cannot bolt one on from
outside, because Nebula owns the container transforms, the entity poses, the state history and the interpolation
buffers that all have to move together.

Until this item a process had exactly **one** origin. `WorldOrigin.Cell` was a static, `NebulaChunkedWorld`
computed one centroid over every cell the worker leased, and `ContainerRegistry.ShiftRuntime` translated every
runtime container by that one delta. That is right for one world. It is wrong the moment one worker holds
containers of two scopes, because two scopes' coordinates have nothing to do with each other: an arena at
(0, 0, 0) and a continent at (100000, 0, 100000) cannot both be near Unity's origin, so one of them is simulated
at 6.4 million metres, where a 32-bit float has about half a metre of resolution.

The alternative — put every scope on its own worker — is the one thing the cost model cannot afford. A dozen
sparsely populated scopes would cost a dozen machines, and worker count would follow the *number of worlds*
instead of the *amount of play*. Scope count must never force worker count; that is a **non-goal stated in the
issue and enforced by a test** (§5).

## 1. What a scope frame is

```csharp
var frame = NebulaChunks.GridFor("world/arena#run-4812").Frame;   // a ScopeFrame
frame.Cell;          // which cell of THAT scope's grid sits at Unity's (0,0,0)
frame.CellSize;      // that grid's cell size
frame.ShiftCount;    // how often this scope's origin has moved
frame.Shifted += delta => { /* move anything of this scope Nebula does not know about */ };
```

**D1 `WorldOrigin` stays exactly what it was, and *is* the public world's frame.** `ScopeFrames.Public` is a
`ScopeFrame` whose `Cell`, `CellSize`, `ShiftCount` and `Shifted` are `WorldOrigin`'s, so every existing call,
every existing test and every game that never activates a scope sees no change at all — not one line of behaviour,
not one byte on the wire. The new surface (`ScopeFrame`, `ScopeFrames`, `RuntimeGrid.Frame`,
`RuntimeGrid.ShiftOrigin`) sits beside it.

**D2 A scoped chunk grid gets a frame of its own when it has a grid in this process; an instance scope gets a pinned
one (D11); nothing else leaves the public frame.** `ScopeFrames.FrameIdOf(instanceId)` answers "which frame do this
scope's containers move with" and returns 0, the public frame, for a scope that has neither. A **scoped chunk grid** (a
whole world, which can be millions of metres from the public world) takes a frame that follows its players. Until
NEB-426, NEB-233's *instance* scopes (a room, a dungeon, an interior) had none: they were placed relative to the public
origin and moved with it, so an instance prepared 10^8 m from that origin was simulated 10^8 m from Unity's origin, where
a float is 8 m apart, and its player, colliders and physics snapped. D11 replaces that rule.

The frame is registered by `NebulaChunks.Activate`, which is already the one place a grid comes into being in a
process, on the rule NEB-239 D7 set: the first time one of the scope's containers turns up here.

## 2. Shifting one scope

**D3 `RuntimeGrid.ShiftOrigin(coord)` moves one frame and nothing else.** The public grid's case is the old
`ShiftOriginTo`, unchanged, because the public frame also owns the authored cell scenes and the streamer has to
move those. A scoped grid has no authored scenes, so its shift is the five steps that matter, in this order:

1. suspend the enabled `CharacterController`s of **this frame's** entities (PhysX must reinsert a controller at
   the new pose, not sweep it over the shift);
2. `frame.Apply(target, delta)` — the frame moves *first*, so that
3. `ContainerRegistry.ShiftRuntime(instanceId, delta)` can ask the bounds hook
   (`NebulaChunks.BoundsOfId`, NEB-239 D14) to recompute every chunk of this grid **from its coordinate in the new
   frame** rather than translating a box and letting it drift; containers of other scopes are skipped outright;
4. `NetworkIdentity.ShiftFrameAll(instanceId, delta)` — the entities of this frame only: their transforms (for an
   entity outside every container), their `StateHistory` (§4), their `RemoteInterpolator` buffers and their
   behaviours' `OnOriginShifted`;
5. resume the controllers and `Physics.SyncTransforms()`.

Content the game parented under `ChunkContext.Root` is a child of the container and moves with it, so a game that
follows the documented pattern needs no origin-shift code of its own in a scoped world either.

**D4 Every absolute↔frame conversion takes the scope.** `ContainerRegistry.ToFrame(box, instanceId)` /
`ToAbsolute(box, instanceId)`, `NebulaWorker.Request` (the box written on the lease row),
`NebulaClient`'s container rows and the worker's `ToAbsolute(entity, …)` all convert through the entity's or
container's own frame. The no-argument overloads remain and mean the public frame, which is what every existing
caller wanted. Lease rows, telemetry and persistence therefore keep carrying **absolute** boxes, unchanged, and
two processes with different per-scope origins still agree on every one of them.

**D4a A gateway converts too, because it may share a worker's frames.** A gateway shifts no origin of its own,
so on a gateway process a container's world position *is* its absolute position. In the Editor's Multiplayer Play
Mode loop, and in any other in-process host, the gateway shares `ContainerRegistry` and `ScopeFrames` with a
worker that moves each scope's origin toward the chunks it leases, so the shared chunk transforms are in the
shifted frame. `NebulaGateway` therefore reads a container-local position through `AbsoluteOf` (the frame's origin
added back, as the worker's `ToAbsolute` does) and asks the registry in its frame (`InRegistryFrame`) before
`Overlapping` or `Find`. On a gateway of its own both are the identity. Before NEB-337 a client that joined far
from the origin was subscribed to regions near (0, 0) while the worker kept the entities around it under their
absolute keys, and received no new spawn or variable change.

**D4b A client's focus hint converts through its pawn's scope.** `NebulaClient.AbsoluteFocusHint` adds back the
origin of the scope the local pawn is in (`ContainerRegistry.ToAbsolutePrecise(point, scope)`), not the public
floating origin, so the hint reaches the gateway in the same absolute coordinates its region keys use. Without a
pawn, or in the public world, that is the public origin as before. Before NEB-338 a client in a scoped chunk grid
whose origin had moved sent its hint in the shifted frame's coordinates, and the gateway looked somewhere else.

**D5 A container that arrived before its grid did is re-placed, not left behind.** A lease row can reach a
process before that scope's grid is activated here (the grid is activated *because* of it). Such a container is
registered in the public frame, because nothing here could say otherwise yet. `NebulaChunks.Activate` therefore
ends a scoped activation with `ContainerRegistry.ShiftRuntime(instanceId, Vector3.zero)`: a zero-delta shift
re-asks the bounds hook for every container of that scope, so each one is recomputed from its coordinate in its
own new frame. One pass, no special case anywhere else.

**D6 A worker follows a centroid per scope; a client keeps exactly one frame, and it is its own scope's.**
`NebulaChunkedWorld.FollowOwnedCells` now buckets the cells this worker leases by grid and calls
`KeepOriginNear` once per grid, so a worker holding two scopes keeps both precision-safe at once. A client is in
one scope at a time, so it picks the grid of the scope its pawn stands in and follows that one — which for an
unscoped game *is* the public grid, so the client's behaviour is unchanged, and for a client in scope B is B's
frame and only B's. The conformance test asserts exactly that.

**D11 An instance scope gets a pinned frame of its own, near its origin, in every process that registers it
(NEB-426).** When an instance scope's first root container is registered here from its placement (a lease row),
`ContainerRegistry.RegisterRuntime` calls `ScopeFrames.Pin`: a frame whose origin cell is the cell of the public
world's lattice nearest the container's absolute centre (the public definition's cell size, or
`ScopeFrames.PinnedCellSize`, 1,024 m, without one). It is chosen once and never shifts (`ScopeFrame.IsPinned`), and it
goes with the scope's last container here (`ScopeFrames.Unpin`). Every rule of D4 then applies unchanged: entering an
instance converts with `ToFrame(absolute, scope)` and leaving with `ToFrame(absolute, host)`, both in double, so a
crossing lands to the millimetre however far out the instance is. The decisions behind it:

- *Uniform, not distance-gated.* Every instance gets one, so behaviour does not depend on where an instance happens to
  be. It is harmless near the origin: snapping to the public lattice means that while this process's public origin is at
  the pinned cell, the two frames coincide exactly, so an instance next to the public world (an observed interior,
  `ObservePublic`) appears exactly where it did before.
- *Process-local, no protocol change.* Frames never reach the wire (D4): lease rows and telemetry carry absolute
  coordinates and entity poses are container-local, so a worker and a client may pin one instance differently and still
  agree on everything. A client in an instance has no grid to follow; its public origin stays where it was (D6).
- *Part centres are double end to end.* `ScopePart.Center` is a `Double3` (a `Vector3` converts implicitly),
  `PrepareInstance` composes `absoluteOrigin + part.Center` in double and the lease row stores it so; before, the
  absolute centre was narrowed to float on the way, metres off at 10^8 m. A part centre that is a float is written to a
  scope definition exactly as before, so stored definitions still compare equal.
- *A client shares the host's frame instead of pinning.* Pinning is right for simulation, but a client draws both
  sides of a door. When an instance's first container reaches a client whose pawn stands in another scope (the one it
  will enter from), `NebulaClient` calls `ScopeFrames.Share(instance, host)` before registering it: the instance lives
  in that scope's frame on that client and moves with it (`ScopeFrames.Resolve`, `IsShared`), as instances shared the
  public frame before. The interior is then drawn exactly behind the door, the crossing does not move the pawn in Unity,
  and the world outside stays where it was. Inside, the client keeps that frame's origin near its pawn
  (`NebulaChunkedWorld.OriginGridOf` follows the host's root grid), so both stay near Unity's origin. Without a pawn, or
  for the pawn's own scope, the instance is pinned. A door turned against its host is D12.
- *A grid wins.* If a scope that was pinned turns out to have a scoped grid here, `ScopeFrames.Ensure` replaces the pin
  with the grid's frame and D5's zero-delta shift re-places its containers.

Conformance: `Tests/EditMode/ConformanceFarInstanceFrameTests.cs` (an instance 5×10^7 m out: a player crosses in, is
simulated within 10 km of Unity's origin at the absolute point it walked through to the millimetre, and walks back out
as precisely).

**D12 An instance entered through a turned door is built upright in its own space and posed at the door (NEB-426,
protocol 27).** A door on a sphere stands along the local up, not the scope's: Station Nine's on Mass is turned 55°
about x and 180° about y. Its interior is authored in the door's own axes (forward is the way in, up is up), so it can
only stand behind the door if its space is turned the way the door is.

- *The pose.* `Portal.PoseRotation` (`InstanceBoundary.PoseRotation` before NEB-428) is the door's rotation in its host scope's space (`ScopeRotation`, rounded
  to 1e-6, identity within 0.01°; `TurnWithDoor = false`, `TurnWithFace = false` on a `Portal`, keeps the host's axes). `PrepareInstance(template, key, origin,
  rotation)` records it on the scope definition (`HasPose`, `PoseOrigin`, `PoseRotation`, JSON written only when set) and
  every part's lease row (`InstanceContainerInfo.HasPose`, stored after the row's flags byte). A point p of the instance's
  space is `origin + rotation × (p − origin)` in the host's. The parts' boxes stay upright about the origin, so a worker
  simulates the interior upright, with gravity down, exactly as before.
- *Every process learns it from the rows* (`InstancePoses`, filled by `ContainerRegistry.RegisterRuntime`, forgotten with
  the scope's last container). A client gets it in a trailing section of `ContainerOwnership`: protocol 27, additive,
  window 26..27.
- *Crossings turn.* The boundary compares an occupant in the host's space (`ToHost`), and commits into the instance at
  `FromHost(point)`, with its rotation and `Motion.Velocity` turned by the inverse; leaving, by the pose. The pose is
  committed in double (`TryCommitTransfer(transfer, null, Double3, rotation)`), so a host scope whose origin is far from the
  door on this worker still lands the entity to the millimetre. `InstancePoses.Turn(from, to)` is the turn a game applies
  to its own heading bookkeeping (a pawn's yaw) when its entity changes scope.
- *A client draws each side turned for the other, only while cameras draw* (`DrawnScopes`, after the scene's render
  origin is placed; a frame's members carry the client's origin and do not move for drawing, `docs/frame-clusters.md`
  D29): each drawn scope that is not the anchor (the scope whose frame the view's
  frame resolves to) has its root containers posed by its pose against the anchor, and, when the view is not the anchor,
  the cameras are posed by the view's pose; the anchor's roots are never moved. Everything is put back exactly when
  drawing ends, so simulation, prediction and every pose a game reads stay upright. *Since NEB-435 (`docs/portals.md`
  D40, D41) this replaces `InstanceViews`, which turned each turned instance about its door from outside and, from inside
  one, every other scene root back about it: from inside, the instance and the camera are turned now and the world,
  its sky and its sun are left as they are. The image is the same.*
- *Looking out needs the host's ground resident.* A door in a chunk hosted by a framed carrier (a planet) is a row fixed in
  that carrier, held on a client until the carrier is sent (`ContainerRegistry.IsHeldForCarrier`). The host view
  (`ObserveHost`) therefore also queries the frame the pawn stood in where it left the host, and keeps the carriers of
  exactly the host rows it keeps, out to the root of their chain, in the client's set (`ClientConn.HostCarriers`: always
  relevant, authorized by `CanObserve`, followed by name on their workers). Nothing those carriers hold comes with them,
  and the rest of the planet's ground stays out. No protocol change: the carrier arrives as any spawn does.
  (`InstanceObserveHostTests.AnOccupantKeepsTheCarrierOfTheHostGroundAtTheDoorAndNothingElseOfIt`.) *Since NEB-431 this is a portal's window onto the ground: `ObserveHost` and `HostCarriers` are gone, the carriers are `ClientConn.WindowCarriers` and the test is `PortalWindowFrameTests`.*

Conformance: `ConformanceFarInstanceFrameTests.ATurnedDoorTurnsItsInstanceAndCrossingsTurnWithIt` and
`ConformanceFarInstanceClientFrameTests.TheClientDrawsATurnedInstanceTurnedBehindItsDoorAndFromInsideItAndTheCameraAreTurnedNotTheWorld`.

## 3. Interest: scope-salted region ids

NEB-239 D12 left region ids scope-free and named the cost: a worker may send a gateway entities of a scope that
gateway has no client in, and the gateway drops them on the per-client instance check. Nothing leaked; the waste
was proportional to scopes that overlap in absolute coordinates. With per-scope frames two scopes overlapping in
absolute coordinates is no longer an accident — it is the normal case — so the cost is now paid every tick.

**D7 A region id is XORed with a strong mix of its scope's isolation id, and the public world's salt is zero.**
`RegionKeys.Salt(region, instanceId)` / `Unsalt(key, instanceId)`:

| Where | What is salted |
|---|---|
| `NebulaWorker.RegionOf(entity)` | with the entity's `InstanceId`: the worker's `InterestIndex` buckets per scope |
| `RegionPublisher` masks and groups | the keys it is handed, so a mask is per scope |
| `RegionPublisher.WideMask(grid, instanceId, …)` | unsalts each focus with the entity's scope before the distance test |
| `GatewayInterest.RegionOf(record)` | with the scope the record's carrier chain resolves to |
| `UpdateClientRegions`, `client.Regions`, `_regionClients`, the foci keys | with the client's scope |
| `ClientInterest.ScopeSalt` | the scan looks in the buckets of the client's own world |
| `WorkersForRegion(region, instanceId)` | unsalts to get the box, and asks `ContainerRegistry.Overlapping` in that scope |
| `InterestSubscribeMsg.Add/Remove/FociRegions` | carry the salted ids, which is the whole wire change |

Two properties make this work and are why XOR was chosen over a wider key:

- **It is invertible given the scope**, and every holder of a region id always knows its scope — a subscription, a
  focus and an entity each sit in exactly one. So `InterestGrid.BoundsOf` and `SqrDistanceToRegion` keep working on
  the plain packing, and none of the region arithmetic had to change.
- **The public world is the identity.** `SaltOf(0) == 0`, so an unscoped mesh produces byte for byte the
  subscription messages it produced yesterday, and `InterestPackingPinTests` still holds.

What it costs: two *different* scopes' regions could in principle collide on one 64-bit key. That is the same
class of risk NEB-239 D3 already accepted for container ids (`ScopeKeys.Hash`), at the same 2⁻⁶⁴ odds, and it fails
the way a container-id collision would — not by leaking across a boundary, because the gateway's per-client
instance check (`NebulaGateway.CanSee`) is still there underneath and is still the thing that decides what a
client sees.

## 4. State history across a shift

**D8 Recorded poses are shifted, not tagged — and now *every* entry is, not only the uncontained ones.**
`StateHistory` (NEB-222) records a world pose plus the container the entity was in, and `TryGetStateAt` returns the
stored pose verbatim: it never rebuilds one from its container. `StateHistory.Shift(delta)` nevertheless moved only
the entries whose `Container` was null, on the reasoning (stated in NEB-222's D4 and in the comment) that a
contained entry "is rebuilt from the container". Nothing rebuilds it, so a contained entry's pose was left in the
previous frame and `StateAt` answered with it — a bug that predates this item and is just as wrong in the public
world; the tier-B conformance test found it. `Shift` now moves every valid entry, which is simply what a frame
shift means: the whole frame translated by `delta`, so every world pose recorded in it translated too. Because
`ShiftFrameAll` is now scope-addressed, an entity only ever gets its **own** frame's delta.

The alternative (tag every entry with its frame's shift count and convert on read) was rejected: it would put a
branch and a multiply on the lag-compensation read path, which is the hot one, to save a walk over a 32-entry ring
that happens once per origin shift — an event that happens a few times a minute at most.

## 5. Physics, and the scaler

**D9 Physics isolation was already there; this item only had to stop breaking it.** `InstanceScenes.Prepare`
gives every isolation id its own `Scene` with `LocalPhysicsMode.Physics3D` in play mode, and
`InstanceScenes.Simulate` steps each of them; `InstanceScenes.PhysicsFor(instanceId)` is how a game raycasts in
the right world. Two scopes standing on the same ground are therefore two physics scenes and never collide, which
is exactly the property per-scope frames need. The registry queries that back gameplay
(`ContainerRegistry.Overlapping/Find/Along`) already took an isolation id (NEB-239), and `PhysicsIslands.SameIsland`
is container identity, so two scopes are never one island. Nothing was missing; the conformance test pins it.

**D10 The scaler was not changed, and that is the result.** Neither `AssignmentPolicy` nor `AssignmentPlanner` nor
`WorkerScaler` mentions a scope, an instance id or a scope key anywhere — containers are containers, and the only
thing they are weighed by is measured utilization. The dry run therefore deals two low-load scopes onto one
synthetic worker and the scaler shrinks a two-worker mesh to one, which the tier-A conformance test asserts both
ways: twelve worlds of one chunk plan exactly like one world of twelve chunks.

## 6. What did not change

- **No wire message, field or protocol version.** Protocol stays 18. `InterestSubscribeMsg` carries the same
  fields with the same encoding; a scoped mesh simply puts different 64-bit values in them, and an unscoped one
  puts the same ones it always did.
- **No persistence format.** Boxes on lease rows are absolute and stay absolute (D4).
- **No client API.** A client still has one origin and one frame (D6).
- `RuntimeGrid.PackId`, `InterestGrid.PackRegion` and their inverses are untouched and still pinned.

## 7. Not in scope

From the issue, unchanged: continuous coordinates across scopes, seamless scope-to-scope travel, and curved or
spherical coordinate systems. Within-scope precision is below.

**Superseded in part by `docs/portals.md` (NEB-427).** Seamless travel, sight, physics and queries between two scopes
are now in scope, at a portal: a link between a face in each scope whose link pose, a `Double3` and a rotation
applied about the faces (portals D4, D37), maps one scope's coordinates onto the other's. Coordinates are still
continuous only across a portal's link, never between scopes in general, and curved coordinate systems are still not
in scope. The client's drawing of turned instances (D12, "A client draws each side turned") is replaced by a pose per
drawn scope (portals D40, D41), and `HostCarriers` by the carriers of a window's rows (portals D20).

### Within-scope precision (NEB-387)

Decision: no wire-format change. A position on the wire is container-local float32, and that is enough for a framed
container with large local coordinates (a planet 500 km across), wherever its scope sits.

- Entities standing on a planet are in its hosted chunk containers (container-tree D22), so their wire coordinates are
  small regardless of the planet's radius.
- An entity directly in a framed carrier (a ship above the chunks, inside the planet's box) carries a frame-local float up to about the box's
  half-extent, 250 km for a 205 km radius with headroom. The float spacing there is 1.6 cm (2^-6 m between 131 km and
  262 km), so a position is rounded by at most 0.8 cm (half that between 65 km and 131 km). Acceptable for hulls and loose bodies.
- The far tier (interest-management section 16) sends absolute `Double3` positions, so seeing something at long range
  does not depend on float precision.
- Each framed carrier is a local physics scene with its own floating origin (container-tree D19), and a scope has its own,
  so simulation precision does not depend on where a planet sits in its system, which may be thousands of kilometres from the origin.
- The gateway's absolute records (`EntityRecord.AbsX/AbsY/AbsZ` with `FrameKey`) are `double`. An entity in a frame
  with regions of its own is filed in the frame's space (its frame-local numbers); one standing in the scope itself is
  filed from a position composed in double (NEB-431: a portal's window decides on it, and a float is 8 m apart 10^8 m out).

Scenario 45 (`ConformanceFramePrecisionTests`) pins these numbers. A scope held by one worker where players are far
apart on one very large planet no longer costs precision: the worker simulates each group of things near each other in
a cluster of its own, with its own physics scene and floating origin (`docs/frame-clusters.md`, M2, NEB-505), so how
far apart one worker's players are never forces worker count.

The contract for game code inside such a frame (container-tree D11, `docs/frame-clusters.md` §4 and 8d): **`NetworkTick`
runs in the simulation space of the entity's cluster.** A simulation-space position is a float in one cluster's space;
each cluster takes its own region of that space (D12), so members of different clusters are at least the cluster reach
apart and a position names the cluster it is in. Inside an entity's callbacks everything converts through its cluster;
outside them, through the cluster a position names, or the one `PhysicsFrames.Near` makes current. A distance or
direction between two things that may be in different clusters is `PhysicsFrames.Offset` or `Distance`, taken in double
from frame positions. Nothing on the wire, in persistence or in the gateway's records changed: those are container-local
or absolute, never simulation space.

### A scope's space in clusters (NEB-508)

The same precision for a scope's open space, between its chunks: on a worker, a scope's root containers (its grid's
chunks, an instance's parts) are grouped at the scope's reach, `ScopeClusters.SetReach` (4,096 m by default), and each
group is simulated about an origin of its own in the scope's one scene (`docs/frame-clusters.md` §8g, D21 to D28). Two
ships 10^9 m apart in one scope each step to the millimetre. A scope whose roots are all near each other has one group
and is exactly as before. What changes for code that reads this scope's frame on such a worker:

- **`ScopeFrame.Cell`, `OriginOffset` and `OriginOffsetPrecise` answer for one cluster.** Inside an entity's callbacks,
  or inside `using (PhysicsFrames.Near(entity))`, it is the entity's cluster; anywhere else, the scope's primary cluster,
  with a warning once per call site, and the analyzer's NEB0007 reports such a read at compile time. Convert by
  position instead: `ContainerRegistry.ToFrame(absolute, instanceId)` and `ContainerRegistry.ToAbsolutePrecise(position,
  instanceId)` answer through the cluster that owns the point.
- **`ScopeFrame.Shifted` is raised for the primary cluster's origin only.** The other clusters' moves are
  `ScopeClusters.Reposed` (cluster, delta, the containers moved); every entity in them has had `OnOriginShifted`.
- **The worker moves each cluster's origin itself.** For a clustered scope `RuntimeGrid.ShiftOrigin` is ignored with a
  warning and `KeepOriginNear` returns at once.
- **An instance's pinned frame (D11) is clustered too.** Its parts near the pin keep the pin's cell; a far part gets an
  origin of its own. When the instance is one group again the frame takes that group's cell without moving anything, so
  a pinned frame still never shifts.

Region keys are made from absolute positions through the entity's own cluster (§3 is unchanged), on the worker and on a
gateway sharing its process. Clients, the wire, lease rows and what is saved do not change: all of them are absolute or
container-local, and clusters are a worker's own business.

## 8. Known gaps, for later

- **Telemetry poses of scoped entities.** `WorkerTelemetry` reports pawn and carrier positions through
  `MeshTelemetry.ToAbsolute`, which uses the public origin. On a worker whose scoped frames have moved, a scoped
  entity's reported absolute position is off by that scope's offset. It is a diagnostic surface only — nothing
  routes, leases or simulates on it — and making it scope-aware means threading the entity's scope through the
  telemetry document, which belongs with whatever next touches that document.
- **A per-scope origin ring.** Every frame uses the process's `OriginShiftThresholdCells`. A scope whose cells are
  much larger or smaller than the public world's might want its own; `ChunkGridDefinition` is the place to put it.
- **The frame is dropped when the grid is deactivated** (`ScopeFrames.Remove`), which resets that scope's origin to
  cell zero if it is ever activated again in the same process. That is correct — the containers are re-registered
  from their lease rows and re-placed by D5 — but it does mean a scope that flaps takes one extra re-place.
