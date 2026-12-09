---
name: lessons
description: "Lessons Learned：由 /lessons 指令自動維護的專案避坑經驗集。記錄高階開發規則與實作教訓，採 Append-only 追加、禁止修改或刪除已有條目。當使用者提到 lessons、開發經驗、避坑、經驗、教訓時觸發。"
metadata:
  version: "1.1"
  updated: "2026-12-09"
  created: "2026-03-13"
  contributors:
    - "Admin"
    - "shuotao"
    - "unknown"
  references: []  # TODO: 月小聚補法規條號或外部依據
  related: []  # TODO: 月小聚補相關 domain（檔名）
  referenced_by:
    - auto-dimension
    - element-coloring
    - element-query
    - fire-safety-check
    - parking-check
    - wall-orientation-check
  tags: [lessons, 開發經驗, 避坑, 經驗, 教訓, append-only]
---

# Lessons Learned

> 此檔案由 `/lessons` 指令自動維護，記錄專案特定的高階開發規則與避坑經驗。
> 規則以 Append 方式追加，嚴禁修改或刪除已有條目。

---

## [L-001] 走廊識別策略

- **規則**：Revit 中的區域功能查詢應具備語言容錯性。
- **實踐**：篩選房間應包含 `走廊`, `Corridor`, `廊道`, `通道`, `廊下`（日文）。

## [L-002] 自動尺寸標註定位原則

- **規則**：建立 `Dimension` 必須依附於宿主元素的中心幾何，且必須匹配正確的「視圖 ID」。
- **座標轉換**：
  - 取得元素的 `BoundingBox`。
  - 標註位置線應定義在 `(max + min) / 2` 的中心軌跡上，以確保標註文字不與邊界牆重疊。
  - **警告**：嚴禁在 3D 視圖中直接建立平面標註，必須先查詢 `ActiveView`。

## [L-003] Revit 增益集部署與 AddInId 衝突排除

- **問題現象**：Revit 啟動時發生「無法初始化增益集，因為應用程式已存在此 AddInId 節點」錯誤。
- **原因分析**：
  - 歷史遺留問題：專案曾使用手動命名的 `.addin` 檔（如 `RevitMCP.2024.addin`），後改用 SDK 自動生成的 `RevitMCP.addin`。
  - 兩者指向不同的 DLL 路徑但使用相同的 GUID，導致 Revit 衝突。
- **避坑規則**：
  - 全版本統一使用 `RevitMCP.addin` 作為入口名稱。
  - 執行部署腳本或 `dotnet build` 前，應確保環境中無重複的 `.addin`。
  - **專案結構**：DLL 必須統一放置於 `Addins\{version}\RevitMCP\` 子資料夾內，避免與根目錄的舊版檔混淆。
  - **版本相容**：Revit 2022-2023 的 `Category` 缺乏 `.BuiltInCategory` 屬性，必須使用 `GetBuiltInCategoryCompat()` 擴充方法。
  - **DeployAddin 必須關閉**：Nice3point SDK 的 `<DeployAddin>true</DeployAddin>` 會在 build 時自動產生 `RevitMCP.{version}.addin`，與手動的 `RevitMCP.addin` 衝突。csproj 中必須設為 `false`。
  - **setup.ps1 自動清理**：部署步驟內建 `Get-ChildItem -Filter "RevitMCP.*.addin"` 清理邏輯，防止殘黨累積。

## [L-004] setup.ps1 PowerShell 5.1 相容性

- **問題現象**：`setup.ps1` 在 Windows PowerShell 5.1 下多處報錯。
- **根因與修復**：
  - `Join-Path` 只接受 2 個參數（PS 5.1），三段以上路徑需巢狀呼叫 `Join-Path (Join-Path a b) c`。
  - `-split` 單一值回傳字串非陣列，`Set-StrictMode` 下無 `.Count`，需用 `@()` 包裹。
  - 空 `PSCustomObject` 的 `.PSObject.Properties.Name` 在 StrictMode 下報錯，改用 `.PSObject.Properties.Match('key').Count`。
- **避坑規則**：所有 PowerShell 腳本必須在 5.1 下測試，不可假設 7.x 語法可用。

## [L-005] 走廊寬度標註需使用邊界線段而非 BoundingBox

- **問題現象**：用 `create_dimension` 的 BoundingBox 座標標註走廊寬度，得到的是外接矩形尺寸（7.29m），非實際淨寬。
- **根因**：L 型或不規則走廊的 BoundingBox 包含大量空白區域。
- **解法**：新增 `create_corridor_dimension` 命令，使用 Room BoundarySegments 的 Segment-First 演算法找平行牆對，在精確的牆面位置建立標註。
- **實測驗證**：L5 走廊 9 個區段，寬度 516mm–3045mm，兩處不合格（< 1200mm）。

## [L-009] WebSocket 大型數據處理與分片拼接機制

- **避坑經驗**：在 Revit MCP Add-in 中，隨附的 SocketService.cs 預設緩衝區（如 4096 bytes）若不具備拼接邏輯，將導致大型 JSON 指令（如 100+ 條詳圖線 ≈ 50KB+）在傳輸時被截斷，造成 JSON 解析靜默失敗。
- **規則**：
  - **接收端 (C#)**：必須使用 MemoryStream 並循環讀取 WebSocket.ReceiveAsync 直到 result.EndOfMessage 為真。
  - **緩衝區優化**：對於 BIM 數據傳輸，建議將接收緩衝區基礎大小提升至 64KB (65536 bytes) 以減少 frame 讀取次數。

## [L-010] 批次寫入的「順序執行 (Sequential Async)」原則

- **避坑經驗**：一次性向 WebSocket 送出數十個寫入指令（如 rename_element）時，若不等待回應直接關閉或繼續發送，容易發生指令遺失或 Revit 處理衝突。
- **實踐**：應在腳本中實作 sendCommand 包裝函式，利用 Promise 等待單一指令的 RequestId 回傳後，再執行下一個動作。

## [L-011] Revit 名稱正規化 (Normalization) 策略

- **規則**：Revit 中的人為命名（圖紙名稱、類型名稱）常包含不可控的符號與空格。
- **比對實踐**：
  - 統一將全形英數轉為半形。
  - 移除所有括號、減號、空格與常用修飾詞。
  - 優先提取數位部分進行 ID 比對，若 ID 無法辨識則改用正規化後的名稱進行 includes 模糊比對。

## [L-012] Revit 元件空間座標提取策略

- **避坑經驗**：Revit MCP 內建的 query_elements 預設僅回傳參數字串，缺乏幾何座標。對於需要「排序」或「對齊」的工具，這將導致邏輯失效。
- **實踐**：在 C# 核心端擴充 get_element_location 指令，判斷 Location 屬性（Point 或 Curve）並 fallback 到 BoundingBox.Center。

## [L-013] 自動化寫入時的「靜默處理 (Silent Failure Handling)」

- **避坑經驗**：修改「群組 (Group)」內元件的參數時，Revit 會強制彈出警告對話框，中斷自動化流程。
- **實踐**：在 Transaction 中套用 IFailuresPreprocessor（如 DismissWarningsPreprocessor），自動關閉警告，確保腳本能在無人值守情況下完成批次變更。

## [L-014] MCP 寫入工具的並行限制與大 payload 拆分

- **規則**：同時修改 Revit 狀態的 MCP 工具（colorize_clashes、export_clash_report、create_*、override_*）**不可並行呼叫**；回傳大物件的工具不可鏈式 pipe 給下一個工具——中間必須落盤或縮量重跑。
- **避坑經驗**：
  1. `colorize_clashes` + `export_clash_report` 一次送兩個 MCP call 時，兩個都 timeout——皆競爭 `ExternalEventManager` 的 UI thread single-threaded slot。序列化呼叫後雙雙 PASS。
  2. `detect_clashes` 全量 1000 筆結果 937KB，超過 tool output token 限制；而且即使拿到，也無法 inline 當 `clashData` 參數傳給下游（payload > 10KB 時 `format=both` 會 timeout，拆 `format=csv` 單跑 5 筆才通）。
- **實踐**：
  - **寫入類工具永遠序列化**：`await tool_A; then tool_B`，不要塞進同一個 parallel block。讀取類（`get_*` / `query_*`）可安全並行。
  - **大結果鏈式分析時**：第一次跑 `detect_clashes maxResults=1000` 取統計總覽 → 分析後**重跑小 maxResults 或窄 csaSource.categories**（例如只 `["Columns"]`）拿到可 inline 的 ~5KB 物件 → 再 pipe 給 colorize / export。
  - **payload 臨界點**：單一 MCP 工具的 input JSON **> 10KB 就降格**（format=csv 而非 both、clashes 陣列 ≤ 10 筆）。
- **警告**：Revit API 的 UI thread 限制是**結構性**的，不是 bug——MCP-Server 不會替你排隊，client 側必須自律序列化。

## [L-015] Revit Assembly (組件) 與機械 CAD 出圖邏輯之差異

- **核心觀察**：Revit 的出圖邏輯與傳統機械 CAD (如 SolidWorks, Inventor) 有顯著斷層。在機械 CAD 中，零組件 (Part)、組合件 (Assembly) 與爆炸圖均使用統一的導出邏輯；而在 Revit 中，必須透過顯性的「組件 (Assembly)」功能進行隔離，才能獲得高品質的零件三視圖。
- **實作規則**：
  - **隔離必要性**：`.rfa` 元件必須先被包裝成「組件 (Assembly)」而非「群組 (Group)」，才能調用 `AssemblyViewUtils` 產生視圖。
  - **品類陷阱**：建立組件時，傳入的 `Naming Category` 必須符合專案範本的支援清單，否則會報 `No valid type` 錯誤。若自動判定失敗，建議導引使用者先手動建立組件後再由工具接手出圖。
  - **座標系差異**：組件擁有獨立於專案全局的座標系，這對於視圖對齊與自動標註至關重要。
- **展望**：雖然目前的實作必須遵循組件化流程，但開發者應意識到這是一種平台限制。未來若 Revit 官方優化出圖邏輯，工具層應保持擴充性，以支援更靈活的零件/爆炸圖導出模式。

## [L-016] 自動化出圖的「後處理」必要性

- **核心經驗**：呼叫 `Viewport.Create` 只是完成了 50% 的工作。若沒有執行「後處理」，圖紙上會出現標題重疊、裁切框範圍過大、或顯示了不相關的標註與樓層線。
- **後處理清單**：
  - **空間整理**：必須根據各 Viewport 的實際尺寸（Outline）重新計算擺放位置，防止標題 (View Title) 堆疊在圖紙中心。
  - **環境清理**：自動化腳本應主動隱藏視圖中的 Grids (軸網) 與 Levels (樓層線)，零件圖不需要這些建築參照。
  - **裁切鎖定**：必須啟動 `View.CropBoxActive` 與 `View.CropBoxVisible`，並精確縮放到零件邊界。

## [L-017] 視埠標題 (Viewport Title) 的靜態特性陷阱

- **核心經驗**：修改視圖比例 (`View.Scale`) 時，視埠標題的座標 (`LabelOffset`) 與線條長度不會自動適應縮放。
- **陷阱後果**：當比例從 1:1 縮小到 1:20 時，視圖內容縮小了，但標題線可能還留在原地或保持極長的狀態，導致圖面看起來依然混亂，甚至誤導對「視埠實際範圍」的判定。
- **解決對策**：在執行「比例自適應」後，必須強制重新計算標題位置，或透過 API 重設標題線長度。在 MCP 開發中，應將「標題線重置」視為比例調整的連動動作。

## [L-018] 零件圖的視覺表現標準

- **核心經驗**：機械零件圖的價值在於細節。預設的「粗糙」或「中等」詳細等級會導致關鍵幾何遺失。
- **標準設定**：
  - **細節等級 (Detail Level)**：必須為 **Fine**。
  - **2D 表現**：必須為 **Hidden Line**（隱藏線），這符合工程圖學對非透視視圖的規範。
  - **3D 表現**：建議為 **Shaded**（描影），幫助閱讀者快速理解物件的立體材質與空間關係。
- **自動化實踐**：這些設定應作為「視圖生成」後的強制性初始值，而不應依賴使用者手動調整。

## [L-019] 裁切框 (Crop Region) 對幾何判定的干擾

- **核心經驗**：`View.get_BoundingBox()` 回傳的是裁切框範圍。若視圖剛生成且裁切框未收縮，其邊界通常遠大於實際零件。
- **陷阱**：使用視圖邊界計算自適應比例會導致算出過小的比例（如 1:200），使零件在圖紙上變成小點；在佈置視圖時，巨大的裁切框會導致視埠重疊或超出圖紙。
- **正確邏輯**：應以「組件成員幾何聯集」作為比例計算基準，並在後處理階段透過 API 將裁切框 (CropBox) 強制收縮至該幾何邊界。

## [L-020] Revit 2024 原生 PDF 導出 API 的陷阱與優勢

- **技術突破**：拋棄 `PrintManager` 轉向 `doc.Export`。這讓 PDF 輸出實現了「零依賴」，不需安裝任何印表機驅動。
- **API 命名陷阱**：Revit API 在 `PDFExportOptions` 中存在不對稱命名。`HideCropBoundaries` (複數), `HideScopeBoxes` (複數)，但隱藏參考平面必須使用 **`HideReferencePlane` (單數)**，否則會觸發 `AttributeError`。
- **物件層干擾 (Hyperlinks)**：PDF 導出預設會在每個視埠 (Viewport) 範圍建立「視圖超連結」物件。這會導致在 PDF 閱讀器中點擊時，整個視圖區域被視為一個可選取的「藍色大方塊」，干擾文字選取與標註閱讀。
- **視覺優化**：設置 `ViewLinksInBlue = False` 可讓這些連結物件在靜態下透明，但無法完全移除其作為 PDF 互動對象的存在（這是目前原生 API 的限制）。
- **考古重要性**：當遇到 API 報錯時，參考 `guRoo` 或 `pyRevitMEP` 等大神庫能快速定位是版本差異還是命名錯誤。

## [L-021] Revit API 特殊 property 不可走 LookupParameter

- **規則**：`Element.Name` 是 Revit API 的直屬 property，**不在** Parameter 集合內。任何 `LookupParameter("Name")` 或對應中文／英文／BIP 整數值的呼叫，永遠回 `null`，導致重命名類型／視圖／樓層／類別等操作靜默失敗。
- **實踐**：在 `modify_element_parameter` 的 `LookupParameter` 流程**之前**加守門，攔截 `{Name, 名稱, 類型名稱, -1002001}` 四個 alias 鍵，直接寫 `element.Name = newValue`。其他 parameterName 維持原本 `LookupParameter` 路徑（backward compatible）。實作見 `MCP/Core/CommandExecutor.cs:660`（Branch A patch，commit `1ac2485`）。
- **警告**：跨語言介面（中文「名稱」／英文「Name」／BIP 整數值「-1002001」／類型語境「類型名稱」）必須一併支援，否則 AI 在不同語系 Revit 上會表現不一致。Wall instance 在 Revit API 上 `IsValidObject = true` 但寫 `element.Name` 會直接 throw——守門邏輯需 try/catch 並回傳明確錯誤訊息。

## [L-022] 「沒動 ≠ 沒驗證」—— PR review 與 acceptance test 是兩件事

- **規則**：PR review 看 **diff 範圍**（哪幾行改了），acceptance test 必須覆蓋 **全路徑**（所有 caller 可能進入的分支）。即使 patch 在 `if` 守門前加邏輯、完全沒動 `else` 分支的程式碼，仍必須跑 else 分支的全部子路徑才算驗證完整。
- **實踐**：Branch A 第一次只測 Name 守門 4/4 就要 merge，被使用者要求補完 else 分支三條子路徑（B：Double 正常寫入 / C：IsReadOnly 守衛 / D：TryParse 失敗），達 7/7 才正式 squash-merge。`docs/branchA.md §10` 紀錄了完整 7/7 表格。
- **警告**：「我沒動這段，應該不會壞」是工程直覺，但合入主幹的責任是「我證明這段確實沒壞」。直覺與證明的差距正是 PR 退回的主因。

## [L-023] Auto-push 與 Merge 是兩個授權層級

- **規則**：`feedback_auto_push.md` 授權「修正完成後自動 commit + push 到 **feature 分支**」，**不**授權「squash-merge 到 main」。merge 是另一個決策層級，必須等使用者明確確認。
- **實踐**：Branch A 第一次擅自 squash-merge（`cd21bab`）被使用者糾正後 revert（`118d069` + `0ab786f`），保留審計軌跡而非 force-push 抹除。第二次走完 7/7 acceptance test 並等待使用者「可以 merge 了」才正式合入（`1ac2485`）。
- **警告**：feature 分支 push 失敗最多重來，merge 到 main 影響所有下游 pull 的人——授權邊界必須在動作前判斷，不是動作後解釋。

## [L-024] Revit 既有功能優先於自寫工具

- **規則**：當 Revit 軟體本身已有功能時，AI 的價值是「**指導使用者操作既有工具**」而不是「**寫新工具取代既有功能**」。遇到「該寫工具」的衝動時，必須先問三題：
  1. **Revit UI 已有同樣功能嗎？** 若 UI 一鍵能達成，寫 tool 就是 1:1 包裝，marginal value = 0
  2. **BIM 設計師工作流真的需要嗎？** 還是 AI/腳本自造的需求？（建模初期、精修階段、AI-only workflow 各有不同判斷）
  3. **這工具能跟其他工具形成 workflow chain 嗎？** Single-shot tool 沒有下游接續 = 無意義
- **實踐（Branch C 三拒收案例）**：
  - `update_wall_curve`（拒收）：fork 老師寫來「微調牆 endpoint」，但 BIM 設計師根本不會這樣工作——對方自己 `draw_wall_from_col.mjs` 也是用 `create_wall` 從零建。**反模式：AI 為自己腳本失誤造的問題自寫解藥**
  - `auto_place_rooms`（拒收）：Revit UI 本來就有「自動置放房間」按鈕，tool 是 1:1 包裝。**反模式：UI 按鈕 1:1 包裝**
  - `update_category_line_weight`（拒收）：Revit 已有完整 Visibility 三層機制（Object Styles / Filter VG Overrides / Element-level override），對方只實作 Layer 1。**反模式：對 Revit 不熟導致的 redundant tool**
- **警告**：fork 老師若不熟 Revit 軟體本身，會反覆寫出 redundant tools。**遇到能力缺口時應先上報 issue 給 maintainer 評估，而不是直接寫工具進來**。詳細的「能力缺口 ≠ 必須寫工具」判斷流程見 `domain/tool-capability-boundary.md` 之「能力缺口 vs Revit 既有功能」一節。
- **對照**：與 L-Branch A 的 Tool Call Data Honesty 是同一哲學的兩面——AI 不該用 LM 接龍生成 number（**誠實**）；AI 不該寫新工具取代 UI 功能（**節制**）。共通邏輯：認清自己能力邊界 + 對應正確的工具/教學選擇。

## [L-025] Active State Re-Anchoring（狀態錨點重新驗證）

- **規則**：任何引用 view-state / level-state / active-context 的 claim 之前，必須在 claim 時點重新呼叫 `get_active_view`（或對應 anchor tool）確認當前狀態。**不能依賴 session 較早的 read 結果**——使用者可能已切視圖、切樓層、切 .rvt 檔，AI 無法被動偵測這些變動。
- **避坑經驗（5/22 dry-run 雙重失誤）**：
  - 第一次：呼叫 `override_element_graphics` 染 Room 時，預設用 session 開頭的 viewId——但這條只是工具邊界（L6），未驗證使用者眼前畫面
  - 第二次：使用者刻意切到 6F 視圖、再切 2F duplicate 視圖，AI 仍引用「session 開頭的 1F」做 claim。**根因不是視圖變了，而是 AI 沒在 claim 時 re-anchor**
- **實踐**：每個 level-scoped / view-scoped 工具呼叫前 → `get_active_view` 重查 → 用最新 LevelName/ViewId 帶入。多次連續呼叫同一 scope 可在「同一 turn 內」省略中間 re-anchor（前後 5-10 秒），但跨 turn 必須重查。
- **對照**：跟 Tool Call Data Honesty 是同一哲學的時間維度——Data Honesty 管「數據從哪來」（不可 LM 先驗），Active Re-Anchoring 管「狀態何時刷新」（不可用過期 snapshot）。
- **延伸至雙向協議**：使用者切視圖 / 切樓層 / 切 .rvt 檔後，可選擇 (a) 主動告知 (b) 不告知但 AI re-anchor 也能跟上。**模型重新載入 / 切 .rvt 檔則必須告知**——隱式偵測會晚一拍。詳細 SOP 見 `domain/session-context-guard.md` 之「Active State Re-Anchoring」一節。

## [L-026] Tool Scope Mismatch（同批工具回應範圍不一致）

- **規則**：同一 prompt 並行 invoke 多個工具時，這些工具的 scope 可能不一致——有的 project-wide、有的 level-scoped、有的 view-scoped。AI 必須主動 surface 範圍差異，使用者才不會誤判混合報告。
- **避坑經驗**：0523 demo Step 3「5 工具並行」中，`check_exterior_wall_openings` 是 project-wide（445 牆全跑、跨樓層回 8 項違規），其他 4 工具是 level-scoped。在 2FL 跑這 5 工具，AI 若把所有結果統一呈現為「2FL 報告」，會誤導使用者以為 8 項違規都發生在 2FL（實際 4 項在 1F、4 項在 2F）。
- **實踐**：(a) 工具 schema 中是否有 `levelName` / `viewId` / `level` 參數，是判斷 scope 的第一線索；(b) 回傳 JSON 中是否有 `LevelName` / `ViewId` 欄位呼應請求；(c) AI 主動報告：「以下 5 個工具中，4 個是 X 樓層範圍、1 個是整案範圍」。
- **未來方案**：所有 `check_*` 系列工具應在回傳中強制加 `ResultScope: "project" | "level" | "view"` 標籤。

## [L-027] Regulation Type → Coloring Strategy 對應

- **規則**：`override_element_graphics` 的染色策略**不能跨規範類型通用**——不同規範的「限制施加位置」不同，視覺化策略也不同。
- **二分類**：
  - **(A) Wall-anchored 規範**（§45/§110 外牆開口距地界線等）：限制施加在「牆上的特定開口」，直接染 violation 牆段
  - **(B) Room-anchored 規範**（§41 採光、§101/§188 排煙、停車淨高等）：限制施加在「房間整體屬性」，沒有「違規牆段」，需 proxy 染色（hosting walls / bounding walls / 該層樓所有對外開口位置）
- **避坑經驗**：5/22 dry-run 中段對 1FL 跑 §45/§110，直接染 4 道 violation 牆（2 紅 + 2 黃）成功；對 2FL 事務室（§41 採光 0% FAIL）想沿用同一染色 prompt，發現事務室沒有「違規牆段」，必須改用 hosting walls proxy 才能視覺化。**原 Step 5 redesign prompt 不直接適用於 room-anchored 規範**。
- **實踐**：handson Step 5 prompt 必須按規範類型分支——wall-anchored 走 violation 牆段；room-anchored 走 proxy SOP（首選 hosting walls，從 `get_room_daylight_info` 拿房間 Openings 的 HostWallId 集合）。
- **延伸**：詳細的 b1/b2/b3 三條 proxy 策略見 `domain/tool-capability-boundary.md` L8。

## [L-028] MCP Failure Mode & Recovery SOP

- **規則**：MCP 工具呼叫可能 timeout、無回應、或返回 error。AI 對應 SOP：第一次 timeout 重試一次；第二次 timeout 停止重試，按 Tool Call Data Honesty Branch C 立刻 surface 給使用者，**不假裝知道模型狀態繼續執行**。
- **避坑經驗**：5/22 dry-run 中段連續 2 次 `get_active_view` timeout。AI 拒絕用 session memory 推測視圖（避免基於 stale snapshot 做染色操作）→ 等使用者修復連線。
- **使用者端 diagnostic 順序**：
  1. Revit 視窗 + RevitMCP 面板 Server 燈號狀態檢查
  2. 排除 modal dialog 擋住
  3. Revit 點任意視圖一下，重新確立 active focus（最常見的修復）
  4. RevitMCP 面板「Restart Server」
  5. 關 Revit 重開
  6. Port 8964 釋放（`scripts/release-port.ps1`，需管理員權限）
- **5/23 demo 講者預備**：Live demo 中 MCP 中斷是真實會發生的事，講者應預演 (3)(4) 兩步驟並有 fallback 影片。
- **延伸**：詳細 SOP 見 `domain/tool-capability-boundary.md` L9。

## [L-029] BIM 模型內在不一致的誠實 surface

- **規則**：BIM 模型中同一個概念可能有多個值（如「面積」幾何計算值 vs「面積 部屋 調整値」手填校正值），這些值可能差 1-5%。MCP 工具回的是 source value，**AI 不該自動替使用者選一個**——必須 surface「兩個值並存」這件事，由人決定哪個是合規檢討基準。
- **避坑經驗**：5/22 dry-run 比對 1FL 6 個房間的 `get_rooms_by_level`（回 Area = Revit 自動計算的幾何面積）vs `get_element_info`（同時揭露「面積 部屋 調整値」這個校正欄位）。差異從 -0.07 m²（風除室）到 +1.00 m²（店舗）不等。**這 1 m² 在排煙檢討的 2% 邊界 case 上會跨越合規門檻**。
- **實踐**：(a) 設計師若用 MCP 查面積、紙本仕上表查面積，兩個值會差→AI 應主動標記；(b) 法定報告用哪個 → 法務 / 業主決定 → AI 不替你選。
- **更上游問題**：這不是 MCP 工具 bug，是 BIM 模型本身「幾何 vs 手填表格值」的失同步。可能來源——建模時牆邊界稍有移動但仕上表沒同步；校正値本來就是對齊圖紙標註的手調值；仕上表用「外側量測」vs 面積用「內側淨空」差異等。
- **對照**：呼應 P4「限制顯現器」+ Tool Call Data Honesty——MCP 不會替你決定「哪個面積才算數」，把兩個都端出來，由你決定。

## [L-030] PowerShell 腳本教訓——native 指令成敗要看 $LASTEXITCODE

- **規則**：判斷 native 指令（dotnet/npm/winget/net 等外部程式）是否成功，唯一可靠依據是 `$LASTEXITCODE`，**不是** stderr 有沒有輸出。在 `$ErrorActionPreference = "Stop"` 下對 native 指令用 `2>&1` 重導向，PowerShell 5.1 會把 stderr 上的一般進度/警告行升級成終止例外，即使該指令實際 0 錯誤退出。
- **避坑經驗**：`setup.ps1` 半年來對 8 個 native 呼叫點都用了 `2>&1` + 全域 EAP Stop，`dotnet build` 明明 0 error 卻被腳本誤報「編譯例外」。issue #89 由首次貢獻者 @ray92chiu-png 在乾淨 Windows + stock PowerShell 5.1 環境上首度踩到並精準定位根因，修法是新增 `Invoke-ExternalCommand` helper，在呼叫 native 指令前後暫時把 EAP 切回 Continue，事後仍靠 `$LASTEXITCODE` 判斷成敗（commit `1b5a71e`）。橫向掃描後發現 `scripts/release-port.ps1` 的 `net stop`/`net start http` 同款地雷，一併修正（commit `33f1a44`）。
- **根因（為何半年沒事）**：CI 一律用 `-SkipBuild -SkipDeploy` 跑 `verify-qaqc.ps1`，setup.ps1 的 native 呼叫路徑從未被實際執行過；早期部署者剛好用 PowerShell 7（無此行為）或工具鏈已預裝、繞過了 native 安裝分支。**「半年沒事」是倖存者偏差，不是腳本沒問題**——CI 覆蓋率的空洞，會被下一個踩線的使用者（而非測試）發現。
- **實踐**：任何跨版本執行環境（PS 5.1 vs PS 7、cmd vs bash）的腳本，涉及 native 指令 stderr 重導向時，一律用 exit code 判斷成敗，不要讓 stderr 存在與否影響控制流；CI gate 若刻意 skip 某段路徑（如 `-SkipBuild -SkipDeploy`），必須在文件或 log 中明確標記「此路徑未被 CI 覆蓋」，避免長期零覆蓋卻被誤認為已驗證。

## [L-031] 「Set() 不拋例外」不等於「寫入真的生效」——Type/Instance 參數範疇因族群而異

- **規則**：對 Revit 元素呼叫 `Parameter.Set()` 沒有拋例外，**不代表值真的被寫入**。當一個參數在族群定義裡被關聯到公式、或被作者設為 Instance 範疇而非 Type 範疇時，對該 Type（`FamilySymbol`）的 `Set()` 呼叫可能靜默無效——`IsReadOnly` 也可能回報 `false`（不是唯讀問題），純粹是「這個 Type 物件不是這份資料真正的儲存位置」。任何 Type 層級寫入工具，都必須在同一個 Transaction 內、`Set()` 之後立刻讀回比對，而不是只憑「沒拋例外」判定成功。
- **避坑經驗**：TASK-005.12（Column/Beam 結構材質指派）中，`assign_existing_material` 對「混凝土樑-矩形」族群的 `STRUCTURAL_MATERIAL_PARAM` 呼叫 `Set()`，回報成功、`ErrorCount: 0`，但 `get_types_by_category`/`get_element_info` 驗證材質根本沒套上。加入診斷（`ParamUsed`/`VerifiedImmediatelyAfterSet`：`Set()` 後立即 `AsElementId()` 讀回比對）才抓到根因——該族群把材質參數設計成 Instance 範疇，Type 層級的寫入被 Revit 靜默忽略。同族群的柱（無此設計）完全正常，證明不是 Scenario 邏輯錯，是單一族群的參數範疇選擇。使用者自行在族群編輯器把該參數的 Instance 核取方塊取消勾選、轉為 Type 範疇後，同一套工具鏈立刻正常運作。
- **實踐**：(a) 任何「複製 Type → 指派 Type 層級參數」的寫入鏈，把「`Set()` 後立即讀回驗證」做成標準步驟，讀回不符就拋例外，讓上層呼叫端（如 `AssignExistingMaterial`）正確計入失敗、不誤把 Type 排進成功清單；(b) 錯誤訊息裡帶上足夠診斷資訊（用了哪個 `BuiltInParameter`、儲存型別、讀回結果），讓下一個排查的人不用重新從頭加 log；(c) 遇到「回報成功但驗證對不上」時，優先懷疑該元素/族群定義本身的參數範疇（Type vs Instance）或公式關聯，而不是懷疑呼叫端邏輯——先用另一個沒有這類設計的同品類元素/族群對照測試，快速判斷是通用 bug 還是單一族群的問題。
- **警告**：不要把「工具回報 `Success: true`」直接當作「Revit 模型真的改了」——尤其是牽涉族群自訂關聯、公式驅動、或參數範疇可能因族群作者設計而異的欄位。跟 Tool Call Data Honesty 是同一哲學延伸到「寫入端」：讀取端不可用記憶捏造數據，寫入端同樣不可用「沒報錯」捏造成功。

## [L-032] PowerShell 5.1 讀寫無 BOM 的 UTF-8 原始碼會把中文變亂碼——而未追蹤檔沒有 git 可救

- **規則**：本 repo 的 C#／Markdown 原始檔是 **UTF-8 無 BOM**。Windows PowerShell 5.1 的 `Get-Content`／`Set-Content`（不指定 `-Encoding`）會用系統 ANSI 字碼頁（繁中環境＝Big5/cp950）讀寫，讀進來的中文就已經壞了，寫回去即永久損毀。修改原始檔一律用 Edit/Write 工具、或 Python 明確 `encoding='utf-8'`；PowerShell 只拿來跑建置、部署等指令。
- **避坑經驗**：2026-09-25 相機管理面板開發中，一個子代理用 PowerShell 讀改寫 `MCP/Core/CameraKeyPlanService.cs`（約 20 萬位元組、上萬中文字），整檔中文變亂碼。該檔**還沒 commit、是 untracked**，git 救不回來；只能從先前 session 的對話紀錄逐段重建，並以「把重建檔同樣弄亂、逐字比對損毀檔」驗證，仍有一行註解只能手寫補回。
- **實踐**：(a) 交辦包裡的限制條款寫明「不准用 PowerShell Get-Content/Set-Content 改原始檔」；(b) 大量新程式長時間停在 untracked 狀態是單點故障——功能告一段落就 commit（至少在功能分支上），不要讓 git 只剩「看得到但救不回」；(c) 事後可用「U+FFFD 替換字元數＝0、無 BOM、中文字數合理」快速自檢檔案完整性。

## [L-033] 剖面「範圍對」不等於「方向對」——ViewSection.CreateSection 會建成反方向，後檢要驗剖切面位置

- **規則**：用 `ViewSection.CreateSection(doc, typeId, box)` 建剖面後，**必須讀回 `CropBox.Transform.BasisX` 並確認「意圖剖切面（意圖框 Max.Z 面）」落在實際剖切面（實際 Max.Z）上**。只比對 8 個角點的世界範圍不夠——剖面整個繞鉛直軸轉 180° 時，框佔的空間一模一樣，範圍偏差是 0 mm，但剖切面跑到了遠裁剪面、看的方向也反了。
- **避坑經驗**：2026-09-27 相機管理面板的 Key Plan：意圖是「剖切面通過相機、往前看 60 m」，讀回卻是 BasisX＝−意圖軸、剖切面在 60 m 外回頭看相機。範圍後檢一直報 0 mm，所以好幾輪都去修「平面看不到剖面線」的表面原因（比例門檻、篩選器、線型、裁剪框），真正原因是方向。最後靠兩個證據定案：用讀回的 Transform 把眼睛換算成剖面座標，得到 Z＝−60000（等於遠裁剪）；截剖面圖發現整棟建築只有投影線、沒有被剖到。實測室外（沿視線）和室內（對齊房間長邊）兩台相機，`CreateSection` 都建成反方向；改用「同一實體框、座標系轉 180°」重新請求後才正確。
- **實踐**：(a) 幾何後檢要涵蓋**範圍＋方向＋關鍵面位置**三件事，缺一就可能出現「數字全綠、圖是錯的」；(b) 參數 `Set()` 回傳 true 也要讀回——本案「在比例粗於…時隱藏」遇到不在下拉選項內的值，Set 回 true 但讀回 −1（同 L-031 的哲學）；(c) 「看不到」類問題先截圖＋用讀回座標算關鍵點落在哪，再去調表現法。


## [L-034] `Marshal.FinalReleaseComObject` 會切斷同一個 RCW 上其他變數持有的物件

- **規則**：.NET 對同一個 COM 物件只維護一個共用的 RCW（Runtime Callable Wrapper）。`Marshal.FinalReleaseComObject(x)` 會把參考計數直接歸零，**所有**持有同一個 RCW 的變數同時失效，之後任何呼叫都會丟「無法使用已經從其基礎 RCW 分離的 COM 物件」。只釋放自己取得的單一參照、釋放一次、收尾交給 `Quit()` 與垃圾回收——完整規則見 `revit-excel-workbook-update.md`。
- **避坑經驗**：一個新增的「寫入前快照」共用輔助函式逐分頁呼叫 `FinalReleaseComObject`，而呼叫它的流程手上還拿著同一張分頁的變數，下一行讀取欄屬性就丟上述例外；所有共用這個輔助函式的流程一起壞。例外出現在呼叫端，看起來像 Excel 本身出錯，真正的原因在剛新增的釋放程式。
- **實踐**：(a) 輔助函式只釋放「自己取得」的 COM 物件，呼叫端傳進來的物件不碰；(b) 補一個「兩個變數共用同一個 RCW」的回歸測試（先確認舊寫法下會 FAIL），並對所有釋放用的輔助函式做靜態檢查，禁止 `FinalReleaseComObject`；(c) 看到 RCW 分離錯誤時，先找「最近新增、會釋放物件的程式」，不要先懷疑 Excel。

## [L-035] 長生命期宿主內反覆開關 Excel 執行個體後，出現無訊息的 `0x800A03EC`（觀察，機制未確認）

- **規則**：這一則目前只能列為觀察。在 Revit 這類長生命期宿主內，同一次流程反覆建立、關閉 `Excel.Application` 時，觀察到沒有任何說明文字的 `0x800A03EC`；把流程改成只開一次 Excel、在同一個工作階段內完成定位 → 寫入 → 重算 → 存檔 → 回讀後，沒有再出現。推測與「前一個執行個體尚未完全結束就建立新的」有關，但沒有做過受控實驗，也不能排除其他因素，因此不應把它當成 Excel COM 的既定行為引用。在根因確認前，「一次流程只開一次 Excel」是成本最低的保守做法。
- **避坑經驗**：原設計一次更新開關 Excel 四次（載入預覽、更新前重驗、寫入、回讀驗證）。實機失敗時 traceback 沒有行號，是靠「檔案沒變、也沒產生備份檔」反推出失敗發生在哪個階段；短命的離線腳本從未重現這個錯誤。
- **實踐**：(a) 把定位等邏輯拆成吃 `workbook` 物件的純函式，不在函式內自己開 Excel；(b) 各階段（開啟／定位／寫入／重算／存檔／回讀）印出階段標記與時間戳，下次再遇到無訊息的 COM 例外才有線索；(c) 隱藏的 Excel 執行個體要在 `finally` 裡完整收尾，但不得以「終止所有 Excel 行程」當正常流程——會關掉使用者正在編輯的檔案；(d) 回報時標明這是觀察與推測，不要寫成已確認的規則。

## [L-036] 隱藏紀錄分頁內的超長儲存格，讀 `Range.Formula` 丟 `0x800A03EC`（觀察，根因未確認）

- **規則**：這一則目前只能列為觀察。工具把「改了哪些格子」記在一張自建的非常隱藏分頁，其中一格累積了大量文字；之後另一個流程逐分頁讀取整塊 `Range.Formula`，讀到這張就丟 `0x800A03EC`，其餘分頁正常。是儲存格長度、分頁隱藏狀態、讀取方式還是執行環境造成，尚未確認，也沒有量測任何門檻。在確認前，凡是「逐分頁掃描整本活頁簿」的功能，應排除工具自建的紀錄類分頁，並讓錯誤訊息帶出分頁名稱。
- **避坑經驗**：失敗只在宿主內執行的腳本出現；用另一個 COM 用戶端讀同一份檔案讀得過，離線測試也重現不了。錯誤訊息沒有分頁名稱，只能逐張二分法找出是哪一張。
- **實踐**：(a) 集中成一個「取得要掃描的分頁」函式，統一排除工具自建的紀錄分頁，但使用者自己隱藏的工作分頁仍要掃；(b) 掃描錯誤一律帶出分頁名稱；(c) 用實檔副本在實際執行環境重現，確認「只有紀錄分頁失敗、其餘分頁都正常」再修；(d) 紀錄類分頁不要無限累積文字，必要時分段儲存。

## [L-037] Excel COM 讀取的三個反直覺行為：數字格的 `Formula`、錯誤格的 `Value2`、分頁名稱的尾端空白

- **規則**：(a) 對直接寫入**數字**的儲存格讀 `Formula`，可能回傳該數字本身而不是空字串；判斷「是否含公式」要用 `Range.HasFormula`，不要用 `Formula` 是否為空。(b) 儲存格是錯誤值時，`Value2` 回傳的是負數 CVErr 代碼，例如 `-2146826265` 即 `#REF!`；任何「舊值預覽」都要先檢查是否落在錯誤碼範圍。(c) 分頁名稱的**尾端空白**是名稱的一部分：搜尋時可用 trim 後的名稱比對，但組公式必須用 `Worksheet.Name` 的原始字串，否則 `='名稱 '!A1` 會被寫成不存在的 `='名稱'!A1`。
- **避坑經驗**：這三項都不會丟例外，只會得到「看起來合理」的錯誤結果：用 `Formula` 是否為空判斷公式，數字格會被當成公式格而跳過；錯誤格的 `Value2` 不先檢查，預覽會把 `#REF!` 顯示成「負二十一億平方公尺」；用 trim 後的名稱組公式，下游參照全部變成 `#REF!`。
- **實踐**：「寬鬆搜尋、精確引用」分開處理——搜尋用正規化字串，引用一律用原始名稱；任何「用 COM 屬性推論某件事」的假設，都要在真實活頁簿副本上實測一次再信。

## [L-038] 寫入合併儲存格的非左上角：COM 不丟例外，但值看不到

- **規則**：對合併範圍內**非左上角**的儲存格寫入 `Value2`／`Formula`，COM 不會丟例外——但「沒有例外」不等於「寫入生效」：合併區畫面上只顯示左上角的內容，寫進其他格的值使用者看不到。寫入前先問 Excel 現況（`MergeCells`／`MergeArea`），落在合併區時只寫 `MergeArea` 的左上角；回讀驗證要讀左上角，而不是讀「自己剛寫的那一格」——讀回自己寫的格一定相符，驗證形同虛設。
- **避坑經驗**：寫入端在小樣本與離線演練都回報成功、沒有任何錯誤；但合併方式因活頁簿而異，插列也會把區塊內的合併範圍撐大，換一本活頁簿後同一個寫入位置可能落在合併區中段，數字寫進去卻沒顯示。反而是清空時 `ClearContents` 只覆蓋部分合併區才丟錯——錯誤出現在清空端，真正的問題在寫入端。
- **實踐**：(a) 寫入前查詢 `MergeCells`／`MergeArea`，不要靠「上一本活頁簿能跑」推斷版型；(b) 清空用合併感知版本：整塊落在目標內的合併區整塊清，跨出邊界的保持原狀；(c) 測試資料刻意放入合併儲存格，並斷言「顯示位置」上的值。

## [L-039] `Level.Elevation` 與內部座標可能差一個固定位移——與幾何比對要用 `ProjectElevation`

- **規則**：`Level.Elevation` 相對於樓層類型的「高程基準」（專案基準點或測量點）；射線、`BoundingBox`、`XYZ` 幾何、視圖範圍裁切平面都是 Revit 內部座標，兩者在基準點 Z 不為 0 的專案會差一個固定常數。要和幾何比對或當成幾何 Z 使用時，一律用 `level.ProjectElevation`；顯示、排序、樓層間相減才用 `Elevation`。完整規則見 `quantity-takeoff-excel.md` 的高程基準一節。MCP 端的 `get_all_levels` 目前回傳的是 `Level.Elevation`，拿它和幾何座標比對同樣會差這個位移；是否讓該工具另外回傳 `ProjectElevation` 不在本 PR 範圍，作者決定不另提 Issue。
- **避坑經驗**：某專案兩者差了數公尺等級的固定位移。症狀一：地下室淨高全錯，射線取樣點落在錯的高度全部打空，外框盒備援又以錯誤基準相減，每間剛好少了該位移量；症狀二：同專案另一個功能的投影高度比視圖範圍裁切平面高出一大截，結果完全不顯示。先前的專案基準點 Z 剛好是 0，所以一直沒露餡。診斷捷徑：數字怪時先看誤差是否為固定常數——常數誤差八成是座標基準問題，不是演算法問題。
- **實踐**：(a) 全面搜尋把 `.Elevation` 當幾何 Z 的用法逐處判讀，排序、顯示、樓層相減不必改；(b) 加防回歸掃描並以突變驗證確認抓得到違規寫法；(c) 未處理的地方（例如連結樓層比對是否套用連結變換）要明寫「未改、需另行決定」。

## [L-040] 「離線全綠、實機失敗」——離線測試先天有哪些盲點

- **規則**：離線測試通過，只代表「測試替身模擬到的行為」通過。在宿主程式內執行的腳本與外掛，以下幾類問題幾乎都是離線全綠、實機才爆：(1) **執行引擎差異**——測試用的直譯器或執行階段版本與宿主實際使用的不同，語法、內建函式簽章、例外型別都可能不同；(2) **外部程式的正規化**——Excel 會改寫寫入的公式與數值寫法，記憶體內的假活頁簿只會原樣存回；(3) **COM 與宿主生命週期**——物件共用與釋放、執行個體開關、超大內容，假物件都模擬不到；(4) **UI 綁定與視窗行為**——假物件不載入真組件、不建立真視窗，匯入缺漏、對話框被遮住、關窗路徑、清單顯示都看不到；(5) **座標與單位基準**——測試資料的基準點恰好是 0；(6) **測試資料太乾淨**——沒有空值、尾數 0、尾端空白、合併儲存格、超長清單。
- **避坑經驗**：多次實機失敗事後歸類，幾乎都落在上述某一類，而且每一次之前都有「測試全過」的回報。共通點是測試替身只複製了作者預期的行為，宿主真正的差異恰好落在替身之外。
- **實踐**：(a) 每次實機失敗先歸類，再決定補哪種驗證（用宿主實際的引擎編譯並實際匯入、全面掃描同型寫法、實檔副本重播、突變驗證）；(b) 修完一處，掃描同型寫法；(c) 交付時分開寫「離線已驗證」與「尚未實機驗證」，不要用「測試全過」一筆帶過。

## [L-041] 驗證用的 harness 不可自己重寫一份被測邏輯

- **規則**：測試 harness 要比對的公式、位址、常數，必須從被測程式的同一個來源取得（直接引用同一份常數或版面定義，或從原始碼抽出格式字串），不可在 harness 裡手寫一份「看起來一樣」的版本。harness 自己重寫被測邏輯，測到的是「作者有沒有把需求想對」，不是「程式有沒有做對」。欄位位址由單一來源推導的完整規則見 `revit-excel-workbook-update.md`。
- **避坑經驗**：一次欄位擴充後，產生活頁簿的程式裡有一處寫死的欄位參照沒跟著改，彙總公式指到別的欄，每層小計都算成 0；測試卻全綠——harness 自己手寫了一份彙總公式，harness 裡是對的欄、程式裡是錯的欄，兩邊各對各的。最後是存檔前的 fail-closed 驗證擋下。另一個教訓：「另一本活頁簿看起來正常」不是沒有 bug 的證據，要比對兩邊實際的欄位標題。
- **實踐**：(a) harness 一律引用或從原始碼抽出被測常數與公式格式，不自行重寫；(b) 加「黃金檔回歸」：重新產生實際輸出（儲存格、公式、合併範圍）與凍結的基準比對；(c) 存檔前的 fail-closed 驗證不要為了讓流程跑完而放寬；(d) 刻意改變輸出時，先讀基準檔的差異確認是預期改動，再重新產生。

## [L-042] 取位口徑要全程一致：逐項取位後加總，與加總後取位不是同一個數

- **規則**：`ROUND(x,3)` 逐房取位後加總，與未取位加總後再 `ROUND`，會差 0.001 等級。程式已逐房算好數量時，dry-run、逐房列、樓層小計、摘要格與回讀驗證必須採**同一個**取位口徑，並在輸出或稽核資料中寫明採用哪一種；否則正確的結果會被驗證誤報為不符。計算途中保留完整精度、不在乘法前逐步取位的規則見 `quantity-takeoff-excel.md`；彙總格以公式引用明細、樓層列由專案樓層決定的規則見 `floor-level-ordering.md`。
- **避坑經驗**：差 0.001 的不符看起來很像欄位錯位或少算一列，容易先去追公式參照與資料漏列；其實是驗證端用未取位的加總，去比對已逐房取位的小計。反過來，若為了消除這種差異而放寬驗證容差，真正的錯位也會一起被放過。
- **實踐**：(a) 取位口徑定義成單一常數或函式，所有計算與驗證共用；(b) 摘要格用公式從逐房明細彙總，不由程式填常數，保留「明細 → 中間彙總分頁 → 小計」這類短而可稽核的引用鏈；(c) 測試資料刻意放入取位邊界值（例如尾數 5），確認各層級口徑一致。

## [L-043] 補充 L-011：名稱正規化後做模糊比對時，英數關鍵字要用字詞邊界

- **規則**：L-011 建議把名稱正規化（移除空格、減號等）後用 includes 模糊比對。這對中日文名稱有效，但對**英數縮寫關鍵字**會誤判：正規化刪掉空白與 `-`、`_` 後，`SERVER ROOM` 變成 `serverroom`，此時用子字串比對 `ups`、`mdf`、`ahu`，會把 `GROUPS` 這類一般英文字誤判成機房。補充做法：另外保留一份「分隔符號換成空白」的字串，英數關鍵字在這份上做**字詞邊界**比對；中日文關鍵字仍在「刪除分隔符號」的字串上做子字串比對。
- **避坑經驗**：房間歸類（判斷哪些房間屬於機房類）沿用 L-011 式的正規化加 includes，一般房名裡的英文單字恰好含有設備縮寫的字母序列，就被歸成機房。歸類結果直接影響數量，過程沒有任何錯誤或警告，只有數字不對。
- **實踐**：(a) 關鍵字依文字類型分流：英數走字詞邊界、中日文走子字串；(b) 測試案例同時放「含縮寫字母序列的一般英文字」與「真正的縮寫房名」，兩者都要判對；(c) 使用者新增或修改歸類條件時，由本回合的工具輸出重新推導，不要心算修正先前的表格。
