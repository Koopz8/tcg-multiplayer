using System;
using System.Reflection;

namespace TcgMultiplayer.Game
{
    /// <summary>
    /// The game moves some cabinet parts with DOTween rather than physics:
    /// Hockey Hut's spinning table is a DotweenRotateRigidbodyTo that loops
    /// for ever. On a watcher's screen that tween kept turning the table (and
    /// every puck sitting on it) between our placements, so the pucks were
    /// never where the player's were. While we're placing a body we pause its
    /// tweens, and let them carry on when we give it back.
    ///
    /// DOTween isn't referenced by the mod, so this is reflection, and a game
    /// without it just skips the lot.
    /// </summary>
    internal static class Tweens
    {
        private static MethodInfo _pause, _play;
        private static bool _looked;
        public static int Paused;

        private static bool Find()
        {
            if (_looked) return _pause != null;
            _looked = true;
            try
            {
                var t = Type.GetType("DG.Tweening.DOTween, DOTween", false);
                if (t == null) return false;
                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    var ps = m.GetParameters();
                    if (ps.Length != 1 || ps[0].ParameterType != typeof(object)) continue;
                    if (m.Name == "Pause") _pause = m;
                    else if (m.Name == "Play") _play = m;
                }
            }
            catch { _pause = null; }
            return _pause != null;
        }

        /// <summary>Pause every tween on this object; returns how many.</summary>
        public static int Pause(object target)
        {
            if (target == null || !Find()) return 0;
            try { int n = (int)_pause.Invoke(null, new[] { target }); Paused += n; return n; } catch { return 0; }
        }

        public static void Play(object target)
        {
            if (target == null || !Find() || _play == null) return;
            try { _play.Invoke(null, new[] { target }); } catch { }
        }
    }
}
