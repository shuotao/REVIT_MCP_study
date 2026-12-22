/**
 * Revit MCP 工具定義 — 相容層
 *
 * 此檔案保留為相容層，實際工具定義已拆分到模組檔案：
 *   base-tools.ts, wall-tools.ts, room-tools.ts,
 *   visualization-tools.ts, schedule-tools.ts, mep-tools.ts
 *
 * 匯總與 Profile 篩選邏輯在 index.ts
 */

import { RevitSocketClient } from "../socket.js";
import { Tool } from "@modelcontextprotocol/sdk/types.js";
import {
    registerRevitTools as registerProfileTools,
    registerAllRevitTools as registerAllProfileTools,
    isExperimentalToolBlocked,
    EXPERIMENTAL_ENV,
} from "./index.js";
import { executeLinkDisplayCopy } from "./link-display-copy.js";
import { runBatchedFrames, WalkthroughFrameBatchResponse } from "./walkthrough-batch.js";

/**
 * 依 Profile 註冊工具（實際 Profile 篩選邏輯在 index.ts）
 */
export function registerRevitTools(): Tool[] {
    return registerProfileTools();
}

/**
 * 完整工具宇集（含預設不註冊的實驗性工具），給 QA/QC 與索引產生器用。
 */
export function registerAllRevitTools(): Tool[] {
    return registerAllProfileTools();
}

/**
 * 依命令名稱決定 Node 端等待 Revit 回應的逾時（毫秒）。
 */
export function commandTimeoutMs(commandName: string): number {
    // (實驗性) 大批次複製／批次標註／改定位線可能超過 120 秒，沿用 fork 的 600 秒。
    if (["set_wall_location_lines", "copy_elements_to_levels", "batch_annotate_sections", "export_plan_region_image"].includes(commandName)) return 600000;
    // 跨文件命令需要較長 timeout（開啟 .rvt/.rfa 檔案較費時）
    const CROSS_DOC_COMMANDS = new Set(["rfa_new_family", "rfa_open_family", "rfa_load_into_project", "rfa_place_nested_family", "rfa_import_cad", "read_source_file_sheets", "copy_sheets_from_file", "sync_sheet_parameters_from_source", "inject_green_material_into_family"]);

    // 開檔、存檔、重載連結、匯出影像都可能遠超過 30 秒（大模型存檔、地形連結重載尤其明顯）。
    // 逾時斷在中途會讓使用者以為失敗，實際上 Revit 還在跑 —— 所以一律給長 timeout。
    const SLOW_COMMANDS = new Set(["open_document", "save_document", "reload_links", "capture_view_image", "run_camera_keyplan", "list_cameras", "run_camera_overview", "create_camera_sheet", "batch_replace_text", "renumber_opening_type_marks", "sync_curtain_panel_host_level", "export_sheets", "export_model_gltf", "export_walkthrough_package", "export_walkthrough_frames", "export_family_previews"]);

    // 全模型檢討（含連結模型逐點射線 / 逐段實體過濾）與影像輸出在大型專案可能超過 120 秒；
    // 逾時後 Revit 仍會繼續跑，重跑會重複放標記，所以給 300 秒。
    const LONG_RUNNING_COMMANDS = new Set(["check_beam_clear_height", "check_mep_spacing", "check_area_calculation", "update_area_formulas", "update_area_cut_lines", "export_view_image", "batch_modify_elements", "create_wall_outline_area", "adjust_wall_tops_to_structure", "create_beams_between_columns", "create_floors_from_beams", "audit_room_egress", "relink_material_images", "grade_toposolid_to_floors", "solve_balanced_elevation", "create_grading_scheme_view", "create_cutfill_heatmap", "create_slope_heatmap", "create_grading_presentation", "create_grading_comparison_sheet", "export_grading_comparison", "generate_grading_analysis", "check_grading_parcel_limits", "create_floor_from_plan_data"]);

    // 互動點選：停在 Revit 等使用者切視窗、點選，時間由人決定，給 300 秒（pick-tools.ts）。
    const INTERACTIVE_COMMANDS = new Set(["pick_points", "pick_elements"]);

    // 批次出 PDF：每張圖紙各匯出一次，逾時斷在中途時 Revit 仍會繼續輸出 → 30 分鐘；雲形線標註掃全專案 → 120 秒
    if (commandName === "export_sheets_pdf") return 1800000;
    if (commandName === "annotate_revision_clouds") return 120000;

    if (LONG_RUNNING_COMMANDS.has(commandName) || INTERACTIVE_COMMANDS.has(commandName)) return 300000;
    if (CROSS_DOC_COMMANDS.has(commandName) || SLOW_COMMANDS.has(commandName)) return 120000;
    return 30000;
}

/**
 * 執行 Revit 工具
 */
export async function executeRevitTool(
    toolName: string,
    args: Record<string, any>,
    client: RevitSocketClient
): Promise<any> {
    // 實驗性工具未啟用時拒絕：tools/list 不列出它，但 client 仍可能直接送出名稱
    // （舊的工具快取、手打、其他 client），所以在送進 Revit 之前再擋一次。
    if (isExperimentalToolBlocked(toolName)) {
        throw new Error(
            `工具 ${toolName} 是實驗性工具（未經 Revit 實機驗證），預設停用。` +
                `要使用請在 MCP client 設定 env "${EXPERIMENTAL_ENV}": "1" 後重啟。`
        );
    }

    if (toolName === "copy_link_display_settings") {
        return executeLinkDisplayCopy(args, client);
    }

    // export_walkthrough_frames：exportAll !== false（含未指定）時，MCP server 自動分批續跑直到完成（實驗性工具）
    if (toolName === "export_walkthrough_frames" && args.exportAll !== false) {
        return runBatchedFrames(async (batchArgs) => {
            const response = await client.sendCommand("export_walkthrough_frames", batchArgs, commandTimeoutMs("export_walkthrough_frames"));
            if (!response.success) {
                throw new Error(response.error || "命令執行失敗");
            }
            return response.data as WalkthroughFrameBatchResponse;
        }, args as { packageDir: string; exportAll?: boolean; [key: string]: unknown });
    }

    // 將工具名稱轉換為 Revit 命令名稱
    // 如果是 query_elements_with_filter，映射到 C# 的 query_elements
    const commandName = toolName === "query_elements_with_filter" ? "query_elements" : toolName;

    const timeoutMs = commandTimeoutMs(commandName);

    // 發送命令到 Revit
    const response = await client.sendCommand(commandName, args, timeoutMs);

    if (!response.success) {
        throw new Error(response.error || "命令執行失敗");
    }

    return response.data;
}
