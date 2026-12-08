---
name: auto-sheet-layout
description: "自動出圖排版方法：使用者以細部線在圖紙上畫出可用範圍，程式量測視埠含標題的真實佔用框，用二維裝箱（MaxRects）演算法自動生成圖紙並放置視圖。當使用者提到自動排版、自動出圖、圖紙排版、視埠自動放置、裝箱、bin packing、set_layout_boundary、auto_layout_sheets、剖面批次上圖、排版範圍時觸發。"
metadata:
  version: "0.6"
  updated: "2026-12-09"
  created: "2026-05-21"
  contributors:
    - "SEven777-a (原始實作 — fork 收編)"
  references: []  # TODO: 補 Revit API Viewport.SetBoxCenter / GetBoxOutline 文件連結
  related:
    - sheet-viewport-management.md
    - viewport-type-scale-sync.md
    - section-auto-numbering.md
  referenced_by: []
  tags: [自動排版, auto-layout, 出圖, 圖紙, sheet, 視埠, viewport, 裝箱, bin-packing, maxrects, 排版範圍]
---

# 自動出圖排版 (Automated Sheet Layout) 領域規則

> **驗證狀態**（2026-12-09，Revit 2025，Autodesk 範例模型）：
> - 排版邊界讀取正確（細部線繪出 600 × 350 mm，工具讀回相同）。
> - 在空白圖紙上單次執行：視圖放進邊界內；比邊界大的視圖被跳過，並回報其佔用尺寸。
> - 在同一張圖紙上第二次執行：新視圖與圖紙上既有視埠重疊（原版假設邊界內是空的）。已修正為把既有視埠視為已佔用空間（§3.3.3）；**此修正尚未在 live Revit 重測**。
> - 新圖紙圖號／名稱規則（§3.4）與 `set_layout_boundary` 回傳邊界座標為同次修正，同樣尚未重測。


## 1. 核心概念 (Core Concept)
本功能旨在解決 Revit 中大量剖面視圖（Sections / Views）需要手動拖曳至圖紙排版的痛點。
透過 **所見即所得 (WYSIWYG)** 的操作模式，使用者不需輸入繁瑣的留白參數或圖框偏移值，而是直接在圖紙上用「細部線 (Detail Lines)」畫出預期的排版可用範圍。程式將讀取此範圍作為「二維裝箱演算法 (2D Bin Packing)」的絕對邊界，並自動進行多張圖紙的生成與視圖放置。

## 2. 使用者操作流程 (SOP)
1. **設定可用範圍**：使用者在目前 Active 的圖紙 (Sheet) 上，使用細部線畫出代表排版可用空間的幾何圖形（通常為矩形）。
2. **啟動範圍設定**：使用者選取這些線條，並呼叫對應命令（如 `set_layout_boundary`），將此邊界範圍快取在後端。
3. **執行排版放置**：使用者選取欲排版的視圖/剖面，並呼叫 `auto_layout_sheets`，程式將自動運算並放置。

## 3. 系統設計與資料流 (System Design)

### 3.1. 範圍讀取與計算 (Layout Boundary Evaluation)
- 抓取使用者選取的 `DetailCurve` 集合。
- 透過其幾何端點，合併計算出該範圍的 `BoundingBoxXYZ`。
- 在圖紙座標系中（Sheet View 是一個 2D 空間），提取其 `Min` (左下角) 與 `Max` (右上角)。
- 這個範圍的寬度為 `Max.X - Min.X`，高度為 `Max.Y - Min.Y`。

### 3.2. 視圖佔用範圍量測 (View Footprint by Real Measurement)

> 演進：早期版本以 `CropBox / Scale` **估算**視圖大小，再用固定常數補償氣泡與標題（`OccupiedWidth = ViewWidth + DatumBubbleWidth×2` 等）。此法對「窄視圖 + 長標題」「帶大量標註的剖面」會嚴重失準（標題出界、預留不足）。現行版本改為**實際量測**。

**量測法 (measure-then-pack)**：排版前先把每個視圖**暫時放到來源圖紙**上，設好標題（見 §3.4），`Regenerate` 後量其真實佔用範圍，量完即刪除暫時視埠：

- **佔用範圍 = 視埠框 ∪ 標題框**：
  - `GetBoxOutline()` 回傳的是**視埠框（不含標題 label）**。
  - `GetLabelOutline()` 才是標題（詳圖氣泡 + 名稱 + 底線）的框。
  - **關鍵坑**：只用 `GetBoxOutline` 會漏掉標題；窄視圖的長標題會伸出視埠框。故必取**兩者聯集**為真實佔用範圍：
    - `RealW = max(box.Max.X, label.Max.X) − min(box.Min.X, label.Min.X)`
    - `RealH = 同理（Y）`
- **同時記錄** box 中心相對「聯集框左上」的位移 `(dxBoxFromUnionLeft, dyBoxFromUnionTop)`，供放置時把聯集框對位進格子（見 §3.4）。
- **間距以「膨脹矩形」統一控制 (Spacing via Inflation)**：裝箱前把每個視圖的真實佔用範圍**各再膨脹半個間距**，用膨脹後的矩形去裝箱；放置時再放回。
  - `PackWidth  = RealW + HMargin`（HMargin 預設 10 mm，可由參數 `colMarginMm` 覆寫）
  - `PackHeight = RealH + VMargin`（VMargin 預設 15 mm，可由參數 `rowMarginMm` 覆寫）
  - 如此保證任兩張之間、以及與邊界之間，都自動維持設定的最小間距。

### 3.3. 排版演算法 (Packing Algorithm — 號段連續 + 內層自由裝箱)

> 設計取捨：**跨圖紙嚴格照剖面編號連續，同一張圖紙內部放寬排列以最大化空間利用率**。
> 亦即第一張放 1–N、第二張放 N+1–M……號段不跳；但同紙內這些剖面的**位置**不必照號，改用二維裝箱塞得緊密。目的是讓「一張紙能容納的連續號段」變長（例如從 5 張拉到 10 張），同時不出現同紙混號（如 1、2、5、20）。

演算法分**外層（決定號段成員）**與**內層（決定紙上位置）**兩層：

#### 3.3.1 外層：貪婪消費、號段連續 (Contiguous Greedy Consumption)
1. 先將所有待排視圖**依剖面編號自然排序**（名稱末尾數字）。
2. 從編號最小者開始，依序嘗試加入「目前這張紙」的候選集合。
3. 每加入一個，就對「目前候選集合」整體重跑一次**內層裝箱可行性檢查 (§3.3.2)**：
   - 可行 → 保留，繼續拿下一個編號。
   - 不可行 → 移除剛加入的那個，**收掉這張紙**（成員 = 加入前的集合），開新紙，該視圖成為新紙的第一個成員。
4. 重複直到所有視圖分配完畢。
> **可行性單調性**：裝箱可行性對集合大小單調——子集恆可行、超集恆不可行。故「加到第一次失敗為止」即為該紙在此啟發式下的**最大連續張數**。這是嚴格號段連續 (方案 A) 的直接結果，允許某張紙提早結束。

#### 3.3.2 內層：二維裝箱 (2D Bin Packing — MaxRects)
在單一圖紙的可用矩形範圍內，對候選集合的**膨脹矩形 (§3.2)** 求解無重疊放置：
1. **多排序取最佳 (Multi-order)**：單一排序（僅高度由大到小）對長寬比不一的剖面常提早判定放不下 → 過早換頁、留白。改為**依序嘗試多種排序**，任一種排得下即採用：**高度優先 → 寬度優先 → 面積優先 → 長邊優先**。這讓「同一張圖紙範圍內自由變動順序以最大化利用」真正落實。
2. **演算法**：每種排序下採 **MaxRects (Best Short Side Fit, BSSF)**——維護一組「剩餘空矩形 (free rectangles)」，每放一個矩形就分割並更新空矩形集，能回填行式排版留下的空洞。
3. **座標系**：以圖紙左上角為起點 (`X = Min.X`, `Y = Max.Y`)，X 向右、Y 向下。
4. **可行性**：某排序下所有候選膨脹矩形皆成功放入且不越界 → 回傳「可行 + 各矩形左上角座標」；四種排序都放不下才回「不可行」。
5. **放置點換算（對位聯集框）**：由膨脹矩形左上角 `(X, Y)` 內縮半個間距得「格子左上」，再用 §3.2 記錄的「box 中心相對聯集框左上位移」回推 box 中心：
   - `cellLeft = X + HMargin/2`；`cellTop = Y − VMargin/2`
   - `boxCenterX = cellLeft + dxBoxFromUnionLeft`
   - `boxCenterY = cellTop − dyBoxFromUnionTop`
   - 這樣「含標題的聯集框」會剛好落在格子內，標題不出界。實際放置仍須 §3.4 的 `SetBoxCenter` 校正。

#### 3.3.3 既有視埠視為已佔用空間 (Existing Viewports Are Occupied)
裝箱前，收集**第一張目標圖紙（設定邊界的來源圖紙）**上、與邊界相交的每個既有視埠的真實佔用框（視埠框 ∪ 標題框，與 §3.2 同一量法），轉成裝箱座標並各向外膨脹半個間距，再從第一張圖紙的空矩形集中切除（MaxRects 分割），之後才放新視圖。新視圖因此不會與既有視埠重疊；第一張圖紙剩餘空間放不下的視圖，改放新增的空白圖紙（新圖紙不受影響）。回傳 `ExistingViewportsOnSheet` 為被視為已佔用的既有視埠數。此規則只影響第一張圖紙，演算法其餘部分不變。

### 3.4. 圖紙生成、標題調整與視圖放置 (Sheet Generation, Title & Viewport)

- **建立新圖紙**：`ViewSheet.Create(doc, TitleblockId)`；TitleblockId 自動取自使用者設定範圍所在的圖紙，保持圖框一致。
- **圖紙命名（圖號與名稱同一規則）**：兩者都用同一個遞增函式——有尾端整數就**延續該整數**（保留位數補零：`A-301 → A-302`、`剖面圖-1 → 剖面圖-2`），**沒有尾端整數就附加 `-1`**（`ZZ-TEST → ZZ-TEST-1`，下一張 `-2`…）。圖號另外**跳過專案中已存在的圖號**（不分大小寫）；名稱不檢查重複（Revit 允許同名圖紙）。名稱不使用 `剖面圖-1 - 2` 這種附加後綴。`CreatedSheets` 每張圖紙只列一次、格式一律為「圖號 — 名稱 [新增圖紙|現有圖紙]」；`TotalPagesCreated` ＝本次實際新增的圖紙數（不含既有來源圖紙），`SheetsUsed` ＝清單長度。結果字串一律寫成「圖號 — 名稱」（例如 `ZZ-TEST-1 — ZZ-TEST-1`），先前版本圖號用 `-1`、名稱卻用 `-2` 造成兩者錯位，已修正。
- **視埠標題調整（在量測階段 §3.2 定案、放置時沿用）**：
  - **詳圖氣泡對齊裁剪框左緣**：用 `LabelOffset`（相對位移）把標題左緣（氣泡）對齊視圖裁剪框左緣。
  - **標題線長自適應名稱**：`LabelLineLength` 設為量測到的名稱文字寬度，底線長度隨名稱長短變化。
  - 這兩者皆為**相對值、與位置無關**，故量測階段算好、正式放置時直接套用。
- **放置與 SetBoxCenter 校正（關鍵）**：
  - `Viewport.Create(doc, sheetId, viewId, point)` 的 point 是「建立當下」的視埠框中心。
  - **但設定標題（LabelOffset）會使含標題的框整體偏移** → 若只靠 Create 的 point，會出界或錯位留縫。
  - 因此：放置 + 設標題後 `Regenerate`，再用 `SetBoxCenter(boxCenter)` 把框精準對位到 §3.3.2 算出的目標中心。`SetBoxCenter` 移動的是整個視埠（視埠框 + 標題一起），故聯集框剛好落在格子內。

### 3.5. 末尾平衡 (Last-Sheet Rebalancing)
貪婪塞完後，最後一張常只剩少數幾張、填充率過低而顯得尷尬。此步驟**全自動**修正，使用者無需手動介入。

1. **觸發條件**：最後一張圖紙的**填充率 < 50%**（填充率 = 已放置膨脹矩形面積總和 ÷ 排版邊界面積）。
2. **平衡範圍**：只重分**末尾最後兩張**，不動前面已排好的圖紙。
   - 取「倒數第二張 + 最後一張」的合併連續號段（例：21–28 + 29–30 = 21–30）。
3. **重新切分**：在此連續號段中尋找一個切點，使切成的兩張**都通過內層裝箱可行性檢查 (§3.3.2)**，且讓兩張填充率盡量平均（目標：最大化 `min(兩張填充率)`）。
   - 例：21–30 → `[21–25][26–30]`，兩張各 5 張，號段仍連續。
4. **級聯 (Cascade)**：若重分後最後一張填充率仍 < 50%，再往前併入一張（末尾三張一起重分），至多級聯數張。
5. **不變式**：重分全程維持**號段連續**（切點只在連續序列中移動），絕不產生跳號。
> 代價：倒數第二張會從「塞好塞滿」變成稍鬆，換取最後一張不致空蕩。此為刻意取捨，對應人工排版最後的收尾調整。

### 3.6. 間距參數 (Spacing Parameters)
列/欄間距開放為 `auto_layout_sheets` 的可選參數，供現場微調密度，**免改常數、免重建**：
- `rowMarginMm`：列（垂直）間距 mm，預設 15。調小 → 上下更密。
- `colMarginMm`：欄（水平）間距 mm，預設 10。調小 → 左右更密。

## 已知限制

- `set_layout_boundary` 回傳邊界在圖紙座標的 `MinXMm`／`MinYMm`／`MaxXMm`／`MaxYMm`（mm）與所屬圖紙的 `SheetId`／`SheetNumber`／`SheetName`，可據此核對讀到的是不是想要的範圍。
- 排版邊界是**工作階段狀態，綁定設定當下的文件**：切換文件、或刪除來源圖紙後，必須重新執行 `set_layout_boundary`（`auto_layout_sheets` 偵測到會回報失敗而不動模型）。

## 4. 防呆機制與例外處理 (Exception Handling)
- 若某張視圖的大小（含標題聯集框）大於整個排版可用區域（無法放入單張圖紙），則跳過該視圖並記錄 Error 回報。
- 若使用者選取到的視圖已被放置在其他圖紙上（Revit 不允許同一視圖放置兩次），必須先檢查 `Viewport.CanAddViewToSheet(doc, sheetId, viewId)`，為 `false` 則視為已放置或無效。
- **剖面標記 id ≠ 剖面視圖 id（重要）**：在平面上框選剖面時，`get_selected_elements` 回傳的是**剖面標記 (section marker)** 的 ElementId（常比視圖 id 少 1），而 `auto_layout_sheets` 需要的是**剖面視圖 (ViewSection)** 的 id。若直接把選取到的 id 丟進來會全部判定「不是有效的視圖」。正確做法：用 `get_all_views(viewType="Section")` 依**名稱**對應出視圖 id。（`rename_view` 有「用同名找視圖」的容錯，故改名可用標記 id；`auto_layout_sheets` 沒有，需先換成視圖 id。）
