using Autodesk.Revit.DB;
using System;
using System.IO;

namespace RevitMCP.Core
{
    /// <summary>
    /// 確保專案有某個「實例、文字」專案參數並綁到指定品類。
    /// 用途：翻模時把柱號寫進「柱號」（結構柱）、梁號寫進「梁號」（結構框架）。
    ///
    /// 不存在時建立：定義寫進可重用的共用參數檔 文件\RevitMCP\RevitMCP_SharedParams.txt（群組 RevitMCP），
    /// 綁定群組「識別資料」。過程中暫時切換 Application.SharedParametersFilename，finally 一定還原使用者原本的設定。
    /// 已存在時：是實例＋文字就沿用（品類不足則擴充）；不是就報錯，不擅自移除或重綁別人的參數。
    ///
    /// 必須在呼叫端已開啟的 Transaction 內呼叫（BindingMap.Insert/ReInsert 需要）。
    /// ⚠ 參數會永久留在專案裡；要撤回只能在 Revit「專案參數」手動刪除。
    /// </summary>
    public static class SharedParamHelper
    {
        const string DefGroupName = "RevitMCP";

        public static string SharedParamFilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "RevitMCP", "RevitMCP_SharedParams.txt");

        /// <returns>綁定好的定義；action 為 existing / expanded / created</returns>
        public static Definition EnsureInstanceTextParam(Document doc, string name, BuiltInCategory bic, out string action)
        {
            var category = Category.GetCategory(doc, bic)
                ?? throw new Exception($"專案中找不到品類 {bic}");
            var bindingMap = doc.ParameterBindings;

            Definition existing = null;
            var it = bindingMap.ForwardIterator();
            while (it.MoveNext())
            {
                if (it.Key.Name == name) { existing = it.Key; break; }
            }

            if (existing != null)
            {
                var binding = bindingMap.get_Item(existing) as ElementBinding;
                if (!(binding is InstanceBinding))
                    throw new Exception($"專案已有參數「{name}」，但它是類型參數；請改名或刪除後再執行（工具不會動既有參數）");
                if (existing.GetDataType() != SpecTypeId.String.Text)
                    throw new Exception($"專案已有參數「{name}」，但資料類型不是文字（{existing.GetDataType().TypeId}）；請改名或刪除後再執行");

                foreach (Category c in binding.Categories)
                {
                    if (c.Id == category.Id) { action = "existing"; return existing; }
                }
                var cats = binding.Categories;
                cats.Insert(category);
                if (!bindingMap.ReInsert(existing, doc.Application.Create.NewInstanceBinding(cats)))
                    throw new Exception($"參數「{name}」無法擴充綁定到品類 {category.Name}");
                action = "expanded";
                return existing;
            }

            var exDef = GetOrCreateSharedDefinition(doc.Application, name);
            var newCats = doc.Application.Create.NewCategorySet();
            newCats.Insert(category);
            var newBinding = doc.Application.Create.NewInstanceBinding(newCats);
#if REVIT2024_OR_GREATER
            bool ok = bindingMap.Insert(exDef, newBinding, GroupTypeId.IdentityData);
#else
            bool ok = bindingMap.Insert(exDef, newBinding, BuiltInParameterGroup.PG_IDENTITY_DATA);
#endif
            if (!ok) throw new Exception($"參數「{name}」綁定失敗");
            action = "created";
            return exDef;
        }

        /// <summary>寫文字到實例上「這個專案參數」，不用 LookupParameter（族群裡同名參數會先被找到）。</summary>
        public static bool SetText(Element e, Definition def, string value)
        {
            var p = e.get_Parameter(def);
            if (p == null || p.IsReadOnly) return false;
            return p.Set(value ?? string.Empty);
        }

        static ExternalDefinition GetOrCreateSharedDefinition(Autodesk.Revit.ApplicationServices.Application app, string name)
        {
            string path = SharedParamFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (!File.Exists(path)) File.WriteAllText(path, string.Empty);

            string original = app.SharedParametersFilename;
            try
            {
                app.SharedParametersFilename = path;
                var file = app.OpenSharedParameterFile()
                    ?? throw new Exception($"無法開啟共用參數檔 {path}");
                var group = file.Groups.get_Item(DefGroupName) ?? file.Groups.Create(DefGroupName);

                if (group.Definitions.get_Item(name) is ExternalDefinition found)
                {
                    if (found.GetDataType() != SpecTypeId.String.Text)
                        throw new Exception($"共用參數檔 {path} 裡的「{name}」不是文字類型；請修正該檔");
                    return found;
                }
                var opt = new ExternalDefinitionCreationOptions(name, SpecTypeId.String.Text)
                {
                    Visible = true,
                    Description = "RevitMCP 翻模時由 DWG 標註寫入"
                };
                return (ExternalDefinition)group.Definitions.Create(opt);
            }
            finally
            {
                app.SharedParametersFilename = original ?? string.Empty;
            }
        }
    }
}
