/**
 * 工具標註 — 為每個 Tool 衍生 title 與 MCP ToolAnnotations（readOnlyHint / destructiveHint）
 *
 * 分類邏輯（依優先順序）：
 *   1. OVERRIDE            — 精確工具名稱覆寫（讀模型寫外部檔 / 只動環境-視圖狀態的例外）
 *   2. DESTRUCTIVE_NAMES   — 精確工具名稱，破壞性操作（不可逆刪除）
 *   3. READONLY_PREFIXES   — 名稱前綴比對，唯讀操作
 *   4. 其餘（含 WRITE_PREFIXES 比對到的與完全比對不到的）— 預設視為非破壞性寫入操作
 */

import { Tool, ToolAnnotations } from "@modelcontextprotocol/sdk/types.js";

/** 唯讀工具的名稱前綴（readOnlyHint=true, destructiveHint=false） */
export const READONLY_PREFIXES: string[] = [
    "get_",
    "query_",
    "analyze_",
    "check_",
    "list_",
    "measure_",
    "read_",
    "trace_",
    "detect_",
    "diagnose_",
    "calculate_",
    "preview_",
    "scan_",
    "debug_",
    "zoom_",
    // pick_points / pick_elements：只等使用者點選並回傳座標或元件資訊，不開 Transaction、不改選取集
    "pick_",
];

/** 寫入類工具的名稱前綴（readOnlyHint=false, destructiveHint=false） */
export const WRITE_PREFIXES: string[] = [
    "create_",
    "modify_",
    "set_",
    "batch_",
    "move_",
    "apply_",
    "assign_",
    "change_",
    "align_",
    "arrange_",
    "sync_",
    "copy_",
    "renumber_",
    "remap_",
    "flip_",
    "hide_",
    "unhide_",
    "join_",
    "rejoin_",
    "unjoin_",
    "link_",
    "place_",
    "position_",
    "override_",
    "clear_",
    "convert_",
    "grade_",
    "duplicate_",
    "adjust_",
    "add_",
    "auto_",
    "scale_",
    "shift_",
    "import_",
];

/** 精確工具名稱：破壞性操作（destructiveHint=true） */
export const DESTRUCTIVE_NAMES: Set<string> = new Set([
    "delete_element",
    "dedup_detail_elements_in_view",
    // 會從 MEP 尺寸目錄移除項目。雖然預設 dryRun、會擋下模型仍在使用的尺寸、
    // 且偵測到誤刪會自動復原，但「移除」本身仍應對 host 誠實標示，讓它有機會加確認關卡。
    "curate_mep_sizes",
    // (實驗性) existingPolicy='replace' 會刪除目標房間內完全包含的天花板與其上燈具後再複製；預設 skip、預設 dryRun。
    "copy_room_ceilings_with_lighting",
    // (實驗性) 族群文件內刪除元素／參數（rfa_delete_elements 的 dryRun 也是「真的刪再回復」）。
    "rfa_delete_elements",
    "rfa_delete_parameter",
    // (實驗性) undo 會刪除先前 apply 建立的窗，連同 Revit 連帶刪除的依附元素；apply 之後的手動修改也會消失。
    "undo_smoke_exhaust_window_plan",
    "undo_smoke_exhaust_window_replacement",
    // 名稱讀起來像檢核／產生說明，但 handler 會提交 Transaction 並刪除不一定由它們自己建立的元素：
    // audit_room_egress 刪除既有 PathOfTravel、附近的 Dimension／詳圖線並重建明細表；
    // generate_egress_sheet_note 刪除圖紙上含特定關鍵字的既有 TextNote。
    "audit_room_egress",
    "generate_egress_sheet_note",
    // (實驗性, wave T-B #173) 刪除 Area（可連同面積邊界線）；實際刪除 Area 前強制寫新的 .xlsx 備份。
    "delete_areas",
]);

type ClassificationHints = Pick<ToolAnnotations, "readOnlyHint" | "destructiveHint"> & {
    readOnlyHint: boolean;
    destructiveHint: boolean;
};

/**
 * 精確工具名稱覆寫表：前綴規則無法正確反映實際行為的例外
 *   - export_*：會讀取模型，但寫入的是外部檔案，非 Revit 模型本身 → readOnlyHint=true
 *   - import_excel_to_drafting_views：方向相反，不是 export。它讀的是外部 Excel，寫的是 Revit 模型
 *     （`overwrite ?? true`，同名 Drafting View 會先 `doc.Delete` 再重建；
 *     MCP/Core/Commands/CommandExecutor.Legend.cs）。曾被歸類為「寫外部檔」而標成唯讀，那是把
 *     export 的理由套在 import 上 → 現為 readOnlyHint=false + destructiveHint=true（issue #137）。
 *   - select_element, set_active_view, override_element_graphics, clear_element_override,
 *     colorize_clashes, set_category_visibility, hide_elements, unhide_elements：
 *     只異動環境／視圖狀態（選取、作用視圖、圖形覆寫、可見性），不異動 Revit 模型本身
 *   - diagnose_curtain_wall_elevation_dimensions：名稱是 diagnose_ 前綴，但它會寫入。
 *     `rollback` 預設 true、可設 false；設 false 時（level_offset 以外的模式）診斷尺寸會留在模型裡。
 *     前綴規則會判它 readOnlyHint=true，那是錯的宣稱 → 明確覆寫為寫入型。
 */
export const OVERRIDE: Record<string, ClassificationHints> = {
    export_families: { readOnlyHint: true, destructiveHint: false },
    export_clash_report: { readOnlyHint: true, destructiveHint: false },
    // (實驗性) 只做幾何查詢（鉛直線求交、到牆位置線距離），不開交易；find_ 不在唯讀前綴表。
    find_host_at_point: { readOnlyHint: true, destructiveHint: false },
    export_smoke_review_excel: { readOnlyHint: true, destructiveHint: false },
    // 讀圖紙、寫外部 PDF 檔，不異動 Revit 模型（無 Transaction）→ 同其他 export_* 歸類為唯讀
    export_sheets_pdf: { readOnlyHint: true, destructiveHint: false },
    // 讀外部 Excel、寫 Revit 模型：同名 Drafting View 預設先刪後建（overwrite 預設 true）→ 破壞性寫入
    import_excel_to_drafting_views: { readOnlyHint: false, destructiveHint: true },
    // 讀模型、寫系統暫存圖檔（預設用完即刪），不異動 Revit 模型 → 同 export_* 歸類為唯讀
    capture_view_image: { readOnlyHint: true, destructiveHint: false },
    // 讀模型與原始 CAD 檔、寫外部 issues.csv／input.json，沒有 Transaction → 同 export_* 歸類為唯讀。
    // audit_ 不是唯讀前綴，不覆寫的話會落到預設的寫入型
    audit_dwg_import: { readOnlyHint: true, destructiveHint: false },
    // 讀連結 CAD 的原始檔、寫外部尺寸表 CSV，沒有 Transaction → 同其他 export_* 歸類為唯讀
    export_dwg_size_table: { readOnlyHint: true, destructiveHint: false },

    // ── issue #137：前綴規則（analyze_ / check_ / get_）判為唯讀，但這些工具的 C# handler
    //    在「預設參數」下就會開 Transaction 並 Commit。前綴本身仍由其他約 80 支工具倚賴，
    //    因此逐支覆寫而不動 READONLY_PREFIXES。QA/QC 9-3 會以 C# handler 反查驗證這些宣稱。
    //    附帶一致性說明：下面 override_element_graphics / clear_element_override /
    //    colorize_clashes / hide_elements 之所以是 readOnlyHint=false，就是因為它們做的事
    //    （圖形覆寫、可見性）正是這三支 check_* 預設會做的事。修正後兩組宣稱才一致。
    // 預設 paramName 未指定時不再寫入；但明確給 paramName 時會回寫樓板參數 → 仍是寫入型工具
    analyze_floor_slopes: { readOnlyHint: false, destructiveHint: false },
    // colorizeViolations 預設 true：會覆寫牆的圖形（MCP/Core/CommandExecutor.cs）
    check_exterior_wall_openings: { readOnlyHint: false, destructiveHint: false },
    // colorize 預設 true：會複製視圖並上色（MCP/Core/Commands/CommandExecutor.SmokeExhaust.cs）
    check_smoke_exhaust_windows: { readOnlyHint: false, destructiveHint: false },
    // colorize 預設 true：同上，樓層有效開口版本
    check_floor_effective_openings: { readOnlyHint: false, destructiveHint: false },
    // 預設會清除舊標記（doc.Delete）並建立 FilledRegion 標示不足淨高處
    check_stair_headroom: { readOnlyHint: false, destructiveHint: false },
    // includeFinishLayers 預設 false，但只要帶入任一 default*Finish 就會寫入房間粉刷參數並建明細表
    get_room_surface_areas: { readOnlyHint: false, destructiveHint: false },

    // 超跑車道檢核：預設會在作用視圖以圖形覆寫著色（Transaction.Commit）→ 寫入型（實驗性工具）
    check_ramp_slope_compliance: { readOnlyHint: false, destructiveHint: false },
    check_ramp_transition_geometry: { readOnlyHint: false, destructiveHint: false },
    check_ramp_turning_radius: { readOnlyHint: false, destructiveHint: false },

    // 排煙窗 plan_*：只讀模型、計算並暫存計畫（記憶體），不開 Transaction（實驗性工具）
    plan_smoke_exhaust_window_plan: { readOnlyHint: true, destructiveHint: false },
    plan_smoke_exhaust_window_retrofit: { readOnlyHint: true, destructiveHint: false },
    plan_smoke_exhaust_window_replacement: { readOnlyHint: true, destructiveHint: false },
    select_element: { readOnlyHint: false, destructiveHint: false },
    set_active_view: { readOnlyHint: false, destructiveHint: false },
    override_element_graphics: { readOnlyHint: false, destructiveHint: false },
    clear_element_override: { readOnlyHint: false, destructiveHint: false },
    colorize_clashes: { readOnlyHint: false, destructiveHint: false },
    set_category_visibility: { readOnlyHint: false, destructiveHint: false },
    hide_elements: { readOnlyHint: false, destructiveHint: false },
    unhide_elements: { readOnlyHint: false, destructiveHint: false },
    // 只改視圖屬性（視圖範圍、連結在該視圖的顯示方式），不異動模型幾何
    set_view_range: { readOnlyHint: false, destructiveHint: false },
    set_link_display_settings: { readOnlyHint: false, destructiveHint: false },

    diagnose_curtain_wall_elevation_dimensions: { readOnlyHint: false, destructiveHint: false },

    // rfa_ 前綴蓋掉了 get_ 動詞，前綴規則會誤判為寫入；它只讀取族群文件。
    rfa_get_document_info: { readOnlyHint: true, destructiveHint: false },
    // 檢討 / 影像工具會建立「AI檢討_*」3D 視圖，並可選擇放置標記或上色 → 屬寫入型（非破壞性）
    check_beam_clear_height: { readOnlyHint: false, destructiveHint: false },
    check_mep_spacing: { readOnlyHint: false, destructiveHint: false },
    export_view_image: { readOnlyHint: false, destructiveHint: false },
    // check_ 前綴但會建立「坵塊限建疊圖」並先刪除自己先前建立的舊疊圖元素（Transaction + doc.Delete）→ 寫入型（實驗性，harvest H5）
    check_grading_parcel_limits: { readOnlyHint: false, destructiveHint: false },
    // (實驗性, wave T-B #173) 讀 Area、寫新的外部 .xlsx（既有檔拒絕），不開 Transaction → 同其他 export_* 歸類為唯讀
    export_area_list: { readOnlyHint: true, destructiveHint: false },
};

/**
 * 依工具名稱分類出 readOnlyHint / destructiveHint。
 * 比對優先順序：OVERRIDE > DESTRUCTIVE_NAMES > READONLY_PREFIXES > 預設（非破壞性寫入）。
 */
export function classify(name: string): ClassificationHints {
    const override = OVERRIDE[name];
    if (override) {
        return { readOnlyHint: override.readOnlyHint, destructiveHint: override.destructiveHint };
    }

    if (DESTRUCTIVE_NAMES.has(name)) {
        return { readOnlyHint: false, destructiveHint: true };
    }

    if (READONLY_PREFIXES.some((prefix) => name.startsWith(prefix))) {
        return { readOnlyHint: true, destructiveHint: false };
    }

    // 涵蓋 WRITE_PREFIXES 比對到的工具，以及完全比對不到任何前綴／覆寫表的工具（安全預設）。
    return { readOnlyHint: false, destructiveHint: false };
}

/** 常見英文縮寫，句尾標點判定時不視為句子終止（例如 "e.g." "i.e." "etc."） */
const ABBREVIATION_SUFFIX = /(?:^|[^A-Za-z])(?:e\.g|i\.e|etc|vs|approx)\.$/i;

/**
 * 取 description 的「第一子句」：在中文句號「。」或後面接空白／字串結尾的「.」「!」「?」處截斷，
 * 並略過常見縮寫（避免在小數點或 "e.g." 這類縮寫處誤判斷句）。
 */
function firstClause(description: string): string {
    const text = description.trim();
    const terminatorRegex = /[。!?]|\.(?=\s|$)/g;

    let match: RegExpExecArray | null;
    while ((match = terminatorRegex.exec(text)) !== null) {
        if (match[0] === ".") {
            const precedingText = text.slice(0, match.index + 1);
            if (ABBREVIATION_SUFFIX.test(precedingText)) {
                continue;
            }
        }
        return text.slice(0, match.index).trim();
    }

    return text;
}

/** 將 snake_case（或含連字號）的工具名稱轉成 Title Case，作為沒有 description 時的後備標題 */
function toTitleCase(name: string): string {
    return name
        .split(/[_-]+/)
        .filter((word) => word.length > 0)
        .map((word) => word.charAt(0).toUpperCase() + word.slice(1))
        .join(" ");
}

const MAX_TITLE_LENGTH = 60;

/**
 * 衍生人類可讀的工具標題：優先取 description 的第一子句（截斷至約 60 字），
 * 若 description 不存在或為空，則將 snake_case 名稱轉成 Title Case。
 */
export function deriveTitle(tool: Tool): string {
    const description = tool.description;
    if (description && description.trim().length > 0) {
        let clause = firstClause(description);
        if (clause.length > MAX_TITLE_LENGTH) {
            clause = clause.slice(0, MAX_TITLE_LENGTH).trim();
        }
        if (clause.length > 0) {
            return clause;
        }
    }

    return toTitleCase(tool.name);
}

/**
 * 回傳 tool 的淺拷貝，補上 title（僅在缺少時）與 annotations（僅在缺少時，
 * 不覆寫既有 annotations）。不修改 tool 的行為或 inputSchema。
 */
export function withAnnotations(tool: Tool): Tool {
    const { readOnlyHint, destructiveHint } = classify(tool.name);

    // 空字串 / 全空白的 title 視為「缺少」，避免傳遞空標題（會使 QAQC Phase 9-1 失敗）。
    const hasTitle = typeof tool.title === "string" && tool.title.trim().length > 0;
    const title = hasTitle ? tool.title!.trim() : deriveTitle(tool);

    const existing: ToolAnnotations = tool.annotations ?? {};
    const existingTitle =
        typeof existing.title === "string" && existing.title.trim().length > 0
            ? existing.title
            : title;

    const result: Tool = { ...tool };
    result.title = hasTitle ? tool.title : title;

    // 補齊缺漏的 annotation 欄位，但不覆寫既有的合法布林值 / 其他 key。
    result.annotations = {
        ...existing,
        title: existingTitle,
        readOnlyHint:
            typeof existing.readOnlyHint === "boolean" ? existing.readOnlyHint : readOnlyHint,
        destructiveHint:
            typeof existing.destructiveHint === "boolean" ? existing.destructiveHint : destructiveHint,
    };

    return result;
}
