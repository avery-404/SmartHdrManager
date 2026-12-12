// AutoHDR：向 PCGamingWiki 查遊戲支不支援 HDR。
// 只用一般的 MediaWiki API 讀遊戲條目的內容（匿名、不需帳號）；不使用需要登入的 cargoquery。
// 送出去的資料只有遊戲名稱。這個檔案不依賴引擎，可以單獨編譯測試。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SmartHdrManager
{
    /// <summary>查詢結果。Hdr 是條目的 hdr 欄位（true / limited / always on / hackable / false / unknown），空字串 = 找不到條目。</summary>
    internal sealed record PcgwResult(string Hdr, string Page);

    internal static class PcgwClient
    {
        private const string Api = "https://www.pcgamingwiki.com/w/api.php?format=json&formatversion=2&action=query&";
        private const int MinRequestGapMs = 1100;   // 網站限制每分鐘 60 次
        private const int PagesPerRequest = 20;     // 條目很長，一次不要拿太多

        private static readonly HttpClient Http = CreateClient();
        private static DateTime _lastRequestUtc = DateTime.MinValue;

        // 遊戲庫的名稱和條目名稱差太多、搜尋也認不出來的幾款
        private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["特戰英豪"] = "Valorant",
            ["Star Rail"] = "Honkai: Star Rail",
            ["GTAV Enhanced"] = "Grand Theft Auto V Enhanced",
        };

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SmartHdrManager-AutoHDR/1.0");
            return client;
        }

        /// <summary>這個 hdr 欄位值要不要自動開 HDR。hackable 需要裝模組，沒裝就開 HDR 畫面會泛白，所以不算。</summary>
        public static bool IsHdr(string value) => value is "true" or "limited" or "always on";

        /// <summary>一批查完。回傳的 key 是遊戲庫 id；查詢失敗會丟例外（呼叫端下次再試）。</summary>
        public static async Task<Dictionary<string, PcgwResult>> LookupAsync(IReadOnlyList<(string Id, string Name)> games, CancellationToken ct)
        {
            var results = new Dictionary<string, PcgwResult>();

            // 第一輪：用名稱直接讀條目（網站的重新導向會處理常見別名）
            var wanted = games.ToDictionary(g => g.Id, g => TitleFor(g.Name));
            var pages = await FetchPagesAsync(wanted.Values.Where(t => t.Length > 0).Distinct().ToList(), ct);
            var missing = new List<(string Id, string Name)>();
            foreach (var game in games)
            {
                if (pages.TryGetValue(wanted[game.Id], out var page) && AppIdMatches(game.Id, page.Text))
                    results[game.Id] = new PcgwResult(HdrField(page.Text), page.Title);
                else
                    missing.Add(game);
            }

            // 第二輪：沒對到的用搜尋；Steam 遊戲要求 AppID 一致，其他要求標題去掉符號後相同
            foreach (var game in missing)
            {
                var titles = wanted[game.Id].Length > 0 ? await SearchAsync(wanted[game.Id], ct) : new List<string>();
                var candidates = titles.Count > 0 ? await FetchPagesAsync(titles, ct) : new Dictionary<string, (string Title, string Text)>();
                var steamId = SteamAppId(game.Id);
                var hit = candidates.Values.FirstOrDefault(p => steamId != null
                    ? AppIds(p.Text).Contains(steamId)
                    : Key(p.Title) == Key(wanted[game.Id]));
                results[game.Id] = hit.Title != null ? new PcgwResult(HdrField(hit.Text), hit.Title) : new PcgwResult(string.Empty, string.Empty);
            }
            return results;
        }

        // ---- 名稱與欄位解析 ----

        private static string TitleFor(string name)
        {
            if (Aliases.TryGetValue(name, out var alias)) return alias;
            string clean = Regex.Replace(name, @"[®™©]", "");       // 商標符號直接刪掉，留空格會對不到條目
            clean = Regex.Replace(clean, @"[\[\]{}|#<>]", " ");     // 條目標題不能有的字元
            return Regex.Replace(clean, @"\s+", " ").Trim();
        }

        private static string Key(string title) => new string(title.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        private static string? SteamAppId(string libraryId) =>
            libraryId.StartsWith("steam:", StringComparison.OrdinalIgnoreCase) ? libraryId.Substring(6) : null;

        private static HashSet<string> AppIds(string wikitext) =>
            Regex.Matches(wikitext, @"\|\s*steam appid(?:\s+side)?\s*=\s*([^\n|}<]*)", RegexOptions.IgnoreCase)
                 .SelectMany(m => Regex.Matches(m.Groups[1].Value, @"\d+").Select(d => d.Value))
                 .ToHashSet();

        // 同名不同作（例如重製版）靠 Steam AppID 分辨；條目沒寫 AppID 就不擋
        private static bool AppIdMatches(string libraryId, string wikitext)
        {
            var id = SteamAppId(libraryId);
            if (id == null) return true;
            var ids = AppIds(wikitext);
            return ids.Count == 0 || ids.Contains(id);
        }

        private static string HdrField(string wikitext)
        {
            var m = Regex.Match(wikitext, @"\|\s*hdr\s*=\s*([^\n|}<]*)", RegexOptions.IgnoreCase);
            string value = m.Success ? m.Groups[1].Value.Trim().ToLowerInvariant() : string.Empty;
            return value.Length > 0 ? value : "unknown";
        }

        // ---- 網路 ----

        private static async Task<JsonElement> GetAsync(string query, CancellationToken ct)
        {
            var wait = _lastRequestUtc.AddMilliseconds(MinRequestGapMs) - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            _lastRequestUtc = DateTime.UtcNow;

            using var response = await Http.GetAsync(Api + query, ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("error", out var error))
                throw new InvalidOperationException("PCGamingWiki: " + error.GetProperty("code").GetString());
            return doc.RootElement.Clone();
        }

        private static async Task<List<string>> SearchAsync(string text, CancellationToken ct)
        {
            var root = await GetAsync("list=search&srlimit=10&srnamespace=0&srsearch=" + Uri.EscapeDataString(text), ct);
            return root.TryGetProperty("query", out var q) && q.TryGetProperty("search", out var hits)
                ? hits.EnumerateArray().Select(h => h.GetProperty("title").GetString()!).ToList()
                : new List<string>();
        }

        /// <summary>讀條目原始碼。回傳的 key 是「要求的標題」，Title 是重新導向後的實際標題。</summary>
        private static async Task<Dictionary<string, (string Title, string Text)>> FetchPagesAsync(List<string> titles, CancellationToken ct)
        {
            var result = new Dictionary<string, (string Title, string Text)>();
            foreach (var chunk in titles.Chunk(PagesPerRequest))
            {
                var root = await GetAsync("prop=revisions&rvprop=content&rvslots=main&redirects=1&titles=" +
                                          Uri.EscapeDataString(string.Join("|", chunk)), ct);
                if (!root.TryGetProperty("query", out var q)) continue;

                // 網站可能先正規化、再重新導向標題
                var moved = new Dictionary<string, string>();
                foreach (string list in new[] { "normalized", "redirects" })
                    if (q.TryGetProperty(list, out var items))
                        foreach (var item in items.EnumerateArray())
                            moved[item.GetProperty("from").GetString()!] = item.GetProperty("to").GetString()!;

                var byTitle = new Dictionary<string, string>();
                foreach (var page in q.GetProperty("pages").EnumerateArray())
                    if (page.TryGetProperty("revisions", out var revisions))
                        byTitle[page.GetProperty("title").GetString()!] =
                            revisions[0].GetProperty("slots").GetProperty("main").GetProperty("content").GetString() ?? string.Empty;

                foreach (string asked in chunk)
                {
                    string title = asked;
                    for (int i = 0; i < 3 && moved.TryGetValue(title, out var next); i++) title = next;
                    if (byTitle.TryGetValue(title, out var text)) result[asked] = (title, text);
                }
            }
            return result;
        }
    }
}
