using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
#if NEBULA_SERVICE
using Nebula.ServicePrimitives;
#else
using UnityEngine;
#endif

namespace Nebula
{
    /// <summary>
    /// The control plane as one JSON document, and one control-plane write as one JSON object. This is the wire
    /// format between <see cref="RemoteControlPlane"/> (workers, gateways) and <see cref="ControlPlaneHost"/> (the
    /// orchestrator), and the format the host stores through <see cref="IControlPlaneStorage"/>.
    /// <para>
    /// Snapshot: <c>{"version":N,"now":unixMs,"workers":[...],"leases":[...],"gateways":[...],"settings":{...}}</c>.
    /// Write: <c>{"op":"RegisterWorker","workerId":"w1",...}</c>; a request carries a list of them under
    /// <c>"ops"</c>, applied in order. Times are Unix milliseconds; vectors are <c>[x, y, z]</c>.
    /// </para>
    /// </summary>
    public static class ControlPlaneJson
    {
        // ---------------------------------------------------------------------------------------- snapshot

        /// <summary>Everything a subscriber needs, as plain lists (see <see cref="Parse"/>).</summary>
        public sealed class Snapshot
        {
            public long Version;
            public DateTime Now;
            /// <summary>The <see cref="IControlPlane.DocumentId"/> value, or an empty string when the JSON omits it.</summary>
            public string DocumentId = "";
            public List<WorkerInfo> Workers = new List<WorkerInfo>();
            public List<LeaseInfo> Leases = new List<LeaseInfo>();
            public List<GatewayInfo> Gateways = new List<GatewayInfo>();
            public Dictionary<string, string> Settings = new Dictionary<string, string>();
            /// <summary>Activated simulation scopes (<see cref="ScopeInfo"/>). Empty for a document written before scope activation.</summary>
            public List<ScopeInfo> Scopes = new List<ScopeInfo>();
        }

        public static string Write(long version, DateTime now, IReadOnlyList<WorkerInfo> workers, IReadOnlyList<LeaseInfo> leases, IReadOnlyList<GatewayInfo> gateways, IReadOnlyDictionary<string, string> settings, IReadOnlyList<ScopeInfo> scopes = null, string documentId = null)
        {
            var sb = new StringBuilder(4096);
            var w = new JsonWriter(sb);
            w.BeginObject();
            w.Prop("version", version);
            if (!string.IsNullOrEmpty(documentId)) w.Prop("document", documentId);
            w.Prop("now", ToUnixMs(now));
            w.Key("workers");
            w.BeginArray();
            for (int i = 0; i < workers.Count; i++)
            {
                var x = workers[i];
                w.BeginObject();
                w.Prop("workerId", x.WorkerId ?? "");
                w.Prop("workerIndex", x.WorkerIndex);
                w.Prop("address", x.Address ?? "");
                w.Prop("port", (int)x.Port);
                w.Prop("status", x.Status ?? "");
                w.Prop("lastHeartbeat", ToUnixMs(x.LastHeartbeat));
                w.Prop("tickCount", x.TickCount);
                w.Key("tickMs"); Num(w, x.TickMs);
                w.Prop("entityCount", x.EntityCount);
                w.Prop("authoritativeCount", x.AuthoritativeCount);
                w.Prop("ghostCount", x.GhostCount);
                w.Prop("playerCount", x.PlayerCount);
                w.Prop("botCount", x.BotCount);
                w.Prop("serverDrivenCount", x.ServerDrivenCount);
                w.Prop("hasGlobalEntities", x.HasGlobalEntities);
                if (x.HasFarEntities) w.Prop("hasFarEntities", true);
                w.Key("oldestDirtySeconds"); Num(w, x.OldestDirtySeconds);
                w.Prop("residentBytes", (long)x.ResidentBytes);
                w.Prop("nativeAllocatedBytes", (long)x.NativeAllocatedBytes);
                w.Prop("nativeReservedBytes", (long)x.NativeReservedBytes);
                w.Prop("managedBytes", (long)x.ManagedBytes);
                w.Prop("gcCount", (long)x.GcCount);
                w.Key("frameAvgMs"); Num(w, x.FrameAvgMs);
                w.Key("frameP90Ms"); Num(w, x.FrameP90Ms);
                w.Key("frameMaxMs"); Num(w, x.FrameMaxMs);
                w.Prop("frameSections", x.FrameSections ?? "");
                w.Prop("profileSections", x.ProfileSections ?? "");
                w.EndObject();
            }
            w.EndArray();
            w.Key("leases");
            w.BeginArray();
            for (int i = 0; i < leases.Count; i++)
            {
                var l = leases[i];
                w.BeginObject();
                w.Prop("containerId", l.ContainerId ?? "");
                w.Prop("workerId", l.WorkerId ?? "");
                w.Prop("epoch", l.Epoch);
                w.Prop("state", l.State ?? "");
                w.Prop("updatedAt", ToUnixMs(l.UpdatedAt));
                w.Prop("hasBounds", l.HasBounds);
                if (l.Instance != null) w.Prop("instance", InstanceContainerInfo.Encode(l.Instance));
                if (l.HasBounds)
                {
                    // The centre in double: a root far from the origin must come back exactly (docs/container-tree.md D5).
                    w.Key("center"); Vec(w, l.Center);
                    w.Key("size"); Vec(w, l.BoundsSize);
                    if (!string.IsNullOrEmpty(l.ParentId)) w.Prop("parent", l.ParentId);
                }
                if (l.Authority != ContainerAuthority.Auto) w.Prop("authority", AuthorityName(l.Authority));
                if (l.OwnPhysicsFrame) w.Prop("frame", true);
                if (l.FrameInterest != FrameInterestMode.WithCarrier) w.Prop("interest", (long)l.FrameInterest);
                if (l.FrameApproachMargin > 0f) { w.Key("approach"); Num(w, l.FrameApproachMargin); }
                // The hint travels beside the lease in its compact string form, so a row costs a handful of bytes
                // when nothing was hinted and stays readable in the stored document when something was.
                if (l.HasHint) w.Prop("hint", l.Hint.ToString());
                // The capacity reading (docs/capacity-admission.md), written only once the orchestrator has one, so
                // a row costs nothing on a mesh with no cost telemetry and an older reader is unaffected.
                if (l.HasCapacity)
                {
                    w.Key("saturation"); Num(w, l.Saturation);
                    w.Prop("dominant", ContainerCost.NameOf(l.Dominant));
                    w.Prop("atCapacity", l.AtCapacity);
                    if (l.SaturationCause != SaturationCause.None) w.Prop("cause", SaturationReport.NameOf(l.SaturationCause));
                }
                w.EndObject();
            }
            w.EndArray();
            w.Key("gateways");
            w.BeginArray();
            for (int i = 0; i < gateways.Count; i++)
            {
                var g = gateways[i];
                w.BeginObject();
                w.Prop("gatewayId", g.GatewayId ?? "");
                w.Prop("address", g.Address ?? "");
                w.Prop("port", (int)g.Port);
                w.Prop("lastHeartbeat", ToUnixMs(g.LastHeartbeat));
                w.Prop("incarnation", (long)g.Incarnation);
                w.Prop("drainRequested", g.DrainRequested);
                WriteGatewayStats(w, g.Stats);
                w.EndObject();
            }
            w.EndArray();
            w.Key("settings");
            w.BeginObject();
            if (settings != null)
            {
                foreach (var kv in settings) w.Prop(kv.Key, kv.Value ?? "");
            }
            w.EndObject();
            // Scopes are written only when there are any, so a mesh that never activates one produces the same
            // document it did before (and an older reader that ignores the key is unaffected either way).
            if (scopes != null && scopes.Count > 0)
            {
                w.Key("scopes");
                w.BeginArray();
                for (int i = 0; i < scopes.Count; i++) ScopeJson.WriteScope(w, scopes[i]);
                w.EndArray();
            }
            w.EndObject();
            return sb.ToString();
        }

        /// <summary>Read a snapshot written by <see cref="Write"/>. Throws <see cref="FormatException"/> on malformed input.</summary>
        public static Snapshot Parse(string json)
        {
            if (!PersistenceJson.TryParseObject(json, out var root, out string error)) throw new FormatException(error);
            var s = new Snapshot
            {
                Version = (long)Num(root, "version"),
                Now = FromUnixMs(Num(root, "now")),
                DocumentId = Str(root, "document") ?? "",
            };
            if (root.TryGetValue("workers", out var workers) && workers is List<object> wl)
            {
                foreach (var item in wl)
                {
                    if (!(item is Dictionary<string, object> o)) continue;
                    s.Workers.Add(new WorkerInfo
                    {
                        WorkerId = Str(o, "workerId"),
                        WorkerIndex = (uint)Num(o, "workerIndex"),
                        Address = Str(o, "address"),
                        Port = (ushort)Num(o, "port"),
                        Status = Str(o, "status"),
                        LastHeartbeat = FromUnixMs(Num(o, "lastHeartbeat")),
                        TickCount = (ulong)Num(o, "tickCount"),
                        TickMs = (float)Num(o, "tickMs"),
                        EntityCount = (uint)Num(o, "entityCount"),
                        AuthoritativeCount = (uint)Num(o, "authoritativeCount"),
                        GhostCount = (uint)Num(o, "ghostCount"),
                        PlayerCount = (uint)Num(o, "playerCount"),
                        BotCount = (uint)Num(o, "botCount"),
                        ServerDrivenCount = (uint)Num(o, "serverDrivenCount"),
                        HasGlobalEntities = Bool(o, "hasGlobalEntities"),
                        HasFarEntities = Bool(o, "hasFarEntities"),
                        OldestDirtySeconds = (float)Num(o, "oldestDirtySeconds"),
                        ResidentBytes = (ulong)Num(o, "residentBytes"),
                        NativeAllocatedBytes = (ulong)Num(o, "nativeAllocatedBytes"),
                        NativeReservedBytes = (ulong)Num(o, "nativeReservedBytes"),
                        ManagedBytes = (ulong)Num(o, "managedBytes"),
                        GcCount = (uint)Num(o, "gcCount"),
                        FrameAvgMs = (float)Num(o, "frameAvgMs"),
                        FrameP90Ms = (float)Num(o, "frameP90Ms"),
                        FrameMaxMs = (float)Num(o, "frameMaxMs"),
                        FrameSections = Str(o, "frameSections") ?? "",
                        ProfileSections = Str(o, "profileSections") ?? "",
                    });
                }
            }
            if (root.TryGetValue("leases", out var leases) && leases is List<object> ll)
            {
                foreach (var item in ll)
                {
                    if (!(item is Dictionary<string, object> o)) continue;
                    var l = new LeaseInfo
                    {
                        ContainerId = Str(o, "containerId"),
                        WorkerId = Str(o, "workerId"),
                        Epoch = (ulong)Num(o, "epoch"),
                        State = Str(o, "state"),
                        UpdatedAt = FromUnixMs(Num(o, "updatedAt")),
                        HasBounds = Bool(o, "hasBounds"),
                        Instance = InstanceContainerInfo.Decode(Str(o, "instance")),
                    };
                    if (l.HasBounds)
                    {
                        l.Center = Vec3D(o, "center");
                        l.BoundsSize = Vec(o, "size");
                        l.ParentId = Str(o, "parent") ?? "";
                    }
                    l.Authority = AuthorityOf(Str(o, "authority"));
                    l.OwnPhysicsFrame = Bool(o, "frame");
                    l.FrameInterest = (FrameInterestMode)(byte)Num(o, "interest");
                    l.FrameApproachMargin = (float)Num(o, "approach");
                    string hint = Str(o, "hint");
                    if (!string.IsNullOrEmpty(hint)) { l.HasHint = true; l.Hint = ContainerHint.Parse(hint); }
                    string dominant = Str(o, "dominant");
                    if (!string.IsNullOrEmpty(dominant))
                    {
                        l.HasCapacity = true;
                        l.Saturation = (float)Num(o, "saturation");
                        l.Dominant = ContainerCost.ComponentOf(dominant);
                        l.AtCapacity = Bool(o, "atCapacity");
                        l.SaturationCause = CauseOf(Str(o, "cause"));
                    }
                    s.Leases.Add(l);
                }
            }
            if (root.TryGetValue("gateways", out var gateways) && gateways is List<object> gl)
            {
                foreach (var item in gl)
                {
                    if (!(item is Dictionary<string, object> o)) continue;
                    s.Gateways.Add(new GatewayInfo
                    {
                        GatewayId = Str(o, "gatewayId"),
                        Address = Str(o, "address"),
                        Port = (ushort)Num(o, "port"),
                        LastHeartbeat = FromUnixMs(Num(o, "lastHeartbeat")),
                        Incarnation = (uint)Num(o, "incarnation"),
                        DrainRequested = Bool(o, "drainRequested"),
                        Stats = ReadGatewayStats(o),
                    });
                }
            }
            if (root.TryGetValue("settings", out var settings) && settings is Dictionary<string, object> sd)
            {
                foreach (var kv in sd) s.Settings[kv.Key] = PersistenceJson.AsString(kv.Value) ?? "";
            }
            if (root.TryGetValue("scopes", out var scopes) && scopes is List<object> sl)
            {
                foreach (var item in sl)
                    if (item is Dictionary<string, object> o && !string.IsNullOrEmpty(Str(o, "scopeKey"))) s.Scopes.Add(ScopeJson.ReadScope(o));
            }
            return s;
        }

        /// <summary>The gateway's self-report, flat on the row (and on the HeartbeatGateway op) so old and new readers agree on "pendingJoins".</summary>
        public static void WriteGatewayStats(JsonWriter w, in GatewayStats s)
        {
            w.Prop("pendingJoins", (long)s.PendingJoins);
            w.Prop("activeClients", (long)s.ActiveClients);
            w.Prop("joiningClients", (long)s.JoiningClients);
            w.Prop("reconnectingClients", (long)s.ReconnectingClients);
            w.Prop("packetsIn", s.PacketsInPerSecond);
            w.Prop("packetsOut", s.PacketsOutPerSecond);
            w.Prop("bytesIn", s.BytesInPerSecond);
            w.Prop("bytesOut", s.BytesOutPerSecond);
            w.Prop("workerBytesIn", s.WorkerBytesInPerSecond);
            w.Prop("workerBytesOut", s.WorkerBytesOutPerSecond);
            w.Prop("cpu", s.Cpu);
            w.Prop("memoryBytes", (long)s.MemoryBytes);
            w.Prop("loopLagMs", s.LoopLagMs);
            w.Prop("workerConnections", (long)s.WorkerConnections);
            w.Prop("ready", s.Ready);
            w.Prop("draining", s.Draining);
            w.Prop("interestSetAvg", s.InterestSetAvg);
            w.Prop("interestSetMax", (long)s.InterestSetMax);
            w.Prop("cachedEntities", (long)s.CachedEntities);
            w.Prop("subscribedRegions", (long)s.SubscribedRegions);
            w.Prop("workerLinks", (long)s.WorkerLinks);
            w.Prop("workerLinkReasons", s.WorkerLinkReasons ?? "");
            w.Prop("spawnsPerSecond", s.SpawnsPerSecond);
            w.Prop("despawnsPerSecond", s.DespawnsPerSecond);
            w.Prop("interestEvalMsAvg", s.InterestEvalMsAvg);
            w.Prop("interestEvalMsMax", s.InterestEvalMsMax);
            w.Prop("interestEvalsPerSecond", s.InterestEvalsPerSecond);
            w.Prop("bytesPerClientAvg", s.BytesPerClientAvg);
            w.Prop("bytesPerClientMax", s.BytesPerClientMax);
            w.Prop("extensionErrors", (long)s.ExtensionErrors);
        }

        public static GatewayStats ReadGatewayStats(Dictionary<string, object> o) => new GatewayStats
        {
            PendingJoins = (uint)Num(o, "pendingJoins"),
            ActiveClients = (uint)Num(o, "activeClients"),
            JoiningClients = (uint)Num(o, "joiningClients"),
            ReconnectingClients = (uint)Num(o, "reconnectingClients"),
            PacketsInPerSecond = (float)Num(o, "packetsIn"),
            PacketsOutPerSecond = (float)Num(o, "packetsOut"),
            BytesInPerSecond = (float)Num(o, "bytesIn"),
            BytesOutPerSecond = (float)Num(o, "bytesOut"),
            WorkerBytesInPerSecond = (float)Num(o, "workerBytesIn"),
            WorkerBytesOutPerSecond = (float)Num(o, "workerBytesOut"),
            Cpu = (float)Num(o, "cpu"),
            MemoryBytes = (ulong)Num(o, "memoryBytes"),
            LoopLagMs = (float)Num(o, "loopLagMs"),
            WorkerConnections = (uint)Num(o, "workerConnections"),
            Ready = Bool(o, "ready"),
            Draining = Bool(o, "draining"),
            InterestSetAvg = (float)Num(o, "interestSetAvg"),
            InterestSetMax = (uint)Num(o, "interestSetMax"),
            CachedEntities = (uint)Num(o, "cachedEntities"),
            SubscribedRegions = (uint)Num(o, "subscribedRegions"),
            WorkerLinks = (uint)Num(o, "workerLinks"),
            WorkerLinkReasons = Str(o, "workerLinkReasons"),
            SpawnsPerSecond = (float)Num(o, "spawnsPerSecond"),
            DespawnsPerSecond = (float)Num(o, "despawnsPerSecond"),
            InterestEvalMsAvg = (float)Num(o, "interestEvalMsAvg"),
            InterestEvalMsMax = (float)Num(o, "interestEvalMsMax"),
            InterestEvalsPerSecond = (float)Num(o, "interestEvalsPerSecond"),
            BytesPerClientAvg = (float)Num(o, "bytesPerClientAvg"),
            BytesPerClientMax = (float)Num(o, "bytesPerClientMax"),
            ExtensionErrors = (uint)Num(o, "extensionErrors"),
        };

        // ---------------------------------------------------------------------------------------- writes

        /// <summary>Names of the writes, as they travel on the wire.</summary>
        public const string RegisterWorker = "RegisterWorker", HeartbeatWorker = "HeartbeatWorker", UnregisterWorker = "UnregisterWorker",
            RegisterGateway = "RegisterGateway", HeartbeatGateway = "HeartbeatGateway", UnregisterGateway = "UnregisterGateway", SetGatewayDraining = "SetGatewayDraining",
            HeartbeatOrchestrator = "HeartbeatOrchestrator", SetSetting = "SetSetting",
            EnsureContainer = "EnsureContainer", EnsureRuntimeContainer = "EnsureRuntimeContainer", TouchContainer = "TouchContainer",
            AssignContainer = "AssignContainer", PinContainer = "PinContainer", SetLeaseState = "SetLeaseState",
            ReleaseContainer = "ReleaseContainer", RemoveContainer = "RemoveContainer", ResetControlPlane = "ResetControlPlane",
            SetContainerHint = "SetContainerHint", SetContainerCapacity = "SetContainerCapacity",
            ActivateScope = "ActivateScope", RemoveScope = "RemoveScope",
            SetScopeState = "SetScopeState", AckScopePart = "AckScopePart";

        /// <summary>Builds one write object. Call <see cref="Op"/> then the <c>Arg</c> overloads, then <see cref="End"/>.</summary>
        public sealed class OpWriter
        {
            private readonly StringBuilder _sb = new StringBuilder(256);
            private JsonWriter _w;
            /// <summary>A fresh writer per object: the previous one still thinks a comma is due after its closing brace.</summary>
            public OpWriter Op(string name) { _sb.Clear(); _w = new JsonWriter(_sb); _w.BeginObject(); _w.Prop("op", name); return this; }
            public OpWriter Arg(string name, string value) { _w.Prop(name, value ?? ""); return this; }
            public OpWriter Arg(string name, long value) { _w.Prop(name, value); return this; }
            public OpWriter Arg(string name, ulong value) { _w.Prop(name, value); return this; }
            public OpWriter Arg(string name, uint value) { _w.Prop(name, value); return this; }
            public OpWriter Arg(string name, bool value) { _w.Prop(name, value); return this; }
            public OpWriter Arg(string name, float value) { _w.Key(name); Num(_w, value); return this; }
            public OpWriter Arg(string name, Vector3 value) { _w.Key(name); Vec(_w, value); return this; }
            public OpWriter Arg(string name, Double3 value) { _w.Key(name); Vec(_w, value); return this; }
            public string End() { _w.EndObject(); return _sb.ToString(); }
        }

        /// <summary>Wrap a batch of writes in the request body <see cref="ControlPlaneHost"/> reads.</summary>
        public static string WriteBatch(IReadOnlyList<string> ops)
        {
            var sb = new StringBuilder(64 + ops.Count * 128);
            sb.Append("{\"ops\":[");
            for (int i = 0; i < ops.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(ops[i]);
            }
            sb.Append("]}");
            return sb.ToString();
        }

        /// <summary>
        /// Apply every write in <paramref name="body"/> (<c>{"ops":[...]}</c>) to <paramref name="target"/>, in order.
        /// Returns null, or the reason the body was rejected (nothing is applied then).
        /// </summary>
        public static string ApplyBatch(string body, IControlPlane target)
        {
            if (!PersistenceJson.TryParseObject(body, out var root, out string error)) return error;
            if (!root.TryGetValue("ops", out var opsValue) || !(opsValue is List<object> ops)) return "the body must be {\"ops\": [...]}";
            var parsed = new List<Dictionary<string, object>>(ops.Count);
            foreach (var item in ops)
            {
                if (!(item is Dictionary<string, object> o) || !o.ContainsKey("op")) return "every op must be an object with an \"op\" name";
                parsed.Add(o);
            }
            foreach (var o in parsed)
            {
                string reason = Apply(o, target);
                if (reason != null) return reason;
            }
            return null;
        }

        private static string Apply(Dictionary<string, object> o, IControlPlane cp)
        {
            string op = Str(o, "op");
            switch (op)
            {
                case RegisterWorker: cp.RegisterWorker(Str(o, "workerId"), (uint)Num(o, "workerIndex"), Str(o, "address"), (ushort)Num(o, "port")); return null;
                case HeartbeatWorker:
                {
                    var stats = new WorkerStats
                    {
                        TickCount = (ulong)Num(o, "tickCount"),
                        TickMs = (float)Num(o, "tickMs"),
                        EntityCount = (uint)Num(o, "entityCount"),
                        AuthoritativeCount = (uint)Num(o, "authoritativeCount"),
                        GhostCount = (uint)Num(o, "ghostCount"),
                        PlayerCount = (uint)Num(o, "playerCount"),
                        BotCount = (uint)Num(o, "botCount"),
                        ServerDrivenCount = (uint)Num(o, "serverDrivenCount"),
                        HasGlobalEntities = Bool(o, "hasGlobalEntities"),
                        HasFarEntities = Bool(o, "hasFarEntities"),
                        OldestDirtySeconds = (float)Num(o, "oldestDirtySeconds"),
                        ResidentBytes = (ulong)Num(o, "residentBytes"),
                        NativeAllocatedBytes = (ulong)Num(o, "nativeAllocatedBytes"),
                        NativeReservedBytes = (ulong)Num(o, "nativeReservedBytes"),
                        ManagedBytes = (ulong)Num(o, "managedBytes"),
                        GcCount = (uint)Num(o, "gcCount"),
                        FrameAvgMs = (float)Num(o, "frameAvgMs"),
                        FrameP90Ms = (float)Num(o, "frameP90Ms"),
                        FrameMaxMs = (float)Num(o, "frameMaxMs"),
                        FrameSections = Str(o, "frameSections") ?? "",
                        ProfileSections = Str(o, "profileSections") ?? "",
                    };
                    cp.HeartbeatWorker(Str(o, "workerId"), Str(o, "status"), stats);
                    return null;
                }
                case UnregisterWorker: cp.UnregisterWorker(Str(o, "workerId")); return null;
                case RegisterGateway: cp.RegisterGateway(Str(o, "gatewayId"), Str(o, "address"), (ushort)Num(o, "port"), (uint)Num(o, "incarnation")); return null;
                case HeartbeatGateway: cp.HeartbeatGateway(Str(o, "gatewayId"), ReadGatewayStats(o)); return null;
                case UnregisterGateway: cp.UnregisterGateway(Str(o, "gatewayId")); return null;
                case SetGatewayDraining: cp.SetGatewayDraining(Str(o, "gatewayId"), Bool(o, "draining")); return null;
                case HeartbeatOrchestrator: cp.HeartbeatOrchestrator(Str(o, "orchestratorId"), (uint)Num(o, "desiredWorkers")); return null;
                case SetSetting: cp.SetSetting(Str(o, "key"), Str(o, "value")); return null;
                case EnsureContainer: cp.EnsureContainer(Str(o, "containerId"), AuthorityOf(Str(o, "authority")), Bool(o, "frame"), (FrameInterestMode)(byte)Num(o, "interest"), (float)Num(o, "approach")); return null;
                case EnsureRuntimeContainer: cp.EnsureRuntimeContainer(Str(o, "containerId"), PlacementOf(o), Str(o, "workerId"), InstanceContainerInfo.Decode(Str(o, "instance"))); return null;
                case TouchContainer: cp.TouchContainer(Str(o, "containerId")); return null;
                case AssignContainer: cp.AssignContainer(Str(o, "containerId"), Str(o, "workerId")); return null;
                case PinContainer: cp.PinContainer(Str(o, "containerId"), Str(o, "workerId")); return null;
                case SetLeaseState: cp.SetLeaseState(Str(o, "containerId"), Str(o, "state")); return null;
                case SetContainerHint: cp.SetContainerHint(Str(o, "containerId"), ContainerHint.Parse(Str(o, "hint"))); return null;
                case SetContainerCapacity: cp.SetContainerCapacity(Str(o, "containerId"), (float)Num(o, "saturation"), ContainerCost.ComponentOf(Str(o, "dominant")), Bool(o, "atCapacity"), CauseOf(Str(o, "cause"))); return null;
                case ReleaseContainer: cp.ReleaseContainer(Str(o, "containerId")); return null;
                case RemoveContainer: cp.RemoveContainer(Str(o, "containerId")); return null;
                case ActivateScope:
                {
                    cp.ActivateScope(new ScopeActivationRequest
                    {
                        ScopeKey = Str(o, "scopeKey"),
                        Definition = ScopeJson.ReadDefinition(Str(o, "definition")),
                        PreferredWorkerId = Str(o, "workerId"),
                        Requester = Str(o, "requester"),
                    });
                    return null;
                }
                case SetScopeState: cp.SetScopeState(Str(o, "scopeKey"), Str(o, "state")); return null;
                case AckScopePart: cp.AckScopePart(Str(o, "scopeKey"), Str(o, "containerId"), Str(o, "phase"), (int)Num(o, "count"), Str(o, "workerId")); return null;
                case RemoveScope: cp.RemoveScope(Str(o, "scopeKey")); return null;
                case ResetControlPlane: cp.ResetControlPlane(); return null;
                default: return $"unknown control-plane op '{op}'";
            }
        }

        // ---------------------------------------------------------------------------------------- helpers

        /// <summary>The saturation cause a wire name (<see cref="SaturationReport.NameOf"/>) stands for; anything unknown reads as none.</summary>
        public static SaturationCause CauseOf(string name)
        {
            switch (name)
            {
                case "no-boundary": return SaturationCause.NoBoundary;
                case "cohesion-group": return SaturationCause.CohesionGroup;
                case "affinity-group": return SaturationCause.AffinityGroup;
                case "held": return SaturationCause.Held;
                case "dedicated": return SaturationCause.Dedicated;
                default: return SaturationCause.None;
            }
        }

        private static readonly DateTime Epoch1970 = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static long ToUnixMs(DateTime t)
        {
            if (t == default) return 0;
            return (long)(t.ToUniversalTime() - Epoch1970).TotalMilliseconds;
        }

        public static DateTime FromUnixMs(double ms) => Epoch1970.AddMilliseconds(ms);

        /// <summary>A float at full precision (<see cref="JsonWriter.Value(double)"/> rounds to three decimals).</summary>
        public static void Num(JsonWriter w, float f)
        {
            if (float.IsNaN(f) || float.IsInfinity(f)) w.Raw("null");
            else w.Raw(f.ToString("R", CultureInfo.InvariantCulture));
        }

        public static void Vec(JsonWriter w, Vector3 v)
        {
            w.BeginArray();
            Num(w, v.x); Num(w, v.y); Num(w, v.z);
            w.EndArray();
        }

        /// <summary>A double at full precision.</summary>
        public static void Num(JsonWriter w, double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) w.Raw("null");
            else w.Raw(d.ToString("R", CultureInfo.InvariantCulture));
        }

        public static void Vec(JsonWriter w, Double3 v)
        {
            w.BeginArray();
            Num(w, v.X); Num(w, v.Y); Num(w, v.Z);
            w.EndArray();
        }

        public static Double3 Vec3D(Dictionary<string, object> o, string key)
        {
            if (o != null && o.TryGetValue(key, out var v) && PersistenceJson.TryNumbers(v, 3, out var n)) return new Double3(n[0], n[1], n[2]);
            return Double3.Zero;
        }

        /// <summary>The wire name of an authority mode ("leased", "inherited"; "" for auto).</summary>
        public static string AuthorityName(ContainerAuthority a) => a == ContainerAuthority.Leased ? "leased" : a == ContainerAuthority.Inherited ? "inherited" : "";

        public static ContainerAuthority AuthorityOf(string name) => name == "leased" ? ContainerAuthority.Leased : name == "inherited" ? ContainerAuthority.Inherited : ContainerAuthority.Auto;

        /// <summary>The placement an <c>EnsureRuntimeContainer</c> op carries (an op written before placements existed reads as a root).</summary>
        public static ContainerPlacement PlacementOf(Dictionary<string, object> o) => new ContainerPlacement
        {
            ParentId = Str(o, "parent") ?? "",
            Center = Vec3D(o, "center"),
            Size = Vec(o, "size"),
            Authority = AuthorityOf(Str(o, "authority")),
            OwnPhysicsFrame = Bool(o, "frame"),
            FrameInterest = (FrameInterestMode)(byte)Num(o, "interest"),
            FrameApproachMargin = (float)Num(o, "approach"),
            AffinityGroup = Str(o, "group") ?? "",
        };

        /// <summary>Write a placement as the arguments of an <c>EnsureRuntimeContainer</c> op.</summary>
        public static OpWriter Placement(OpWriter op, in ContainerPlacement p)
        {
            op.Arg("center", p.Center).Arg("size", p.Size);
            if (!p.IsRoot) op.Arg("parent", p.ParentId);
            if (p.Authority != ContainerAuthority.Auto) op.Arg("authority", AuthorityName(p.Authority));
            if (p.OwnPhysicsFrame) op.Arg("frame", true);
            if (p.FrameInterest != FrameInterestMode.WithCarrier) op.Arg("interest", (long)p.FrameInterest);
            if (p.FrameApproachMargin > 0f) op.Arg("approach", p.FrameApproachMargin);
            // Written only when set, so an op without a group is byte for byte what it was; an orchestrator that predates the
            // argument ignores it and leases the row to the worker that asked, as before.
            if (!string.IsNullOrEmpty(p.AffinityGroup)) op.Arg("group", p.AffinityGroup);
            return op;
        }

        /// <summary>
        /// Writes a worker's <c>name=ms name=ms</c> profile string (see <see cref="WorkerStats.ProfileSections"/>) as a
        /// JSON object of numbers, so <c>/api/state</c> readers get a map; an empty or missing string writes <c>{}</c>.
        /// </summary>
        public static void SectionsObject(JsonWriter w, string key, string compact)
        {
            w.Key(key);
            w.BeginObject();
            if (!string.IsNullOrEmpty(compact))
            {
                foreach (var pair in compact.Split(' '))
                {
                    int eq = pair.LastIndexOf('=');
                    if (eq <= 0) continue;
                    if (double.TryParse(pair.Substring(eq + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double ms)) w.Prop(pair.Substring(0, eq), ms);
                }
            }
            w.EndObject();
        }

        public static string Str(Dictionary<string, object> o, string key) => PersistenceJson.GetString(o, key);

        public static double Num(Dictionary<string, object> o, string key)
        {
            if (o == null || !o.TryGetValue(key, out var v) || v == null) return 0;
            if (v is double d) return d;
            if (v is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double p)) return p;
            if (v is bool b) return b ? 1 : 0;
            return 0;
        }

        public static bool Bool(Dictionary<string, object> o, string key)
        {
            if (o == null || !o.TryGetValue(key, out var v) || v == null) return false;
            if (v is bool b) return b;
            if (v is double d) return d != 0;
            if (v is string s) return s == "true" || s == "1";
            return false;
        }

        public static Vector3 Vec(Dictionary<string, object> o, string key)
        {
            if (o != null && o.TryGetValue(key, out var v) && PersistenceJson.TryNumbers(v, 3, out var n)) return new Vector3((float)n[0], (float)n[1], (float)n[2]);
            return Vector3.zero;
        }
    }
}
