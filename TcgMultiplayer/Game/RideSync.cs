using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace TcgMultiplayer.Game
{
    /// <summary>
    /// The carnival rides, turning together.
    ///
    /// Each window ran its own Ferris wheel, Tilt-a-Whirl, Raceway and so on
    /// from the moment it loaded, at its own frame rate, so a friend riding the
    /// Ferris wheel sat in a gondola at the top on their screen and hung in the
    /// air beside one at the bottom on yours.
    ///
    /// The rides are turned by a mix of FSM rotate actions and small scripts
    /// that nudge their pieces a little every frame, so there is no single
    /// angle to share. Instead the host watches every piece under the rides
    /// and notes the ones that move; a few times a second it sends those
    /// pieces' local poses. Everyone else lays them in every frame, carried
    /// forward at the speed the last two packets showed, so the wheel keeps
    /// turning smoothly between packets instead of stepping.
    ///
    /// Pieces are named by path with a "#n" for same-named siblings (the
    /// Ferris wheel has 24 gondolas called gondel_color1), hashed. Both ends
    /// load the same scene, so the hashes agree without a manifest.
    /// </summary>
    internal sealed class RideSync
    {
        public const string CarnivalPath = "OUTSIDE Starts OFF/CARNIE Starts OFF ------";
        public const float SendEvery = 0.2f;
        private const float RescanEvery = 4f;
        private const int PerPacket = 34;          // 32 bytes each, under an unreliable packet
        private const int MaxParts = 400;

        private sealed class Part
        {
            public uint Id;
            public Transform T;
            public string Group;
            public Vector3 LastPos; public Quaternion LastRot;     // host: at the last scan
            // guest: the last two poses the host sent, and when they arrived
            public Vector3 P0, P1; public Quaternion R0, R1; public float T0, T1;
            public bool Live;       // guest side: following someone else's poses
            public bool Moving;     // seen moving here: worth sending when we drive it
            /// <summary>A NavMesh-driven body (the bumper cars' AI cars): ours is held still while the host's drives it.</summary>
            public Rigidbody Body; public Behaviour Agent; public bool Held, WasKinematic;
        }

        private static void SetAgentDriving(Behaviour agent, bool drives)
        {
            if (agent == null) return;
            try
            {
                var t = agent.GetType();
                var up = t.GetProperty("updatePosition"); if (up != null) up.SetValue(agent, drives, null);
                var ur = t.GetProperty("updateRotation"); if (ur != null) ur.SetValue(agent, drives, null);
            }
            catch { }
        }

        private readonly Dictionary<uint, Part> _parts = new Dictionary<uint, Part>();
        private readonly Dictionary<Transform, Part> _byTransform = new Dictionary<Transform, Part>();
        private readonly List<Part> _moving = new List<Part>();
        private readonly Dictionary<string, uint> _groupIds = new Dictionary<string, uint>();
        private readonly Dictionary<uint, string> _groupNames = new Dictionary<uint, string>();

        /// <summary>
        /// Who drives a ride: whoever has its booth (they are on it, and their
        /// own copy runs the ride they paid for), otherwise the host. Asked of
        /// the machine list by normalised name, because a ride's booth
        /// (RIDE_TOWEROFPOWER_07) and its moving frame (plattform_TOWEROFPOWER)
        /// are siblings, not parent and child.
        /// </summary>
        public Func<string, bool> IDrive;

        /// <summary>"RIDE_FERRISWHEEL_01" and "plattform_FERRIS WHEEL" both come out as "FERRISWHEEL".</summary>
        public static string GroupOf(string topName)
        {
            var n = topName;
            if (n.StartsWith("plattform_", StringComparison.Ordinal)) n = n.Substring(10);
            else if (n.StartsWith("RIDE_", StringComparison.Ordinal)) n = n.Substring(5);
            var sb = new StringBuilder();
            foreach (var c in n) if (char.IsLetter(c)) sb.Append(char.ToUpperInvariant(c));
            return sb.ToString();
        }

        private uint GroupId(string g)
        {
            uint id;
            if (_groupIds.TryGetValue(g, out id)) return id;
            id = NetId.Hash("ride:" + g);
            _groupIds[g] = id; _groupNames[id] = g;
            return id;
        }
        private readonly List<byte[]> _out = new List<byte[]>();
        private readonly HashSet<uint> _unknownIds = new HashSet<uint>();
        public string NameOf(uint id) { Part p; return _parts.TryGetValue(id, out p) && p.T != null ? Key(p.T) : "?"; }
        private float _nextScanAt, _nextSendAt;
        private bool _scannedOnce, _said;
        public int Sent, Applied, Unknown, Ignored, LastBytes;

        private static bool IsRidePiece(Transform top)
        {
            var n = top.name;
            return n.StartsWith("plattform_", StringComparison.Ordinal) || n.StartsWith("RIDE_", StringComparison.Ordinal);
        }

        /// <summary>Path with "#n" for the n-th sibling of the same name.</summary>
        private static string Key(Transform t)
        {
            var sb = new StringBuilder();
            while (t != null)
            {
                string seg = t.name;
                var p = t.parent;
                if (p != null)
                {
                    int n = 0;
                    for (int i = 0; i < p.childCount; i++)
                    {
                        var c = p.GetChild(i);
                        if (c == t) break;
                        if (c.name == t.name) n++;
                    }
                    if (n > 0) seg += "#" + n;
                }
                sb.Insert(0, seg);
                if (p != null) sb.Insert(0, '/');
                t = p;
            }
            return sb.ToString();
        }

        /// <summary>
        /// Things outside the carnival that are ridden the same way: the
        /// player is parented onto them and they move under the rider. The
        /// bike is the one that matters. It isn't a machine (no card reader,
        /// no lease), so nothing else streamed it, and anyone watching saw the
        /// rider float down the road with the bike still parked at the shed.
        /// Its own body is included; whoever rides it sends it.
        /// </summary>
        public static readonly string[][] Ridden =
        {
            new[] { "PLAYER_Vehicles/BIKE/BIKE_Vehicle", "BIKE", "bodies" },
            // The bad bots: the host's are the real ones (see BotSync).
            new[] { BotSync.RootPath, BotSync.Group, "" },
            // Traffic: the host's cars and the bus are the real ones. They
            // run along splines on their own, so each screen had its own rush
            // hour and the bus your buddy was waiting for was somewhere else.
            // Only the body itself: wheels and lights keep turning locally.
            new[] { "OUTSIDE Starts OFF/BUS_AI", "TRAFFIC", "top" },
            new[] { "FORKLIFT_AI_Forkpath UFO", "TRAFFIC", "top" },
            new[] { "FORKLIFT_AI_Forkpath", "TRAFFIC", "top" },
            new[] { "GARBAGETRUCK_AI_Buspath", "TRAFFIC", "top" },
            new[] { "HATCH_GHETTO_AI_Buspath", "TRAFFIC", "top" },
            new[] { "HATCH_HIP_AI_Traffic01", "TRAFFIC", "top" },
            new[] { "POLICE_AI_Traffic", "TRAFFIC", "top" },
            new[] { "STAKETRUCK_AI_Traffic01", "TRAFFIC", "top" },
            new[] { "STAKETRUCK_AI_Buspath", "TRAFFIC", "top" },
            new[] { "SEMI02 ONLY_AI_Buspath", "TRAFFIC", "top" },
            new[] { "SEMI ONLY_AI_Buspath", "TRAFFIC", "top" },
            new[] { "SEMI ONLY_AI_Traffic01", "TRAFFIC", "top" },
            new[] { "HOTROD_YELLOW_AI_Traffic01", "TRAFFIC", "top" },
            new[] { "HOTROD_BLUE_AI_Buspath", "TRAFFIC", "top" },
            new[] { "LAMBO_AI_Traffic01", "TRAFFIC", "top" },
            // The robot crowds that wander outside Jerry's, the OEB and the carnival.
            new[] { "JERRYS_OUTSIDE/ROBO_ALL CROWD_JERRYS", "CROWD", "" },
            new[] { CarnivalPath + "/ROBO_ALL CROWD", "CROWD", "" },
            new[] { "OUTSIDE Starts OFF/OEB_OUTSIDE/ROBO_ALL CROWD_OEB", "CROWD", "" },
        };

        private void Scan(float now)
        {
            _nextScanAt = now + RescanEvery;
            for (int i = 0; i < Ridden.Length; i++)
            {
                var go = GameObject.Find(Ridden[i][0]);
                if (go == null || !go.activeInHierarchy) continue;
                GroupId(Ridden[i][1]);
                string mode = Ridden[i][2];
                bool bodies = mode == "bodies" || mode == "top";
                Walk(go.transform, Ridden[i][1], bodies, mode != "top");
                Part top;
                if (bodies && _byTransform.TryGetValue(go.transform, out top) && !top.Moving) { top.Moving = true; _moving.Add(top); }
            }
            var carnival = GameObject.Find(CarnivalPath);
            if (carnival == null) return;
            var root = carnival.transform;
            for (int i = 0; i < root.childCount; i++)
            {
                var top = root.GetChild(i);
                if (!IsRidePiece(top) || !top.gameObject.activeInHierarchy) continue;
                var g = GroupOf(top.name);
                GroupId(g);
                Walk(top, g, false, true);
            }
            if (_scannedOnce && !_said && _moving.Count > 0)
            {
                _said = true;
                Plugin.Log("Rides: " + _moving.Count + " moving pieces under the carnival rides; sending them " + (1f / SendEvery) + " times a second.");
            }
            _scannedOnce = true;
        }

        private void Walk(Transform t, string group, bool bodies, bool deep)
        {
            if (_parts.Count >= MaxParts * 8) return;
            if (t.name == "PLAYER" || t.name.StartsWith("TCGMP_", StringComparison.Ordinal)) return;
            // Bodies are the physics stream's, except the AI cars that wander
            // the bumper car floor on their own: nobody owns those, so they
            // were in different places on every screen.
            var rb = t.GetComponent<Rigidbody>();
            Behaviour agent = null;
            if (rb != null)
            {
                agent = t.GetComponent("NavMeshAgent") as Behaviour;
                if (agent == null && !bodies) return;
            }

            Part part;
            if (!_byTransform.TryGetValue(t, out part))
            {
                uint id = NetId.Hash(Key(t));
                if (!_parts.TryGetValue(id, out part))
                {
                    part = new Part { Id = id, T = t, Group = group, LastPos = t.localPosition, LastRot = t.localRotation, Body = rb, Agent = agent };
                    _parts[id] = part;
                    _unknownIds.Remove(id);
                }
                else { part.T = t; part.Body = rb; part.Agent = agent; }
                _byTransform[t] = part;
            }
            else if (!part.Moving && _moving.Count < MaxParts)
            {
                // Every window watches for movement, not only the host's:
                // whoever is driving a ride sends it, and a ride only moves
                // here while we drive it or it idles on its own.
                if ((t.localPosition - part.LastPos).sqrMagnitude > 1e-6f || Quaternion.Angle(t.localRotation, part.LastRot) > 0.01f)
                {
                    part.Moving = true;
                    _moving.Add(part);
                }
                part.LastPos = t.localPosition; part.LastRot = t.localRotation;
            }

            if (deep) for (int i = 0; i < t.childCount; i++) Walk(t.GetChild(i), group, bodies, true);
        }

        /// <summary>
        /// Is this inside something we stream ourselves? The bus carries a
        /// card reader, and whoever uses it streams "their vehicle" as if they
        /// were driving: the host was being handed back its own bus a moment
        /// late, every packet, while its spline kept pushing it on.
        /// </summary>
        public bool InsideWhatWeDrive(Transform t)
        {
            if (IDrive == null) return false;
            for (var p = t; p != null; p = p.parent)
            {
                Part part;
                if (_byTransform.TryGetValue(p, out part) && part.Body != null && IDrive(part.Group)) return true;
            }
            return false;
        }

        /// <summary>Everyone: packets for the rides we drive (empty when it isn't time).</summary>
        public List<byte[]> Tick(float now)
        {
            _out.Clear();
            if (now >= _nextScanAt) Scan(now);
            if (now < _nextSendAt || _moving.Count == 0 || IDrive == null) return _out;
            _nextSendAt = now + SendEvery;

            _byGroup.Clear();
            foreach (var p in _moving)
            {
                if (p.T == null || p.Live) continue;      // someone else's ride, as far as we know
                bool drive;
                if (!_drives.TryGetValue(p.Group, out drive)) { drive = IDrive(p.Group); _drives[p.Group] = drive; }
                if (!drive) continue;
                List<Part> l;
                if (!_byGroup.TryGetValue(p.Group, out l)) { l = new List<Part>(); _byGroup[p.Group] = l; }
                l.Add(p);
            }
            _drives.Clear();

            foreach (var kv in _byGroup)
            {
                var list = kv.Value;
                for (int start = 0; start < list.Count; start += PerPacket)
                {
                    int n = Math.Min(PerPacket, list.Count - start);
                    using (var ms = new MemoryStream(8 + n * 32))
                    using (var w = new BinaryWriter(ms))
                    {
                        w.Write(GroupId(kv.Key));
                        w.Write((byte)n);
                        for (int i = 0; i < n; i++)
                        {
                            var p = list[start + i];
                            var lp = p.T.localPosition; var lr = p.T.localRotation;
                            w.Write(p.Id);
                            w.Write(lp.x); w.Write(lp.y); w.Write(lp.z);
                            w.Write(lr.x); w.Write(lr.y); w.Write(lr.z); w.Write(lr.w);
                        }
                        var bytes = ms.ToArray();
                        LastBytes = bytes.Length;
                        _out.Add(bytes);
                    }
                }
            }
            if (_out.Count > 0) Sent++;
            return _out;
        }

        private readonly Dictionary<string, List<Part>> _byGroup = new Dictionary<string, List<Part>>();
        private readonly Dictionary<string, bool> _drives = new Dictionary<string, bool>();
        private readonly Dictionary<string, bool> _lateDrives = new Dictionary<string, bool>();

        /// <summary>Guest: note the host's poses; LateTick lays them in.</summary>
        public void Apply(byte[] data, float now)
        {
            if (now >= _nextScanAt) Scan(now);
            try
            {
                using (var r = new BinaryReader(new MemoryStream(data)))
                {
                    uint gid = r.ReadUInt32();
                    string g;
                    // Ours to drive: the sender hasn't heard yet, ignore it.
                    if (IDrive != null && _groupNames.TryGetValue(gid, out g) && IDrive(g)) { Ignored++; return; }
                    int n = r.ReadByte();
                    for (int i = 0; i < n; i++)
                    {
                        uint id = r.ReadUInt32();
                        var p = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                        var q = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                        Part part;
                        if (!_parts.TryGetValue(id, out part) || part.T == null) { Unknown++; if (_unknownIds.Count < 64) _unknownIds.Add(id); continue; }
                        if (!part.Live) { part.P0 = p; part.R0 = q; part.T0 = now - SendEvery; part.Live = true; }
                        else { part.P0 = part.P1; part.R0 = part.R1; part.T0 = part.T1; }
                        part.P1 = p; part.R1 = q; part.T1 = now;
                        Applied++;
                    }
                }
            }
            catch (Exception e) { if (Applied < 3) Plugin.Warn("Rides: couldn't read the host's ride poses: " + e.Message); }
        }

        /// <summary>Guest, every frame after the rides' own Update: the host's pose, carried forward.</summary>
        public void LateTick(float now)
        {
            if (_parts.Count == 0) return;
            _lateDrives.Clear();
            foreach (var part in _parts.Values)
            {
                if (!part.Live || part.T == null) continue;
                float age = now - part.T1;
                bool mine;
                if (!_lateDrives.TryGetValue(part.Group, out mine)) { mine = IDrive != null && IDrive(part.Group); _lateDrives[part.Group] = mine; }
                // Stopped sending, or it's ours now (we just got on): let ours run.
                if (age > 2f || mine)
                {
                    part.Live = false;
                    if (part.Held) { part.Held = false; if (part.Body != null) part.Body.isKinematic = part.WasKinematic; SetAgentDriving(part.Agent, true); }
                    continue;
                }
                if (part.Body != null && !part.Held)
                {
                    part.Held = true;
                    part.WasKinematic = part.Body.isKinematic;
                    part.Body.isKinematic = true;
                    SetAgentDriving(part.Agent, false);
                }
                float span = Mathf.Max(0.05f, part.T1 - part.T0);
                float k = 1f + Mathf.Min(age, 0.6f) / span;
                part.T.localPosition = Vector3.LerpUnclamped(part.P0, part.P1, k);
                part.T.localRotation = Quaternion.SlerpUnclamped(part.R0, part.R1, k);
            }
        }

        private string MovingNames()
        {
            if (_moving.Count == 0 && _unknownIds.Count == 0) return "";
            var sb = new StringBuilder(" | moving:");
            foreach (var p in _moving) sb.Append(' ').Append(p.Id.ToString("x8")).Append('=').Append(p.T != null ? p.T.name : "?");
            if (_unknownIds.Count > 0) { sb.Append(" | unknown:"); foreach (var u in _unknownIds) sb.Append(' ').Append(u.ToString("x8")); }
            return sb.ToString();
        }

        public string Report()
        {
            int live = 0;
            foreach (var p in _parts.Values) if (p.Live) live++;
            return "ride pieces known " + _parts.Count + ", groups " + _groupIds.Count + ", ignored " + Ignored + ", moving " + _moving.Count + ", live here " + live + ", sent " + Sent + ", applied " + Applied + ", unknown " + Unknown + ", last packet " + LastBytes + " bytes" + (_unknownIds.Count > 0 ? ", unknown ids " + _unknownIds.Count : "") + MovingNames();
        }
    }
}
