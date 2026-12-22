import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const expPaintedAreaTools: Tool[] = [
    {
        name: "get_painted_areas",
        description: "讀取元件面上的「油漆」（用油漆工具 / Document.Paint 塗在面上的材料）面積，依材料與元件彙總，單位 m²。唯讀。範圍優先序：elementIds → 目前選取 → 整份作用中文件（整份時先用 GetMaterialIds(true) 快篩，只讀有油漆的元件的幾何）。每個材料回傳兩種值：FaceSumM2＝逐面 IsPainted/GetPaintedMaterial 後加總 Face.Area；GetMaterialAreaM2＝官方 Element.GetMaterialArea(id, true)；DiffM2 為兩者差。注意：兩種值都等於 Revit 實體面的面積，不是「外露可見」面積。會扣除的：門窗開口、Join Geometry 切掉的部分（例如樓板切牆）、Split Face 分割出的其他區域（分割區逐塊判斷）。不會扣除的：牆對牆 L/T 接合時，頂在貫通牆面上的接觸帶（牆厚 × 接觸高度）仍算在面內；L 角若由上漆的牆吃下轉角，面會多算外伸的半個牆厚；未接合、只是貼著的鄰居也不扣。要算外露面積須另外扣接觸帶。觸發條件：使用者問油漆面積、塗裝面積、paint area、哪些面有上漆、上漆的材料有哪些。",
        inputSchema: {
            type: "object",
            properties: {
                elementIds: { type: "array", items: { type: "number" }, description: "要檢查的元件 ElementId（選填；不給則用目前選取，選取也空則掃整份文件）" },
                includeFaces: { type: "boolean", description: "true = 每個元件額外列出每一塊上漆面的面積與法向量", default: false },
                maxElements: { type: "number", description: "最多回傳幾個有油漆的元件（預設 2000）", default: 2000 }
            },
            required: []
        }
    },
];
