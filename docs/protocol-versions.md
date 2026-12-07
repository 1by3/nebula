# Protocol versions — the table

Which wire protocol each released package version speaks, and the rule for which of them may talk to each other.
The policy itself, and why it is shaped this way, is `docs/compatibility-policy.md`.

## The rule, in one paragraph

A **client** may talk to a **gateway** that accepts its protocol: the accepted range is
`HelloMsg.MinProtocolVersion`..`HelloMsg.ProtocolVersion`, currently 33..34; protocols 32 and older are not supported. Anything outside that is refused
with `JoinRejectReason.ProtocolUnsupported` and the gateway's range, so the client can tell "update the game"
from "this server has not been upgraded yet". A **gateway, worker and orchestrator of one mesh** must speak the
**same** protocol, exactly; a mismatch is refused with a logged reason. The game's own content version is a
separate number the client announces and the gateway compares (`NebulaConfig.GameContentVersion`); Nebula only
carries it.

## The table

Protocol numbers are read from `HelloMsg.ProtocolVersion` at each release tag (`git show
<tag>:Packages/com.1by3.nebula/Runtime/Protocol/Messages.cs`), which is how this table should be regenerated.

| Package version | Protocol | Note |
|---|---|---|
| v0.1.0-alpha.0 | 4 | |
| v0.1.0-alpha.1 – alpha.2 | 5 | |
| v0.1.0-alpha.3 | 6 | |
| v0.1.0-alpha.4 – alpha.12 | 7 | |
| v0.1.0-alpha.13 – alpha.15 | 8 | |
| v0.1.0-alpha.16 | 9 | |
| v0.1.0-alpha.17 – alpha.20 | 10 | |
| v0.1.0-alpha.21 | 11 | OIDC ID tokens and anonymous identities |
| v0.1.0-alpha.22 | 12 | |
| v0.1.0-alpha.23 – alpha.24 | 13 | |
| v0.1.0-alpha.25 | 14 | |
| v0.1.0-alpha.26 – alpha.28 | 16 | 15 was never released under a tag |
| v0.1.0-alpha.29 | 17 | interest management |
| v0.1.0-alpha.30 | 18 | scoped worlds and interaction contracts; **the floor the policy starts from** |
| v0.1.0-alpha.31 – alpha.32 | 19 | `DynamicContainer` folded into `Container` (NEB-264, `docs/container-tree.md` D21); **not additive**, so the minimum is 19 too |
| v0.1.0-beta.0 | 20 | sync audiences (NEB-321, `docs/sync-audience.md` D10); **additive**, so the minimum stays 19 |
| v0.1.0-beta.1 | 24 | relevance tiers (NEB-359, `docs/server-owned-entities.md` D5); **additive** for clients, so the window is 23..24. 21 (replicated maps, NEB-335), 22 (forwarded token claims, NEB-357) and 23 (deliberate session endings, recovering hold, owner-connected flag, NEB-354 to NEB-356; **closes the window to 23..23**, pre-1.0, see `docs/compatibility-policy.md` D1) were never released under a tag |
| never released | 26 | the far relevance tier (NEB-388, `docs/interest-management.md` §16); **additive** for clients, so the window is 25..26. 25 (driven vehicles, NEB-361, `docs/driven-vehicles.md` §4; window 24..25) was never released under a tag, so this release refuses clients of `0.1.0-beta.1` (24) |
| never released | 27 | an instance's pose against its host (NEB-426, `docs/scope-frames.md` D12), a trailing section of `ContainerOwnership`; **additive**, so the window was 26..27 |
| v0.1.0-beta.2 | 28 | portals (NEB-428, `docs/portals.md` D45, D46): messages `Portals` (27), `PortalLinks` (28) and `PortalWarm` (29) and a trailing link id on `InstancePrepare` and `InstanceReady`; additive bytes but not meaning, so **closes the window to 28..28**, pre-1.0 |
| unreleased | 29 | tick-stamped server events on predicted entities (NEB-474): a trailing events section of `OwnerState` and of the handover's pending inputs; **additive**, so the window is 28..29 |
| unreleased | 30 | motion fidelity on the identity stream (NEB-406): an extension byte, angular velocity and precise rotation in `EntityStateEntry`; **additive**, so the window is 29..30. Also: a client of 30 runs at `WelcomeMsg.TickRate` (NEB-381, `docs/tick-rate.md`); a gateway whose mesh is not at 60 Hz narrows the window to 30..30 |
| unreleased | 31 | the ticks a worker dropped (NEB-484): a trailing range on `OwnerState`, after its events section; **additive**, so the window is 30..31 |
| unreleased | 32 | far classes, compact far updates and the replica hand-over (`docs/interest-management.md` D110 to D112): optional fields behind new `FarEntry` flag bits and a new message, `FarPoses` (53); **additive**, so the window is 31..32 |
| unreleased | 33 | client requests (FND-50, `docs/client-requests.md`): messages `ClientRequest` (54), `ClientRequestRouted` (55), `ClientRequestReply` (56); **additive**, so the window is 32..33 |
| unreleased | 34 | per-entity chunk interest (`NetworkIdentity.SetChunkInterest`): a client-to-gateway message, `ClientChunkInterest` (57); **additive**, so the window is 33..34 |

Every step in that table was breaking, because until now there was no window to be additive inside: a gateway
required an exact match, and `HelloMsg.Write` could not even announce a version other than the one it was built
with. Nothing before 18 can be admitted by a gateway of this build, and the table records that rather than
implying compatibility that never existed.

19 is the first bump under the policy, and it is not additive either: removing the `DynamicContainer` behaviour
from every carrier prefab renumbered the carrier's other behaviours, and RPCs, variables and sync state are
addressed by that index. A protocol-18 client would talk to the wrong behaviour without noticing, so
`MinProtocolVersion` moved to 19 with `ProtocolVersion` (step 2 below, the refusal case). The protocol-18 recording
is kept, and `ConformanceProtocolCompatibilityTests.ARecordedProtocol18ClientIsRefusedWithTheGatewaysRange` replays
it to prove the refusal.

20 is the first additive bump, so the window is 19..20. What a client can see of it: audience bits in a sync
chunk's flags (a protocol-19 client reads only the `Full` bit), and a `Cleared` chunk, which is the first thing a
gateway writes differently by negotiated version: only a protocol-20 client is sent one
(`ConformanceSyncAudienceTests.AProtocol19ClientStopsReceivingButIsNotSentTheNotice`). Everything else is between
workers and gateways, which must match exactly: the new `SyncAudience` message (37) and trailing fields in the spawn
and sync bodies. The protocol-19 recording now exercises N-1; `protocol-20-handshake.json` was recorded for the next
bump.

21 is additive for clients: a new message (`EntityMaps`, 38) that a gateway sends only to clients that negotiated
21, and a trailing field in the spawn body that a protocol-20 client does not read. Between workers it adds
`GhostMaps` (50). The window moves up by one, so `MinProtocolVersion` is 20 and a protocol-19 client is now refused;
the replay test runs the protocol-20 recording against a frozen protocol-20 decoder
(`Fixtures/Protocol20GatewayDecoder.cs`), and `protocol-21-handshake.json` was recorded for the next bump. The
sync-audience test of a protocol-19 client left with the window.

22 changes nothing a client sends or reads. `SpawnPlayer` gains a trailing claims section (gateway to worker), and
the spawn body gains a trailing owner-claims section that only workers write to each other. That section is always
present in the spawn body nested in `AuthorityTransfer`, so the handover's fields after it moved: not additive
between workers, which must match exactly anyway. The window moves up by one, so `MinProtocolVersion` is 21 and a
protocol-20 client, a client of `v0.1.0-beta.0`, is now refused although nothing it reads changed; 21 was never
released under a tag, so the next release refuses the previous release's clients. The replay test runs the
protocol-21 recording against a frozen protocol-21 decoder (`Fixtures/Protocol21GatewayDecoder.cs`, the protocol-20
one with its literals raised: 21 changed nothing that decoder reads), and `protocol-22-handshake.json` was recorded
for the next bump. The network-map test of a protocol-20 client left with the window.

23 closes the window to itself: `MinProtocolVersion` is 23 and every older client is refused with
`ProtocolUnsupported`. Before 1.0, keeping older clients working is not worth the fallbacks it costs
(`docs/compatibility-policy.md` D1), so protocol 23 adds its messages and fields without version gates: `Kicked` (9),
`Goodbye` (24), `KickPlayer` (39), a `server_shutdown` field on `GatewayDraining`, an `end_now` field on
`DespawnPlayer`, `JoinHoldReason.Recovering` (6), `EntityFlags.OwnerDisconnected` (4) and `OrphanKind.Ended` in the
handover's session section. The gates earlier releases kept for older clients (the protocol-20 `Cleared` chunk and
the protocol-21 `EntityMaps` checks) went with them. The replay test replays `protocol-23-handshake.json` through
a frozen protocol-23 decoder (`Fixtures/Protocol23GatewayDecoder.cs`, the protocol-20 reader with its version
literals raised): it proves that a change inside protocol 23 still answers a client of 23 the same way, and it is
the recording the next additive bump replays for N-1. The protocol-20, -21 and -22 recordings and decoders were
removed.

24 is additive for clients: the spawn's `interest_flags` gain the entity's relevance priority in bits 1–2, which a
protocol-23 client never reads, and nothing else a client sends or reads changed. Between workers,
`AuthorityTransfer` gains a trailing update section (the entity's `UpdateInterval`, one byte, written only when it is
above 1, then a dormancy byte and the entity's `SleepWhenUnobserved` when either is set); an extent section
written only to reach it carries source byte `0xFF`, "no extent". The window is 23..24,
so the protocol-23 recording now replays as N-1 through the frozen protocol-23 decoder, and
`protocol-24-handshake.json` was recorded for the next bump.

25 is additive for clients: a new message a client sends only while it drives something (`DriveInput`, 25), and a
trailing `driver_client_id` in the spawn body, after `owner_claims`, that a protocol-24 client never reads. A sender that
writes the driver writes the earlier trailing sections too, empty, and the entity body nested in `AuthorityTransfer`
always carries it, so the handover's later fields moved between workers, which must match exactly. The window is 24..25:
`MinProtocolVersion` is 24 and a protocol-23 client is now refused. The protocol-24 recording replays as N-1 through a
frozen protocol-24 decoder (`Fixtures/Protocol24GatewayDecoder.cs`, the protocol-23 one with its literals raised: 24 only
added flag bits in a byte it skips), the protocol-23 recording and decoder were removed, and `protocol-25-handshake.json`
was recorded for the next bump.

26 is additive for clients: a new message, `FarEntities` (26), that a gateway sends only to clients that negotiated 26
(`HelloMsg.FarEntitiesVersion`), and nothing else a client sends or reads changed. Between workers and gateways the same
message goes worker to gateway, and the worker heartbeat gains `hasFarEntities` (control-plane JSON, additive). The
window is 25..26: `MinProtocolVersion` is 25 and a protocol-24 client, a client of `v0.1.0-beta.1`, is now refused
although nothing it reads changed, because 25 was never released under a tag. The protocol-25 recording replays as N-1
through a frozen protocol-25 decoder (`Fixtures/Protocol25GatewayDecoder.cs`, the protocol-24 one with its literals
raised: 25 added a message a client sends and a trailing spawn field it leaves unread), the protocol-24 recording was
removed, and `protocol-26-handshake.json` was recorded for the next bump.

27 is additive: the instance's pose against its host travels in a trailing section of `ContainerOwnership` that a
protocol-26 client stops before, and then draws a turned instance unturned. The window was 26..27 and the protocol-27 recording
was made for the next bump.

28 closes the window to itself: `MinProtocolVersion` is 28 and every older client is refused with `ProtocolUnsupported`
(`docs/compatibility-policy.md` D1, `docs/portals.md` D46). The bytes alone would be additive (three new message ids, 27
`Portals`, 28 `PortalLinks` and 29 `PortalWarm`, which a gateway sends a client and a client sends back, and a trailing `link_id`
on `InstancePrepare` and `InstanceReady`, which workers exchange), but the meaning is not: a 27 client would be sent replicas
of scopes it believes hidden and never draw them posed, and would predict its pawn into an aperture it does not know is solid.
NEB-432 (proxies) adds, inside protocol 28 before it ships, one worker-to-worker message (`PortalAdjacency` 51: a link the sender drives and the far containers its band touches, `docs/portals.md` D30),
a bit of `EntityFlags` (`PortalGhost` 8, on a ghost spawn only) and a bit of `PortalRecord.Flags` (`ObservationOnly` 1); worker-to-worker connections require 28 exactly, and a client never sees any of it
but the record flag. NEB-431 (windows) changes bytes inside protocol 28 before it ships: an instance row on the client wire loses the `ObservePublic` flag and the two observation vectors (25 bytes) and a stored lease row's
flags byte keeps only the pose bit. No recording or frozen decoder holds an instance row, so the fixtures are unchanged.
NEB-434 (cross-worker links) adds, inside protocol 28 before it ships, one worker-to-worker message (`PortalHandoff` 52: a portal's links on a planned reassignment of its near container, `docs/portals.md` D44), a trailing list of containers on `PortalLinkRecord` (the rows of the far window a member must hold, D16) and on `PortalAdjacencyMsg` (a reader of an older body reads none). Neither recording nor frozen decoder holds a portal link, so the fixtures are unchanged.

There is no N-1 replay in a closed window, so the replay test now replays `protocol-28-handshake.json` through a frozen
protocol-28 decoder (`Fixtures/Protocol28GatewayDecoder.cs`, the protocol-20 reader with its literals raised: nothing from 21 to
28 changed a frame that decoder reads), the protocol-27 recording is kept to prove such a client is refused with the gateway's range
(as the protocol-18 one proves the step from 18), the protocol-25 and -26 recordings and decoders were removed, and the 28
recording is the one the next additive bump replays for N-1.

29 is additive: tick-stamped server events on predicted entities (NEB-474, the Prediction guide). Nothing a client sends changes. The
worker's `OwnerState` for a predicted entity gains a trailing section, `bytes events`, written only when the entity has events to report, so a
frame without events is the bytes it always was. A gateway writes the section only to a client that negotiated 29
(`HelloMsg.ServerEventsVersion`) and strips it for a client of 28, which then predicts without the events and is corrected as before
(`ConformanceProtocolCompatibilityTests.OnlyAProtocol29ClientIsSentTheServerEventsOfItsOwnerState`). Between workers, the `pending_inputs` of
`AuthorityTransfer` gains a trailing section after the state (`u32 last_event_tick`, then the same event list), written only when the entity
holds events; workers match exactly. The window is 28..29: `MinProtocolVersion` stays 28, the protocol-28 recording replays as N-1 through
the frozen protocol-28 decoder, and `protocol-29-handshake.json` was recorded for the next bump.

30 is additive: motion fidelity on the identity stream (the Network Transform guide). Nothing a client sends changes. Each
`EntityStateEntry` gains a `u8 ext` after its field mask (`TransformFieldsExt`): `AngularVelocity` appends three `f16` of
container-local angular velocity, and `PreciseRotation` writes a compressed quaternion in 6 bytes (15 bits a component) instead
of 4. A gateway writes the extension only to a client that negotiated 30 (`HelloMsg.MotionFidelityVersion`) and writes a client of
29 the protocol-29 entry, with the 4-byte rotation (`ConformanceProtocolCompatibilityTests.AProtocol29ClientIsSentStateEntriesItCanRead`).
Workers match exactly. The window is 29..30: `MinProtocolVersion` moves to 29 (N-1, D1), so clients of 28 are refused; the
protocol-29 recording replays as N-1 through a frozen protocol-29 decoder, and `protocol-30-handshake.json` was recorded for the next bump.
Protocol 30 also means the client runs at the rate the gateway's `Welcome` carries (`HelloMsg.TickRateVersion`, NEB-381): the byte
was always written, as 60, and a client of 29 ignores it. A gateway at the default 60 Hz keeps the window 29..30; a gateway at any
other rate admits 30 only and refuses 29 with `ProtocolUnsupported` (`ProtocolCompatibility.MinClientProtocol`,
`ConformanceProtocolCompatibilityTests.AMeshAt30HzRefusesAProtocol29ClientAndWelcomesACurrentOneWithItsRate`).

31 is additive: the ticks a worker dropped (NEB-484, the Prediction guide). Nothing a client sends changes. A worker's `OwnerState` gains a
trailing `u32 dropped_from`, `u32 dropped_to` after its events section, which it writes, empty if need be, to reach them. A gateway writes the
range only to a client that negotiated 31 (`HelloMsg.DroppedTicksVersion`); a client of 30 is sent the bytes it was and counts a correction
where a client of 31 re-bases. The window is 30..31: `MinProtocolVersion` moves to 30, so clients of 29 are refused. This release did not
record a protocol-31 fixture or raise the replay; 32 did both, recording `protocol-31-handshake.json` from the build at 43ff6ba, which speaks 31.

32 is additive: far classes, compact far updates and the replica hand-over (`docs/interest-management.md` D110 to D112). Nothing a client
sends changes. A far entry gains an optional class, slot and age and a hand-over flag behind new `flags` bits, and a new message, `FarPoses`
(53), carries compact updates. A gateway writes neither to a client of 31 (`HelloMsg.FarClassesVersion`): it is sent every far update as the
protocol-26 entry it always read, its far marker just after the despawn as before, and its own protocol's dropped-tick range
(`ConformanceProtocolCompatibilityTests.AProtocol31ClientIsSentBytesItCanRead`, replaced when 33 moved the window by `AProtocol32ClientIsSentBytesItCanRead`). Workers match exactly. The window is 31..32:
`MinProtocolVersion` moves to 31 (N-1, D1), so clients of 30 are refused, which the protocol-30 recording proves
(`ARecordedProtocol30ClientIsRefusedWithTheGatewaysRange`). The protocol-31 recording replays as N-1 through a frozen protocol-31 decoder
(`Fixtures/Protocol31GatewayDecoder.cs`, the protocol-30 reader with its literals raised, which also reads `FarEntities` and `OwnerState` in
full so that a field of 32 fails instead of being skipped), and `protocol-32-handshake.json` was recorded for the next bump. With the window
at 31 the rate check of `ProtocolCompatibility.MinClientProtocol` narrows nothing: every client a gateway admits honours the rate.

33 is additive: client requests (`[ClientRequestRpc]`, FND-50, `docs/client-requests.md`). Three new message ids and no change to any existing message: `ClientRequest` (54, client to gateway), `ClientRequestRouted` (55, gateway to worker, or worker to worker when the entity has moved) and `ClientRequestReply` (56, worker or gateway to client). A client of 32 never sends 54 and is never sent 56, so it is sent exactly the bytes it was and nothing is gated on the negotiated version (`HelloMsg.ClientRequestVersion` names the first protocol that has them). Workers and gateways match exactly. The window is 32..33: `MinProtocolVersion` moves to 32 (N-1, D1), so clients of 31 are refused, which the protocol-31 recording proves (`ARecordedProtocol31ClientIsRefusedWithTheGatewaysRange`). The protocol-32 recording replays as N-1 through a frozen protocol-32 decoder (`Fixtures/Protocol32GatewayDecoder.cs`, which reads far classes and `FarPoses` and fails on anything after them), `AProtocol32ClientIsSentBytesItCanRead` checks that a client of 32 is sent none of messages 54 to 56 while a client of 33 sends a request, and `protocol-33-handshake.json` was recorded for the next bump.

34 is additive: per-entity chunk interest (`NetworkIdentity.SetChunkInterest`). One new message id and no change to any existing message: `ClientChunkInterest` (57, client to gateway), the chunk grids a client's pawn, or a carrier it rides in, needs no chunks of now, so the gateway sends that client no window of their rows. A client of 33 never sends it, and a gateway sends no client anything new, so a client of 33 is sent exactly the bytes it was and nothing is gated on the negotiated version (`HelloMsg.ChunkInterestVersion` names the first protocol that has it). Workers and gateways match exactly. The same change adds an optional `group` argument to the control-plane op `EnsureRuntimeContainer` and to a hosted grid's setting, and claims on the orchestrator's shared-cache HTTP endpoint; none of them is on this wire, and the control plane has no protocol number of its own (its processes run one build, which their `Hello` already checks). The window is 33..34: `MinProtocolVersion` moves to 33 (N-1, D1), so clients of 32 are refused, which the protocol-32 recording proves (`ARecordedProtocol32ClientIsRefusedWithTheGatewaysRange`). The protocol-33 recording replays as N-1 through a frozen protocol-33 decoder (`Fixtures/Protocol33GatewayDecoder.cs`, the protocol-32 reader that also reads `ClientRequestReply` in full and fails on anything after it), `AProtocol33ClientIsSentBytesItCanRead` checks what a client of 33 is sent while a client of 34 opts out of a grid and back in, and `protocol-34-handshake.json` was recorded for the next bump.

## Bumping the protocol

1. Raise `HelloMsg.ProtocolVersion` to the new number and set `HelloMsg.MinProtocolVersion` to the previous one
   (before 1.0 you may set it to the new one instead, closing the window; see `docs/compatibility-policy.md` D1).
   `ConformanceProtocolCompatibilityTests.TheWindowIsOneVersionWideAtMost` fails if the window is ever wider than
   one version.
2. Keep every change inside the window additive: a new message id, or a trailing optional field read with
   `Remaining > 0` and written only when the session's negotiated version is new enough. A field that moves or
   disappears is not additive, and needs the older client refused instead — which means leaving
   `MinProtocolVersion` equal to `ProtocolVersion` for that release and saying so in the changelog.
3. Record a fresh replay fixture with
   `dotnet test --filter FullyQualifiedName~RecordTheHandshakeFixture` and commit
   `Services~/Nebula.Services.Tests/Fixtures/protocol-<N>-handshake.json`. Record it with the build that speaks
   the version being recorded: the point of the file is that the bytes come from a different build from the one
   replaying them.
4. Add a row to the table above, and the window to the release's changelog entry.
