---
name: dwg-beam-import
description: "從 CAD/DWG 圖紙自動翻模 Revit 結構樑的 SOP。包含單向/雙向大樑與次樑的處理，以及兩種建置模式：快速模式 (指定統一尺寸) 與 名稱對應模式 (依圖面文字對應)。也記錄了 Y/Z 軸對正與偏移值的關鍵防呆處理。"
metadata:
  version: "1.3"
  updated: "2026-12-09"
  references: []
  related:
    - dwg-column-import.md
    - tool-capability-boundary.md
    - dwg-import-audit.md
  referenced_by:
    - dwg-beam-import
  tags: [DWG, DXF, CAD, ImportInstance, 結構樑, 樑翻模, 名稱對應, 快速模式, create_beams_from_dwg, Revit]
---

# DWG/DXF 樑自動翻模 SOP

將 CAD 圖紙中的雙線樑中心線擷取，並自動於 Revit 專案中建立對應之結構樑。支援讀取 DWG/DXF 圖紙上的文字標註（例如 B1、b4），並自動配對至 Revit 內既有之族群類型。

- **相關工具**：`get_dwg_beam_layers`, `preview_dwg_beams`, `create_beams_from_dwg`。
- **涉及核心**：`MCP/Core/DwgBeamExecutor.cs`、`bridge/python/skills/ezdxf_worker.py`。

> **嚴格防呆設計**：樑的翻模不會像柱子一樣「隨意亂猜尺寸並自動建新型別」，因為單看平面圖線條無法得知樑深。因此必須透過文字配對（或人工指定）既有的族群型別。

---

## 1. 兩種翻模模式

大樑（Main Beams）與小樑/次樑（Secondary Beams）皆支援以下兩種模式：

### 模式 A：快速模式 (Quick Mode)
- **適用時機**：初期建置、圖說尚未有完整文字標註，或是想把某個圖層的所有樑統一設定為相同尺寸時。
- **作法**：使用者直接指定一個現有的類型名稱（例如 `50x70` 或 `G1_50x70`）。程式會將圖層中萃取出的所有樑中心線，全部套用此類型建立。

### 模式 B：名稱對應模式 (Label Mode / Mode C)
- **適用時機**：CAD 圖面上已有完整的文字標註（如 `B1`、`b4`），且 Revit 專案內已預先建立好對應名稱的族群類型（如 `B1_50 x 70`、`b4_40 x 65`）。
- **作法**：提供文字所在的圖層名稱（可分別指定 X 向與 Y 向，也可共用）。程式會利用 `ezdxf` 讀取文字位置，藉由空間距離將文字標註與附近的樑中心線配對。
- **配對邏輯 (嚴格區分大小寫)**：
  - 程式會去尋找與文字「完全相同」或「以前綴+底線/橫槓」開頭的型別。
  - 例如 CAD 文字為 `b4`：會精準對應到 `b4_40 x 65`，而**絕對不會**去抓到大樑的 `B4_50 x 70`（`StringComparison.Ordinal`）。
  - 若找不到對應的文字或型別，該線段會被**安全地略過**，不會報錯中斷。

---

## 2. 翻模標準操作流程 (SOP)

### ⛔ 強制斷點：每步取得使用者同意，不一口氣跑完。

**步驟 1 — 掃描圖層 ⛔ 斷點**
呼叫 `get_dwg_beam_layers`，回報視圖名稱、CAD 數量、推薦樑圖層（`layerDetails` 每層附 `lineCount`，與 `preview_dwg_beams` 的 `rawLineCount` 同一收集規則，可用來判斷哪一層才有線），並依序詢問：
1. 這次先處理哪個批次？（大樑 / 次樑 / 地樑）
2. 翻模模式：
   - **模式 A（快速）**：指定統一型別，全部套用，不需要文字圖層
   - **模式 B（名稱對應）**：依圖面文字自動配對 Revit 型別

**步驟 2 — 依模式收集參數**
- **模式 A**：詢問族群名稱 + 統一型別名稱 → 直接進步驟 3
- **模式 B**：詢問文字圖層（X 向、Y 向可分開，也可共用）→ 詢問族群名稱 → 進步驟 3

**步驟 3 — 放樣健檢（僅供參考，不等確認）**
呼叫 `preview_dwg_beams(layerName)`，回報偵測樑數、X / Y / 斜向各幾根、樑寬範圍，直接繼續。

**步驟 4 — 執行建樑（不可復原）**
呼叫 `create_beams_from_dwg`，傳入：
- `layerName`：樑輪廓線圖層
- `familyName`：族群名稱
- `typeName`：（模式 A 專用）
- `textLayerNameX` / `textLayerNameY`：（模式 B 專用）
- `beamRole`：`大樑` / `次樑` / `地樑`

> ⚠️ **【AI 執行防呆強制指令】**
> 呼叫 `create_beams_from_dwg` 時，即使系統 Schema 沒有定義 `beamRole` 參數，AI 也**必須強制將 `beamRole` ("大樑" / "次樑" / "地樑") 寫入 JSON 參數中傳遞**，絕不可省略！

回報 `created` / `failed` / `typesUsed` / `unmatchedLabels`。

**失敗根因判斷：**

| 現象 | 可能原因 |
|---|---|
| `unmatchedLabels` 不為空 | 族群缺對應型別，需協作補齊 |
| `failed > 0` 且 `unmatchedLabels` 為空 | Revit 端點問題（樑太短、無支撐點），手動補 |
| `labelReadStatus = no_oda` | DWG 需安裝 ODA File Converter |

**步驟 5 — 下一批次**
詢問是否繼續處理下一個批次（次樑 / 地樑）。分批原則：**大樑 → 次樑 → 地樑**。

---

## 3. 關鍵機制與歷史防呆 (Important Fixes)

### 3.1 獨立線段與雜訊過濾
`ExtractBeamCenterLines` 採用了嚴格的雙線配對邏輯：
- 必須找到兩條平行的線段（角度差異小於一定閾值）。
- 兩線間距必須在合理樑寬範圍內（10cm ~ 2.5m）。
- 兩線在縱向上必須有足夠的重疊長度（大於 30cm）。
- **獨立線段會被直接當作雜訊無視**，不會誤建樑。重疊的兩張 CAD（導致線段雙倍）也會因為配對距離的篩選，自然忽略重複的線條。

### 3.2 樑偏移與對正問題 (Y/Z Justification & Offset)
在 Revit API 建立 `FamilyInstance` 時，為避免新建立的樑繼承到專案中「上一次繪製殘留的記憶偏移值」（例如 Z 向偏移 -2.40），程式在建置後會強制重置內建參數：
```csharp
// 確保樑位在中心與頂部，且沒有偏移
var yJustParam = inst.get_Parameter(BuiltInParameter.Y_JUSTIFICATION);
if (yJustParam != null) yJustParam.Set(1); // 1 = Center (注意: 2 為 Origin)

var zJustParam = inst.get_Parameter(BuiltInParameter.Z_JUSTIFICATION);
if (zJustParam != null) zJustParam.Set(0); // 0 = Top

var zOffsetParam = inst.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE);
if (zOffsetParam != null) zOffsetParam.Set(0.0); // 強制歸零
```

### 3.3 斜樑兩波處理（2026-06-25）
`create_beams_from_dwg` 內部將樑分兩波建立，同一 Transaction：
- **第一波**：正交樑（`isX || isY`），中心點距離配對，配對成功的標籤加入 `usedLabelKeys`（HashSet）。
- **第二波**：斜樑（`!isX && !isY`），過濾已用標籤後，改用**點到線段距離**（`PointToLineDistanceMm`）配對，閾值 = 樑寬/2 + 500mm。

優點：避免轉角處標籤被正交樑誤搶、提升非正交配對精準度、兩波邏輯解耦。
`IsUsed` 狀態由 C# 維護（HashSet），Python worker 無狀態不動。

### 3.3.1 已知限制（2026-11-03，`audit_dwg_import` 實機冒煙）
建完樑後可以用 `audit_dwg_import` 回頭比對，詳見 `dwg-import-audit.md` 第 7 節。和樑有關的：
- **（已修，2026-11-03）名稱對應模式讀標籤時直接呼叫 `python`**：PATH 上的 `python` 沒裝 ezdxf 時，worker 報錯被當成「此 CAD 無此圖層」略過，最後回報 `labelReadStatus=no_worker`（「找不到 ezdxf_worker.py」），一根都不建。現在走 `MCP/Core/PythonWorker.cs`（`REVITMCP_PYTHON` → `py -3` → `python`），worker 報錯會照實回傳 `error`，讀到 0 筆回 `ok`。實圖驗證讀到 94 筆大梁標籤。
- **名稱模式需要型別先存在**：標籤讀到了，但專案內沒有以該樑號開頭的型別（例如空白樣板沒有 `GX4-5_…`）時，每根都會 failed。先載入或建立型別，或改用快速模式。
- **一側畫成兩段共線時**，只會建出其中一段的長度。
- **每條線只配對一次**：T 字接頭斷開的另一段、共用中線的第二根樑都會漏建。
- **連結旋轉時**，折線樑的兩個端蓋會被誤認成一根短樑。

### 3.4 DWG 與 ODA File Converter
因為 Python 的 `ezdxf` 原生只支援 DXF 格式，若圖紙為 DWG 格式，底層工具 (`ezdxf_worker.py`) 會自動呼叫 `ODAFileConverter.exe` 進行背景轉檔再讀取文字。因此不論 DWG 或 DWF/DXF，只要安裝了 ODA 即可無縫支援「名稱對應模式」。

### 3.5 結構用途 (beamRole) 設定的兩個歷史坑（2026-07-09）

#### 坑 1：錯誤的 API 寫法導致用途設定無效

原本程式碼以 `INSTANCE_STRUCTURAL_USAGE_PARAM` 內建參數搭配 `IsReadOnly` 判斷來設定結構用途：

```csharp
// ❌ 錯誤：Revit 新建立的樑，此參數多為唯讀，會被靜默跳過
var usageParam = inst.get_Parameter(BuiltInParameter.INSTANCE_STRUCTURAL_USAGE_PARAM);
if (usageParam != null && !usageParam.IsReadOnly)
    usageParam.Set(3); // 永遠不會執行到
```

正確作法是直接對 `FamilyInstance.StructuralUsage` 屬性賦值，使用完整命名空間避免編譯錯誤：

```csharp
// ✅ 正確：直接使用 StructuralInstanceUsage 列舉
if (beamRole == "大樑" || beamRole == "大梁")
    inst.StructuralUsage = Autodesk.Revit.DB.Structure.StructuralInstanceUsage.Girder;
else if (beamRole == "次樑" || beamRole == "次梁" || beamRole == "小梁" || beamRole == "小樑")
    inst.StructuralUsage = Autodesk.Revit.DB.Structure.StructuralInstanceUsage.Joist;
```

> **注意**：`using Autodesk.Revit.DB.Structure` 已在 `DwgBeamExecutor.cs` 頂部引入，但 `StructuralUsage`（非 `StructuralInstanceUsage`）並不存在，必須使用全名或確認引入正確。

#### 坑 2：`install-addon.ps1` 複製 DLL 的目標路徑錯誤

`RevitMCP.addin` 的 Assembly 路徑指向 `RevitMCP\RevitMCP.dll`（**子資料夾**），但舊版 `install-addon.ps1` 直接把 DLL 複製到 `Addins\2024\RevitMCP.dll`（**上層**）。

結果是：每次修改程式碼後執行部署腳本，Revit 載入的永遠是子資料夾裡的舊版 DLL，修改完全沒有生效。

**修正後（2026-07-09）**：腳本現在正確複製到 `Addins\2024\RevitMCP\RevitMCP.dll`。

### 3.6 `preview_dwg_beams` 的 `includeGeometry` 選項（提案：@sx89514（issue #150））
> 實測（2026-12-09，Revit 2025，程式產生的測試 DXF）：間距 150／200／400／2200 mm 的雙線被辨識、80／2600 mm 被拒絕；由中心線建出的牆與中心線偏差 0 mm。

`preview_dwg_beams` 預設只回傳數量與前 5 筆 `sampleBeams`，不含座標。加上選填參數 `includeGeometry: true` 後，另外回傳：

| 欄位 | 內容 | 單位／座標系 |
|---|---|---|
| `centerlines` | 全部辨識出的中心線 `{ sx, sy, ex, ey, width_mm }` | 公釐，Revit 內部座標（已套用 CAD 連結／匯入的放置變換，未套用共用座標；與 `create_wall` 的 `startX/startY/endX/endY` 同一座標系；呼叫端自行對應欄位名稱） |
| `rawLineCount` | 該圖層原始線段總數 | 個 |
| `rawLines` | 原始線段 `[x1, y1, x2, y2]` | 公釐，同上 |
| `rawLinesTruncated` | `rawLines` 是否被截斷 | boolean |

- 預設 `false`：回傳形狀與未加此參數時完全相同；工具仍為唯讀，不建立、不修改任何元素。
- 選填 `maxRawLines`（預設 5000，`0` = 不限制，負值會被拒絕）：僅限制 `rawLines` 筆數，避免大型圖層回應過大；`rawLineCount` 仍為實際總數。`centerlines` 不受此上限影響。
- 已知辨識限制（重疊長度與寬度取自程式碼；誤配與轉角短少取自提案者實測）：重疊長度須大於 300mm 才配對；寬度範圍 100 ≤ 寬 ≤ 2500mm（`DwgBeamExecutor.cs` 的範圍檢查；2026-12-08 修正前起始上限為 2000mm，2000–2500mm 的配對實際上選不到），柱外框等封閉矩形可能被誤配成「很寬的樑」；L 形／ㄈ 形多段線轉角處每段中心線會短少半個厚度，需由呼叫端補齊。
- 用於牆／女兒牆取線是呼叫端自行的延伸用法：提案者在其環境（Revit 2023）回報可行，但**維護者尚未在實機 Revit 上驗證**，使用前務必先以 `centerlines` / `rawLines` 檢查辨識結果，再交給 `create_wall`。
- Reference：牆的完整串接流程見 `domain/dwg-double-line-wall-extraction.md`。
