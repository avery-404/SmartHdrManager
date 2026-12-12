// AutoHDR：看圖軟體開著 HDR 圖片時才切 HDR（一般照片不切）。
// 看圖軟體的視窗標題只有檔名，所以到 Windows 的「最近開啟」捷徑找出完整路徑，再讀檔案內容判斷是不是 HDR。
// 只讀視窗標題和圖片檔本身，不碰看圖軟體的行程。
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace SmartHdrManager
{
    internal static class HdrImages
    {
        /// <summary>預設的看圖軟體：顯示名稱 -> AppUserModelID 開頭。</summary>
        public static Dictionary<string, string> DefaultViewers() => new() { ["Photos"] = "Microsoft.Windows.Photos_" };

        private const long MaxBytes = 64L * 1024 * 1024;   // 超過這個大小就不讀
        private const long PathRetryMs = 3000;             // 找不到路徑時，隔多久再找一次
        private static readonly Dictionary<string, (string? Path, long At)> Paths = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, bool> Results = new(StringComparer.OrdinalIgnoreCase);
        private static string? _lastFolder;                // 用方向鍵翻圖時，多半還在同一個資料夾

        /// <summary>視窗標題是某張 HDR 圖片的檔名就回傳 true。只在引擎執行緒呼叫。</summary>
        public static bool IsHdrPhoto(string title)
        {
            try
            {
                string name = FileName(title);
                if (name.Length == 0) return false;
                string? path = Resolve(name);
                return path != null && IsHdrFile(path);
            }
            catch { return false; }   // 讀不到就當一般圖片
        }

        /// <summary>從標題取出圖片檔名；標題可能是「檔名」或「檔名 - 程式名」。</summary>
        private static string FileName(string title)
        {
            if (IsImage(title)) return title;
            int cut = title.LastIndexOf(" - ", StringComparison.Ordinal);
            return cut > 0 && IsImage(title[..cut]) ? title[..cut] : string.Empty;
        }

        private static bool IsImage(string name)
        {
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            return Path.GetExtension(name).ToLowerInvariant() is ".jxr" or ".wdp" or ".hdp" or ".exr" or ".hdr"
                or ".jpg" or ".jpeg" or ".heic" or ".heif" or ".hif" or ".avif" or ".png";
        }

        // ---- 找檔案路徑 ----

        private static string? Resolve(string name)
        {
            long now = Environment.TickCount64;
            if (Paths.TryGetValue(name, out var known) && (known.Path != null ? File.Exists(known.Path) : now - known.At < PathRetryMs))
                return known.Path;
            string? path = FromRecent(name) ?? FromFolders(name);
            Paths[name] = (path, now);
            if (path != null) _lastFolder = Path.GetDirectoryName(path);
            return path;
        }

        private static string? FromRecent(string name)
        {
            string link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Recent), name + ".lnk");
            if (!File.Exists(link)) return null;
            var shortcut = (IShellLinkW)new ShellLink();
            try
            {
                ((IPersistFile)shortcut).Load(link, 0);
                var target = new StringBuilder(1024);
                shortcut.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                string path = target.ToString();
                return File.Exists(path) && string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase) ? path : null;
            }
            finally { Marshal.ReleaseComObject(shortcut); }
        }

        /// <summary>最近開啟清單沒有時（例如清單被關掉、用方向鍵翻圖），找常見資料夾。</summary>
        private static string? FromFolders(string name)
        {
            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            foreach (string? folder in new[]
            {
                _lastFolder,
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                pictures, Path.Combine(pictures, "Screenshots"),
                Path.Combine(videos, "Captures"),   // Xbox Game Bar 的 HDR 截圖
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            })
            {
                if (string.IsNullOrEmpty(folder)) continue;
                string path = Path.Combine(folder, name);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        // ---- 判斷是不是 HDR ----

        private static bool IsHdrFile(string path)
        {
            var file = new FileInfo(path);
            string key = $"{path}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            if (Results.TryGetValue(key, out bool hdr)) return hdr;

            string extension = file.Extension.ToLowerInvariant();
            if (extension is ".jxr" or ".wdp" or ".hdp" or ".exr" or ".hdr") hdr = true;   // 這幾種幾乎只用來存 HDR
            // 只在雲端的檔案（OneDrive）不讀，避免為了判斷而下載
            else if (file.Length > MaxBytes || ((int)file.Attributes & 0x00401000) != 0) hdr = false;
            else hdr = HasHdrMarker(File.ReadAllBytes(path), extension);
            return Results[key] = hdr;
        }

        private static bool HasHdrMarker(byte[] data, string extension)
        {
            ReadOnlySpan<byte> bytes = data;
            // 增益圖（手機照片：Android Ultra HDR、iPhone、ISO 21496-1）
            if (bytes.IndexOf("http://ns.adobe.com/hdr-gain-map/"u8) >= 0 ||
                bytes.IndexOf("urn:iso:std:iso:ts:21496"u8) >= 0 ||
                bytes.IndexOf("urn:com:apple:photo:2020:aux:hdrgainmap"u8) >= 0 ||
                bytes.IndexOf("http://ns.apple.com/HDRGainMap/"u8) >= 0) return true;

            // PQ (16) 或 HLG (18) 轉移函數
            if (extension == ".png")
            {
                int at = bytes.IndexOf("cICP"u8);
                return at >= 0 && at + 5 < bytes.Length && bytes[at + 5] is 16 or 18;
            }
            if (extension is ".heic" or ".heif" or ".hif" or ".avif")
            {
                for (int start = 0; ;)
                {
                    int found = bytes[start..].IndexOf("colrnclx"u8);
                    if (found < 0) return false;
                    int at = start + found + 8;                      // 之後是原色(2)、轉移函數(2)
                    if (at + 3 < bytes.Length && bytes[at + 2] == 0 && bytes[at + 3] is 16 or 18) return true;
                    start = at;
                }
            }
            return false;
        }

        // ---- 捷徑 (.lnk) 的 COM 介面 ----

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink { }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            // 只用第一個方法，後面的不必宣告
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int maxPath, IntPtr findData, uint flags);
        }
    }
}
