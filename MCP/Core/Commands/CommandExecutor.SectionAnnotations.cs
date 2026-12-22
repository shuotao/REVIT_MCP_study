using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Newtonsoft.Json;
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
        // Store the caller's key on the annotation itself so undo/delete also removes it.
        private static Schema SectionAnnotationSchema()
        {
            var guid = new Guid("ad520e1e-79f3-4524-bc21-b230f6cd7d35");
            var existing = Schema.Lookup(guid);
            if (existing != null) return existing;
            var builder = new SchemaBuilder(guid);
            builder.SetSchemaName("RevitMcpSectionAnnotation");
            builder.AddSimpleField("Key", typeof(string));
            builder.AddSimpleField("Specification", typeof(string));
            return builder.Finish();
        }

        private object BatchAnnotateSections(JObject parameters)
        {
            var doc = _uiApp.ActiveUIDocument.Document;
            if (doc.IsFamilyDocument) throw new ArgumentException("請使用專案文件。");
            var views = parameters["views"] as JArray;
            if (views == null || views.Count == 0) throw new ArgumentException("缺少 views。");
            var schema = SectionAnnotationSchema();
            var results = new List<object>();
            var viewIds = new HashSet<ElementId>();
            // Elbows are set in a second transaction: right after TextNote.Create a long note is still laid out
            // wrapped, so leader.Anchor sits one or more lines too low and the 45° elbow comes out wrong.
            var pendingElbows = new List<KeyValuePair<TextNote, ViewSection>>();
            using (var group = new TransactionGroup(doc, "批量剖面標註"))
            {
            group.Start();
            using (var tx = TransactionHelper.Begin(doc, "批量剖面標註"))
            {
                tx.Start();
                foreach (var spec in views)
                {
                    var view = doc.GetElement(new ElementId(spec["viewId"].Value<IdType>())) as ViewSection;
                    if (view == null || view.IsTemplate || !viewIds.Add(view.Id))
                        throw new ArgumentException("viewId 必須是唯一的剖面、詳圖或立面視圖：" + spec["viewId"]);
                    var keys = new HashSet<string>();
                    var existing = new FilteredElementCollector(doc).OwnedByView(view.Id)
                        .WherePasses(new ExtensibleStorageFilter(schema.GUID))
                        .ToLookup(e => e.GetEntity(schema).Get<string>("Key"));
                    foreach (var kind in new[] { "notes", "dimensions" })
                    {
                        if (spec[kind] == null) continue;
                        foreach (var item in (JArray)spec[kind])
                        {
                            string key = (string)item["key"];
                            try
                            {
                                if (string.IsNullOrWhiteSpace(key) || !keys.Add(key))
                                    throw new ArgumentException("key 空白或重複。");
                                var prior = existing[key].SingleOrDefault();
                                Element element = prior;
                                if (prior != null)
                                {
                                    string stored = prior.GetEntity(schema).Get<string>("Specification");
                                    if ((prior is TextNote) != (kind == "notes") || !JToken.DeepEquals(JToken.Parse(stored), item))
                                        throw new ArgumentException("此 key 已用於不同標註內容。");
                                }
                                else
                                {
                                    if (kind == "notes")
                                    {
                                        var note = CreateSectionLeader(doc, view, item);
                                        pendingElbows.Add(new KeyValuePair<TextNote, ViewSection>(note, view));
                                        element = note;
                                    }
                                    else element = CreateSectionDimension(doc, view, item);
                                    var tag = new Entity(schema);
                                    tag.Set("Key", key);
                                    tag.Set("Specification", item.ToString(Formatting.None));
                                    element.SetEntity(tag);
                                }
                                results.Add(new { viewId = view.Id.GetIdValue(), key, elementId = element.Id.GetIdValue(),
                                    status = prior == null ? "created" : "existing" });
                            }
                            catch (Exception ex)
                            {
                                throw new ArgumentException($"視圖 {view.Name}，{kind}，key={key}：{ex.Message}", ex);
                            }
                        }
                    }
                    if (keys.Count == 0) throw new ArgumentException($"視圖 {view.Name} 沒有標註。");
                }
                if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("批量標註未提交。");
            }
            if (pendingElbows.Count > 0)
            {
                using (var tx = TransactionHelper.Begin(doc, "剖面標註引線轉折"))
                {
                    tx.Start();
                    doc.Regenerate();
                    foreach (var pair in pendingElbows) SetSectionLeaderElbow(pair.Value, pair.Key);
                    if (tx.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("引線轉折未提交。");
                }
            }
            group.Assimilate();
            }
            return new { annotations = results };
        }

        private static XYZ SectionAnnotationPoint(View view, JToken point)
        {
            return view.Origin + view.RightDirection * (point["u"].Value<double>() / 304.8)
                + view.UpDirection * (point["v"].Value<double>() / 304.8);
        }

        private static TextNote CreateSectionLeader(Document doc, View view, JToken item)
        {
            var type = item["textTypeId"] == null ? doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType)
                : new ElementId(item["textTypeId"].Value<IdType>());
            var options = new TextNoteOptions(type) { HorizontalAlignment = HorizontalTextAlignment.Left };
            var note = TextNote.Create(doc, view.Id, SectionAnnotationPoint(view, item["position"]),
                item["text"].Value<string>().Replace("\r\n","\n").Replace('\n','\r'), options);
            bool left = (string)item["side"] == "left";
            if (!left && (string)item["side"] != "right") throw new ArgumentException("side 必須為 left 或 right。");
            var leader = note.AddLeader(left ? TextNoteLeaderTypes.TNLT_STRAIGHT_R : TextNoteLeaderTypes.TNLT_STRAIGHT_L);
            leader.End = SectionAnnotationPoint(view, item["target"]);
            return note; // the 45° elbow is set by SetSectionLeaderElbow once the text layout has settled
        }

        private static void SetSectionLeaderElbow(View view, TextNote note)
        {
            var leader = note.GetLeaders().Cast<Leader>().First();
            bool left = note.GetLeaders().Count > 0 && leader.Anchor.DotProduct(view.RightDirection) < leader.End.DotProduct(view.RightDirection);
            XYZ end = leader.End;
            XYZ delta = leader.Anchor - end;
            double rise = delta.DotProduct(view.UpDirection);
            double run = delta.DotProduct(view.RightDirection) * (left ? -1 : 1);
            if (run <= 0 || run < Math.Abs(rise))
                throw new ArgumentException($"文字「{note.Text.Trim()}」離構件太近或位於錯側，請調整 position 以容納 45° 引線。");
            if (Math.Abs(rise) > 1e-8)
                leader.Elbow = end + view.UpDirection * rise + view.RightDirection * (Math.Abs(rise) * (left ? -1 : 1));
        }

        private static Dimension CreateSectionDimension(Document doc, View view, JToken item)
        {
            var axis = (string)item["axis"];
            if (axis != "u" && axis != "v") throw new ArgumentException("axis 必須為 u 或 v。");
            XYZ direction = axis == "u" ? view.RightDirection : view.UpDirection;
            var start = SectionAnnotationPoint(view, item["position"]);
            var line = Line.CreateBound(start, start + direction);
            var references = new ReferenceArray();
            var seen = new HashSet<string>();
            foreach (var target in (JArray)item["references"])
            {
                Reference reference = target.Type == JTokenType.String
                    ? Reference.ParseFromStableRepresentation(doc, (string)target)
                    : SectionFaceAt(doc, target, direction);
                if (!seen.Add(reference.ConvertToStableRepresentation(doc))) throw new ArgumentException("重複的尺寸參照。");
                references.Append(reference);
            }
            if (references.Size < 2) throw new ArgumentException("尺寸至少需要兩個參照。");
            if (item["dimensionTypeId"] == null) return doc.Create.NewDimension(view, line, references);
            var type = doc.GetElement(new ElementId(item["dimensionTypeId"].Value<IdType>())) as DimensionType;
            if (type == null) throw new ArgumentException("dimensionTypeId 無效。");
            return doc.Create.NewDimension(view, line, references, type);
        }

        private static Reference SectionFaceAt(Document doc, JToken target, XYZ direction)
        {
            var element = doc.GetElement(new ElementId(target["elementId"].Value<IdType>()));
            if (element == null) throw new ArgumentException("找不到尺寸參照元素。");
            var point = new XYZ(target["x"].Value<double>(), target["y"].Value<double>(), target["z"].Value<double>()) / 304.8;
            var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            var matches = new List<Reference>();
            CollectSectionFaces(element.get_Geometry(options), Transform.Identity, point, direction, matches);
            if (matches.Count != 1) throw new ArgumentException($"面上點對應 {matches.Count} 個平行面，請指定面內點（容差 0.1 mm）或 stable representation。");
            return matches[0];
        }

        private static void CollectSectionFaces(GeometryElement geometry, Transform transform, XYZ point, XYZ direction, List<Reference> matches)
        {
            if (geometry == null) return;
            var localPoint = transform.Inverse.OfPoint(point);
            foreach (var obj in geometry)
            {
                if (obj is GeometryInstance instance)
                    CollectSectionFaces(instance.GetSymbolGeometry(), transform.Multiply(instance.Transform), point, direction, matches);
                if (!(obj is Solid solid)) continue;
                foreach (Face face in solid.Faces)
                {
                    if (!(face is PlanarFace plane) || plane.Reference == null ||
                        Math.Abs(transform.OfVector(plane.FaceNormal).Normalize().DotProduct(direction)) < 1.0 - 1e-8) continue;
                    var projection = plane.Project(localPoint);
                    // Face.Project can land on the unbounded plane, so also require the point to lie within the face:
                    // otherwise every coplanar face of the element (e.g. twin beams) matches.
                    if (projection != null && projection.Distance <= 0.1 / 304.8 && plane.IsInside(projection.UVPoint))
                        matches.Add(plane.Reference);
                }
            }
        }
    }
}
