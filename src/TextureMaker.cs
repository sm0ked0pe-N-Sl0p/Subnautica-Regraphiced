using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using BepInEx;
using UnityEngine;

namespace Regraphiced
{
    // Makes the sharper textures from the player's own game files, in a separate low-priority process while the
    // game runs. The process ends with the game and carries on next time; finished textures are kept.
    class TextureMaker : MonoBehaviour
    {
        internal static string Folder => Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location), "textures");
        static string Tool => Path.Combine(Paths.BepInExRootPath, "regraphiced");
        static TextureMaker main;

        Process process;
        DateTime started;
        volatile int done, total;
        volatile string last = "";
        bool paused;
        float slowness, retryAt, wait;

        internal static string Progress => main?.process == null || main.total == 0 ? "" : $" ({main.done * 100 / main.total}%)";

        void Start()
        {
            main = this;
            Plugin.MakeTextures.SettingChanged += (s, e) => { if (Plugin.MakeTextures.Value) Begin(); else Stop(); };
            Begin();
        }

        void Begin()
        {
            var python = Path.Combine(Tool, "python", "python.exe");
            var manifest = Path.Combine(Tool, "manifest.tsv");
            if (process != null || !Plugin.MakeTextures.Value || !File.Exists(python) || !File.Exists(manifest)) return;
            var complete = Path.Combine(Folder, "complete.txt");
            string hash;
            using (var sha = SHA256.Create()) hash = Updater.Hex(sha.ComputeHash(File.ReadAllBytes(manifest)));
            if (File.Exists(complete) && File.ReadAllText(complete).Trim() == hash) return;
            try
            {
                if (new DriveInfo(Path.GetPathRoot(Folder)).AvailableFreeSpace < 3L << 30)
                {
                    Toast.Show("Regraphiced needs 3 GB of free disk space to make its sharper textures. It will try again next time.");
                    return;
                }
            }
            catch (Exception x) { Plugin.Log.LogWarning("textures: free space unknown: " + x.Message); }
            try
            {
                var info = new ProcessStartInfo(python,
                    $"bake.py \"{Paths.GameRootPath}\" \"{Path.Combine(Tool, "upscaler", "realesrgan-ncnn-vulkan.exe")}\" \"{Folder}\"")
                { WorkingDirectory = Tool, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                  RedirectStandardOutput = true, RedirectStandardError = true };
                info.EnvironmentVariables["GENTLE"] = "1";
                process = Process.Start(info);
                started = DateTime.UtcNow;
                paused = false;
                wait = 30;
            }
            catch (Exception x) { Plugin.Log.LogError("textures: could not start the texture maker: " + x); process = null; return; }
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
            new Thread(Read) { IsBackground = true }.Start(process.StandardOutput);
            new Thread(Read) { IsBackground = true }.Start(process.StandardError);
            Toast.Show("Regraphiced is making sharper textures from your game files. It can take a few hours in the background, " +
                       "and only uses spare graphics power. You can play or quit at any time; it carries on next time.");
        }

        void Read(object reader)
        {
            string line;
            while ((line = ((StreamReader)reader).ReadLine()) != null)
            {
                var w = line.Split(' ');
                if (w.Length == 3 && w[0] == "progress" && int.TryParse(w[1], out int d) && int.TryParse(w[2], out int t)) { done = d; total = t; }
                else { last = line; Plugin.Log.LogInfo("textures: " + line); }
            }
        }

        void Update()
        {
            if (process == null) return;
            if (!process.HasExited) { MakeRoom(); return; }
            int code = process.ExitCode;
            process.Dispose();
            process = null;
            if (code != 0) { Toast.Show("Regraphiced could not finish its sharper textures and will try again next time. " + last); return; }
            Toast.Show(Textures.Rescan(started)
                ? "Regraphiced's sharper textures are updated. Restart the game to see them."
                : "Regraphiced's sharper textures are ready, and are now being used.");
        }

        // The upscaler shares the graphics card with the game. Menus and loading screens can spare it; in play it
        // may only run while the game still holds the frame rate, or it is frozen and tried again later.
        void MakeRoom()
        {
            bool playing = Player.main != null && Application.isFocused && (Time.timeScale > 0 || Shots.Active) && !WaitScreen.IsWaiting;
            if (!playing) { Pause(false); slowness = 0; wait = 30; return; }
            float now = Time.realtimeSinceStartup, budget = 1f / Plugin.TextureMinFps.Value;
            if (paused)
            {
                if (now > retryAt) { Pause(false); slowness = 0; }
                return;
            }
            // Counts up by the share of recent time spent over budget; about a second of slow frames trips it.
            slowness = Mathf.Max(0, slowness + (Time.unscaledDeltaTime > budget * 1.06f ? 1 : -1) * Time.unscaledDeltaTime);
            if (slowness < 0.7f) return;
            Pause(true);
            Plugin.Log.LogDebug($"textures: paused for {wait} s to hold the frame rate");
            retryAt = now + wait;
            wait = Mathf.Min(wait * 2, 300);
        }

        void Pause(bool on)
        {
            if (on == paused) return;
            try
            {
                process.StandardInput.Write(on ? 'p' : 'r');
                process.StandardInput.Flush();
                paused = on;
            }
            catch (IOException) { }   // it just ended; the next frame notices
        }

        void Stop()
        {
            if (process == null) return;
            // The tool watches its input and stops when it closes.
            try { process.StandardInput.Close(); if (!process.WaitForExit(2000)) process.Kill(); } catch (Exception) { }
            process.Dispose();
            process = null;
        }

        void OnApplicationQuit() => Stop();
    }
}
