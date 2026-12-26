using BepInEx.Configuration;
using HarmonyLib;

namespace Regraphiced
{
    // A tab in the game's own options screen, built with the game's own controls. The panel is rebuilt each
    // time it opens, so it always shows current values. Fine tuning stays in the config file.
    [HarmonyPatch(typeof(uGUI_OptionsPanel), "AddTabs")]
    static class OptionsTab
    {
        static void Postfix(uGUI_OptionsPanel __instance)
        {
            var p = __instance;
            int t = p.AddTab("Regraphiced");
            Toggle(p, t, "Enabled (F8)", Plugin.Enabled);
            p.AddButton(t, Updater.Label, Updater.Click);

            p.AddHeading(t, "Brightness and colour");
            Slider(p, t, "Dark area brightness", Plugin.DarkBrightness);
            Slider(p, t, "Mood lighting", Plugin.Mood);
            Slider(p, t, "Torch and headlight power", Plugin.PlayerLights);
            Slider(p, t, "Glowing plants and creatures", Plugin.LivingGlow);
            Slider(p, t, "Glowing haze in the deep", Plugin.DeepGlow);
            Slider(p, t, "Vibrance", Plugin.Vibrance);
            Slider(p, t, "Sharpness", Plugin.Sharpness);

            p.AddHeading(t, "Water");
            Slider(p, t, "Water clarity", Plugin.Clarity);
            Slider(p, t, "Sun beams", Plugin.SunShafts);
            Slider(p, t, "Sun beam motion", Plugin.ShaftMotion);
            Slider(p, t, "Seabed light patterns", Plugin.Caustics);
            Slider(p, t, "Drifting particles", Plugin.Particles);
            Slider(p, t, "Silt", Plugin.Silt);
            Slider(p, t, "Bubbles", Plugin.Bubbles);
            Slider(p, t, "Vehicle wakes", Plugin.Wakes);

            p.AddHeading(t, "Sky");
            Toggle(p, t, "New sky", Plugin.Sky);
            Slider(p, t, "3D clouds", Plugin.Clouds);
            Toggle(p, t, "Cinematic day", Plugin.CinematicDay);
            Toggle(p, t, "Cinematic open sea", Plugin.OpenSea);
            Slider(p, t, "Cloud shadows", Plugin.CloudShadows);
            Slider(p, t, "Sunbeams through clouds", Plugin.CloudBeams);
            Toggle(p, t, "Planet rings", Plugin.PlanetRings);
            Slider(p, t, "Ring brightness", Plugin.RingBrightness);
            Slider(p, t, "Auroras, storms, shooting stars", Plugin.RareEvents);

            p.AddHeading(t, "The Aurora");
            Slider(p, t, "Smoke columns", Plugin.ShipSmoke);
            Slider(p, t, "Flames and fire light", Plugin.ShipFire);
            Slider(p, t, "Glowing wreck", Plugin.HotWreck);
            Slider(p, t, "Embers and ash", Plugin.Embers);
            Toggle(p, t, "Bigger explosion", Plugin.Explosion);
            Toggle(p, t, "Cinematic Sunbeam arrival", Plugin.Sunbeam);
            Toggle(p, t, "Soft edges on fire and smoke", Plugin.SoftFire);

            p.AddHeading(t, "Performance");
            Toggle(p, t, "Sharper textures", Plugin.SharpTextures);
            Toggle(p, t, "Make textures while playing" + TextureMaker.Progress, Plugin.MakeTextures);
            Toggle(p, t, "Bounce light and shadows", Plugin.Gi);
            Slider(p, t, "Lighting resolution", Plugin.GiScale);
            Slider(p, t, "Reflections", Plugin.Reflections);
            var lamps = (AcceptableValueRange<int>)Plugin.LampShadows.Description.AcceptableValues;
            p.AddSliderOption(t, "Lamps that cast shadows", Plugin.LampShadows.Value, lamps.MinValue, lamps.MaxValue,
                (int)Plugin.LampShadows.DefaultValue, 1, v => Plugin.LampShadows.Value = (int)v, SliderLabelMode.Int, "0",
                Plugin.LampShadows.Description.Description);
        }

        static void Toggle(uGUI_OptionsPanel p, int tab, string label, ConfigEntry<bool> e) =>
            p.AddToggleOption(tab, label, e.Value, v => e.Value = v, e.Description.Description);

        static void Slider(uGUI_OptionsPanel p, int tab, string label, ConfigEntry<float> e)
        {
            var r = (AcceptableValueRange<float>)e.Description.AcceptableValues;
            p.AddSliderOption(tab, label, e.Value, r.MinValue, r.MaxValue, (float)e.DefaultValue, 0.05f,
                v => e.Value = v, SliderLabelMode.Float, "0.00", e.Description.Description);
        }
    }
}
