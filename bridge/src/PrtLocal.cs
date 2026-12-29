using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace BannerlordEditorBridge
{
    internal static partial class QtAction
    {
        [DllImport(Widgets, EntryPoint = "?isEnabled@QWidget@@QEBA_NXZ")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool Enabled(IntPtr widget);

        // Never use a generic "Save" action. Resolve and invoke on the editor thread.
        internal static string PrtLocal(bool dryRun)
        {
            var seen = new HashSet<IntPtr>();
            var buttons = new List<IntPtr>();
            bool load = false;
            TopLevelWidgets(out IntPtr list);
            if (list == IntPtr.Zero) return "No editor widgets.";
            for (int i = Marshal.ReadInt32(list, 8); i < Marshal.ReadInt32(list, 12); i++)
            {
                Walk(Marshal.ReadIntPtr(list, 16 + i * 8), "To Local", new List<object>(), seen, 0,
                    (widget, label) => {
                        string key = label.Replace("&", "").Trim().ToLowerInvariant();
                        if (key == "load from local") load = true;
                        if (key == "save to local") buttons.Add(widget);
                    });
            }
            if (!load || buttons.Count != 1) return "Cannot uniquely identify the GI local controls. Check the PRT inspector.";
            if (!Enabled(buttons[0])) return "GI Save To Local is disabled.";
            if (dryRun) return null;
            IntPtr a = Marshal.AllocHGlobal(16);
            try
            {
                Marshal.WriteInt64(a, 0, 0);
                Marshal.WriteInt64(a, 8, 0);
                const int DirectConnection = 1;
                return Invoke(buttons[0], "click", DirectConnection, a,a,a,a,a,a,a,a,a,a)
                    ? null : "Qt rejected the GI save request.";
            }
            finally { Marshal.FreeHGlobal(a); }
        }
    }

    public sealed partial class EditorExtraHandlers
    {
        private static int prtBusy;
        private static string Stamp(string path)
        {
            var f = new FileInfo(path);
            return f.Exists ? f.Length + "/" + f.LastWriteTimeUtc.Ticks : "";
        }

        private BridgeResponse SavePrtLocal(JObject body)
        {
            bool dry = body.Value<bool?>("dryRun") ?? false;
            if (Interlocked.Exchange(ref prtBusy, 1) != 0)
                return BridgeResponse.Fail("Another GI request is running.", "PRT_BUSY");
            try
            {
                string file = EditorSceneOpener.SavableFile(out string reason);
                if (file == null) return BridgeResponse.Fail(reason, "PRT_NOT_READY");
                var scene = new FileInfo(file).Directory;
                var module = scene.Parent?.Parent;
                if (module == null || !scene.Parent.Name.Equals("SceneObj", StringComparison.OrdinalIgnoreCase)
                    || !scene.Name.Equals(body.Value<string>("sceneName"), StringComparison.OrdinalIgnoreCase)
                    || !module.Name.Equals(body.Value<string>("moduleId"), StringComparison.OrdinalIgnoreCase))
                    return BridgeResponse.Fail("Expected module/scene does not match " + file, "PRT_SCENE_MISMATCH");

                string runtime = Path.Combine(scene.FullName, "prt_data.bin");
                string edit = Path.Combine(module.FullName, "SceneEditData", scene.Name);
                // The current Modding Kit stores local probes by scene name, outside the module.
                string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Mount and Blade II Bannerlord", "PrtEditData", scene.Name);
                var candidates = new[] { local, edit, scene.FullName }.Select(d => Path.Combine(d, "prt_edit_data.bin")).ToArray();
                var before = candidates.ToDictionary(p => p, Stamp);
                string sceneStamp = Stamp(file), runtimeStamp = Stamp(runtime);
                var clock = Stopwatch.StartNew();
                string error = _dispatcher.Invoke(() => {
                    if (clock.ElapsedMilliseconds > 8000 || _getActiveScene() == null ||
                        EditorSceneOpener.SavableFile(out string why) != file)
                        return "Scene changed, unavailable or request expired.";
                    return QtAction.PrtLocal(dry);
                }, 120000);
                if (error != null) return BridgeResponse.Fail(error, "PRT_NOT_READY");
                if (dry) return BridgeResponse.Success(new { dryRun = true, file, candidates, ready = true });
                for (int i = 0; i < 20; i++)
                {
                    Thread.Sleep(200);
                    foreach (string p in candidates)
                    {
                        string now = Stamp(p);
                        if (now == before[p] || now == "" || now.StartsWith("0/")) continue;
                        Thread.Sleep(250);
                        if (Stamp(p) != now) continue;
                        try { using (File.Open(p, FileMode.Open, FileAccess.Read, FileShare.Read)) {} }
                        catch (IOException) { continue; }
                        if (sceneStamp != Stamp(file) || runtimeStamp != Stamp(runtime))
                            return BridgeResponse.Fail("Scene or runtime data also changed. Inspect " + p, "PRT_OTHER_CHANGE");
                        return BridgeResponse.Success(new { verifiedSaved = true, path = p, bytes = new FileInfo(p).Length });
                    }
                }
                return BridgeResponse.Fail("Save To Local invoked but write unverified. Check GI status before retrying. Checked " +
                    string.Join(", ", candidates), "PRT_UNVERIFIED");
            }
            finally { Interlocked.Exchange(ref prtBusy, 0); }
        }
    }
}
