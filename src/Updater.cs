using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BepInEx;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace Regraphiced
{
    // Looks for a newer GitHub release, downloads it, and restarts the game. patcher/ installs it on the next start,
    // because the running game holds the mod's files open.
    class Updater : MonoBehaviour
    {
        const string Latest = "https://api.github.com/repos/sm0ked0pe-N-Sl0p/Subnautica-Regraphiced/releases/latest";
        const string AssetName = "Regraphiced-update.zip";
        static readonly string Test = Environment.GetEnvironmentVariable("REGRAPHICED_UPDATE_URL");   // for tests; never relaunches Steam

        static Updater main;
        static string Root => Path.Combine(Paths.BepInExRootPath, "regraphiced");
        string version, url, digest;
        bool busy, staged;

        internal static string Label => main.staged ? "Restart to finish updating" : main.version != null ? $"Update to {main.version} and restart" : "Check for updates";
        internal static void Click() => main.StartCoroutine(main.OnClick());
        internal static string Hex(byte[] b) => string.Concat(b.Select(x => x.ToString("x2")));

        IEnumerator Start()
        {
            main = this;
            if (Plugin.CheckUpdates.Value) yield return Check(false);
        }

        IEnumerator OnClick()
        {
            if (busy) yield break;
            if (staged) { Finish(); yield break; }
            if (version == null) yield return Check(true);
            else yield return Download();
        }

        IEnumerator Check(bool asked)
        {
            busy = true;
            using (var r = UnityWebRequest.Get(Test ?? Latest))
            {
                r.timeout = 20;
                r.SetRequestHeader("User-Agent", "Regraphiced");
                yield return r.SendWebRequest();
                busy = false;
                string problem = r.error;
                if (problem == null)
                    try
                    {
                        var j = JObject.Parse(r.downloadHandler.text);
                        var tag = (string)j["tag_name"];
                        if (new Version(tag.TrimStart('v')) > new Version(Plugin.Version))
                        {
                            var asset = j["assets"].First(a => (string)a["name"] == AssetName);
                            url = (string)asset["browser_download_url"];
                            digest = (string)asset["digest"] ?? "";
                            version = tag;
                        }
                    }
                    catch (Exception x) { problem = x.Message; }
                if (problem != null) Plugin.Log.LogWarning("update check: " + problem);
                if (version != null) Toast.Show($"Regraphiced {version} is available. Update it under Options, Regraphiced.");
                else if (asked) Toast.Show(problem != null ? "Could not check for updates: " + problem : $"Regraphiced {Plugin.Version} is the newest version.");
            }
        }

        IEnumerator Download()
        {
            busy = true;
            Toast.Show($"Downloading Regraphiced {version}...");
            using (var r = UnityWebRequest.Get(url))
            {
                r.SetRequestHeader("User-Agent", "Regraphiced");
                yield return r.SendWebRequest();
                busy = false;
                string problem = r.error;
                if (problem == null)
                    try { Stage(r.downloadHandler.data); }
                    catch (Exception x) { problem = x.Message; }
                if (problem != null)
                {
                    Plugin.Log.LogError("update: " + problem);
                    Toast.Show("The update failed, and nothing was changed: " + problem);
                    yield break;
                }
            }
            staged = true;
            Finish();
        }

        void Stage(byte[] zip)
        {
            using (var sha = SHA256.Create())
                if (digest != "sha256:" + Hex(sha.ComputeHash(zip))) throw new InvalidDataException("the download does not match its checksum");
            var update = Path.Combine(Root, "update");
            if (Directory.Exists(update)) Directory.Delete(update, true);
            var files = Path.GetFullPath(Path.Combine(update, "files")) + Path.DirectorySeparatorChar;
            using (var z = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
                foreach (var e in z.Entries)
                {
                    if (e.FullName.EndsWith("/")) continue;
                    // Only the mod's own two folders, whatever the archive says.
                    if (!e.FullName.StartsWith("BepInEx/plugins/Regraphiced/") && !e.FullName.StartsWith("BepInEx/regraphiced/"))
                        throw new InvalidDataException("unexpected file " + e.FullName);
                    var to = Path.GetFullPath(Path.Combine(files, e.FullName.Substring("BepInEx/".Length)));
                    if (!to.StartsWith(files)) throw new InvalidDataException("unexpected file " + e.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    using (var from = e.Open())
                    using (var f = File.Create(to)) from.CopyTo(f);
                }
            File.WriteAllText(Path.Combine(update, "ready"), version);
        }

        void Finish()
        {
            // Never restart over unsaved progress.
            if (Player.main != null) { Toast.Show($"Regraphiced {version} is downloaded. It installs the next time you start the game."); return; }
            StartCoroutine(Restart());
        }

        IEnumerator Restart()
        {
            busy = true;
            bool steam = Test != null || PlatformUtils.main.GetServices()?.GetName() == "Steam";
            if (steam)
                try { Relaunch(); }
                catch (Exception x) { Plugin.Log.LogWarning("restart: " + x.Message); steam = false; }
            Toast.Show(steam ? "Restarting to finish the update. If the game does not come back, start it from Steam." : "Closing to finish the update. Please start the game again.");
            yield return new WaitForSecondsRealtime(4);
            Application.Quit();
        }

        [DllImport("kernel32", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        static extern IntPtr wine_get_unix_file_name(string path);

        // Steam must start the game, so that launch options apply, and only does so once this process is gone.
        static void Relaunch()
        {
            var info = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true };
            var script = Path.Combine(Root, "restart.sh");
            IntPtr unix;
            try { unix = wine_get_unix_file_name(Root); } catch (EntryPointNotFoundException) { unix = IntPtr.Zero; }
            if (unix == IntPtr.Zero)
            {
                info.FileName = "powershell.exe";
                info.Arguments = $"-NoProfile -WindowStyle Hidden -Command \"Wait-Process -Id {Process.GetCurrentProcess().Id} -Timeout 60; Start-Sleep 3; " +
                    (Test != null ? "exit" : "Start-Process steam://rungameid/264710") + "\"";
            }
            else
            {
                // Proton: ask the Steam client's helper outside the game's container to wait and start it again.
                int n = 0;
                while (Marshal.ReadByte(unix, n) != 0) n++;
                var b = new byte[n];
                Marshal.Copy(unix, b, 0, n);
                var folder = Encoding.UTF8.GetString(b);
                var launch = Test != null ? "touch \"$1/restarted\"" : "steam steam://rungameid/264710";
                File.WriteAllText(script, string.Join("\n",
                    "#!/bin/sh",
                    "unset LD_PRELOAD LD_LIBRARY_PATH",
                    "PATH=$PATH:/usr/lib/pressure-vessel/from-host/bin:/run/pressure-vessel/pv-from-host/bin",
                    "cat > \"$1/wait.sh\" <<'END'",
                    "n=0",
                    "while pgrep -f '[S]teamLaunch AppId=264710' >/dev/null && [ $n -lt 60 ]; do sleep 1; n=$((n+1)); done",
                    "sleep 2",
                    launch,
                    "END",
                    "steam-runtime-launch-client --alongside-steam --host -- sh -c 'setsid sh \"$1/wait.sh\" \"$1\" >/dev/null 2>&1 &' sh \"$1\" > \"$1/restart.log\" 2>&1",
                    ""));
                // Wine starts a Unix program given its path, but has no process handle to return, so this throws after it worked.
                info.FileName = @"Z:\bin\sh";
                info.Arguments = $"\"{folder}/restart.sh\" \"{folder}\"";
                try { Process.Start(info); } catch (Exception x) { Plugin.Log.LogInfo("restart: handed over (" + x.Message + ")"); }
                return;
            }
            Process.Start(info);
        }
    }
}
