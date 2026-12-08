---
name: walking-egress-review
description: "依台灣《建築技術規則》第 93 條自動執行 Revit 房間避難步行距離檢核、繪製最不利逃生路徑與紅綠視覺化標註、建立「避難步行距離檢討表」明細表，並於指定圖紙排版法規檢討說明文字（路徑計算已於 Revit 2025 單一範例模型驗證；法規正確性未驗證）。當使用者要求檢核步行距離、逃生距離、避難路徑、第 93 條檢討或圖紙自動排版時使用。觸發條件：步行距離、避難步行距離、逃生路徑、第93條、walking egress review、egress audit、避難檢核圖紙排版。"
---

# Walking Egress Review (避難步行距離檢核)

> **⚠ 驗證狀態**：已於 Revit 2025、單一範例模型驗證**路徑計算**；**法規上限與條文引用的正確性仍未驗證**。未經人工逐項複核，不得作為送審依據。
> 此 skill 與其工具由社群貢獻者 phondo 提供（來源分支 Path_Egress）（協作整合：@Fanchiang0418）。
> 這兩支工具會刪除既有元素（見 step 3/4）。`domain/references/building-code-tw.md` §3.3 的逃生距離（辦公 30 m、住宅 40 m 等）與貢獻者的 50 m 預設不一致，故本 skill 不設預設上限，一律先問使用者。
> 路徑結果、合格判定與圖紙排版必須由人工抽樣複核。
> 第 93 條及各款距離上限為貢獻者原文，**待對照 `domain/references/building-code-tw.md` 查證**，本 skill 不保證其法規正確性。

方法定義在 `domain/walking-egress-review.md`；本檔只編排工具順序。若兩者衝突，以 domain 為準。

## Sub-Workflows

### 1. 盤點房間與避難出口門
- 先 re-anchor：呼叫 `get_active_view` 取得當前視圖與樓層。
- 用 `get_rooms_by_level` 取居室（面積 > 0，排除管道間、機電空間、樓梯間本身）。
- 用 `query_elements` 找出避難出口門（Mark / Comments 含 `EXIT`、`安全梯`、`避難出口` 等）。無法判定時列出門清單請使用者指定。

### 2. 判定步行距離上限
`maxAllowedMeters` 必須由使用者提供類組／構造別或直接給定數值。**使用者未說明時必須先詢問，不得自行假設或套用預設值。**
`domain/references/building-code-tw.md` §3.3（住宅 40 m、辦公 30 m、商場 30 m、有自動灑水 +10 m）與貢獻者的 30/40/50 款表（貢獻者原文，待查證）不一致時，列出差異請使用者裁決。

### 3. 執行檢核
**會刪除，執行前須先取得使用者確認，建議在檔案副本上執行**：
(a) **本工具先前建立並標記**（標記含房間 ID）、標記房間為目標房間的 PathOfTravel，**在專案所有視圖**，連同掛在其上的標籤（回傳 `RemovedPreviousPaths`）；未標記的路徑（手繪、範例模型原有、舊版建立）永不刪除，除非 `removeUnmarkedPathsInAuditView: true`（預設 false，**會刪除檢核視圖中使用者手繪的路徑**，僅限檢核視圖；否則回傳 `UnmarkedPathsLeftInAuditView` 提醒可能有重複路徑）；(b) **僅檢核視圖**內中點距舊路徑端點 2 ft 內的任何 Dimension （含手動標註，先檢查視圖）與長度約 0.5 ft 且中點距舊路徑端點 0.15 ft 內的詳圖線（其他視圖的尺寸與詳圖線不會被刪）；(c) 每次都刪除並重建明細表「避難步行距離檢討表」其在所有圖紙上的既有放置隨之消失（ElementId 會變）；(d) 計算期間的臨時阻斷牆（算完移除）。沒有 dryRun。
呼叫 `audit_room_egress`（會修改模型：建立共用參數、PathOfTravel、標籤、尺寸標註、明細表）。
參數：`roomIds`、`exitDoorIds`（可多個候選出口，系統為每個空間擇最近出口；每扇門須存在、是門、且與檢核視圖同層，否則整個呼叫以 `EXIT_DOOR_NOT_FOUND` / `EXIT_DOOR_NOT_A_DOOR` / `EXIT_DOOR_WRONG_LEVEL` 失敗且不改模型）、`maxAllowedMeters`，選填 `dimensionSegments`、`occupancyCategory`、`exitSideRoomIds`（出口門兩側都有房間時指定路徑側房間）、`clearPreviousResults`（預設 false；true 時先清除不在本次 `roomIds` 內房間的舊結果與本工具標記的舊路徑／標籤；false 時這些房間列於回傳 `RoomsWithPreviousResults`，提醒明細表混合了不同次執行）；`interiorCheck`、`createBarriers` 是診斷開關，正式審查不得使用——**診斷模式永不修改模型**（整組回復、`IsCompliant` 改為「診斷模式（非有效檢核）」、已不存在的元素 ID 回傳 null）。
回傳為原始 JSON（`Results[]`、`CandidateExits` 等），每房間含最遠距離、轉折線段長度、對應出口與合格狀態；`CandidateExits[]` 對每個要求的出口各一筆，沒有可用路徑的出口以 `Usable: false` 與 `Reason` 列出。`…Meters` 為公尺；`…Display` 為專案單位字串，與明細表（專案單位）對照時用它。明細表只列有結果的房間。數字一律取自本次回傳，不可憑記憶補。
**失敗時先讀回傳的 `ErrorCode` 與 `Diagnostics`（逐房間與頂層），對照 domain 文件「失敗時怎麼看 Diagnostics」，不得盲目重試。** 全部房間失敗時模型已整組回復（`RolledBack: true`）；執行前須滿足 domain「前置條件」（路徑上含走廊的每個空間都有該階段的 Room、作用中為同層非樣板平面、裁剪涵蓋路線、出口門在同層）。

### 4. 輸出圖紙說明
**會刪除**目標圖紙上所有內文含「避難步行距離」或「建築技術規則第93條」的既有 TextNote（含使用者自己寫的），並刪除重建同名明細表；執行前確認圖紙上沒有需保留的同類備註。回傳會列出刪了什麼：`DeletedTextNoteCount` / `DeletedTextNoteIds`、`RemovedSchedulePlacementCount` / `RemovedSchedulePlacements`、`ScheduleDeletedAndRecreated`（`OldScheduleId` → `NewScheduleId`）；請把這些如實告知使用者。
依 domain 文件的文字格式撰寫 `regulationNoteText`，呼叫 `generate_egress_sheet_note`（預設 `placeScheduleOnSheet: false`，明細表僅存於專案）。

## 工具

| 工具名稱 | 用途 |
|---------|------|
| `get_active_view` | 取得當前視圖與樓層（re-anchor） |
| `get_rooms_by_level` | 取得目標樓層房間清單 |
| `query_elements` | 查詢門及其 Mark / Comments 以識別避難出口 |
| `audit_room_egress` | 計算最不利逃生路徑、寫入檢核參數、紅綠覆寫、標籤、轉折尺寸標註、建立檢討明細表（修改模型） |
| `generate_egress_sheet_note` | 建立／更新檢討明細表並於指定圖紙放置法規檢討說明文字（修改模型） |

## Reference
詳見 `domain/walking-egress-review.md` 與 `domain/references/building-code-tw.md`。
