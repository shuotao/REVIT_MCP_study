---
name: xaml-decoupled-ui-preview-workflow
description: "規範 WPF XAML 介面與 Revit API 的解耦開發工作流：透過獨立 UI 預覽工具與假資料先完成介面與互動設計，再進入 Revit 實測 API 算法，避免頻繁重啟 Revit 與 DLL 鎖定問題。"
metadata:
  version: "1.1"
  updated: "2026-12-22"
  created: "2026-10-03"
  confidentiality: public-safe
  references:
    - "revit-gui-toast-notification-spec.md"
  related:
    - button-and-ai-shared-command-layer.md
  referenced_by:
    - button-and-ai-shared-command-layer.md
  tags: [xaml, wpf, ui, preview, revit-api, decoupling, workflow, runner]
---

# WPF XAML UI 獨立預覽與 Revit API 解耦開發工作流規範
（Decoupled XAML UI Preview & Revit API Development Workflow Standard）

## 📌 概述與開發痛點

在傳統 Revit Add-in 增益集開發過程中，當同時涉及到 **UI 介面 (WPF / XAML / WinForms)** 與 **Revit API 業務邏輯** 時，若採用「邊改 UI 邊啟動 Revit 測試」的直連模式，會面臨以下顯著痛點：

1. **Revit 啟動與載入耗時**：每次修改 XAML 版型、邊距 (Margin)、按鈕樣式或文字對齊，都需重啟 Revit 或執行複雜的增益集重載，浪費大量等待時間。
2. **DLL 檔案鎖定問題 (File Lock)**：Revit 執行期間會鎖定載入的 `.dll` 檔案，導致無法直接在本機進行增量編譯與覆蓋。
3. **介面微調成本過高**：UI 視覺表現（如深綠色主題、圓角卡片、 Toast 浮動視窗）需要多次即時預覽與比例調整，不適合在 Revit 原生環境中反覆驗證。

為了提高開發效率並維持架構品質，特訂定本**「解耦預覽與雙階段驗證工作流」**。

---

## 🎯 核心原則：雙階段開發模式 (Two-Phase Workflow)

```mermaid
flowchart TD
    A["階段一：UI 獨立預覽 (Standalone Preview)"] --> B["設計 WPF XAML 介面 / 響應式佈局"]
    B --> C["注入 Mock/Fake Data 假資料測試 ViewModel"]
    C --> D["使用獨立 Runner / Visual Studio Previewer 調整視覺與互動"]
    D --> E{"UI 視覺與操作互動是否滿意？"}
    E -- 否 --> B
    E -- 是 --> F["階段二：Revit API 對接實測 (Revit Live Test)"]
    F --> G["綁定 ExternalEvent / Revit Command 業務邏輯"]
    G --> H["進入 Revit 環境進行真實 API 算數、幾何與 Transaction 寫回"]
    H --> I["完成功能交付"]
```

---

## 1. 階段一：UI 獨立預覽實做標準 (Standalone UI Preview Phase)

### 💡 核心作法
1. **獨立執行進入點 (Standalone Runner)**：
   - 建立獨立的本機 Runner（獨立測試表單／視窗進入點），使其可以直接透過 `.exe` 或 `.csproj` 獨立運行。
   - 使 XAML 視窗可在不安裝或未啟動 Revit 的狀況下獨立開啟與關閉。
2. **MVVM 資料解耦與 Mock Data (假資料設計)**：
   - XAML `DataContext` 必須解耦。設計時可提供專用的 `DesignViewModel` 或在建構子判斷「非 Revit 運行模式」。
   - 填入模擬資料（例如：假圖紙清單、測試用樓層列表），驗證 DataGrid, ItemsControl, Button State 等綁定反應。
3. **視覺與 UX 規範強化**：
   - 遵照 [revit-gui-toast-notification-spec.md](./revit-gui-toast-notification-spec.md) 規範，調校深色卡片樣式、 Toast 浮動視窗倒數自動關閉、100% 響應式 Layout。
   - 禁止於 UI 中硬編碼 Emoji 符號，改用標準 SVG Icon 或字型符號。

---

## 2. 階段二：Revit API 業務對接標準 (Revit API Integration Phase)

### 💡 核心作法
1. **邏輯解耦層 (Service / Controller Layer)**：
   - 將 Revit 相關操作（如 `FilteredElementCollector`、`Transaction` 交易區段、幾何計算）獨立封裝於 Service 或 Command 類別中。
   - UI 僅透過事件 (Event) 或命令 (ICommand / ExternalEvent) 發起請求，不直接將 Revit API 的邏輯寫死在 XAML `.xaml.cs` 後端邏輯內。
2. **Revit 環境驗證流程**：
   - 邏輯層同時可開放給 AI 直接呼叫並以回傳值斷言，不必驅動按鈕，詳見 [button-and-ai-shared-command-layer.md](./button-and-ai-shared-command-layer.md)。
   - 當 UI 介面與互動經階段一確認無誤後，才編譯 Add-in DLL 並掛載至 Revit。
   - 聚焦驗證 **Revit API 特有行為**（例如：幾何交集運算、視圖範圍 SetCropBoxBounds、開口切削、參數變更與警告訊息處理）。

---

## 3. 開發 SOP 與規範對照表

| 開發階段 | 關注焦點 | 測試工具 / 環境 | 處理內容 | 禁忌行為 |
| :--- | :--- | :--- | :--- | :--- |
| **UI 介面開發** | 視覺版型、按鈕排版、響應式拉伸、Toast 浮動視窗 | Standalone Runner / WPF Previewer | XAML, Styles, Mock Data 綁定, 視窗尺寸 | ❌ 在 XAML.cs 後端直接 Call Revit API<br>❌ 每次改 1px 就開一次 Revit |
| **API 算法實測** | 數據正確性、Revit Transaction、幾何計算、圖紙寫回 | Revit 實體環境 | ExternalEvent, FilteredElementCollector, Revit 寫回 | ❌ 邊排版 UI 邊測算式導致開開關關<br>❌ 忽略 Exception Handling 導致 crash |

---

## 📚 相關參考文件
- [revit-gui-toast-notification-spec.md](./revit-gui-toast-notification-spec.md)：Revit Add-in GUI 與 Toast 通知設計規範
- [button-and-ai-shared-command-layer.md](./button-and-ai-shared-command-layer.md)：按鈕與 AI 共用命令層（階段二的延伸：AI 驗證入口）
