using System;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

#nullable disable

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        /// <summary>
        /// 唯讀：列出專案中的填充圖樣（名稱、Drafting/Model、各組線的角度與間距 mm）。
        /// 用於挑選既有圖樣（例如間距較大的斜線），不建立或修改任何圖樣。
        /// </summary>
        private object ListFillPatternGrids(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string target = parameters?["target"]?.Value<string>();
            string nameContains = parameters?["nameContains"]?.Value<string>();
            const double ftToMm = 304.8;

            var items = new FilteredElementCollector(doc)
                .OfClass(typeof(FillPatternElement))
                .Cast<FillPatternElement>()
                .Select(e => new { Element = e, Pattern = e.GetFillPattern() })
                .Where(x => x.Pattern != null)
                .Where(x => string.IsNullOrWhiteSpace(target)
                    || x.Pattern.Target.ToString().Equals(target, StringComparison.OrdinalIgnoreCase))
                .Where(x => string.IsNullOrWhiteSpace(nameContains)
                    || x.Element.Name.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.Pattern.Target.ToString())
                .ThenBy(x => x.Element.Name)
                .Select(x => new
                {
                    Id = x.Element.Id.GetIdValue(),
                    Name = x.Element.Name,
                    Target = x.Pattern.Target.ToString(),
                    IsSolid = x.Pattern.IsSolidFill,
                    Grids = x.Pattern.GetFillGrids().Select(g => new
                    {
                        AngleDeg = Math.Round(g.Angle * 180.0 / Math.PI, 2),
                        OffsetMm = Math.Round(g.Offset * ftToMm, 3),
                        ShiftMm = Math.Round(g.Shift * ftToMm, 3),
                        Dashed = g.GetSegments()?.Count > 0
                    }).ToList()
                })
                .ToList();

            return new { Count = items.Count, Patterns = items };
        }
    }
}
