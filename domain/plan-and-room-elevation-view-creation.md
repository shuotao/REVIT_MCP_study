---
name: plan-and-room-elevation-view-creation
description: "批次建立視圖的方法規格：(1) 依樓層批次建立樓板／天花板／結構平面（樓層自動分組、前綴-樓層-後綴命名、比例與視圖樣板優先序、依範圍框建從屬分區視圖）；(2) 房間室內立面出圖包（每房一個立面標記、四向立面、方向標示 1234／ABCD／NESW、黑名單、依房間或依 CAD 房號房名文字取清單、裁剪與遠裁切到房間）。觸發：批次建平面、依樓層建平面圖、天花板平面、結構平面、分區從屬視圖、範圍框從屬、室內立面、房間立面、立面出圖包、立面索引圖、room elevation、interior elevation、create plans by level。"
metadata:
  version: "0.1"
  updated: "2026-12-09"
  references: []
  related:
    - dependent-view-crop-workflow.md
    - detect-range-box.md
    - curtain-wall-elevation-workflow.md
    - room-numbering-workflow.md
    - view-sheet-naming-and-scale-management.md
    - view-crop-and-section-box-level-locking.md
  referenced_by: []
  tags: [view-creation, floor-plan, ceiling-plan, structural-plan, dependent-view, scope-box, interior-elevation, ElevationMarker, crop-box, far-clip, naming, 平面圖, 室內立面, 立面出圖包]
---

# 批次建立平面視圖與房間室內立面出圖包

> 本檔只寫方法；與既有 `floor-plan-from-template` skill（依「範本視圖」複製）互補——本檔是「依樓層＋命名規則從視圖類型新建」。

## 1. 目的

- **A. 依樓層批次建平面**：一次為多個樓層建立同一種平面（樓板／天花板／結構），命名、比例、視圖樣板一致，必要時每張再依範圍框切出分區從屬視圖。
- **B. 房間室內立面出圖包**：為一批房間各放一個立面標記、建四向室內立面，命名帶房號房名與方向，裁剪到房間範圍；可另建裁剪到房間的索引平面。

兩者共通契約：**先預覽、逐列確認（可取消勾選、改名、改比例）→ 一個 Transaction 建立，每列（或每間房）各自 SubTransaction，單列失敗只略過該列，整批可一次復原。**

## 2. A — 依樓層批次建立平面

### 2.1 輸入

| 欄位 | 說明 |
|---|---|
| 樓層 | 勾選的 Level（id、名稱、高程） |
| 視圖類型 | `ViewFamilyType`，限 `FloorPlan` / `CeilingPlan` / `StructuralPlan` 三族（新視圖 ViewType 分別為 FloorPlan / CeilingPlan / EngineeringPlan） |
| 命名 | 前綴、後綴、樓層名大小寫（保留／小寫／大寫） |
| 圖紙上的名稱（選填） | 另一組前綴／後綴／大小寫，寫入 `VIEW_DESCRIPTION`（Title on Sheet） |
| 比例 | 「類型預設」或指定 1:N |
| 視圖樣板（選填） | 可依專業（Discipline）與 ViewType 篩選 |
| 範圍框（選填） | 每張新平面依每個勾選的範圍框各建一個從屬視圖 |

### 2.2 樓層分組（依名稱，組內依高程再依名稱排序）

順序固定為 **地上層 → 屋突層 → 地下層 → 獨立樓層**；判定優先序為「地下 → 屋突 → 地上」，皆不符即獨立。

| 分組 | 名稱樣式（不分大小寫） |
|---|---|
| 地下層 | `B1`、`B1F`、`B3FL`、`B1F-xxx`、`地下…` |
| 屋突層 | `R`、`R1`、`RF`、`R1F`、`R2FL`、`PRF`、`RF (機房)`、`屋突…`／`屋頂…`／`屋面…`／`頂樓…` |
| 地上層 | `1`、`1F`、`12FL`、`1F-xxx`、`L1`、`F2`、`1樓`、`2層`、`一層`、`十二樓` |
| 獨立樓層 | 其他（例如「基礎頂」「夾層」） |

分組只用於勾選介面（整組勾選），不影響建立邏輯。

### 2.3 命名規則

1. `前綴-{樓層}-後綴`，空段落略過、不留多餘的 `-`；大小寫轉換**只作用在樓層名**。
2. 禁用字元 `\ : { } [ ] | ; < > ? ` ~` 換成 `_`，去頭尾空白；結果為空時退回樓層名，再空則用通用名「平面圖」。
3. 撞名（與**同 ViewType** 既有非樣板視圖，或同批已排定名稱）→ 加 ` (2)`、` (3)`…；比對**不分大小寫**。
4. 從屬視圖名 = `母視圖名-範圍框名`，同樣做清理與去重。
5. 圖紙上的名稱：前後綴都空白時不寫（＝沿用視圖名稱）。

### 2.4 比例與視圖樣板

- **優先序**：樣板控制比例 → 以樣板為準、不寫比例；否則指定比例；否則類型預設（不寫）。
- 判斷「樣板是否控制比例」：`GetTemplateParameterIds()` 減去 `GetNonControlledTemplateParameterIds()` 後是否含視圖比例參數（`VIEW_SCALE_PULLDOWN_METRIC` / `VIEW_SCALE_PULLDOWN_IMPERIAL` / `VIEW_SCALE`）。
- **寫入順序**：先設 `Scale`，再設 `ViewTemplateId`。
- 樣板的 ViewType 必須與新視圖相同；不符時預覽列標「⚠ 類型不符」（不阻擋，由使用者決定）。

### 2.5 步驟

1. 讀樓層、平面視圖類型、樣板（含專業、ViewType、比例、是否控制比例）、範圍框、各 ViewType 既有視圖名。
2. 依 2.3／2.4 產生預覽列；從屬列帶 `parent` 指向母列。
3. 使用者取消勾選：**母列不建，其從屬列也不建**。
4. Transaction 內逐列 SubTransaction：
   - 母列：`ViewPlan.Create(doc, typeId, levelId)` → 命名 → 比例 → 樣板 → 圖紙上名稱。
   - 從屬列：`parent.CanViewBeDuplicated(AsDependent)` 為真才 `Duplicate(AsDependent)` → 命名 → 設 `VIEWER_VOLUME_OF_INTEREST_CROP` = 範圍框 id → `CropBoxActive = true`。母列失敗時從屬列直接記失敗。
5. 回報成功清單與失敗原因；建立後必須重新預覽才能再建（既有名稱已改變）。

## 3. B — 房間室內立面出圖包

### 3.1 輸入

| 欄位 | 說明 |
|---|---|
| 房間來源 | **依房間**（已放置的 Room）或 **依底圖**（CAD 房號圖層、房名圖層的文字） |
| 黑名單 | 房名排除規則（完全相符／包含／正規式） |
| 命名 | 樓層或「標準層」、是否含部門、房號、房名、後綴（預設「立面圖」）、索引平面後綴（預設「立面索引圖」） |
| 方向標示 | `1234`／`ABCD`／`NESW`；順時針或逆時針 |
| 比例 | 預設 1/30（選項 1/20～1/200），立面與索引平面各自可設 |
| 立面類型 | Elevation 的 ViewFamilyType |
| 建立索引平面 | 是／否；是則需樓板平面類型 |

### 3.2 黑名單規則

- 內建規則（預設皆「完全相符」）：`挑空`、`管道`、`排煙`、`進氣`、`上`、`下`（樓梯方向字）、`^[A-Za-z]+戶$`（戶別標籤）。內建規則**可停用、不可刪除**。
- 自訂規則以 `^` 開頭或 `$` 結尾即視為正規式（須能編譯）；否則可選「包含」（不分大小寫）或「完全相符」。
- 比對前去頭尾空白；命中第一條啟用規則即排除。命中者預設不建立，但仍列出讓使用者看見。
- 規則變更時只改「黑名單狀態有變」的房間勾選，不覆蓋使用者其他手動勾選。

### 3.3 依底圖取房間清單

1. 圖層以**關鍵字包含**比對（不分大小寫，空關鍵字不比對任何圖層）。
2. 多行文字合成一行。房號樣式：前綴字母 0～3 個＋數字，可接 `-段落`，尾端最多一個字母（`101A`）；尾字母後不得再接字母（避免把「101Café」切成 `101C`＋`afé`）。
3. 房號、房名在**同一圖層或只填一欄**：過半字串可拆成（房號, 房名）→ 視為同一字串；否則視為獨立字串。
4. 獨立字串：以距離 ≤ 2500 mm 為候選，**全域由近到遠貪婪一對一配對**；沒配到房名的房號保留空房名；完全沒有房號時仍列出房名。
5. CAD 原始座標單位未知：依序嘗試 mm、cm、m、inch、ft 換算，取「最多文字落在匯入 CAD 範圍內」者；同分取先列者（mm 排第一）。
6. 讀 DWG 文字需外部解析器；依底圖找不到對應 Room 時，裁剪退回預設、索引平面取文字周圍 5 m 方框，並在結果中警告。

### 3.4 方向標示

- 「看的方向」(look) = `-View.ViewDirection` 的平面分量。
- `NESW`：依 look 相對北（+Y）的方位角取最近方位。
- `1234`／`ABCD`：**最接近北者為第 1 個**（北 ±45° 內），之後順時針或逆時針遞增。
- 房間牆不正交時，標記旋轉 = 房間邊界線段以長度加權、mod 90° 的主方向（-45～45 度；< 0.5 度視為 0）。
- 預覽用「標準標記旋轉後」推算方向；**建立後一律以實際回讀的方向為準**，與預覽不同時以實際方向的標示重新命名並警告。

### 3.5 命名

- 立面：`{樓層或標準層}{部門}{房號}{房名}{後綴}-{方向標示}`（例：`3F101客廳立面圖-1`）。
- 索引平面：`{樓層或標準層}{部門}{房號}{房名}{索引後綴}`。
- 全專案視圖名唯一，撞名加 `_2`、`_3`（不分大小寫）。
- 房間排序：樓層高程 → 房號自然排序 → 房名。

### 3.6 步驟（每間房一個 SubTransaction）

1. **宿主平面**：建索引平面時用 `ViewPlan.Create` 新建，裁剪到房間外擴 1 m；否則每樓層挑一張非樣板 FloorPlan（目前視圖優先），沒有就該房失敗並提示可改建索引平面。
2. `ElevationMarker.CreateElevationMarker(doc, typeId, 房間點(Z = 樓層 ProjectElevation), scale)`；需要時繞 Z 軸旋轉。
3. 對每個 `IsAvailableIndex(i)` 呼叫 `CreateElevation(doc, hostPlanId, i)`，回讀 look。
4. 預覽列以內積最大者對應到實際位置；**沒勾選的方向建立後刪除**。
5. 命名、比例（樣板鎖住則略過並警告）。
6. **裁剪**：房間邊界點轉到立面 CropBox 局部座標，左右取最小／最大；上下取「樓層 ProjectElevation + BaseOffset」到「+ UnboundedHeight」（量不到高度時保留原上下）。
7. **遠裁切**：`VIEWER_BOUND_FAR_CLIPPING` 設為「裁切但不顯示線」，`VIEWER_BOUND_OFFSET_FAR` = 沿 look 最遠房間點距離 + 300 mm。
8. 裁剪／遠裁切失敗只記警告，不讓整間房失敗。

## 4. 邊界情況

| 情況 | 處理 |
|---|---|
| 樣板 ViewType 與新平面不同 | 預覽標 ⚠，不阻擋 |
| 母視圖不能建從屬 | 該從屬列失敗，其他列繼續 |
| 從屬視圖無法指定範圍框（參數唯讀） | 該列失敗 |
| 樓層沒有任何 FloorPlan 可放標記 | 該房失敗，提示改建索引平面 |
| Room 無邊界 / 無高度 | 裁剪退回預設、上下保留原值 |
| 專案沒有立面類型或樓板平面類型 | 建立前擋下 |
| 實際方向與預覽不同 | 依實際方向改名並警告 |

## 5. 驗證方式

- 純邏輯（樓層分組、命名、去重、比例優先序、黑名單、房號解析、配對、方向排序、裁剪投影）須能離線單元測試。
- 建立後以 `get_all_views` 核對名稱與數量；讀回並抽查從屬視圖的範圍框指定、立面的 CropBox（讀回裁剪框的工具 †（上游無此工具））。
- 回報必須分列：成功數、失敗清單（含原因）、警告清單（方向改名、比例鎖住、裁剪未套用）。

## 6. 與現有 MCP 工具的關係

| 步驟 | 現有工具 | 備註 |
|---|---|---|
| 讀樓層／視圖／樣板 | `get_all_levels`、`get_all_views`、`get_view_templates`、`get_types_by_category` | 範圍框清單 †（上游無此工具） |
| 依範本視圖建平面 | `create_floor_plans_from_template` | 以既有 FloorPlan 為範本複製；**不含**本檔的樓層分組、前綴-樓層-後綴命名、天花板／結構平面、比例優先序 |
| 依樓層＋命名規則新建三種平面 | `create_plans_by_level`（實驗性，未經 Revit 實機驗證，需 REVIT_MCP_EXPERIMENTAL=1） | dryRun 預設 |
| 套樣板 | `batch_apply_view_template` | 可在建立後補套 |
| 從屬視圖 | `create_dependent_views`（依 BoundingBox） | 依**範圍框**建從屬：可先建從屬再用 `set_scope_box_for_views` 指定；一步完成者 †（上游無此工具） |
| 讀房間 | `get_rooms_by_level`、`get_room_info` | |
| 讀 CAD 文字 | — | DWG 房號／房名文字讀取 †（上游無此工具）（現有 `get_dwg_block_instances` 只讀圖塊） |
| 房間四向室內立面 | `create_room_interior_elevations` †建議實作，見 Issue #174 | 可參考 `create_curtain_wall_elevations` 的 ElevationMarker 用法 |
| 改名 | `rename_view` | 建立後補改名；批次改名 †（上游無此工具） |
| 核對裁剪框 | †（上游無此工具） | |
