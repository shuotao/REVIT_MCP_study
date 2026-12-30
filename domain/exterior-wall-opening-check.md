---
name: exterior-wall-opening-check
description: "外牆開口檢討工作流程：依據台灣建築技術規則第 45 條（鄰地距離）與第 110 條（防火間隔）進行外牆開口法規合規驗證。當使用者提到外牆開口、鄰地距離、防火間隔、第 45 條、第 110 條、境界線、opening 時觸發。"
metadata:
  version: "1.0"
  updated: "2026-04-05"
  created: "2026-01-19"
  contributors:
    - "Admin"
    - "DAVID\\david"
    - "David"
    - "shuotao"
  references: []  # TODO: 月小聚補法規條號或外部依據
  related: []  # TODO: 月小聚補相關 domain（檔名）
  referenced_by:
    - fire-safety-check
  tags: [外牆開口, 鄰地距離, 防火間隔, 第45條, 第110條, 境界線, opening]
---

# 外牆開口檢討工作流程

> 依據台灣建築技術規則第45條、第110條進行外牆開口法規檢討

---

##  法規依據

### 第45條：外牆開口與鄰地距離限制

| 情境 | 限制條件 | 例外規定 |
|:-----|:---------|:---------|
| **緊鄰鄰地** | 不得向鄰地方向開設門窗、開口及陽臺 | 外牆或陽臺外緣距境界線水平距離 ≥ 1.0m<br>或以不能透視之固定玻璃磚砌築 |
| **同一基地內各幢建築物間或同一幢內相對部分** | 相對開口水平淨距離 ≥ 2.0m | 僅一面開設時 ≥ 1.0m<br>或以不透視固定玻璃磚砌築 |
| **門窗開啟** | 不得妨礙公共交通 | - |
| **排氣口距離** | 向鄰地、鄰幢或同幢內相對部分裝設廢氣排出口，距境界線或相對水平淨距離 ≥ 2.0m | —（§45 第4款） |
| **窗臺高度（H-2/D-3/F-3 用途）** | 開啟式窗戶窗臺高度 ≥ 1.1m（10 樓以上 ≥ 1.2m） | 鄰接露臺、陽臺、室外走廊、室外樓梯、室內天井，或設有符合第 38 條之欄杆、依第 108 條設置之緊急進口（§45 第5款） |

### 第110條：防火間隔

**主要規定**：

#### 基地境界線退縮規定

| 退縮距離 | 外牆防火時效 | 開口防火設備 |
|:---------|:-------------|:-------------|
| **< 1.5m** | 1小時以上 | 同等以上防火時效之防火門或固定式防火窗等 |
| **≥ 1.5m，< 3.0m** | 半小時以上 | 同等以上防火時效之防火門窗等（有例外，見下） |
| **≥ 3.0m** | 半小時以上（第79-4條） | 第110條無要求 |

基地鄰接寬度 6m 以上道路或深度 6m 以上永久性空地之側，不適用第110條的退縮規定（外牆仍依第79-4條半小時以上）。6m 是道路寬度或空地深度，不是退縮距離。

#### 同一基地內兩幢建築物間防火間隔

| 防火間隔 | 外牆防火時效 | 開口防火設備 |
|:---------|:-------------|:-------------|
| **< 3.0m** | 1小時以上 | 同等以上防火時效之防火門或固定式防火窗等 |
| **≥ 3.0m，< 6.0m** | 半小時以上 | 同等以上防火時效之防火門窗等（有例外，見下） |
| **≥ 6.0m** | 半小時以上（第79-4條） | 第110條無要求 |

#### 避難用通路（第5款）

臨接第90條出入口避難用通路之外牆開口，應具有 1 小時以上防火時效及半小時以上阻熱性。

#### 例外規定（只適用第2、4款：該款對外牆開口的防火設備要求免除，外牆時效不免）

**條件**（需同時滿足）：
1. 同一居室開口面積 ≤ 3.0 m²
2. 該居室以具半小時防火時效之牆壁（不包括裝設於該牆壁上之門窗）與樓板區劃分隔

**注意事項**：
- 防火間隔目的為阻隔火勢蔓延，非供平時通行
- 防火構造建築適用（鄰接≥6m道路或永久空地之側除外）
- 防火門窗應包含門窗扇、樘、五金、玻璃等完整組件

---

##  檢討項目

### 優先級分類

| 優先級 | 檢討項目 | 法規依據 |
|:------:|:---------|:---------|
| 🔴 **P1** | 緊鄰鄰地開口距離 | 第45條 |
| 🔴 **P1** | 同一基地建築物間距 | 第45條 |
| 🔴 **P1** | 基地境界線防火間隔 | 第110條 |
| 🔴 **P1** | 同基地建築間防火間隔 | 第110條 |
| 🟠 **P2** | 開口防火設備檢查 | 第110條 |
| 🟠 **P2** | 居室開口面積計算 | 第110條例外 |
| 🟠 **P2** | 排氣口鄰地距離 ≥ 2m | 第45條第4款 |
| 🟠 **P2** | 窗臺高度（H-2/D-3/F-3） | 第45條第5款 |

---

##  檢討流程

### 階段 1：識別外牆與開口

#### 1.1 識別外牆
```yaml
目標: 找出所有面向基地邊界或鄰棟建築的外牆
Revit_API:
  - FilteredElementCollector: Wall
  - Location.Curve: 取得牆壁中心線
  - BoundingBox: 取得牆壁範圍
篩選條件:
  - Function == "Exterior" OR 位於基地邊界
  - IsStructural == true (視需求)
```

#### 1.2 識別開口
```yaml
目標: 找出外牆上的所有門窗開口
Revit_API:
  - FamilyInstance: Window 類別
  - FamilyInstance: Door 類別
  - Opening: 牆壁內建開口
  - HostId: 確認開口所屬牆壁
取得資訊:
  - 開口位置 (XYZ)
  - 開口尺寸 (Width, Height)
  - 開口面積
  - 開口朝向 (Normal Vector)
```

---

### 階段 2：計算鄰地/鄰棟距離

#### 2.1 定義基地邊界
```yaml
方法_A: 使用 Property Line
  Revit_API:
    - Site.Location.Curves
    - PropertyLine 元素
    
方法_B: 使用專案參數
  讀取: "基地範圍" 參數
  格式: Polyline 或 CurveArray
  
方法_C: 手動指定
  輸入: 基地邊界座標
```

#### 2.2 計算最短距離
```yaml
演算法:
  1. 取得開口中心點 P_opening
  2. 取得基地邊界線集合 L_boundary[]
  3. 計算 min(distance(P_opening, L_i)) for all L_i
注意: 第45條第2款量的是「外牆或陽臺外緣」到境界線的水平距離，不是開口中心
  
Revit_API:
  - Line.Distance(XYZ point)
  - XYZ.DistanceTo()
  
單位: 公尺 (m)
```

#### 2.3 計算鄰棟距離
```yaml
目標: 計算同一基地內其他建築物的距離
演算法:
  1. 識別同一基地內所有建築物外牆
  2. 第110條只算另一幢（與該段外牆相對者）；第45條第3款另含同一幢內相對部分
  3. 計算開口到其他建築物外牆的最短距離
  
考量:
  - 相對開口 (兩面都有開口)
  - 單面開口 (僅一側有開口)
```

---

### 階段 3：法規判定

#### 3.1 第45條判定邏輯

```mermaid
graph TD
    A["每一個門窗、開口、陽臺"] --> B{"緊接鄰地的外牆，<br/>且向鄰地方向？"}
    B -->|是| B1{"外牆或陽臺外緣距境界線<br/>水平距離 ≥ 1.0m，<br/>或以不能透視固定玻璃磚砌築？"}
    B1 -->|否| X["不符合第 2 款"]
    B1 -->|是| C{"與同基地他幢相對，<br/>或屬同幢內相對部分？"}
    B -->|否| C
    C -->|否| U["第 2、3 款沒有不符<br/>另查第 1 款（門窗開啟）<br/>與第 5 款（開啟式窗戶窗臺）"]
    C -->|是| C0{"以不透視固定玻璃磚砌築？"}
    C0 -->|是| U
    C0 -->|否| C1{"相對的兩面都開設？"}
    C1 -->|是| C2{"相對水平淨距離 ≥ 2.0m？"}
    C1 -->|否| C3{"相對水平淨距離 ≥ 1.0m？"}
    C2 -->|否| Y["不符合第 3 款"]
    C3 -->|否| Y
    C2 -->|是| U
    C3 -->|是| U
    E["每一個廢氣排出口"] --> F{"向鄰地、鄰幢，<br/>或同幢內相對部分？"}
    F -->|否| N4["第 4 款沒有要求"]
    F -->|是| H{"每個所向對象：<br/>距境界線或相對水平淨距離<br/>都 ≥ 2.0m？"}
    H -->|否| Z["不符合第 4 款"]
    H -->|是| OK["第 4 款通過"]
```

第5款另查：H-2、D-3、F-3 組開啟式窗戶，窗臺 ≥ 1.10m（十層以上 ≥ 1.20m）；鄰接露臺、陽臺、室外走廊、室外樓梯、室內天井，或設有符合第38條之欄杆、依第108條設置之緊急進口者除外。

#### 3.2 第110條判定邏輯

```mermaid
graph TD
    A["每一段外牆與它的開口<br/>跨多個居室時逐室看"] --> P{"防火構造<br/>建築物？"}
    P -->|否| N["改查第 110-1 條（間隔）<br/>與第 84-1 條（外牆、開口）"]
    P --->|是| B0["下面三項都要查<br/>外牆至少 0.5hr（第 79-4 條）<br/>承重外牆另看第 70 條<br/>區劃牆、樓板交接處另看第 79、79-3 條"]
    B0 -->|"① 基地境界線"| Q{"基地此側鄰接寬 6m 以上道路<br/>或深 6m 以上永久性空地？"}
    B0 -->|"② 同基地另一幢（與此段相對）"| D{"兩幢間<br/>防火間隔 D"}
    B0 -->|"③ 避難用通路"| E{"開口臨接第 90 條<br/>出入口的避難用通路？"}
    Q -->|否| C{"對境界線<br/>防火間隔 d"}
    Q -->|是| Z1["① 沒有額外要求"]
    C -->|"d ＜ 1.5m（第 1 款）"| F["外牆 1hr 以上<br/>開口：1hr 以上防火門或<br/>固定式防火窗等"]
    D -->|"D ＜ 3m（第 3 款）"| F3["外牆 1hr 以上<br/>開口：1hr 以上防火門或<br/>固定式防火窗等"]
    C -->|"1.5m ≤ d ＜ 3m（第 2 款）"| K{"是居室，同一居室開口 3㎡ 以下，<br/>且以 0.5hr 牆壁（牆上門窗除外）<br/>與樓板區劃？"}
    D -->|"3m ≤ D ＜ 6m（第 4 款）"| K
    C -->|"d ≥ 3m"| Z1
    D -->|"D ≥ 6m 或沒有相對的另一幢"| Z2["② 沒有額外要求"]
    K -->|是| G1["外牆 0.5hr 以上<br/>本款開口免防火設備"]
    K -->|否| G2["外牆 0.5hr 以上<br/>開口：0.5hr 以上防火門窗等"]
    E -->|"是（第 5 款）"| H["開口 1hr 以上<br/>且阻熱性 0.5hr 以上"]
    E -->|否| Z3["③ 沒有額外要求"]
    Z1 & F & G1 & G2 & F3 & Z2 & H & Z3 --> S["三項要求都要滿足<br/>時效取最高；固定式、阻熱性<br/>有任一項要求就要"]
    S --> W{"外牆和每個開口<br/>都達到？"}
    W -->|是| OK["第 110 條這一段通過<br/>另查第 45 條"]
    W -->|否| X["不符合"]
```

圖中採用的解讀（條文沒有逐字寫明）：

1. 幾款同時碰到時，每款都要滿足。
2. 同基地另一幢，只算與該段牆相對的。
3. 浴廁、樓梯間等非居室，不適用 3 平方公尺以下的例外。
4. 廢氣排出口對每個所向對象都要達 2 公尺（第45條）。



---

## 📊 輸出格式

### 報表結構

```json
{
  "projectInfo": {
    "name": "專案名稱",
    "checkDate": "2026-01-13",
    "checkType": "外牆開口檢討"
  },
  "summary": {
    "totalWalls": 150,
    "totalOpenings": 320,
    "violations": 5,
    "warnings": 12,
    "passed": 303
  },
  "details": [
    {
      "openingId": "123456",
      "wallId": "654321",
      "openingType": "Window",
      "location": { "x": 1000.0, "y": 2000.0, "z": 500.0 },
      "area": 2.5,
      "checkResults": {
        "article45": {
          "status": "FAIL",
          "distance": 0.8,
          "required": 1.0,
          "message": "開口距境界線僅0.8m，不符合第45條規定"
        },
        "article42": {
          "status": "PASS",
          "effectiveArea": 2.0,
          "reductionFactor": 0.8
        }
      }
    }
  ]
}
```

### 視覺化輸出

#### 顏色標示規則
```yaml
Revit 元素上色:
  違規 (FAIL):
    顏色: RGB(255, 0, 0) 紅色
    模式: OverrideGraphicSettings
  警告 (WARNING):
    顏色: RGB(255, 165, 0) 橘色
  符合 (PASS):
    顏色: RGB(0, 255, 0) 綠色
  未檢查:
    保持原色
```

#### 標註距離
```yaml
建立 Dimension 標註:
  1. 開口中心 → 境界線 (最短距離)
  2. 顯示實際距離數值
  3. 附加法規要求數值
  範例: "實測: 0.8m (法規要求: ≥1.0m)"
```

---

## 🔧 Revit API 參考

### 核心類別與方法

| 功能 | Revit API | 說明 |
|:-----|:----------|:-----|
| **取得所有牆壁** | `FilteredElementCollector(doc)`<br>`.OfClass(typeof(Wall))` | 收集文件中所有牆壁 |
| **取得牆壁上的開口** | `wall.FindInserts(true, true, true, true)` | 找出牆壁上的門窗 |
| **取得開口資訊** | `FamilyInstance.Symbol`<br>`FamilyInstance.Location` | 取得類型與位置 |
| **建立開口** | `doc.NewOpening(wall, point1, point2)` | 建立矩形開口 |
| **取得 BoundingBox** | `element.get_BoundingBox(view)` | 取得元素範圍 |
| **計算距離** | `XYZ.DistanceTo(XYZ other)` | 計算兩點距離 |
| **覆寫圖形** | `OverrideGraphicSettings`<br>`view.SetElementOverrides(id, override)` | 設定元素顏色 |
| **建立標註** | `doc.Create.NewDimension(view, line, references)` | 建立尺寸標註 |

### Transaction 範例

```csharp
using (Transaction trans = new Transaction(doc, "外牆開口檢討"))
{
    trans.Start();
    try
    {
        // 執行檢討與視覺化
        OverrideGraphicSettings override = new OverrideGraphicSettings();
        override.SetProjectionLineColor(new Color(255, 0, 0));
        view.SetElementOverrides(openingId, override);
        
        trans.Commit();
    }
    catch (Exception ex)
    {
        trans.RollBack();
        TaskDialog.Show("錯誤", ex.Message);
    }
}
```

---

##  開發注意事項

### 1. 座標系統
- Revit 使用英呎 (feet) 為內部單位
- 輸出報表轉換為公尺 (m)：`value_feet * 0.3048`

### 2. 視圖依賴
- `BoundingBox` 需要指定 View
- 標註 `Dimension` 必須在平面視圖建立

### 3. 效能優化
- 使用 `FilteredElementCollector` 搭配 Filter
- 避免重複查詢相同元素
- 批次處理 Transaction

### 4. 錯誤處理
- 處理找不到基地邊界的情況
- 處理牆壁無開口的情況
- 處理房間未定義功能的情況

---

## 📝 使用範例

### 執行檢討腳本
使用 Node.js 執行以下腳本：

```bash
node MCP-Server/scripts/exterior_wall_check.js
```

### 參數參考 (JS)

```javascript
// Node.js MCP Server 呼叫範例
const result = await executeRevitCommand({
  command: "CheckExteriorWallOpenings",
  parameters: {
    checkArticle41: true,  // 檢查採光
    checkArticle42: true,  // 檢查有效採光
    checkArticle45: true,  // 檢查開口距離
    siteBoundary: [
      { x: 0, y: 0 },
      { x: 50, y: 0 },
      { x: 50, y: 30 },
      { x: 0, y: 30 }
    ],
    colorizeViolations: true,
    createDimensions: true,
    exportReport: true,
    reportPath: "D:\\Reports\\exterior_wall_check.json"
  }
});
```

---

## 🎯 經驗教訓（待補充）

> 此章節將在實作與測試後補充實際遇到的問題與解決方案

---

## 🔗 相關文件

- [`path-maintenance-qa.md`](path-maintenance-qa.md) - QA/QC 工作流程參考
- [`corridor-analysis-protocol.md`](corridor-analysis-protocol.md) - 走廊分析流程
- [`element-coloring-workflow.md`](element-coloring-workflow.md) - 元素上色流程

---

**建立日期**: 2026-01-13
**法規版本**: 建築技術規則 (最新版本)
**Revit 版本**: 2022-2024
