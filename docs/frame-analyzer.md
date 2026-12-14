# Frame analyzer: warnings for code that breaks when a frame has several clusters

A physics frame (a planet, say) can be simulated as several clusters on one worker. Each cluster has its own region of simulation space and, by default, its own Unity physics scene (`docs/frame-clusters.md`). So can a scope's open space (§8g): each cluster of it has an origin of its own. Some code that is right for one cluster is wrong for several. The analyzer finds that code at compile time.

It ships in the package as `Runtime/Analyzers/Nebula.Analyzers.dll` with the `RoslynAnalyzer` label. Unity applies it to every assembly that references `Nebula.Runtime`. It does nothing in assemblies whose name starts with `Nebula`, and nothing in a project that has neither `Nebula.PhysicsFrame` nor `Nebula.World.ScopeFrame` (NEB0007 needs only the second). Generated code is skipped. The diagnostics are in the category `Nebula.Frames`. The source is `Packages/com.1by3.nebula/Analyzers~/Nebula.Analyzers`; `Tools/build-analyzers.ps1` rebuilds the DLL.

## How to silence a warning

Put the reason next to the suppression, so a reader knows why the code is safe:

```csharp
// The frame has one cluster here: this is a test arena.
#pragma warning disable NEB0004
var scene = frame.PhysicsScene;
#pragma warning restore NEB0004
```

To change a rule for a whole project, add a line to an `.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.NEB0004.severity = none
```

Or set the severity in a ruleset (`<Rule Id="NEB0004" Action="None" />`). Use `warning`, `suggestion`, `none` or `error` as you like.

## NEB0001: stored PhysicsScene (warning)

**Flags** a field (instance or static) or an auto-property of type `PhysicsScene`, or of an array, `List<PhysicsScene>` or `Dictionary<K, PhysicsScene>`. Locals and parameters are fine. A type that overrides `OnPhysicsSceneChanged` is not flagged.

**Why.** When Nebula moves an object to another cluster, its physics scene changes. A stored scene still points at the old one. This is so only while each cluster has a scene of its own (`ClusterScenes.Separate`, the default): in a frame whose clusters share one scene (`ClusterScenes.Shared`, `docs/frame-clusters.md` D20) the scene never changes, and the warning can be silenced.

**Write instead.** Read `NetworkIdentity.PhysicsScene` or `PhysicsFrame.PhysicsSceneAt(position)` when you need the scene. Or keep the field and refresh it in `OnPhysicsSceneChanged`.

**Message.** A stored PhysicsScene goes stale when Nebula moves the object to another cluster of a frame whose clusters have scenes of their own. Read NetworkIdentity.PhysicsScene or PhysicsFrame.PhysicsSceneAt(position) when you need it, or refresh this in OnPhysicsSceneChanged. A frame whose clusters share one scene (ClusterScenes.Shared) never changes it.

## NEB0002: content parented under a frame's root (warning)

**Flags** `x.SetParent(frame.Root, ...)`, `x.parent = frame.Root` and `Object.Instantiate(..., frame.Root, ...)`. The parent argument must be a direct read of `PhysicsFrame.Root`; a value copied into a local first is not followed.

**Why.** A frame has one root per cluster. Content parented under one of them is right only while the frame is small.

**Write instead.** `PhysicsFrame.Attach(transform, frameLocal)`, or `Container.ContentRootAt`.

**Message.** Parenting under a frame's Root is only right for a small frame. Use PhysicsFrame.Attach(transform, frameLocal) or Container.ContentRootAt.

## NEB0003: arithmetic with a frame's Origin (warning)

**Flags** `+`, `-`, `+=` and `-=` where an operand is a read of `PhysicsFrame.Origin`.

**Why.** Each cluster has its own origin. One value does not convert positions for the whole frame.

**Write instead.** `frame.LocalToSimulation(frameLocal)` to go from frame-local to simulation space, and `frame.SimulationToLocalPrecise(position)` to come back.

**Message.** A frame has one origin per cluster, so arithmetic with Origin is wrong for most of the frame. Use frame.LocalToSimulation(frameLocal) or frame.SimulationToLocalPrecise(position).

## NEB0004: frame-wide member read outside an entity's callback (warning)

**Flags** a read of `PhysicsFrame.Root`, `Scene`, `PhysicsScene` or `Origin` in a type that does not derive from `NetworkBehaviour`. It is not reported inside a `using (PhysicsFrames.Near(...)) { ... }` block, or after a `using var x = PhysicsFrames.Near(...);` declaration in the same block. It is not reported on a read that NEB0002 or NEB0003 already reports.

**Why.** Inside an entity's callback Nebula knows which cluster you mean. Anywhere else the frame answers for its primary cluster, which may not be the one you want.

**Write instead.** `PhysicsSceneAt(position)` or `ClusterOf(component)`. Or wrap the code in `PhysicsFrames.Near(...)`.

**Message.** Outside an entity's callback this answers for the frame's primary cluster. Use PhysicsSceneAt(position) or ClusterOf(component), or wrap the code in PhysicsFrames.Near(...).

`PhysicsFrames.Near(component)` and `PhysicsFrames.Near(frame, frameLocal)` (`docs/frame-clusters.md` 8d) make a cluster current for the scope, so the frame-wide members answer for it; that is why a read inside one is not reported. The rule matches the call by its containing type and method name, so keep it in the `using` statement or declaration itself.

## NEB0005: positions of two objects (info, off by default)

**Flags** `a.position - b.position` where both are `Transform.position` or `Rigidbody.position` of different expressions, and `Vector3.Distance(a.position, b.position)`. `t.position - t.position` is not flagged.

**Why.** Two positions compare correctly only inside one cluster. For something that may be in another cluster, the difference is wrong. Many such tests are fine, which is why the rule is off by default.

**Write instead.** `PhysicsFrames.Offset(a, b)` for the direction, `PhysicsFrames.Distance(a, b)` for the distance.

**Message.** Positions of two objects compare correctly only within one cluster. For a direction or an exact distance to something that may be far, use PhysicsFrames.Offset or PhysicsFrames.Distance.

**Turn it on.** In an `.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.NEB0005.severity = suggestion
```

Use `warning` to make it show in the Console. In a ruleset: `<Rule Id="NEB0005" Action="Info" />`.

## NEB0006: unbounded physics cast (warning)

**Flags** a call of `Raycast`, `SphereCast`, `CapsuleCast` or `BoxCast` (and their `All` and `NonAlloc` forms) on `UnityEngine.PhysicsScene` or `UnityEngine.Physics` that passes no `maxDistance` (the default is infinite, or the overload has none), or passes a constant `Mathf.Infinity`, `float.PositiveInfinity` or `float.MaxValue`. A variable is not followed: `Raycast(o, d, range)` is fine whatever `range` holds. `Linecast` and overlap tests are bounded by their arguments and not flagged.

**Why.** In a frame whose clusters share one physics scene (`ClusterScenes.Shared`, `docs/frame-clusters.md` D20), clusters are kept apart by distance alone: at least `ClusterReach` between any two clusters' cells. A query bounded by less than that cannot reach another cluster; an unbounded one can.

**Write instead.** The query's own length. Where there is none, clamp it to the cluster's claim: `Mathf.Min(length, frame.ClaimExit(origin, direction))`, or call `frame.Raycast` and `frame.SphereCast`, which clamp for you.

**Message.** This cast has no maximum distance, so in a frame whose clusters share one physics scene it can reach another cluster's colliders. Bound it by the query's own length, or clamp it with PhysicsFrame.ClaimExit(origin, direction).

## NEB0007: scope frame origin read outside an entity's callback (warning)

**Flags** a read of `ScopeFrame.Cell` or `ScopeFrame.OriginOffset`, or a call of `ScopeFrame.OriginOffsetPrecise`, in a type that does not derive from `NetworkBehaviour` and outside `using (PhysicsFrames.Near(...))`, as NEB0004 does for a physics frame's members. Unlike NEB0001 to NEB0006 it does not need `Nebula.PhysicsFrame`: it runs wherever `Nebula.World.ScopeFrame` is referenced.

**Why.** On a worker that simulates a scope's space in clusters (`docs/frame-clusters.md` §8g, D26, NEB-508), each cluster has an origin cell of its own. Inside an entity's callback these members answer for the entity's cluster; anywhere else they answer for the scope's primary cluster, which may be 10^9 m from where the code works. The runtime warns once per call site; this says so at compile time. A scope with one cluster, the public world and a client answer as they always did, which the analyzer cannot tell apart, so read the message as "this is only right for a scope of one cluster".

**Write instead.** Convert by position: `ContainerRegistry.ToFrame(absolute, instanceId)` for an absolute point into simulation space, `ContainerRegistry.ToAbsolutePrecise(position, instanceId)` back. Each answers through the cluster that owns the point. Or wrap the code in `using (PhysicsFrames.Near(entity))`.

**Message.** On a worker that simulates this scope's space in clusters, ScopeFrame.{member} outside an entity's callback answers for the scope's primary cluster, which may not be where this code works. Convert by position with ContainerRegistry.ToFrame(absolute, instanceId) and ContainerRegistry.ToAbsolutePrecise(position, instanceId), or wrap the code in PhysicsFrames.Near(entity).
