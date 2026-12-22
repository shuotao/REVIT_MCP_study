using System;
using System.Collections.Generic;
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
    public partial class CommandExecutor
    {
        private object GetElementOverrides(JObject parameters)
        {
            var uiDoc = _uiApp.ActiveUIDocument
                ?? throw new InvalidOperationException("No active Revit document.");
            var doc = uiDoc.Document;
            var viewId = parameters["viewId"]?.Value<IdType>();
            var view = viewId.HasValue
                ? doc.GetElement(viewId.Value.ToElementId()) as View
                : uiDoc.ActiveView;
            if (view == null || !view.AreGraphicsOverridesAllowed())
                throw new ArgumentException("The requested view does not support graphic overrides.");

            if (!(parameters["elementIds"] is JArray ids) || ids.Count == 0 ||
                ids.Any(id => id.Type != JTokenType.Integer || id.Value<IdType>() <= 0))
                throw new ArgumentException("elementIds must contain positive integer element IDs.");

            var elements = new List<object>();
            var missingElementIds = new List<IdType>();
            foreach (var id in ids.Values<IdType>().Distinct())
            {
                var elementId = id.ToElementId();
                if (doc.GetElement(elementId) == null)
                {
                    missingElementIds.Add(id);
                    continue;
                }

                using (var settings = view.GetElementOverrides(elementId))
                {
                    elements.Add(new
                    {
                        ElementId = id,
                        SurfaceForeground = OverrideFill(settings.SurfaceForegroundPatternColor, settings.SurfaceForegroundPatternId, settings.IsSurfaceForegroundPatternVisible),
                        SurfaceBackground = OverrideFill(settings.SurfaceBackgroundPatternColor, settings.SurfaceBackgroundPatternId, settings.IsSurfaceBackgroundPatternVisible),
                        CutForeground = OverrideFill(settings.CutForegroundPatternColor, settings.CutForegroundPatternId, settings.IsCutForegroundPatternVisible),
                        CutBackground = OverrideFill(settings.CutBackgroundPatternColor, settings.CutBackgroundPatternId, settings.IsCutBackgroundPatternVisible),
                        ProjectionLine = OverrideLine(settings.ProjectionLineColor, settings.ProjectionLinePatternId, settings.ProjectionLineWeight),
                        CutLine = OverrideLine(settings.CutLineColor, settings.CutLinePatternId, settings.CutLineWeight),
                        settings.Transparency,
                        settings.Halftone,
                        DetailLevel = settings.DetailLevel.ToString()
                    });
                }
            }

            return new { ViewId = view.Id.GetIdValue(), ViewName = view.Name, Elements = elements, MissingElementIds = missingElementIds };
        }

        private static object OverrideFill(Color color, ElementId patternId, bool visible)
        {
            return new { Color = OverrideColor(color), PatternId = OverridePatternId(patternId), Visible = visible };
        }

        private static object OverrideLine(Color color, ElementId patternId, int weight)
        {
            return new { Color = OverrideColor(color), PatternId = OverridePatternId(patternId), Weight = weight == OverrideGraphicSettings.InvalidPenNumber ? (int?)null : weight };
        }

        private static IdType? OverridePatternId(ElementId patternId)
        {
            return patternId == ElementId.InvalidElementId ? (IdType?)null : patternId.GetIdValue();
        }

        private static object? OverrideColor(Color color)
        {
            return color != null && color.IsValid ? new { R = color.Red, G = color.Green, B = color.Blue } : null;
        }
    }
}
