using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace Nebula.Tests
{
    /// <summary>
    /// Dealing a growing affinity group (<c>docs/cohesion-hints.md</c>): a container that joins a group is leased to the
    /// group's owner when its row is created, whoever asked for it; the planner brings a member that is elsewhere to the
    /// group instead of placing the whole group again; a group whose owner is gone still moves as a whole; and a container
    /// with no group is leased and dealt exactly as before.
    /// </summary>
    public class AffinityDealingTests
    {
        private const float Chunk = 64f;
        private const string Group = "planet:demo";

        private static ulong IdOf(int x, int z) => ((ulong)(uint)x << 32) | (uint)z;
        private static Bounds ChunkBounds(int x, int z) => new Bounds(new Vector3((x + 0.5f) * Chunk, 0f, (z + 0.5f) * Chunk), new Vector3(Chunk, 512f, Chunk));

        private static List<WorkerInfo> Workers(params uint[] indices) =>
            indices.Select(i => new WorkerInfo { WorkerId = $"w{i}", WorkerIndex = i, Status = WorkerStatus.Ready }).ToList();

        private static LeaseInfo Lease(string id, string worker) =>
            new LeaseInfo { ContainerId = id, WorkerId = worker, State = worker == "" ? LeaseState.Orphaned : LeaseState.Active, Epoch = 1, HasBounds = true };

        [SetUp]
        public void SetUp() => ContainerRegistry.Rebuild();

        [TearDown]
        public void TearDown() => ContainerRegistry.Rebuild();

        private static List<string> Row(int count)
        {
            var ids = new List<string>();
            for (int x = 0; x < count; x++) ids.Add(ContainerRegistry.RegisterRuntime(IdOf(x, 0), ChunkBounds(x, 0)).ContainerId);
            return ids;
        }

        private static AssignmentInput Input(List<WorkerInfo> workers, List<LeaseInfo> leases, Dictionary<string, ContainerHint> hints) => new AssignmentInput
        {
            Baked = ContainerRegistry.All,
            Runtime = ContainerRegistry.Runtime,
            Eligible = workers,
            Leases = leases,
            Occupancy = new Dictionary<string, ContainerLoad>(),
            Hints = hints,
            KeepOrder = ContainerRegistry.IsGridded,
        };

        private static LocalControlPlane PlaneWith(params string[] workers)
        {
            var cp = new LocalControlPlane();
            cp.Connect();
            uint index = 1;
            foreach (var w in workers) cp.RegisterWorker(w, index++, "127.0.0.1", 0);
            return cp;
        }

        private static ContainerPlacement Grouped(int x, string group = Group)
        {
            var p = ContainerPlacement.Root(ChunkBounds(x, 0));
            p.AffinityGroup = group;
            return p;
        }

        // ---------------------------------------------------------------------------------------- at lease time

        [Test]
        public void ANewMemberIsLeasedToTheGroupsOwnerWhoeverAskedForIt()
        {
            var cp = PlaneWith("w1", "w2");
            // The group starts where its first container is asked for.
            cp.EnsureRuntimeContainer("rt_1", Grouped(0), "w2");
            cp.EnsureRuntimeContainer("rt_2", Grouped(1), "w2");
            Assert.AreEqual("w2", cp.FindLease("rt_1").WorkerId);
            Assert.AreEqual("w2", cp.GroupOwner(Group));

            // w1 has a pawn that needs the next chunk: the row is born on w2, in the group, active, in one step.
            cp.EnsureRuntimeContainer("rt_3", Grouped(2), "w1");
            var row = cp.FindLease("rt_3");
            Assert.AreEqual("w2", row.WorkerId, "a member joining a group goes to the group's owner, not to the worker that asked");
            Assert.AreEqual(LeaseState.Active, row.State);
            Assert.AreEqual(1UL, row.Epoch);
            Assert.IsTrue(row.HasHint && row.Hint.Group == Group, "the row is born in the group");
            Assert.AreEqual(1f, row.Hint.EffectiveMultiplier, "and says nothing else about the container");
        }

        [Test]
        public void TheFirstMemberGoesToTheWorkerThatAskedAndADeadOwnerIsNotTheGroupsOwner()
        {
            var cp = PlaneWith("w1", "w2");
            cp.EnsureRuntimeContainer("rt_1", Grouped(0), "w1");
            Assert.AreEqual("w1", cp.FindLease("rt_1").WorkerId, "a group nobody holds yet starts where it was asked for");

            cp.UnregisterWorker("w1");
            Assert.IsNull(cp.GroupOwner(Group), "a worker that is gone owns nothing");
            cp.EnsureRuntimeContainer("rt_2", Grouped(1), "w2");
            Assert.AreEqual("w2", cp.FindLease("rt_2").WorkerId);
        }

        [Test]
        public void AContainerWithNoGroupIsLeasedToTheWorkerThatAskedAsBefore()
        {
            var cp = PlaneWith("w1", "w2");
            cp.EnsureRuntimeContainer("rt_1", Grouped(0), "w2");
            cp.EnsureRuntimeContainer("rt_9", ContainerPlacement.Root(ChunkBounds(9, 0)), "w1");
            var row = cp.FindLease("rt_9");
            Assert.AreEqual("w1", row.WorkerId);
            Assert.IsFalse(row.HasHint, "a row asked for without a group carries no hint");

            // Another group's owner is not this group's.
            cp.EnsureRuntimeContainer("rt_5", Grouped(5, "other"), "w1");
            Assert.AreEqual("w1", cp.FindLease("rt_5").WorkerId);
        }

        [Test]
        public void TheGroupTravelsInTheLeaseOpAndAnOpWithoutOneIsUnchanged()
        {
            var cp = PlaneWith("w1", "w2");
            cp.EnsureRuntimeContainer("rt_1", Grouped(0), "w2");
            var op = new ControlPlaneJson.OpWriter();
            string grouped = ControlPlaneJson.Placement(op.Op(ControlPlaneJson.EnsureRuntimeContainer).Arg("containerId", "rt_2").Arg("workerId", "w1"), Grouped(1)).End();
            StringAssert.Contains("\"group\"", grouped);
            Assert.IsNull(ControlPlaneJson.ApplyBatch(ControlPlaneJson.WriteBatch(new[] { grouped }), cp));
            Assert.AreEqual("w2", cp.FindLease("rt_2").WorkerId, "over the wire too, the new member goes to the group's owner");

            string plain = ControlPlaneJson.Placement(new ControlPlaneJson.OpWriter().Op(ControlPlaneJson.EnsureRuntimeContainer).Arg("containerId", "rt_3").Arg("workerId", "w1"),
                ContainerPlacement.Root(ChunkBounds(3, 0))).End();
            StringAssert.DoesNotContain("\"group\"", plain, "an op without a group is written exactly as before");
        }

        [Test]
        public void AGridDefinitionCarriesItsGroupAndOneWithoutIsWrittenAsBefore()
        {
            var plain = new ChunkGridDefinition { CellSize = new Vector3(64f, 512f, 64f) };
            StringAssert.DoesNotContain("group", plain.ToJson());
            var grouped = new ChunkGridDefinition { CellSize = new Vector3(64f, 512f, 64f), AffinityGroup = Group };
            Assert.AreEqual(Group, ChunkGridDefinition.FromJson(grouped.ToJson()).AffinityGroup);
            Assert.AreEqual("", ChunkGridDefinition.FromJson(plain.ToJson()).AffinityGroup);
            Assert.IsNotNull(new ChunkGridDefinition { AffinityGroup = "a,b" }.Validate(), "a comma would break the hint's compact form");
        }

        [Test]
        public void ARequestNamingAGroupAddsItToARowThatLacksIt()
        {
            Assert.IsTrue(NebulaWorker.NeedsGroup(Lease("rt_1", "w1"), Group));
            var hinted = Lease("rt_1", "w1");
            hinted.HasHint = true;
            hinted.Hint = new ContainerHint { CostMultiplier = 1f, AffinityGroup = Group };
            Assert.IsFalse(NebulaWorker.NeedsGroup(hinted, Group));
            Assert.IsFalse(NebulaWorker.NeedsGroup(Lease("rt_1", "w1"), ""), "a request without a group never touches the hint");
        }

        // ---------------------------------------------------------------------------------------- the planner

        [Test]
        public void AMemberArrivingElsewhereGoesToTheGroupAndTheGroupStays()
        {
            var ids = Row(6);
            var workers = Workers(1, 2);
            // The group (ids 0-3) is on w2; w1 holds two ungrouped containers. A fifth member was leased on w1 (an older
            // orchestrator, or a hint set after the lease), and a sixth row exists with no owner at all.
            var extra = ContainerRegistry.RegisterRuntime(IdOf(6, 0), ChunkBounds(6, 0)).ContainerId;
            var orphan = ContainerRegistry.RegisterRuntime(IdOf(7, 0), ChunkBounds(7, 0)).ContainerId;
            var leases = new List<LeaseInfo>
            {
                Lease(ids[0], "w2"), Lease(ids[1], "w2"), Lease(ids[2], "w2"), Lease(ids[3], "w2"),
                Lease(ids[4], "w1"), Lease(ids[5], "w1"), Lease(extra, "w1"), Lease(orphan, ""),
            };
            var hints = new Dictionary<string, ContainerHint>();
            foreach (var id in new[] { ids[0], ids[1], ids[2], ids[3], extra, orphan }) hints[id] = new ContainerHint { CostMultiplier = 1f, AffinityGroup = Group };
            var policy = new CostBalancedAssignmentPolicy();

            var changes = policy.Compute(Input(workers, leases, hints));
            var moved = changes.ToDictionary(c => c.Key, c => c.Value);
            Assert.AreEqual("w2", moved[extra], "the member leased elsewhere joins the group on its owner");
            Assert.AreEqual("w2", moved[orphan], "the unowned member joins the group on its owner");
            foreach (var id in ids.Take(4)) Assert.IsFalse(moved.ContainsKey(id), $"{id}: the group is not placed again because a member arrived");
            StringAssert.Contains("rest of the group stays", policy.Moves.First(m => m.ContainerId == extra).Reason);

            // Applied, the next pass has nothing to do.
            foreach (var l in leases) if (moved.TryGetValue(l.ContainerId, out var to)) { l.WorkerId = to; l.State = LeaseState.Active; }
            var again = policy.Compute(Input(workers, leases, hints));
            Assert.IsFalse(again.Any(c => hints.ContainsKey(c.Key)), "a whole group on its owner stays there");
        }

        [Test]
        public void AGroupMovesWholeWhenItsOwnerIsGone()
        {
            var ids = Row(4);
            var leases = ids.Select(id => Lease(id, "w2")).ToList();
            var hints = ids.Take(3).ToDictionary(id => id, _ => new ContainerHint { CostMultiplier = 1f, AffinityGroup = Group });
            var policy = new CostBalancedAssignmentPolicy();

            // w2 is gone: only w1 and w3 are eligible.
            var changes = policy.Compute(Input(Workers(1, 3), leases, hints));
            var moved = changes.ToDictionary(c => c.Key, c => c.Value);
            foreach (var id in ids.Take(3)) Assert.IsTrue(moved.ContainsKey(id), $"{id} is placed again: its owner is gone");
            Assert.AreEqual(1, ids.Take(3).Select(id => moved[id]).Distinct().Count(), "and the group lands on one worker, whole");
        }

        [Test]
        public void ASplitGroupGoesToTheWorkerHoldingMostOfIt()
        {
            var ids = Row(5);
            var workers = Workers(1, 2);
            var leases = new List<LeaseInfo> { Lease(ids[0], "w1"), Lease(ids[1], "w2"), Lease(ids[2], "w2"), Lease(ids[3], "w2"), Lease(ids[4], "w1") };
            var hints = ids.Take(4).ToDictionary(id => id, _ => new ContainerHint { CostMultiplier = 1f, AffinityGroup = Group });
            var policy = new CostBalancedAssignmentPolicy();

            var moved = policy.Compute(Input(workers, leases, hints)).ToDictionary(c => c.Key, c => c.Value);
            Assert.AreEqual("w2", moved[ids[0]], "the one member on w1 goes to w2, which holds three");
            Assert.IsFalse(moved.ContainsKey(ids[1]) || moved.ContainsKey(ids[2]) || moved.ContainsKey(ids[3]));
        }

        [Test]
        public void UngroupedContainersAreDealtAsBefore()
        {
            var ids = Row(6);
            var workers = Workers(1, 2);
            // An unbalanced mesh with no groups: the same changes with an empty hint table as with a table naming another
            // container's group, for every container outside that group.
            var leases = ids.Select(id => Lease(id, "w1")).ToList();
            var policy = new CostBalancedAssignmentPolicy();
            var plain = policy.Compute(Input(workers, leases, new Dictionary<string, ContainerHint>()));
            Assert.IsTrue(plain.Count > 0, "six containers on one of two workers are re-dealt");
            Assert.IsTrue(plain.All(c => c.Value == "w2"));
            var orphanLeases = ids.Select(id => Lease(id, "")).ToList();
            var placed = policy.Compute(Input(workers, orphanLeases, new Dictionary<string, ContainerHint>()));
            Assert.AreEqual(6, placed.Count, "every orphan is placed");
            Assert.AreEqual(2, placed.Select(c => c.Value).Distinct().Count(), "across both workers");
        }
    }
}
