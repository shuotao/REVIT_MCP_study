# domain/ 領域知識目錄

此目錄存放 BIM 工作流程 SOP、法規檢討標準和設計規範。
每個 Domain 文件是 AI 的「專業知識」，搭配 Skill 觸發機制使用。

---

## Domain ↔ Skill 對照表

### 已有對應 Skill 的 Domain（21 個）

| Domain 文件 | 對應 Skill | 觸發關鍵字 |
|------------|-----------|-----------|
| `fire-rating-check.md` | fire-safety-check | 防火、耐燃、fire rating |
| `corridor-analysis-protocol.md` | fire-safety-check | 走廊、逃生、corridor |
| `exterior-wall-opening-check.md` | fire-safety-check | 外牆開口、鄰地距離、Article 45 |
| `daylight-area-check.md` | building-compliance | 採光、daylight、§41 |
| `floor-area-review.md` | building-compliance | 容積、FAR、樓地板面積 |
| `element-query-workflow.md` | element-query | 查詢元素、filter、上色 |
| `element-coloring-workflow.md` | element-coloring | 上色、顏色標示、color code |
| `curtain-wall-pattern.md` | curtain-wall | 帷幕牆、面板排列 |
| `facade-generation.md` | facade-generation | 立面、facade、弧形面板 |
| `smoke-exhaust-review.md` | smoke-exhaust | 排煙、排煙窗、§101、§188 |
| `auto-dimension-workflow.md` | auto-dimension | 自動標註、尺寸標註 |
| `detail-component-sync.md` | detail-component-sync | 詳圖同步、detail header |
| `sheet-viewport-management.md` | sheet-management | 圖紙、viewport、編號 |
| `stair-hidden-line-workflow.md` | stair-hidden-line | 樓梯、隱藏線、stair |
| `stair-compliance-check.md` | building-compliance | 樓梯法規、淨高、級高級深 |
| `qa-checklist.md` | qa-review | QA、驗證、檢查 |
| `parking-clearance-check.md` | parking-check | 停車場、車位淨空、parking |
| `parking-space-review.md` | parking-check | 停車位、數量、法定車位 |
| `wall-check.md` | wall-orientation-check | 牆壁方向、內外側 |
| `dependent-view-crop-workflow.md` | dependent-view-crop | 從屬視圖、分區出圖 |
| `walking-egress-review.md` | walking-egress-review | 步行距離、避難步行距離、第93條、逃生距離 |

### 不需要成為 Skill 的 Domain（53 個，含 README）

| Domain 文件 | 類型 | 不成為 Skill 的原因 |
|------------|------|-------------------|
| `lessons.md` | 經驗規則庫 | 知識參考文件，由 `/lessons` 指令維護，供其他 Skill 引用，不直接觸發 |
| `anti-lessons.md` | 負面教材庫（lessons.md 鏡像） | 記錄「看起來對、實際不能用」的誤判／誤導／中途資料型態與偵錯方法，append-only、去識別化，供其他 Domain/Skill 除錯參考，不由使用者直接觸發成 Skill |
| `room-boundary.md` | 技術概念文件 | 說明 Room 邊界處理的兩種方案（Area Scheme / Offset），是 `building-compliance` Skill 的背景知識，非獨立工作流程 |
| `session-context-guard.md` | AI 內部守衛 | 定義 AI 互動安全等級（L1-L3），是所有 Skill 的通用行為規範，不由使用者觸發 |
| `tool-capability-boundary.md` | 工具邊界定義 | 定義 MCP 工具能力與限制，防止 AI 嘗試超出能力的操作；[L11 的 ArchwizPF Lite 接入與能力邊界](tool-capability-boundary.md#archwizpf-lite)整理商品入口、Archicad 25／26／27／28、26 個工具及知識編排路徑，是 meta-reference |
| `bim-data-provenance.md` | 跨 BIM 資料可信度 SOP | 定義數值來源、單位、狀態、覆蓋率、截斷與可重現報告的處理，不綁定單一工具或 backend |
| `bim-data-sync.md` | 跨 BIM 同步與回讀 SOP | 定義同步鍵、預覽、revision 衝突、寫入後回讀、部分結果與結果不明的保守處理，尚無專屬 Skill |
| `archicad-runtime-contract.md` | Archicad 執行期契約 | 定義 opt-in 設定、識別範圍、schema 確認、逐項回讀與停損，不宣稱安裝或實機能力 |
| `path-maintenance-qa.md` | 內部維護指南 | 目錄重構後的路徑交叉參照檢查清單，是開發者維護用文件 |
| `core-reload-boundary.md` | 開發流程知識（opt-in） | 定義 Loader/Core 熱重載邊界、重啟條件與效率估算；對應 opt-in 開發分支，非 main 單一 csproj 架構，供進階開發者引用 |
| `skill-authoring-standard.md` | Skill 品質規範 | 定義 Skill 編寫標準與品質要求，是 meta-reference |
| `parking-auto-numbering.md` | 工具方法定義 | `renumber_parking_spaces` 的分類、排序與起始號規則；`parking-check` Skill 目前未引用，尚無專屬 Skill |
| `revit-fill-pattern-conversion.md` | 技術參考 | 填充圖案轉換規則，被多個 Skill 引用 |
| `room-numbering-workflow.md` | 輔助工作流程 | 房間自動編號邏輯，被其他 Skill 引用 |
| `room-surface-area-review.md` | 輔助工作流程 | 房間表面積與粉刷檢討，可被 `building-compliance` Skill 引用 |
| `finish-schedule-governance.md` | 輔助工作流程 | 粉刷明細表材料代碼治理 SOP，供房間粉刷相關工作流程引用，無專屬 Skill |
| `beam-slab-alignment.md` | 輔助工作流程 | 既有結構降樑貼齊樓板底邏輯，屬結構同步背景知識，無專屬 Skill |
| `ifc-structural-native-sync.md` | 輔助工作流程 | IFC 結構轉 Revit 原生梁柱同步邏輯，屬結構背景知識，無專屬 Skill |
| `quantity-takeoff-excel.md` | 技術參考 | 以房間為基礎的數量計算 Excel 共通方法，被數量相關工作流程引用 |
| `matchline-automation.md` | 輔助工作流程 | 銜接線自動標註邏輯，屬從屬視圖出圖流程背景知識，無專屬 Skill |
| `viewport-type-scale-sync.md` | 輔助工作流程 | 視埠標題類型依比例同步邏輯，屬圖紙管理背景知識，無專屬 Skill |
| `mep-space-demand-matrix.md` | 前期方法論（Skill 待補） | MEP 前期容量與空間收斂方法。核心載體 Space 目前無 MCP 工具支援（見 `tool-capability-boundary.md` L12），須先實機驗證 `create_view_schedule` 能否建立 Space 明細表，確認自動化程度後才產生對應 Skill |
| `archicad-adapter-boundary.md` | 轉譯邊界定義 | 定義 Archicad backend 的架構原則、執行前提與能力降級策略，是 opt-in Archicad 路線的 meta-reference，不由使用者直接觸發 |
| `archicad-terminology-map.md` | 名詞對照與單位合約 | Revit↔Archicad 名詞的中文導讀，以及讀取數值前的單位鐵律；權威正本在 `.claude/skills/archicad-skill-adapter/references/revit-archicad-terminology.md` |
| `archicad-portability-matrix.md` | 可攜性分級與進度 | A/B/C 分級判準與各 Wave 驗證狀態的中文速查；權威正本在 `docs/integrations/archicad-skill-portability.md` |
| `archicad-structural-dwg-sync.md` | Archicad 結構 DWG/DXF 逐層校準、建模、版次比對、Property 標記與報表 SOP | 尚無 Skill 引用，待接線 |
| `view-template-comparison.md` | 唯讀審計規範 | 定義多 View Template 差異矩陣的比對演算法與矩陣視圖 UI 規範；嚴格禁止任何覆蓋寫入，屬出圖期 QC 審計方法，尚無專屬 Skill |
| `revit-batch-family-shared-param-injection-spec.md` | 增益集架構規範 | 門窗族群共用參數批次注入的四段解耦架構（`.rvt` 走 CategoryBinding、`.rfa` 走 `FamilyManager.AddParameter`）；本研習庫未含其實做程式碼，供開發參考，無對應 MCP 工具與 Skill |
| `material-image-relinking.md` | 工具操作規範 | `relink_material_images` 的資料夾／檔名比對規則與衝突判定表，是單一工具的使用邊界說明，非多步驟工作流程 |
| `permit-floor-area-formula.md` | 工具方法定義 | `create_floor_area_formula` 把使用者已切好的矩形／三角形區域轉成送照面積計算式並對帳；`update_area_formulas` 把重新列出的計算式寫回參數（先預覽後寫入）；`check_area_calculation`（唯讀）自動切塊列式並核對既有計算式；不定義哪些面積該計入（見 `floor-area-review.md`），無專屬 Skill |
| `sequence-numbering.md` | 工具方法定義 | `create_sequence_numbers` 在視圖上放順序編號文字（可跳 4）；寫參數的編號見 `parking-auto-numbering.md`，無專屬 Skill |
| `beam-clear-height-check.md` | 檢討方法 | `check_beam_clear_height` 以射線量測梁底至樓板頂淨高與天花內空間；要求值由使用者給定、無預設，尚無專屬 Skill |
| `mep-spacing-clearance-check.md` | 檢討方法 | `check_mep_spacing` 檢查管線彼此（含保溫、含連結模型）與結構的外緣淨距；預留值由使用者給定、無預設，尚無專屬 Skill |
| `auto-sheet-layout.md` | 工具方法定義 | `set_layout_boundary` + `auto_layout_sheets` 的範圍框選與二維裝箱（MaxRects）排版規則；未經實機驗證，無專屬 Skill |
| `view-template-filter-override-sync.md` | 工具方法定義 | `get_template_filter_overrides` / `copy_template_filter_overrides` 把樣板篩選器圖形覆寫同步到同類樣板（支援 dryRun）；未經實機驗證，無專屬 Skill |
| `revit-regenerate-in-subtransaction.md` | 防呆／踩雷 SOP | 不要在 SubTransaction 內為了驗證而 `doc.Regenerate()`、剖面視圖不逐元素 `SetElementOverrides`（Revit 2027 剖面 Key Plan 崩潰，貢獻者回報）；維護者未實機重現，無專屬 Skill |
| `dwg-double-line-wall-extraction.md` | 工作流程（延伸用法） | 重用 `preview_dwg_beams` 的 `includeGeometry` 取雙線牆中心線，審查後交給 `create_wall`；提案者回報可行、維護者未實機驗證，無專屬 Skill |
| `stair-annotation-replication.md` | 工作流程 | 讀樓梯剖面尺寸標註所參考的面，在另一視圖重新取參考後重建尺寸標註與踏板編號（含連結模型樓梯）；未經維護者實機驗證，無專屬 Skill |
| `permit-area-decomposition.md` | 方法規格 | 建照求積的外框取得與修復、17 種分割方式與自動挑選、判形與算式、弧邊弓形、對帳、寫回面積邊界與 Area；外框融合、分割、建立 Area 目前沒有對應工具（†），工具出現後可改列 Skill |
| `interior-unfolded-elevation-workflow.md` | 工作流程 | 大型或不規則空間的室內牆立面展開（沿牆逐段剖面、依牆序左右相鄰排圖）；房間 → 連續牆面規劃、依淨距批次建剖面、依牆序排版目前沒有對應工具，半自動流程只用現有工具；工具出現後可改列 Skill |
| `tag-leader-orthogonal-alignment.md` | 方法規格 | 標籤引線整理成沿視圖軸的 90 度折線、箭頭端點不動（Revit 2027 範例模型實測：平面、旋轉平面、剖面）；目前沒有對應工具，工具出現後可改列 Skill |
| `link-display-copy-workflow.md` | 工作流程 | 單一工具 `copy_link_display_settings` 的使用流程（來源、目標、複製範圍與版本限制）；單工具不必開 Skill |
| `earthwork-balance.md` | 方法規格（實驗性） | `solve_balanced_elevation` 以二分法反求統一升降量的收斂與夾擊條件；工具收編自 fork、未經實機驗證 |
| `earthwork-gridsheet.md` | 方法規格（實驗性） | `export_earthwork_gridsheet` 方格法土方計算書的取樣與矩陣輸出規則；未經實機驗證 |
| `grading-slope-classification.md` | 方法規格（實驗性） | 整地坡度熱區圖的六級坡分級與法線坡度公式；未經實機驗證 |
| `hillside-site-review.md` | 工作流程（實驗性） | 山坡地基地檢討六階段總流程（坵塊法→整地方案→限建核對→坡度熱區→土方平衡→計算書）；對應 Skill 尚未收編 |
| `interior-review-drawings.md` | 工作流程（實驗性） | 室內裝修審查圖說的面積分割、天花數量、步行距離與防火區劃檢討文字；16 支實驗性工具，未經實機驗證 |
| `parcel-slope-analysis.md` | 方法規格（實驗性） | 建技 §261 坵塊法平均坡度 S(%)=nπh/8L×100 的格網與交點計數規則；未經實機驗證 |
| `ramp-supercar-check.md` | 檢討方法（實驗性） | 車道坡度／曲線半徑（建技 §61）與低底盤車輛幾何衝突判定；數值沿用原作者，未經查證 |
| `smoke-exhaust-window-planning.md` | 工作流程（實驗性） | 排煙窗改善 plan／apply／undo 三段式流程與 undo 的安全邊界；未經實機驗證 |
| `walkthrough-package.md` | 工作流程（實驗性） | 走動展示交付包（相機站點、逐格影格、glTF）匯出流程；本專案不含網頁播放器 |
| `pdf-plan-to-model.md` | 工作流程（實驗性） | PDF 平面圖經 plan_data.json 與疊圖預覽，一次建好一整層（軸網、柱、牆、門窗、樓板、房間） |
| `README.md` | 目錄導航 | 本檔案，不是工作流程 |

---

## 貢獻新 Domain

1. 建立 `domain/你的-workflow.md`
2. 建立對應 Skill：`.claude/skills/你的-skill/SKILL.md`
3. 提 PR，格式參考現有檔案

詳見 `CONTRIBUTING.md` 和 `docs/architecture-v2-module-system.md`
