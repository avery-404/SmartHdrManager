using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace SmartHdrManager
{
    /// <summary>
    /// 在 HDR 切換失敗當下記錄執行環境，方便比對「同一個 P/Invoke 在獨立程式可行、在程式內卻回 5」的差別。
    /// 所有欄位都用 try/catch 包住，任何一個欄位失敗只會寫成「欄位=?(錯誤碼)」，Describe() 本身絕不丟例外。
    /// </summary>
    internal static class HdrDiagnostics
    {
        // ---- 權限 / 工作階段 / 桌面 / 視窗相關的 Win32 常數 ----
        private const uint TOKEN_QUERY = 0x0008;                    // 查詢權杖資訊所需的存取權
        private const int TokenElevation = 20;                      // TOKEN_INFORMATION_CLASS.TokenElevation
        private const int TokenElevationType = 18;                  // TOKEN_INFORMATION_CLASS.TokenElevationType
        private const int TokenIntegrityLevel = 25;                 // TOKEN_INFORMATION_CLASS.TokenIntegrityLevel
        private const int SM_REMOTESESSION = 0x1000;                // 是否為遠端桌面工作階段
        private const uint UOI_NAME = 2;                            // GetUserObjectInformation 要查物件名稱
        private const uint DESKTOP_READOBJECTS = 0x0001;            // OpenInputDesktop 所需的最小權限

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
            IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint subAuthorityIndex);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetProcessWindowStation();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetThreadDesktop(uint threadId);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetUserObjectInformation(IntPtr hObj, uint nIndex,
            StringBuilder pvInfo, uint nLength, out uint lpnLengthNeeded);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder strText, int maxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsProcessInJob(IntPtr processHandle, IntPtr jobHandle, out bool result);

        // 每個欄位單獨保護：取得失敗時回傳「名稱=?(錯誤碼)」，不讓單一欄位拖垮整行診斷。
        private static string Safe(string name, Func<string> get)
        {
            try { return name + "=" + get(); }
            catch (Exception ex)
            {
                // Win32Exception 帶真正的 Win32 錯誤碼；其他例外就用 HResult 的低 16 位
                int code = ex is System.ComponentModel.Win32Exception w32 ? w32.NativeErrorCode : (ex.HResult & 0xFFFF);
                return $"{name}=?({code})";
            }
        }

        // 把 Win32 錯誤碼格式化成 ?(碼)，用於 P/Invoke 直接回失敗的情況
        private static string Win32Fail(int code) => $" ?({code})".TrimStart();

        /// <summary>讀取權杖的某個 DWORD 資訊（TokenElevation / TokenElevationType）。</summary>
        private static uint GetTokenDword(IntPtr token, int infoClass)
        {
            int len = 4;
            IntPtr buf = Marshal.AllocHGlobal(len);
            try
            {
                if (!GetTokenInformation(token, infoClass, buf, len, out _))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                return unchecked((uint)Marshal.ReadInt32(buf));
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        /// <summary>讀取權杖完整性等級（TokenIntegrityLevel）最後一個 SID 子授權 RID。</summary>
        private static uint GetTokenIntegrityRid(IntPtr token)
        {
            // 第一次呼叫只問需要多少空間
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int needed);
            if (needed <= 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            IntPtr buf = Marshal.AllocHGlobal(needed);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buf, needed, out _))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

                // TOKEN_MANDATORY_LABEL 第一個欄位是 SID_AND_ATTRIBUTES { IntPtr Sid; uint Attributes; }
                IntPtr sid = Marshal.ReadIntPtr(buf);
                IntPtr countPtr = GetSidSubAuthorityCount(sid);
                if (countPtr == IntPtr.Zero)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                byte count = Marshal.ReadByte(countPtr);
                if (count == 0)
                    throw new System.ComponentModel.Win32Exception(87);   // ERROR_INVALID_PARAMETER
                IntPtr ridPtr = GetSidSubAuthority(sid, (uint)(count - 1));
                if (ridPtr == IntPtr.Zero)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                return unchecked((uint)Marshal.ReadInt32(ridPtr));
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // 把完整性 RID 轉成可讀名稱（例如 0x2000 = Medium、0x3000 = High）
        private static string IntegrityName(uint rid) => rid switch
        {
            0x0000 => "Untrusted",
            0x1000 => "Low",
            0x2000 => "Medium",
            0x2100 => "MediumPlus",
            0x3000 => "High",
            0x4000 => "System",
            0x5000 => "ProtectedProcess",
            _ => "Unknown"
        };

        // 把提權類型數字轉成可讀名稱（TOKEN_ELEVATION_TYPE）
        private static string ElevationTypeName(uint value) => value switch
        {
            1 => "Default",
            2 => "Full",
            3 => "Limited",
            _ => "Unknown"
        };

        /// <summary>取得指定桌面/視窗站物件的名稱；失敗時回傳帶錯誤碼的字串。</summary>
        private static string GetObjectName(IntPtr handle)
        {
            if (handle == IntPtr.Zero)
                return Win32Fail(Marshal.GetLastWin32Error());
            var sb = new StringBuilder(256);
            if (!GetUserObjectInformation(handle, UOI_NAME, sb, (uint)(sb.Capacity * 2), out _))
                return Win32Fail(Marshal.GetLastWin32Error());
            return sb.ToString();
        }

        /// <summary>
        /// 回傳一行以「; 」分隔的診斷字串；任何欄位失敗都寫成「欄位=?(錯誤碼)」，函式本身保證不丟例外。
        /// </summary>
        internal static string Describe()
        {
            try
            {
                var parts = new System.Collections.Generic.List<string>();

                // ---- 行程與執行緒 ----
                parts.Add(Safe("pid", () => Environment.ProcessId.ToString()));
                parts.Add(Safe("tid", () => GetCurrentThreadId().ToString()));
                parts.Add(Safe("threadpool", () => Thread.CurrentThread.IsThreadPoolThread.ToString()));
                parts.Add(Safe("apartment", () => Thread.CurrentThread.GetApartmentState().ToString()));

                // ---- 權杖：提權狀態、提權類型、完整性等級、使用者 SID ----
                IntPtr token = IntPtr.Zero;
                string? tokenError = null;
                try
                {
                    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out token))
                        tokenError = Win32Fail(Marshal.GetLastWin32Error());
                }
                catch (Exception ex)
                {
                    tokenError = $"?({(ex is System.ComponentModel.Win32Exception w32 ? w32.NativeErrorCode : (ex.HResult & 0xFFFF))})";
                }

                try
                {
                    if (token == IntPtr.Zero)
                    {
                        string err = tokenError ?? Win32Fail(Marshal.GetLastWin32Error());
                        parts.Add($"elevated={err}");
                        parts.Add($"elevationType={err}");
                        parts.Add($"integrity={err}");
                    }
                    else
                    {
                        parts.Add(Safe("elevated", () => GetTokenDword(token, TokenElevation) != 0 ? "true" : "false"));
                        parts.Add(Safe("elevationType", () =>
                        {
                            uint v = GetTokenDword(token, TokenElevationType);
                            return $"{ElevationTypeName(v)}({v})";
                        }));
                        parts.Add(Safe("integrity", () =>
                        {
                            uint rid = GetTokenIntegrityRid(token);
                            return $"0x{rid:X}({IntegrityName(rid)})";
                        }));
                    }
                }
                finally
                {
                    if (token != IntPtr.Zero) CloseHandle(token);
                }
                parts.Add(Safe("userSid", () =>
                {
                    using var id = WindowsIdentity.GetCurrent();
                    return id.User?.Value ?? "(null)";
                }));

                // ---- 工作階段 ----
                parts.Add(Safe("session", () =>
                {
                    if (!ProcessIdToSessionId((uint)Environment.ProcessId, out uint sid))
                        return Win32Fail(Marshal.GetLastWin32Error());
                    return sid.ToString();
                }));
                parts.Add(Safe("consoleSession", () => WTSGetActiveConsoleSessionId().ToString()));
                parts.Add(Safe("remoteSession", () => GetSystemMetrics(SM_REMOTESESSION) != 0 ? "true" : "false"));

                // ---- 桌面與視窗站 ----
                parts.Add(Safe("threadDesktop", () => GetObjectName(GetThreadDesktop(GetCurrentThreadId()))));
                parts.Add(Safe("windowStation", () => GetObjectName(GetProcessWindowStation())));
                parts.Add(Safe("inputDesktop", () =>
                {
                    IntPtr hDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
                    if (hDesk == IntPtr.Zero)
                        return Win32Fail(Marshal.GetLastWin32Error());
                    try
                    {
                        return GetObjectName(hDesk);
                    }
                    finally
                    {
                        CloseDesktop(hDesk);
                    }
                }));

                // ---- 前景視窗：標題、PID、行程名稱 ----
                parts.Add(Safe("foregroundTitle", () =>
                {
                    IntPtr hWnd = GetForegroundWindow();
                    if (hWnd == IntPtr.Zero) return "(none)";
                    var sb = new StringBuilder(512);
                    GetWindowText(hWnd, sb, sb.Capacity);
                    return sb.ToString();
                }));
                parts.Add(Safe("foregroundPid", () =>
                {
                    IntPtr hWnd = GetForegroundWindow();
                    if (hWnd == IntPtr.Zero) return "0";
                    GetWindowThreadProcessId(hWnd, out uint pid);
                    return pid.ToString();
                }));
                parts.Add(Safe("foregroundProcess", () =>
                {
                    IntPtr hWnd = GetForegroundWindow();
                    if (hWnd == IntPtr.Zero) return "(none)";
                    GetWindowThreadProcessId(hWnd, out uint pid);
                    if (pid == 0) return "(none)";
                    using var p = Process.GetProcessById((int)pid);
                    return p.ProcessName;
                }));

                // ---- 是否在 Job 物件中 ----
                parts.Add(Safe("inJob", () =>
                {
                    if (!IsProcessInJob(GetCurrentProcess(), IntPtr.Zero, out bool inJob))
                        return Win32Fail(Marshal.GetLastWin32Error());
                    return inJob.ToString();
                }));

                // 保證是一行（避免視窗標題內含換行）
                string line = string.Join("; ", parts);
                return line.Replace("\r", " ").Replace("\n", " ");
            }
            catch (Exception ex)
            {
                // 外層最後防線：就算上面任何地方意外出錯也絕不往外丟
                return $"Describe=?({(ex.HResult & 0xFFFF)})";
            }
        }
    }
}
