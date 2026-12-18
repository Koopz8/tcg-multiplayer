using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HutongGames.PlayMaker;
using UnityEngine;

namespace TcgMultiplayer.Game
{
    /// <summary>
    /// One gang of bad bots for everyone, run by the host.
    ///
    /// Each window ran its own three bots, and each set only ever went after
    /// that window's own player. So your buddy could be getting shot by a bot
    /// that, on your screen, was across town chasing nobody.
    ///
    /// Now the host's bots are the real ones. They go after whoever is
    /// nearest, guests included: every place the bot's brain says "the
    /// player" is pointed at a target of the bot's own, and the host keeps
    /// that on the closest person. Their positions travel with the ride
    /// stream (group BADBOTS). A guest's copies keep their guns and switch
    /// on the same parts the host's do, but their brains are off, so each
    /// bot is in one place doing one thing. A bot aiming at you on the host
    /// is aiming at you on your screen too, and the rubber band it fires
    /// there is the one that hits you.
    /// </summary>
    internal sealed class BotSync
    {
        public const string RootPath = "BAD BOTS";
        public const string Group = "BADBOTS";
        public const float SendEvery = 0.25f;
        public const float StaleAfter = 3f;

        private sealed class Bot
        {
            public uint Id;
            public Transform T;
            public PlayMakerFSM Brain;
            public FsmGameObject Target;
            public int Rewired, Reapplied;
            public float RecheckAt;
            public Transform Chasing;
            public bool Muted;
            public float LastRecv = -1f;
            public uint LastMask = uint.MaxValue;
        }

        private static BotSync _live;
        private readonly Dictionary<PlayMakerFSM, Bot> _byBrain = new Dictionary<PlayMakerFSM, Bot>();
        private readonly Dictionary<uint, float> _hostSawAt = new Dictionary<uint, float>();
        public Action<byte[]> SendToHost;
        public int Forwarded, ForwardsTaken, ForwardsDropped, Swallowed;

        /// <summary>
        /// Things a player does TO a bot. On a guest these land on a brain
        /// that is switched off, so shooting a bot did nothing on your screen
        /// and nothing on the host's either. Now they're sent to the host's
        /// bot, which reacts for everyone.
        /// </summary>
        private static readonly HashSet<string> Interactions = new HashSet<string>(StringComparer.Ordinal)
        {
            "MINION SHOT", "FREEZE ROBO GRABBED", "Physics Mode ROBOs",
        };

        public void ApplyPatches(HarmonyLib.Harmony harmony)
        {
            _live = this;
            var pe = HarmonyLib.AccessTools.Method(typeof(Fsm), "ProcessEvent", new[] { typeof(FsmEvent), typeof(FsmEventData) });
            if (pe == null) { Plugin.Warn("Bots: Fsm.ProcessEvent not found, guests can't hit bots."); return; }
            harmony.Patch(pe, prefix: new HarmonyLib.HarmonyMethod(typeof(BotSync).GetMethod(nameof(OnEvent), BindingFlags.NonPublic | BindingFlags.Static)));
        }

        private static bool OnEvent(Fsm __instance, FsmEvent fsmEvent)
        {
            var live = _live;
            if (live == null || __instance == null || fsmEvent == null || live._byBrain.Count == 0) return true;
            var owner = __instance.Owner as PlayMakerFSM;
            Bot b;
            if (owner == null || !live._byBrain.TryGetValue(owner, out b)) return true;
            var name = fsmEvent.Name;
            if (!b.Muted)
            {
                // Host: remember our own hits, so a guest's copy of the same
                // hit (their screen ran the same shot) isn't counted twice.
                if (name != null && Interactions.Contains(name)) live._hostSawAt[b.Id] = Time.realtimeSinceStartup;
                return true;
            }
            // Guest: the brain is the host's. Pass on what a player did to
            // it, swallow everything else.
            if (name != null && Interactions.Contains(name) && live.SendToHost != null)
            {
                using (var ms = new MemoryStream(32))
                using (var w = new BinaryWriter(ms))
                {
                    w.Write((byte)2); w.Write(b.Id); w.Write(name);
                    live.SendToHost(ms.ToArray());
                }
                if (live.Forwarded++ < 20) Plugin.Log("Bots: " + b.T.name + " got " + name + " here; telling the host.");
            }
            else live.Swallowed++;
            return false;
        }

        private readonly List<Bot> _bots = new List<Bot>();
        private readonly Dictionary<uint, Bot> _byId = new Dictionary<uint, Bot>();
        private float _nextFindAt, _nextSendAt;
        private bool _said;

        public Func<IEnumerable<Transform>> RemoteBodies;
        public Func<Transform> LocalPlayer;
        public Func<Transform, string> NameOfBody;
        public int Sent, Applied, Retargets;

        private void Find(float now)
        {
            _nextFindAt = now + 5f;
            var root = GameObject.Find(RootPath);
            if (root == null) return;
            for (int i = 0; i < root.transform.childCount; i++)
            {
                var t = root.transform.GetChild(i);
                if (t.GetComponent("NavMeshAgent") == null) continue;
                uint id = NetId.Hash(RootPath + "/" + t.name);
                if (_byId.ContainsKey(id)) { _byId[id].T = t; continue; }
                PlayMakerFSM brain = null;
                foreach (var f in t.GetComponents<PlayMakerFSM>()) if (f != null && f.FsmName == "FSM") { brain = f; break; }
                if (brain == null) continue;
                var b = new Bot { Id = id, T = t, Brain = brain };
                _bots.Add(b); _byId[id] = b; _byBrain[brain] = b;
            }
            if (!_said && _bots.Count > 0)
            {
                _said = true;
                Plugin.Log("Bots: " + _bots.Count + " bad bots found (" + string.Join(", ", _bots.ConvertAll(x => x.T.name).ToArray()) + ").");
            }
        }

        /// <summary>
        /// Point every "the player" in a bot's brain at a target of its own.
        /// The brain reads the global PLAYER POS, which is always this
        /// window's own player, and changing that global would move every
        /// camera and trigger in the game that reads it too.
        /// </summary>
        private static int Rewire(Bot b)
        {
            if (b.Target == null)
            {
                var global = FsmVariables.GlobalVariables.FindFsmGameObject("PLAYER POS");
                b.Target = new FsmGameObject("TCGMP Bot Target") { Value = global != null ? global.Value : null };
            }
            int n = 0;
            FsmState[] states;
            try { states = b.Brain.FsmStates; } catch { return 0; }
            foreach (var st in states)
            {
                // Never LoadActions here: it builds the state's actions afresh
                // from the saved data, which is exactly what undoes this.
                FsmStateAction[] acts;
                try { acts = st.Actions; } catch { continue; }
                if (acts == null || acts.Length == 0) continue;
                if (acts == null) continue;
                foreach (var a in acts)
                {
                    if (a == null) continue;
                    foreach (var f in a.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (f.FieldType != typeof(FsmGameObject)) continue;
                        var v = f.GetValue(a) as FsmGameObject;
                        if (v == null || !v.UseVariable || v.Name != "PLAYER POS") continue;
                        f.SetValue(a, b.Target);
                        n++;
                    }
                }
            }
            return n;
        }

        /// <summary>Host: aim each bot at the nearest person, and say what's switched on.</summary>
        public byte[] TickHost(float now)
        {
            if (now >= _nextFindAt) Find(now);
            if (_bots.Count == 0) return null;
            var me = LocalPlayer != null ? LocalPlayer() : null;
            foreach (var b in _bots)
            {
                if (b.T == null) continue;
                if (b.Muted) Unmute(b, "we're the host");
                // Again every few seconds: anything that reloads a state's
                // actions (our own test console does) puts "the player" back.
                if (b.Rewired == 0 || now >= b.RecheckAt)
                {
                    b.RecheckAt = now + 3f;
                    int n = Rewire(b);
                    if (n > 0)
                    {
                        if (b.Rewired <= 0) Plugin.Log("Bots: " + b.T.name + " now picks its own target (" + n + " places in its brain).");
                        else if (b.Reapplied++ < 5) Plugin.Log("Bots: " + b.T.name + "'s brain was reloaded; pointed " + n + " places back at its own target.");
                        b.Rewired = n;
                    }
                    else if (b.Rewired == 0) b.Rewired = -1;
                }
                if (b.Target == null) continue;

                Transform best = me; float bestD = me != null ? (me.position - b.T.position).sqrMagnitude : float.MaxValue;
                if (RemoteBodies != null)
                    foreach (var r in RemoteBodies())
                    {
                        if (r == null || !r.gameObject.activeInHierarchy) continue;
                        float d = (r.position - b.T.position).sqrMagnitude;
                        if (d < bestD) { bestD = d; best = r; }
                    }
                // Only switch for someone clearly closer. Two people standing
                // together are each "nearest" every other frame, and a bot
                // that changes its mind thirty times a second never gets
                // anywhere.
                bool keep = b.Chasing != null && b.Chasing.gameObject.activeInHierarchy && best != b.Chasing
                            && bestD > (b.Chasing.position - b.T.position).sqrMagnitude * 0.64f;
                if (best != null && best != b.Chasing && !keep)
                {
                    b.Chasing = best;
                    b.Target.Value = best.gameObject;
                    if (Retargets++ < 40)
                        Plugin.Log("Bots: " + b.T.name + " goes after " + (best == me ? "you" : (NameOfBody != null ? NameOfBody(best) : best.name))
                                   + " (" + Mathf.Sqrt(bestD).ToString("0") + " m).");
                }
            }

            if (now < _nextSendAt) return null;
            _nextSendAt = now + SendEvery;
            using (var ms = new MemoryStream(8 + _bots.Count * 8))
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)1);
                w.Write((byte)_bots.Count);
                foreach (var b in _bots)
                {
                    w.Write(b.Id);
                    w.Write(b.T != null ? ActiveMask(b.T) : 0u);
                }
                Sent++;
                return ms.ToArray();
            }
        }

        private static uint ActiveMask(Transform t)
        {
            uint m = 0;
            int n = Math.Min(32, t.childCount);
            for (int i = 0; i < n; i++) if (t.GetChild(i).gameObject.activeSelf) m |= 1u << i;
            return m;
        }

        /// <summary>Host: a guest hit one of our bots.</summary>
        public void ApplyFromGuest(byte[] data, float now)
        {
            if (now >= _nextFindAt) Find(now);
            try
            {
                using (var r = new BinaryReader(new MemoryStream(data)))
                {
                    if (r.ReadByte() != 2) return;
                    uint id = r.ReadUInt32(); string evt = r.ReadString();
                    Bot b;
                    if (!Interactions.Contains(evt) || !_byId.TryGetValue(id, out b) || b.Brain == null) return;
                    float at;
                    if (_hostSawAt.TryGetValue(id, out at) && now - at < 1.5f) { ForwardsDropped++; return; }
                    _hostSawAt[id] = now;
                    ForwardsTaken++;
                    Plugin.Log("Bots: a guest gave " + b.T.name + " " + evt + ".");
                    b.Brain.SendEvent(evt);
                }
            }
            catch (Exception e) { Plugin.Warn("Bots: couldn't read a guest's hit: " + e.Message); }
        }

        /// <summary>Guest: the host's bots are the real ones.</summary>
        public void Apply(byte[] data, float now)
        {
            if (now >= _nextFindAt) Find(now);
            try
            {
                using (var r = new BinaryReader(new MemoryStream(data)))
                {
                    if (r.ReadByte() != 1) return;
                    int n = r.ReadByte();
                    for (int i = 0; i < n; i++)
                    {
                        uint id = r.ReadUInt32(); uint mask = r.ReadUInt32();
                        Bot b;
                        if (!_byId.TryGetValue(id, out b) || b.T == null) continue;
                        b.LastRecv = now;
                        if (!b.Muted) Mute(b);
                        if (mask != b.LastMask)
                        {
                            b.LastMask = mask;
                            int c = Math.Min(32, b.T.childCount);
                            for (int k = 0; k < c; k++)
                            {
                                var go = b.T.GetChild(k).gameObject;
                                bool on = (mask & (1u << k)) != 0;
                                if (go.activeSelf != on) go.SetActive(on);
                            }
                        }
                        Applied++;
                    }
                }
            }
            catch (Exception e) { if (Applied < 3) Plugin.Warn("Bots: couldn't read the host's bots: " + e.Message); }
        }

        /// <summary>Guest: if the host goes quiet, our own bots wake back up.</summary>
        public void TickGuest(float now)
        {
            foreach (var b in _bots)
                if (b.Muted && now - b.LastRecv > StaleAfter) Unmute(b, "the host stopped sending them");
        }

        private static void Mute(Bot b)
        {
            b.Muted = true;
            if (b.Brain != null) b.Brain.enabled = false;
            Plugin.Log("Bots: " + b.T.name + " follows the host's bot now.");
        }

        private static void Unmute(Bot b, string why)
        {
            b.Muted = false;
            if (b.Brain != null) b.Brain.enabled = true;
            Plugin.Log("Bots: " + b.T.name + " runs on its own again (" + why + ").");
        }

        public void ReleaseAll() { foreach (var b in _bots) if (b.Muted) Unmute(b, "session over"); }

        public string Report()
        {
            var sb = new System.Text.StringBuilder("bots " + _bots.Count + " sent " + Sent + " applied " + Applied + " retargets " + Retargets
                + " forwarded " + Forwarded + " taken " + ForwardsTaken + " dropped " + ForwardsDropped + " swallowed " + Swallowed);
            foreach (var b in _bots)
            {
                if (b.T == null) continue;
                sb.Append(" | ").Append(b.T.name).Append(b.Muted ? " (host's)" : "").Append(" @").Append(b.Brain != null ? b.Brain.ActiveStateName : "?")
                  .Append(" pos ").Append(b.T.position.ToString("F1"))
                  .Append(b.Chasing != null ? " chasing " + b.Chasing.name : "");
            }
            return sb.ToString();
        }
    }
}
