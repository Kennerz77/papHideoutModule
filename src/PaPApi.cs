using System;
using System.Collections.Generic;
using EFT.InventoryLogic;
using UnityEngine;

namespace PaPHideoutModule
{
    /// <summary>
    /// Public API for other client mods. Reference PaPHideoutModule.dll, add
    /// <c>[BepInDependency("com.kennerz.paphideoutmodule")]</c> (soft or hard), and call these from the main thread.
    /// The server mod is the source of truth for which weapons are infused; this reads the client's synced copy.
    /// </summary>
    public static class PaPApi
    {
        public const string PluginGuid = PaPHideoutModulePlugin.PluginGuid;

        /// <summary>Raised on the main thread whenever the set of infused weapons (or a weapons-mode copy of one) changes.</summary>
        public static event Action InfusedChanged;

        /// <summary>
        /// Raised on the main thread the moment a weapon comes back out of the machine, upgraded (the profile's weapon,
        /// not the weapons-mode copy). For a mod weapon with its own Pack-a-Punched form, this is the time to switch to it.
        /// </summary>
        public static event Action<Item> WeaponUpgraded;

        /// <summary>False when the player chose "Looks and sound only": infused guns then get no damage, fire rate or recoil bonuses.</summary>
        public static bool BonusesActive => PaPHideoutModulePlugin.Bonuses;

        /// <summary>
        /// Gives a weapon template its own Pack-a-Punch shot sound (and optionally its own tail), in place of the layer
        /// picked by weapon class. For mod weapons with a the original PaP sound of their own (the Ray Gun's, the Thundergun's).
        /// </summary>
        public static void RegisterShotSound(string templateId, AudioClip shot, AudioClip tail = null) =>
            PaPShotAudio.Register(templateId, shot, tail);

        /// <summary>
        /// The weapon template plays its own shot sound when infused, exactly as when plain: Pack-a-Punch adds no shot
        /// layer and no tail for it (the Ray Gun, whose PaP'd shot should sound like its plain one).
        /// </summary>
        public static void KeepOwnShotSound(string templateId) => PaPShotAudio.KeepOwnSound(templateId);

        /// <summary>
        /// The weapon template keeps its own look when infused: no the original camo on it or on what sits on it. For mod weapons
        /// whose upgraded look the mod handles itself (listen to <see cref="WeaponUpgraded"/> or check <see cref="IsInfused(Item)"/>).
        /// </summary>
        public static void ExcludeFromCamo(string templateId) => PaPCamo.Exclude(templateId);

        /// <summary>
        /// The weapon template's own default upgraded camo, in place of the chosen default look (a mod weapon with an
        /// upgraded look of its own). <paramref name="albedo"/> the colour map, <paramref name="spec"/> its specular map (or
        /// null), <paramref name="tiling"/> how often it repeats, <paramref name="glow"/> its faint self-glow. The Origins
        /// machine's looks still apply as usual. Call once at start-up.
        /// </summary>
        public static void SetDefaultCamo(string templateId, Texture2D albedo, Texture2D spec = null, float tiling = 1f, float glow = 0.05f) =>
            PaPCamo.SetCustom(templateId, new PaPCamo.CustomCamo { Tag = "own " + templateId, Albedo = albedo, Spec = spec, Tiling = tiling, Glow = glow });

        /// <summary>
        /// As above, worn only by materials whose name contains one of <paramref name="paintOnly"/> (the rest of the gun
        /// keeps its own look under this camo; the Origins looks are unchanged).
        /// </summary>
        public static void SetDefaultCamo(string templateId, Texture2D albedo, Texture2D spec, float tiling, float glow, string[] paintOnly) =>
            PaPCamo.SetCustom(templateId, new PaPCamo.CustomCamo { Tag = "own " + templateId, Albedo = albedo, Spec = spec, Tiling = tiling, Glow = glow, Only = paintOnly });

        /// <summary>
        /// As above, with a spec-gloss map (RGB the specular colour, A the gloss) and a normal map for materials on Unity's
        /// Standard (Specular setup) shader: a metallic camo with depth (an engraving's relief).
        /// </summary>
        public static void SetDefaultCamo(string templateId, Texture2D albedo, Texture2D spec, float tiling, float glow, string[] paintOnly, Texture2D specGloss, Texture2D normal) =>
            PaPCamo.SetCustom(templateId, new PaPCamo.CustomCamo
            {
                Tag = "own " + templateId, Albedo = albedo, Spec = spec, Tiling = tiling, Glow = glow, Only = paintOnly, SpecGloss = specGloss, Normal = normal,
            });

        /// <summary>
        /// Parts whose material name contains one of these words keep their own look on an infused gun (cables, boxes...).
        /// Every other material whose name contains <paramref name="metalLikeWord"/> is painted even if its name says
        /// wood or plastic (a mod gun's own parts are made of whatever it says; its camo rule is yours).
        /// </summary>
        public static void KeepMaterialsPlain(string metalLikeWord, params string[] words) => PaPCamo.KeepPlain(metalLikeWord, words);

        /// <summary>
        /// True for a gun that was upgraded in the Origins machine (its camo is the Origins one). A re-pack in the other
        /// machine flips it and raises <see cref="InfusedChanged"/>.
        /// </summary>
        /// <summary>
        /// Marks a gun (by item id) as upgraded in the Origins machine for this session only (never saved): another mod's
        /// own machine (the zombies mode's, when the player picked the Origins one). Repaint after.
        /// </summary>
        public static void SetOriginsForSession(string itemId, bool origins)
        {
            if (string.IsNullOrEmpty(itemId))
                return;
            if (origins)
                PaPOrigins.Session.Add(itemId);
            else
                PaPOrigins.Session.Remove(itemId);
        }

        public static bool IsOriginsGun(Item item) => item != null && PaPCamo.OnInfusedGun(item) && PaPCamo.OnOriginsGun(item);

        /// <summary>An alpha-tested material (normally never painted) that does take the Origins camo.</summary>
        public static void PaintCutoutOnOrigins(string materialWord) => PaPCamo.PaintCutoutOnOrigins(materialWord);

        /// <summary>
        /// On an Origins gun, a material with this word in its name is split per texel: its red takes the blue crystal
        /// and everything else the metal plating (a red-bodied gun whose black and grey parts share the material).
        /// </summary>
        public static void SplitOnRed(string materialWord) => PaPCamo.SplitOnRed(materialWord);

        /// <summary>On an Origins gun, materials with this word in their name keep their plain look.</summary>
        public static void KeepOriginsPlain(string materialWord) => PaPCamo.KeepOriginsPlain(materialWord);

        /// <summary>
        /// Draws the camo on materials whose name contains this word at a different size: scale 2 = the pattern twice as
        /// small (tiled twice as often), 0.5 = twice as big. For models whose texture layout stretches the camo. Call once
        /// at startup, before anything is painted. (PaP 2.1.2+)
        /// </summary>
        public static void SetCamoTiling(string materialWord, float scale) => PaPCamo.SetTiling(materialWord, scale);

        /// <summary>
        /// As SetCamoTiling, with its own scale for the Origins looks (crystal and plating): e.g. the default camo drawn
        /// small and the crystal's splotches big on the same gun. 2.2.1+.
        /// </summary>
        public static void SetCamoTiling(string materialWord, float scale, float originsScale) => PaPCamo.SetTiling(materialWord, scale, originsScale);

        /// <summary>How strongly the Origins crystal glows on materials with this word (1 = as built, less = darker, bolder splotches). 2.2.1+.</summary>
        public static void SetOriginsGlow(string materialWord, float scale) => PaPCamo.SetOriginsGlow(materialWord, scale);

        /// <summary>
        /// Projected camos in a raid: a camo brighter on average (linear) than <paramref name="averageBrightness"/> is
        /// toned down to it, and every camo's spec tint scaled by <paramref name="specScale"/> (defaults 0.3, 0.65). Menu
        /// art saturated to flat white under a raid's ambient light.
        /// </summary>
        public static void SetRaidCamoLevel(float averageBrightness, float specScale)
        {
            PaPProjector.RaidTarget = Mathf.Clamp(averageBrightness, 0.05f, 1f);
            PaPProjector.RaidSpec = Mathf.Clamp(specScale, 0f, 2f);
        }

        /// <summary>
        /// How strongly every Origins crystal glows right now (1 = as built): a dim place, e.g. a zombies match, can turn it
        /// down so the crystal doesn't swamp the gun into flat glare. Set it back to 1 after.
        /// </summary>
        public static void SetCrystalGlowScale(float scale) => PaPCamo.CrystalGlowScale = UnityEngine.Mathf.Max(0f, scale);

        /// <summary>
        /// One projected camo's look in a raid only (by its albedo, as SetCamoNormal; the menus keep it as drawn): its
        /// <paramref name="brightness"/> on top of the raid's own toning down, its relief's <paramref name="relief"/> and its
        /// specular's <paramref name="shine"/> (all multipliers, 1 = as is). A raid's dull light flattened relief and metal
        /// that read well in the menus. Needs the bundle from 2026-11-28 ~21:00 on for the shine.
        /// </summary>
        public static void SetCamoRaidLook(Texture2D albedo, float brightness, float relief, float shine)
        {
            if (albedo == null)
                return;
            PaPCamo.CamoRaid[albedo] = (Mathf.Clamp(brightness, 0.05f, 3f), Mathf.Clamp(relief, 0f, 4f), Mathf.Clamp(shine, 0f, 4f));
        }

        /// <summary>This weapon plays its own shot sound only: no Pack-a-Punch shot tail on top.</summary>
        public static void NoShotTail(string templateId) => PaPShotAudio.NoTail(templateId);

        /// <summary>
        /// On a gun upgraded in the Origins machine: materials whose name contains <paramref name="materialWord"/> get the
        /// blue crystal (<paramref name="crystal"/>) or the metal plating. Without a rule, metal parts are crystal and
        /// furniture and attachments plating.
        /// </summary>
        public static void SetOriginsLook(string materialWord, bool crystal) => PaPCamo.SetOriginsLook(materialWord, crystal);

        /// <summary>Like <see cref="SetOriginsLook"/>, but by the name of the part's renderer (for parts that share a material with the rest).</summary>
        public static void SetOriginsPartLook(string rendererWord, bool crystal) => PaPCamo.SetOriginsPartLook(rendererWord, crystal);

        /// <summary>The colour of this weapon's inventory glow and cell tint when infused (PaP's purple by default).</summary>
        public static void SetGlowColor(string templateId, Color color) => PaPGlow.SetColor(templateId, color);

        /// <summary>
        /// The weapon template's own name when infused (e.g. "Zeus Cannon"), in place of the "(115 Infused)" suffix.
        /// <paramref name="shortName"/> is used where the game shows short names; the name itself if left out.
        /// </summary>
        public static void RegisterName(string templateId, string name, string shortName = null)
        {
            if (!string.IsNullOrEmpty(templateId) && !string.IsNullOrEmpty(name))
                PaPPatches.UpgradedNames[templateId] = (name, shortName ?? name);
        }

        /// <summary>
        /// The weapon template's own 115 stat bonuses in place of the standard ones: say <see cref="PaPBonusSet.None"/>
        /// for a wonder weapon whose upgraded power its mod handles, or a set of your own. Looks-only mode still
        /// switches them all off.
        /// </summary>
        public static void RegisterBonuses(string templateId, PaPBonusSet bonuses) => PaPBonuses.Register(templateId, bonuses);

        /// <summary>The bonuses an infused weapon gets (the standard set unless its template registered its own).</summary>
        public static PaPBonusSet BonusesFor(Item weapon) => PaPBonuses.For(weapon);

        /// <summary>True if the item is a 115 Infused weapon, including the hideout's weapons-mode copy of one.</summary>
        public static bool IsInfused(Item item) => item is Weapon && PaPRegistry.IsInfused(item.Id);

        /// <summary>
        /// A Pack-a-Punched M1911 fires plain (upgraded) bullets instead of Mustang &amp; Sally's grenades (<paramref name="off"/>
        /// true), or grenades again (false). By item id, for this session only; its name follows (SALLY or 115).
        /// </summary>
        public static void SetSallyOff(string itemId, bool off)
        {
            if (string.IsNullOrEmpty(itemId))
                return;
            if (off)
                PaPPatches.SallyOff.Add(itemId);
            else
                PaPPatches.SallyOff.Remove(itemId);
        }

        /// <summary>
        /// Mustang &amp; Sally on while <paramref name="when"/> says so, even with this mod's own "Sally no Mustang (CHEAT)"
        /// setting off (SPZombies: in its matches the Pack-a-Punched M1911 is always Sally, as in the original). Null: only
        /// the setting decides.
        /// </summary>
        public static void SetSallyWhen(System.Func<bool> when) => PaPPatches.SallyWhen = when;

        /// <summary>This gun fires Mustang &amp; Sally's grenades now (a Pack-a-Punched M1911 not switched off).</summary>
        public static bool IsSally(Item item) => PaPPatches.IsSally(item);

        /// <summary>True if the item id is infused (or is the weapons-mode copy of an infused weapon).</summary>
        public static bool IsInfused(string itemId) => PaPRegistry.IsInfused(itemId);

        /// <summary>The profile id behind a hideout weapons-mode copy; any other id comes back unchanged.</summary>
        public static string OriginalId(string itemId) => PaPRegistry.OriginalId(itemId);

        /// <summary>Ids of every infused weapon in the current profile.</summary>
        public static IReadOnlyCollection<string> InfusedIds => PaPRegistry.All;

        /// <summary>The 115 colour (inventory glow, stat bonuses).</summary>
        public static Color InfusedColor => PaPHideoutModulePlugin.GlowColor;

        /// <summary>The standard damage multiplier for every bullet fired from an infused weapon (see <see cref="BonusesFor"/>).</summary>
        public static float DamageMultiplier => PaPHideoutModulePlugin.DamageMultiplier;

        /// <summary>Rate of fire multiplier of infused weapons.</summary>
        public static float FireRateMultiplier => PaPHideoutModulePlugin.FireRateMultiplier;

        /// <summary>Recoil taken off infused weapons, as a fraction (0.06 = 6% less).</summary>
        public static float RecoilReduction => PaPHideoutModulePlugin.RecoilReduction;

        /// <summary>Sideways recoil taken off infused weapons, as a fraction (0.5 = half).</summary>
        public static float HorizontalRecoilReduction => PaPHideoutModulePlugin.HorizontalRecoilReduction;

        /// <summary>Paints the Pack-a-Punch camo on a weapon model if <paramref name="item"/> is infused, or removes it if not.</summary>
        public static void ApplyCamo(GameObject model, Item item) => PaPCamo.Apply(model, item);

        /// <summary>
        /// Paints a display model as if its gun were upgraded, whatever the item's real state (previews): the default
        /// look, the Origins look (<paramref name="origins"/>), or your own camo (<paramref name="albedo"/>, with an
        /// optional spec map, tiling and glow). <paramref name="paint"/> false takes it off again. Call it on the game's
        /// own pooled model, before copying it: its part views tell sights and magazines from the gun.
        /// </summary>
        /// <param name="crystalHue">The Origins crystal recoloured to this hue, degrees (0: its own blue); 280 is purple</param>
        /// <summary>
        /// Your mod's camos on players' guns: given a gun, return null (none) or { origins look (bool), albedo (Texture2D),
        /// spec (Texture2D), tiling (float), glow (float), crystal hue (float, 0 none), crystal glow pattern (Texture2D),
        /// keep when Pack-a-Punched (bool), storm flicker (bool) }. Painted wherever the game builds that gun's model.
        /// </summary>
        public static void SetCamoProvider(System.Func<Item, object[]> provider) => PaPCamo.CamoProvider = provider;

        /// <summary>
        /// Guns whose every bullet goes rainbow, Pack-a-Punched or not (another mod's camo, e.g. SPZombies' Prism: user,
        /// 2026-11-28 "rainbow or colour changing with bullet rainbow affects and tracers"): its tracers, and its hits'
        /// light, dust and sparks, each shot the next colour round the wheel. Null turns it off.
        /// </summary>
        public static void SetRainbowShots(System.Func<Item, bool> isRainbow) => RainbowShots = isRainbow;

        internal static System.Func<Item, bool> RainbowShots;
        private static int _rainbowShot;

        /// <summary>Whether this gun shoots rainbow (never throws).</summary>
        internal static bool IsRainbow(Item weapon)
        {
            try
            {
                return weapon != null && RainbowShots != null && RainbowShots(weapon);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>The next rainbow colour: round the wheel over two seconds, each shot a step on.</summary>
        internal static Color NextRainbow() => Color.HSVToRGB(Mathf.Repeat(Time.time * 0.5f + ++_rainbowShot * 0.11f, 1f), 0.9f, 1f);

        /// <summary>
        /// Guns whose bullets take a colour of their own, Pack-a-Punched or not (another mod's camo: SPZombies' Dr. K's
        /// Prototype and its colourways, Ruby, the gold ones; user, 2026-11-28: "should have the same colour tracers muzzle
        /// flash etc"): every tracer, the muzzle flash and the hits in that colour. Null (or a null colour): none.
        /// </summary>
        public static void SetShotColors(System.Func<Item, Color?> colorOf) => ShotColors = colorOf;

        internal static System.Func<Item, Color?> ShotColors;

        /// <summary>A gun's own shot colour (a camo's): rainbow first, then SetShotColors; null for none (never throws).</summary>
        internal static Color? OwnShotColor(Item weapon)
        {
            if (weapon == null)
                return null;
            if (IsRainbow(weapon))
                return NextRainbow();
            try
            {
                return ShotColors?.Invoke(weapon);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Gives a provider's camo (by its albedo texture) a normal map: engraved relief on the projected camo (a linear,
        /// tangent-space RGB normal map that repeats like the albedo). <paramref name="strength"/> 0..1: how much of the
        /// gun's own normals it replaces. Set before the camo is painted (or Repaint after).
        /// </summary>
        /// <summary>
        /// How much of a gun (by template) a camo covers: 1 the whole gun (wood too; never optics, magazines or glass), 2 its
        /// metal only (never its stock, handguard, grips or wood), 0 the usual rules.
        /// </summary>
        public static void SetCamoCoverage(string templateId, int coverage)
        {
            if (string.IsNullOrEmpty(templateId))
                return;
            if (coverage <= 0)
                PaPCamo.Coverage.Remove(templateId);
            else
                PaPCamo.Coverage[templateId] = coverage;
        }

        public static void SetCamoNormal(Texture2D albedo, Texture2D normal, float strength = 0.85f)
        {
            if (albedo == null)
                return;
            if (normal == null)
                PaPCamo.CamoNormals.Remove(albedo);
            else
                PaPCamo.CamoNormals[albedo] = (normal, Mathf.Clamp01(strength));
        }

        /// <summary>
        /// A camo's surface (by its albedo, as SetCamoNormal): a linear map repeating like the camo, r its smoothness and
        /// g its metalness (metal takes its colour into the specular), replacing the gun's own by <paramref name="strength"/>
        /// (0..1). Needs the bundle from 2026-11-27 on (an older one ignores it). Null takes it off.
        /// </summary>
        public static void SetCamoGloss(Texture2D albedo, Texture2D gloss, float strength = 1f)
        {
            if (albedo == null)
                return;
            if (gloss == null)
                PaPCamo.CamoGloss.Remove(albedo);
            else
                PaPCamo.CamoGloss[albedo] = (gloss, Mathf.Clamp01(strength));
        }

        /// <summary>
        /// A camo drawn as glass (by its albedo, as SetCamoNormal): its picture <paramref name="depth"/> tiles under a clear,
        /// smooth surface, in two layers drifting against each other; optionally lightning (<paramref name="bolt"/>, linear:
        /// r brightness, g how far along its bolt, b its timing) surging along each bolt in <paramref name="boltColor"/>
        /// (a: strength), <paramref name="boltRate"/> surges a second per bolt, <paramref name="boltScale"/> bolt tiles per
        /// camo tile, <paramref name="boltDepth"/> tiles deep; and a glow inside (<paramref name="glow"/> times
        /// <paramref name="glowColor"/>, a: strength; <paramref name="glowArgs"/>: drift x, y in tiles a second, depth,
        /// glow tiles per camo tile). Needs the bundle from 2026-11-28 on (an older one draws it as a plain camo).
        /// </summary>
        public static void SetGlass(Texture2D albedo, float depth, Texture2D bolt, Color boltColor, float boltRate, float boltScale, float boltDepth,
            Texture2D glow, Color glowColor, Vector4 glowArgs)
        {
            if (albedo == null)
                return;
            PaPCamo.Glass[albedo] = new PaPProjector.GlassLook
            {
                Depth = depth, Bolt = bolt, BoltColor = boltColor, BoltRate = boltRate, BoltScale = boltScale, BoltDepth = boltDepth,
                Glow = glow, GlowColor = glowColor, GlowArgs = glowArgs,
            };
        }

        /// <summary>
        /// A glass camo's lightning in every colour (call after <see cref="SetGlass"/>, which starts it plain): each bolt
        /// its own hue, all turning round the colour wheel, <paramref name="pace"/> times the base speed (0 = plain again).
        /// As bright as the bolt colour's strongest channel. Needs the bundle from 2026-11-29 on (an older one keeps one colour).
        /// </summary>
        public static void SetGlassRainbow(Texture2D albedo, float pace)
        {
            if (albedo != null && PaPCamo.Glass.TryGetValue(albedo, out PaPProjector.GlassLook g) && g != null)
                g.BoltRainbow = Mathf.Max(0f, pace);
        }

        /// <summary>Every gun model the painter knows painted again (after your camos changed).</summary>
        public static void Repaint() => PaPCamo.RefreshAll();

        /// <summary>A preview copy's Origins crystal drifting and pulsing (call it on the copy once it's made).</summary>
        public static void AnimatePreview(GameObject model) => PaPCamo.AnimatePreview(model);

        /// <param name="crystalGlow">The Origins variant's own glow pattern (white on black) in place of the crystal's</param>
        /// <param name="storm">The glow flashes like lightning</param>
        /// <param name="anim">An animated camo: { drift x, drift y (tiles a second), hue turns a second, a second drifting layer's strength,
        /// and optionally 1 for one picture over the whole gun (not a repeating pattern) }</param>
        public static void PaintPreview(GameObject model, Item item, bool paint, bool origins, Texture2D albedo = null, Texture2D spec = null, float tiling = 1f, float glow = 0.05f,
            float crystalHue = 0f, Texture2D crystalGlow = null, bool storm = false, float[] anim = null) =>
            PaPCamo.PaintPreview(model, item, paint, origins, albedo, spec, tiling, glow, crystalHue, crystalGlow, storm, anim);

        /// <summary>True for the "115 Riddles" rock fragments (the quest items and the ones Mechanic sends back).</summary>
        public static bool IsFragment(Item item) => PaPFragments.Is(item);

        /// <summary>
        /// Turns a model of a fragment (built from the bronze watch it was cloned from) into its glowing 115 rock;
        /// <paramref name="live"/> adds the pulse, light and hum. Does nothing for other items.
        /// </summary>
        public static void DressFragment(GameObject model, Item item, bool live = true) => PaPFragments.Dress(model, item, live);

        /// <summary>Asks the server to re-send the infused list (e.g. after your server mod infused something).</summary>
        public static void Refresh() => PaPRegistry.RefreshAsync();

        /// <summary>
        /// Removes the 115 powers from a weapon in the player's profile (free). The callback gets true on success,
        /// on the main thread.
        /// </summary>
        public static void Strip(string itemId, Action<bool> done = null)
        {
            string id = OriginalId(itemId);
            int before = PaPCopies.Signature(id);
            PaPServer.Send(PaPServer.Strip, id, result =>
            {
                PaPRegistry.Refresh();
                PaPCopies.RefreshIfChanged(id, before);
                done?.Invoke(!PaPRegistry.IsInfused(id));
            });
        }

        internal static void RaiseChanged() => Raise(InfusedChanged, handler => ((Action)handler)());

        internal static void RaiseUpgraded(Item weapon) => Raise(WeaponUpgraded, handler => ((Action<Item>)handler)(weapon));

        // One listener failing mustn't stop the others (or the machine)
        private static void Raise(Delegate handlers, Action<Delegate> call)
        {
            if (handlers == null)
                return;
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    call(handler);
                }
                catch (Exception e)
                {
                    PaPHideoutModulePlugin.Log.LogError($"A PaP API listener failed: {e}");
                }
            }
        }
    }
}
