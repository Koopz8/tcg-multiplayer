using System;
using System.IO;
using UnityEngine;

namespace TcgMultiplayer.Net
{
    /// <summary>
    /// Local test mode: a second peer without a second person.
    ///
    /// Two copies of the game on one PC, talking over loopback. It is the only
    /// way to actually run the things built since the last release — a vehicle's
    /// position stream and riding in one have no solo path through them at all,
    /// and the offline rig can prove the rules but cannot show you a car.
    ///
    /// Two things had to be true before this could work, and neither is a
    /// bypass of anything:
    ///
    ///  * The game ships with Unity's "Force Single Instance" flag set, so a
    ///    second launch focuses the first window instead of opening. That flag
    ///    lives as one line in TheCoinGame_Data/boot.config.
    ///  * Without steam_appid.txt the exe asks Steam to relaunch it, and Steam
    ///    focuses the running copy. That file is the documented Steamworks way
    ///    to run a build directly; Steam still has to be running, and still has
    ///    to be an account that owns the game, for the API to initialise.
    ///
    /// Which window you are is decided by which port you managed to bind, so
    /// nothing has to be configured per window — both instances read the same
    /// config file and still end up with different identities.
    /// </summary>
    internal static class LocalTest
    {
        /// <summary>Command line that forces it on, for a shortcut to the second window.</summary>
        public const string CommandLineFlag = "--tcgmp-lan";

        public static bool Active { get; private set; }
        public static LanTransport Transport { get; private set; }
        public static LanLobbyBackend Lobby { get; private set; }
        public static string Refusal { get; private set; }

        public static int Slot { get { return Transport != null ? Transport.Slot : -1; } }
        public static bool IsHostWindow { get { return Active && LanAddressing.IsHostSlot(Slot); } }

        /// <summary>
        /// Hosts (window 1) or joins window 1 (window 2+) on its own as soon as
        /// the player is standing in the world. Saves a click per window per
        /// launch, and lets tools/dev.ps1 bring a whole test up in one go.
        /// </summary>
        public const string AutoFlag = "--tcgmp-auto";

        // The host stamps this when it has actually hosted, so a guest never
        // joins a window that is still sitting at the title screen.
        private const string AutoHostKey = "autohost";

        public static bool RequestedOnCommandLine() { return HasArg(CommandLineFlag); }

        private static bool HasArg(string flag)
        {
            try
            {
                var args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length; i++)
                    if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }

        private static int _auto = -1;          // -1 not read yet, 0 off, 1 on
        private static bool _autoDone;
        private static float _nextAutoAt;

        /// <summary>Called every frame from the net tick. Does nothing without --tcgmp-auto.</summary>
        public static void AutoConnect(Session s, bool inWorld)
        {
            if (!Active || _autoDone || s == null || Lobby == null) return;
            if (_auto < 0) _auto = HasArg(AutoFlag) ? 1 : 0;
            if (_auto == 0) { _autoDone = true; return; }
            if (!inWorld || !s.Ready) return;
            if (s.State != SessionState.Offline) { _autoDone = true; return; }
            if (Time.realtimeSinceStartup < _nextAutoAt) return;
            _nextAutoAt = Time.realtimeSinceStartup + 2f;

            if (IsHostWindow)
            {
                Plugin.Log("Local test mode: " + AutoFlag + " - hosting on our own.");
                s.Host(Plugin.MaxPlayers);
                Lobby.SetLobbyData(LanLobbyBackend.TheLobby, AutoHostKey, DateTime.Now.ToString("o"));
                _autoDone = true;
            }
            else if (Lobby.GetLobbyData(LanLobbyBackend.TheLobby, AutoHostKey).Length > 0)
            {
                Plugin.Log("Local test mode: " + AutoFlag + " - window 1 is hosting, joining it.");
                s.Join(LanLobbyBackend.TheLobby);
                _autoDone = true;
            }
        }

        /// <summary>
        /// Where the presence files live. Beside the game rather than in the
        /// save folder, so nothing in here can ever be mistaken for save data.
        /// </summary>
        public static string Folder
        {
            get
            {
                try
                {
                    var root = Directory.GetParent(Application.dataPath);
                    return Path.Combine(root != null ? root.FullName : ".", "TcgMultiplayer_LocalTest");
                }
                catch { return "TcgMultiplayer_LocalTest"; }
            }
        }

        /// <summary>
        /// Stand it up. Returns false — with a reason in <see cref="Refusal"/> —
        /// if anything at all is not right, and the caller then runs the normal
        /// Steam path as though this had never been asked for.
        ///
        /// The guest-window save block is a hard precondition, not a
        /// best-effort. Two processes sharing one save folder is how saves get
        /// corrupted, and the person running this has one copy of the game and
        /// nothing to fall back on.
        /// </summary>
        public static bool TryStart(HarmonyLib.Harmony harmony, bool requireSaveBlock,
                                    out ITransport net, out ILobbyBackend lobby)
        {
            net = null; lobby = null;
            Refusal = null;

            var transport = new LanTransport();
            if (!transport.Bind())
            {
                Refusal = transport.LastError ?? "could not bind a local port";
                transport.Dispose();
                return false;
            }

            if (!LanAddressing.IsHostSlot(transport.Slot))
            {
                // Window 2 and up should not write the save. Whether failing to
                // guarantee that is fatal depends on whether there is a save
                // worth guarding — on a machine with nothing to lose, refusing
                // to start is a safety feature that can only get in the way.
                bool blocked = Game.SaveBlock.Engage(harmony);
                if (blocked) Game.SaveBlock.ActivateForGuestWindow();

                if (!blocked)
                {
                    if (requireSaveBlock)
                    {
                        Refusal = "this window can't be stopped from writing to your save, "
                                + "so it won't start (" + Game.SaveBlock.Detail + "). "
                                + "Turn off GuestWindowMustNotSave if you have no save to protect.";
                        transport.Dispose();
                        return false;
                    }

                    Plugin.Warn("Local test mode: the save block could NOT be applied ("
                                + Game.SaveBlock.Detail + "), and you have told the mod to start "
                                + "anyway. This window CAN write to the save folder. Fine on a "
                                + "machine with nothing in it; do not do this on a real save.");
                }

                // One more layer, and cheap: a copy of the save folder, taken
                // before the guest window has had any chance to touch it.
                try { Game.SaveGuard.BackupOnce(); } catch { }
            }

            var backend = new LanLobbyBackend(transport, Folder);
            if (!backend.Start())
            {
                Refusal = "the local lobby folder could not be set up";
                transport.Dispose();
                return false;
            }

            // A stamp left by an earlier run would let window 2 join before
            // this window has hosted.
            if (LanAddressing.IsHostSlot(transport.Slot))
                backend.SetLobbyData(LanLobbyBackend.TheLobby, AutoHostKey, "");

            Transport = transport;
            Lobby = backend;
            Active = true;
            net = transport;
            lobby = backend;

            Plugin.Log("LOCAL TEST MODE — " + LanAddressing.NameForSlot(transport.Slot)
                       + ". Steam is not being used for networking in this window.");
            return true;
        }

        public static void Tick()
        {
            if (Active && Lobby != null) Lobby.Tick();
            FlushLog();
        }

        // ------------------------------------------------------------ logging
        //
        // Both windows are one process each but share one MelonLoader\Latest.log,
        // and the second to start wins it. That cost real time: a diagnosis was
        // made from the watching window's log and confidently applied to the
        // driving window, which had never been seen at all. Each window gets its
        // own copy here so there is always both halves of the story.

        private static readonly System.Text.StringBuilder _pending = new System.Text.StringBuilder();
        private static string _logPath;
        private static float _nextFlushAt;

        public static void Tee(string line)
        {
            if (!Active || line == null) return;
            lock (_pending)
            {
                if (_pending.Length > 64 * 1024) return;   // runaway guard
                _pending.Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("  ")
                        .Append(line).Append(Environment.NewLine);
            }
        }

        /// <summary>Batched, because this is called from the game's own log path.</summary>
        private static void FlushLog()
        {
            if (!Active) return;
            if (Time.realtimeSinceStartup < _nextFlushAt) return;
            _nextFlushAt = Time.realtimeSinceStartup + 1f;

            string chunk;
            lock (_pending)
            {
                if (_pending.Length == 0) return;
                chunk = _pending.ToString();
                _pending.Length = 0;
            }

            try
            {
                if (_logPath == null)
                {
                    Directory.CreateDirectory(Folder);
                    _logPath = Path.Combine(Folder, "log_window" + (Slot + 1) + ".txt");
                    File.WriteAllText(_logPath, "TcgMultiplayer " + Plugin.Version + " — "
                                      + LanAddressing.NameForSlot(Slot) + Environment.NewLine
                                      + "started " + DateTime.Now + Environment.NewLine
                                      + new string('-', 60) + Environment.NewLine);
                }
                File.AppendAllText(_logPath, chunk);
            }
            catch { /* a lost log line is not worth a crash */ }
        }

        public static void Stop()
        {
            try { if (Lobby != null) Lobby.LeaveLobby(LanLobbyBackend.TheLobby); } catch { }
            try { if (Transport != null) Transport.Dispose(); } catch { }
            Transport = null;
            Lobby = null;
            Active = false;
        }

        public static string Status
        {
            get
            {
                if (!Active) return Refusal != null ? "off — " + Refusal : "off";
                return LanAddressing.NameForSlot(Slot)
                     + " · " + (Lobby != null ? Lobby.LiveWindows : 0) + " window(s) seen"
                     + " · " + Game.SaveBlock.Status;
            }
        }
    }
}
