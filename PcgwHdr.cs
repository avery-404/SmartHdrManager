// AutoHDR：PCGamingWiki HDR 清單接到引擎。
// 做法比照原版的「RenoDX Games」：查到支援 HDR 的遊戲即時視為開啟，不寫進使用者自己的 HDR 清單；
// 手動關掉的遊戲（RenoDxManualOff，名稱沿用原版）和「永不 HDR」的遊戲不受影響。
// 查詢結果存在 config.json（PcgwHdr），每款 7 天更新一次。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SmartHdrManager
{
    public sealed partial class HdrEngine
    {
        private const int PcgwRefreshDays = 7;
        private const int PcgwGamesPerSave = 20;  // 每查完這麼多款就存一次，斷線時只丟最後一批
        private int _pcgwBusy;                 // 1 = 查詢中，避免重複查
        private Timer? _pcgwTimer;             // 程式長時間開著時定期檢查有沒有過期

        /// <summary>這款遊戲是否因為 PCGamingWiki 清單而使用 HDR。呼叫端持有 Sync。</summary>
        private bool PcgwCovers(LibraryGame game, HashSet<string> manualOff) =>
            Config.AutoHdrForPcgw && !manualOff.Contains(game.Id) &&
            Config.PcgwHdr.TryGetValue(game.Id, out var entry) && PcgwClient.IsHdr(entry.Hdr);

        /// <summary>Games 分頁每列的附註。呼叫端持有 Sync。</summary>
        private string PcgwNote(LibraryGame game)
        {
            if (!Config.PcgwHdr.TryGetValue(game.Id, out var entry)) return string.Empty;
            if (PcgwClient.IsHdr(entry.Hdr)) return "  ·  HDR (PCGamingWiki)";
            return entry.Hdr == "hackable" ? "  ·  HDR needs a mod" : string.Empty;
        }

        /// <summary>Games 分頁上方的統計：支援 HDR 的款數與已查過的款數。</summary>
        public (int Hdr, int Checked) PcgwCounts()
        {
            lock (Sync)
            {
                var entries = (Config.LibraryGames ?? new List<LibraryGame>())
                    .Select(g => Config.PcgwHdr.TryGetValue(g.Id, out var e) ? e : null).Where(e => e != null).ToList();
                return (entries.Count(e => PcgwClient.IsHdr(e!.Hdr)), entries.Count);
            }
        }

        public void SetAutoHdrForPcgw(bool enabled)
        {
            lock (Sync)
            {
                Config.AutoHdrForPcgw = enabled;
                InvalidateSnapshot();
                Save();
            }
            Log("INFO", $"PCGamingWiki HDR: {(enabled ? "on" : "off")} – games set by hand are not affected.");
            if (enabled) UpdatePcgwInBackground();
        }

        /// <summary>在背景查還沒查過或過期的遊戲；立刻返回。遊戲庫更新後和每 6 小時呼叫。</summary>
        public void UpdatePcgwInBackground()
        {
            _pcgwTimer ??= new Timer(_ => UpdatePcgwInBackground(), null, TimeSpan.FromHours(6), TimeSpan.FromHours(6));
            if (Interlocked.Exchange(ref _pcgwBusy, 1) == 1) return;
            _ = Task.Run(async () =>
            {
                try { await UpdatePcgwAsync(); }
                catch (Exception ex) { Log("SCAN", $"PCGamingWiki lookup failed, will try again later: {ex.Message}"); }
                finally { Interlocked.Exchange(ref _pcgwBusy, 0); }
            });
        }

        private async Task UpdatePcgwAsync()
        {
            List<(string Id, string Name)> due;
            lock (Sync)
            {
                if (!Config.AutoHdrForPcgw) return;
                var cutoff = DateTime.UtcNow.AddDays(-PcgwRefreshDays);
                due = (Config.LibraryGames ?? new List<LibraryGame>())
                    .Where(g => !Config.PcgwHdr.TryGetValue(g.Id, out var e) || e.Name != g.Name || e.CheckedUtc < cutoff)
                    .Select(g => (g.Id, g.Name)).ToList();
            }
            if (due.Count == 0) return;

            // 分批查、每批查完就存。原本整份清單查完才存，中途斷線或網站回錯誤就整批丟掉，
            // 下次又從頭查起；遊戲多時可能永遠查不完。現在斷在哪一批，之前的結果都已經存好。
            var hdr = new List<string>();
            var unknown = new List<string>();
            int done = 0;
            string? stoppedBy = null;
            foreach (var batch in due.Chunk(PcgwGamesPerSave))
            {
                Dictionary<string, PcgwResult> found;
                try { found = await PcgwClient.LookupAsync(batch, CancellationToken.None); }   // 網路，不持有鎖
                catch (Exception ex) { stoppedBy = ex.Message; break; }

                lock (Sync)
                {
                    foreach (var (id, name) in batch)
                        if (found.TryGetValue(id, out var r))
                            Config.PcgwHdr[id] = new PcgwEntry { Name = name, Hdr = r.Hdr, Page = r.Page, CheckedUtc = DateTime.UtcNow };
                    InvalidateSnapshot();
                    Save();
                }
                done += batch.Length;
                hdr.AddRange(batch.Where(g => found.TryGetValue(g.Id, out var r) && PcgwClient.IsHdr(r.Hdr)).Select(g => g.Name));
                unknown.AddRange(batch.Where(g => !found.TryGetValue(g.Id, out var r) || r.Hdr.Length == 0).Select(g => g.Name));
            }

            if (done > 0)
            {
                Log("SCAN", $"PCGamingWiki: {done} games checked, {hdr.Count} support HDR: {string.Join(", ", hdr)}" +
                            (unknown.Count > 0 ? $". Not found: {string.Join(", ", unknown)}" : string.Empty));
                LibraryChanged?.Invoke(this, EventArgs.Empty);
            }
            if (stoppedBy != null)
                Log("SCAN", $"PCGamingWiki lookup stopped after {done} of {due.Count} games, the rest will be tried later: {stoppedBy}");
        }
    }
}
