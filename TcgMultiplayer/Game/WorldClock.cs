using System;
using System.Reflection;
using HutongGames.PlayMaker;
using UnityEngine;

namespace TcgMultiplayer.Game
{
    /// <summary>
    /// One sky for everyone: the host's time of day, day count and weather.
    ///
    /// Each window ran its own Enviro clock from the moment it loaded, so two
    /// players standing side by side could be at 8 AM and 7 PM, one in the rain
    /// and one in the sun, on different days of the survival run. The host's
    /// clock is the island's clock now. A guest is nudged onto it when it
    /// drifts more than a little, and takes the host's weather when it changes.
    ///
    /// Enviro lives in Assembly-CSharp, which the mod doesn't reference, so
    /// everything is reached by reflection and a missing piece just switches
    /// this off with one line in the log.
    /// </summary>
    internal sealed class WorldClock
    {
        public const float SendEvery = 2f;
        /// <summary>Game seconds of drift we let go before correcting: small enough to be invisible, big enough not to fight the guest's own frame-by-frame ticking.</summary>
        public const int DriftSeconds = 60;

        private object _mgr;
        private Type _mgrType;
        private MethodInfo _hour, _minute, _second, _day, _year, _setTime, _weatherPreset, _changeWeather;
        private bool _resolved, _broken;
        private float _nextSendAt;
        private string _lastWeatherSent;
        public int Corrections, WeatherChanges;
        public string LastApplied = "", LastHost = "", LastMine = "";
        public long LastSignedDrift; public float LastAt;

        /// <summary>
        /// The game's own clock, not Enviro's. CONTROLLERS/TIMER CNTRL's curfew
        /// FSM counts TIME_Curfew_* up (the time of day) and TIME_Display_* down
        /// (time left) every game second, and pushes the time of day into Enviro
        /// itself. Setting Enviro alone was undone on the next tick, so the
        /// guest's sky snapped straight back ten minutes behind.
        /// </summary>
        public struct Stamp
        {
            public int Hour, Minute, Second, LeftH, LeftM, LeftS, CompletedDays;
            public float RoundTimer, SessionLength;
            public string Weather;
            public long TotalSeconds { get { return ((long)CompletedDays * 24 + Hour) * 3600 + Minute * 60 + Second; } }
            public override string ToString() { return "day " + (CompletedDays + 1) + " " + Hour.ToString("00") + ":" + Minute.ToString("00") + ":" + Second.ToString("00") + (string.IsNullOrEmpty(Weather) ? "" : ", " + Weather); }
        }

        private static readonly string[] Ints = { "TIME_Curfew_Hours", "TIME_Curfew_Minutes", "TIME_Curfew_Seconds", "TIME_Display_Hours", "TIME_Display_Minutes", "TIME_Display_Seconds", "TIME_CompletedDays" };
        private static readonly string[] Strs = { "TIME_Curfew HOURS STRING", "TIME_Curfew MINUTES STRING", "TIME_Curfew SECONDS STRING", "TIME_Display HOURS STRING", "TIME_Display MINUTES STRING", "TIME_Display SECONDS STRING" };

        private static int GetI(string n) { var v = FsmVariables.GlobalVariables.FindFsmInt(n); return v != null ? v.Value : 0; }
        private static float GetF(string n) { var v = FsmVariables.GlobalVariables.FindFsmFloat(n); return v != null ? v.Value : 0f; }
        private static void SetI(string n, int x) { var v = FsmVariables.GlobalVariables.FindFsmInt(n); if (v != null) v.Value = x; }
        private static void SetF(string n, float x) { var v = FsmVariables.GlobalVariables.FindFsmFloat(n); if (v != null) v.Value = x; }
        private static void SetS(string n, int x) { var v = FsmVariables.GlobalVariables.FindFsmString(n); if (v != null) v.Value = x.ToString("00"); }

        private bool Resolve()
        {
            if (_broken) return false;
            if (_resolved && _mgr != null && !(_mgr is UnityEngine.Object && (UnityEngine.Object)_mgr == null)) return true;
            try
            {
                if (_mgrType == null)
                {
                    _mgrType = Type.GetType("EnviroSkyMgr, Assembly-CSharp", false);
                    if (_mgrType == null) { _broken = true; Plugin.Warn("Shared sky off: EnviroSkyMgr not found."); return false; }
                    const BindingFlags I = BindingFlags.Public | BindingFlags.Instance;
                    _hour = _mgrType.GetMethod("GetCurrentHour", I, null, Type.EmptyTypes, null);
                    _minute = _mgrType.GetMethod("GetCurrentMinute", I, null, Type.EmptyTypes, null);
                    _second = _mgrType.GetMethod("GetCurrentSecond", I, null, Type.EmptyTypes, null);
                    _day = _mgrType.GetMethod("GetCurrentDay", I, null, Type.EmptyTypes, null);
                    _year = _mgrType.GetMethod("GetCurrentYear", I, null, Type.EmptyTypes, null);
                    _setTime = _mgrType.GetMethod("SetTime", I, null, new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) }, null);
                    _weatherPreset = _mgrType.GetMethod("GetCurrentWeatherPreset", I, null, Type.EmptyTypes, null);
                    _changeWeather = _mgrType.GetMethod("ChangeWeather", I, null, new[] { typeof(string) }, null);
                    if (_hour == null || _setTime == null || _day == null)
                    {
                        _broken = true; Plugin.Warn("Shared sky off: Enviro's time methods have changed."); return false;
                    }
                }
                var p = _mgrType.GetProperty("instance", BindingFlags.Public | BindingFlags.Static);
                _mgr = p != null ? p.GetValue(null, null) : null;
                _resolved = _mgr != null;
                return _resolved;
            }
            catch (Exception e) { _broken = true; Plugin.Warn("Shared sky off: " + e.Message); return false; }
        }

        private int Call(MethodInfo m) { return m == null ? 0 : (int)m.Invoke(_mgr, null); }

        public bool TryRead(out Stamp s)
        {
            s = default(Stamp);
            try
            {
                if (FsmVariables.GlobalVariables.FindFsmInt("TIME_Curfew_Hours") == null) return false;
                s.Hour = GetI(Ints[0]); s.Minute = GetI(Ints[1]); s.Second = GetI(Ints[2]);
                s.LeftH = GetI(Ints[3]); s.LeftM = GetI(Ints[4]); s.LeftS = GetI(Ints[5]);
                s.CompletedDays = GetI(Ints[6]);
                s.RoundTimer = GetF("TIME_Display_ROUND TIMER"); s.SessionLength = GetF("SESSION LengthOfSessionTime");
                s.Weather = Resolve() ? WeatherName() : null;
                return true;
            }
            catch { return false; }
        }

        private string WeatherName()
        {
            if (_weatherPreset == null) return null;
            try
            {
                var w = _weatherPreset.Invoke(_mgr, null);
                if (w == null) return null;
                var f = w.GetType().GetField("Name") ?? w.GetType().GetField("name");
                if (f != null) return f.GetValue(w) as string;
                var o = w as UnityEngine.Object;
                return o != null ? o.name : null;
            }
            catch { return null; }
        }

        /// <summary>Host side: what to send, every couple of seconds (null when it isn't time yet).</summary>
        public byte[] TickHost(float now)
        {
            if (now < _nextSendAt) return null;
            _nextSendAt = now + SendEvery;
            Stamp s;
            if (!TryRead(out s)) return null;
            return Encode(s);
        }

        public static byte[] Encode(Stamp s)
        {
            using (var ms = new System.IO.MemoryStream(40))
            using (var w = new System.IO.BinaryWriter(ms))
            {
                w.Write((byte)s.Hour); w.Write((byte)s.Minute); w.Write((byte)s.Second);
                w.Write((byte)s.LeftH); w.Write((byte)s.LeftM); w.Write((byte)s.LeftS);
                w.Write((short)s.CompletedDays); w.Write(s.RoundTimer); w.Write(s.SessionLength);
                w.Write(s.Weather ?? "");
                return ms.ToArray();
            }
        }

        public static bool TryDecode(byte[] b, out Stamp s)
        {
            s = default(Stamp);
            try
            {
                using (var r = new System.IO.BinaryReader(new System.IO.MemoryStream(b)))
                {
                    s.Hour = r.ReadByte(); s.Minute = r.ReadByte(); s.Second = r.ReadByte();
                    s.LeftH = r.ReadByte(); s.LeftM = r.ReadByte(); s.LeftS = r.ReadByte();
                    s.CompletedDays = r.ReadInt16(); s.RoundTimer = r.ReadSingle(); s.SessionLength = r.ReadSingle();
                    s.Weather = r.ReadString();
                }
                return s.Hour < 24 && s.Minute < 60 && s.Second <= 60;
            }
            catch { return false; }
        }

        /// <summary>Guest side: bring this window's sky onto the host's.</summary>
        public void Apply(Stamp host)
        {
            Stamp mine;
            if (!TryRead(out mine)) return;
            try
            {
                LastSignedDrift = host.TotalSeconds - mine.TotalSeconds;
                LastHost = host.ToString(); LastMine = mine.ToString(); LastAt = Time.realtimeSinceStartup;
                long drift = Math.Abs(host.TotalSeconds - mine.TotalSeconds);
                if (drift > DriftSeconds)
                {
                    SetI(Ints[0], host.Hour); SetI(Ints[1], host.Minute); SetI(Ints[2], host.Second);
                    SetI(Ints[3], host.LeftH); SetI(Ints[4], host.LeftM); SetI(Ints[5], host.LeftS);
                    SetS(Strs[0], host.Hour); SetS(Strs[1], host.Minute); SetS(Strs[2], host.Second);
                    SetS(Strs[3], host.LeftH); SetS(Strs[4], host.LeftM); SetS(Strs[5], host.LeftS);
                    SetF("TIME_Display_ROUND TIMER", host.RoundTimer); SetF("SESSION LengthOfSessionTime", host.SessionLength);
                    if (host.CompletedDays != mine.CompletedDays)
                    {
                        Plugin.Log("Sky: day count to the host's, " + host.CompletedDays + " (was " + mine.CompletedDays + ").");
                        SetI(Ints[6], host.CompletedDays);
                    }
                    if (Corrections++ < 6 || drift > 3600)
                        Plugin.Log("Sky: moved to the host's time, " + host + " (was " + mine + ", " + drift + " game seconds apart).");
                }
                if (!string.IsNullOrEmpty(host.Weather) && mine.Weather != null && host.Weather != mine.Weather && _changeWeather != null && host.Weather != _lastWeatherSent)
                {
                    _changeWeather.Invoke(_mgr, new object[] { host.Weather });
                    _lastWeatherSent = host.Weather;
                    WeatherChanges++;
                    Plugin.Log("Sky: weather to the host's, " + host.Weather + " (was " + (mine.Weather ?? "?") + ").");
                }
                if (host.Weather == mine.Weather) _lastWeatherSent = null;
                LastApplied = host.ToString();
            }
            catch (Exception e) { if (Corrections++ < 3) Plugin.Warn("Sky: couldn't apply the host's time: " + e.Message); }
        }

        public string Report()
        {
            Stamp s;
            if (!TryRead(out s)) return "sky: game clock not found yet";
            return "sky " + s + "  completed days " + s.CompletedDays + "  (corrections " + Corrections + ", weather changes " + WeatherChanges + ")"
                   + (LastHost.Length > 0 ? "  last from host " + LastHost + " when we were " + LastMine + " (" + LastSignedDrift + "s), " + (Time.realtimeSinceStartup - LastAt).ToString("0.0") + "s ago" : "");
        }
    }
}
