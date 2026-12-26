using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;

namespace Regraphiced
{
    // Runs before any plugin is loaded, while the mod's files can still be replaced, and installs an update that
    // the mod downloaded earlier (see src/Updater.cs). It patches nothing.
    // ponytail: cannot replace itself or BepInEx; if either ever has to change, that release needs a manual unzip.
    public static class Patcher
    {
        public static IEnumerable<string> TargetDLLs => new string[0];
        public static void Patch(AssemblyDefinition _) { }

        public static void Initialize()
        {
            var update = Path.Combine(Paths.BepInExRootPath, "regraphiced", "update");
            // "ready" is written last, so a half-finished download is never installed.
            if (!File.Exists(Path.Combine(update, "ready"))) return;
            var log = Logger.CreateLogSource("Regraphiced.Patcher");
            try
            {
                var files = Path.Combine(update, "files");
                foreach (var f in Directory.GetFiles(files, "*", SearchOption.AllDirectories))
                {
                    var to = Path.Combine(Paths.BepInExRootPath, f.Substring(files.Length + 1));
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    File.Copy(f, to, true);
                }
                log.LogInfo("installed update " + File.ReadAllText(Path.Combine(update, "ready")));
                Directory.Delete(update, true);
            }
            // "ready" is still there, so the next start tries again.
            catch (Exception x) { log.LogError("update not installed: " + x.Message); }
        }
    }
}
