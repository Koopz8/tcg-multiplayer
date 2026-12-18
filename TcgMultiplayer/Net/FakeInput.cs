using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace TcgMultiplayer.Net
{
    /// <summary>
    /// Test console only: presses the game's own Rewired actions so a scripted
    /// window can play any machine the way a person would. Nothing is patched
    /// unless the local test console is on, so a released game never sees it.
    ///
    /// Patches Rewired.Player's button and axis reads (string and int overloads)
    /// and answers from the console's held set. Real input still works: a held
    /// button ORs with the real one, an axis only replaces a real one that's idle.
    /// </summary>
    internal static class FakeInput
    {
        private sealed class Hold { public float Until; public int DownFrame; public int UpFrame = -1; public float Axis; }
        private static readonly Dictionary<string, Hold> _held = new Dictionary<string, Hold>(StringComparer.OrdinalIgnoreCase);
        private static bool _patched;
        private static MethodInfo _getAction;      // ReInput.mapping.GetAction(int)
        private static object _mapping;
        private static PropertyInfo _actionName;
        private static readonly Dictionary<int, string> _names = new Dictionary<int, string>();
        public static readonly HashSet<string> Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static string Install(HarmonyLib.Harmony harmony)
        {
            if (_patched) return "already";
            var player = AccessTools.TypeByName("Rewired.Player");
            if (player == null) return "no Rewired.Player";
            int n = 0;
            foreach (var m in player.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var ps = m.GetParameters();
                if (ps.Length != 1) continue;
                bool byName = ps[0].ParameterType == typeof(string);
                if (!byName && ps[0].ParameterType != typeof(int)) continue;
                string post = null;
                if (m.ReturnType == typeof(bool))
                {
                    if (m.Name == "GetButton" || m.Name == "GetButtonRepeating" || m.Name == "GetButtonLongPress") post = "Held";
                    else if (m.Name == "GetButtonDown" || m.Name == "GetButtonSinglePressDown" || m.Name == "GetButtonShortPressDown" || m.Name == "GetButtonDoublePressDown") post = "Down";
                    else if (m.Name == "GetButtonUp" || m.Name == "GetButtonSinglePressUp" || m.Name == "GetButtonShortPressUp") post = "Up";
                }
                else if (m.ReturnType == typeof(float) && (m.Name == "GetAxis" || m.Name == "GetAxisRaw")) post = "Axis";
                if (post == null) continue;
                harmony.Patch(m, postfix: new HarmonyMethod(typeof(FakeInput).GetMethod(post + (byName ? "S" : "I"), BindingFlags.NonPublic | BindingFlags.Static)));
                n++;
            }
            _patched = true;
            return "patched " + n + " Rewired reads";
        }

        public static string Press(string action, float secs, float axis)
        {
            if (!_patched) return "fake input not installed";
            _held[action] = new Hold { Until = Time.realtimeSinceStartup + Math.Max(secs, 0.05f), DownFrame = Time.frameCount + 1, Axis = axis };
            return "holding " + action + " " + secs + "s" + (axis != 0f ? " axis " + axis : "");
        }

        public static string Release(string action)
        {
            if (action == "*") { _held.Clear(); return "released all"; }
            return _held.Remove(action) ? "released " + action : "not held";
        }

        public static string Actions()
        {
            Resolve();
            if (_mapping == null) return "no mapping";
            var acts = _mapping.GetType().GetProperty("Actions")?.GetValue(_mapping, null) as System.Collections.IEnumerable;
            if (acts == null) return "no actions";
            var l = new List<string>();
            foreach (var a in acts)
            {
                var t = a.GetType();
                l.Add(t.GetProperty("id").GetValue(a, null) + " " + t.GetProperty("name").GetValue(a, null) + " (" + t.GetProperty("type").GetValue(a, null) + ")");
            }
            return string.Join(Environment.NewLine, l);
        }

        public static string SeenList() { return Seen.Count == 0 ? "none read yet" : string.Join(", ", Seen.OrderBy(x => x)); }

        private static void Resolve()
        {
            if (_mapping != null) return;
            var ri = AccessTools.TypeByName("Rewired.ReInput");
            if (ri == null) return;
            try { _mapping = ri.GetProperty("mapping", BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null); } catch { }
            if (_mapping == null) return;
            _getAction = _mapping.GetType().GetMethod("GetAction", new[] { typeof(int) });
        }

        private static string NameOf(int id)
        {
            string s;
            if (_names.TryGetValue(id, out s)) return s;
            Resolve();
            try
            {
                var a = _getAction?.Invoke(_mapping, new object[] { id });
                if (a != null) { if (_actionName == null) _actionName = a.GetType().GetProperty("name"); s = _actionName.GetValue(a, null) as string; }
            }
            catch { }
            if (s != null) _names[id] = s;
            return s;
        }

        private static Hold Get(string name)
        {
            if (name == null) return null;
            if (Seen.Count < 400) Seen.Add(name);
            if (_held.Count == 0) return null;
            Hold h;
            if (!_held.TryGetValue(name, out h)) return null;
            if (Time.realtimeSinceStartup > h.Until)
            {
                if (h.UpFrame < 0) h.UpFrame = Time.frameCount;
                else if (Time.frameCount > h.UpFrame) { _held.Remove(name); return null; }
            }
            return h;
        }

        private static bool IsHeld(Hold h) { return h != null && Time.realtimeSinceStartup <= h.Until; }

        private static void HeldS(string actionName, ref bool __result) { var h = Get(actionName); if (IsHeld(h)) __result = true; }
        private static void HeldI(int actionId, ref bool __result) { if (_held.Count == 0) return; var h = Get(NameOf(actionId)); if (IsHeld(h)) __result = true; }
        private static void DownS(string actionName, ref bool __result) { var h = Get(actionName); if (h != null && Time.frameCount == h.DownFrame) __result = true; }
        private static void DownI(int actionId, ref bool __result) { if (_held.Count == 0) return; var h = Get(NameOf(actionId)); if (h != null && Time.frameCount == h.DownFrame) __result = true; }
        private static void UpS(string actionName, ref bool __result) { var h = Get(actionName); if (h != null && Time.frameCount == h.UpFrame) __result = true; }
        private static void UpI(int actionId, ref bool __result) { if (_held.Count == 0) return; var h = Get(NameOf(actionId)); if (h != null && Time.frameCount == h.UpFrame) __result = true; }
        private static void AxisS(string actionName, ref float __result) { var h = Get(actionName); if (IsHeld(h) && Mathf.Abs(__result) < 0.05f) __result = h.Axis != 0f ? h.Axis : 1f; }
        private static void AxisI(int actionId, ref float __result) { if (_held.Count == 0) return; var h = Get(NameOf(actionId)); if (IsHeld(h) && Mathf.Abs(__result) < 0.05f) __result = h.Axis != 0f ? h.Axis : 1f; }
    }
}
