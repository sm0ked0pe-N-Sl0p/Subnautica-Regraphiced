using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace Regraphiced
{
    // The burning Aurora: where its fires are and how strongly each one burns. The shader draws smoke, flames and light from that.
    // Only reads the ship's state, so it looks the same to every Nitrox player and changes nothing for anyone.
    static class ShipFx
    {
        struct Fire
        {
            public Vector4 at, fx;
            public Fire(float x, float y, float z, float radius, float smoke, float flame, float light, float rise)
            { at = new Vector4(x, y, z, radius); fx = new Vector4(smoke, flame, light, rise); }
        }

        // Burning tail, side breach, breach at the waterline, open top.
        static readonly Fire[] Whole =
        {
            new Fire(838, 285, -246, 20, 1, 75, 1, 850), new Fire(506, 152, -240, 11, 0.8f, 34, 0.7f, 420),
            new Fire(632, 6, -136, 9, 0.7f, 30, 0.7f, 330), new Fire(1230, 185, -30, 13, 0.6f, 0, 0, 480),
        };
        // Upper edge of the torn bow, stump of the fin, engine, side.
        static readonly Fire[] Wreck =
        {
            new Fire(1180, 200, -34, 20, 0.9f, 40, 1, 800), new Fire(800, 384, -262, 10, 0.6f, 14, 0.6f, 520),
            new Fire(500, 186, -350, 9, 0.6f, 12, 0.5f, 380), new Fire(1000, 252, -250, 10, 0.5f, 0, 0.3f, 420),
        };
        internal static readonly Vector4[] at = new Vector4[4], fx = new Vector4[4], shimmer = new Vector4[4];
        static Renderer[] stock;
        static bool hidden;
        static float nextLook;
        internal static float inside;
        static float roof;
        static Vector4 seen = Vector4.one, look = Vector4.one;

        // Seconds since the blast, by the game's clock.
        internal static float Age => CrashedShipExploder.main == null || DayNightCycle.main == null ? -1
            : DayNightCycle.main.timePassedAsFloat - CrashedShipExploder.main.timeToStartCountdown - 25;

        internal static bool Update(Material mat, bool on)
        {
            on &= CrashedShipExploder.main != null && DayNightCycle.main != null;
            float smoke = on ? Plugin.ShipSmoke.Value : 0, fire = on ? Plugin.ShipFire.Value : 0, hot = on ? Plugin.HotWreck.Value : 0;
            float age = Age;
            bool wreck = age > 2, boom = on && Plugin.Explosion.Value && age >= 0 && age < 90;
            // Heavy for the first day or so, then it settles.
            float fresh = wreck ? Mathf.Exp(-age / 1500) : 0;
            HideStock(smoke > 0 && fire > 0);
            var fires = wreck ? Wreck : Whole;
            float t = Time.time;
            var wind = new Vector2(-9, -5).normalized;    // the way the clouds drift
            for (int i = 0; i < 4; i++)
            {
                at[i] = fires[i].at;
                fx[i] = fires[i].fx;
                fx[i].x *= smoke * (wreck ? 0.75f + 0.8f * fresh : 1);
                at[i].w *= 1 + 0.5f * fresh;
                fx[i].y *= 1 + 0.9f * fresh;
                fx[i].z *= 1 + fresh;
                if (fire <= 0) fx[i].y = 0;
                // Two rhythms, so it never reads as a pulse.
                fx[i].z *= fire * (0.65f + 0.45f * Mathf.PerlinNoise(t * 3.1f, i * 7.3f) + 0.25f * Mathf.PerlinNoise(t * 9.7f, i * 3.1f));
            }
            float heat = Mathf.Exp(-age / 7), size = 40 + 380 * (1 - Mathf.Exp(-age / 2.2f)) + age * 3;
            if (boom) HideBlast();
            mat.SetVector("_RgBlast", boom ? new Vector4(1150 + wind.x * age * 9, 70 + 620 * (1 - Mathf.Exp(-age / 18)), -30 + wind.y * age * 9, size) : Vector4.zero);
            mat.SetVector("_RgBlastFx", boom ? new Vector4(heat * Mathf.Clamp01(age * 6), Mathf.Clamp01(age) * Mathf.InverseLerp(90, 25, age), age * 340, Mathf.Clamp01(1.4f - age / 8)) : Vector4.zero);
            bool gun = Gun(mat, on, boom, wind);
            on = smoke + fire + hot > 0 || boom || gun;
            var cam = MainCamera.camera;
            if (on && cam != null && Time.unscaledTime > nextLook)
            {
                nextLook = Time.unscaledTime + 0.5f;
                // Inside the wreck its decks keep out the light of the fires on top.
                int covered = 0;
                foreach (var up in new[] { Vector3.up, new Vector3(1, 2, 0), new Vector3(-1, 2, 0), new Vector3(0, 2, 1), new Vector3(0, 2, -1) })
                    if (Physics.Raycast(cam.transform.position, up, 300, ~0, QueryTriggerInteraction.Ignore)) covered++;
                var c = cam.transform.position;
                roof = wreck && covered > 2 && new Vector2(c.x - 1000, c.z + 80).magnitude < 450 ? 1 : 0;
                for (int i = 0; i < 4; i++)
                {
                    // Stop short of the fire, or the hull it burns on counts as in the way.
                    var from = cam.transform.position;
                    var way = (Vector3)at[i] + Vector3.up * (fx[i].y * 0.6f + 5) - from;
                    look[i] = Physics.Raycast(from, way, Mathf.Max(way.magnitude - 2 * at[i].w, 0), ~0, QueryTriggerInteraction.Ignore) ? 0 : 1;
                }
            }
            inside = Mathf.MoveTowards(inside, roof, Time.unscaledDeltaTime);
            mat.SetFloat("_RgIndoors", inside);
            seen = Vector4.MoveTowards(seen, look, Time.unscaledDeltaTime * 2);
            mat.SetVector("_RgFireSeen", seen);
            mat.SetVectorArray("_RgFire", at);
            mat.SetVectorArray("_RgFireFx", fx);
            mat.SetVector("_RgWind", new Vector4(wind.x, wind.y, t % 5000, on ? 1 : 0));
            mat.SetVector("_RgHot", new Vector4(900, -200, wreck ? hot : 0, t % 5000));
            for (int i = 0; i < 4; i++)
            {
                shimmer[i] = Vector4.zero;
                if (cam == null || fx[i].y <= 0) continue;
                var top = cam.WorldToViewportPoint((Vector3)at[i] + Vector3.up * fx[i].y);
                if (top.z > 0) shimmer[i] = new Vector4(top.x, top.y, at[i].w * 1.6f * cam.projectionMatrix.m11 / top.z, seen[i] * Mathf.Min(1, fire) * Mathf.InverseLerp(1200, 500, top.z));
            }
            mat.SetVectorArray("_RgShimmer", shimmer);
            return smoke + fire > 0 || boom || gun;
        }

        // The Sunbeam and the alien gun: follows the game's own sequence, which also plays for every Nitrox player at once.
        static readonly AccessTools.FieldRef<VFXSunbeam, float> clock = AccessTools.FieldRefAccess<VFXSunbeam, float>("animTime");
        static readonly AccessTools.FieldRef<VFXSunbeam, Transform> blastFx = AccessTools.FieldRefAccess<VFXSunbeam, Transform>("explosionTransform");
        static readonly AccessTools.FieldRef<VFXSunbeam, Transform> muzzleFx = AccessTools.FieldRefAccess<VFXSunbeam, Transform>("muzzleTransform");
        static readonly HashSet<string> flat = new HashSet<string> { "xAtmoClouds", "xAtmoCloud", "xAtmoGlow", "xHeavySmk", "xSmk", "xSmkPic", "xSmkChild", "xSmkChild (1)", "xSmallXplos", "xGlow", "xGlowElec", "xSunBeam_BigXplo(Clone)" };
        static readonly List<Renderer> gunStock = new List<Renderer>();
        static readonly Vector3 muzzle = new Vector3(489, 129.7f, 1243.9f);
        static float gunStart = -1e9f;
        internal static bool GunOn;

        static bool Gun(Material mat, bool on, bool boom, Vector2 wind)
        {
            var s = VFXSunbeam.main;
            if (s == null) gunStart = -1e9f;
            else if (s.isPlaying) gunStart = Time.time - clock(s);
            float t = Time.time - gunStart;
            GunOn = on &= s != null && Plugin.Sunbeam.Value && t < 300;
            HideGun(on ? s : null);
            if (!on)
            {
                foreach (var n in new[] { "_RgBeamA", "_RgBeamB", "_RgHole" }) mat.SetVector(n, Vector4.zero);
                return false;
            }
            float warm = s.shipApproachDuration, shot = t - warm - s.warmupDuration - s.beamDelay, age = t - warm - s.warmupDuration - s.explosionDelay - 2.1f;
            float charge = Mathf.Pow(Mathf.Clamp01((t - warm) / (s.warmupDuration + s.beamDelay)), 3) * Mathf.Clamp01(s.beamDuration + 1 - shot);
            float beam = shot <= 0 ? 0 : shot < s.beamDuration ? Mathf.Clamp01(shot * 8) : Mathf.Exp((s.beamDuration - shot) * 2.5f);
            float flicker = 0.8f + 0.4f * Mathf.PerlinNoise(t * 23, 0);
            Vector3 ship = s.targetInitPos, drift = new Vector3(wind.x, 0, wind.y) * Mathf.Max(age, 0) * 10;
            var tip = Vector3.Lerp(muzzle, ship, shot * 5);
            mat.SetVector("_RgBeamA", new Vector4(muzzle.x, muzzle.y, muzzle.z, beam < 0.003f ? 0 : beam * flicker));
            mat.SetVector("_RgBeamB", new Vector4(tip.x, tip.y, tip.z, charge * flicker));
            if (age <= 0 || boom) { mat.SetVector("_RgHole", Vector4.zero); return true; }
            float grow = 1 - Mathf.Exp(-age / 2.2f), wave = age * 900;
            var at = ship + drift;
            mat.SetVector("_RgBlast", new Vector4(at.x, at.y, at.z, 300 + 2000 * grow + age * 6));
            // The shock wave needs a few seconds down to the sea, then runs outward.
            mat.SetVector("_RgBlastFx", new Vector4(1.35f * Mathf.Exp(-age / 6) * Mathf.Clamp01(age * 6), Mathf.Clamp01(age) * Mathf.InverseLerp(250, 60, age),
                Mathf.Sqrt(Mathf.Max(wave * wave - at.y * at.y, 0)), wave > at.y ? Mathf.Clamp01(1.6f - age / 9) : 0));
            mat.SetVector("_RgHole", new Vector4(at.x, at.z, 400 + 4200 * (1 - Mathf.Exp(-age / 3)), Mathf.InverseLerp(250, 120, age)));
            return true;
        }

        // The flat smoke cards and glow discs of the sequence give way; its ship, sparks, wreckage and lightning stay.
        internal static void HideGun(VFXSunbeam s)
        {
            if (s == null)
            {
                foreach (var r in gunStock) if (r != null) r.enabled = true;
                gunStock.Clear();
                return;
            }
            foreach (var top in new[] { blastFx(s), muzzleFx(s) })
            {
                if (top == null || gunStock.Any(r => r != null && r.transform.IsChildOf(top))) continue;
                foreach (var r in top.GetComponentsInChildren<Renderer>(true))
                    if (r.enabled && flat.Contains(r.name)) { r.enabled = false; gunStock.Add(r); }
            }
        }

        // The game's fireball and its flat smoke clouds give way to the new one; its sparks, wreckage and splashes stay.
        static readonly HashSet<Transform> blasts = new HashSet<Transform>();
        static void HideBlast()
        {
            foreach (Transform blast in CrashedShipExploder.main.transform)
            {
                if (blast.name != "xCrashedShip_MainExplosion(Clone)" || !blasts.Add(blast)) continue;
                foreach (var r in blast.GetComponentsInChildren<Renderer>(true))
                    if (r.name.EndsWith("FireBall") || r.name == "xGlow" || r.name.Contains("Mushroom") || r.name == "xBigSmk" || r.name == "xSmkChild" || r.name.StartsWith("xLateral")) r.enabled = false;
            }
        }

        // The game's own smoke and flames on the outside of the ship would show inside the new ones.
        internal static void HideStock(bool on)
        {
            if (on && (stock == null || stock.Any(r => r == null)))
                stock = CrashedShipExploder.main.GetComponentsInChildren<ParticleSystemRenderer>(true)
                    .Where(r => Path(r.transform).Contains("/unexplodedFX/") && !r.name.StartsWith("xSprks") && !r.name.StartsWith("xAshes")).ToArray();
            if (on == hidden || stock == null) return;
            foreach (var r in stock) if (r != null) r.enabled = !on;
            hidden = on;
        }

        internal static string Path(Transform t) => t.parent == null ? t.name : Path(t.parent) + "/" + t.name;
    }

    // Embers off the fires, and ash falling around a player close to the ship.
    class Embers : MonoBehaviour
    {
        ParticleSystem embers, ash;
        readonly float[] due = new float[4];
        float ashDue;

        void Start()
        {
            var shader = Plugin.Load<Shader>("Hidden/Regraphiced/Particles");
            if (shader == null) { enabled = false; return; }
            var hot = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            hot.SetFloat("_Bubble", 2);
            embers = WaterFx.Make(transform, "embers", hot, 1500, -0.12f);
            ash = WaterFx.Make(transform, "ash", new Material(shader) { hideFlags = HideFlags.HideAndDontSave }, 400, 0.02f);
            WaterFx.Fade(embers, 0.05f);
            WaterFx.Fade(ash, 0.1f);
            foreach (var p in new[] { embers, ash })
            {
                var drag = p.limitVelocityOverLifetime;
                drag.drag = p == embers ? 0.12f : 0.5f;
                var noise = p.noise;
                noise.enabled = true;
                noise.strength = p == embers ? 9 : 0.5f;
                noise.frequency = p == embers ? 0.03f : 0.4f;
                noise.scrollSpeed = 0.3f;
            }
        }

        void LateUpdate()
        {
            var cam = MainCamera.camera;
            bool on = Plugin.GiActive && Plugin.Embers.Value > 0 && Plugin.ShipFire.Value > 0 && cam != null && cam.transform.position.y > -2 && CrashedShipExploder.main != null;
            embers.GetComponent<Renderer>().enabled = ash.GetComponent<Renderer>().enabled = on;
            if (!on) return;
            var eye = cam.transform.position;
            float dt = Mathf.Min(Time.deltaTime, 0.1f), near = 1e6f;
            for (int i = 0; i < 4; i++)
            {
                Vector3 at = ShipFx.at[i];
                float r = ShipFx.at[i].w, flame = ShipFx.fx[i].y;
                near = Mathf.Min(near, Vector2.Distance(new Vector2(at.x, at.z), new Vector2(eye.x, eye.z)));
                if (flame <= 0) continue;
                // They leave in gusts.
                float gust = Mathf.Pow(Mathf.PerlinNoise(Time.time * 0.7f, i * 5.7f) * 1.6f, 3);
                due[i] += dt * gust * r * 3.2f * Plugin.Embers.Value;
                for (; due[i] >= 1; due[i]--)
                {
                    var side = Random.insideUnitSphere * r;
                    embers.Emit(new ParticleSystem.EmitParams
                    {
                        position = at + side + Vector3.up * flame * Random.value * 0.7f,
                        velocity = new Vector3(-5, 16 + Random.value * 20, -3) + side * 0.4f,
                        startSize = Mathf.Lerp(1, 3.5f, Mathf.Pow(Random.value, 3)), startLifetime = 3 + Random.value * 7, startColor = Color.white,
                    }, 1);
                }
            }
            ashDue += dt * 45 * Mathf.InverseLerp(900, 350, near) * Plugin.Embers.Value;
            for (; ashDue >= 1; ashDue--)
                ash.Emit(new ParticleSystem.EmitParams
                {
                    position = eye + new Vector3(Random.Range(-14f, 14f), Random.Range(0, 9f), Random.Range(-14f, 14f)),
                    velocity = new Vector3(-1.1f, -0.7f, -0.6f), rotation = Random.value * 360,
                    startSize = 0.03f + Random.value * 0.07f, startLifetime = 5 + Random.value * 4, startColor = new Color(0.2f, 0.19f, 0.18f, 1),
                }, 1);
        }
    }

    // Smoke and fire fade out over a longer way where they touch walls and water, everywhere in the game.
    class SoftFire : MonoBehaviour
    {
        readonly Dictionary<Material, float> softened = new Dictionary<Material, float>();
        static readonly int Fade = Shader.PropertyToID("_InvFade");
        float next;

        void Update()
        {
            if (!Plugin.Enabled.Value || !Plugin.SoftFire.Value)
            {
                foreach (var s in softened) if (s.Key != null) s.Key.SetFloat(Fade, s.Value);
                softened.Clear();
                next = 0;
                return;
            }
            if (Time.unscaledTime < next) return;
            next = Time.unscaledTime + 2;
            foreach (var r in FindObjectsOfType<ParticleSystemRenderer>())
            {
                var m = r.sharedMaterial;
                if (m == null || softened.ContainsKey(m) || m.shader.name != "UWE/Particles/UBER" || !(m.GetFloat(Fade) > 0.5f)) continue;
                softened[m] = m.GetFloat(Fade);
                m.SetFloat(Fade, softened[m] * 0.4f);
            }
        }
    }
}
