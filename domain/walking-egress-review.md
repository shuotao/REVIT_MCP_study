---
name: walking-egress-review
description: "依台灣《建築技術規則》建築設計施工編第 93 條自動執行房間避難步行距離法規檢核、視覺化逃生路徑標註、於 Revit 專案自動建立「避難步行距離檢討表」明細表（不直接排版至檢討樓層圖紙上），並於指定圖紙建立建築執照標準法規說明文字。觸發條件：步行距離、避難步行距離、第93條、逃生距離、避難路徑檢核、walking egress review、egress audit、PathOfTravel。"
metadata:
  version: "1.6"
  updated: "2026-12-08"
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

> **⚠ 未經實機驗證（NOT VERIFIED ON A LIVE REVIT）**
> 本 SOP 與對應的 `audit_room_egress` / `generate_egress_sheet_note` 實作，由社群貢獻者 phondo 提供（來源分支 Path_Egress）；
> 原始提交訊息多處標註「尚待實機測試」，收編時亦未在實際 Revit 專案中驗證。路徑長度、合格判定與圖紙排版結果
> 在採信前須由人工抽樣複核。（協作整合：@Fanchiang0418）
> 本文引用的《建築技術規則》第 93 條及各款距離上限（30 / 40 / 50 公尺）為貢獻者原文，**待對照 `domain/references/building-code-tw.md` 查證**
> （該檔目前未收錄第 93 條）；本檔不保證其法規正確性，送審前須以現行法規條文為準。
> **與本倉庫參考檔衝突**：`domain/references/building-code-tw.md` §3.3 列出住宅 40 m、辦公 30 m、商場 30 m、有自動灑水 +10 m，
> 與貢獻者原本「一般居室預設 50 m」的做法不一致；對辦公場所而言 50 m 比參考檔寬鬆，可能造成誤判合格。因此本 SOP 不設預設值，上限一律須由使用者確認。
> **這兩支工具會刪除既有元素**（詳見 Step 3 / Step 4 的「會刪除」清單），請先在檔案副本上執行。
> 工具回傳為原始 JSON（`Results[]`、`CandidateExits` 等），沒有格式化報告，也沒有外部報告頁面。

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
> (a) 起點落在目標房間內的**所有**既有 `PathOfTravel`，包含使用者手繪的；
> (b) 視圖中中點距上述舊路徑端點 2 ft 內的**任何** `Dimension`，以及長度約 0.5 ft 且中點距舊路徑端點 0.15 ft 內的詳圖線，包含手動標註的 Dimension；
> (c) 每次執行都會刪除並重建明細表「避難步行距離檢討表」，它在所有圖紙上的既有放置隨之消失；
> (d) 計算期間建立臨時阻斷牆，算完後移除。
> 本工具沒有 dryRun。建議在檔案副本上執行，並先檢查視圖中舊路徑附近是否有手動放置的尺寸標註。
> 另：每次執行後明細表的 ElementId 會改變，圖紙上的放置須再透過 `generate_egress_sheet_note` 重做。
呼叫 `audit_room_egress` 工具，傳入：
- `roomIds`: 目標居室的 ElementId 陣列
- `exitDoorIds`: 避難出口門的 ElementId 陣列（**可同時傳入多個候選出口**）
  - **多出口自動擇近規則**：對每個空間，先分別計算「房內最遠角落（內縮 30cm）→ 各候選出口」之室內路徑長度 L(R, E_k)，優先採用可由最多角落以室內路徑到達之出口，再取 L(R, E_k) 最短者為該空間之**唯一最近出口 E\***。
  - 每個空間在圖面上**只保留並繪製 1 條**通往 E\* 的 `PathOfTravel`、1 個標籤與該路徑之轉折尺寸標註；連往其他出口的候選路徑於同一 Transaction 內自動刪除。
  - 回傳 `CandidateExits`（各候選出口距離比選明細，`IsNearest` 標示採用者）與 `ExitDoors[].AssignedRoomCount`（各出口被擇為最近出口的空間數）。
- `maxAllowedMeters`: Step 2 判定之法規上限公尺數
- `dimensionSegments`: （選填，預設 `true`）自動於逃生路徑每個轉折線段（長度 `>= 10cm`）上建立 Revit 原生線性尺寸標註（`Dimension`），極短轉折碎線段（`< 10cm`）仍計入總長但不單獨標註尺寸以維持圖面整潔。
- `occupancyCategory`: （選填）Step 2 判定之法規適用類組與構造別說明文字（例如 `"辦公場所（主要構造：防火構造）"`；類組代碼與條款須由使用者確認後再填，不可自行配對），將寫入檢討結果的「法規適用類組」欄位。
- **全程室內尋路保障機制（三道防線）**：
  1. **出口門目標點向室內側內縮**：自動依門扇方向與 `doc.GetRoomAtPoint` 將逃生終點鎖定於室內空間側，防止路徑由建築物外皮接近。
  2. **非目標建築外門計算期臨時阻斷**：自動識別樓層中非屬 `exitDoorIds` 之建築外門（含帷幕牆外門），於 `PathOfTravel.CreateMapped` 計算期間在室外側建立臨時 U 型阻斷牆（算完立即清除），強制尋路引擎 100% 沿室內走廊與室內門行進，不會穿出中庭或室外空地。
  3. **路徑線段全程室內幾何檢核**：對每條候選路徑線段進行 `doc.GetRoomAtPoint` 連續取樣驗證，自動剔除任何跨越建築外部無效區段之路徑。

等待 C# 端回傳每個房間的實測最遠距離（`ActualDistanceMeters`）、各轉折線段長度陣列（`SegmentLengthsMeters`）、新建轉折尺寸標註 ID（`SegmentDimensionIds`）、對應出口（`TargetExit`）、合格狀態（`IsCompliant`）、自動建立於 Revit 專案明細表清單中的「避難步行距離檢討表」明細表 ID（`ScheduleId`，**僅建立為 Revit 的 `ViewSchedule` 明細表，不直接排版放置到檢討樓層的圖紙上**）。

### Step 4：撰寫正式法規檢討文字並智慧尋空輸出至圖紙（明細表僅存於 Revit 專案，不排版上圖紙）
> **⚠ `generate_egress_sheet_note` 會刪除**目標圖紙上所有內文含「避難步行距離」或「建築技術規則第93條」的既有 `TextNote`（包含使用者自己寫的備註）；同名明細表「避難步行距離檢討表」也會被刪除並重建（`placeScheduleOnSheet` 為 false 時，其既有的圖紙放置一併移除）；沒有 dryRun。執行前先確認該圖紙上沒有需保留的同類備註，並建議在檔案副本上執行。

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
