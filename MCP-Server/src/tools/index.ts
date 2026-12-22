/**
 * 工具註冊中心 — 根據 MCP_PROFILE 篩選載入的工具模組
 *
 * Profile 設定方式（AI Client config）：
 *   "env": { "MCP_PROFILE": "architect" }
 *
 * 可用 Profile：full（預設）, architect, mep, structural, fire-safety
 *
 * 實驗性工具（EXPERIMENTAL_MODULES）：從 fork 收編、只經過編譯與離線檢查、尚未在 Revit 實機驗證的工具。
 * 預設不出現在任何 profile；設定 "REVIT_MCP_EXPERIMENTAL": "1" 才會加到目前 profile 後面。
 * 除了不列出，index.ts 的 CallTool 也會拒絕執行（見 isExperimentalToolBlocked），
 * 所以不能靠「知道名字」繞過。實機驗證過的模組從 EXPERIMENTAL_MODULES 移到上面的 profile 即可「轉正」。
 */

import { Tool } from "@modelcontextprotocol/sdk/types.js";
import { withAnnotations } from "./annotations.js";
import { withAppUi } from "../apps/register-apps.js";
import { baseTools } from "./base-tools.js";
import { wallTools } from "./wall-tools.js";
import { roomTools } from "./room-tools.js";
import { corridorAnalysisTools } from "./corridor-analysis-tools.js";
import { visualizationTools } from "./visualization-tools.js";
import { scheduleTools } from "./schedule-tools.js";
import { mepTools } from "./mep-tools.js";

import { curtainWallTools } from "./curtain-wall-tools.js";
import { smokeExhaustTools } from "./smoke-exhaust-tools.js";
import { STAIR_COMPLIANCE_TOOLS } from "./stair-compliance-tools.js";
import { sheetTools } from "./sheet-tools.js";
import { detailComponentTools } from "./detail-component-tools.js";
import { openingTypeTools } from "./opening-type-tools.js";
import { dimensionTools } from "./dimension-tools.js";
import { dependentViewTools } from "./dependent-view-tools.js";
import { clashTools } from "./clash-tools.js";
import { doorWindowLegendTools } from "./door-window-legend-tools.js";
import { listSeedsTools } from "./list-seeds-tools.js";
import { dimensionTypeTools } from "./dimension-type-tools.js";
import { legendViewTools } from "./legend-view-tools.js";
import { dwgColumnTools } from "./dwg-column-tools.js";
import { dwgBeamTools } from "./dwg-beam-tools.js";
import { dwgAuditTools } from "./dwg-audit-tools.js";
import { cadBlockPlacementTools } from "./cad-block-placement-tools.js";
import { cadLinkTools } from "./cad-link-tools.js";
import { structureTools } from "./structure-tools.js";
import { parallelSectionTools } from "./parallel-section-tools.js";
import { smokeDetectorTools } from "./smoke-detector-tools.js";
import { gradingTools } from "./grading-tools.js";
import { detailCopyTools } from "./detail-copy-tools.js";
import { scopeBoxTools } from "./scope-box-tools.js";
import { viewCropBoxTools } from "./view-cropbox-tools.js";
import { textNoteTools } from "./text-note-tools.js";
import { titleblockAlignTools } from "./titleblock-align-tools.js";
import { viewCreationTools } from "./view-creation-tools.js";
import { viewportPositionTools } from "./viewport-position-tools.js";
import { crossDocumentTools } from "./cross-document-tools.js";
import { legendTools } from "./legend-tools.js";
import { scaffoldTools } from "./scaffold-tools.js";
import { viewDuplicateTools } from "./view-duplicate-tools.js";
import { fillRegionTools } from "./fill-region-tools.js";
import { ifcStructuralSyncTools } from "./ifc-structural-sync-tools.js";
import { templateFilterTools } from "./template-filter-tools.js";
import { egressAuditTools } from "./egress-audit-tools.js";
import { tagsTools } from "./tags-tools.js";
import { gridTools } from "./grid-tools.js";
import { modelReviewTools } from "./model-review-tools.js";
import { areaFormulaTools } from "./area-formula-tools.js";
import { numberingTools } from "./numbering-tools.js";
import { stairAnnotationTools } from "./stair-annotation-tools.js";
import { sheetCreateTools } from "./sheet-create-tools.js";
import { viewCaptureTools } from "./view-capture-tools.js";
import { fillPatternTools } from "./fill-pattern-tools.js";
import { viewRangeTools } from "./view-range-tools.js";
import { linkDisplayTools } from "./link-display-tools.js";
import { documentTools } from "./document-tools.js";
import { cameraTools } from "./camera-tools.js";
import { cameraManagerTools } from "./camera-manager-tools.js";
import { materialGraphicsTools } from "./material-graphics-tools.js";
import { rfaFamilyTools } from "./rfa-family-tools.js";
import { expRfaFamilyTools } from "./exp-rfa-family-tools.js";
import { pickTools } from "./pick-tools.js";
import { expPaintedAreaTools } from "./exp-painted-area-tools.js";
import { expRevisionPdfTools } from "./exp-revision-pdf-tools.js";
import { expConcreteCalloutCadTools } from "./exp-concrete-callout-cad-tools.js";
import { expScheduleCurtainTools } from "./exp-schedule-curtain-tools.js";
import { expRampTools } from "./exp-ramp-tools.js";
import { expSmokeWindowPlanTools } from "./exp-smoke-window-plan-tools.js";
import { expModelEditTools } from "./exp-model-edit-tools.js";
import { expInteriorReviewTools } from "./exp-interior-review-tools.js";
import { expElevationTools } from "./exp-elevation-tools.js";
import { expElevationExtentTools } from "./exp-elevation-extent-tools.js";
import { expRoomCeilingTools } from "./exp-room-ceiling-tools.js";
import { expGradingTools } from "./exp-grading-tools.js";
import { expSiteTools } from "./exp-site-tools.js";
import { expWalkthroughTools } from "./exp-walkthrough-tools.js";
import { expSheetOutputTools } from "./exp-sheet-output-tools.js";
import { expFamilyTools } from "./exp-family-tools.js";
import { expJoinTools } from "./exp-join-tools.js";
// wave H6（2026-12-22）：@jw1210 剖面與 PDF 平面轉 Revit、@ottina DWG 雙線牆
import { expSectionByLineTools } from "./exp-section-by-line-tools.js";
import { expPlanDataTools } from "./exp-plan-data-tools.js";
import { expDwgWallTools } from "./exp-dwg-wall-tools.js";
// wave T-C2（2026-12-22）：#174 材質盤點／批次編輯、房間逐面材質、依樓層建平面、視圖比例、參數表批次寫值（規格 @Jacky820507）
import { expMaterialViewParamTools } from "./exp-material-view-param-tools.js";
// wave T-C1 (#174): room finish tools written from proposal #174
import { expRoomFinishTools } from "./exp-room-finish-tools.js";
// wave T-B（proposal #173，@Jacky820507 規格）：面積計畫批次工具
import { expAreaPlanTools } from "./exp-area-plan-tools.js";
// wave T-A（2026-12-22）：@Jacky820507 工具提案 #170 #172（依規格實作）
import { expExcelSheetTools } from "./exp-excel-sheet-tools.js";

/**
 * 診斷與環境層工具：擷取畫面、填充樣式查詢、視圖範圍、連結顯示設定、文件操作、相機位置、材質圖形。
 * 這些不綁特定專業領域（排查「為什麼看不到」「為什麼設了沒反應」到處都會用到），
 * 所以每個 profile 都要有，不隨 architect/mep/structural 切換而消失。
 */
const DIAGNOSTIC_TOOLS = [
    viewCaptureTools,
    fillPatternTools,
    viewRangeTools,
    linkDisplayTools,
    documentTools,
    cameraTools,
    materialGraphicsTools,
    // 互動點選不屬任何專業領域，任何流程都可能要使用者指定位置或元件
    pickTools,
];

/**
 * Profile 對照表：每個 profile 包含哪些模組
 */
const PROFILE_MODULES: Record<string, Tool[][]> = {
    full: [baseTools, wallTools, roomTools, corridorAnalysisTools, visualizationTools, scheduleTools, mepTools, curtainWallTools, smokeExhaustTools, smokeDetectorTools, parallelSectionTools, STAIR_COMPLIANCE_TOOLS, sheetTools, detailComponentTools, openingTypeTools, dimensionTools, dependentViewTools, dwgColumnTools, dwgBeamTools, dwgAuditTools, cadBlockPlacementTools, cadLinkTools, clashTools, doorWindowLegendTools, listSeedsTools, dimensionTypeTools, legendViewTools, structureTools, gradingTools, detailCopyTools, scopeBoxTools, viewCropBoxTools, textNoteTools, titleblockAlignTools, viewCreationTools, viewportPositionTools, crossDocumentTools, legendTools, scaffoldTools, viewDuplicateTools, fillRegionTools, ifcStructuralSyncTools, tagsTools, gridTools, cameraManagerTools, modelReviewTools, areaFormulaTools, numberingTools, rfaFamilyTools, templateFilterTools, stairAnnotationTools, sheetCreateTools, egressAuditTools],
    architect: [baseTools, wallTools, roomTools, corridorAnalysisTools, visualizationTools, scheduleTools, curtainWallTools, parallelSectionTools, STAIR_COMPLIANCE_TOOLS, sheetTools, detailComponentTools, openingTypeTools, dimensionTools, dependentViewTools, dwgColumnTools, dwgBeamTools, dwgAuditTools, cadLinkTools, doorWindowLegendTools, listSeedsTools, dimensionTypeTools, legendViewTools, gradingTools, detailCopyTools, scopeBoxTools, viewCropBoxTools, textNoteTools, titleblockAlignTools, viewCreationTools, viewportPositionTools, crossDocumentTools, legendTools, scaffoldTools, viewDuplicateTools, fillRegionTools, tagsTools, gridTools, cameraManagerTools, modelReviewTools, areaFormulaTools, numberingTools, rfaFamilyTools, templateFilterTools, stairAnnotationTools, sheetCreateTools, egressAuditTools],
    mep: [baseTools, mepTools, scheduleTools, visualizationTools, smokeExhaustTools, smokeDetectorTools, parallelSectionTools, cadBlockPlacementTools, clashTools, modelReviewTools, rfaFamilyTools],
    structural: [baseTools, wallTools, visualizationTools, dwgColumnTools, dwgBeamTools, dwgAuditTools, clashTools, structureTools, gradingTools, ifcStructuralSyncTools, tagsTools, gridTools, modelReviewTools, rfaFamilyTools],
    "fire-safety": [baseTools, roomTools, corridorAnalysisTools, visualizationTools, smokeExhaustTools, smokeDetectorTools, egressAuditTools],
};

// 診斷層工具對每個 profile 都補上。用迴圈而不是往五個陣列各貼一次，
// 是為了避免日後新增 profile 時漏掉其中一個（那種漏法不會報錯，只會安靜地少工具）。
for (const profileName of Object.keys(PROFILE_MODULES)) {
    PROFILE_MODULES[profileName] = [...PROFILE_MODULES[profileName], ...DIAGNOSTIC_TOOLS];
}

/**
 * 實驗性工具模組：收編自 fork、尚未經 Revit 實機驗證。預設不註冊、不可呼叫。
 * 新增時只加在這裡，不要同時放進 PROFILE_MODULES（兩邊都有會被 assertNoOverlap 擋下）。
 */
const EXPERIMENTAL_MODULES: Tool[][] = [
    expRfaFamilyTools,
    expPaintedAreaTools,
    expRevisionPdfTools,
    expConcreteCalloutCadTools,
    expScheduleCurtainTools,
    expRampTools,
    expSmokeWindowPlanTools,
    expModelEditTools,
    expInteriorReviewTools,
    expElevationTools,
    expElevationExtentTools,
    expRoomCeilingTools,
    expGradingTools,
    expSiteTools,
    expWalkthroughTools,
    expSheetOutputTools,
    expFamilyTools,
    expJoinTools,
    expSectionByLineTools,
    expPlanDataTools,
    expDwgWallTools,
    expMaterialViewParamTools,
    expRoomFinishTools,
    expAreaPlanTools,
    expExcelSheetTools,
];

export const EXPERIMENTAL_ENV = "REVIT_MCP_EXPERIMENTAL";

/** 每個實驗性工具描述最前面的固定標記（tools-index 與 QA/QC 7-14 以 runtime 描述為準，所以標記也在這裡統一加）。 */
export const EXPERIMENTAL_DESCRIPTION_PREFIX =
    "【實驗性：未經 Revit 實機驗證，需設定 REVIT_MCP_EXPERIMENTAL=1 才能使用】";
const EXPERIMENTAL_TITLE_PREFIX = "[實驗性] ";

export function isExperimentalEnabled(): boolean {
    return process.env[EXPERIMENTAL_ENV] === "1";
}

function markExperimental(tool: Tool): Tool {
    // 先用原始描述推導標題，再加前綴：否則 deriveTitle 取到的會是前綴本身。
    const annotated = withAnnotations(tool);
    const baseTitle = annotated.title ?? tool.name;
    const title = baseTitle.startsWith(EXPERIMENTAL_TITLE_PREFIX) ? baseTitle : EXPERIMENTAL_TITLE_PREFIX + baseTitle;
    const description = tool.description ?? "";
    return {
        ...annotated,
        title,
        annotations: { ...annotated.annotations, title },
        description: description.startsWith(EXPERIMENTAL_DESCRIPTION_PREFIX)
            ? description
            : EXPERIMENTAL_DESCRIPTION_PREFIX + description,
        _meta: { ...(tool as any)._meta, "revit-mcp/experimental": true },
    } as Tool;
}

function experimentalTools(): Tool[] {
    return EXPERIMENTAL_MODULES.flat().map(markExperimental);
}

/** 所有實驗性工具名稱（不論是否啟用）。CallTool 用它判斷要不要拒絕。 */
export function experimentalToolNames(): Set<string> {
    return new Set(EXPERIMENTAL_MODULES.flat().map((t) => t.name));
}

/** 實驗性工具在未啟用時一律拒絕執行（不只是不列出）。 */
export function isExperimentalToolBlocked(name: string): boolean {
    // 不分大小寫比對：Revit 端 CommandExecutor 以 CommandName.ToLower() 分派，
    // 若這裡區分大小寫，"EXPORT_SHEETS_PDF" 就能繞過閘門（2026-12-22 顧問審查發現）。
    if (isExperimentalEnabled()) return false;
    const lower = (name ?? "").toLowerCase();
    for (const n of experimentalToolNames()) if (n.toLowerCase() === lower) return true;
    return false;
}

let callableNames: Set<string> | null = null;

/**
 * 只有「本行程 tools/list 實際列出的名稱」可以被呼叫，而且必須完全相符（含大小寫）。
 * 這是允許清單，不是封鎖清單：同時擋下大小寫變形、MCP_PROFILE 以外的工具，
 * 以及只存在於 C# switch、沒有對應 MCP 工具的內部命令名稱。
 * 環境變數在行程期間不變，所以清單只算一次。
 */
export function isToolCallable(name: string): boolean {
    if (!callableNames) callableNames = new Set(registerRevitTools().map((t) => t.name));
    return callableNames.has(name);
}

function finalize(tools: Tool[]): Tool[] {
    return tools
        .map(withAnnotations)
        .map(withAppUi)
        .sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0));
}

/**
 * 同名工具同時出現在穩定與實驗性兩邊，代表收編時沒有去重；直接丟錯，不讓重複名稱安靜地進 tools/list。
 */
function assertNoOverlap(): void {
    const stable = new Set(PROFILE_MODULES.full.flat().map((t) => t.name));
    const dup = EXPERIMENTAL_MODULES.flat().map((t) => t.name).filter((n) => stable.has(n));
    if (dup.length > 0) {
        throw new Error(`[Tools] experimental tools duplicate stable tools: ${dup.join(", ")}`);
    }
}

/**
 * 根據 MCP_PROFILE 環境變數註冊工具（REVIT_MCP_EXPERIMENTAL=1 時再加上實驗性工具）
 */
export function registerRevitTools(): Tool[] {
    assertNoOverlap();
    const profile = process.env.MCP_PROFILE || "full";
    let modules = Object.prototype.hasOwnProperty.call(PROFILE_MODULES, profile)
        ? PROFILE_MODULES[profile]
        : undefined;

    if (!modules) {
        console.error(`[Tools] Unknown MCP_PROFILE="${profile}", falling back to "full"`);
        modules = PROFILE_MODULES.full;
    }

    const extra = isExperimentalEnabled() ? experimentalTools() : [];
    const tools = finalize([...modules.flat(), ...extra]);
    console.error(
        `[Tools] Profile="${profile}", loaded ${tools.length} tools` +
            (extra.length > 0 ? ` (including ${extra.length} experimental)` : "")
    );
    return tools;
}

/**
 * 完整工具宇集：full profile 加上所有實驗性工具，不看環境變數。
 * 給 QA/QC（7-14／7-15／9-1／9-3）與 tools-index 產生器用——實驗性工具雖然預設不註冊，
 * 一樣要有 C# case、誠實的 readOnlyHint 與索引卡片，不能因為「預設看不到」就逃過檢查。
 */
export function registerAllRevitTools(): Tool[] {
    assertNoOverlap();
    return finalize([...PROFILE_MODULES.full.flat(), ...experimentalTools()]);
}
