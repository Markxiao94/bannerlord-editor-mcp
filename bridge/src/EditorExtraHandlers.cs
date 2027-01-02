using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Path = System.IO.Path;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordEditorBridge
{
    public sealed partial class EditorExtraHandlers
    {
        private const float Deg2Rad = 0.0174532925f;
        private const float Rad2Deg = 57.2957795f;

        private readonly MainThreadDispatcher _dispatcher;
        private readonly OffscreenCaptureManager _captureManager;
        private readonly CapturingDebugManager _debugManager;
        private readonly Func<Scene> _getActiveScene;
        private readonly EditorSceneOpener _sceneOpener;
        private readonly Action<string> _log;

        public EditorExtraHandlers(
            MainThreadDispatcher dispatcher,
            OffscreenCaptureManager captureManager,
            CapturingDebugManager debugManager,
            Func<Scene> getActiveScene,
            Action<string> log)
        {
            _dispatcher = dispatcher;
            _captureManager = captureManager;
            _debugManager = debugManager;
            _getActiveScene = getActiveScene;
            _log = log ?? (_ => { });
            _sceneOpener = new EditorSceneOpener(dispatcher, getActiveScene, captureManager.Release, _log);
        }

        public bool TryHandle(string path, JObject body, out BridgeResponse response)
        {
            switch (path)
            {
                case "/scene/open":
                    response = OpenScene(body);
                    return true;
                case "/scene/reload":
                    response = ReloadScene(body);
                    return true;
                case "/scene/prt/save-local":
                    response = SavePrtLocal(body);
                    return true;
                case "/scene/save":
                    response = SaveScene(body);
                    return true;
                case "/assets/reimport":
                    response = _dispatcher.Invoke(() => ReimportAssets(body), 30000);
                    return true;
                case "/editor/ui_list":
                    response = _dispatcher.Invoke(() => BridgeResponse.Success(new { items = QtAction.List(body.Value<string>("contains") ?? "") }), 10000);
                    return true;
                case "/assets/browser":
                    response = _dispatcher.Invoke(() => PressResourceBrowser(body), 10000);
                    return true;
                case "/assets/animation_preview":
                    response = PreviewAnimation(body);
                    return true;
                case "/scene/preview_actors_video":
                    response = PreviewActorsInActiveScene(body);
                    return true;
                case "/assets/mesh_info":
                    response = _dispatcher.Invoke(() => GetMeshInfo(body), 20000);
                    return true;
                case "/scene/terrain/height_grid":
                    response = _dispatcher.Invoke(() => SampleTerrainHeightGrid(body), 30000);
                    return true;
                case "/scene/navmesh/info":
                    response = _dispatcher.Invoke(GetNavMeshInfo, 15000);
                    return true;
                case "/scene/navmesh/set_walkable":
                    response = _dispatcher.Invoke(() => SetNavMeshWalkable(body), 20000);
                    return true;
                case "/scene/navmesh/check_path":
                    response = _dispatcher.Invoke(() => CheckNavMeshPath(body), 15000);
                    return true;
                case "/scene/navmesh/clear":
                    response = _dispatcher.Invoke(ClearNavMesh, 10000);
                    return true;
                case "/scene/camera/screenshot":
                    response = CaptureCameraScreenshot(body);
                    return true;
                case "/editor/errors":
                    response = _dispatcher.Invoke(() => GetEditorErrors(body), 10000);
                    return true;
                case "/scene/check_problems":
                    response = _dispatcher.Invoke(() => CheckSceneProblems(body), 20000);
                    return true;
                case "/editor/console":
                    response = _dispatcher.Invoke(() => RunConsoleCommand(body), 15000);
                    return true;
                default:
                    response = null;
                    return false;
            }
        }

        // =========================================================================
        // 1. Open / Reload / Save Scene
        // =========================================================================

        // See EditorSceneOpener for why scenes are opened through the editor's own menu.
        public object SceneOpenStatus => _sceneOpener.Status;

        private BridgeResponse OpenScene(JObject body)
        {
            return _sceneOpener.Open((body.Value<string>("sceneName") ?? "").Trim(), body.Value<string>("moduleId"), Unsaved(body));
        }

        private BridgeResponse ReloadScene(JObject body)
        {
            string name = null, module = null;
            _dispatcher.Invoke(() =>
            {
                Scene s = _getActiveScene();
                name = s?.GetName();
                module = ExtractModuleIdFromPath(s?.GetModulePath());
                return true;
            });
            string current = EditorSceneOpener.CurrentFile();
            if (current != null)
            {
                name = Path.GetFileName(Path.GetDirectoryName(current));
                module = ExtractModuleIdFromPath(current) ?? module;
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                return BridgeResponse.Fail("No active scene is currently open to reload.", "NO_ACTIVE_SCENE");
            }
            return _sceneOpener.Open(name, body.Value<string>("moduleId") ?? module, Unsaved(body));
        }

        /// <summary>What to answer when the editor asks whether to save: save, discard or (anything else) ask the user.</summary>
        private static string Unsaved(JObject body)
        {
            string v = (body.Value<string>("unsavedChanges") ?? "").ToLowerInvariant();
            return v == "save" || v == "discard" ? v : "ask";
        }

        private BridgeResponse SaveScene(JObject body)
        {
            string xsceneFile = EditorSceneOpener.SavableFile(out string blocked);
            if (xsceneFile == null) return BridgeResponse.Fail(blocked, "SAVE_NOT_STARTED");
            DateTime beforeWrite = File.Exists(xsceneFile) ? File.GetLastWriteTimeUtc(xsceneFile) : DateTime.MinValue;

            // The editor's own menu action: posted Ctrl+S keys never reach Qt's shortcuts while the window is in the background.
            string problem = EditorSceneOpener.BackupBeforeSave(xsceneFile)
                ?? _dispatcher.Invoke(() => QtAction.Trigger("actionSave_Scene"));
            if (problem != null) return BridgeResponse.Fail(problem, "SAVE_NOT_STARTED");

            int waitMs = Math.Max(500, Math.Min(10000, body.Value<int?>("waitMs") ?? 3000));
            bool verifiedSaved = false;
            DateTime afterWrite = beforeWrite;

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitMs && !verifiedSaved)
            {
                Thread.Sleep(150);
                if (!File.Exists(xsceneFile)) continue;
                afterWrite = File.GetLastWriteTimeUtc(xsceneFile);
                verifiedSaved = afterWrite > beforeWrite;
            }

            return BridgeResponse.Success(new
            {
                sceneName = Path.GetFileName(Path.GetDirectoryName(xsceneFile)),
                xscenePath = xsceneFile,
                saveTriggered = true,
                verifiedDiskTimestampUpdated = verifiedSaved,
                beforeWriteUtc = beforeWrite == DateTime.MinValue ? null : beforeWrite.ToString("o"),
                afterWriteUtc = afterWrite == DateTime.MinValue ? null : afterWrite.ToString("o"),
                note = verifiedSaved
                    ? "Scene saved to disk and timestamp update verified."
                    : "The editor's Save Scene action was triggered, but scene.xscene did not change within " + waitMs + "ms. A large scene may still be saving; check the file time before relying on it."
            });
        }

        // =========================================================================
        // 2. Asset / FBX Re-import & Verification
        // =========================================================================

        /// <summary>Engine cameras look along -u with f up; MatrixFrame.CreateLookAt returns a view matrix instead.</summary>
        private static MatrixFrame CameraLookingAt(Vec3 from, Vec3 to)
        {
            Vec3 back = from - to;
            if (back.LengthSquared < 1e-6f) back = new Vec3(0f, -1f, 0f);
            back.Normalize();
            Vec3 side = Vec3.CrossProduct(Vec3.Up, back);
            if (side.LengthSquared < 1e-6f) side = new Vec3(1f, 0f, 0f);   // straight up or down
            side.Normalize();
            Vec3 up = Vec3.CrossProduct(back, side);
            return new MatrixFrame(new Mat3(side, up, back), from);
        }

        /// <summary>Presses one of the editor's own Resource Browser controls: open, scan new files, scan modified files.</summary>
        private static BridgeResponse PressResourceBrowser(JObject body)
        {
            string name;
            switch (body.Value<string>("action"))
            {
                case "open": name = "actionShow_Resource_Browser"; break;
                case "scan_new": name = "scan_added"; break;
                case "scan_modified": name = "scan_modifications"; break;
                case "model_viewer": name = "actionShow_Model_Viewer"; break;
                case "animation_editor": name = "actionAnimation_Editor"; break;
                default: return BridgeResponse.Fail("action must be open, scan_new, scan_modified, model_viewer or animation_editor.", "INVALID_ARGUMENT");
            }
            string problem = QtAction.Trigger(name);
            return problem == null ? BridgeResponse.Success(new { pressed = name }) : BridgeResponse.Fail(problem, "UI_NOT_FOUND");
        }

        /// <summary>
        /// Pure in-process animation clip preview in an isolated temporary Scene (never touches the user's active scene or screen).
        /// Samples bone transforms across progress points and optionally renders offscreen PNG keyframes via OffscreenCaptureManager.
        /// </summary>
        private BridgeResponse PreviewAnimation(JObject body)
        {
            string clipName = (body.Value<string>("clipName") ?? "").Trim();
            if (string.IsNullOrWhiteSpace(clipName))
            {
                return BridgeResponse.Fail("clipName is required.", "INVALID_ARGUMENT");
            }

            string skeletonName = (body.Value<string>("skeletonName") ?? "human_skeleton").Trim();
            bool render = body.Value<bool?>("render") ?? true;
            int width = Math.Max(128, Math.Min(1920, body.Value<int?>("width") ?? 640));
            int height = Math.Max(128, Math.Min(1080, body.Value<int?>("height") ?? 640));
            float camDist = Math.Max(0.8f, Math.Min(12f, body.Value<float?>("cameraDistance") ?? 2.6f));
            float camYawDeg = body.Value<float?>("cameraYawDeg") ?? 25f;
            float camHeight = body.Value<float?>("cameraHeight") ?? 1.25f;
            float lookAtHeight = body.Value<float?>("lookAtHeight") ?? 0.95f;
            int warmupFrames = Math.Max(4, Math.Min(60, body.Value<int?>("warmupFrames") ?? 12));

            var progressList = new List<float>();
            if (body["progressList"] is JArray pArr && pArr.Count > 0)
            {
                foreach (JToken t in pArr)
                {
                    float p = t.Value<float>();
                    progressList.Add(Math.Max(0f, Math.Min(1f, p)));
                    if (progressList.Count >= 12) break;
                }
            }
            else
            {
                progressList.AddRange(new[] { 0.0f, 0.25f, 0.5f, 0.75f, 1.0f });
            }

            var requestedMeshes = new List<string>();
            if (body["meshNames"] is JArray mArr && mArr.Count > 0)
            {
                foreach (JToken t in mArr)
                {
                    string m = (t.Value<string>() ?? "").Trim();
                    if (!string.IsNullOrEmpty(m)) requestedMeshes.Add(m);
                }
            }
            else
            {
                requestedMeshes.AddRange(new[] { "male_body", "head_male_a", "hands_male_a", "feet_male_a" });
            }

            string outputDir = (body.Value<string>("outputDir") ?? "").Trim();
            if (string.IsNullOrEmpty(outputDir))
            {
                outputDir = Path.Combine(Path.GetTempPath(), "bannerlord-anim-preview");
            }
            if (render)
            {
                Directory.CreateDirectory(outputDir);
            }

            Scene previewScene = null;
            GameEntity entity = null;
            Skeleton skeleton = null;
            int animIndex = -1;
            string loadedAnim = null;
            int boneCount = 0;
            var attachedMeshes = new List<string>();
            string setupError = null;

            try
            {
                _dispatcher.Invoke(() =>
                {
                    previewScene = Scene.CreateNewScene(false, false, DecalAtlasGroup.All, "mcp_anim_preview");
                    if (previewScene == null)
                    {
                        setupError = "Failed to create isolated preview scene.";
                        return false;
                    }
                    try { previewScene.TimeOfDay = 12f; } catch { }
                    try { previewScene.SetSkyBrightness(1.2f); } catch { }

                    entity = GameEntity.CreateEmpty(previewScene, false, false, false);
                    if (entity == null)
                    {
                        setupError = "Failed to create preview GameEntity.";
                        return false;
                    }

                    skeleton = Skeleton.CreateFromModel(skeletonName);
                    if (skeleton == null)
                    {
                        setupError = "Failed to create skeleton: " + skeletonName;
                        return false;
                    }

                    entity.Skeleton = skeleton;
                    MBSkeletonExtensions.SetAnimationAtChannel(skeleton, clipName, 0, 1.0f, 0.0f, 0.0f);
                    animIndex = skeleton.GetAnimationIndexAtChannel(0);
                    loadedAnim = skeleton.GetAnimationAtChannel(0);
                    boneCount = skeleton.GetBoneCount();

                    if (animIndex < 0)
                    {
                        setupError = "Animation clip not found or not loaded in engine memory: " + clipName;
                        return false;
                    }

                    foreach (string meshName in requestedMeshes)
                    {
                        try
                        {
                            MetaMesh mm = MetaMesh.GetCopy(meshName, false, true);
                            if (mm != null)
                            {
                                entity.AddMultiMeshToSkeleton(mm);
                                attachedMeshes.Add(meshName);
                            }
                        }
                        catch { }
                    }

                    previewScene.Tick(0.016f);
                    return true;
                }, 15000);

                if (setupError != null)
                {
                    return BridgeResponse.Fail(setupError, animIndex < 0 ? "ANIMATION_NOT_FOUND" : "PREVIEW_SETUP_FAILED");
                }

                float yawRad = camYawDeg * Deg2Rad;
                Vec3 camPos = new Vec3((float)Math.Sin(yawRad) * camDist, (float)Math.Cos(yawRad) * camDist, camHeight, -1f);
                Vec3 lookAt = new Vec3(0f, 0f, lookAtHeight, -1f);
                MatrixFrame camFrame = CameraLookingAt(camPos, lookAt);

                var samples = new List<object>();
                var firstOrigins = new Dictionary<string, Vec3>();
                float maxDisp = 0f;
                string safeClip = string.Join("_", clipName.Split(Path.GetInvalidFileNameChars()));
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

                for (int i = 0; i < progressList.Count; i++)
                {
                    float progress = progressList[i];
                    var bonePositions = new Dictionary<string, float[]>();

                    _dispatcher.Invoke(() =>
                    {
                        skeleton.SetAnimationParameterAtChannel(0, progress);
                        skeleton.TickAnimationsAndForceUpdate(0.001f, MatrixFrame.Identity, true);
                        previewScene.Tick(0.001f);

                        for (sbyte b = 0; b < boneCount; b++)
                        {
                            string bName = skeleton.GetBoneName(b) ?? ("bone_" + b);
                            MatrixFrame bf = skeleton.GetBoneEntitialFrame(b);
                            Vec3 o = bf.origin;
                            if (i == 0)
                            {
                                firstOrigins[bName] = o;
                            }
                            else if (firstOrigins.TryGetValue(bName, out Vec3 o0))
                            {
                                float d = (o - o0).Length;
                                if (d > maxDisp) maxDisp = d;
                            }
                            if (bName.IndexOf("hand", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                bName.IndexOf("foot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                bName.IndexOf("head", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                bName.IndexOf("abdomen", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                b == 0)
                            {
                                bonePositions[bName] = new[] { (float)Math.Round(o.x, 4), (float)Math.Round(o.y, 4), (float)Math.Round(o.z, 4) };
                            }
                        }
                        return true;
                    }, 10000);

                    string imagePath = null;
                    long imageBytes = 0;
                    string renderError = null;
                    if (render)
                    {
                        string filePath = Path.Combine(outputDir, string.Format("{0}_{1}_f{2}_{3:000}.png", safeClip, stamp, i, (int)Math.Round(progress * 100)));
                        CaptureResult cap = _captureManager.CaptureOffscreen(
                            previewScene,
                            camFrame,
                            camPos,
                            lookAt,
                            45f,
                            width,
                            height,
                            filePath,
                            true,
                            warmupFrames,
                            10000);
                        if (cap != null && cap.ok)
                        {
                            imagePath = cap.filePath;
                            imageBytes = cap.fileSizeBytes;
                        }
                        else
                        {
                            renderError = cap != null ? cap.error : "Offscreen capture returned null.";
                        }
                    }

                    samples.Add(new
                    {
                        progress,
                        bones = bonePositions,
                        imagePath,
                        imageBytes,
                        renderError
                    });
                }

                return BridgeResponse.Success(new
                {
                    clipName,
                    loadedAnimation = loadedAnim,
                    animationIndex = animIndex,
                    skeletonName,
                    boneCount,
                    attachedMeshes,
                    maxBoneDisplacementM = Math.Round(maxDisp, 4),
                    samples
                });
            }
            finally
            {
                try
                {
                    _dispatcher.Invoke(() =>
                    {
                        try { _captureManager.Release(); } catch { }
                        try { entity?.Remove(0); } catch { }
                        try { previewScene?.ManualInvalidate(); } catch { }
                        return true;
                    }, 10000);
                }
                catch { }
            }
        }

        /// <summary>
        /// Spawns temporary non-saved clothed Skeleton actors in the ACTIVE editor scene (e.g. SZ11_WestK01),
        /// steps their Animation Clips in lockstep, renders offscreen PNG frames via GPU (zero screen control, zero scene save),
        /// and removes all temporary actors in finally.
        /// </summary>
        private BridgeResponse PreviewActorsInActiveScene(JObject body)
        {
            JArray actorDefs = body["actors"] as JArray;
            if (actorDefs == null || actorDefs.Count == 0)
            {
                return BridgeResponse.Fail("actors array is required.", "INVALID_ARGUMENT");
            }

            int frameCount = Math.Max(2, Math.Min(180, body.Value<int?>("frameCount") ?? 60));
            int width = Math.Max(256, Math.Min(1920, body.Value<int?>("width") ?? 960));
            int height = Math.Max(256, Math.Min(1080, body.Value<int?>("height") ?? 540));
            int firstWarmup = Math.Max(6, Math.Min(60, body.Value<int?>("firstWarmupFrames") ?? 18));
            int stepWarmup = Math.Max(2, Math.Min(15, body.Value<int?>("stepWarmupFrames") ?? 2));
            float fovDeg = Math.Max(20f, Math.Min(80f, body.Value<float?>("fovDegrees") ?? 42f));
            float anchorYawDeg = body.Value<float?>("anchorYawDeg") ?? 0f;
            float camDist = Math.Max(1.0f, Math.Min(15f, body.Value<float?>("cameraDistance") ?? 3.1f));
            float camYawDeg = body.Value<float?>("cameraYawDeg") ?? 22f;
            float camHeight = body.Value<float?>("cameraHeight") ?? 1.45f;
            float lookAtHeight = body.Value<float?>("lookAtHeight") ?? 1.05f;
            float durationSec = Math.Max(0.2f, Math.Min(30f, body.Value<float?>("durationSec") ?? 4.0f));
            float? overrideTod = body.Value<float?>("timeOfDay");
            float savedTod = -1f;
            var actorVelocities = new List<Vec3>();
            var actorLoops = new List<float>();
            Mat3 anchorRotSaved = Mat3.Identity;
            bool hasCamRail = false;
            Vec3 camStartWorld = Vec3.Zero, camEndWorld = Vec3.Zero;
            Vec3 lookStartWorld = Vec3.Zero, lookEndWorld = Vec3.Zero;

            string outputDir = (body.Value<string>("outputDir") ?? "").Trim();
            if (string.IsNullOrEmpty(outputDir))
            {
                outputDir = Path.Combine(Path.GetTempPath(), "bannerlord-scene-video-" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            }
            Directory.CreateDirectory(outputDir);

            Scene activeScene = null;
            var spawnedEntities = new List<GameEntity>();
            var spawnedSkeletons = new List<Skeleton>();
            var actorFrames = new List<MatrixFrame>();
            var actorInfo = new List<object>();
            Vec3 anchorWorld = Vec3.Zero;
            MatrixFrame camFrame = MatrixFrame.Identity;
            Vec3 camPos = Vec3.Zero;
            Vec3 lookAt = Vec3.Zero;
            string setupError = null;
            string sceneName = null;

            try
            {
                _dispatcher.Invoke(() =>
                {
                    activeScene = _getActiveScene();
                    if (activeScene == null)
                    {
                        setupError = "No active scene is open in the editor.";
                        return false;
                    }
                    sceneName = activeScene.GetName();
                    if (overrideTod.HasValue)
                    {
                        try { savedTod = activeScene.TimeOfDay; activeScene.TimeOfDay = overrideTod.Value; } catch { }
                    }

                    JObject anchorObj = body["anchor"] as JObject;
                    if (anchorObj != null)
                    {
                        anchorWorld = ResolvePointWithHeight(activeScene, anchorObj);
                    }
                    else
                    {
                        Vec3 c = activeScene.LastFinalRenderCameraPosition;
                        anchorWorld = ResolvePointWithHeight(activeScene, new JObject { ["x"] = c.x, ["y"] = c.y });
                    }

                    Mat3 anchorRot = Mat3.Identity;
                    anchorRot.RotateAboutUp(anchorYawDeg * Deg2Rad);
                    anchorRotSaved = anchorRot;

                    foreach (JToken tok in actorDefs)
                    {
                        JObject a = tok as JObject;
                        if (a == null) continue;
                        string clipName = (a.Value<string>("clipName") ?? "").Trim();
                        string skelName = (a.Value<string>("skeletonName") ?? "human_skeleton").Trim();
                        float ox = a.Value<float?>("offsetX") ?? 0f;
                        float oy = a.Value<float?>("offsetY") ?? 0f;
                        float oz = a.Value<float?>("offsetZ") ?? 0f;
                        float localYaw = a.Value<float?>("yawDeg") ?? 0f;

                        GameEntity ent = GameEntity.CreateEmpty(activeScene, false, false, false);
                        if (ent == null)
                        {
                            setupError = "Failed to create temporary actor entity.";
                            return false;
                        }
                        spawnedEntities.Add(ent);

                        Skeleton sk = Skeleton.CreateFromModel(skelName);
                        if (sk == null)
                        {
                            setupError = "Failed to create skeleton: " + skelName;
                            return false;
                        }
                        ent.Skeleton = sk;
                        MBSkeletonExtensions.SetAnimationAtChannel(sk, clipName, 0, 1.0f, 0.0f, 0.0f);
                        int aIdx = sk.GetAnimationIndexAtChannel(0);
                        if (aIdx < 0)
                        {
                            setupError = "Animation clip not found in engine memory: " + clipName;
                            return false;
                        }

                        var attached = new List<string>();
                        var mList = new List<string>();
                        if (a["meshNames"] is JArray ma && ma.Count > 0)
                        {
                            foreach (JToken mt in ma)
                            {
                                string mn = (mt.Value<string>() ?? "").Trim();
                                if (!string.IsNullOrEmpty(mn)) mList.Add(mn);
                            }
                        }
                        else
                        {
                            mList.AddRange(new[] { "aserai_civil_a", "head_male_a", "hands_male_a", "wrapped_shoes" });
                        }
                        foreach (string mn in mList)
                        {
                            try
                            {
                                MetaMesh mm = MetaMesh.GetCopy(mn, false, true);
                                if (mm != null)
                                {
                                    ent.AddMultiMeshToSkeleton(mm);
                                    attached.Add(mn);
                                }
                            }
                            catch { }
                        }
                        if (a["boneMeshes"] is JArray bmArr)
                        {
                            foreach (JToken bmt in bmArr)
                            {
                                JObject bmo = bmt as JObject;
                                if (bmo == null) continue;
                                string bn = (bmo.Value<string>("boneName") ?? "").Trim();
                                string mn = (bmo.Value<string>("meshName") ?? "").Trim();
                                if (string.IsNullOrEmpty(bn) || string.IsNullOrEmpty(mn)) continue;
                                try
                                {
                                    sbyte bIdx = Skeleton.GetBoneIndexFromName(skelName, bn);
                                    MetaMesh mm = MetaMesh.GetCopy(mn, false, true);
                                    if (bIdx >= 0 && mm != null)
                                    {
                                        ent.AddMultiMeshToSkeletonBone(mm, bIdx);
                                        attached.Add(bn + ":" + mn);
                                    }
                                }
                                catch { }
                            }
                        }

                        Vec3 localOff = new Vec3(ox, oy, oz, -1f);
                        Vec3 worldPos = anchorWorld + anchorRot.TransformToParent(localOff);
                        Mat3 rot = anchorRot;
                        if (Math.Abs(localYaw) > 1e-4f) rot.RotateAboutUp(localYaw * Deg2Rad);
                        MatrixFrame frame = new MatrixFrame(rot, worldPos);
                        ent.SetGlobalFrame(frame);

                        spawnedSkeletons.Add(sk);
                        actorFrames.Add(frame);
                        actorVelocities.Add(new Vec3(a.Value<float?>("velocityX") ?? 0f, a.Value<float?>("velocityY") ?? 0f, a.Value<float?>("velocityZ") ?? 0f, -1f));
                        actorLoops.Add(Math.Max(1f, a.Value<float?>("loopCount") ?? 1f));
                        actorInfo.Add(new { clipName, animationIndex = aIdx, attachedMeshes = attached, worldPos = Vec3Dto.FromVec3(worldPos) });
                    }

                    JObject csObj = body["cameraStart"] as JObject;
                    JObject ceObj = body["cameraEnd"] as JObject;
                    JObject lsObj = body["lookAtStart"] as JObject;
                    JObject leObj = body["lookAtEnd"] as JObject;
                    if (csObj != null && lsObj != null)
                    {
                        Vec3 csLocal = new Vec3(csObj.Value<float?>("x") ?? 0f, csObj.Value<float?>("y") ?? 0f, csObj.Value<float?>("z") ?? 1.5f, -1f);
                        Vec3 lsLocal = new Vec3(lsObj.Value<float?>("x") ?? 0f, lsObj.Value<float?>("y") ?? 0f, lsObj.Value<float?>("z") ?? 1.0f, -1f);
                        Vec3 ceLocal = ceObj != null ? new Vec3(ceObj.Value<float?>("x") ?? csLocal.x, ceObj.Value<float?>("y") ?? csLocal.y, ceObj.Value<float?>("z") ?? csLocal.z, -1f) : csLocal;
                        Vec3 leLocal = leObj != null ? new Vec3(leObj.Value<float?>("x") ?? lsLocal.x, leObj.Value<float?>("y") ?? lsLocal.y, leObj.Value<float?>("z") ?? lsLocal.z, -1f) : lsLocal;
                        camStartWorld = anchorWorld + anchorRot.TransformToParent(csLocal);
                        camEndWorld = anchorWorld + anchorRot.TransformToParent(ceLocal);
                        lookStartWorld = anchorWorld + anchorRot.TransformToParent(lsLocal);
                        lookEndWorld = anchorWorld + anchorRot.TransformToParent(leLocal);
                        camPos = camStartWorld;
                        lookAt = lookStartWorld;
                        camFrame = CameraLookingAt(camPos, lookAt);
                        hasCamRail = true;
                    }
                    else
                    {
                        float cy = (anchorYawDeg + camYawDeg) * Deg2Rad;
                        Vec3 camOff = new Vec3((float)Math.Sin(cy) * camDist, (float)Math.Cos(cy) * camDist, camHeight, -1f);
                        camPos = anchorWorld + camOff;
                        lookAt = anchorWorld + new Vec3(0f, 0f, lookAtHeight, -1f);
                        camFrame = CameraLookingAt(camPos, lookAt);
                    }
                    return true;
                }, 15000);

                if (setupError != null)
                {
                    return BridgeResponse.Fail(setupError, "SCENE_VIDEO_SETUP_FAILED");
                }

                var framesWritten = new List<string>();
                for (int f = 0; f < frameCount; f++)
                {
                    float progress = frameCount > 1 ? (float)f / (frameCount - 1) : 0f;
                    float tSec = progress * durationSec;
                    _dispatcher.Invoke(() =>
                    {
                        for (int k = 0; k < spawnedSkeletons.Count; k++)
                        {
                            MatrixFrame cur = actorFrames[k];
                            Vec3 v = actorVelocities[k];
                            if (v.LengthSquared > 1e-6f)
                            {
                                cur.origin = actorFrames[k].origin + anchorRotSaved.TransformToParent(v * tSec);
                                spawnedEntities[k].SetGlobalFrame(cur);
                            }
                            float lc = actorLoops[k];
                            float ap = lc > 1.001f ? (progress * lc) % 1.0f : progress;
                            spawnedSkeletons[k].SetAnimationParameterAtChannel(0, ap);
                            spawnedSkeletons[k].TickAnimationsAndForceUpdate(0.001f, cur, true);
                        }
                        return true;
                    }, 10000);

                    string filePath = Path.Combine(outputDir, string.Format("frame_{0:0000}.png", f));
                    Vec3 curCamPos = camPos;
                    Vec3 curLookAt = lookAt;
                    MatrixFrame curCamFrame = camFrame;
                    if (hasCamRail)
                    {
                        float s = progress * progress * (3f - 2f * progress);
                        curCamPos = camStartWorld + (camEndWorld - camStartWorld) * s;
                        curLookAt = lookStartWorld + (lookEndWorld - lookStartWorld) * s;
                        curCamFrame = CameraLookingAt(curCamPos, curLookAt);
                    }
                    CaptureResult cap = _captureManager.CaptureOffscreen(
                        activeScene,
                        curCamFrame,
                        curCamPos,
                        curLookAt,
                        fovDeg,
                        width,
                        height,
                        filePath,
                        true,
                        f == 0 ? firstWarmup : stepWarmup,
                        10000);
                    if (cap == null || !cap.ok)
                    {
                        return BridgeResponse.Fail("Frame " + f + " capture failed: " + (cap != null ? cap.error : "null"), "FRAME_CAPTURE_FAILED");
                    }
                    framesWritten.Add(cap.filePath);
                }

                return BridgeResponse.Success(new
                {
                    sceneName,
                    outputDir,
                    frameCount = framesWritten.Count,
                    width,
                    height,
                    anchorWorld = Vec3Dto.FromVec3(anchorWorld),
                    cameraPosition = Vec3Dto.FromVec3(camPos),
                    lookAt = Vec3Dto.FromVec3(lookAt),
                    actors = actorInfo,
                    firstFrame = framesWritten[0],
                    lastFrame = framesWritten[framesWritten.Count - 1]
                });
            }
            finally
            {
                try
                {
                    _dispatcher.Invoke(() =>
                    {
                        try { _captureManager.Release(); } catch { }
                        if (savedTod >= 0f && activeScene != null)
                        {
                            try { activeScene.TimeOfDay = savedTod; } catch { }
                        }
                        foreach (GameEntity ent in spawnedEntities)
                        {
                            try { ent?.Remove(0); } catch { }
                        }
                        return true;
                    }, 10000);
                }
                catch { }
            }
        }

        /// <summary>Read only: does each meta mesh (and its bo_ physics shape) exist, and how big is it.</summary>
        private BridgeResponse GetMeshInfo(JObject body)
        {
            var list = new List<object>();
            foreach (JToken token in (body["names"] as JArray) ?? new JArray())
            {
                string name = token.Value<string>();
                MetaMesh mesh = null;
                try { mesh = MetaMesh.GetCopy(name, false, true); } catch { }
                bool physics = false;
                try { physics = PhysicsShape.GetFromResource("bo_" + name, true) != null; } catch { }
                if (mesh == null)
                {
                    list.Add(new { name, exists = false, physics });
                    continue;
                }
                BoundingBox box = mesh.GetBoundingBox();
                list.Add(new
                {
                    name,
                    exists = true,
                    physics,
                    meshes = mesh.MeshCount,
                    min = new[] { box.min.x, box.min.y, box.min.z },
                    max = new[] { box.max.x, box.max.y, box.max.z }
                });
            }
            return BridgeResponse.Success(new { meshes = list });
        }

        private BridgeResponse ReimportAssets(JObject body)
        {
            long seqBefore = _debugManager?.CurrentSeq ?? 0;
            bool checkSceneResources = body.Value<bool?>("checkSceneResources") ?? true;
            var expectedMeshes = new List<string>();
            if (body["expectedMeshes"] is JArray arr)
            {
                foreach (JToken t in arr)
                {
                    string s = t.Value<string>();
                    if (!string.IsNullOrWhiteSpace(s)) expectedMeshes.Add(s);
                }
            }

            string triggerError = null;
            try
            {
                Utilities.CheckResourceModifications();
            }
            catch (Exception ex)
            {
                triggerError = ex.Message;
            }

            if (checkSceneResources)
            {
                Scene scene = _getActiveScene();
                if (scene != null)
                {
                    try { scene.CheckResources(true); } catch { }
                }
            }

            var meshChecks = new List<object>();
            foreach (string meshName in expectedMeshes)
            {
                bool metaLoaded = false;
                bool meshLoaded = false;
                try
                {
                    MetaMesh mm = MetaMesh.GetCopy(meshName, false, true);
                    metaLoaded = mm != null;
                }
                catch { }
                try
                {
                    Mesh m = Mesh.GetFromResource(meshName);
                    meshLoaded = m != null;
                }
                catch { }

                meshChecks.Add(new
                {
                    name = meshName,
                    loadedAsMetaMesh = metaLoaded,
                    loadedAsMesh = meshLoaded,
                    loaded = metaLoaded   // Mesh.GetFromResource returns a stand-in for names that do not exist
                });
            }

            var newLogs = _debugManager != null
                ? _debugManager.GetEntries(seqBefore, "all", null, 50)
                : new List<CapturedLogEntry>();

            return BridgeResponse.Success(new
            {
                triggeredCheckResourceModifications = triggerError == null,
                triggerError = triggerError,
                meshChecks = meshChecks,
                newManagedLogs = newLogs,
                processId = SafeUInt(() => Utilities.GetCurrentProcessID(), (uint)Process.GetCurrentProcess().Id)
            });
        }

        // =========================================================================
        // 3. Terrain Height Grid + NavMesh Live Inspect / Walkable Toggle / Path Check
        // =========================================================================

        private BridgeResponse SampleTerrainHeightGrid(JObject body)
        {
            Scene scene = _getActiveScene();
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            float minX = body.Value<float?>("minX") ?? 0f;
            float minY = body.Value<float?>("minY") ?? 0f;
            float cellSize = Math.Max(0.5f, body.Value<float?>("cellSize") ?? 2.0f);
            int cols = Math.Max(1, Math.Min(300, body.Value<int?>("cols") ?? 50));
            int rows = Math.Max(1, Math.Min(300, body.Value<int?>("rows") ?? 50));
            bool includeEntities = body.Value<bool?>("includeEntities") ?? true;

            int total = cols * rows;
            if (total > 45000)
            {
                return BridgeResponse.Fail("Grid too large (" + total + " vertices). Max 45,000 samples per call; increase cellSize or reduce bounds.", "INVALID_ARGUMENT");
            }

            float[] heights = new float[total];
            float[] slopes = new float[total];
            int idx = 0;

            for (int r = 0; r < rows; r++)
            {
                float y = minY + r * cellSize;
                for (int c = 0; c < cols; c++)
                {
                    float x = minX + c * cellSize;
                    float h = 0f;
                    Vec3 normal = Vec3.Up;

                    try
                    {
                        scene.GetTerrainHeightAndNormal(new Vec2(x, y), out h, out normal);
                    }
                    catch
                    {
                        try { h = scene.GetTerrainHeight(new Vec2(x, y), true); } catch { h = 0f; }
                    }

                    if (includeEntities)
                    {
                        try
                        {
                            float gh = scene.GetGroundHeightAtPosition(
                                new Vec3(x, y, h + 200f, -1f),
                                out Vec3 gNorm,
                                BodyFlags.CommonCollisionExcludeFlags
                            );
                            if (!float.IsNaN(gh) && !float.IsInfinity(gh) && gh > -500f && gh < 5000f)
                            {
                                h = gh;
                                if (gNorm.LengthSquared > 0.001f) normal = gNorm;
                            }
                        }
                        catch { }
                    }

                    float nz = Math.Max(-1f, Math.Min(1f, normal.z / Math.Max(1e-5f, normal.Length)));
                    float slopeDeg = (float)(Math.Acos(nz) * Rad2Deg);

                    heights[idx] = (float)Math.Round(h, 4);
                    slopes[idx] = (float)Math.Round(slopeDeg, 2);
                    idx++;
                }
            }

            return BridgeResponse.Success(new
            {
                sceneName = scene.GetName(),
                minX = minX,
                minY = minY,
                cellSize = cellSize,
                cols = cols,
                rows = rows,
                heights = heights,
                slopes = slopes
            });
        }

        private BridgeResponse GetNavMeshInfo()
        {
            Scene scene = _getActiveScene();
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            int faceCount = scene.GetNavMeshFaceCount();
            uint crc = 0;
            try { crc = scene.GetNavigationMeshCRC(); } catch { }

            var groupCounts = new Dictionary<int, int>();
            var islandCounts = new Dictionary<int, int>();

            if (faceCount > 0)
            {
                PathFaceRecord[] records = new PathFaceRecord[faceCount];
                scene.GetAllNavmeshFaceRecords(records);
                for (int i = 0; i < records.Length; i++)
                {
                    int fg = records[i].FaceGroupIndex;
                    int isl = records[i].FaceIslandIndex;
                    groupCounts[fg] = groupCounts.TryGetValue(fg, out int gc) ? gc + 1 : 1;
                    islandCounts[isl] = islandCounts.TryGetValue(isl, out int ic) ? ic + 1 : 1;
                }
            }

            return BridgeResponse.Success(new
            {
                sceneName = scene.GetName(),
                modulePath = scene.GetModulePath(),
                faceCount = faceCount,
                crc = crc,
                faceGroupCounts = groupCounts,
                islandCount = islandCounts.Count,
                topIslands = islandCounts.OrderByDescending(kv => kv.Value).Take(15).Select(kv => new { islandId = kv.Key, faces = kv.Value })
            });
        }

        private BridgeResponse SetNavMeshWalkable(JObject body)
        {
            Scene scene = _getActiveScene();
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            bool walkable = body.Value<bool?>("walkable") ?? true;
            int updatedCount = 0;

            int? faceGroupId = body.Value<int?>("faceGroupId");
            if (faceGroupId.HasValue)
            {
                updatedCount += scene.SetAbilityOfFacesWithId(faceGroupId.Value, walkable);
            }

            if (body["faceIndices"] is JArray idxArr)
            {
                int n = idxArr.Count;
                for (int i = 0; i < n; i++)
                {
                    int faceIdx = idxArr[i].Value<int>();
                    bool updateIslands = (i == n - 1);
                    if (scene.SetAbilityOfFaceWithIndex(faceIdx, walkable, updateIslands))
                    {
                        updatedCount++;
                    }
                }
            }

            if (body["zones"] is JArray zonesArr && zonesArr.Count > 0)
            {
                int faceCount = scene.GetNavMeshFaceCount();
                var matchedIndices = new List<int>();
                for (int i = 0; i < faceCount; i++)
                {
                    Vec3 center = Vec3.Zero;
                    scene.GetNavMeshCenterPosition(i, ref center);
                    if (PointMatchesAnyZone(center.x, center.y, zonesArr))
                    {
                        matchedIndices.Add(i);
                    }
                }
                for (int k = 0; k < matchedIndices.Count; k++)
                {
                    bool updateIslands = (k == matchedIndices.Count - 1);
                    if (scene.SetAbilityOfFaceWithIndex(matchedIndices[k], walkable, updateIslands))
                    {
                        updatedCount++;
                    }
                }
            }

            return BridgeResponse.Success(new
            {
                sceneName = scene.GetName(),
                walkable = walkable,
                updatedFaceCount = updatedCount,
                totalFaceCount = scene.GetNavMeshFaceCount()
            });
        }

        private BridgeResponse CheckNavMeshPath(JObject body)
        {
            Scene scene = _getActiveScene();
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            float agentRadius = Math.Max(0.1f, body.Value<float?>("agentRadius") ?? 0.4f);

            if (body["pairs"] is JArray pairsArr && pairsArr.Count > 0)
            {
                var results = new List<object>();
                foreach (JToken token in pairsArr)
                {
                    if (token is JObject pObj)
                    {
                        results.Add(EvaluateSinglePath(
                            scene,
                            pObj.Value<string>("name"),
                            pObj["from"] as JObject,
                            pObj["to"] as JObject,
                            agentRadius
                        ));
                    }
                }
                return BridgeResponse.Success(new
                {
                    sceneName = scene.GetName(),
                    navMeshFaceCount = scene.GetNavMeshFaceCount(),
                    agentRadius = agentRadius,
                    results = results
                });
            }

            return BridgeResponse.Success(EvaluateSinglePath(
                scene,
                body.Value<string>("name"),
                body["from"] as JObject,
                body["to"] as JObject,
                agentRadius
            ));
        }

        private static object EvaluateSinglePath(Scene scene, string label, JObject fromObj, JObject toObj, float agentRadius)
        {
            if (fromObj == null || toObj == null)
            {
                return new { name = label, reachable = false, reason = "Both 'from' and 'to' coordinates are required." };
            }

            Vec3 fromPos = ResolvePointWithHeight(scene, fromObj);
            Vec3 toPos = ResolvePointWithHeight(scene, toObj);
            float straightDist = (toPos - fromPos).Length;

            PathFaceRecord fromFace = PathFaceRecord.NullFaceRecord;
            PathFaceRecord toFace = PathFaceRecord.NullFaceRecord;
            scene.GetNavMeshFaceIndex(ref fromFace, fromPos, true);
            if (!fromFace.IsValid())
            {
                scene.GetNavMeshFaceIndex(ref fromFace, fromPos.AsVec2, true, true, true);
            }

            scene.GetNavMeshFaceIndex(ref toFace, toPos, true);
            if (!toFace.IsValid())
            {
                scene.GetNavMeshFaceIndex(ref toFace, toPos.AsVec2, true, true, true);
            }

            if (!fromFace.IsValid() || !toFace.IsValid())
            {
                return new
                {
                    name = label,
                    reachable = false,
                    straightLineDistance = Math.Round(straightDist, 3),
                    from = Vec3Dto.FromVec3(fromPos),
                    to = Vec3Dto.FromVec3(toPos),
                    fromOnNavMesh = fromFace.IsValid(),
                    toOnNavMesh = toFace.IsValid(),
                    reason = !fromFace.IsValid() && !toFace.IsValid()
                        ? "起点和终点均不在有效可通行寻路网格上。"
                        : !fromFace.IsValid()
                            ? "起点不在有效可通行寻路网格上（被标记为不能走或超出网格范围）。"
                            : "终点不在有效可通行寻路网格上（被标记为不能走或超出网格范围）。"
                };
            }

            WorldPosition wpFrom = new WorldPosition(scene, fromPos);
            WorldPosition wpTo = new WorldPosition(scene, toPos);

            bool existsPos = false;
            bool existsFaces = false;
            try { existsPos = scene.DoesPathExistBetweenPositions(wpFrom, wpTo); } catch { }
            try { existsFaces = scene.DoesPathExistBetweenFaces(fromFace.FaceIndex, toFace.FaceIndex, false); } catch { }

            float pathDist = -1f;
            bool hasDist = false;
            try { hasDist = scene.GetPathDistanceBetweenPositions(ref wpFrom, ref wpTo, agentRadius, out pathDist); } catch { }

            var waypoints = new List<object>();
            bool hasPath = false;
            try
            {
                var navPath = new NavigationPath();
                hasPath = scene.GetPathBetweenAIFaces(
                    fromFace.FaceIndex,
                    toFace.FaceIndex,
                    fromPos.AsVec2,
                    toPos.AsVec2,
                    agentRadius,
                    navPath,
                    null,
                    1.0f
                );
                if (hasPath && navPath.Size > 0)
                {
                    for (int i = 0; i < navPath.Size; i++)
                    {
                        Vec2 pt = navPath.PathPoints[i];
                        waypoints.Add(new { x = Math.Round(pt.x, 3), y = Math.Round(pt.y, 3) });
                    }
                }
            }
            catch { }

            bool reachable = existsPos || existsFaces || hasPath;
            return new
            {
                name = label,
                reachable = reachable,
                source = "bannerlord_live_engine",
                from = Vec3Dto.FromVec3(fromPos),
                to = Vec3Dto.FromVec3(toPos),
                startFace = new { index = fromFace.FaceIndex, groupId = fromFace.FaceGroupIndex, islandId = fromFace.FaceIslandIndex },
                endFace = new { index = toFace.FaceIndex, groupId = toFace.FaceGroupIndex, islandId = toFace.FaceIslandIndex },
                sameIsland = fromFace.FaceIslandIndex == toFace.FaceIslandIndex,
                straightLineDistance = Math.Round(straightDist, 3),
                pathDistance = hasDist ? (double?)Math.Round(pathDist, 3) : null,
                waypointCount = waypoints.Count,
                waypoints = waypoints,
                reason = reachable
                    ? "两点在寻路网格上连通。"
                    : "两点分别位于不同的不连通区域（或中间路径被禁止通行）。"
            };
        }

        private BridgeResponse ClearNavMesh()
        {
            Scene scene = _getActiveScene();
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            scene.ClearNavMesh();
            return BridgeResponse.Success(new
            {
                cleared = true,
                sceneName = scene.GetName(),
                remainingFaceCount = scene.GetNavMeshFaceCount()
            });
        }

        // =========================================================================
        // 4. Camera Jump & Screenshot (Background Offscreen / Viewport / Topdown)
        // =========================================================================

        private BridgeResponse CaptureCameraScreenshot(JObject body)
        {
            string mode = (body.Value<string>("mode") ?? "offscreen").ToLowerInvariant();
            string outputPath = body.Value<string>("outputPath");
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                string dir = Path.Combine(Path.GetTempPath(), "bannerlord-editor-mcp", "screenshots");
                Directory.CreateDirectory(dir);
                outputPath = Path.Combine(dir, "shot_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png");
            }
            outputPath = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath));

            int width = Math.Max(128, Math.Min(3840, body.Value<int?>("width") ?? 1280));
            int height = Math.Max(128, Math.Min(2160, body.Value<int?>("height") ?? 720));
            float fov = Math.Max(15f, Math.Min(130f, body.Value<float?>("fov") ?? 65f));

            // Resolve camera frame & scene on main thread
            var prep = _dispatcher.Invoke(() =>
            {
                Scene scene = _getActiveScene();
                if (scene == null) return null;

                Vec3 camPos;
                Vec3 lookAt;
                MatrixFrame camFrame;

                if (body["position"] is JObject posObj)
                {
                    camPos = ResolvePointWithHeight(scene, posObj);
                }
                else
                {
                    camPos = scene.LastFinalRenderCameraPosition;
                }

                if (body["lookAt"] is JObject lookObj)
                {
                    lookAt = ResolvePointWithHeight(scene, lookObj);
                    camFrame = CameraLookingAt(camPos, lookAt);
                }
                else if (body["elevationDegrees"] != null || body["bearingDegrees"] != null)
                {
                    float elev = (body.Value<float?>("elevationDegrees") ?? -25f) * Deg2Rad;
                    float bear = (body.Value<float?>("bearingDegrees") ?? 0f) * Deg2Rad;
                    camFrame = Camera.ConstructCameraFromPositionElevationBearing(camPos, elev, bear);
                    lookAt = camPos - camFrame.rotation.u * 10f;
                }
                else if (!string.IsNullOrWhiteSpace(body.Value<string>("targetEntityName")))
                {
                    string entName = body.Value<string>("targetEntityName");
                    GameEntity ent = scene.FindEntityWithName(entName);
                    if (ent != null)
                    {
                        lookAt = ent.GlobalPosition;
                        if (body["position"] == null)
                        {
                            float dist = body.Value<float?>("distance") ?? 18f;
                            float hOff = body.Value<float?>("heightOffset") ?? 10f;
                            camPos = new Vec3(lookAt.x - dist, lookAt.y - dist, lookAt.z + hOff, -1f);
                        }
                        camFrame = CameraLookingAt(camPos, lookAt);
                    }
                    else
                    {
                        lookAt = new Vec3(camPos.x, camPos.y + 10f, camPos.z - 5f, -1f);
                        camFrame = CameraLookingAt(camPos, lookAt);
                    }
                }
                else
                {
                    camFrame = scene.LastFinalRenderCameraFrame;
                    camPos = camFrame.origin;
                    lookAt = camPos - camFrame.rotation.u * 10f;
                }

                if (mode == "topdown")
                {
                    string res = Utilities.TakeSSFromTop(outputPath);
                    return new
                    {
                        Scene = scene,
                        CamFrame = camFrame,
                        CamPos = camPos,
                        LookAt = lookAt,
                        ImmediateResult = new CaptureResult
                        {
                            ok = true,
                            mode = "topdown",
                            filePath = File.Exists(outputPath) ? outputPath : (res ?? outputPath),
                            width = width,
                            height = height,
                            fileSizeBytes = File.Exists(outputPath) ? new FileInfo(outputPath).Length : 0,
                            cameraPosition = Vec3Dto.FromVec3(camPos),
                            lookAt = Vec3Dto.FromVec3(lookAt)
                        }
                    };
                }

                if (mode == "viewport")
                {
                    MBEditor.ZoomToPosition(lookAt);
                    return new
                    {
                        Scene = scene,
                        CamFrame = camFrame,
                        CamPos = camPos,
                        LookAt = lookAt,
                        ImmediateResult = (CaptureResult)null
                    };
                }

                return new
                {
                    Scene = scene,
                    CamFrame = camFrame,
                    CamPos = camPos,
                    LookAt = lookAt,
                    ImmediateResult = (CaptureResult)null
                };
            });

            if (prep == null)
            {
                return BridgeResponse.Fail("No active scene is currently open for screenshot capture.", "NO_ACTIVE_SCENE");
            }

            if (prep.ImmediateResult != null)
            {
                return BridgeResponse.Success(prep.ImmediateResult);
            }

            if (mode == "viewport")
            {
                // Wait 200ms for viewport camera jump to render, then take screenshot via engine
                Thread.Sleep(250);
                _dispatcher.Invoke(() =>
                {
                    Utilities.TakeScreenshotAsPng(outputPath);
                    return true;
                });

                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 4000 && !File.Exists(outputPath))
                {
                    Thread.Sleep(100);
                }

                long fSize = File.Exists(outputPath) ? new FileInfo(outputPath).Length : 0;
                return BridgeResponse.Success(new CaptureResult
                {
                    ok = fSize > 0,
                    mode = "viewport",
                    filePath = outputPath,
                    width = width,
                    height = height,
                    fileSizeBytes = fSize,
                    cameraPosition = Vec3Dto.FromVec3(prep.CamPos),
                    lookAt = Vec3Dto.FromVec3(prep.LookAt),
                    error = fSize > 0 ? null : "TakeScreenshotAsPng did not create file within 4000ms."
                });
            }

            // Default: background offscreen SceneView render!
            CaptureResult result = _captureManager.CaptureOffscreen(
                prep.Scene,
                prep.CamFrame,
                prep.CamPos,
                prep.LookAt,
                fov,
                width,
                height,
                outputPath,
                body.Value<bool?>("postfx") ?? true,
                body.Value<int?>("warmupFrames") ?? 45
            );

            if (!result.ok)
            {
                return BridgeResponse.Fail(result.error ?? "Offscreen capture failed.", "CAPTURE_FAILED");
            }

            return BridgeResponse.Success(result);
        }

        // =========================================================================
        // 5. Read Editor Errors / Warnings / Scene Problem Check / Engine Console
        // =========================================================================

        private BridgeResponse GetEditorErrors(JObject body)
        {
            long afterSeq = body.Value<long?>("afterSeq") ?? 0;
            string severity = body.Value<string>("severity") ?? "all";
            string keyword = body.Value<string>("keyword");
            int limit = Math.Max(1, Math.Min(500, body.Value<int?>("limit") ?? 100));
            bool clear = body.Value<bool?>("clearBuffer") ?? false;

            var managedEntries = _debugManager != null
                ? _debugManager.GetEntries(afterSeq, severity, keyword, limit)
                : new List<CapturedLogEntry>();

            long latestSeq = _debugManager?.CurrentSeq ?? 0;
            if (clear)
            {
                _debugManager?.Clear();
            }

            uint pid = SafeUInt(() => Utilities.GetCurrentProcessID(), (uint)Process.GetCurrentProcess().Id);
            string logsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Mount and Blade II Bannerlord",
                "logs"
            );

            return BridgeResponse.Success(new
            {
                processId = pid,
                uniqueWarningCount = SafeInt(() => Utilities.GetUniqueWarningCount(), -1),
                uniqueAssertCount = SafeInt(() => Utilities.GetUniqueAssertCount(), -1),
                latestSeq = latestSeq,
                managedEntries = managedEntries,
                rglLogPath = Path.Combine(logsDir, "rgl_log_" + pid + ".txt"),
                rglErrorsLogPath = Path.Combine(logsDir, "rgl_log_errors_" + pid + ".txt"),
                watchdogLogPath = Path.Combine(logsDir, "watchdog_log_" + pid + ".txt")
            });
        }

        private BridgeResponse CheckSceneProblems(JObject body)
        {
            Scene scene = _getActiveScene();
            if (scene == null)
                return BridgeResponse.Fail("No active scene is currently open.", "NO_ACTIVE_SCENE");

            long seqBefore = _debugManager?.CurrentSeq ?? 0;
            string sceneName = scene.GetName();
            bool checkInvisible = body.Value<bool?>("checkInvisibleEntities") ?? true;

            string checkResourcesErr = null;
            string checkProblemsErr = null;

            try { scene.CheckResources(checkInvisible); }
            catch (Exception ex) { checkResourcesErr = ex.Message; }

            try { Utilities.CheckSceneForProblems(sceneName); }
            catch (Exception ex) { checkProblemsErr = ex.Message; }

            var newManagedLogs = _debugManager != null
                ? _debugManager.GetEntries(seqBefore, "all", null, 200)
                : new List<CapturedLogEntry>();

            return BridgeResponse.Success(new
            {
                sceneName = sceneName,
                uniqueWarningCount = SafeInt(() => Utilities.GetUniqueWarningCount(), -1),
                uniqueAssertCount = SafeInt(() => Utilities.GetUniqueAssertCount(), -1),
                checkResourcesError = checkResourcesErr,
                checkProblemsError = checkProblemsErr,
                newManagedLogs = newManagedLogs,
                processId = SafeUInt(() => Utilities.GetCurrentProcessID(), (uint)Process.GetCurrentProcess().Id)
            });
        }

        private BridgeResponse RunConsoleCommand(JObject body)
        {
            string command = body.Value<string>("command");
            string listPrefix = body.Value<string>("listPrefix");

            if (listPrefix != null)
            {
                var commands = new List<string>();
                for (int i = 0; i < 200; i++)
                {
                    string c = null;
                    try { c = Utilities.GetPossibleCommandLineStartingWith(listPrefix, i); } catch { break; }
                    if (string.IsNullOrWhiteSpace(c)) break;
                    if (!commands.Contains(c)) commands.Add(c);
                }
                return BridgeResponse.Success(new { prefix = listPrefix, commands = commands });
            }

            if (string.IsNullOrWhiteSpace(command))
            {
                return BridgeResponse.Fail("Provide 'command' to execute or 'listPrefix' to search commands.", "INVALID_ARGUMENT");
            }

            string output = Utilities.ExecuteCommandLineCommand(command);
            return BridgeResponse.Success(new { command = command, output = output ?? "" });
        }

        // =========================================================================
        // Helpers
        // =========================================================================

        private static Vec3 ResolvePointWithHeight(Scene scene, JObject obj)
        {
            float x = obj.Value<float?>("x") ?? 0f;
            float y = obj.Value<float?>("y") ?? 0f;
            float? zOpt = obj.Value<float?>("z");
            float z;
            if (zOpt.HasValue)
            {
                z = zOpt.Value;
            }
            else
            {
                try
                {
                    z = scene.GetGroundHeightAtPosition(new Vec3(x, y, 500f, -1f), BodyFlags.CommonCollisionExcludeFlags);
                }
                catch
                {
                    try { z = scene.GetTerrainHeight(new Vec2(x, y), true); } catch { z = 0f; }
                }
            }
            return new Vec3(x, y, z, -1f);
        }

        private static bool PointMatchesAnyZone(float x, float y, JArray zones)
        {
            foreach (JToken token in zones)
            {
                if (!(token is JObject z)) continue;
                string type = (z.Value<string>("type") ?? "rect").ToLowerInvariant();
                if (type == "rect")
                {
                    float minX = z.Value<float?>("minX") ?? float.MinValue;
                    float maxX = z.Value<float?>("maxX") ?? float.MaxValue;
                    float minY = z.Value<float?>("minY") ?? float.MinValue;
                    float maxY = z.Value<float?>("maxY") ?? float.MaxValue;
                    if (x >= minX && x <= maxX && y >= minY && y <= maxY) return true;
                }
                else if (type == "circle")
                {
                    float cx = z.Value<float?>("x") ?? 0f;
                    float cy = z.Value<float?>("y") ?? 0f;
                    float r = z.Value<float?>("radius") ?? 0f;
                    float dx = x - cx, dy = y - cy;
                    if (dx * dx + dy * dy <= r * r) return true;
                }
                else if (type == "polygon" && z["points"] is JArray pts && pts.Count >= 3)
                {
                    if (PointInPolygon(x, y, pts)) return true;
                }
            }
            return false;
        }

        private static bool PointInPolygon(float x, float y, JArray pts)
        {
            bool inside = false;
            int n = pts.Count;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                GetPt(pts[i], out float xi, out float yi);
                GetPt(pts[j], out float xj, out float yj);
                bool intersect = ((yi > y) != (yj > y)) && (x < (xj - xi) * (y - yi) / ((yj - yi) + 1e-9f) + xi);
                if (intersect) inside = !inside;
            }
            return inside;
        }

        private static void GetPt(JToken tok, out float x, out float y)
        {
            if (tok is JArray arr && arr.Count >= 2)
            {
                x = arr[0].Value<float>();
                y = arr[1].Value<float>();
            }
            else if (tok is JObject obj)
            {
                x = obj.Value<float?>("x") ?? 0f;
                y = obj.Value<float?>("y") ?? 0f;
            }
            else
            {
                x = 0f; y = 0f;
            }
        }

        private static string ExtractModuleIdFromPath(string modulePath)
        {
            if (string.IsNullOrWhiteSpace(modulePath)) return null;
            string norm = modulePath.Replace('\\', '/');
            int idx = norm.IndexOf("Modules/", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            string rest = norm.Substring(idx + "Modules/".Length);
            int slash = rest.IndexOf('/');
            return slash > 0 ? rest.Substring(0, slash) : rest;
        }

        private static int SafeInt(Func<int> fn, int fallback)
        {
            try { return fn(); } catch { return fallback; }
        }

        private static uint SafeUInt(Func<uint> fn, uint fallback)
        {
            try { return fn(); } catch { return fallback; }
        }
    }
}
