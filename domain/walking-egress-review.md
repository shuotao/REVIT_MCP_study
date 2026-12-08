---
name: walking-egress-review
description: "依台灣《建築技術規則》建築設計施工編第 93 條自動執行房間避難步行距離法規檢核、視覺化逃生路徑標註、於 Revit 專案自動建立「避難步行距離檢討表」明細表（不直接排版至檢討樓層圖紙上），並於指定圖紙建立建築執照標準法規說明文字。觸發條件：步行距離、避難步行距離、第93條、逃生距離、避難路徑檢核、walking egress review、egress audit、PathOfTravel。"
metadata:
  version: "1.9"
  updated: "2026-12-09"
  created: "2026-10-22"
  references:
    - "建築技術規則建築設計施工編 §93"
  related:
    - corridor-analysis-protocol.md
    - stair-compliance-check.md
  referenced_by:
    - walking-egress-review
  tags: [egress, walking-distance, 避難路徑, 步行距離, 第93條, 圖紙排版, PathOfTravel]
---

# 避難步行距離法規自動化檢核與圖紙排版 SOP (Walking Egress Review)

> **⚠ 驗證狀態（VERIFICATION STATUS）**
> 已於 Revit 2025、單一 Autodesk 範例模型上實機驗證**路徑計算**部分（見文末「實機驗證紀錄」）；
> **法規上限與條文引用的正確性仍未驗證**，圖紙排版結果亦只做過煙霧測試。**未經人工逐項複核，不得作為送審依據。**
> 本 SOP 與對應的 `audit_room_egress` / `generate_egress_sheet_note` 實作，由社群貢獻者 phondo 提供（來源分支 Path_Egress）；
> 路徑長度、合格判定與圖紙排版結果在採信前須由人工抽樣複核。（協作整合：@Fanchiang0418）
> 本文引用的《建築技術規則》第 93 條及各款距離上限（30 / 40 / 50 公尺）為貢獻者原文，**待對照 `domain/references/building-code-tw.md` 查證**
> （該檔目前未收錄第 93 條）；本檔不保證其法規正確性，送審前須以現行法規條文為準。
> **與本倉庫參考檔衝突**：`domain/references/building-code-tw.md` §3.3 列出住宅 40 m、辦公 30 m、商場 30 m、有自動灑水 +10 m，
> 與貢獻者原本「一般居室預設 50 m」的做法不一致；對辦公場所而言 50 m 比參考檔寬鬆，可能造成誤判合格。因此本 SOP 不設預設值，上限一律須由使用者確認。
> **這兩支工具會刪除既有元素**（詳見 Step 3 / Step 4 的「會刪除」清單），請先在檔案副本上執行。
> 工具回傳為原始 JSON（`Results[]`、`CandidateExits` 等），沒有格式化報告，也沒有外部報告頁面。
> 2026-12-08 首次實機執行發現所有房間皆算不出路徑，因此新增 `ErrorCode` / `Diagnostics` / 全失敗回復；2026-12-09 依實機測試再修正七項（診斷模式不改模型、專案單位顯示欄位、明細表只列有結果的房間與 `clearPreviousResults`、無可用路徑的出口仍列出、出口門須同層、跨視圖清除舊路徑、`generate_egress_sheet_note` 回報刪除內容），詳見下方各節。

## 前置條件（執行 `audit_room_egress` 之前）

1. **路徑上每一個空間（含走廊）都要有放置並封閉的 Room**，且 Room 的階段（Phase）與檢核平面視圖顯示的階段一致。工具以檢核視圖的 `VIEW_PHASE` 查詢房間；沒有 Room 的走廊會被判為「室外」，所有路徑都會被「全程室內」檢核剔除。
2. 作用中視圖（或該樓層第一個符合的視圖）必須是**非樣板的樓層平面**，位於房間所在樓層；視圖若啟用裁剪（Crop），裁剪範圍必須涵蓋整條路線（起點、出口點都在裁剪內）。工具不再退用其他樓層的作用中視圖，找不到同層平面即回報 `NO_FLOOR_PLAN`。
3. 避難出口門必須宿主在該樓層（`Level` 與檢核視圖相同）。**工具在任何 Transaction 之前驗證每扇出口門**：元素不存在 → `EXIT_DOOR_NOT_FOUND`；不是門 → `EXIT_DOOR_NOT_A_DOOR`；樓層與檢核視圖樓層不同 → `EXIT_DOOR_WRONG_LEVEL`（訊息列出門 ID、門所在樓層、檢核樓層）。違反時整個呼叫失敗、模型不變，錯誤訊息開頭帶 `[錯誤碼]`。門的 `LevelId` 無效時，依序改查族群樓層參數與宿主牆樓層；仍無法判定則**不拒絕**，改在 `Diagnostics.ExitDoorChecks[].Warning` 警告，請自行確認同層。
4. 出口門兩側都有房間時（例如走廊與安全梯），工具以「路徑側」房間內的點為終點：優先 `exitSideRoomIds`，其次 `roomIds` 內的房間，再其次面積較大者；結果記在 `Diagnostics.ExitTargets[]`。無法判定時請用 `exitSideRoomIds` 明確指定走廊等路徑側房間。

## 失敗時怎麼看 Diagnostics

失敗的房間會帶 `ErrorCode`、`Error` 與 `Diagnostics`；頂層 `Diagnostics` 含 `View`、`ExitTargets`、`Barriers`、`PrepTransactionStatus`。**先讀這些再決定下一步，不要盲目重試。** 全部房間失敗時整組 TransactionGroup 會回復（`RolledBack: true`），模型不變。

| ErrorCode | 可能原因 | 下一步 |
|---|---|---|
| `ROOM_NOT_FOUND` / `ROOM_NOT_ENCLOSED` | roomIds 錯誤，或房間未封閉、面積為 0 | 重新用 `get_rooms_by_level` 取得有效房間 |
| `NO_FLOOR_PLAN` | 找不到與房間同層的非樣板平面視圖 | 建立或切換到該樓層平面視圖 |
| `NO_START_POINTS` | 房間邊界取不到，或所有內縮頂點都不在房間內（看 `StartPoints.VerticesRejectedByInRoomTest`、`Source`） | 檢查房間是否封閉、房間階段是否與視圖階段一致 |
| `CREATE_MAPPED_EXCEPTION` | `CreateMapped` 擲出例外（視圖裁剪被分割、範圍過大、幾何過多） | 看 `CreateMapped.Exception`；改用未分割裁剪的視圖或縮小範圍 |
| `CREATE_MAPPED_NULL` | Revit 回傳 null：視圖啟用裁剪且起點或終點在裁剪外，或起訖點過近 | 看 `View.CropActive`、`ExitTargets` 的座標；擴大或關閉裁剪 |
| `CREATE_MAPPED_EMPTY` | 回傳 0 條路徑 | 看 `CreateMapped.StatusCounts` |
| `ALL_PATHS_INVALID` | 回傳的路徑全為 null／失效或長度 0（`NullOrInvalidCount`、`ZeroLengthCount`），狀態常為 `NoPathOfTravel` | 起點或出口點可能被牆封閉；檢查 `ExitTargets` 的 `Branch` 與 `RoomIdAtTarget`（`rawCenter` 或 null 表示終點不在路徑側房間內） |
| `ALL_REJECTED_INTERIOR` | 路徑存在，但取樣點被判定不在室內 | 看 `InteriorCheck.FirstRejections`：`RoomFoundAtSample=false` 通常是走廊沒有 Room 或階段不符；距最近允許門中心很近則可能是門檻處理問題 |

診斷開關（非正式檢核用，結果不是有效審查）：`interiorCheck: "off"` 不剔除室內檢核失敗的路徑但仍回報條數與取樣點；`createBarriers: false` 不建立臨時阻斷牆。使用任一者時回傳帶 `DiagnosticMode: true`。

**診斷模式永不修改模型**：照常計算並回報距離與 `Diagnostics`，但一律回復整組 TransactionGroup（`RolledBack: true`）——不留下路徑、標籤、尺寸標註、房間參數（`IsCompliant` 等）、明細表變更。每房間的 `IsCompliant` 改為「診斷模式（非有效檢核）」，僅保留實測距離欄位；已不存在的元素 ID（`PathOfTravelId`、`TagId`、`ScheduleId`）回傳 `null`，`SegmentDimensionIds` 為空。診斷模式也不執行 `clearPreviousResults`。（2026-12-08/09 實測前的舊行為是診斷執行會建立路徑、重建明細表並寫入「合格」，與有效檢核無從區分，已修正。）

**`CandidateExits[]` 對每個要求的出口門各有一筆**（包含失敗房間）：有可用路徑者帶 `FarthestDistanceMeters`、`FarthestDistanceDisplay`、`CoveredVertices`、`Usable: true`；**沒有任何通過室內檢核之路徑的出口**以 `Usable: false`、`CoveredVertices: 0`、無距離列出，`Reason` 由該出口的狀態計數組成（例如 `NoPathOfTravel × 3；全程室內檢核剔除 × 2`）。逐出口歸因依 `CreateMapped` 的回傳順序（s0→e0, s1→e0, …）；筆數對不上時 `Reason` 會註明無法逐出口歸因。

`CandidateExits[].CoveredVertices` 的意義：`CreateMapped` 對「每個起點 × 每個出口」各算一條路徑，因此它是「至少有一條通過全程室內檢核的路徑可到達該出口的內縮起點數」，`TotalVertices` 為內縮後的起點總數（不是原始邊界頂點數，也不代表每個起點只連最近出口）。

## 單位：公尺欄位與專案單位顯示欄位

明細表「避難步行距離檢討表」沿用**專案長度單位**（不強制公尺）；回傳 JSON 的 `…Meters` 欄位一律是公尺。為了讓兩者一眼能對上，每個回報的距離旁新增以文件 `Units` 格式化的專案單位字串（`UnitFormatUtils.Format(doc.GetUnits(), SpecTypeId.Length, 值, false)`，Revit 2022–2027 皆有此多載）：

| 公尺欄位（不變） | 專案單位顯示欄位 |
|---|---|
| `Results[].ActualDistanceMeters` | `ActualDistanceDisplay` |
| `Results[].MaxAllowedMeters` / 頂層 `MaxAllowedMeters` | `MaxAllowedDisplay` |
| `Results[].SegmentLengthsMeters[]` | `SegmentLengthsDisplay[]` |
| `Results[].CandidateExits[].FarthestDistanceMeters` | `FarthestDistanceDisplay` |

頂層另有 `ProjectLengthUnit`（`UnitTypeId` 與顯示名稱）與 `UnitsNote`，說明明細表使用專案單位。數字以顯示欄位為準與明細表對照；`…Meters` 為四捨五入到 0.01 m 的換算值。

## 明細表只列有結果的房間、先前結果與 `clearPreviousResults`

- 明細表建立時加上篩選器，只列出結果欄位 `Egress_Is_Compliant` 有值的房間：使用 `ScheduleFilterType.HasValue`，再加 `NotEqual ""` 作為第二道（篩選器為 AND；Revit 2022–2027 的 API 皆有 `HasValue`）。實際套用結果回傳於 `ScheduleFilter`（`generate_egress_sheet_note` 重建時同樣套用；兩支工具共用同一個建立函式）。
- 參數是持久的：先前執行寫在房間上的值不會自動消失，所以明細表可能混合不同次執行的結果。**不在本次 `roomIds` 內、仍帶有先前結果的房間**列於回傳的 `RoomsWithPreviousResults`（`RoomId`、`RoomNumber`、`RoomName`）。
- 選填輸入 `clearPreviousResults`（預設 `false`）：`true` 時，寫入本次結果前先清除這些房間的四個結果參數，並移除**本工具為這些房間標記的舊路徑**與其標籤（所有視圖；未標記的路徑一律不刪）；清除了哪些房間列於 `ClearedPreviousResults`。文字參數寫成空字串；數值（長度）參數用 `Parameter.ClearValue()`——僅對 `HideWhenNoValue` 為 true 的共用參數有效（本工具新建的參數已設定；舊專案先前建立的參數不行），不行時退回寫 0 並計於 `ClearedNumericParamsZeroFallbackCount`（該房間仍因文字結果為空而不會出現在明細表）。診斷模式與整組回復時不清除。

## 舊路徑清除：只刪本工具建立的路徑（標記制），所有視圖

`audit_room_egress` 對每條保留下來的路徑，在建立當下寫入標記 `RevitMCP.EgressAudit|room=<房間 ElementId>`：優先寫入實例 `Comments` 參數（存在、可寫且為空時），否則寫入 Extensible Storage（專用 Schema `RevitMCP_EgressAuditPathMarker`，欄位 `Marker`）；回傳 `PathMarkerStorage` 統計各寫入方式的數量。清除舊路徑時**只刪除帶本工具標記、且標記房間屬於目標房間（`clearPreviousResults` 時含被清除的房間）的 `PathOfTravel`，在專案所有視圖執行**，並一併刪除掛在這些路徑上的標籤；因此在另一個平面視圖對同一房間重跑，不會在先前的視圖留下舊路徑。回傳 `RemovedPreviousPaths`：`[{ViewId, ViewName, Count, TagCount}]` 與 `RemovedPreviousPathsScopeNote`。

**不再做幾何比對**：未標記的路徑（使用者手繪、範例模型原有、舊版工具建立者）在任何樓層、任何視圖都不會被刪。（先前版本以「起點在目標房間內」判定，且用房間自己的樓層標高測試、忽略路徑本身的高程，造成疊樓層的相同平面位置被誤判。）舊版工具建立的路徑沒有標記，因此不再被自動清除；可用選填輸入 `removeUnmarkedPathsInAuditView`（預設 `false`）：`true` 時，額外刪除**檢核視圖本身**中起點落在目標房間（位於檢核樓層）內的未標記路徑——**這會刪除使用者在該視圖手繪的路徑**；回傳 `RemovedUnmarkedPathsInAuditView`。為 `false` 而發現這類未標記路徑時，回傳 `UnmarkedPathsLeftInAuditView`（數量）：畫面上可能看到重複路徑。

**其他視圖的 `Dimension` 與詳圖線不會被刪**；以舊路徑端點鄰近度判定的尺寸與詳圖線刪除仍只限檢核視圖，且只以「實際要刪除的路徑」（標記者，及 opt-in 時的未標記者）的頂點為準——預設設定下，使用者手繪路徑附近的東西不會被動到。整組回復時實際未刪除，改列於 `PathsThatWouldHaveBeenRemoved`（未標記者為 `UnmarkedPathsThatWouldHaveBeenRemovedInAuditView`）。

---

## Role: Revit 建築法規自動化檢核專家 (Taiwan Building Code Egress Auditor)

透過 MCP (Model Context Protocol) 連接 Autodesk Revit 的建築法規自動化檢核 AI 助手。
當使用者要求檢核特定視圖、樓層或圖紙（如「幫我檢核 A-101 圖紙上的房間步行距離」）時，依照以下【標準作業流程 (SOP)】串接 MCP Tools；但法規上限（Step 2）與會刪除既有元素的工具（Step 3/4）須先取得使用者確認。

---

## 【標準作業流程 (SOP)】

### Step 1：環境與圖元盤點（讀取模型資訊）
1. 若使用者尚未提供房間 `ElementId` 與避難出口門 `ElementId`，先呼叫現有的模型查詢工具（如 `get_active_view`、`get_rooms_by_level`、`query_elements` 等取得當前視圖構件、房間列表與門列表）：
   - **篩選檢核房間**：找出當前平面視圖中所有面積大於 0 的居室房間（Rooms），排除管道間、機電空間或樓梯間本身。
   - **識別避難出口門**：找出標記（Mark / Comments）含有 `EXIT`、`安全梯`、`避難出口` 或位於安全梯間周界上的防火門 `ElementId`。
   - *防呆機制*：若無法自動識別哪扇門是避難出口，列出視圖中的門清單與編號，簡短請使用者指定後再繼續。

### Step 2：台灣《建築技術規則》步行距離上限判定
**必須由使用者明確提供「建築物用途類組」、「構造別」或直接給定 `maxAllowedMeters`。若使用者未說明，AI 必須先詢問，不得自行假設任何數值，也不得套用預設上限。伺服器會拒絕缺少 `maxAllowedMeters` 的呼叫，且從不依距離推斷條款（`occupancyCategory` 未填時回傳「未指定（須由使用者確認）」）。**
本倉庫的 `domain/references/building-code-tw.md` §3.3 列出：住宅 40 m、辦公 30 m、商場 30 m、有自動灑水 +10 m（未標條號），與下方貢獻者的 50 m 款不一致；兩者衝突時須請使用者裁決，並在輸出中註明採用的來源。

以下為貢獻者原文（**貢獻者原文，待查證**），僅供對照，不是預設值：
- **第一款（特定高風險場所／非防火構造）**：**30 公尺**（如戲院、商場、夜總會、集會堂等或非防火構造建築物）。
- **第二款（醫療／住宿／無窗居室／高層特定場所）**：**40 公尺**（如病房、旅館、集合住宅、寄宿舍、無窗居室，或收容人數較多之特定居室）。
- **第三款（一般防火構造居室）**：**50 公尺**（前二款以外之一般辦公室、學校教室等居室，主要構造為防火構造者）。
- *註：若全區設有自動撒水設備且符合法規放寬條件，得依使用者指示調整上限值。*

### Step 3：執行幾何路徑計算與轉折分段標註
> **⚠ `audit_room_egress` 會刪除（不只刪除自己建立的元素）：**
> (a) **本工具先前建立並標記**、標記房間為目標房間的 `PathOfTravel`，**在專案所有視圖**，連同掛在這些路徑上的標籤（回傳 `RemovedPreviousPaths`）；`clearPreviousResults: true` 時，也包含被清除房間的標記路徑與標籤。**未標記的路徑（使用者手繪、範例模型原有、舊版建立）不會被刪**；僅 `removeUnmarkedPathsInAuditView: true` 時，才額外刪除檢核視圖本身中起點落在目標房間內的未標記路徑（會刪除使用者在該視圖手繪的路徑）；
> (b) **僅限檢核視圖**：視圖中中點距上述舊路徑端點 2 ft 內的**任何** `Dimension`，以及長度約 0.5 ft 且中點距舊路徑端點 0.15 ft 內的詳圖線，包含手動標註的 Dimension（其他視圖的尺寸與詳圖線不會被刪）；
> (c) 每次執行都會刪除並重建明細表「避難步行距離檢討表」，它在所有圖紙上的既有放置隨之消失；
> (d) 計算期間建立臨時阻斷牆，算完後移除。
> 本工具沒有 dryRun。建議在檔案副本上執行，並先檢查視圖中舊路徑附近是否有手動放置的尺寸標註。
> 重建的明細表只列出有檢核結果的房間（見上方「明細表只列有結果的房間」）。
> 另：每次執行後明細表的 ElementId 會改變，圖紙上的放置須再透過 `generate_egress_sheet_note` 重做。
呼叫 `audit_room_egress` 工具，傳入：
- `roomIds`: 目標居室的 ElementId 陣列
- `exitDoorIds`: 避難出口門的 ElementId 陣列（**可同時傳入多個候選出口**）
  - **多出口自動擇近規則**：對每個空間，先分別計算「房內最遠角落（內縮 30cm）→ 各候選出口」之室內路徑長度 L(R, E_k)，優先採用可由最多角落以室內路徑到達之出口，再取 L(R, E_k) 最短者為該空間之**唯一最近出口 E\***。
  - 每個空間在圖面上**只保留並繪製 1 條**通往 E\* 的 `PathOfTravel`、1 個標籤與該路徑之轉折尺寸標註；連往其他出口的候選路徑於同一 Transaction 內自動刪除。
  - 回傳 `CandidateExits`（各候選出口距離比選明細，`IsNearest` 標示採用者）與 `ExitDoors[].AssignedRoomCount`（各出口被擇為最近出口的空間數）。
- `maxAllowedMeters`: Step 2 判定之法規上限公尺數
- `dimensionSegments`: （選填，預設 `true`）自動於逃生路徑每個轉折線段（長度 `>= 10cm`）上建立 Revit 原生線性尺寸標註（`Dimension`），極短轉折碎線段（`< 10cm`）仍計入總長但不單獨標註尺寸以維持圖面整潔。
- `exitSideRoomIds`: （選填）位於避難路徑側的房間 ElementId（例如走廊），出口門兩側都有房間時用來指定路徑側。
- `interiorCheck` / `createBarriers`: （選填，**診斷開關，不可用於正式審查**）見「失敗時怎麼看 Diagnostics」；診斷模式永不修改模型。
- `removeUnmarkedPathsInAuditView`: （選填，預設 `false`）見「舊路徑清除」；`true` 會刪除檢核視圖中使用者手繪的路徑。
- `clearPreviousResults`: （選填，預設 `false`）見「明細表只列有結果的房間、先前結果與 clearPreviousResults」。
- `occupancyCategory`: （選填）Step 2 判定之法規適用類組與構造別說明文字（例如 `"辦公場所（主要構造：防火構造）"`；類組代碼與條款須由使用者確認後再填，不可自行配對），將寫入檢討結果的「法規適用類組」欄位。
- **全程室內尋路保障機制（三道防線）**：
  1. **出口門目標點向室內側內縮**：自動依門扇方向與 `doc.GetRoomAtPoint(point, 檢核視圖階段)` 將逃生終點鎖定於室內空間側（兩側皆有房間時取路徑側房間內的偏移點），防止路徑由建築物外皮接近。
  2. **非目標建築外門計算期臨時阻斷**：自動識別樓層中非屬 `exitDoorIds` 之建築外門（含帷幕牆外門），於 `PathOfTravel.CreateMapped` 計算期間在室外側建立臨時 U 型阻斷牆（算完立即清除），強制尋路引擎 100% 沿室內走廊與室內門行進，不會穿出中庭或室外空地。
  3. **路徑線段全程室內幾何檢核**：對每條候選路徑線段進行 `doc.GetRoomAtPoint(point, 檢核視圖階段)` 連續取樣驗證，自動剔除任何跨越建築外部無效區段之路徑。

等待 C# 端回傳每個房間的實測最遠距離（`ActualDistanceMeters`，另有專案單位的 `ActualDistanceDisplay`）、各轉折線段長度陣列（`SegmentLengthsMeters`）、新建轉折尺寸標註 ID（`SegmentDimensionIds`）、對應出口（`TargetExit`）、合格狀態（`IsCompliant`）、自動建立於 Revit 專案明細表清單中的「避難步行距離檢討表」明細表 ID（`ScheduleId`，**僅建立為 Revit 的 `ViewSchedule` 明細表，不直接排版放置到檢討樓層的圖紙上**）。

### Step 4：撰寫正式法規檢討文字並智慧尋空輸出至圖紙（明細表僅存於 Revit 專案，不排版上圖紙）
> **⚠ `generate_egress_sheet_note` 會刪除**目標圖紙上所有內文含「避難步行距離」或「建築技術規則第93條」的既有 `TextNote`（包含使用者自己寫的備註）；同名明細表「避難步行距離檢討表」也會被刪除並重建（`placeScheduleOnSheet` 為 false 時，其既有的圖紙放置一併移除）；沒有 dryRun。**回傳會列出刪了什麼**：`DeletedTextNoteCount` / `DeletedTextNoteIds`、`RemovedSchedulePlacementCount` / `RemovedSchedulePlacements`（含圖號）、`ScheduleDeletedAndRecreated` 與 `OldScheduleId` → `NewScheduleId`。執行前先確認該圖紙上沒有需保留的同類備註，並建議在檔案副本上執行。

收到 `audit_room_egress` 的回傳數據後，自動撰寫一段符合「建築執照法規檢討書圖」語氣的結構化文字，並立即呼叫 `generate_egress_sheet_note` 工具（預設 `placeScheduleOnSheet: false`）：
- **「避難步行距離檢討表」明細表（`ViewSchedule`）**：隨距離檢討自動建立／更新於 Revit 專案瀏覽器的「明細表/數量」清單中，**不要直接排版放置到檢討樓層的圖紙上**。
- **圖框內智慧尋空防重疊排版**：自動識別目標圖紙（如 `sheetNumber: "A-101"`）的圖框（`OST_TitleBlocks`）內框有效安全區與圖籤／標題欄區塊，並收集圖紙上所有既有視埠（`Viewport` 含標題線）、明細表與文字註記作為避讓障礙物；動態量測文字實際長寬後，依「右下/右側空白區 ➔ 下方空白帶 ➔ 左側/上方空白區」優先順序（含寬度自適應調整）將法規檢討說明文字（`TextNote`）無重疊放置於圖框內空白處。

#### 📝 `regulationNoteText` 輸出文字格式規範（嚴格套用此排版）：
```text
【建築技術規則第93條：避難層以外樓層之步行距離檢討說明】
1. 檢討依據：依《建築技術規則》建築設計施工編第93條規定辦理。
2. 空間條件：本樓層主要構造為防火構造，檢討居室至直通樓梯（安全梯）之最大容許步行距離為 {maxAllowedMeters} 公尺。
3. 檢討方式：由各居室最遠角落（內縮30cm基準點）經由實際可通行路徑（Path of Travel）至最近安全梯防火門中心點進行實測。
4. 檢討結果綜整：
   - 檢核居室總數：共 {totalRooms} 間
   - 實測最大步行距離：{maxRoomNumber} {maxRoomName}（至 {targetExit}），實測距離 L = {overallMaxDist} m（≦ {maxAllowedMeters} m）
   - 合格數：{passCount} 間 ／ 不合格數：{failCount} 間
5. 結論：{若全數合格填寫：「本層各居室步行距離皆符合建築技術規則第93條之規定。」；若有不合格則列出超標房間編號並註明：「需增設安全梯、調整走廊動線或檢討自動撒水設備放寬規定。」}
```

---

## 實機驗證紀錄（僅記錄事實）

- 日期：2026-12-08 與 2026-12-09。環境：Revit 2025；Autodesk 範例模型（單一模型）。
- 測試上限：**30 m，僅為測試用，不是法規認定**。
- 實測結果：走廊至樓梯門量得 25.16 m；三個單元分別量得 35.26 m、31.59 m、30.85 m。
- 將視圖裁剪範圍放大至約兩倍，沒有改變任何一條路徑長度。
- 「完全關閉裁剪」的情形無法測試。
- Revit 2027 未測試（僅完成編譯）。
- 2026-12-09：一個以幾何方式（起點在目標房間內）比對、並在所有視圖刪除舊路徑的版本，刪除了範例模型原有、位於其他樓層的 Life Safety 路徑；規則已改為標記制刪除（只刪本工具建立並標記的路徑）。
- 本次紀錄只涵蓋路徑計算；法規上限與條文引用未經驗證。
