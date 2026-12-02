// CustosBridgeEditorBootstrap.cs — Editor 起動 ([InitializeOnLoad] + メニュートグル)
//
// 設計 (spec/unity-bridge.md §4.2):
//   - [InitializeOnLoad] で設定ファイルがあり enabled == true なら自動起動
//   - メニュー LUDIARS/Custos Bridge/Enabled でいつでも ON/OFF
//   - AssemblyReloadEvents.beforeAssemblyReload と EditorApplication.quitting で停止
//   - PlayMode 遷移 (playModeStateChanged) で listener は維持、provider だけ切替
//   - Editor 内では Runtime bootstrap (CustosBridgeRuntime) は動かない (二重 bind 防止)
//   - Asset Import Worker (別プロセスの Editor) では何もしない (本体 Editor の port を奪わない)
using UnityEngine;
using UnityEditor;
using System;
using Ludiars.Custos.Bridge;
using Ludiars.Custos.Bridge.Capture;

namespace Ludiars.Custos.Bridge.Editor
{
    /// <summary>
    /// Unity Editor における Custos Bridge の lifecycle 管理。
    /// </summary>
    [InitializeOnLoad]
    public static class CustosBridgeEditorBootstrap
    {
        private const string PrefsKey = "Ludiars.CustosBridge.Enabled";

        private static BridgeServer  _server;
        private static FrameStreamer _streamer;
        private static GameObject    _hostGo;
        private static VideoEncoding.H264StreamEncoder _h264Encoder;
        private static H264Streamer  _h264;
        private static AudioStreamer _audio;
        private static BridgeStartRetry _startRetry;
        private static string _lastStartError;

        // ── 静的コンストラクタ ────────────────────────────

        static CustosBridgeEditorBootstrap()
        {
            // Asset Import Worker も Editor の domain を読み込むので [InitializeOnLoad] が走る。
            // ここで listener を開くと、本体 Editor が domain reload で port を手放した隙に worker が
            // port を握り、本体は開けなくなる。worker は EditorApplication.update を回さないので、
            // 外からの要求はすべて "main thread timeout" で返り、Play を止められなくなる (§4.2)。
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;

            // /editor/log と /editor/compile-status はブリッジ停止中の出来事も返すので、常に記録する。
            Control.EditorLogBuffer.Install();
            Control.CompileStatusTracker.Install();

            // 設定ファイルが enabled なら起動する。メニューで明示的に OFF にした Editor だけは起動しない。
            var cfg = BridgeConfig.Load();

            if (cfg != null && cfg.Enabled && IsEditorToggleOn())
            {
                StartBridge(cfg);
            }
            else if (cfg != null && cfg.Enabled)
            {
                Debug.Log("[CustosBridge] Config enabled=true but the Editor toggle was turned OFF. " +
                    "Use menu LUDIARS/Custos Bridge/Enabled to enable.");
            }

            // hook 登録 (毎回登録)
            EditorApplication.update               += OnEditorUpdate;
            EditorApplication.quitting             += StopBridge;
            AssemblyReloadEvents.beforeAssemblyReload += StopBridge;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        // ── メニュートグル ────────────────────────────────

        /// <summary>
        /// Editor 側のトグル。一度もメニューを触っていなければ ON (設定ファイルの enabled に従う)。
        /// プロジェクト側にスクリプトを足さなくても、custos_bridge.json を置くだけで起動する。
        /// </summary>
        private static bool IsEditorToggleOn() => EditorPrefs.GetBool(PrefsKey, true);

        [MenuItem("LUDIARS/Custos Bridge/Enabled", false, 1)]
        private static void ToggleEnabled()
        {
            bool current = IsEditorToggleOn();
            bool next    = !current;
            EditorPrefs.SetBool(PrefsKey, next);
            Menu.SetChecked("LUDIARS/Custos Bridge/Enabled", next);

            if (next)
            {
                var cfg = BridgeConfig.Load();
                if (cfg == null)
                {
                    Debug.LogWarning("[CustosBridge] Cannot enable: custos_bridge.json not found.");
                    EditorPrefs.SetBool(PrefsKey, false);
                    return;
                }
                StartBridge(cfg);
            }
            else
            {
                StopBridge();
            }
        }

        [MenuItem("LUDIARS/Custos Bridge/Enabled", true)]
        private static bool ToggleEnabledValidate()
        {
            Menu.SetChecked("LUDIARS/Custos Bridge/Enabled", IsEditorToggleOn());
            return true;
        }

        [MenuItem("LUDIARS/Custos Bridge/Status", false, 2)]
        private static void ShowStatus()
        {
            bool running = _server != null && _server.IsRunning;
            EditorUtility.DisplayDialog(
                "Custos Bridge Status",
                $"Running: {running}\n" +
                $"Editor toggle: {IsEditorToggleOn()}\n" +
                $"Stream active: {(_streamer?.HasActiveStream ?? false)}\n" +
                $"H.264: {(_h264 == null ? "-" : _h264.IsAvailable ? _h264Encoder.EncoderName : _h264.UnavailableReason)} (streaming: {_h264?.HasActiveStream ?? false})",
                "OK");
        }

        // ── 起動 / 停止 ──────────────────────────────────

        private static void StartBridge(BridgeConfig cfg)
        {
            if (_server != null && _server.IsRunning) return;
            // 開き直し待ちの前回分が残っていれば片付けてから組み直す (メニューで OFF→ON したとき)
            if (_server != null) StopBridge();

            if (cfg.RunInBackground)
                Application.runInBackground = true;

            // 仮想キーボード注入器
#if ENABLE_INPUT_SYSTEM
            var injector = new Input.VirtualKeyboardInjector();
            injector.Initialize();
            var pointerInjector = new Input.VirtualPointerInjector();
            pointerInjector.Initialize();
#endif

            // hidden GameObject (EditorSceneManager と DontDestroyOnLoad の外に置く)
            _hostGo = new GameObject("[CustosBridgeEditorHost]")
            {
                hideFlags = HideFlags.HideAndDontSave
            };

            _streamer = new FrameStreamer();

            // RuntimeCameraViewProvider (MonoBehaviour, hidden GO に追加)
            var runtimeProvider = _hostGo.AddComponent<RuntimeCameraViewProvider>();
            runtimeProvider.Initialize(cfg.MaxLongEdge, _streamer);

            // EditorGameViewFrameProvider (thin wrapper)
            var editorProvider = new EditorGameViewFrameProvider(
                cfg.CaptureMode, cfg.MaxLongEdge, runtimeProvider, _streamer);
            CustosCapturePublisher.Configure(editorProvider, cfg);

            _server = new BridgeServer(
                editorProvider,
                _streamer,
                cfg,
                (hidCode, down, result) =>
                {
#if ENABLE_INPUT_SYSTEM
                    bool ok = injector.InjectKey(hidCode, down);
                    result?.Invoke(ok);
#else
                    Debug.LogWarning("[CustosBridge] Input System not enabled — key injection skipped.");
                    result?.Invoke(false);
#endif
                },
                CustosCapturePublisher.PublishAsync);

#if ENABLE_INPUT_SYSTEM
            _server.OnPointer = (x, y, button, phase) => pointerInjector.InjectPointer(x, y, button, phase);
#endif
            _server.Routes = new Control.EditorControlRoutes();
            // H.264 配信 (/stream?codec=h264)。ネイティブのエンコーダが使えなければ従来の BGRA だけ。
            _h264Encoder = new VideoEncoding.H264StreamEncoder();
            _h264 = new H264Streamer(_h264Encoder);
            runtimeProvider.SetH264Target(_h264);
            _server.H264Stream = _h264;
            // 音声配信 (/audio)。タップの付け外しは OnEditorUpdate の Maintain が行う。
            _audio = new AudioStreamer();
            _server.AudioStream = _audio;
            CustosAudioFeed.Bind(_audio);
            // domain reload 直後は前の listener の port がまだ空いていないことがあるので、開けなければ開き直す (§4.2)
            _startRetry = new BridgeStartRetry(
                () => _server != null && _server.TryStart(out _lastStartError),
                () => _lastStartError,
                cfg.Port);
            if (!_server.TryStart(out _lastStartError))
                _startRetry.Schedule(EditorApplication.timeSinceStartup, _lastStartError);

            // quitting で injector も片付ける
            EditorApplication.quitting += () =>
            {
#if ENABLE_INPUT_SYSTEM
                injector.Shutdown();
                pointerInjector.Shutdown();
#endif
            };
        }

        private static void StopBridge()
        {
            _startRetry?.Clear();
            _startRetry = null;
            _server?.Stop();
            _server = null;

            if (_hostGo != null)
            {
                UnityEngine.Object.DestroyImmediate(_hostGo);
                _hostGo = null;
            }
            _streamer = null;
            _h264Encoder?.Dispose();
            _h264Encoder = null;
            _h264 = null;
            _audio = null;
            CustosAudioFeed.Bind(null);
            CustosCapturePublisher.Reset();
        }

        // ── EditorApplication.update ポンプ ─────────────

        private static void OnEditorUpdate()
        {
            MainThreadDispatcher.Pump();
            _audio?.Maintain();
            _startRetry?.Tick(EditorApplication.timeSinceStartup);

            // ストリーム接続中はフレームキャプチャをリクエスト
            // (EditorApplication.update は ~100Hz 程度で呼ばれる)
            if (_streamer != null && _hostGo != null)
            {
                var provider = _hostGo.GetComponent<RuntimeCameraViewProvider>();
                if (provider != null && provider.HasActiveStream && Application.isPlaying)
                {
                    provider.RequestStreamPump();
                    provider.PumpStream(_streamer);
                }
            }
        }

        // ── PlayMode 遷移 ─────────────────────────────────

        private static void OnPlayModeChanged(PlayModeStateChange state)
        {
            // listener は維持する。provider の PlayMode 判断は RequestFrame 内で行う (Application.isPlaying)。
            // 特別な切り替え処理は現在不要 (EditorGameViewFrameProvider が isPlaying で内部分岐)。
            switch (state)
            {
                case PlayModeStateChange.EnteredPlayMode:
                    Debug.Log("[CustosBridge] Entered PlayMode — using ScreenCapture provider.");
                    break;
                case PlayModeStateChange.EnteredEditMode:
                    Debug.Log("[CustosBridge] Entered EditMode — using SingleCameraRequest provider.");
#if ENABLE_INPUT_SYSTEM
                    // 遠隔入力のためにフォーカス無視へ差し替えた Input System の設定を戻す。
                    Input.RemoteInputFocusPolicy.Restore();
#endif
                    break;
            }
        }
    }
}
