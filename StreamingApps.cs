// AutoHDR：串流 app 的規則。Netflix 這類服務在「開始播放時」就決定給 HDR 還是 SDR 串流，
// 全螢幕才切 HDR 會太晚，所以只要 app 的視窗開著（沒有最小化），就先把它所在的螢幕切成 HDR。
// 用視窗的 AppUserModelID 認 app：Netflix app 的行程是 msedge，靠行程名稱分不出一般網頁分頁。
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace SmartHdrManager
{
    internal static class StreamingApps
    {
        /// <summary>預設清單：顯示名稱 -> AppUserModelID 開頭（套件名稱）。Netflix 以外尚未實機測過。</summary>
        public static Dictionary<string, string> Defaults() => new()
        {
            ["Netflix"] = "4DF9E0F8.Netflix_",
            ["Disney+"] = "Disney.37853FC22B2CE_",
            ["Prime Video"] = "AmazonVideo.PrimeVideo_",
            ["Apple TV"] = "AppleInc.AppleTVWin_",
        };

        private const long CacheMs = 5000;   // 視窗剛建立時識別碼可能還沒設好，不能快取太久
        private static readonly Dictionary<IntPtr, string> Cache = new();
        private static long _cacheClearedAt;

        /// <summary>視窗屬於清單中的串流 app 就回傳顯示名稱，否則 null。只在引擎執行緒呼叫。</summary>
        public static string? Match(IntPtr hWnd, uint pid, IReadOnlyDictionary<string, string> apps)
        {
            long now = Environment.TickCount64;
            if (now - _cacheClearedAt > CacheMs) { Cache.Clear(); _cacheClearedAt = now; }
            if (!Cache.TryGetValue(hWnd, out var id))
            {
                id = WindowAppId(hWnd);
                if (id.Length == 0) id = ProcessAppId(pid);   // 一般封裝 app 的識別碼記在行程上
                Cache[hWnd] = id;
            }
            if (id.Length == 0) return null;
            foreach (var app in apps)
                if (app.Value.Length > 0 && id.StartsWith(app.Value, StringComparison.OrdinalIgnoreCase)) return app.Key;
            return null;
        }

        // ---- Windows API ----

        /// <summary>視窗屬性上的 AppUserModelID（網頁包成的 app 用這個）。</summary>
        private static string WindowAppId(IntPtr hWnd)
        {
            try
            {
                Guid iid = typeof(IPropertyStore).GUID;
                if (SHGetPropertyStoreForWindow(hWnd, ref iid, out var store) != 0 || store == null) return string.Empty;
                try
                {
                    var key = new PropertyKey { FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
                    if (store.GetValue(ref key, out var value) != 0) return string.Empty;
                    try { return value.Type == VT_LPWSTR ? Marshal.PtrToStringUni(value.Pointer) ?? string.Empty : string.Empty; }
                    finally { PropVariantClear(ref value); }
                }
                finally { Marshal.ReleaseComObject(store); }
            }
            catch { return string.Empty; }
        }

        private static string ProcessAppId(uint pid)
        {
            IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process == IntPtr.Zero) return string.Empty;
            try
            {
                int length = 256;
                var text = new StringBuilder(length);
                return GetApplicationUserModelId(process, ref length, text) == 0 ? text.ToString() : string.Empty;
            }
            finally { CloseHandle(process); }
        }

        private const ushort VT_LPWSTR = 31;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid FormatId; public uint Id; }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public IntPtr Pointer; }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
            [PreserveSig] int Commit();
        }

        [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(IntPtr hWnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);
        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetApplicationUserModelId(IntPtr process, ref int length, StringBuilder id);
    }
}
