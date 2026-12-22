using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RevitMCP.Core
{
    /// <summary>
    /// 面積計畫工具（#173，實驗性）的純邏輯：編號折疊與自然排序、位置分排、重編號計畫（含兩階段互換）、
    /// 種子點（奇偶規則＋掃描線最寬區間）、邊界線鍵、重複面積保留規則、分類代號字母。
    /// 方法定義於 domain/area-scheme-management.md。本類別不引用任何 Revit 型別，
    /// 由 tests/RevitMCP.Tests.AreaPlan 直接編譯原始檔離線測試。
    /// 座標一律為 mm。
    /// </summary>
    internal static class AreaPlanLogic
    {
        // ───────────────────────── 編號：折疊鍵與自然排序（§5 第 4 點） ─────────────────────────

        /// <summary>「同一個編號」的唯一定義：NFKC 正規化、去除所有空白、轉大寫。null 視為空字串。</summary>
        internal static string FoldNumber(string number)
        {
            if (string.IsNullOrEmpty(number)) return "";
            string n = number.Normalize(NormalizationForm.FormKC);
            var sb = new StringBuilder(n.Length);
            foreach (char c in n)
                if (!char.IsWhiteSpace(c)) sb.Append(c);
            return sb.ToString().ToUpperInvariant();
        }

        /// <summary>
        /// 自然排序比較（在折疊鍵上比）：連續數字段依數值比（A2 &lt; A10），其餘依序數比。
        /// 數值相同但前導零不同（A01 vs A1）以較短者在前，再以原字串序數比，保證全序穩定。
        /// </summary>
        internal static int NaturalCompare(string a, string b)
        {
            string x = FoldNumber(a), y = FoldNumber(b);
            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                bool dx = IsAsciiDigit(x[i]), dy = IsAsciiDigit(y[j]);
                if (dx && dy)
                {
                    int si = i, sj = j;
                    while (i < x.Length && IsAsciiDigit(x[i])) i++;
                    while (j < y.Length && IsAsciiDigit(y[j])) j++;
                    string nx = x.Substring(si, i - si).TrimStart('0');
                    string ny = y.Substring(sj, j - sj).TrimStart('0');
                    if (nx.Length != ny.Length) return nx.Length < ny.Length ? -1 : 1;
                    int c = string.CompareOrdinal(nx, ny);
                    if (c != 0) return c < 0 ? -1 : 1;
                    int lx = i - si, ly = j - sj;
                    if (lx != ly) return lx < ly ? -1 : 1;
                }
                else
                {
                    if (x[i] != y[j]) return x[i] < y[j] ? -1 : 1;
                    i++; j++;
                }
            }
            if (i < x.Length) return 1;
            if (j < y.Length) return -1;
            int tie = string.CompareOrdinal(a ?? "", b ?? "");
            return tie < 0 ? -1 : tie > 0 ? 1 : 0;
        }

        private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

        /// <summary>前綴＋補零序號；前綴中的 {level} 換成樓層名稱。</summary>
        internal static string FormatNumber(string prefix, string levelName, long value, int digits)
        {
            string p = (prefix ?? "").Replace("{level}", levelName ?? "");
            string d = value.ToString(CultureInfo.InvariantCulture);
            if (digits > 0 && d.Length < digits) d = d.PadLeft(digits, '0');
            return p + d;
        }

        // ───────────────────────── 位置排序（§5 第 2、3 點） ─────────────────────────

        internal sealed class OrderItem
        {
            public string Id;
            public bool HasPosition;
            public double X;
            public double Y;
            public string Number;
            public string Name;
            public double Area;
        }

        /// <summary>
        /// 位置排序。rows：依 Y 由大到小分排（上→下），排內依 X 由小到大（左→右）；
        /// columns：依 X 由小到大分欄（左→右），欄內依 Y 由大到小（上→下）。
        /// 分排錨點取該排第一個成員的座標，不跟前一筆比（避免容差鏈式漂移）。
        /// 沒有座標（未放置）的項目不丟掉，依編號自然序附在最後。
        /// </summary>
        internal static List<OrderItem> OrderByPosition(IEnumerable<OrderItem> items, bool columns, double toleranceMm)
        {
            var list = (items ?? Enumerable.Empty<OrderItem>()).ToList();
            var placed = list.Where(i => i.HasPosition).ToList();
            var unplaced = list.Where(i => !i.HasPosition).ToList();
            unplaced.Sort((a, b) => TieBreak(a, b, NaturalCompare(a.Number, b.Number)));

            Func<OrderItem, double> primary = columns ? (Func<OrderItem, double>)(i => i.X) : (i => -i.Y);
            Func<OrderItem, double> secondary = columns ? (Func<OrderItem, double>)(i => -i.Y) : (i => i.X);

            var sorted = placed.OrderBy(primary).ThenBy(secondary).ThenBy(i => i.Id, StringComparer.Ordinal).ToList();
            var bands = new List<List<OrderItem>>();
            double anchor = 0;
            foreach (var it in sorted)
            {
                double v = primary(it);
                if (bands.Count == 0 || Math.Abs(v - anchor) > toleranceMm)
                {
                    bands.Add(new List<OrderItem>());
                    anchor = v;
                }
                bands[bands.Count - 1].Add(it);
            }

            var result = new List<OrderItem>();
            foreach (var band in bands)
                result.AddRange(band.OrderBy(secondary).ThenBy(i => i.Id, StringComparer.Ordinal));
            result.AddRange(unplaced);
            return result;
        }

        /// <summary>依 sortBy 排序：position / number / name / area（面積由大到小）。未放置者一律在最後。</summary>
        internal static List<OrderItem> Order(IEnumerable<OrderItem> items, string sortBy, bool columns, double toleranceMm)
        {
            var list = (items ?? Enumerable.Empty<OrderItem>()).ToList();
            switch ((sortBy ?? "position").Trim().ToLowerInvariant())
            {
                case "position":
                    return OrderByPosition(list, columns, toleranceMm);
                case "number":
                case "name":
                case "area":
                    {
                        string key = sortBy.Trim().ToLowerInvariant();
                        Comparison<OrderItem> cmp = (a, b) =>
                        {
                            if (a.HasPosition != b.HasPosition) return a.HasPosition ? -1 : 1;
                            int c;
                            if (key == "number") c = NaturalCompare(a.Number, b.Number);
                            else if (key == "name") c = NaturalCompare(a.Name, b.Name);
                            else c = -a.Area.CompareTo(b.Area);
                            return TieBreak(a, b, c);
                        };
                        list.Sort(cmp);
                        return list;
                    }
                default:
                    throw new ArgumentException($"sortBy 只接受 position / number / name / area，收到 '{sortBy}'。");
            }
        }

        private static int TieBreak(OrderItem a, OrderItem b, int c)
        {
            if (c != 0) return c;
            return string.CompareOrdinal(a.Id ?? "", b.Id ?? "");
        }

        // ───────────────────────── 重編號計畫（§5 第 5、6 點） ─────────────────────────

        internal sealed class RenumberEntry
        {
            public string Id;
            public string OldNumber;
            public string NewNumber;
        }

        internal sealed class RenumberPlan
        {
            public List<RenumberEntry> Changes = new List<RenumberEntry>();
            public List<RenumberEntry> Unchanged = new List<RenumberEntry>();
            /// <summary>無法執行的原因；非空時整批拒絕。</summary>
            public List<string> Conflicts = new List<string>();
            public bool NeedsTwoPhase;
            /// <summary>兩階段時每筆變更的暫時編號（與 Changes 同序）。</summary>
            public List<string> TempNumbers = new List<string>();
        }

        /// <summary>
        /// 建立重編號計畫。entries 為本次範圍內每筆的舊號與新號；outsideNumbers 為「同一唯一性範圍內、但不在本次範圍」的既有編號。
        /// 規則：新號（折疊後）彼此重複 → 拒絕；新號被範圍外的 Area 占用 → 拒絕（調整順序無法解決）；
        /// 某筆的新號目前被同批另一筆持有 → 需要兩階段（先全部改暫時號，再改最終號）。
        /// 暫時號的標記字串會延長到與任何既有編號（範圍內外）的折疊鍵都不衝突。
        /// </summary>
        internal static RenumberPlan PlanRenumber(IList<RenumberEntry> entries, IEnumerable<string> outsideNumbers)
        {
            var plan = new RenumberPlan();
            var outside = new HashSet<string>((outsideNumbers ?? Enumerable.Empty<string>()).Select(FoldNumber).Where(s => s.Length > 0), StringComparer.Ordinal);

            var seenTargets = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var e in entries)
            {
                string t = FoldNumber(e.NewNumber);
                if (t.Length == 0) { plan.Conflicts.Add($"Area {e.Id}：新編號為空。"); continue; }
                string prev;
                if (seenTargets.TryGetValue(t, out prev))
                    plan.Conflicts.Add($"Area {e.Id} 與 Area {prev} 的新編號相同（{e.NewNumber}）。若跨樓層連號重起，請在 prefix 使用 {{level}}。");
                else
                    seenTargets[t] = e.Id;
                if (outside.Contains(t))
                    plan.Conflicts.Add($"Area {e.Id} 的新編號 {e.NewNumber} 已被本次範圍外的 Area 使用；調整寫入順序無法解決，請先處理該 Area 或改用其他前綴。");
            }

            foreach (var e in entries)
            {
                if (FoldNumber(e.OldNumber) == FoldNumber(e.NewNumber) && string.Equals(e.OldNumber ?? "", e.NewNumber ?? "", StringComparison.Ordinal))
                    plan.Unchanged.Add(e);
                else
                    plan.Changes.Add(e);
            }

            // 某筆的目標號目前被同批「另一筆」持有 → 兩階段
            var currentHolders = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var e in entries)
            {
                string o = FoldNumber(e.OldNumber);
                if (o.Length == 0) continue;
                List<string> l;
                if (!currentHolders.TryGetValue(o, out l)) currentHolders[o] = l = new List<string>();
                l.Add(e.Id);
            }
            foreach (var e in plan.Changes)
            {
                List<string> holders;
                if (currentHolders.TryGetValue(FoldNumber(e.NewNumber), out holders) && holders.Any(h => h != e.Id))
                {
                    plan.NeedsTwoPhase = true;
                    break;
                }
            }

            if (plan.NeedsTwoPhase)
            {
                var all = new HashSet<string>(outside, StringComparer.Ordinal);
                foreach (var e in entries) { all.Add(FoldNumber(e.OldNumber)); all.Add(FoldNumber(e.NewNumber)); }
                plan.TempNumbers = MakeTempNumbers(plan.Changes.Count, all);
            }
            return plan;
        }

        /// <summary>暫時編號：標記 + 序號。標記從 "~TMP" 起，遇到任何既有編號以標記開頭就再延長一個 "~"。</summary>
        internal static List<string> MakeTempNumbers(int count, ICollection<string> existingFolded)
        {
            string marker = "~TMP";
            while (existingFolded.Any(s => s != null && s.StartsWith(FoldNumber(marker), StringComparison.Ordinal)))
                marker = "~" + marker;
            var list = new List<string>(count);
            for (int i = 1; i <= count; i++) list.Add(marker + i.ToString(CultureInfo.InvariantCulture));
            return list;
        }

        // ───────────────────────── 種子點（§4.2 第 1–3 點） ─────────────────────────

        /// <summary>
        /// 奇偶規則一次對所有迴圈判斷（洞內回傳 false）。射線往 +X，邊採半開區間 [ymin, ymax)，
        /// 通過共用頂點只計一次。
        /// </summary>
        internal static bool PointInLoops(double x, double y, IList<IList<double[]>> loops)
        {
            if (loops == null) return false;
            bool inside = false;
            foreach (var loop in loops)
            {
                if (loop == null || loop.Count < 3) continue;
                int n = loop.Count;
                for (int i = 0, j = n - 1; i < n; j = i++)
                {
                    double xi = loop[i][0], yi = loop[i][1];
                    double xj = loop[j][0], yj = loop[j][1];
                    if ((yi > y) != (yj > y))
                    {
                        double xCross = xj + (y - yj) * (xi - xj) / (yi - yj);
                        if (x < xCross) inside = !inside;
                    }
                }
            }
            return inside;
        }

        /// <summary>
        /// 不用重心的內部點：在「相鄰兩個相異頂點高度」的中間取水平掃描線（避開頂點退化），
        /// 以奇偶規則切出內部區間，取所有掃描線中最寬區間的中點。找不到回傳 null。
        /// </summary>
        internal static double[] ScanlineSeed(IList<IList<double[]>> loops)
        {
            if (loops == null) return null;
            var ys = loops.Where(l => l != null).SelectMany(l => l).Select(p => p[1]).Distinct().OrderBy(v => v).ToList();
            double bestWidth = 0;
            double[] best = null;
            for (int k = 0; k + 1 < ys.Count; k++)
            {
                if (ys[k + 1] - ys[k] < 1e-6) continue;
                double y = (ys[k] + ys[k + 1]) / 2.0;
                var xs = new List<double>();
                foreach (var loop in loops)
                {
                    if (loop == null || loop.Count < 3) continue;
                    int n = loop.Count;
                    for (int i = 0, j = n - 1; i < n; j = i++)
                    {
                        double yi = loop[i][1], yj = loop[j][1];
                        if ((yi > y) != (yj > y))
                            xs.Add(loop[j][0] + (y - yj) * (loop[i][0] - loop[j][0]) / (yi - yj));
                    }
                }
                xs.Sort();
                for (int m = 0; m + 1 < xs.Count; m += 2)
                {
                    double w = xs[m + 1] - xs[m];
                    if (w > bestWidth)
                    {
                        bestWidth = w;
                        best = new[] { (xs[m] + xs[m + 1]) / 2.0, y };
                    }
                }
            }
            return best;
        }

        /// <summary>優先用定位點（必須真的在多邊形內），否則用掃描線種子。source 回報 "location" / "scanline" / "none"。</summary>
        internal static double[] ChooseSeed(double[] locationPoint, IList<IList<double[]>> loops, out string source)
        {
            if (locationPoint != null && PointInLoops(locationPoint[0], locationPoint[1], loops))
            {
                source = "location";
                return locationPoint;
            }
            var s = ScanlineSeed(loops);
            source = s == null ? "none" : "scanline";
            return s;
        }

        // ───────────────────────── 邊界線鍵（§7） ─────────────────────────

        /// <summary>
        /// 邊界線的幾何鍵：起點、沿曲線長度一半的中點、終點，量化到 toleranceMm 格；方向正規化（A→B 與 B→A 同鍵）。
        /// 取三點是因為朝相反方向鼓出的兩條弧端點相同。
        /// </summary>
        internal static string SegmentKey(double[] start, double[] mid, double[] end, double toleranceMm)
        {
            if (toleranceMm <= 0) toleranceMm = 1.0;
            string s = Q(start, toleranceMm), m = Q(mid, toleranceMm), e = Q(end, toleranceMm);
            string fwd = s + "|" + m + "|" + e;
            string rev = e + "|" + m + "|" + s;
            return string.CompareOrdinal(fwd, rev) <= 0 ? fwd : rev;
        }

        private static string Q(double[] p, double tol)
        {
            long x = (long)Math.Round(p[0] / tol);
            long y = (long)Math.Round(p[1] / tol);
            return x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture);
        }

        // ───────────────────────── 重複面積（§8.1） ─────────────────────────

        internal sealed class DuplicateMember
        {
            public long Id;
            public bool HasData;
        }

        internal sealed class DuplicateDecision
        {
            public List<long> Members = new List<long>();
            /// <summary>保留者；null 表示整組不動。</summary>
            public long? KeepId;
            public List<long> DeleteIds = new List<long>();
            public string Reason;
        }

        /// <summary>
        /// 一組重複面積的保留規則：恰一筆有編號或名稱 → 保留它；兩筆以上有資料 → 整組不動；
        /// 都沒有資料 → 保留 ElementId 最小者（任意但穩定，重跑收斂）。
        /// </summary>
        internal static DuplicateDecision DecideDuplicateGroup(IList<DuplicateMember> group)
        {
            var d = new DuplicateDecision();
            var members = group.GroupBy(m => m.Id).Select(g => new DuplicateMember { Id = g.Key, HasData = g.Any(x => x.HasData) }).OrderBy(m => m.Id).ToList();
            d.Members = members.Select(m => m.Id).ToList();
            if (members.Count < 2)
            {
                d.Reason = "群組少於兩個 Area，不需處理。";
                return d;
            }
            var withData = members.Where(m => m.HasData).ToList();
            if (withData.Count >= 2)
            {
                d.Reason = $"{withData.Count} 個 Area 帶編號或名稱，刪哪個都會失去資料，整組不動。";
                return d;
            }
            long keep = withData.Count == 1 ? withData[0].Id : members[0].Id;
            d.KeepId = keep;
            d.DeleteIds = members.Where(m => m.Id != keep).Select(m => m.Id).ToList();
            d.Reason = withData.Count == 1 ? "唯一帶編號或名稱者保留。" : "都沒有編號與名稱，保留 ElementId 最小者。";
            return d;
        }

        /// <summary>把有共同成員的警告群組合併成連通分量（避免兩則重疊的警告各自刪掉對方的保留者）。</summary>
        internal static List<List<long>> MergeGroups(IEnumerable<IEnumerable<long>> groups)
        {
            var parent = new Dictionary<long, long>();
            Func<long, long> find = null;
            find = v =>
            {
                long p;
                if (!parent.TryGetValue(v, out p)) { parent[v] = v; return v; }
                if (p == v) return v;
                long r = find(p);
                parent[v] = r;
                return r;
            };
            foreach (var g in groups)
            {
                var ids = g.Distinct().ToList();
                if (ids.Count == 0) continue;
                long root = find(ids[0]);
                foreach (var id in ids.Skip(1))
                {
                    long r = find(id);
                    if (r != root) parent[r] = root;
                }
            }
            return parent.Keys.GroupBy(k => find(k)).Select(g => g.OrderBy(v => v).ToList()).OrderBy(g => g[0]).ToList();
        }

        // ───────────────────────── 列式分類代號（§9） ─────────────────────────

        /// <summary>
        /// 分類 → 代號字母。overrides 先用；未對應的分類依自然序給「第一個未被使用」的字母（A–Z，用完後 AA、AB…），
        /// 同一組分類每次得到同一組字母，未對應的分類不會被丟掉。
        /// </summary>
        internal static Dictionary<string, string> AssignCategoryLetters(IEnumerable<string> categories, IDictionary<string, string> overrides)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var used = new HashSet<string>(StringComparer.Ordinal);
            var cats = (categories ?? Enumerable.Empty<string>()).Select(c => c ?? "").Distinct(StringComparer.Ordinal).ToList();
            cats.Sort(NaturalCompare);
            if (overrides != null)
            {
                foreach (var c in cats)
                {
                    string letter;
                    if (overrides.TryGetValue(c, out letter) && !string.IsNullOrWhiteSpace(letter))
                    {
                        result[c] = letter.Trim();
                        used.Add(letter.Trim());
                    }
                }
            }
            int next = 0;
            foreach (var c in cats)
            {
                if (result.ContainsKey(c)) continue;
                string candidate;
                do { candidate = LetterName(next++); } while (used.Contains(candidate));
                result[c] = candidate;
                used.Add(candidate);
            }
            return result;
        }

        /// <summary>0→A … 25→Z，26→AA …</summary>
        internal static string LetterName(int index)
        {
            var sb = new StringBuilder();
            int n = index + 1;
            while (n > 0)
            {
                int r = (n - 1) % 26;
                sb.Insert(0, (char)('A' + r));
                n = (n - 1) / 26;
            }
            return sb.ToString();
        }

        internal sealed class FormulaGroupItem
        {
            public string Id;
            public string Unit;
            public string Category;
        }

        /// <summary>
        /// 依「戶別 × 分類」排序並給代號：戶別自然序、分類自然序、組內依輸入順序；
        /// 同一字母的序號跨戶別連續（A1 戶居室 H1–H3，A2 戶接 H4–H6）。回傳 Id → 代號。
        /// </summary>
        internal static List<KeyValuePair<string, string>> AssignFormulaCodes(IList<FormulaGroupItem> items, IDictionary<string, string> letters)
        {
            var indexed = items.Select((it, i) => new { it, i }).ToList();
            indexed.Sort((a, b) =>
            {
                int c = NaturalCompare(a.it.Unit, b.it.Unit);
                if (c != 0) return c;
                c = NaturalCompare(a.it.Category, b.it.Category);
                if (c != 0) return c;
                return a.i.CompareTo(b.i);
            });
            var counters = new Dictionary<string, int>(StringComparer.Ordinal);
            var result = new List<KeyValuePair<string, string>>();
            foreach (var x in indexed)
            {
                string letter;
                if (letters == null || !letters.TryGetValue(x.it.Category ?? "", out letter)) letter = "?";
                int n;
                counters.TryGetValue(letter, out n);
                n++;
                counters[letter] = n;
                result.Add(new KeyValuePair<string, string>(x.it.Id, letter + n.ToString(CultureInfo.InvariantCulture)));
            }
            return result;
        }

        // ───────────────────────── 輸出檔路徑 ─────────────────────────

        /// <summary>
        /// 檢查輸出 .xlsx 路徑：必須是絕對路徑、副檔名 .xlsx。存在與否由呼叫端以檔案系統判斷（這裡只做字串規則）。
        /// 回傳 null 表示可用，否則為錯誤訊息。
        /// </summary>
        internal static string ValidateXlsxPathShape(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "路徑為空。";
            if (!System.IO.Path.IsPathRooted(path)) return $"必須是絕對路徑，收到 '{path}'。";
            if (!string.Equals(System.IO.Path.GetExtension(path), ".xlsx", StringComparison.OrdinalIgnoreCase))
                return $"副檔名必須是 .xlsx，收到 '{path}'。";
            return null;
        }

        /// <summary>Excel 工作表名稱：去掉 []:*?/\、截到 31 字，與已用名稱重複時加 (2)、(3)…</summary>
        internal static string SafeSheetName(string name, ICollection<string> used)
        {
            var sb = new StringBuilder();
            foreach (char c in name ?? "")
                if ("[]:*?/\\".IndexOf(c) < 0) sb.Append(c);
            string baseName = sb.ToString().Trim().Trim('\'');
            if (baseName.Length == 0) baseName = "Sheet";
            if (baseName.Length > 31) baseName = baseName.Substring(0, 31);
            string candidate = baseName;
            int k = 2;
            while (used.Any(u => string.Equals(u, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                string suffix = "(" + k.ToString(CultureInfo.InvariantCulture) + ")";
                candidate = (baseName.Length + suffix.Length > 31 ? baseName.Substring(0, 31 - suffix.Length) : baseName) + suffix;
                k++;
            }
            used.Add(candidate);
            return candidate;
        }
    }
}
