using System.Collections.Generic;
using System.Linq;
using EFT;
using EFT.AssetsManager;
using EFT.InventoryLogic;
using UnityEngine;

namespace PaPHideoutModule
{
    /// <summary>
    /// Paints the the original Pack-a-Punch camo on item models, part by part. The camo belongs to the 115 Infused gun: every
    /// part wears it while it sits on one, and none anywhere else. Each part is matched to its item through the
    /// model's slot views, so an attachment is judged by where it sits now. Painted materials are cached per original
    /// material, so repainting is just a material swap and the same gun never builds new materials twice.
    /// </summary>
    internal static class PaPCamo
    {
        // _MainTex: the game's / built-in shaders. _BaseMap / _BaseColorMap: URP/HDRP-style shaders some modded guns ship with
        private static readonly int[] BaseColorTextures =
            { Shader.PropertyToID("_MainTex"), Shader.PropertyToID("_BaseMap"), Shader.PropertyToID("_BaseColorMap") };
        private static readonly int[] BaseColors =
            { Shader.PropertyToID("_Color"), Shader.PropertyToID("_BaseColor") };

        private static readonly int EmissionMap = Shader.PropertyToID("_EmissionMap");
        private static readonly int EmissionColor = Shader.PropertyToID("_EmissionColor");
        private const float CamoEmission = 0.06f;
        // The default camo's texture is already jet black with red traces (the the original maps, baked by the bundle build): no
        // tint, and the glow is the texture itself, so only the traces light up
        private static readonly Color DefaultTint = Color.white;
        private static readonly Color DefaultGlow = new Color(0.25f, 0.25f, 0.25f, 1f);
        private static readonly int HasTint = Shader.PropertyToID("_HasTint");
        private static readonly int SpecMap = Shader.PropertyToID("_SpecMap");
        // The default camo's circuitry at twice the size: fewer, bigger circuits across a gun
        private const float DefaultTiling = 0.5f;
        private static readonly int BaseTintColor = Shader.PropertyToID("_BaseTintColor");

        // Lenses, reticles, glass, lasers and effects keep their own look
        private static readonly string[] SkipShaderWords = { "lens", "reticle", "collimator", "glass", "optic", "laser", "particle", "flash", "sprite", "transparent", "additive" };

        // original -> painted, and back
        private static readonly Dictionary<Material, Material> Painted = new Dictionary<Material, Material>();
        // The other two looks (Origins crystal, Origins metal plating) keep their own painted copies
        private static bool _iconPass;
        private static readonly Dictionary<Material, Material>[] IconKinds =
            { new Dictionary<Material, Material>(), new Dictionary<Material, Material>(), new Dictionary<Material, Material>(), new Dictionary<Material, Material>() };
        // 0 the original camo, 1 Origins crystal, 2 Origins metal plating, 3 Origins split: crystal and plating on one material
        private static readonly Dictionary<Material, Material>[] PaintedKinds =
            { Painted, new Dictionary<Material, Material>(), new Dictionary<Material, Material>(), new Dictionary<Material, Material>() };

        private static bool IsCrystal(int kind) => kind == 1 || kind == 3;
        private static readonly Dictionary<Material, Material> Originals = new Dictionary<Material, Material>();

        // Item models the hooks have seen and the item each shows, so refreshes don't scan the scene
        private static readonly Dictionary<GameObject, Item> Models = new Dictionary<GameObject, Item>();

        /// <summary>
        /// Paints (or un-paints) every part of a model of <paramref name="item"/>. <paramref name="force"/> overrides
        /// each part's own state: true paints all but the bullets, false leaves it plain (icon photos, which must match
        /// the icon hash taken when they were asked for).
        /// </summary>
        public static void Apply(GameObject go, Item item, bool? force = null)
        {
            if (go == null)
                return;
            if (force.HasValue)
            {
                Models.Remove(go); // a photo model goes back to the pool; a refresh mustn't repaint it meanwhile
                _iconPass = true; // pictures get their own, darker copies: the studio's lights are far brighter than the hideout's
                _custom = CustomFor(item);
                try
                {
                Texture2D look = _custom?.Albedo ?? PaPAssets.CamoAlbedo;
                if (force.Value || IsPainted(go))
                    foreach (var (renderer, owner) in Parts(go, item))
                        SetPainted(renderer, force.Value && look != null && !(owner is Ammo) && !IsAmmoModel(renderer.transform, go.transform), look, owner);
                }
                finally
                {
                    _iconPass = false;
                    _custom = null;
                }
                return;
            }
            // Most models (loose loot, ordinary parts) have nothing to paint or un-paint: skip them quickly. Weapons are
            // always tracked, so a gun held in the machine gets its camo on release
            bool weapon = item is Weapon;
            if (!weapon && !OnInfusedGun(item) && !IsPainted(go))
            {
                Models.Remove(go);
                return;
            }
            // A camo the gun's owner chose in another mod (SPZombies' mastery and prestige camos): it wears that
            // instead of plain, and over the upgrade too if they keep it Pack-a-Punched
            if (CamoProvider != null && item != null && OwnCamo(go, item))
            {
                Models[go] = item;
                return;
            }
            UnHue(go);
            if (item != null)
                Models[go] = item;
            try
            {
                PaPHideoutModulePlugin.SyncAliasesNow();
            }
            catch (System.Exception e)
            {
                // The weapons-mode copy can be mid-move; the next frame's sync catches up
                PaPHideoutModulePlugin.Log.LogWarning($"PaP alias sync skipped: {e.Message}");
            }

            // A null item means plain all over (the machine's display gun on its way in, or going back to the pool)
            _custom = item != null ? CustomFor(item) : null;
            Texture2D camo = item != null ? (_custom?.Albedo ?? PaPAssets.CamoAlbedo) : null;
            // The model's root, for a look that's projected in its space (the classic look on a Standard-shader mod gun)
            _paintRoot = go.transform;
            try
            {
                foreach (var (renderer, owner) in Parts(go, item))
                {
                    // Bullets never wear it: not as rounds in a mag or the chamber, not as loose ammo
                    bool ammo = owner is Ammo || IsAmmoModel(renderer.transform, go.transform);
                    SetPainted(renderer, camo != null && !ammo && OnInfusedGun(owner), camo, owner);
                }
            }
            finally
            {
                _custom = null;
                _paintRoot = null;
            }
        }

        /// <summary>
        /// The camo belongs to the infused gun: a part wears it exactly while it sits on one (itself or anything up
        /// its parent chain is an infused weapon, not still held in the machine). Taken off, it's plain again; put on,
        /// it's painted. Never ammo.
        /// </summary>
        public static bool OnInfusedGun(Item item)
        {
            if (item == null || item is Ammo)
                return false;
            var seen = new HashSet<Item>();
            for (; item != null && seen.Add(item) && seen.Count < 32; item = item.CurrentAddress?.Container?.ParentItem)
            {
                if (item is Weapon && PaPRegistry.IsInfused(item.Id))
                    return !IsHeld(item) && !Excluded.Contains(item.TemplateId.ToString()) && !PaPOtherCamos.Covers(item);
            }
            return false;
        }

        // Weapon templates that keep their own look when infused (other mods, through PaPApi)
        private static readonly HashSet<string> Excluded = new HashSet<string>();

        /// <summary>
        /// A weapon's own default camo (a mod weapon's original upgraded look, through PaPApi.SetDefaultCamo): used in place
        /// of the chosen default look on that weapon and what sits on it. The Origins machine's looks are unchanged.
        /// </summary>
        public sealed class CustomCamo
        {
            public string Tag;
            public Texture2D Albedo, Spec;
            // For materials on Unity's Standard (Specular setup) shader: the spec colour + gloss map and the normal map
            // (a metallic look with depth, where the game's own shader only takes a spec map)
            public Texture2D SpecGloss, Normal;
            public float Tiling = 1f, Glow = 0.05f;
            // An animated camo (projected only): drift x, y (tiles a second), hue turns a second, a second layer's strength
            public Vector4 Anim;
            // anim's 5th entry: 0 a repeating pattern, 1 one picture over the whole gun (centred), 2 a motif as tall as the gun
            public int Fit;
            // Its spec and reflection colours (null: the warm gold the mod guns' own etchings want)
            public Color? SpecTint, ReflectTint;
            // Only materials whose name contains one of these wear it (the rest keep their own look); null: all
            public string[] Only;
            public readonly Dictionary<Material, Material> Painted = new Dictionary<Material, Material>();
            public readonly Dictionary<Material, Material> Icons = new Dictionary<Material, Material>();
        }

        private static readonly Dictionary<string, CustomCamo> Customs = new Dictionary<string, CustomCamo>();

        // A preview's machine (PaintPreview): true Origins, false the default look; null when not previewing
        private static bool? _previewOrigins;

        /// <summary>
        /// Another mod's camo for a gun (PaPApi.SetCamoProvider): given the gun, null for none, or
        /// { origins look (bool), albedo, spec, tiling, glow, crystal hue, crystal glow pattern, keep when upgraded (bool), storm (bool) }.
        /// </summary>
        public static System.Func<Item, object[]> CamoProvider;

        /// <summary>A caller's camo's normal map (PaPApi.SetCamoNormal), by its albedo: relief on the projected camo.</summary>
        internal static readonly Dictionary<Texture2D, (Texture2D normal, float strength)> CamoNormals = new Dictionary<Texture2D, (Texture2D, float)>();
        /// <summary>A caller's camo's surface map (PaPApi.SetCamoGloss: r smoothness, g metalness), by its albedo.</summary>
        internal static readonly Dictionary<Texture2D, (Texture2D gloss, float strength)> CamoGloss = new Dictionary<Texture2D, (Texture2D, float)>();
        /// <summary>A caller's camo's look in a raid (PaPApi.SetCamoRaidLook): brightness, relief and shine multipliers, by its albedo.</summary>
        internal static readonly Dictionary<Texture2D, (float brightness, float relief, float shine)> CamoRaid = new Dictionary<Texture2D, (float, float, float)>();
        /// <summary>A caller's camo drawn as glass (PaPApi.SetGlass), by its albedo.</summary>
        internal static readonly Dictionary<Texture2D, PaPProjector.GlassLook> Glass = new Dictionary<Texture2D, PaPProjector.GlassLook>();
        // (a 10th entry, when there: float[] anim, as PaintPreview's)
        private static readonly HashSet<int> OwnCamoLogged = new HashSet<int>();

        /// <summary>The owner's own camo on a model of their gun even while the machine holds it (the display gun going in).
        /// Nothing chosen (or no provider): left as it is.</summary>
        public static void ApplyOwn(GameObject go, Item item)
        {
            if (go == null || item == null || CamoProvider == null)
                return;
            _ignoreHeld = true;
            try
            {
                // Not tracked: a refresh meanwhile would see the held gun and take the camo off again
                OwnCamo(go, item);
                Models.Remove(go);
            }
            finally
            {
                _ignoreHeld = false;
            }
        }

        private static bool _ignoreHeld;

        private static bool OwnCamo(GameObject go, Item item)
        {
            Weapon gun = null;
            var seen = new HashSet<Item>();
            for (Item i = item; i != null && seen.Add(i) && seen.Count < 32; i = i.CurrentAddress?.Container?.ParentItem)
                if (i is Weapon w)
                {
                    gun = w;
                    break;
                }
            if (gun == null || IsHeld(gun) && !_ignoreHeld)
                return false;
            object[] d;
            try
            {
                d = CamoProvider(gun);
            }
            catch
            {
                return false;
            }
            if (d == null || d.Length < 9)
                return false;
            // Upgraded: the upgrade's own look, unless they keep their camo
            if (OnInfusedGun(gun) && (PaPHideoutModulePlugin.CamoOverrides || !(bool)d[7]))
                return false;
            bool origins = (bool)d[0];
            if (OwnCamoLogged.Add(go.GetInstanceID()))
                PaPHideoutModulePlugin.Log.LogInfo($"[camo] {gun.TemplateId}'s model {go.name}: the owner's own camo ({(d[1] as Texture2D)?.name ?? (origins ? "Origins variant" : "?")})");
            PaintPreview(go, item, true, origins, d[1] as Texture2D, d[2] as Texture2D, (float)d[3], (float)d[4], (float)d[5], d[6] as Texture2D, (bool)d[8],
                d.Length >= 10 ? d[9] as float[] : null);
            if (origins)
                AnimatePreview(go);
            return true;
        }

        // A recoloured crystal swapped back to the plain Origins copy (before the painter looks at the model again)
        private static void UnHue(GameObject go)
        {
            if (go == null || HueSource.Count == 0)
                return;
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
            {
                Material[] mats = r.sharedMaterials;
                bool changed = false;
                for (int i = 0; i < mats.Length; i++)
                    if (mats[i] != null && HueSource.TryGetValue(mats[i], out Material src))
                    {
                        mats[i] = src;
                        changed = true;
                    }
                if (changed)
                    r.sharedMaterials = mats;
            }
        }

        // Our own camos (a preview or a player's chosen camo) leave wooden furniture alone (user, 2026-11-26: the PPSh)
        private static bool _skipWood;
        private static readonly Dictionary<string, CustomCamo> PreviewCamos = new Dictionary<string, CustomCamo>();
        private static bool _classicCoverage;
        // A recoloured crystal's hue (0..1), so its glow keeps that colour as it animates
        private static readonly Dictionary<Material, float> HueOfCopy = new Dictionary<Material, float>();

        /// <summary>
        /// A display model painted as if its gun were upgraded (another mod's previews: SPZombies' weapon mastery, Dr. K's
        /// Lab): the default look, the Origins look, or a camo of the caller's own (<paramref name="albedo"/>), whatever
        /// the item's real state. <paramref name="paint"/> false takes any look off again. Best on the game's own pooled
        /// model (its part views tell sights and mags from the gun), before a copy is taken.
        /// </summary>
        public static void PaintPreview(GameObject go, Item item, bool paint, bool origins, Texture2D albedo, Texture2D spec, float tiling, float glow,
            float crystalHue = 0f, Texture2D crystalGlow = null, bool storm = false, float[] anim = null)
        {
            if (go == null)
                return;
            _paintRoot = go.transform;
            _anim = anim != null && anim.Length >= 4 ? new Vector4(anim[0], anim[1], anim[2], anim[3]) : Vector4.zero;
            _fit = anim != null && anim.Length >= 5 ? Mathf.RoundToInt(anim[4]) : 0;
            // A recoloured Origins look (crystalHue): anim[1] its crystal and glow drifting up (a second), anim[5] 1 for the
            // crystal alone, the furniture left as it is (SPZombies' PaP Jungle: user, 2026-11-27)
            bool recoloured = origins && crystalHue > 0f && albedo == null;
            _upDrift = recoloured && anim != null && anim.Length >= 2 ? anim[1] : 0f;
            _crystalOnly = recoloured && anim != null && anim.Length >= 6 && anim[5] > 0.5f;
            try
            {
                PaintPreviewOn(go, item, paint, origins, albedo, spec, tiling, glow, crystalHue, crystalGlow, storm);
            }
            finally
            {
                _paintRoot = null;
                _crystalOnly = false;
            }
        }

        // The model being painted (PaintPreview): a projected camo follows its space; its animation
        private static Transform _paintRoot;
        // A recoloured crystal's upward drift (0: the usual sway), and the crystal alone (no plating on the furniture)
        private static float _upDrift;
        private static bool _crystalOnly;
        private static readonly Dictionary<Material, float> UpDrift = new Dictionary<Material, float>();
        private static Vector4 _anim;
        private static int _fit;

        private static void PaintPreviewOn(GameObject go, Item item, bool paint, bool origins, Texture2D albedo, Texture2D spec, float tiling, float glow,
            float crystalHue, Texture2D crystalGlow, bool storm)
        {
            Models.Remove(go);
            // A hue-shifted Origins crystal (a caller's own colour of the Origins look) goes back to the plain Origins
            // copy first, so the painter knows it again
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
            {
                Material[] mats = r.sharedMaterials;
                bool changed = false;
                for (int i = 0; i < mats.Length; i++)
                    if (mats[i] != null && HueSource.TryGetValue(mats[i], out Material src))
                    {
                        mats[i] = src;
                        changed = true;
                    }
                if (changed)
                    r.sharedMaterials = mats;
            }
            CustomCamo custom = null;
            if (albedo != null)
            {
                // Where the gun's own default camo goes (a mod gun's etching on its metal only: the Wunderwaffe's
                // wood and brass stay theirs), so does the caller's
                CustomCamo own = CustomFor(item);
                string key = albedo.GetInstanceID() + "|" + (own?.Tag ?? "") + "|" + _anim + "|" + _fit;
                if (!PreviewCamos.TryGetValue(key, out custom))
                    PreviewCamos[key] = custom = new CustomCamo
                    {
                        Tag = "preview " + albedo.name + (own != null ? " on " + own.Tag : ""), Albedo = albedo, Spec = spec, Tiling = tiling * (own?.Tiling ?? 1f),
                        Glow = glow, Only = own?.Only, Anim = _anim, Fit = _fit, SpecTint = new Color(0.38f, 0.38f, 0.4f, 1f), ReflectTint = new Color(0.1f, 0.1f, 0.11f, 0.5f),
                    };
            }
            _previewOrigins = origins && custom == null;
            // A recoloured Origins keeps the default look's coverage (the Ray Gun's dial left alone, as Pack-a-Punch does)
            _classicCoverage = paint && origins && crystalHue > 0f;
            _skipWood = custom != null || _classicCoverage;
            _custom = custom;
            // No camo of the caller's own: the gun's own default (a mod gun's, through SetDefaultCamo: the Wunderwaffe's
            // etching), as it would wear upgraded
            if (_custom == null && !_previewOrigins.Value)
                _custom = CustomFor(item);
            try
            {
                Texture2D look = _custom?.Albedo ?? PaPAssets.CamoAlbedo;
                foreach (var (renderer, owner) in Parts(go, item))
                    SetPainted(renderer, paint && look != null && !(owner is Ammo) && !IsAmmoModel(renderer.transform, go.transform), look, owner);
            }
            finally
            {
                _previewOrigins = null;
                _custom = null;
                _classicCoverage = false;
                _skipWood = false;
            }
            if (!paint || !origins || Mathf.Approximately(crystalHue, 0f))
                return;
            // The crystal in another colour (SPZombies' Dr. K's Prototype: the Origins look in purple)
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
            {
                Material[] mats = r.sharedMaterials;
                bool changed = false;
                for (int i = 0; i < mats.Length; i++)
                {
                    Material m = mats[i];
                    if (m == null || !m.name.Contains(CrystalTag))
                        continue;
                    mats[i] = HueCopy(m, crystalHue, crystalGlow, storm, _upDrift);
                    changed = true;
                }
                if (changed)
                    r.sharedMaterials = mats;
            }
        }

        private static readonly Dictionary<Material, Material> HueSource = new Dictionary<Material, Material>();
        private static readonly Dictionary<(Material, int, Texture2D), Material> HueCopies = new Dictionary<(Material, int, Texture2D), Material>();
        // Copies whose glow pattern is their own (it drifts), and those that flicker like lightning
        private static readonly HashSet<Material> OwnGlow = new HashSet<Material>(), Stormy = new HashSet<Material>();
        // Copies whose glow pattern only flashes in over the crystal's own glow: (the calm glow, the flash)
        private static readonly Dictionary<Material, (Texture calm, Texture flash)> FlashGlow = new Dictionary<Material, (Texture, Texture)>();
        // Our recoloured copies by name: the hands draw the game's own copy of ours ("... (Instance)"), which none of the
        // tables above know, so its glow was never toned down and its lightning never flashed (user, 2026-11-26)
        private static readonly Dictionary<string, Material> CopyByName = new Dictionary<string, Material>();

        private static Material OurCopy(Material m)
        {
            if (m == null || HueOfCopy.ContainsKey(m))
                return m;
            return CopyByName.TryGetValue(Bare(m.name), out Material ours) && ours != null ? ours : m;
        }
        private static readonly Dictionary<(Texture, int), Texture2D> HueTextures = new Dictionary<(Texture, int), Texture2D>();

        private static Material HueCopy(Material m, float hue, Texture2D glowPattern = null, bool storm = false, float upDrift = 0f)
        {
            int key = Mathf.RoundToInt(hue);
            if (HueCopies.TryGetValue((m, key, glowPattern), out Material copy) && copy != null)
                return copy;
            copy = new Material(m) { name = m.name + $" (hue {key}{(glowPattern != null ? " " + glowPattern.name : "")})" };
            if (upDrift > 0f)
                UpDrift[copy] = upDrift;
            foreach (int id in copy.GetTexturePropertyNameIDs())
            {
                Texture t = copy.GetTexture(id);
                // The crystal's colour and its glow (origins_camo_e: left blue, the gun glowed blue: user, 2026-11-26),
                // never its normal map
                bool isGlow = t != null && (t == PaPAssets.OriginsCrystalGlow || t.name.Contains("origins_camo_e"));
                // A variant's own glow pattern (cracks, lightning) in place of the crystal's; with storm, the crystal keeps
                // its own glow and the pattern only flashes in (FlashGlow)
                if (isGlow && glowPattern != null && !storm)
                    copy.SetTexture(id, glowPattern);
                else if (t != null && (isGlow || t == PaPAssets.OriginsCrystal || t.name.Contains("origins_crystal_c")))
                {
                    Texture2D hued = HueTexture(t, key);
                    copy.SetTexture(id, hued);
                    if (isGlow && glowPattern != null && storm)
                        FlashGlow[copy] = (hued, glowPattern);
                }
            }
            foreach (int id in new[] { EmissionColor, Shader.PropertyToID("_Color"), Shader.PropertyToID("_SpecColor") })
            {
                if (!copy.HasProperty(id))
                    continue;
                Color c = copy.GetColor(id);
                Color.RGBToHSV(c, out float h, out float s, out float v);
                Color shifted = Color.HSVToRGB(key / 360f, s, v, true);
                shifted.a = c.a;
                copy.SetColor(id, shifted);
            }
            HueCopies[(m, key, glowPattern)] = copy;
            CopyByName[copy.name] = copy;
            HueSource[copy] = m;
            HueOfCopy[copy] = key / 360f;
            if (glowPattern != null)
                OwnGlow.Add(copy);
            if (storm)
                Stormy.Add(copy);
            return copy;
        }

        // The texture with every colour turned round the hue wheel (read back through a render texture: the bundle's
        // copy isn't readable)
        private static Texture2D HueTexture(Texture source, int hue)
        {
            if (HueTextures.TryGetValue((source, hue), out Texture2D done) && done != null)
                return done;
            int w = Mathf.Min(source.width, 1024), h = Mathf.Min(source.height, 1024);
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            RenderTexture was = RenderTexture.active;
            Graphics.Blit(source, rt);
            RenderTexture.active = rt;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, true) { name = source.name + $"_hue{hue}", wrapMode = TextureWrapMode.Repeat };
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            RenderTexture.active = was;
            RenderTexture.ReleaseTemporary(rt);
            Color32[] px = tex.GetPixels32();
            float turn = hue / 360f;
            for (int i = 0; i < px.Length; i++)
            {
                Color c = px[i];
                Color.RGBToHSV(c, out float hh, out float s, out float v);
                Color n = Color.HSVToRGB(turn, s, v);
                n.a = c.a;
                px[i] = n;
            }
            tex.SetPixels32(px);
            tex.Apply(true);
            HueTextures[(source, hue)] = tex;
            return tex;
        }
        // The custom camo of the gun being painted right now (Apply), if it has one
        private static CustomCamo _custom;

        public static void SetCustom(string templateId, CustomCamo camo)
        {
            if (!string.IsNullOrEmpty(templateId) && camo?.Albedo != null)
                Customs[templateId] = camo;
        }

        /// <summary>A custom camo limited to some materials: any other stays plain under it.</summary>
        private static int OnlyFilter(int kind, Material material)
        {
            if (kind != 0 || _custom?.Only == null || material == null)
                return kind;
            string name = Bare(material.name);
            foreach (string word in _custom.Only)
                if (name.Contains(word))
                    return kind;
            return -1;
        }

        /// <summary>The custom camo of the infused gun this item is (or sits on), if any.</summary>
        private static CustomCamo CustomFor(Item item)
        {
            if (Customs.Count == 0)
                return null;
            var seen = new HashSet<Item>();
            for (; item != null && seen.Add(item) && seen.Count < 32; item = item.CurrentAddress?.Container?.ParentItem)
                if (item is Weapon && Customs.TryGetValue(item.TemplateId.ToString(), out CustomCamo c))
                    return c;
            return null;
        }

        private static readonly List<string> PlainWords = new List<string>();
        private static readonly List<string> AlwaysPaintWords = new List<string>();

        public static void KeepPlain(string alwaysPaintWord, string[] plainWords)
        {
            if (!string.IsNullOrEmpty(alwaysPaintWord))
                AlwaysPaintWords.Add(alwaysPaintWord.ToLowerInvariant());
            PlainWords.AddRange((plainWords ?? new string[0]).Select(w => w.ToLowerInvariant()));
        }

        private static readonly List<(string word, bool crystal)> OriginsRoles = new List<(string, bool)>();
        private static readonly List<string> OriginsPlainWords = new List<string>();
        private static readonly List<string> OriginsCutouts = new List<string>();

        public static void PaintCutoutOnOrigins(string materialWord)
        {
            if (!string.IsNullOrEmpty(materialWord))
                OriginsCutouts.Add(materialWord.ToLowerInvariant());
        }

        // Materials whose camo is drawn smaller (or bigger) than the default: word in the material name -> times the tiling
        private static readonly List<(string word, float scale)> TilingScales = new List<(string, float)>();

        // The same for the Origins looks only (a mod gun may want its default camo small and the crystal's splotches big)
        private static readonly List<(string word, float scale)> OriginsTilingScales = new List<(string, float)>();

        // How strongly the Origins crystal glows on a material (1 = as built): less glow, darker, bolder splotches
        private static readonly List<(string word, float scale)> OriginsGlowScales = new List<(string, float)>();

        public static void SetTiling(string materialWord, float scale, float originsScale = -1f)
        {
            if (string.IsNullOrEmpty(materialWord))
                return;
            if (scale > 0f)
                TilingScales.Add((materialWord.ToLowerInvariant(), scale));
            if (originsScale > 0f)
                OriginsTilingScales.Add((materialWord.ToLowerInvariant(), originsScale));
        }

        public static void SetOriginsGlow(string materialWord, float scale)
        {
            if (!string.IsNullOrEmpty(materialWord) && scale >= 0f)
                OriginsGlowScales.Add((materialWord.ToLowerInvariant(), scale));
        }

        private static float Scale(List<(string word, float scale)> list, Material original, float otherwise)
        {
            string name = original != null ? original.name.ToLowerInvariant() : "";
            foreach (var t in list)
                if (name.Contains(t.word))
                    return t.scale;
            return otherwise;
        }

        // The default camo drawn 2.5x finer on every gun that hasn't set its own size (SetTiling): at the old size the
        // pattern stretched into streaks along long UV islands (an M1A's stock, user 2026-11-26), as it did on the
        // Thundergun before it asked for 2.5x itself. Guns with their own size keep it as they set it
        private const float GameGunTiling = 2.5f;

        private static float TilingScale(Material original, int kind = 0) =>
            kind != 0 ? Scale(OriginsTilingScales, original, Scale(TilingScales, original, 1f)) : Scale(TilingScales, original, 1f);

        public static void KeepOriginsPlain(string materialWord)
        {
            if (!string.IsNullOrEmpty(materialWord))
                OriginsPlainWords.Add(materialWord.ToLowerInvariant());
        }

        private static readonly List<(string word, bool crystal)> OriginsPartRoles = new List<(string, bool)>();

        public static void SetOriginsPartLook(string rendererWord, bool crystal)
        {
            if (!string.IsNullOrEmpty(rendererWord))
                OriginsPartRoles.Add((rendererWord.ToLowerInvariant(), crystal));
        }

        public static void SetOriginsLook(string word, bool crystal)
        {
            if (!string.IsNullOrEmpty(word))
                OriginsRoles.Add((word.ToLowerInvariant(), crystal));
        }

        /// <summary>The blue crystal flows: its texture and glow drift, the way the Ray Gun's tube does.</summary>
        // Renderer slots wearing the crystal. Animated through property blocks: the game copies materials for the gun in
        // the hands, so changing ours alone never reached it
        private static readonly Dictionary<Renderer, HashSet<int>> CrystalSlots = new Dictionary<Renderer, HashSet<int>>();
        private static readonly MaterialPropertyBlock CrystalBlock = new MaterialPropertyBlock();
        private static readonly int MainTexST = Shader.PropertyToID("_MainTex_ST");
        private const string DetailST_Name = "_DetailAlbedoMap";

        private static int _animatedFrame = -1;

        /// <summary>
        /// The crystal is set on each camera's pre-cull, once a frame: after everything else has run, so the hot barrel's
        /// own property block (written as the gun fires, and which replaces ours) can't leave it dark for a frame.
        /// </summary>
        /// <summary>Also every LateUpdate, in case the game's cameras never raise onPreCull.</summary>
        // Only when no camera pre-cull ran last frame: with both it ran twice a frame, and the pre-cull one has to win
        public static void AnimateLate()
        {
            if (_animatedFrame >= Time.frameCount - 1)
                return;
            AnimateCrystalSlots(Time.time);
        }

        // Reused every frame so the crystal makes no garbage (the old copies fed the GC: a hitch on the game's big heap)
        private static readonly List<Renderer> DeadRenderers = new List<Renderer>();
        private static readonly List<int> SlotScratch = new List<int>();
        private static readonly List<Material> MatScratch = new List<Material>();
        // Material.name makes a new string each call: whether a material is the crystal / a picture's copy, worked out once
        private static readonly Dictionary<Material, (bool crystal, bool icon)> CrystalNames = new Dictionary<Material, (bool, bool)>();
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int DetailAlbedoId = Shader.PropertyToID(DetailST_Name);

        private static (bool crystal, bool icon) NameOf(Material m)
        {
            if (!CrystalNames.TryGetValue(m, out var seen))
            {
                if (CrystalNames.Count > 4096)
                    CrystalNames.Clear(); // copies of unloaded guns pile up otherwise
                string name = m.name;
                CrystalNames[m] = seen = (name.Contains(CrystalTag), name.Contains(IconTag));
            }
            return seen;
        }

        public static void HookRendering() => Camera.onPreCull += _ =>
        {
            if (_animatedFrame == Time.frameCount)
                return;
            _animatedFrame = Time.frameCount;
            AnimateCrystalSlots(Time.time);
        };

        private static void Track(Renderer renderer, int slot, int kind)
        {
            if (CrystalSlots.TryGetValue(renderer, out HashSet<int> slots) && slots.Remove(slot))
                ClearBlock(renderer, slot);
            if (!IsCrystal(kind))
                return;
            if (slots == null)
                CrystalSlots[renderer] = slots = new HashSet<int>();
            slots.Add(slot);
        }

        /// <summary>Our values off a slot (a pooled model shown next as a plain gun kept the crystal's tiling and colour).</summary>
        private static void ClearBlock(Renderer renderer, int slot)
        {
            if (renderer == null)
                return;
            CrystalBlock.Clear();
            renderer.SetPropertyBlock(CrystalBlock, slot);
        }

        /// <summary>Every Origins crystal's glow, times this (PaPApi.SetCrystalGlowScale: a zombies match turns it down).</summary>
        internal static float CrystalGlowScale = 1f;

        private static void AnimateCrystalSlots(float t)
        {
            if (CrystalSlots.Count == 0)
                return;
            float shade = 0.92f + 0.08f * Mathf.Sin(t * 0.4f + 0.6f * Mathf.Sin(t * 0.21f));
            float pulse = 0.45f + 0.2f * Mathf.Sin(t * 0.5f) + 0.1f * Mathf.Sin(t * 1.3f);
            DeadRenderers.Clear();
            foreach (Renderer r in CrystalSlots.Keys)
                if (r == null)
                    DeadRenderers.Add(r);
            foreach (Renderer dead in DeadRenderers)
                CrystalSlots.Remove(dead);
            // Barely drifting, swaying back and forth: suspended in jelly rather than flowing
            var flow = new Vector2(t * 0.008f + 0.025f * Mathf.Sin(t * 0.31f), t * 0.005f + 0.02f * Mathf.Sin(t * 0.23f + 1.7f));
            Color body = new Color(shade, shade, shade, 1f) * 1.15f;
            Color glow = new Color(0.35f, 0.85f, 1f) * (1.0f + 1.2f * pulse) * CrystalGlowScale;
            foreach (var pair in CrystalSlots)
            {
                if (!pair.Key.isVisible)
                    continue;
                pair.Key.GetSharedMaterials(MatScratch);
                SlotScratch.Clear();
                SlotScratch.AddRange(pair.Value);
                foreach (int slot in SlotScratch)
                {
                    // Only the Origins crystal moves (the default camo never does); a slot no longer wearing it is cleared
                    Material m = slot < MatScratch.Count ? MatScratch[slot] : null;
                    (bool crystal, bool icon) kind = m != null ? NameOf(m) : (false, false);
                    if (!kind.crystal)
                    {
                        pair.Value.Remove(slot);
                        ClearBlock(pair.Key, slot);
                        continue;
                    }
                    // Set on the material the renderer really draws (the game's own copy of ours, if it made one):
                    // property blocks never showed on guns in the hands
                    if (kind.icon)
                        continue; // a picture's copy keeps the dimmed colour it was given
                    Material ours = OurCopy(m);
                    // A variant drifting slowly upwards (PaP Jungle): its crystal and its glow rise, the glow a little faster
                    bool rising = UpDrift.TryGetValue(ours, out float up);
                    Vector2 myFlow = rising ? new Vector2(0.006f * Mathf.Sin(t * 0.21f), -t * up) : flow;
                    if (m.IsKeywordEnabled("_DETAIL_MULX2"))
                    {
                        m.SetTextureOffset(DetailAlbedoId, myFlow);
                    }
                    else
                    {
                        m.SetTextureOffset(MainTexId, myFlow);
                        m.SetColor(ColorId, body);
                    }
                    bool recoloured = HueOfCopy.TryGetValue(ours, out float hue);
                    // A recoloured crystal (Dr. K's Prototype) glows far less: in the dark its own light swamped the gun
                    // into flat glare (user, 2026-11-26: "the camo still seems bright"; lit, it "looks really good")
                    Color g = recoloured ? Recolour(glow, hue) * 0.28f : glow;
                    // Its own pattern drifts the other way; lightning flashes now and then, bright, then gone
                    if (OwnGlow.Contains(ours) && m.HasProperty(EmissionMap))
                        m.SetTextureOffset(EmissionMap, rising ? new Vector2(0f, -t * up * 1.6f) : new Vector2(-flow.x * 1.6f, flow.y * 2.2f));
                    if (FlashGlow.TryGetValue(ours, out var fg) && m.HasProperty(EmissionMap))
                    {
                        // Lightning through the crystal (Dr. K's Prototype, user 2026-11-26: "the lightning needs to flash"):
                        // the crystal's own glow, and now and then a flicker of the pattern with the lightning in it
                        float n = Mathf.PerlinNoise(t * 6f, m.GetInstanceID() * 0.001f);
                        bool flash = n > 0.7f && Mathf.PerlinNoise(t * 31f, 3.3f) > 0.35f;
                        Texture want = flash ? fg.flash : fg.calm;
                        if (m.GetTexture(EmissionMap) != want)
                            m.SetTexture(EmissionMap, want);
                        if (flash)
                            g *= 1.35f;
                    }
                    else if (Stormy.Contains(ours))
                    {
                        float n = Mathf.PerlinNoise(t * 7f, m.GetInstanceID() * 0.001f);
                        g *= n > 0.72f ? 1.6f : n > 0.6f ? 1.15f : 0.7f;
                    }
                    m.SetColor(EmissionColor, g);
                }
            }
        }

        private static Color Recolour(Color c, float hue)
        {
            Color.RGBToHSV(c, out _, out float s, out float v);
            Color r = Color.HSVToRGB(hue, s, v, true);
            r.a = c.a;
            return r;
        }

        /// <summary>
        /// A preview copy's crystal brought to life (its renderers aren't the game's, so nothing tracks them): it drifts
        /// and pulses like any Origins gun's, in its own colour.
        /// </summary>
        public static void AnimatePreview(GameObject go)
        {
            if (go == null)
                return;
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
            {
                Material[] mats = r.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                    if (mats[i] != null && mats[i].name.Contains(CrystalTag))
                        Track(r, i, 1);
            }
        }

        public static void AnimateCrystal()
        {
            float t = Time.time;
            foreach (Material m in PaintedKinds[1].Values)
            {
                if (m == null)
                    continue;
                var offset = new Vector2(t * 0.008f + 0.025f * Mathf.Sin(t * 0.31f), t * 0.005f + 0.02f * Mathf.Sin(t * 0.23f + 1.7f));
                int texture = BaseColorTexture(m);
                if (texture != 0)
                    m.SetTextureOffset(texture, offset);
                if (m.HasProperty(EmissionMap))
                    m.SetTextureOffset(EmissionMap, new Vector2(-t * 0.008f + 0.02f * Mathf.Sin(t * 0.27f), t * 0.005f));
                float pulse = (0.45f + 0.2f * Mathf.Sin(t * 0.5f) + 0.1f * Mathf.Sin(t * 1.3f)) * CrystalGlowScale;
                if (m.HasProperty(EmissionColor))
                    m.SetColor(EmissionColor, new Color(pulse, pulse, pulse, 1f));
                // The colour map itself breathes too (not every gun shader takes an emission map)
                float shade = 0.92f + 0.08f * Mathf.Sin(t * 0.4f + 0.6f * Mathf.Sin(t * 0.21f));
                foreach (int color in BaseColors)
                    if (m.HasProperty(color))
                        m.SetColor(color, new Color(shade, shade, shade, 1f));
            }
        }

        public static void Exclude(string templateId)
        {
            if (!string.IsNullOrEmpty(templateId))
                Excluded.Add(templateId);
        }

        // Weapons infused on the server but still on their way through the machine: they stay plain until they
        // come back out, instead of turning camo in the player's hands the moment the server says yes
        private static readonly HashSet<string> Held = new HashSet<string>();

        /// <summary>True for a held gun and for every part on it.</summary>
        public static bool IsHeld(Item item)
        {
            if (Held.Count == 0)
                return false;
            var seen = new HashSet<Item>();
            for (; item != null && seen.Add(item) && seen.Count < 32; item = item.CurrentAddress?.Container?.ParentItem)
            {
                if (Held.Contains(PaPRegistry.OriginalId(item.Id)))
                    return true;
            }
            return false;
        }

        public static void Hold(Weapon weapon) => Held.Add(PaPRegistry.OriginalId(weapon.Id));

        /// <summary>The gun is out of the machine: its camo goes on everywhere.</summary>
        public static void Release(string weaponId)
        {
            if (weaponId != null && Held.Remove(PaPRegistry.OriginalId(weaponId)))
                RefreshAll();
        }

        /// <summary>Leaving the hideout mid-sequence: nothing stays held.</summary>
        public static void ReleaseAll()
        {
            if (Held.Count == 0)
                return;
            Held.Clear();
            RefreshAll();
        }

        /// <summary>Stop tracking a model that's going back to the pool for some other item.</summary>
        public static void Forget(GameObject go) => Models.Remove(go);

        /// <summary>
        /// A new default look picked: the default camo's painted copies are dropped, so every live model takes the
        /// look's textures when it's repainted. The Origins looks keep theirs.
        /// </summary>
        public static void RepaintDefaultLook()
        {
            foreach (Dictionary<Material, Material> cache in new[] { PaintedKinds[0], IconKinds[0] })
            {
                foreach (Material painted in cache.Values)
                    if (painted != null)
                        Originals.Remove(painted);
                cache.Clear();
            }
            // Models wearing an old copy go back to their own materials first, then take the new one
            foreach (var pair in Models.ToList())
            {
                try
                {
                    if (pair.Key != null)
                        Apply(pair.Key, pair.Value, false);
                }
                catch (System.Exception e)
                {
                    PaPHideoutModulePlugin.Log.LogWarning($"PaP camo look change skipped a model: {e.Message}");
                }
            }
            RefreshAll();
        }

        /// <summary>Re-checks every live model, e.g. after a weapon was infused or an attachment's camo cleared.</summary>
        public static void RefreshAll()
        {
            foreach (GameObject dead in Models.Keys.Where(go => go == null).ToList())
                Models.Remove(dead);
            foreach (Renderer dead in SlotOriginals.Keys.Where(r => r == null).ToList())
                SlotOriginals.Remove(dead);
            // Weapon bundles the game unloaded take their materials with them; drop our copies of those. Not
            // destroyed here: a pooled model we don't track may still draw one, and Unity frees it once unused
            foreach (Dictionary<Material, Material> kind in PaintedKinds)
            {
                foreach (Material gone in kind.Keys.Where(m => m == null).ToList())
                {
                    Material painted = kind[gone];
                    kind.Remove(gone);
                    if (painted != null)
                        Originals.Remove(painted);
                }
            }
            foreach (var pair in Models.ToList())
            {
                // One model broken by a part move in progress mustn't stop the rest (or throw out of Update)
                try
                {
                    if (pair.Key != null)
                        Apply(pair.Key, pair.Value);
                }
                catch (System.Exception e)
                {
                    Models.Remove(pair.Key);
                    PaPHideoutModulePlugin.Log.LogWarning($"PaP camo refresh skipped a model: {e.Message}");
                }
            }
        }

        /// <summary>Applies a new camo tiling to every painted material.</summary>
        public static void UpdateTiling(float tiling)
        {
            foreach (var pair in PaintedKinds[0])
            {
                Material painted = pair.Value;
                if (painted == null)
                    continue;
                float t = tiling * TilingScale(pair.Key);
                int texture = BaseColorTexture(painted);
                if (texture != 0)
                    painted.SetTextureScale(texture, new Vector2(t, t));
                if (painted.HasProperty(EmissionMap))
                    painted.SetTextureScale(EmissionMap, new Vector2(t, t));
            }
        }

        /// <summary>
        /// Every renderer of the model with the item it belongs to. Item models carry a slot view per slot (which item
        /// sits in it, and its model); deeper slots override, so a scope's lens belongs to the scope, not the gun.
        /// </summary>
        private static List<(Renderer renderer, Item owner)> Parts(GameObject go, Item item)
        {
            var owners = new Dictionary<Renderer, Item>();
            Assign(go.transform, item, owners, 0);
            return owners.Select(p => (p.Key, p.Value)).ToList();
        }

        private static void Assign(Transform node, Item item, Dictionary<Renderer, Item> owners, int depth)
        {
            foreach (Renderer renderer in node.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer is MeshRenderer || renderer is SkinnedMeshRenderer)
                    owners[renderer] = item;
            }
            if (depth > 8)
                return;

            ContainerCollectionView view = node.GetComponent<AssetPoolObject>()?.ContainerCollectionView;
            if (view == null)
                return;
            // Snapshot: a part going on or off rewrites the slot views while we walk them
            foreach (var pair in view.ContainerBones.ToList())
            {
                if (pair.Key == null)
                    continue;
                ContainerCollectionView.SlotView slot = pair.Value;
                if (slot?.ItemView == null || slot.Item == null || slot.ItemView == node)
                    continue;
                // Icons and the machine's display gun are built from a clone with new ids; follow the same slot on
                // the real item instead, so each part is judged by its own (real) camo state
                Item original = (item as ContainerCollection)?.Containers.FirstOrDefault(c => c.ID == pair.Key.ID) is Slot realSlot
                                && realSlot.ContainedItem?.TemplateId == slot.Item.TemplateId
                    ? realSlot.ContainedItem
                    : slot.Item;
                Assign(slot.ItemView, original, owners, depth + 1);
            }
        }

        private static bool LookReady(int kind, Texture2D camo) => !PaPAssets.Preloading && LookTexture(kind, camo) != null;

        private static Texture2D LookTexture(int kind, Texture2D camo) => kind == 0 ? camo : IsCrystal(kind) ? PaPAssets.OriginsCrystal : PaPAssets.OriginsMetal;

        private static void SetPainted(Renderer renderer, bool paint, Texture2D camo, Item owner)
        {
            if (renderer == null) // a part destroyed or pooled between the walk and now
                return;
            Material[] materials = renderer.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < materials.Length; i++)
            {
                Material material = materials[i];
                if (material == null)
                    continue;
                bool isPainted = Originals.TryGetValue(material, out Material original) || PaintedCopy(renderer, i, material, out original);
                int kind = paint && !isPainted ? OnlyFilter(PaintKind(material, owner, renderer), material) : -1;
                if (kind >= 0 && !LookReady(kind, camo))
                    continue; // still loading: left plain, painted on the refresh once the bundle is in
                if (kind >= 0)
                {
                    materials[i] = PaintedFor(material, LookTexture(kind, camo), kind);
                    Track(renderer, i, kind);
                    Remember(renderer, i, material, materials.Length);
                    changed = true;
                }
                else if (!paint && isPainted)
                {
                    materials[i] = original;
                    Track(renderer, i, -1);
                    changed = true;
                }
                else if (paint && isPainted && original != null)
                {
                    // A pooled model (the inspect window, the hands) can still wear the look it had for another gun or for
                    // a photo: it's re-picked every time, not only when first painted
                    int want = OnlyFilter(PaintKind(original, owner, renderer), original);
                    if (want >= 0 && !LookReady(want, camo))
                        continue;
                    Material target = want < 0 ? original : PaintedFor(original, LookTexture(want, camo), want);
                    if (Bare(material.name) != target.name)
                    {
                        materials[i] = target;
                        Track(renderer, i, want);
                        changed = true;
                    }
                }
                else if (!paint && !isPainted)
                {
                    Track(renderer, i, -1);
                }
            }
            if (changed)
                renderer.sharedMaterials = materials;
            if (_paintRoot != null && materials.Any(PaPProjector.IsProjected))
                PaPProjector.Mark(renderer, _paintRoot);
        }

        private const string PaintedSuffix = " (115)";
        private const string CrystalTag = " (115) (ori)", PlatingTag = " (115) (orm)", IconTag = " (icon)";

        private static string PaintedName(Material original, int kind) =>
            original.name + (kind == 1 ? CrystalTag : kind == 3 ? CrystalTag + " (x)" : kind == 2 ? PlatingTag : PaintedSuffix)
            + (kind == 0 && _custom != null ? $" ({_custom.Tag})" : "") + (_iconPass ? IconTag : "");

        private static string Bare(string name) => name.Replace(" (Instance)", "");

        // What each painted renderer slot held before: parts like hot barrels (HotObject) swap the painted material for
        // their own instance of it ("... (115) (Instance)"), which isn't one of ours, and would otherwise keep the camo
        // after a strip. Per renderer and slot, so same-named materials of different guns can't be mixed up
        private static readonly Dictionary<Renderer, Material[]> SlotOriginals = new Dictionary<Renderer, Material[]>();

        private static void Remember(Renderer renderer, int slot, Material original, int slots)
        {
            if (!SlotOriginals.TryGetValue(renderer, out Material[] originals) || originals.Length < slots)
            {
                var grown = new Material[slots];
                originals?.CopyTo(grown, 0);
                SlotOriginals[renderer] = originals = grown;
            }
            originals[slot] = original;
        }

        /// <summary>A copy some other script made of one of our painted materials, and the material it replaced.</summary>
        private static bool PaintedCopy(Renderer renderer, int slot, Material material, out Material original)
        {
            original = null;
            if (!material.name.Contains(PaintedSuffix))
                return false;
            if (SlotOriginals.TryGetValue(renderer, out Material[] originals) && slot < originals.Length && originals[slot] != null)
                original = originals[slot];
            else
            {
                // Painted before this renderer was remembered (a pooled model): match our painted material by name
                string name = material.name.Replace(" (Instance)", "");
                original = Originals.FirstOrDefault(p => p.Key != null && p.Key.name == name).Value;
            }
            return original != null;
        }

        // One tile of a projected camo at tiling 1, in the gun's metres (a tiling of 2 is half that)
        private const float ProjectedTile = 0.6f;

        // The classic look projected on a Standard-shader mod gun: about as big as on the game's guns
        private const float ClassicProjectedTiling = 1.2f;

        // The classic look baked for the projector (assets\pap_camo_projected.png beside the DLL), loaded once
        private static Texture2D _projectedClassic;
        private static bool _projectedLooked;
        private static Texture2D ProjectedClassic
        {
            get
            {
                if (_projectedLooked)
                    return _projectedClassic;
                _projectedLooked = true;
                try
                {
                    string file = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(PaPCamo).Assembly.Location) ?? ".", "pap_camo_projected.png");
                    if (System.IO.File.Exists(file))
                    {
                        _projectedClassic = new Texture2D(2, 2, TextureFormat.RGBA32, true) { name = "pap_camo_projected", wrapMode = TextureWrapMode.Repeat, anisoLevel = 4 };
                        _projectedClassic.LoadImage(System.IO.File.ReadAllBytes(file));
                    }
                }
                catch (System.Exception e)
                {
                    PaPHideoutModulePlugin.Log.LogWarning($"PaP: the projected classic camo didn't load ({e.Message})");
                }
                return _projectedClassic;
            }
        }

        // Its surface: glossy, part metal (r smoothness, g metalness, linear)
        private static Texture2D _classicGloss;
        private static Texture2D ClassicGloss
        {
            get
            {
                if (_classicGloss != null)
                    return _classicGloss;
                _classicGloss = new Texture2D(4, 4, TextureFormat.RGBA32, false, true) { name = "PaP classic gloss", wrapMode = TextureWrapMode.Repeat };
                var px = new Color32[16];
                for (int i = 0; i < px.Length; i++)
                    px[i] = new Color32(200, 150, 0, 255);
                _classicGloss.SetPixels32(px);
                _classicGloss.Apply(false, true);
                return _classicGloss;
            }
        }

        private static Material PaintedFor(Material original, Texture2D camo, int kind)
        {
            CustomCamo custom = kind == 0 ? _custom : null;
            Dictionary<Material, Material> cache = custom != null ? (_iconPass ? custom.Icons : custom.Painted) : (_iconPass ? IconKinds : PaintedKinds)[kind];
            if (cache.TryGetValue(original, out Material painted) && painted != null)
                return painted;
            if (camo == null)
                camo = PaPAssets.CamoAlbedo; // an Origins texture that isn't in the bundle: the the original look

            // Our own flat camos (a caller's: SPZombies' mastery and prestige camos) go on as deferred decals (user,
            // 2026-11-26: they sat badly on the guns' UVs): through the
            // G-buffer, projected in the gun's space, over the part's own material, which keeps its normals and gloss
            // A mod gun on Unity's Standard shader wearing the classic look (the Ray Gun Mark II, the Thundergun): painted into
            // its own material it came out plain shiny black or purple, not as on the game's guns (user, 2026-11-28: "pap
            // camo on wonder weapons besides wunderwaffe dont look good at all"). Projected like the mastery camos instead,
            // over the part's own material. The Ray Gun's red-only camo (SplitOnRed) stays as it is
            if (kind == 0 && custom == null && !_iconPass && _paintRoot != null && PaPProjector.Material != null && camo != null
                && original.shader != null && original.shader.name.StartsWith("Standard") && !RedSplitWords.Any(Bare(original.name).ToLowerInvariant().Contains))
            {
                painted = new Material(original) { name = PaintedName(original, kind) };
                // As it reads on the game's guns through their own shader (lilac-silver metal, the copper-red traces of its
                // spec map shining): the bare colour map is near black and flat (still black after the first try: user,
                // 2026-11-28 "pls fix this now"), so a picture baked from both maps (assets\pap_camo_projected.png,
                // tools\make_projected_classic.py), drawn part metal so its traces shine copper
                Texture2D baked = ProjectedClassic;
                PaPProjector.Register(painted, new PaPProjector.Look
                {
                    Albedo = baked ?? camo, Spec = baked != null ? null : PaPAssets.CamoSpec, Size = ProjectedTile / ClassicProjectedTiling,
                    Alpha = 0.97f, Tint = baked != null ? Color.white : new Color(3.6f, 3.5f, 3.8f, 1f), SpecTint = new Color(0.5f, 0.5f, 0.5f, 1f),
                    Gloss = ClassicGloss, GlossStrength = 1f,
                });
                cache[original] = painted;
                Originals[painted] = original;
                return painted;
            }
            if (kind == 0 && custom != null && custom.Tag != null && custom.Tag.StartsWith("preview") && !_iconPass && _paintRoot != null
                && PaPProjector.Material != null && !RedSplitWords.Any(Bare(original.name).ToLowerInvariant().Contains))
            {
                painted = new Material(original) { name = PaintedName(original, kind) };
                // The game's colour tint (FDE parts) would show in the ambient light under the camo: off
                if (painted.HasProperty(HasTint))
                    painted.SetFloat(HasTint, 0f);
                CamoNormals.TryGetValue(camo, out var relief);
                CamoGloss.TryGetValue(camo, out var surface);
                Glass.TryGetValue(camo, out PaPProjector.GlassLook glass);
                PaPProjector.Register(painted, new PaPProjector.Look
                {
                    Albedo = camo, Spec = custom.Spec, Size = ProjectedTile / Mathf.Max(0.1f, custom.Tiling),
                    Alpha = 0.96f, Tint = new Color(0.9f, 0.9f, 0.9f, 1f), Anim = custom.Anim, Fit = custom.Fit,
                    SpecTint = custom.SpecTint ?? new Color(0.35f, 0.35f, 0.37f, 1f),
                    Normal = relief.normal, NormalStrength = relief.strength,
                    Gloss = glass != null ? PaPProjector.GlassGloss : surface.gloss, GlossStrength = glass != null ? 1f : surface.strength,
                    Glass = glass,
                });
                cache[original] = painted;
                Originals[painted] = original;
                return painted;
            }
            Shader glowing = IsCrystal(kind) ? Shader.Find("Standard (Specular setup)") : null;
            painted = glowing != null ? new Material(glowing) { name = PaintedName(original, kind) } : new Material(original) { name = PaintedName(original, kind) };
            int texture = glowing != null ? Shader.PropertyToID("_MainTex") : BaseColorTexture(painted);
            float tiling = (custom != null ? custom.Tiling : kind == 0 ? DefaultTiling * PaPAssets.CamoLookTiling : PaPHideoutModulePlugin.CamoTiling) * TilingScale(original, kind)
                           * (custom == null && kind == 0 && Scale(TilingScales, original, -1f) < 0f ? GameGunTiling : 1f);
            painted.SetTexture(texture, camo);
            painted.SetTextureScale(texture, new Vector2(tiling, tiling));
            painted.SetTextureOffset(texture, Vector2.zero);
            // A caller's own camo a touch darker: its art is lit for a menu, the raid's sun washed it out (user, 2026-11-26)
            bool ours = custom != null && custom.Tag != null && custom.Tag.StartsWith("preview");
            foreach (int color in BaseColors.Where(painted.HasProperty))
                painted.SetColor(color, kind == 0 ? (ours ? new Color(0.8f, 0.8f, 0.8f, 1f) : DefaultTint) : Color.white);
            // The game colours FDE (and other coloured) parts with a tint over the texture: off, or the camo comes out tan
            if (kind == 0 && painted.HasProperty(HasTint))
                painted.SetFloat(HasTint, 0f);
            if (kind == 0 && painted.HasProperty(BaseTintColor))
                painted.SetColor(BaseTintColor, Color.white);
            // The original's spec map: the circuitry shows in the highlights and reflections, and the surface is glossy
            Texture2D spec = custom != null ? custom.Spec : kind == 0 ? PaPAssets.CamoSpec : null;
            if (spec != null && painted.HasProperty(SpecMap))
            {
                painted.SetTexture(SpecMap, spec);
                painted.SetTextureScale(SpecMap, new Vector2(tiling, tiling));
                painted.SetTextureOffset(SpecMap, Vector2.zero);
            }
            // A mod gun on Unity's Standard shader (the Ray Gun, Thundergun): its own scuffed spec-gloss and occlusion
            // maps stayed under the default camo, so it came out dark and worn next to the game's guns (user, 2026-11-27):
            // off under the default look, which brings its own spec colour and gloss below
            if (kind == 0 && (custom == null || custom.SpecGloss == null) && painted.shader != null && painted.shader.name.StartsWith("Standard"))
            {
                if (painted.HasProperty("_SpecGlossMap"))
                {
                    painted.SetTexture("_SpecGlossMap", null);
                    painted.DisableKeyword("_SPECGLOSSMAP");
                }
                if (painted.HasProperty("_MetallicGlossMap"))
                {
                    painted.SetTexture("_MetallicGlossMap", null);
                    painted.DisableKeyword("_METALLICGLOSSMAP");
                }
                if (painted.HasProperty("_OcclusionMap"))
                    painted.SetTexture("_OcclusionMap", null);
            }
            if (custom != null && custom.SpecGloss != null && painted.HasProperty("_SpecGlossMap"))
            {
                painted.SetTexture("_SpecGlossMap", custom.SpecGloss);
                painted.EnableKeyword("_SPECGLOSSMAP");
                if (painted.HasProperty("_GlossMapScale"))
                    painted.SetFloat("_GlossMapScale", 1f);
            }
            if (custom != null && custom.Normal != null && painted.HasProperty("_BumpMap"))
            {
                painted.SetTexture("_BumpMap", custom.Normal);
                painted.SetTextureScale("_BumpMap", new Vector2(tiling, tiling));
                if (painted.HasProperty("_BumpScale"))
                    painted.SetFloat("_BumpScale", 1f);
                painted.EnableKeyword("_NORMALMAP");
            }
            if (kind == 0)
            {
                if (painted.HasProperty("_Specularness"))
                    painted.SetFloat("_Specularness", custom == null && PaPAssets.CamoShiny ? 1.7f : ours ? 0.85f : 1.1f);
                if (painted.HasProperty("_Glossness"))
                    painted.SetFloat("_Glossness", custom == null && PaPAssets.CamoShiny ? 2.2f : ours ? 1.3f : 1.6f);
                // A dark, bluish reflection: glossy black, not chrome (a bright one turned the whole gun light grey)
                if (painted.HasProperty("_ReflectColor"))
                    painted.SetColor("_ReflectColor", custom != null ? custom.ReflectTint ?? new Color(0.35f, 0.28f, 0.16f, 0.5f)
                        : PaPAssets.CamoShiny ? new Color(0.3f, 0.32f, 0.38f, 0.8f) : new Color(0.12f, 0.13f, 0.17f, 0.5f));
            }
            // Shiny black: glossy, but not mirror-metal (a high metallic reflects the room and reads silver)
            foreach (string gloss in new[] { "_Glossiness", "_Smoothness" })
            {
                if (painted.HasProperty(gloss))
                    painted.SetFloat(gloss, kind == 0 ? (custom == null && PaPAssets.CamoShiny ? 0.93f : 0.8f) : IsCrystal(kind) ? 0.75f : 0.55f);
            }
            if (painted.HasProperty("_Metallic"))
                painted.SetFloat("_Metallic", kind == 2 ? 0.4f : 0.1f);
            if (painted.HasProperty("_SpecColor"))
                painted.SetColor("_SpecColor", custom != null ? custom.SpecTint ?? new Color(0.75f, 0.6f, 0.35f, 1f)
                    : kind == 0 ? (PaPAssets.CamoShiny ? new Color(0.8f, 0.8f, 0.85f, 1f) : new Color(0.55f, 0.55f, 0.6f, 1f)) : new Color(0.25f, 0.25f, 0.28f, 1f));
            // A faint self-glow of the pattern, so the traces still read in dark rooms. Only where the shader takes an
            // emission map: a colour alone would wash the whole gun in one flat tint
            if (kind != 1 && painted.HasProperty(EmissionMap) && painted.HasProperty(EmissionColor))
            {
                // The default look's own glow map (the classic pattern, Chronicles' copper traces, Shadows of Evil's cracks)
                float glow = custom != null ? custom.Glow : PaPAssets.CamoGlowLevel;
                painted.SetTexture(EmissionMap, custom != null ? camo : kind == 0 ? PaPAssets.CamoGlow ?? camo : camo);
                painted.SetTextureScale(EmissionMap, new Vector2(tiling, tiling));
                painted.SetColor(EmissionColor, kind == 0 ? new Color(glow, glow, glow, 1f) : new Color(CamoEmission, CamoEmission, CamoEmission, 1f));
                painted.EnableKeyword("_EMISSION");
            }
            if (IsCrystal(kind) && painted.HasProperty(EmissionMap) && painted.HasProperty(EmissionColor) && PaPAssets.OriginsCrystalGlow != null)
            {
                painted.SetTexture(EmissionMap, PaPAssets.OriginsCrystalGlow);
                painted.SetTextureScale(EmissionMap, new Vector2(tiling, tiling));
                float glow = 0.55f * Scale(OriginsGlowScales, original, 1f);
                painted.SetColor(EmissionColor, new Color(glow, glow, glow, 1f));
                painted.EnableKeyword("_EMISSION");
            }
            if (IsCrystal(kind) && glowing != null)
            {
                // Glowing, translucent-looking ice: bright cyan colour, a strong emission, glossy
                painted.SetColor("_SpecColor", new Color(0.55f, 0.7f, 0.9f, 1f));
                painted.SetFloat("_Glossiness", 0.85f);
                painted.SetTexture("_EmissionMap", PaPAssets.OriginsCrystalGlow != null ? PaPAssets.OriginsCrystalGlow : camo);
                painted.SetTextureScale("_EmissionMap", new Vector2(tiling, tiling));
                painted.SetColor("_EmissionColor", new Color(0.35f, 0.85f, 1f) * 1.4f);
                painted.EnableKeyword("_EMISSION");
                painted.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
            }
            if (IsCrystal(kind))
            {
                // Cut-crystal facets
                Texture2D facets = PaPAssets.OriginsCrystalNormal;
                if (facets != null && painted.HasProperty("_BumpMap"))
                {
                    painted.SetTexture("_BumpMap", facets);
                    painted.SetTextureScale("_BumpMap", new Vector2(tiling, tiling));
                    if (painted.HasProperty("_BumpScale"))
                        painted.SetFloat("_BumpScale", 1.2f);
                    painted.EnableKeyword("_NORMALMAP");
                }
            }
            if (kind == 3 && SplitFor(original) is Split split)
            {
                // The crystal as a detail layer over a baked map of plating, masked to the crystal's texels: the
                // detail scrolls (the flow), the plating and the mask stay put
                painted.SetTexture("_MainTex", split.Main);
                painted.SetTextureScale("_MainTex", Vector2.one);
                painted.SetTextureOffset("_MainTex", Vector2.zero);
                painted.SetTexture("_DetailMask", split.Mask);
                painted.SetTexture("_DetailAlbedoMap", PaPAssets.OriginsCrystal);
                painted.SetTextureScale("_DetailAlbedoMap", new Vector2(tiling, tiling));
                painted.SetTexture("_DetailNormalMap", PaPAssets.OriginsCrystalNormal);
                painted.SetFloat("_DetailNormalMapScale", 1.2f);
                painted.SetTexture("_BumpMap", null);
                painted.EnableKeyword("_DETAIL_MULX2");
                painted.EnableKeyword("_NORMALMAP");
                painted.SetTexture("_EmissionMap", split.Emission);
                painted.SetTextureScale("_EmissionMap", Vector2.one);
                // Not the crystal's mirror-like specular: the plating half would read as blank, shiny black
                painted.SetFloat("_Glossiness", 0.5f);
                painted.SetColor("_SpecColor", new Color(0.22f, 0.24f, 0.27f, 1f));
            }
            // A gun that wears its camo only on its red (the Ray Gun: SplitOnRed), the default look and anyone's own
            // camo too, not just Origins (user, 2026-11-26: "all camos on the raygun need to follow its rule of only
            // changing the red colour"): the camo baked into its own colour map, on the red texels only
            if (kind == 0 && camo != null && RedSplitWords.Any(Bare(original.name).ToLowerInvariant().Contains))
            {
                // The classic look on the Ray Gun's red: the picture baked for projection (its own colour map is near black: the
                // red came out black, user 2026-11-28), any other camo as it is
                Texture camoForRed = custom == null && ProjectedClassic != null ? ProjectedClassic : camo;
                var (main, glowMap) = RedCamo(original, camoForRed, tiling);
                if (main != null)
                {
                    painted.SetTexture(texture, main);
                    painted.SetTextureScale(texture, Vector2.one);
                    if (painted.HasProperty(EmissionMap))
                    {
                        painted.SetTexture(EmissionMap, glowMap);
                        painted.SetTextureScale(EmissionMap, Vector2.one);
                    }
                    if (painted.HasProperty(SpecMap))
                        painted.SetTexture(SpecMap, null);
                }
            }
            if (_iconPass)
            {
                // The studio overexposes: dimmer colour, no self-glow, so the picture matches the model in the hands
                foreach (int color in BaseColors.Where(painted.HasProperty))
                    painted.SetColor(color, kind == 0 ? new Color(0.75f, 0.75f, 0.75f, 1f) : new Color(0.14f, 0.14f, 0.14f, 1f));
                if (kind == 0 && painted.HasProperty("_ReflectColor"))
                    painted.SetColor("_ReflectColor", new Color(0.15f, 0.16f, 0.2f, 0.5f));
                if (painted.HasProperty("_SpecColor"))
                    painted.SetColor("_SpecColor", painted.GetColor("_SpecColor") * 0.3f);
                if (kind != 0 && painted.HasProperty("_Glossiness"))
                    painted.SetFloat("_Glossiness", Mathf.Min(painted.GetFloat("_Glossiness"), 0.3f));
                if (kind == 1 && painted.HasProperty(EmissionColor))
                    painted.SetColor(EmissionColor, new Color(0.06f, 0.14f, 0.18f, 1f));
                else if (painted.HasProperty(EmissionColor))
                    painted.SetColor(EmissionColor, Color.black);
            }
            cache[original] = painted;
            Originals[painted] = original;
            return painted;
        }

        // Rounds a magazine model draws itself (no slot view of their own) are named after the cartridge
        // (EFT's round meshes are "patron_*"; not "shell", which shell deflectors are called)
        private static readonly string[] AmmoModelWords = { "patron", "bullet", "cartridge" };

        private static bool IsAmmoModel(Transform part, Transform root)
        {
            for (Transform t = part; t != null && t != root; t = t.parent)
            {
                string name = t.name.ToLowerInvariant();
                if (AmmoModelWords.Any(name.Contains))
                    return true;
            }
            return false;
        }

        private static int BaseColorTexture(Material mat) => BaseColorTextures.FirstOrDefault(mat.HasProperty);

        /// <summary>True if any renderer of the model still wears a painted material.</summary>
        public static bool IsPainted(GameObject go) =>
            go != null && go.GetComponentsInChildren<Renderer>(true).Any(r => r.sharedMaterials.Any(m => m != null && (Originals.ContainsKey(m) || m.name.Contains(PaintedSuffix))));

        // The camo is black metal: sights, lights and lasers keep their own look, and so do wooden and plastic parts
        private static readonly string[] SkipOwnerWords = { "sight", "scope", "light", "laser", "optic" };
        private static readonly string[] NonMetalWords = { "plastic", "polymer", "rubber", "nylon", "foam", "furniture", "fabric", "leather", "pad", "grip" };

        private static readonly string[] SoftWords = { "rubber", "foam", "fabric", "leather", "pad", "cloth", "strap" };

        private static readonly HashSet<string> StructuralSlots = new HashSet<string>
        {
            "mod_barrel", "mod_handguard", "mod_stock", "mod_stock_000", "mod_stock_001", "mod_stock_002", "mod_stock_akms", "mod_pistol_grip", "mod_pistol_grip_akms",
            "mod_gas_block", "mod_reciever", "mod_receiver", "mod_charge", "mod_bolt", "mod_trigger", "mod_hammer", "mod_catch", "mod_mount_000", "mod_equipment",
        };

        private const string SightsCategory = "5448fe7a4bdc2d6f028b456b", ScopeCategory = "55818ae44bdc2dde698b456c";
        private const string PistolGripCategory = "55818a684bdc2ddd698b456d";

        private static bool InCategory(Item item, string categoryId)
        {
            for (ItemTemplate t = item?.Template; t != null; t = t.Parent)
            {
                if (t.ParentId?.ToString() == categoryId)
                    return true;
            }
            return false;
        }

        private static string SlotOf(Item item) => (item?.CurrentAddress?.Container as Slot)?.ID ?? "";

        private static readonly HashSet<string> Logged = new HashSet<string>();

        private static int Note(Material mat, int kind)
        {
#if !RELEASE
            // Dev builds only: release logs stay quiet (one line per painted material was ~20 lines a match)
            if (Logged.Add(mat.name + "#" + kind))
                PaPHideoutModulePlugin.Log.LogInfo($"[camo] painted: {mat.name} (look {kind})");
#endif
            return kind;
        }

        private static int Skip(Material mat, string why)
        {
#if !RELEASE
            // Dev builds only: one line per plain material was ~55 lines a match in release (2026-12-17)
            if (Logged.Add(mat.name + why))
                PaPHideoutModulePlugin.Log.LogInfo($"[camo] left plain: {mat.name} ({why})");
#endif
            return -1;
        }

        /// <summary>
        /// Which look a material gets: -1 none, 0 the the original camo (shiny black, metal only), 1 Origins crystal, 2 Origins
        /// metal plating (furniture and attachments of an Origins gun). The reasons for skipping are logged once.
        /// </summary>
        /// <summary>
        /// A gun's own camo coverage (PaPApi.SetCamoCoverage), by template: 1 the whole gun, wood too, but optics, magazines
        /// and glass (SV-98, Mosin, M1A: their stocks are the gun's body); 2 the metal only, never its stock, handguard,
        /// grips or wood (MP-43-1C, KS-23M). User, 2026-11-27.
        /// </summary>
        internal static readonly Dictionary<string, int> Coverage = new Dictionary<string, int>();

        private static int CoverageOf(Item owner)
        {
            if (Coverage.Count == 0)
                return 0;
            var seen = new HashSet<Item>();
            for (Item i = owner; i != null && seen.Add(i) && seen.Count < 32; i = i.CurrentAddress?.Container?.ParentItem)
                if (i is Weapon w)
                    return Coverage.TryGetValue(w.TemplateId.ToString(), out int c) ? c : 0;
            return 0;
        }

        private static readonly string[] FurnitureSlots = { "mod_stock", "mod_handguard", "mod_pistol_grip", "mod_foregrip" };

        private static int PaintKind(Material mat, Item owner, Renderer renderer)
        {
            int coverage = CoverageOf(owner);
            if (coverage == 2 && mat != null)
            {
                string slot = owner is Weapon ? "" : SlotOf(owner);
                string wood = mat.name.ToLowerInvariant() + " " + (mat.GetTexture(BaseColorTexture(mat))?.name ?? "").ToLowerInvariant();
                if (FurnitureSlots.Any(slot.StartsWith) || InCategory(owner, PistolGripCategory) || wood.Contains("wood"))
                    return Skip(mat, "furniture (this gun takes camo on its metal only)");
            }
            int kind = PaintKindOf(mat, owner, renderer);
            if (coverage == 1 && kind < 0 && mat != null && _custom != null && _custom.Tag != null && _custom.Tag.StartsWith("preview"))
            {
                // The whole gun: what the usual rules left (the wooden stock and handguard) goes on too
                bool optic = !(owner is IronSight) && owner != null && !(owner is Weapon)
                             && (InCategory(owner, SightsCategory) || SkipOwnerWords.Any(owner.GetType().Name.ToLowerInvariant().Contains));
                string name = mat.name.ToLowerInvariant();
                if (!optic && !(owner is Magazine) && mat.shader != null && mat.renderQueue < 2450 && BaseColorTexture(mat) != 0
                    && !name.Contains("glass") && !name.Contains("lens") && !SoftWords.Any(name.Contains))
                    return Note(mat, 0);
            }
            // The crystal alone (a caller's recoloured variant that leaves the furniture be): no plating
            if (_crystalOnly && kind == 2)
                return Skip(mat, "plating (this variant leaves the furniture alone)");
            return kind;
        }

        private static int PaintKindOf(Material mat, Item owner, Renderer renderer)
        {
            // A caller's own flat camo (SPZombies' mastery and prestige camos): only where the Origins look puts its
            // crystal, the gun's main metal (user, 2026-11-26: the M1911's grips, trigger and hammer took it); the Ray
            // Gun's split red keeps it (baked onto the red only)
            if (_custom != null && _custom.Tag != null && _custom.Tag.StartsWith("preview"))
            {
                bool? was = _previewOrigins;
                _previewOrigins = true;
                int asOrigins = PaintKindRaw(mat, owner, renderer);
                if (asOrigins == 1 && RedSplitWords.Any(Bare(mat.name).ToLowerInvariant().Contains))
                    asOrigins = 3;
                _previewOrigins = was;
                if (asOrigins != 1 && asOrigins != 3)
                    return CamoOnAttachment(mat, owner) ? 0 : -1;
            }
            // Only where the default look would go (a recoloured Origins preview)
            if (_classicCoverage)
            {
                bool? was = _previewOrigins;
                _previewOrigins = false;
                int classic = PaintKindRaw(mat, owner, renderer);
                _previewOrigins = was;
                if (classic < 0)
                    return classic;
            }
            int kind = PaintKindRaw(mat, owner, renderer);
            // A crystal material that also holds wood (a shotgun's receiver and grip in one) or, for a mod gun that asks,
            // other colours, is split per texel instead of going all crystal
            if (kind < 1)
                return kind;
            string bare = Bare(mat.name).ToLowerInvariant();
            // A mod's explicit look for this material or part wins over any split
            if (OriginsRoles.Any(role => bare.Contains(role.word)))
                return kind;
            if (renderer != null && OriginsPartRoles.Any(role => renderer.name.ToLowerInvariant().Contains(role.word)))
                return kind;
            bool redWord = RedSplitWords.Any(bare.Contains);
            // Only a mod gun that asks for it is split (the Ray Gun's red); the wood split on other guns was taken out
            if (redWord)
                return SplitFor(mat) != null ? 3 : 1;
            return kind;
        }

        // A caller's flat camo goes on the attachments too (user, 2026-11-26: "make the camos work with the attachments"):
        // mounts and rails, stocks, foregrips, handguards and muzzle devices; never optics, lights, lasers, magazines or
        // pistol grips (the M1911's grips stay theirs), and never wood, rubber, fabric or glass
        private static readonly string[] CamoAttachmentSlots =
            { "mod_stock", "mod_muzzle", "mod_mount", "mod_foregrip", "mod_handguard", "mod_gas_block", "mod_barrel" };

        private static bool CamoOnAttachment(Material mat, Item owner)
        {
            if (mat == null || owner == null || owner is Weapon || owner is Magazine || owner is IronSight)
                return false;
            // Never a pistol grip, whatever slot it sits in (the KS-23M's grip is in its "mod_stock" slot and took the camo:
            // user, 2026-11-27)
            if (InCategory(owner, SightsCategory) || InCategory(owner, PistolGripCategory))
                return false;
            string slot = SlotOf(owner);
            if (!CamoAttachmentSlots.Any(slot.StartsWith))
                return false;
            string name = mat.name.ToLowerInvariant();
            Texture main = mat.GetTexture(BaseColorTexture(mat));
            if (main != null)
                name += " " + main.name.ToLowerInvariant();
            return !name.Contains("wood") && !name.Contains("glass") && !name.Contains("lens") && !SoftWords.Any(name.Contains);
        }

        // ---------- Origins split ----------

        private sealed class Split
        {
            public Texture2D Main, Mask, Emission;
        }

        private static readonly Dictionary<Material, Split> Splits = new Dictionary<Material, Split>();
        private static readonly List<string> RedSplitWords = new List<string>();

        /// <summary>Materials with this word: their red texels take the crystal, everything else the metal plating.</summary>
        public static void SplitOnRed(string materialWord)
        {
            if (!string.IsNullOrEmpty(materialWord))
                RedSplitWords.Add(materialWord.ToLowerInvariant());
        }

        private static Split SplitFor(Material original)
        {
            if (original == null)
                return null;
            if (Splits.TryGetValue(original, out Split known))
                return known;
            Split split = null;
            try
            {
                split = BuildSplit(original);
            }
            catch (System.Exception e)
            {
                PaPHideoutModulePlugin.Log.LogWarning($"[camo] Origins split of {original.name} skipped: {e.Message}");
            }
            Splits[original] = split;
            return split;
        }

        private static Split BuildSplit(Material original)
        {
            int textureId = BaseColorTexture(original);
            Texture source = textureId != 0 ? original.GetTexture(textureId) : null;
            if (source == null || PaPAssets.OriginsMetal == null || PaPAssets.OriginsCrystalGlow == null)
                return null;
            bool red = RedSplitWords.Any(Bare(original.name).ToLowerInvariant().Contains);
            int w = Mathf.Min(1024, source.width), h = Mathf.Max(1, source.height * w / source.width);
            Color32[] pixels = Read(source, w, h);
            // The "other" texels (wood, or not red): found per texel, then closed up over a few texels so the scratches and
            // grain in them don't leak crystal, and softened at the edge
            var other = new float[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
            {
                Color.RGBToHSV(pixels[i], out float hue, out float sat, out float val);
                bool isRed = (hue < 0.05f || hue > 0.94f) && sat > 0.35f && val > 0.1f;
                bool isWood = hue >= 0.02f && hue <= 0.13f && sat > 0.28f && val > 0.12f;
                other[i] = (red ? !isRed : isWood) ? 1f : 0f;
            }
            float[] closed = Blur(other, w, h, Mathf.Max(2, w / 160));
            for (int i = 0; i < closed.Length; i++)
                closed[i] = closed[i] > 0.3f ? 1f : 0f;
            float[] soft = Blur(closed, w, h, 2);
            var crystal = new float[pixels.Length];
            int crystalCount = 0;
            for (int i = 0; i < pixels.Length; i++)
            {
                crystal[i] = 1f - soft[i];
                if (crystal[i] > 0.5f)
                    crystalCount++;
            }
            // Mostly one or the other: no split needed (a few brownish texels on metal aren't wood)
            if (!red && crystalCount > pixels.Length * 0.97f)
                return null;
            Color32[] plating = Sample(PaPAssets.OriginsMetal, w, h);
            Color32[] glow = Sample(PaPAssets.OriginsCrystalGlow, w, h);
            var main = new Color32[pixels.Length];
            var mask = new Color32[pixels.Length];
            var emission = new Color32[pixels.Length];
            var grey = new Color32(128, 128, 128, 255);
            var black = new Color32(0, 0, 0, 255);
            for (int i = 0; i < pixels.Length; i++)
            {
                Color32 p = plating[i];
                // The plating map is dark; lifted so it reads as worn metal, not a black mirror
                var metal = new Color32((byte)Mathf.Min(255, p.r * 2), (byte)Mathf.Min(255, p.g * 2), (byte)Mathf.Min(255, p.b * 2), 255);
                float c = crystal[i];
                main[i] = Color32.Lerp(metal, grey, c);
                mask[i] = new Color32(255, 255, 255, (byte)(c * 255f));
                emission[i] = Color32.Lerp(black, glow[i], c);
            }
            PaPHideoutModulePlugin.Log.LogInfo($"[camo] Origins split of {original.name}: {crystalCount * 100 / pixels.Length}% crystal ({(red ? "red" : "not wood")})");
            return new Split { Main = Make(main, w, h, "main"), Mask = Make(mask, w, h, "mask"), Emission = Make(emission, w, h, "glow") };
        }

        private static Texture2D Make(Color32[] pixels, int w, int h, string name)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, true) { name = "pap_origins_split_" + name, wrapMode = TextureWrapMode.Repeat };
            tex.SetPixels32(pixels);
            tex.Apply(true, true);
            return tex;
        }

        /// <summary>Our own textures ship readable: sampled on the CPU (a GPU read of them came back black in game).</summary>
        private static Color32[] Sample(Texture2D tex, int w, int h)
        {
            if (!tex.isReadable)
                return Read(tex, w, h);
            var pixels = new Color32[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    pixels[y * w + x] = tex.GetPixelBilinear((x + 0.5f) / w, (y + 0.5f) / h);
            return pixels;
        }

        /// <summary>Box blur, separable, radius r texels, wrapping (UVs repeat).</summary>
        private static float[] Blur(float[] src, int w, int h, int r)
        {
            var tmp = new float[src.Length];
            var dst = new float[src.Length];
            float n = 2 * r + 1;
            for (int y = 0; y < h; y++)
            {
                float sum = 0f;
                for (int k = -r; k <= r; k++)
                    sum += src[y * w + ((k % w) + w) % w];
                for (int x = 0; x < w; x++)
                {
                    tmp[y * w + x] = sum / n;
                    sum += src[y * w + (x + r + 1) % w] - src[y * w + ((x - r) % w + w) % w];
                }
            }
            for (int x = 0; x < w; x++)
            {
                float sum = 0f;
                for (int k = -r; k <= r; k++)
                    sum += tmp[(((k % h) + h) % h) * w + x];
                for (int y = 0; y < h; y++)
                {
                    dst[y * w + x] = sum / n;
                    sum += tmp[((y + r + 1) % h) * w + x] - tmp[(((y - r) % h + h) % h) * w + x];
                }
            }
            return dst;
        }

        /// <summary>A texture's pixels at the given size, through the GPU (game textures aren't readable).</summary>
        private static readonly Dictionary<(Material, Texture, int), (Texture2D, Texture2D)> RedCamos = new Dictionary<(Material, Texture, int), (Texture2D, Texture2D)>();

        /// <summary>The material's own colour map with the camo (tiled) on its red texels only, and a glow map of just those.</summary>
        private static (Texture2D main, Texture2D glow) RedCamo(Material original, Texture camo, float tiling)
        {
            var key = (original, camo, Mathf.RoundToInt(tiling * 100f));
            if (RedCamos.TryGetValue(key, out var done))
                return done;
            (Texture2D, Texture2D) result = (null, null);
            try
            {
                int textureId = BaseColorTexture(original);
                Texture source = textureId != 0 ? original.GetTexture(textureId) : null;
                if (source != null)
                {
                    int w = Mathf.Min(1024, source.width), h = Mathf.Max(1, source.height * w / source.width);
                    Color32[] px = Read(source, w, h);
                    int cw = Mathf.Min(512, camo.width), ch = Mathf.Min(512, camo.height);
                    Color32[] cp = Read(camo, cw, ch);
                    var red = new float[px.Length];
                    for (int i = 0; i < px.Length; i++)
                    {
                        Color.RGBToHSV(px[i], out float hue, out float sat, out float val);
                        red[i] = (hue < 0.05f || hue > 0.94f) && sat > 0.35f && val > 0.1f ? 1f : 0f;
                    }
                    float[] soft = Blur(red, w, h, 1);
                    var main = new Color32[px.Length];
                    var glow = new Color32[px.Length];
                    for (int y = 0; y < h; y++)
                    {
                        int cy = (int)(Mathf.Repeat((y + 0.5f) / h * tiling, 1f) * ch) % ch;
                        for (int x = 0; x < w; x++)
                        {
                            int i = y * w + x;
                            int cx = (int)(Mathf.Repeat((x + 0.5f) / w * tiling, 1f) * cw) % cw;
                            Color32 c = cp[cy * cw + cx];
                            float m = Mathf.Clamp01(soft[i]);
                            main[i] = Color32.Lerp(px[i], c, m);
                            glow[i] = Color32.Lerp(new Color32(0, 0, 0, 255), c, m);
                        }
                    }
                    var mainTex = new Texture2D(w, h, TextureFormat.RGBA32, true) { name = original.name + "_redcamo", wrapMode = TextureWrapMode.Repeat };
                    mainTex.SetPixels32(main);
                    mainTex.Apply(true);
                    var glowTex = new Texture2D(w, h, TextureFormat.RGBA32, true) { name = original.name + "_redcamo_e", wrapMode = TextureWrapMode.Repeat };
                    glowTex.SetPixels32(glow);
                    glowTex.Apply(true);
                    result = (mainTex, glowTex);
                }
            }
            catch (System.Exception e)
            {
                PaPHideoutModulePlugin.Log.LogWarning($"[camo] red-only camo of {original.name} skipped: {e.Message}");
            }
            RedCamos[key] = result;
            return result;
        }

        private static Color32[] Read(Texture source, int w, int h)
        {
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            RenderTexture previous = RenderTexture.active;
            try
            {
                Graphics.Blit(source, rt);
                RenderTexture.active = rt;
                var read = new Texture2D(w, h, TextureFormat.RGBA32, false);
                read.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                read.Apply(false);
                Color32[] pixels = read.GetPixels32();
                Object.Destroy(read);
                return pixels;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        private static int PaintKindRaw(Material mat, Item owner, Renderer renderer)
        {
            // Origins: named parts of a mod gun (a dial's needle, a knob...) get their own look, whatever their material
            if (renderer != null && OriginsPartRoles.Count > 0 && mat.shader != null && BaseColorTexture(mat) != 0 && mat.renderQueue <= 2450 && OnOriginsGun(owner))
            {
                string part = renderer.name.ToLowerInvariant();
                // A dial's face is metal plating too (as on the original's Origins guns)
                if (mat.name.ToLowerInvariant().Contains("meter"))
                    return Note(mat, 2);
                foreach (var (word, crystal) in OriginsPartRoles)
                {
                    if (part.Contains(word))
                        return Note(mat, crystal ? 1 : 2);
                }
            }
            bool cutoutOk = mat.renderQueue == 2450 && OriginsCutouts.Any(w => mat.name.ToLowerInvariant().Contains(w)) && OnOriginsGun(owner);
            if (mat.shader == null || (mat.renderQueue >= 2450 && !cutoutOk) || BaseColorTexture(mat) == 0)
                return Skip(mat, mat.shader == null ? "no shader" : mat.renderQueue >= 2450 ? "transparent queue " + mat.renderQueue : "no colour texture, shader " + mat.shader.name);
            string shader = mat.shader.name.ToLowerInvariant();
            if (SkipShaderWords.Any(shader.Contains))
                return Skip(mat, "shader " + mat.shader.name);
            bool mounted = owner != null && !(owner is Weapon);
            string ownerKind = mounted ? owner.GetType().Name.ToLowerInvariant() : "";
            // Iron sights are part of the gun: they take the camo; optics, lights and lasers keep their own look
            bool iron = owner is IronSight;
            bool optic = !iron && (SkipOwnerWords.Any(ownerKind.Contains) || (mounted && InCategory(owner, SightsCategory)));
            // Material and texture names are the only hint of what a part is made of
            string name = mat.name.ToLowerInvariant();
            Texture main = mat.GetTexture(BaseColorTexture(mat));
            if (main != null)
                name += " " + main.name.ToLowerInvariant();
            bool nonMetal = !AlwaysPaintWords.Any(name.Contains) && NonMetalWords.Any(name.Contains);
            bool origins = OnOriginsGun(owner);
            if (!origins && PlainWords.Any(name.Contains) && OnModGun(owner))
                return Skip(mat, "kept plain by its mod");
            if (_skipWood && name.Contains("wood"))
                return Skip(mat, "wood (our camos leave it)");

            if (!origins)
            {
                // Attachments (sights, scopes, lasers, lights, grips, muzzle devices, mounts, magazines) keep their look;
                // the gun itself and its structure (barrel, handguard, stock, pistol grip, gas block...) are painted
                if (mounted && !iron && !StructuralSlots.Contains(SlotOf(owner)) && !AlwaysPaintWords.Any(name.Contains))
                    return Skip(mat, "attachment (" + SlotOf(owner) + ")");
                // Magazines keep their own look on the default camo (a mod gun's own parts opt in through KeepMaterialsPlain)
                if (owner is Magazine && !AlwaysPaintWords.Any(name.Contains))
                    return Skip(mat, "magazine");
                if (optic)
                    return Skip(mat, "mounted " + ownerKind);
                // Handguards, stocks and grips are painted whatever they're made of (FDE polymer too); only soft
                // materials (rubber, foam, fabric, leather, pads) keep their look
                bool structural = !mounted || StructuralSlots.Contains(SlotOf(owner));
                if (nonMetal && !(structural && !SoftWords.Any(name.Contains)))
                    return Skip(mat, "not metal");
                return Note(mat, 0);
            }
            if (OriginsPlainWords.Any(name.Contains))
                return Skip(mat, "plain on Origins guns");
            foreach (var (word, crystal) in OriginsRoles)
            {
                if (name.Contains(word))
                    return Note(mat, crystal ? 1 : 2);
            }
            // Scopes and magazines are metal plating on an Origins gun; lights and lasers keep their look
            if (optic)
            {
                if (ownerKind.Contains("light") || ownerKind.Contains("laser"))
                    return Skip(mat, "mounted " + ownerKind);
                // The long sniper-type scopes take the crystal; every other sight is metal plating
                return Note(mat, InCategory(owner, ScopeCategory) ? 1 : 2);
            }
            string slotId = SlotOf(owner);
            if (mounted && (slotId == "mod_barrel" || slotId.StartsWith("mod_reciever") || slotId.StartsWith("mod_receiver")))
                return Note(mat, 1);
            return Note(mat, mounted || nonMetal || owner is Magazine || name.Contains("wood") ? 2 : 1);
        }

        /// <summary>
        /// The part sits on a gun another mod registered through PaPApi (an upgraded name or bonuses). A mod's plain words
        /// are for its own gun: the Thundergun's "stock" must not keep every other gun's stock plain.
        /// </summary>
        private static bool OnModGun(Item item)
        {
            var seen = new HashSet<Item>();
            for (; item != null && seen.Add(item) && seen.Count < 32; item = item.CurrentAddress?.Container?.ParentItem)
            {
                if (item is Weapon)
                {
                    string template = item.TemplateId.ToString();
                    return PaPPatches.UpgradedNames.ContainsKey(template) || PaPBonuses.Has(template);
                }
            }
            return false;
        }

        internal static bool OnOriginsGun(Item item)
        {
            // A preview paints as if upgraded on the machine it asks for
            if (_previewOrigins.HasValue)
                return _previewOrigins.Value;
            var seen = new HashSet<Item>();
            for (; item != null && seen.Add(item) && seen.Count < 32; item = item.CurrentAddress?.Container?.ParentItem)
            {
                if (item is Weapon && PaPRegistry.IsInfused(item.Id))
                    return PaPOrigins.Has(item.Id);
            }
            return false;
        }
    }

    /// <summary>
    /// Repaints a model a couple of times shortly after it was built, for places that set the model up further
    /// after creating it (the loading-screen character); logs if the camo had been taken off in between.
    /// </summary>
    internal class PaPCamoKeeper : MonoBehaviour
    {
        private static readonly float[] Checks = { 0.5f, 2f, 6f, 15f }; // the loading screen can stay up a while
        private Item _item;
        private float _start;
        private int _next;

        public static void Watch(GameObject go, Item item)
        {
            PaPCamoKeeper keeper = go.GetComponent<PaPCamoKeeper>() ?? go.AddComponent<PaPCamoKeeper>();
            keeper._item = item;
            keeper._start = Time.unscaledTime;
            keeper._next = 0;
            keeper.enabled = true;
        }

        private void Update()
        {
            if (_next >= Checks.Length)
            {
                enabled = false;
                return;
            }
            if (Time.unscaledTime - _start < Checks[_next])
                return;
            _next++;
            try
            {
                bool infused = _item is Weapon && PaPRegistry.IsInfused(_item.Id);
                if (infused && !PaPCamo.IsPainted(gameObject))
                    PaPHideoutModulePlugin.Log.LogInfo($"PaP camo was taken off {_item.LocalizedName()} after it was built; painting it again.");
                PaPCamo.Apply(gameObject, _item);
            }
            catch (System.Exception e)
            {
                PaPHideoutModulePlugin.Log.LogWarning($"PaP camo keeper stopped: {e.Message}");
                enabled = false;
            }
        }
    }
}
