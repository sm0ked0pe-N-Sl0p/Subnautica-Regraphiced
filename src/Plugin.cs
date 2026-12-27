using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.PostProcessing;
using UnityEngine.Rendering;

namespace Regraphiced
{
    [BepInPlugin("sm0ked0pe-N-Sl0p.regraphiced", "Regraphiced", Version)]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;
        internal static ConfigEntry<bool> Enabled, Taa, Aces, Gi, Look;
        internal static ConfigEntry<float> ShipSmoke, ShipFire, HotWreck, Embers;
        internal static ConfigEntry<bool> Explosion, Sunbeam, SoftFire;
        internal static ConfigEntry<float> GiRadius, GiThickness, GiIntensity, AoPower, AoRadius, AoDirect, GiScale, ProbeIntensity,
            SunShafts, LampShafts, ShaftMotion, ShaftContrast, Sharpness, Contrast, Vibrance, LivingGlow, Vignette, Grain, SplitTone,
            Mood, DarkBrightness, PlayerLights, SurfaceDetail, ShadowDistance, Clarity, Caustics, LeafLight, Particles, DistanceBlur, Clouds, Silt, Bubbles, Wakes, HorizonHaze, RareEvents, RingBrightness, Reflections, CloudShadows, CloudBeams, DeepGlow;
        internal static ConfigEntry<int> TextureMinFps;
        internal static ConfigEntry<bool> SurfaceStyle, OpenSea, SharpTextures, Sky, CinematicDay, PlanetRings, MakeTextures, CheckUpdates;
        internal static float StockBloom = -1;
        internal static ConfigEntry<int> GiHistory, LampShadows;
        internal const string Version = "1.2.0";
        internal static ConfigEntry<DebugMode> DebugView;
        static ConfigEntry<KeyboardShortcut> toggleKey;
        static AssetBundle bundle;
        static Camera giCamera;

        internal static bool GiActive => Enabled.Value && Gi.Value && !UnityEngine.XR.XRSettings.enabled;

        void Awake()
        {
            Log = Logger;
            Enabled = Config.Bind("General", "Enabled", true, "Master switch. Off = stock rendering.");
            toggleKey = Config.Bind("General", "ToggleKey", new KeyboardShortcut(KeyCode.F8), "Toggles Enabled in game.");
            Taa = Config.Bind("Image", "TemporalAA", true, "Use the game's TAA instead of FXAA.");
            Aces = Config.Bind("Image", "AcesTonemapping", true, "Use the game's ACES colour grading.");
            SharpTextures = Config.Bind("Image", "SharpTextures", true, "Use the higher resolution textures in the textures folder.");
            MakeTextures = Config.Bind("Image", "MakeTexturesInBackground", true, "Make the sharper textures from your own game files while you play. Turn off to pause.");
            TextureMinFps = Config.Bind("Image", "TextureMakerMinFps", 60, new ConfigDescription("Texture making pauses during play when the game runs slower than this.", new AcceptableValueRange<int>(20, 240)));
            CheckUpdates = Config.Bind("General", "CheckForUpdates", true, "Ask GitHub for a newer version when the game starts. Nothing is installed until you click update.");
            Gi = Config.Bind("GI", "Enabled", true, "AO, bounce light and light shafts. Replaces the game's AO.");
            GiRadius = Config.Bind("GI", "BounceRadius", 12f, new ConfigDescription("Reach of bounce light in metres.", new AcceptableValueRange<float>(0.5f, 40f)));
            GiThickness = Config.Bind("GI", "Thickness", 0.5f, new ConfigDescription("Assumed object thickness in metres.", new AcceptableValueRange<float>(0.05f, 5f)));
            GiIntensity = Config.Bind("GI", "BounceIntensity", 2.5f, new ConfigDescription("Bounce light strength.", new AcceptableValueRange<float>(0f, 5f)));
            AoPower = Config.Bind("GI", "AoPower", 2.2f, new ConfigDescription("AO contrast.", new AcceptableValueRange<float>(0.5f, 4f)));
            AoRadius = Config.Bind("GI", "AoRadius", 2.5f, new ConfigDescription("Reach of contact shadows in metres.", new AcceptableValueRange<float>(0.2f, 10f)));
            AoDirect = Config.Bind("GI", "AoOnDirectLight", 0.8f, new ConfigDescription("How much AO also darkens direct light.", new AcceptableValueRange<float>(0f, 1f)));
            GiHistory = Config.Bind("GI", "HistoryFrames", 24, new ConfigDescription("Temporal accumulation length.", new AcceptableValueRange<int>(1, 64)));
            GiScale = Range("GI", "ResolutionScale", 0.5f, 0.25f, 1f, "Resolution AO and bounce light are traced at. Lower is faster.");
            ProbeIntensity = Range("GI", "OffscreenLight", 1f, 0f, 3f, "Strength of bounce light from surfaces outside the view.");
            SunShafts = Range("Shafts", "Sun", 1f, 0f, 5f, "Underwater sun beam strength. 0 restores the game's own.");
            ShaftMotion = Range("Shafts", "ShaftMotion", 0.25f, 0f, 1f, "How fast sun beams drift and change. 0 = frozen, 1 = the game's own lively pattern.");
            ShaftContrast = Range("Shafts", "ShaftContrast", 0.6f, 0f, 1f, "Difference between bright and dark beams.");
            LampShafts = Range("Shafts", "Lamps", 1f, 0f, 5f, "Glow around lamps in water. 0 = off.");
            LampShadows = Config.Bind("Shafts", "LampShadows", 2, new ConfigDescription("How many torches and headlights cast shadows. Each one costs frame time.", new AcceptableValueRange<int>(0, 4)));
            Look = Config.Bind("Look", "Enabled", true, "Final sharpening and grading. The HUD is not affected.");
            Sharpness = Range("Look", "Sharpness", 0.6f, 0f, 1f, "Contrast-adaptive sharpening.");
            Contrast = Range("Look", "Contrast", 0.3f, 0f, 1f, "S-curve strength.");
            Vibrance = Range("Look", "Vibrance", 0.1f, -1f, 1f, "Saturation boost for dull colours.");
            LivingGlow = Range("Look", "LivingGlow", 1f, 0f, 1f, "Keeps glowing plants, creatures and screens in their own colours instead of tinting them with the water.");
            Vignette = Range("Look", "Vignette", 0.2f, 0f, 1f, "Corner darkening.");
            Grain = Range("Look", "Grain", 0.012f, 0f, 0.1f, "Film grain.");
            SplitTone = Range("Look", "SplitTone", 1f, 0f, 3f, "Cool shadows, warm highlights.");
            Mood = Range("Mood", "Strength", 1f, 0f, 1f, "How far lighting departs from the stock look: darker shadows, deeper water, eye adaptation.");
            DarkBrightness = Range("Mood", "DarkAreaBrightness", 1f, 0f, 3f, "Raise if caves and nights are too dark to play.");
            PlayerLights = Range("Mood", "PlayerLights", 0.6f, 0f, 3f, "Extra power for torches and headlights.");
            SurfaceDetail = Range("Mood", "SurfaceDetail", 1f, 0f, 2f, "Fine bumps and wet sheen on nearby surfaces.");
            Clarity = Range("Mood", "WaterClarity", 0.35f, 0f, 0.8f, "How much of the water haze is removed.");
            ShadowDistance = Range("Mood", "ShadowDistance", 100f, 30f, 200f, "Sun shadow reach in metres. Stock is 50.");
            DeepGlow = Range("Mood", "DeepGlow", 1f, 0f, 3f, "Glowing haze of the deep places: the Lost River, the lava zone and others.");
            Caustics = Range("Water", "Caustics", 1f, 0f, 3f, "Extra brightness of moving light patterns on the seabed.");
            SurfaceStyle = Config.Bind("Water", "SurfaceStyle", true, "Sharper glints, more foam and sea-green backlight on the water surface.");
            OpenSea = Config.Bind("Water", "OpenSea", true, "Long swell, wind streaks and mirrored sky on far water, in place of the repeating wave pattern.");
            Particles = Range("Water", "Particles", 1f, 0f, 3f, "Drifting specks that catch sunbeams and lamps.");
            DistanceBlur = Range("Water", "DistanceBlur", 0.7f, 0f, 1.5f, "Softness of far terrain under water.");
            Silt = Range("Water", "Silt", 1f, 0f, 3f, "Clouds of sand kicked up when moving close to the seabed.");
            Bubbles = Range("Water", "Bubbles", 1f, 0f, 3f, "Bubbles off fast swimmers and when diving in.");
            Wakes = Range("Water", "Wakes", 1f, 0f, 3f, "Bubble trails behind vehicles.");
            LeafLight = Range("Mood", "LeafLight", 1f, 0f, 3f, "Sunlight glowing through kelp and plants.");
            Sky = Config.Bind("Sky", "Enabled", true, "Sunset colour, sun disc, stars, planet glow and planet-shine at night.");
            Clouds = Range("Sky", "VolumetricClouds", 0.55f, 0f, 1f, "Cover of the added 3D clouds. 0 = only the game's own.");
            CinematicDay = Config.Bind("Sky", "CinematicDay", true, "Towering clouds with shadows on the sea, a deeper blue sky and a sunlit planet by day. Replaces the game's painted clouds.");
            CloudShadows = Range("Sky", "CloudShadows", 1f, 0f, 1.5f, "How much passing clouds dim the sea, the land and the water below.");
            CloudBeams = Range("Sky", "CloudBeams", 1f, 0f, 3f, "Sunbeams through gaps in the clouds, above water.");
            HorizonHaze = Range("Sky", "HorizonHaze", 0.8f, 0f, 1f, "Haze that softens the horizon and distant land.");
            PlanetRings = Config.Bind("Sky", "PlanetRings", false, "Rings around the planet. Not part of the game's own look.");
            RingBrightness = Range("Sky", "RingBrightness", 1f, 0f, 3f, "Brightness of the planet's rings, when they are on.");
            RareEvents = Range("Sky", "RareEvents", 1f, 0f, 3f, "How often aurora curtains, shooting stars and distant storms appear. 0 = never.");
            ShipSmoke = Range("Ship", "Smoke", 1f, 0f, 2f, "Tall smoke columns over the Aurora that lean and drift with the wind. 0 = the game's own.");
            ShipFire = Range("Ship", "Fire", 1f, 0f, 3f, "Large flames on the Aurora and their light on hull, smoke and sea. 0 = the game's own.");
            HotWreck = Range("Ship", "GlowingWreck", 1f, 0f, 3f, "Burnt metal of the wreck still glows after the explosion.");
            Embers = Range("Ship", "Embers", 1f, 0f, 3f, "Sparks rising from the fires and ash drifting down near the ship.");
            Sunbeam = Config.Bind("Ship", "Sunbeam", true, "Light, a larger blast and torn clouds when the Sunbeam arrives.");
            Explosion = Config.Bind("Ship", "Explosion", true, "A larger fireball, light on everything around and a shock wave across the sea when the Aurora blows up.");
            SoftFire = Config.Bind("Ship", "SoftFire", true, "Smoke and fire without hard edges where they touch walls and water. Applies everywhere, not only on the Aurora.");
            Reflections = Range("Reflections", "Strength", 1f, 0f, 2f, "Screen reflections on metal and wet surfaces. 0 = the game's own.");
            DebugView = Config.Bind("GI", "DebugView", DebugMode.None, "Show one buffer on screen.");
            Config.SettingChanged += (s, e) => Refresh();

            var path = Path.Combine(Path.GetDirectoryName(Info.Location), "regraphiced");
            bundle = AssetBundle.LoadFromFile(path);
            if (bundle == null) Log.LogError("Shader bundle missing or unreadable: " + path);

            new Harmony("sm0ked0pe-N-Sl0p.regraphiced").PatchAll();
            SpawnHidden<Driver>("Regraphiced");
            SpawnHidden<WaterFx>("RegraphicedWater");
            SpawnHidden<Embers>("RegraphicedEmbers");
            SpawnHidden<SoftFire>("RegraphicedSoftFire");
            SpawnHidden<Toast>("RegraphicedToast");
            SpawnHidden<Textures>("RegraphicedTextures");
            SpawnHidden<TextureMaker>("RegraphicedTextureMaker");
            SpawnHidden<Updater>("RegraphicedUpdater");
            Shots.TryStart();
        }

        ConfigEntry<float> Range(string section, string key, float value, float min, float max, string text) =>
            Config.Bind(section, key, value, new ConfigDescription(text, new AcceptableValueRange<float>(min, max)));

        // Makes UwePostProcessingManager rebuild its profile next frame; the value itself is unchanged.
        internal static void Refresh() =>
            UwePostProcessingManager.ToggleDithering(UwePostProcessingManager.GetDitheringEnabled());

        // Subnautica's SceneCleaner destroys ordinary root objects, BepInEx's own manager included.
        internal static void SpawnHidden<T>(string name) where T : Component
        {
            var go = new GameObject(name) { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(go);
            go.AddComponent<T>();
        }

        class Driver : MonoBehaviour
        {
            void Update()
            {
                if (toggleKey.Value.IsDown())
                {
                    Enabled.Value = !Enabled.Value;
                    Log.LogInfo("toggled " + (Enabled.Value ? "on" : "off"));
                }
                var cam = MainCamera.camera;
                if (cam == null || cam == giCamera) return;
                giCamera = cam;
                cam.gameObject.AddComponent<GiRenderer>();
                Log.LogInfo("GI attached to " + cam.name);
            }
        }

        internal static T Load<T>(string name) where T : Object
        {
            if (bundle != null)
                foreach (var a in bundle.LoadAllAssets<T>())
                    if (a.name == name) return a;
            return null;
        }
    }

    public enum DebugMode { None, AO, GI, Probes, Shafts, Motion, Living }

    // Overrides the live profile only, so the player's saved options are never touched.
    [HarmonyPatch(typeof(UwePostProcessingManager), "ApplySettingsToProfile")]
    static class ProfilePatch
    {
        static void Postfix(UwePostProcessingManager __instance)
        {
            if (!Plugin.Enabled.Value || UnityEngine.XR.XRSettings.enabled)
            {
                if (Plugin.StockBloom < 0) return;
                var stock = __instance.behaviour.profile.bloom.settings;
                stock.bloom.intensity = Plugin.StockBloom;
                __instance.behaviour.profile.bloom.settings = stock;
                return;
            }
            if (Plugin.Taa.Value) __instance.SetAA(AntialiasingModel.Method.Taa, 3);
            if (Plugin.Aces.Value) __instance.SetColorGrading(2);
            if (Plugin.Gi.Value) __instance.SetAO(0);
            var bloom = __instance.behaviour.profile.bloom.settings;
            if (Plugin.StockBloom < 0) Plugin.StockBloom = bloom.bloom.intensity;
            bloom.bloom.intensity = Plugin.StockBloom * (1 + 0.6f * Plugin.Mood.Value);
            __instance.behaviour.profile.bloom.settings = bloom;
            __instance.behaviour.enabled = true;
        }
    }

    [HarmonyPatch(typeof(ScreenSpaceReflectionComponent), "active", MethodType.Getter)]
    static class StockReflectionPatch
    {
        static void Postfix(ref bool __result) => __result &= !(Plugin.GiActive && Plugin.Reflections.Value > 0);
    }

    // The game gives the water a tiny sky picture with the painted clouds on it.
    [HarmonyPatch(typeof(uSky.uSkymapRenderer), "GetSkyTexture")]
    static class WaterSkyPatch
    {
        static void Postfix(ref RenderTexture __result)
        {
            var ours = Plugin.GiActive && GiRenderer.Main != null ? GiRenderer.Main.WaterSky : null;
            if (ours != null) __result = ours;
        }
    }

    // Clearer water for every shader that applies the game's fog, transparents included.
    [HarmonyPatch(typeof(WaterscapeVolume), "PreRender")]
    static class ClarityPatch
    {
        static readonly int Scale = Shader.PropertyToID("_UweExtinctionAndScatteringScale");
        static void Postfix(Camera camera)
        {
            if (Plugin.GiActive && camera == MainCamera.camera && camera.transform.position.y < 0)
                Shader.SetGlobalFloat(Scale, Shader.GetGlobalFloat(Scale) * (1 - Plugin.Clarity.Value * Plugin.Mood.Value * (GiRenderer.Main != null ? GiRenderer.Main.Clarity : 1)));
        }
    }

    // Wraps the game's post stack so the final look sees its finished image, before the HUD is drawn.
    [HarmonyPatch(typeof(PostProcessingBehaviour), "OnRenderImage")]
    static class FinalPatch
    {
        static bool Active(Component c) => Plugin.Enabled.Value && !UnityEngine.XR.XRSettings.enabled
            && GiRenderer.Main != null && GiRenderer.Main.Ready && c.gameObject == GiRenderer.Main.gameObject;

        static void Prefix(PostProcessingBehaviour __instance, RenderTexture source, ref RenderTexture destination, out RenderTexture[] __state)
        {
            __state = null;
            if (!Active(__instance)) return;
            GiRenderer.Main.BeforePost(source);
            var temp = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            __state = new[] { temp, destination };
            destination = temp;
        }

        static void Postfix(RenderTexture[] __state)
        {
            if (__state == null) return;
            GiRenderer.Main.Finish(__state[0], __state[1]);
            RenderTexture.ReleaseTemporary(__state[0]);
        }
    }
}
