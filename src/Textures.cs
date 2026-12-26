using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.SceneManagement;

namespace Regraphiced
{
    // Swaps game textures for the sharper ones in textures/ (made by textures/bake.py). Only material
    // references change; the game's own textures stay loaded, so switching back is immediate.
    class Textures : MonoBehaviour
    {
        class Entry { public string path; public Texture2D stock, sharp; public bool queued; }
        class Loaded { public Entry entry; public int format, width, height, mips; public byte[] data; }

        static readonly string[] SlotNames = { "_MainTex", "_BumpMap", "_SpecTex", "_CapTexture", "_SideTexture", "_CapBumpMap", "_SideBumpMap", "_EmissiveTex", "_EmissiveTex2" };
        static readonly int[] Slots = System.Array.ConvertAll(SlotNames, Shader.PropertyToID);

        readonly Dictionary<string, Entry> files = new Dictionary<string, Entry>();
        readonly Dictionary<int, Entry> known = new Dictionary<int, Entry>();   // by texture instance id; null = not ours
        readonly BlockingCollection<Entry> wanted = new BlockingCollection<Entry>();
        readonly ConcurrentQueue<Loaded> ready = new ConcurrentQueue<Loaded>();
        Material[] materials = new Material[0];
        int next;
        bool applied, bigCard;
        long bytes;

        internal static long Megabytes => main == null ? 0 : main.bytes >> 20;
        static Textures main;

        void Start()
        {
            main = this;
            bigCard = SystemInfo.graphicsMemorySize >= 10000;
            Plugin.Log.LogInfo($"textures: {SystemInfo.graphicsMemorySize} MB of graphics memory, 4096 px files {(bigCard ? "on" : "off")}");
            Find();
            SceneManager.sceneLoaded += (_, __) => GuardNitrox();
            GuardNitrox();
            new Thread(ReadFiles) { IsBackground = true }.Start();
        }

        void Find()
        {
            if (Directory.Exists(TextureMaker.Folder))
                foreach (var f in Directory.GetFiles(TextureMaker.Folder, "*.rgt", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(f);
                    if (!files.ContainsKey(name)) files[name] = new Entry { path = f };
                }
            Plugin.Log.LogInfo($"textures: {files.Count} replacements found");
            enabled = files.Count > 0;
        }

        // Picks up newly made files. True if some already in use were remade, which needs a restart to show.
        internal static bool Rescan(System.DateTime since)
        {
            var remade = main.files.Values.Any(e => e.sharp != null && File.GetLastWriteTimeUtc(e.path) > since);
            main.Find();
            foreach (var id in main.known.Where(k => k.Value == null).Select(k => k.Key).ToList()) main.known.Remove(id);
            return remade;
        }

        // Nitrox tints other players by editing a copy of their suit's texture, partly at fixed pixel positions, so that
        // copy has to come from the game's own texture. If a Nitrox update moves this function, player colours stay stock.
        static bool guarded, playerColours = true;
        internal static void GuardNitrox()
        {
            var nitrox = guarded ? null : System.AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "NitroxClient");
            if (nitrox == null) return;
            guarded = true;
            try
            {
                var clone = AccessTools.Method(nitrox.GetType("NitroxClient.Extensions.RendererExtensions", true), "Clone", new[] { typeof(Texture2D) });
                new Harmony("sm0ked0pe-N-Sl0p.regraphiced.nitrox").Patch(clone, new HarmonyMethod(typeof(Textures), nameof(UseStock)));
                Plugin.Log.LogInfo("textures: Nitrox player colours are guarded");
            }
            catch (System.Exception x)
            {
                playerColours = false;
                Plugin.Log.LogWarning($"textures: leaving player colours alone, Nitrox has changed: {x.Message}");
            }
        }

        static void UseStock(ref Texture2D __0)
        {
            if (main != null && __0 != null && main.known.TryGetValue(__0.GetInstanceID(), out var e) && e?.stock != null) __0 = e.stock;
        }

        static bool IsPlayerColour(string name) =>
            (name == "High_Capacity_tank" || name.StartsWith("player_", System.StringComparison.OrdinalIgnoreCase)) && !name.EndsWith("_normal", System.StringComparison.OrdinalIgnoreCase);

        void OnDestroy() => wanted.CompleteAdding();

        void ReadFiles()
        {
            foreach (var e in wanted.GetConsumingEnumerable())
                try
                {
                    using (var r = new BinaryReader(File.OpenRead(e.path)))
                    {
                        if (r.ReadInt32() != 0x31544752) throw new InvalidDataException("not a texture file");
                        var l = new Loaded { entry = e, format = r.ReadInt32(), width = r.ReadInt32(), height = r.ReadInt32(), mips = r.ReadInt32() };
                        // The biggest take 21 MB of graphics memory each.
                        if (Mathf.Max(l.width, l.height) > 2048 && !bigCard) continue;
                        l.data = r.ReadBytes((int)(r.BaseStream.Length - r.BaseStream.Position));
                        ready.Enqueue(l);
                    }
                }
                catch (System.Exception x) { Plugin.Log.LogWarning($"textures: {Path.GetFileName(e.path)}: {x.Message}"); }
        }

        void Update()
        {
            bool on = Plugin.Enabled.Value && Plugin.SharpTextures.Value;
            if (!on && !applied) return;
            // One upload a frame while playing; loading screens can take more.
            for (int i = 0; on && i < (WaitScreen.IsWaiting ? 8 : 1) && ready.TryDequeue(out var l); i++) Upload(l);

            if (on != applied)
            {
                applied = on;
                materials = Resources.FindObjectsOfTypeAll<Material>();
                foreach (var m in materials) Apply(m, on);
                next = materials.Length;
                return;
            }
            // Materials stream in with the world: walk them all, a few each frame.
            if (next >= materials.Length) { materials = Resources.FindObjectsOfTypeAll<Material>(); next = 0; }
            for (int end = Mathf.Min(next + 150, materials.Length); next < end; next++) Apply(materials[next], true);
        }

        void Apply(Material m, bool on)
        {
            if (m == null) return;
            foreach (int slot in Slots)
            {
                if (!m.HasProperty(slot)) continue;
                var t = m.GetTexture(slot) as Texture2D;
                if (t == null) continue;
                int id = t.GetInstanceID();
                if (!known.TryGetValue(id, out var e))
                {
                    if (files.TryGetValue($"{t.name}_{t.width}x{t.height}", out e) && !playerColours && IsPlayerColour(t.name)) e = null;
                    if (e != null)
                    {
                        // Bundles can hold copies of one texture; each copy maps to the same file.
                        if (e.stock == null) e.stock = t;
                        if (!e.queued) { e.queued = true; wanted.Add(e); }
                    }
                    known[id] = e;
                }
                if (e == null || e.sharp == null) continue;
                if (on && t != e.sharp) m.SetTexture(slot, e.sharp);
                else if (!on && t == e.sharp && e.stock != null) m.SetTexture(slot, e.stock);
            }
        }

        void Upload(Loaded l)
        {
            var s = l.entry.stock;
            if (s == null) { l.entry.queued = false; return; }
            var t = new Texture2D(l.width, l.height, l.format == 1 ? TextureFormat.DXT5 : TextureFormat.BC7, l.mips,
                !GraphicsFormatUtility.IsSRGBFormat(s.graphicsFormat))
            { name = s.name + " (sharp)", wrapModeU = s.wrapModeU, wrapModeV = s.wrapModeV, filterMode = s.filterMode,
              anisoLevel = Mathf.Max(s.anisoLevel, 4), mipMapBias = s.mipMapBias, hideFlags = HideFlags.HideAndDontSave };
            try { t.LoadRawTextureData(l.data); }
            catch (UnityException x) { Plugin.Log.LogWarning($"textures: {s.name}: {x.Message}"); Destroy(t); return; }
            t.Apply(false, true);
            l.entry.sharp = t;
            known[t.GetInstanceID()] = l.entry;
            bytes += l.data.Length;
        }
    }
}
