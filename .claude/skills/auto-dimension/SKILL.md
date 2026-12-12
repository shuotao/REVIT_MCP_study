---
name: auto-dimension
description: "自動標註尺寸：使用 Ray-Casting / BoundingBox / Wall-Batch 方法，在平面視圖中自動建立房間、走廊、MEP、整批牆段的尺寸標註。觸發條件：使用者提到標註、尺寸、dimension、annotation、淨寬、淨高、measurement、自動標註、批次標註、自動標尺寸、外牆總尺寸、串接尺寸、網格尺寸、軸線尺寸、補網格尺寸、重複尺寸隱藏、grid dimension。工具：create_dimension_by_ray、create_dimension_by_bounding_box、auto_dimension_walls、get_room_info、get_all_grids、get_element_faces_in_view、create_dimensions_from_references、hide_elements。"
---

# 自動標註尺寸

## Lessons Reference
- **L-002**：標註必須匹配正確的視圖 ID，嚴禁在 3D 視圖建立平面標註。位置線用 BoundingBox 中心 `(max+min)/2`。詳見 `domain/lessons.md`。

## Method Selection

| 場景 | 方法 | 工具 |
|------|------|------|
| 一般矩形房間 | Ray-Casting | `create_dimension_by_ray` |
| L 形或不規則房間 | BoundingBox | `create_dimension_by_bounding_box` |
| MEP 設備淨空檢查 | Ray-Casting | `create_dimension_by_ray` |
| **批次牆段標註（無 Room、剛蓋完牆）** | **Wall-Batch** | **`auto_dimension_walls`** |

## Wall-Batch Workflow（剛蓋完一批牆要標尺寸）

`auto_dimension_walls` 不依賴 Room，三模式擇一：

| mode | 用途 | 輸出條數 |
|------|------|---------|
| `overall_bbox`（預設）| 外圍兩條總長串：top 邊沿 X、right 邊沿 Y | 2 |
| `chained` | 同列／同排共線牆串成 string dimension（每列一條） | N（依 row/col 數） |
| `per_wall` | 每道牆獨立一個長度標註 | 每牆一條 |

### 參數
- `viewId`（必填）：必須是 `ViewPlan`
- `wallIds`（選填）：未提供則自動抓 view 範圍內所有牆
- `mode`（預設 `overall_bbox`）
- `offsetMm`（預設 1500）

### 適用情境
- sketch-to-revit 蓋完牆後自動補總尺寸（`overall_bbox`）
- 給審核版圖紙的詳細串接尺寸（`chained`）
- debug 個別牆長度（`per_wall`）

### 行為
- 標註直接綁牆面 reference（exterior side face / end-cap face），牆移動時 **dimension 會跟著走**，牆刪掉 dimension **自動消失**
- per_wall：抓兩端 end-cap face；chained / overall_bbox：與軸平行的牆抓 end-cap、垂直於軸的牆抓 side face
- 牆面有開洞時取距 endpoint 最近的 PlanarFace（FirstOrDefault 行為）

### 限制
- 只支援直線牆（曲線牆會被 skip）
- 視圖必須是 `ViewPlan`（非 3D / Drafting / Section）
- 拿不到 face reference 的牆（geometry 異常）會被跳過，不會中止整批

## Ray-Casting Workflow

1. 取得房間中心：`get_room_info` → 提取 `Location` 座標
2. 沿 X+/X- 方向發射射線 → 偵測牆面 → 建立 X 軸標註
3. 沿 Y+/Y- 方向發射射線 → 偵測牆面 → 建立 Y 軸標註

### 關鍵參數
- `viewId`：目標平面視圖（**必須是平面視圖，嚴禁 3D 視圖**）
- `origin`：房間中心點（從 `get_room_info` 取得）
- `direction` / `counterDirection`：射線向量

## BoundingBox Workflow (Fallback)

1. 透過 `create_dimension_by_bounding_box` 取得房間包圍框
2. 指定軸向（`X` 或 `Y`）和偏移量（預設 500mm）
3. 系統在最小/最大邊界建立 DetailCurves 並標註

## Key Rules

- **嚴禁**在 3D 視圖中建立 2D 標註 — 必須先確認 `ActiveView` 類型
- 標註線位置 = `(BoundingBox.Max + BoundingBox.Min) / 2` 中心軌跡
- 如果柱子擋住射線，標註到柱子（這對 MEP 淨空檢查是正確的）
- 支援批次套用至整個樓層

## Reference

## Grid Dimension Workflow（網格尺寸鏈、重複尺寸隱藏）

方法定義見 `domain/grid-dimension-and-alignment.md`（A 補網格尺寸鏈、B 隱藏重複網格尺寸、C 網格對齊）。房間淨尺寸仍用上面的 Ray-Casting／BoundingBox。

### 工具可用性
- **A 補尺寸鏈**：可用現有工具組合——`get_element_faces_in_view` 取網格參照、`create_dimensions_from_references` 建尺寸。「哪些視圖缺網格尺寸」「從屬視圖只顯示在目標視圖」的批次分析目前無工具，逐視圖依 domain 處理。
- **B 隱藏重複**：只有寫入端 `hide_elements`（復原 `unhide_elements`）；重複候選偵測與「至少保留一條可見」檢查目前無工具，需使用者指認或依 domain 實作。
- **C 網格對齊**（端點對齊、依網格裁剪、軸號重編）：目前無工具。
- `create_dimension` 不適用於網格：它以詳圖線標兩點，不是網格參照。

### 流程
1. 確認視圖為平面且未在暫時隱藏／隔離狀態（是的話請使用者先重設）。
2. `get_all_grids` 讀網格；需要網格範圍時用 `calculate_grid_bounds`。
3. **A（逐視圖）**：`get_view_dimension_references` 看是否已有網格尺寸，有就跳過 → `get_element_faces_in_view`（`viewId`、每條網格的 `elementId`）取穩定參照 → 依 domain 版面規則排序並定尺寸線位置（上方與左側，偏移＝圖紙 mm × 視圖比例）→ 列出預覽（視圖、邊、軸號、尺寸線位置）→ 使用者確認後 `create_dimensions_from_references` → 以 `get_view_dimension_references` 回讀。從屬視圖中新尺寸可能出現在整個視圖群組，依 domain 確認後用 `hide_elements` 在其他視圖隱藏。
4. **B**：逐視圖列出使用者指認的重複尺寸 ID 與保留的那一條，確認後 `hide_elements`（`elementIds`、`viewId`），並告知以 `unhide_elements` 復原。
5. **C**：只產出 domain 描述的分析（以 `get_all_grids` 比較現況與計畫端點），並說明套用目前無工具。

### 安全
- 預覽經使用者確認前不寫入；寫入依序執行。
- 隱藏是逐視圖且可復原，不以刪除尺寸取代。
- 網格名稱為全模型共用，本流程不改軸號。

詳見 `domain/auto-dimension-workflow.md`；網格尺寸詳見 `domain/grid-dimension-and-alignment.md`。
