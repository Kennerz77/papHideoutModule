// A camo painted onto a gun as a deferred decal: drawn into the deferred G-buffer before lighting, so it replaces only the surface's colour (and tints its
// specular). The gun keeps its own normal maps, gloss and lighting, and reads as painted metal, not a flat sticker; a camo that brings
// its own surface maps (SPZombies' Etching, Silver Swirl, Ice, Jade...) replaces the normals (relief) and the smoothness and metalness too.
// Drawn over each painted part's own mesh (not a box), and projected in the gun root's space from all
// three sides (triplanar), so the pattern is the same size everywhere and never follows the model's UV seams.
Shader "PaP/ProjectedCamoN"
{
    // No Properties block: everything comes in as globals set per draw (PaPProjector), and a declared property's
    // material value would win over them
    SubShader
    {
        CGINCLUDE
            #include "UnityCG.cginc"

            sampler2D _CamoTex;
            sampler2D _CamoSpec;
            sampler2D _CamoMask;
            sampler2D _CamoNormal;  // tangent-space normal map (linear, RGB), repeating like the camo
            float _CamoNormalStrength; // 0: none
            sampler2D _CamoGloss;   // surface map (linear): r smoothness, g metalness, repeating like the camo
            float _CamoGlossStrength; // 0: none (the gun's own smoothness and the plain spec)
            float4x4 _CamoRoot;   // world -> the gun root's space
            // The part's own space -> the gun root's space, and whether to use it (1: a plain mesh; 0: a skinned one, world
            // path). The world matrix was taken before EFT had moved the hands that frame, so in a match the pattern slid
            // over the gun as the player moved (user, 2026-11-27: "like im looking at a 2d image through the gun"); the
            // part-to-gun matrix holds however the whole rig moves after it was taken.
            float4x4 _CamoRel;
            float _CamoUseRel;
            float _CamoSize;      // one tile of the camo, in the root's units (metres)
            float _CamoAlpha;     // how fully it covers (1: all; a little less lets the gun's wear show through)
            float4 _CamoTint;     // colour multiplier
            float4 _CamoSpecTint; // spec map multiplier
            float _CamoShine;     // the final specular's multiplier (0 or unset: 1)
            float _CamoSat;       // the colour's saturation multiplier (0 or unset: 1): a raid's grey light drained them
            float _UseMask;
            float4 _CamoAnim;     // drift x, y (tiles a second), hue turns a second, a second layer's strength
            float4 _CamoOffset;   // the gun's middle in the root's space: the pattern's middle sits there
            // The light probe at the part (PaPProjector: LightProbes.GetInterpolatedProbe), as Unity's seven SH
            // constants: the ambient the camo's own colour takes under it (pass 5)
            float4 _CamoSHAr, _CamoSHAg, _CamoSHAb, _CamoSHBr, _CamoSHBg, _CamoSHBb, _CamoSHC;

            // Glass (user, 2026-11-28: "storm, dr ks prototype, solar, vines should all look like they are within a
            // crystaline gun or glass"): the picture lies under a clear surface, two layers at different depths drifting
            // against each other, a glow inside and lightning running along its bolts; the surface smooth and glossy
            float _CamoGlass;       // 1: glass
            float _CamoDepth;       // how deep the picture lies (tiles)
            float _CamoClock;       // seconds (PaPProjector: the game's time; an offline render sets its own)
            sampler2D _CamoBolt;    // lightning (linear): r how bright, g how far along its bolt, b the bolt's timing
            float4 _CamoBoltColor;  // its colour and strength (a 0: none)
            float4 _CamoBoltArgs;   // surges a second per bolt, bolt tiles per camo tile, depth (tiles), rainbow (0 off, > 0 each bolt its own hue, turning)
            sampler2D _CamoGlow;    // a glow inside (coloured), e.g. the Origins glow
            float4 _CamoGlowColor;  // its multiplier (a 0: none)
            float4 _CamoGlowArgs;   // drift x, y (tiles a second), depth (tiles), glow tiles per camo tile

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 p : TEXCOORD0;
                float3 n : TEXCOORD1;
                float2 uv : TEXCOORD2;
                float3 v : TEXCOORD3;   // from the camera to the point, in the root's space (tiles): the glass's depth
                float3 wv : TEXCOORD4;  // from the camera to the point, in the world: Spandex's world-fixed light
            };

            struct fout
            {
                float4 albedo : SV_Target0;
                float4 spec : SV_Target1;
                float4 normal : SV_Target2;
            };

            v2f vert(appdata v)
            {
                v2f o;
                float4 world = mul(unity_ObjectToWorld, v.vertex);
                o.pos = mul(UNITY_MATRIX_VP, world);
                float3 rp = _CamoUseRel > 0.5 ? mul(_CamoRel, v.vertex).xyz : mul(_CamoRoot, world).xyz;
                o.p = (rp - _CamoOffset.xyz) / max(_CamoSize, 0.001);
                o.n = _CamoUseRel > 0.5 ? mul((float3x3)_CamoRel, v.normal) : mul((float3x3)_CamoRoot, UnityObjectToWorldNormal(v.normal));
                o.uv = v.uv;
                // The camera in the gun's space through the part's own matrix as drawn (world -> part -> gun): the gun's
                // matrix taken before the game moved the hands made the glass's depth slide as the view turned
                float3 cam = _CamoUseRel > 0.5 ? mul(_CamoRel, mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1))).xyz
                    : mul(_CamoRoot, float4(_WorldSpaceCameraPos, 1)).xyz;
                o.v = (rp - cam) / max(_CamoSize, 0.001);
                o.wv = world.xyz - _WorldSpaceCameraPos;
                return o;
            }

            float4 tri(sampler2D tex, float3 p, float3 w)
            {
                return tex2D(tex, p.zy) * w.x + tex2D(tex, p.xz) * w.y + tex2D(tex, p.xy) * w.z;
            }

            // Colour turned round the hue wheel (about the grey axis)
            float3 hueTurn(float3 c, float a)
            {
                const float3 k = float3(0.57735, 0.57735, 0.57735);
                float ca = cos(a);
                return c * ca + cross(k, c) * sin(a) + k * dot(k, c) * (1 - ca);
            }

            // The triplanar weights and the pattern's position (the picture's middle on the gun's middle: a one-picture
            // camo, Sunshine or Lavalamp, sits centred on it)
            void place(v2f i, out float3 n, out float3 w, out float3 p)
            {
                n = normalize(i.n);
                w = pow(abs(n), 4);
                w /= max(w.x + w.y + w.z, 0.0001);
                p = i.p + 0.5;
            }

            float cover(v2f i)
            {
                float m = _UseMask > 0.5 ? tex2D(_CamoMask, i.uv).r : 1;
                return saturate(_CamoAlpha * m);
            }

            // The gun's own geometric normal back to the world (root -> part -> world, as the relief's)
            float3 worldNormal(float3 rn)
            {
                return _CamoUseRel > 0.5 ? normalize(UnityObjectToWorldNormal(mul(rn, (float3x3)_CamoRel))) : normalize(mul(rn, (float3x3)_CamoRoot));
            }

            // The camo's relief (its normal map), triplanar, "whiteout" blend, in the gun root's space (Ben Golus' method)
            float3 reliefNormal(float3 n, float3 w, float3 p)
            {
                float3 tx = tex2D(_CamoNormal, p.zy).rgb * 2 - 1;
                float3 ty = tex2D(_CamoNormal, p.xz).rgb * 2 - 1;
                float3 tz = tex2D(_CamoNormal, p.xy).rgb * 2 - 1;
                tx = float3(tx.xy + n.zy, abs(tx.z) * n.x);
                ty = float3(ty.xy + n.xz, abs(ty.z) * n.y);
                tz = float3(tz.xy + n.xy, abs(tz.z) * n.z);
                return normalize(tx.zyx * w.x + ty.xzy * w.y + tz.xyz * w.z);
            }

            // The glass's picture (its two layers inside, tinted), as pass 0 writes it; sn its cut surface's normal
            float3 glassBody(v2f i, float3 n, float3 w, float3 p, out float3 sn)
            {
                float t = _CamoClock;
                float3 V = normalize(i.v);
                float3 drift = float3(_CamoAnim.x, _CamoAnim.y, _CamoAnim.x * 0.7) * t;
                // A cut surface (the camo's relief, when it has one: Dr. K's Prototype's facets, Spandex's knit; user
                // 2026-11-28 "not much of a crystal look"): each facet catches the light its own way and bends the picture
                // under it a little, as cut crystal does
                float3 bend = 0;
                sn = n;
                if (_CamoNormalStrength > 0)
                {
                    sn = normalize(lerp(n, reliefNormal(n, w, p), saturate(_CamoNormalStrength)));
                    bend = (sn - n) * _CamoDepth * 4;
                }
                // Two layers inside: one at the glass's depth, a bigger one deeper, drifting the other way
                float4 c1 = tri(_CamoTex, p + V * _CamoDepth + bend + drift, w);
                float4 c2 = tri(_CamoTex, p * 0.77 + V * _CamoDepth * 2.1 + bend * 1.6 - drift * 1.35 + 0.37, w);
                float3 body = _CamoAnim.w > 0 ? max(c1.rgb, c2.rgb * _CamoAnim.w) : c1.rgb * 0.62 + c2.rgb * 0.5;
                if (_CamoAnim.z != 0)
                    body = saturate(hueTurn(body, t * _CamoAnim.z * 6.2831853));
                body *= _CamoTint.rgb * 0.85;
                if (_CamoSat > 0)
                    body = saturate(lerp(dot(body, float3(0.299, 0.587, 0.114)), body, _CamoSat));
                return body;
            }

            fout fragGlass(v2f i, float3 n, float3 w, float3 p)
            {
                float3 sn;
                float3 body = glassBody(i, n, w, p, sn);
                float a = cover(i);
                fout o;
                o.albedo = float4(body, a);
                // A clear coat: a little specular, a smooth surface (its own normal, not the gun's scratches)
                o.spec = float4(_CamoSpecTint.rgb * 0.6, a);
                o.normal = float4(worldNormal(sn) * 0.5 + 0.5, a * 0.9);
                return o;
            }

            // The lightning: each bolt surges from its start to its end (g), flashes whole, fades, at its own moment (b).
            // A negative rate: glitter instead (Spandex, user 2026-11-28: "make the glittery affect ... happen when moving
            // the gun around like certain light catches the glitter"): each speck (r) a tiny mirror tilted its own way
            // (from its b), lit only while it faces back at the camera, a light by the eye: turning the gun swaps which
            // specks shine. -rate is how sharp (a few hundred: a few degrees of turn)
            float3 bolts(float3 p, float3 n, float3 w, float3 V, float3 WV, float t)
            {
                if (_CamoBoltColor.a <= 0)
                    return 0;
                float3 bp = (p + V * _CamoBoltArgs.z) * _CamoBoltArgs.y;
                // The face the gun mostly shows here (blending three faces' timings would garble them)
                float2 uv = w.x >= w.y && w.x >= w.z ? bp.zy : (w.y >= w.z ? bp.xz : bp.xy);
                // Glitter reads its specks unfiltered (the full-size map): filtered, a small far gun (a teammate's) averaged
                // each speck into the ground round it and none ever caught the light (user, 2026-11-29); unfiltered, far off
                // they twinkle as single pixels, as real glitter does
                float4 e = _CamoBoltArgs.x < 0 ? tex2Dlod(_CamoBolt, float4(uv, 0, 0)) : tex2D(_CamoBolt, uv);
                if (e.r < 0.004)
                    return 0;
                if (_CamoBoltArgs.x < 0)
                {
                    float h1 = e.b, h2 = frac(e.b * 37.31 + 0.17);
                    float3 t1 = normalize(cross(n, abs(n.z) < 0.9 ? float3(0, 0, 1) : float3(1, 0, 0)));
                    float3 t2 = cross(n, t1);
                    float ang = h1 * 6.2831853;
                    // Each speck's mirror faces anywhere over the half of the sky above the surface (evenly: its lean from
                    // the surface up, h2, 0..1). They only leaned 10-40 degrees before: held in first person the gun is
                    // seen nearly side-on, no speck could face back at the camera and none ever caught the light (user,
                    // 2026-11-29: "im not really seeing the sparkle on spandex from first person at all"). Now about the
                    // same few in every hundred catch it from any angle, and turning the gun swaps which
                    float up = h2, flat = sqrt(saturate(1 - up * up));
                    float3 ns = normalize(n * up + (t1 * cos(ang) + t2 * sin(ang)) * flat);
                    // Only the specks that catch the light flash, none glow on their own: below a quarter of its peak a speck
                    // is dark, above it bright (user, 2026-11-29: "dont make the spandex skin have forced flashing dots only
                    // light catching ones"; the twinkle over time that pulsed every speck held still is gone)
                    float glint = pow(saturate(dot(ns, -V)), -_CamoBoltArgs.x);
                    // And a light fixed in the world, high up (a lamp overhead): looking round in first person turns the
                    // gun with the view, so the light by the eye never moved against it and the specks only changed on
                    // inspect (user, 2026-12-07: "the spandex camo doesnt twinkle as i look around only if i move the gun
                    // around"). Against a world light, turning the view turns every speck's mirror and swaps which catch it
                    float3 nw = worldNormal(ns);
                    float3 H = normalize(normalize(float3(0.25, 1, 0.35)) - normalize(WV));
                    glint = max(glint, pow(saturate(dot(nw, H)), -_CamoBoltArgs.x));
                    glint = saturate((glint - 0.25) / 0.75) * 1.6;
                    return e.r * glint * _CamoBoltColor.rgb * _CamoBoltColor.a * 2;
                }
                // Each tile of bolts on its own clock too, so the same bolt doesn't fire everywhere at once. Its pace from
                // the tile alone: from the bolt's timing (b), filtered at a bolt's edge or on a small far gun, every pixel
                // ran at its own rate and drifted apart over the minutes, so the outlines lit at random all the time
                // (user, 2026-11-28: "i can see the outlines of where they will happen"). b only offsets its moment now
                float h = frac(sin(dot(floor(uv), float2(12.9898, 78.233))) * 43758.5453);
                float rate = _CamoBoltArgs.x * (0.7 + 0.6 * frac(h * 91.7));
                float ph = frac(t * rate + e.b + h);
                const float grow = 0.09, hold = 0.045, fade = 0.12;
                float k = 0;
                if (ph < grow)
                {
                    float front = ph / grow;
                    k = step(e.g, front) * (0.5 + 1.0 * smoothstep(front - 0.15, front, e.g));
                }
                else if (ph < grow + hold)
                    k = 1.5;
                else if (ph < grow + hold + fade)
                    k = 1 - (ph - grow - hold) / fade;
                k *= 0.8 + 0.2 * sin(t * 73 + e.b * 50);
                // Rainbow (Prism, user 2026-11-29: "prism should have multi coloured lightning in it"): each bolt its own
                // hue (its tile and its moment), all turning slowly round the wheel; as bright as the bolt colour's
                // strongest channel
                if (_CamoBoltArgs.w > 0)
                {
                    float hue = frac(h * 7.31 + e.b * 3.17 + t * 0.07 * _CamoBoltArgs.w);
                    float3 rainbow = saturate(abs(frac(hue + float3(0, 0.6666667, 0.3333333)) * 6 - 3) - 1);
                    float amp = max(_CamoBoltColor.r, max(_CamoBoltColor.g, _CamoBoltColor.b));
                    return e.r * k * lerp(float3(0.25, 0.25, 0.25), float3(1, 1, 1), rainbow) * amp * _CamoBoltColor.a;
                }
                return e.r * k * _CamoBoltColor.rgb * _CamoBoltColor.a;
            }

            // Pass 3, into the light buffer: the glow inside, the lightning, a faint rim where the glass turns away
            float4 fragEmit(v2f i) : SV_Target
            {
                if (_CamoGlass < 0.5)
                    return 0;
                float3 n, w, p;
                place(i, n, w, p);
                float t = _CamoClock;
                float3 V = normalize(i.v);
                float3 e = 0;
                if (_CamoGlowColor.a > 0)
                {
                    float3 gp = (p + V * _CamoGlowArgs.z) * _CamoGlowArgs.w + float3(_CamoGlowArgs.x, _CamoGlowArgs.y, _CamoGlowArgs.x * 0.7) * t;
                    e += tri(_CamoGlow, gp, w).rgb * _CamoGlowColor.rgb * _CamoGlowColor.a;
                }
                e += bolts(p, n, w, V, i.wv, t);
                float rim = pow(1 - saturate(abs(dot(n, V))), 4);
                e += rim * 0.035;
                // Never far past white: the game's bloom smeared brighter flashes into a blinding blur round them (user,
                // 2026-11-28: "lightning flashes ... have like blur around them or like blinding flashes")
                e = min(e, 1.25);
                return float4(e * cover(i), 0);
            }

            // Pass 4: the same light for a camera without HDR, whose light buffer holds 2^-light: multiplied in as 2^-e
            float4 fragEmitLdr(v2f i) : SV_Target
            {
                return float4(exp2(-fragEmit(i).rgb), 1);
            }

            // The camo's colour (after its metal's darkening) and specular, as pass 0 writes them
            float3 camoColour(float3 w, float3 p, out float3 spec)
            {
                float t = _Time.y;
                float3 drift = float3(_CamoAnim.x, _CamoAnim.y, _CamoAnim.x * 0.7) * t;
                float4 c = tri(_CamoTex, p + drift, w);
                // A second, finer layer drifting the other way (stars at another depth): the brighter of the two
                if (_CamoAnim.w > 0)
                    c.rgb = max(c.rgb, tri(_CamoTex, p * 1.7 - drift * 1.6 + 0.29, w).rgb * _CamoAnim.w);
                if (_CamoAnim.z != 0)
                    c.rgb = saturate(hueTurn(c.rgb, t * _CamoAnim.z * 6.2831853));
                c *= _CamoTint;
                if (_CamoSat > 0)
                    c.rgb = saturate(lerp(dot(c.rgb, float3(0.299, 0.587, 0.114)), c.rgb, _CamoSat));
                float s = tri(_CamoSpec, p, w).r;
                spec = s * _CamoSpecTint.rgb;
                if (_CamoGlossStrength > 0)
                {
                    // Metal (the surface map's g): its colour goes into the specular, the diffuse darkens (not to black:
                    // the raid's reflections are dim, a fully black diffuse read as a black gun)
                    float metal = tri(_CamoGloss, p, w).g * _CamoGlossStrength;
                    spec = lerp(spec, c.rgb * (0.55 + 0.45 * s), metal);
                    c.rgb *= 1 - 0.6 * metal;
                }
                return c.rgb;
            }

            fout frag(v2f i)
            {
                float3 n, w, p;
                place(i, n, w, p);
                if (_CamoGlass > 0.5)
                    return fragGlass(i, n, w, p);
                float3 spec;
                float4 c = float4(camoColour(w, p, spec), 1);
                float a = cover(i);
                fout o;
                o.albedo = float4(c.rgb, a);
                // Shine (PaPApi.SetCamoRaidLook: in a raid's dull light Etching's gold and Patricks' coins read matte)
                o.spec = float4(saturate(spec * (_CamoShine > 0 ? _CamoShine : 1)), a);
                o.normal = float4(0.5, 0.5, 1, 0);
                if (_CamoNormalStrength > 0)
                {
                    // Triplanar normal map in the gun root's space, then to the world with the transpose of world->root
                    // (how normals go back)
                    float3 rn = reliefNormal(n, w, p);
                    // root -> part (transpose of part -> root) -> world, on the part path
                    float3 wn = _CamoUseRel > 0.5 ? normalize(UnityObjectToWorldNormal(mul(rn, (float3x3)_CamoRel)))
                        : normalize(mul(rn, (float3x3)_CamoRoot));
                    o.normal = float4(wn * 0.5 + 0.5, saturate(a * _CamoNormalStrength));
                }
                return o;
            }

            // The probe's ambient in a direction (ShadeSH9's sum), to the game's gamma as its shaders write it
            float3 camoAmbient(float3 wn)
            {
                float4 n4 = float4(wn, 1);
                float3 res = float3(dot(_CamoSHAr, n4), dot(_CamoSHAg, n4), dot(_CamoSHAb, n4));
                float4 vB = wn.xyzz * wn.yzzx;
                res += float3(dot(_CamoSHBr, vB), dot(_CamoSHBg, vB), dot(_CamoSHBb, vB));
                res += _CamoSHC.rgb * (wn.x * wn.x - wn.y * wn.y);
                res = max(res, 0);
                return max(1.055 * pow(res, 0.416667) - 0.055, 0);
            }

            // Pass 5, into the light buffer before the lighting: the gun's own share of it (the ambient and emission its
            // G-buffer pass already wrote from its own colour) swapped under the camo, by the coverage, for the camo's
            // colour in the same probe light, so the lighting shows the camo and not the gun beneath it (user, 2026-12-07:
            // "aug and deagle are more examples, you can see the top layering of the deagle"). Only taking the gun's
            // away left a camo with no ambient at all: pitch black away from the lamps (user, 2026-12-07: "some other
            // camos now look pitch black")
            // Glass too (user, 2026-12-07: "the glass camos ... still have this whiteness to them"): skipped, the gun's
            // own pale steel ambient stayed under the see-through picture and washed it white on the M16, M1911, MP5
            // (the MP7's black polymer added little, so it looked right)
            float4 fragShade(v2f i) : SV_Target
            {
                float3 n, w, p;
                place(i, n, w, p);
                float3 spec, sn;
                float3 c = _CamoGlass > 0.5 ? glassBody(i, n, w, p, sn) : camoColour(w, p, spec);
                float a = cover(i);
                return float4(c * camoAmbient(worldNormal(n)) * a, a);
            }

            // The smoothness (GBuffer1's alpha) can't blend on the colour pass (its alpha is the coverage), so two passes
            // write only it: the first scales the gun's own by (1 - k), the second adds k * the camo's: a lerp by k
            float4 fragKeep(v2f i) : SV_Target1
            {
                float3 n, w, p;
                place(i, n, w, p);
                return float4(0, 0, 0, saturate(cover(i) * _CamoGlossStrength));
            }

            float4 fragGloss(v2f i) : SV_Target1
            {
                float3 n, w, p;
                place(i, n, w, p);
                float k = saturate(cover(i) * _CamoGlossStrength);
                return float4(0, 0, 0, k * tri(_CamoGloss, p, w).r);
            }
        ENDCG

        Pass
        {
            ZWrite Off
            ZTest LEqual
            Cull Back
            Offset -1, -1
            // GBuffer0: albedo (rgb; occlusion in a stays the gun's). GBuffer1: specular colour (rgb; smoothness stays)
            Blend 0 SrcAlpha OneMinusSrcAlpha
            ColorMask RGB 0
            Blend 1 SrcAlpha OneMinusSrcAlpha
            ColorMask RGB 1
            // GBuffer2: the world normal, only where a camo brings a normal map (engraved relief: Etching); else alpha 0
            // leaves the gun's own
            Blend 2 SrcAlpha OneMinusSrcAlpha
            ColorMask RGB 2

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            ENDCG
        }

        // Pass 1: the gun's smoothness scaled by (1 - k), only where a camo brings a surface map
        Pass
        {
            ZWrite Off
            ZTest LEqual
            Cull Back
            Offset -1, -1
            ColorMask 0 0
            Blend 1 Zero OneMinusSrcAlpha
            ColorMask A 1
            ColorMask 0 2

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragKeep
            #pragma target 3.0
            ENDCG
        }

        // Pass 2: plus k * the camo's smoothness
        Pass
        {
            ZWrite Off
            ZTest LEqual
            Cull Back
            Offset -1, -1
            ColorMask 0 0
            Blend 1 One One
            ColorMask A 1
            ColorMask 0 2

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragGloss
            #pragma target 3.0
            ENDCG
        }

        // Pass 3: glass only, added into the light buffer just after the lighting (PaPProjector's second buffer, an HDR
        // camera): its glow and lightning
        Pass
        {
            ZWrite Off
            ZTest LEqual
            Cull Back
            Offset -1, -1
            Blend One One
            ColorMask RGB

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragEmit
            #pragma target 3.0
            ENDCG
        }

        // Pass 4: the same for a light buffer holding 2^-light (multiplied in). Not used: tested offline without HDR, the
        // buffer just after the lighting was plain light too (this turned the bolts dark), so pass 3 serves both
        Pass
        {
            ZWrite Off
            ZTest LEqual
            Cull Back
            Offset -1, -1
            Blend DstColor Zero
            ColorMask RGB

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragEmitLdr
            #pragma target 3.0
            ENDCG
        }

        // Pass 5: the light buffer's ambient swapped under the camo for the camo's own (HDR cameras: PaPProjector draws
        // it just after pass 0)
        Pass
        {
            ZWrite Off
            ZTest LEqual
            Cull Back
            Offset -1, -1
            Blend One OneMinusSrcAlpha
            ColorMask RGB

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragShade
            #pragma target 3.0
            ENDCG
        }
    }
}
