using System;
using SmartHdrManager;

// AutoHDR：全螢幕判斷 (FullscreenRules) 的測試。
// 每個情境都用實際 Windows 上量得到的典型數值：4K 螢幕 3840x2160、最大化視窗外框往外多 8 像素的隱形縮放邊框、
// 工作列高度 48 像素（顯示時）。執行：dotnet run --project tests/FullscreenTests，全部通過時結束代碼為 0。
internal static class Tests
{
    private static int _failed, _passed;

    /// <summary>記錄一個檢查的結果並印出 PASS / FAIL。</summary>
    private static void Check(bool ok, string name)
    {
        Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name);
        if (ok) _passed++; else _failed++;
    }

    // ----- 測試用的常見數值 -----

    // 主螢幕：4K，左上角在 (0,0)
    private static readonly ScreenRect Monitor = new(0, 0, 3840, 2160);

    // 第二台螢幕：1080p，擺在主螢幕右邊（座標從 3840 開始），用來確認多螢幕時以「所在螢幕」為準
    private static readonly ScreenRect Monitor2 = new(3840, 0, 3840 + 1920, 1080);

    // 一般 Chrome 視窗的樣式：有標題列、可調整邊框
    private const long Framed = FullscreenRules.WS_OVERLAPPEDWINDOW;

    // 最大化的一般視窗：Chrome 最大化時樣式仍保留標題列與邊框，另外多了 WS_MAXIMIZE
    private const long FramedMaximized = FullscreenRules.WS_OVERLAPPEDWINDOW | FullscreenRules.WS_MAXIMIZE;

    // Chrome/Edge 全螢幕（F11 或網頁影片全螢幕）：Chromium 會拿掉 WS_CAPTION 與 WS_THICKFRAME，其餘樣式保留
    private const long ChromiumFullscreen = FullscreenRules.WS_OVERLAPPEDWINDOW & ~(FullscreenRules.WS_CAPTION | FullscreenRules.WS_THICKFRAME);

    // 遊戲或播放器的無邊框全螢幕：WS_POPUP，沒有標題列和邊框
    private const long Popup = FullscreenRules.WS_POPUP;

    private static int Main()
    {
        CoverTests();
        FrameTests();
        ShellStateTests();
        ReportedBugTests();
        RealFullscreenTests();
        EdgeCaseTests();
        Console.WriteLine($"{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    /// <summary>「是否蓋滿螢幕」的幾何判斷：四個邊都要達到螢幕邊緣。</summary>
    private static void CoverTests()
    {
        Check(FullscreenRules.CoversMonitor(new ScreenRect(0, 0, 3840, 2160), Monitor), "剛好等於螢幕大小 = 蓋滿");
        Check(FullscreenRules.CoversMonitor(new ScreenRect(-8, -8, 3848, 2168), Monitor), "四邊各超出 8 像素 = 蓋滿");
        Check(!FullscreenRules.CoversMonitor(new ScreenRect(-8, -8, 3848, 2120), Monitor), "工作列顯示時的最大化視窗（底部少 48 像素）= 沒蓋滿");
        Check(!FullscreenRules.CoversMonitor(new ScreenRect(100, 100, 3940, 2260), Monitor), "和螢幕一樣大但往右下偏移 = 沒蓋滿（舊程式只比寬高會算蓋滿）");
        Check(!FullscreenRules.CoversMonitor(new ScreenRect(100, 100, 1000, 800), Monitor), "一般小視窗 = 沒蓋滿");
        Check(FullscreenRules.CoversMonitor(new ScreenRect(3840, 0, 5760, 1080), Monitor2), "第二台螢幕上的全螢幕視窗 = 蓋滿第二台");
    }

    /// <summary>標題列與可調整邊框的辨識。</summary>
    private static void FrameTests()
    {
        Check(FullscreenRules.HasWindowFrame(Framed), "一般視窗有外框");
        Check(FullscreenRules.HasWindowFrame(FramedMaximized), "最大化視窗仍有外框");
        Check(!FullscreenRules.HasWindowFrame(ChromiumFullscreen), "Chromium 全螢幕拿掉了外框");
        Check(!FullscreenRules.HasWindowFrame(Popup), "WS_POPUP 無邊框視窗沒有外框");
        Check(FullscreenRules.HasWindowFrame(FullscreenRules.WS_THICKFRAME), "只有可調整邊框也算有外框");
        Check(FullscreenRules.HasWindowFrame(FullscreenRules.WS_CAPTION), "只有完整標題列也算有外框");
        Check(!FullscreenRules.HasWindowFrame(0x00800000L), "只有 WS_BORDER（細框、沒有標題列）不算外框");
    }

    /// <summary>Windows 殼層狀態的對照。</summary>
    private static void ShellStateTests()
    {
        Check(FullscreenRules.ShellStateMeansFullscreen(FullscreenRules.QUNS_BUSY), "QUNS_BUSY = 有全螢幕程式");
        Check(FullscreenRules.ShellStateMeansFullscreen(FullscreenRules.QUNS_RUNNING_D3D_FULL_SCREEN), "QUNS_RUNNING_D3D_FULL_SCREEN = 有全螢幕程式");
        Check(!FullscreenRules.ShellStateMeansFullscreen(4), "QUNS_PRESENTATION_MODE（簡報模式）不算");
        Check(!FullscreenRules.ShellStateMeansFullscreen(5), "QUNS_ACCEPTS_NOTIFICATIONS（一般桌面）不算");
        Check(!FullscreenRules.ShellStateMeansFullscreen(1), "QUNS_NOT_PRESENT（鎖定畫面等）不算");
    }

    /// <summary>
    /// 回報的問題：Chrome 最大化看抖音，工作列被隱藏（自動隱藏或用腳本藏起來），結果被當成全螢幕而開了 HDR。
    /// </summary>
    private static void ReportedBugTests()
    {
        // 工作列隱藏時，工作區 = 整個螢幕，最大化視窗外框是螢幕再往外 8 像素
        var maximizedNoTaskbar = new ScreenRect(-8, -8, 3848, 2168);

        Check(!FullscreenRules.IsFullscreen(maximizedNoTaskbar, Monitor, FramedMaximized, maximized: true, shellSaysFullscreen: false),
              "Chrome 最大化 + 工作列隱藏 = 不是全螢幕（原本的錯誤）");

        // 就算 Windows 殼層剛好回報有全螢幕程式，有外框的最大化視窗也不算（規則 3 不看殼層）
        Check(!FullscreenRules.IsFullscreen(maximizedNoTaskbar, Monitor, FramedMaximized, maximized: true, shellSaysFullscreen: true),
              "Chrome 最大化 + 工作列隱藏 + 殼層說有全螢幕 = 仍然不是全螢幕");

        // Chromium 處理自動隱藏工作列時會在那一邊留 1 像素，外框仍超出螢幕；結果一樣
        var maximizedAutoHide1px = new ScreenRect(-8, -8, 3848, 2167);
        Check(!FullscreenRules.IsFullscreen(maximizedAutoHide1px, Monitor, FramedMaximized, maximized: true, shellSaysFullscreen: false),
              "Chrome 最大化 + 自動隱藏工作列（留 1 像素）= 不是全螢幕");

        // 工作列顯示時本來就沒問題，確認沒有被改壞
        Check(!FullscreenRules.IsFullscreen(new ScreenRect(-8, -8, 3848, 2120), Monitor, FramedMaximized, maximized: true, shellSaysFullscreen: false),
              "Chrome 最大化 + 工作列顯示 = 不是全螢幕");

        // 第二台螢幕上的最大化瀏覽器（那台沒有工作列）也不算
        Check(!FullscreenRules.IsFullscreen(new ScreenRect(3832, -8, 5768, 1088), Monitor2, FramedMaximized, maximized: true, shellSaysFullscreen: false),
              "第二台螢幕（沒有工作列）的最大化瀏覽器 = 不是全螢幕");
    }

    /// <summary>真正的全螢幕必須照常判斷為全螢幕（HDR 照常開）。</summary>
    private static void RealFullscreenTests()
    {
        Check(FullscreenRules.IsFullscreen(Monitor, Monitor, ChromiumFullscreen, maximized: false, shellSaysFullscreen: false),
              "Chrome 網頁影片全螢幕 / F11 = 全螢幕");

        // 從最大化進入全螢幕：Chromium 會先還原再拿掉外框；就算還帶著最大化狀態，沒有外框仍算全螢幕
        Check(FullscreenRules.IsFullscreen(Monitor, Monitor, ChromiumFullscreen, maximized: true, shellSaysFullscreen: false),
              "從最大化進入的 Chrome 全螢幕（沒有外框）= 全螢幕");

        Check(FullscreenRules.IsFullscreen(Monitor, Monitor, Popup, maximized: false, shellSaysFullscreen: false),
              "遊戲 / 播放器的無邊框全螢幕 = 全螢幕");

        Check(FullscreenRules.IsFullscreen(Monitor, Monitor, Popup | FullscreenRules.WS_MAXIMIZE, maximized: true, shellSaysFullscreen: false),
              "以最大化實作的無邊框遊戲（WS_POPUP + 最大化）= 全螢幕");

        Check(FullscreenRules.IsFullscreen(Monitor2, Monitor2, ChromiumFullscreen, maximized: false, shellSaysFullscreen: false),
              "第二台螢幕上的瀏覽器影片全螢幕 = 全螢幕");

        // 不論工作列顯示、隱藏或被腳本藏起來，規則都只看視窗本身，所以這幾個情境的結果和工作列無關
        Check(FullscreenRules.IsFullscreen(new ScreenRect(-1, -1, 3841, 2161), Monitor, Popup, maximized: false, shellSaysFullscreen: false),
              "比螢幕略大的無邊框視窗 = 全螢幕");
    }

    /// <summary>少見情況：有外框、沒有最大化、卻蓋滿螢幕。</summary>
    private static void EdgeCaseTests()
    {
        // 「假無邊框」遊戲：把標題列推到螢幕上方外面
        var fakeBorderless = new ScreenRect(-8, -31, 3848, 2168);
        Check(FullscreenRules.IsFullscreen(fakeBorderless, Monitor, Framed, maximized: false, shellSaysFullscreen: true),
              "假無邊框遊戲 + 殼層說有全螢幕 = 全螢幕");
        Check(!FullscreenRules.IsFullscreen(fakeBorderless, Monitor, Framed, maximized: false, shellSaysFullscreen: false),
              "假無邊框遊戲 + 殼層沒說 = 不是全螢幕（保守）");

        // 使用者手動把一般視窗拉到比螢幕還大
        Check(!FullscreenRules.IsFullscreen(new ScreenRect(-20, -20, 3860, 2180), Monitor, Framed, maximized: false, shellSaysFullscreen: false),
              "手動拉大到蓋滿螢幕的一般視窗 = 不是全螢幕");

        // 沒有外框但沒蓋滿：例如小型彈出視窗、通知
        Check(!FullscreenRules.IsFullscreen(new ScreenRect(100, 100, 600, 400), Monitor, Popup, maximized: false, shellSaysFullscreen: true),
              "沒蓋滿的彈出視窗 = 不是全螢幕（殼層狀態不影響）");
    }
}
