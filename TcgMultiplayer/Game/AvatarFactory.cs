using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace TcgMultiplayer.Game
{
    /// <summary>
    /// Builds a remote player body by cloning the mesh under PLAYER and stripping
    /// everything that would make the clone behave like a player.
    ///
    /// Stripping is the whole job. The rig carries PlayMaker graphs, IK
    /// controllers, colliders, rigidbodies, audio and hand-held props — every one
    /// of which would either drive the clone independently or shove the real
    /// player around. What we keep is the skeleton, the renderers and the Animator.
    /// </summary>
    internal static class AvatarFactory
    {
        private static bool _loggedAnimatorParams;

        private static readonly Dictionary<string, GameObject> _sources = new Dictionary<string, GameObject>();
        private static readonly HashSet<string> _missReported = new HashSet<string>();

        /// <summary>
        /// What to clone to show a peer who picked character
        /// <paramref name="character"/>.
        ///
        /// Every player used to be cloned from the LOCAL player's mesh, so if
        /// you were Mandy everyone in the lobby was Mandy. Nobody noticed in
        /// the two-window test, because both windows load the same save - but
        /// the character is picked at the title screen, so two real people
        /// are usually two different ones.
        ///
        /// Their character's model is only clonable if the game still has it
        /// loaded once you're in the arcade. The picker's pedestal models get
        /// destroyed when you leave the title screen, but the assets behind
        /// them may well still be in memory, which is how a ticket pile gets
        /// shown to someone who never spawned one. If it isn't there, we fall
        /// back to the old behaviour and say so rather than showing nothing.
        /// </summary>
        public static Transform SourceFor(string character, Transform myMesh)
        {
            if (myMesh == null) return null;
            if (string.IsNullOrEmpty(character) || character == myMesh.name) return myMesh;

            GameObject cached;
            if (_sources.TryGetValue(character, out cached) && cached != null) return cached.transform;

            var found = FindCharacter(character);
            if (found != null)
            {
                _sources[character] = found;
                Plugin.Log("Character \"" + character + "\": cloning " + found.name
                           + (found.scene.IsValid() ? " (live in the scene)" : " (loaded asset)") + ".");
                return found.transform;
            }

            if (_missReported.Add(character))
                Plugin.Warn("Nothing loaded called \"" + character + "\", so they'll look like "
                            + myMesh.name + " for now. Character-ish models in memory: " + Candidates());
            return myMesh;
        }

        /// <summary>
        /// By exact name first, then without the " Mesh" suffix, since the
        /// asset behind "MANDY Mesh" may just be called "MANDY". Prefers an
        /// asset over a scene object: a scene one could be another player's
        /// avatar we built earlier, and cloning a clone compounds any mistake.
        /// </summary>
        private static GameObject FindCharacter(string character)
        {
            string bare = character.EndsWith(" Mesh", StringComparison.OrdinalIgnoreCase)
                        ? character.Substring(0, character.Length - 5) : null;

            GameObject sceneHit = null;
            try
            {
                var all = Resources.FindObjectsOfTypeAll<GameObject>();
                for (int pass = 0; pass < 2; pass++)
                {
                    string want = pass == 0 ? character : bare;
                    if (want == null) continue;
                    for (int i = 0; i < all.Length; i++)
                    {
                        var go = all[i];
                        if (go == null || go.name != want) continue;
                        if (go.name.StartsWith("TCGMP_", StringComparison.Ordinal)) continue;
                        if (go.GetComponentInChildren<SkinnedMeshRenderer>(true) == null) continue;
                        if (!go.scene.IsValid() && go.transform.parent == null) return go;
                        if (sceneHit == null) sceneHit = go;
                    }
                }
            }
            catch { }
            return sceneHit;
        }

        /// <summary>Named so a single test run says what WAS available, instead of only what wasn't.</summary>
        private static string Candidates()
        {
            var sb = new StringBuilder();
            int n = 0;
            try
            {
                var all = Resources.FindObjectsOfTypeAll<GameObject>();
                var seen = new HashSet<string>();
                for (int i = 0; i < all.Length && n < 12; i++)
                {
                    var go = all[i];
                    if (go == null || go.transform.parent != null) continue;
                    if (go.name.StartsWith("TCGMP_", StringComparison.Ordinal)) continue;
                    if (go.GetComponentInChildren<SkinnedMeshRenderer>(true) == null) continue;
                    if (!seen.Add(go.name)) continue;
                    sb.Append(n > 0 ? ", " : "").Append(go.name);
                    n++;
                }
            }
            catch { }
            return n == 0 ? "(none found)" : sb.ToString();
        }

        public static GameObject Build(Transform sourceMesh, string label)
        {
            if (sourceMesh == null) return null;

            GameObject clone;
            try { clone = UnityEngine.Object.Instantiate(sourceMesh.gameObject); }
            catch (Exception ex) { Plugin.Warn("Avatar clone failed: " + ex.Message); return null; }

            clone.name = "TCGMP_Avatar_" + label;
            clone.transform.SetParent(null, true);
            UnityEngine.Object.DontDestroyOnLoad(clone);

            var stripped = Strip(clone);
            int lods = FlattenLods(clone);
            var animator = clone.GetComponentInChildren<Animator>();

            if (animator != null && !_loggedAnimatorParams)
            {
                _loggedAnimatorParams = true;
                LogAnimatorParameters(animator);
            }

            Plugin.Log("Built avatar for " + label + " (stripped " + stripped + " components"
                       + (lods > 0 ? ", flattened " + lods + " detail levels" : "")
                       + (animator != null ? ", animator present)" : ", NO animator)"));
            return clone;
        }

        /// <summary>
        /// A character carries a LODGroup: swap in a simpler mesh as it gets
        /// further away. On a clone it is a second opinion about what should be
        /// drawn, and it keeps changing its mind as you walk.
        ///
        /// That is the tickets coming back from a distance. We switch the pile
        /// off because the owner says their hands are empty, and then the
        /// LODGroup draws a different copy of the body that still has it. Walk
        /// closer, the near version comes back, and the pile goes away again —
        /// which is exactly what it looked like.
        ///
        /// So the levels are flattened: everything past the nearest one is
        /// switched off and the group is removed, leaving one body with one
        /// answer about what it's holding. These are a handful of players, not
        /// a crowd, so the detail saved was never going to be missed.
        /// </summary>
        private static int FlattenLods(GameObject root)
        {
            int flattened = 0;
            try
            {
                var groups = root.GetComponentsInChildren<LODGroup>(true);
                foreach (var g in groups)
                {
                    if (g == null) continue;
                    var levels = g.GetLODs();
                    if (levels != null && levels.Length > 1)
                    {
                        // Anything the nearest level draws stays; the rest go,
                        // unless the nearest level draws them too.
                        var keep = new HashSet<Renderer>();
                        if (levels[0].renderers != null)
                            foreach (var r in levels[0].renderers) if (r != null) keep.Add(r);

                        for (int i = 1; i < levels.Length; i++)
                        {
                            if (levels[i].renderers == null) continue;
                            foreach (var r in levels[i].renderers)
                                if (r != null && !keep.Contains(r)) r.enabled = false;
                        }
                    }
                    try { UnityEngine.Object.DestroyImmediate(g); flattened++; }
                    catch { }
                }
            }
            catch (Exception ex) { Plugin.Warn("Couldn't flatten detail levels: " + ex.Message); }
            return flattened;
        }

        /// <summary>
        /// A picture of a prefab: built inside a switched-off holder so none of
        /// the game's own scripts on it ever wake up, then stripped of
        /// everything that runs, and only then handed back (switched off, for
        /// the caller to place and show).
        ///
        /// Instantiating it live and stripping after was not enough. Speed
        /// Drop's ball carries DontGoThroughThings, which Strip doesn't know
        /// and leaves on; with its rigidbody gone it took the copy down within
        /// 0.2 s, every time, so the watcher's balls were built and destroyed
        /// before anyone saw one. Anything from the game's own assembly goes,
        /// and nothing of the game's gets an Awake to do that in.
        /// </summary>
        internal static GameObject InstantiateInert(GameObject src, out int stripped)
        {
            stripped = 0;
            var holder = new GameObject("TCGMP_Holder");
            holder.SetActive(false);
            GameObject go = null;
            try
            {
                go = UnityEngine.Object.Instantiate(src, holder.transform, false);
                go.SetActive(false);
                stripped = StripGameScripts(go) + Strip(go);
                go.transform.SetParent(null, true);
            }
            finally { UnityEngine.Object.Destroy(holder); }
            return go;
        }

        /// <summary>Every behaviour from the game's own code. Unity's (renderers, UI, TextMesh Pro) stay.</summary>
        internal static int StripGameScripts(GameObject root)
        {
            int removed = 0;
            var bs = root.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < bs.Length; i++)
            {
                var b = bs[i];
                if (b == null) continue;
                var asm = b.GetType().Assembly.GetName().Name;
                if (asm != "Assembly-CSharp" && asm != "Assembly-CSharp-firstpass") continue;
                try { UnityEngine.Object.DestroyImmediate(b); removed++; } catch { }
            }
            return removed;
        }

        internal static int Strip(GameObject root)
        {
            int removed = 0;

            // Anything that runs logic, collides, makes noise or lights the scene.
            // Renderers, the Animator and the Transform hierarchy stay.
            var comps = root.GetComponentsInChildren<Component>(true);
            foreach (var c in comps)
            {
                if (c == null) continue;
                if (c is Transform) continue;
                if (c is Renderer) continue;
                if (c is MeshFilter) continue;
                if (c is Animator) continue;

                var name = c.GetType().Name;
                bool kill =
                    c is Collider ||
                    c is Rigidbody ||
                    c is Joint ||
                    c is Light ||
                    name == "AudioSource" ||
                    name == "AudioListener" ||
                    name == "Camera" ||
                    name == "PlayMakerFSM" ||
                    name.StartsWith("PlayMaker", StringComparison.Ordinal) ||
                    name.StartsWith("IKControl", StringComparison.Ordinal) ||
                    name.StartsWith("Enviro", StringComparison.Ordinal) ||
                    name == "VolumetricLightBeam" ||
                    name == "NavMeshObstacle" ||
                    name == "NavMeshAgent" ||
                    name == "DragRigidbody" ||
                    name == "ES2UniqueID";

                if (!kill) continue;

                try { UnityEngine.Object.DestroyImmediate(c); removed++; }
                catch { /* some components refuse; harmless */ }
            }

            return removed;
        }

        /// <summary>
        /// We don't yet know what the Larry animator's parameters are called, and
        /// guessing would produce a T-posing ghost with no explanation. So log them
        /// once and map by what's actually there.
        /// </summary>
        private static void LogAnimatorParameters(Animator a)
        {
            try
            {
                var sb = new StringBuilder("Animator parameters on the player rig: ");
                var ps = a.parameters;
                if (ps == null || ps.Length == 0) { sb.Append("(none)"); }
                else
                {
                    for (int i = 0; i < ps.Length; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        sb.Append(ps[i].name).Append(':').Append(ps[i].type);
                    }
                }
                Plugin.Log(sb.ToString());
            }
            catch (Exception ex) { Plugin.Warn("Could not read animator parameters: " + ex.Message); }
        }

        /// <summary>
        /// Maps our replicated state onto the rig's animator parameters.
        ///
        /// The first run dumped Larry's real parameter list:
        ///   Walk:Float, Turn:Float, MoveSpeedX:Float, MoveSpeedY:Float,
        ///   Run:Bool, Crouch:Bool, Watch Pressed:Trigger, Watch:Bool,
        ///   Insert Card HIGH/MID/LOW:Bool, ShootGunPressed:Trigger,
        ///   Reload LeftHand:Trigger, RaiseGun/RaiseBat Bool:Bool,
        ///   SwingBatOnce:Trigger, DrinkSodaBool:Bool, EatFoodBool:Bool,
        ///   IsSitting:Bool, IsDriving:Bool, IsDrivingLeftHand:Bool, IsBiking:Bool
        ///
        /// Locomotion is a 2D blend: MoveSpeedX is STRAFE and MoveSpeedY is
        /// FORWARD. The earlier name heuristic matched "MoveSpeedX" first and fed
        /// forward speed into the strafe axis, which makes the body sidle instead
        /// of walk — so this rig is now bound by an explicit table, and the
        /// heuristic only survives as a fallback for a rig we haven't seen.
        /// </summary>
        public static AnimatorBinding BindAnimator(Animator a)
        {
            var b = new AnimatorBinding();
            if (a == null) return b;

            var present = new HashSet<string>();
            try { foreach (var p in a.parameters) present.Add(p.name); }
            catch { return b; }

            // Known rig, bound by name.
            if (present.Contains("MoveSpeedX") && present.Contains("MoveSpeedY"))
            {
                b.StrafeParam = "MoveSpeedX";
                b.ForwardParam = "MoveSpeedY";
                if (present.Contains("Walk")) b.WalkParam = "Walk";
                if (present.Contains("Turn")) b.TurnParam = "Turn";
                if (present.Contains("Run")) b.RunParam = "Run";
                b.Known = true;
            }

            // The rig already knows how to sit and how to drive. Without these
            // a driver is rendered standing bolt upright on the cart deck with
            // an arm out, because the only thing we ever told the animator was
            // how fast they were walking — which, sitting in a seat, is zero.
            if (present.Contains("IsDriving")) b.DrivingParam = "IsDriving";
            if (present.Contains("IsSitting")) b.SittingParam = "IsSitting";

            if (b.Known) return b;

            // Unknown rig: guess, and say so.
            try
            {
                foreach (var p in a.parameters)
                {
                    var n = p.name.ToLowerInvariant();
                    if (p.type == AnimatorControllerParameterType.Float && b.WalkParam == null &&
                        (n.Contains("speed") || n.Contains("forward") || n.Contains("velocity") || n.Contains("walk")))
                        b.WalkParam = p.name;

                    if (p.type == AnimatorControllerParameterType.Bool && b.RunParam == null &&
                        (n.Contains("run") || n.Contains("sprint")))
                        b.RunParam = p.name;

                    if (p.type == AnimatorControllerParameterType.Bool && b.GroundedParam == null &&
                        (n.Contains("ground") || n.Contains("air")))
                        b.GroundedParam = p.name;
                }
            }
            catch { }

            return b;
        }
    }

    internal sealed class AnimatorBinding
    {
        public bool Known;            // true when matched against the known Larry rig
        public string ForwardParam;   // float, local +Z
        public string StrafeParam;    // float, local +X
        public string WalkParam;      // float, planar speed magnitude
        public string TurnParam;      // float, deg/s
        public string RunParam;       // bool
        public string GroundedParam;  // bool

        /// <summary>The rig's own driving and sitting poses. It already has both.</summary>
        public string DrivingParam;   // bool
        public string SittingParam;   // bool

        public bool Any
        {
            get { return ForwardParam != null || WalkParam != null || RunParam != null; }
        }

        public override string ToString()
        {
            var parts = new List<string>();
            if (ForwardParam != null) parts.Add("forward=" + ForwardParam);
            if (StrafeParam != null) parts.Add("strafe=" + StrafeParam);
            if (WalkParam != null) parts.Add("walk=" + WalkParam);
            if (TurnParam != null) parts.Add("turn=" + TurnParam);
            if (RunParam != null) parts.Add("run=" + RunParam);
            if (GroundedParam != null) parts.Add("grounded=" + GroundedParam);
            if (parts.Count == 0) return "no usable parameters";
            return (Known ? "known rig: " : "guessed: ") + string.Join(", ", parts.ToArray());
        }
    }
}
