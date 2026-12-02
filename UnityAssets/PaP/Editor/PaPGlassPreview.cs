using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace PaP.Editor
{
    /// <summary>
    /// Dev: a game weapon wearing a camo through the projector (pap_projected_camo.shader), as PaPProjector draws it in
    /// the game: deferred, HDR, the camo written into the G-buffer before lighting over each part's own mesh, and a glass
    /// camo's glow and lightning added to the light buffer. EFT's own gun shaders aren't in the editor, so every part is a
    /// plain dark metal underneath. Frames at chosen moments (the glass clock), to see the lightning surge.
    /// Run: Unity -batchmode -executeMethod PaP.Editor.PaPGlassPreview.Run -previewBuild build.json -previewOut out.png
    ///      -camo albedo.png [-bolt bolt.png -boltColor r,g,b,a -boltArgs rate,scale,depth] [-glow glow.png -glowColor r,g,b,a
    ///      -glowArgs dx,dy,depth,scale] [-glass depth] [-anim dx,dy,hue,second] [-tiling t] [-times 0.1,0.5,...]
    /// </summary>
    public static class PaPGlassPreview
    {
        [Serializable] private class Part { public string id, parent, slot, tpl, name, bundle, asset; public bool magazine, iron; }
        [Serializable] private class Build { public string preset; public string[] bundles; public Part[] parts; }

        private static string Arg(string name, string fallback)
        {
            string[] args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        private static float[] Floats(string name, string fallback) =>
            Arg(name, fallback).Split(',').Select(s => float.Parse(s.Trim(), CultureInfo.InvariantCulture)).ToArray();

        public static void Run()
        {
            var log = new List<string>();
            int exit = 0;
            try
            {
                Render(log);
            }
            catch (Exception e)
            {
                log.Add("FAILED: " + e);
                exit = 1;
            }
            foreach (string line in log)
                Debug.Log("[PaPGlass] " + line);
            AssetBundle.UnloadAllAssetBundles(true);
            EditorApplication.Exit(exit);
        }

        private static Texture2D Load(string path, bool linear)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return null;
            var t = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear) { wrapMode = TextureWrapMode.Repeat, anisoLevel = 4, name = Path.GetFileNameWithoutExtension(path) };
            t.LoadImage(File.ReadAllBytes(path));
            return t;
        }

        private static GameObject BuildGun(string buildPath, List<string> log)
        {
            Build build = JsonUtility.FromJson<Build>(File.ReadAllText(buildPath));
            AssetBundle.UnloadAllAssetBundles(true);
            var bundles = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in build.bundles)
            {
                AssetBundle b = AssetBundle.LoadFromFile(path);
                if (b != null)
                    bundles[Path.GetFullPath(path)] = b;
            }
            var made = new Dictionary<string, GameObject>();
            GameObject root = null;
            foreach (Part p in build.parts)
            {
                if (!bundles.TryGetValue(Path.GetFullPath(p.bundle), out AssetBundle b))
                    continue;
                GameObject prefab = b.LoadAsset<GameObject>(p.asset) ?? b.LoadAllAssets<GameObject>().FirstOrDefault();
                if (prefab == null)
                    continue;
                GameObject go = UnityEngine.Object.Instantiate(prefab);
                go.name = p.name;
                made[p.id] = go;
                if (string.IsNullOrEmpty(p.parent) || !made.TryGetValue(p.parent, out GameObject parent))
                {
                    root = root ?? go;
                    continue;
                }
                Transform slot = parent.GetComponentsInChildren<Transform>(true).Where(t => t.name == p.slot)
                    .OrderBy(t => { int d = 0; for (Transform u = t; u != null && u != parent.transform; u = u.parent) d++; return d; })
                    .FirstOrDefault() ?? parent.transform;
                go.transform.SetParent(slot, false);
                go.transform.localPosition = Vector3.zero;
                Transform mesh = prefab.transform.Cast<Transform>().FirstOrDefault(c => c.GetComponent<MeshRenderer>() != null || c.GetComponent<SkinnedMeshRenderer>() != null);
                go.transform.localRotation = mesh != null ? Quaternion.Inverse(mesh.localRotation) : Quaternion.identity;
                go.transform.localScale = Vector3.one;
            }
            if (root == null)
                throw new Exception("nothing was made");
            log.Add($"{build.preset}: built");
            return root;
        }

        private static void Render(List<string> log)
        {
            GameObject root = BuildGun(Arg("-previewBuild", ""), log);
            // Plain dark gun metal under the camo (the game's shaders aren't here)
            var metal = new Material(Shader.Find("Standard")) { color = new Color(0.16f, 0.16f, 0.17f) };
            metal.SetFloat("_Metallic", 0.6f);
            metal.SetFloat("_Glossiness", 0.55f);
            var parts = new List<Renderer>();
            foreach (Renderer r in root.GetComponentsInChildren<Renderer>(false))
            {
                if (!(r is MeshRenderer || r is SkinnedMeshRenderer) || !r.enabled)
                    continue;
                Material[] mats = r.sharedMaterials;
                bool see = mats.Any(m => m != null && (m.renderQueue >= 2450 || m.name.ToLowerInvariant().Contains("glass") || m.name.ToLowerInvariant().Contains("lens")));
                for (int i = 0; i < mats.Length; i++)
                    mats[i] = metal;
                r.sharedMaterials = mats;
                if (!see)
                    parts.Add(r);
            }

            // -crystal 1: no projector, the Origins crystal as PaPCamo paints it today (Standard material on the mesh's own
            // UVs, facets, cyan glow), to compare with the same picture under glass. -crystalGlow: PaPApi's glow scale
            // (a zombies match uses 0.4)
            bool crystalMode = Arg("-crystal", "0") == "1";
            Material crystal = null;
            if (crystalMode)
            {
                crystal = new Material(Shader.Find("Standard"));
                crystal.SetTexture("_MainTex", Load(Arg("-camo", ""), false) ?? throw new Exception("no -camo"));
                Texture2D facets = Load(Arg("-facets", ""), true);
                if (facets != null)
                {
                    crystal.SetTexture("_BumpMap", facets);
                    crystal.SetFloat("_BumpScale", 1.2f);
                    crystal.EnableKeyword("_NORMALMAP");
                }
                crystal.SetTexture("_EmissionMap", Load(Arg("-glow", ""), false));
                crystal.EnableKeyword("_EMISSION");
                crystal.SetFloat("_Glossiness", 0.75f);
                crystal.SetFloat("_Metallic", 0.1f);
                foreach (Renderer r in parts)
                {
                    Material[] mats = r.sharedMaterials;
                    for (int i = 0; i < mats.Length; i++)
                        mats[i] = crystal;
                    r.sharedMaterials = mats;
                }
            }

            Shader shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/PaP/Camo/pap_projected_camo.shader");
            if (shader == null || !shader.isSupported)
                throw new Exception("the camo shader didn't load");
            var mat = new Material(shader);
            log.Add($"shader {shader.name}, {mat.passCount} passes");

            Texture2D albedo = Load(Arg("-camo", ""), false) ?? throw new Exception("no -camo");
            Texture2D bolt = Load(Arg("-bolt", ""), true);
            Texture2D glow = Load(Arg("-glow", ""), false);
            float[] boltColor = Floats("-boltColor", "0.5,0.75,1.6,1");
            float[] boltArgs = Floats("-boltArgs", "0.35,1,0.05");
            float[] glowColor = Floats("-glowColor", "1,1,1,0.8");
            float[] glowArgs = Floats("-glowArgs", "0.01,0.006,0.1,1");
            float[] anim = Floats("-anim", "0,0,0,0");
            float depth = float.Parse(Arg("-glass", "-1"), CultureInfo.InvariantCulture);
            float tiling = float.Parse(Arg("-tiling", "2"), CultureInfo.InvariantCulture);
            bool glass = depth >= 0f;
            var gloss = new Texture2D(4, 4, TextureFormat.RGBA32, false, true);
            gloss.SetPixels32(Enumerable.Repeat(new Color32(235, 0, 0, 255), 16).ToArray());
            gloss.Apply();
            // A solid camo's own relief and surface (-normal <id>_n.png [-normalStrength 0.85] -gloss <id>_g.png), as
            // PaPApi.SetCamoNormal / SetCamoGloss hand them to the projector
            Texture2D camoNormal = Load(Arg("-normal", ""), true);
            float normalStrength = float.Parse(Arg("-normalStrength", "0.85"), CultureInfo.InvariantCulture);
            Texture2D camoGloss = Load(Arg("-gloss", ""), true);
            if (!glass && camoGloss != null)
                gloss = camoGloss;
            bool glossy = glass || camoGloss != null;
            // -tint r,g,b / -specTint r,g,b / -spec <spec map>: a look's colour and spec multipliers (PaPProjector.Look)
            float[] tintArg = Floats("-tint", "0.9,0.9,0.9");
            float[] specTintArg = Floats("-specTint", "0.35,0.35,0.37");
            Texture2D specMap = Load(Arg("-spec", ""), false);

            // The gun's middle and size in its root's space (PaPProjector.BoundsOf: each mesh's own box carried in)
            Transform rootT = root.transform;
            Bounds gb = new Bounds();
            bool any = false;
            foreach (Renderer r in parts)
            {
                MeshFilter f = r.GetComponent<MeshFilter>();
                Bounds w = f != null && f.sharedMesh != null ? f.sharedMesh.bounds : r.bounds;
                Matrix4x4 m = f != null ? rootT.worldToLocalMatrix * r.localToWorldMatrix : rootT.worldToLocalMatrix;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 c = w.center + Vector3.Scale(w.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                    Vector3 l = m.MultiplyPoint3x4(c);
                    if (!any)
                        gb = new Bounds(l, Vector3.zero);
                    else
                        gb.Encapsulate(l);
                    any = true;
                }
            }
            float longest = Mathf.Max(gb.size.x, gb.size.y, gb.size.z);
            float size = 0.6f / tiling * Mathf.Clamp(longest / 0.9f, 0.35f, 1.15f);

            var buf = new CommandBuffer { name = "glass preview" };
            RenderTargetIdentifier[] targets = { BuiltinRenderTextureType.GBuffer0, BuiltinRenderTextureType.GBuffer1, BuiltinRenderTextureType.GBuffer2 };

            // The camera: three-quarters on, the gun's side, a little from above
            Bounds wb = parts[0].bounds;
            foreach (Renderer r in parts.Skip(1))
                wb.Encapsulate(r.bounds);
            Vector3 along = wb.size.x >= wb.size.z ? Vector3.right : Vector3.forward;
            Vector3 side = Vector3.Cross(Vector3.up, along).normalized;
            var camGo = new GameObject("cam");
            Camera cam = camGo.AddComponent<Camera>();
            cam.renderingPath = RenderingPath.DeferredShading;
            // -ldr: as a camera without HDR (the game's might not have it)
            cam.allowHDR = Arg("-ldr", "0") != "1";
            cam.allowMSAA = false;
            cam.fieldOfView = 30f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.07f, 0.075f, 0.085f);
            cam.nearClipPlane = 0.01f;
            cam.farClipPlane = 50f;
            Vector3 view = (side * 1f + Vector3.up * 0.35f + along * 0.45f).normalized;
            // -firstPerson 1: from behind and a little above and to the side, looking along the barrel, as a gun is held in
            // first person (the side-on slant the Spandex glitter never lit at)
            if (Arg("-firstPerson", "0") == "1")
                view = (-along * 1f + Vector3.up * 0.3f + side * 0.28f).normalized;
            float dist = Mathf.Max(wb.size.x, wb.size.z) * float.Parse(Arg("-dist", "1.05"), CultureInfo.InvariantCulture) + 0.05f;
            cam.transform.position = wb.center + view * dist;
            cam.transform.LookAt(wb.center);
            cam.AddCommandBuffer(CameraEvent.BeforeLighting, buf);
            var light = new CommandBuffer { name = "glass preview light" };
            cam.AddCommandBuffer(CameraEvent.AfterLighting, light);

            var lights = new List<GameObject>();
            foreach (var (dir, intensity, col) in new[]
                     {
                         (Quaternion.LookRotation(-view + Vector3.down * 0.8f + along * 0.4f), 1.2f, new Color(1f, 0.96f, 0.9f)),
                         (Quaternion.LookRotation(view + Vector3.down * 0.2f), 0.35f, new Color(0.7f, 0.8f, 1f)),
                     })
            {
                var lg = new GameObject("light");
                Light l = lg.AddComponent<Light>();
                l.type = LightType.Directional;
                l.intensity = intensity;
                l.color = col;
                lg.transform.rotation = dir;
                lights.Add(lg);
            }
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.3f, 0.31f, 0.34f);

            int width = int.Parse(Arg("-width", "1400")), height = int.Parse(Arg("-height", "800"));
            cam.aspect = (float)width / height;
            float[] times = Floats("-times", "0.5");
            string outPath = Arg("-previewOut", "glass.png");
            // -orbit deg: the gun turned this much more each frame (about its middle, round the up axis): view-dependent
            // looks (Spandex's glitter) change as it turns
            float orbit = float.Parse(Arg("-orbit", "0"), CultureInfo.InvariantCulture);
            for (int f = 0; f < times.Length; f++)
            {
                if (f > 0 && orbit != 0f)
                    root.transform.RotateAround(wb.center, Vector3.up, orbit);
                buf.Clear();
                buf.SetGlobalFloat("_CamoClock", times[f]);
                buf.SetRenderTarget(targets, BuiltinRenderTextureType.CameraTarget);
                light.Clear();
                light.SetGlobalFloat("_CamoClock", times[f]);
                if (crystalMode)
                {
                    // PaPCamo.AnimateCrystalSlots at this moment: the drift, the shade, the cyan glow's pulse
                    float t = times[f];
                    float shade = 0.92f + 0.08f * Mathf.Sin(t * 0.4f + 0.6f * Mathf.Sin(t * 0.21f));
                    float pulse = 0.45f + 0.2f * Mathf.Sin(t * 0.5f) + 0.1f * Mathf.Sin(t * 1.3f);
                    crystal.SetTextureOffset("_MainTex", new Vector2(t * 0.008f + 0.025f * Mathf.Sin(t * 0.31f), t * 0.005f + 0.02f * Mathf.Sin(t * 0.23f + 1.7f)));
                    crystal.color = new Color(shade, shade, shade, 1f) * 1.15f;
                    float glowScale = float.Parse(Arg("-crystalGlow", "1"), CultureInfo.InvariantCulture);
                    crystal.SetColor("_EmissionColor", new Color(0.35f, 0.85f, 1f) * (1.0f + 1.2f * pulse) * glowScale);
                }
                foreach (Renderer r in crystalMode ? new List<Renderer>() : parts)
                {
                    void Set(CommandBuffer b)
                    {
                        bool rel = !(r is SkinnedMeshRenderer);
                        b.SetGlobalMatrix("_CamoRoot", rootT.worldToLocalMatrix);
                        b.SetGlobalMatrix("_CamoRel", rel ? rootT.worldToLocalMatrix * r.localToWorldMatrix : Matrix4x4.identity);
                        b.SetGlobalFloat("_CamoUseRel", rel ? 1f : 0f);
                        b.SetGlobalVector("_CamoOffset", gb.center);
                        b.SetGlobalTexture("_CamoTex", albedo);
                        b.SetGlobalTexture("_CamoSpec", specMap != null ? (Texture)specMap : Texture2D.grayTexture);
                        b.SetGlobalFloat("_CamoSize", size);
                        b.SetGlobalFloat("_CamoAlpha", 0.96f);
                        b.SetGlobalColor("_CamoTint", new Color(tintArg[0], tintArg[1], tintArg[2], 1f));
                        b.SetGlobalColor("_CamoSpecTint", new Color(specTintArg[0], specTintArg[1], specTintArg[2], 1f));
                        b.SetGlobalFloat("_UseMask", 0f);
                        b.SetGlobalVector("_CamoAnim", new Vector4(anim[0], anim[1], anim[2], anim[3]));
                        b.SetGlobalTexture("_CamoNormal", camoNormal != null ? camoNormal : Texture2D.normalTexture);
                        b.SetGlobalFloat("_CamoNormalStrength", camoNormal != null ? normalStrength : 0f);
                        b.SetGlobalTexture("_CamoGloss", glossy ? gloss : Texture2D.blackTexture);
                        b.SetGlobalFloat("_CamoGlossStrength", glossy ? 1f : 0f);
                        b.SetGlobalFloat("_CamoGlass", glass ? 1f : 0f);
                        b.SetGlobalFloat("_CamoDepth", Mathf.Max(0f, depth));
                        b.SetGlobalTexture("_CamoBolt", bolt != null ? (Texture)bolt : Texture2D.blackTexture);
                        b.SetGlobalColor("_CamoBoltColor", bolt != null ? new Color(boltColor[0], boltColor[1], boltColor[2], boltColor[3]) : Color.clear);
                        b.SetGlobalVector("_CamoBoltArgs", new Vector4(boltArgs[0], boltArgs[1], boltArgs[2], boltArgs.Length > 3 ? boltArgs[3] : 0f));
                        b.SetGlobalTexture("_CamoGlow", glow != null ? (Texture)glow : Texture2D.blackTexture);
                        b.SetGlobalColor("_CamoGlowColor", glow != null ? new Color(glowColor[0], glowColor[1], glowColor[2], glowColor[3]) : Color.clear);
                        b.SetGlobalVector("_CamoGlowArgs", new Vector4(glowArgs[0], glowArgs[1], glowArgs[2], glowArgs[3]));
                    }
                    Set(buf);
                    if (glass)
                        Set(light);
                    int subs = r is SkinnedMeshRenderer s ? s.sharedMesh.subMeshCount : r.GetComponent<MeshFilter>().sharedMesh.subMeshCount;
                    for (int sub = 0; sub < subs; sub++)
                    {
                        buf.DrawRenderer(r, mat, sub, 0);
                        if (glossy)
                        {
                            buf.DrawRenderer(r, mat, sub, 1);
                            buf.DrawRenderer(r, mat, sub, 2);
                        }
                        if (glass)
                        {
                            // The glass's light after the lighting, as the game's PaPProjector draws it
                            light.DrawRenderer(r, mat, sub, 3);
                        }
                    }
                }
                var rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGBHalf);
                cam.targetTexture = rt;
                cam.Render();
                // Tone mapped (a simple Reinhard, as the game's own curve roughly does)
                RenderTexture.active = rt;
                var hdr = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true);
                hdr.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                hdr.Apply();
                RenderTexture.active = null;
                Color[] px = hdr.GetPixels();
                for (int i = 0; i < px.Length; i++)
                {
                    Color c = px[i];
                    c = new Color(c.r / (1 + c.r), c.g / (1 + c.g), c.b / (1 + c.b), 1f) * 1.6f;
                    // A gamma-space project's values are already for the screen; only a linear one's go through the curve
                    px[i] = QualitySettings.activeColorSpace == ColorSpace.Linear
                        ? new Color(Mathf.LinearToGammaSpace(Mathf.Clamp01(c.r)), Mathf.LinearToGammaSpace(Mathf.Clamp01(c.g)), Mathf.LinearToGammaSpace(Mathf.Clamp01(c.b)), 1f)
                        : new Color(Mathf.Clamp01(c.r), Mathf.Clamp01(c.g), Mathf.Clamp01(c.b), 1f);
                }
                var ldr = new Texture2D(width, height, TextureFormat.RGB24, false);
                ldr.SetPixels(px);
                ldr.Apply();
                string path = times.Length == 1 ? outPath : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outPath)) ?? ".",
                    Path.GetFileNameWithoutExtension(outPath) + "_" + f + ".png");
                File.WriteAllBytes(path, ldr.EncodeToPNG());
                log.Add($"wrote {path} at t={times[f]}");
                cam.targetTexture = null;
                rt.Release();
            }
            UnityEngine.Object.DestroyImmediate(camGo);
            foreach (GameObject lg in lights)
                UnityEngine.Object.DestroyImmediate(lg);
        }
    }
}
