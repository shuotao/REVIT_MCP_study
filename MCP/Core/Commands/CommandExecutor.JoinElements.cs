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
    /// <summary>
    /// join_elements (write) and get_join_status (read-only): the canonical geometry-join pair.
    ///
    /// Merged from two fork contributions (harvest wave H5):
    ///  - 7alexhuang-ux: get_join_status diagnosis (phase / material / bounding-box gap verdicts) and the
    ///    elementIds / current-selection mode that joins every adjacent-but-unjoined pair.
    ///  - CWLIN: the explicit pairs mode, strict pre-validation, idempotence, dryRun-by-default trial that is
    ///    committed, verified with AreElementsJoined and rolled back, and post-commit verification.
    ///
    /// Modes of join_elements (exactly one input source):
    ///  - pairs: explicit [{elementIdA, elementIdB}] list. Any invalid pair refuses the whole batch. atomic defaults to true.
    ///  - elementIds (or the current selection when both are omitted): every unordered pair of up to 60 elements is
    ///    classified; only pairs whose bounding boxes touch and are not yet joined are joined. atomic defaults to false
    ///    (a pair Revit refuses is reported and skipped, the others still apply).
    /// dryRun defaults to TRUE (the safer default of the two sources).
    /// </summary>
    public partial class CommandExecutor
    {
        /// <summary>Pairwise count is n(n-1)/2; beyond this many elements the auto mode refuses (60 -> 1770 pairs).</summary>
        private const int JoinPairMaxElements = 60;

        private const int JoinExplicitMaxPairs = 500;

        /// <summary>Bounding boxes closer than this (mm) are treated as touching.</summary>
        private const double JoinTouchToleranceMm = 1.0;

        private sealed class JoinPairInfo
        {
            public int Index;
            public long IdA, IdB;
            public Element A, B;
            public string Status = "Pending";
            public readonly List<string> Reasons = new List<string>();
        }

        private sealed class JoinFailurePreprocessor : IFailuresPreprocessor
        {
            public readonly List<string> Errors = new List<string>();
            public readonly List<string> Warnings = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
            {
                foreach (FailureMessageAccessor f in failuresAccessor.GetFailureMessages())
                {
                    if (f.GetSeverity() == FailureSeverity.Warning)
                    {
                        Warnings.Add(f.GetDescriptionText());
                        failuresAccessor.DeleteWarning(f);
                    }
                    else
                    {
                        Errors.Add(f.GetDescriptionText());
                    }
                }

                return Errors.Count > 0 ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        // ------------------------------------------------------------------ get_join_status (read-only)

        /// <summary>
        /// Read-only: reports the geometry-join state between pairs of elements and the usual reasons a joined
        /// pair still shows a line (different phase, no shared material). Opens no Transaction.
        /// Input: pairs (explicit) or elementIds / selection (all pairs).
        /// </summary>
        private object GetJoinStatus(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var elementsById = new Dictionary<ElementId, Element>();
            List<Tuple<Element, Element>> pairList;
            string source;

            if (parameters["pairs"] is JArray rawPairs && rawPairs.Count > 0)
            {
                if (parameters["elementIds"] is JArray extra && extra.Count > 0)
                    throw new ArgumentException("Provide either pairs or elementIds, not both.");
                if (rawPairs.Count > JoinExplicitMaxPairs)
                    throw new ArgumentException($"pairs has {rawPairs.Count} entries; the maximum is {JoinExplicitMaxPairs}.");
                source = "pairs";
                pairList = new List<Tuple<Element, Element>>();
                foreach (JToken token in rawPairs)
                {
                    JObject o = token as JObject;
                    long a, b;
                    if (o == null || !JoinTryId(o["elementIdA"], out a) || !JoinTryId(o["elementIdB"], out b))
                        throw new ArgumentException("Each pairs entry must be { elementIdA, elementIdB } with positive integer ids.");
                    Element ea = doc.GetElement(((IdType)a).ToElementId());
                    Element eb = doc.GetElement(((IdType)b).ToElementId());
                    if (ea == null || eb == null)
                        throw new ArgumentException($"Element {(ea == null ? a : b)} does not exist in the active document.");
                    pairList.Add(Tuple.Create(ea, eb));
                    elementsById[ea.Id] = ea;
                    elementsById[eb.Id] = eb;
                }
            }
            else
            {
                List<Element> elements = ResolveJoinElements(doc, parameters, out source);
                pairList = new List<Tuple<Element, Element>>();
                for (int i = 0; i < elements.Count; i++)
                {
                    elementsById[elements[i].Id] = elements[i];
                    for (int j = i + 1; j < elements.Count; j++)
                        pairList.Add(Tuple.Create(elements[i], elements[j]));
                }
            }

            var elementRows = new List<object>();
            var materialsById = new Dictionary<ElementId, List<string>>();
            foreach (Element e in elementsById.Values)
            {
                List<string> materials = GetJoinMaterialNames(doc, e);
                materialsById[e.Id] = materials;
                int joinedCount = 0;
                try { joinedCount = JoinGeometryUtils.GetJoinedElements(doc, e).Count; } catch { }
                elementRows.Add(new
                {
                    Id = e.Id.GetIdValue(),
                    Name = e.Name,
                    Category = e.Category?.Name,
                    PhaseCreated = GetJoinPhaseName(doc, e.CreatedPhaseId),
                    PhaseDemolished = GetJoinPhaseName(doc, e.DemolishedPhaseId),
                    Materials = materials,
                    JoinedElementCount = joinedCount
                });
            }

            var pairRows = new List<object>();
            int joined = 0, notJoinedTouching = 0, apart = 0, phaseMismatch = 0, materialMismatch = 0;
            foreach (var pair in pairList)
            {
                Element a = pair.Item1, b = pair.Item2;
                bool isJoined = false;
                string error = null;
                try { isJoined = JoinGeometryUtils.AreElementsJoined(doc, a, b); }
                catch (Exception ex) { error = ex.Message; }

                IdType? cuttingId = null;
                if (isJoined)
                {
                    try { cuttingId = (JoinGeometryUtils.IsCuttingElementInJoin(doc, a, b) ? a : b).Id.GetIdValue(); } catch { }
                }

                double? gapMm = GetJoinBoundingBoxGapMm(a, b);
                bool touching = gapMm.HasValue && gapMm.Value <= JoinTouchToleranceMm;
                bool samePhase = a.CreatedPhaseId == b.CreatedPhaseId && a.DemolishedPhaseId == b.DemolishedPhaseId;
                List<string> sharedMaterials = materialsById[a.Id].Intersect(materialsById[b.Id]).ToList();
                bool sameMaterial = sharedMaterials.Count > 0;

                var reasons = new List<string>();
                string verdict;
                if (error != null)
                {
                    verdict = "Undetermined";
                    reasons.Add("AreElementsJoined failed: " + error);
                }
                else if (!isJoined && !touching)
                {
                    verdict = "NotJoined_NotAdjacent";
                    reasons.Add(gapMm.HasValue
                        ? $"Bounding boxes are {gapMm.Value:F0} mm apart; they do not touch so nothing would join."
                        : "No bounding box available.");
                    apart++;
                }
                else if (!isJoined)
                {
                    verdict = "NotJoined_Adjacent";
                    reasons.Add("The pair touches but is not joined, so the boundary line stays; join_elements can join it.");
                    notJoinedTouching++;
                }
                else
                {
                    verdict = "Joined";
                    joined++;
                }

                if (!samePhase && (isJoined || touching))
                {
                    reasons.Add("Different phases: the boundary line does not disappear even when joined.");
                    phaseMismatch++;
                }

                if (!sameMaterial && (isJoined || touching))
                {
                    reasons.Add("No shared material: the boundary line does not disappear even when joined.");
                    materialMismatch++;
                }

                if (isJoined && samePhase && sameMaterial)
                    reasons.Add("Joined, same phase and shared material; a remaining line means the faces are not coplanar (a real corner edge), which is normal.");

                pairRows.Add(new
                {
                    A = a.Id.GetIdValue(),
                    B = b.Id.GetIdValue(),
                    ACategory = a.Category?.Name,
                    BCategory = b.Category?.Name,
                    Joined = isJoined,
                    CuttingElementId = cuttingId,
                    BoundingBoxGapMm = gapMm.HasValue ? Math.Round(gapMm.Value, 1) : (double?)null,
                    SamePhase = samePhase,
                    SharedMaterials = sharedMaterials,
                    Verdict = verdict,
                    Reasons = reasons
                });
            }

            return new
            {
                Success = true,
                Source = source,
                ElementCount = elementsById.Count,
                PairCount = pairRows.Count,
                Summary = new
                {
                    Joined = joined,
                    NotJoinedButTouching = notJoinedTouching,
                    NotAdjacent = apart,
                    PhaseMismatch = phaseMismatch,
                    MaterialMismatch = materialMismatch
                },
                Note = "Adjacency is judged from bounding boxes (1 mm tolerance); diagonal or L-shaped elements may be misjudged as adjacent. Materials are the element's own materials (paint excluded).",
                Elements = elementRows,
                Pairs = pairRows
            };
        }

        // ------------------------------------------------------------------ join_elements (write)

        /// <summary>
        /// Joins geometry for explicit pairs or for every adjacent-but-unjoined pair among elementIds / the selection.
        /// dryRun (default true) runs the joins, verifies them with AreElementsJoined, then rolls the whole group back
        /// and checks the rollback.
        /// </summary>
        private object JoinElements(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            if (doc.IsFamilyDocument)
                throw new InvalidOperationException("join_elements requires a project document; JoinGeometryUtils refuses family documents.");

            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            JArray raw = parameters["pairs"] as JArray;
            bool explicitMode = raw != null && raw.Count > 0;
            if (explicitMode && parameters["elementIds"] is JArray both && both.Count > 0)
                throw new ArgumentException("Provide either pairs or elementIds, not both.");
            bool atomic = parameters["atomic"]?.Value<bool>() ?? explicitMode;

            var pairs = new List<JoinPairInfo>();
            string source;
            int notAdjacent = 0;
            int elementCount;

            if (explicitMode)
            {
                source = "pairs";
                if (raw.Count > JoinExplicitMaxPairs)
                    throw new ArgumentException($"pairs has {raw.Count} entries; the maximum is {JoinExplicitMaxPairs} per call.");
                elementCount = 0;
                var seen = new HashSet<(long, long)>();
                for (int i = 0; i < raw.Count; i++)
                {
                    var p = new JoinPairInfo { Index = i };
                    pairs.Add(p);
                    JObject o = raw[i] as JObject;
                    long a = 0, b = 0;
                    if (o == null || !JoinTryId(o["elementIdA"], out a) || !JoinTryId(o["elementIdB"], out b))
                    {
                        p.Status = "Rejected";
                        p.Reasons.Add("Entry must be an object with positive integer elementIdA and elementIdB.");
                        continue;
                    }

                    p.IdA = a; p.IdB = b;
                    if (a == b)
                    {
                        p.Status = "Rejected";
                        p.Reasons.Add("elementIdA and elementIdB are the same element.");
                        continue;
                    }

                    if (!seen.Add((Math.Min(a, b), Math.Max(a, b))))
                    {
                        p.Status = "Rejected";
                        p.Reasons.Add("Duplicate pair (the same two elements are already listed).");
                        continue;
                    }

                    p.A = doc.GetElement(((IdType)a).ToElementId());
                    p.B = doc.GetElement(((IdType)b).ToElementId());
                    string ra = JoinElementReason(doc, p.A, "elementIdA"), rb = JoinElementReason(doc, p.B, "elementIdB");
                    if (ra != null) p.Reasons.Add(ra);
                    if (rb != null) p.Reasons.Add(rb);
                    if (p.Reasons.Count == 0)
                    {
                        string err;
                        if (JoinSafeJoined(doc, p.A, p.B, out err)) p.Status = "AlreadyJoined";
                        else if (err != null) p.Reasons.Add("These elements cannot be joined: " + err);
                        else if (!JoinBoxesTouch(p.A, p.B)) p.Reasons.Add("Bounding boxes do not touch or overlap; there is nothing to join.");
                    }

                    if (p.Reasons.Count > 0) p.Status = "Rejected";
                }

                if (pairs.Any(p => p.Status == "Rejected"))
                {
                    foreach (JoinPairInfo p in pairs.Where(p => p.Status == "Pending")) p.Status = "NotApplied";
                    return JoinResult(false, false, dryRun, "Refused",
                        "Nothing was changed: at least one pair was rejected (see Pairs[].Reasons).",
                        source, elementCount, notAdjacent, pairs, null, null);
                }
            }
            else
            {
                List<Element> elements = ResolveJoinElements(doc, parameters, out source);
                elementCount = elements.Count;
                int index = 0;
                for (int i = 0; i < elements.Count; i++)
                {
                    for (int j = i + 1; j < elements.Count; j++)
                    {
                        Element a = elements[i], b = elements[j];
                        string err;
                        if (JoinSafeJoined(doc, a, b, out err))
                        {
                            pairs.Add(new JoinPairInfo { Index = index++, IdA = a.Id.GetIdValue(), IdB = b.Id.GetIdValue(), A = a, B = b, Status = "AlreadyJoined" });
                            continue;
                        }

                        double? gapMm = GetJoinBoundingBoxGapMm(a, b);
                        if (err != null || !gapMm.HasValue || gapMm.Value > JoinTouchToleranceMm)
                        {
                            notAdjacent++;
                            continue;
                        }

                        pairs.Add(new JoinPairInfo { Index = index++, IdA = a.Id.GetIdValue(), IdB = b.Id.GetIdValue(), A = a, B = b });
                    }
                }
            }

            List<JoinPairInfo> toJoin = pairs.Where(p => p.Status == "Pending").ToList();
            if (toJoin.Count == 0)
            {
                return JoinResult(true, false, dryRun, "NothingToDo",
                    "No adjacent, unjoined pair to join.", source, elementCount, notAdjacent, pairs, null, null);
            }

            // ---- execute inside one transaction group; verify after commit; dryRun rolls the group back ----
            var preprocessor = new JoinFailurePreprocessor();
            var problems = new List<string>();
            using (var group = new TransactionGroup(doc, "Join elements"))
            {
                if (group.Start() != TransactionStatus.Started)
                    throw new InvalidOperationException("Cannot start the join elements transaction group.");

                using (var trans = new Transaction(doc, "Join elements"))
                {
                    trans.Start();
                    FailureHandlingOptions options = trans.GetFailureHandlingOptions();
                    options.SetFailuresPreprocessor(preprocessor);
                    options.SetClearAfterRollback(true);
                    trans.SetFailureHandlingOptions(options);

                    foreach (JoinPairInfo p in toJoin)
                    {
                        using (var st = new SubTransaction(doc))
                        {
                            try
                            {
                                st.Start();
                                JoinGeometryUtils.JoinGeometry(doc, p.A, p.B);
                                st.Commit();
                            }
                            catch (Exception ex)
                            {
                                try { if (st.HasStarted() && !st.HasEnded()) st.RollBack(); } catch { }
                                p.Status = "Failed";
                                p.Reasons.Add("JoinGeometry failed: " + ex.Message);
                                problems.Add($"Pair {p.Index} ({p.IdA}, {p.IdB}): {ex.Message}");
                            }
                        }
                    }

                    if ((atomic && problems.Count > 0) || preprocessor.Errors.Count > 0)
                    {
                        trans.RollBack();
                        group.RollBack();
                        foreach (JoinPairInfo p in toJoin.Where(p => p.Status == "Pending")) p.Status = "NotApplied";
                        return JoinResult(false, false, dryRun, "RolledBack",
                            "Rolled back: a join failed; the model is unchanged.", source, elementCount, notAdjacent, pairs,
                            problems.Concat(preprocessor.Errors), preprocessor.Warnings);
                    }

                    TransactionStatus status = trans.Commit();
                    if (status != TransactionStatus.Committed)
                    {
                        group.RollBack();
                        foreach (JoinPairInfo p in toJoin.Where(p => p.Status == "Pending")) p.Status = "NotApplied";
                        return JoinResult(false, false, dryRun, "RolledBack",
                            $"Transaction ended as {status}; the model is unchanged.", source, elementCount, notAdjacent, pairs,
                            preprocessor.Errors, preprocessor.Warnings);
                    }
                }

                // ---- post-commit verification ----
                foreach (JoinPairInfo p in toJoin.Where(p => p.Status == "Pending"))
                {
                    string err;
                    if (!JoinSafeJoined(doc, p.A, p.B, out err))
                    {
                        p.Status = "Failed";
                        p.Reasons.Add("AreElementsJoined is false after commit." + (err != null ? " " + err : ""));
                        problems.Add($"Pair {p.Index} ({p.IdA}, {p.IdB}) is not joined after commit.");
                    }
                }

                bool rollBackAll = dryRun || (atomic && problems.Count > 0);
                if (rollBackAll)
                {
                    if (group.RollBack() != TransactionStatus.RolledBack)
                        throw new InvalidOperationException("Could not confirm rollback of the join elements trial.");
                    foreach (JoinPairInfo p in toJoin)
                    {
                        string err;
                        if (JoinSafeJoined(doc, p.A, p.B, out err) || err != null)
                            throw new InvalidOperationException($"Could not verify rollback for pair {p.Index} ({p.IdA}, {p.IdB}): {err ?? "pair is still joined"}.");
                    }

                    if (problems.Count > 0)
                    {
                        foreach (JoinPairInfo p in toJoin.Where(p => p.Status == "Pending")) p.Status = "NotApplied";
                        return JoinResult(false, false, dryRun, "RolledBack",
                            "Post-commit verification failed and the transaction group was rolled back.", source, elementCount, notAdjacent, pairs,
                            problems, preprocessor.Warnings);
                    }

                    foreach (JoinPairInfo p in toJoin.Where(p => p.Status == "Pending")) p.Status = "WouldJoin";
                    return JoinResult(true, false, true, "DryRun",
                        "Trial committed, verified and rolled back. Set dryRun=false to apply.", source, elementCount, notAdjacent, pairs,
                        null, preprocessor.Warnings);
                }

                if (group.Assimilate() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Could not confirm the join elements transaction group commit.");
            }

            foreach (JoinPairInfo p in toJoin.Where(p => p.Status == "Pending")) p.Status = "Joined";
            int failed = pairs.Count(p => p.Status == "Failed");
            return JoinResult(failed == 0, true, false, failed == 0 ? "Committed" : "PartiallyCommitted",
                $"Joined {pairs.Count(p => p.Status == "Joined")} pair(s); {failed} failed and were skipped; {pairs.Count(p => p.Status == "AlreadyJoined")} already joined.",
                source, elementCount, notAdjacent, pairs, problems, preprocessor.Warnings);
        }

        private static JObject JoinResult(bool success, bool committed, bool dryRun, string outcome, string message,
            string source, int elementCount, int notAdjacent, List<JoinPairInfo> pairs,
            IEnumerable<string> problems, IEnumerable<string> warnings)
        {
            return new JObject
            {
                ["Success"] = success,
                ["Committed"] = committed,
                ["DryRun"] = dryRun,
                ["Outcome"] = outcome,
                ["Message"] = message,
                ["Source"] = source,
                ["ElementCount"] = elementCount,
                ["Summary"] = new JObject
                {
                    ["Considered"] = pairs.Count,
                    ["Joined"] = pairs.Count(p => p.Status == "Joined"),
                    ["WouldJoin"] = pairs.Count(p => p.Status == "WouldJoin"),
                    ["AlreadyJoined"] = pairs.Count(p => p.Status == "AlreadyJoined"),
                    ["NotAdjacentSkipped"] = notAdjacent,
                    ["Rejected"] = pairs.Count(p => p.Status == "Rejected"),
                    ["Failed"] = pairs.Count(p => p.Status == "Failed"),
                    ["NotApplied"] = pairs.Count(p => p.Status == "NotApplied")
                },
                ["Pairs"] = new JArray(pairs.Select(p => new JObject
                {
                    ["Index"] = p.Index,
                    ["ElementIdA"] = p.IdA,
                    ["ElementIdB"] = p.IdB,
                    ["CategoryA"] = p.A?.Category?.Name,
                    ["CategoryB"] = p.B?.Category?.Name,
                    ["Status"] = p.Status,
                    ["Reasons"] = new JArray(p.Reasons)
                })),
                ["Problems"] = new JArray(problems ?? new string[0]),
                ["Warnings"] = new JArray((warnings ?? new string[0]).Distinct())
            };
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>elementIds if given, otherwise the current selection. Fewer than 2 or more than the cap is an error.</summary>
        private List<Element> ResolveJoinElements(Document doc, JObject parameters, out string source)
        {
            var ids = new List<ElementId>();
            if (parameters["elementIds"] is JArray idsArray && idsArray.Count > 0)
            {
                ids.AddRange(idsArray.Select(id => new ElementId(id.Value<IdType>())));
                source = "elementIds";
            }
            else
            {
                ids.AddRange(_uiApp.ActiveUIDocument.Selection.GetElementIds());
                source = "selection";
            }

            List<Element> elements = ids.Distinct()
                .Select(id => doc.GetElement(id))
                .Where(e => e != null && !(e is ElementType))
                .ToList();
            if (elements.Count < 2)
                throw new Exception($"At least 2 elements are required ({(source == "selection" ? "current selection" : "elementIds")} has {elements.Count}).");
            if (elements.Count > JoinPairMaxElements)
                throw new Exception($"{elements.Count} elements exceeds the limit of {JoinPairMaxElements} (pair count grows quadratically); split the batch.");
            return elements;
        }

        private static string GetJoinPhaseName(Document doc, ElementId phaseId)
        {
            if (phaseId == null || phaseId == ElementId.InvalidElementId) return null;
            return doc.GetElement(phaseId)?.Name;
        }

        private static List<string> GetJoinMaterialNames(Document doc, Element e)
        {
            try
            {
                return e.GetMaterialIds(false)
                    .Select(id => doc.GetElement(id)?.Name)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Distinct()
                    .OrderBy(n => n)
                    .ToList();
            }
            catch { return new List<string>(); }
        }

        /// <summary>Shortest distance (mm) between two bounding boxes; 0 when they overlap or touch; null when unreadable.</summary>
        private static double? GetJoinBoundingBoxGapMm(Element a, Element b)
        {
            BoundingBoxXYZ ba = a.get_BoundingBox(null), bb = b.get_BoundingBox(null);
            if (ba == null || bb == null) return null;
            double dx = Math.Max(0, Math.Max(ba.Min.X - bb.Max.X, bb.Min.X - ba.Max.X));
            double dy = Math.Max(0, Math.Max(ba.Min.Y - bb.Max.Y, bb.Min.Y - ba.Max.Y));
            double dz = Math.Max(0, Math.Max(ba.Min.Z - bb.Max.Z, bb.Min.Z - ba.Max.Z));
            return Math.Sqrt(dx * dx + dy * dy + dz * dz) * 304.8;
        }

        private static bool JoinSafeJoined(Document doc, Element a, Element b, out string error)
        {
            error = null;
            try { return JoinGeometryUtils.AreElementsJoined(doc, a, b); }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        private static bool JoinBoxesTouch(Element a, Element b)
        {
            BoundingBoxXYZ x = a.get_BoundingBox(null), y = b.get_BoundingBox(null);
            if (x == null || y == null) return false;
            const double tol = 1e-3; // ft, ~0.3 mm
            return x.Min.X <= y.Max.X + tol && y.Min.X <= x.Max.X + tol &&
                   x.Min.Y <= y.Max.Y + tol && y.Min.Y <= x.Max.Y + tol &&
                   x.Min.Z <= y.Max.Z + tol && y.Min.Z <= x.Max.Z + tol;
        }

        private static string JoinElementReason(Document doc, Element e, string label)
        {
            if (e == null) return $"{label}: element does not exist in the active document.";
            if (e is ElementType) return $"{label}: element is a type, not a model element.";
            if (e.Category == null) return $"{label}: element has no category.";
            if (e.GroupId != ElementId.InvalidElementId) return $"{label}: element is inside a group; ungroup it first.";
            if (e.get_BoundingBox(null) == null) return $"{label}: element has no 3D geometry.";
            if (doc.IsWorkshared)
            {
                try
                {
                    if (WorksharingUtils.GetCheckoutStatus(doc, e.Id) == CheckoutStatus.OwnedByOtherUser)
                        return $"{label}: element is owned by another user.";
                }
                catch { /* ownership unavailable: let Revit decide */ }
            }

            return null;
        }

        private static bool JoinTryId(JToken t, out long id)
        {
            id = 0;
            return t?.Type == JTokenType.Integer && long.TryParse(t.ToString(), out id) && id > 0 && id <= IdType.MaxValue;
        }
    }
}
