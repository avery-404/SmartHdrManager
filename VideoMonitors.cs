// AutoHDR：影片可以同時在多台螢幕上播，每一台有影片的螢幕都用 HDR。
// 原版只挑「一個」影片（焦點視窗優先），兩台各播一部時，切換視窗就會讓 HDR 在兩台之間搬來搬去。
// 這裡改成看所有正在播的影片視窗：跟焦點無關；某台的影片停了，過了「影片停止後等待秒數」只關那一台。
using System;
using System.Collections.Generic;
using System.Linq;

namespace SmartHdrManager
{
    public sealed partial class HdrEngine
    {
        // 正在播、且所在螢幕允許切換的影片視窗（最優先的在最前面）
        private List<VideoCandidate> _videoCandidates = new();
        // 影片視窗 -> 它在哪台螢幕、最後一次看到的時間
        private readonly Dictionary<IntPtr, (string Key, long SeenMs)> _videoScreens = new();
        // HMONITOR -> 螢幕裝置路徑（null = 不能切）；螢幕或設定變動時清掉
        private readonly Dictionary<IntPtr, string?> _videoMonitorKeys = new();
        private string _videoScreenSet = string.Empty;   // 目前要開的螢幕組合（排序後串起來）

        /// <summary>影片視窗在哪台可切換的螢幕上；不能切回傳 null（原因記一次在紀錄裡）。</summary>
        private string? VideoMonitorKey(VideoCandidate c, Snapshot s)
        {
            if (!_videoMonitorKeys.TryGetValue(c.Monitor, out var key))
            {
                key = HdrController.ResolveVideoMonitor(c.Monitor, s.Monitors, out string problem);
                _videoMonitorKeys[c.Monitor] = key;
                if (key == null && problem != _lastVideoProblem)
                    Log("VIDEO", $"{c.Describe()} – not switching: {problem}.");
                _lastVideoProblem = key == null ? problem : null;
            }
            return key;
        }

        /// <summary>依正在播的影片更新要切的螢幕（_activeVideoTarget）。一部都沒有時保留上一次的目標。</summary>
        private void UpdateVideoTarget(IReadOnlyList<VideoCandidate> playing, Snapshot s, long now)
        {
            foreach (var c in playing)
                if (VideoMonitorKey(c, s) is string key)
                    _videoScreens[c.Hwnd] = (key, now);

            // 消失夠久的影片，或剛被指定「這部影片用 SDR」的視窗，拿掉
            foreach (var hwnd in _videoScreens.Where(kv => now - kv.Value.SeenMs > s.VideoRevertMs || kv.Key == _skippedHwnd)
                                              .Select(kv => kv.Key).ToList())
                _videoScreens.Remove(hwnd);

            var keys = _videoScreens.Values.Select(v => v.Key).Distinct(StringComparer.OrdinalIgnoreCase)
                                    .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            if (keys.Count == 0) return;

            string set = string.Join("\n", keys);
            if (set != _videoScreenSet)
            {
                if (keys.Count > 1) Log("VIDEO", $"Videos playing on {keys.Count} screens – HDR on each of them.");
                _videoScreenSet = set;
            }
            if (!_videoFilters.TryGetValue(set, out var filter))
            {
                // OnlyPrimary = true：指定的螢幕拔掉時退回主螢幕，不會變成全部螢幕
                filter = new MonitorFilter(true, keys);
                _videoFilters[set] = filter;
            }
            _activeVideoTarget = filter;
        }

        /// <summary>判斷「需求有沒有變」用的字串：多台時看螢幕組合，切換焦點不算變。</summary>
        private string VideoDemand =>
            "video:" + (_videoScreens.Count > 1 ? _videoScreenSet : _activeVideoKey + "|" + _activeVideoName);
    }
}
