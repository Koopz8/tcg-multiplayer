using System;
using System.Collections.Generic;
using HarmonyLib;
using HutongGames.PlayMaker;
using Steamworks;
using TcgMultiplayer.Net;
using UnityEngine;

namespace TcgMultiplayer.Game
{
    /// <summary>
    /// Machine occupancy and spectating.
    ///
    /// Two jobs, and the first is a prerequisite for the second:
    ///
    /// 1. OWNERSHIP. The host is authoritative. When you insert your card, we ask
    ///    the host to grant the machine; only on the grant does play proceed.
    ///    Everyone else gets the game's own "FREEZE MACHINE" event on that
    ///    cabinet, so it visibly refuses their card. Two players grabbing the same
    ///    machine in the same instant cannot both win.
    ///
    /// 2. SPECTATING. The owner mirrors every non-system FSM event fired inside
    ///    the machine's subtree; spectators replay them on their own copy of the
    ///    same FSMs. Events rather than states, because a PlayMaker graph fed the
    ///    same events walks the same path — and because the M0 trace showed a
    ///    machine's whole round is a couple of dozen events, not a stream.
    ///
    /// Divergence is still possible where a graph rolls dice locally
    /// (ActionRandomPrizeSelection is the obvious one). That's the known limit of
    /// event mirroring and where per-machine adapters will eventually earn their
    /// keep — but it costs nothing to find out empirically which machines drift.
    /// </summary>
    internal sealed class MachineDirector
    {
        private static MachineDirector _live;   // Harmony patches are static; this is the bridge

        private readonly Session _session;
        private readonly MachineRegistry _registry = new MachineRegistry();
        public IEnumerable<Machine> AllMachines { get { return _registry.All; } }
        public readonly WalletGuard Wallet = new WalletGuard();
        public readonly Rehearsal Rehearse = new Rehearsal();
        public readonly PhysicsReplicator Physics = new PhysicsReplicator();
        public readonly ScreenReplicator Screen = new ScreenReplicator();
        public readonly UnsentMovers Unsent = new UnsentMovers();
        public readonly WatchReport Watch = new WatchReport();
        public readonly LooseItems Items = new LooseItems();

        /// <summary>Vehicles: the world pose of whatever is being driven.</summary>
        public readonly MoverReplicator Movers = new MoverReplicator();

        /// <summary>The local player's seat in someone else's vehicle, if any.</summary>
        public readonly RideAlong Ride = new RideAlong();

        /// <summary>Set by Plugin. The avatar side owns the rig; seating needs to move it.</summary>
        public Func<PlayerRig> RigSource;

        private readonly List<ulong> _evacuated = new List<ulong>();

        // Riding detection: who is carrying the player, worked out from motion
        // rather than from any FSM state name. See RideDetect.
        private readonly Dictionary<uint, int> _rideConfidence = new Dictionary<uint, int>();
        private readonly Dictionary<uint, Vector3> _lastRootPos = new Dictionary<uint, Vector3>();
        private readonly List<uint> _rideScratch = new List<uint>();
        private Vector3 _lastPlayerPos;
        private bool _havePlayerPos;
        private float _nextRideSampleAt;

        /// <summary>The thing currently carrying the local player, or 0.</summary>
        public uint RidingMachine { get; private set; }

        // Set while we're replaying a mirrored event, so it isn't re-broadcast.
        private static bool _applying;

        private float _nextRebuildAt;
        private float _lastRebuildAt = -999f;
        private int _pendingFsmCount = -1;

        /// <summary>Never walk the whole FSM list more often than this.</summary>
        private const float MinRebuildInterval = 8f;
        private bool _dirty = true;
        private float _nextWalletAt;
        private int _lastCoins = int.MinValue, _lastTickets = int.MinValue;
        private float _nextScanCheckAt;
        private int _lastFsmListCount = -1;

        public int MachineCount { get { return _registry.Count; } }
        public bool TryGetMachine(uint id, out Machine m) { return _registry.TryGet(id, out m); }
        public IEnumerable<Machine> Machines { get { return _registry.All; } }
        public bool Enabled = true;
        public int MirroredEventsSent, MirroredEventsApplied;

        /// <summary>Machine we currently believe we own, 0 if none.</summary>
        public uint MyMachine;

        public MachineDirector(Session session)
        {
            _session = session;
            _session.OnMachineClaim += OnClaimRequest;
            _session.OnMachineOwner += OnOwnerAnnounced;
            _session.OnMachineEvent += OnMirroredEvent;
            Physics.Report = Watch;
            Screen.Report = Watch;
            Screen.Movers = Unsent;
            Physics.UnderOtherCabinet = (mine, t) =>
            {
                foreach (var o in _registry.All)
                    if (o != null && o.Id != mine.Id && o.Play != null && t.IsChildOf(o.Play)) return true;
                return false;
            };
            _session.OnMachinePhysics += OnPhysics;
            _session.OnMachineScreen += OnScreen;
            _session.OnLooseItem += (from, payload) => Items.Receive(from.m_SteamID, payload);
            _session.OnPeerGone += peer => Items.ForgetPeer(peer.m_SteamID);
            Items.Send = (reliable, payload) => _session.SendLooseItem(payload, reliable);
            _session.OnObjectState += OnObjectState;
            _session.OnSeatRequest += OnSeatRequest;
            _session.OnSeatGrant += OnSeatGrant;
            _session.OnPeerGone += OnPeerGone;
            _live = this;
        }

        // --------------------------------------------------------------- setup

        public void ApplyPatches(HarmonyLib.Harmony harmony)
        {
            var processEvent = AccessTools.Method(typeof(Fsm), "ProcessEvent",
                new[] { typeof(FsmEvent), typeof(FsmEventData) });
            if (processEvent == null)
            {
                Plugin.Warn("Fsm.ProcessEvent not found — machine mirroring disabled.");
                CompatCheck.Set("PlayMaker hooks (Fsm.ProcessEvent, FsmState.OnEnter)", false,
                                "PlayMaker version changed");
                return;
            }
            harmony.Patch(processEvent, prefix: new HarmonyMethod(
                typeof(MachineDirector).GetMethod(nameof(OnProcessEvent),
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)));
            harmony.Patch(processEvent, prefix: new HarmonyMethod(
                typeof(MachineDirector).GetMethod(nameof(KeepWatchedUnbatched),
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)));

            // Occupancy is read straight off the game's own lifecycle states rather
            // than from any input of ours: whatever route the player took to put a
            // card in, the controller lands in "Card Inserted".
            var onEnter = AccessTools.Method(typeof(FsmState), "OnEnter", Type.EmptyTypes);
            if (onEnter == null)
            {
                Plugin.Warn("FsmState.OnEnter not found — machine occupancy will not be detected.");
                return;
            }
            harmony.Patch(onEnter, prefix: new HarmonyMethod(
                typeof(MachineDirector).GetMethod(nameof(OnStateEnter),
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)));

            CompatCheck.Set("PlayMaker hooks (Fsm.ProcessEvent, FsmState.OnEnter)", true, null);
        }

        // Which states start and end a lease lives in Occupancy, where it is
        // pure and the rig can hold it to account. It was wrong for months in a
        // way that silently switched spectating off; it deserves a test.

        private static void OnStateEnter(FsmState __instance)
        {
            var live = _live;
            if (live == null || _applying || !live.Enabled || __instance == null) return;

            try
            {
                var fsm = __instance.Fsm;
                if (fsm == null) return;
                var owner = fsm.Owner as PlayMakerFSM;
                if (owner == null) return;

                // Only the machine's own controller decides occupancy.
                string fsmName;
                try { fsmName = owner.FsmName; } catch { return; }
                if (fsmName != MachineRegistry.ControllerFsmName) return;

                var m = live._registry.Lookup(owner);
                if (m == null) return;

                var state = __instance.Name;
                if (Occupancy.IsClaim(state))
                {
                    // Starting a round on a machine somebody else holds. Their
                    // round is what gets drawn here, so ours is muted and the
                    // player sees a cabinet that spawns nothing and does
                    // nothing — which is what it looks like from the inside
                    // when a lease is stuck. Worth saying out loud: a silent
                    // dead machine is indistinguishable from a bug in the game.
                    m.LocallyOccupied = true;
                    live._awaySince = -1f;
                    live._watchStates.Add(m.Id);
                    // A card going in is the opposite of leaving. Without this
                    // a hand-back asked for on the LAST machine (Cuckoo's card
                    // coming out) carried over to the next one and gave Big
                    // Bass back half a second after the card went in.
                    live._leavingSince = -1f;
                    live.RequestClaim(m);
                }

                // A departure state no longer ends the lease by itself, but it
                // is allowed to ASK. Pressing Exit Machine and standing there is
                // the one case neither other rule covers — you haven't walked
                // off and the twelve-second idle timer hasn't run — and it cost
                // somebody a card: they walked up to a cabinet whose last player
                // had finished with it, started a round, and got a dead machine
                // with no nuggets in it. What turns the request into a release
                // is the machine going still, which is evidence rather than a
                // name. See TickHandBack.
                if (Occupancy.LooksLikeLeaving(state) && m.OwnedByMe)
                {
                    live._leavingSince = Time.time;
                    // Getting out of a car leaves you a step from its door,
                    // which is still "aboard" by distance, so the driver never
                    // got out as far as the mod knew and kept the car: the
                    // next person to get in was fighting the last driver's
                    // stream and crept along at walking pace. The game saying
                    // you're out is better evidence than a distance.
                    if (live.RidingMachine == m.Id)
                    {
                        Plugin.Log("Ride: got out of " + m.Label + " (the game says so).");
                        live.RidingMachine = 0;
                        live._rideConfidence.Clear();
                    }
                }

                // And the round is running: whatever asked for a hand-back
                // before this was wrong about it.
                if (Occupancy.IsInRound(state) && m.OwnedByMe && live._leavingSince >= 0f)
                {
                    live._leavingSince = -1f;
                    Plugin.Log("Keeping " + m.Label + " - the round is on, so the hand-back asked for earlier is off.");
                }

                // Ending the lease on a state name has now been wrong twice, in
                // both directions, and each time it silently switched spectating
                // off for the whole round. So it no longer ends on one at all —
                // see TickWalkedAway. What this does instead is write down what
                // the controller actually did, so the next question about it can
                // be answered from a log rather than from a list of names that
                // sound right.
                live.NoteControllerState(m, state);
            }
            catch { }
        }

        // Machines whose controller we are transcribing, and how much of each
        // we have written. Bounded: this is a diagnostic, not a feature, and an
        // unbounded one would fill the log with a coin pusher's idle loop.
        private readonly HashSet<uint> _watchStates = new HashSet<uint>();

        /// <summary>Machines we have said we are not mirroring. Once each is plenty.</summary>
        private readonly HashSet<uint> _mirrorMuted = new HashSet<uint>();

        /// <summary>
        /// What the mute is actually swallowing, by FSM and event, so the
        /// cabinet's screen can be brought back deliberately. The watcher's
        /// screen sits blank while the owner plays because every event into a
        /// spectated machine is muted — the round logic and the score display
        /// live in the same machine. Which FSMs carry the display and which
        /// spawn the coins is the question this answers; it's logged once per
        /// distinct FSM+event, capped, and the counts go out on release.
        /// </summary>
        private readonly Dictionary<string, int> _mutedByFsm = new Dictionary<string, int>();
        private const int MutedLogCap = 60;

        private static bool IsDisplayFsm(string objectName)
        {
            if (string.IsNullOrEmpty(objectName)) return false;
            return objectName == "LIGHTING" || objectName == "Winning Count CNTRLR";
        }
        private readonly Dictionary<uint, int> _stateLines = new Dictionary<uint, int>();
        private const int MaxStateLinesPerMachine = 90;

        private void NoteControllerState(Machine m, string state)
        {
            if (m == null || !_watchStates.Contains(m.Id)) return;

            int n;
            _stateLines.TryGetValue(m.Id, out n);
            if (n >= MaxStateLinesPerMachine) return;
            _stateLines[m.Id] = n + 1;

            Plugin.Log("State: " + m.Label + " -> \"" + state + "\""
                       + (m.OwnedByMe ? " [ours]" : m.Owner != 0 ? " [theirs]" : " [free]")
                       + (Occupancy.LooksLikeLeaving(state) ? "  (leaving - hand back once it's still)" : "")
                       + (Occupancy.IsInRound(state) ? "  (round on)" : "")
                       + (n + 1 == MaxStateLinesPerMachine ? "  (that's enough of these)" : ""));
        }

        public void OnSceneChanged()
        {
            Unsent.End();
            Items.Reset();
            Physics.ReleaseAll(); Screen.ReleaseAll();
            Movers.ReleaseAll();
            Ride.Leave(RigSource != null ? RigSource() : null, "the scene changed");
            _registry.Clear();
            _dirty = true;
            MyMachine = 0;
            _nextRebuildAt = Time.time + 3f;

            // Classification is per-object and the objects are gone. Keeping it
            // would mean a door in the new scene inheriting "is a vehicle" from
            // whatever hashed to the same id in the old one.
            Movers.ForgetClassification();
        }

        public void Tick()
        {
            if (_dirty && Time.time >= _nextRebuildAt)
            {
                _dirty = false;
                _lastFsmListCount = FsmListCount();
                _registry.Rebuild();
            }

            // A one-shot scan after the scene loads misses almost everything.
            // Most of the island starts deactivated ("CARNIE Starts OFF",
            // "OUTSIDE Starts OFF", the arcade interior), and PlayMaker only
            // registers an FSM once its GameObject has actually awoken — so
            // machines appear in FsmList as you walk into them. Watching the list
            // size is a cheap way to notice a new district coming online.
            // ...but the count is noisy in a way the first version didn't allow
            // for. Coin pushers spawn and despawn COIN FSMs in batches — there
            // are 195 of them in the arcade alone — so a busy machine trips a
            // 32-FSM threshold every two seconds, and each trip walks all ~4,500
            // FSMs twice. That is a hitch you can feel, caused entirely by
            // watching for something that hasn't happened.
            //
            // So the count has to settle before it counts: two consecutive
            // samples that agree with each other, and a floor between rebuilds.
            // A district coming online is a step change that stays; coins are
            // churn that doesn't.
            if (RebuildAt > 0f && Time.time >= RebuildAt)
            {
                RebuildAt = 0f;
                _lastRebuildAt = Time.time;
                _registry.Rebuild();
            }
            if (Time.time >= _nextScanCheckAt)
            {
                _nextScanCheckAt = Time.time + 2f;
                int n = FsmListCount();

                if (_lastFsmListCount < 0)
                {
                    _lastFsmListCount = n;
                    _registry.Rebuild();
                    _lastRebuildAt = Time.time;
                }
                else if (Mathf.Abs(n - _lastFsmListCount) > 32)
                {
                    bool settled = Mathf.Abs(n - _pendingFsmCount) <= 32;
                    _pendingFsmCount = n;

                    if (settled && Time.time - _lastRebuildAt >= MinRebuildInterval)
                    {
                        _lastFsmListCount = n;
                        _lastRebuildAt = Time.time;
                        _registry.Rebuild();
                    }
                }
                else _pendingFsmCount = n;
            }

            // Belt and braces: if anything ever leaves a machine owned by the fake
            // rehearsal peer while no rehearsal is running, hand it straight back.
            // A cabinet owned by a peer that does not exist can never be released
            // by the normal path.
            if (!Rehearse.Playing)
            {
                foreach (var m in _registry.All)
                {
                    if (m.Owner != Rehearsal.FakePeerId) continue;
                    Plugin.Warn("Reclaiming " + m.Label + " from a stale rehearsal peer.");
                    Grant(m, 0, null);
                }
            }

            // Only the machine you're actually playing gets its physics streamed,
            // and only while someone is playing it — which is the interest
            // management the plan called for, arrived at for free: one machine is
            // occupied at a time, per player.
            if (MyMachine != 0 && Physics.ShouldSend(Time.time))
            {
                Machine mine;
                if (_registry.TryGet(MyMachine, out mine) && mine.OwnedByMe)
                {
                    var payload = Physics.Pack(mine);
                    if (Physics.SentMovedLastPacket > 0) _lastOwnMotionAt = Time.time;
                    if (payload != null)
                    {
                        // Recorded offline too, so a rehearsal replays the coins.
                        Rehearse.NoteFrame(mine.Id, payload);
                        if (_session.State == SessionState.InLobby && _session.Peers.Count > 0)
                            _session.SendMachinePhysics(mine.Id, payload);
                    }
                }
            }
            Items.TickOwner(_registry.All, RigSource != null ? RigSource() : null, _session.SelfId.m_SteamID);
            Items.Render();

            if (MyMachine != 0)
            {
                Machine mine;
                if (_registry.TryGet(MyMachine, out mine) && mine.OwnedByMe)
                {
                    var screen = Screen.Poll(mine);
                    if (screen != null) _session.SendMachineScreen(mine.Id, screen);
                }
            }

            // Which of the 72 interactables actually travel. Recomputed at a
            // gentle pace rather than once, because most of the island starts
            // deactivated and a vehicle you have never walked near has never
            // been in FsmList to watch.
            var rigNow = RigSource != null ? RigSource() : null;
            Movers.Watch(_registry.All, rigNow != null ? rigNow.Root : null);

            // The vehicle you are driving, in world space. Separate from the
            // rigidbody stream above and sent alongside it: that one carries the
            // wheels relative to the car, this one carries the car.
            uint streamId = RidingMachine != 0 ? RidingMachine : MyMachine;
            if (streamId != 0 && _session.State == SessionState.InLobby
                && _session.Peers.Count > 0 && Movers.ShouldSend(Time.time))
            {
                Machine mine;
                if (_registry.TryGet(streamId, out mine) && mine.OwnedByMe && mine.IsMover)
                    _session.SendObjectState(mine.Id, Movers.Pack(mine));
            }

            // Vehicles first, then the things inside them: the wheels are packed
            // relative to the body, so the body has to be in the right place
            // before they are placed against it.
            DetectRiding();

            Movers.Render(LookupMachine);
            Physics.Render();

            TickRide();
            TickStuckPose(rigNow);
            TickWalkedAway(rigNow);
            TickIdleRelease();
            TickHandBack();

            if (Rehearse.Playing)
            {
                Machine rm;
                if (_registry.TryGet(Rehearse.RecordedMachine, out rm))
                    Rehearse.Tick(rm, ApplyAsRemote, (mm, pay) => Physics.Unpack(mm, pay), () => Wallet.RestoreCount);
                else Rehearse.Stop(null);
            }

            // Scoreboard only — nothing authoritative rides on these numbers, so
            // send on change and otherwise no more than once a second.
            if (_session.State == SessionState.InLobby && Time.time >= _nextWalletAt)
            {
                _nextWalletAt = Time.time + 1f;
                int c = Wallet.Coins, t = Wallet.Tickets;
                if (c != _lastCoins || t != _lastTickets)
                {
                    _lastCoins = c; _lastTickets = t;
                    _session.BroadcastWallet(c, t, Wallet.TicketsThisSession);
                }
            }
        }

        private static int FsmListCount()
        {
            try { return PlayMakerFSM.FsmList.Count; } catch { return -1; }
        }

        /// <summary>
        /// Look again at this time. A vehicle switching on after you buy it
        /// adds ten-odd FSMs, well under the step that counts as a district
        /// loading, so a cart bought mid-session was never a machine: nobody
        /// could claim it, stream it or ride along in it.
        /// </summary>
        public float RebuildAt;
        public Func<Transform, bool> StreamedHere;

        public void RebuildNow()
        {
            _dirty = false;
            _registry.Rebuild();
        }

        // ----------------------------------------------------- ownership (local)

        /// <summary>Called when the local player's card goes into a machine.</summary>
        public void RequestClaim(Machine m)
        {
            if (m == null || !Enabled) return;

            // Never claim something the player is carrying. CONTROLLERS lives
            // under the player rig and moves whenever they do, which made it
            // look like an occupied machine and got it claimed, frozen for
            // everyone else and streamed as a vehicle.
            var rig = RigSource != null ? RigSource() : null;
            if (rig != null && rig.Valid && rig.Root != null && m.Root != null
                && m.Root.IsChildOf(rig.Root))
                return;
            if (m.Owner != 0 && m.Owner != _session.SelfId.m_SteamID)
            {
                // Do NOT freeze here. If the player has already got far enough into
                // the machine to be entering a claim state, freezing traps them —
                // "Machine Is Frozen" is a dead end in the game's own graph, with no
                // way out but UNFREEZE. Refusing the claim is enough; they keep
                // control of their own exit.
                Plugin.Log("Machine " + m.Label + " is in use by "
                           + (m.OwnerName ?? "someone else") + " — not claiming.");
                _refusedAt[m.Id] = Time.time;
                return;
            }

            // One machine at a time. With nothing but distance ending a lease,
            // walking from one cabinet to the next one beside it would otherwise
            // leave you holding both — and the first locked to you for everyone
            // else until you left the building.
            if (MyMachine != 0 && MyMachine != m.Id)
            {
                Machine held;
                if (_registry.TryGet(MyMachine, out held) && held.OwnedByMe
                    && RidingMachine != held.Id && Ride.Riding != held.Id)
                {
                    held.LocallyOccupied = false;
                    Plugin.Log("Giving " + held.Label + " back — you've started on " + m.Label + ".");
                    ReleaseIfMine(held);
                }
            }

            if (_session.State != SessionState.InLobby)
            {
                // Solo: nothing to arbitrate, take it.
                Grant(m, _session.SelfId.m_SteamID, _session.SelfName);
                return;
            }

            if (_session.IsHost) DecideClaim(_session.SelfId, m.Id);
            else _session.SendMachineClaim(m.Id);
        }

        public void ReleaseIfMine(Machine m)
        {
            if (m == null || !m.OwnedByMe) return;
            if (_session.State == SessionState.InLobby)
            {
                if (_session.IsHost) DecideRelease(m.Id);
                else _session.SendMachineClaim(m.Id, release: true);
            }
            else Grant(m, 0, null);
        }

        // ------------------------------------------------------ ownership (host)

        private void OnClaimRequest(CSteamID from, uint machineId, bool release)
        {
            if (!_session.IsHost) return;
            if (release) DecideRelease(machineId);
            else DecideClaim(from, machineId);
        }

        private void DecideClaim(CSteamID who, uint machineId)
        {
            Machine m;
            if (!_registry.TryGet(machineId, out m)) return;

            // First claim wins, arbitrated in one place so it can't double-book.
            if (m.Owner != 0 && m.Owner != who.m_SteamID)
            {
                _session.SendMachineOwner(machineId, m.Owner, m.OwnerName, onlyTo: who);
                return;
            }

            var name = NameOf(who);
            Grant(m, who.m_SteamID, name);
            _session.SendMachineOwner(machineId, who.m_SteamID, name);
        }

        private void DecideRelease(uint machineId)
        {
            Machine m;
            if (!_registry.TryGet(machineId, out m)) return;
            Grant(m, 0, null);
            _session.SendMachineOwner(machineId, 0, null);
        }

        private void OnOwnerAnnounced(uint machineId, ulong owner, string ownerName)
        {
            Machine m;
            if (!_registry.TryGet(machineId, out m)) return;
            Grant(m, owner, ownerName);
        }

        private void Grant(Machine m, ulong owner, string ownerName)
        {
            if (m.Owner != 0 && owner == 0)
                _releasedBy[m.Id] = new KeyValuePair<ulong, float>(m.Owner, Time.time);
            m.Owner = owner;
            m.OwnerName = ownerName;
            m.OwnedByMe = owner != 0 && owner == _session.SelfId.m_SteamID;

            if (m.Id == MyMachine && !m.OwnedByMe) { MyMachine = 0; Unsent.End(); }
            if (m.OwnedByMe)
            {
                if (MyMachine != m.Id) { _lastOwnMotionAt = Time.time; _leavingSince = -1f; _awaySince = -1f; }
                MyMachine = m.Id;
                Physics.ReleaseMachine(m.Id); Screen.Release(m.Id);
                Movers.ReleaseToDrive(m, SittingIn(m));   // we drive it now, nobody streams it to us
            }

            // Seat 0 follows ownership, always. The driver's seat is not
            // something to be requested — it belongs to whoever holds the
            // machine, and that is decided one place up.
            if (m.Seats.Count > 0 || owner != 0) Seating.SetDriver(m.Seats, owner);

            if (owner == 0)
            {
                Unfreeze(m);
                Physics.ReleaseMachine(m.Id); Screen.Release(m.Id);    // local simulation resumes
                _staleSaid.Remove(m.Id);
                Movers.Release(m.Id);

                // Nobody is driving, so nobody is a passenger. Everyone gets put
                // back on their feet rather than left pinned to a parked car.
                Seating.Evacuate(m.Seats, _evacuated);
                m.MySeat = -1;
                if (Ride.Riding == m.Id)
                    Ride.Leave(RigSource != null ? RigSource() : null, "the driver got out", m);

                Plugin.Log("Machine free: " + m.Label);
                ClaimIfStillInside(m);
            }
            else if (!m.OwnedByMe)
            {
                Freeze(m);
                Plugin.Log("Machine " + m.Label + " taken by " + (ownerName ?? owner.ToString()));
            }
            else
            {
                Plugin.Log("Machine " + m.Label + " is yours.");
            }
        }

        private void OnPeerGone(CSteamID who)
        {
            // Never leave a cabinet locked because someone disconnected mid-round.
            foreach (var m in _registry.All)
            {
                if (m.Owner == who.m_SteamID)
                {
                    Grant(m, 0, null);
                    if (_session.IsHost) _session.SendMachineOwner(m.Id, 0, null);
                    continue;
                }

                // A passenger who dropped out mid-drive leaves a seat behind
                // that nothing else will ever free, and with it a car that can
                // never be got into again.
                if (Seating.Release(m.Seats, who.m_SteamID) < 0) continue;
                if (_session.IsHost) _session.SendSeatGrant(m.Id, m.Seats.ToArray());
            }
        }

        // -------------------------------------------------------------- freezing

        private void Freeze(Machine m)
        {
            if (m == null || m.Frozen) return;
            // Two hard rules, both learned the hard way:
            //  - never freeze a machine the local player is standing in, or they
            //    cannot leave it;
            //  - only freeze controllers that actually have the Frozen state
            //    (14 of 72 do) — the rest just swallow the event.
            if (m.LocallyOccupied) return;
            if (!m.SupportsFreeze) return;

            // Third rule, learned from two windows: never freeze a VEHICLE.
            //
            // Freezing exists so a cabinet visibly refuses someone else's card.
            // A vehicle's controller is not just a card reader — it is what the
            // game drives the whole vehicle through, and "Machine Is Frozen" is
            // a dead-end state in that graph. Putting a parked cart into it while
            // another player is standing next to it locked THAT player in place:
            // stuck while the cart sat still, free the moment its owner drove
            // off, stuck again when it stopped. Exactly the pattern reported.
            //
            // Nothing is lost by skipping it. Ownership already refuses the
            // claim, which is the whole point; the freeze was only ever the
            // visible half of that.
            // ...but IsMover on its own was not enough, and the logs said so.
            //
            // A guest learns a thing travels by watching it travel. The freeze
            // lands the instant ownership is announced — which is when the
            // driver puts their card in, not when they pull away. In the two
            // window trace those were 39 seconds apart: the cart was frozen at
            // 09:36:13 with IsMover still false, and only at 09:36:52, when the
            // host finally drove, did anyone work out it was a vehicle. The
            // guard was correct and arrived 39 seconds late, which for the
            // person standing there is the same as not existing.
            //
            // So ask the question that can be answered immediately: is this
            // controller bolted to a body? That is true of every vehicle before
            // it has moved a centimetre, and false of a cabinet bolted to the
            // floor.
            if (m.IsMover || PartOfAMovingBody(m))
            {
                m.IsMover = true;
                Plugin.Log("Not freezing " + m.Label + " — it's mounted on something that moves, "
                           + "and freezing one of those traps whoever is standing near it.");
                return;
            }

            m.Frozen = true;
            SendToController(m, "FREEZE MACHINE");
        }

        /// <summary>
        /// Is this machine's controller mounted on a body, rather than on the
        /// scenery?
        ///
        /// Deliberately physical rather than nominal. A vehicle's card reader
        /// hangs underneath the vehicle's rigidbody — GOLFCART_Vehicle for the
        /// cart — because that is what makes it travel with it. An arcade
        /// cabinet's hangs under a district's static hierarchy, which has no
        /// rigidbody anywhere above it.
        ///
        /// Looking UP matters. Looking down would catch every coin pusher in
        /// the arcade, whose whole point is a tray of loose rigidbodies; those
        /// hang below the machine and say nothing about whether the machine
        /// itself goes anywhere.
        /// </summary>
        private static bool PartOfAMovingBody(Machine m)
        {
            if (m == null || m.Root == null) return false;
            try
            {
                var t = m.Root;
                int guard = 0;
                while (t != null && guard++ < 10)
                {
                    if (t.GetComponent<Rigidbody>() != null) return true;
                    t = t.parent;
                }
            }
            catch { }
            return false;
        }

        private void Unfreeze(Machine m)
        {
            if (m == null || !m.Frozen) return;
            m.Frozen = false;
            SendToController(m, "UNFREEZE MACHINE");
        }

        /// <summary>
        /// Escape hatch. Releases every machine and unfreezes anything we froze —
        /// bound to a hotkey and a button, because being stuck in a cabinet with no
        /// way out is the worst failure this mod can have.
        /// </summary>
        public int ReleaseEverything()
        {
            int n = 0;
            foreach (var m in _registry.All)
            {
                if (m.Frozen) { Unfreeze(m); n++; }
                if (m.Owner != 0)
                {
                    m.Owner = 0; m.OwnerName = null; m.OwnedByMe = false;
                    n++;
                }
                m.LocallyOccupied = false;
                m.MySeat = -1;
                m.Seats.Clear();
            }
            MyMachine = 0;
            Physics.ReleaseAll(); Screen.ReleaseAll();
            Movers.ReleaseAll();

            // The panic key has to get you out of a moving vehicle too. Being
            // stuck as a passenger is exactly the kind of stuck it exists for.
            var panicRig = RigSource != null ? RigSource() : null;
            if (Ride.Riding != 0 || Ride.Pending != 0)
            {
                Machine pm;
                Ride.Leave(panicRig, "panic key",
                           _registry.TryGet(Ride.Riding, out pm) ? pm : null);
                n++;
            }

            // Being stuck in a pose is being stuck. The panic key is where
            // people go when something looks wrong, so it should fix the thing
            // that looks wrong.
            if (panicRig != null && panicRig.ClearCardPose()) n++;
            _cardPoseSince = -1f;

            if (n > 0) Plugin.Log("Released everything (" + n + " changes).");
            return n;
        }

        private void SendToController(Machine m, string evt)
        {
            if (m.Controller == null) return;
            try
            {
                _applying = true;                     // our own nudge isn't gameplay to mirror
                m.Controller.Fsm.Event(evt);
            }
            catch (Exception ex) { Plugin.Warn("Could not send '" + evt + "' to " + m.Label + ": " + ex.Message); }
            finally { _applying = false; }
        }

        // ------------------------------------------------------------- mirroring

        /// <summary>
        /// A machine someone else is playing never packs itself away here.
        ///
        /// At rest a cabinet saves where its objects lie, hides them and draws
        /// one combined mesh instead (BATCHER_n). The game broadcasts
        /// "CoinsAreBatched" whenever its batcher finishes, and every cabinet's
        /// controller answers it from whatever state it's in: INIT, "Save
        /// Objects To Array", "BATCH COINS" to OBJECTS. On a watched claw that
        /// fired a second after the lease began and packed 90 of the 106 balls
        /// we were placing into a switched-off batch. The stand-ins covered
        /// the count, but the watcher's own balls were gone from the cabinet.
        /// That was "the balls vanish".
        ///
        /// Only while the owner's bodies are what's drawn. Once the lease ends,
        /// the cabinet batches and unbatches as the game likes.
        /// </summary>
        private static bool KeepWatchedUnbatched(Fsm __instance, FsmEvent fsmEvent)
        {
            var live = _live;
            if (live == null || !live.Enabled || __instance == null || fsmEvent == null) return true;
            try
            {
                var name = fsmEvent.Name;
                bool batching = name == "CoinsAreBatched" || name == "BATCH COINS" || name == "UNBATCH COINS";
                if (!batching && name != "Done") return true;
                var owner = __instance.Owner as PlayMakerFSM;
                if (owner == null) return true;
                var m = live._registry.Lookup(owner);
                if (m == null || m.OwnedByMe) return true;
                if (!live.Physics.IsSpectating(m.Id) && !(m.Owner != 0 && m.BodyCount > 0)) return true;
                // "Done" is everywhere; only the OBJECTS controller turns it into "Combine Mesh".
                if (!batching && __instance.GetState("Combine Mesh") == null) return true;
                live.BatchesHeldOff++;
                if (live._batchSaid.Add(m.Id + "/" + name))
                    Plugin.Log("Kept " + m.Label + " from packing its objects away (" + name + " to " + owner.gameObject.name
                               + ") — the owner's pieces are being drawn on it.");
                return false;
            }
            catch { return true; }
        }
        public int BatchesHeldOff;
        private readonly HashSet<string> _batchSaid = new HashSet<string>();

        private static void OnProcessEvent(Fsm __instance, FsmEvent fsmEvent)
        {
            var live = _live;
            if (live == null || _applying || !live.Enabled) return;
            if (__instance == null || fsmEvent == null) return;

            try
            {
                if (fsmEvent.IsSystemEvent) return;
                var owner = __instance.Owner as PlayMakerFSM;
                if (owner == null) return;

                var m = live._registry.Lookup(owner);
                if (m == null) return;

                // Only the machine's owner narrates it.
                if (!m.OwnedByMe) return;

                // ...and it never narrates its own controller.
                //
                // Every other FSM under a machine is the machine: reels, prize
                // arms, screens, the pusher. The controller is the PLAYER's
                // side of it — card in, hands up, look here, you may go now —
                // and replaying that on a watcher does it to their body, not to
                // their copy of the cabinet. That is where the arm-out pose came
                // from. The driver inserted a card and the watcher's own Larry
                // reached for a slot forty feet away and stayed there.
                //
                // Nothing is lost. Occupancy is already carried by ownership,
                // which is arbitrated properly rather than inferred from a
                // replayed state change.
                if (ReferenceEquals(owner, m.Controller)) return;

                var name = fsmEvent.Name;
                if (string.IsNullOrEmpty(name)) return;

                var fsmId = live._registry.IdOf(owner);

                // Recording works offline — that's the point of Rehearsal.
                live.Rehearse.Note(m.Id, fsmId, name);

                if (live._session.State != SessionState.InLobby || live._session.Peers.Count == 0) return;
                live._session.SendMachineEvent(m.Id, fsmId, name);
                live.MirroredEventsSent++;
            }
            catch { /* never let a hook take down the frame */ }
        }

        // --------------------------------------------------------- riding along

        private Machine LookupMachine(uint id)
        {
            Machine m;
            return _registry.TryGet(id, out m) ? m : null;
        }

        /// <summary>
        /// Work out what, if anything, is carrying the player, by watching
        /// whether the two move as one body.
        ///
        /// This replaces relying on the game's card-insert states, which are
        /// right for cabinets and silent for everything you climb into — so a
        /// golf cart was never claimed and never replicated, while CONTROLLERS
        /// (an object the player carries, so it moves whenever they do) was
        /// claimed instead.
        /// </summary>
        private void DetectRiding()
        {
            if (Time.time < _nextRideSampleAt) return;
            _nextRideSampleAt = Time.time + RideDetect.SampleInterval;

            var rig = RigSource != null ? RigSource() : null;
            if (rig == null || !rig.Valid || rig.Mesh == null)
            {
                _havePlayerPos = false;
                return;
            }

            var here = rig.Mesh.position;
            if (!_havePlayerPos)
            {
                _havePlayerPos = true;
                _lastPlayerPos = here;
                SnapshotRoots();
                return;
            }

            var playerDelta = here - _lastPlayerPos;
            _lastPlayerPos = here;

            // Already aboard something: hold on until we're plainly away from
            // it. A parked vehicle you're sitting in produces no motion to
            // test, so distance is the only honest measure of getting out.
            if (RidingMachine != 0)
            {
                Machine cur;
                if (_registry.TryGet(RidingMachine, out cur) && cur.Moving != null
                    && RideDetect.StillAboard(Vector3.Distance(here, cur.Moving.position)))
                {
                    ResolveBody(cur, playerDelta);
                    SnapshotRoots();
                    return;
                }

                Plugin.Log("Ride: got out of " + (cur != null ? cur.Label : "it") + ".");
                var was = RidingMachine;
                RidingMachine = 0;
                _rideConfidence.Clear();
                Machine leave;
                if (_registry.TryGet(was, out leave)) ReleaseIfMine(leave);
                SnapshotRoots();
                return;
            }

            var playerRoot = rig.Root;

            foreach (var m in _registry.All)
            {
                if (m == null || m.Root == null) continue;

                // Things the player carries move exactly with the player by
                // definition. That is what claimed CONTROLLERS the first time.
                if (playerRoot != null && m.Root.IsChildOf(playerRoot)) continue;

                Vector3 was;
                if (!_lastRootPos.TryGetValue(m.Id, out was)) continue;

                bool together = RideDetect.MovesWith(playerDelta, m.Root.position - was);

                int c;
                _rideConfidence.TryGetValue(m.Id, out c);
                c = RideDetect.Advance(c, together);
                _rideConfidence[m.Id] = c;

                if (!RideDetect.IsRiding(c)) continue;

                // It demonstrably travels, and it is carrying us.
                if (!m.IsMover)
                {
                    m.IsMover = true;
                    MoverReplicator.Measure(m);
                }
                if (m.Frozen) Unfreeze(m);

                RidingMachine = m.Id;

                // The full path matters here, not just the label. In this game
                // the "machine" is whatever object carries the card-reader FSM,
                // and on a vehicle that may well be a reader bolted to the
                // vehicle rather than the vehicle itself — in which case
                // streaming this root moves the reader and leaves the cart
                // behind. Worth being able to see which it is.
                Plugin.Log("Ride: you're in " + m.Label + " (it's moving with you). path=" + m.Path
                           + " extents=" + m.Extents + " rideable=" + m.Rideable);
                RequestClaim(m);
                break;
            }

            SnapshotRoots();
        }

        /// <summary>
        /// How long a card-insert pose may be held by nothing at all before we
        /// take it as stuck. Generous: a real insert sets the bool before the
        /// controller reaches the state that marks the machine occupied, and
        /// putting someone's arm down mid-animation would be its own bug.
        /// </summary>
        private const float StuckPoseGrace = 3f;
        private float _cardPoseSince = -1f;

        /// <summary>
        /// Notice a body left reaching for a card slot, and put it down.
        ///
        /// A safety net rather than a fix — the fix is upstream, in not
        /// replaying another player's controller onto this one. But the pose
        /// survives everything except cycling a held item, and "equip the
        /// flashlight twice" is not a thing anyone should have to know.
        /// </summary>
        private void TickStuckPose(PlayerRig rig)
        {
            if (rig == null || !rig.Valid
                || Ride.Active || RidingMachine != 0 || AnythingLocallyOccupied()
                || !rig.HoldingCardPose)
            {
                _cardPoseSince = -1f;
                return;
            }

            if (_cardPoseSince < 0f) { _cardPoseSince = Time.time; return; }
            if (Time.time - _cardPoseSince < StuckPoseGrace) return;

            _cardPoseSince = -1f;
            if (rig.ClearCardPose())
                Plugin.Log("Put your arms down — you were holding a card-insert pose "
                           + "with nothing to put a card in.");
        }

        private float _awaySince = -1f;

        /// <summary>When we last started on a machine someone else still held.</summary>
        private readonly Dictionary<uint, float> _refusedAt = new Dictionary<uint, float>();

        /// <summary>
        /// The machine just came free and we are already in it: we got in
        /// while the last person was still handing it back. Take it now.
        ///
        /// Getting out of a car takes the game a second or two, and the mod
        /// waits two more for the car to be still before letting go. Anyone
        /// who climbed in during that gap was told "in use", and nothing ever
        /// asked again, so they sat in a running car that was pinned to the
        /// last driver's stream and went nowhere.
        /// </summary>
        private bool SittingIn(Machine m)
        {
            var rig = RigSource != null ? RigSource() : null;
            return rig != null && rig.Valid && rig.Root != null && m != null && m.Moving != null
                   && m.Moving != m.Root && rig.Root.IsChildOf(m.Moving);
        }

        private void ClaimIfStillInside(Machine m)
        {
            float at;
            if (!_refusedAt.TryGetValue(m.Id, out at)) return;
            _refusedAt.Remove(m.Id);
            if (!m.LocallyOccupied || Time.time - at > 30f) return;

            var rig = RigSource != null ? RigSource() : null;
            if (rig == null || !rig.Valid || rig.Root == null) return;
            bool inside = m.Moving != null && rig.Root.IsChildOf(m.Moving);
            if (!inside && rig.Mesh != null && m.Root != null
                && Occupancy.WalkedAway(Vector3.Distance(rig.Mesh.position, m.Root.position))) return;

            Plugin.Log("You're still in " + m.Label + " and it has just come free — taking it.");
            RequestClaim(m);
        }
        private float _leavingSince = -1f;
        /// <summary>How long a machine must be still after you say you're done.</summary>
        private const float HandBackAfterLeaving = 2f;
        public int RoundsBlockedByOwner;
        private readonly HashSet<uint> _blockedSaid = new HashSet<uint>();

        /// <summary>
        /// When the machine we own last had anything actually move in it.
        ///
        /// Ownership only ended at twelve metres, so standing at a cabinet
        /// after taking your card out kept it locked to you and kept everyone
        /// else's spectate view open on a dead machine. Ending it on a state
        /// name was tried and is a trap - twice a name that sounded like
        /// leaving ended a round two seconds in - so this watches whether the
        /// moving parts are still moving instead, which no name can lie
        /// about. Attract-mode events keep firing after a round, so events
        /// are no use as a signal; motion stops.
        /// </summary>
        private float _lastOwnMotionAt = -1f;
        private const float IdleRelease = 12f;

        /// <summary>
        /// Give back a machine you have plainly walked off from.
        ///
        /// The lease now ends only on states that mean leaving, which is right
        /// but relies on us having named them all — across 72 controllers, we
        /// will not have. This is the backstop that needs no names: whatever
        /// the graph did or failed to do, someone twelve metres away is not
        /// playing it, and a machine nobody is playing must not stay locked to
        /// them for the rest of the session.
        /// </summary>
        private void TickWalkedAway(PlayerRig rig)
        {
            if (MyMachine == 0 || rig == null || !rig.Valid || rig.Mesh == null)
            {
                _awaySince = -1f;
                return;
            }

            Machine m;
            if (!_registry.TryGet(MyMachine, out m) || !m.OwnedByMe)
            {
                _awaySince = -1f;
                return;
            }

            // Moving is the part of a vehicle that travels, and a cabinet
            // hasn't got one — so this rule has never once fired for a cabinet,
            // and walking off from a coin pusher left it locked to you. Its own
            // root is where it is.
            var where = m.Moving != null ? m.Moving : m.Root;
            if (where == null)
            {
                _awaySince = -1f;
                return;
            }

            // You are not away from the thing that is carrying you, however far
            // it has taken you from where you got in.
            if (RidingMachine == m.Id || Ride.Riding == m.Id)
            {
                _awaySince = -1f;
                return;
            }

            // A carnival ride seats you by parenting you to the seat: the
            // Tower of Power lifts you thirty metres off its booth, and this
            // gave the ride back two seconds in. Someone the game has put in
            // a seat has not walked anywhere.
            if (rig.Root != null && rig.Root.parent != null)
            {
                _awaySince = -1f;
                return;
            }

            if (!Occupancy.WalkedAway(Vector3.Distance(rig.Mesh.position, where.position)))
            {
                _awaySince = -1f;
                return;
            }

            if (_awaySince < 0f) { _awaySince = Time.time; return; }
            if (Time.time - _awaySince < Occupancy.WalkAwayGrace) return;

            _awaySince = -1f;
            m.LocallyOccupied = false;
            Plugin.Log("Giving " + m.Label + " back — you've walked away from it.");
            ReleaseIfMine(m);
        }

        /// <summary>
        /// Hand a machine back once its moving parts have been still for a
        /// while - you're done, you're just standing there.
        ///
        /// Only for machines that HAVE moving parts. A vending machine or a
        /// Speed Drop never moves anything, so "nothing moved" says nothing
        /// about whether it's being played; those keep the distance rule
        /// alone.
        /// </summary>
        private void TickIdleRelease()
        {
            if (MyMachine == 0 || _lastOwnMotionAt < 0f) return;
            if (Time.time - _lastOwnMotionAt < IdleRelease) return;

            Machine m;
            if (!_registry.TryGet(MyMachine, out m) || !m.OwnedByMe) return;
            if (m.BodyCount <= 0) return;
            if (RidingMachine == m.Id || Ride.Riding == m.Id) return;

            _lastOwnMotionAt = -1f;
            m.LocallyOccupied = false;
            Plugin.Log("Giving " + m.Label + " back - nothing in it has moved for "
                       + IdleRelease + "s, so you're done with it.");
            ReleaseIfMine(m);
        }

        /// <summary>
        /// You said you were finished with it and nothing in it has moved
        /// since. Two seconds is long enough for a pusher's mech to wind down
        /// and short enough that the next person isn't left feeding a card into
        /// a machine that still belongs to you.
        /// </summary>
        private void TickHandBack()
        {
            if (_leavingSince < 0f || MyMachine == 0) return;

            Machine m;
            if (!_registry.TryGet(MyMachine, out m) || !m.OwnedByMe) { _leavingSince = -1f; return; }
            if (RidingMachine == m.Id || Ride.Riding == m.Id) { _leavingSince = -1f; return; }

            // Still moving? Then don't hand it back yet — but don't give up on
            // the idea either. Cancelling outright meant one coin still rolling
            // when you pressed exit threw the whole request away, and the lease
            // then sat with you until the twelve-second idle rule happened to
            // catch it: twenty-one seconds, in the run that found this. Waiting
            // for things to settle is the entire point, so the clock restarts
            // instead of stopping.
            if (Physics.SentMovedLastPacket > 0) { _leavingSince = Time.time; return; }
            if (Time.time - _leavingSince < HandBackAfterLeaving) return;

            _leavingSince = -1f;
            m.LocallyOccupied = false;
            Plugin.Log("Giving " + m.Label + " back - you're done with it and nothing in it is moving.");
            ReleaseIfMine(m);
        }

        private bool AnythingLocallyOccupied()
        {
            foreach (var m in _registry.All) if (m != null && m.LocallyOccupied) return true;
            return false;
        }

        private readonly Dictionary<int, Vector3> _lastAncestorPos = new Dictionary<int, Vector3>();

        /// <summary>Remember where the chain is now, so the next sample has something to compare with.</summary>
        private void SnapshotAncestors(Machine m)
        {
            if (m == null || m.Root == null) return;
            var t = m.Root.parent;
            int guard = 0;
            while (t != null && guard++ < 8)
            {
                _lastAncestorPos[t.GetInstanceID()] = t.position;
                t = t.parent;
            }
        }

        /// <summary>
        /// Find the thing that actually travels.
        ///
        /// The machine is rooted where the game's card-reader FSM lives, and on
        /// the golf cart that is
        /// PLAYER_Vehicles/GOLF CART/GOLFCART_Vehicle/CONTROLLERS — the steering
        /// controls, five centimetres across. Streaming that sent an invisible
        /// cube around the island and left the cart parked.
        ///
        /// So walk up while each parent is still moving with us and take the
        /// highest one that is. The first ancestor that ISN'T moving with us is
        /// the scenery the vehicle is standing in, and everything below it is
        /// the vehicle. No names, so it works on all of them.
        /// </summary>
        private void ResolveBody(Machine m, Vector3 playerDelta)
        {
            if (m == null || m.Root == null) return;

            // A sample where nothing moved carries no information. The first
            // version concluded from it anyway: MovesWith is false when there
            // is no motion, so the climb broke immediately and the body fell
            // back to Root. Every time the cart paused, the answer collapsed
            // from GOLFCART_Vehicle to its 5cm control panel again.
            if (playerDelta.magnitude < RideDetect.MinMotion)
            {
                SnapshotAncestors(m);
                return;
            }

            var best = m.Root;
            var t = m.Root.parent;
            int guard = 0;
            int up = 0, bestUp = 0;

            while (t != null && guard++ < 8)
            {
                up++;
                Vector3 was;
                if (_lastAncestorPos.TryGetValue(t.GetInstanceID(), out was))
                {
                    if (!RideDetect.MovesWith(playerDelta, t.position - was)) break;
                    best = t;
                    bestUp = up;
                }
                _lastAncestorPos[t.GetInstanceID()] = t.position;
                t = t.parent;
            }

            // Only ever climb. Going back down is always wrong — it means we
            // learned nothing this sample, not that the vehicle shrank.
            if (m.Body != null && bestUp <= m.BodyUp)
            {
                SnapshotAncestors(m);
                return;
            }

            m.Body = best;
            m.BodyUp = bestUp;

            // The size is the vehicle's now, not the control panel's, so seats
            // and whether anyone can ride it both have to be worked out again.
            m.MeasuredExtents = false;
            MoverReplicator.Measure(m);
            Plugin.Log("Ride: the thing that actually moves is " + NetId.Path(best)
                       + " — extents " + m.Extents + ", seats " + m.Capacity
                       + ", rideable " + m.Rideable + ".");
        }

        private void SnapshotRoots()
        {
            _rideScratch.Clear();
            foreach (var m in _registry.All)
                if (m != null && m.Root != null) _lastRootPos[m.Id] = m.Root.position;
        }

        /// <summary>
        /// What the local player is aboard, for the avatar stream — as a
        /// passenger OR as the driver.
        ///
        /// The driver case was missed first time round and it is the common one.
        /// When you get into a vehicle the game parks the PLAYER object where
        /// you were standing and drives the vehicle instead, so the rig's
        /// position stops changing. Everyone else sees your body standing on the
        /// pavement by the cart, frozen, while you drive away — which is exactly
        /// what happened the first time two windows were ever connected.
        ///
        /// Treating the driver as attached at seat 0 fixes it with the machinery
        /// that was already there for passengers.
        /// </summary>
        public Attachment CurrentAttachment
        {
            get
            {
                // Passenger first: if we're riding in someone else's vehicle
                // that is where we are, whatever else we might own.
                var riding = Ride.Current;
                if (riding.Any)
                {
                    Machine rm;
                    if (_registry.TryGet(riding.Machine, out rm))
                    {
                        riding.LocalPos = SeatOffset(rm, riding.Seat);
                        riding.LocalYaw = 0f;
                    }
                    return riding;
                }

                // Driving: only for things that travel. Standing at a coin
                // pusher is not being inside it, and pinning a body to a
                // cabinet's notional seat would look worse than leaving it be.
                // What is carrying us, which is not the same question as what we
                // own — and is answered by watching, not by FSM state names.
                uint id = RidingMachine != 0 ? RidingMachine : MyMachine;
                if (id == 0) return new Attachment();

                Machine mine;
                if (!_registry.TryGet(id, out mine)) return new Attachment();
                if (!mine.IsMover || !mine.OwnedByMe) return new Attachment();

                var a = new Attachment
                {
                    Machine = mine.Id,
                    Seat = (byte)Seating.DriverSeat,
                    LocalPos = SeatOffset(mine, Seating.DriverSeat),
                    LocalYaw = 0f,
                };

                // Prefer where the game has actually put the driver over where
                // we guessed a seat might be. It moves the player into the seat
                // itself, and it knows exactly where that is — the guessed
                // offset was only ever needed because the rig was thought to be
                // parked, and it isn't. Expressed in the vehicle's frame, so it
                // still rides along perfectly.
                var rig = RigSource != null ? RigSource() : null;
                if (rig != null && rig.Valid && rig.Mesh != null && mine.Moving != null)
                {
                    var local = mine.Moving.InverseTransformPoint(rig.Mesh.position);

                    // Sanity: if the rig has wandered off — parked where they
                    // boarded, or mid-teleport — fall back to the guess rather
                    // than seating someone ten metres behind the cart.
                    float reach = mine.Extents.magnitude + 2f;
                    if (local.magnitude <= reach)
                    {
                        a.LocalPos = local;
                        a.LocalYaw = Mathf.DeltaAngle(mine.Moving.eulerAngles.y, rig.Mesh.eulerAngles.y);
                    }
                }

                return a;
            }
        }

        /// <summary>
        /// A remote player has told us where their seat is, in the vehicle's own
        /// space. The driver's is the useful one: every passenger seat is placed
        /// relative to it, which beats guessing from a bounding box because the
        /// game seats the driver itself and we are simply reading it back.
        /// </summary>
        public void NoteRemoteSeat(uint machineId, byte seat, Vector3 local)
        {
            Machine m;
            if (!_registry.TryGet(machineId, out m)) return;
            if (seat != Seating.DriverSeat) return;
            m.DriverLocal = local;
            m.HasDriverLocal = true;
        }

        /// <summary>Where a seat is, preferring the driver's real position over a guess.</summary>
        private static Vector3 SeatOffset(Machine m, int seat)
        {
            return m.HasDriverLocal
                ? Seating.OffsetFrom(m.DriverLocal, seat, m.Extents)
                : Seating.Offset(seat, m.Extents);
        }

        /// <summary>Can the local player get into this thing right now, and why not?</summary>
        public bool CanRide(Machine m, out string why)
        {
            why = null;
            if (m == null) { why = "nothing there"; return false; }
            if (!m.IsMover) { why = "that doesn't go anywhere"; return false; }
            if (!m.Rideable) { why = "that moves, but it's not something you can sit in"; return false; }
            if (_session.State != SessionState.InLobby) { why = "you're not in a session"; return false; }
            if (m.OwnedByMe) { why = "you're driving it"; return false; }
            if (m.Owner == 0) { why = "nobody is driving it — get in and drive"; return false; }
            if (Seating.Used(m.Seats) >= m.Capacity) { why = "it's full"; return false; }
            return true;
        }

        /// <summary>Ask to get in. The host decides which seat, or that there isn't one.</summary>
        public void RequestRide(Machine m)
        {
            string why;
            if (!CanRide(m, out why)) { Ride.Status = why; return; }

            Ride.Pending = m.Id;
            Ride.PendingSince = Time.time;
            Ride.Status = "asking to get into " + m.Label + "...";

            if (_session.IsHost) DecideSeat(_session.SelfId, m.Id, false);
            else _session.SendSeatRequest(m.Id, false);
        }

        public void LeaveRide()
        {
            uint id = Ride.Riding != 0 ? Ride.Riding : Ride.Pending;
            if (id == 0) return;

            // Get out locally first and tell the host afterwards. Waiting for a
            // round trip to stand up again is how someone ends up welded to a
            // car while their connection decides what it thinks.
            Machine lm;
            Ride.Leave(RigSource != null ? RigSource() : null, "you got out",
                       _registry.TryGet(id, out lm) ? lm : null);

            if (_session.State != SessionState.InLobby) return;
            if (_session.IsHost) DecideSeat(_session.SelfId, id, true);
            else _session.SendSeatRequest(id, true);
        }

        private void OnSeatRequest(CSteamID from, uint machineId, bool leave)
        {
            if (!_session.IsHost) return;
            DecideSeat(from, machineId, leave);
        }

        private void DecideSeat(CSteamID who, uint machineId, bool leave)
        {
            Machine m;
            if (!_registry.TryGet(machineId, out m)) return;

            // The rule itself lives in Seating, where it can be tested. All this
            // does is turn the ruling into packets.
            var d = Seating.Decide(m.Seats, who.m_SteamID, m.Owner, m.Rideable, m.Capacity, leave);

            if (!d.Ok)
            {
                Plugin.Log("Seat refused on " + m.Label + ": " + d.Ruling);
                // Answer anyway, so the asker stops waiting on us rather than
                // sitting on a pending request until it times out.
                _session.SendSeatGrant(m.Id, m.Seats.ToArray(), who);
                return;
            }

            ApplySeats(m, m.Seats.ToArray());
            _session.SendSeatGrant(m.Id, m.Seats.ToArray());
        }

        private void OnSeatGrant(uint machineId, ulong[] seats)
        {
            Machine m;
            if (!_registry.TryGet(machineId, out m)) return;
            ApplySeats(m, seats);
        }

        /// <summary>
        /// Adopt the host's seating for a machine, and move ourselves in or out
        /// to match it. The host's list is the truth — if we think we're aboard
        /// and it doesn't, we get out.
        /// </summary>
        private void ApplySeats(Machine m, ulong[] seats)
        {
            m.Seats.Clear();
            if (seats != null) m.Seats.AddRange(seats);

            int mine = Seating.SeatOf(m.Seats, _session.SelfId.m_SteamID);
            m.MySeat = mine;

            var rig = RigSource != null ? RigSource() : null;

            if (mine > 0)
            {
                if (Ride.Riding != m.Id || Ride.Seat != mine)
                {
                    if (!Ride.Board(m, mine, rig))
                        Ride.Status = "couldn't take the seat — the player rig isn't ready";
                }
            }
            else if (Ride.Riding == m.Id)
            {
                Ride.Leave(rig, "the host says you're not in it", m);
            }

            if (Ride.Pending == m.Id && mine <= 0)
            {
                Ride.Pending = 0;
                if (Ride.Riding == 0) Ride.Status = m.Label + " is full.";
            }
        }

        /// <summary>
        /// Every frame: hold the seat, and bail out the moment holding it stops
        /// being safe. Four separate things end a ride and they all land here,
        /// so there is no path that leaves someone stuck inside the scenery.
        /// </summary>
        private void TickRide()
        {
            var rig = RigSource != null ? RigSource() : null;

            if (Ride.RequestExpired(Time.time))
            {
                Ride.Pending = 0;
                Ride.Status = "no answer from the host — try again";
            }

            if (Ride.Riding == 0) return;

            Machine m;
            if (!_registry.TryGet(Ride.Riding, out m)) { Ride.Leave(rig, "the vehicle is gone"); return; }
            if (m.Owner == 0) { Ride.Leave(rig, "the driver got out", m); return; }
            if (_session.State != SessionState.InLobby) { Ride.Leave(rig, "the session ended", m); return; }
            if (!Ride.Hold(m, rig)) Ride.Leave(rig, "lost the seat", m);
        }

        private void OnObjectState(CSteamID from, uint machineId, Session.ObjectPose pose)
        {
            Machine m;
            if (!_registry.TryGet(machineId, out m)) return;

            // If we own it we are the one driving, and someone else's idea of
            // where it is does not get to overrule the wheel in our hands.
            if (m.OwnedByMe) return;
            // Nor when it rides on something we stream ourselves (the bus).
            if (StreamedHere != null && m.Root != null && StreamedHere(m.Root)) return;
            if (m.Owner != 0 && m.Owner != from.m_SteamID) return;

            // Being sent one of these IS the evidence that this thing travels.
            // Without it each side has to watch its own copy move before it
            // believes it — and a cart parked on our screen never will, so a
            // guest would refuse to let anyone ride a vehicle it had not
            // personally seen move.
            if (!m.IsMover)
            {
                m.IsMover = true;
                MoverReplicator.Measure(m);
                Plugin.Log("Mover: " + m.Label + " travels (its driver said so).");

                // Last line of defence. If we froze this before we knew what it
                // was — a ride with no rigidbody of its own, say — undo it the
                // moment the evidence arrives, rather than leaving it dead
                // until its owner gets out.
                if (m.Frozen)
                {
                    Plugin.Warn("Unfreezing " + m.Label + " — we froze it, and it has turned out "
                                + "to be something people ride.");
                    Unfreeze(m);
                }
            }

            Movers.Push(m, pose);
        }

        /// <summary>Runs in LateUpdate: re-asserts the spectated screen after the cabinet's own logic has run.</summary>
        public void LateTick()
        {
            Screen.LateRender();
            Physics.LateRender();
            Quiet.Tick();
        }

        private void OnScreen(CSteamID from, uint machineId, byte[] payload)
        {
            Machine m;
            if (!_registry.TryGet(machineId, out m)) return;
            if (m.OwnedByMe) return;
            if (StaleStream(m, from, "screen")) return;
            Screen.Apply(m, payload);
        }

        private void OnPhysics(CSteamID from, uint machineId, byte[] payload)
        {
            Machine m;
            if (!_registry.TryGet(machineId, out m)) return;
            if (m.OwnedByMe) return;             // we're the one simulating it
            if (StaleStream(m, from, "physics")) return;
            Physics.Unpack(m, payload);
        }

        /// <summary>
        /// A stream packet from someone who doesn't hold the machine. These
        /// are stragglers — the unreliable channel is still delivering what
        /// was sent just before the hand-back — and applying one after the
        /// release started spectating all over again: in the 0.16.7 run a
        /// packet landed a millisecond after "Machine free", froze the whole
        /// cabinet kinematic with its colliders off, and it stayed like that
        /// until the next lease happened to clear it. Dropped and counted.
        /// </summary>
        private bool StaleStream(Machine m, CSteamID from, string what)
        {
            if (m.Owner != 0 && m.Owner == from.m_SteamID) return false;
            StaleStreamPackets++;
            if (_staleSaid.Add(m.Id))
                Plugin.Log("Dropped a " + what + " packet for " + m.Label + " from someone who doesn't hold it ("
                           + (m.Owner == 0 ? "it's free" : "it's " + m.OwnerName + "'s") + ") - a straggler from before the hand-back.");
            return true;
        }
        public int StaleStreamPackets;
        private readonly HashSet<uint> _staleSaid = new HashSet<uint>();

        /// <summary>The genuine spectator path, reachable by Rehearsal so a solo
        /// test exercises the same code a real peer would.</summary>
        public void ApplyAsRemote(uint machineId, uint fsmId, string evt)
        {
            ApplyMirrored(machineId, fsmId, evt);
        }

        private void OnMirroredEvent(CSteamID from, uint machineId, uint fsmId, string evt)
        {
            // The tail of someone's round, arriving after they handed the
            // machine back. The lease ends on the machine going still, and the
            // cabinet's own wind-down — skee ball's Game Over, Eject Card — is
            // still being narrated a moment later. Nothing is muting it any
            // more by then, so it ran on the watcher's copy: it switched on the
            // machine's first-person hands and locked the watcher's arm aiming
            // down the lane the instant the other player's game ended.
            KeyValuePair<ulong, float> rel;
            if (_releasedBy.TryGetValue(machineId, out rel) && rel.Key == from.m_SteamID
                && Time.time - rel.Value < StragglerWindow)
            {
                Machine mm;
                if (_registry.TryGet(machineId, out mm) && mm.Owner == 0)
                {
                    StragglerEvents++;
                    if (_stragglerSaid.Add(machineId))
                        Plugin.Log("Dropped the tail of " + mm.Label + "'s last round (" + evt + "): it arrived after the machine was handed back.");
                    return;
                }
            }
            ApplyMirrored(machineId, fsmId, evt);
        }
        private readonly Dictionary<uint, KeyValuePair<ulong, float>> _releasedBy = new Dictionary<uint, KeyValuePair<ulong, float>>();
        private readonly HashSet<uint> _stragglerSaid = new HashSet<uint>();
        private const float StragglerWindow = 8f;
        public int StragglerEvents;

        private void ApplyMirrored(uint machineId, uint fsmId, string evt)
        {
            Machine m;
            if (!_registry.TryGet(machineId, out m)) return;
            if (m.OwnedByMe) return;               // we're the narrator, not the audience

            PlayMakerFSM fsm;
            if (!m.Fsms.TryGetValue(fsmId, out fsm) || fsm == null) return;

            // The sending side stopped narrating controllers, but a peer on an
            // older build hasn't, and this is the end that gets puppeted. Refuse
            // it here too — the receiving side is the one with something to lose.
            if (ReferenceEquals(fsm, m.Controller)) return;

            // And never replay events into a machine whose moving parts are
            // already arriving over the wire.
            //
            // The two carry the same round by different means, and running both
            // makes the watcher play its own copy underneath the one it is being
            // shown: it spawns its own coins, its own collectors fire, and the
            // two copies diverge further every second. In the trace the watcher
            // held 590 moving parts to the owner's 334 and its FSM count climbed
            // 268 -> 712 -> 925 -> 1246 over three rounds while the owner's went
            // back to where it started.
            //
            // Where the parts are IS the round for these machines, so the stream
            // wins. It costs the cabinet's lights and screen on a pusher, which
            // is a real loss and a smaller one than a machine quietly filling up
            // with coins nobody can ever collect.
            // Muted from the FIRST event, not from the first physics packet.
            // Events ride the reliable channel and poses the unreliable one,
            // so "Card Inserted -> Load Objects From Array" reached the watcher
            // a third of a second before the first pose did — and in that gap
            // it replayed, and the watcher's machine loaded its own saved coin
            // set on top of what it had. Three spectated rounds later that
            // pusher held 986 bodies to the owner's 334. So: someone else owns
            // it and it has bodies under it, its events stay out.
            if (m.BodyCount < 0 && m.Root != null)
            {
                var tmp = new List<Rigidbody>(64);
                PhysicsReplicator.Gather(m.Root, tmp, null);
                m.BodyCount = tmp.Count;
            }
            if (Physics.IsSpectating(m.Id) || (m.Owner != 0 && !m.OwnedByMe && m.BodyCount > 0))
            {
                if (_mirrorMuted.Add(m.Id))
                    Plugin.Log("Not replaying " + m.Label + "'s events — its moving parts "
                               + (Physics.IsSpectating(m.Id) ? "are coming" : "will come")
                               + " over the wire, and running both plays the round twice.");

                string objName;
                try { objName = fsm.gameObject.name; } catch { objName = "?"; }
                string who = objName + " : " + fsm.FsmName + " -> " + evt;
                int seen;
                _mutedByFsm.TryGetValue(who, out seen);
                _mutedByFsm[who] = seen + 1;

                // The display is allowed through. From the muted list on a
                // pusher: OBJECTS gets "SANDCASTLE OBJECTS SPAWN", the joystick
                // controller gets "Play One Credit" and "Start Pressed", and
                // the coins count themselves — all round logic, all stays out.
                // The lighting and the winning-count display only ever receive
                // Reset, Shovel Armed, Flash and HIDE LEADERBOARD. Letting
                // those two run costs no coins and may bring the screen back.
                if (!IsDisplayFsm(objName))
                {
                    // Our own player is standing at this machine with a round
                    // going, and we are throwing that round's events away
                    // because somebody else holds the lease. From the inside
                    // that is a cabinet which takes your card and then does
                    // nothing, and it reads as the game being broken. It
                    // didn't warn last time because the claim state can land
                    // before we have been told who owns it; by here we know.
                    if (m.LocallyOccupied && m.Owner != 0 && !m.OwnedByMe)
                    {
                        RoundsBlockedByOwner++;
                        if (_blockedSaid.Add(m.Id))
                            Plugin.Warn("You're playing " + m.Label + " but "
                                        + (string.IsNullOrEmpty(m.OwnerName) ? "someone else" : m.OwnerName)
                                        + " still has it, so this round won't run on your screen. "
                                        + "It comes free when they walk away or it goes quiet.");
                    }

                    Watch.Event(m.Id, false);
                    if (seen == 0 && _mutedByFsm.Count <= MutedLogCap)
                        Plugin.Log("Muted on " + m.Label + ": " + who);
                    return;
                }
                Watch.Event(m.Id, true);
                if (seen == 0) Plugin.Log("Let through on " + m.Label + ": " + who);
            }

            // Wallets are per-player. Someone else's round must not pay us, so the
            // economy is snapshotted around the replay and put back afterwards —
            // which closes every payout path rather than the ones we happened to
            // think of.
            Wallet.Snapshot();
            try
            {
                _applying = true;
                fsm.Fsm.Event(evt);
                MirroredEventsApplied++;
            }
            catch (Exception ex) { Plugin.Warn("Mirror apply failed on " + m.Label + ": " + ex.Message); }
            finally
            {
                _applying = false;
                Wallet.Restore();
            }
        }

        // ----------------------------------------------------------------- misc

        private string NameOf(CSteamID id)
        {
            if (id == _session.SelfId) return _session.SelfName;
            foreach (var p in _session.Peers) if (p.Id == id) return p.Name;
            return id.m_SteamID.ToString();
        }

        /// <summary>Solo test: pretend a friend just took this machine.</summary>
        public void SimulateRemoteClaim(Machine m)
        {
            if (m == null) return;
            Grant(m, Rehearsal.FakePeerId, Rehearsal.FakePeerName);
        }

        /// <summary>Solo test: give it back.</summary>
        public void SimulateRemoteRelease(Machine m)
        {
            if (m == null) return;
            Grant(m, 0, null);
        }

        /// <summary>Nearest machine to a point, for the overlay's manual claim buttons.</summary>
        public Machine Nearest(Vector3 from, float maxDistance)
        {
            Machine best = null;
            float bestSq = maxDistance * maxDistance;
            foreach (var m in _registry.All)
            {
                if (m.Moving == null) continue;
                var d = (m.Moving.position - from).sqrMagnitude;
                if (d < bestSq) { bestSq = d; best = m; }
            }
            return best;
        }
    }
}
