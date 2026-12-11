---
name: cad-detail-purify-and-layout
description: "AutoCAD 2D 詳圖淨化後匯入 Revit 製圖視圖、自動轉單色與圖紙排版（含 DWG 匯出 CTB 色彩對應）的實戰 SOP。涵蓋 AutoCAD 端中文字體轉 TrueType 強制清除大字體（BigFont, Group Code 4）、寬度係數重設（Group Code 41）、圖層解鎖與圖塊可炸開旗標（Group Code 280）、填充線原點歸位與 SOLID 轉 ANSI31、密度網格安全裁切 WBLOCK；以及 Revit 端 DraftingView 隔離、Centered 匯入、doc.Regenerate() 絕對時機、viewport.GetValidTypes() 無標題視埠選取與 DWG 匯出 IndexColors + ByEntity 對應。觸發於 CAD 匯入 Revit、詳圖淨化、CAD 文字消失、CAD 大字體、WBLOCK 裁切雜點、製圖視圖排版、視埠無標題、DWG 匯出 CTB。"
metadata:
  version: "1.0"
  updated: "2026-12-11"
  created: "2026-12-11"
  contributors:
    - "@ottina —— AutoCAD/Revit 實務驗證（Revit 2022 + AutoCAD / autocad-mcp）"
  references: []
  related:
    - sheet-viewport-management.md
    - cad-block-point-placement.md
  referenced_by: []
  tags: [CAD, DWG, AutoCAD, AutoLISP, BigFont, TrueType, WBLOCK, DraftingView, Viewport, Regenerate, CTB, IndexColors, 詳圖匯入, 自動排版]
---

# CAD 詳圖淨化匯入 Revit 與自動排版 SOP

> **適用環境**：Windows 繁體中文建築事務所流程（AutoCAD + Revit 2022+），適用於透過 `autocad-mcp` + Revit API / pyRevit 將大量 2D CAD 詳圖淨化後匯入 Revit 製圖視圖並自動排版上圖紙。

---

## 一、兩大最高指導原則

1. **文字絕對不可遺失（Text Integrity）**
   - 建築詳圖中的註解、表格與屬性文字在跨軟體轉換時不可消失、亂碼或重疊。
   - 轉換字體為 TrueType（如 `msjh.ttc`）時，**必須強制清空大字體（BigFont, DXF Group Code `4` = `""`）**，否則 Revit 會判定字型損壞並靜默刪除整批採用該字型的文字。
2. **精準裁切邊界但不誤刪內容（Safe Boundary Precision）**
   - 遠離原點的隱形雜點會撐大 CAD 外框，導致匯入 Revit 後縮放比例失真、視埠偏離。
   - 透過密度網格掃描定位主圖面後 `WBLOCK` 輸出純淨 DWG，但過濾門檻寧保守（例如 1% 搭配 1 格安全外擴邊界），絕不可為了去雜點而誤切文字或圖說表格。

---

## 二、AutoCAD 端淨化流程（匯入 Revit 前置處理）

當透過 `autocad-mcp`（`system` → `execute_lisp`）或在 AutoCAD 端執行前處理時，依序完成以下 5 步：

### 1. 字體統一為 TrueType 並清除大字體與寬度係數
- 遍歷所有 `STYLE` 紀錄：
  - Group Code `3`（主字體）設為 Revit 支援的 TrueType 字體（如 `"msjh.ttc"`）。
  - **Group Code `4`（BigFont 大字體）強制設為 `""`**（致命關鍵，不可省略）。
  - Group Code `41`（寬度係數）重設為 `1.0`。
- 遍歷所有 `BLOCK` 內的 `TEXT`、`ATTDEF`、`MTEXT`，以及 `INSERT` 內的 `ATTRIB`，將 Group Code `41` 統一重設為 `1.0`，避免匯入 Revit 後中文字寬壓縮或換行跑位。

```lisp
;; 字體修復核心片段（STYLE 紀錄）
(setq st (tblnext "STYLE" T))
(while st
  (setq ed (entget (tblobjname "STYLE" (cdr (assoc 2 st)))))
  (if (assoc 3 ed) (setq ed (subst (cons 3 "msjh.ttc") (assoc 3 ed) ed))
                   (setq ed (append ed (list (cons 3 "msjh.ttc")))))
  (if (assoc 4 ed) (setq ed (subst (cons 4 "") (assoc 4 ed) ed)))
  (if (assoc 41 ed) (setq ed (subst (cons 41 1.0) (assoc 41 ed) ed))
                    (setq ed (append ed (list (cons 41 1.0)))))
  (entmod ed)
  (setq st (tblnext "STYLE"))
)
```

### 2. 解鎖圖層與強制開啟圖塊可炸開旗標
- **解鎖圖層**：檢查 `LAYER` 的 Group Code `70`，若 `(logand flag 4) = 4` 則減去 `4` 解除鎖定。
- **允許炸開圖塊**：透過 `BLOCK` 的 Group Code `330` 取得 `BlockTableRecord`，將 Group Code `280` 設為 `1`（強制允許 `EXPLODE`）。
- **批次炸開**：暫設 `QAFLAGS = 1`（執行後務必還原原值），依序對巢狀 `INSERT`（2～3 輪）、`ACAD_TABLE`、`MTEXT` 執行 `_.EXPLODE`，徹底解決 Revit 讀取巢狀圖塊、表格與多行文字標點換行錯亂的問題。

### 3. 修復填充線（HATCH）原點與實心填充
- **原點歸位**：當 CAD 填充線遠離世界原點時，匯入 Revit 容易渲染崩潰變成實心黑塊。對每個 `HATCH` 取得其自身 `BoundingBox` 的 `minPt`，透過 `vla-put-Origin` 將原點重設至該填充線左下角。
- **實心填充降級**：若 `PatternName` 為 `"SOLID"`，可視圖面需求透過 `vla-SetPattern` 轉為 `"ANSI31"`（搭配適當 `PatternScale`），避免匯入轉單色後整片變黑洞遮蓋文字。

### 4. 密度網格安全裁切（排除遠方隱形雜點）
- 執行 `_.REGEN` 與 `_.ZOOM _E` 更新 `EXTMIN` / `EXTMAX`。
- 將圖面範圍切成均勻網格（例如 `10×10`），以 `ssget "C"` 統計每格圖元數找出最高密度格 `maxCnt`。
- 標記所有圖元數 `> maxCnt * 0.01` 的格子形成主圖區，**外擴 1 格安全邊界**後 `WBLOCK`（或另存 `clean-*.dwg`），確保遠方雜點被剔除且文字零遺失。

---

## 三、Revit 端匯入與自動排版關鍵規範

### 1. 隔離 3D 模型空間：強制使用製圖視圖（`ViewDrafting`）
- 2D CAD 詳圖應建立 `ViewDrafting` 並匯入其中，避免污染 3D 平面視圖與拖慢模型效能。

### 2. 定位方式強制「中心對中心」
- 設定 `DWGImportOptions.Placement = ImportPlacement.Centered`。
- 即使原 CAD 仍有偏心座標，仍可避免匯入後圖面在視埠中嚴重偏移。

### 3. `doc.Regenerate()` 的兩個絕對時機
Revit API 在下列兩個動作後**必須立刻呼叫 `doc.Regenerate()`**，否則會讀到空值或過期邊界：
1. **匯入 CAD 並建立 `Viewport` 之後**：必須先 `doc.Regenerate()`，才能透過 `cad.get_BoundingBox(view)` 取得正確圖面範圍來計算縮放比例。
2. **修改 `view.Scale = newScale` 之後**：必須先 `doc.Regenerate()`，才能接著呼叫 `viewport.SetBoxCenter(targetCenter)`；否則視埠會沿用舊比例的邊界計算位移，導致視埠被推飛到圖紙外。

### 4. 取得「無標題（No Title）」視埠類型
- **不要使用** `FilteredElementCollector` 撈取 Viewport Types（易混入無效類型或受命名差異干擾）。
- **必須使用** `viewport.GetValidTypes()` 取得該視埠合法的 TypeId 清單。
- 比對名稱時以 `vpt.Name.replace(" ", "").lower()` 清除隱藏空白，同時比對中英文關鍵字：`["無標題", "沒有標題", "無", "notitle", "none"]`。

### 5. CAD 轉單色（全黑）避免遮罩變黑塊
- 先對該 `ImportInstance` 清除「元素級覆寫」與「主品類覆寫」（若直接套用元素覆寫，會無差別把白色遮罩與填滿全壓成黑色）。
- 再遍歷 `cad.Category.SubCategories`（各 CAD 圖層），僅針對子品類套用投影線顏色為 `Color(0, 0, 0)`。

### 6. 批次匯入多張詳圖時的首張圖紙處理
- 若於空白圖紙執行多檔批次匯入排版：第 1 個檔案直接使用當前 `active_view` 圖紙，第 2 個檔案起再呼叫 `ViewSheet.Create(doc, titleblockId)`，避免多出一張無用的空白首頁。

---

## 四、附錄：Revit 匯出 DWG 配合台灣事務所 CTB 色彩原則

當 Revit 需反向匯出 DWG 並套用事務所既有 AutoCAD CTB 出圖筆寬檔時：

- **色彩與覆寫模式**：務必同時設定：
  - `DWGExportOptions.Colors = ExportColorMode.IndexColors`
  - `DWGExportOptions.PropOverrides = PropOverrideMode.ByEntity`
  - 如此才能讓詳圖填滿區域（Filled Region）保留獨立顏色，不致全部被強制壓成圖層色。
- **避開 ACI 1 / 2 撞色**：因為 `ByEntity` 匯出的填滿區域常落在 ACI 1（紅）或 ACI 2（黃），主要建築構件圖層建議避開 Color 1 與 2，例如：
  - 柱（`OST_Columns`、`OST_StructuralColumns`）：Color `10`（紅系，避開 ACI 1）
  - 牆（`OST_Walls`）：Color `50`（黃系，避開 ACI 2）
  - 樓梯（`OST_Stairs`）：Color `3`（綠）
  - 衛浴設備（`OST_PlumbingFixtures`）：Color `4`（淺藍）
  - 門窗（`OST_Doors`、`OST_Windows`）：Color `5`（深藍）

---

## 五、驗證與自檢清單

- [ ] 匯入 Revit 後檢查中文字體：無整批消失、無問號亂碼、無標點異常換行。
- [ ] 檢查填充線：無大片實心黑塊或原點偏移失真。
- [ ] 檢查視埠置中：修改比例並置中後，視埠外框完整落在圖框可用區內且未遮蓋右側圖面資訊欄。
- [ ] 檢查視埠標題線：已正確切換為「無標題」樣式。
