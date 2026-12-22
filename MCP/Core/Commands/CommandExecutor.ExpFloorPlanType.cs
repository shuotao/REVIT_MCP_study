#nullable disable
using System;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    // create_floor_plan_type (experimental): duplicate a Floor Plan ViewFamilyType under a new name.
    // Harvested from the cwlin fork (originally a method inside CommandExecutor.ViewCreation.cs).
    public partial class CommandExecutor
    {
        private object CreateFloorPlanType(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string sourceName = parameters["sourceTypeName"]?.Value<string>()?.Trim();
            IdType? sourceViewId = parameters["sourceViewId"]?.Value<IdType>();
            string newName = parameters["newTypeName"]?.Value<string>()?.Trim();
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            if (string.IsNullOrWhiteSpace(newName))
                throw new ArgumentException("必須指定 newTypeName");
            if (sourceViewId.HasValue == !string.IsNullOrWhiteSpace(sourceName))
                throw new ArgumentException("請指定 sourceTypeName 或 sourceViewId 其中一項");

            var floorPlanTypes = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewFamilyType))
                .Cast<ViewFamilyType>()
                .Where(type => type.ViewFamily == ViewFamily.FloorPlan)
                .ToList();

            ViewFamilyType source;
            if (sourceViewId.HasValue)
            {
                var view = doc.GetElement(sourceViewId.Value.ToElementId()) as ViewPlan;
                source = view != null && view.ViewType == ViewType.FloorPlan
                    ? floorPlanTypes.FirstOrDefault(type => type.Id == view.GetTypeId())
                    : null;
            }
            else
            {
                source = floorPlanTypes.FirstOrDefault(type =>
                    string.Equals(type.Name, sourceName, StringComparison.OrdinalIgnoreCase));
            }
            if (source == null)
                throw new ArgumentException("找不到指定的 Floor Plan 來源類型");

            var existing = floorPlanTypes.FirstOrDefault(type =>
                string.Equals(type.Name, newName, StringComparison.OrdinalIgnoreCase));
            if (dryRun)
            {
                return new
                {
                    DryRun = true,
                    SourceTypeId = source.Id.GetIdValue(),
                    SourceTypeName = source.Name,
                    NewTypeName = newName,
                    ExistingTypeId = existing?.Id.GetIdValue()
                };
            }
            if (existing != null)
                throw new InvalidOperationException($"Floor Plan 類型「{existing.Name}」已存在，ID {existing.Id}");

            using (Transaction trans = TransactionHelper.Begin(doc, "建立樓層平面視圖類型"))
            {
                trans.Start();
                ElementType created = source.Duplicate(newName);
                var result = new
                {
                    SourceTypeId = source.Id.GetIdValue(),
                    SourceTypeName = source.Name,
                    NewTypeId = created.Id.GetIdValue(),
                    NewTypeName = created.Name
                };
                if (trans.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Revit 未提交樓層平面視圖類型的建立");
                return result;
            }
        }
    }
}
