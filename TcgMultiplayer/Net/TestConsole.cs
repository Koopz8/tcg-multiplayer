using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using HutongGames.PlayMaker;
using TcgMultiplayer.Game;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TcgMultiplayer.Net
{
    /// <summary>
    /// A file-driven console for local test mode, so a test can be run without
    /// anyone at the keyboard.
    ///
    /// Only with --tcgmp-lan AND --tcgmp-console on the command line. Each
    /// window polls TcgMultiplayer_LocalTest\cmd_windowN.txt; every line in it
    /// is one command, the file is deleted once read, and what each command
    /// says goes to out_windowN.txt. Commands can click the game's UI buttons,
    /// send PlayMaker events, move the player, take screenshots, and write a
    /// timed record of what a machine's bodies and spawned parts are doing, so
    /// the owner's side and the watcher's side can be compared line by line.
    ///
    /// Nothing here runs in a normal game: no flag, no console.
    /// </summary>
    internal static class TestConsole
    {
        public const string Flag = "--tcgmp-console";

        private static int _on = -1;
        private static float _nextPoll;
        private static string _cmdPath, _outPath;
        private static Func<IEnumerable<Machine>> _machines;
        private static Func<Transform> _player;
        private static float _waitUntil = -1f;
        private static readonly Queue<string> _queue = new Queue<string>();

        public static bool Active { get { return _on == 1; } }
        internal static MachineDirector Director;

        public static void Tick(Func<IEnumerable<Machine>> machines, Func<Transform> player)
        {
            if (_on == 0) return;
            if (_on < 0)
            {
                if (!LocalTest.Active || LocalTest.Slot < 0) return;
                _on = HasArg(Flag) ? 1 : 0;
                if (_on == 0) return;
                _cmdPath = Path.Combine(LocalTest.Folder, "cmd_window" + (LocalTest.Slot + 1) + ".txt");
                _outPath = Path.Combine(LocalTest.Folder, "out_window" + (LocalTest.Slot + 1) + ".txt");
                try { File.WriteAllText(_outPath, "console up " + DateTime.Now.ToString("o") + Environment.NewLine); } catch { }
                // Two windows side by side: the one without focus has to keep
                // running or the watcher's copy never moves.
                Application.runInBackground = true;
                Plugin.Log("Test console on: " + _cmdPath);
                try { Plugin.Log("Test console input: " + FakeInput.Install(new HarmonyLib.Harmony("tcgmp.testconsole.input"))); }
                catch (Exception e) { Plugin.Warn("Test console input not installed: " + e.Message); }
            }
            _machines = machines;
            _player = player;

            TickWatches();
            TickTraces();

            if (Time.realtimeSinceStartup >= _nextPoll)
            {
                _nextPoll = Time.realtimeSinceStartup + 0.5f;
                try
                {
                    if (File.Exists(_cmdPath))
                    {
                        var lines = File.ReadAllLines(_cmdPath);
                        File.Delete(_cmdPath);
                        foreach (var l in lines) if (l.Trim().Length > 0) _queue.Enqueue(l.Trim());
                    }
                }
                catch { }
            }

            while (_queue.Count > 0)
            {
                if (_waitUntil > 0f && Time.realtimeSinceStartup < _waitUntil) return;
                _waitUntil = -1f;
                var line = _queue.Dequeue();
                string result;
                try { result = Run(line); }
                catch (Exception ex) { result = "ERROR " + ex.GetType().Name + ": " + ex.Message; }
                Out("> " + line + Environment.NewLine + result);
            }
        }

        private static bool HasArg(string flag)
        {
            foreach (var a in Environment.GetCommandLineArgs())
                if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static void Out(string s)
        {
            try { File.AppendAllText(_outPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + Environment.NewLine); } catch { }
        }

        // ------------------------------------------------------------ commands

        private static string Run(string line)
        {
            var sp = line.IndexOf(' ');
            var cmd = (sp < 0 ? line : line.Substring(0, sp)).ToLowerInvariant();
            var rest = sp < 0 ? "" : line.Substring(sp + 1).Trim();
            var a = SplitArgs(rest);
            switch (cmd)
            {
                case "wait":
                    _waitUntil = Time.realtimeSinceStartup + F(a[0]);
                    return "waiting " + a[0] + "s";
                case "log": Plugin.Log("[console] " + rest); return "ok";
                case "shot": return Shot(a.Count > 0 ? a[0] : "shot");
                case "scenes": return Scenes();
                case "inventory": return Inventory();
                case "hold": return FakeInput.Press(a[0], a.Count > 1 ? F(a[1]) : 0.5f, a.Count > 2 ? F(a[2]) : 0f);
                case "tap": return FakeInput.Press(a[0], 0.08f, 0f);
                case "release": return FakeInput.Release(a.Count > 0 ? a[0] : "*");
                case "actions": return FakeInput.Actions();
                case "seen": return FakeInput.SeenList();
                case "inputs": return Inputs(a[0]);
                case "find": return Find(a[0], a.Count > 1 && a[1] == "all", a.Count > 2 ? I(a[2]) : 200);
                case "tree": return Tree(a[0], a.Count > 1 ? I(a[1]) : 3);
                case "buttons": return Buttons(a.Count > 0 ? a[0] : null);
                case "click": return Click(rest);
                case "press": return Press(rest);
                case "fsms": return Fsms(a[0], a.Count > 1 && a[1] == "full");
                case "event": return Event(a[0], a[1], a[2]);
                case "setstate": return SetState(a[0], a[1], a[2]);
                case "vars": return Vars(a[0], a[1]);
                case "tf": { var t = Need(a[0]); return PathOf(t) + " pos " + V(t.position) + " lpos " + V(t.localPosition) + " leul " + V(t.localEulerAngles) + " eul " + V(t.eulerAngles) + " frame " + Time.frameCount; }
                case "ridealong":
                {
                    if (Director == null) return "no director";
                    var m = FindMachine(a[0]);
                    if (m == null) return "no machine like " + a[0];
                    Director.RequestRide(m);
                    return "asked: " + Director.Ride.Status;
                }
                case "leaveride": if (Director == null) return "no director"; Director.LeaveRide(); return "left: " + Director.Ride.Status;
                case "fields":
                {
                    var t = Need(a[0]);
                    var c = t.GetComponent(a[1]);
                    if (c == null) return "no " + a[1];
                    var sb = new System.Text.StringBuilder();
                    const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                    for (var ty = c.GetType(); ty != null && ty != typeof(MonoBehaviour) && ty != typeof(Component); ty = ty.BaseType)
                        foreach (var f in ty.GetFields(F | System.Reflection.BindingFlags.DeclaredOnly))
                        {
                            object v; try { v = f.GetValue(c); } catch { continue; }
                            if (v is UnityEngine.Object || v is System.Collections.ICollection) continue;
                            sb.Append(f.Name).Append('=').Append(Convert.ToString(v, CultureInfo.InvariantCulture)).Append("  ");
                        }
                    return sb.ToString();
                }
                case "push":
                {
                    var r = Need(a[0]).GetComponent<Rigidbody>();
                    if (r == null) return "no rigidbody";
                    r.WakeUp();
                    r.AddForce(new Vector3(F(a[1]), F(a[2]), F(a[3])), ForceMode.VelocityChange);
                    return "pushed; v now " + V(r.velocity);
                }
                case "wheels":
                {
                    var t = Need(a[0]);
                    var wt = Type.GetType("UnityEngine.WheelCollider, UnityEngine.VehiclesModule");
                    if (wt == null) return "no WheelCollider type";
                    var sb = new System.Text.StringBuilder();
                    foreach (var w in t.GetComponentsInChildren(wt, true))
                    {
                        Func<string, object> P = n => { var pi = wt.GetProperty(n); return pi != null ? pi.GetValue(w, null) : null; };
                        sb.Append(w.name).Append(!((Collider)w).enabled ? " OFF" : "")
                          .Append(" motor=").Append(Convert.ToSingle(P("motorTorque")).ToString("0"))
                          .Append(" brake=").Append(Convert.ToSingle(P("brakeTorque")).ToString("0"))
                          .Append(" rpm=").Append(Convert.ToSingle(P("rpm")).ToString("0"))
                          .Append((bool)P("isGrounded") ? " grounded" : " AIR").Append(" | ");
                    }
                    return sb.ToString();
                }
                case "enable":
                {
                    var b = Need(a[0]).GetComponent(a[1]) as Behaviour;
                    if (b == null) return "no behaviour " + a[1];
                    b.enabled = a[2] == "1" || a[2] == "true";
                    return a[1] + ".enabled = " + b.enabled;
                }
                case "setkin":
                {
                    var r = Need(a[0]).GetComponent<Rigidbody>();
                    if (r == null) return "no rigidbody";
                    r.isKinematic = a[1] == "1" || a[1] == "true";
                    return "isKinematic = " + r.isKinematic;
                }
                case "comps":
                {
                    var t = Need(a[0]);
                    var sb = new System.Text.StringBuilder();
                    foreach (var c in t.GetComponents<Component>())
                    {
                        if (c == null) continue;
                        var b = c as Behaviour; var col = c as Collider;
                        sb.Append(c.GetType().Name).Append(b != null ? (b.enabled ? "" : " (DISABLED)") : col != null ? (col.enabled ? "" : " (DISABLED)") : "").Append(", ");
                    }
                    return sb.ToString();
                }
                case "rb":
                {
                    var t = Need(a[0]);
                    var sb = new System.Text.StringBuilder();
                    foreach (var r in t.GetComponentsInChildren<Rigidbody>(true))
                        sb.Append(PathOf(r.transform)).Append(r.isKinematic ? " KINEMATIC" : " dynamic").Append(" v=").Append(V(r.velocity)).Append(" c=").Append(r.constraints).Append(r.IsSleeping() ? " asleep" : "").Append(" m=").Append(r.mass).Append(r.detectCollisions ? "" : " nocollide").Append(" pos=").Append(V(r.position)).Append(" drag=").Append(r.drag).Append("/").Append(r.angularDrag).Append(r.useGravity ? "" : " nograv").Append(" interp=").Append(r.interpolation).Append(" com=").Append(V(r.centerOfMass)).Append(" it=").Append(V(r.inertiaTensor)).Append(r.gameObject.activeInHierarchy ? "" : " (off)").AppendLine();
                    return sb.ToString();
                }
                case "rides": return Plugin.Rides != null ? Plugin.Rides.Report() : "no rides";
                case "bots": return Plugin.Bots != null ? Plugin.Bots.Report() : "no bots";
                case "sky": return Plugin.Clock != null ? Plugin.Clock.Report() : "no clock";
                case "globals": return Globals(a.Count > 0 ? a[0] : "");
                case "setvar": return SetVar(a[0], a[1], a[2], a[3]);
                case "setglobal": return SetGlobal(a[0], a[1]);
                case "active": { var t = Need(a[0]); t.gameObject.SetActive(a[1] == "1" || a[1] == "true"); return "ok"; }
                case "player": return PlayerInfo();
                case "tp": return Teleport(new Vector3(F(a[0]), F(a[1]), F(a[2])), a.Count > 3 ? F(a[3]) : float.NaN);
                case "tpto": return TeleportTo(a[0], a.Count > 1 ? F(a[1]) : 1.5f);
                case "look": return Look(a[0]);
                case "machines": return Machines(a.Count > 0 ? a[0] : null);
                case "watch": return Watch(a[0], a.Count > 1 ? F(a[1]) : 30f, a.Count > 2 ? F(a[2]) : 0.5f);
                case "snap": return Snap(a[0]);
                case "standins": return StandIns();
                case "trace": return Trace(a[0], a[1], a.Count > 2 ? F(a[2]) : 60f);
                case "whosends": return WhoSends(rest);
                case "acts": return Acts(a[0], a[1], a[2]);
                case "aligned": return Aligned(a.Count > 0 ? a[0] : "", a.Count > 1 ? int.Parse(a[1]) : 20);
                case "testspawn": return TestSpawn(rest);
                case "checkspawn": return CheckSpawn();
                case "quit": Application.Quit(); return "quitting";
                default: return "unknown command";
            }
        }

        private static List<string> SplitArgs(string s)
        {
            // "quoted words" stay together; paths have spaces in them.
            var r = new List<string>();
            var sb = new StringBuilder();
            bool q = false;
            foreach (var ch in s)
            {
                if (ch == '"') { q = !q; continue; }
                if (ch == ' ' && !q) { if (sb.Length > 0) { r.Add(sb.ToString()); sb.Length = 0; } continue; }
                sb.Append(ch);
            }
            if (sb.Length > 0) r.Add(sb.ToString());
            return r;
        }

        private static float F(string s) { return float.Parse(s, CultureInfo.InvariantCulture); }
        private static int I(string s) { return int.Parse(s, CultureInfo.InvariantCulture); }
        private static string V(Vector3 v) { return string.Format(CultureInfo.InvariantCulture, "({0:0.###},{1:0.###},{2:0.###})", v.x, v.y, v.z); }

        // ------------------------------------------------------------ paths

        private static IEnumerable<GameObject> Roots()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (!sc.isLoaded) continue;
                foreach (var g in sc.GetRootGameObjects()) yield return g;
            }
            // DontDestroyOnLoad lives in a scene SceneManager doesn't list.
            foreach (var t in Resources.FindObjectsOfTypeAll<Transform>())
            {
                if (t == null || t.parent != null || t.hideFlags != HideFlags.None) continue;
                var sc = t.gameObject.scene;
                if (sc.IsValid() && sc.name == "DontDestroyOnLoad") yield return t.gameObject;
            }
        }

        public static string PathOf(Transform t)
        {
            var parts = new List<string>();
            while (t != null)
            {
                string n = t.name;
                var p = t.parent;
                if (p != null)
                {
                    int idx = 0;
                    for (int i = 0; i < p.childCount; i++)
                    {
                        var c = p.GetChild(i);
                        if (c == t) break;
                        if (c.name == n) idx++;
                    }
                    if (idx > 0) n += "#" + idx;
                }
                parts.Add(n);
                t = p;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        /// <summary>"A/B#1/C": names from a scene root down, #n for the nth of a name.</summary>
        private static Transform Resolve(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            var segs = path.Split('/');
            Transform cur = null;
            for (int s = 0; s < segs.Length; s++)
            {
                string name = segs[s];
                int want = 0;
                int h = name.LastIndexOf('#');
                if (h > 0 && int.TryParse(name.Substring(h + 1), out want)) name = name.Substring(0, h);
                else want = 0;
                Transform found = null;
                int seen = 0;
                if (cur == null)
                {
                    foreach (var g in Roots())
                        if (g.name == name) { if (seen == want) { found = g.transform; break; } seen++; }
                }
                else
                {
                    for (int i = 0; i < cur.childCount; i++)
                    {
                        var c = cur.GetChild(i);
                        // "*" is any child: Stackem Up's row is Panel_3ROW, 2ROW or 1ROW depending on what's left.
                        if (c.name == name || (name == "*" && c.gameObject.activeSelf)) { if (seen == want) { found = c; break; } seen++; }
                    }
                }
                if (found == null) return null;
                cur = found;
            }
            return cur;
        }

        private static Transform Need(string path)
        {
            var t = Resolve(path);
            if (t == null) throw new Exception("no object at " + path);
            return t;
        }

        private static string Comps(GameObject g)
        {
            var sb = new StringBuilder();
            foreach (var c in g.GetComponents<Component>())
            {
                if (c == null || c is Transform) continue;
                var n = c.GetType().Name;
                if (c is PlayMakerFSM) n = "FSM:" + ((PlayMakerFSM)c).FsmName + "@" + Safe(() => ((PlayMakerFSM)c).ActiveStateName);
                sb.Append(sb.Length > 0 ? "," : "").Append(n);
            }
            return sb.ToString();
        }

        private static string Safe(Func<string> f) { try { return f() ?? ""; } catch { return "?"; } }

        // ------------------------------------------------------------ looking

        private static string Scenes()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                sb.Append("scene ").Append(sc.name).Append(sc.isLoaded ? "" : " (not loaded)").AppendLine();
                if (!sc.isLoaded) continue;
                foreach (var g in sc.GetRootGameObjects())
                    sb.Append("  ").Append(g.activeSelf ? "" : "[off] ").Append(g.name).Append("  children=").Append(g.transform.childCount).AppendLine();
            }
            var pl = _player != null ? _player() : null;
            sb.Append("player: ").Append(pl != null ? V(pl.position) : "none");
            return sb.ToString();
        }

        /// <summary>Which Rewired actions the FSMs under a path read, by state, so a script knows what to press.</summary>
        private static string Inputs(string path)
        {
            var t = Need(path);
            var sb = new StringBuilder();
            foreach (var f in t.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                Fsm fsm; try { fsm = f.Fsm; } catch { continue; }
                if (fsm == null || fsm.States == null) continue;
                foreach (var st in fsm.States)
                {
                    FsmStateAction[] acts; try { acts = st.Actions; } catch { continue; }
                    if (acts == null) continue;
                    foreach (var ac in acts)
                    {
                        if (ac == null) continue;
                        var ty = ac.GetType();
                        if (ty.Name.IndexOf("Rewired", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var bits = new List<string>();
                        foreach (var fi in ty.GetFields(BindingFlags.Public | BindingFlags.Instance))
                        {
                            object v; try { v = fi.GetValue(ac); } catch { continue; }
                            if (v == null) continue;
                            string sv = null;
                            if (v is FsmString) sv = ((FsmString)v).Value;
                            else if (v is string) sv = (string)v;
                            else if (v is FsmEvent) sv = "->" + ((FsmEvent)v).Name;
                            else if (v is FsmInt && fi.Name.IndexOf("action", StringComparison.OrdinalIgnoreCase) >= 0) sv = "#" + ((FsmInt)v).Value;
                            if (!string.IsNullOrEmpty(sv)) bits.Add(fi.Name + "=" + sv);
                        }
                        sb.Append(PathOf(f.transform)).Append(" [").Append(f.FsmName).Append("] \"").Append(st.Name).Append("\" ")
                          .Append(ty.Name).Append(" ").Append(string.Join(" ", bits.ToArray())).AppendLine();
                    }
                }
            }
            return sb.Length == 0 ? "no Rewired reads under " + path : sb.ToString();
        }

        /// <summary>Every object in the scene, active or not, that carries a machine controller FSM.</summary>
        private static string Inventory()
        {
            var sb = new StringBuilder();
            int n = 0;
            foreach (var g in Roots())
                foreach (var f in g.GetComponentsInChildren<PlayMakerFSM>(true))
                {
                    if (f == null || f.FsmName != MachineRegistry.ControllerFsmName) continue;
                    n++;
                    string st; try { st = f.ActiveStateName; } catch { st = "?"; }
                    sb.Append(f.gameObject.activeInHierarchy ? "" : "[off] ").Append(PathOf(f.transform)).Append("  @").Append(st)
                      .Append("  ").Append(V(f.transform.position)).AppendLine();
                }
            return n + " controllers" + Environment.NewLine + sb;
        }

        private static string Find(string sub, bool includeInactive, int cap)
        {
            var sb = new StringBuilder();
            int n = 0;
            foreach (var g in Roots()) FindIn(g.transform, sub, includeInactive, sb, ref n, cap);
            return n + " found" + Environment.NewLine + sb;
        }

        private static void FindIn(Transform t, string sub, bool inactive, StringBuilder sb, ref int n, int cap)
        {
            if (n >= cap) return;
            if (!inactive && !t.gameObject.activeInHierarchy) return;
            if (t.name.IndexOf(sub, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                n++;
                sb.Append(t.gameObject.activeInHierarchy ? "" : "[off] ").Append(PathOf(t)).Append("  ").Append(V(t.position))
                  .Append("  ").Append(Comps(t.gameObject)).AppendLine();
            }
            for (int i = 0; i < t.childCount; i++) FindIn(t.GetChild(i), sub, inactive, sb, ref n, cap);
        }

        private static string Tree(string path, int depth)
        {
            var t = Need(path);
            var sb = new StringBuilder();
            TreeIn(t, 0, depth, sb);
            return sb.ToString();
        }

        private static void TreeIn(Transform t, int d, int max, StringBuilder sb)
        {
            sb.Append(new string(' ', d * 2)).Append(t.gameObject.activeSelf ? "" : "[off] ").Append(t.name)
              .Append("  lp=").Append(V(t.localPosition)).Append("  ").Append(Comps(t.gameObject)).AppendLine();
            if (d >= max) { if (t.childCount > 0) sb.Append(new string(' ', d * 2 + 2)).Append("... ").Append(t.childCount).Append(" children").AppendLine(); return; }
            for (int i = 0; i < t.childCount; i++) TreeIn(t.GetChild(i), d + 1, max, sb);
        }

        private static Type _buttonType;
        private static Type ButtonType()
        {
            if (_buttonType != null) return _buttonType;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { _buttonType = asm.GetType("UnityEngine.UI.Button", false); } catch { }
                if (_buttonType != null) break;
            }
            return _buttonType;
        }

        private static string LabelOf(Transform t)
        {
            foreach (var c in t.GetComponentsInChildren<Component>(false))
            {
                if (c == null) continue;
                var n = c.GetType().Name;
                if (n != "Text" && n != "TextMeshProUGUI" && n != "TextMeshPro") continue;
                var p = c.GetType().GetProperty("text");
                if (p == null) continue;
                try { var s = p.GetValue(c, null) as string; if (!string.IsNullOrEmpty(s)) return s.Replace("\n", " ").Trim(); } catch { }
            }
            return "";
        }

        private static string Buttons(string sub)
        {
            var ty = ButtonType();
            if (ty == null) return "no UI module";
            var sb = new StringBuilder();
            var all = UnityEngine.Object.FindObjectsOfType(ty);
            foreach (var o in all)
            {
                var c = o as Component;
                if (c == null || !c.gameObject.activeInHierarchy) continue;
                var path = PathOf(c.transform);
                var label = LabelOf(c.transform);
                if (sub != null && path.IndexOf(sub, StringComparison.OrdinalIgnoreCase) < 0
                    && label.IndexOf(sub, StringComparison.OrdinalIgnoreCase) < 0) continue;
                bool inter = true;
                try { inter = (bool)ty.GetMethod("IsInteractable").Invoke(c, null); } catch { }
                sb.Append(inter ? "" : "[disabled] ").Append(path).Append("  \"").Append(label).Append("\"").AppendLine();
            }
            return sb.Length == 0 ? "no buttons" : sb.ToString();
        }

        private static string Click(string path)
        {
            var t = Need(path);
            var ty = ButtonType();
            var b = ty != null ? t.GetComponent(ty) : null;
            if (b == null) return "no Button on " + path;
            var ev = ty.GetProperty("onClick").GetValue(b, null) as UnityEngine.Events.UnityEvent;
            if (ev == null) return "no onClick";
            ev.Invoke();
            return "clicked";
        }

        /// <summary>Click the first active, interactable button whose label or name matches.</summary>
        private static string Press(string label)
        {
            var ty = ButtonType();
            if (ty == null) return "no UI module";
            foreach (var o in UnityEngine.Object.FindObjectsOfType(ty))
            {
                var c = o as Component;
                if (c == null || !c.gameObject.activeInHierarchy) continue;
                bool inter = true;
                try { inter = (bool)ty.GetMethod("IsInteractable").Invoke(c, null); } catch { }
                if (!inter) continue;
                var l = LabelOf(c.transform);
                if (!string.Equals(l, label, StringComparison.OrdinalIgnoreCase) && !string.Equals(c.name, label, StringComparison.OrdinalIgnoreCase)) continue;
                var ev = ty.GetProperty("onClick").GetValue(c, null) as UnityEngine.Events.UnityEvent;
                if (ev == null) return "no onClick";
                ev.Invoke();
                return "pressed " + PathOf(c.transform);
            }
            return "no button " + label;
        }

        private static IEnumerable<PlayMakerFSM> FsmsOn(Transform t, string fsmName)
        {
            foreach (var f in t.GetComponents<PlayMakerFSM>())
                if (f != null && (fsmName == "*" || f.FsmName == fsmName)) yield return f;
        }

        private static string Fsms(string path, bool full)
        {
            var t = Need(path);
            var sb = new StringBuilder();
            foreach (var f in t.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                if (f == null) continue;
                sb.Append(PathOf(f.transform)).Append("  [").Append(f.FsmName).Append("] ")
                  .Append(f.enabled ? "" : "(disabled) ").Append("@").Append(Safe(() => f.ActiveStateName)).AppendLine();
                if (!full) continue;
                try
                {
                    foreach (var g in f.FsmGlobalTransitions)
                        sb.Append("    global ").Append(g.EventName).Append(" -> ").Append(g.ToState).AppendLine();
                    foreach (var st in f.FsmStates)
                    {
                        sb.Append("    state \"").Append(st.Name).Append("\"");
                        foreach (var tr in st.Transitions) sb.Append("  ").Append(tr.EventName).Append("->").Append(tr.ToState);
                        sb.Append("  actions=");
                        foreach (var ac in st.Actions) if (ac != null) sb.Append(ac.GetType().Name).Append(",");
                        sb.AppendLine();
                    }
                }
                catch (Exception ex) { sb.Append("    (couldn't read: ").Append(ex.Message).Append(")").AppendLine(); }
            }
            return sb.ToString();
        }

        private static string Event(string path, string fsm, string evt)
        {
            var t = Need(path);
            int n = 0;
            foreach (var f in FsmsOn(t, fsm)) { f.SendEvent(evt); n++; }
            return "sent to " + n;
        }

        private static string SetState(string path, string fsm, string state)
        {
            var t = Need(path);
            int n = 0;
            foreach (var f in FsmsOn(t, fsm)) { f.Fsm.SetState(state); n++; }
            return "set on " + n;
        }

        private static string Vars(string path, string fsm)
        {
            var t = Need(path);
            var sb = new StringBuilder();
            foreach (var f in FsmsOn(t, fsm))
            {
                sb.Append("[").Append(f.FsmName).Append("]").AppendLine();
                foreach (var v in f.FsmVariables.GetAllNamedVariables())
                    sb.Append("  ").Append(v.VariableType).Append(" ").Append(v.Name).Append(" = ").Append(Safe(() => v.ToString())).AppendLine();
            }
            return sb.ToString();
        }

        /// <summary>PlayMaker globals whose name contains any of the |-separated parts ("" lists all).</summary>
        private static string Globals(string sub)
        {
            var parts = sub.Split('|');
            var sb = new StringBuilder();
            int n = 0;
            foreach (var v in FsmVariables.GlobalVariables.GetAllNamedVariables())
            {
                bool hit = sub.Length == 0;
                foreach (var p in parts) if (p.Length > 0 && v.Name.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0) hit = true;
                if (!hit) continue;
                n++;
                sb.Append(v.VariableType).Append(" ").Append(v.Name).Append(" = ").Append(Safe(() => v.ToString())).AppendLine();
            }
            return n + " globals" + Environment.NewLine + sb;
        }

        private static string SetGlobal(string name, string value)
        {
            var g = HutongGames.PlayMaker.FsmVariables.GlobalVariables;
            var vi = g.FindFsmInt(name); if (vi != null) { vi.Value = I(value); return name + " = " + vi.Value; }
            var vf = g.FindFsmFloat(name); if (vf != null) { vf.Value = F(value); return name + " = " + vf.Value; }
            var vb = g.FindFsmBool(name); if (vb != null) { vb.Value = value == "1" || value == "true"; return name + " = " + vb.Value; }
            var vs = g.FindFsmString(name); if (vs != null) { vs.Value = value; return name + " = " + vs.Value; }
            return "no global " + name;
        }

        private static string SetVar(string path, string fsm, string name, string value)
        {
            var t = Need(path);
            int n = 0;
            foreach (var f in FsmsOn(t, fsm))
            {
                var vs = f.FsmVariables;
                var vi = vs.FindFsmInt(name); if (vi != null) { vi.Value = I(value); n++; continue; }
                var vf = vs.FindFsmFloat(name); if (vf != null) { vf.Value = F(value); n++; continue; }
                var vb = vs.FindFsmBool(name); if (vb != null) { vb.Value = value == "1" || value == "true"; n++; continue; }
                var vstr = vs.FindFsmString(name); if (vstr != null) { vstr.Value = value; n++; continue; }
            }
            return "set on " + n;
        }

        // ------------------------------------------------------------ the player

        private static string PlayerInfo()
        {
            var p = _player != null ? _player() : null;
            if (p == null) return "no player";
            var cam = Camera.main;
            return "player " + V(p.position) + " yaw " + p.eulerAngles.y.ToString("0", CultureInfo.InvariantCulture)
                   + (cam != null ? "  camera " + PathOf(cam.transform) + " " + V(cam.transform.position) : "");
        }

        private static string Teleport(Vector3 to, float yaw)
        {
            var p = _player != null ? _player() : null;
            if (p == null) return "no player";
            var cc = p.GetComponent<CharacterController>();
            bool was = cc != null && cc.enabled;
            if (cc != null) cc.enabled = false;
            p.position = to;
            if (!float.IsNaN(yaw)) p.rotation = Quaternion.Euler(0f, yaw, 0f);
            if (cc != null) cc.enabled = was;
            var rb = p.GetComponent<Rigidbody>();
            if (rb != null) { rb.position = to; rb.velocity = Vector3.zero; }
            return "now at " + V(p.position);
        }

        private static string TeleportTo(string path, float dist)
        {
            var t = Need(path);
            // Stand in front of it: along its forward, at floor height.
            var fwd = t.forward; fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
            fwd.Normalize();
            // Carnival booths face their back wall out over the edge of the
            // world: standing "in front" dropped the player off the map and the
            // game put them back inside the arcade. Take the first side with
            // floor under it.
            var right = Vector3.Cross(Vector3.up, fwd);
            foreach (var dir in new[] { fwd, -fwd, right, -right })
            {
                var cand = t.position + dir * dist;
                RaycastHit hit;
                if (!Physics.Raycast(cand + Vector3.up * 2f, Vector3.down, out hit, 8f, ~0, QueryTriggerInteraction.Ignore)) continue;
                if (hit.point.y < t.position.y - 3f) continue;
                // Stand on that floor, not at the machine's pivot height: a
                // booth's pivot is under the ground, and a player put there
                // falls out of the world.
                cand.y = hit.point.y + 1.0f;   // the player's pivot is its middle, 0.9 m up
                return Teleport(cand, Quaternion.LookRotation(-dir).eulerAngles.y) + (dir == fwd ? "" : " (front had no floor; used another side)");
            }
            var at = t.position + fwd * dist;
            return Teleport(at, Quaternion.LookRotation(-fwd).eulerAngles.y) + " (no floor found on any side)";
        }

        private static string Look(string path)
        {
            var t = Need(path);
            var p = _player != null ? _player() : null;
            if (p == null) return "no player";
            var d = t.position - p.position; d.y = 0f;
            if (d.sqrMagnitude > 0.0001f) p.rotation = Quaternion.LookRotation(d);
            return "facing " + p.eulerAngles.y.ToString("0", CultureInfo.InvariantCulture);
        }

        private static string Shot(string name)
        {
            var ty = Type.GetType("UnityEngine.ScreenCapture, UnityEngine.ScreenCaptureModule", false);
            if (ty == null) return "no ScreenCapture";
            var file = Path.Combine(LocalTest.Folder, "shot_window" + (LocalTest.Slot + 1) + "_" + name + ".png");
            ty.GetMethod("CaptureScreenshot", new[] { typeof(string) }).Invoke(null, new object[] { file });
            return "saving " + file;
        }

        // ------------------------------------------------------------ machines

        private static Machine FindMachine(string label)
        {
            if (_machines == null) return null;
            Machine best = null;
            uint wantId = 0;
            // "id:1423124002" picks one machine when several share a label (FOOD MACHINE 1).
            bool byId = label.StartsWith("id:", StringComparison.Ordinal) && uint.TryParse(label.Substring(3), out wantId);

            foreach (var m in _machines())
            {
                if (m == null || m.Root == null) continue;
                if (byId) { if (m.Id == wantId) return m; continue; }
                if (string.Equals(m.Label, label, StringComparison.OrdinalIgnoreCase)) return m;
                if (best == null && m.Label != null && m.Label.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0) best = m;
            }
            return best;
        }

        private static string Machines(string sub)
        {
            if (_machines == null) return "no registry";
            var sb = new StringBuilder();
            foreach (var m in _machines())
            {
                if (m == null || m.Root == null) continue;
                if (sub != null && (m.Label ?? "").IndexOf(sub, StringComparison.OrdinalIgnoreCase) < 0) continue;
                sb.Append(m.Label).Append("  id=").Append(m.Id).Append("  ").Append(V(m.Root.position))
                  .Append("  play=").Append(PathOf(m.Play))
                  .Append(m.OwnedByMe ? "  [mine]" : m.Owner != 0 ? "  [owner " + m.OwnerName + "]" : "")
                  .Append("  ctrl@").Append(m.Controller != null ? Safe(() => m.Controller.ActiveStateName) : "-")
                  .AppendLine();
            }
            return sb.ToString();
        }

        // A timed record of a machine: one block per sample, every body, every
        // spawned "(Clone)" under it, every unparented 2D clone near it. The
        // owner's and the watcher's files can be laid side by side.
        private sealed class WatchJob { public Machine M; public string Label; public float Until, Every, Next; public string File; public int Samples; }
        private static readonly List<WatchJob> _watches = new List<WatchJob>();

        private static string Watch(string label, float seconds, float every)
        {
            var m = FindMachine(label);
            if (m == null) return "no machine like " + label;
            var j = new WatchJob
            {
                M = m, Label = m.Label, Until = Time.realtimeSinceStartup + seconds, Every = every,
                File = Path.Combine(LocalTest.Folder, "watch_window" + (LocalTest.Slot + 1) + "_" + Clean(m.Label) + ".txt")
            };
            try { System.IO.File.WriteAllText(j.File, "watch " + m.Label + " from window " + (LocalTest.Slot + 1) + " " + DateTime.Now.ToString("o") + Environment.NewLine); } catch { }
            _watches.Add(j);
            return "watching " + m.Label + " for " + seconds + "s into " + j.File;
        }

        private static string Snap(string label)
        {
            var m = FindMachine(label);
            if (m == null) return "no machine like " + label;
            return Describe(m);
        }

        /// <summary>What the watcher side is holding: physics stand-ins and loose-item copies, alive or not.</summary>
        private static string StandIns()
        {
            if (Director == null) return "no director";
            var sb = new StringBuilder();
            const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
            var watched = typeof(PhysicsReplicator).GetField("_watched", F).GetValue(Director.Physics) as System.Collections.IDictionary;
            foreach (System.Collections.DictionaryEntry e in watched)
            {
                var w = e.Value;
                var si = w.GetType().GetField("StandIns").GetValue(w) as Dictionary<string, Rigidbody>;
                sb.Append("physics ").Append(e.Key).Append(": ").Append(si.Count).Append(" stand-ins").AppendLine();
                foreach (var kv in si)
                {
                    var rb = kv.Value;
                    sb.Append("  ").Append(kv.Key).Append(" -> ");
                    if (rb == null) { sb.Append((object)rb == null ? "null" : "DESTROYED").AppendLine(); continue; }
                    var r = rb.GetComponentInChildren<Renderer>(true);
                    sb.Append(rb.name).Append(" ").Append(V(rb.transform.position)).Append(rb.gameObject.activeInHierarchy ? " on" : " OFF")
                      .Append(r == null ? " norenderer" : r.enabled ? " drawn" : " undrawn").Append(" parent=").Append(rb.transform.parent != null ? rb.transform.parent.name : "-").AppendLine();
                }
            }
            var theirs = typeof(LooseItems).GetField("_theirs", F).GetValue(Director.Items) as System.Collections.IDictionary;
            foreach (System.Collections.DictionaryEntry e in theirs)
            {
                var d = e.Value as System.Collections.IDictionary;
                sb.Append("loose from ").Append(e.Key).Append(": ").Append(d.Count).AppendLine();
                foreach (System.Collections.DictionaryEntry it in d)
                {
                    var go = it.Value.GetType().GetField("Go").GetValue(it.Value) as GameObject;
                    sb.Append("  ").Append(it.Key).Append(" -> ").Append(go == null ? "gone" : go.name + " " + V(go.transform.position) + (go.activeInHierarchy ? " on" : " OFF")).AppendLine();
                }
            }
            return sb.ToString();
        }

        /// <summary>The watcher's slot table for a machine: which body each owner slot drives, where it's told to be and where it is.</summary>
        private static string Aligned(string sub, int max)
        {
            if (Director == null) return "no director";
            const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
            const BindingFlags P = BindingFlags.Public | BindingFlags.Instance;
            var watched = typeof(PhysicsReplicator).GetField("_watched", F).GetValue(Director.Physics) as System.Collections.IDictionary;
            var sb = new StringBuilder();
            foreach (System.Collections.DictionaryEntry e in watched)
            {
                var w = e.Value;
                string label = w.GetType().GetField("Label", P | F) != null ? (string)w.GetType().GetField("Label", P | F).GetValue(w) : "?";
                if (sub.Length > 0 && (label == null || label.IndexOf(sub, StringComparison.OrdinalIgnoreCase) < 0)) continue;
                var al = (System.Collections.IList)w.GetType().GetField("Aligned").GetValue(w);
                var tg = (System.Collections.IList)w.GetType().GetField("Targets").GetValue(w);
                sb.Append(label).Append(": ").Append(al.Count).Append(" slots, ").Append(tg.Count).AppendLine(" targets");
                int far = 0;
                for (int i = 0; i < al.Count; i++)
                {
                    var rb = al[i] as Rigidbody;
                    object t = i < tg.Count ? tg[i] : null;
                    Vector3 tp = t != null ? (Vector3)t.GetType().GetField("Pos").GetValue(t) : Vector3.zero;
                    float at = t != null ? (float)t.GetType().GetField("At").GetValue(t) : -1f;
                    float d = rb != null ? Vector3.Distance(rb.transform.position, tp) : -1f;
                    if (d > 0.02f) far++;
                    if (i < max || d > 0.02f && far <= max)
                        sb.Append("  ").Append(i).Append(" ").Append(rb == null ? "null" : rb.name + (rb.gameObject.activeInHierarchy ? "" : " OFF"))
                          .Append(" target=").Append(V(tp)).Append(" at=").Append(at.ToString("F1"))
                          .Append(" is=").Append(rb == null ? "-" : V(rb.transform.position)).Append(" d=").Append(d.ToString("F3")).AppendLine();
                }
                sb.Append("  ").Append(far).AppendLine(" more than 2 cm from their target");
            }
            return sb.ToString();
        }

        /// <summary>Every FSM state, anywhere loaded, with an action that names this event.</summary>
        /// <summary>Every field of every action in one state, with variable names and values.</summary>
        private static string Acts(string path, string fsmName, string stateName)
        {
            var t = Need(path);
            var sb = new StringBuilder();
            foreach (var fsm in t.GetComponents<PlayMakerFSM>())
            {
                if (fsmName != "*" && fsm.FsmName != fsmName) continue;
                foreach (var st in fsm.FsmStates)
                {
                    if (st.Name != stateName) continue;
                    if (st.Actions == null || st.Actions.Length == 0) st.LoadActions();
                    int i = 0;
                    foreach (var act in st.Actions)
                    {
                        sb.Append(i++).Append(" ").Append(act.GetType().Name).Append(act.Enabled ? "" : " (disabled)").AppendLine();
                        foreach (var f in act.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                        {
                            object v; try { v = f.GetValue(act); } catch { continue; }
                            string txt;
                            var nv = v as HutongGames.PlayMaker.NamedVariable;
                            if (nv != null) txt = (string.IsNullOrEmpty(nv.Name) ? "" : "{" + nv.Name + "} ") + SafeStr(nv.RawValue);
                            else if (v is HutongGames.PlayMaker.FsmEvent) txt = "event " + ((HutongGames.PlayMaker.FsmEvent)v).Name;
                            else if (v is HutongGames.PlayMaker.FsmOwnerDefault) { var od = (HutongGames.PlayMaker.FsmOwnerDefault)v; txt = od.OwnerOption + " " + (od.GameObject != null ? SafeStr(od.GameObject.Value) : ""); }
                            else txt = SafeStr(v);
                            sb.Append("    ").Append(f.Name).Append(" = ").Append(txt).AppendLine();
                        }
                    }
                }
            }
            return sb.Length == 0 ? "no such state" : sb.ToString();
        }

        private static string SafeStr(object v)
        {
            if (v == null) return "null";
            var o = v as UnityEngine.Object;
            if (o != null) return o.name + " (" + o.GetType().Name + ")";
            var prop = v as HutongGames.PlayMaker.FsmProperty;
            if (prop != null)
            {
                string val;
                try
                {
                    var pt = prop.PropertyName;
                    object pv = prop.BoolParameter != null && !prop.BoolParameter.IsNone && prop.BoolParameter.UsesVariable ? (object)("{" + prop.BoolParameter.Name + "}") : null;
                    val = "bool=" + prop.BoolParameter + " float=" + prop.FloatParameter + " int=" + prop.IntParameter + " str=" + prop.StringParameter + (pv != null ? " " + pv : "");
                }
                catch { val = "?"; }
                return (prop.setProperty ? "SET " : "GET ") + (prop.TargetObject != null && prop.TargetObject.Value != null ? prop.TargetObject.Value.name : "?") + "." + prop.TargetTypeName + "." + prop.PropertyName + "  " + val;
            }
            var arr = v as Array;
            if (arr != null) { var l = new List<string>(); foreach (var x in arr) l.Add(SafeStr(x)); return "[" + string.Join(", ", l.ToArray()) + "]"; }
            var str = v.ToString();
            return str.Length > 120 ? str.Substring(0, 120) : str;
        }

        private static string WhoSends(string evt)
        {
            var sb = new StringBuilder();
            int n = 0;
            foreach (var fsm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
            {
                if (fsm == null || fsm.gameObject.scene.name == null) continue;
                HutongGames.PlayMaker.FsmState[] states;
                try { states = fsm.FsmStates; } catch { continue; }
                foreach (var st in states)
                {
                    HutongGames.PlayMaker.FsmStateAction[] acts;
                    try { acts = st.Actions; if (acts == null || acts.Length == 0) { st.LoadActions(); acts = st.Actions; } } catch { continue; }
                    if (acts == null) continue;
                    foreach (var act in acts)
                    {
                        if (act == null) continue;
                        // "type:Enviro" lists every action whose type name has Enviro in it.
                        if (evt.StartsWith("type:", StringComparison.Ordinal))
                        {
                            if (act.GetType().Name.IndexOf(evt.Substring(5), StringComparison.OrdinalIgnoreCase) < 0) continue;
                            var bits = new List<string>();
                            foreach (var f in act.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                            {
                                object v; try { v = f.GetValue(act); } catch { continue; }
                                var nv = v as HutongGames.PlayMaker.NamedVariable;
                                if (nv != null && !string.IsNullOrEmpty(nv.Name)) bits.Add(f.Name + "=" + nv.Name);
                                else if (nv != null && nv.RawValue is UnityEngine.Object && (UnityEngine.Object)nv.RawValue != null) bits.Add(f.Name + "=" + ((UnityEngine.Object)nv.RawValue).name);
                            }
                            if (n++ < 60) sb.Append(PathOf(fsm.transform)).Append(" [").Append(fsm.FsmName).Append("] \"").Append(st.Name).Append("\" ")
                                             .Append(act.GetType().Name).Append(" ").Append(string.Join(" ", bits.ToArray())).Append(fsm.isActiveAndEnabled ? "" : " (off)").AppendLine();
                            continue;
                        }
                        foreach (var f in act.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                        {
                            object v; try { v = f.GetValue(act); } catch { continue; }
                            string name = v is HutongGames.PlayMaker.FsmEvent ? ((HutongGames.PlayMaker.FsmEvent)v).Name
                                        : v is HutongGames.PlayMaker.FsmString ? ((HutongGames.PlayMaker.FsmString)v).Value : v as string;
                            var named = v as HutongGames.PlayMaker.NamedVariable;
                            if (name != evt && !(named != null && named.Name == evt)) continue;
                            if (n++ < 60) sb.Append(PathOf(fsm.transform)).Append(" [").Append(fsm.FsmName).Append("] \"").Append(st.Name).Append("\" ")
                                             .Append(act.GetType().Name).Append(".").Append(f.Name).Append(fsm.isActiveAndEnabled ? "" : " (off)").AppendLine();
                        }
                    }
                }
            }
            return n + " found" + Environment.NewLine + sb;
        }

        private sealed class TraceJob { public PlayMakerFSM Fsm; public string Name; public string Last; public float Until; }
        private static readonly List<TraceJob> _traces = new List<TraceJob>();
        private static string TracePath { get { return Path.Combine(LocalTest.Folder, "trace_window" + (LocalTest.Slot + 1) + ".txt"); } }

        /// <summary>Logs every state change of one FSM (and the event that caused it) to trace_windowN.txt, every frame, in the background.</summary>
        private static string Trace(string path, string fsmName, float secs)
        {
            var t = Need(path);
            int n = 0;
            foreach (var f in t.GetComponents<PlayMakerFSM>())
            {
                if (fsmName != "*" && f.FsmName != fsmName) continue;
                _traces.Add(new TraceJob { Fsm = f, Name = PathOf(t) + " [" + f.FsmName + "]", Last = f.ActiveStateName, Until = Time.realtimeSinceStartup + secs });
                n++;
            }
            return "tracing " + n + " into " + TracePath;
        }

        private static void TickTraces()
        {
            if (_traces.Count == 0) return;
            StringBuilder sb = null;
            for (int i = _traces.Count - 1; i >= 0; i--)
            {
                var j = _traces[i];
                if (j.Fsm == null || Time.realtimeSinceStartup > j.Until) { _traces.RemoveAt(i); continue; }
                string st;
                try { st = j.Fsm.ActiveStateName; } catch { continue; }
                if (st == j.Last) continue;
                string evt = "?";
                try { var lt = j.Fsm.Fsm.LastTransition; if (lt != null) evt = lt.EventName; } catch { }
                if (sb == null) sb = new StringBuilder();
                sb.Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append(" ").Append(j.Name).Append(": ").Append(j.Last).Append(" -> ").Append(st)
                  .Append(" (on ").Append(evt).Append(j.Fsm.enabled ? "" : ", fsm off").Append(")").AppendLine();
                j.Last = st;
            }
            if (sb != null) try { File.AppendAllText(TracePath, sb.ToString()); } catch { }
        }

        private static GameObject _test;
        private static string TestSpawn(string prefab)
        {
            var src = LooseItems.FindPrefab(prefab);
            if (src == null) return "no prefab " + prefab;
            int n;
            var go = AvatarFactory.InstantiateInert(src, out n);
            go.name = "TCGMP_Test_" + prefab;
            go.SetActive(true);
            var p = _player != null ? _player() : null;
            if (p != null) go.transform.position = p.position + p.forward * 1.5f + Vector3.up;
            _test = go;
            var sb = new StringBuilder("built, stripped " + n + "; left:");
            foreach (var c in go.GetComponentsInChildren<Component>(true)) if (c != null) sb.Append(" ").Append(c.GetType().Name);
            return sb.ToString();
        }

        private static string CheckSpawn()
        {
            if ((object)_test == null) return "none";
            if (_test == null) return "DESTROYED";
            var sb = new StringBuilder("alive at " + V(_test.transform.position) + (_test.activeInHierarchy ? " on" : " OFF") + ":");
            foreach (var c in _test.GetComponentsInChildren<Component>(true)) if (c != null) sb.Append(" ").Append(c.GetType().Name);
            return sb.ToString();
        }

        private static string Clean(string s)
        {
            var sb = new StringBuilder();
            foreach (var ch in s ?? "") sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
            return sb.ToString();
        }

        private static void TickWatches()
        {
            for (int i = _watches.Count - 1; i >= 0; i--)
            {
                var j = _watches[i];
                float now = Time.realtimeSinceStartup;
                if (now > j.Until || j.M == null || j.M.Root == null)
                {
                    try { File.AppendAllText(j.File, "end after " + j.Samples + " samples" + Environment.NewLine); } catch { }
                    _watches.RemoveAt(i);
                    continue;
                }
                if (now < j.Next) continue;
                j.Next = now + j.Every;
                j.Samples++;
                try { File.AppendAllText(j.File, DateTime.Now.ToString("HH:mm:ss.fff") + Environment.NewLine + Describe(j.M)); } catch { }
            }
        }

        private static Type _rb2d;
        private static Type Rb2D()
        {
            if (_rb2d != null) return _rb2d;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { _rb2d = asm.GetType("UnityEngine.Rigidbody2D", false); } catch { }
                if (_rb2d != null) break;
            }
            return _rb2d;
        }

        public static string Describe(Machine m)
        {
            var sb = new StringBuilder();
            var play = m.Play;
            sb.Append("  ").Append(m.Label).Append(m.OwnedByMe ? " [mine]" : m.Owner != 0 ? " [owner " + m.OwnerName + "]" : " [free]")
              .Append(" ctrl@").Append(m.Controller != null ? Safe(() => m.Controller.ActiveStateName) : "-").AppendLine();

            int bodies = 0, sleeping = 0, kin = 0;
            var lines = new List<string>();
            foreach (var rb in play.GetComponentsInChildren<Rigidbody>(false))
            {
                bodies++;
                if (rb.IsSleeping()) sleeping++;
                if (rb.isKinematic) kin++;
                if (lines.Count < 120)
                    lines.Add("    rb " + Rel(play, rb.transform) + " " + V(play.InverseTransformPoint(rb.position))
                              + (rb.isKinematic ? " kin" : "") + (rb.IsSleeping() ? " zz" : ""));
            }
            sb.Append("  bodies ").Append(bodies).Append(" (").Append(kin).Append(" kinematic, ").Append(sleeping).Append(" asleep)").AppendLine();

            var ty2 = Rb2D();
            int b2 = 0;
            if (ty2 != null)
            {
                foreach (var c in play.GetComponentsInChildren(ty2, false))
                {
                    b2++;
                    if (lines.Count < 160) lines.Add("    rb2d " + Rel(play, c.transform) + " " + V(play.InverseTransformPoint(c.transform.position)));
                }
                foreach (var o in UnityEngine.Object.FindObjectsOfType(ty2))
                {
                    var c = o as Component;
                    if (c == null || c.transform.parent != null) continue;
                    if ((c.transform.position - m.Root.position).sqrMagnitude > 25f) continue;
                    b2++;
                    if (lines.Count < 200) lines.Add("    near2d " + c.name + " " + V(play.InverseTransformPoint(c.transform.position)));
                }
            }
            sb.Append("  2d bodies ").Append(b2).AppendLine();

            // 3D things near it but not under it: spawned balls at the top of
            // the scene on the owner, and our stand-ins for them on a watcher.
            int n3 = 0;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Transform>())
            {
                if (t == null || t.IsChildOf(play)) continue;
                bool ours = t.name.StartsWith("TCGMP_", StringComparison.Ordinal) && !t.name.StartsWith("TCGMP_Stand_Avatar", StringComparison.Ordinal);
                bool spawnedBody = t.name.EndsWith("(Clone)", StringComparison.Ordinal) && t.GetComponent<Rigidbody>() != null;
                if (!ours && !spawnedBody) continue;
                if ((t.position - m.Root.position).sqrMagnitude > 9f) continue;
                if (t.root != null && t.root.name == "PLAYER") continue;
                n3++;
                var r = t.GetComponentInChildren<Renderer>();
                if (lines.Count < 240) lines.Add("    near3d " + PathOf(t) + " " + V(play.InverseTransformPoint(t.position))
                    + (t.gameObject.activeInHierarchy ? "" : " off") + (r != null && r.enabled ? " drawn" : " undrawn"));
            }
            sb.Append("  near 3d ").Append(n3).AppendLine();

            // Spawned things under the machine: what a round makes.
            int clones = 0;
            foreach (var t in m.Root.GetComponentsInChildren<Transform>(true))
            {
                bool ours = t.name.StartsWith("TCGMP_", StringComparison.Ordinal);
                if (!ours && (!t.gameObject.activeInHierarchy || !t.name.EndsWith("(Clone)", StringComparison.Ordinal))) continue;
                clones++;
                var r = t.GetComponentInChildren<Renderer>(true);
                if (lines.Count < 260) lines.Add("    clone " + Rel(play, t) + " " + V(play.InverseTransformPoint(t.position)) + " kids=" + t.childCount
                    + (t.gameObject.activeInHierarchy ? "" : " OFF") + (r == null ? " norenderer" : r.enabled ? "" : " undrawn"));
            }
            sb.Append("  clones ").Append(clones).AppendLine();
            foreach (var l in lines) sb.Append(l).AppendLine();
            return sb.ToString();
        }

        private static string Rel(Transform root, Transform t)
        {
            var p = PathOf(t);
            var r = PathOf(root);
            return p.StartsWith(r, StringComparison.Ordinal) ? "~" + p.Substring(r.Length) : p;
        }
    }
}
