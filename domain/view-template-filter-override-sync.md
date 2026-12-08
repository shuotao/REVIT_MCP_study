---
name: view-template-filter-override-sync
description: "視圖樣板篩選器圖形覆寫同步方法：把一個樣板中指定篩選器的投影/表面與切割覆寫，一致地套用到多個同類樣板。當使用者提到視圖樣板、view template、篩選器、filter、圖形覆寫、投影切割覆寫、樣板一致化、filter override、全樓層樣板統一時觸發。"
metadata:
  version: "0.3"
  updated: "2026-12-09"
  created: "2026-08-03"
  contributors:
    - "SEven777-a (原始實作 — fork 收編)"
  references: []  # TODO: 補 Revit API OverrideGraphicSettings / View.GetFilterOverrides 文件連結
  related:
    - element-coloring-workflow.md
    - element-query-workflow.md
  referenced_by: []
  tags: [視圖樣板, view-template, 篩選器, filter, 圖形覆寫, override, 投影, 切割, 樣板一致化]
---

# 視圖樣板篩選器圖形覆寫同步方法

> **驗證狀態**（2026-12-09，Revit 2025，Autodesk 範例模型）：dryRun 預測的變更與實際結果一致；實際複製一個篩選器後，目標樣板上的覆寫與來源逐欄位相同。**`overwriteExisting` 與 `copyVisibility` 路徑尚未實測。** 首次使用其他路徑請先在測試模型（不存檔）上驗證。


## 📋 概述

Revit 的**篩選器（Filter / `ParameterFilterElement`）本身是專案共用**的物件，但每個篩選器的**圖形覆寫（投影/表面、切割）是綁在各個視圖樣板身上**的：同一個篩選器在 A 樣板可以顯示紅色、在 B 樣板可以顯示灰色。

本方法說明如何把**來源樣板中指定篩選器的覆寫設定**，一致地複製到**一個或多個目標樣板**，達到全案（例如全樓層同類圖）樣板顯示一致，避免逐一手動重打覆寫值。

## 🎯 適用場景

- 多個同類樣板（例如全樓層平面/剖面）要套用一致的篩選器顯示。篩選器不限類別——牆、門窗、管線系統、開口、任何以參數/類別定義的篩選器皆適用。
- 某樣板已調好一組篩選器的顯示，想把它當「範本」推到其他樣板。
- 樣板數量多、篩選器多，手動維護容易漏設或設錯。

## ⚠️ 前置概念（動手前先讀）

1. **篩選器 vs 覆寫是兩件事**
   - 篩選器 = 專案層級物件（一份，全樣板共用）。
   - 覆寫 = 每個樣板對該篩選器各自的圖形設定（投影/表面、切割、可見性）。
   - 本方法搬的是**覆寫**，不是重建篩選器。

2. **要搬的覆寫內容（每個篩選器）**
   - **投影/表面（Projection/Surface）**：線（顏色、線寬、線型）、表面填實圖案（前景/背景圖案＋顏色）、透明度。
   - **切割（Cut）**：線（顏色、線寬、線型）、切割填實圖案（前景/背景圖案＋顏色）。
   - **可見性（Visibility）**：該篩選器在樣板中的顯示/隱藏開關（視需要一併搬）。
   - **半色調（Halftone）**：視需要。

3. **同專案 vs 跨專案（重要邊界）**
   - **同專案**：篩選器與圖案/線型都是同一批 `ElementId`，可直接搬，最單純。**建議先只支援此情境。**
   - **跨專案**：目標專案必須**先有同一個篩選器**（用「傳輸專案標準 / Transfer Project Standards」帶過去），否則本方法只處理覆寫、不建立篩選器；而且覆寫裡的**填實圖案、線型是 `ElementId`**，跨專案對不上，需另做「名稱對應」。此為進階情境，預設不涵蓋。

## 🔧 作業流程（AI 執行步驟）

### Step 1 — 鎖定來源與篩選器
1. 用 `get_view_templates` 取得所有樣板，確認**來源樣板**的 ElementId 與名稱。
2. 與使用者確認要搬的**篩選器清單**（以名稱指定，可讀性高；必要時輔以 filter ElementId 以防改名）。
3. 讀出來源樣板中這些篩選器的覆寫細節（投影/表面、切割、可見性），列給使用者核對。

> 唯讀讀取覆寫細節，是低風險且可獨立使用的步驟；也可作為後續寫入前的 dry-run 預覽來源。

### Step 2 — 鎖定目標樣板
1. 確認**目標樣板清單**（一或多個 ElementId）。
2. 可選：支援以「樣板名稱規則（前綴/後綴 pattern）」批次選取同類樣板，減少人工挑選。
3. 排除「來源＝目標」的情形（no-op）。

### Step 3 — 決定衝突處理策略
對每個「目標樣板 × 篩選器」判斷：
- 目標樣板**尚未套用**該篩選器 → 先加入該篩選器，再套覆寫（記為 `AddedNew`）。
- 目標樣板**已套用**該篩選器 →
  - `overwriteExisting = true`：覆寫既有覆寫值（記為 `Overwritten`）。
  - `overwriteExisting = false`：跳過（記為 `Skipped`）。

### Step 4 — 套用（可先 dry-run）
1. `overwriteExisting` 預設為 `true`，因此**務必先以 `dryRun: true` 執行並審閱差異，再做正式套用**。若 `dryRun = true`：只回報「將新增/覆寫/跳過什麼」，不實際寫入，供使用者確認。
2. 正式套用時，所有變更包在**單一 `Transaction`**內（可逆、符合專案規範）；透過 UI thread 事件流執行。

### Step 5 — 回報與驗證
1. 以表格回報每個目標樣板的 `Applied / AddedNew / Overwritten / Skipped`。
2. 建議**抽查一個目標樣板**，確認投影/表面與切割顯示與來源一致。
3. 若有跨專案的圖案/線型對不上，明確標示哪些覆寫項未能對應。

## 📤 輸出結構（參考）

```jsonc
{
  "Success": true,
  "SourceTemplate": "<來源樣板名稱>",
  "FiltersRequested": 3,
  "MissingInSource": [],   // 指定但來源樣板沒有的篩選器名稱
  "Results": [
    {
      "TargetTemplate": "<目標樣板名稱>",
      "Applied": ["<篩選器甲>", "<篩選器乙>", "<篩選器丙>"],
      "AddedNew": ["<篩選器丙>"],
      "Overwritten": ["<篩選器甲>"],
      "Skipped": []
    }
  ],
  "Summary": "N 個篩選器複製到 M 個目標樣板，新增 X 處、覆寫 Y 處。"
}
```

## 🧩 工具能力對應（實作層）

本方法對應的能力（已實作對應 MCP 工具）：

| 能力 | 對應工具 | Revit API 方向 |
|---|---|---|
| 讀取樣板篩選器覆寫 | `get_template_filter_overrides`（唯讀，可作 dry-run 前的來源預覽） | `View.GetFilters` / `View.GetFilterOverrides` / `View.GetFilterVisibility` |
| 複製樣板篩選器覆寫 | `copy_template_filter_overrides`（支援 dryRun / overwriteExisting / copyVisibility） | `View.AddFilter` / `View.SetFilterOverrides` / `View.SetFilterVisibility`，包在 `Transaction` |

> 註：`get_view_templates` 僅回傳篩選器**名稱清單**，讀不到覆寫規則；覆寫的讀取與複製由上述兩個專屬工具處理。讀取的覆寫細節涵蓋：投影/切割線（顏色、線寬、線型）、表面/切割前景與背景填實圖案與顏色、透明度、半色調、可見性。

## 🚧 邊界情形與注意事項

1. 篩選器必須是專案既有物件；跨專案須先傳輸專案標準。
2. 覆寫中的填實圖案、線型為 `ElementId`，跨專案需名稱對應，否則該項無法套用。
3. 目標樣板若被「上層設定」鎖定（例如樣板控管），需確認該篩選器覆寫為可控參數。
4. 大量目標樣板一次套用時，全程單一 Transaction，失敗應整批回滾。
5. 來源與目標相同 → 視為 no-op，不做任何變更。

## 🔗 相關

- [[element-coloring-workflow]]：以圖形覆寫對元素上色（元素層級 vs 樣板篩選層級的差異）。
- [[element-query-workflow]]：以參數篩選定位元素，理解篩選器規則的來源。
