// BridgeStartRetry.cs — listener を開けなかったときに、間を置いて開き直す
//
// domain reload (Play に入るときを含む) の直後は、前の domain の listener の port がまだ解放されて
// いないことがある (spec/feature/unity-bridge.md §4.2)。一度の失敗で諦めるとブリッジが無いまま
// 次の reload まで戻らないので、EditorApplication.update から決まった間隔で開き直す。
using System;
using UnityEngine;

namespace Ludiars.Custos.Bridge.Editor
{
    /// <summary>
    /// 開き直しの予定だけを持つ。開く処理そのものは呼び手が渡す (<see cref="BridgeServer.TryStart"/>)。
    /// </summary>
    internal sealed class BridgeStartRetry
    {
        /// <summary>開き直しの間隔 (秒)。</summary>
        public const double IntervalSeconds = 2.0;

        /// <summary>最初の失敗から諦めるまで (秒)。</summary>
        public const double GiveUpSeconds = 60.0;

        private readonly Func<bool> _tryStart;
        private readonly Func<string> _lastError;
        private readonly int _port;
        private double _firstFailedAt = -1;
        private double _nextAttemptAt = -1;
        private int _attempts;

        /// <param name="tryStart">開けたら true。</param>
        /// <param name="lastError">直近の失敗の理由 (諦めたときのログに出す)。</param>
        public BridgeStartRetry(Func<bool> tryStart, Func<string> lastError, int port)
        {
            _tryStart = tryStart;
            _lastError = lastError;
            _port = port;
        }

        /// <summary>まだ開き直す予定があるか。</summary>
        public bool Pending => _firstFailedAt >= 0;

        /// <summary>最初の失敗を記録し、開き直しを予定する。</summary>
        public void Schedule(double now, string error)
        {
            _firstFailedAt = now;
            _nextAttemptAt = now + IntervalSeconds;
            _attempts = 1;
            Debug.LogWarning($"[CustosBridge] Server start failed on port {_port}: {error} — retrying every {IntervalSeconds}s for up to {GiveUpSeconds}s.");
        }

        /// <summary>予定の時刻を過ぎていれば 1 回開き直す。開けたか諦めたら予定を消す。</summary>
        public void Tick(double now)
        {
            if (!Pending || now < _nextAttemptAt) return;
            _attempts++;
            if (_tryStart())
            {
                Debug.Log($"[CustosBridge] Server started on port {_port} after {_attempts} attempts.");
                Clear();
                return;
            }
            if (now - _firstFailedAt >= GiveUpSeconds)
            {
                Debug.LogError($"[CustosBridge] Server start failed on port {_port} after {_attempts} attempts ({GiveUpSeconds}s): {_lastError()}. " +
                    "Another process may hold the port; restart the Editor or toggle LUDIARS/Custos Bridge/Enabled.");
                Clear();
                return;
            }
            _nextAttemptAt = now + IntervalSeconds;
        }

        /// <summary>予定を消す (停止・開けた・諦めた)。</summary>
        public void Clear()
        {
            _firstFailedAt = -1;
            _nextAttemptAt = -1;
            _attempts = 0;
        }
    }
}
