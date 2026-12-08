/**
 * 房間避難路徑法規檢核與圖紙排版工具 (Egress Audit & Sheet Note Tools)
 *
 * 僅包含工具定義；實作位於 MCP/Core/Commands/EgressAuditService.cs 與
 * EgressSheetNoteService.cs。（僅路徑計算於 Revit 2025 以單一範例模型實機驗證；法規條文正確性未驗證）
 * 來源：contributor phondo（Path_Egress 分支）（協作整合：@Fanchiang0418）。
 */

import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const egressAuditTools: Tool[] = [
    {
        name: "audit_room_egress",
        title: "房間避難步行距離檢核（法規正確性未驗證）",
        description:
            "【狀態】路徑計算已於 Revit 2025 以單一範例模型實機驗證；法規上限與條文引用的正確性未驗證，不得未經人工複核作為送審依據。執行房間避難步行距離法規檢核。自動建立房間避難共用參數、由房間外圈頂點內縮 0.3m 計算至各避難出口門的室內逃生路徑，多出口時自動為每個房間擇定最近出口並僅保留 1 條最不利路徑、寫入合格狀態參數、隨距離檢討自動於 Revit 專案中建立或更新「避難步行距離檢討表」明細表（ViewSchedule，僅存於專案明細表清單、不直接排版至圖紙上）、套用視圖紅綠線型覆寫、中點標籤，並於每個轉折線段（>= 10cm）建立 Revit 原生線性尺寸標註。此工具會修改模型（Transaction）且具破壞性，會刪除：(a) 先前由本工具建立並標記（標記含房間 ID）、且標記房間為目標房間的 PathOfTravel——在專案所有視圖刪除，連同掛在其上的標籤；未標記的路徑（使用者手繪、範例模型原有、舊版工具建立者）在任何樓層與視圖都不會被刪；僅當 removeUnmarkedPathsInAuditView=true 時，才額外刪除「檢核視圖本身」中起點落在目標房間內的未標記路徑（會刪除使用者在該視圖手繪的路徑）；(b) 視圖中中點距舊路徑端點 2 ft 內的任何 Dimension（含手動標註），以及長度約 0.5 ft 且中點距舊路徑端點 0.15 ft 內的詳圖線；(c) 每次執行都刪除並重建明細表「避難步行距離檢討表」，其在所有圖紙上的既有放置一併消失；(d) 計算期間建立的臨時阻斷牆（算完移除）。其中 (a) 回傳 RemovedPreviousPaths：[{ViewId, ViewName, Count, TagCount}]（只含本工具標記的路徑）、RemovedUnmarkedPathsInAuditView（僅 opt-in 時）、UnmarkedPathsLeftInAuditView（檢核視圖中起點在目標房間、未標記而被保留的路徑數，畫面上可能出現重複路徑）、PathMarkerStorage（本次標記寫入 Comments 或 ExtensibleStorage 的數量）；(b) 的尺寸與詳圖線刪除仍只在檢核視圖內，其他視圖的尺寸與詳圖線不會被刪。沒有 dryRun，建議在檔案副本上執行，並先檢查視圖中舊路徑附近是否有手動放置的尺寸標註。【失敗與診斷】若所有房間都失敗，整組 TransactionGroup 會回復（RolledBack: true，模型完全不變，不重建明細表）；部分成功則保留成功的房間。【診斷模式永不修改模型】interiorCheck=\"off\" 或 createBarriers=false 時照常計算並回報距離與 Diagnostics，但一律回復整組 TransactionGroup（RolledBack: true）：不留下路徑、標籤、尺寸、房間參數或明細表變更；每房間 IsCompliant 改為「診斷模式（非有效檢核）」，僅保留實測距離；已不存在的元素 ID（PathOfTravelId、TagId、ScheduleId 等）回傳 null。每個失敗房間回傳 ErrorCode（ROOM_NOT_FOUND / ROOM_NOT_ENCLOSED / NO_FLOOR_PLAN / NO_START_POINTS / CREATE_MAPPED_EXCEPTION / CREATE_MAPPED_NULL / CREATE_MAPPED_EMPTY / ALL_PATHS_INVALID / ALL_REJECTED_INTERIOR）、Error 文字，與該房間的 Diagnostics（StartPoints、CreateMapped、InteriorCheck）；頂層 Diagnostics 含 View（視圖、階段、裁剪、樣板、樓層、選視圖分支）、ExitTargets（出口目標點產生分支與所在房間）、Barriers（臨時阻斷牆統計與 Wall.Create 失敗訊息）、PrepTransactionStatus。失敗時先讀 ErrorCode 與 Diagnostics 再決定下一步，不要盲目重試。室內房間查詢一律使用檢核平面視圖的階段（VIEW_PHASE；無則專案最後階段）；房間必須存在於該階段。回傳的 CandidateExits[].CoveredVertices 指「至少有一條通過全程室內檢核的路徑可到達該出口的內縮起點數」（PathOfTravel.CreateMapped 對每個起點×每個出口各算一條路徑，並非只連最近出口），TotalVertices 為內縮後起點總數。CandidateExits[] 對每個要求的出口門各有一筆；沒有任何通過室內檢核之路徑的出口以 Usable: false、CoveredVertices: 0、無距離列出，Reason 由該出口的狀態計數組成（例如 NoPathOfTravel × N、全程室內檢核剔除 × M）。【出口門前置驗證】在任何 Transaction 之前驗證每扇出口門：元素必須存在（EXIT_DOOR_NOT_FOUND）、必須是門（EXIT_DOOR_NOT_A_DOOR）、所在樓層必須等於檢核視圖樓層（EXIT_DOOR_WRONG_LEVEL）；違反時整個呼叫失敗，錯誤訊息開頭帶 [錯誤碼]，模型未被修改；樓層無法判定的門不拒絕，改於 Diagnostics.ExitDoorChecks 警告。【單位】每個回報的距離保留公尺欄位（…Meters）並新增專案單位顯示字串（ActualDistanceDisplay、MaxAllowedDisplay、SegmentLengthsDisplay、CandidateExits[].FarthestDistanceDisplay、頂層 MaxAllowedDisplay），頂層 ProjectLengthUnit 與 UnitsNote 說明明細表使用專案長度單位。【明細表只列有結果的房間】明細表以篩選器（結果欄位 Egress_Is_Compliant：HasValue 加 NotEqual 空字串，回傳於 ScheduleFilter）只列出有檢核結果的房間；先前執行遺留、不在本次 roomIds 內的結果會讓明細表混合不同次執行，這些房間列於 RoomsWithPreviousResults；clearPreviousResults=true 時，執行前先清除不在本次 roomIds 內房間的四個結果參數並移除本工具為這些房間標記的舊路徑與標籤（所有視圖；ClearedPreviousResults 列出；數值參數若定義不支援清除則退回寫 0 並計於 ClearedNumericParamsZeroFallbackCount）。maxAllowedMeters 須由使用者確認，不可自行假設；伺服器會拒絕缺少 maxAllowedMeters 的呼叫，且從不依距離推斷法規條款（occupancyCategory 未填時回傳「未指定（須由使用者確認）」）。",
        inputSchema: {
            type: "object",
            properties: {
                roomIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "欲檢核的房間 ElementId 清單",
                },
                exitDoorIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "作為避難出口的門 ElementId 清單（可傳入多個候選出口；每個房間會自動擇定最近出口，僅繪製 1 條動線）",
                },
                maxAllowedMeters: {
                    type: "number",
                    description: "法規容許最大步行距離公尺數",
                },
                dimensionSegments: {
                    type: "boolean",
                    description:
                        "是否自動於逃生路徑每個轉折線段（>= 10cm）上建立 Revit 原生線性尺寸標註（預設 true）",
                },
                exitSideRoomIds: {
                    type: "array",
                    items: { type: "number" },
                    description:
                        "（選填）位於避難路徑側的房間 ElementId（例如走廊）。當出口門兩側都有房間時，用來指定路徑側；未指定時優先採用 roomIds 內的房間，仍無法判定則取面積較大者，並於 Diagnostics.ExitTargets 回報選擇與原因",
                },
                interiorCheck: {
                    type: "string",
                    enum: ["strict", "off"],
                    description:
                        "【診斷開關，非正式檢核用】\"strict\"（預設）剔除任何不在室內的路徑；\"off\" 不剔除，但仍回報「若啟用會被剔除」的條數與取樣點。非預設值時結果帶 DiagnosticMode: true，且不是有效的法規檢核",
                },
                createBarriers: {
                    type: "boolean",
                    description:
                        "【診斷開關，非正式檢核用】是否建立臨時外門阻斷牆（預設 true）。設為 false 時結果帶 DiagnosticMode: true，且不是有效的法規檢核",
                },
                clearPreviousResults: {
                    type: "boolean",
                    description:
                        "（選填，預設 false）true 時，寫入本次結果前先清除「不在本次 roomIds 內」房間的四個避難結果參數，並移除本工具為這些房間標記的舊路徑與標籤（所有視圖，不刪未標記路徑）；false 時保留它們並於 RoomsWithPreviousResults 列出（明細表會混合不同次執行的結果）。診斷模式下不執行清除（整組回復）",
                },
                removeUnmarkedPathsInAuditView: {
                    type: "boolean",
                    description:
                        "（選填，預設 false）true 時，額外刪除「檢核視圖本身」中起點落在目標房間內的未標記 PathOfTravel——這會刪除使用者在該視圖手繪的路徑，也會刪除舊版工具（無標記）建立的路徑。其他視圖與其他樓層的未標記路徑永遠不會被刪。false 時這類路徑被保留並計入 UnmarkedPathsLeftInAuditView",
                },
                occupancyCategory: {
                    type: "string",
                    description:
                        "法規適用類組與構造說明文字（例如：'辦公場所（主要構造：防火構造）'，類組代碼與條款須由使用者確認）",
                },
            },
            required: ["roomIds", "exitDoorIds", "maxAllowedMeters"],
        },
    },
    {
        name: "generate_egress_sheet_note",
        title: "避難檢討圖紙說明與明細表產生（法規正確性未驗證）",
        description:
            "【狀態】路徑計算已於 Revit 2025 以單一範例模型實機驗證；法規條文正確性未驗證。建立或更新 Revit 專案中的「避難步行距離檢討表」明細表（預設僅存於 Revit 明細表清單、不直接排版到檢討樓層的圖紙上），並於指定圖紙放置法規檢討綜整說明文字（TextNote）。此工具會修改模型（Transaction）且具破壞性，會刪除：目標圖紙上所有內文含「避難步行距離」或「建築技術規則第93條」的既有 TextNote（包含使用者自己寫的備註），以及同名明細表（一律刪除並重建，其在所有圖紙上的既有放置一併消失，無論 placeScheduleOnSheet 為何；placeScheduleOnSheet 為 true 時僅在目標圖紙重新放置一份）。重建的明細表只列出有檢核結果的房間（篩選器回傳於 ScheduleFilter）。回應會回報刪除了什麼：DeletedTextNoteCount 與 DeletedTextNoteIds（被刪的 TextNote 數量與 ID）、RemovedSchedulePlacementCount 與 RemovedSchedulePlacements（隨舊明細表消失的圖紙放置，含圖號）、ScheduleDeletedAndRecreated 與 OldScheduleId → NewScheduleId。沒有 dryRun，建議在檔案副本上執行。",
        inputSchema: {
            type: "object",
            properties: {
                sheetNumber: {
                    type: "string",
                    description: '要放置法規檢討說明備註的目標圖號，例如 "A-101"',
                },
                regulationNoteText: {
                    type: "string",
                    description: "AI 根據建築技術規則自動彙整的法規說明與結論文字，支援換行符號",
                },
                placeScheduleOnSheet: {
                    type: "boolean",
                    description:
                        "是否將「避難步行距離檢討表」直接排版放置到圖紙上（預設 false，不放置於圖紙上，僅建立為 Revit 明細表視圖）",
                },
            },
            required: ["sheetNumber", "regulationNoteText"],
        },
    },
];
