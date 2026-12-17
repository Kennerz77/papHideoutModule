using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace PaPHideoutModule
{
    /// <summary>
    /// Marks a renderer that may wear a projected camo on some of its materials. Copied along with the model (the game
    /// instantiates the pooled model for the hands), so a copy finds its camo as well. Which slots are painted is read
    /// from its materials each frame.
    /// </summary>
    public class PaPProjected : MonoBehaviour
    {
        // The gun's root: the camo is projected in its space, so it's one pattern over every part and moves with the gun
        public Transform Root;
        internal Renderer Renderer;
        // The parent the root was last found under (found again when the part moves: pooled model -> hands)
        internal Transform RootFor;

        private void OnEnable()
        {
            Renderer = GetComponent<Renderer>();
            PaPProjector.Live.Add(this);
        }

        private void OnDisable() => PaPProjector.Live.Remove(this);
    }

    /// <summary>
    /// Camos painted as deferred decals: a command buffer before each deferred camera's lighting writes the camo's colour (and spec tint) into the
    /// G-buffer, so the gun keeps its own normals, gloss and light. Drawn over the
    /// painted parts' own meshes, projected from three sides in the gun's space (pap_projected_camo.shader).
    /// </summary>
    public static class PaPProjector
    {
        public class Look
        {
            public Texture2D Albedo, Spec;
            public float Size = 0.3f, Alpha = 0.95f;
            public Color Tint = Color.white, SpecTint = new Color(0.35f, 0.35f, 0.37f, 1f);
            // Drift x, y (tiles a second), hue turns a second, a second drifting layer's strength (0: still)
            public Vector4 Anim;
            // 0: a repeating pattern, sized to the gun; 1: one picture over the whole gun, centred (Sunshine); 2: a motif
            // (an emblem: Etching, Art of War, Patricks) as tall as the gun, so it shows whole along it
            public int Fit;
            // An optional normal map (relief: Etching's engraving), and how strongly it replaces the gun's own normals
            public Texture2D Normal;
            public float NormalStrength;
            // An optional surface map (r smoothness, g metalness: Silver Swirl's polish, Ice's gloss, Mummy's cloth), and how
            // strongly it replaces the gun's own smoothness
            public Texture2D Gloss;
            public float GlossStrength;
            // Drawn as glass (PaPApi.SetGlass): null, a plain camo
            public GlassLook Glass;
        }

        /// <summary>A camo under glass: its depth, its lightning, its glow inside (PaPApi.SetGlass).</summary>
        public class GlassLook
        {
            public float Depth;
            public Texture2D Bolt, Glow;
            public Color BoltColor, GlowColor;
            public float BoltRate, BoltScale, BoltDepth;
            // > 0: each bolt its own colour, turning round the wheel at this pace (PaPApi.SetGlassRainbow)
            public float BoltRainbow;
            public Vector4 GlowArgs;
        }

        private static Texture2D _glassGloss;

        /// <summary>A glass's surface: smooth, no metal (a tiny linear surface map).</summary>
        public static Texture2D GlassGloss
        {
            get
            {
                if (_glassGloss != null)
                    return _glassGloss;
                _glassGloss = new Texture2D(4, 4, TextureFormat.RGBA32, false, true) { name = "PaP glass gloss", wrapMode = TextureWrapMode.Repeat };
                var px = new Color32[16];
                for (int i = 0; i < px.Length; i++)
                    px[i] = new Color32(235, 0, 0, 255);
                _glassGloss.SetPixels32(px);
                _glassGloss.Apply(false, true);
                return _glassGloss;
            }
        }

        /// <summary>The glass's clock (seconds); null: the game's time. An offline render sets its own moment.</summary>
        public static float? Clock;

        private static readonly int GlassId = Shader.PropertyToID("_CamoGlass"), DepthId = Shader.PropertyToID("_CamoDepth"),
            ClockId = Shader.PropertyToID("_CamoClock"), BoltId = Shader.PropertyToID("_CamoBolt"), BoltColorId = Shader.PropertyToID("_CamoBoltColor"),
            BoltArgsId = Shader.PropertyToID("_CamoBoltArgs"), GlowId = Shader.PropertyToID("_CamoGlow"), GlowColorId = Shader.PropertyToID("_CamoGlowColor"),
            GlowArgsId = Shader.PropertyToID("_CamoGlowArgs");

        // The light probe at a part, as Unity's SH constants (the camo's ambient, pass 5)
        private static readonly int[] ShIds =
        {
            Shader.PropertyToID("_CamoSHAr"), Shader.PropertyToID("_CamoSHAg"), Shader.PropertyToID("_CamoSHAb"),
            Shader.PropertyToID("_CamoSHBr"), Shader.PropertyToID("_CamoSHBg"), Shader.PropertyToID("_CamoSHBb"), Shader.PropertyToID("_CamoSHC")
        };

        // The probe light at the part (the map's baked probes, or the scene's ambient where it has none) into the buffer:
        // pass 5 lights the camo's own colour with it in place of the gun's ambient (user, 2026-12-07: "some other camos
        // now look pitch black": the pass only took the gun's ambient away)
        private static void ProbeLight(CommandBuffer b, Renderer r)
        {
            LightProbes.GetInterpolatedProbe(r.bounds.center, r, out SphericalHarmonicsL2 sh);
            for (int ch = 0; ch < 3; ch++)
            {
                b.SetGlobalVector(ShIds[ch], new Vector4(sh[ch, 3], sh[ch, 1], sh[ch, 2], sh[ch, 0] - sh[ch, 6]));
                b.SetGlobalVector(ShIds[ch + 3], new Vector4(sh[ch, 4], sh[ch, 5], sh[ch, 6] * 3f, sh[ch, 7]));
            }
            b.SetGlobalVector(ShIds[6], new Vector4(sh[0, 8], sh[1, 8], sh[2, 8], 1f));
        }

        internal static readonly HashSet<PaPProjected> Live = new HashSet<PaPProjected>();
        private static readonly Dictionary<string, Look> ByName = new Dictionary<string, Look>();
        private static readonly Dictionary<Material, Look> ByMaterial = new Dictionary<Material, Look>();
        private static readonly Dictionary<Camera, CommandBuffer> Buffers = new Dictionary<Camera, CommandBuffer>();
        private static readonly HashSet<string> LoggedCameras = new HashSet<string>();
        private static readonly List<PaPProjected> Dead = new List<PaPProjected>();
        private static readonly List<Material> Mats = new List<Material>();
        private static readonly RenderTargetIdentifier[] Targets2 = { BuiltinRenderTextureType.GBuffer0, BuiltinRenderTextureType.GBuffer1 };
        // With the G-buffer's normals too: only a shader that writes them ("PaP/ProjectedCamoN", the bundle from
        // 2026-11-27 on); an older bundle's shader writes two targets and a third bound would get garbage normals
        private static readonly RenderTargetIdentifier[] Targets3 = { BuiltinRenderTextureType.GBuffer0, BuiltinRenderTextureType.GBuffer1, BuiltinRenderTextureType.GBuffer2 };

        private static RenderTargetIdentifier[] Targets => _material != null && _material.shader != null && _material.shader.name.EndsWith("N") ? Targets3 : Targets2;

        private static readonly int RelId = Shader.PropertyToID("_CamoRel"), UseRelId = Shader.PropertyToID("_CamoUseRel");

        private static readonly int RootId = Shader.PropertyToID("_CamoRoot"), TexId = Shader.PropertyToID("_CamoTex"),
            SpecId = Shader.PropertyToID("_CamoSpec"), SizeId = Shader.PropertyToID("_CamoSize"), AlphaId = Shader.PropertyToID("_CamoAlpha"),
            TintId = Shader.PropertyToID("_CamoTint"), SpecTintId = Shader.PropertyToID("_CamoSpecTint"), UseMaskId = Shader.PropertyToID("_UseMask"),
            AnimId = Shader.PropertyToID("_CamoAnim"),
            OffsetId = Shader.PropertyToID("_CamoOffset"),
            NormalId = Shader.PropertyToID("_CamoNormal"), NormalStrengthId = Shader.PropertyToID("_CamoNormalStrength"),
            GlossId = Shader.PropertyToID("_CamoGloss"), GlossStrengthId = Shader.PropertyToID("_CamoGlossStrength"),
            ShineId = Shader.PropertyToID("_CamoShine"), SatId = Shader.PropertyToID("_CamoSat");

        // Each gun root's drawn bounds in its own space, and how many camo'd parts it was measured with
        private static readonly Dictionary<Transform, (Bounds b, int parts)> RootBounds = new Dictionary<Transform, (Bounds, int)>();
        private static readonly List<PaPProjected> RootParts = new List<PaPProjected>();

        private static Bounds BoundsOf(Transform root)
        {
            // Its camo'd parts only (not a laser's beam or a muzzle flash mesh), measured once per gun and again only when
            // parts come or go: re-measuring as it animated moved the pattern's middle and the camo jumped (2026-11-26),
            // and once for good let a gun measured before its parts were in keep a lopsided middle (2026-11-27)
            // Still jumping in a match (user, 2026-11-28: "camo still jumps around inside the gun"): each re-measure boxed
            // the parts on the world's axes, so the middle and the tile size depended on how the gun was angled; now a mesh
            // part is boxed in its own space and carried into the gun's (the same whatever the angle). The magazine never
            // counts (user, 2026-11-28 video: the M1A's marble came out magnified after a reload: the box, kept growing,
            // took in the mag where the hand held it), so the box is the gun's alone and measured fresh when parts change
            root.GetComponentsInChildren(false, RootParts);
            bool known = RootBounds.TryGetValue(root, out var had);
            if (known && had.parts == RootParts.Count)
                return had.b;
            bool any = false;
            var b = new Bounds();
            Matrix4x4 toRoot = root.worldToLocalMatrix;
            foreach (PaPProjected part in RootParts)
            {
                Renderer r = part.Renderer;
                if (r == null || !(r is MeshRenderer || r is SkinnedMeshRenderer) || !r.enabled || IsMagazine(r.transform, root))
                    continue;
                MeshFilter f = r is MeshRenderer ? r.GetComponent<MeshFilter>() : null;
                bool local = f != null && f.sharedMesh != null;
                Bounds w = local ? f.sharedMesh.bounds : r.bounds;
                Matrix4x4 m = local ? toRoot * r.localToWorldMatrix : toRoot;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 c = w.center + Vector3.Scale(w.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                    Vector3 l = m.MultiplyPoint3x4(c);
                    if (!any)
                        b = new Bounds(l, Vector3.zero);
                    else
                        b.Encapsulate(l);
                    any = true;
                }
            }
            // Nothing but a magazine painted: keep what it had
            if (!any && known)
                b = had.b;
            if (RootBounds.Count > 200)
                RootBounds.Clear();
            RootBounds[root] = (b, RootParts.Count);
#if !RELEASE
            // Dev builds only: a release match wrote ~100 of these (every gun seen, every time its size changed)
            if (!known || had.b != b)
                PaPHideoutModulePlugin.Log.LogInfo($"[camo] gun {root.name} measured: middle {b.center.ToString("F3")}, size {b.size.ToString("F3")}, {RootParts.Count} part(s)");
#endif
            return b;
        }

        // A magazine's part (in a magazine slot, or a mag model): it leaves the gun on a reload
        private static bool IsMagazine(Transform t, Transform root)
        {
            for (; t != null && t != root; t = t.parent)
            {
                string n = t.name;
                if (n.StartsWith("mod_magazine", System.StringComparison.OrdinalIgnoreCase) || n.StartsWith("mag_", System.StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static Material _material;
        private static bool _tried, _hooked;

        /// <summary>The projector's material (null until the bundle's in, or if the shader didn't load: then the old UV way).</summary>
        public static Material Material
        {
            get
            {
                if (_material != null || _tried || PaPAssets.Preloading)
                    return _material;
                _tried = true;
                Shader shader = PaPAssets.ProjectedCamoShader;
                if (shader == null || !shader.isSupported)
                {
                    PaPHideoutModulePlugin.Log.LogWarning($"[camo] projected camo shader {(shader == null ? "missing" : "not supported")}: camos go on by UVs");
                    return null;
                }
                _material = new Material(shader) { name = "PaP projected camo", hideFlags = HideFlags.DontSave };
                return _material;
            }
        }

        public static void Hook()
        {
            if (_hooked)
                return;
            _hooked = true;
            Camera.onPreRender += OnPreRender;
            Camera.onPostRender += CheckMoved;
        }

        /// <summary>A painted material (by its name) wears this look through the projector.</summary>
        public static void Register(Material painted, Look look)
        {
            ByName[painted.name] = look;
            // Misses remembered before this look was known (a copy of it seen early) are looked up again
            var misses = new List<Material>();
            foreach (var pair in ByMaterial)
                if (pair.Value == null || pair.Key == null)
                    misses.Add(pair.Key);
            foreach (Material m in misses)
                ByMaterial.Remove(m);
            ByMaterial[painted] = look;
        }

        public static bool IsProjected(Material m) => m != null && LookOf(m) != null;

        /// <summary>The renderer draws its projected slots; <paramref name="root"/> is the gun the pattern follows.</summary>
        public static void Mark(Renderer renderer, Transform root)
        {
            if (renderer == null)
                return;
            PaPProjected p = renderer.GetComponent<PaPProjected>() ?? renderer.gameObject.AddComponent<PaPProjected>();
            // The root is always worked out here (WeaponRootOf), never taken from the painter: a repaint (every reload)
            // handed over the gun's container and, the part's parent unchanged, it stuck, so the pattern was projected
            // from another place and jumped (user, 2026-11-28: the M1911's camo "stuck when spawning but reloading broke
            // it again"; the log had the same parts on "weapon" and on the container)
            p.Root = null;
            p.RootFor = null;
            p.Renderer = renderer;
        }

        private static Look LookOf(Material m)
        {
            if (m == null)
                return null;
            if (ByMaterial.TryGetValue(m, out Look look))
                return look;
            // The game's own copy of ours ("... (Instance)"): by name
            string name = m.name;
            int cut = name.IndexOf(" (Instance)", System.StringComparison.Ordinal);
            if (cut >= 0)
                name = name.Substring(0, cut);
            ByName.TryGetValue(name, out look);
            ByMaterial[m] = look;
            return look;
        }

        // The glass's glow and lightning: a second buffer per camera, just after the lighting, added into the light buffer
        // (drawn before the lighting it was gated on HDR and nothing glowed in the game, user 2026-11-28; after the
        // forward opaques it never ran offline). Checked offline with and without HDR (glass_preview.ps1)
        private static readonly Dictionary<Camera, CommandBuffer> Lights = new Dictionary<Camera, CommandBuffer>();

        private static void OnPreRender(Camera cam)
        {
            if (cam == null)
                return;
            bool have = Buffers.TryGetValue(cam, out CommandBuffer buf);
            Lights.TryGetValue(cam, out CommandBuffer light);
            if (Live.Count == 0)
            {
                if (have)
                    buf.Clear();
                light?.Clear();
                return;
            }
            if (cam.cameraType != CameraType.Game || Material == null)
                return;
            if (cam.actualRenderingPath != RenderingPath.DeferredShading)
            {
                if (LoggedCameras.Add(cam.name))
                    PaPHideoutModulePlugin.Log.LogInfo($"[camo] camera {cam.name} renders {cam.actualRenderingPath}: no projected camos there");
                return;
            }
            if (!have)
            {
                buf = new CommandBuffer { name = "[PaP] Projected camos" };
                cam.AddCommandBuffer(CameraEvent.BeforeLighting, buf);
                Buffers[cam] = buf;
#if !RELEASE
                PaPHideoutModulePlugin.Log.LogInfo($"[camo] projected camos on camera {cam.name} (HDR {cam.allowHDR})");
#endif
            }
            bool glassOk = _material.passCount >= 4;
            if (light == null && glassOk)
            {
                light = new CommandBuffer { name = "[PaP] Glass camos' light" };
                cam.AddCommandBuffer(CameraEvent.AfterLighting, light);
                Lights[cam] = light;
            }
            buf.Clear();
            light?.Clear();
            bool begun = false, lit = false;
            float now = Clock ?? Time.time;
            buf.SetGlobalFloat(ClockId, now);
            // The glow breathes a little (the Origins crystal's pulse)
            float pulse = 0.78f + 0.22f * Mathf.Sin(now * 1.1f) + 0.08f * Mathf.Sin(now * 2.9f);
            foreach (PaPProjected p in Live)
            {
                if (p == null)
                {
                    Dead.Add(p);
                    continue;
                }
                Renderer r = p.Renderer;
                if (r == null || !r.enabled || !r.isVisible || (cam.cullingMask & (1 << r.gameObject.layer)) == 0)
                    continue;
                r.GetSharedMaterials(Mats);
                int subMeshes = SubMeshes(r);
                for (int i = 0; i < Mats.Count; i++)
                {
                    Look look = LookOf(Mats[i]);
                    if (look?.Albedo == null)
                        continue;
                    if (!begun)
                    {
                        buf.SetRenderTarget(Targets, BuiltinRenderTextureType.CameraTarget);
                        begun = true;
                    }
                    // The gun this part is on (the weapon model's own root): a root kept from another copy of the model (the
                    // pooled one it was painted on) stood still while the gun moved, so the pattern slid over it
                    // Always the nearest weapon root: one higher up (the hands' rig) projected the camo in the body's space,
                    // so it slid over the gun as the player moved (user, 2026-11-27: the M1A's red hex "moves when the
                    // character does like theres a second one on there")
                    if (p.Root == null || p.RootFor != p.transform.parent || !p.transform.IsChildOf(p.Root))
                    {
                        p.Root = WeaponRootOf(p.transform);
                        p.RootFor = p.transform.parent;
                    }
                    Transform root = p.Root;
                    Bounds gun = BoundsOf(root);
                    Watch(cam, r, root);
                    GlassLook g = glassOk ? look.Glass : null;
                    bool gloss = look.Gloss != null && look.GlossStrength > 0f && _material.passCount >= 3;
                    Globals(buf, r, root, gun, look, g, gloss, pulse);
                    int sub = Mathf.Clamp(i, 0, Mathf.Max(0, subMeshes - 1));
                    buf.DrawRenderer(r, _material, sub, 0);
                    if (gloss)
                    {
                        buf.DrawRenderer(r, _material, sub, 1);
                        buf.DrawRenderer(r, _material, sub, 2);
                    }
                    // The gun's own share of the light buffer (its G-buffer pass already wrote ambient from its own
                    // colour) swapped under the camo for the camo's colour in the probe's light, so pale parts stop
                    // showing through it (user, 2026-12-07: "aug and deagle are more examples"). HDR only: an LDR light
                    // buffer holds 2^-light, where this blend would brighten
                    // Glass too since 2026-12-07 (its picture's colour; skipped, pale guns read white under it)
                    if (cam.allowHDR && _material.passCount >= 6)
                    {
                        buf.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                        ProbeLight(buf, r);
                        buf.DrawRenderer(r, _material, sub, 5);
                        buf.SetRenderTarget(Targets, BuiltinRenderTextureType.CameraTarget);
                    }
                    if (g != null && light != null)
                    {
                        if (!lit)
                        {
                            light.SetGlobalFloat(ClockId, now);
                            lit = true;
                        }
                        Globals(light, r, root, gun, look, g, gloss, pulse);
                        // An HDR camera's light buffer takes the light added; one without HDR holds 2^-light, so it's
                        // multiplied in as 2^-light (added there, the colours came out as their opposites and the bolts
                        // dark: the Lab's camera, user 2026-11-28)
                        light.DrawRenderer(r, _material, sub, cam.allowHDR || _material.passCount < 5 ? 3 : 4);
                    }
                }
            }
            foreach (PaPProjected d in Dead)
                Live.Remove(d);
            Dead.Clear();
        }

        // ---------- Dev: does anything move a camo'd part against its gun after the camo was placed? ----------
        // (user, 2026-11-28: "camos in match still move around on the gun when looking around"): the part -> gun matrix taken
        // here, compared after the camera has drawn; a difference means the game moved them apart after us, said in the log

        private static readonly Dictionary<Renderer, (Transform root, Matrix4x4 rel, Matrix4x4 world)> Watched = new Dictionary<Renderer, (Transform, Matrix4x4, Matrix4x4)>();
        private static float _nextMovedLog;
        private static readonly HashSet<string> Described = new HashSet<string>();

        // Off (2026-11-29): the camo-jump fix is confirmed in co-op, and these wrote a line per gun part (logs must stay
        // quiet in final builds); set true to hunt a camo moving on its gun again
        private const bool DiagnoseMoves = false;

        private static void Watch(Camera cam, Renderer r, Transform root)
        {
            if (!DiagnoseMoves || cam.name != "FPS Camera" || Watched.Count > 40)
                return;
            Watched[r] = (root, root.worldToLocalMatrix * r.localToWorldMatrix, root.localToWorldMatrix);
            string key = r.name + "|" + root.name;
            if (Described.Count < 60 && Described.Add(key))
            {
                var path = new List<string>();
                for (Transform t = r.transform.parent; t != null && t != root && path.Count < 8; t = t.parent)
                    path.Add(t.name);
                PaPHideoutModulePlugin.Log.LogInfo($"[camo] in the hands: {r.name} ({(r is SkinnedMeshRenderer ? "skinned" : "mesh")}) on {root.name}" +
                                                   $"{(r.transform.IsChildOf(root) ? "" : " (NOT under it)")}, via {string.Join(" < ", path)}");
            }
        }

        private static void CheckMoved(Camera cam)
        {
            if (!DiagnoseMoves || cam == null || cam.name != "FPS Camera" || Watched.Count == 0)
                return;
            float worst = 0f, rootMoved = 0f;
            string worstName = null;
            foreach (var pair in Watched)
            {
                Renderer r = pair.Key;
                var (root, rel, world) = pair.Value;
                if (r == null || root == null)
                    continue;
                Matrix4x4 now = root.worldToLocalMatrix * r.localToWorldMatrix;
                float d = Vector3.Distance(now.MultiplyPoint3x4(Vector3.zero), rel.MultiplyPoint3x4(Vector3.zero));
                if (d > worst)
                {
                    worst = d;
                    worstName = r.name;
                }
                rootMoved = Mathf.Max(rootMoved, Vector3.Distance(root.localToWorldMatrix.MultiplyPoint3x4(Vector3.zero), world.MultiplyPoint3x4(Vector3.zero)));
            }
            Watched.Clear();
            if ((worst > 0.0005f || rootMoved > 0.0005f) && Time.unscaledTime >= _nextMovedLog)
            {
                _nextMovedLog = Time.unscaledTime + 3f;
                PaPHideoutModulePlugin.Log.LogInfo($"[camo] moved after the camo was placed: a part against its gun {worst * 1000f:0.0} mm ({worstName}), the gun itself {rootMoved * 1000f:0.0} mm");
            }
        }

        // One part's camo settings as globals, into the buffer that draws it (the glass's light buffer runs later, so it
        // sets its own)
        private static void Globals(CommandBuffer b, Renderer r, Transform root, Bounds gun, Look look, GlassLook g, bool gloss, float pulse)
        {
            b.SetGlobalMatrix(RootId, root.worldToLocalMatrix);
            // Part -> gun: holds when EFT moves the hands after this (the world matrix alone made the pattern slide in a
            // match). Skinned parts keep the world path (their vertices' space is the root bone's).
            bool rel = !(r is SkinnedMeshRenderer);
            b.SetGlobalMatrix(RelId, rel ? root.worldToLocalMatrix * r.localToWorldMatrix : Matrix4x4.identity);
            b.SetGlobalFloat(UseRelId, rel ? 1f : 0f);
            b.SetGlobalVector(OffsetId, gun.center);
            b.SetGlobalTexture(TexId, look.Albedo);
            b.SetGlobalTexture(SpecId, look.Spec != null ? (Texture)look.Spec : Texture2D.grayTexture);
            b.SetGlobalFloat(SizeId, TileSize(look, gun.size));
            b.SetGlobalFloat(AlphaId, look.Alpha);
            // In a raid a bright camo is toned down to a raid-like brightness: its menu art saturated to flat white under
            // the raid's ambient light, the pattern gone (user, 2026-11-28: White Marble "overly bright" in a match, fine
            // in the menus). Dark camos stay as they are
            // A camo's own raid look (PaPApi.SetCamoRaidLook): brighter or darker, deeper relief, more shine; and every
            // relief a little deeper in a raid (its dull light flattened what read well in the menus: user, 2026-11-28)
            (float brightness, float relief, float shine) raid = (1f, 1f, 1f);
            bool inRaid = InRaid;
            if (inRaid && look.Albedo != null && PaPCamo.CamoRaid.TryGetValue(look.Albedo, out var own))
                raid = own;
            float k = inRaid ? RaidScale(look.Albedo) * raid.brightness : 1f;
            b.SetGlobalColor(TintId, new Color(look.Tint.r * k, look.Tint.g * k, look.Tint.b * k, look.Tint.a));
            float sk = inRaid ? RaidSpec : 1f;
            b.SetGlobalColor(SpecTintId, new Color(look.SpecTint.r * sk, look.SpecTint.g * sk, look.SpecTint.b * sk, look.SpecTint.a));
            b.SetGlobalFloat(ShineId, inRaid ? raid.shine : 1f);
            b.SetGlobalFloat(SatId, inRaid ? RaidSaturation : 1f);
            b.SetGlobalFloat(UseMaskId, 0f);
            b.SetGlobalVector(AnimId, look.Anim);
            b.SetGlobalTexture(NormalId, look.Normal != null ? (Texture)look.Normal : Texture2D.normalTexture);
            b.SetGlobalFloat(NormalStrengthId, look.Normal != null ? look.NormalStrength * (inRaid ? RaidRelief * raid.relief : 1f) : 0f);
            // A surface map only with a shader that has the smoothness passes (the bundle from 2026-11-27 on)
            b.SetGlobalTexture(GlossId, gloss ? (Texture)look.Gloss : Texture2D.blackTexture);
            b.SetGlobalFloat(GlossStrengthId, gloss ? look.GlossStrength : 0f);
            b.SetGlobalFloat(GlassId, g != null ? 1f : 0f);
            if (g == null)
                return;
            // The glow and the lightning a touch softer in a raid (bloom and the dark maps made them glare)
            float ek = InRaid ? 0.7f : 1f;
            b.SetGlobalFloat(DepthId, g.Depth);
            b.SetGlobalTexture(BoltId, g.Bolt != null ? (Texture)g.Bolt : Texture2D.blackTexture);
            b.SetGlobalColor(BoltColorId, g.Bolt != null ? new Color(g.BoltColor.r, g.BoltColor.g, g.BoltColor.b, g.BoltColor.a * ek) : Color.clear);
            b.SetGlobalVector(BoltArgsId, new Vector4(g.BoltRate, Mathf.Max(0.05f, g.BoltScale), g.BoltDepth, Mathf.Max(0f, g.BoltRainbow)));
            b.SetGlobalTexture(GlowId, g.Glow != null ? (Texture)g.Glow : Texture2D.blackTexture);
            b.SetGlobalColor(GlowColorId, g.Glow != null ? new Color(g.GlowColor.r, g.GlowColor.g, g.GlowColor.b, g.GlowColor.a * ek * pulse) : Color.clear);
            b.SetGlobalVector(GlowArgsId, new Vector4(g.GlowArgs.x, g.GlowArgs.y, g.GlowArgs.z, g.GlowArgs.w <= 0f ? 1f : g.GlowArgs.w));
        }

        /// <summary>
        /// One tile of the camo on this gun, in metres (tools\check_camos.py in SPZombies draws every gun with the same rule):
        /// a pattern sized to the gun (user, 2026-11-27: on a pistol a rifle-sized pattern showed two or three blotches),
        /// one picture over the whole gun, or a motif as tall as the gun.
        /// </summary>
        public static float TileSize(Look look, Vector3 size)
        {
            float a = Mathf.Abs(size.x), b = Mathf.Abs(size.y), c = Mathf.Abs(size.z);
            float longest = Mathf.Max(a, Mathf.Max(b, c)), shortest = Mathf.Min(a, Mathf.Min(b, c)), middle = a + b + c - longest - shortest;
            if (look.Fit == 1)
                return Mathf.Max(0.05f, longest * 1.08f);
            if (look.Fit == 2)
                return Mathf.Clamp(middle * 1.15f, 0.1f, longest * 0.8f);
            return look.Size * Mathf.Clamp(longest / 0.9f, 0.35f, 1.15f);
        }

        private static Transform WeaponRootOf(Transform t)
        {
            // The gun's own "weapon" bone when the part rides it (always, whether or not the prefab is found or active): in
            // the hands that bone bobs and sways under a still prefab root, and a pattern projected from the root swam over
            // the gun as the player moved (user, 2026-11-27: marble on the M1911 "like its staying in place as i move").
            // The outermost one, below any prefab
            Component prefab = null;
            try
            {
                prefab = t.GetComponentInParent<WeaponPrefab>(true);
            }
            catch
            {
            }
            Transform bone = null;
            for (Transform a = t; a != null && (prefab == null || a != prefab.transform); a = a.parent)
                if (string.Equals(a.name, "weapon", System.StringComparison.OrdinalIgnoreCase))
                    bone = a;
            if (bone != null)
                return bone;
            if (prefab != null)
                return prefab.transform;
            // No weapon prefab (a stripped copy): the top of its own model
            Transform top = t;
            while (top.parent != null && top.parent.GetComponent<Animator>() == null && top.parent.parent != null)
                top = top.parent;
            return top;
        }

        // ---------- Raid brightness ----------

        /// <summary>A camo's average colour (linear) is brought down to this in a raid, if it's brighter (PaPApi.SetRaidCamoLevel).</summary>
        public static float RaidTarget = 0.3f;

        /// <summary>The spec tint's scale in a raid.</summary>
        public static float RaidSpec = 0.65f;

        /// <summary>Every camo's relief in a raid, times this (the raid's flat light hid what showed in the menus).</summary>
        public static float RaidRelief = 1.35f;

        /// <summary>Every camo's colour saturation in a raid, times this (the raid's grey light drained what the menus show).</summary>
        public static float RaidSaturation = 1.3f;

        private static readonly Dictionary<Texture, float> MeanOf = new Dictionary<Texture, float>();
        private static int _raidFrame = -1;
        private static bool _inRaid;

        // A game world means a raid (the menus and the Lab have none)
        private static bool InRaid
        {
            get
            {
                if (_raidFrame != Time.frameCount)
                {
                    _raidFrame = Time.frameCount;
                    _inRaid = Comfort.Common.Singleton<EFT.GameWorld>.Instantiated;
                }
                return _inRaid;
            }
        }

        private static float RaidScale(Texture albedo)
        {
            float mean = Mean(albedo);
            return mean > RaidTarget ? Mathf.Clamp(RaidTarget / mean, 0.35f, 1f) : 1f;
        }

        // The texture's average brightness, linear, read once through a tiny render texture (works on unreadable ones)
        private static float Mean(Texture t)
        {
            if (t == null)
                return 0f;
            if (MeanOf.TryGetValue(t, out float m))
                return m;
            m = 0f;
            try
            {
                RenderTexture rt = RenderTexture.GetTemporary(16, 16, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                RenderTexture was = RenderTexture.active;
                Graphics.Blit(t, rt);
                RenderTexture.active = rt;
                var read = new Texture2D(16, 16, TextureFormat.RGBA32, false);
                read.ReadPixels(new Rect(0, 0, 16, 16), 0, 0);
                read.Apply(false);
                RenderTexture.active = was;
                RenderTexture.ReleaseTemporary(rt);
                double sum = 0;
                foreach (Color32 c in read.GetPixels32())
                {
                    Color lin = ((Color)c).linear;
                    sum += lin.r * 0.2126 + lin.g * 0.7152 + lin.b * 0.0722;
                }
                Object.Destroy(read);
                m = (float)(sum / 256.0);
#if !RELEASE
                PaPHideoutModulePlugin.Log.LogInfo($"[camo] {t.name}: average brightness {m:0.00} (raid scale {(m > RaidTarget ? Mathf.Clamp(RaidTarget / m, 0.35f, 1f) : 1f):0.00})");
#endif
            }
            catch (System.Exception e)
            {
                PaPHideoutModulePlugin.Log.LogWarning($"[camo] couldn't measure {t.name}: {e.Message}");
            }
            MeanOf[t] = m;
            return m;
        }

        private static int SubMeshes(Renderer r)
        {
            if (r is SkinnedMeshRenderer s)
                return s.sharedMesh != null ? s.sharedMesh.subMeshCount : 1;
            MeshFilter f = r.GetComponent<MeshFilter>();
            return f != null && f.sharedMesh != null ? f.sharedMesh.subMeshCount : 1;
        }
    }
}
