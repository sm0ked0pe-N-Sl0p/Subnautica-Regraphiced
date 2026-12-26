using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace Regraphiced
{
    // Lives on the main camera and runs every pass in GI.shader / GIVolume.compute.
    // Bounce light goes in before the water fog so the fog absorbs it like any other light.
    // Shafts go in last, after the fog: they carry their own absorption for the distance they sit at,
    // and the fog would absorb them again over the whole distance to the surface behind them.
    class GiRenderer : MonoBehaviour
    {
        enum Pass { Depth, Capture, Trace, Temporal, Blur, Apply, SunShafts, Lamps, ShaftBlur, Add, Copy, Grade, Debug, Surface, Ambient, Mood, Exposure, Snow, Clouds, Sky, SeaHaze, LampMap, Reflect, ReflectTemporal, ReflectApply, Living, DomeClouds, DomeSky, CloudShadeMap, Smoke, SmokeAdd }

        static int Id(string s) => Shader.PropertyToID(s);
        static readonly int In = Id("_RgIn"), Copied = Id("_RgCopy"), Bank = Id("_RgBank"), TraceId = Id("_RgTrace"), Hist = Id("_RgHist"),
            HistMeta = Id("_RgHistMeta"), Scene = Id("_RgScene"), DepthId = Id("_RgDepth"), Step = Id("_RgStep"),
            BlurA = Id("_RgBlurA"), BlurB = Id("_RgBlurB"), Glow = Id("_RgGlow"), Fogged = Id("_RgFogged"),
            SunShadow = Id("_RgSunShadow"), Copy1 = Id("_RgCopy1"), Copy2 = Id("_RgCopy2"), ExposureId = Id("_RgExposure"), Cookie = Id("_RgCookie"), Shafts = Id("_RgShafts"),
            CloudId = Id("_RgClouds"), CloudHist = Id("_RgCloudHist");
        static readonly int[] ProbeIds = { Id("_RgProbeR"), Id("_RgProbeG"), Id("_RgProbeB") };
        static readonly string[] ProbeIn = { "_ProbeRIn", "_ProbeGIn", "_ProbeBIn" }, ProbeOut = { "_ProbeROut", "_ProbeGOut", "_ProbeBOut" };

        // Must match GIVolume.compute.
        static readonly Vector3Int Probes = new Vector3Int(32, 24, 32), Voxels = new Vector3Int(64, 48, 64);
        const float Spacing = 2;
        const int MaxLamps = 8;

        class Lamp { public Light light; public float weight; public bool chosen; }

        // Matched by the start of the biome name; first hit wins.
        class Style
        {
            public string prefix; public Vector3 tint, haze; public float clarity, lift, glow; public bool below;
            public Style(string p, float r, float g, float b, float clarity, float lift, float glow)
            { prefix = p; tint = new Vector3(r, g, b); this.clarity = clarity; this.lift = lift; this.glow = glow; }
        }
        static readonly Vector3 Ghost = new Vector3(0.012f, 0.1f, 0.12f), Ember = new Vector3(0.17f, 0.04f, 0.007f), Violet = new Vector3(0.05f, 0.03f, 0.13f);
        static readonly Style[] Styles =
        {
            new Style("kelpforest", 1.1f, 1, 1.05f, 0.8f, 1.2f, 0.3f),
            new Style("lostriver", 0.8f, 1, 1.3f, 0, 2.2f, 1.6f) { haze = Ghost },          // clear water exposes chunk edges under the brine
            new Style("precursor_lostriver", 0.8f, 1, 1.3f, 0, 2.2f, 1.6f) { haze = Ghost },
            new Style("ilz", 1.2f, 1.05f, 0.8f, 0.5f, 2.5f, 2) { below = true, haze = Ember },
            new Style("alz", 1.2f, 1.05f, 0.8f, 0.5f, 2.5f, 2) { below = true, haze = Ember },
            new Style("lava", 1.2f, 1.05f, 0.8f, 0.5f, 2.5f, 2) { below = true, haze = Ember },
            new Style("inactivelava", 1.5f, 0.85f, 0.6f, 0.5f, 2.5f, 2) { haze = Ember * 0.5f },
            new Style("jellyshroom", 1.3f, 0.85f, 1.3f, 0.7f, 2.2f, 1.5f) { haze = new Vector3(0.04f, 0.008f, 0.045f) },
            new Style("mushroomforest", 1.1f, 1.02f, 1, 1, 1.2f, 1),
            new Style("bloodkelp", 1.15f, 0.9f, 1, 1, 1.6f, 1.4f) { haze = new Vector3(0.022f, 0.006f, 0.012f) },
            new Style("grandreef", 0.95f, 1, 1.05f, 1, 1.4f, 1.2f) { haze = Violet },
            new Style("deepgrandreef", 0.95f, 1, 1.05f, 1, 1.6f, 1.2f) { haze = Violet },
            new Style("kooshzone", 1.1f, 1, 1, 1, 1.5f, 1.2f) { haze = Violet },
            new Style("crashedship", 1.1f, 0.95f, 0.9f, 1, 1.5f, 1),
            new Style("", 1.15f, 1.12f, 0.8f, 1, 1, 1),
        };
        internal float Clarity = 1;
        Vector3 tint = Vector3.one, haze;
        float lift = 1, glowGain = 1, below, nextStyle;
        Style style = Styles[Styles.Length - 1];

        // Surface fields pushed while the mod is on; stock values are put back when it is off.
        static readonly Dictionary<string, object> SurfaceLook = new Dictionary<string, object>
        {
            { "backLightTint", new Color(0.1f, 0.75f, 0.6f) },      // stock is pure green
            { "subSurfaceFoamColor", new Color(0.09f, 0.2f, 0.19f, 1) },
            { "sunReflectionGloss", 700f },
            { "sunReflectionAmount", 2.2f },
            { "screenSpaceInternalReflectionFlatness", 0.8f },
            { "screenSpaceReflectionNumSteps", 28 },
            { "screenSpaceReflectionMaxDistance", 56f },
            { "displacementTextureFoamAmountMultiplier", 14f },
        };
        readonly Dictionary<string, object> stockSurface = new Dictionary<string, object>();
        WaterSurface styledSurface;

        internal static GiRenderer Main;

        Camera cam;
        Material mat;
        ComputeShader volume;
        CommandBuffer clear, relight, gi, late, sunShadow, sunShafts;
        RenderTexture scene, depth, result, shafts, living, glow, fogged;
        readonly RenderTexture[] hist = new RenderTexture[2], meta = new RenderTexture[2], voxels = new RenderTexture[2], exposure = new RenderTexture[2];
        class Shadowed { public Light light; public LightShadows shadows; public float near, bias; public int resolution; public CommandBuffer copy; }
        const int MaxLampMaps = 4, LampMapSize = 1024;
        readonly List<Shadowed> shadowed = new List<Shadowed>();
        readonly CommandBuffer[] lampCopies = new CommandBuffer[MaxLampMaps];
        readonly Vector4[] lampShadow = new Vector4[MaxLamps];
        readonly Matrix4x4[] lampSpace = new Matrix4x4[MaxLamps];
        RenderTexture lampMaps;
        readonly List<KeyValuePair<Light, Vector2>> boosted = new List<KeyValuePair<Light, Vector2>>();
        float stockShadowDistance = -1;
        ShadowResolution stockShadowResolution;
        int exposureFlip;
        bool cardsHidden;
        float nextCards;
        Texture2D noClouds;
        bool paintedHidden;
        Renderer[] banks = new Renderer[0];
        float nextBanks;
        Renderer[] cloudCards = new Renderer[0];
        float lampRoom = 1, beamDrift;
        readonly RenderTexture[] clouds = new RenderTexture[2];
        readonly RenderTexture[] smoke = new RenderTexture[2];
        bool smokeOn;
        readonly RenderTexture[] dome = new RenderTexture[2];
        RenderTexture domeSky, cloudShade;
        const float ShadeReach = 12000;
        bool domeOn, domeReady, shadeReady, drawShade;
        int domeStep;
        Vector2 shadeAt;
        Vector3 shadeSun;
        // The sky picture the water reads, or null for the game's own.
        internal RenderTexture WaterSky => domeOn && domeReady ? domeSky : null;
        readonly RenderTexture[] refl = new RenderTexture[2];
        RenderTexture noise;
        Matrix4x4 prevSkyVP;
        float night;
        bool skyOn;
        readonly RenderTexture[,] probes = new RenderTexture[2, 3];
        ComputeBuffer accum;
        Matrix4x4 prevVP, prevView;
        Vector3Int origin, prevOrigin;
        Vector4 extinction, scatter;
        readonly List<Lamp> lamps = new List<Lamp>();
        readonly Vector4[] lampPos = new Vector4[MaxLamps], lampColor = new Vector4[MaxLamps], lampDir = new Vector4[MaxLamps];
        float nextLampScan;
        Light sun;
        WaterSunShaftsOnCamera stockShafts;
        bool attached, reset = true, stockShaftsOff;
        int w, h, fullW, fullH, flip, lastFrame = -1;

        static readonly System.Reflection.MethodInfo PlanetPos = HarmonyLib.AccessTools.Method(typeof(uSkyManager), "PlanetPos");

        internal bool Ready => mat != null;

        void Awake()
        {
            cam = GetComponent<Camera>();
            stockShafts = GetComponent<WaterSunShaftsOnCamera>();
            var shader = Plugin.Load<Shader>("Hidden/Regraphiced/GI");
            volume = Plugin.Load<ComputeShader>("GIVolume");
            if (shader == null || !shader.isSupported || volume == null || !SystemInfo.supportsComputeShaders)
            {
                Plugin.Log.LogError("Regraphiced shaders unavailable, effects disabled");
                enabled = false;
                return;
            }
            mat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            clear = new CommandBuffer { name = "Regraphiced clear" };
            relight = new CommandBuffer { name = "Regraphiced relight" };
            gi = new CommandBuffer { name = "Regraphiced GI" };
            late = new CommandBuffer { name = "Regraphiced shafts" };
            sunShadow = new CommandBuffer { name = "Regraphiced sun shadow" };
            sunShafts = new CommandBuffer { name = "Regraphiced sun shafts" };
            Main = this;
            Plugin.Log.LogInfo($"stock shafts={(stockShafts ? stockShafts.enabled.ToString() : "none")} " +
                $"shadows={QualitySettings.shadowProjection} cascades={QualitySettings.shadowCascades} distance={QualitySettings.shadowDistance}");
        }

        void OnPreCull()
        {
            // Motion vectors are requested before culling or Unity skips them this frame.
            if (Plugin.GiActive) cam.depthTextureMode |= DepthTextureMode.Depth | DepthTextureMode.MotionVectors;
            // Unity also collects a light's command buffers while culling.
            if (Plugin.GiActive && attached) AttachSun();
            UpdateShadows(Plugin.GiActive);
            StyleSurface(Plugin.GiActive && Plugin.SurfaceStyle.Value);
            HideCloudCards(Plugin.GiActive && Plugin.Sky.Value && Plugin.Clouds.Value > 0);
            HidePaintedClouds(Plugin.GiActive && Plugin.Sky.Value && Plugin.Clouds.Value > 0 && Plugin.CinematicDay.Value);
            HideBanks(Plugin.GiActive && attached && skyOn);
            if (!Plugin.GiActive) { ShipFx.HideStock(false); ShipFx.HideGun(null); }
            if (Plugin.GiActive) { BoostPlayerLights(); ShadowPlayerLights(); }
            bool off = Plugin.GiActive && Plugin.SunShafts.Value > 0;
            if (stockShafts != null && off != stockShaftsOff)
            {
                if (off) { stockShaftsOff = stockShafts.enabled; stockShafts.enabled = false; }
                else { stockShafts.enabled = true; stockShaftsOff = false; }
            }
        }

        void OnPreRender()
        {
            bool want = Plugin.GiActive && cam.actualRenderingPath == RenderingPath.DeferredShading;
            if (want != attached) Attach(want);
            if (!want) return;
            float scale = Plugin.GiScale.Value;
            if (cam.pixelWidth != fullW || cam.pixelHeight != fullH || w != (int)(fullW * scale)) Allocate(scale);
            if (lastFrame != Time.frameCount - 1) reset = true;
            lastFrame = Time.frameCount;

            var pos = cam.transform.position;
            prevOrigin = origin;
            origin = Vector3Int.FloorToInt(pos / Spacing) - new Vector3Int(Probes.x / 2, Probes.y / 2, Probes.z / 2);
            if (reset) prevOrigin = origin;

            var p = cam.projectionMatrix;
            var view = cam.worldToCameraMatrix;
            var vp = cam.nonJitteredProjectionMatrix * view;
            var size = new Vector4(w, h, 1f / w, 1f / h);
            var proj = new Vector4(p.m00, p.m11, p.m02, p.m12);
            int frame = Time.frameCount % 1024;
            UpdateWater(pos);
            UpdateStyle(pos);
            UpdateLamps(pos);
            UpdateSky(pos, cam.nonJitteredProjectionMatrix, view);
            smokeOn = ShipFx.Update(mat, skyOn || domeOn) && skyOn && pos.y > 0.2f;
            mat.SetVector("_RgSize", size);
            mat.SetVector("_RgProj", proj);
            mat.SetMatrix("_RgCamToWorld", cam.cameraToWorldMatrix);
            mat.SetMatrix("_RgWorldToCam", view);
            mat.SetMatrix("_RgPrevVP", reset ? vp : prevVP);
            mat.SetMatrix("_RgPrevView", reset ? view : prevView);
            mat.SetVector("_RgParams", new Vector4(Plugin.GiRadius.Value, Plugin.GiThickness.Value,
                Plugin.GiIntensity.Value * (1 + 0.3f * Plugin.Mood.Value), Plugin.AoPower.Value));
            mat.SetVector("_RgMood", new Vector4(Plugin.Mood.Value, Plugin.DarkBrightness.Value, Plugin.SurfaceDetail.Value, extinction.w));
            mat.SetVector("_RgParams2", new Vector4(Plugin.AoRadius.Value, Plugin.AoDirect.Value, Plugin.ProbeIntensity.Value));
            mat.SetVector("_RgProbeOrigin", (Vector3)(origin + new Vector3Int(Probes.x / 2, Probes.y / 2, Probes.z / 2)) * Spacing);
            mat.SetVector("_RgProbeSize", (Vector3)Probes * Spacing);
            mat.SetFloat("_RgFrame", frame);
            mat.SetFloat("_RgReset", reset ? 1 : 0);
            mat.SetFloat("_RgMaxHist", Plugin.GiHistory.Value);

            volume.SetVector("_RgSize", size);
            volume.SetVector("_RgProj", proj);
            volume.SetVector("_RgWater", extinction);
            volume.SetMatrix("_RgCamToWorld", cam.cameraToWorldMatrix);
            volume.SetMatrix("_RgWorldToCam", view);
            volume.SetMatrix("_RgViewProj", vp);
            volume.SetVector("_RgOrigin", (Vector3)origin);
            volume.SetVector("_RgPrevOrigin", (Vector3)prevOrigin);
            volume.SetFloat("_RgFrame", frame);
            volume.SetFloat("_RgReset", reset ? 1 : 0);

            prevVP = vp;
            prevView = view;
            reset = false;
            Record();
        }

        void OnPostRender()
        {
            DetachSun();
            foreach (var b in boosted)
                if (b.Key != null) { b.Key.intensity = b.Value.x; b.Key.range = b.Value.y; }
            boosted.Clear();
            foreach (var s in shadowed)
            {
                if (s.light == null) continue;
                s.light.RemoveCommandBuffer(LightEvent.AfterShadowMap, s.copy);
                s.light.shadows = s.shadows;
                s.light.shadowNearPlane = s.near;
                s.light.shadowBias = s.bias;
                s.light.shadowCustomResolution = s.resolution;
            }
            shadowed.Clear();
        }

        // The spot lights that matter most to the view cast shadows, on the world and through their own beams.
        // Also changed only while rendering; the game never sees it.
        void ShadowPlayerLights()
        {
            if (!attached || lampMaps == null) return;
            foreach (var l in lamps)
            {
                if (shadowed.Count >= Plugin.LampShadows.Value) break;
                var light = l.light;
                if (light == null || !light.isActiveAndEnabled || light.type != LightType.Spot || light.range < 5 ||
                    (light.transform.position - cam.transform.position).sqrMagnitude > 900) continue;
                int i = shadowed.Count;
                var copy = lampCopies[i] ?? (lampCopies[i] = new CommandBuffer { name = "Regraphiced lamp shadow" });
                shadowed.Add(new Shadowed { light = light, shadows = light.shadows, near = light.shadowNearPlane,
                    bias = light.shadowBias, resolution = light.shadowCustomResolution, copy = copy });
                light.shadows = LightShadows.Soft;
                light.shadowNearPlane = 0.6f;   // keeps the torch or hull around the lamp from blocking it
                light.shadowBias = 0.03f;
                light.shadowCustomResolution = LampMapSize;
                copy.Clear();
                copy.SetShadowSamplingMode(BuiltinRenderTextureType.CurrentActive, ShadowSamplingMode.RawDepth);
                copy.SetGlobalTexture(In, BuiltinRenderTextureType.CurrentActive);
                copy.SetGlobalVector("_RgLampPlanes", new Vector4(light.shadowNearPlane, light.range));
                copy.SetRenderTarget(lampMaps, 0, CubemapFace.Unknown, i);
                copy.DrawProcedural(Matrix4x4.identity, mat, (int)Pass.LampMap, MeshTopology.Triangles, 3);
                light.AddCommandBuffer(LightEvent.AfterShadowMap, copy);
            }
        }

        // Spot lights near the camera are torches and headlights. Changed only while rendering.
        internal string LampReport() => $"room={lampRoom:F2} lamps=" + string.Join(",", lamps.Where(l => l.light != null).Select(l => $"{l.light.name}:{l.light.intensity:F1}/{l.light.range:F0}"));

        // Held, worn, or on what we are piloting: not the headlights of another player or a parked vehicle.
        static bool IsOurs(Transform light)
        {
            var player = Player.main;
            if (player == null) return true;
            var ride = player.GetVehicle();
            var sub = player.GetCurrentSub();
            return light.IsChildOf(player.transform) || light.IsChildOf(MainCamera.camera.transform)
                || ride != null && light.IsChildOf(ride.transform) || sub != null && light.IsChildOf(sub.transform);
        }

        void BoostPlayerLights()
        {
            // Water eats most of the light, so the lamps are stronger, but not against a wall right in front.
            var t = cam.transform;
            float room = Physics.Raycast(t.position + t.forward * 2, t.forward, out var wall, 16, Voxeland.GetTerrainLayerMask() | 1 << LayerID.Default, QueryTriggerInteraction.Ignore) ? (wall.distance + 2) / 18 : 1;
            lampRoom = Mathf.Lerp(room, lampRoom, Mathf.Exp(-Time.unscaledDeltaTime * 5));
            float k = Plugin.Mood.Value * Plugin.PlayerLights.Value * lampRoom * lampRoom;
            foreach (var l in lamps)
            {
                var light = l.light;
                if (light == null || light.type != LightType.Spot || (light.transform.position - cam.transform.position).sqrMagnitude > 100 || !IsOurs(light.transform)) continue;
                boosted.Add(new KeyValuePair<Light, Vector2>(light, new Vector2(light.intensity, light.range)));
                light.intensity *= 1 + k;
                light.range *= 1 + 0.5f * k;
            }
        }

        // The skybox has clouds painted on. They'd hide the 3D ones, so an empty picture takes their place in memory.
        void HidePaintedClouds(bool hide)
        {
            var sky = uSkyManager.main;
            if (sky == null || sky.SkyboxMaterial == null) return;
            if (noClouds == null)
            {
                noClouds = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                noClouds.SetPixel(0, 0, Color.clear);
                noClouds.Apply();
            }
            // The Sunbeam event lights the painted clouds, and the rocket ending drives the sky itself.
            hide &= sky.rocketTrajectoryHelper == null && (VFXSunbeam.main == null || ShipFx.GunOn || VFXSunbeam.main.GetCloudsColor() == Color.black);
            var want = hide ? noClouds : sky.cloudsTexture;
            var map = WaterSurface.Get() != null && WaterSurface.Get().sky != null ? WaterSurface.Get().sky.m_skymapMaterial : null;
            foreach (var m in new[] { sky.SkyboxMaterial, map })
                if (m != null && m.GetTexture("_CloudsTexture") != want) m.SetTexture("_CloudsTexture", want);
            paintedHidden = hide;
        }

        // Cloud pictures standing on the horizon. They draw after the sky pass, so at dusk they'd stay in stock colours.
        void HideCloudCards(bool hide)
        {
            if (hide == cardsHidden || hide && Time.unscaledTime < nextCards) return;
            if (hide) nextCards = Time.unscaledTime + 5;
            if (hide) cloudCards = FindObjectsOfType<Renderer>().Where(r => r.enabled && r.sharedMaterial != null && r.sharedMaterial.name.StartsWith("x_CloudsHorizon")).ToArray();
            foreach (var r in cloudCards) if (r != null) r.enabled = !hide;
            cardsHidden = hide && cloudCards.Length > 0;
        }

        // The cloud bank that hides an island on purpose. The game draws it after the sky pass, in stock sky colours,
        // so the sky pass takes only its shape and paints it like the other clouds.
        void HideBanks(bool hide)
        {
            if (hide && !banks.Any(r => r != null) && Time.unscaledTime >= nextBanks)
            {
                nextBanks = Time.unscaledTime + 5;
                banks = FindObjectsOfType<Renderer>().Where(r => r.enabled && r.sharedMaterial != null && r.sharedMaterial.name.StartsWith("x_CloudsIsland")).ToArray();
            }
            foreach (var r in banks) if (r != null && r.enabled == hide) r.enabled = !hide;
        }

        void StyleSurface(bool on)
        {
            var surface = WaterSurface.Get();
            if (on == (styledSurface != null) && (!on || styledSurface == surface)) return;
            if (on)
            {
                if (surface == null) return;
                stockSurface.Clear();
                foreach (var kv in SurfaceLook)
                {
                    var f = typeof(WaterSurface).GetField(kv.Key);
                    if (f == null) { Plugin.Log.LogWarning("water surface has no field " + kv.Key); continue; }
                    stockSurface[kv.Key] = f.GetValue(surface);
                    f.SetValue(surface, kv.Value);
                }
                styledSurface = surface;
            }
            else
            {
                foreach (var kv in stockSurface) typeof(WaterSurface).GetField(kv.Key).SetValue(styledSurface, kv.Value);
                styledSurface = null;
            }
        }

        internal static string ForceEvent = "";   // capture runs only
        float nextFlash, flash, nextMeteor, meteorEnd;
        Vector3 meteorFrom, meteorTo;
        internal static Quaternion? HoldMeteor;   // for screenshots: one frozen halfway, up and to the right of this view

        // Decided per game day from its number, so an event lasts as long as it should and comes back after loading.
        void RareEvents()
        {
            float rate = Plugin.RareEvents.Value, now = Time.unscaledTime;
            double day = DayNightCycle.main != null ? DayNightCycle.main.GetDay() : 0;
            // Counted from noon to noon, or a night would switch at midnight.
            var roll = new System.Random((int)(day + 0.5) * 7919);
            bool curtains = roll.NextDouble() < 0.25 * rate || ForceEvent == "curtains";
            double stormAt = roll.NextDouble(), into = (day + 0.5) % 1;
            bool stormy = roll.NextDouble() < 0.25 * rate;
            float storm = ForceEvent == "storm" ? 1 : stormy ? Mathf.Clamp01(1 - Mathf.Abs((float)(into - stormAt)) * 8) : 0;
            float bearing = ForceEvent == "storm" ? 0 : (float)roll.NextDouble() * Mathf.PI * 2;

            if (storm > 0.3f && now > nextFlash)
            {
                flash = Random.Range(0.5f, 1.2f);
                nextFlash = now + (Random.value < 0.4f ? 0.12f : Random.Range(3f, 12f));   // often flickers twice
            }
            flash *= Mathf.Exp(-Time.unscaledDeltaTime * 7);

            if (night > 0.8f && rate > 0 && now > nextMeteor)
            {
                nextMeteor = now + Random.Range(25f, 90f) / rate;
                meteorEnd = now + 0.9f;
                meteorFrom = Quaternion.Euler(-Random.Range(25f, 60f), Random.value * 360, 0) * Vector3.forward;
                meteorTo = Vector3.ProjectOnPlane(Random.onUnitSphere + Vector3.down, meteorFrom).normalized;
            }
            float left = Mathf.Clamp01((meteorEnd - now) / 0.9f);
            if (HoldMeteor is Quaternion view)
            {
                left = 0.5f;
                meteorTo = view * new Vector3(-0.85f, -0.5f, 0);
                meteorFrom = (view * new Vector3(1.15f, 0.72f, 1)).normalized - meteorTo * 0.25f;
            }
            var head = (meteorFrom + meteorTo * (1 - left) * 0.5f).normalized;
            mat.SetVector("_RgMeteorA", head);
            mat.SetVector("_RgMeteorB", Vector3.ProjectOnPlane(meteorTo, head).normalized);
            mat.SetVector("_RgStorm", new Vector4(Mathf.Sin(bearing), 0, Mathf.Cos(bearing), 0));
            mat.SetVector("_RgEvents", new Vector4(curtains ? night : 0, storm, ForceEvent == "storm" ? 0.8f : flash, left > 0 ? Mathf.Sin(left * Mathf.PI) : 0));
        }

        void UpdateSky(Vector3 pos, Matrix4x4 proj, Matrix4x4 view)
        {
            var sky = uSkyManager.main;
            // The rocket ending drives the sky itself. Below 30 m none of it can be seen.
            bool on = sky != null && Plugin.Sky.Value && sky.rocketTrajectoryHelper == null;
            skyOn = on && pos.y > -30;
            // From below, the sky still shows through the surface a good way down.
            domeOn = on && pos.y > -150 && paintedHidden;
            night = 0;
            mat.SetVector("_RgShadeAt", Vector4.zero);
            mat.SetVector("_RgSkyFx", new Vector4(0, 0, Plugin.SurfaceStyle.Value ? 1 : 0, Plugin.OpenSea.Value ? 1 : 0));
            mat.SetFloat("_RgDomeOn", !domeOn ? 0 : domeReady ? 1 : 2);
            if (!domeOn) domeReady = false;
            if (!skyOn && !domeOn) return;
            view.SetColumn(3, new Vector4(0, 0, 0, 1));
            var vp = proj * view;
            mat.SetMatrix("_RgCloudPrev", reset ? vp : prevSkyVP);
            prevSkyVP = vp;
            var s = sky.SunDir;
            var planet = (Vector3)PlanetPos.Invoke(sky, null);
            night = Mathf.SmoothStep(0, 1, (0.02f - s.y) / 0.16f);
            float low = Mathf.SmoothStep(0, 1, (0.5f - s.y) / 0.38f) * (1 - night);
            float cover = Plugin.Clouds.Value;
            // Weather drifts over the days.
            if (DayNightCycle.main != null) cover *= 1 + 0.25f * Mathf.Sin((float)(DayNightCycle.main.GetDay() * 2.4));
            mat.SetVector("_RgSkySun", new Vector4(s.x, s.y, s.z, cover > 0 ? 1 : 0));
            mat.SetVector("_RgPlanet", new Vector4(planet.normalized.x, planet.normalized.y, planet.normalized.z,
                Mathf.Cos(Mathf.Asin(Mathf.Clamp01(sky.planetRadius / Mathf.Max(planet.magnitude, 1))))));
            mat.SetVector("_RgCloud", new Vector4(Mathf.Clamp01(cover), Time.time, low, night));
            var sunLight = Color.Lerp(new Color(1.15f, 1.08f, 0.98f), new Color(1.05f, 0.3f, 0.07f), low);
            var air = Color.Lerp(new Color(0.34f, 0.45f, 0.62f), new Color(0.13f, 0.07f, 0.12f), low);
            mat.SetVector("_RgCloudLight", Color.Lerp(sunLight, new Color(0.05f, 0.035f, 0.03f), night));
            mat.SetVector("_RgCloudSky", Color.Lerp(air, new Color(0.006f, 0.009f, 0.016f), night));
            float cinematic = Plugin.CinematicDay.Value && cover > 0 ? 1 : 0;
            mat.SetVector("_RgDay", new Vector4(cinematic, cinematic > 0 ? 4300 : 2300, cinematic * (1 - night) * (1 - low), cinematic > 0 ? 24000 : 9000));
            mat.SetFloat("_RgSea", Plugin.HorizonHaze.Value);
            mat.SetFloat("_RgRings", Plugin.PlanetRings.Value ? Plugin.RingBrightness.Value : 0);
            if (cover > 0)
            {
                // Redrawn every fourth frame, on a grid fixed to the world so the shadows don't crawl.
                if (!shadeReady || Time.frameCount % (pos.y < 0 ? 16 : 4) == 0)
                {
                    float step = ShadeReach / 256;
                    shadeAt = new Vector2(Mathf.Round(pos.x / step) * step, Mathf.Round(pos.z / step) * step);
                    shadeSun = new Vector3(s.x, Mathf.Max(s.y, 0.12f), s.z).normalized;
                    drawShade = shadeReady = true;
                }
                mat.SetVector("_RgShadeSun", shadeSun);
                bool inside = Player.main != null && Player.main.IsInside();
                mat.SetVector("_RgShadeAt", new Vector4(shadeAt.x, shadeAt.y, ShadeReach, Mathf.Max(0.001f, Plugin.CloudShadows.Value * (1 - night) * Mathf.InverseLerp(-140, -60, pos.y))));
                mat.SetVector("_RgSkyFx", new Vector4(inside ? 0 : Plugin.CloudBeams.Value, inside ? 0 : 0.5f * Plugin.CloudShadows.Value, Plugin.SurfaceStyle.Value ? 1 : 0, Plugin.OpenSea.Value ? 1 : 0));
            }
            RareEvents();
            if (!skyOn) night = 0;
        }

        void UpdateStyle(Vector3 pos)
        {
            if (WaterBiomeManager.main != null && (reset || Time.unscaledTime > nextStyle))
            {
                nextStyle = Time.unscaledTime + 0.25f;
                var name = (WaterBiomeManager.main.GetBiome(pos) ?? "").ToLowerInvariant();
                style = System.Array.Find(Styles, s => name.StartsWith(s.prefix));
            }
            float k = reset ? 1 : 1 - Mathf.Exp(-Time.unscaledDeltaTime);
            tint = Vector3.Lerp(tint, style.tint, k);
            haze = Vector3.Lerp(haze, style.haze, k);
            Clarity = Mathf.Lerp(Clarity, style.clarity, k);
            lift = Mathf.Lerp(lift, style.lift, k);
            glowGain = Mathf.Lerp(glowGain, style.glow, k);
            below = Mathf.Lerp(below, style.below ? 1 : 0, k);
            mat.SetFloat("_RgBelow", below);
            var deep = haze * Plugin.DeepGlow.Value * extinction.w * Plugin.Mood.Value;
            mat.SetVector("_RgDeep", new Vector4(deep.x, deep.y, deep.z, style.clarity == 0 ? -1 : below));
            mat.SetFloat("_RgLiving", Plugin.LivingGlow.Value);
            bool aurora = style.prefix == "crashedship";
            float f = Plugin.DarkBrightness.Value * lift * (extinction.w > 0 ? 1 : aurora ? 0.5f : 0);
            // Planet-shine: at night the islands and wreck stay readable, near and far.
            bool land = extinction.w == 0 && night > 0 && !aurora && Player.main != null && !Player.main.IsInside();
            if (land)
            {
                float n = night * Plugin.DarkBrightness.Value * 0.9f;
                mat.SetVector("_RgFloor", new Vector4(0.95f * n, 0.62f * n, 0.85f * n, 600));
            }
            mat.SetVector("_RgHazeTint", new Vector4(tint.x, tint.y, tint.z, style.clarity == 0 ? 0.6f : 0));
            if (!land) mat.SetVector("_RgFloor", new Vector4(0.35f * tint.x * tint.x * f, 0.75f * tint.y * tint.y * f, tint.z * tint.z * f, 12 + 8 * lift));
            mat.SetVector("_RgFx", new Vector4(Plugin.Caustics.Value, Plugin.LeafLight.Value, Plugin.Particles.Value,
                extinction.w > 0 ? Plugin.DistanceBlur.Value : 0));
            mat.SetFloat("_RgTime", Time.time);
            mat.SetMatrix("_RgGpuVP", GL.GetGPUProjectionMatrix(cam.projectionMatrix, true) * cam.worldToCameraMatrix);
        }

        void UpdateShadows(bool on)
        {
            float wanted = Plugin.ShadowDistance.Value;
            if (on && QualitySettings.shadowDistance != wanted && QualitySettings.shadowDistance > 0)
            {
                stockShadowDistance = QualitySettings.shadowDistance;
                stockShadowResolution = QualitySettings.shadowResolution;
                QualitySettings.shadowDistance = wanted;
                QualitySettings.shadowResolution = ShadowResolution.VeryHigh;
            }
            else if (!on && stockShadowDistance > 0)
            {
                QualitySettings.shadowDistance = stockShadowDistance;
                QualitySettings.shadowResolution = stockShadowResolution;
                stockShadowDistance = -1;
            }
        }

        void UpdateWater(Vector3 pos)
        {
            var player = Player.main;
            bool wet = pos.y < 0 && player != null && (player.IsUnderwater() || player.GetVehicle() != null);
            WaterscapeVolume.Settings s = null;
            if (WaterBiomeManager.main != null) WaterBiomeManager.main.GetSettings(pos, true, out s);
            if (s == null) wet = false;
            else
            {
                // Eased so crossing a biome border doesn't pop.
                float k = reset ? 1 : 1 - Mathf.Exp(-Time.unscaledDeltaTime);
                var e = s.GetExtinctionAndScatteringCoefficients();
                // The game paints most of its water glow with a flat emissive term and keeps scattering tiny,
                // so beams need a boost to show against it.
                var c = s.scatteringColor.linear * e.w * s.sunlightScale * 110;
                extinction = Vector4.Lerp(extinction, e, k);
                scatter = Vector4.Lerp(scatter, c, k);
            }
            extinction.w = wet ? 1 : 0;
            mat.SetVector("_RgWater", extinction);
            // Shafts fade out at the waterline.
            mat.SetVector("_RgScatter", scatter * Mathf.SmoothStep(0, 1, (-pos.y - 0.1f) / 1.4f));
        }

        internal void LightParticles()
        {
            float depth = Mathf.Max(-cam.transform.position.y, 0) * 0.3f;   // the game's own surfaces lose sunlight this slowly
            var surface = WaterSurface.Get();
            var c = surface == null || surface.sunLight == null ? Color.black : surface.sunLight.color.linear * surface.sunLight.intensity;
            Vector3 light = new Vector3(c.r * Mathf.Exp(-extinction.x * depth), c.g * Mathf.Exp(-extinction.y * depth), c.b * Mathf.Exp(-extinction.z * depth)) * 0.9f;
            Shader.SetGlobalVector("_RgAmbient", light + new Vector3(0.35f, 0.75f, 1) * 0.02f * lift);
            Shader.SetGlobalVector("_RgFogOut", extinction);
        }

        void UpdateLamps(Vector3 pos)
        {
            int n = 0;
            // Also finds the player's own lights, so it runs out of water too.
            {
                // ponytail: full light scan twice a second; hook light creation if it ever shows up in a profile
                if (Time.unscaledTime > nextLampScan)
                {
                    nextLampScan = Time.unscaledTime + 0.5f;
                    foreach (var l in lamps) l.chosen = false;
                    var found = new List<KeyValuePair<float, Light>>();
                    foreach (var l in FindObjectsOfType<Light>())
                    {
                        if (!l.isActiveAndEnabled || l.intensity < 0.05f || l.range < 2 ||
                            l.type != LightType.Spot && l.type != LightType.Point) continue;
                        float d = Vector3.Distance(l.transform.position, pos);
                        if (d < l.range + 60) found.Add(new KeyValuePair<float, Light>(-l.intensity * l.range / (d + 5), l));
                    }
                    found.Sort((a, b) => a.Key.CompareTo(b.Key));
                    for (int i = 0; i < found.Count && i < MaxLamps; i++)
                    {
                        var l = found[i].Value;
                        var known = lamps.Find(x => x.light == l);
                        if (known == null) lamps.Add(known = new Lamp { light = l });
                        known.chosen = true;
                    }
                }
                // Lamps fade in and out of the list instead of popping.
                foreach (var l in lamps) l.weight = Mathf.MoveTowards(l.weight, l.chosen ? 1 : 0, Time.unscaledDeltaTime * 3);
                lamps.RemoveAll(l => l.light == null || !l.chosen && l.weight <= 0);
                foreach (var l in lamps)
                {
                    if (n == MaxLamps) break;
                    if (!l.light.isActiveAndEnabled) continue;
                    var t = l.light.transform;
                    var c = l.light.color.linear * l.light.intensity * l.weight;
                    bool spot = l.light.type == LightType.Spot;
                    // Looking down a beam from its source fills the view with haze, so worn lights glow far less.
                    c *= Mathf.Lerp(0.12f, 1, (Vector3.Distance(t.position, pos) - 1.5f) / 4);
                    // Our own beams should read clearly. Other headlights can point at us, and small glows stay small.
                    c *= !spot ? 0.35f * glowGain : IsOurs(t) ? 2 : 0.3f;
                    float outer = Mathf.Cos(l.light.spotAngle * 0.5f * Mathf.Deg2Rad);
                    int map = shadowed.FindIndex(s => s.light == l.light);
                    lampShadow[n] = new Vector4(map, 1 / Mathf.Tan(l.light.spotAngle * 0.5f * Mathf.Deg2Rad));
                    lampSpace[n] = Matrix4x4.TRS(t.position, t.rotation, Vector3.one).inverse;
                    lampPos[n] = new Vector4(t.position.x, t.position.y, t.position.z, l.light.range);
                    lampColor[n] = new Vector4(c.r, c.g, c.b, spot ? outer : -2);
                    lampDir[n++] = new Vector4(t.forward.x, t.forward.y, t.forward.z, 1 / Mathf.Max((1 - outer) * 0.7f, 1e-3f));
                }
            }
            // Global: the silt and bubble shader reads them too.
            Shader.SetGlobalVectorArray("_RgLampPos", lampPos);
            Shader.SetGlobalVectorArray("_RgLampColor", lampColor);
            Shader.SetGlobalVectorArray("_RgLampDir", lampDir);
            mat.SetVectorArray("_RgLampShadow", lampShadow);
            mat.SetMatrixArray("_RgLampSpace", lampSpace);
            mat.SetTexture("_RgLampMaps", lampMaps);
            Shader.SetGlobalInt("_RgLampCount", Plugin.LampShafts.Value > 0 && extinction.w > 0 ? n : 0);
            // Counted up rather than read off the clock, so changing the speed never makes the beams jump.
            beamDrift += Time.deltaTime * Plugin.ShaftMotion.Value;
            mat.SetVector("_RgBeam", new Vector4(beamDrift, Plugin.ShaftContrast.Value, Mathf.InverseLerp(0.6f, 1, Plugin.ShaftMotion.Value)));
            mat.SetTexture("_RgNoise", noise);
            mat.SetFloat("_RgReflect", Plugin.Reflections.Value);
            mat.SetVector("_RgShaft", new Vector4(Plugin.SunShafts.Value, Plugin.LampShafts.Value, 25, 0));
        }

        // Attached only while this camera renders, so other cameras using the sun never run it.
        void AttachSun()
        {
            var surface = WaterSurface.Get();
            DetachSun();
            sun = surface != null ? surface.sunLight : null;
            var cookie = surface != null ? surface.GetCausticsTexture() : null;
            bool lit = sun != null && sun.isActiveAndEnabled;
            var d = lit ? sun.transform.forward : Vector3.down;
            mat.SetVector("_RgSunColor", lit ? sun.color.linear * sun.intensity : Color.clear);
            mat.SetVector("_RgSunDir", new Vector4(d.x, d.y, d.z, lit ? 1 / Mathf.Max(sun.cookieSize, 0.01f) : 1));
            if (Plugin.SunShafts.Value <= 0 || extinction.w == 0 || cookie == null || !lit || sun.shadows == LightShadows.None) { sun = null; return; }
            mat.SetMatrix("_RgWorldToSun", sun.transform.worldToLocalMatrix);
            mat.SetTexture(Cookie, cookie);
            sun.AddCommandBuffer(LightEvent.AfterShadowMap, sunShadow);
            sun.AddCommandBuffer(LightEvent.BeforeScreenspaceMask, sunShafts);
        }

        void DetachSun()
        {
            if (sun == null) return;
            sun.RemoveCommandBuffer(LightEvent.AfterShadowMap, sunShadow);
            sun.RemoveCommandBuffer(LightEvent.BeforeScreenspaceMask, sunShafts);
            sun = null;
        }

        void Record()
        {
            int prev = flip, cur = flip ^= 1;
            const RenderTextureFormat hdr = RenderTextureFormat.ARGBHalf;

            clear.Clear();
            clear.SetRenderTarget(shafts);
            clear.ClearRenderTarget(false, true, Color.clear);
            // A lamp with nothing in its beam gets no shadow map this frame, so start from "all clear".
            for (int i = 0; i < shadowed.Count; i++)
            {
                clear.SetRenderTarget(lampMaps, 0, CubemapFace.Unknown, i);
                clear.ClearRenderTarget(false, true, new Color(1000, 0, 0));
            }

            relight.Clear();
            relight.GetTemporaryRT(Copy1, fullW, fullH, 0, FilterMode.Point, hdr, RenderTextureReadWrite.Linear);
            relight.GetTemporaryRT(Copy2, fullW, fullH, 0, FilterMode.Point, hdr, RenderTextureReadWrite.Linear);
            relight.Blit(BuiltinRenderTextureType.GBuffer1, Copy1);
            relight.Blit(BuiltinRenderTextureType.GBuffer2, Copy2);
            relight.SetRenderTarget(new RenderTargetIdentifier[] { BuiltinRenderTextureType.GBuffer1, BuiltinRenderTextureType.GBuffer2 }, BuiltinRenderTextureType.CameraTarget);
            relight.DrawProcedural(Matrix4x4.identity, mat, (int)Pass.Surface, MeshTopology.Triangles, 3);
            relight.Blit(BuiltinRenderTextureType.CameraTarget, Copy1);
            relight.SetGlobalTexture(In, Copy1);
            Draw(relight, living, Pass.Living);
            relight.SetGlobalTexture("_RgLivingMask", living);
            Draw(relight, BuiltinRenderTextureType.CameraTarget, Pass.Ambient);
            relight.ReleaseTemporaryRT(Copy1);
            relight.ReleaseTemporaryRT(Copy2);

            sunShadow.Clear();
            sunShadow.SetGlobalTexture(SunShadow, BuiltinRenderTextureType.CurrentActive);
            sunShafts.Clear();
            Draw(sunShafts, shafts, Pass.SunShafts);

            gi.Clear();
            gi.GetTemporaryRT(Copied, fullW, fullH, 0, FilterMode.Bilinear, hdr, RenderTextureReadWrite.Linear);
            gi.Blit(BuiltinRenderTextureType.CameraTarget, Copied);
            gi.SetGlobalTexture(In, Copied);
            gi.SetGlobalTexture(Glow, glow);
            gi.SetGlobalTexture(Fogged, fogged);
            Draw(gi, depth, Pass.Depth);
            gi.GenerateMips(depth);
            Draw(gi, scene, Pass.Capture);
            gi.GenerateMips(scene);
            gi.ReleaseTemporaryRT(Copied);
            gi.SetGlobalTexture(DepthId, depth);
            gi.SetGlobalTexture(Scene, scene);

            int inject = volume.FindKernel("Inject"), resolve = volume.FindKernel("Resolve"), probe = volume.FindKernel("Probe");
            gi.SetComputeBufferParam(volume, inject, "_Accum", accum);
            gi.SetComputeTextureParam(volume, inject, DepthId, depth);
            gi.SetComputeTextureParam(volume, inject, Scene, scene);
            gi.DispatchCompute(volume, inject, (w / 4 + 7) / 8, (h / 4 + 7) / 8, 1);
            gi.SetComputeBufferParam(volume, resolve, "_Accum", accum);
            gi.SetComputeTextureParam(volume, resolve, DepthId, depth);
            gi.SetComputeTextureParam(volume, resolve, "_VoxelIn", voxels[prev]);
            gi.SetComputeTextureParam(volume, resolve, "_VoxelOut", voxels[cur]);
            gi.DispatchCompute(volume, resolve, Voxels.x / 4, Voxels.y / 4, Voxels.z / 4);
            gi.SetComputeTextureParam(volume, probe, "_VoxelIn", voxels[cur]);
            for (int i = 0; i < 3; i++)
            {
                gi.SetComputeTextureParam(volume, probe, ProbeIn[i], probes[prev, i]);
                gi.SetComputeTextureParam(volume, probe, ProbeOut[i], probes[cur, i]);
            }
            gi.DispatchCompute(volume, probe, Probes.x / 4, Probes.y / 4, Probes.z / 4);
            for (int i = 0; i < 3; i++) gi.SetGlobalTexture(ProbeIds[i], probes[cur, i]);

            gi.GetTemporaryRT(TraceId, w, h, 0, FilterMode.Point, hdr, RenderTextureReadWrite.Linear);
            gi.GetTemporaryRT(BlurA, w, h, 0, FilterMode.Bilinear, hdr, RenderTextureReadWrite.Linear);
            gi.GetTemporaryRT(BlurB, w, h, 0, FilterMode.Bilinear, hdr, RenderTextureReadWrite.Linear);
            Draw(gi, TraceId, Pass.Trace);
            gi.SetGlobalTexture(TraceId, TraceId);
            gi.SetGlobalTexture(Hist, hist[prev]);
            gi.SetGlobalTexture(HistMeta, meta[prev]);
            gi.SetRenderTarget(new RenderTargetIdentifier[] { hist[cur], meta[cur] }, hist[cur]);
            gi.DrawProcedural(Matrix4x4.identity, mat, (int)Pass.Temporal, MeshTopology.Triangles, 3);

            RenderTargetIdentifier src = hist[cur];
            var ids = new RenderTargetIdentifier[] { BlurA, BlurB, result };
            for (int i = 0; i < 3; i++)
            {
                gi.SetGlobalTexture(In, src);
                gi.SetGlobalFloat(Step, 4 >> i);
                Draw(gi, ids[i], Pass.Blur);
                src = ids[i];
            }
            gi.SetGlobalTexture(In, src);
            gi.SetGlobalTexture(Shafts, shafts);
            Draw(gi, BuiltinRenderTextureType.CameraTarget, Pass.Apply);
            foreach (var id in new[] { TraceId, BlurA, BlurB }) gi.ReleaseTemporaryRT(id);
            if (Plugin.Reflections.Value > 0)
            {
                gi.GetTemporaryRT(BlurA, w, h, 0, FilterMode.Bilinear, hdr, RenderTextureReadWrite.Linear);
                Draw(gi, BlurA, Pass.Reflect);
                gi.SetGlobalTexture(In, BlurA);
                gi.SetGlobalTexture("_RgReflHist", refl[prev]);
                Draw(gi, refl[cur], Pass.ReflectTemporal);
                gi.SetGlobalTexture("_RgRefl", refl[cur]);
                gi.GetTemporaryRT(Copied, fullW, fullH, 0, FilterMode.Point, hdr, RenderTextureReadWrite.Linear);
                gi.Blit(BuiltinRenderTextureType.CameraTarget, Copied);
                gi.SetGlobalTexture(In, Copied);
                Draw(gi, BuiltinRenderTextureType.CameraTarget, Pass.ReflectApply);
                gi.ReleaseTemporaryRT(Copied);
                gi.ReleaseTemporaryRT(BlurA);
            }
            if (drawShade)
            {
                gi.SetGlobalTexture("_RgNoise", noise);
                gi.Blit(BuiltinRenderTextureType.None, cloudShade, mat, (int)Pass.CloudShadeMap);
                gi.GenerateMips(cloudShade);
                drawShade = false;
            }
            Shader.SetGlobalTexture("_RgCloudShade", cloudShade);
            var map = WaterSurface.Get() != null && WaterSurface.Get().sky != null ? WaterSurface.Get().sky.m_skymapMaterial : null;
            if (domeOn && map != null)
            {
                gi.SetGlobalTexture("_RgNoise", noise);
                // Under water it is only seen through waves, so it can lag further behind.
                if (!domeReady || skyOn && cam.transform.position.y > 0 || Time.frameCount % 3 == 0)
                {
                    mat.SetFloat("_RgDomeStep", ++domeStep);
                    gi.Blit(dome[domeStep & 1], dome[domeStep + 1 & 1], mat, (int)Pass.DomeClouds);
                    gi.GenerateMips(dome[domeStep + 1 & 1]);
                }
                gi.SetGlobalTexture("_RgDome", dome[domeStep + 1 & 1]);
                if (!domeReady || Time.frameCount % (cam.transform.position.y > 0 ? 4 : 12) == 0)
                {
                    gi.GetTemporaryRT(Copied, domeSky.width, domeSky.height, 0, FilterMode.Bilinear, hdr, RenderTextureReadWrite.Linear);
                    gi.Blit(BuiltinRenderTextureType.None, Copied, map);
                    gi.Blit(Copied, domeSky, mat, (int)Pass.DomeSky);
                    gi.GenerateMips(domeSky);
                    gi.ReleaseTemporaryRT(Copied);
                }
                domeReady = true;
            }
            if (skyOn)
            {
                gi.SetGlobalTexture("_RgNoise", noise);
                gi.SetGlobalTexture(CloudHist, clouds[prev]);
                if (Plugin.Clouds.Value > 0) Draw(gi, clouds[cur], Pass.Clouds);
                gi.SetGlobalTexture(CloudId, clouds[cur]);
                gi.GetTemporaryRT(Bank, fullW, fullH, 0, FilterMode.Point, hdr, RenderTextureReadWrite.Linear);
                gi.SetRenderTarget(Bank);
                gi.ClearRenderTarget(false, true, Color.clear);
                gi.SetViewProjectionMatrices(cam.worldToCameraMatrix, cam.projectionMatrix);
                float near = 1e6f;
                foreach (var r in banks)
                {
                    if (r == null || r.enabled || !r.gameObject.activeInHierarchy) continue;
                    gi.DrawRenderer(r, r.sharedMaterial, 0, 0);
                    near = Mathf.Min(near, Mathf.Sqrt(r.bounds.SqrDistance(cam.transform.position)));
                }
                gi.SetGlobalTexture(Bank, Bank);
                mat.SetFloat("_RgBankNear", near);
                gi.GetTemporaryRT(Copied, fullW, fullH, 0, FilterMode.Point, hdr, RenderTextureReadWrite.Linear);
                gi.Blit(BuiltinRenderTextureType.CameraTarget, Copied);
                gi.SetGlobalTexture(In, Copied);
                Draw(gi, BuiltinRenderTextureType.CameraTarget, Pass.Sky);
                gi.ReleaseTemporaryRT(Copied);
                gi.ReleaseTemporaryRT(Bank);
            }

            if (smokeOn)
            {
                gi.SetGlobalTexture("_RgSmokeHist", smoke[prev]);
                Draw(gi, smoke[cur], Pass.Smoke);
                gi.SetGlobalTexture("_RgSmoke", smoke[cur]);
            }

            late.Clear();
            Draw(late, shafts, Pass.Lamps);
            late.GetTemporaryRT(BlurA, w, h, 0, FilterMode.Bilinear, hdr, RenderTextureReadWrite.Linear);
            late.SetGlobalTexture(In, shafts);
            late.SetGlobalFloat(Step, 2);
            Draw(late, BlurA, Pass.ShaftBlur);
            late.SetGlobalTexture(In, BlurA);
            late.SetGlobalFloat(Step, 1);
            Draw(late, shafts, Pass.ShaftBlur);
            late.ReleaseTemporaryRT(BlurA);
            late.Blit(BuiltinRenderTextureType.CameraTarget, fogged);
        }

        // Called around the game's post stack: transparents are in by then, bloom and tonemapping are not.
        internal void BeforePost(RenderTexture source)
        {
            if (!attached || glow == null) return;
            Graphics.Blit(source, glow);
            glow.GenerateMips();
            int prev = exposureFlip, cur = exposureFlip ^= 1;
            Shader.SetGlobalTexture(Glow, glow);
            Shader.SetGlobalTexture(Hist, exposure[prev]);
            mat.SetVector("_RgAdapt", new Vector4(1 - Mathf.Exp(-Time.unscaledDeltaTime / 1.2f), 1 + 1.2f * Plugin.DarkBrightness.Value));
            Graphics.Blit(null, exposure[cur], mat, (int)Pass.Exposure);
            Shader.SetGlobalTexture(ExposureId, exposure[cur]);
            Graphics.Blit(null, source, mat, (int)Pass.Mood);
            if (skyOn && extinction.w == 0)
            {
                mat.SetMatrix("_RgCloudPrev", prevSkyVP);
                Graphics.Blit(null, source, mat, (int)Pass.SeaHaze);
            }
            if (smokeOn) Graphics.Blit(null, source, mat, (int)Pass.SmokeAdd);
            // Not earlier: the water surface is transparent and would paint over them.
            Graphics.Blit(shafts, source, mat, (int)Pass.Add);
            if (extinction.w > 0 && Plugin.Particles.Value > 0)
            {
                Graphics.SetRenderTarget(source);
                mat.SetPass((int)Pass.Snow);
                Graphics.DrawProceduralNow(MeshTopology.Triangles, 6 * 9000);
            }
        }

        internal void Finish(RenderTexture source, RenderTexture destination)
        {
            var view = attached ? Plugin.DebugView.Value : DebugMode.None;
            mat.SetFloat("_RgDebug", (int)view);
            mat.SetFloat("_RgFrame", Time.frameCount % 1024);
            bool look = Plugin.Look.Value;
            mat.SetVector("_RgGrade", look ? new Vector4(Plugin.Sharpness.Value, Plugin.Contrast.Value, Plugin.Vibrance.Value, Plugin.Vignette.Value) : Vector4.zero);
            mat.SetVector("_RgGrade2", look ? new Vector4(Plugin.Grain.Value, Plugin.SplitTone.Value) : Vector4.zero);
            Shader.SetGlobalTexture(In, view == DebugMode.Shafts ? shafts : result);
            Graphics.Blit(source, destination, mat, (int)(view == DebugMode.None ? Pass.Grade : Pass.Debug));
        }

        void Draw(CommandBuffer cb, RenderTargetIdentifier target, Pass pass)
        {
            cb.SetRenderTarget(target);
            cb.DrawProcedural(Matrix4x4.identity, mat, (int)pass, MeshTopology.Triangles, 3);
        }

        void Attach(bool on)
        {
            if (on)
            {
                cam.AddCommandBuffer(CameraEvent.BeforeGBuffer, clear);
                cam.AddCommandBuffer(CameraEvent.BeforeReflections, relight);
                cam.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, gi);
                cam.AddCommandBuffer(CameraEvent.AfterImageEffectsOpaque, late);
                reset = true;
            }
            else
            {
                cam.RemoveCommandBuffer(CameraEvent.BeforeGBuffer, clear);
                cam.RemoveCommandBuffer(CameraEvent.BeforeReflections, relight);
                cam.RemoveCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, gi);
                cam.RemoveCommandBuffer(CameraEvent.AfterImageEffectsOpaque, late);
                DetachSun();
                Release();
            }
            attached = on;
        }

        void Allocate(float scale)
        {
            Release();
            fullW = cam.pixelWidth;
            fullH = cam.pixelHeight;
            w = (int)(fullW * scale);
            h = (int)(fullH * scale);
            const RenderTextureFormat hdr = RenderTextureFormat.ARGBHalf;
            for (int i = 0; i < 2; i++)
            {
                hist[i] = Make(w, h, hdr);
                clouds[i] = Make(w, h, hdr);
                smoke[i] = Make(w, h, hdr);
                dome[i] = Make(768, 768, hdr, true);
                refl[i] = Make(w, h, hdr);
                meta[i] = Make(w, h, RenderTextureFormat.RGFloat);
                meta[i].filterMode = FilterMode.Point;
                exposure[i] = Make(1, 1, RenderTextureFormat.RFloat);
                Graphics.Blit(Texture2D.whiteTexture, exposure[i]);
                voxels[i] = Make3D(Voxels, FilterMode.Point);
                for (int c = 0; c < 3; c++) probes[i, c] = Make3D(Probes, FilterMode.Bilinear);
            }
            depth = Make(w, h, RenderTextureFormat.RFloat, true);
            depth.filterMode = FilterMode.Point;
            scene = Make(fullW / 2, fullH / 2, hdr, true);
            result = Make(fullW, fullH, hdr);
            cloudShade = Make(512, 512, RenderTextureFormat.R8, true);
            domeSky = Make(1024, 1024, hdr, true);
            shafts = Make(w, h, hdr);
            living = Make(fullW, fullH, RenderTextureFormat.R8);
            glow = Make(fullW / 2, fullH / 2, hdr, true);
            fogged = Make(fullW / 2, fullH / 2, hdr);
            lampMaps = new RenderTexture(LampMapSize, LampMapSize, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
            { dimension = TextureDimension.Tex2DArray, volumeDepth = MaxLampMaps, filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
            lampMaps.Create();
            noise = Make3D(new Vector3Int(96, 96, 96), FilterMode.Bilinear);
            int kernel = volume.FindKernel("Noise");
            volume.SetTexture(kernel, "_NoiseOut", noise);
            volume.Dispatch(kernel, 24, 24, 24);
            accum = new ComputeBuffer(Voxels.x * Voxels.y * Voxels.z * 4, 4);
            accum.SetData(new uint[accum.count]);
            reset = true;
        }

        static RenderTexture Make(int w, int h, RenderTextureFormat f, bool mips = false)
        {
            var rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear)
            {
                useMipMap = mips, autoGenerateMips = false, wrapMode = TextureWrapMode.Clamp,
                filterMode = mips ? FilterMode.Trilinear : FilterMode.Bilinear, hideFlags = HideFlags.HideAndDontSave
            };
            rt.Create();
            return rt;
        }

        static RenderTexture Make3D(Vector3Int size, FilterMode filter)
        {
            var rt = new RenderTexture(size.x, size.y, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                dimension = TextureDimension.Tex3D, volumeDepth = size.z, enableRandomWrite = true,
                wrapMode = TextureWrapMode.Repeat, filterMode = filter, hideFlags = HideFlags.HideAndDontSave
            };
            rt.Create();
            return rt;
        }

        void Release()
        {
            var all = new List<RenderTexture> { scene, depth, result, living, shafts, glow, fogged, noise, lampMaps };
            all.AddRange(clouds);
            all.AddRange(smoke);
            all.AddRange(dome);
            shadeReady = false;
            all.Add(domeSky);
            all.Add(cloudShade);
            domeReady = false;
            all.AddRange(refl);
            all.AddRange(hist);
            all.AddRange(meta);
            all.AddRange(voxels);
            all.AddRange(exposure);
            foreach (var rt in probes) all.Add(rt);
            foreach (var rt in all)
                if (rt != null) { rt.Release(); Destroy(rt); }
            accum?.Dispose();
            accum = null;
            glow = null;
            w = h = fullW = fullH = 0;
        }

        void OnDisable()
        {
            if (attached) Attach(false);
            UpdateShadows(false);
            StyleSurface(false);
            HideCloudCards(false);
            HidePaintedClouds(false);
            HideBanks(false);
            ShipFx.HideStock(false);
            ShipFx.HideGun(null);
            if (stockShaftsOff && stockShafts != null) stockShafts.enabled = true;
            stockShaftsOff = false;
        }

        void OnDestroy()
        {
            foreach (var cb in new[] { clear, relight, gi, late, sunShadow, sunShafts }.Concat(lampCopies)) cb?.Dispose();
            if (mat != null) Destroy(mat);
        }
    }
}
