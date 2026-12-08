---
name: sheet-viewport-management
description: "圖紙與視埠管理工作流程：批次建立圖紙、自動修正圖號衝突、語義化重新排序、視埠定位。當使用者提到圖紙、sheet、視埠、viewport、圖框、titleblock、圖紙編號時觸發。"
metadata:
  version: "1.2"
  updated: "2026-12-09"
  created: "2026-03-16"
  contributors:
    - "unknown"
    - "@jw1210（原始實作，fork 收編；create_sheet_with_views、set_viewport_title_position）"
  references: []  # TODO: 月小聚補法規條號或外部依據
  related: []  # TODO: 月小聚補相關 domain（檔名）
  referenced_by:
    - sheet-management
  tags: [圖紙, sheet, 視埠, viewport, 圖框, titleblock, 圖紙編號]
---

# 圖紙與視埠管理工作流程

## 📋 概述

本文檔說明如何使用 RevitMCP 工具管理 Revit 專案中的圖紙（Sheets）與視埠（Viewports），包括查詢、建立、編號管理等操作。

## 🎯 適用場景

- 批次建立圖紙
- 查詢專案中所有圖紙清單
- 管理圖紙編號規範
- 自動修正圖紙編號衝突
- 查詢視埠與圖紙的對應關係

## 🔧 核心工具

### 1. get_all_sheets
**用途：** 取得專案中所有圖紙清單

**輸入參數：** 無

**輸出格式：**
```json
{
  "Sheets": [
    {
      "Id": 123456,
      "Number": "ARB-D0408",
      "Name": "物流中心 外牆剖面圖一"
    }
  ]
}
```

**使用時機：**
- 需要稽核專案圖紙清單
- 檢查圖紙編號規範
- 作為其他工具的前置查詢

---

### 2. get_titleblocks
**用途：** 取得專案中所有可用的圖框類型

**輸入參數：** 無

**輸出格式：**
```json
{
  "TitleBlocks": [
    {
      "Id": 789012,
      "Name": "A1 橫式圖框",
      "FamilyName": "標準圖框"
    }
  ]
}
```

**使用時機：**
- 批次建立圖紙前，需先查詢可用圖框
- 確認專案中已載入的圖框類型

---

### 3. create_sheets
**用途：** 批次建立空白圖紙

**輸入參數：**
```json
{
  "titleBlockId": 789012,
  "sheets": [
    {
      "number": "ARB-D0501",
      "name": "一層平面圖"
    },
    {
      "number": "ARB-D0502",
      "name": "二層平面圖"
    }
  ]
}
```

**輸出格式：**
```json
{
  "CreatedSheets": [
    {
      "Id": 999001,
      "Number": "ARB-D0501",
      "Name": "一層平面圖"
    }
  ],
  "Message": "成功建立 2 張圖紙"
}
```

**注意事項：**
- 圖紙編號必須唯一，若重複會建立失敗
- 建議先使用 `get_all_sheets` 確認編號未被使用

---

### 4. auto_renumber_sheets
**用途：** 自動修正圖紙編號：解決插入後綴（`-1`～`-N`）、補齊系列內跳號，並做語意排序。

**執行邏輯：**
1. **泛用解析**：每張圖號解析為「前綴 + 尾端數字主號 +（可選）`-N` 插入後綴」，不綁死特定編號格式。
   - `-N` 是否為插入後綴的判定證據（擇一）：母號圖紙實際存在（如 `ARA-D04005-2` 且 `ARA-D04005` 存在）；或母號尾碼位數比後綴長。`A2-01` 這類正常編號不會被誤判。
2. **系列內連號重排**：同前綴為一個系列，依（主號, 後綴）排序後從系列第一張的原始號碼起連號。
   - 插入圖紙接續母號之後：`ARA-D04005-2` → `ARA-D04006`。
   - 跳號自動補齊：`ARA-D04005` 之後的 `ARA-D04009` → 順移為下一個連號。
   - **區塊斷點保護**：相鄰原始主號差距 > `blockGapThreshold`（預設 50）視為刻意分段（如 `D01xxx` → `D02xxx`、`B0207` → `B0301`），保留原錨點不壓縮。
   - 參數：`compactGaps=false` 只解插入後綴、不補跳號；`prefixFilter` 限定只處理某系列（如 `ARA-D`）。
3. **衝突安全檢查**：目標編號互撞或撞到未參與變更的圖紙時，中止且不寫入。
4. **語意排序 (OptimizeSheetOrder)**：
   - 根據括號語意（如 `(一)`, `(1)`, `(1/3)`）提取索引。
   - **分段機制**：僅在「連續目標編號」區間內進行排序。若相鄰目標編號差距 > 3，則視為不同群組，不予混合排序。
5. **兩階段執行 (Two-Pass Execution)**：
   - **第一階段**：將所有受影響圖紙改為暫時性名稱（如 `_TEMP_FIX_`），釋放原始編號空間。
   - **第二階段**：套用最終目標編號，確保不因衝突而報錯。

**範例 (分頁圖紙修正)：**
```
修正前：
- D0266 (1/3)
- D0267 (3/3)  ← 亂序
- D0268 (2/3)  ← 亂序

修正後：
- D0266 (1/3) 
- D0267 (2/3)  ← 正確
- D0268 (3/3)  ← 正確
```

**注意事項：**
- 相同名稱但位於不同區間的圖紙（如 D0258 與 D0274）不會被此工具交換。
- 支援中文與阿拉伯數字混合索引。

**使用時機：**
- 專案中出現插入後綴圖紙（`-1`～`-N`）
- 系列內有跳號需要補齊連號
- 需要整理圖紙編號順序
- 匯入外部圖紙後的編號清理

---

### 5. get_viewport_map
**用途：** 取得視埠與圖紙的對應關係

**輸入參數：** 無

**輸出格式：**
```json
{
  "SheetId": 5860813,
  "SheetNumber": "ARB-D0201",
  "SheetName": "物流中心 地下一層平面索引圖",
  "ViewportId": 5861052,
  "ViewId": 5860819,
  "ViewName": "物流中心地下一層平面圖(全棟)",
  "ViewType": "FloorPlan"
}
```

**使用時機：**
- 需要知道某個視圖被放置在哪張圖紙上
- 稽核視埠配置
- 作為詳圖元件同步的前置查詢

---

## 📐 圖紙編號規範建議

### 標準格式
```
[專業代碼]-[圖紙類別][流水號]

範例：
- ARB-D0408  (建築-詳圖-0408)
- ARS-A0101  (建築-平面圖-0101)
- STR-S0201  (結構-平面圖-0201)
```

### 編號原則
1. **專業代碼** (2-3碼)
   - `ARB` = 建築 (Architecture)
   - `STR` = 結構 (Structure)
   - `MEP` = 機電 (MEP)

2. **圖紙類別** (1碼)
   - `A` = 平面圖 (Plan)
   - `D` = 詳圖 (Detail)
   - `S` = 剖面圖 (Section)
   - `E` = 立面圖 (Elevation)

3. **流水號** (4碼)
   - 建議保留前導零 (如 `0408` 而非 `408`)
   - 便於排序與擴充

---

## 🔄 標準工作流程

### 流程 1：批次建立圖紙

```mermaid
graph TD
    A[開始] --> B[查詢可用圖框<br/>get_titleblocks]
    B --> C[準備圖紙清單<br/>含編號與名稱]
    C --> D[檢查編號是否重複<br/>get_all_sheets]
    D --> E{編號重複?}
    E -->|是| F[調整編號]
    F --> D
    E -->|否| G[批次建立圖紙<br/>create_sheets]
    G --> H[完成]
```

**執行步驟：**
1. 使用 `get_titleblocks` 查詢可用圖框，記下 `titleBlockId`
2. 使用 `get_all_sheets` 確認現有圖紙編號
3. 準備圖紙清單（避免編號重複）
4. 使用 `create_sheets` 批次建立
5. 驗證建立結果

---

### 流程 2：圖紙編號清理

```mermaid
graph TD
    A[開始] --> B[查詢所有圖紙<br/>get_all_sheets]
    B --> C{發現 -1 後綴?}
    C -->|是| D[執行自動修正<br/>auto_renumber_sheets]
    C -->|否| E[編號正常]
    D --> F[驗證修正結果<br/>get_all_sheets]
    F --> G[完成]
    E --> G
```

**執行步驟：**
1. 使用 `get_all_sheets` 稽核圖紙清單
2. 檢查是否有 `-1` 後綴的圖紙
3. 使用 `auto_renumber_sheets` 自動修正
4. 再次查詢確認修正結果

---

## ⚠️ 常見問題與解決方案

### Q1: 建立圖紙時出現「編號已存在」錯誤
**原因：** 圖紙編號重複

**解決方案：**
1. 使用 `get_all_sheets` 查詢現有編號
2. 調整新圖紙的編號
3. 或使用 `auto_renumber_sheets` 清理舊編號

---

### Q2: 如何找出某個視圖被放在哪張圖紙上？
**解決方案：**
目前需要透過 `sync_detail_component_numbers` 內部邏輯實作的 viewport 映射表。

**建議：** 未來可將此功能獨立為 `get_viewport_map` 工具。

---

### Q3: 圖紙編號順序混亂怎麼辦？
**解決方案：**
1. 使用 `get_all_sheets` 匯出清單
2. 在外部（如 Excel）整理編號規則
3. 使用 Revit 內建的「重新編號」功能
4. 或開發專用的批次重編號工具

---

## 🆕 新建圖紙並放視圖：`create_sheet_with_views`、`set_viewport_title_position`

> **驗證狀態**：本節兩支工具由貢獻者 @jw1210 的 fork 收編；作者在自己的模型上測試過，維護者**尚未在 live Revit 驗證**。首次使用請先在測試模型（不存檔）上以 `dryRun:true` 預覽。
> 依據：`MCP/Core/Commands/CommandExecutor.SheetCreate.cs`、`MCP-Server/src/tools/sheet-create-tools.ts`。

### `create_sheet_with_views`（一次完成：新建圖紙＋放視圖）

- **必填**：`number`（圖紙編號，不能與既有重複，否則丟錯：`SheetCreate.cs:86–87`）、`name`、`views`（視圖 ID，或 `{viewId, likeViewId?, centerMm?}` 物件）。
- **先問使用者有沒有範本圖紙**（例如同一系列的上一層）。
  - **有範本**（`templateSheetId`）：沿用範本圖框類型與圖框位置（`:96、:180–187`）、可寫的圖紙參數（`copySheetParameters` 預設 true，`:82、:191–212`；編號、名稱、視圖名稱不抄），每個視圖依名稱自動對應範本上的視埠——名稱去掉括號內容（半形／全形）與結尾數字後相同，且**視圖類型相同**才算（`AnnNormViewName`，`:26–32`、`:122–131`）；對應到後使用同一中心位置（`:141`）、同一視埠類型與旋轉（`:268–273`）。範本上有多個名稱相同的視圖時不猜，回報問題要求改用 `likeViewId`（`:130`）。
  - **標題位置**：只有新視埠與範本視埠大小差距在 5% 內才抄範本的標題偏移（`LabelOffset`）；否則用預設位置並在 `warnings` 提醒確認（`:274–289`）。
  - **無範本**：圖框用 `titleBlockTypeId`，不填則用專案裡最常用的（`:96`、`:34–42`）；沒給位置的視圖在圖框內排成格狀，右側 20% 留給標題欄（`:227–253`）。讀不到圖框範圍時改以 A3 大小估計並警告（`:239–243`）。
- **`centerMm`**：視埠中心的圖紙座標（mm），優先於範本位置（`:134–138`）。有範本時，對應不到範本視埠且未給 `centerMm` 的視圖同樣自動排格狀（`:228`）；明確給 `titleBlockTypeId` 時優先於範本圖框（`:96`）。
- **`parameterOverrides`**：圖紙參數名稱 → 值；找不到或唯讀的參數只放進 `warnings`，不中斷（`:213–223`）。
- **`dryRun:true`**：只回報打算建立的圖框、參數、每個視圖對應哪個範本視埠與位置，**不修改模型**（純讀取，不開 Transaction）。dryRun 會預測真實執行會略過哪些視圖並寫在該視圖的 `problem`：已在別張圖紙上（註明所在圖紙編號與名稱）、視圖樣板、明細表（不能用視埠放）、圖紙本身／其他不可放的視圖類型、本次清單內重複出現的視圖；圖例（Legend）可放在多張圖紙不算衝突。頂層回 `wouldSkip`（會略過的數量）與 `wouldPlace`。建議一律先 dryRun，給使用者確認後再正式建立。
- **限制**：一個視圖只能放在一張圖紙；已在別張圖紙上或不能用視埠放的視圖會略過並說明原因（已知原因會指出是哪張圖紙，原因不明才用籠統訊息），其餘照常。**只能新建圖紙**，不能把視圖放到既有圖紙。
- 單一 Transaction，失敗整體回滾（`:173–309`）。

### `set_viewport_title_position`（讀／移動視埠標題）

- `viewportId`（來自 `get_sheet_viewport_details` 的 ViewportId）必填。
- **不給 `titleMm`＝只讀**：回報視埠框（`box`）、標題範圍（`title`）與標題線長度，單位 mm，不修改模型。另回 `hasTitle`：視埠類型不顯示標題時 `hasTitle:false`、`title:null`，並附繁中 `note`（沒有標題可回報）——不再回傳未初始化範圍（約 ±3.048e+32）。
- **給 `titleMm {x,y}`＝移動**：把標題範圍的**左下角**移到該圖紙座標；**視埠本身不動**。視埠沒有標題（`hasTitle:false`）時不會假裝成功，直接回錯誤「沒有可移動的標題」，請先換成會顯示標題的視埠類型。回傳 `before` 與 `after` 供對照。
- 實測（2026-12-09，Revit 2025，Autodesk 範例模型）：移動標題，實際位移恰為要求的 10 mm。
- 用途：標題疊到別的視圖、跑到圖紙外、或要與其他圖紙的標題位置對齊。移完建議用 `export_view_image` 看圖紙確認（工具說明如此建議）。

### 與既有工具的分工

| 想做的事 | 用哪支 | 備註 |
|---|---|---|
| 批次建**空白**圖紙（依清單） | `create_sheets` | 只建圖紙，不放視圖 |
| 新建**一張**圖紙並**同時放視圖**，可照範本圖框、參數、視埠類型與位置 | `create_sheet_with_views` | 本節；可 dryRun |
| 視埠**已經在圖紙上**，批次移到指定錨點（view 錨點＋圖紙參考點＋偏移） | `position_viewports_on_sheet` | 移動視埠本身，支援多種識別方式與 dryRun |
| 批次移動**多個**視埠的標題：`below-view-center`（置中於 view 正下方，`gapMm` 預設 5）或 `reset`（還原預設） | `move_viewport_titles` | 批次、有 dryRun；不支援任意座標 |
| 讀取或把**單一**視埠標題移到**指定圖紙座標** | `set_viewport_title_position` | 單一視埠、可只讀 |

重疊與取捨：`set_viewport_title_position` 與 `move_viewport_titles` 都在改標題位置，前者針對單一視埠＋任意座標（也可只讀），後者針對多個視埠＋兩種固定模式；`create_sheet_with_views` 的視圖放置與 `position_viewports_on_sheet` 的定位功能部分重疊，前者用於新建當下，後者用於事後微調。上方「開發建議 → 待實作功能」中的 `place_view_on_sheet`、`duplicate_sheet`，目前只有「新建圖紙時放視圖」由 `create_sheet_with_views` 部分涵蓋。

---

## 🔗 相關工作流程

- [詳圖元件同步工作流程](detail-component-sync.md) - 使用視埠映射進行參數同步
- [元素上色工作流程](element-coloring-workflow.md) - 視圖相關的視覺化操作

---

## 📝 開發建議

### 待實作功能
1. **batch_rename_sheets** - 批次重新編號工具
2. **duplicate_sheet** - 複製圖紙（含視埠配置）
3. **place_view_on_sheet** - 將視圖放置到圖紙上

### 改進方向
- 支援圖紙編號格式驗證
- 自動偵測編號規範並建議下一個可用編號
- 圖紙模板管理（預設視埠配置）

---

**最後更新：** 2026-02-02  
**維護者：** RevitMCP Team
