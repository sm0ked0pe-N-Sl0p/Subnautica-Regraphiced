// Regraphiced screen passes. Order each frame:
//   before reflections and lighting          : Surface, Ambient
//   sun light, before its screen-space mask : SunShafts (cascade constants are only valid there)
//   before opaque image effects             : Depth, Capture, [GIVolume.compute], Trace, Temporal, Blur x3, Apply,
//                                             Reflect, ReflectTemporal, ReflectApply, Living
//   after the game's water fog              : Lamps, ShaftBlur
//   end of opaque image effects            : Clouds, Sky
//   around the game's post stack            : Mood, SeaHaze, Add (shafts), Exposure, Grade
Shader "Hidden/Regraphiced/GI"
{
    Properties { _MainTex ("", 2D) = "black" {} }
    CGINCLUDE
    #pragma target 5.0
    #include "UnityCG.cginc"

    sampler2D_float _CameraDepthTexture;
    sampler2D _CameraGBufferTexture0, _CameraGBufferTexture2;
    sampler2D_half _CameraMotionVectorsTexture;
    sampler2D _MainTex;
    float4 _MainTex_TexelSize;
    sampler2D_float _RgDepth;     // linear eye depth with mips; sky = 5000
    sampler2D _RgScene;           // lit opaque colour before fog, half res with mips
    sampler2D _RgTrace, _RgHist, _RgIn, _RgGlow, _RgFogged, _RgExposure;
    sampler2D_float _RgHistMeta;  // x = view depth, y = accumulated frames
    float4 _RgSize;               // GI buffer w, h, 1/w, 1/h
    float4 _RgProj;               // P00, P11, P02, P12 of the (jittered) projection
    float4x4 _RgCamToWorld, _RgWorldToCam, _RgPrevVP, _RgPrevView;
    float4 _RgParams;             // GI radius (m), thickness (m), GI intensity, AO power
    float4 _RgParams2;            // AO radius (m), AO strength, probe intensity
    float4 _RgWater;              // extinction per metre (rgb), 1 if the camera is in water
    float4 _RgScatter;            // scattering per metre (rgb)
    float _RgFrame, _RgStep, _RgReset, _RgMaxHist, _RgDebug;

    sampler3D _RgProbeR, _RgProbeG, _RgProbeB;
    float4 _RgProbeOrigin;        // volume centre (world)
    float4 _RgProbeSize;          // volume extent (m), xyz

    #define STEPS 10
    #define SKY 4000.0

    struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };

    v2f vert(uint id : SV_VertexID)
    {
        v2f o;
        o.uv = float2((id << 1) & 2, id & 2);
        o.pos = float4(o.uv.x * 2 - 1, 1 - o.uv.y * 2, 0, 1);
        return o;
    }

    float EyeRaw(float2 uv)
    {
        float raw = tex2Dlod(_CameraDepthTexture, float4(uv, 0, 0)).r;
    #if UNITY_REVERSED_Z
        return raw <= 0 ? 5000 : LinearEyeDepth(raw);
    #else
        return raw >= 1 ? 5000 : LinearEyeDepth(raw);
    #endif
    }
    float Eye(float2 uv, float mip) { return tex2Dlod(_RgDepth, float4(uv, 0, mip)).r; }
    // GL-style view space: camera looks down -z.
    float3 ViewPos(float2 uv, float eye) { return float3((uv * 2 - 1 + _RgProj.zw) * eye / _RgProj.xy, -eye); }
    float3 World(float3 view) { return mul(_RgCamToWorld, float4(view, 1)).xyz; }
    float3 WorldNormal(float2 uv) { return normalize(tex2Dlod(_CameraGBufferTexture2, float4(uv, 0, 0)).xyz * 2 - 1); }
    float IGN(float2 p) { return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715)))); }
    float Lum(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }
    float3 Absorb(float d) { return exp(-_RgWater.rgb * d * _RgWater.w); }

    float4 DepthPass(v2f i) : SV_Target { return EyeRaw(i.uv); }

    float4 Capture(v2f i) : SV_Target
    {
        float3 c = tex2Dlod(_RgIn, float4(i.uv, 0, 0)).rgb;
        // Fire and other bright transparents never reach this buffer, so take what they added last frame.
        float eye = EyeRaw(i.uv);
        if (eye < SKY)
        {
            float4 p = mul(_RgPrevVP, float4(World(ViewPos(i.uv, eye)), 1));
            float2 puv = p.xy / p.w * 0.5 + 0.5;
            if (all(puv == saturate(puv)))
            {
                float3 add = tex2Dlod(_RgGlow, float4(puv, 0, 0)).rgb - tex2Dlod(_RgFogged, float4(puv, 0, 0)).rgb;
                c += max(add - 0.4, 0) * (1 - _RgReset);
            }
        }
        return float4(c == c ? clamp(c, 0, 16) : 0, 1);
    }

    float3 Probes(float3 world, float3 n)
    {
        float3 rel = abs(world - _RgProbeOrigin.xyz) / (_RgProbeSize.xyz * 0.5);
        float fade = saturate((0.9 - max(rel.x, max(rel.y, rel.z))) * 6);
        if (fade <= 0) return 0;
        float4 uvw = float4((world + n) / _RgProbeSize.xyz, 0);   // wrapped addressing; offset limits leaks
        float4 r = tex3Dlod(_RgProbeR, uvw), g = tex3Dlod(_RgProbeG, uvw), b = tex3Dlod(_RgProbeB, uvw);
        float4 d = float4(2 * n, 1);
        return max(float3(dot(r, d), dot(g, d), dot(b, d)), 0) * fade;
    }

    // AO + one-bounce GI using visibility bitmasks (Therrien et al. 2023, "SSILVB").
    float4 Trace(v2f i) : SV_Target
    {
        float eye = Eye(i.uv, 0);
        if (eye > SKY) return float4(0, 0, 0, 1);
        float3 P0 = ViewPos(i.uv, eye);
        float3 P = P0 * 0.998;                   // small pull toward the camera avoids self-occlusion
        float3 Nw = WorldNormal(i.uv);
        float3 N = normalize(mul((float3x3)_RgWorldToCam, Nw));
        float3 V = -normalize(P);

        float f = fmod(_RgFrame, 64);
        float n1 = IGN(i.pos.xy + 5.588238 * f);
        float n2 = frac(IGN(i.pos.yx + 17.0) + f * 0.61803399);

        // World radius projected to uv, capped so close-up geometry doesn't sample the whole screen.
        float rv = min(_RgParams.x * _RgProj.y * 0.5 / eye, 0.35);
        float aspect = _RgSize.x * _RgSize.w;

        float3 gi = 0;
        float phi = n1 * UNITY_PI;
        float3 dir = float3(cos(phi), sin(phi), 0);
        float3 axis = normalize(cross(dir, V));
        float3 ortho = dir - V * dot(dir, V);
        float3 projN = N - axis * dot(N, axis);
        float len = max(length(projN), 1e-4);
        float n = sign(dot(ortho, projN)) * acos(clamp(dot(projN, V) / len, -1, 1));

        uint occ = 0, occAo = 0;
        for (int side = -1; side <= 1; side += 2)
        for (int j = 0; j < STEPS; j++)
        {
            float t = (j + n2) / STEPS;
            t = t * t * rv + 1.5 * _RgSize.w;
            float2 suv = i.uv + side * dir.xy * float2(t / aspect, t);
            if (any(suv != saturate(suv))) break;
            float mip = clamp(log2(t * _RgSize.y) - 3.3, 0, 5);
            float seye = Eye(suv, mip);
            if (seye > SKY) continue;
            float3 d = ViewPos(suv, seye) - P;
            float dist = length(d);
            float3 L = d / dist;
            // Thickness grows with distance so sparse far samples leave no gaps between them.
            float2 h = float2(dot(L, V), dot(normalize(d - V * (_RgParams.y + 0.5 * dist)), V));
            h = acos(clamp(h, -1, 1));
            // Signed angle in the slice, remapped so the hemisphere around the normal spans 0..1.
            h = saturate((side * -h + n + UNITY_HALF_PI) / UNITY_PI);
            h = side > 0 ? h.yx : h.xy;
            // Occluders fade out toward the radius so its edge is never visible.
            float fade = saturate(4 - 4 * dist / _RgParams.x);
            float fadeAo = saturate(1.5 - 1.5 * dist / _RgParams2.x);
            uint a = (uint)round(h.x * 32), b = (uint)round(h.y * 32);
            uint cnt = b > a ? b - a : 0;
            uint bits = cnt == 0 ? 0 : ((0xFFFFFFFFu >> (32 - cnt)) << min(a, 31));
            if (fadeAo > n2 * 0.999) occAo |= bits;
            uint fresh = bits & ~occ;
            if (fresh == 0 || fade <= 0) continue;
            float nl = saturate(dot(N, L));
            if (nl > 0)
            {
                float3 sn = mul((float3x3)_RgWorldToCam, WorldNormal(suv));
                float w = countbits(fresh) / 32.0 * fade * nl * saturate(dot(sn, -L) * 2 + 0.2);
                if (w > 0) gi += min(tex2Dlod(_RgScene, float4(suv, 0, clamp(mip - 0.5, 0, 4))).rgb, 8) * Absorb(dist) * w;
            }
            // Partly faded samples claim their sectors stochastically; the denoiser averages it out.
            if (fade > n2 * 0.999) occ |= fresh;
        }
        gi *= UNITY_HALF_PI;
        // Directions the screen can't answer fall through to the world-space probes.
        gi += Probes(World(P0), Nw) * (1 - countbits(occ) / 32.0) * _RgParams2.z;
        return float4(gi == gi ? gi : 0, 1 - countbits(occAo) / 32.0);
    }

    struct TOut { float4 col : SV_Target0; float2 meta : SV_Target1; };

    TOut Temporal(v2f i)
    {
        TOut o;
        float4 cur = tex2Dlod(_RgTrace, float4(i.uv, 0, 0));
        float eye = Eye(i.uv, 0);
        if (eye > SKY) { o.col = float4(0, 0, 0, 1); o.meta = 0; return o; }

        float4 m1 = 0, m2 = 0;
        for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            float4 c = tex2Dlod(_RgTrace, float4(i.uv + float2(x, y) * 2 * _RgSize.zw, 0, 0));
            m1 += c; m2 += c * c;
        }
        m1 /= 9; m2 /= 9;
        float4 sd = sqrt(max(m2 - m1 * m1, 0));

        float2 vel = tex2Dlod(_CameraMotionVectorsTexture, float4(i.uv, 0, 0)).xy;
        float2 puv = i.uv - vel;
        float3 world = World(ViewPos(i.uv, eye));
        float expect = -mul(_RgPrevView, float4(world, 1)).z;
        float2 meta = tex2Dlod(_RgHistMeta, float4(puv, 0, 0)).xy;
        bool ok = _RgReset < 0.5 && all(puv == saturate(puv)) && abs(meta.x - expect) < 0.05 * expect + 0.02;
        float count = ok ? min(meta.y + 1, _RgMaxHist) : 1;
        float4 h = tex2Dlod(_RgHist, float4(puv, 0, 0));
        // Wide clamp: rejects stale light but keeps the converged average.
        h = clamp(h, m1 - 2 * sd - 0.01, m1 + 2 * sd + 0.01);
        o.col = ok ? lerp(h, cur, 1 / count) : cur;
        o.meta = float2(eye, count);
        return o;
    }

    // Edge-aware a-trous blur. The last pass writes full resolution, which makes it the upsampler too.
    float4 Blur(v2f i) : SV_Target
    {
        float eye = EyeRaw(i.uv);
        float4 c0 = tex2Dlod(_RgIn, float4(i.uv, 0, 0));
        if (eye > SKY) return c0;
        float3 P = ViewPos(i.uv, eye);
        float3 N = WorldNormal(i.uv), Nv = mul((float3x3)_RgWorldToCam, N);
        float k = 60 / (eye + 0.5);
        float4 sum = 0; float wsum = 1e-4;
        for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            float2 uv = i.uv + float2(x, y) * _RgStep * _RgSize.zw;
            float e = Eye(uv, 0);
            float plane = abs(dot(ViewPos(uv, e) - P, Nv));
            float w = (2 - abs(x)) * (2 - abs(y)) * exp(-plane * k) * pow(saturate(dot(N, WorldNormal(uv))), 16);
            sum += tex2Dlod(_RgIn, float4(uv, 0, 0)) * w; wsum += w;
        }
        return wsum > 0.01 ? sum / wsum : c0;
    }

    // ---- Light shafts -------------------------------------------------------------------------
    UNITY_DECLARE_SHADOWMAP(_RgSunShadow);
    float4x4 _RgWorldToSun;
    float4 _RgSunColor, _RgSunDir;   // dir.w = cookie scale
    sampler2D _RgCookie;             // caustics; averages 0.14
    sampler3D _RgNoise;
    float _RgTime;
    float4 _RgBeam;                  // drift so far, contrast, share of the game's lively pattern
    float4 _RgShaft;                 // sun strength, lamp strength, max distance, -
    #define MAX_LAMPS 8
    float4 _RgLampPos[MAX_LAMPS];    // xyz, range
    float4 _RgLampColor[MAX_LAMPS];  // rgb, cos(outer) or -2 for point lights
    float4 _RgLampDir[MAX_LAMPS];    // xyz, 1 / (cos(inner) - cos(outer))
    int _RgLampCount;
    // Shadow maps of the lamps nearest the player, as distance along the lamp's axis.
    UNITY_DECLARE_TEX2DARRAY(_RgLampMaps);
    float4 _RgLampShadow[MAX_LAMPS]; // map index or -1, 1 / tan(half angle)
    float4x4 _RgLampSpace[MAX_LAMPS];
    float4 _RgLampPlanes;            // near, far of the lamp being copied

    float LampVisible(int l, float3 w)
    {
        if (_RgLampShadow[l].x < 0) return 1;
        float3 p = mul(_RgLampSpace[l], float4(w, 1)).xyz;
        float2 uv = p.xy / max(p.z, 0.01) * _RgLampShadow[l].y * 0.5 + 0.5;
        if (p.z < 0.1 || any(uv != saturate(uv))) return 1;
        return UNITY_SAMPLE_TEX2DARRAY_LOD(_RgLampMaps, float3(uv, _RgLampShadow[l].x), 0).r > p.z - 0.15;
    }

    float4 LampMap(v2f i) : SV_Target
    {
        float n = _RgLampPlanes.x, f = _RgLampPlanes.y, raw = tex2Dlod(_RgIn, float4(i.uv, 0, 0)).r;
    #if !UNITY_REVERSED_Z
        raw = 1 - raw;
    #endif
        return n * f / (raw * (f - n) + n);
    }

    float Phase(float c) { const float g = 0.6; return (1 - g * g) / (12.566 * pow(1 + g * g - 2 * g * c, 1.5)); }

    float SunVisible(float3 w)
    {
        float3 d0 = w - unity_ShadowSplitSpheres[0].xyz, d1 = w - unity_ShadowSplitSpheres[1].xyz,
               d2 = w - unity_ShadowSplitSpheres[2].xyz, d3 = w - unity_ShadowSplitSpheres[3].xyz;
        float4 c = float4(dot(d0, d0), dot(d1, d1), dot(d2, d2), dot(d3, d3)) < unity_ShadowSplitSqRadii;
        c.yzw = saturate(c.yzw - c.xyz);
        if (dot(c, 1) < 0.5) return 1;
        float4 p = float4(w, 1);
        float3 s = mul(unity_WorldToShadow[0], p).xyz * c.x + mul(unity_WorldToShadow[1], p).xyz * c.y
                 + mul(unity_WorldToShadow[2], p).xyz * c.z + mul(unity_WorldToShadow[3], p).xyz * c.w;
    #if UNITY_REVERSED_Z
        s.z += 1 - dot(c, 1);
    #endif
        return _RgSunShadow.SampleCmpLevelZero(sampler_RgSunShadow, s.xy, s.z);
    }

    // How much the clouds block the sun, as a map of the sea around the camera.
    sampler2D _RgCloudShade;
    float4 _RgShadeAt;               // centre x and z, half size, strength (0 = off)
    float4 _RgShadeSun;              // direction the map was made for
    float CloudBlock(float3 w)
    {
        float2 q = (w.xz - _RgShadeSun.xz / _RgShadeSun.y * w.y - _RgShadeAt.xy) / _RgShadeAt.z;
        return tex2Dlod(_RgCloudShade, float4(q * 0.5 + 0.5, 0, 1.6)).r * smoothstep(1, 0.8, max(abs(q.x), abs(q.y)));
    }
    float CloudShade(float3 w) { return _RgShadeAt.w > 0 ? CloudBlock(w) * _RgShadeAt.w : 0; }

    float3 CausticTex(float3 w, float mip)
    {
        return tex2Dlod(_RgCookie, float4(mul(_RgWorldToSun, float4(w, 1)).xy * _RgSunDir.w + 0.5, 0, mip)).rgb / 0.14;
    }

    // Broad beams that drift slowly. The game's caustic pattern flickers far too fast for shafts metres wide.
    float3 Beam(float3 w)
    {
        float2 q = mul(_RgWorldToSun, float4(w, 1)).xy + _RgBeam.x * float2(0.35, 0.2);
        float n = tex3Dlod(_RgNoise, float4(q / 38, _RgBeam.x * 0.012, 0)).g * 0.65 + tex3Dlod(_RgNoise, float4(q.yx / 17, _RgBeam.x * 0.02, 0)).g * 0.35;
        float3 beam = lerp(0.5, smoothstep(0.42, 0.62, n) * 2.2, _RgBeam.y);
        if (_RgBeam.z > 0) beam = lerp(beam, lerp(0.35, max(CausticTex(w, 2) - 1.8, 0) * 2, _RgBeam.y), _RgBeam.z);
        return beam;
    }

    float4 SunShafts(v2f i) : SV_Target
    {
        float eye = min(EyeRaw(i.uv), 200);
        float3 view = ViewPos(i.uv, eye);
        float dist = length(view), maxd = min(dist, _RgShaft.z);
        float3 o = World(0), rd = normalize(World(view) - o);
        const int N = 32;
        float jitter = IGN(i.pos.xy + 5.588238 * fmod(_RgFrame, 64));
        float phase = Phase(dot(rd, -_RgSunDir.xyz)) + 0.02;
        float3 sum = 0;
        for (int s = 0; s < N; s++)
        {
            float t = (s + jitter) / N; t *= t;
            float dt = 2 * (s + jitter) / (N * N) * maxd;
            float3 w = o + rd * t * maxd;
            if (w.y > 0) continue;
            float3 beam = Beam(w);
            if (any(beam > 0)) sum += beam * (1 - 0.75 * CloudShade(w)) * SunVisible(w) * Absorb(t * maxd - w.y / max(-_RgSunDir.y, 0.2)) * dt;
        }
        float3 hit = World(view);
        float reach = eye < 150 && hit.y < 0 ? SunVisible(hit + WorldNormal(i.uv) * (0.05 + eye * 0.004)) * (1 - CloudShade(hit)) : 0;
        return float4(sum * phase * _RgSunColor.rgb * _RgScatter.rgb * _RgShaft.x * _RgWater.w, reach);
    }

    sampler2D _RgShafts;             // alpha: is the sun reaching this surface
    float4 _RgFx;                    // caustics, leaf light, particles, distance blur

    // Foliage: thin (deeper background close by on screen) and more yellow-green than blue.
    float Foliage(float2 uv, float eye, float3 albedo)
    {
        float top = max(albedo.r, albedo.g);
        float veg = saturate((top - albedo.b) / (top + 0.01) * 2 - 0.5);
        if (veg <= 0 || eye > 60) return 0;
        float2 r = min(0.3 * _RgProj.xy * 0.5 / eye, 0.05);
        float open = 0;
        for (int k = 0; k < 8; k++)
        {
            float a = k * 0.785398, m = (k & 1) ? 1 : 0.5;
            open += EyeRaw(uv + float2(cos(a), sin(a)) * r * m) > eye + 0.8;
        }
        return veg * saturate(open / 4);
    }


    // ---- The Aurora's fires ---------------------------------------------------------------------
    #define FIRES 4
    float4 _RgFire[FIRES];           // where it burns, radius there (0 = off)
    float4 _RgFireFx[FIRES];         // smoke, flame height, light (flickers), how high the smoke climbs
    float4 _RgWind;                  // direction x and z, time, 1 if anything burns
    float _RgIndoors;                // 1 inside the wreck
    float4 _RgFireSeen;              // 0 where something hides a fire from the viewer
    float4 _RgHot;                   // centre x and z of the wreck, how hot, time

    float4 _RgBlast;                 // fireball: centre, radius (0 = off)
    float4 _RgBlastFx;               // heat, smoke, how far the shock wave has run over the sea, its strength

    // The alien gun: its beam, and the hole that the blast tears into the clouds.
    float4 _RgBeamA, _RgBeamB;       // muzzle, power of the beam; how far it has got, charge at the muzzle
    float4 _RgHole;                  // centre x and z, radius, strength

    // Glow of the beam along a view ray that ends after far metres.
    float3 BeamGlow(float3 o, float3 v, float far)
    {
        float3 sum = 0, u = _RgBeamB.xyz - _RgBeamA.xyz, w = _RgBeamA.xyz - o;
        if (_RgBeamA.w > 0)
        {
            float len = max(length(u), 1); u /= len;
            float b = dot(u, v), t = clamp((dot(w, v) - b * dot(w, u)) / max(1 - b * b, 1e-4), 0, far);
            float s = clamp(dot(o + v * t - _RgBeamA.xyz, u), 0, len);
            t = clamp(dot(w + u * s, v), 0, far);
            float off = length(w + u * s - v * t), core = 5 + t * 0.0007;
            // A pulse runs up it, and it frays as it dies.
            float run = 0.75 + 0.5 * tex3Dlod(_RgNoise, float4(s / 900 - _RgWind.z * 1.7, 0.3, 0.6, 0)).r;
            sum = (float3(0.75, 1, 0.8) * 5 * exp(-off * off / (core * core)) + float3(0.1, 1, 0.3) * (0.9 * exp(-off / (core * 4)) + 0.1 * exp(-off / (core * 30)))) * _RgBeamA.w * run;
        }
        float t = clamp(dot(w, v), 0, far), off = length(w - v * t);
        return sum + (float3(0.7, 1, 0.8) * 3 * exp(-off / 9) + float3(0.08, 1, 0.3) * (0.7 * exp(-off / 45) + 0.12 * exp(-off / 220))) * _RgBeamB.w;
    }

    // Light of an explosion and of the gun on a surface, or in the air if n is 0.
    float3 FlashLight(float3 p, float3 n)
    {
        float3 sum = 0;
        if (_RgBlast.w > 0)
        {
            float3 d = _RgBlast.xyz - p; float d2 = dot(d, d);
            sum = float3(1, 0.36, 0.09) * _RgBlastFx.x * (_RgHole.w > 0 ? 2.5 : 6) * (any(n) ? saturate(dot(n, d) / sqrt(d2 + 1) * 0.7 + 0.3) : 0.5) * _RgBlast.w * _RgBlast.w / (_RgBlast.w * _RgBlast.w + d2);
        }
        if (_RgBeamA.w + _RgBeamB.w > 0)
        {
            float3 u = _RgBeamB.xyz - _RgBeamA.xyz, d = _RgBeamA.xyz - p;
            float near = length(d);
            float face = any(n) ? saturate(dot(n, d) / near * 0.6 + 0.4) : 1;
            sum += float3(0.08, 1, 0.3) * _RgBeamB.w * face * 1.2 * 90 * 90 / (90 * 90 + near * near);
            d += u * saturate(-dot(d, u) / max(dot(u, u), 1)); near = length(d);
            face = any(n) ? saturate(dot(n, d) / near * 0.6 + 0.4) : 1;
            sum += float3(0.08, 1, 0.3) * _RgBeamA.w * face * 130 / (130 + near) * exp(-near / 2500);
        }
        return sum;
    }

    // Light of all fires on a surface, or in the air if n is 0.
    float3 FireLight(float3 p, float3 n)
    {
        float sum = 0;
        for (int i = 0; i < FIRES; i++)
        {
            float R = _RgFire[i].w * 4;
            float3 d = _RgFire[i].xyz + float3(0, _RgFireFx[i].y * 0.6, 0) - p;
            float d2 = dot(d, d);
            // A flame is big, so its light wraps around edges.
            float face = any(n) ? saturate(dot(n, d) / sqrt(d2 + 1) * 0.65 + 0.35) : 1;
            sum += _RgFireFx[i].z * face * R * R / (R * R + d2) * exp(-sqrt(d2) / 420);
        }
        return float3(1, 0.36, 0.09) * sum + FlashLight(p, n);
    }

    // Torn, charred metal that still glows. It breathes slowly, patch by patch.
    float3 HotMetal(float3 w, float3 albedo)
    {
        if (_RgHot.z <= 0 || w.y < 1 || length(w.xz - _RgHot.xy) > 750) return 0;
        float4 a = tex3Dlod(_RgNoise, float4(w / 260, 0)), b = tex3Dlod(_RgNoise, float4(w / 70 + 0.3, 0)), c = tex3Dlod(_RgNoise, float4(w / 19, 0));
        float burnt = smoothstep(0.2, 0.03, Lum(albedo));
        float pulse = 0.75 + 0.25 * sin(_RgHot.w * 0.5 + a.g * 25 + b.r * 9);
        // Wide patches of dull red with bright cracks running through them.
        float patch = smoothstep(0.42, 0.62, a.r + (b.r - 0.45) * 0.5) * burnt * pulse;
        float crack = pow(saturate(1 - abs(b.r + (c.r - 0.5) * 0.35 - 0.47) * 11), 3);
        return (float3(1, 0.09, 0.012) * 0.1 * (0.4 + c.g) + float3(1, 0.34, 0.07) * crack * 1.3) * patch * _RgHot.z;
    }

    float4 Apply(v2f i) : SV_Target
    {
        float eye = EyeRaw(i.uv);
        if (eye > SKY) return float4(0, 0, 0, 1);
        float4 g = tex2Dlod(_RgIn, float4(i.uv, 0, 0));
        float3 albedo = tex2Dlod(_CameraGBufferTexture0, float4(i.uv, 0, 0)).rgb;
        float ao = pow(saturate(g.a), _RgParams.w);
        // Bounce light gets a share of the AO, or it washes out the contact shadows it should sit in.
        float3 add = g.rgb * _RgParams.z * lerp(1, ao, 0.9);
        float3 w = World(ViewPos(i.uv, eye));
        if (_RgWater.w > 0 && w.y < 0)
        {
            float3 L = -_RgSunDir.xyz, N = WorldNormal(i.uv);
            float path = -w.y / max(L.y, 0.2);
            // Sharper, brighter caustics where the sun really lands.
            float sun = tex2Dlod(_RgShafts, float4(i.uv, 0, 0)).a;
            if (sun > 0)
            {
                float3 c = CausticTex(w, max(log2(eye / 10), 0) + 0.5);
                c = min(max(lerp(Lum(c), c, 0.25) - 1.2, 0), 2.5);
                add += c * _RgSunColor.rgb * sun * saturate(dot(N, L)) * Absorb(path) * exp(-path / 40) * 0.35 * _RgFx.x;
            }
            float leaf = Foliage(i.uv, eye, albedo);
            if (leaf > 0)
            {
                float3 v = normalize(w - World(0));
                float through = 0.5 * saturate(0.6 - 0.4 * dot(N, L)) + 2 * pow(saturate(dot(v, L)), 3);
                // Multiplied by albedo below; the root keeps dark leaves from swallowing the light.
                add += 0.5 / sqrt(albedo + 0.01) * leaf * through * _RgSunColor.rgb * Absorb(path * 0.5) * _RgFx.y;
            }
        }
        float3 hot = 0;
        if (_RgWind.w > 0 && w.y > -30)
        {
            // Little of it gets far into the water.
            add += FireLight(w, WorldNormal(i.uv)) * ao * 4 * (1 - 0.95 * _RgIndoors) * exp(min(w.y, 0) / 5);
            hot = HotMetal(w, albedo) * (1 - _RgIndoors);
        }
        return float4(add * albedo + hot, lerp(1, ao, _RgParams2.y));
    }

    float4 _RgDeep;                  // glow of the deep water (rgb), how much of it comes from below
    float4 Lamps(v2f i) : SV_Target
    {
        float3 view = ViewPos(i.uv, min(EyeRaw(i.uv), 200));
        float3 o = World(0), rd = World(view) - o;
        float dist = length(rd); rd /= dist;
        float jitter = IGN(i.pos.xy + 5.588238 * fmod(_RgFrame, 64));
        const int N = 12;
        float3 sum = 0;
        for (int l = 0; l < _RgLampCount; l++)
        {
            // Only march the part of the ray inside this lamp's range.
            float3 oc = o - _RgLampPos[l].xyz;
            float b = dot(oc, rd), r = _RgLampPos[l].w, disc = b * b - dot(oc, oc) + r * r;
            if (disc <= 0) continue;
            float sq = sqrt(disc), t0 = max(-b - sq, 0), t1 = min(-b + sq, dist);
            if (t1 <= t0) continue;
            float dt = (t1 - t0) / N;
            for (int s = 0; s < N; s++)
            {
                float t = t0 + (s + jitter) * dt;
                float3 d = o + rd * t - _RgLampPos[l].xyz;
                float d2 = dot(d, d), dl = sqrt(d2);
                float x = d2 / (r * r);
                float att = saturate(1 - x * x) / (1 + 25 * x);
                if (_RgLampColor[l].w > -1.5)
                    att *= saturate((dot(d / dl, _RgLampDir[l].xyz) - _RgLampColor[l].w) * _RgLampDir[l].w);
                if (att > 0) att *= LampVisible(l, o + rd * t);
                sum += _RgLampColor[l].rgb * att * Phase(dot(-rd, d / dl)) * Absorb(t + dl) * dt;
            }
        }
        // Looking straight into a lamp piles up light without end; hold it to a strong glow, and leave dimmer beams as they are.
        sum *= _RgScatter.rgb * _RgShaft.y;
        float over = Lum(sum) * tex2Dlod(_RgExposure, 0.5).r / 0.3;
        sum /= sqrt(1 + over * over);
        if (any(_RgDeep.rgb > 0))
        {
            // Drifting banks of glowing haze, so walls and creatures stand out as shapes against it.
            float far = min(dist, 140), glow = 0;
            for (int k = 0; k < 5; k++)
            {
                float t = far * (k + jitter) / 5;
                float3 p = o + rd * t;
                float n = tex3Dlod(_RgNoise, float4(p / 85 + _RgTime * float3(0.004, 0.0015, 0.003), 0)).r * 0.65 + tex3Dlod(_RgNoise, float4(p / 31 - _RgTime * 0.004, 0)).r * 0.35;
                glow += smoothstep(0.36, 0.58, n) * exp(-t / 60) * smoothstep(3, 18, t);
            }
            glow *= far / 5 / 40 * lerp(1, clamp(0.9 - 1.3 * rd.y, 0.15, 2.2), max(_RgDeep.w, 0));
            // The brine is transparent, so the depth there is that of its bed and would cut the haze along the shore.
            if (_RgDeep.w < 0) glow *= smoothstep(-0.12, 0.04, rd.y);
            sum += _RgDeep.rgb * glow;
        }
        return float4(sum, 0);
    }

    float4 ShaftBlur(v2f i) : SV_Target
    {
        float eye = EyeRaw(i.uv); float4 sum = 0; float ws = 0;
        for (int y = -2; y <= 2; y++)
        for (int x = -2; x <= 2; x++)
        {
            float2 uv = i.uv + float2(x, y) * _RgStep * _RgSize.zw;
            float w = exp(-0.3 * (x * x + y * y) - 4 * abs(min(EyeRaw(uv), 60) - min(eye, 60)) / (eye + 1));
            sum += tex2Dlod(_RgIn, float4(uv, 0, 0)) * w; ws += w;
        }
        return sum / ws;
    }

    float4 Copy(v2f i) : SV_Target { return tex2Dlod(_RgIn, float4(i.uv, 0, 0)); }

    // ---- Mood: relights ambient, surfaces and water haze ----------------------------------------
    float _RgReflect;
    float4 _RgMood;                  // strength, dark area brightness, surface detail, 1 if camera is in water
    float4 _RgHazeTint;              // per biome; w > 0 fixes the haze amount instead of using depth
    float4 _RgFloor;                 // light that keeps nearby shapes visible, per biome
    float _RgBelow;                  // 1 where light comes from below: the lava zone
    float4 _RgAdapt;                 // blend per frame, highest exposure
    sampler2D _RgCopy1, _RgCopy2, _RgLivingMask;
    float _RgLiving;

    // Marks what glows by itself (plants, creatures, screens), so water colouring can leave it alone.
    float4 Living(v2f i) : SV_Target
    {
        if (EyeRaw(i.uv) > SKY) return 0;
        float3 r = tex2Dlod(_RgIn, float4(i.uv, 0, 0)).rgb / (tex2Dlod(_CameraGBufferTexture0, float4(i.uv, 0, 0)).rgb + 0.02);
        return smoothstep(0.15, 0.5, max(r.r, max(r.g, r.b)));   // measured: kelp leaves stay under 0.17, dusk plants start at 0.36
    }
    float LivingAt(float2 uv) { return saturate(tex2Dlod(_RgLivingMask, float4(uv, 0, 0)).r * _RgLiving); }

    float3 Gb0(float2 uv) { return tex2Dlod(_CameraGBufferTexture0, float4(uv, 0, 0)).rgb; }

    struct SOut { float4 spec : SV_Target0; float4 normal : SV_Target1; };

    // Derives fine bumps from the albedo pattern and gives everything a wet sheen.
    SOut Surface(v2f i)
    {
        SOut o;
        o.spec = tex2Dlod(_RgCopy1, float4(i.uv, 0, 0));
        o.normal = tex2Dlod(_RgCopy2, float4(i.uv, 0, 0));
        float eye = EyeRaw(i.uv);
        float k = _RgMood.x * _RgMood.z * exp(-eye / 15) * smoothstep(0.8, 1.6, eye);   // hands and tools stay as they are
        if (eye > SKY || k < 0.01) return o;
        float2 t = _ScreenParams.zw - 1;
        float3 P = World(ViewPos(i.uv, eye));
        float3 dx = World(ViewPos(i.uv + float2(t.x, 0), EyeRaw(i.uv + float2(t.x, 0)))) - P;
        float3 dy = World(ViewPos(i.uv + float2(0, t.y), EyeRaw(i.uv + float2(0, t.y)))) - P;
        float3 N = normalize(o.normal.xyz * 2 - 1);
        float h = Lum(Gb0(i.uv));
        float hx = Lum(Gb0(i.uv + float2(t.x, 0))) - h, hy = Lum(Gb0(i.uv + float2(0, t.y))) - h;
        float3 r1 = cross(dy, N), r2 = cross(N, dx);
        float det = dot(dx, r1);
        float3 g = sign(det) * (hx * r1 + hy * r2) * 0.02 * k;
        float3 n2 = abs(det) * N - g;
        if (dot(n2, n2) > 1e-14)
        {
            n2 = normalize(n2);
            o.normal.xyz = (dot(n2, N) > 0.5 ? n2 : N) * 0.5 + 0.5;
        }
        float wet = k * _RgMood.w * saturate(0.4 + h * 2);
        o.spec.a = lerp(o.spec.a, max(o.spec.a, 0.55), wet);
        o.spec.rgb = max(o.spec.rgb, 0.03 * wet);
        // Rock and metal the waves reach stay wet: a shiny band just above the sea.
        float splash = (1 - _RgMood.w) * _RgReflect * k * smoothstep(1.8, 0.5, P.y + h) * smoothstep(-0.5, 0, P.y);
        o.spec.a = lerp(o.spec.a, max(o.spec.a, 0.8), splash);
        o.spec.rgb = max(o.spec.rgb, 0.04 * splash);
        return o;
    }

    // At this point the camera buffer holds only ambient and emissive light.
    float4 Ambient(v2f i) : SV_Target
    {
        float4 c = tex2Dlod(_RgIn, float4(i.uv, 0, 0));
        float eye = EyeRaw(i.uv);
        if (eye > SKY) return c;
        float3 a = Gb0(i.uv), r = c.rgb / (a + 0.02);
        float glowing = max(smoothstep(0.8, 2.5, max(r.r, max(r.g, r.b))), LivingAt(i.uv));
        float up = WorldNormal(i.uv).y * 0.5 + 0.5;
        float k = lerp(1, lerp(0.65, 0.4, _RgMood.w) * lerp(0.6, 1.3, up), _RgMood.x);
        c.rgb *= lerp(k, 1, glowing);
        // Nearby shapes never fall to pure black under water.
        c.rgb += (a + 0.02) * _RgFloor.rgb * 0.035 * lerp(0.6, 1.2, up) * exp(-eye / _RgFloor.w) * _RgMood.x;
        return c;
    }

    // Multiplies the finished scene, transparents included, so the water surface matches the haze behind it.
    float4 Mood(v2f_img i) : SV_Target
    {
        float expo = tex2Dlod(_RgExposure, 0.5).r;
        if (_RgMood.w < 0.5) return expo;
        float eye = min(EyeRaw(i.uv), 300);
        float3 o = World(0), v = World(ViewPos(i.uv, eye)) - o;
        float dist = length(v); v /= dist;
        // Hulls and rocks above the sea show through its surface; treat them like the sky around them.
        if (o.y < 0 && o.y + v.y * dist > 0) { dist *= 300 / eye; eye = 300; }
        // Brine pools are transparent, so depth there belongs to whatever lies behind them.
        float haze = _RgHazeTint.w > 0 ? _RgHazeTint.w : 1 - exp(-dist * 0.035);
        float depth = max(-o.y, 0);
        float vertical = clamp(exp(1.8 * v.y - 0.25), 0.2, 1.8) * lerp(1, 0.6, saturate(depth / 300));
        vertical = lerp(vertical, clamp(1.35 - 0.9 * v.y, 0.8, 1.9), _RgBelow);
        float sun = pow(saturate(dot(v, -_RgSunDir.xyz)), 6) * exp(-depth / 60) * Lum(_RgSunColor.rgb);
        // The surface seen from close below is already bright; lifting it more only burns out the sky.
        float bright = vertical + sun;
        if (eye >= 300) bright = lerp(bright, min(bright, 0.9), exp(-depth / 80) * smoothstep(0.02, 0.2, v.y));
        // Eases in over the first metre and a half, so breaking the surface isn't a hard switch.
        float under = smoothstep(0.1, 1.5, depth);
        float3 m = lerp(1, bright * _RgHazeTint.rgb, haze * _RgMood.x * under);
        // A cloud passing over dims the shallows, less and less with depth.
        m *= 1 - 0.4 * CloudShade(o + v * min(dist, 80)) * exp(-depth / 70) * under;
        // Glowing life keeps its own colour and shines through the haze a little.
        m = lerp(m, max(1.2, Lum(m)), LivingAt(i.uv) * _RgMood.x * under);
        return float4(m * expo, 1);
    }

    // One pixel: how far the eye has adapted.
    float4 Exposure(v2f_img i) : SV_Target
    {
        float sum = 0, ws = 0, peak = 0;
        for (int y = 0; y < 5; y++)
        for (int x = 0; x < 5; x++)
        {
            float2 uv = (float2(x, y) + 0.5) / 5;
            float w = 1.2 - length(uv - 0.5);
            float l = Lum(tex2Dlod(_RgGlow, float4(uv, 0, 6)).rgb);
            peak = max(peak, l);
            sum += log(clamp(l, 0.002, 2)) * w; ws += w;
        }
        // A lit patch in a dark frame holds exposure down, so torches don't burn out.
        // Headlights on a wall close by even pull it below normal, but only when the rest of the frame is dark.
        float mean = exp(sum / ws), least = lerp(1, 0.4, smoothstep(0.04, 0.01, mean));
        float target = clamp(min(sqrt(0.045 / mean), max(0.3 / (peak + 1e-3), least)), min(least, 0.85), _RgAdapt.y);
        return lerp(tex2Dlod(_RgHist, 0.5).r, lerp(1, target, _RgMood.x), _RgAdapt.x);
    }

    float4 AddMain(v2f_img i) : SV_Target { return tex2Dlod(_MainTex, float4(i.uv, 0, 0)) * tex2Dlod(_RgExposure, 0.5).r; }

    // ---- Final look ---------------------------------------------------------------------------
    float4 _RgGrade, _RgGrade2;      // sharpness, contrast, vibrance, vignette | grain, split tone

    float3 Tap(float2 uv) { return tex2Dlod(_MainTex, float4(uv, 0, 0)).rgb; }

    // Drifting specks that light up in sunbeams and lamps. Six vertices each, wrapped around the camera.
    float4x4 _RgGpuVP;
    struct Speck { float4 pos : SV_POSITION; float2 quad : TEXCOORD0; float3 scr : TEXCOORD1; float3 col : TEXCOORD2; };

    Speck SnowVert(uint id : SV_VertexID)
    {
        Speck o = (Speck)0;
        uint n = id / 6, corner = id % 6;
        float3 h = frac(float3(n * 0.7548777, n * 0.5698403, n * 0.4301597) + frac(sin(n * 12.9898) * 43758.5) * 0.37);
        const float BOX = 16;
        float3 cam = World(0);
        float3 sway = float3(sin(_RgTime * 0.23 + h.y * 40), sin(_RgTime * 0.17 + h.x * 40) - _RgTime * 0.12, cos(_RgTime * 0.19 + h.z * 40)) * 0.25;
        float3 rel = (frac((h * BOX + sway - cam) / BOX + 0.5) - 0.5) * BOX;
        float3 w = cam + rel;
        float dist = length(rel);
        float real = lerp(0.002, 0.007, pow(frac(h.x * 91.7), 3)), size = max(real, dist * 0.0009);
        float fade = smoothstep(0.3, 1, dist) * (1 - smoothstep(5, 8, dist)) * saturate(real * real / (size * size) * 3);
        o.pos = float4(2, 2, 2, 1);
        if (fade <= 0.01 || w.y > -0.2) return o;

        float4 p = mul(_RgWorldToCam, float4(w, 1));
        if (p.z > -0.2) return o;
        float2 q = float2(corner == 1 || corner == 2 || corner == 4, corner == 2 || corner == 4 || corner == 5) * 2 - 1;
        float3 right = _RgWorldToCam[0].xyz, up = _RgWorldToCam[1].xyz;
        o.quad = q;
        o.pos = mul(_RgGpuVP, float4(w + (right * q.x + up * q.y) * size, 1));
        o.scr = float3(((p.xy * _RgProj.xy / -p.z) - _RgProj.zw) * 0.5 + 0.5, -p.z);

        float3 L = -_RgSunDir.xyz;
        float path = -w.y / max(L.y, 0.2);
        float3 c = tex2Dlod(_RgGlow, float4(saturate(o.scr.xy), 0, 5)).rgb * 0.8;
        c += max(CausticTex(w, 1) - 1, 0) * _RgSunColor.rgb * Absorb(path) * exp(-path / 40) * 0.5;
        for (int l = 0; l < _RgLampCount; l++)
        {
            float3 d = w - _RgLampPos[l].xyz;
            float d2 = dot(d, d), rr = _RgLampPos[l].w * _RgLampPos[l].w, x = d2 / rr;
            float att = saturate(1 - x * x) / (1 + 25 * x);
            if (_RgLampColor[l].w > -1.5)
                att *= saturate((dot(d / sqrt(d2 + 1e-4), _RgLampDir[l].xyz) - _RgLampColor[l].w) * _RgLampDir[l].w);
            c += _RgLampColor[l].rgb * att * LampVisible(l, w) * 2;
        }
        o.col = min(c, 3) * fade * 1.6 * _RgFx.z * tex2Dlod(_RgExposure, 0.5).r;
        return o;
    }

    float4 Snow(Speck i) : SV_Target
    {
        float a = saturate(1 - dot(i.quad, i.quad));
        if (a <= 0 || EyeRaw(i.scr.xy) < i.scr.z) discard;
        return float4(i.col * a * a * 0.6, 0);
    }

    // ---- Sky: volumetric clouds, sunset, sun disc, stars, planet glow, sea haze
    sampler2D _RgClouds, _RgCloudHist, _RgBank;
    float _RgBankNear;               // no cloud bank is closer than this
    float4 _RgSkySun;                // direction to the sun, clouds on
    float4 _RgPlanet;                // direction to the planet, cosine of its angular radius
    float4 _RgCloud;                 // coverage, wind time, sunset strength, night strength
    float4 _RgCloudLight;            // light on the clouds (rgb)
    float4 _RgCloudSky;              // sky light on the clouds (rgb)
    float4 _RgSkyFx;                 // sunbeams under the clouds, shade on sea and land, sea style, open sea
    float _RgSea;                    // haze over the sea
    float _RgRings;
    float4 _RgEvents;                // aurora curtains, storm, lightning, shooting star
    float4 _RgStorm;                 // direction to the storm
    float4 _RgMeteorA, _RgMeteorB;   // where the shooting star is, which way it goes
    float4x4 _RgCloudPrev;           // last frame's rotation-only view projection

    #define CLOUD_LOW 900.0
    #define CLOUD_HIGH _RgDay.y
    float4 _RgDay;                   // cinematic day on, cloud ceiling, same but only while the sun is high, farthest cloud

    float3 SkyDir(float2 uv) { return normalize(mul((float3x3)_RgCamToWorld, ViewPos(uv, 1))); }

    float CloudDensity(float3 p, bool fine)
    {
        float h = (p.y - CLOUD_LOW) / (CLOUD_HIGH - CLOUD_LOW);
        if (h <= 0 || h >= 1) return 0;
        // The gun's blast blows them apart and piles them up around the hole.
        float gone = 0, rim = 0;
        if (_RgHole.w > 0)
        {
            float r = length(p.xz - _RgHole.xy) / _RgHole.z + (tex3Dlod(_RgNoise, float4(p / 2300, 0)).r - 0.45) * 0.7;
            gone = _RgHole.w * smoothstep(1, 0.75, r);
            rim = _RgHole.w * exp(-(r - 1.1) * (r - 1.1) * 60) * 0.12;
            if (gone > 0.99) return 0;
        }
        p.xz += _RgCloud.y * float2(9, 5);
        float shape = tex3Dlod(_RgNoise, float4(p / 9500, 0)).r * 0.62 + tex3Dlod(_RgNoise, float4(p / 3100 + 0.37, 0)).r * 0.38;
        // Large open and crowded regions, so the sky isn't evenly dotted.
        float region = tex3Dlod(_RgNoise, float4(p.xz / 30000, 0.31, 0).xzyw).r;
        float2 away = normalize(p.xz - _WorldSpaceCameraPos.xz + 1e-3);
        float cover = saturate(_RgCloud.x + _RgDay.x * (0.2 - 0.25 * _RgCloud.w) + (region - 0.45) * lerp(0.5, 0.8, _RgDay.x) + _RgEvents.y * 0.6 * smoothstep(0.55, 0.95, dot(away, _RgStorm.xz)));
        // Some regions grow towers, the rest stay low.
        float grow = tex3Dlod(_RgNoise, float4(p.xz / 17000 + 0.23, 0.77, 0).xzyw).r;
        float tower = smoothstep(0.4, 0.58, grow) * _RgDay.x * (1 - _RgCloud.w);    // nights stay clear for the stars
        cover = saturate(cover + tower * 0.15 + rim - gone);
        h /= lerp(1, lerp(0.3, 1, tower), _RgDay.x);
        if (h >= 1) return 0;
        // Flat bases, rounded tops.
        shape *= smoothstep(0, 0.08, h) * (1 - smoothstep(0.25, 1, h) * lerp(0.75, 0.5, _RgDay.x));
        float d = saturate((shape - (1 - cover)) / max(cover, 0.05));
        if (d <= 0) return 0;
        d *= 1 - gone;
        // Billows eat into the edges; without the finest ones close up it reads as cotton wool.
        float n = tex3Dlod(_RgNoise, float4(p / lerp(1500, 2600, _RgDay.x) + float3(0, _RgCloud.y * 0.0012, 0), 0)).g;
        if (fine) n = lerp(n, tex3Dlod(_RgNoise, float4(p / lerp(330, 620, _RgDay.x), 0)).g, lerp(0.4, 0.3, _RgDay.x));
        n = saturate((n - 0.35) / 0.35);   // cell noise bunches around its middle
        return saturate((d - (1 - n) * 0.5 * (1 - d * 0.6)) * lerp(4, 8, _RgDay.x));
    }

    float HG(float c, float g) { float k = 1 + g * g - 2 * g * c; return (1 - g * g) / (k * sqrt(k)); }

    // Aurora: thin folded sheets seen through a stack of height slices, green below and violet on top.
    float3 Curtains(float3 v, float jitter)
    {
        if (v.y < 0.04) return 0;
        float3 sum = 0;
        for (int k = 0; k < 20; k++)
        {
            float h = (k + jitter) / 20;
            float2 p = v.xz / (v.y + 0.12) * (1 + h * 0.45);
            float2 bend = tex3Dlod(_RgNoise, float4(p * 0.045, _RgTime * 0.004, 0)).rg;
            float n = tex3Dlod(_RgNoise, float4(p * float2(0.05, 0.11) + bend * 0.35, _RgTime * 0.006, 0)).r;
            float sheet = pow(saturate(1 - abs(n - 0.42) * 9), 2);
            float rays = 0.5 + 0.5 * tex3Dlod(_RgNoise, float4(p * 0.9 + bend, _RgTime * 0.02, 0)).g;
            sum += lerp(float3(0.1, 1, 0.45), float3(0.6, 0.2, 1), smoothstep(0.1, 0.8, h)) * sheet * rays * exp(-h * 2.5);
        }
        return sum / 20 * 2.2 * smoothstep(0.04, 0.2, v.y) * _RgEvents.x;
    }

    // Colour in rgb, what still shows through in a.
    float4 March(float3 v, float2 px)
    {
        if (v.y < 0.015) return float4(0, 0, 0, 1);
        float3 cam = World(0);
        float t0 = (CLOUD_LOW - cam.y) / v.y, t1 = min((CLOUD_HIGH - cam.y) / v.y, t0 + _RgDay.w);
        // Long steps through clear air, short ones inside a cloud.
        float big = (t1 - t0) / 24, dt = big / 4, t = t0 + big * frac(IGN(px) + _RgFrame * 0.61803399);
        int clear = 9; float seen = 0, reach = lerp(26, 42, _RgDay.x);
        float3 L = _RgCloud.w > 0.5 ? _RgPlanet.xyz : _RgSkySun.xyz;
        L.y = max(L.y, 0.02); L = normalize(L);
        float c = dot(v, L);
        float phase = lerp(HG(c, -0.15), HG(c, 0.45), 0.35) * 0.5 + 0.45 + _RgDay.x * min(HG(c, 0.8), 6) * 0.12;
        float3 col = 0; float T = 1;
        for (int s = 0; s < 64 && T > 0.02 && t < t1; s++)
        {
            float3 p = cam + v * t;
            float d = CloudDensity(p, true);
            if (d <= 0) { clear++; t += clear > 4 ? big : dt; continue; }
            if (clear > 4) { clear = 0; t -= big - dt; continue; }    // back to where the cloud may begin
            clear = 0;
            float tau = 0;
            for (int k = 1; k <= 5; k++) tau += CloudDensity(p + L * (k * k * reach), k < 3) * (2 * k - 1) * reach;
            tau *= lerp(0.013, 0.022, _RgDay.x);
            // Light that has bounced around inside fades much more slowly than the direct beam.
            float sun = exp(-tau) + 0.35 * exp(-tau * 0.22);
            float powder = 1 - 0.6 * exp(-d * 9);
            float h = saturate((p.y - CLOUD_LOW) / (CLOUD_HIGH - CLOUD_LOW));
            float3 light = _RgCloudLight.rgb * (1 + 0.6 * _RgDay.z) * sun * phase * powder + _RgCloudSky.rgb * lerp(0.45 + 0.55 * h, 0.16 + 1.1 * h, _RgDay.x);
            // A low sun reaches the undersides; a storm is dark until lightning fills it from within.
            light += _RgCloudLight.rgb * _RgCloud.z * (1 - h) * (0.25 + 0.75 * saturate(c)) * 0.55;
            float storm = _RgEvents.y * smoothstep(0.55, 0.95, dot(normalize(v.xz), _RgStorm.xz));
            light *= 1 - 0.85 * storm;
            light += float3(0.75, 0.82, 1) * _RgEvents.z * storm * 0.9 * exp(-8 * (1 - dot(normalize(v.xz), _RgStorm.xz)) - h * 1.5);
            if (_RgBlast.w + _RgBeamA.w > 0) light += FlashLight(p, 0) * (0.4 + 0.6 * powder);
            float a = 1 - exp(-d * dt * 0.012);
            col += light * a * T;
            seen += t * a * T;
            T *= 1 - a;
            t += dt;
        }
        // Far clouds sink into the sky behind them.
        float air = exp(-lerp(t0, seen / max(1 - T, 1e-3), _RgDay.x * step(T, 0.999)) / 26000) * smoothstep(0.015, 0.06, v.y);
        float4 now = float4(col * air, lerp(1, T, air));
        // The planet hides them. In truth they hang in our air, but in front of it they look like a smear.
        if (_RgEvents.x > 0) now.rgb += Curtains(v, IGN(px.yx)) * now.a * smoothstep(0, -0.004, dot(v, _RgPlanet.xyz) - _RgPlanet.w);
        return now;
    }

    // ---- Smoke of the burning ship --------------------------------------------------------------
    // Each column climbs, leans over with the wind and levels out. Returns the distance to its edge (negative inside).
    float Plume(int i, float3 p, out float along, out float3 q, out float rad)
    {
        float H = _RgFireFx[i].w, r0 = _RgFire[i].w;
        float3 d = p - _RgFire[i].xyz;
        float2 a = float2(dot(d.xz, _RgWind.xy), d.y);
        float z = dot(d.xz, float2(-_RgWind.y, _RgWind.x)), off;
        // Straight up at first, a wide bend of radius H through 82 degrees, then a line that still climbs a little.
        const float turn = 1.4312;
        const float2 way = float2(0.99027, 0.13917);
        float2 e = a - H * float2(1 - way.y, way.x);
        float past = dot(e, way);
        if (past > 0) { along = H * turn + past; off = dot(e, float2(way.y, -way.x)); }
        else if (a.y < 0) { along = 0; off = a.x; }
        else { float2 c = float2(H - a.x, a.y); along = H * clamp(atan2(c.y, c.x), 0, turn); off = H - length(c); }
        q = float3(off, along, z);
        rad = r0 + 0.17 * along / (1 + along / 9000);
        // It snakes a little on the way.
        q.z += rad * 0.7 * sin(along / (H * 0.55) - _RgWind.z * 0.02 + i * 2) * saturate(along / H);
        return length(float3(q.xz, min(d.y, 0) * 3)) - rad;
    }

    // The puffs grow with the column but drift at one speed: two sizes of noise, faded into each other along the way.
    float Puffs(float3 q, float rad, float speed, bool fine)
    {
        float l = log2(rad / 14), n = floor(l), size = 14 * exp2(n) * 2.6;
        q.y -= _RgWind.z * speed;
        float4 a = tex3Dlod(_RgNoise, float4(q / size + n * 0.37, 0)), b = tex3Dlod(_RgNoise, float4(q / size * 0.5 + (n + 1) * 0.37, 0));
        float2 v = lerp(a.rg, b.rg, l - n);
        float p = (v.x - 0.45) * 1.7 + (v.y - 0.5) * 1.1;
        if (fine) p += (tex3Dlod(_RgNoise, float4(q / size * 3.3, 0)).g - 0.5) * 0.55;
        return p;
    }

    // Per metre, from what Plume returned.
    float Thick(int i, float d, float along, float3 q, float rad, bool fine)
    {
        if (d > rad * 0.35) return 0;
        return saturate((-d / rad * 1.5 + Puffs(q, rad, 11, fine)) * 2.2) * _RgFireFx[i].x * 4.5 / rad
            * (1 - smoothstep(1500, 4200, along)) * smoothstep(0.35, 1.3, along / (_RgFireFx[i].y + 1));
    }
    float SmokeAt(int i, float3 p)
    {
        float along, rad; float3 q;
        float d = Plume(i, p, along, q, rad);
        return Thick(i, d, along, q, rad, false);
    }

    // Colour in rgb, cover in a; where most of it is in seen.
    float4 SmokeMarch(float3 v, float far, float jitter, out float seen)
    {
        float3 cam = World(0), L = _RgCloud.w > 0.5 ? _RgPlanet.xyz : _RgSkySun.xyz;
        L = normalize(float3(L.x, max(L.y, 0.03), L.z));
        float c = dot(v, L), phase = 0.55 + 0.45 * min(HG(c, 0.55), 5);
        float3 col = 0; float T = 1, t = 0; bool first = true;
        far = min(far, _RgBlast.w > 0 ? length(_RgBlast.xyz - cam) + _RgBlast.w * 1.5 + 3000 : 6000);
        float top = max(1700, _RgBlast.w > 0 ? _RgBlast.y + _RgBlast.w * 1.3 : 0);
        seen = 0;
        for (int s = 0; s < 56 && t < far && T > 0.02; s++)
        {
            float3 p = cam + v * t;
            if (p.y > top && v.y >= 0) break;
            float edge = 1e5, rad = 1, along = 0, thick = 0; float3 flame = 0; int at = 0;
            for (int i = 0; i < FIRES; i++)
            {
                if (_RgFire[i].w <= 0) continue;
                float a, r; float3 q;
                float d = Plume(i, p, a, q, r), h = _RgFireFx[i].y;
                if (d - r * 0.35 < edge) { edge = d - r * 0.35; rad = r; along = a; at = i; }
                if (first) continue;
                thick += Thick(i, d, a, q, r, true);
                if (h > 0 && a < h * 1.6 && d < r * 0.5)
                {
                    // Tongues of fire: hottest low down in the middle.
                    float n = Puffs(q * float3(1.5, 0.8, 1.5), r, 26, true);
                    float e = saturate((1 - a / h) * 0.9 - d / r * 0.9 - 0.5 + n * 2);
                    flame += lerp(float3(1, 0.13, 0.015), float3(1, 0.5, 0.17), e * e) * e * e * 4.5 / r * saturate(_RgFireFx[i].z * 2);
                }
            }
            if (_RgBlast.w > 0)
            {
                // The explosion: a rolling ball that burns from within and ends as black smoke.
                float R = _RgBlast.w; float3 q = p - _RgBlast.xyz;
                float d = length(q * float3(1, 1.15, 1)) - R;
                // High in the air nothing holds it together: it bursts into uneven lobes.
                if (_RgHole.w > 0 && d < R * 0.45) d -= R * 1.5 * (tex3Dlod(_RgNoise, float4(q / (R * 2.4) + 0.2, 0)).r - 0.47);
                if (d - R * 0.3 < edge) { edge = d - R * 0.3; rad = R * 0.45; along = 300; at = -1; }
                if (!first && d < R * 0.3)
                {
                    float n = Puffs(q.xzy, R * 0.42, 14, true), body = saturate((-d / R * 1.6 + n) * 2.5);
                    thick += body * _RgBlastFx.y * 7 / R;
                    float e = saturate(body * (_RgBlastFx.x * 1.5 - 0.35 - n * 0.9 * (1.3 - _RgBlastFx.x)));
                    flame += lerp(float3(1, 0.12, 0.012), float3(1, 0.6, 0.26), e) * e * e * 16 / R * (0.3 + _RgBlastFx.x);
                }
            }
            if (edge > 0) { t += max(edge * 0.85, 8); first = true; continue; }
            float dt = max(rad * 0.24, t * 0.012);
            // Now inside: start at a random depth, so steps don't show as layers.
            if (first) { first = false; t += dt * (jitter - 0.5); continue; }
            float d = thick;
            if (d > 0 || any(flame))
            {
                float tau = 0;
                if (at < 0) tau = saturate(1 - dot(normalize(p - _RgBlast.xyz), L)) * 2.5;
                else if (d > 0) for (int k = 0; k < 2; k++) tau += SmokeAt(at, p + L * rad * (0.25 + 0.5 * k)) * rad * 0.55;
                float sun = exp(-tau) + 0.25 * exp(-tau * 0.25);
                // Oily black at the source, greyer as it thins out.
                float grey = lerp(0.07, 0.24, saturate(along / 2200));
                float3 light = (_RgCloudLight.rgb * (1 + 0.6 * _RgDay.z) * sun * phase * 1.5 + _RgCloudSky.rgb * lerp(0.5, 0.85, saturate(p.y / 900))) * grey;
                // In the open air the ball shades itself: glowing depths, dark crust.
                float deep = at < 0 && _RgHole.w > 0 ? 0.03 + 0.5 * pow(saturate(1.05 - length(p - _RgBlast.xyz) / _RgBlast.w), 2) : 1;
                light += FireLight(p, 0) * deep * lerp(0.4, 1, _RgCloud.w) * lerp(0.5, 1.2, saturate(along / 500)) * exp(-tau * 0.15);
                float a = 1 - exp(-d * dt);
                col += (light * a + flame * dt) * T;
                seen += t * a * T;
                T *= 1 - a;
            }
            t += dt;
        }
        seen = T < 0.999 ? seen / (1 - T) : min(t, far);
        return float4(col, 1 - T) * exp(-seen / 14000);
    }

    sampler2D _RgSmoke, _RgSmokeHist;
    float4 Smoke(v2f i) : SV_Target
    {
        float3 v = SkyDir(i.uv), cam = World(0);
        float along = dot(v, -normalize(mul((float3x3)_RgCamToWorld, float3(0, 0, 1))));
        float eye = Eye(i.uv, 0), far = eye >= SKY ? 1e5 : eye / along, seen;
        if (v.y < 0) far = min(far, cam.y / -v.y);
        float4 now = SmokeMarch(v, far, IGN(i.pos.xy + 5.588238 * fmod(_RgFrame, 64)), seen);
        // Clear air in front of something close needs no history, or a shaking hand or tool drags smoke along.
        if (eye < 60 && now.a <= 0 && !any(now.rgb)) return now;
        float4 q = mul(_RgPrevVP, float4(cam + v * max(seen, 1), 1));
        float2 puv = q.xy / q.w * 0.5 + 0.5;
        if (_RgReset > 0.5 || q.w <= 0 || any(puv != saturate(puv))) return now;
        float4 old = tex2Dlod(_RgSmokeHist, float4(puv, 0, 0));
        return old.a >= 0 ? lerp(old, now, 0.07) : now;    // also false for NaN
    }

    // Half-size smoke onto the full picture, without it creeping over the edges of what stands in front.
    float4 SmokeAdd(v2f_img i) : SV_Target
    {
        float eye = min(EyeRaw(i.uv), SKY);
        float2 at = i.uv * _RgSize.xy - 0.5, f = frac(at), b = (floor(at) + 0.5) * _RgSize.zw;
        float4 sum = 0; float ws = 1e-5;
        for (int k = 0; k < 4; k++)
        {
            float2 o = float2(k & 1, k >> 1), uv = b + o * _RgSize.zw, m = lerp(1 - f, f, o);
            float w = (m.x * m.y + 1e-3) / (0.02 + abs(min(Eye(uv, 0), SKY) - eye) / eye);
            sum += tex2Dlod(_RgSmoke, float4(uv, 0, 0)) * w; ws += w;
        }
        sum /= ws;
        if (_RgBlast.w > 0 && _RgBlastFx.x > 0.02)
        {
            // Glare around the blast.
            float3 to = _RgBlast.xyz - World(0); float far = length(to);
            float away = acos(clamp(dot(SkyDir(i.uv), to / far), -1, 1)) / (_RgBlast.w / far + 0.02);
            sum.rgb += float3(1, 0.5, 0.2) * _RgBlastFx.x * _RgBlastFx.x * exp(-away * 0.9) * 1.6 * (_RgHole.w > 0 ? 0.35 : 1);
        }
        if (_RgBeamA.w + _RgBeamB.w > 0)
        {
            float3 v = SkyDir(i.uv);
            sum.rgb += BeamGlow(World(0), v, eye >= SKY ? 1e5 : eye / dot(v, -normalize(mul((float3x3)_RgCamToWorld, float3(0, 0, 1)))));
        }
        return float4(sum.rgb * tex2Dlod(_RgExposure, 0.5).r, sum.a);
    }

    // The whole sky as the game maps it for the water: a disc with the zenith in the middle and the horizon at radius 1.
    sampler2D _RgDome;
    float _RgDomeStep;
    float _RgDomeOn;                 // 0 off, 1 running, 2 first frame
    float3 DomeDir(float2 uv) { float2 p = (uv - 0.5) * 2.2; float k = dot(p, p); return float3(2 * p.x, 1 - k, 2 * p.y) / (1 + k); }
    float2 DomeUV(float3 v) { return v.xz / (1 + max(v.y, 0)) / 2.2 + 0.5; }
    float4 Dome(float3 v) { return tex2Dlod(_RgDome, float4(DomeUV(v), 0, 0)); }

    float4 DomeClouds(v2f_img i) : SV_Target
    {
        float4 old = tex2Dlod(_MainTex, float4(i.uv, 0, 0));
        uint2 b = uint2(i.pos.xy) / 8;
        bool first = _RgDomeOn > 1.5;
        // An eighth of the tiles per frame.
        if (!first && ((b.x + 3 * b.y) & 7) != ((uint)_RgDomeStep & 7)) return old;
        float4 now = March(DomeDir(i.uv), i.pos.xy);
        if (_RgWind.w > 0)
        {
            float seen;
            float4 s = SmokeMarch(DomeDir(i.uv), 1e5, 0.5, seen);
            now = float4(now.rgb * (1 - s.a) + s.rgb, now.a * (1 - s.a));
        }
        return first ? now : lerp(old, now, 0.2);
    }

    float4 Clouds(v2f i) : SV_Target
    {
        // Only where some sky shows near this half-size pixel.
        float2 e = _RgSize.zw;
        float far = max(EyeRaw(i.uv), max(max(EyeRaw(i.uv + e), EyeRaw(i.uv - e)), max(EyeRaw(i.uv + e * float2(1, -1)), EyeRaw(i.uv + e * float2(-1, 1)))));
        // Marked as unknown, not as clear sky: else whatever covered this pixel leaves a cloudless trail when it moves away.
        // Far below 0, so that even a blend with a known neighbour reads as unknown.
        if (far < SKY) return float4(0, 0, 0, -64);
        float3 v = SkyDir(i.uv);
        float4 now = March(v, i.pos.xy);

        float4 q = mul(_RgCloudPrev, float4(v, 0));
        float2 puv = q.xy / q.w * 0.5 + 0.5;
        float4 old = _RgReset > 0.5 || q.w <= 0 || any(puv != saturate(puv)) ? -1 : tex2Dlod(_RgCloudHist, float4(puv, 0, 0));
        if (old.a >= 0) return lerp(old, now, 0.07);    // also false for NaN
        // Just came into view: start from the finished clouds of the dome, not from one frame's noise.
        return _RgDomeOn > 0 ? lerp(Dome(v), now, 0.1) : now;
    }

    float Hash1(float3 p) { p = frac(p * 0.3183099 + 0.1); p *= 17; return frac(p.x * p.y * p.z * (p.x + p.y + p.z)); }

    // The game's cloud bank around an island: its shape, lit like the other clouds. Solid, so nothing shines through.
    float3 CloudBank(float3 c, float2 uv, float eye, float3 v)
    {
        float a = eye > _RgBankNear ? smoothstep(0.04, 0.6, tex2Dlod(_RgBank, float4(uv, 0, 0)).a) : 0;
        if (a <= 0) return c;
        float low = _RgCloud.z, toLight = dot(v, _RgCloud.w > 0.5 ? _RgPlanet.xyz : _RgSkySun.xyz), h = saturate(v.y * 6);
        // Broad soft billows, lit on top and dim at the base.
        float puff = tex3Dlod(_RgNoise, float4(v * 0.9, 0)).r * 0.55 + tex3Dlod(_RgNoise, float4(v * 2.6 + 0.4, 0)).r * 0.3 + tex3Dlod(_RgNoise, float4(v * 0.8 + 0.7, 0)).g * 0.15;
        puff = smoothstep(0.25, 0.62, puff);
        float front = 0.6 + 0.4 * saturate(0.5 - toLight);    // lit from behind it stays darker
        float3 col = _RgCloudSky.rgb * (0.75 + 0.35 * h) + _RgCloudLight.rgb * (0.12 + puff * (0.18 + 0.32 * h)) * front;
        // Thin edges let the light behind them glow.
        col += _RgCloudLight.rgb * (1 - a) * (0.25 + 0.9 * pow(saturate(toLight), 6));
        return lerp(c, col, a);
    }

    float3 SkyTint(float3 c, float3 v)
    {
        float3 S = _RgSkySun.xyz;
        float up = max(v.y, 0), toSun = saturate(dot(v, S)), low = _RgCloud.z;
        float3 vh = normalize(float3(v.x, 0, v.z)), sh = normalize(float3(S.x, 1e-3, S.z));
        float side = saturate(dot(vh, sh) * 0.5 + 0.5);

        // Sunset: gold along the horizon, rose above it, violet overhead, all strongest toward the sun.
        float gold = exp(-up * 6) * lerp(0.3, 1, side * side), rose = exp(-up * 3.2) * (1 - gold) * lerp(0.45, 1, side);
        float l = Lum(c);
        c = lerp(c, l * float3(1.7, 0.8, 0.36) + float3(0.8, 0.33, 0.08), gold * low * 0.85);
        c = lerp(c, l * float3(1.45, 0.7, 0.68) + float3(0.26, 0.09, 0.075), rose * low * 0.7);
        c = lerp(c, l * float3(0.95, 0.75, 1.25) + float3(0.02, 0.012, 0.05), (1 - gold) * (1 - rose) * low * 0.5);
        c += float3(1, 0.45, 0.13) * low * (pow(toSun, 10) * 0.4 + pow(toSun, 90) * 0.8);

        // Day: deep blue overhead, turquoise haze low down, warm light around the sun.
        if (_RgDay.z > 0)
        {
            l = Lum(c);
            float3 deep = l * float3(0.22, 0.8, 2.1), haze = l * float3(0.62, 1.08, 1.3) + float3(0.02, 0.09, 0.1);
            c = lerp(c, lerp(deep * 0.75, haze, exp(-up * 5)), 0.75 * _RgDay.z);
            c += float3(1, 0.8, 0.5) * _RgDay.z * (pow(toSun, 8) * 0.07 + pow(toSun, 60) * 0.22);
        }
        return c;
    }

    // Seen from sea level along the sunlight; everything lower or higher slides along it.
    float4 CloudShadeMap(v2f_img i) : SV_Target
    {
        float3 at = float3(_RgShadeAt.x, 0, _RgShadeAt.y) + float3(i.uv.x * 2 - 1, 0, i.uv.y * 2 - 1) * _RgShadeAt.z;
        float d = 0;
        for (int j = 0; j < 6; j++) d += CloudDensity(at + _RgShadeSun.xyz * (lerp(CLOUD_LOW, CLOUD_HIGH, 0.04 + j * 0.1) / _RgShadeSun.y), false);
        if (_RgWind.w > 0) for (int k = 0; k < 10; k++) d += SmokeAt(0, at + _RgShadeSun.xyz * ((40 + k * 110) / _RgShadeSun.y)) * 90;
        return 1 - exp(-d * 1.2);
    }

    // What the water mirrors, and what shows through it from below.
    float4 DomeSky(v2f_img i) : SV_Target
    {
        float3 c = tex2Dlod(_MainTex, float4(i.uv, 0, 0)).rgb, v = DomeDir(i.uv);
        // From below, the game brightens this picture a lot, so clouds need headroom to keep their shape.
        float below = smoothstep(0.5, -0.5, World(0).y);
        c = lerp(c, SkyTint(c, v), 1 - 0.5 * below);
        float4 cl = tex2Dlod(_RgDome, float4(i.uv, 0, 0));
        return float4(saturate(c * cl.a + cl.rgb * lerp(1, float3(0.46, 0.54, 0.64), below)), 1);    // the game's own picture stops at 1 too
    }

    float4 Sky(v2f i) : SV_Target
    {
        float3 c = tex2Dlod(_RgIn, float4(i.uv, 0, 0)).rgb;
        float eye = EyeRaw(i.uv);
        float3 v = SkyDir(i.uv), S = _RgSkySun.xyz;
        if (eye < SKY) return float4(CloudBank(c, i.uv, eye, v), 1);
        float toSun = saturate(dot(v, S)), low = _RgCloud.z, night = _RgCloud.w;
        c = SkyTint(c, v);

        // Planet: sharper, with a day and a night side and a thin atmosphere on the lit limb.
        float3 M = _RgPlanet.xyz;
        float pc = dot(v, M), R = sqrt(1 - _RgPlanet.w * _RgPlanet.w), ang = acos(clamp(pc, -1, 1)) - acos(_RgPlanet.w);
        float disc = smoothstep(0.002, -0.002, ang);
        float3 limb = normalize(v - M * pc + 1e-5);
        float edge = saturate(sqrt(saturate(1 - pc * pc)) / R);
        float3 N = limb * edge - M * sqrt(1 - edge * edge);
        float day = smoothstep(-0.25, 0.45, dot(N, S));
        if (disc > 0)
        {
            float2 t = _ScreenParams.zw - 1;
            float3 soft = (tex2Dlod(_RgIn, float4(i.uv + t * float2(1.5, 0), 0, 0)).rgb + tex2Dlod(_RgIn, float4(i.uv - t * float2(1.5, 0), 0, 0)).rgb
                         + tex2Dlod(_RgIn, float4(i.uv + t * float2(0, 1.5), 0, 0)).rgb + tex2Dlod(_RgIn, float4(i.uv - t * float2(0, 1.5), 0, 0)).rgb) / 4;
            c += (c - soft) * 1.2 * disc * smoothstep(1, 0.9, edge);
            c = max(c, 0);
            c *= 1 + disc * night * lerp(0.7, 2.6, day);
            // At dusk it turns solid: rose where the sun still reaches it, deep blue in its own shadow.
            float mark = clamp(Lum(tex2Dlod(_RgIn, float4(i.uv, 0, 0)).rgb) / (Lum(soft) + 0.01), 0.45, 1.8);
            c = lerp(c, lerp(float3(0.035, 0.09, 0.2), float3(0.85, 0.3, 0.33), smoothstep(-0.05, 0.8, dot(N, S))) * mark, disc * low * low * 0.6 * smoothstep(0, 0.25, v.y));
        }
        if (disc > 0 && _RgDay.z > 0)
        {
            // By day only its lit side stands out; the rest is lost in the bright air in front of it.
            // Cloud belts bent by slow swirls. The game's own surface is too faint by day to build on.
            float3 q = N + (tex3Dlod(_RgNoise, float4(N * 0.35 + 0.1, 0)).rgb - 0.5) * 0.55;
            float lat = dot(q, normalize(float3(0.35, 0.9, 0.1)));
            float bands = tex3Dlod(_RgNoise, float4(lat * 0.9, 0.3, 0.6, 0)).r * 0.7 + tex3Dlod(_RgNoise, float4(q * float3(0.5, 1.6, 0.5), 0)).r * 0.3;
            float mark = 0.75 + 0.5 * smoothstep(0.3, 0.65, tex3Dlod(_RgNoise, float4(q * float3(1.2, 3.5, 1.2) + 0.4, 0)).r);
            float lit = smoothstep(-0.1, 0.9, dot(N, S));
            c = lerp(c, c * 0.8 + lerp(float3(0.6, 0.62, 0.68), float3(1.25, 1.0, 0.82), smoothstep(0.38, 0.56, bands)) * lit * mark, disc * _RgDay.z * 0.85 * smoothstep(0.02, 0.3, v.y));
        }
        float rim = disc * pow(edge, 6) + (1 - disc) * exp(-max(ang, 0) * 70);
        c += lerp(float3(0.35, 0.6, 1) * 0.12, float3(1, 0.5, 0.22) * 0.09, max(night, low * 0.6)) * rim * lerp(0.3, 1, day);
        c += float3(1, 0.5, 0.22) * night * (1 - disc) * exp(-max(ang, 0) * 6) * 0.012;

        if (_RgRings > 0 && pc > 0)
        {
            // Flat ellipse centred on the planet, seen without perspective: at this size true perspective
            // brings the near half almost to the camera.
            float3 T = normalize(cross(M, float3(0, 1, 0))), U = cross(T, M);
            float3 axis = normalize(M * -0.3 + U * 0.8 + T * 0.45);
            float3 o = v / pc - M;
            float s = -dot(o, axis) / dot(M, axis);      // above 0: beyond the planet
            float3 q = o + M * s;
            float rr = length(q) / (R / _RgPlanet.w);
            if (rr > 1.3 && rr < 3 && (disc < 0.5 || s < 0))
            {
                float broad = tex3Dlod(_RgNoise, float4(rr * 0.4, 0.3, 0.7, 0)).r, fine = tex3Dlod(_RgNoise, float4(rr * 2.3, 0.1, 0.2, 0)).g;
                float dens = (0.3 + 0.55 * smoothstep(0.2, 0.55, broad)) * (0.75 + 0.25 * smoothstep(0.35, 0.75, fine)) * smoothstep(1.3, 1.42, rr) * smoothstep(3, 2.3, rr);
                dens *= 1 - 0.85 * smoothstep(0.03, 0.01, abs(rr - 2.05));    // one clean gap
                float3 tone = lerp(float3(1, 0.62, 0.55), float3(0.62, 0.78, 1), smoothstep(0.35, 0.7, tex3Dlod(_RgNoise, float4(rr * 0.8, 0.6, 0.4, 0)).g));
                // At night the planet itself lights them, most of all close in.
                float3 lit = tone * lerp(lerp(0.5, 0.42, low), 0.14, night) + float3(1, 0.5, 0.22) * night * 0.3 * exp(-(rr - 1.3) * 1.6);
                c = lerp(c, lit * _RgRings + c * 0.35, dens * lerp(0.4, 0.75, max(low, night)));
            }
        }

        float dark = max(night, low * low * 0.3 * smoothstep(0.15, 0.6, v.y));   // the first stars come out at dusk
        if (dark > 0.01 && disc < 1)
        {
            // Stars on a cube grid; a hazy band of faint ones runs across the sky.
            float3 axis = normalize(float3(0.4, 0.35, -0.85));
            float milky = exp(-pow(dot(v, axis) * 3.2, 2)) * (0.35 + tex3Dlod(_RgNoise, float4(v * 0.8, 0)).r * 0.65);
            // Nebula clouds along the band, teal into magenta.
            float neb = tex3Dlod(_RgNoise, float4(v * 0.55 + 0.2, 0)).r, hue = tex3Dlod(_RgNoise, float4(v * 0.3 + 0.6, 0)).r;
            float3 nebula = lerp(float3(0.10, 0.42, 0.5), float3(0.55, 0.14, 0.42), smoothstep(0.3, 0.6, hue)) * pow(neb, 2.5) * (milky + 0.12) * 0.4;
            float stars = 0; float3 tone = 1;
            for (int k = 0; k < 2; k++)
            {
                float3 g = v * (k ? 210 : 110), cell = floor(g);
                float r = Hash1(cell);
                float need = k ? 0.94 - milky * 0.16 : 0.965;
                if (r < need) continue;
                float3 at = cell + 0.5 + (float3(Hash1(cell + 7), Hash1(cell + 13), Hash1(cell + 29)) - 0.5) * 0.5;
                float d = length(cross(normalize(at), g));
                float size = Hash1(cell + 41);
                stars += smoothstep(0.17, 0, d) * (0.2 + pow(size, 5) * 2.2) * (0.8 + 0.2 * sin(_RgTime * 2 + r * 900));
                tone = lerp(float3(1, 0.8, 0.62), float3(0.7, 0.84, 1), Hash1(cell + 53));
            }
            c += (stars * tone + nebula + milky * float3(0.02, 0.022, 0.034)) * dark * (1 - disc) * smoothstep(0, 0.12, v.y);
        }
        if (_RgEvents.w > 0)
        {
            // Shooting star: bright head, tail trailing back along its path.
            float3 d = v - _RgMeteorA.xyz;
            float back = -dot(d, _RgMeteorB.xyz), off = length(d + _RgMeteorB.xyz * back);
            if (back > 0 && dot(v, _RgMeteorA.xyz) > 0)
                c += float3(0.8, 0.95, 1) * _RgEvents.w * exp(-back * 14) * smoothstep(0.0022, 0, off) * 2;
        }
        // Sun disc.
        c += lerp(float3(1, 0.93, 0.8), float3(1, 0.45, 0.14), low) * smoothstep(0.99993, 0.99997, toSun) * 14 * (1 - night);

        if (_RgSkySun.w > 0)
        {
            float4 cl = tex2Dlod(_RgClouds, float4(i.uv, 0, 0));
            if (cl.a < 0) cl = float4(0, 0, 0, 1);
            float bank = _RgEvents.y * smoothstep(0.55, 0.95, dot(normalize(v.xz), _RgStorm.xz)) * smoothstep(0.7, 0.1, v.y);
            c = c * (1 - 0.6 * bank) * cl.a + cl.rgb;
        }
        return float4(CloudBank(c, i.uv, 1e6, v), 1);
    }

    // Light from the sun or planet broken up by waves: a glittering path below it, scattered light elsewhere.
    float3 SeaLight(float3 v, float3 at, float dist)
    {
        float2 w = at.xz + _RgTime * float2(0.9, 0.6);
        float3 n = tex3Dlod(_RgNoise, float4(w / 60, _RgTime * 0.03, 0)).rgb + tex3Dlod(_RgNoise, float4(w.yx / 17, _RgTime * 0.07, 0)).grb;
        float2 slope = (n.xy - 1) * 0.55 * saturate(150 / dist + 0.25);
        float3 r = reflect(v, normalize(float3(slope.x, 1, slope.y)));
        float3 S = _RgSkySun.xyz, M = _RgPlanet.xyz;
        float near = smoothstep(8, 60, dist);
        // Fires draw long broken streaks towards the viewer.
        float3 fire = 0;
        if (_RgWind.w > 0)
        {
            for (int i = 0; i < FIRES; i++)
            {
                float3 d = _RgFire[i].xyz + float3(0, _RgFireFx[i].y * 0.5, 0) - at;
                fire += _RgFireFx[i].z * lerp(0.15, 1, _RgFireSeen[i]) * pow(saturate(dot(r, normalize(d))), 60) * saturate(_RgFire[i].w * _RgFire[i].w * 60 / dot(d, d));
            }
            fire = fire * float3(1, 0.36, 0.09) * 0.7 + FireLight(at, 0) * 0.05 * (0.4 + n.x);
            if (_RgBeamA.w + _RgBeamB.w > 0) fire += BeamGlow(at, r, 1e5) * 0.35;
            // The shock wave tears a ring of spray off the sea.
            float ring = (length(at.xz - _RgBlast.xz) - _RgBlastFx.z) / 45;
            if (_RgBlastFx.w > 0 && ring < 2) fire += (_RgCloudLight.rgb + _RgCloudSky.rgb) * _RgBlastFx.w * exp(ring > 0 ? -ring * ring * 9 : ring * 0.9) * 0.7 * smoothstep(0.1, 0.5, n.x * n.y);
        }
        // Finer facets for the hard sparkle of a high sun.
        float3 sharp = lerp(n * 0.5, tex3Dlod(_RgNoise, float4(w / 5.5, _RgTime * 0.16, 0)).rgb, 0.5);
        float sun = pow(saturate(dot(r, S)), 90) * _RgCloud.z * smoothstep(-0.03, 0.02, S.y);
        float moon = smoothstep(0.75, 1, dot(r, M)) * _RgCloud.w * smoothstep(-0.1, 0.1, M.y);
        return (fire + float3(1, 0.42, 0.13) * sun * 1.3 + float3(1, 0.36, 0.14) * moon * 0.05 + float3(0.35, 0.4, 0.8) * _RgCloud.w * 0.004
            + float3(1, 0.93, 0.8) * _RgDay.z * _RgSkyFx.z * 9 * pow(saturate(dot(reflect(v, normalize(float3((sharp.x - 0.5) * 0.9, 1, (sharp.y - 0.5) * 0.9))), S)), 220) * exp(-dist / 900)
            + float3(1, 0.45, 0.18) * _RgCloud.z * pow(1 - saturate(-v.y), 6) * (0.4 + 0.6 * smoothstep(-0.2, 0.9, dot(normalize(v.xz), normalize(S.xz)))) * saturate(0.5 + slope.x * 2) * 0.12) * near;
    }

    // A slanted cut through the noise block never lines up with itself again, unlike the game's square patch of waves.
    float3 SeaNoise(float2 p, float size, float t) { return tex3Dlod(_RgNoise, float4(p / size, dot(p, float2(0.371, 0.227)) / size + t, 0)).rgb; }

    // Farther out the game repeats one patch of waves all the way to the horizon. This takes over there:
    // the same water with the pattern averaged away, and waves of several sizes and a long swell drawn on top.
    // Colour only, so whatever floats still sits right.
    float4 OpenSea(float2 uv, float3 v, float3 cam, float sea, float dist, float3 air)
    {
        // From up high the pattern shows close by too.
        float high = smoothstep(10, 50, cam.y);
        float W = smoothstep(45 * (1 - high), lerp(260, 70, high), sea) * smoothstep(3, 18, dist - sea) * _RgSkyFx.w;
        if (W <= 0) return 0;
        // Only water goes into the average, not hulls, hands or sky.
        float2 r = float2(0.05 * _RgProj.x / _RgProj.y, min(0.05, -v.y * _RgProj.y * 0.2));
        float4 sum = float4(tex2Dlod(_RgGlow, float4(uv, 0, 3)).rgb, 1) * 0.5;
        for (int k = 0; k < 14; k++)
        {
            float2 q = uv + r * sqrt((k + 0.5) / 14) * float2(cos(k * 2.399963), sin(k * 2.399963));
            float3 d = SkyDir(q);
            bool wet = d.y < -0.001 && EyeRaw(q) * length(ViewPos(q, 1)) > cam.y / -d.y;
            if (wet && all(q == saturate(q))) sum += float4(tex2Dlod(_RgGlow, float4(q, 0, 4)).rgb, 1);
        }
        float3 base = sum.rgb / sum.w;

        const float2 wind = float2(0.861, 0.509);
        float2 at = (cam + v * sea).xz, side = float2(-wind.y, wind.x);
        // Waves smaller than a pixel would only flicker.
        float foot = sea * sqrt(sea / cam.y) * _RgSize.w / _RgProj.y;
        // Waves from long swell down to chop, the short ones coming from ever more directions.
        // Their lengths share no common multiple, so the sum never repeats.
        float2 bent = at + (SeaNoise(at, 1900, 0.2).rg - 0.5) * 60, slope = 0;
        // Gusts whip up the chop in patches drawn out along the wind and leave slicks between them.
        float2 blown = float2(dot(at, wind) / 2.6, dot(at, side)) - float2(_RgTime * 2, 0);
        float gust = 0.65 + smoothstep(0.32, 0.6, SeaNoise(blown, 520, 0.6 + _RgTime * 0.002).r);
        float len = 230;
        for (int m = 0; m < 30; m++)
        {
            float q = m / 29.0, a = (frac(m * 0.61803399 + 0.31) - 0.5) * (1 + 3.6 * q), turn = 6.2831853 / len;
            float2 dir = wind * cos(a) + side * sin(a);
            float ph = dot(bent, dir) * turn + m * 2.4 - _RgTime * sqrt(9.8 * turn);
            // Narrow crests, wide troughs.
            slope += dir * cos(ph) * exp(sin(ph) - 1) * (0.05 + 0.19 * q) * (q > 0.3 ? gust : 1) * saturate(1.4 - foot * 4 / len);
            len *= 0.83;
        }

        float3 n = normalize(float3(slope.x, 1, slope.y));
        float face = dot(-v, n), c = 0.5 * (face + sqrt(face * face + 0.02));
        // The mirrored sky. Ripples too small to draw blur it, or clouds in it would look like marble.
        float3 u = reflect(v, n);
        u = normalize(float3(u.x, abs(u.y) + 0.17, u.z));
        float4 cl = _RgDomeOn > 0 ? tex2Dlod(_RgDome, float4(DomeUV(u), 0, 5.5)) : float4(0, 0, 0, 1);
        float3 sky = air * lerp(1, 0.5, u.y) * cl.a + cl.rgb, S = _RgSkySun.xyz;
        // Slopes that face us show the dark water below, slopes that face the sun shine through.
        float lit = exp(1.5 * dot(slope, S.xz) * saturate(S.y * 4) - 1.7 * dot(slope, v.xz));
        lit = lit / (1 + 0.35 * lit) * 1.35;
        float3 col = lerp(base * lit * lerp(1, float3(0.9, 1.05, 0.95), saturate(lit - 1)), sky, 0.03 + 0.62 * pow(1 - saturate(c), 4.5));
        return float4(col, W);
    }

    // Distant sea and land fade into the colour of the sky behind them, which softens the horizon and gives scale.
    float4 SeaHaze(v2f_img i) : SV_Target
    {
        float3 v = SkyDir(i.uv), cam = World(0);
        if (cam.y <= 0.2) return 0;
        float along = dot(v, -normalize(mul((float3x3)_RgCamToWorld, float3(0, 0, 1))));
        float eye = EyeRaw(i.uv), dist = eye / along, sea = v.y < 0 ? cam.y / -v.y : 1e6;
        bool water = sea < dist;
        bool open = !water && eye >= SKY;
        // Darkest of a few heights: a fire or the sun on the horizon must not smear into a vertical line.
        float3 air = 100;
        for (int k = 0; k < 3; k++)
        {
            float4 p = mul(_RgCloudPrev, float4(normalize(float3(v.x, 0.03 + k * 0.05, v.z)), 0));
            air = min(air, tex2Dlod(_RgGlow, float4(saturate(p.xy / p.w * 0.5 + 0.5), 0, 6)).rgb);
        }
        // Nor an explosion.
        air = min(air, lerp(lerp(2, 0.1, _RgCloud.w), lerp(0.6, 0.05, _RgCloud.w), _RgBlast.w > 0 ? saturate(_RgBlastFx.x * 20) : 0));
        float a = (water ? 1 - exp(-sea / 700) : (1 - exp(-dist / 2600)) * exp(-max(cam.y + v.y * dist, 0) / 260)) * _RgSea * _RgMood.x;
        if (open) a = 0;
        // At a low angle the sea mirrors the sky; at dusk the game leaves it green instead.
        if (water) a = max(a, _RgCloud.z * 0.6 * pow(1 - saturate(-v.y), 5) * _RgMood.x * smoothstep(5, 60, sea));
        // By day it also picks up the bright air low down, so it doesn't run out into one flat blue.
        if (water) a = max(a, _RgDay.z * _RgSkyFx.z * 0.4 * pow(1 - saturate(-v.y), 9) * smoothstep(40, 400, sea));
        float shade = open || _RgShadeAt.w <= 0 ? 0 : CloudBlock(cam + v * min(sea, dist)) * _RgSkyFx.y * (1 - _RgCloud.w) * (1 - 0.5 * _RgCloud.z) * exp(-min(sea, dist) / 12000);
        float3 light = water ? SeaLight(v, cam + v * sea, sea) * (1 - a) * (1 - shade) : 0;
        if (water && _RgSkyFx.z > 0)
        {
            // Gusts darken the sea in broad, soft patches.
            float2 at = (cam + v * sea).xz, drift = _RgTime * float2(2.2, 1.3);
            float gust = tex3Dlod(_RgNoise, float4((at + drift) / 900, 0.4, 0)).r * 0.6 + tex3Dlod(_RgNoise, float4((at + drift * 0.6) / 230, 0.7, 0)).r * 0.4;
            float rough = smoothstep(0.25, 0.7, gust);
            shade = 1 - (1 - shade) * (1 - lerp(0.4, 0.2, _RgSkyFx.w) * rough * smoothstep(40, 300, sea) * exp(-sea / 5000) * _RgSkyFx.z);
        }
        float4 far = water && _RgSkyFx.w > 0 ? OpenSea(i.uv, v, cam, sea, dist, air) : 0;
        // Sunbeams: haze below the clouds lights up where the sun gets through and stays dim where it doesn't.
        if (_RgSkyFx.x > 0 && _RgShadeAt.w > 0 && _RgCloud.w < 1)
        {
            float reach = min(min(sea, dist), min((CLOUD_LOW - cam.y) / max(v.y, 1e-3), 10000)), lit = 0;
            float jitter = IGN(i.pos.xy + 5.588238 * fmod(_RgFrame, 64));
            for (int k = 0; k < 14; k++) lit += 1 - CloudBlock(cam + v * reach * (k + jitter) / 14);
            lit /= 14;
            float toSun = min(HG(dot(v, _RgSkySun.xyz), 0.7), 5) * 0.2;
            float fog = (1 - exp(-reach / 3500)) * _RgSkyFx.x * (1 - _RgCloud.w);
            light += _RgCloudLight.rgb * fog * lit * lit * (0.02 + 0.4 * toSun);
            shade = 1 - (1 - shade) * (1 - saturate(fog * (1 - lit) * (0.35 + 0.8 * toSun)));
        }
        // Flames leave no depth, so they look like water here. Nothing else out there is that bright and red, except at sunset.
        float3 here = water ? tex2Dlod(_RgGlow, float4(i.uv, 0, 0)).rgb : 0;
        float keep = 1 - smoothstep(0.2, 0.5, here.r - 1.2 * here.b) * (1 - _RgCloud.z);
        return keep * float4(((air * a + far.rgb * far.a * (1 - a)) * (1 - shade) + light) * tex2Dlod(_RgExposure, 0.5).r, 1 - (1 - a) * (1 - shade) * (1 - far.a));
    }

    // ---- Reflections: one ray per half-size pixel, averaged over frames
    sampler2D _CameraGBufferTexture1, _CameraReflectionsTexture, _RgReflHist, _RgRefl;

    float4 Reflect(v2f i) : SV_Target
    {
        float eye = Eye(i.uv, 0);
        if (eye > 150) return 0;
        float smooth = tex2Dlod(_CameraGBufferTexture1, float4(i.uv, 0, 0)).a;
        if (smooth < 0.58) return 0;
        float3 P = ViewPos(i.uv, eye), V = normalize(P);
        float3 N = normalize(mul((float3x3)_RgWorldToCam, WorldNormal(i.uv)));
        float f = fmod(_RgFrame, 64);
        float n1 = IGN(i.pos.xy + 5.588238 * f), n2 = frac(IGN(i.pos.yx + 31.0) + f * 0.61803399), n3 = frac(n1 * 7.31 + n2);
        // GGX half vector, tail trimmed: the rarest directions only add noise.
        float rough = (1 - smooth) * (1 - smooth), x = n1 * 0.75;
        float ct = sqrt((1 - x) / (1 + (rough * rough - 1) * x)), st = sqrt(1 - ct * ct), ph = 6.2831853 * n2;
        float3 T = normalize(cross(N, abs(N.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0))), B = cross(N, T);
        float3 R = reflect(V, normalize(T * st * cos(ph) + B * st * sin(ph) + N * ct));
        if (dot(R, N) <= 0.02) return 0;

        float3 start = P + N * eye * 0.003;
        const int STEP = 28;
        float t = 0, last = 0, reach = min(4 + eye * 1.5, 60);
        float2 uv = 0; bool hit = false;
        for (int s = 0; s < STEP && !hit; s++)
        {
            float g = (s + n3) / STEP;
            last = t; t = g * g * reach + 0.02;
            float3 q = start + R * t;
            if (q.z > -0.05) return 0;
            uv = (q.xy / -q.z * _RgProj.xy - _RgProj.zw) * 0.5 + 0.5;
            if (any(uv != saturate(uv))) return 0;
            float behind = -q.z - Eye(uv, 0);
            hit = behind > 0.002 * -q.z && behind < max((t - last) * 1.5, 0.12);
        }
        if (!hit) return 0;
        for (int k = 0; k < 5; k++)
        {
            float mid = (last + t) * 0.5; float3 q = start + R * mid;
            float2 m = (q.xy / -q.z * _RgProj.xy - _RgProj.zw) * 0.5 + 0.5;
            if (-q.z > Eye(m, 0)) { t = mid; uv = m; } else last = mid;
        }
        // Seen from behind, the surface we hit has no colour to give.
        if (dot(mul((float3x3)_RgWorldToCam, WorldNormal(uv)), R) > 0.15) return 0;
        float2 e = smoothstep(0, 0.1, uv) * smoothstep(1, 0.9, uv);
        float conf = e.x * e.y * smoothstep(1, 0.7, t / reach) * smoothstep(0.58, 0.72, smooth) * saturate(1.2 - R.z * 1.2);
        float3 c = tex2Dlod(_RgScene, float4(uv, 0, clamp(log2(1 + rough * t / eye * 40), 0, 4))).rgb;
        c = min(c * Absorb(t), 6);
        // Bright specks would crawl through the average; weigh them down here and back up when applied.
        return float4(c / (1 + Lum(c)), 1) * conf;
    }

    float4 ReflectTemporal(v2f i) : SV_Target
    {
        float4 c = tex2Dlod(_RgIn, float4(i.uv, 0, 0)), m1 = 0, m2 = 0;
        float eye = Eye(i.uv, 0);
        if (eye > SKY) return 0;
        for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            float4 s = tex2Dlod(_RgIn, float4(i.uv + float2(x, y) * _RgSize.zw * 1.5, 0, 0));
            m1 += s; m2 += s * s;
        }
        m1 /= 9;
        float4 dev = sqrt(max(m2 / 9 - m1 * m1, 0));
        float4 p = mul(_RgPrevVP, float4(World(ViewPos(i.uv, eye)), 1));
        float2 puv = p.xy / p.w * 0.5 + 0.5;
        if (_RgReset > 0.5 || p.w <= 0 || any(puv != saturate(puv))) return m1;
        float4 h = tex2Dlod(_RgReflHist, float4(puv, 0, 0));
        // Old values may only differ as far as the neighbourhood does, so nothing drags behind.
        h = clamp(h == h ? h : m1, m1 - dev * 1.25, m1 + dev * 1.25);
        float moved = length((puv - i.uv) * _RgSize.xy);
        return lerp(h, lerp(c, m1, 0.5), lerp(0.06, 0.2, saturate(moved / 8)));
    }

    float4 ReflectApply(v2f i) : SV_Target
    {
        float4 c = tex2Dlod(_RgIn, float4(i.uv, 0, 0));
        float eye = EyeRaw(i.uv);
        if (eye > 150) return c;
        float4 spec = tex2Dlod(_CameraGBufferTexture1, float4(i.uv, 0, 0));
        if (spec.a < 0.58) return c;
        float4 r = 0; float ws = 1e-4;
        for (int k = 0; k < 5; k++)
        {
            float2 uv = i.uv + (k == 0 ? 0 : float2(k & 1 ? 1 : -1, k & 2 ? 1 : -1)) * _RgSize.zw * (0.5 + 3 * (1 - spec.a));
            float w = exp(-abs(Eye(uv, 0) - eye) * 30 / eye) * pow(saturate(dot(WorldNormal(uv), WorldNormal(i.uv))), 32);
            r += tex2Dlod(_RgRefl, float4(uv, 0, 0)) * w; ws += w;
        }
        r /= ws;
        if (r.a < 0.004) return c;
        float3 col = r.rgb / r.a; col /= max(1 - Lum(col), 0.1);
        float3 V = normalize(World(ViewPos(i.uv, eye)) - World(0));
        float rough = (1 - spec.a) * (1 - spec.a), nv = saturate(dot(WorldNormal(i.uv), -V));
        float grazing = saturate(spec.a + max(spec.r, max(spec.g, spec.b)));
        float3 F = lerp(spec.rgb, grazing, pow(1 - nv, 5)) / (rough * rough + 1);
        // Takes the place of the probe reflection the game already added.
        c.rgb = max(c.rgb + r.a * saturate(_RgReflect) * (col * F * max(_RgReflect, 1) - tex2Dlod(_CameraReflectionsTexture, float4(i.uv, 0, 0)).rgb), 0);
        return c;
    }

    float4 _RgShimmer[FIRES];        // screen position, width, strength
    float4 Grade(v2f_img i) : SV_Target
    {
        float2 e = _MainTex_TexelSize.xy;
        // Hot air above the ship's fires makes whatever is behind it swim.
        for (int f = 0; f < FIRES; f++)
        {
            float4 h = _RgShimmer[f];
            if (h.w <= 0) continue;
            float2 d = (i.uv - h.xy) * float2(_ScreenParams.x / _ScreenParams.y, 1) / h.z;
            d.y -= clamp(d.y, 0, 2.5);
            float k = h.w * saturate(1 - dot(d, d));
            if (k > 0) i.uv += (tex3Dlod(_RgNoise, float4(i.uv * float2(1.8, 1) * 0.9 / h.z - float2(0, _RgWind.z * 0.35), _RgWind.z * 0.15, 0)).rg - 0.5) * k * h.z * 0.09;
        }
        float3 c = Tap(i.uv);
        // Distant terrain goes soft. Near pixels are skipped so they don't bleed outward.
        float eye = EyeRaw(i.uv), soft = eye < SKY ? smoothstep(30, 140, eye) * _RgFx.w : 0;
        if (soft > 0.05)
        {
            float3 sum = c; float ws = 1;
            for (int k = 0; k < 10; k++)
            {
                float a = k * 2.399963, rad = sqrt((k + 0.5) / 10) * 3 * soft;
                float2 uv = i.uv + float2(cos(a), sin(a)) * rad * e;
                float w = EyeRaw(uv) > 30;
                sum += Tap(uv) * w; ws += w;
            }
            c = sum / ws;
        }
        // Contrast-adaptive sharpening (after AMD CAS): backs off where edges are already strong.
        float3 a = Tap(i.uv + float2(e.x, 0)), b = Tap(i.uv - float2(e.x, 0)),
               d = Tap(i.uv + float2(0, e.y)), g = Tap(i.uv - float2(0, e.y));
        float3 lo = min(c, min(min(a, b), min(d, g))), hi = max(c, max(max(a, b), max(d, g)));
        float3 w = sqrt(saturate(min(lo, 1 - hi) / max(hi, 1e-4))) * -0.2 * _RgGrade.x * saturate(1 - soft);
        c = saturate((c + (a + b + d + g) * w) / (1 + 4 * w));

        float3 s = LinearToGammaSpace(c);
        float l = Lum(s);
        float3 curve = s * s * (3 - 2 * s) - s;
        s += (curve > 0 ? curve : curve * smoothstep(0.1, 0.45, l)) * _RgGrade.y;   // S-curve that leaves shadows alone
        l = Lum(s);
        float sat = max(s.r, max(s.g, s.b)) - min(s.r, min(s.g, s.b));
        s = lerp(l, s, 1 + _RgGrade.z * (1 - sat));                          // vibrance: dull colours first
        s += _RgGrade2.y * lerp(float3(-0.02, 0.005, 0.02), float3(0.025, 0.008, -0.02), smoothstep(0.1, 0.8, l)) * l;
        // Stock dusk and kelp water runs to neon green; ease it toward sea green.
        float neon = saturate((s.g - max(s.r, s.b)) / (s.g + 0.05) * 1.6 - 0.35) * _RgMood.w * _RgMood.x * smoothstep(0.1, 1.5, -World(0).y) * (1 - LivingAt(i.uv));
        s = lerp(s, float3(Lum(s) * 0.55, s.g * 0.82, max(s.b, s.g * 0.6)), neon * 0.8);
        float2 v = (i.uv - 0.5) * 1.3;
        s *= 1 - _RgGrade.w * smoothstep(0.25, 1.1, dot(v, v) * 1.6);
        s += (IGN(i.pos.xy + 5.588238 * fmod(_RgFrame, 64)) - 0.5) * (_RgGrade2.x + 1 / 255.0);
        return float4(GammaToLinearSpace(saturate(s)), 1);
    }

    float4 Debug(v2f_img i) : SV_Target
    {
        float4 g = tex2Dlod(_RgIn, float4(i.uv, 0, 0));
        float eye = EyeRaw(i.uv);
        if (_RgDebug < 1.5) return pow(saturate(g.a), _RgParams.w);
        if (_RgDebug < 2.5) return float4(g.rgb * _RgParams.z, 1);
        if (_RgDebug < 3.5) return eye > SKY ? 0 : float4(Probes(World(ViewPos(i.uv, eye)), WorldNormal(i.uv)) * _RgParams.z, 1);
        if (_RgDebug < 4.5) return float4(g.rgb * 4, 1);
        if (_RgDebug > 5.5) return tex2Dlod(_RgLivingMask, float4(i.uv, 0, 0)).r;
        return float4(abs(tex2Dlod(_CameraMotionVectorsTexture, float4(i.uv, 0, 0)).xy) * 20, 0, 1);
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment DepthPass
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Capture
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Trace
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Temporal
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Blur
            ENDCG }
        Pass { Blend One SrcAlpha, Zero One CGPROGRAM
            #pragma vertex vert
            #pragma fragment Apply
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment SunShafts
            ENDCG }
        Pass { Blend One One CGPROGRAM
            #pragma vertex vert
            #pragma fragment Lamps
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment ShaftBlur
            ENDCG }
        Pass { Blend One One, Zero One CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment AddMain
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Copy
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment Grade
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment Debug
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Surface
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Ambient
            ENDCG }
        Pass { Blend DstColor Zero, Zero One CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment Mood
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment Exposure
            ENDCG }
        Pass { Blend One One, Zero One CGPROGRAM
            #pragma vertex SnowVert
            #pragma fragment Snow
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Clouds
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Sky
            ENDCG }
        Pass { Blend One OneMinusSrcAlpha, Zero One CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment SeaHaze
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment LampMap
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Reflect
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment ReflectTemporal
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment ReflectApply
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Living
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment DomeClouds
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment DomeSky
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment CloudShadeMap
            ENDCG }
        Pass { CGPROGRAM
            #pragma vertex vert
            #pragma fragment Smoke
            ENDCG }
        Pass { Blend One OneMinusSrcAlpha, Zero One CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment SmokeAdd
            ENDCG }
    }
}
