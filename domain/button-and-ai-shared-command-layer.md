---
name: button-and-ai-shared-command-layer
description: "Revit 增益集的『邏輯解耦層』除了給按鈕呼叫，也同時開放給 AI：同一個無視窗命令類別，按鈕與 AI 共用；AI 經本機橋接與 ExternalEvent 在主執行緒執行，寫入類命令預設 dry-run，並回報文件變更數與被攔截的對話框，讓 AI 直接用回傳值驗證，不必驅動 UI 按鈕。當使用者提到 AI 驗證按鈕功能、按鈕與 AI 共用、dry-run、ExternalEvent、本機橋接、Service 層解耦、不用點按鈕測試時觸發。"
metadata:
  version: "1.1"
  confidentiality: public
  sanitized: "不含專案名稱、業主、路徑、埠號、內部工具名稱或商業邏輯；程式碼為通用示意"
  extends: "xaml-decoupled-ui-preview-workflow.md 之『階段二：Revit API 業務對接』"
  related:
    - xaml-decoupled-ui-preview-workflow.md
  tags: [OSI, ExternalEvent, dry-run, TransactionGroup, 驗證手段, 按鈕, AI, MCP, 增益集, service-layer, decoupling]
---

# 按鈕與 AI 共用命令層（按鈕核心邏輯）
（Shared Command Layer for Ribbon Buttons and AI Agents）

## 📌 概述與痛點

[UI 與 Revit API 解耦工作流](./xaml-decoupled-ui-preview-workflow.md)把開發分成兩階段：階段一用獨立 Runner 與假資料調 UI，階段二把 Revit 業務邏輯封裝在 **Service / Command 層**，UI 只透過事件或 `ExternalEvent` 發請求。

做到階段二之後，其實已經多了一個好處：**這一層沒有 UI，所以不只按鈕能呼叫它，AI 也能。**

沒有這一層時，AI 驗證增益集功能只能：

1. 驅動 Ribbon 按鈕，再靠人眼看畫面確認，慢且不可靠。
2. 按鈕跳出對話框，卡住自動化流程。
3. 無法斷言結果，只能「看起來好像有效」。

本文把階段二的邏輯層再往前推一步：**讓它同時成為 AI 的驗證入口。**

本文重點只有一個：**自己做的按鈕，怎麼設計成人可以點、agent 也可以用。**

適用於用 C# 增益集，想同時部署給同事和 agent 使用的方案。如同特斯拉一樣，可以 AI 開，也可以你開。

---

## 🧭 用 OSI 七層看：為什麼需要共用命令層

OSI 七層原本是網路模型，這裡借它當「比喻」，幫助看清楚 AI 和 Revit 按鈕之間哪裡會斷。這個分析來自 [REVIT_MCP_study issue #110](https://github.com/shuotao/REVIT_MCP_study/issues/110)（想讓 MCP 自動觸發 pyRevit 按鈕卻做不到）。

| OSI 層 | Revit 生態系對應概念 | AI（MCP）能不能直接碰 |
| :--- | :--- | :---: |
| **L7 應用層** | 按鈕 UI、Ribbon、對話框邏輯 | 不行 |
| **L6 表達層** | `UIApplication` / `UIDocument` / `IExternalCommand` | 不行 |
| **L5 會話層** | Revit 主執行緒、`ExternalEvent`、`Idling` | 部分（只有進入點） |
| **L4 到 L1** | MCP 與 Revit 之間的連線、訊息、行程 | 可以 |

**AI 能走到的盡頭是 L5**：它可以用 `ExternalEvent` 把工作排進主執行緒，但再往上（L6 觸發命令、L7 點按鈕）就碰不到了。

### 為什麼 pyRevit 按鈕做不到

issue #110 當時卡在兩處斷層：

1. **L5 到 L6**：觸發按鈕要在 UI 主執行緒用 `PostCommand()`，但 MCP 只有 L5 的進入點。
2. **L6 到 L7**：pyRevit 按鈕是動態註冊的 `IExternalCommand`，沒有固定的 `PostableCommandId`，外部無法呼叫。

這是第三方外掛自己的機制，不是 MCP 的缺陷。專案維護者的結論也是不把「觸發 UI 按鈕」納入核心，建議改為**把邏輯收編成可直接呼叫的工具**。

### 本文的做法：不往上爬，把邏輯放到 AI 走得到的地方

自己做的按鈕，我們可以決定程式怎麼分層。所以不去爬 L6、L7 去按按鈕，而是把核心邏輯抽成一層「共用命令層」，放在 **按鈕（L7）與 AI（L5）都呼叫得到的位置**：

![OSI 七層視角：按鈕層與橋接層共用同一個命令層](./diagrams/osi-shared-command-layer.png)

（可編輯原檔：[osi-shared-command-layer.drawio](./diagrams/osi-shared-command-layer.drawio)，用 draw.io 開啟。）

- **路一（人工點擊、Claude 螢幕操作）**：從上面（L7）走下來，經過**按鈕層**轉成參數，呼叫命令層。
- **路二（人下指令 + LLM 分析）**：從下面（L4 到 L5）走上來，經過**橋接層（AI 傳話通道）**（`ExternalEvent`），呼叫同一個命令層。
- 兩邊在命令層會合，AI 不必再去按按鈕，也就沒有 L6、L7 的斷層要跨。

這也是為什麼命令層**必須無視窗**：視窗屬於 L7，AI 到不了，命令層一旦跳視窗，AI 就卡住。

> 限制：這個做法只適用於**自己做的按鈕**。第三方外掛（例如 pyRevit）動態註冊的按鈕，我們改不了它的分層，仍然無法用這個方法呼叫。

---

## 🎯 核心原則：同一個命令，兩條路、三種操作者

看「怎麼走到命令層」只有兩條路；看「誰在操作」有三種操作者。兩者是不同層次：

| 操作者 | 走哪條路 |
| :--- | :--- |
| 操作者一：人工點擊 | 路一（按鈕層） |
| 操作者二：Claude 螢幕操作（無 MCP，只有截圖） | 路一（按鈕層），只是改由 Claude 用滑鼠點 |
| 操作者三：人下指令 + LLM 分析（有 MCP） | 路二（橋接層：AI 傳話通道） |

**名詞白話對照**

| 名稱 | 白話 |
| :--- | :--- |
| 按鈕層 | 負責畫面：開視窗、讓人選取、顯示結果 |
| 橋接層（AI 傳話通道） | 只負責把 AI 的請求傳進 Revit，自己不做建模 |
| 共用命令層（按鈕核心邏輯） | 真正做事的地方：查詢、計算、改模型，按鈕與 AI 都呼叫它 |

![核心原則：同一個命令，兩條路、三種操作者](./diagrams/two-routes-three-operators.png)

（可編輯原檔：[two-routes-three-operators.drawio](./diagrams/two-routes-three-operators.drawio)，用 draw.io 開啟。）

兩條路最後都落到「共用命令層（按鈕核心邏輯）」：路一把人（或 Claude）在畫面上的操作轉成參數，路二把人的話轉成參數。命令本身不知道也不在乎是誰呼叫它。

- **命令層無視窗**：不用 `MessageBox`、阻塞型 `TaskDialog`、`ShowDialog`。視窗、選取、提示屬於按鈕那一層。
- **參數化**：需要使用者互動選取的功能，把「選取」改成參數（例如元素 ID 清單），按鈕層負責把選取結果轉成參數。
- **自動註冊**：命令用反射掃描組件註冊，新增功能不必改橋接程式。

```csharp
public interface ICommandCore
{
    string Name { get; }
    string Description { get; }
    bool IsReadOnly { get; }
    string ParameterSchema { get; }   // JSON：參數名 -> 說明
    object Execute(UIApplication app, Document doc, JObject args, bool dryRun);
}
```

---

## 🔌 LLM 怎麼接上自己做的按鈕

重點只有一件事：**按鈕背後的邏輯有一個「名字」，LLM 靠名字找到它。**

1. **把按鈕的邏輯抽成命令類別**：實作 `ICommandCore`，給它名稱（例如 `my_tool`）、一句說明、參數說明。
2. **按鈕呼叫這個命令**：按鈕層只負責開視窗、收集選取、轉成參數，再呼叫命令的 `Execute`。
3. **命令自動登記**：橋接層（AI 傳話通道）啟動時掃描組件，把所有命令登記起來，不必另外維護清單。
4. **LLM 先查再用**：LLM 呼叫 `list_commands` 拿到「名稱、說明、參數說明」，從中挑出符合使用者意圖的命令，組好參數。
5. **LLM 下指令**：送出 `run(名稱, 參數)`，橋接層依名稱找到同一個命令，在 Revit 主執行緒執行 `Execute`。
6. **結果回給 LLM**：命令回傳純資料，LLM 拿它斷言或回報使用者。

按鈕與 LLM 呼叫的是**同一個類別的同一個 `Execute`**，差別只在誰組參數：按鈕層從畫面收集，LLM 從使用者的話推出來。

```csharp
// 命令：沒有任何視窗，按鈕與 LLM 共用
public class MyToolCommand : ICommandCore
{
    public string Name => "my_tool";                       // LLM 靠這個名字找到它
    public string Description => "一句話說明這個功能做什麼"; // LLM 靠這句判斷要不要用
    public bool IsReadOnly => false;
    public string ParameterSchema => "{\"limit\":\"回傳筆數上限\"}"; // LLM 靠這個組參數

    public object Execute(UIApplication app, Document doc, JObject args, bool dryRun)
    {
        // 實際邏輯：查詢、計算、寫入 (dryRun 為 true 時只預覽)
        return new { count = 0 };
    }
}

// 按鈕：只負責畫面，再呼叫同一個命令
[Transaction(TransactionMode.Manual)]
public class MyToolButton : IExternalCommand
{
    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        var args = ShowDialogAndCollectArgs();             // 開視窗、讓使用者選取
        var result = new MyToolCommand()
            .Execute(data.Application, data.Application.ActiveUIDocument.Document, args, dryRun: false);
        ShowToast(result);                                 // 用 Toast 顯示結果
        return Result.Succeeded;
    }
}
```

> 上面是示意。實際怎麼登記、怎麼被橋接層呼叫，屬於橋接層的細節，見下方第 2 節（待補充）。

---

## 1. 命令層實做標準（延伸階段二）

1. 將 `FilteredElementCollector`、`Transaction`、幾何計算全部放在命令或 Service 類別，不寫在 `.xaml.cs`。
2. 回傳值是**可序列化的純資料**（數量、清單、狀態），不回傳 Revit 元件物件。
3. 唯讀命令不開交易；寫入命令的交易由呼叫端（橋接或按鈕層）包裝，命令只管邏輯。
4. 對外錯誤用例外表達，不用對話框通知。

---

## 2. 橋接層（AI 傳話通道）

> 這一層作者自己也還不熟，先不展開細節。
> **如果有熟悉的夥伴，歡迎幫忙補充**，例如：本機連線怎麼限制與驗證、請求怎麼切回 Revit 主執行緒、逾時與例外怎麼處理。

這一層的任務只有一件事：讓 AI 的請求能安全地呼叫到上面的共用命令層。

---

## 3. 寫入類命令的安全規則

| 規則 | 做法 |
| :--- | :--- |
| 預設只預覽 | 寫入類命令 `dryRun` 預設為 true |
| 預覽不留痕 | 整批包在 `TransactionGroup`，dry-run 時 `RollBack()` |
| 套用可一步復原 | 實際套用時用 `Assimilate()`，合併成單一 Undo 步驟 |
| 先序列化再回復 | 結果在 `RollBack` 之前轉成純資料，避免讀到已失效元件 |
| 唯讀命令 | 不開交易，直接執行 |

---

## 4. 讓 AI 看得到「副作用」

每次執行後回傳：

- `documentChanges`：執行期間 `DocumentChanged` 事件次數。唯讀命令應為 0，可直接斷言。
- `dialogs`：執行期間被 `DialogBoxShowing` 攔截並自動取消的對話框 ID。有值代表命令偷跳了視窗，違反「無視窗」規則。
- `elapsedMs`、`document`（文件標題）、`dryRun`。
- 結果筆數上限（`limit`），避免回傳過大。

---

## 5. 開發與驗證 SOP

| 開發階段 | 關注焦點 | 測試工具 / 環境 | 禁忌行為 |
| :--- | :--- | :--- | :--- |
| **UI 介面開發** | 版型、響應式、Toast | Standalone Runner + 假資料 | 在 `.xaml.cs` 直接呼叫 Revit API |
| **命令邏輯驗證** | 資料正確性、交易、幾何 | AI 經橋接呼叫命令，用回傳值斷言 | 驅動按鈕再靠人眼確認 |

AI 驗證流程：

1. `list_commands`：取得可用命令與參數。
2. 唯讀命令先確認資料，斷言 `documentChanges == 0`，`dialogs` 為空。
3. 寫入命令先 dry-run，檢查結果，再決定 `dryRun:false` 套用。

---

## 6. 與一般「UI / Domain / AI 適配層」寫法的對照

一般前端寫法（UI 層、Domain Service、AI Tool 適配層）與本文是同一個概念，對照如下：

| 一般寫法 | 本文對應 | Revit 增益集要多注意的地方 |
| :--- | :--- | :--- |
| UI 層（按鈕、Loading） | 按鈕層（`IExternalCommand`、視窗、Toast） | 不可阻塞；完成訊息用 Toast，不用強占型彈窗 |
| Domain Service | 共用命令層 `Execute` | 必須在 Revit 主執行緒執行，不能像 Web 直接 `await` 呼叫 |
| AI Tool / Function Schema | `list_commands` 的 `ParameterSchema` + 橋接 `run` | 經 `ExternalEvent` 排隊，並設逾時 |
| 結構化結果 `{success, data, error}` | 回傳純資料 + `ok/error` 回應 | 多回 `documentChanges`、`dialogs`、`dryRun` 讓 AI 能斷言 |
| Domain 層統一驗證與日誌 | 命令內驗證參數；橋接寫操作日誌 | 寫入類另加 dry-run 與 `TransactionGroup` 保護 |
| Event Bus 通知 UI 更新 | AI 執行後視窗若開著，需重新讀取資料 | Revit 文件已變更，開著的視窗要刷新或提示 |

補充兩點：

- **AI 執行後的畫面同步**：AI 改了文件，使用者正開著的視窗（清單、預覽）可能已過期。命令層回傳變更後，按鈕層的視窗要能刷新，或提示「文件已被外部操作變更」。
- **錯誤要結構化**：命令層用例外或錯誤欄位回報，由按鈕層轉成 Toast、由橋接轉成 JSON，兩邊用同一份錯誤資訊。

---

## 7. 實戰：用 MCP 驅動「開發中按鈕」的驗證

做好共用命令層之後，開發按鈕時不必每次都自己點按鈕檢查。改成讓 LLM 透過 MCP 呼叫命令，用回傳值判斷對不對。

### 開發循環

1. **寫命令**：把按鈕的邏輯寫成命令類別（名稱、說明、參數說明、`Execute`），按鈕層先不用做。
2. **編譯並載入 Revit**：確認載入的是剛編譯的版本，再進下一步。
3. **請 LLM 驗證命令**：LLM 用 `list_commands` 確認命令有被看到，再用 `run` 呼叫，依下表逐項檢查。
4. **修到通過**：LLM 回報哪一項不對，改命令，回到第 2 步。
5. **最後才做按鈕層**：命令穩定後，再做視窗、選取和 Toast。按鈕只是把畫面收集到的參數丟給同一個命令。

### 驗證清單：問什麼、看什麼

| 驗證項目 | 請 LLM 怎麼做 | 用什麼斷言 |
| :--- | :--- | :--- |
| 命令有被登記 | `list_commands` | 清單裡有這個名稱，說明與參數說明正確 |
| 唯讀命令不改文件 | 呼叫唯讀命令 | `documentChanges` 為 0 |
| 命令沒有偷跳視窗 | 任何命令執行後 | `dialogs` 為空 |
| 邏輯結果正確 | 用已知的測試資料呼叫 | 回傳的數量、清單與預期一致 |
| 寫入前先預覽 | `dryRun:true`（預設） | 回傳預計變更的內容，文件實際沒有變動 |
| 套用寫入 | `dryRun:false` | `documentChanges` 大於 0，再用查詢工具確認結果 |
| 錯誤有被回報 | 故意給錯誤參數 | 回傳明確的錯誤，沒有跳視窗、沒有讓 Revit 當掉 |

### 可以直接對 LLM 說的話

- 「列出目前有哪些命令，確認 `my_tool` 有出現。」
- 「用 `my_tool` 跑一次唯讀檢查，回報筆數，並確認文件沒有被改動。」
- 「先用預覽模式跑 `my_tool`，告訴我預計會改什麼，我確認後再套用。」
- 「故意給 `my_tool` 一個不存在的元素 ID，確認錯誤有被正確回報。」

### 這套方法管得到與管不到

- **管得到**：命令的邏輯、資料、有沒有改文件、有沒有跳視窗、錯誤處理。
- **管不到**：按鈕的畫面長相、視窗排版與點擊手感。這一部分由人工點擊（操作者一）或 Claude 螢幕操作（操作者二）檢查。

邏輯與畫面分開驗證，邏輯錯誤不必等到點按鈕才發現。

---

## ⚠️ 限制與注意

- 這是本機開發與驗證用途，**不應在正式發布版預設啟動**。
