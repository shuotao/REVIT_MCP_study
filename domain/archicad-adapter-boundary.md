---
name: archicad-adapter-boundary
description: "Archicad MCP 轉譯邊界與限制：Revit 預設不變、Archicad opt-in 的架構原則，以及因 API／wrapper 能力落差而必須降級或改道的功能清單。當使用者要把既有 Skill 套到 Archicad、或要判斷某個能力在 Archicad 是否可行時參考。"
metadata:
  version: "1.2"
  updated: "2026-12-20"
  created: "2026-09-08"
  references:
    - "https://github.com/shuotao/REVIT_MCP_study/issues/98"
    - "https://github.com/SzamosiMate/tapir-archicad-MCP/issues/24"
    - "https://github.com/SzamosiMate/tapir-archicad-MCP/blob/v0.7.3/pyproject.toml"
    - "https://github.com/SzamosiMate/tapir-archicad-MCP/blob/v0.8.0/pyproject.toml"
    - "https://github.com/SzamosiMate/tapir-archicad-MCP/blob/v0.7.3/docs/setup-and-configuration.md"
    - "https://github.com/SzamosiMate/tapir-archicad-MCP/blob/v0.8.0/docs/setup-and-configuration.md"
    - "https://pypi.org/simple/tapir-archicad-mcp/"
    - "https://github.com/ENZYME-APD/tapir-archicad-automation/releases/tag/3.0.0"
  related:
    - archicad-terminology-map.md
    - archicad-portability-matrix.md
    - tool-capability-boundary.md
    - bim-data-provenance.md
    - bim-data-sync.md
    - archicad-runtime-contract.md
  referenced_by: []  # 尚未被任何 SKILL.md 引用；接線待 archicad-skill-adapter 更新
  contributors:
    - "Archwiz-boss"
  tags: [archicad, boundary, capability-gap, adapter, 轉譯邊界]
---

# Archicad Adapter Boundary（轉譯邊界與限制）

## 本檔定位

本檔是**中文決策依據**：判斷某個 Revit 側能力在 Archicad 該不該做、要不要降級、走哪條路。

**權威正本另有其檔，本檔不取代它們**：

| 內容 | 正本 |
|---|---|
| 逐一指令的實測行為、回傳形狀、版本差異 | `.claude/skills/archicad-skill-adapter/references/archicad-runtime-facts.md` |
| Wave 2 各 Skill 的轉譯規劃與驗收條件 | `docs/integrations/archicad-skill-translation-wave2.md` |
| 名詞對照與單位合約（英文完整版） | `.claude/skills/archicad-skill-adapter/references/revit-archicad-terminology.md` |

本檔與上列任一檔衝突時，**以上列正本為準**，並回報差異。

## 2026-09-08 歷史實測基準

本檔的能力判斷來自下列環境的實機測試。換版本必須重測。**各節的證據日期不同**，沿用先前觀察的部分已於該節標明。

| 項目 | 值 |
|---|---|
| Wrapper | `tapir-archicad-mcp` `0.5.3` |
| Archicad | 28 |
| Tapir Add-On | 1.5.8 |
| 測試日期 | 2026-09-08 |
| 測試專案 | 單機專案，計算單位 Meter／2 位小數／DecimalDegree |

<a id="tapir-current-version-and-usage"></a>

## 2026-12-20 Tapir 版號與使用狀態

下表是文件更新日查核到的發行狀態，不是本 repo 的安裝或實機驗證，也不改變上節的歷史結果。

| 項目 | 狀態與可用範圍 |
|---|---|
| Tapir Add-On | [3.0.0](https://github.com/ENZYME-APD/tapir-archicad-automation/releases/tag/3.0.0) 已發布，日期為 2026-12-14。 |
| MCP wrapper 已發布版 | [PyPI 0.7.3](https://pypi.org/project/tapir-archicad-mcp/0.7.3/) 已發布。其 [PyPI simple index](https://pypi.org/simple/tapir-archicad-mcp/) 於查核日仍以 0.7.3 為最新。範例啟動方式為 `uvx --from tapir-archicad-mcp==0.7.3 archicad-server`。此為上游範例，未在本 repo 測試。其 tagged 設定目標是 Add-On 2.2.0 與 `multiconn-archicad==0.11.1`。 |
| GitHub v0.8.0 | [v0.8.0 tag](https://github.com/SzamosiMate/tapir-archicad-MCP/releases/tag/v0.8.0) 已存在，日期為 2026-12-16 UTC，目標為 Add-On 3.0.0 與 `multiconn-archicad==0.11.2`。其 853 個 offline commands 不是 MCP tools，也不保證 live backend 能力。發行流程標示為 publishing blocked，PyPI 尚無 0.8.0。因此不可提供 `uvx` 的 0.8.0 安裝指令，也不可承諾 0.7.3 與 Add-On 3.0.0 相容。 |
| 共通 runtime | [0.7.3 設定](https://github.com/SzamosiMate/tapir-archicad-MCP/blob/v0.7.3/pyproject.toml) 與 [v0.8.0 設定](https://github.com/SzamosiMate/tapir-archicad-MCP/blob/v0.8.0/pyproject.toml) 都宣告 Python `>=3.12,<3.15`、`mcp>=2,<3`，entry point 為 `archicad-server`。 |

本 repo 預設仍是 Revit-only。Tapir 是使用者另行選用的外部 backend。ArchwizPF Lite 或完整 APX 是獨立實作，不能由任何 Tapir 版號或指令推論能力。設定、識別與停損依 [Runtime Contract](archicad-runtime-contract.md)。資料來源與寫入結果的證據欄位依 [BIM 資料可信度與溯源](bim-data-provenance.md)，跨系統同步前後的確認要求依 [BIM 資料同步](bim-data-sync.md)。

## 1. 架構原則（Revit-first, Archicad opt-in）

- **隔離執行**：Revit MCP 與 Archicad MCP 的 backend 完全獨立。git 內的 `.mcp.json` 與 `.vscode/mcp.json` 維持 Revit-only，Archicad 由使用者主動加入；停用只需移除 `archicad-mcp` 項。
- **識別碼不共用**：禁止將 Revit `ElementId` 與 Archicad `GUID` 互相傳遞、比較或混入同一 payload。不同 Archicad instance port 的資料同樣不可混用。
- **不改 Revit 側**：不修改 Revit MCP 原始碼、Add-in、port `8964`、build 或部署腳本。

## 2. 執行前提與版本化使用方式

### 2026-09-08 歷史行為

這三項是 2026-09-08、wrapper 0.5.3 的實測，會造成「看起來像能力不存在」的假象，不能當成目前版本的設定指令：

1. **wrapper 啟動需要 pin `mcp<2`。** `uvx --from tapir-archicad-mcp==0.5.3 archicad-server` 在目前的依賴解析下會抓到 `mcp` 2.x，而 `0.5.3` 仍 import v1 的 `mcp.server.fastmcp`，server 直接以 `ModuleNotFoundError` 結束。可行的啟動參數需加 `--with "mcp<2"`。
2. **同一個 MCP session 內必須先呼叫 `discovery_list_active_archicads`。** 未先呼叫時，即使 port 正確，`archicad_call_tool` 也會回 `Port <n> is not an active Archicad connection`。discovery 不只是取得 port，它同時建立這個 session 的連線註冊。
3. **參數要包在 `params` 裡。** `0.5.3` 的 `archicad_call_tool` arguments 形狀是 `{port, params:{…}, page_token?}`。把指令參數平放在 arguments 頂層，會被 pydantic 以 `extra_forbidden` 連同 `port` 一起拒絕，錯誤訊息指向 `port`，容易誤判成 port 有問題。

### 2026-12-20 受控 discovery 與唯讀重測

新 run 先確認所選 backend 與實際版本，並依當版 [0.7.3 setup 文件](https://github.com/SzamosiMate/tapir-archicad-MCP/blob/v0.7.3/docs/setup-and-configuration.md) 或 [v0.8.0 setup 文件](https://github.com/SzamosiMate/tapir-archicad-MCP/blob/v0.8.0/docs/setup-and-configuration.md) 與 schema 執行。以下是唯讀重測清單，不是假定固定 payload。舊有 0.4.3 pin 與 `archicad_discover_tools` 名稱是 legacy 記錄，不能拿來設定新 run。

1. 用 `discovery_list_active_archicads` 取得 active 或 unavailable 狀態、port 與版本 warning。選定 port 和專案後，專案或連線改變時再次確認。
2. 用 `archicad_list_commands` 依 keyword 或 group 列出候選，再以 `archicad_get_command_schema(command_name)` 取得當版欄位。v0.7.3 的 command search 是 offline。v0.8.0 的 fresh chain 未帶 port 時也回 offline discovery。一般 follow-up 可由 `query_id` 繼承 chain 上最後一個 port，但只要 group 明確包含 `menu`，不論單獨、混合或 follow-up 都必須顯式傳入 port，才能列入 Add-On 3.0.0 以上的 live menu。列出 menu 不會執行 menu action。細節依 [command discovery 文件](https://github.com/SzamosiMate/tapir-archicad-MCP/blob/v0.8.0/docs/command-discovery.md)。
3. `archicad_call_tool(name, arguments)` 一律傳入已確認的 port。`params` 只在當版 schema 要求時傳入。回傳 `next_page_token` 時，把它放回同一次呼叫的 arguments 作為 `page_token`，不能拿 `query_id` 代替分頁。
4. 回傳 `jobHandle` 或 `running` 時，以 `archicad_get_job(job_handle)` 追蹤，遺失 handle 才查近期 job。用戶端逾時或取消不等於後端已取消，部分結果要獨立記錄。
5. 只讀重測應記錄 wrapper 與 Add-On 版號、port、專案識別、命令與 schema、頁數，以及 token 類型、是否存在和頁序。原始 `query_id`、`page_token` 與 job handle 只供目前 chain 使用，不寫入報告。若需關聯，保存遮罩或雜湊值。對 issue #24 路徑先做最小讀取測試，不把舊故障或已修復當成既成事實。

寫入需要明確授權、逐目標 read-back 和 [同步 SOP](bim-data-sync.md) 的未知結果處理。曖昧寫入不得自動重試。

## 3. 能力落差與降級策略

### A. 圖面視覺覆寫（Graphic Overrides）

> 證據日期：schema 於 **2026-09-08** 重讀確認（欄位與必填組合如下）；下方的單位風險由同日的
> property 實測直接支持。

- **限制**：Revit 可對特定視圖永久覆寫元件顏色；Archicad MCP 目前只提供暫時性的 `elements_highlight_elements`。
- **邊界**：降級為「暫時高亮」。不宣稱能寫入圖層或存進特定 View。
- **視覺副作用比「高亮」兩個字大得多。** schema 有一個 `wireframe3D` 選項，開啟後**會把 3D 視窗裡所有未被高亮的元素切換成線框**（另有 `nonHighlightedColor` 可改非高亮元素的顏色）。使用者看到的是「整個模型變線框，只剩一個元件有顏色」——那是一次 highlight 呼叫的結果，不是兩件事，也不是模型損壞。
- **這不是 Archicad 的顯示設定，UI 裡關不掉。** 它是 Tapir 疊加的臨時狀態；3D Styles 與 Model View Options 都沒有對應開關，實測 Model View Options 本身也不會被改動。使用者在自己的軟體裡找不到地方關，是預期行為。
- **清除路徑**：內建於同一支指令 —— `elements` 與 `highlightedColors` **兩者皆為必填**，各傳一個空陣列即清除所有既有 highlight，線框同時恢復。因此「可清除」這項前置條件**讀 schema 即可確認**，不需要真的先染色再測試清除。
- **對使用者的義務**：任何會下 highlight 的流程，必須在同一次互動中一併告知如何清除，或在流程結束時自動清除。否則使用者會面對一個在自己軟體裡找不到開關的狀態。
- **附帶風險**：若以 property 值作為分組上色的鍵，該值是依專案計算單位格式化的字串（見 [archicad-terminology-map.md](archicad-terminology-map.md)），兩個實際不同的數值可能格式化後相同而被併成同一組。

### B. 碰撞檢查（Clash Detection）

> 證據日期：本節全部沿用 **2026-08-19** 的觀察，**2026-09-08 未重測**。

- **限制**：`elements_get_collisions` 只回傳 GUID 對與布林結果，無法提供穿透深度、截面積或精確出入口座標。
- **`settings` 的正確用法**：可以整個省略（預設 null）；但**一旦給定，`volumeTolerance`、`performSurfaceCheck`、`surfaceTolerance` 三者皆為必填**（預設值 `0.001` / `false` / `0.001`）。給一半會被拒絕。
- **邊界**：降級為「縮限版」——只產出 GUID 對撞報告，不對外提供推測的穿透深度與體積估算。
- **Hotlink 排除（有反面證據）**：`project_get_hotlinks` 只回傳 `location` 字串陣列，沒有模組名稱、沒有 GUID ownership，無法判斷哪個元素屬於哪個 hotlink。因此第一版碰撞檢查**不包含** Hotlink 元素。附帶提醒：專案若含 hotlink 節點，任何元素計數都必須聲明是否包含 hotlink 內容。

### C. 牆面方向與內外側判定（Wall Orientation）

**這一項不是能力缺口，是路線選擇。** 早期判斷「Archicad 缺少 Revit `Wall.Flipped` 等價值，只能降級為人工檢查」的前提已不成立。

對應的 Revit 側方法見 [wall-check.md](wall-check.md)，其判斷邏輯之一是「房間檢測：Exterior 側不應該有房間」。Archicad 有兩條原生路線可以回答同一個問題：

| 路線 | 指令 | 語意 | 實測結論 |
|---|---|---|---|
| **關係路線（建議）** | `elements_get_relations_of_elements` 對 Zone | `zoneRelations.wallParts` 回 `{elementId, roomEdgeIndex, begDistance, endDistance}`，即「哪一段牆構成這個 Zone 的第幾條邊」 | **可用且可規模化**，一次可帶 50 個 Zone |
| 邊界路線 | `elements_get_zone_boundaries` | 直接回 `isExternal`、`neighbouringZoneElementId`、幾何層 `area`、`polygonOutline` | 語意更直接，但**不可靠，不要當主路線**（見下） |

**關係路線的實測結果**（測試樓層：105 個 Zone、280 面牆）：

- 105 個 Zone **全數**回傳 `wallParts`，0 個空關係。
- 建立 wall → Zone 反向索引後：**196 面牆被 2 個以上 Zone 界定（內牆候選）、69 面牆只被 1 個 Zone 界定（外牆候選）、15 面牆不被任何 Zone 界定（無判定）**，覆蓋率 **94.6%**。
- `wallParts` 引用到的牆，**0 筆**落在該樓層之外。

**邊界路線為何不可當主路線**：`elements_get_zone_boundaries` 是單 Zone 呼叫且回傳完整 3D 多邊形。實測中它**只有首次呼叫成功**，之後對**同一個 GUID** 的重複呼叫持續逾時（60 秒以上，三次嘗試皆然）。整層逐一呼叫在本專案規模下無法完成。

**邊界規則**：

- 判定結果一律標為**候選**，不自動宣稱 correct／incorrect，也不自動翻轉任何牆。
- 「無 Zone 界定」必須與「確實無邊界」分開回報，不可省略、不可當成外牆。
- 空的 relations 結構同樣要與「有結構但無 wallParts」分開回報。

**2026-09-08 的 `GetDetailsOfElements` 歷史觀察**：wrapper 0.5.3 實測回 522 個 validation error。當時上游 [tapir-archicad-MCP#24](https://github.com/SzamosiMate/tapir-archicad-MCP/issues/24) 仍未關閉。`flipped` 已被 0.5.3 接受，仍被拒的是 `referenceLineLocation`、`profileType`、`slantAlpha`／`slantBeta`、`topOffset`、`visibility`、`zoneRel` 等 14 個欄位。這是當時 wrapper 回應模型過期的證據，不是 Archicad API 缺口的普遍結論。維護者在 [issue 註記](https://github.com/SzamosiMate/tapir-archicad-MCP/issues/24#issuecomment-5640476266) 提及 PR #39 已改變 response validation，這不證明此處的舊缺陷仍存在或已解決。使用目前版本前須依前節做最小唯讀重測。

### D. 分頁與大量列舉

- 實測在 `0.5.3` 上，未加 filter 的全量 `Wall` 列舉 **7376 個 GUID／74 頁／0.6 秒**完整走完，未出現 session 逾時。早期在 `0.4.3` 觀察到的「約 1600 個 GUID 後 `Pagination session expired`」在此版本未重現。
- 但**分頁未走完就下結論，是本轉譯層最容易犯的錯**。實測中 `properties_get_all_properties` 首頁只回 100 筆，據此會誤判「專案裡沒有面積屬性」；走完分頁實際有 **1766 筆／18 頁**。
- **規則**：任何「查不到 ⇒ 能力不存在」的結論，必須先證明分頁已走完。

### E. 模型寫入（兩道強制關卡）

Archicad 的 property 寫入有一個會讓人誤判成功的失敗模式，**任何寫入流程都必須加上這兩道關卡**。

**關卡一：寫入前確認目標可編輯。**

`propertyIsEditable` 描述的是**屬性本身**，不是「這個元素現在能不能寫」。元素層級的判準是
`elements_get_elements_by_type` 的 `IsEditable` filter。實測一個鎖定的樓層：

| 查詢 | 結果 |
|---|---|
| `Zone` + `["OnActualFloor"]` | 105 |
| `Zone` + `["OnActualFloor", "IsEditable"]` | **0** |
| `Zone` + `["IsVisibleByLayer", "OnActualFloor"]` | 105 |

該層完全可見、可讀，但一個元素都寫不進去。filter 之間是 AND，`IsEditable` 是唯一能預測寫入會不會生效的那一個。**掉出過濾的元素列為 skipped 回報，不要硬寫。**

**關卡二：逐筆檢查 `executionResults`，並且一定要 read-back。**

`properties_set_property_values_of_elements` 把失敗放在 per-element 的 `executionResults` 裡，**工具層不會回報錯誤**：

```json
{"executionResults": [
  {"success": false, "error": {"code": -2130312909, "message": "Failed to set property value for element"}}
]}
```

實測：對鎖定樓層的 105 個 Zone 重新編號，回報「五個批次全部成功、耗時 1.1 秒」，實際一個都沒改。只檢查工具層結果的呼叫端會直接宣稱成功。

**確認可編輯後，寫入路徑本身是可靠且可逆的**：42 個 Zone 的編號寫入 `executionResults` ok=42／failed=0，read-back `success=42／unchanged=0`；單筆寫入後改回原值也同樣成功。

**其他寫入注意事項**：

- **2026-09-08 的 command inventory 未見 `elements_modify_zones`。** 當時 Wall／Column／Beam／Door／Object 等有對應的 `elements_modify_*`。後續版本須以 discovery 和 schema 重查，不可假設 Zone 有或沒有幾何 modify 指令。若當版未找到受支援的修改指令，改採唯讀或人工流程，不以 Property 路徑冒充幾何修改。
- **原子性未知。** 無法假設批次寫入具備交易或 rollback 保證，使用最小可驗證批次，並在寫入前就向使用者聲明這個限制。
- **同名屬性可能互為鏡像。** `區域/區域號碼` 與 `ID和類別/區域號碼` 指向同一份底層資料（寫入前 105/105 相同、寫入後 42/42 相同）。寫任一個看似等價，但要用讀取確認鏡像關係，不要假設。

## 4. 穩定性與收手條件

連續大量請求之後，實測出現過 Tapir Add-On 停止回應：`discovery_list_active_archicads` 退化為空陣列 `[]`，而 port 仍在監聽、Archicad 行程仍存活。**空陣列與「Add-On 未載入」「沒有 Archicad 在跑」三種情況無法從回應區分。**

- 觀察到的觸發條件：短時間內大量列舉與關係查詢（本次累計約 7000 筆 GUID 列舉、1766 筆屬性定義、105 個 Zone 的關係查詢）。
- 觀察到的恢復方式：終止殘留的 `archicad-server` 行程、釋放對該 port 的既有連線，等待數分鐘後 discovery 自行恢復正常。
- **收手條件**：discovery 回空陣列時，**停止**並回報「無法確認 instance 狀態」，不要重試性地連續打；也不要把它記為某個指令的能力缺口。

## 5. 通用停止條件

出現下列任一情況，停止並回報能力缺口，不猜測 API：

- discovery 找不到涵蓋該 Domain 步驟的指令，且分頁已走完；
- 只有近似對照存在，而使用者意圖會改變結果；
- 指令 schema 缺少必要欄位或單位；
- 寫入結果無法以同一 backend read-back 驗證；
- 選定的 instance 變更或不可用；
- 識別碼來自 Revit，或來自另一個 Archicad port。
