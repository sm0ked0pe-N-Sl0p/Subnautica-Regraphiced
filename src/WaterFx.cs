using System.Collections.Generic;
using UnityEngine;

namespace Regraphiced
{
    // Silt, bubbles and wakes around the player and every vehicle nearby. Reads positions only, so vehicles
    // driven by other players work too, and nothing in the game or on the network changes.
    class WaterFx : MonoBehaviour
    {
        class Mover { public Transform t; public Vector3 last, velocity; public float size, bubbles, silt; public bool wet, fresh = true; }

        readonly Dictionary<Transform, Mover> movers = new Dictionary<Transform, Mover>();
        ParticleSystem silt, bubbles;
        Material siltMat, bubbleMat;
        float nextScan;
        internal static WaterFx Main;

        void Start()
        {
            Main = this;
            var shader = Plugin.Load<Shader>("Hidden/Regraphiced/Particles");
            if (shader == null) { Plugin.Log.LogError("particle shader missing"); enabled = false; return; }
            siltMat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            bubbleMat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            bubbleMat.SetFloat("_Bubble", 1);
            silt = Make(transform, "silt", siltMat, 600, -0.004f);
            bubbles = Make(transform, "bubbles", bubbleMat, 1500, -0.045f);

            var grow = silt.sizeOverLifetime;
            grow.enabled = true;
            grow.size = new ParticleSystem.MinMaxCurve(1, new AnimationCurve(new Keyframe(0, 0.35f, 0, 2), new Keyframe(1, 1.6f)));
            Fade(silt, 0.12f);
            Fade(bubbles, 0.02f);
            var wobble = bubbles.noise;
            wobble.enabled = true;
            wobble.strength = 0.35f;
            wobble.frequency = 1.2f;
        }

        internal static ParticleSystem Make(Transform parent, string name, Material mat, int max, float gravity)
        {
            var go = new GameObject("Regraphiced " + name) { hideFlags = HideFlags.HideAndDontSave };
            go.transform.SetParent(parent, false);
            var p = go.AddComponent<ParticleSystem>();
            p.Stop();
            var main = p.main;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = max;
            main.gravityModifier = gravity;
            main.playOnAwake = false;
            var emission = p.emission;
            emission.enabled = false;
            var drag = p.limitVelocityOverLifetime;
            drag.enabled = true;
            drag.drag = 1.6f;
            drag.limit = 100;
            var r = go.GetComponent<ParticleSystemRenderer>();
            r.sharedMaterial = mat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            p.Play();
            return p;
        }

        internal static void Fade(ParticleSystem p, float rise)
        {
            var g = new Gradient();
            g.SetKeys(new[] { new GradientColorKey(Color.white, 0) },
                new[] { new GradientAlphaKey(0, 0), new GradientAlphaKey(1, rise), new GradientAlphaKey(0.7f, 0.5f), new GradientAlphaKey(0, 1) });
            var c = p.colorOverLifetime;
            c.enabled = true;
            c.color = g;
        }

        internal string Report() => $"silt={silt.particleCount} bubbles={bubbles.particleCount} " + string.Join(" ", System.Linq.Enumerable.Select(movers.Values, m => m.t == null ? "gone" : $"{m.t.name}@{m.t.position}"));

        void LateUpdate()
        {
            var cam = MainCamera.camera;
            bool on = Plugin.GiActive && cam != null && Player.main != null && GiRenderer.Main != null;
            silt.GetComponent<Renderer>().enabled = bubbles.GetComponent<Renderer>().enabled = on;
            if (!on) { movers.Clear(); return; }
            GiRenderer.Main.LightParticles();
            float dt = Time.deltaTime;
            if (dt <= 0) return;

            if (Time.time > nextScan)
            {
                nextScan = Time.time + 1;
                Track(Player.main.transform, 0.6f);
                foreach (var v in FindObjectsOfType<Vehicle>()) Track(v.transform, 1.6f);
                foreach (var s in FindObjectsOfType<SubControl>()) Track(s.transform, 6);
            }
            var gone = new List<Transform>();
            foreach (var m in movers.Values)
            {
                if (m.t == null || (m.t.position - cam.transform.position).sqrMagnitude > 80 * 80) { gone.Add(m.t); continue; }
                Step(m, dt);
            }
            foreach (var t in gone) movers.Remove(t);
        }

        void Track(Transform t, float size)
        {
            if (!movers.ContainsKey(t)) movers[t] = new Mover { t = t, size = size, last = t.position };
        }

        void Step(Mover m, float dt)
        {
            var pos = m.t.position;
            var v = (pos - m.last) / dt;
            m.last = pos;
            bool player = m.t == Player.main.transform;
            // Loading, teleports and docking move things in one jump.
            if (m.fresh || v.magnitude > 60) { m.fresh = false; m.velocity = Vector3.zero; m.wet = pos.y < 0; return; }
            m.velocity = Vector3.Lerp(m.velocity, v, 1 - Mathf.Exp(-dt * 8));
            float speed = m.velocity.magnitude;
            bool wet = pos.y < 0 && !(player && (Player.main.IsInside() || Player.main.GetVehicle() != null));

            if (wet && !m.wet && m.velocity.y < -1.5f)
                for (int i = 0; i < 70 * m.size * Plugin.Bubbles.Value; i++)
                    Bubble(pos + Random.insideUnitSphere * m.size, m.velocity * 0.35f + Random.insideUnitSphere * 1.5f, 1);
            m.wet = wet;
            if (!wet || speed < 1) return;

            var back = -m.velocity / speed;
            // Swimmers shed a few bubbles off their fins; vehicles churn out a trail that grows with speed.
            m.bubbles += dt * (player ? Mathf.Max(speed - 2.5f, 0) * 5 : speed * 14 * Mathf.Sqrt(m.size)) * (player ? Plugin.Bubbles.Value : Plugin.Wakes.Value);
            for (; m.bubbles >= 1; m.bubbles--)
            {
                var side = Vector3.ProjectOnPlane(Random.insideUnitSphere, back).normalized;
                Bubble(pos + back * m.size * (1.1f + Random.value * speed * dt) + side * m.size * 0.45f * Random.value,
                    m.velocity * 0.12f + side * (0.3f + speed * 0.06f), player ? 0.6f : 2.2f);
                // The densest part of a vehicle's trail is foam too fine to see as bubbles.
                if (!player && Random.value < 0.3f)
                    silt.Emit(new ParticleSystem.EmitParams
                    {
                        position = pos + back * m.size * (1.2f + Random.value * speed * dt) + side * m.size * 0.2f * Random.value,
                        velocity = m.velocity * 0.1f + side * 0.3f,
                        startSize = (0.35f + Random.value * 0.5f) * Mathf.Sqrt(m.size), startLifetime = 0.8f + Random.value,
                        startColor = new Color(2, 2.2f, 2.3f, Mathf.Clamp01(0.6f * Mathf.Clamp01(speed / 10) * Plugin.Wakes.Value)),
                    }, 1);
            }

            if (Plugin.Silt.Value <= 0) return;
            float reach = 1.5f + m.size * 2.2f;
            m.silt += dt * Mathf.Min(speed, 12) * 2.2f;
            if (m.silt < 1) return;
            m.silt = 0;
            if (!Physics.Raycast(pos, Vector3.down, out var hit, reach, Voxeland.GetTerrainLayerMask(), QueryTriggerInteraction.Ignore) || hit.normal.y < 0.4f) return;
            float power = (1 - hit.distance / reach) * Mathf.Clamp01(speed / 6);
            int n = Mathf.CeilToInt(power * 8);
            for (int i = 0; i < n; i++)
            {
                var flat = Vector3.ProjectOnPlane(Random.insideUnitSphere, hit.normal);
                silt.Emit(new ParticleSystem.EmitParams
                {
                    position = hit.point + flat * m.size * 0.8f + hit.normal * 0.15f,
                    velocity = flat * (0.5f + speed * 0.1f) + hit.normal * (0.25f + power * 0.5f) + m.velocity * 0.1f,
                    startSize = (0.7f + Random.value * 0.8f) * Mathf.Sqrt(m.size) * 1.3f,
                    startLifetime = 3 + Random.value * 3,
                    rotation = Random.value * 360,
                    startColor = new Color(1f, 0.78f, 0.6f, Mathf.Clamp01((0.8f * power + 0.25f) * Plugin.Silt.Value)),
                }, 1);
            }
        }

        void Bubble(Vector3 at, Vector3 v, float scale)
        {
            if (at.y > -0.15f) return;
            // Mostly fine, a few large. None may outlive its trip to the surface.
            float size = Mathf.Lerp(0.012f, 0.07f, Mathf.Pow(Random.value, 3)) * scale;
            bubbles.Emit(new ParticleSystem.EmitParams
            {
                position = at, velocity = v, startSize = size,
                startLifetime = Mathf.Min(1.2f + Random.value * 2.2f, -at.y / 0.9f + 0.1f),
                startColor = new Color(0.9f, 0.97f, 1, 0.8f),
            }, 1);
        }
    }
}
