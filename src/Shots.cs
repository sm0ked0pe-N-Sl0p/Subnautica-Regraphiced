using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace Regraphiced
{
    // Dev harness, inert unless REGRAPHICED_SHOTS names an output directory (see shots.sh).
    // Starts a creative game, visits each line of scenes.txt, freezes time, and captures the
    // same instant with the mod off and on.
    static class Shots
    {
        static string dir;

        internal static bool Active => !string.IsNullOrEmpty(dir);   // captures freeze time but should count as play

        internal static void TryStart()
        {
            dir = Environment.GetEnvironmentVariable("REGRAPHICED_SHOTS");
            if (string.IsNullOrEmpty(dir)) return;
            Plugin.SpawnHidden<Runner>("RegraphicedShots");
        }

        class Runner : MonoBehaviour
        {
            // REGRAPHICED_MENU=main or game (the pause menu): open our options tab, move every control, confirm the config follows, then quit.
            static IEnumerator CheckOptions()
            {
                yield return new WaitForSecondsRealtime(3);
                var panel = FindObjectOfType<uGUI_OptionsPanel>();
                var tabs = (IList)AccessTools.Field(typeof(uGUI_TabbedControlsPanel), "tabs").GetValue(panel);
                AccessTools.Method(typeof(uGUI_TabbedControlsPanel), "SelectTab").Invoke(panel, new object[] { tabs.Count - 1 });
                yield return new WaitForSecondsRealtime(1);
                ScreenCapture.CaptureScreenshot(Path.Combine(dir, "options-top.png"));
                yield return new WaitForSecondsRealtime(1);
                var pane = panel.panesContainer.GetChild(panel.panesContainer.childCount - 1);
                var scroll = pane.GetComponentInChildren<UnityEngine.UI.ScrollRect>();
                if (scroll != null) scroll.verticalNormalizedPosition = 0;
                yield return new WaitForSecondsRealtime(1);
                ScreenCapture.CaptureScreenshot(Path.Combine(dir, "options-bottom.png"));
                yield return new WaitForSecondsRealtime(1);
                int changed = 0, controls = 0;
                BepInEx.Configuration.SettingChangedEventArgs last = null;
                EventHandler<BepInEx.Configuration.SettingChangedEventArgs> seen = (s, e) => last = e;
                Plugin.Enabled.ConfigFile.SettingChanged += seen;
                foreach (var c in pane.GetComponentsInChildren<UnityEngine.UI.Selectable>(true))
                {
                    var slider = c as UnityEngine.UI.Slider;
                    var toggle = c as UnityEngine.UI.Toggle;
                    if (slider == null && toggle == null) continue;
                    controls++;
                    last = null;
                    if (slider != null)
                    {
                        float old = slider.value;
                        slider.value = old == slider.maxValue ? slider.minValue : slider.maxValue;
                        if (last != null) changed++;
                        yield return null; yield return null;
                        slider.value = old;
                    }
                    else
                    {
                        toggle.isOn = !toggle.isOn;
                        if (last != null) changed++;
                        yield return null; yield return null;
                        toggle.isOn = !toggle.isOn;
                    }
                }
                Plugin.Enabled.ConfigFile.SettingChanged -= seen;
                Plugin.Log.LogInfo("shots: options " + changed + "/" + controls + " controls reach the config");
                foreach (var d in Plugin.Enabled.ConfigFile.Keys)
                {
                    var e = Plugin.Enabled.ConfigFile[d];
                    if (!e.BoxedValue.Equals(e.DefaultValue)) Plugin.Log.LogInfo("shots: options left changed: " + d + " " + e.BoxedValue);
                }
                yield return new WaitForSecondsRealtime(3);   // BepInEx writes its log every two seconds
                ScreenCapture.CaptureScreenshot(Path.Combine(dir, "options-after.png"));
                yield return new WaitForSecondsRealtime(1);
            }

            IEnumerator Start()
            {
                Application.runInBackground = true;
                QualitySettings.vSyncCount = 0;
                uGUI_MainMenu menu;
                while ((menu = uGUI_MainMenu.main) == null) yield return null;
                yield return new WaitForSecondsRealtime(8);
                // REGRAPHICED_JOIN=<port>: join a local Nitrox server instead (see nitrox-test.sh).
                var join = Environment.GetEnvironmentVariable("REGRAPHICED_JOIN");
                if (!string.IsNullOrEmpty(join))
                {
                    var backend = AccessTools.TypeByName("NitroxClient.MonoBehaviours.Gui.MainMenu.ServerJoin.JoinServerBackend");
                    AccessTools.Method(backend, "StartMultiplayerClientAsync")
                        .Invoke(null, new object[] { System.Net.IPAddress.Loopback, int.Parse(join) });
                    yield return new WaitForSecondsRealtime(8);
                    AccessTools.Method(backend, "RequestSessionReservation").Invoke(null, new object[] { "tester", Color.cyan });
                }
                else
                {
                // Press the update button until the game closes itself (see update-test.sh).
                if (Environment.GetEnvironmentVariable("REGRAPHICED_MENU") == "update")
                {
                    for (int i = 0; i < 6; i++)
                    {
                        Plugin.Log.LogInfo("shots: version " + Plugin.Version + ", button says: " + Updater.Label);
                        ScreenCapture.CaptureScreenshot(Path.Combine(dir, Plugin.Version + "-" + i + ".png"));
                        yield return new WaitForSecondsRealtime(1);
                        Updater.Click();
                        yield return new WaitForSecondsRealtime(3);
                    }
                    Application.Quit();
                    yield break;
                }
                if (Environment.GetEnvironmentVariable("REGRAPHICED_MENU") == "main")
                {
                    MainMenuRightSide.main.OpenGroup("Options");
                    yield return CheckOptions();
                    Application.Quit();
                    yield break;
                }
                Plugin.Log.LogInfo("shots: starting creative game");
                // Must outlive the menu, which is destroyed mid-load.
                UWE.CoroutineHost.StartCoroutine((IEnumerator)AccessTools.Method(typeof(uGUI_MainMenu), "StartNewGame")
                    .Invoke(menu, new object[] { GameMode.Creative }));
                }
                while (Player.main == null || LargeWorldStreamer.main == null || !LargeWorldStreamer.main.IsReady()
                       || WaitScreen.IsWaiting)
                {
                    if (Time.realtimeSinceStartup > 240)
                    {
                        Plugin.Log.LogError("shots: world never finished loading, giving up");
                        Application.Quit();
                        yield break;
                    }
                    yield return new WaitForSecondsRealtime(1);
                }
                yield return new WaitForSecondsRealtime(5);
                if (Environment.GetEnvironmentVariable("REGRAPHICED_MENU") == "game")
                {
                    AccessTools.Method(typeof(uGUI_SceneIntro), "Stop").Invoke(uGUI.main.intro, new object[] { true });
                    Player.main.SetPosition(new Vector3(20, -8, 30));
                    yield return new WaitForSecondsRealtime(5);
                    IngameMenu.main.Open();
                    yield return new WaitForSecondsRealtime(1);
                    IngameMenu.main.ChangeSubscreen("Options");
                    yield return CheckOptions();
                    Application.Quit();
                    yield break;
                }

                if (!string.IsNullOrEmpty(join))
                {
                    Plugin.Log.LogInfo("shots: joined multiplayer world");
                    AccessTools.Method(typeof(uGUI_SceneIntro), "Stop").Invoke(uGUI.main.intro, new object[] { true });
                    Player.main.escapePod.Update(false);
                    float hold = Time.realtimeSinceStartup + 15;
                    while (Time.realtimeSinceStartup < hold)
                    {
                        Player.main.SetPosition(new Vector3(20, -8, 30));
                        Player.main.GetComponent<Rigidbody>().velocity = Vector3.zero;
                        Aim(40, 15);
                        yield return null;
                    }
                    ScreenCapture.CaptureScreenshot(Path.Combine(dir, "nitrox-mod.png"));
                    // The caller presses the toggle key in this window.
                    yield return new WaitForSecondsRealtime(20);
                    ScreenCapture.CaptureScreenshot(Path.Combine(dir, "nitrox-toggled.png"));
                    yield return new WaitForSecondsRealtime(2);
                    Plugin.Log.LogInfo("shots: done");
                    Application.Quit();
                    yield break;
                }

                foreach (var l in GotoConsoleCommand.main.data.locations)
                    Plugin.Log.LogInfo($"shots: location {l.name} {l.position}");
                foreach (var b in WaterBiomeManager.main.biomeSettings)
                    Plugin.Log.LogInfo($"shots: biome {b.name} abs={b.settings.absorption} scat={b.settings.scattering} col={b.settings.scatteringColor} murk={b.settings.murkiness} em={b.settings.emissive} x{b.settings.emissiveScale} sun={b.settings.sunlightScale} amb={b.settings.ambientScale} start={b.settings.startDistance}");
                foreach (var f in typeof(WaterSurface).GetFields())
                    if (f.FieldType == typeof(float) || f.FieldType == typeof(int) || f.FieldType == typeof(Color))
                        Plugin.Log.LogInfo($"shots: surface {f.Name}={f.GetValue(WaterSurface.Get())}");
                GraphicsHigh();
                DevConsole.SendConsoleCommand("nodamage");
                DevConsole.SendConsoleCommand("oxygen");
                DevConsole.SendConsoleCommand("invisible");
                HideForScreenshots.Hide(HideForScreenshots.HideType.Mask | HideForScreenshots.HideType.HUD
                                        | HideForScreenshots.HideType.ViewModel);

                foreach (var raw in File.ReadAllLines(Path.Combine(dir, "scenes.txt")))
                {
                    var f = raw.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length < 7 || f[0].StartsWith("#")) continue;
                    var v = new float[6];
                    for (int i = 0; i < 6; i++) v[i] = float.Parse(f[i + 1], CultureInfo.InvariantCulture);
                    yield return Scene(f[0], new Vector3(v[0], v[1], v[2]), v[3], v[4], v[5]);
                }
                Plugin.DebugView.Value = DebugMode.None;
                Plugin.Log.LogInfo("shots: done");
                Application.Quit();
            }

            Light lamp;
            static Vehicle ride;

            // "torch..." scenes hold a real flashlight, "seamoth..." scenes sit in a real Seamoth.
            IEnumerator Equip(string name, Vector3 pos, float yaw, float pitch)
            {
                if (ride != null && !name.StartsWith("seamoth"))
                {
                    Player.main.ToNormalMode(false);
                    Player.main.transform.parent = null;
                    // Otherwise the Seamoth's heading is added to every later scene's.
                    Player.main.transform.rotation = Quaternion.identity;
                    Destroy(ride.gameObject);
                    ride = null;
                }
                var result = new TaskResult<GameObject>();
                if (name.StartsWith("seamoth") && ride == null)
                {
                    var task = CraftData.GetPrefabForTechTypeAsync(TechType.Seamoth, false); yield return task; result.Set(task.GetResult());
                    var go = Instantiate(result.Get(), pos, Quaternion.Euler(pitch, yaw, 0));
                    go.SetActive(true);
                    yield return null;
                    ride = go.GetComponent<Vehicle>();
                    yield return new WaitForSecondsRealtime(1);
                    AccessTools.Method(ride.GetType(), "EnterVehicle").Invoke(ride, new object[] { Player.main, true, false });
                    foreach (var e in go.GetComponentsInChildren<EnergyMixin>()) yield return e.SpawnDefaultAsync(1, new TaskResult<bool>());
                }
                if (name.StartsWith("torch"))
                {
                    var task = CraftData.GetPrefabForTechTypeAsync(name.Contains("scan") ? TechType.Scanner : TechType.Flashlight, false); yield return task; result.Set(task.GetResult());
                    var go = Instantiate(result.Get());
                    go.SetActive(true);
                    Inventory.main.ForcePickup(go.GetComponent<Pickupable>());
                    yield return null;
                    var slots = Inventory.main.quickSlots;
                    foreach (var item in Inventory.main.container)
                        if (item.item.gameObject == go) slots.Bind(0, item);
                    slots.SelectImmediate(0);
                    yield return new WaitForSecondsRealtime(5);
                    var toggle = go.GetComponent<FlashLight>()?.toggleLights;
                    if (toggle != null) { toggle.SetLightsActive(true); toggle.lightsParent.SetActive(true); }
                }
                foreach (var l in FindObjectsOfType<Light>())
                    if (l.type == LightType.Spot && l.isActiveAndEnabled && Vector3.Distance(l.transform.position, pos) < 30)
                        Plugin.Log.LogInfo($"shots: spot {l.name} under {l.transform.root.name} range={l.range} angle={l.spotAngle} power={l.intensity} shadows={l.shadows}");
            }

            IEnumerator Scene(string name, Vector3 pos, float yaw, float pitch, float time)
            {
                Time.timeScale = 1;
                DayNightCycle.main.SetDayNightTime(time);
                if (name.StartsWith("seamoth")) { Player.main.SetPosition(pos); yield return new WaitForSecondsRealtime(3); }
                if (!name.StartsWith("torch")) yield return Equip(name, pos, yaw, pitch);
                if (name.StartsWith("cyclops"))
                {
                    Player.main.SetPosition(pos);
                    yield return new WaitForSecondsRealtime(3);
                    var sub = FindObjectsOfType<SubRoot>().FirstOrDefault(x => x.isCyclops);
                    if (sub == null)
                    {
                        DevConsole.SendConsoleCommand("sub cyclops");
                        for (float t = 0; t < 30 && sub == null; t += Time.unscaledDeltaTime) { yield return null; sub = FindObjectsOfType<SubRoot>().FirstOrDefault(x => x.isCyclops); }
                        yield return new WaitForSecondsRealtime(3);
                    }
                    if (sub == null) { Plugin.Log.LogWarning("shots: no cyclops"); yield break; }
                    sub.GetComponent<Rigidbody>().isKinematic = true;
                    sub.transform.SetPositionAndRotation(pos, Quaternion.identity);
                    Player.main.SetCurrentSub(sub, true);
                    pos = sub.GetComponentInChildren<RespawnPoint>(true).GetSpawnPosition();
                }
                // "...whole" and "...wreck" show the Aurora before and after it blows up.
                bool wreck = name.Contains("wreck"), ship = wreck || name.Contains("whole");
                if (ship)
                {
                    CrashedShipExploder.main.timeToStartCountdown = DayNightCycle.main.timePassedAsFloat + (wreck ? -5000 : 50000);
                    AccessTools.Method(typeof(CrashedShipExploder), "SwapModels").Invoke(CrashedShipExploder.main, new object[] { wreck });
                }
                var body = Player.main.GetComponent<Rigidbody>();
                float until = Time.realtimeSinceStartup + 10;
                float cap = until + 60;
                // Hold the player in place while terrain streams in around it.
                while (Time.realtimeSinceStartup < until
                       || !LargeWorldStreamer.main.IsWorldSettled() && Time.realtimeSinceStartup < cap)
                {
                    if (ride == null) Player.main.SetPosition(pos);
                    else { ride.transform.position = pos; ride.GetComponent<Rigidbody>().velocity = Vector3.zero; }
                    body.velocity = Vector3.zero;
                    Aim(yaw, pitch);
                    yield return null;
                }
                if (name.StartsWith("find"))
                {
                    // Scout: from random free spots nearby, prefer views where most rays hit something 8 to 70 m away.
                    float best = -1;
                    Vector3 bestPos = pos;
                    float bestYaw = yaw;
                    if (name.StartsWith("findlava"))
                        foreach (var r in FindObjectsOfType<Renderer>())
                        {
                            if (r.sharedMaterial == null || !r.sharedMaterial.name.ToLower().Contains("lava")) continue;
                            var target = r.bounds.center;
                            if (Vector3.Distance(target, pos) > 250) continue;
                            for (int i = 0; i < 4; i++)
                            {
                                var q = target + Quaternion.Euler(0, UnityEngine.Random.value * 360, 0) * new Vector3(0, 9, 26);
                                if (Physics.CheckSphere(q, 3, -1, QueryTriggerInteraction.Ignore)) continue;
                                if (Physics.Linecast(q, target, out var block, -1, QueryTriggerInteraction.Ignore) && block.distance < 18) continue;
                                float size = Mathf.Min(r.bounds.size.magnitude, 40);
                                if (size <= best) continue;
                                best = size; bestPos = q;
                                bestYaw = Quaternion.LookRotation(target - q).eulerAngles.y;
                                Plugin.Log.LogInfo($"shots: lava candidate {r.name} {r.sharedMaterial.name} {target}");
                            }
                        }
                    else for (int i = 0; i < 400; i++)
                    {
                        var q = pos + UnityEngine.Random.insideUnitSphere * 45;
                        float y = UnityEngine.Random.value * 360;
                        if (Physics.CheckSphere(q, 3, -1, QueryTriggerInteraction.Ignore)) continue;
                        // Inside solid terrain there is nothing above and below to hit from the inside.
                        if (!Physics.Raycast(q, Vector3.down, 60, -1, QueryTriggerInteraction.Ignore)) continue;
                        float score = 0;
                        for (int a = -2; a <= 2; a++)
                        for (int b = -1; b <= 1; b++)
                            if (Physics.Raycast(q, Quaternion.Euler(8 + b * 14, y + a * 16, 0) * Vector3.forward, out var hit, 90, -1, QueryTriggerInteraction.Ignore))
                                score += hit.distance < 8 ? -1 : hit.distance < 70 ? 1 : 0.3f;
                        if (score > best) { best = score; bestPos = q; bestYaw = y; }
                    }
                    pos = bestPos; yaw = bestYaw; pitch = name.StartsWith("findlava") ? 16 : 8;
                    Plugin.Log.LogInfo($"shots: found {name} {pos.x:F0} {pos.y:F0} {pos.z:F0} {yaw:F0} 8 {time} score={best} biome={LargeWorld.main.GetBiome(pos)}");
                    float settle = Time.realtimeSinceStartup + 4;
                    while (Time.realtimeSinceStartup < settle)
                    {
                        Player.main.SetPosition(pos);
                        body.velocity = Vector3.zero;
                        Aim(yaw, pitch);
                        yield return null;
                    }
                }
                HideForScreenshots.Hide(HideForScreenshots.HideType.None);
                HideForScreenshots.Hide(HideForScreenshots.HideType.Mask | HideForScreenshots.HideType.HUD
                                        | HideForScreenshots.HideType.ViewModel);
                if (name.StartsWith("torch"))
                {
                    HideForScreenshots.Hide(HideForScreenshots.HideType.None);
                    HideForScreenshots.Hide(HideForScreenshots.HideType.Mask | HideForScreenshots.HideType.HUD);
                    yield return Equip(name, pos, yaw, pitch);
                    Player.main.SetPosition(pos);
                }
                else Inventory.main.quickSlots.DeselectImmediate();
                yield return null;
                if (name.StartsWith("seamoth")) { var t = ride.GetComponent<SeaMoth>().toggleLights; t.SetLightsActive(true); t.lightsParent.SetActive(true); yield return null; yield return null; }
                // "silt": swim backward over the seabed. "wake": a Seamoth crosses in front.
                if (name.StartsWith("silt"))
                    for (float t = 0; t < 2.5f; t += Time.deltaTime)
                    {
                        Player.main.SetPosition(pos - Quaternion.Euler(0, yaw, 0) * Vector3.forward * t * 4);
                        body.velocity = Vector3.zero;
                        Aim(yaw, pitch);
                        yield return null;
                    }
                // "glare": someone else's Seamoth, headlights in our face.
                if (name.StartsWith("glare"))
                {
                    var task = CraftData.GetPrefabForTechTypeAsync(TechType.Seamoth, false);
                    yield return task;
                    var look = Quaternion.Euler(0, yaw, 0);
                    var go = Instantiate(task.GetResult(), pos + look * new Vector3(0, 0.5f, 9), look * Quaternion.Euler(0, 180, 0));
                    go.SetActive(true);
                    go.GetComponent<Rigidbody>().isKinematic = true;
                    yield return new WaitForSecondsRealtime(1);
                    foreach (var e in go.GetComponentsInChildren<EnergyMixin>()) yield return e.SpawnDefaultAsync(1, new TaskResult<bool>());
                    var t = go.GetComponent<SeaMoth>().toggleLights;
                    t.SetLightsActive(true); t.lightsParent.SetActive(true);
                    yield return new WaitForSecondsRealtime(1);
                    t.lightsParent.SetActive(true);
                    foreach (var l in go.GetComponentsInChildren<Light>()) Plugin.Log.LogInfo($"shots: glare light {l.name} on={l.isActiveAndEnabled} power={l.intensity} range={l.range}");
                }
                // "beastReaperLeviathan": that creature, side on, right in front.
                if (name.StartsWith("beast"))
                {
                    var type = (TechType)Enum.Parse(typeof(TechType), name.Substring(5));
                    var task = CraftData.GetPrefabForTechTypeAsync(type, false);
                    yield return task;
                    var look = Quaternion.Euler(0, yaw, 0);
                    var go = Instantiate(task.GetResult(), pos + look * new Vector3(0, 0, type == TechType.Reefback ? 32 : 13), look * Quaternion.Euler(0, 130, 0));
                    go.SetActive(true);
                    Beast(go, "spawned");
                    foreach (var b in go.GetComponentsInChildren<Rigidbody>()) b.isKinematic = true;
                    yield return null;
                    Beast(go, "one frame on");
                    yield return new WaitForSecondsRealtime(0.5f);
                    Beast(go, "half a second on");
                }
                if (name.StartsWith("wake"))
                {
                    var task = CraftData.GetPrefabForTechTypeAsync(TechType.Seamoth, false);
                    yield return task;
                    var look = Quaternion.Euler(0, yaw, 0);
                    var go = Instantiate(task.GetResult(), pos + look * new Vector3(14, -1, 9), look * Quaternion.Euler(0, -90, 0));
                    go.SetActive(true);
                    yield return new WaitForSecondsRealtime(1.2f);
                    for (float t = 0; t < 1.6f; t += Time.deltaTime)
                    {
                        go.transform.position = pos + look * new Vector3(14 - t * 11, -1, 9);
                        Player.main.SetPosition(pos);
                        yield return null;
                    }
                }
                // Night scenes get a stand-in for a vehicle headlight.
                if ((name.StartsWith("night") || name.EndsWith("lit")) && lamp == null)
                {
                    lamp = new GameObject("shots lamp").AddComponent<Light>();
                    lamp.type = LightType.Spot; lamp.range = 40; lamp.spotAngle = 50; lamp.intensity = 1.5f;
                }
                if (lamp != null)
                {
                    lamp.enabled = name.StartsWith("night") || name.EndsWith("lit");
                    var t = MainCamera.camera.transform;
                    lamp.transform.position = t.position + t.right * 5 + t.forward * 4 + t.up;
                    lamp.transform.rotation = Quaternion.LookRotation(t.forward - t.right * 0.5f - t.up * 0.3f);
                    if (name.EndsWith("lit"))   // worn like a headlight
                    {
                        lamp.transform.position = t.position + t.right * 0.4f - t.up * 0.3f;
                        lamp.transform.rotation = t.rotation;
                    }
                }
                if (ship && Environment.GetEnvironmentVariable("REGRAPHICED_FX") != null) DumpFx(Path.Combine(dir, name + "-fx.tsv"), CrashedShipExploder.main.transform);
                Plugin.Log.LogInfo($"shots: {name} fx {WaterFx.Main?.Report()} planet textures {uSkyManager.main.planetTexture} {uSkyManager.main.planetTexture.width} {uSkyManager.main.planetNormalMap}");
                GiRenderer.ForceEvent = name.Contains("curtains") ? "curtains" : name.StartsWith("storm") ? "storm" : "";
                Plugin.PlanetRings.Value = name.Contains("rings");
                Time.timeScale = 0;
                if (Environment.GetEnvironmentVariable("REGRAPHICED_DUMP") != null) { yield return null; yield return null; DumpMaterials(name); }
                // "...sun" and "...planet" scenes face that object whatever the day's sky is.
                var sky = uSkyManager.main;
                var planet = (Vector3)AccessTools.Method(typeof(uSkyManager), "PlanetPos").Invoke(sky, null);
                if (name.EndsWith("sun")) yaw = Quaternion.LookRotation(sky.SunDir).eulerAngles.y;
                if (name.EndsWith("planet")) { var e = Quaternion.LookRotation(planet).eulerAngles; yaw = e.y; pitch = Mathf.DeltaAngle(0, e.x); }
                GiRenderer.HoldMeteor = name.Contains("meteor") ? Quaternion.Euler(pitch, yaw, 0) : (Quaternion?)null;
                Plugin.Log.LogInfo($"shots: {name} sun={sky.SunDir} planet={planet} radius={sky.planetRadius} day={sky.DayTime:F2}");
                foreach (var mode in Environment.GetEnvironmentVariable("REGRAPHICED_DEBUG") == null ? new[] { "stock", "oldtex", "mod", "motion" } : new[] { "stock", "mod", "ao", "gi", "probes", "shafts", "living", "nomood", "nolook", "motion" })
                {
                    Plugin.Enabled.Value = mode != "stock";
                    Plugin.DebugView.Value = mode == "ao" ? DebugMode.AO : mode == "gi" ? DebugMode.GI
                        : mode == "probes" ? DebugMode.Probes : mode == "shafts" ? DebugMode.Shafts : mode == "living" ? DebugMode.Living : DebugMode.None;
                    Plugin.Look.Value = mode != "nolook";
                    Plugin.Mood.Value = mode == "nomood" ? 0 : 1;
                    Plugin.SharpTextures.Value = mode != "oldtex";
                    // In "gloss" scenes the middle shot is the mod with the game's own reflections.
                    if (name.Contains("gloss")) Plugin.Reflections.Value = mode == "oldtex" ? 0 : 1;
                    if (name.StartsWith("day") || name.StartsWith("deep") || name.StartsWith("kelp") || name == "seamothkelp")
                    {
                        bool now = mode != "oldtex";
                        Plugin.CloudBeams.Value = Plugin.CloudShadows.Value = Plugin.DeepGlow.Value = now ? 1 : 0;
                        Plugin.SurfaceStyle.Value = now;
                    }
                    if (ship) Plugin.ShipSmoke.Value = Plugin.ShipFire.Value = Plugin.HotWreck.Value = Plugin.Embers.Value = mode != "oldtex" ? 1 : 0;
                    if (ship || name.StartsWith("fire")) Plugin.SoftFire.Value = mode != "oldtex";
                    if (name.StartsWith("sea") && !name.StartsWith("seamoth")) Plugin.OpenSea.Value = mode != "oldtex";
                    // In lamp scenes the middle shot is the mod without lamp shadows.
                    if (name.StartsWith("torch") || name.StartsWith("seamoth")) Plugin.LampShadows.Value = mode == "oldtex" ? 0 : 2;
                    Plugin.Refresh();
                    // Flames only show their new animation while time runs.
                    if (name.StartsWith("fire")) Time.timeScale = 1;
                    for (int i = 0; i < 90 || name.StartsWith("fire") && i < 260; i++) { if (name.StartsWith("fire")) Player.main.SetPosition(pos); Aim(yaw, pitch); yield return null; }
                    Time.timeScale = 0;
                    // "motion": swing in from 60 degrees away and capture without settling, to expose ghosting.
                    if (mode == "motion" && name.Contains("boom"))
                    {
                        // The blast itself, second by second. Played without the damage that goes with it.
                        var x = CrashedShipExploder.main;
                        foreach (bool mine in new[] { false, true })
                        {
                            Plugin.Explosion.Value = mine;
                            AccessTools.Method(typeof(CrashedShipExploder), "SwapModels").Invoke(x, new object[] { false });
                            x.timeToStartCountdown = DayNightCycle.main.timePassedAsFloat - 25;
                            Time.timeScale = 1;
                            AccessTools.Method(typeof(CrashedShipExploder), "PlayExplosionFX").Invoke(x, null);
                            foreach (float at in new[] { 0.6f, 1.5f, 3, 5, 9, 16, 35 })
                            {
                                while (ShipFx.Age < at) { Player.main.SetPosition(pos); Aim(yaw, pitch); yield return null; }
                                if (mine && at == 3) DumpFx(Path.Combine(dir, name + "-fx.tsv"), x.transform);
                                ScreenCapture.CaptureScreenshot(Path.Combine(dir, $"{name}-{(mine ? "new" : "old")}{at:00.0}.png"));
                                yield return null;
                            }
                        }
                        // Let its smoke and wreckage run out, or the next scene pays for them.
                        while (ShipFx.Age < 95) yield return null;
                        Time.timeScale = 0;
                        continue;
                    }
                    // "gun" scenes: the Sunbeam is shot down, second by second. "gunlook" follows the ship instead of the given view.
                    if (mode == "motion" && name.StartsWith("gun"))
                    {
                        if (name.StartsWith("gunscout")) { Time.timeScale = 1; yield return ScoutGun(name); Time.timeScale = 0; continue; }
                        if (name.StartsWith("gunvideo")) { yield return FilmGun(name, pos); Time.timeScale = 0; continue; }
                        foreach (bool mine in new[] { false, true })
                        {
                            Plugin.Sunbeam.Value = mine;
                            Plugin.Refresh();
                            yield return PlayGun(name, mine ? "new" : "old", pos, yaw, pitch);
                        }
                        Time.timeScale = 0;
                        continue;
                    }
                    if (mode == "motion")
                    {
                        for (int i = 60; i >= 0; i--) { Aim(yaw + i, pitch); yield return null; }
                        ScreenCapture.CaptureScreenshot(Path.Combine(dir, $"{name}-motion.png"));
                        for (int i = 1; i < 6; i++) { Aim(yaw - i, pitch); yield return null; }
                        continue;
                    }
                    float t0 = Time.realtimeSinceStartup;
                    for (int i = 0; i < 120; i++) yield return null;
                    float ms = (Time.realtimeSinceStartup - t0) / 120 * 1000;
                    ScreenCapture.CaptureScreenshot(Path.Combine(dir, $"{name}-{mode}.png"));
                    for (int i = 0; i < 5; i++) yield return null;
                    Plugin.Log.LogInfo($"shots: {name} {mode} {ms:F2} ms tex={Textures.Megabytes}MB gfx={UnityEngine.Profiling.Profiler.GetAllocatedMemoryForGraphicsDriver() >> 20}MB {GiRenderer.Main?.LampReport()} cam={MainCamera.camera.transform.position}");
                }
            }

            // "gunscout": dry ground near the gun where someone on foot sees both the muzzle and the ship.
            static IEnumerator ScoutGun(string name)
            {
                Vector3 gun = new Vector3(489, 129.7f, 1243.9f), blast = new Vector3(1260, 3832, 4320);
                var found = new System.Collections.Generic.List<(float score, Vector3 at)>();
                for (int x = 230; x <= 620; x += 5)
                    for (int z = 940; z <= 1330; z += 5)
                        foreach (var h in Physics.RaycastAll(new Vector3(x, 250, z), Vector3.down, 249, ~0, QueryTriggerInteraction.Ignore))
                        {
                            if (h.normal.y < 0.8f || h.point.y < 1) continue;
                            var eye = h.point + Vector3.up * 1.7f;
                            if (Physics.CheckSphere(eye, 0.4f, ~0, QueryTriggerInteraction.Ignore)) continue;
                            var to = gun - eye;
                            if (Physics.Raycast(eye, to, to.magnitude - 45, ~0, QueryTriggerInteraction.Ignore)) continue;
                            // How much of the sky around the blast and between it and the gun is open.
                            int open = 0;
                            for (int i = 0; i < 40; i++)
                            {
                                var d = Vector3.Slerp(to.normalized, (blast - eye).normalized, i / 30f);
                                d = Quaternion.AngleAxis((i % 5 - 2) * 9, Vector3.up) * d;
                                if (!Physics.Raycast(eye, d, i < 12 ? to.magnitude - 45 : 2000, ~0, QueryTriggerInteraction.Ignore)) open++;
                            }
                            found.Add((open - Mathf.Abs(Vector3.Angle(to, blast - eye) - 22) * 0.4f - Mathf.Abs(to.magnitude - 190) * 0.03f, h.point));
                        }
                var kept = new System.Collections.Generic.List<Vector3>();
                foreach (var f in found.OrderByDescending(q => q.score))
                {
                    if (kept.Count >= 8) break;
                    if (kept.Any(k => Vector3.Distance(k, f.at) < 22)) continue;
                    kept.Add(f.at);
                    var eye = f.at + Vector3.up * 1.7f;
                    var e = Quaternion.LookRotation(Vector3.Slerp((gun - eye).normalized, (blast - eye).normalized, 0.5f)).eulerAngles;
                    Plugin.Log.LogInfo($"shots: scout {kept.Count} {f.at.x:F0} {f.at.y:F1} {f.at.z:F0} score={f.score:F0} gun={Vector3.Distance(eye, gun):F0}m apart={Vector3.Angle(gun - eye, blast - eye):F0}");
                    for (int i = 0; i < 100; i++) { Player.main.SetPosition(f.at + Vector3.up); Aim(e.y, Mathf.DeltaAngle(0, e.x)); yield return null; }
                    ScreenCapture.CaptureScreenshot(Path.Combine(dir, $"{name}-{kept.Count}.png"));
                    yield return null;
                }
                Plugin.Log.LogInfo($"shots: scouted {found.Count}");
            }

            // "gunvideo": the whole sequence at 60 frames per second, one picture per frame, from a player on foot who follows it.
            static IEnumerator FilmGun(string name, Vector3 pos)
            {
                var x = VFXSunbeam.main;
                var blastAt = new Vector3(1260, 3832, 4320);
                var frames = Directory.CreateDirectory(Path.Combine(dir, name)).FullName;
                Time.timeScale = 1;
                if (PrecursorGunStoryEvents.main != null) PrecursorGunStoryEvents.main.GunTakeAim();
                // Best footing within a few steps: solid ground all around, and as little as possible in front of the blast.
                float best = -1;
                var stand = pos;
                for (int i = 0; i < 1600; i++)
                {
                    var q = pos + new Vector3(i % 40 - 20, 0, i / 40 - 20) * 0.5f;
                    if (!Physics.Raycast(q + Vector3.up * 5, Vector3.down, out var h, 12, ~0, QueryTriggerInteraction.Ignore) || h.normal.y < 0.75f) continue;
                    var head = h.point + Vector3.up * 1.7f;
                    if (Physics.CheckSphere(head, 0.5f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    float open = 0;
                    for (int k = 0; k < 8; k++)
                        if (!Physics.Raycast(head + Quaternion.Euler(0, k * 45, 0) * Vector3.forward * 0.7f, Vector3.down, 3, ~0, QueryTriggerInteraction.Ignore)) open -= 100;
                    for (int k = 0; k < 60; k++)
                        if (!Physics.Raycast(head, Quaternion.AngleAxis(k * 137.5f, blastAt - head) * Quaternion.AngleAxis(k * 0.4f, Vector3.right) * (blastAt - head), 2000, ~0, QueryTriggerInteraction.Ignore)) open++;
                    if (open > best) { best = open; stand = h.point + Vector3.up * 1.2f; }
                }
                Plugin.Log.LogInfo($"shots: film from {stand} open={best}/60");
                pos = stand;
                for (float t = 0; t < 4; t += Time.deltaTime) { Player.main.SetPosition(pos); yield return null; }
                x.PlaySequence();
                float start = Time.time, end = x.shipApproachDuration + x.warmupDuration, look = 0.3f;
                Vector3 gun = new Vector3(489, 129.7f, 1243.9f), blast = blastAt;
                var shot = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
                Time.captureFramerate = 60;
                for (int n = 0; ;)
                {
                    float t = Time.time - start;
                    if (t > end + 27) break;
                    float want = t < end - 6 ? 0.6f : t < end + 3 ? 0.42f : t < end + 16 ? 0.62f : 0.35f;
                    look = Mathf.Lerp(look, want, Time.deltaTime * 0.7f);
                    var eye = MainCamera.camera.transform.position;
                    var e = Quaternion.LookRotation(Vector3.Slerp((gun - eye).normalized, (blast - eye).normalized, look)).eulerAngles;
                    Aim(e.y + (Mathf.PerlinNoise(t * 0.35f, 0) - 0.5f) * 1.6f, Mathf.DeltaAngle(0, e.x) + (Mathf.PerlinNoise(0, t * 0.35f) - 0.5f) * 1.2f);
                    yield return new WaitForEndOfFrame();
                    if (t < 13) continue;
                    shot.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0);
                    File.WriteAllBytes(Path.Combine(frames, $"{n++:00000}.jpg"), shot.EncodeToJPG(93));
                    if (n % 600 == 1) Plugin.Log.LogInfo($"shots: film {n} t={t:F1} eye={eye}");
                }
                Time.captureFramerate = 0;
                Destroy(shot);
            }

            static IEnumerator PlayGun(string name, string tag, Vector3 pos, float yaw, float pitch)
            {
                var x = VFXSunbeam.main;
                var site = StoryGoalCustomEventHandler.main;
                var gun = PrecursorGunStoryEvents.main;
                Plugin.Log.LogInfo($"shots: gun site={site.landingSiteLocation} r={site.landingSiteRadius} approach={x.shipApproachDuration} warmup={x.warmupDuration} beamDelay={x.beamDelay} beam={x.beamDuration} blast={x.explosionDelay} chunks={x.chunksAmount}x{x.chunksSpawnDelay} clouds={x.cloudsColorDuration} at={x.transform.position} gun={(gun == null ? "none" : gun.gunAim.gunArm.position.ToString())}");
                Time.timeScale = 1;
                if (gun != null) gun.GunTakeAim();
                for (float t = 0; t < 12; t += Time.deltaTime) { Player.main.SetPosition(pos); Aim(yaw, pitch); yield return null; }
                x.PlaySequence();
                float start = Time.time, end = x.shipApproachDuration + x.warmupDuration;
                var dumped = new System.Collections.Generic.HashSet<int>();
                foreach (float at in new[] { 3, end - 5, end - 2, end - 0.5f, end + 0.5f, end + 1.2f, end + 1.7f, end + 2.3f, end + 3, end + 4, end + 6, end + 9, end + 14, end + 22 })
                {
                    while (Time.time - start < at)
                    {
                        Player.main.SetPosition(pos);
                        var e = Quaternion.LookRotation(x.targetInitPos - pos).eulerAngles;
                        if (name.StartsWith("gunlook")) Aim(e.y, Mathf.DeltaAngle(0, e.x)); else Aim(yaw, pitch);
                        yield return null;
                    }
                    ScreenCapture.CaptureScreenshot(Path.Combine(dir, $"{name}-{tag}{at:00.0}.png"));
                    Plugin.Log.LogInfo($"shots: gun {tag} t={at:F1} ship={x.targetInitPos} dt={Time.smoothDeltaTime * 1000:F1} ms clouds={x.GetCloudsColor()}");
                    foreach (var r in FindObjectsOfType<Renderer>())
                    {
                        var top = r.transform; while (top.parent != null && !top.name.EndsWith("(Clone)")) top = top.parent;
                        if (!ShipFx.Path(r.transform).ToLower().Contains("sunbeam") && !ShipFx.Path(r.transform).Contains("PrecursorGunFX") && !top.name.ToLower().Contains("gun") || !dumped.Add(r.GetInstanceID())) continue;
                        var q = r.GetComponent<ParticleSystem>(); var m = r.sharedMaterial;
                        File.AppendAllText(Path.Combine(dir, name + "-gun.tsv"), $"{tag}\t{at:F1}\t{ShipFx.Path(r.transform)}\t{r.GetType().Name}\t{r.transform.position}\tscale={r.transform.lossyScale}\tbounds={r.bounds.size}\t{(q == null ? "" : $"alive={q.particleCount} life={q.main.startLifetime.constantMax} size={q.main.startSize.constantMax} delay={q.main.startDelay.constantMax}")}\tmat={m?.name}:{m?.shader.name}\ttex={(m != null && m.HasProperty("_MainTex") ? m.mainTexture?.name + " " + m.mainTexture?.width : "")}\n");
                    }
                    yield return null;
                }
            }

            // Every particle system and lamp within 1500 m of the ship.
            static void DumpFx(string file, Transform ship)
            {
                Func<Transform, string> path = t => { var n = t.name; for (var q = t.parent; q != null; q = q.parent) n = q.name + "/" + n; return n; };
                using (var o = new StreamWriter(file))
                {
                    o.WriteLine($"ship\t{ship.position}\t{ship.eulerAngles}\t{path(ship)}");
                    foreach (var r in FindObjectsOfType<ParticleSystemRenderer>())
                    {
                        if (Vector3.Distance(r.transform.position, ship.position) > 1500) continue;
                        var q = r.GetComponent<ParticleSystem>(); var m = r.sharedMaterial; var n = q.main; var u = q.textureSheetAnimation;
                        o.WriteLine($"ps\t{path(r.transform)}\t{r.transform.position}\ton={r.enabled}\talive={q.particleCount}/{n.maxParticles}\trate={q.emission.rateOverTime.constant}\tlife={n.startLifetime.constantMax}\tsize={n.startSize.constantMax}\tspeed={n.startSpeed.constantMax}\tscale={r.transform.lossyScale.x:F1}\tmode={r.renderMode}\tsheet={(u.enabled ? u.numTilesX + "x" + u.numTilesY : "-")}\tmat={m?.name}\tshader={m?.shader.name}\tkeys={(m == null ? "" : string.Join(",", m.shaderKeywords))}\ttex={(m != null && m.HasProperty("_MainTex") ? m.mainTexture?.name + " " + m.mainTexture?.width + "x" + m.mainTexture?.height : "")}\tqueue={m?.renderQueue}\tcast={r.shadowCastingMode}\tbounds={r.bounds.size}");
                    }
                    for (int x = 360; x < 1620; x += 12)
                        for (int z = -840; z < 440; z += 12)
                            if (Physics.Raycast(new Vector3(x, 900, z), Vector3.down, out var hit, 895, ~0, QueryTriggerInteraction.Ignore))
                                o.WriteLine($"top\t{x}\t{z}\t{hit.point.y:F0}\t{hit.normal.y:F2}\t{hit.collider.name}");
                    foreach (var l in FindObjectsOfType<Light>())
                        if (Vector3.Distance(l.transform.position, ship.position) < 1500)
                            o.WriteLine($"light\t{path(l.transform)}\t{l.transform.position}\t{l.type} range={l.range} power={l.intensity} color={l.color} on={l.isActiveAndEnabled}");
                    foreach (var r in ship.GetComponentsInChildren<MeshRenderer>())
                        if (r.bounds.size.magnitude > 60)
                            o.WriteLine($"mesh\t{path(r.transform)}\t{r.bounds.center}\t{r.bounds.size}\t{string.Join(" | ", r.sharedMaterials.Select(m => m == null ? "-" : m.name + ":" + m.shader.name + ":" + (m.HasProperty("_GlowStrength") ? m.GetFloat("_GlowStrength") : -1) + ":" + string.Join(",", m.shaderKeywords)))}");
                }
            }

            static void Beast(GameObject go, string when)
            {
                if (go == null) { Plugin.Log.LogInfo($"shots: beast {when}: destroyed"); return; }
                var cam = MainCamera.camera.transform;
                var all = go.GetComponentsInChildren<Renderer>(true);
                Plugin.Log.LogInfo($"shots: beast {when}: {go.name} active={go.activeInHierarchy} parent={go.transform.parent} at={go.transform.position} cam={cam.position} facing={cam.forward} scale={go.transform.lossyScale}");
                foreach (var x in all.Take(6))
                    Plugin.Log.LogInfo($"shots:   {x.name} {x.GetType().Name} on={x.enabled} active={x.gameObject.activeInHierarchy} seen={x.isVisible} layer={x.gameObject.layer} centre={x.bounds.center} size={x.bounds.size}");
            }

            // One tab-separated line per material property in view, plus every terrain material: input for texture work.
            static void DumpMaterials(string scene)
            {
                var lines = new System.Collections.Generic.List<string>();
                var cam = MainCamera.camera;
                var planes = GeometryUtility.CalculateFrustumPlanes(cam);
                void Add(string kind, Material m, float size, string owner)
                {
                    if (m == null) return;
                    foreach (var p in m.GetTexturePropertyNames())
                    {
                        var t = m.GetTexture(p);
                        if (t == null) continue;
                        var t2 = t as Texture2D;
                        lines.Add(string.Join("\t", kind, size.ToString("F4", CultureInfo.InvariantCulture), owner, m.name, m.shader.name, p, t.name,
                            t.width, t.height, t2 != null ? t2.format.ToString() : t.GetType().Name, t.mipmapCount, m.GetTextureScale(p).ToString("F3"),
                            string.Join(" ", m.shaderKeywords)));
                    }
                }
                foreach (var r in FindObjectsOfType<Renderer>())
                {
                    if (!r.enabled || !GeometryUtility.TestPlanesAABB(planes, r.bounds)) continue;
                    float d = Mathf.Max(1, Vector3.Distance(cam.transform.position, r.bounds.ClosestPoint(cam.transform.position)));
                    float e = r.bounds.size.magnitude;
                    foreach (var m in r.sharedMaterials) Add("view", m, Mathf.Min(1, e * e / (d * d) / 4), r.name);
                }
                int n = 0;
                foreach (var b in LargeWorldStreamer.main.streamerV2.blockTypes)
                {
                    if (b != null && b.filled && b.material != null)
                    {
                        Add("block", b.material, n, b.name);
                        for (int i = 0; i < b.material.shader.GetPropertyCount(); i++)
                        {
                            var pt = b.material.shader.GetPropertyType(i);
                            var pn = b.material.shader.GetPropertyName(i);
                            if (pt == ShaderPropertyType.Float || pt == ShaderPropertyType.Range) lines.Add($"prop\t{n}\t{b.material.name}\t{pn}\t{b.material.GetFloat(pn)}");
                            if (pt == ShaderPropertyType.Color || pt == ShaderPropertyType.Vector) lines.Add($"prop\t{n}\t{b.material.name}\t{pn}\t{b.material.GetVector(pn)}");
                        }
                        if (b.hasGrassAbove) Add("grass", b.grassMaterial, n, b.name);
                    }
                    n++;
                }
                File.WriteAllLines(Path.Combine(dir, scene + "-materials.tsv"), lines);
                Plugin.Log.LogInfo($"shots: dumped {lines.Count} lines, textures loaded {Resources.FindObjectsOfTypeAll<Texture2D>().Length}, materials {Resources.FindObjectsOfTypeAll<Material>().Length}, texture MB {Texture.currentTextureMemory / 1048576}, streaming {QualitySettings.streamingMipmapsActive}, limit {QualitySettings.masterTextureLimit}, aniso {QualitySettings.anisotropicFiltering}");
            }

            static void Aim(float yaw, float pitch)
            {
                if (ride != null) { ride.transform.rotation = Quaternion.Euler(pitch, yaw, 0); return; }
                var c = MainCameraControl.main;
                c.rotationX = yaw;
                c.rotationY = -pitch;
            }

            // Baseline is the game's own High preset, not Low, so comparisons are fair.
            static void GraphicsHigh()
            {
                QualitySettings.SetQualityLevel(2, true);
                UwePostProcessingManager.SetAaMode(0);
                UwePostProcessingManager.SetAaQuality(3);
                UwePostProcessingManager.SetAoQuality(3);
                UwePostProcessingManager.SetSsrQuality(3);
                UwePostProcessingManager.SetMotionBlurQuality(0);
                UwePostProcessingManager.ToggleDof(false);
            }
        }
    }
}
