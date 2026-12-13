using System;
using System.Runtime.InteropServices;

namespace SmartHdrManager
{
    // =========================================================================
    // AutoHDR：全螢幕判斷（前景視窗、影片視窗共用）
    // =========================================================================
    //
    // 為什麼要獨立成一個檔案：
    //   原本 Core.cs（WindowDetector.IsWindowFullscreen）和 VideoPlayback.cs（Native.IsFullscreen）各有一份
    //   全螢幕判斷，兩份都只比「視窗外框 (GetWindowRect) 是否蓋滿整個螢幕 (rcMonitor)」。
    //
    //   問題：一般「最大化」的視窗，Windows 會把它擺在「工作區 (rcWork)」裡，再往外多算約 8 像素的隱形縮放邊框。
    //   平常工作列佔掉螢幕下方，工作區比螢幕小，所以最大化視窗不會蓋滿螢幕，不會被誤判。
    //   但只要工作列被隱藏（工作列自動隱藏、或用 AutoHotkey 之類的腳本把工作列藏起來並讓工作區變成整個螢幕），
    //   工作區就等於整個螢幕，最大化視窗的外框加上那 8 像素邊框就「蓋滿甚至超出」螢幕，
    //   於是最大化的 Chrome 也被當成全螢幕，「只在全螢幕時開 HDR」的設定就失效了。
    //
    // 新規則（不看工作列是否顯示，只看視窗自己的狀態）：
    //   1. 視窗沒有蓋滿所在螢幕            → 不是全螢幕。
    //   2. 蓋滿螢幕而且「沒有」標題列與可調整邊框 → 是全螢幕。
    //      （遊戲的獨佔或無邊框全螢幕、Chrome/Edge 的 F11 與網頁影片全螢幕、mpv/MPC 的全螢幕，都會拿掉
    //        WS_CAPTION 與 WS_THICKFRAME，所以都落在這一條。）
    //   3. 有標題列或可調整邊框，而且是「最大化」(IsZoomed) → 一律不是全螢幕。
    //      這就是一般最大化視窗，不管工作列是顯示、自動隱藏還是被腳本藏起來都一樣。
    //   4. 有標題列或可調整邊框、沒有最大化、卻蓋滿螢幕（少見：例如把標題列推到螢幕外的「假無邊框」遊戲）
    //      → 只有在它是前景視窗、而且 Windows 殼層自己也說「目前有全螢幕程式」
    //        (SHQueryUserNotificationState 回傳 QUNS_BUSY 或 QUNS_RUNNING_D3D_FULL_SCREEN) 時才算全螢幕。
    //
    // 純邏輯放在 FullscreenRules（不呼叫任何 Windows API），所以可以在雲端 Linux 上用 tests/FullscreenTests 測試；
    // 真正讀取視窗狀態的部分放在 FullscreenDetector。

    /// <summary>螢幕座標中的矩形（左、上、右、下，單位：實體像素）。和 Win32 的 RECT 欄位順序相同。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ScreenRect
    {
        public int Left, Top, Right, Bottom;

        public ScreenRect(int left, int top, int right, int bottom)
        {
            Left = left; Top = top; Right = right; Bottom = bottom;
        }

        public override string ToString() => $"({Left},{Top})-({Right},{Bottom})";
    }

    /// <summary>
    /// 全螢幕判斷的純邏輯：輸入都是已經讀好的數值，不碰 Windows API，方便單元測試。
    /// </summary>
    internal static class FullscreenRules
    {
        // ----- 視窗樣式旗標（GWL_STYLE），數值取自 WinUser.h -----

        /// <summary>WS_CAPTION = WS_BORDER | WS_DLGFRAME：有標題列。兩個位元都要有才算有標題列。</summary>
        public const long WS_CAPTION = 0x00C00000L;

        /// <summary>WS_THICKFRAME：可以用滑鼠拖拉調整大小的邊框。</summary>
        public const long WS_THICKFRAME = 0x00040000L;

        /// <summary>WS_POPUP：彈出式視窗，無邊框全螢幕的遊戲或播放器常用。這裡只用在測試資料，判斷時不需要它。</summary>
        public const long WS_POPUP = 0x80000000L;

        /// <summary>WS_MAXIMIZE：最大化。判斷時改用 IsZoomed 的結果，這個常數只給測試組資料用。</summary>
        public const long WS_MAXIMIZE = 0x01000000L;

        /// <summary>WS_OVERLAPPEDWINDOW：一般有標題列、可縮放的視窗（Chrome 平常就是這種）。</summary>
        public const long WS_OVERLAPPEDWINDOW = 0x00CF0000L;

        // ----- SHQueryUserNotificationState 的回傳值（shellapi.h 的 QUERY_USER_NOTIFICATION_STATE） -----

        /// <summary>QUNS_BUSY：有全螢幕程式正在執行（或簡報設定）。</summary>
        public const int QUNS_BUSY = 2;

        /// <summary>QUNS_RUNNING_D3D_FULL_SCREEN：有 Direct3D 獨佔全螢幕程式正在執行。</summary>
        public const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;

        /// <summary>
        /// 視窗外框是否把所在螢幕整個蓋住（四邊都達到或超過螢幕邊緣）。
        /// 只比寬高不夠：一個比螢幕大但往旁邊偏移、露出一部分桌面的視窗不應該算數，所以四個邊都要檢查。
        /// </summary>
        public static bool CoversMonitor(ScreenRect window, ScreenRect monitor) =>
            window.Left <= monitor.Left && window.Top <= monitor.Top &&
            window.Right >= monitor.Right && window.Bottom >= monitor.Bottom;

        /// <summary>
        /// 視窗是否有「一般視窗的外框」：完整的標題列 (WS_CAPTION 兩個位元都在)，或可調整大小的邊框 (WS_THICKFRAME)。
        /// Chrome/Edge 進入全螢幕（F11 或網頁影片全螢幕）時，Chromium 會把這兩個樣式拿掉；最大化時則保留。
        /// </summary>
        public static bool HasWindowFrame(long style) =>
            (style & WS_CAPTION) == WS_CAPTION || (style & WS_THICKFRAME) != 0;

        /// <summary>Windows 殼層回報的狀態是否代表「目前前景有全螢幕程式」。簡報模式 (QUNS_PRESENTATION_MODE) 不算。</summary>
        public static bool ShellStateMeansFullscreen(int state) =>
            state == QUNS_BUSY || state == QUNS_RUNNING_D3D_FULL_SCREEN;

        /// <summary>
        /// 綜合判斷一個視窗是不是全螢幕。規則見檔案開頭的說明。
        /// </summary>
        /// <param name="window">視窗外框 (GetWindowRect)。</param>
        /// <param name="monitor">視窗所在螢幕的完整範圍 (MONITORINFO.rcMonitor，不是工作區)。</param>
        /// <param name="style">視窗樣式 (GetWindowLongPtr(GWL_STYLE))。</param>
        /// <param name="maximized">視窗是否最大化 (IsZoomed)。</param>
        /// <param name="shellSaysFullscreen">
        /// 只有在「這個視窗是前景視窗」而且 Windows 殼層回報有全螢幕程式時才傳 true；背景視窗一律傳 false，
        /// 因為殼層的狀態只描述前景。
        /// </param>
        public static bool IsFullscreen(ScreenRect window, ScreenRect monitor, long style, bool maximized, bool shellSaysFullscreen)
        {
            // 規則 1：沒蓋滿螢幕，一定不是全螢幕
            if (!CoversMonitor(window, monitor)) return false;

            // 規則 2：蓋滿螢幕又沒有標題列與可調整邊框 → 獨佔 / 無邊框全螢幕、瀏覽器全螢幕、播放器全螢幕
            if (!HasWindowFrame(style)) return true;

            // 規則 3：有外框的最大化視窗 = 一般最大化。工作列被隱藏時它也會蓋滿螢幕，但仍然不是全螢幕。
            //         這裡刻意不參考殼層狀態，免得殼層在工作列被腳本藏起來時也把它當成全螢幕。
            if (maximized) return false;

            // 規則 4：有外框、沒最大化卻蓋滿螢幕（假無邊框）：交給 Windows 殼層的判斷
            return shellSaysFullscreen;
        }
    }

    /// <summary>
    /// 讀取真實視窗狀態並套用 <see cref="FullscreenRules"/>。前景視窗偵測 (WindowDetector) 與
    /// 影片視窗偵測 (VideoPlaybackMonitor) 都呼叫這裡，確保兩邊對「全螢幕」的定義一致。
    /// 程式在 Program.cs 設定了 PerMonitorV2 DPI 感知，所以這裡讀到的座標都是實體像素，可以直接比較。
    /// </summary>
    internal static class FullscreenDetector
    {
        private const int GWL_STYLE = -16;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public ScreenRect rcMonitor;   // 整個螢幕
            public ScreenRect rcWork;      // 扣掉工作列的工作區（這裡刻意不用它，避免受工作列顯示與否影響）
            public uint dwFlags;
        }

        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out ScreenRect rect);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);

        /// <summary>
        /// 這個視窗是不是全螢幕（規則見 Fullscreen.cs 開頭）。讀不到視窗或螢幕資訊時回傳 false（當成不是全螢幕）。
        /// </summary>
        public static bool IsFullscreen(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;
            if (!GetWindowRect(hWnd, out ScreenRect window)) return false;

            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST), ref mi)) return false;

            // 先做最便宜的檢查：沒蓋滿螢幕就不用再讀樣式（絕大多數視窗在這裡就結束，每秒 10 次也沒負擔）
            if (!FullscreenRules.CoversMonitor(window, mi.rcMonitor)) return false;

            long style = GetWindowLongPtr(hWnd, GWL_STYLE).ToInt64();
            bool maximized = IsZoomed(hWnd);

            // 殼層狀態只在規則 4（有外框、沒最大化、蓋滿螢幕）才需要，而且只對前景視窗有意義；其他情況不呼叫，省一次系統呼叫
            bool shellSaysFullscreen = false;
            if (FullscreenRules.HasWindowFrame(style) && !maximized && hWnd == GetForegroundWindow())
            {
                try
                {
                    shellSaysFullscreen = SHQueryUserNotificationState(out int state) == 0 &&   // 0 = S_OK
                                          FullscreenRules.ShellStateMeansFullscreen(state);
                }
                catch
                {
                    shellSaysFullscreen = false;   // 舊系統或殼層異常：保守當成不是全螢幕
                }
            }

            return FullscreenRules.IsFullscreen(window, mi.rcMonitor, style, maximized, shellSaysFullscreen);
        }
    }
}
