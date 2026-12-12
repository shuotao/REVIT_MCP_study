---
name: dwg-import-audit
description: "以 DWG 為基準稽核柱、樑、網格線翻模結果的 SOP（audit_dwg_import）。用獨立的 ezdxf 萃取器重讀連結 CAD 原檔，和 create_columns_from_dwg / create_beams_from_dwg / create_grids_from_dwg 建出的元件逐一配對，輸出 issues.csv 由人逐筆判定 verdict。含前置條件、outcome 判讀、狀態字典、門檻與翻模工具已知限制。"
metadata:
  version: "1.0"
  updated: "2026-11-03"
  references: []
  related:
    - dwg-column-import.md
    - dwg-beam-import.md
  referenced_by: []
  tags: [DWG, DXF, CAD, 翻模稽核, 差異測試, audit_dwg_import, ezdxf, issues.csv, verdict, 柱, 樑, 網格線, Revit]
---

# DWG 翻模稽核 SOP（audit_dwg_import）

翻模工具讀 CAD 建出柱、樑、網格線之後，用這支工具回頭檢查「建的東西跟圖面對不對」。

- **相關工具**：`audit_dwg_import`（唯讀，不開 Transaction）。
- **涉及核心**：`MCP/Core/DwgAuditExecutor.cs`（收集 Revit 端、啟動 worker）、`bridge/python/skills/dwg_audit_worker.py`（萃取與比對）。
- **基準是 DWG**：worker 用自己的 ezdxf 萃取器重讀原檔，**不共用**翻模工具的萃取程式。兩邊各自讀圖，結果不同的地方才是要人看的地方。
- **工具不下結論**：每一列差異都留一個空白 `verdict` 欄，由人判定是誰的錯。

---

## 1. 前置條件

| 條件 | 不滿足時的症狀 |
|---|---|
| CAD 以「連結」加入（`link_cad_to_view`），不是匯入 | 匯入的 ImportInstance 沒有原檔路徑，報錯 |
| 目前視圖是有樓層的平面圖 | 報錯，不執行 |
| 視圖內只有一支 CAD 連結，或給了 `cadId` | 多支連結時報錯並列出可選的 id |
| 本機有 Python 3 與 ezdxf：`py -3 -m pip install ezdxf` | 依序找 `REVITMCP_PYTHON` → `py -3` → `python`，用**第一個找得到的**直譯器（找不到才換下一個）；那個直譯器沒裝 ezdxf 就失敗，不會再往下試。柱、樑翻模讀標籤時也走同一套順序（`MCP/Core/PythonWorker.cs`） |
| DWG 另需 ODA File Converter；DXF 不需要 | DWG 讀不到。沒有 ODA 但有 AutoCAD 時，可以用 `accoreconsole.exe` 跑 `DXFOUT` 批次另存 DXF（AutoCAD 自己的寫檔器，圖元不變），再連結 DXF |
| `$INSUNITS=0`（圖面沒設單位）時，連結 CAD 要明確指定單位（例如 `unit=Centimeter`） | 稽核端會試 mm／cm／m 取配對最多者並在 warnings 回報，但 Revit 端的連結比例要先對 |
| `dwg_audit_worker.py` 在 DLL 同層（`revit-build-deploy.ps1` 會一併部署 `*_worker.py`） | 「找不到 dwg_audit_worker.py」 |

---

## 2. 執行流程

1. **先翻模**：照 `dwg-column-import.md`、`dwg-beam-import.md` 建柱、樑；網格線用 `create_grids_from_dwg`。
2. **跑稽核**：圖層參數和翻模時用的一致。三個構件圖層至少給一個，沒給的那類標為「未稽核」。
   ```
   audit_dwg_import(columnLayer="S-COL", beamLayer="S-BEAM", gridLayer="S-GRID",
                    gridTextLayer="S-GRID-TXT", outputDir="<資料夾>")
   ```
   - 文字圖層（`columnTextLayer` / `beamTextLayer` / `gridTextLayer`）給了才比對柱號、樑號、軸號。翻模時沒有做名稱對應（例如樑用快速模式）就別給，否則每一列都是 `type_mismatch`。
   - `outputDir` 省略時寫到 `文件\RevitMCP\dwg-audit\<時間>`。
3. **先看 `outcome`，再看逐筆**（見第 3 節）。
4. **逐列填 `verdict`**（見第 5 節），統計「工具錯」的筆數。

---

## 3. 判讀 outcome

| outcome | exit | 意思 | 下一步 |
|---|---|---|---|
| `audited` | 0 | 每一類都比對到東西，連結位置正常 | 逐列判讀 issues.csv |
| `failed: a kind compared 0 items` | 3 | 某類在 DWG 端萃取到 0 個 | 多半是圖層名打錯，看回傳的 `layersAvailable` |
| `withheld: CAD link looks misaligned` | 4 | 連結整體偏移超過 500 mm | 先把連結位置修正，逐筆差異**刻意不輸出**（`issues.csv` 只有表頭） |

**每一類都附分母** `dwg N、revit M、paired K`。看到「0 列差異」先看分母：0 列是因為全部對上，還是因為只比對了 0 個？

錯位判斷：把 Revit 端整體平移後，如果配對數明顯變多（`pairedIfShifted` 比 `pairedAsIs` 大），且偏移量超過 500 mm，就判為錯位。和位移方向平行的網格線會順著自己滑動，平移後仍然配得上，所以錯位時網格線的 paired 不會歸零，屬正常現象。

---

## 4. 狀態字典

座標 `x`、`y` 是 **Revit 模型座標**（mm，已套用連結的 transform），不是 CAD 原檔座標。

### 柱

| status | 意思 |
|---|---|
| `match` | 中心偏差 ≤ 5 mm，尺寸、方向都對 |
| `offset` | 中心偏差 5–50 mm |
| `swapped` | b、h 對調（寬深反了） |
| `size_mismatch` | 斷面尺寸差 > 6 mm |
| `rotation_mismatch` | 方向差 > 2°（方柱以 90° 為週期判斷） |
| `present_unchecked` | DWG 是非矩形（L 形等），Revit 有柱但形狀無法比對，交給人看 |
| `missing` | DWG 有、Revit 沒有。`reason`：`not_built`（矩形沒建）、`circle`（圓柱）、`non_rect`（非矩形） |
| `extra` | Revit 有、DWG 沒有（含重複建兩次） |
| `type_mismatch` | 給了柱號圖層才會出現：柱號和型別名對不上 |

### 樑

| status | 意思 |
|---|---|
| `match` / `offset` | 兩端點偏差 ≤ 5 mm／5–50 mm |
| `size_mismatch` | 樑寬不符 |
| `break_diff` | 同一條樑，但斷點不同（長度或端點差很多，重疊比例 ≥ 0.5） |
| `missing` / `extra` | 同柱 |
| `single_line` | DWG 圖層上一條沒有配對的單線（≥ 1 m），翻模工具設計上就會略過 |

### 網格線

| status | 意思 |
|---|---|
| `match` / `offset` | 同柱 |
| `name_mismatch` | 軸號泡泡的文字和 Grid 名稱不同 |
| `name_unknown` | DWG 這條線沒有泡泡、或泡泡是空的，無從比對名稱 |
| `angle_mismatch` | 兩端都在容許範圍內，但軸向差 > 0.1° |
| `missing` / `extra` | 同柱 |

---

## 5. 門檻（`dwg_audit_worker.py` 開頭的常數）

| 常數 | 值 | 用途 |
|---|---|---|
| `TOL` | 50 mm | 配對半徑 |
| `EXACT` | 5 mm | match 與 offset 的分界 |
| `SIZE_TOL` | 6 mm | 斷面尺寸容許差（翻模工具以 5 mm 取整） |
| `ANG_TOL` | 2° | 柱方向容許差 |
| `MISALIGN` | 500 mm | 錯位門檻 |
| `JOIN_TOL` | 1 mm | 共線段合併；共用中線的平手判斷 |

**邊界提醒**：偏差剛好落在 5 mm 附近時，柱（中心點）和樑（端點取最大值）可能一個判 match、一個判 offset。實機測試時連結移了 4.95 mm 就出現過這種情況，屬正常現象，不是 bug。

---

## 6. verdict 怎麼填

| verdict | 什麼時候用 |
|---|---|
| `工具錯` | 翻模工具建錯、漏建或多建（對照第 7 節） |
| `圖面錯` | DWG 本身畫錯（例如柱號重複、圖層放錯） |
| `稽核誤報` | 兩邊其實一致，是稽核判錯 → 回報，並附 DXF handle 與 ElementId |
| `可接受` | 有差異，但建模上是對的（例如樑端延伸到交叉樑中心線） |

---

## 7. 翻模工具已知限制（實機冒煙測試，2026-11-03）

拿合成 DXF 跑三支翻模工具，再用本工具稽核，逐列歸因後找到下列問題。稽核看到對應的 status 時，verdict 多半是「工具錯」。

| # | 工具 | 現象 | 稽核看到的 |
|---|---|---|---|
| 1 | `create_columns_from_dwg` | **已修（2026-11-03）**：原本讀柱號時直接呼叫 `python`，PATH 上的 `python` 沒有 ezdxf 就讀不到柱號；現在走 `PythonWorker`（`REVITMCP_PYTHON` → `py -3` → `python`） | 修正前：給了 `columnTextLayer` 時每根都是 `type_mismatch` |
| 2 | `create_beams_from_dwg` | **已修（2026-11-03）**：同樣的 `python` 問題，加上 worker 報錯被當成「此 CAD 無此圖層」略過、讀到 0 筆標籤被報成 `no_worker`。現在報錯照實回傳，0 筆回 `ok`、筆數 0 | 修正前：名稱模式一根都建不出來，樑全部 `missing` |
| 3 | 柱 | L 形等非矩形柱以外框建成方柱 | `present_unchecked` |
| 4 | 柱 | 不封閉的折線被當成柱 | `extra`（尺寸怪、帶旋轉） |
| 5 | 樑 | 一側畫成兩段共線時，只建出一半長 | `break_diff`（約差一半）；剛好在重疊比例邊界時變成 `missing` 加 `extra` |
| 6 | 樑 | 每條線只配對一次：T 字接頭斷開的另一段、共用中線的第二根樑會漏建 | `missing` |
| 7 | 網格線 | 自動命名只照順序編，不讀軸號泡泡 | `name_mismatch` 成串出現 |
| 8 | 柱 | 連結旋轉時，倒角柱和用 LINE 圍成的柱會遺失旋轉角 | `rotation_mismatch` |
| 9 | 樑 | 連結旋轉時，折線樑的兩個端蓋被當成一根短樑 | `extra`（長度約等於樑寬） |

另外，樑端被延伸到交叉樑中心線（DWG 畫到樑面）時，會出現 `break_diff`，差距約半個樑寬。建模上通常可以接受。

**實圖驗收（2026-11-03，一份實際案例的 1F 結構平面）**：柱 35/35 match；大梁 67 根配對 66、小梁 33/33。96 列差異由使用者定案：可接受 93（89 列是快速模式整批用一個型別造成的寬度差、4 列是斜向大梁端點延伸 200 mm）、工具錯 2（同一支 11 m 大梁：DWG 由三段線組成，工具只建出 600 mm，第 5、6 項在實圖重現）、待判 1（小梁圖層一條 5.4 m 單線）。名稱對應模式在空白樣板一根都建不出來，因為沒有 C1、GX4-5 這類型別名稱，需要先載入或建立對應型別。

---

## 8. 稽核本身的限制

- **樑圖層上畫了中心線**：中心線在幾何上和「兩根相鄰樑共用的中線」一樣，會把一根樑切成兩根。要區分得讀線型，目前還沒做。
- **只比對平面位置與斷面**：不比對樑深、柱高、樓層約束。
- **圓柱**：DWG 端認得出圓，但翻模工具不建圓柱；Revit 若有手動建的圓柱，會判 `present_unchecked`。
- **規則寫死在 worker 開頭的常數裡**：要調門檻就改常數，並跑 `tests/python/test_dwg_audit_worker.py` 和 `tests/python/mutate_dwg_audit.py`。
