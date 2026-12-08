/**
 * 房間避難路徑法規檢核與圖紙排版工具 (Egress Audit & Sheet Note Tools)
 *
 * 僅包含工具定義；實作位於 MCP/Core/Commands/EgressAuditService.cs 與
 * EgressSheetNoteService.cs。（未經實機驗證）
 * 來源：contributor phondo（Path_Egress 分支）（協作整合：@Fanchiang0418）。
 */

import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const egressAuditTools: Tool[] = [
    {
        name: "audit_room_egress",
        title: "房間避難步行距離檢核（未經實機驗證）",
        description:
            "【未經實機驗證】執行房間避難步行距離法規檢核。自動建立房間避難共用參數、由房間外圈頂點內縮 0.3m 計算至各避難出口門的室內逃生路徑，多出口時自動為每個房間擇定最近出口並僅保留 1 條最不利路徑、寫入合格狀態參數、隨距離檢討自動於 Revit 專案中建立或更新「避難步行距離檢討表」明細表（ViewSchedule，僅存於專案明細表清單、不直接排版至圖紙上）、套用視圖紅綠線型覆寫、中點標籤，並於每個轉折線段（>= 10cm）建立 Revit 原生線性尺寸標註。此工具會修改模型（Transaction）且具破壞性，會刪除：(a) 起點落在目標房間內的所有既有 PathOfTravel（含使用者手繪）；(b) 視圖中中點距舊路徑端點 2 ft 內的任何 Dimension（含手動標註），以及長度約 0.5 ft 且中點距舊路徑端點 0.15 ft 內的詳圖線；(c) 每次執行都刪除並重建明細表「避難步行距離檢討表」，其在所有圖紙上的既有放置一併消失；(d) 計算期間建立的臨時阻斷牆（算完移除）。沒有 dryRun，建議在檔案副本上執行，並先檢查視圖中舊路徑附近是否有手動放置的尺寸標註。maxAllowedMeters 須由使用者確認，不可自行假設；伺服器會拒絕缺少 maxAllowedMeters 的呼叫，且從不依距離推斷法規條款（occupancyCategory 未填時回傳「未指定（須由使用者確認）」）。",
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
        title: "避難檢討圖紙說明與明細表產生（未經實機驗證）",
        description:
            "【未經實機驗證】建立或更新 Revit 專案中的「避難步行距離檢討表」明細表（預設僅存於 Revit 明細表清單、不直接排版到檢討樓層的圖紙上），並於指定圖紙放置法規檢討綜整說明文字（TextNote）。此工具會修改模型（Transaction）且具破壞性，會刪除：目標圖紙上所有內文含「避難步行距離」或「建築技術規則第93條」的既有 TextNote（包含使用者自己寫的備註），以及同名明細表（一律刪除並重建，其在所有圖紙上的既有放置一併消失，無論 placeScheduleOnSheet 為何；placeScheduleOnSheet 為 true 時僅在目標圖紙重新放置一份）。沒有 dryRun，建議在檔案副本上執行。",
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
