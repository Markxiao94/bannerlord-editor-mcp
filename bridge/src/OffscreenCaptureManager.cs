using System;
using System.Collections.Concurrent;
using System.IO;
using Path = System.IO.Path;
using System.Threading;
using TaleWorlds.Engine;
using TaleWorlds.Library;

namespace BannerlordEditorBridge
{
    public sealed class CaptureResult
    {
        public bool ok { get; set; }
        public string mode { get; set; }
        public string filePath { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public long fileSizeBytes { get; set; }
        public Vec3Dto cameraPosition { get; set; }
        public Vec3Dto lookAt { get; set; }
        public string error { get; set; }
    }

    /// <summary>
    /// Renders custom camera viewpoints of the active Scene to an offscreen GPU render target
    /// and saves PNG to disk across engine ticks without stealing focus or occupying the user's screen.
    /// </summary>
    public sealed class OffscreenCaptureManager
    {
        private sealed class PendingJob
        {
            public Scene Scene;
            public bool Postfx;
            public int WarmupFrames;
            public MatrixFrame CameraFrame;
            public Vec3 CameraPos;
            public Vec3 LookAt;
            public float FovDegrees;
            public int Width;
            public int Height;
            public string OutputDir;
            public string BaseName;
            public string ExpectedPath;

            public Texture RenderTarget;
            public int TicksElapsed;
            public bool FallbackSaved;
            public CaptureResult Result;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private readonly ConcurrentQueue<PendingJob> _incoming = new ConcurrentQueue<PendingJob>();
        private PendingJob _active;
        private SceneView _view;
        private UIntPtr _viewScene;
        private Camera _camera;
        private Texture _target;
        private int _targetWidth, _targetHeight;
        private int _idleTicks;
        private const int IdleTicksBeforeRelease = 120;
        private readonly Action<string> _log;

        public OffscreenCaptureManager(Action<string> log)
        {
            _log = log ?? (_ => { });
        }

        public CaptureResult CaptureOffscreen(
            Scene scene,
            MatrixFrame cameraFrame,
            Vec3 cameraPos,
            Vec3 lookAt,
            float fovDegrees,
            int width,
            int height,
            string outputFilePath,
            bool postfx = true,
            int warmupFrames = 45,
            int timeoutMs = 10000)
        {
            string fullPath = Path.GetFullPath(outputFilePath);
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            if (File.Exists(fullPath))
            {
                try { File.Delete(fullPath); } catch { }
            }

            string baseName = Path.GetFileNameWithoutExtension(fullPath);
            string dirWithSlash = dir.EndsWith("\\") || dir.EndsWith("/") ? dir : dir + Path.DirectorySeparatorChar;

            var job = new PendingJob
            {
                Scene = scene,
                CameraFrame = cameraFrame,
                CameraPos = cameraPos,
                LookAt = lookAt,
                FovDegrees = fovDegrees,
                Width = Math.Max(128, Math.Min(3840, width)),
                Height = Math.Max(128, Math.Min(2160, height)),
                OutputDir = dirWithSlash,
                BaseName = baseName,
                Postfx = postfx,
                WarmupFrames = Math.Max(2, Math.Min(240, warmupFrames)),
                ExpectedPath = Path.Combine(dir, baseName + ".png")
            };

            _incoming.Enqueue(job);

            if (!job.Done.Wait(timeoutMs))
            {
                return new CaptureResult
                {
                    ok = false,
                    mode = "offscreen",
                    filePath = job.ExpectedPath,
                    error = "Timed out waiting for offscreen GPU render capture (" + timeoutMs + "ms)."
                };
            }

            return job.Result;
        }

        /// <summary>Forget the view before the editor replaces its scene. Main thread only.</summary>
        public void Release()
        {
            try { _view?.SetEnable(false); } catch { }
            _view = null;
            _camera = null;
            _viewScene = UIntPtr.Zero;
            // A kept target would hand the last picture of the previous scene to the next capture.
            try { _target?.ReleaseAfterNumberOfFrames(10); } catch { }
            _target = null;
        }

        public void Tick()
        {
            if (_active == null)
            {
                if (!_incoming.TryDequeue(out PendingJob next))
                {
                    // Let go of the editor's scene once a series of captures is over, so nothing holds it when the editor closes.
                    if (_view != null && ++_idleTicks > IdleTicksBeforeRelease) Release();
                    return;
                }
                _idleTicks = 0;
                _active = next;
                StartJob(_active);
                return;
            }

            _active.TicksElapsed++;
            string expected = _active.ExpectedPath;

            // Saving the very first frame gives a pure white picture (exposure has not adapted), so render for a while first.
            if (_active.TicksElapsed < _active.WarmupFrames) return;
            if (_active.FallbackSaved && TryCheckFileReady(expected, out long size))
            {
                CompleteJob(_active, true, expected, size, null);
                _active = null;
                return;
            }

            if (!_active.FallbackSaved && _active.RenderTarget != null)
            {
                _active.FallbackSaved = true;
                try
                {
                    _active.RenderTarget.SaveToFile(expected, false);
                }
                catch (Exception ex)
                {
                    _log("Offscreen RenderTarget.SaveToFile warning: " + ex.Message);
                }
            }

            // Give a few more frames for async disk flush before timing out
            if (_active.TicksElapsed >= _active.WarmupFrames + 60)
            {
                if (TryCheckFileReady(expected, out long finalSize))
                {
                    CompleteJob(_active, true, expected, finalSize, null);
                }
                else
                {
                    CompleteJob(
                        _active,
                        false,
                        expected,
                        0,
                        "Offscreen render completed " + _active.TicksElapsed + " ticks without writing PNG. Try mode='viewport' or mode='topdown' as fallback."
                    );
                }
                _active = null;
            }
        }

        private void StartJob(PendingJob job)
        {
            try
            {
                // One view, camera and target are kept and reused. The view shares the scene with the editor, so it must
                // never be cleared: SceneView.ClearAll() empties the scene itself (white pictures, then a crash on exit).
                if (_view == null || _viewScene != job.Scene.Pointer)
                {
                    Release();
                    _view = SceneView.CreateSceneView();
                    _view.SetScene(job.Scene);
                    _view.SetAutoDepthTargetCreation(true);
                    _view.SetSceneUsesSkybox(true);
                    _view.SetSceneUsesShadows(true);
                    try { _view.SetAcceptGlobalDebugRenderObjects(false); } catch { }
                    _view.SetDoQuickExposure(true);
                    _view.SetPointlightResolutionMultiplier(1f);
                    _view.SetShadowmapResolutionMultiplier(1f);
                    _view.SetClearColor(0xFF202530);
                    _viewScene = job.Scene.Pointer;
                }
                if (_camera == null) _camera = Camera.CreateCamera();
                if (_target == null || _targetWidth != job.Width || _targetHeight != job.Height)
                {
                    Texture old = _target;
                    _target = Texture.CreateRenderTarget("mcp_offscreen_" + DateTime.UtcNow.Ticks, job.Width, job.Height, false, false, false, false);
                    _targetWidth = job.Width;
                    _targetHeight = job.Height;
                    _view.SetRenderTarget(_target);
                    old?.ReleaseAfterNumberOfFrames(10);
                }
                else
                {
                    _view.SetRenderTarget(_target);
                }
                _camera.SetFovVertical(job.FovDegrees * 0.0174532925f, (float)job.Width / job.Height, 0.1f, 5000f);
                _camera.Frame = job.CameraFrame;
                _view.SetCamera(_camera);
                _view.SetRenderWithPostfx(job.Postfx);
                _view.SetEnable(true);
                job.RenderTarget = _target;
            }
            catch (Exception ex)
            {
                CompleteJob(job, false, job.ExpectedPath, 0, "Failed to initialize offscreen SceneView: " + ex.Message);
                _active = null;
            }
        }

        private static bool TryCheckFileReady(string path, out long size)
        {
            size = 0;
            try
            {
                if (!File.Exists(path)) return false;
                var info = new FileInfo(path);
                if (info.Length <= 0) return false;
                // Ensure file is not still locked for writing
                using (var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    size = fs.Length;
                    return size > 0;
                }
            }
            catch
            {
                return false;
            }
        }

        private void CompleteJob(PendingJob job, bool ok, string path, long size, string error)
        {
            try { _view?.SetEnable(false); } catch { }

            job.Result = new CaptureResult
            {
                ok = ok,
                mode = "offscreen",
                filePath = path,
                width = job.Width,
                height = job.Height,
                fileSizeBytes = size,
                cameraPosition = Vec3Dto.FromVec3(job.CameraPos),
                lookAt = Vec3Dto.FromVec3(job.LookAt),
                error = error
            };
            job.Done.Set();
        }
    }
}
