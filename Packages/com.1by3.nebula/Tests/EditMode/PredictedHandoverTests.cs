using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace Nebula.Tests
{
    /// <summary>
    /// A predicted entity handed to another worker carries its simulation state (<c>WriteState</c>) with its pending
    /// inputs, so the next worker continues exactly where the last stopped: a pawn in the middle of a jump keeps its
    /// vertical speed and air state across a seam.
    /// </summary>
    public sealed class PredictedHandoverTests
    {
        private readonly List<GameObject> _objects = new List<GameObject>();

        private struct Input : INetworkInput
        {
            public void Serialize(NetworkWriter w) { }
            public void Deserialize(NetworkReader r) { }
        }

        private sealed class Jumper : PredictedBehaviour<Input>
        {
            public float VerticalSpeed;
            public bool Airborne;

            protected override Input GatherInput() => default;
            protected override void Simulate(uint tick, in Input input, float dt) { }

            protected override void WriteState(NetworkWriter writer)
            {
                base.WriteState(writer);
                writer.WriteFloat(VerticalSpeed);
                writer.WriteBool(Airborne);
            }

            protected override void ReadState(NetworkReader reader)
            {
                base.ReadState(reader);
                VerticalSpeed = reader.ReadFloat();
                Airborne = reader.ReadBool();
            }
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _objects) if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
        }

        private Jumper Make(string name)
        {
            var go = new GameObject(name);
            _objects.Add(go);
            var jumper = go.AddComponent<Jumper>();
            go.GetComponent<NetworkIdentity>().Initialize();
            return jumper;
        }

        [Test]
        public void TheNextWorkerContinuesFromTheSimulationState()
        {
            var sender = Make("sender");
            sender.transform.position = new Vector3(3f, 12f, -4f);
            sender.VerticalSpeed = 6.5f;
            sender.Airborne = true;
            var writer = new NetworkWriter(256);
            sender.WritePendingInputs(writer);

            var receiver = Make("receiver"); // a ghost: whatever it last held, on the ground
            receiver.transform.position = new Vector3(3f, 11.8f, -4f);
            var reader = new NetworkReader();
            reader.Set(writer.ToSegment());
            receiver.ReadPendingInputs(reader);

            Assert.AreEqual(0, reader.Remaining);
            Assert.AreEqual(6.5f, receiver.VerticalSpeed);
            Assert.IsTrue(receiver.Airborne);
            Assert.That(Vector3.Distance(new Vector3(3f, 12f, -4f), receiver.transform.position), Is.LessThan(1e-5f));
        }

        private static void SendInput(PairWalker walker, uint tick, Vector3 move)
        {
            var w = new NetworkWriter(32);
            new WalkInput { Move = move }.Serialize(w);
            var r = new NetworkReader();
            r.Set(w.ToSegment());
            walker.ServerReceiveInput(tick, r);
        }

        private PairWalker MakeWalker(string name, bool stepSkipped)
        {
            var go = new GameObject(name);
            _objects.Add(go);
            var walker = go.AddComponent<PairWalker>();
            go.GetComponent<NetworkIdentity>().Initialize();
            walker.Identity.OwnerClientId = 1;
            walker.StepSkipped = stepSkipped;
            return walker;
        }

        /// <summary>
        /// A transfer is in flight for a few ticks, and the receiver's first tick is numbered past them. It runs them from
        /// the carried state with the inputs that came along, so the entity is where its owner predicted it, not those
        /// ticks short (a hull at 300 m/s was corrected back 50 m after a 5-tick transfer).
        /// </summary>
        [Test]
        public void TheTicksATransferSpentInFlightAreSteppedOnTheReceiver()
        {
            PredictedBehaviourBase.ReplaySkippedTicks = true; // as the worker sets it after an occasional hitch
            var move = new Vector3(300f, 0f, 0f);
            float dt = NetworkTime.TickInterval;
            var sender = MakeWalker("sender", stepSkipped: true);
            sender.Identity.HasAuthority = true;
            for (uint t = 1; t <= 14; t++) SendInput(sender, t, move); // the owner's inputs run ahead of the worker's ticks
            for (uint t = 1; t <= 10; t++) { NetworkTime.Tick = t; sender.NetworkTick(t, dt); }
            var writer = new NetworkWriter(256);
            sender.WritePendingInputs(writer);

            var receiver = MakeWalker("receiver", stepSkipped: true);
            var reader = new NetworkReader();
            reader.Set(writer.ToSegment());
            receiver.ReadPendingInputs(reader);
            receiver.Identity.HasAuthority = true;
            SendInput(receiver, 15, move);
            NetworkTime.Tick = 15; // five ticks after the sender's last
            receiver.NetworkTick(15, dt);

            Assert.That(receiver.SimulatedPosition.x, Is.EqualTo(15 * 300f * dt).Within(1e-3f), "ticks 11-14 run from their carried inputs, then 15");
            Assert.AreEqual(4, receiver.SkippedTicksStepped);
        }

        /// <summary>An entity that does not step skipped ticks reports the transfer's ticks to its owner as dropped, so the owner re-bases instead of being corrected (NEB-484).</summary>
        [Test]
        public void AnEntityThatDoesNotStepReportsTheTransfersTicksAsDropped()
        {
            var move = new Vector3(5f, 0f, 0f);
            float dt = NetworkTime.TickInterval;
            var sender = MakeWalker("sender", stepSkipped: false);
            sender.Identity.HasAuthority = true;
            for (uint t = 1; t <= 12; t++) SendInput(sender, t, move);
            for (uint t = 1; t <= 10; t++) { NetworkTime.Tick = t; sender.NetworkTick(t, dt); }
            var writer = new NetworkWriter(256);
            sender.WritePendingInputs(writer);

            var receiver = MakeWalker("receiver", stepSkipped: false);
            var reader = new NetworkReader();
            reader.Set(writer.ToSegment());
            receiver.ReadPendingInputs(reader);
            receiver.Identity.HasAuthority = true;
            NetworkTime.Tick = 14;
            receiver.NetworkTick(14, dt);

            Assert.IsTrue(receiver.TryGetDroppedTicks(14, out uint from, out uint to));
            Assert.AreEqual(11u, from);
            Assert.AreEqual(13u, to);
        }

        /// <summary>
        /// The sender ran its last tick on a repeated input, and that tick's own input arrived after. The receiver does not
        /// step that tick again from the carried state: it would leave the entity a tick ahead of its owner (5-15 m at 150-450 m/s).
        /// </summary>
        [Test]
        public void ALateInputForATickTheSenderRanIsNotSteppedAgain()
        {
            PredictedBehaviourBase.ReplaySkippedTicks = true;
            var move = new Vector3(300f, 0f, 0f);
            float dt = NetworkTime.TickInterval;
            var sender = MakeWalker("sender", stepSkipped: true);
            sender.Identity.HasAuthority = true;
            for (uint t = 1; t <= 10; t++) SendInput(sender, t, move);
            for (uint t = 1; t <= 11; t++) { NetworkTime.Tick = t; sender.NetworkTick(t, dt); } // tick 11 repeats tick 10's input
            SendInput(sender, 11, move); // tick 11's input, late
            SendInput(sender, 12, move);
            var writer = new NetworkWriter(256);
            sender.WritePendingInputs(writer);

            var receiver = MakeWalker("receiver", stepSkipped: true);
            var reader = new NetworkReader();
            reader.Set(writer.ToSegment());
            receiver.ReadPendingInputs(reader);
            receiver.Identity.HasAuthority = true;
            NetworkTime.Tick = 12;
            receiver.NetworkTick(12, dt);

            Assert.That(receiver.SimulatedPosition.x, Is.EqualTo(12 * 300f * dt).Within(1e-3f), "ticks 1-12, each once");
        }

        [Test]
        public void ABlobWithoutTheStateStillReads()
        {
            // An older sender: inputs only.
            var writer = new NetworkWriter(64);
            writer.WriteUInt(40);   // last processed tick
            writer.WriteUShort(0);  // no pending inputs
            writer.WriteBool(false); // no last input
            var receiver = Make("receiver");
            receiver.VerticalSpeed = -1f;
            var reader = new NetworkReader();
            reader.Set(writer.ToSegment());
            receiver.ReadPendingInputs(reader);
            Assert.AreEqual(40u, receiver.LastProcessedInputTick);
            Assert.AreEqual(-1f, receiver.VerticalSpeed, "nothing to apply, nothing touched");
        }
    }
}
