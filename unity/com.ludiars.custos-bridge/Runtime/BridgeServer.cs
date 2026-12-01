// BridgeServer.cs — HttpListener 起動/停止 + accept loop + ルーティング
//
// 責務: HTTP の受け口と各ハンドラへの振り分け。Unity API は直接触らない。
// provider / injector / streamer は interface / 具象クラスを注入して使う。
//
// 設計 (spec/unity-bridge.md §4.1):
//   - GetContext() loop は受け付けるだけで、処理は ThreadPool に渡す。1 本で順に処理すると、
//     main thread を待つ要求 (/screenshot 最大 7s、/editor/* など) の後ろに Play / status / key が並び、
//     Custos の VIEW (WebRTC・静止画・Unity パネルの定期取得) を開いている間は数秒単位で詰まった
//   - /key は enqueue → 即 200 (fire-and-forget)
//   - /screenshot は coalescing pending + ManualResetEventSlim でブロック (timeout 7s)
//   - /stream は専用スレッドに渡して accept loop を空ける (接続中ずっとブロックするため)
//   - /pointer は enqueue → 即 200 (fire-and-forget、spec/feature/remote-play-and-play-log.md §1.1)
//   - /state は main thread で CustosPlayState を取り、最大 500ms 待って返す
#if UNITY_EDITOR || DEVELOPMENT_BUILD

using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using Ludiars.Custos.Bridge.Capture;
using Ludiars.Custos.Bridge.Protocol;
using Ludiars.Custos.Bridge.Sinks;

namespace Ludiars.Custos.Bridge
{
    /// <summary>
    /// ergo_custos 互換 HTTP ブリッジサーバ。
    /// Unity API には触れない — provider / injector / dispatcher を注入する。
    /// </summary>
    public sealed class BridgeServer
    {
        private const int ScreenshotTimeoutMs = 7000;

        // ── 外部依存 (注入) ─────────────────────────────
        private readonly IFrameProvider          _provider;
        private readonly FrameStreamer           _streamer;
        private readonly BridgeConfig            _config;

        // ── HTTP ────────────────────────────────────────
        private HttpListener _listener;
        private Thread       _listenerThread;
        private volatile bool _isRunning;

        // ── screenshot coalescing ────────────────────────
        private PendingScreenshot _pending;
        private readonly object   _pendingLock = new object();

        // ── インジェクタコールバック ──────────────────────
        // BridgeServer は Input System に依存しない。key inject は callback で外に委譲。
        private readonly Action<int, bool, Action<bool>> _onKey;
        private readonly Func<PublishCaptureRequest, Task<PublishCaptureResult>> _onPublishCapture;

        // ── コンストラクタ ───────────────────────────────

        /// <param name="provider">フレームプロバイダ (main thread で動く)</param>
        /// <param name="streamer">ストリーマ</param>
        /// <param name="config">設定</param>
        /// <param name="onKey">キー注入コールバック (hidCode, down, result(success)) — main thread dispatcher 経由で呼ばれる</param>
        public BridgeServer(
            IFrameProvider provider,
            FrameStreamer   streamer,
            BridgeConfig    config,
            Action<int, bool, Action<bool>> onKey,
            Func<PublishCaptureRequest, Task<PublishCaptureResult>> onPublishCapture)
        {
            _provider = provider;
            _streamer  = streamer;
            _config   = config;
            _onKey    = onKey;
            _onPublishCapture = onPublishCapture;
        }

        // ── 公開 API ─────────────────────────────────────

        public bool IsRunning => _isRunning;

        /// <summary>
        /// ポインタ注入コールバック (x01, y01, button, phase)。main thread dispatcher 経由で呼ばれる。
        /// 未設定なら /pointer は 503。<see cref="Start"/> 前に設定する。
        /// </summary>
        public Action<float, float, int, string> OnPointer { get; set; }

        /// <summary>
        /// 組み込みでないパス (Editor 操作の /editor/status 等) を引き受ける追加エンドポイント。
        /// 未設定ならそれらは 404。<see cref="Start"/> 前に設定する。
        /// </summary>
        public IBridgeRouteHandler Routes { get; set; }

        /// <summary>
        /// H.264 配信 (/stream?codec=h264、/stream/keyframe、/stream/bitrate)。未設定なら codec=h264 は 415。
        /// <see cref="Start"/> 前に設定する。
        /// </summary>
        public H264Streamer H264Stream { get; set; }

        /// <summary>
        /// 音声配信 (/audio、AudioListener のミックス済み音声を PCM で送る)。未設定なら /audio は 404。
        /// <see cref="Start"/> 前に設定する。
        /// </summary>
        public AudioStreamer AudioStream { get; set; }

        public void Start()
        {
            if (!TryStart(out var error))
                Debug.LogError($"[CustosBridge] Server start failed: {error}");
        }

        /// <summary>
        /// listener を開く。開けなければ false と理由を返し、ログは呼び手に任せる
        /// (domain reload 直後は前の listener の port がまだ解放されていないことがあり、呼び手がやり直す)。
        /// </summary>
        public bool TryStart(out string error)
        {
            error = null;
            if (_isRunning) return true;
            try
            {
                _listener = new HttpListener();
                // loopback only (spec §4.3)
                _listener.Prefixes.Add($"http://127.0.0.1:{_config.Port}/");
                _listener.Start();
                _isRunning = true;
                _listenerThread = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "CustosBridgeListener"
                };
                _listenerThread.Start();
                Debug.Log($"[CustosBridge] Server started on port {_config.Port}");
                return true;
            }
            catch (Exception e)
            {
                try { _listener?.Close(); } catch { }
                _listener = null;
                _isRunning = false;
                error = e.Message;
                return false;
            }
        }

        public void Stop()
        {
            _isRunning = false;
            try { _listener?.Stop(); _listener?.Close(); } catch { }
            _listener = null;
            try { _listenerThread?.Join(1000); } catch { }
            _listenerThread = null;
            Debug.Log("[CustosBridge] Server stopped.");
        }

        // ── accept loop ──────────────────────────────────

        private void Loop()
        {
            while (_isRunning && _listener != null)
            {
                HttpListenerContext ctx;
                try { ctx = _listener.GetContext(); }
                catch (HttpListenerException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (Exception e)
                {
                    if (_isRunning) Debug.LogError($"[CustosBridge] Accept error: {e.Message}");
                    return;
                }

                var accepted = ctx;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { ProcessRequest(accepted); }
                    catch (Exception e)
                    {
                        if (_isRunning) Debug.LogError($"[CustosBridge] Process error: {e.Message}");
                    }
                });
            }
        }

        // ── ルーティング ─────────────────────────────────

        private void ProcessRequest(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;

            // CORS
            res.Headers.Set("Access-Control-Allow-Origin", "*");
            res.Headers.Set("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
            res.Headers.Set("Access-Control-Allow-Headers", "Content-Type, X-Auth-Token");
            if (req.HttpMethod == "OPTIONS") { HttpJson.WriteCorsOptions(res); return; }

            // 認証
            if (!string.IsNullOrEmpty(_config.Token))
            {
                string given = req.Headers["X-Auth-Token"];
                if (given != _config.Token)
                {
                    HttpJson.WriteJson(res, 401, "{\"error\":\"unauthorized\"}");
                    return;
                }
            }

            string path = req.Url.AbsolutePath.ToLowerInvariant().TrimEnd('/');
            switch (path)
            {
                case "/health":
                    HandleHealth(req, res);
                    break;
                case "/screenshot":
                    if (req.HttpMethod != "GET") { HttpJson.WriteJson(res, 405, "{\"error\":\"GET only\"}"); return; }
                    HandleScreenshot(res);
                    break;
                case "/key":
                    if (req.HttpMethod != "POST") { HttpJson.WriteJson(res, 405, "{\"error\":\"POST only\"}"); return; }
                    HandleKey(req, res);
                    break;
                case "/pointer":
                    if (req.HttpMethod != "POST") { HttpJson.WriteJson(res, 405, "{\"error\":\"POST only\"}"); return; }
                    HandlePointer(req, res);
                    break;
                case "/state":
                    if (req.HttpMethod != "GET") { HttpJson.WriteJson(res, 405, "{\"error\":\"GET only\"}"); return; }
                    HandleState(res);
                    break;
                case "/stream":
                    if (req.HttpMethod != "GET") { HttpJson.WriteJson(res, 405, "{\"error\":\"GET only\"}"); return; }
                    HandleStream(ctx);
                    break;
                case "/audio":
                    if (req.HttpMethod != "GET") { HttpJson.WriteJson(res, 405, "{\"error\":\"GET only\"}"); return; }
                    HandleAudio(ctx);
                    break;
                case "/stream/keyframe":
                    if (req.HttpMethod != "POST") { HttpJson.WriteJson(res, 405, "{\"error\":\"POST only\"}"); return; }
                    HandleStreamKeyframe(res);
                    break;
                case "/stream/bitrate":
                    if (req.HttpMethod != "POST") { HttpJson.WriteJson(res, 405, "{\"error\":\"POST only\"}"); return; }
                    HandleStreamBitrate(req, res);
                    break;
                case "/editor/publish-capture":
                    if (req.HttpMethod != "POST") { HttpJson.WriteJson(res, 405, "{\"error\":\"POST only\"}"); return; }
                    HandlePublishCapture(req, res);
                    break;
                default:
                    HandleExtraRoute(req, res, path);
                    break;
            }
        }

        // ── 追加エンドポイント (Routes) ─────────────────────

        private void HandleExtraRoute(HttpListenerRequest req, HttpListenerResponse res, string path)
        {
            var routes = Routes;
            if (routes == null || !routes.Handles(path))
            {
                HttpJson.WriteJson(res, 404, "{\"error\":\"unknown endpoint\"}");
                return;
            }
            try
            {
                string body = string.Empty;
                if (req.HasEntityBody)
                {
                    using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
                    body = reader.ReadToEnd();
                }
                var response = routes.Handle(new BridgeRouteRequest(req.HttpMethod, path, req.QueryString, body));
                HttpJson.WriteJson(res, response.Status, response.Json);
            }
            catch (Exception e)
            {
                HttpJson.WriteJson(res, 500, $"{{\"error\":\"{HttpJson.Escape(e.Message)}\"}}");
            }
        }

        // ── /health ──────────────────────────────────────

        private void HandleHealth(HttpListenerRequest req, HttpListenerResponse res)
        {
            // isPlaying は main thread でしか読めないため、
            // dispatcher 経由で取得して ManualResetEventSlim で待つ
            bool isPlaying = false;
            using var gate = new ManualResetEventSlim(false);
            MainThreadDispatcher.Enqueue(() =>
            {
                isPlaying = Application.isPlaying;
                gate.Set();
            });
            gate.Wait(500);
            // pid は Custos が音声 (Application Loopback) の取り込み先を決めるのに使う。
            int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            HttpJson.WriteJson(res, 200,
                $"{{\"status\":\"ok\",\"isPlaying\":{(isPlaying ? "true" : "false")},\"pid\":{pid}}}");
        }

        // ── /screenshot ──────────────────────────────────

        private void HandleScreenshot(HttpListenerResponse res)
        {
            PendingScreenshot mine;
            lock (_pendingLock)
            {
                if (_pending != null && !_pending.Gate.IsSet)
                {
                    mine = _pending; // coalescing: 既存リクエストに便乗
                }
                else
                {
                    mine     = new PendingScreenshot();
                    _pending = mine;
                    // main thread にキャプチャ要求を enqueue
                    MainThreadDispatcher.Enqueue(() => ExecuteCapture(mine));
                }
            }

            bool done = mine.Gate.Wait(ScreenshotTimeoutMs);
            if (!done)                { HttpJson.WriteJson(res, 503, "{\"error\":\"capture timeout\"}"); return; }
            if (mine.Error != null)   { HttpJson.WriteJson(res, 503, $"{{\"error\":\"{HttpJson.Escape(mine.Error)}\"}}"); return; }
            if (mine.Png == null)     { HttpJson.WriteJson(res, 503, "{\"error\":\"empty png\"}"); return; }

            HttpJson.WriteBinary(res, 200, "image/png", mine.Png);
        }

        private void ExecuteCapture(PendingScreenshot req)
        {
            try
            {
                _provider.RequestFrame((png, err) =>
                {
                    req.Png   = png;
                    req.Error = err;
                    req.Gate.Set();
                    lock (_pendingLock) { if (_pending == req) _pending = null; }
                });
            }
            catch (Exception e)
            {
                req.Error = e.Message;
                req.Gate.Set();
            }
        }

        // ── /key ─────────────────────────────────────────

        private void HandleKey(HttpListenerRequest req, HttpListenerResponse res)
        {
            string body;
            try
            {
                using var sr = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
                body = sr.ReadToEnd();
            }
            catch (Exception e)
            {
                HttpJson.WriteJson(res, 400, $"{{\"error\":\"read body: {HttpJson.Escape(e.Message)}\"}}");
                return;
            }

            KeyPayload payload;
            try { payload = JsonUtility.FromJson<KeyPayload>(body); }
            catch { HttpJson.WriteJson(res, 400, "{\"error\":\"bad json\"}"); return; }
            if (payload == null) { HttpJson.WriteJson(res, 400, "{\"error\":\"empty json\"}"); return; }

            // fire-and-forget: dispatcher に enqueue して即 200 を返す
            MainThreadDispatcher.Enqueue(() =>
            {
                // 遠隔の入力が届いたかを Editor.log で確かめられるよう 1 行だけ残す (スタックトレースなし)。
                LogInput("/key code={0} down={1}", payload.code, payload.down);
                _onKey?.Invoke(payload.code, payload.down, success =>
                {
                    if (!success)
                        Debug.LogWarning($"[CustosBridge] key inject failed: code={payload.code}");
                });
            });

            HttpJson.WriteJson(res, 200, "{\"ok\":true}");
        }

        /// <summary>受けた入力を 1 行で残す (main thread から呼ぶ)。</summary>
        private static void LogInput(string format, params object[] args)
        {
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "[CustosBridge] input " + format, args);
        }

        // ── /pointer ─────────────────────────────────────

        private void HandlePointer(HttpListenerRequest req, HttpListenerResponse res)
        {
            var onPointer = OnPointer;
            if (onPointer == null) { HttpJson.WriteJson(res, 503, "{\"error\":\"pointer injection unavailable\"}"); return; }

            string body;
            try
            {
                using var sr = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
                body = sr.ReadToEnd();
            }
            catch (Exception e)
            {
                HttpJson.WriteJson(res, 400, $"{{\"error\":\"read body: {HttpJson.Escape(e.Message)}\"}}");
                return;
            }

            PointerPayload payload;
            try { payload = JsonUtility.FromJson<PointerPayload>(body); }
            catch { HttpJson.WriteJson(res, 400, "{\"error\":\"bad json\"}"); return; }
            if (payload == null || !Input.PointerCoordinates.IsKnownPhase(payload.phase))
            {
                HttpJson.WriteJson(res, 400, "{\"error\":\"phase must be down|up|move\"}");
                return;
            }

            MainThreadDispatcher.Enqueue(() =>
            {
                // move は数が多いので残さない。押す・離すだけ。
                if (payload.phase != "move")
                    LogInput("/pointer {0} {1} ({2:0.00}, {3:0.00})", payload.button, payload.phase, payload.x, payload.y);
                onPointer(payload.x, payload.y, payload.button, payload.phase);
            });
            HttpJson.WriteJson(res, 200, "{\"ok\":true}");
        }

        // ── /state ───────────────────────────────────────

        private void HandleState(HttpListenerResponse res)
        {
            bool   isPlaying = false;
            string stateJson = null;
            using var gate = new ManualResetEventSlim(false);
            MainThreadDispatcher.Enqueue(() =>
            {
                isPlaying = Application.isPlaying;
                stateJson = CustosPlayState.Capture();
                gate.Set();
            });
            if (!gate.Wait(500)) { HttpJson.WriteJson(res, 503, "{\"error\":\"main thread busy\"}"); return; }
            HttpJson.WriteJson(res, 200,
                $"{{\"isPlaying\":{(isPlaying ? "true" : "false")},\"state\":{stateJson ?? "null"}}}");
        }

        // ── /stream ──────────────────────────────────────

        private void HandleStream(HttpListenerContext ctx)
        {
            // codec=h264: ネイティブのエンコーダで H.264 を送る。使えなければ 415 を返し、
            // Custos は従来の BGRA (+ ffmpeg) に切り替える。
            if (string.Equals(ctx.Request.QueryString["codec"], "h264", StringComparison.OrdinalIgnoreCase))
            {
                var h264 = H264Stream;
                if (h264 == null || !h264.IsAvailable)
                {
                    string reason = h264 == null ? "h264 stream not configured" : h264.UnavailableReason;
                    HttpJson.WriteJson(ctx.Response, 415, $"{{\"error\":\"h264 unavailable: {HttpJson.Escape(reason)}\"}}");
                    return;
                }
                StartStreamThread(() => h264.StartStream(ctx));
                return;
            }
            StartStreamThread(() => _streamer.StartStream(ctx));
        }

        // ── /audio ───────────────────────────────────────

        private void HandleAudio(HttpListenerContext ctx)
        {
            var audio = AudioStream;
            if (audio == null) { HttpJson.WriteJson(ctx.Response, 404, "{\"error\":\"audio stream not configured\"}"); return; }
            StartStreamThread(() => audio.StartStream(ctx));
        }

        private void HandleStreamKeyframe(HttpListenerResponse res)
        {
            if (H264Stream == null) { HttpJson.WriteJson(res, 404, "{\"error\":\"h264 stream not configured\"}"); return; }
            H264Stream.RequestKeyFrame();
            HttpJson.WriteJson(res, 200, "{\"ok\":true}");
        }

        private void HandleStreamBitrate(HttpListenerRequest req, HttpListenerResponse res)
        {
            if (H264Stream == null) { HttpJson.WriteJson(res, 404, "{\"error\":\"h264 stream not configured\"}"); return; }
            BitratePayload payload;
            try
            {
                using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
                payload = JsonUtility.FromJson<BitratePayload>(reader.ReadToEnd());
            }
            catch { HttpJson.WriteJson(res, 400, "{\"error\":\"bad json\"}"); return; }
            if (payload == null || payload.bps < 100_000 || payload.bps > 50_000_000)
            {
                HttpJson.WriteJson(res, 400, "{\"error\":\"bps must be 100000-50000000\"}");
                return;
            }
            H264Stream.SetBitrate(payload.bps);
            HttpJson.WriteJson(res, 200, "{\"ok\":true}");
        }

        private static void StartStreamThread(Action serve)
        {
            // FrameStreamer は接続が続く間ずっとブロックして配信する。accept loop は 1 本なので、
            // ここで直接呼ぶと配信中は Play / Stop / status / key / pointer が全て詰まる
            // (Custos は VIEW を開いている間 /stream に常時つなぐ)。専用スレッドで配信する。
            var thread = new Thread(() =>
            {
                try { serve(); }
                catch (Exception e) { Debug.LogWarning($"[CustosBridge] /stream failed: {e.Message}"); }
            })
            {
                IsBackground = true,
                Name = "CustosBridge.Stream",
            };
            thread.Start();
        }

        // P0 only. SceneView capture is explicitly deferred until the P2 provider exists.
        private void HandlePublishCapture(HttpListenerRequest req, HttpListenerResponse res)
        {
            if (_onPublishCapture == null) { HttpJson.WriteJson(res, 503, "{\"error\":\"capture publisher unavailable\"}"); return; }
            try
            {
                string body;
                using (var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8)) body = reader.ReadToEnd();
                var payload = JsonUtility.FromJson<PublishCaptureRequest>(body) ?? new PublishCaptureRequest();
                var result = _onPublishCapture(payload).GetAwaiter().GetResult();
                int status = result.StatusCode == 0 ? 503 : result.StatusCode;
                string json = "{\"ok\":" + (result.Success ? "true" : "false") +
                    ",\"error\":\"" + HttpJson.Escape(result.Error) + "\",\"png_path\":\"" + HttpJson.Escape(result.PngPath) + "\",\"candidates\":" + CandidatesJson(result) + "}";
                HttpJson.WriteJson(res, status, json);
            }
            catch (Exception e) { HttpJson.WriteJson(res, 503, "{\"error\":\"" + HttpJson.Escape(e.Message) + "\"}"); }
        }

        private static string CandidatesJson(PublishCaptureResult result)
        {
            if (result.Candidates == null) return "[]";
            var builder = new StringBuilder("[");
            for (int index = 0; index < result.Candidates.Count; index++)
            {
                if (index > 0) builder.Append(',');
                var candidate = result.Candidates[index];
                builder.Append("{\"session_id\":\"").Append(HttpJson.Escape(candidate.session_id)).Append("\",\"label\":\"").Append(HttpJson.Escape(candidate.label)).Append("\"}");
            }
            return builder.Append(']').ToString();
        }

        // ── 内部型 ───────────────────────────────────────

        private sealed class PendingScreenshot
        {
            public readonly ManualResetEventSlim Gate = new ManualResetEventSlim(false);
            public byte[]  Png;
            public string  Error;
        }
    }
}

#endif // UNITY_EDITOR || DEVELOPMENT_BUILD
