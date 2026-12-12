// AutoHDR 分支新增：遊戲（以及其他需要 HDR 的來源）跟著自己的視窗所在螢幕切 HDR。
//
// 原版行為：遊戲一律切「Settings › Monitors」勾選的全部螢幕（預設只有主螢幕）。
// 本檔行為：在勾選的螢幕之中，只切「遊戲視窗所在的那一台」；視窗移到另一台，HDR 跟著搬過去。
// 只勾一台螢幕時完全沿用原版行為。影片本來就只切播放中的那台（見 VideoPlayback.cs），這裡不重做。
//
// 實際的切換仍由原版的 SyncTarget／TurnHdrOn／TurnHdrOff 完成，本檔只負責決定「要切哪一台」。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace SmartHdrManager
{
    public sealed partial class HdrEngine
    {
        // ---- 以下狀態只在引擎執行緒使用 ----
        private const int FollowCheckIntervalMs = 500;   // 多久找一次遊戲視窗
        private const int FollowMoveDelayMs = 1500;      // 視窗要在新螢幕停留這麼久才搬 HDR（拖曳途中、啟動畫面不算）

        private string? _followSource;       // 目前跟隨誰，例如 "game:eldenring"
        private string? _followKey;          // 目前要切的螢幕（裝置路徑）
        private bool _followSeen;            // 這個螢幕是「看到視窗」確認的，還是開機前猜的
        private string? _followPendingKey;   // 視窗剛移過去、還在觀察中的螢幕
        private long _followPendingSinceMs;
        private long _nextFollowCheckMs;
        private int _followAllowedCount;     // 勾選且可用的螢幕數
        private bool _followMoved;           // 接下來的「開 HDR」是搬螢幕造成的：當機提示不重新計時

        /// <summary>
        /// 這一輪要切的螢幕。回傳 null = 照原版（切 Settings › Monitors 勾選的全部）。
        /// 只在「需要 HDR，而且不是影片功能決定的」時呼叫。
        /// </summary>
        private MonitorFilter? FollowTarget(Snapshot s, long now, string procName, string? backgroundBrowser)
        {
            // 1. 是誰要 HDR：前景的 HDR 遊戲 > 背景執行中的遊戲 > 自己開 HDR 的全螢幕程式 > 背景的 HDR 影片瀏覽器
            //    > 前景的瀏覽器／播放器。其他情況（Launch with HDR 剛啟動、等啟動器開遊戲…）沿用上一次的螢幕。
            string? game = s.HdrGames.Contains(procName) && !_foregroundElsewhere ? procName : _runningGame ?? _externalHoldProcess;
            string? source =
                game != null ? "game:" + game.ToLowerInvariant()
                : backgroundBrowser != null ? "browser:" + backgroundBrowser
                : s.Browsers.Contains(procName) || s.LocalPlayers.Contains(procName) ? "front:" + procName
                : null;

            // 2. 換了來源：遊戲先用「上次玩這款時的螢幕」當猜測值（很多遊戲啟動時才偵測 HDR，要在視窗出現前就開對）
            if (source != null && !string.Equals(source, _followSource, StringComparison.OrdinalIgnoreCase))
            {
                _followSource = source;
                _followKey = game != null ? RememberedMonitor(game) : null;
                _followSeen = false;
                _followPendingKey = null;
                _followMoved = false;
                _nextFollowCheckMs = 0;
            }

            // 3. 定期看視窗現在在哪一台
            if (now >= _nextFollowCheckMs)
            {
                _nextFollowCheckMs = now + FollowCheckIntervalMs;
                var allowed = HdrController.ResolveTargetKeys(s.Monitors);
                _followAllowedCount = allowed.Count;
                if (allowed.Count <= 1) return null;   // 只勾一台：照原版

                IntPtr monitor = IntPtr.Zero;
                if (game != null) monitor = GameWindows.FindMonitor(GamePids(s, game));
                else if (backgroundBrowser != null) monitor = GameWindows.FindMonitorByTitle(s.BrowserToken);
                else if (source != null) monitor = WindowDetector.ForegroundMonitor();

                string? seen = monitor == IntPtr.Zero ? null : HdrController.ResolveVideoMonitor(monitor, s.Monitors, out _);
                if (seen != null) FollowWindow(now, seen, game);

                // 還沒看到視窗（遊戲載入中、最小化），或原本那台被拔掉：用猜測值（主螢幕優先）
                if (_followKey == null || !allowed.Contains(_followKey))
                    _followKey = GuessMonitor(s.Monitors, game != null ? RememberedMonitor(game) : null);
            }

            if (_followAllowedCount <= 1 || _followKey == null) return null;
            return VideoFilter(_followKey);   // 和影片功能共用同一個「單一螢幕」物件，原版靠參考相等判斷目標有沒有變
        }

        /// <summary>看到視窗在 <paramref name="seen"/> 這台：第一次直接採用，之後要停留一下才搬。</summary>
        private void FollowWindow(long now, string seen, string? game)
        {
            if (!_followSeen || string.Equals(seen, _followKey, StringComparison.OrdinalIgnoreCase))
            {
                _followPendingKey = null;
            }
            else if (!string.Equals(seen, _followPendingKey, StringComparison.OrdinalIgnoreCase))
            {
                _followPendingKey = seen;
                _followPendingSinceMs = now;
                return;
            }
            else if (now - _followPendingSinceMs < FollowMoveDelayMs)
            {
                return;
            }
            else
            {
                _followPendingKey = null;
                _followMoved = true;
                Log("HDR", $"{(game != null ? $"'{game}'" : "The window")} moved to another monitor – HDR follows it.");
            }

            _followKey = seen;
            _followSeen = true;
            if (game != null) RememberMonitor(game, seen);
        }

        /// <summary>沒有任何來源需要 HDR 而且 HDR 已經關了：下一款遊戲重新判斷。</summary>
        private void ResetFollow()
        {
            _followSource = null;
            _followKey = null;
            _followSeen = false;
            _followPendingKey = null;
            _followMoved = false;
            _nextFollowCheckMs = 0;   // 下一款遊戲一出現就立刻判斷，不能有空窗（空窗會退回「勾選的全部」）
        }

        /// <summary>快捷鍵「把前景遊戲加進清單」用：前景視窗那一台（只勾一台時回傳 null）。</summary>
        private MonitorFilter? ForegroundTarget(Snapshot s)
        {
            if (HdrController.ResolveTargetKeys(s.Monitors).Count <= 1) return null;
            string? key = HdrController.ResolveVideoMonitor(WindowDetector.ForegroundMonitor(), s.Monitors, out _);
            return key == null ? null : VideoFilter(key);
        }

        /// <summary>遊戲目前的所有行程編號（含同一款遊戲的其他執行檔；排除同名但不在遊戲資料夾的程式）。</summary>
        private HashSet<int> GamePids(Snapshot s, string game)
        {
            var pids = new HashSet<int>();
            var names = s.GameSiblings.TryGetValue(game, out var siblings) ? siblings : new[] { game };
            foreach (string name in names)
            {
                Process[] processes;
                try { processes = Process.GetProcessesByName(name); }
                catch { continue; }
                foreach (var p in processes)
                {
                    try { if (IsGameLocation(s, name, p.Id)) pids.Add(p.Id); }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            return pids;
        }

        /// <summary>行程名稱 -> 同一款遊戲的所有行程名稱（建立 Snapshot 時算一次）。</summary>
        private static Dictionary<string, string[]> BuildGameSiblings(AppConfig c, HashSet<string> hdrGames)
        {
            var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in c.LibraryGames ?? new List<LibraryGame>())
            {
                var all = (g.Processes ?? new List<string>()).ToArray();
                foreach (string p in all)
                    if (hdrGames.Contains(p)) map[p] = all;
            }
            return map;
        }

        // ---- 記住每款遊戲上次在哪一台螢幕（存在 config.json 的 GameMonitors） ----

        private string? RememberedMonitor(string game) =>
            Read(c => c.GameMonitors.TryGetValue(game.ToLowerInvariant(), out var key) ? key : null);

        private void RememberMonitor(string game, string key)
        {
            if (string.Equals(RememberedMonitor(game), key, StringComparison.OrdinalIgnoreCase)) return;
            Update(c => c.GameMonitors[game.ToLowerInvariant()] = key);
        }

        /// <summary>
        /// 還不知道視窗在哪時要切哪一台：記得的螢幕 > 主螢幕 > 勾選清單的第一台。
        /// Launcher（Launch with HDR）也用同一套，兩邊才會等同一台。
        /// </summary>
        internal static string? GuessMonitor(MonitorFilter enabled, string? remembered)
        {
            var allowed = HdrController.ResolveTargetKeys(enabled);
            if (remembered != null && allowed.Contains(remembered)) return remembered;
            var primary = HdrController.ResolveTargetKeys(new MonitorFilter(true, null));
            return primary.FirstOrDefault(allowed.Contains) ?? allowed.FirstOrDefault();
        }
    }

    /// <summary>找視窗在哪一台螢幕。只讀視窗清單與位置，不碰遊戲記憶體（反作弊安全）。</summary>
    internal static class GameWindows
    {
        private const double MinMonitorShare = 0.10;   // 視窗至少佔螢幕這麼多才算數：小的啟動畫面、登入框忽略（4K 上的 720p 視窗約 11%）

        /// <summary>這些行程的視窗中最大的那個所在的螢幕；找不到回傳 0。</summary>
        public static IntPtr FindMonitor(HashSet<int> pids) =>
            pids.Count == 0 ? IntPtr.Zero : FindLargest((hWnd, pid) => pids.Contains(pid));

        /// <summary>標題含有指定標記的視窗所在的螢幕（背景播放 HDR 影片的瀏覽器）。</summary>
        public static IntPtr FindMonitorByTitle(string token)
        {
            if (token.Length == 0) return IntPtr.Zero;
            var title = new System.Text.StringBuilder(512);
            return FindLargest((hWnd, pid) =>
            {
                title.Clear();
                GetWindowText(hWnd, title, title.Capacity);
                return title.ToString().Contains(token, StringComparison.OrdinalIgnoreCase);
            });
        }

        // 走訪所有看得到的最上層視窗（略過最小化、隱藏、工具視窗），取符合條件者中面積最大的
        private static IntPtr FindLargest(Func<IntPtr, int, bool> match)
        {
            IntPtr best = IntPtr.Zero;
            long bestArea = 0;
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
                if ((GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOOLWINDOW) != 0) return true;
                if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (!match(hWnd, (int)pid)) return true;

                if (!GetWindowRect(hWnd, out RECT r)) return true;
                long area = (long)Math.Max(0, r.Right - r.Left) * Math.Max(0, r.Bottom - r.Top);
                IntPtr monitor = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (!GetMonitorInfo(monitor, ref info)) return true;
                long screen = (long)(info.rcMonitor.Right - info.rcMonitor.Left) * (info.rcMonitor.Bottom - info.rcMonitor.Top);

                if (area >= screen * MinMonitorShare && area > bestArea)
                {
                    bestArea = area;
                    best = monitor;
                }
                return true;
            }, IntPtr.Zero);
            return best;
        }

        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_TOOLWINDOW = 0x80;
        private const int DWMWA_CLOAKED = 14;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder strText, int maxCount);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
    }
}
