using System;
using System.IO;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordEditorBridge
{
    public class SubModule : MBSubModuleBase
    {
        public const int DefaultPort = 18480;

        private MainThreadDispatcher _dispatcher;
        private OffscreenCaptureManager _captureManager;
        private CapturingDebugManager _debugManager;
        private IDebugManager _originalDebugManager;
        private SceneBridgeHandlers _handlers;
        private BridgeHttpServer _server;
        private string _logPath;

        protected override void OnSubModuleLoad()
        {
            base.OnSubModuleLoad();

            _logPath = Path.Combine(Path.GetTempPath(), "BannerlordEditorBridge.log");
            Log("OnSubModuleLoad starting...");

            int port = DefaultPort;
            string portEnv = Environment.GetEnvironmentVariable("BANNERLORD_BRIDGE_PORT");
            if (!string.IsNullOrWhiteSpace(portEnv) && int.TryParse(portEnv, out int parsed) && parsed > 1024 && parsed < 65535)
            {
                port = parsed;
            }

            try
            {
                // Wrap DebugManager transparently so managed editor warnings/errors are captured live
                try
                {
                    _originalDebugManager = Debug.DebugManager;
                    if (!(_originalDebugManager is CapturingDebugManager))
                    {
                        _debugManager = new CapturingDebugManager(_originalDebugManager, 500);
                        Debug.DebugManager = _debugManager;
                    }
                    else
                    {
                        _debugManager = (CapturingDebugManager)_originalDebugManager;
                    }
                }
                catch (Exception dbgEx)
                {
                    Log("CapturingDebugManager wrap warning: " + dbgEx.Message);
                }

                _dispatcher = new MainThreadDispatcher();
                _captureManager = new OffscreenCaptureManager(Log);
                _handlers = new SceneBridgeHandlers(_dispatcher, _captureManager, _debugManager, Log);
                _server = new BridgeHttpServer(port, _handlers.Handle, Log);
                _server.Start();
                Log("BannerlordEditorBridge v1.1.1 initialized successfully on port " + port);
            }
            catch (Exception ex)
            {
                Log("Failed to start BannerlordEditorBridge: " + ex);
            }
        }

        protected override void OnApplicationTick(float dt)
        {
            base.OnApplicationTick(dt);
            if (_dispatcher != null && _dispatcher.IsDraining) return;
            _dispatcher?.Drain(32);
            _captureManager?.Tick();
        }

        protected override void OnSubModuleUnloaded()
        {
            Log("OnSubModuleUnloaded stopping bridge...");
            try
            {
                if (_originalDebugManager != null && Debug.DebugManager == _debugManager)
                {
                    Debug.DebugManager = _originalDebugManager;
                }
            }
            catch { }
            try { _dispatcher?.Shutdown(); } catch { }
            try { _server?.Dispose(); } catch { }
            _server = null;
            _dispatcher = null;
            _captureManager = null;
            base.OnSubModuleUnloaded();
        }

        private void Log(string message)
        {
            try
            {
                string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + message + Environment.NewLine;
                File.AppendAllText(_logPath, line);
            }
            catch { }
        }
    }
}
