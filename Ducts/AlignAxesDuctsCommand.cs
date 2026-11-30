using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace GestorVistas.AlignDucts
{
    [Transaction(TransactionMode.Manual)]
    public class AlignAxesDuctsCommand : IExternalCommand
    {
        private const string Title = "Align Axes Ducts";
        private const double LengthTol = 1e-6;        // feet
        private const double AngleTol = 1e-9;         // radians
        private const double MinDuctLength = 1e-3; // feet
        private const double FeetToMm = 304.8;
        // Optional diagnostics: when Connect does not merge, show the reason after joining.
        // Off by default: joining ducts of different size (fitting in between) is the expected outcome.
        private const bool ShowMergeDiagnostics = false;

        // Set when Revit itself raises an error (the "cannot be ignored" dialog) during this command.
        private static bool _revitErrorRaised;
        private static string _revitErrorText;
        private static string _mergeNote;
        private static string _mergeStep;   // last step reached inside MergeCore (diagnostics)

        private const double SizeTol = 1e-4;          // feet (~0.03 mm), used to compare duct sizes

        // Gaps (feet) tried, in order, when a fitting (union / reducer) must be created.
        private static readonly double[] FittingGaps = { 0.1, 0.25, 0.5 };

        // ------------------------------------------------------------------
        // Entry point
        // ------------------------------------------------------------------
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            return ExecuteCommand(commandData.Application, ref message);
        }

        internal static Result ExecuteFromPalette(UIApplication application, ref string message)
        {
            return ExecuteCommand(application, ref message);
        }

        private static Result ExecuteCommand(UIApplication application, ref string message)
        {
            UIDocument uidoc = application.ActiveUIDocument;
            Document doc = uidoc.Document;
            View view = doc.ActiveView;
            // The pivot may be a duct or a duct fitting; the second element is always a duct.
            PivotSelectionFilter pivotFilter = new PivotSelectionFilter();
            DuctSelectionFilter ductFilter = new DuctSelectionFilter();
            HalftoneIsolation isolation = null;
            TransactionGroup group = null;
            _revitErrorRaised = false;
            _revitErrorText = null;

            Element pivot;
            try
            {
                pivot = PickElement(uidoc, "Select the PIVOT duct or duct fitting (reference axis)", pivotFilter);
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }

            try
            {
                // Everything this command does lives in one group, so it can be reverted as a whole.
                group = new TransactionGroup(doc, Title);
                group.Start();

                isolation = new HalftoneIsolation(doc, view, pivot.Id);
                isolation.Apply();
                uidoc.RefreshActiveView();

                Element second;
                while (true)
                {
                    second = PickElement(uidoc, "Select the SECOND duct to align", ductFilter);
                    if (second.Id != pivot.Id) break;
                    ShowMessagePanel("Invalid selection",
                        "Please select a duct different from the pivot.");
                }

                AlignSecondToPivot(doc, pivot, second);
                uidoc.RefreshActiveView();

                string action = ShowActionPanel();

                if (action == "connect")
                {
                    string warning = ConnectSecondToPivot(doc, pivot, second);
                    uidoc.RefreshActiveView();
                    // If Revit raised its own error, the revert offer (shown at the end) replaces
                    // any other panel. Otherwise the command just ends.
                    if (!_revitErrorRaised)
                    {
                        if (!string.IsNullOrEmpty(warning))
                            ShowMessagePanel("Could not join the ducts", warning);
                        else if (ShowMergeDiagnostics && !string.IsNullOrEmpty(_mergeNote))
                            ShowMessagePanel("Joined, but not merged into one duct", _mergeNote);
                    }
                }
                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                ShowMessagePanel("The operation could not be completed", ex.Message);
                message = ex.Message;
                return Result.Failed;
            }
            finally
            {
                if (isolation != null)
                {
                    try
                    {
                        isolation.Restore();
                        uidoc.RefreshActiveView();
                    }
                    catch { }
                }

                if (group != null)
                {
                    // Revit raised an error: offer to go back to how everything was before the command.
                    bool revert = false;
                    if (_revitErrorRaised)
                    {
                        try { revert = ShowRevertPanel(_revitErrorText); }
                        catch { }
                    }

                    try
                    {
                        if (group.GetStatus() == TransactionStatus.Started)
                        {
                            if (revert) group.RollBack();
                            else group.Assimilate();
                        }
                    }
                    catch { }

                    if (revert)
                    {
                        try { uidoc.RefreshActiveView(); }
                        catch { }
                    }
                }
            }
        }

        // ------------------------------------------------------------------
        // Selection
        // ------------------------------------------------------------------
        private class DuctSelectionFilter : ISelectionFilter
        {
            // Rigid ducts only (FlexDuct is a different class and category and is excluded).
            public bool AllowElement(Element e)
            {
                return e is Duct && e.Category != null &&
                       e.Category.Id.Value == (long)BuiltInCategory.OST_DuctCurves;
            }

            public bool AllowReference(Autodesk.Revit.DB.Reference reference, XYZ position)
            {
                return false;
            }
        }

        /// <summary>Allows ducts and duct fittings (used for the pivot pick).</summary>
        private class PivotSelectionFilter : ISelectionFilter
        {
            public bool AllowElement(Element e)
            {
                if (e == null || e.Category == null) return false;
                long id = e.Category.Id.Value;
                if (id == (long)BuiltInCategory.OST_DuctCurves) return e is Duct;
                return id == (long)BuiltInCategory.OST_DuctFitting;
            }

            public bool AllowReference(Autodesk.Revit.DB.Reference reference, XYZ position)
            {
                return false;
            }
        }

        private static bool IsDuctFitting(Element e)
        {
            return e != null && e.Category != null &&
                   e.Category.Id.Value == (long)BuiltInCategory.OST_DuctFitting;
        }

        private static Element PickElement(UIDocument uidoc, string prompt, ISelectionFilter filter)
        {
            Autodesk.Revit.DB.Reference r = uidoc.Selection.PickObject(ObjectType.Element, filter, prompt);
            return uidoc.Document.GetElement(r.ElementId);
        }

        // ------------------------------------------------------------------
        // Transaction helpers
        // ------------------------------------------------------------------
        private static T RunTransaction<T>(Document doc, string name, Func<T> action)
        {
            using (Transaction t = new Transaction(doc, name))
            {
                t.Start();
                try
                {
                    try
                    {
                        FailureHandlingOptions fho = t.GetFailureHandlingOptions();
                        fho.SetFailuresPreprocessor(new RevitErrorWatcher());
                        t.SetFailureHandlingOptions(fho);
                    }
                    catch { }

                    T result = action();
                    t.Commit();
                    return result;
                }
                catch
                {
                    if (t.GetStatus() == TransactionStatus.Started)
                        t.RollBack();
                    throw;
                }
            }
        }

        /// <summary>
        /// Only records that Revit raised an error. Revit still shows its normal dialog
        /// (Delete Element(s) / Cancel): nothing is resolved or hidden here.
        /// </summary>
        private class RevitErrorWatcher : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
            {
                try
                {
                    foreach (FailureMessageAccessor m in failuresAccessor.GetFailureMessages())
                    {
                        FailureSeverity sev = m.GetSeverity();
                        if (sev == FailureSeverity.Error || sev == FailureSeverity.DocumentCorruption)
                        {
                            _revitErrorRaised = true;
                            if (string.IsNullOrEmpty(_revitErrorText))
                            {
                                try { _revitErrorText = m.GetDescriptionText(); }
                                catch { }
                            }
                        }
                    }
                }
                catch { }
                return FailureProcessingResult.Continue;
            }
        }

        private static void RunTransaction(Document doc, string name, Action action)
        {
            RunTransaction<object>(doc, name, () => { action(); return null; });
        }

        /// <summary>
        /// Runs an action inside a SubTransaction. Returns null on success, or the
        /// error message (after rolling back) on failure.
        /// </summary>
        private static string Attempt(Document doc, Action action)
        {
            using (SubTransaction st = new SubTransaction(doc))
            {
                st.Start();
                try
                {
                    action();
                    st.Commit();
                    return null;
                }
                catch (Exception ex)
                {
                    if (st.GetStatus() == TransactionStatus.Started)
                        st.RollBack();
                    string msg = ex.Message == null ? "" : ex.Message.Trim();
                    return string.IsNullOrEmpty(msg) ? ex.GetType().Name : ex.GetType().Name + ": " + msg;
                }
            }
        }

        // ------------------------------------------------------------------
        // Halftone isolation
        // ------------------------------------------------------------------
        private class HalftoneIsolation
        {
            private readonly Document _doc;
            private readonly View _view;
            private readonly ElementId _keepId;
            private readonly List<KeyValuePair<ElementId, OverrideGraphicSettings>> _saved =
                new List<KeyValuePair<ElementId, OverrideGraphicSettings>>();

            public HalftoneIsolation(Document doc, View view, ElementId keepId)
            {
                _doc = doc;
                _view = view;
                _keepId = keepId;
            }

            public void Apply()
            {
                RunTransaction(_doc, Title + " - Apply Halftone", () =>
                {
                    FilteredElementCollector collector =
                        new FilteredElementCollector(_doc, _view.Id).WhereElementIsNotElementType();

                    foreach (Element el in collector)
                    {
                        if (el.Id == _keepId || el.Category == null) continue;
                        try
                        {
                            OverrideGraphicSettings original = _view.GetElementOverrides(el.Id);
                            if (original.Halftone) continue;

                            OverrideGraphicSettings modified = _view.GetElementOverrides(el.Id);
                            modified.SetHalftone(true);
                            _view.SetElementOverrides(el.Id, modified);
                            _saved.Add(new KeyValuePair<ElementId, OverrideGraphicSettings>(el.Id, original));
                        }
                        catch { }
                    }
                });
            }

            public void Restore()
            {
                if (_saved.Count == 0) return;
                try
                {
                    RunTransaction(_doc, Title + " - Restore Overrides", () =>
                    {
                        foreach (var item in _saved)
                        {
                            try
                            {
                                if (_doc.GetElement(item.Key) != null)
                                    _view.SetElementOverrides(item.Key, item.Value);
                            }
                            catch { }
                        }
                    });
                }
                finally
                {
                    _saved.Clear();
                }
            }
        }

        // ------------------------------------------------------------------
        // Geometry helpers
        // ------------------------------------------------------------------
        private static List<Connector> GetConnectors(Element element)
        {
            List<Connector> list = new List<Connector>();
            ConnectorManager manager = null;

            MEPCurve curve = element as MEPCurve;
            if (curve != null)
            {
                manager = curve.ConnectorManager;
            }
            else
            {
                FamilyInstance instance = element as FamilyInstance;
                if (instance != null && instance.MEPModel != null)
                    manager = instance.MEPModel.ConnectorManager;
            }

            if (manager == null) return list;
            foreach (Connector c in manager.Connectors)
                list.Add(c);
            return list;
        }

        private static Connector OtherConnector(List<Connector> connectors, Connector connector)
        {
            Connector best = null;
            double bestDist = -1.0;
            foreach (Connector c in connectors)
            {
                double dist = c.Origin.DistanceTo(connector.Origin);
                if (dist > bestDist) { best = c; bestDist = dist; }
            }
            return best;
        }

        private static void NearestPair(List<Connector> a, List<Connector> b,
                                        out Connector bestA, out Connector bestB)
        {
            bestA = null;
            bestB = null;
            double bestDist = double.MaxValue;
            foreach (Connector ca in a)
            {
                foreach (Connector cb in b)
                {
                    double dist = ca.Origin.DistanceTo(cb.Origin);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestA = ca;
                        bestB = cb;
                    }
                }
            }
        }

        private static Connector ClosestConnector(List<Connector> connectors, XYZ point)
        {
            Connector best = null;
            double bestDist = double.MaxValue;
            foreach (Connector c in connectors)
            {
                double dist = c.Origin.DistanceTo(point);
                if (dist < bestDist) { best = c; bestDist = dist; }
            }
            return best;
        }

        /// <summary>
        /// Returns the facing connector of the pivot (cp) and of the second duct (c2).
        /// For a fitting pivot, free (unconnected) connectors are preferred, so the
        /// duct is attached to the open connector closest to it.
        /// </summary>
        private static void GetFacingPair(Element pivot, Element second,
                                          out Connector cp, out Connector c2)
        {
            List<Connector> pc = GetConnectors(pivot);
            List<Connector> sc = GetConnectors(second);

            if (IsDuctFitting(pivot))
            {
                List<Connector> free = pc.FindAll(c => !c.IsConnected);
                NearestPair(free.Count > 0 ? free : pc, sc, out cp, out c2);
            }
            else
            {
                NearestPair(pc, sc, out cp, out c2);
            }
        }

        /// <summary>Any unit vector perpendicular to v (used for 180 degree flips).</summary>
        private static XYZ AnyPerpendicular(XYZ v)
        {
            XYZ reference = Math.Abs(v.Z) < 0.9 ? XYZ.BasisZ : XYZ.BasisX;
            return v.CrossProduct(reference).Normalize();
        }

        /// <summary>Round: diameter. Rectangular / oval: width and height (feet). False if unreadable.</summary>
        private static bool TryGetSize(Connector c, out ConnectorProfileType shape, out double a, out double b)
        {
            shape = ConnectorProfileType.Invalid;
            a = b = -1.0;
            try
            {
                shape = c.Shape;
                if (shape == ConnectorProfileType.Round)
                {
                    a = c.Radius * 2.0;
                    b = a;
                    return true;
                }
                if (shape == ConnectorProfileType.Rectangular || shape == ConnectorProfileType.Oval)
                {
                    a = c.Width;
                    b = c.Height;
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>Same shape and same dimensions (rectangular / oval also match when rotated 90 degrees).</summary>
        private static bool SameSize(Connector x, Connector y)
        {
            ConnectorProfileType sx, sy;
            double ax, bx, ay, by;
            if (!TryGetSize(x, out sx, out ax, out bx) || !TryGetSize(y, out sy, out ay, out by)) return false;
            if (sx != sy) return false;
            if (sx == ConnectorProfileType.Round) return Math.Abs(ax - ay) <= SizeTol;
            bool direct = Math.Abs(ax - ay) <= SizeTol && Math.Abs(bx - by) <= SizeTol;
            bool swapped = Math.Abs(ax - by) <= SizeTol && Math.Abs(bx - ay) <= SizeTol;
            return direct || swapped;
        }

        /// <summary>
        /// Size of a duct read from its own parameters (diameter, or width and height),
        /// falling back to the connector when a parameter is unavailable.
        /// </summary>
        private static bool TryGetDuctSize(Element duct, Connector c,
                                           out ConnectorProfileType shape, out double a, out double b)
        {
            shape = ConnectorProfileType.Invalid;
            a = b = -1.0;
            try { shape = c.Shape; }
            catch { return false; }

            try
            {
                if (shape == ConnectorProfileType.Round)
                {
                    Parameter dp = duct.get_Parameter(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM);
                    if (dp != null && dp.HasValue && dp.AsDouble() > 0.0)
                    {
                        a = dp.AsDouble();
                        b = a;
                        return true;
                    }
                }
                else if (shape == ConnectorProfileType.Rectangular || shape == ConnectorProfileType.Oval)
                {
                    Parameter wp = duct.get_Parameter(BuiltInParameter.RBS_CURVE_WIDTH_PARAM);
                    Parameter hp = duct.get_Parameter(BuiltInParameter.RBS_CURVE_HEIGHT_PARAM);
                    if (wp != null && hp != null && wp.HasValue && hp.HasValue &&
                        wp.AsDouble() > 0.0 && hp.AsDouble() > 0.0)
                    {
                        a = wp.AsDouble();
                        b = hp.AsDouble();
                        return true;
                    }
                }
            }
            catch { }

            return TryGetSize(c, out shape, out a, out b);
        }

        /// <summary>
        /// Duct 1 vs duct 2: same shape and same size (round: diameter; rectangular / oval:
        /// width and height, also accepted when rotated 90 degrees).
        /// </summary>
        private static bool SameDuctSize(Element pivotDuct, Element secondDuct,
                                         Connector pivotConnector, Connector secondConnector)
        {
            ConnectorProfileType sp, ss;
            double ap, bp, a2, b2;
            if (!TryGetDuctSize(pivotDuct, pivotConnector, out sp, out ap, out bp) ||
                !TryGetDuctSize(secondDuct, secondConnector, out ss, out a2, out b2))
                return false;
            if (sp != ss) return false;
            if (sp == ConnectorProfileType.Round) return Math.Abs(ap - a2) <= SizeTol;
            bool direct = Math.Abs(ap - a2) <= SizeTol && Math.Abs(bp - b2) <= SizeTol;
            bool swapped = Math.Abs(ap - b2) <= SizeTol && Math.Abs(bp - a2) <= SizeTol;
            return direct || swapped;
        }

        private static string DescribeSize(Connector c)
        {
            ConnectorProfileType shape;
            double a, b;
            if (!TryGetSize(c, out shape, out a, out b)) return "unknown";
            if (shape == ConnectorProfileType.Round) return "round " + (a * FeetToMm).ToString("0.##") + " mm";
            return shape.ToString().ToLowerInvariant() + " " + (a * FeetToMm).ToString("0.##") + " x " +
                   (b * FeetToMm).ToString("0.##") + " mm";
        }

        // ------------------------------------------------------------------
        // Alignment
        // ------------------------------------------------------------------
        private static void AlignSecondToPivot(Document doc, Element pivot, Element second)
        {
            List<Connector> pc = GetConnectors(pivot);
            List<Connector> sc = GetConnectors(second);
            bool pivotIsFitting = IsDuctFitting(pivot);
            if (pc.Count < (pivotIsFitting ? 1 : 2) || sc.Count < 2)
                throw new InvalidOperationException(pivotIsFitting
                    ? "The fitting must expose a connector and the duct must expose two connectors."
                    : "Both ducts must expose two connectors.");

            Connector cp, c2;
            GetFacingPair(pivot, second, out cp, out c2);
            Connector secondFar = OtherConnector(sc, c2);

            XYZ d;
            if (pivotIsFitting)
            {
                // Guide line: starts at the center of the fitting connector and runs
                // perpendicular (90 degrees) to the connector face, pointing out of the fitting.
                d = cp.CoordinateSystem.BasisZ.Normalize();
            }
            else
            {
                Connector pivotFar = OtherConnector(pc, cp);
                // Pivot axis direction, pointing outward through the facing end.
                d = cp.Origin.Subtract(pivotFar.Origin).Normalize();
            }
            // Second duct direction, pointing away from its facing end.
            XYZ d2 = secondFar.Origin.Subtract(c2.Origin).Normalize();

            // Duct pivot: choose the direction that needs the smaller rotation.
            // Fitting pivot: the duct must leave the fitting along the connector
            // normal, so the target is always d.
            XYZ target = (pivotIsFitting || d2.DotProduct(d) >= 0) ? d : d.Negate();
            double angle = d2.AngleTo(target);
            XYZ anchor = c2.Origin;
            XYZ pivotPoint = cp.Origin;

            RunTransaction(doc, Title + " - Align Axes", () =>
            {
                if (angle > AngleTol)
                {
                    XYZ axis = d2.CrossProduct(target);
                    if (axis.GetLength() < 1e-12)
                        axis = AnyPerpendicular(d2); // exact 180 degree flip
                    Line rotAxis = Line.CreateUnbound(anchor, axis.Normalize());
                    ElementTransformUtils.RotateElement(doc, second.Id, rotAxis, angle);
                }

                // Translate perpendicular to the axis so both axes coincide.
                double along = anchor.Subtract(pivotPoint).DotProduct(d);
                XYZ projected = pivotPoint.Add(d.Multiply(along));
                XYZ move = projected.Subtract(anchor);
                if (move.GetLength() > LengthTol)
                    ElementTransformUtils.MoveElement(doc, second.Id, move);

                doc.Regenerate();
            });
        }

        // ------------------------------------------------------------------
        // Join
        //   1) Merge: the pivot is extended to the far end of the second and the
        //      second is removed -> ONE single duct (same as dragging the
        //      end grip by hand).
        //   2) Fallback: stretch + direct connection / union / reducer.
        // Returns null on success, or a message explaining why it failed.
        // On failure the ducts stay aligned and stretched (Ctrl+Z to undo).
        // ------------------------------------------------------------------
        private static string ConnectSecondToPivot(Document doc, Element pivot, Element second)
        {
            ElementId pivotId = pivot.Id;
            ElementId secondId = second.Id;

            bool pivotIsFitting = IsDuctFitting(pivot);

            Connector cp, c2;
            GetFacingPair(pivot, second, out cp, out c2);

            if (cp.IsConnected)
                return "The facing connector of the pivot is already connected to another element.";
            if (c2.IsConnected)
                return "The facing connector of the second duct is already connected to another element.";

            return RunTransaction<string>(doc, Title + " - Join", () =>
            {
                List<string> reasons = new List<string>();

                // A fitting cannot be extended, so merging only applies to a duct pivot.
                _mergeNote = null;
                if (pivotIsFitting)
                {
                    _mergeNote = "The pivot is a duct fitting, so it cannot be extended (merge not applicable).";
                }
                else
                {
                    if (TryMerge(doc, pivotId, secondId, reasons))
                        return null;
                    _mergeNote = string.Join(Environment.NewLine, reasons.ToArray());
                }

                // Merge not applicable / failed and rolled back: continue with the fallback.
                Element p = doc.GetElement(pivotId);
                Element s = doc.GetElement(secondId);
                return StretchAndConnect(doc, p, s, reasons, pivotIsFitting);
            });
        }

        /// <summary>
        /// Extends the pivot to the far end of the second duct and deletes the second.
        /// Anything attached to the far end of the second is re-attached to the pivot.
        /// Two orders are tried: (A) delete the second, then extend the pivot;
        /// (B) extend the pivot, then delete the second. Each one is rolled back if it fails.
        /// </summary>
        private static bool TryMerge(Document doc, ElementId pivotId, ElementId secondId,
                                     List<string> reasons)
        {
            string errorA = Attempt(doc, () => MergeCore(doc, pivotId, secondId, false));
            if (errorA == null) return true;
            reasons.Add("Merge (delete second, then extend pivot): " + errorA + " [step: " + _mergeStep + "]");

            // A size mismatch will not change with another order.
            if (errorA.Contains("different shape or size")) return false;

            string errorB = Attempt(doc, () => MergeCore(doc, pivotId, secondId, true));
            if (errorB == null) return true;
            reasons.Add("Merge (extend pivot, then delete second): " + errorB + " [step: " + _mergeStep + "]");
            return false;
        }

        private static void MergeCore(Document doc, ElementId pivotId, ElementId secondId,
                                      bool extendFirst)
        {
            _mergeStep = "read elements";
            Element pivot = doc.GetElement(pivotId);
            Element second = doc.GetElement(secondId);
            if (pivot == null || second == null)
                throw new InvalidOperationException("the pivot or the second duct no longer exists.");

            _mergeStep = "read connectors";
            List<Connector> pc = GetConnectors(pivot);
            List<Connector> sc = GetConnectors(second);

            Connector cp, c2;
            NearestPair(pc, sc, out cp, out c2);

            // Silent size check: duct 1 vs duct 2. Same shape and size -> merge,
            // otherwise the merge is skipped and the usual behavior continues.
            _mergeStep = "size check";
            if (!SameDuctSize(pivot, second, cp, c2))
                throw new InvalidOperationException(
                    "the two ducts have different shape or size (pivot = " + DescribeSize(cp) +
                    ", second = " + DescribeSize(c2) + ").");

            _mergeStep = "far connectors";
            Connector pivotFar = OtherConnector(pc, cp);
            Connector secondFar = OtherConnector(sc, c2);

            _mergeStep = "read location curve";
            LocationCurve loc = pivot.Location as LocationCurve;
            if (loc == null)
                throw new InvalidOperationException("the pivot duct has no location curve.");

            Curve curve = loc.Curve;
            XYZ p0 = curve.GetEndPoint(0);
            XYZ p1 = curve.GetEndPoint(1);
            bool facingIsStart = p0.DistanceTo(cp.Origin) <= p1.DistanceTo(cp.Origin);
            XYZ fixedPt = facingIsStart ? p1 : p0;
            XYZ newEnd = secondFar.Origin;

            XYZ dir = cp.Origin.Subtract(pivotFar.Origin).Normalize();
            if (newEnd.Subtract(fixedPt).DotProduct(dir) < MinDuctLength)
                throw new InvalidOperationException(
                    "the merged duct would be too short or reversed.");

            // Elements attached to the far end of the second duct, stored as plain
            // (element id, connector index) pairs so no Revit wrapper is kept across changes.
            _mergeStep = "read far end references";
            List<KeyValuePair<ElementId, int>> farRefs = new List<KeyValuePair<ElementId, int>>();
            foreach (Connector r in secondFar.AllRefs)
            {
                Element owner = r.Owner;
                if (owner == null || owner.Id == secondId || owner.Id == pivotId) continue;
                farRefs.Add(new KeyValuePair<ElementId, int>(owner.Id, r.Id));
            }

            Line merged = facingIsStart
                ? Line.CreateBound(newEnd, fixedPt)
                : Line.CreateBound(fixedPt, newEnd);

            if (extendFirst)
            {
                _mergeStep = "extend pivot";
                SetPivotCurve(doc, pivotId, merged);
                _mergeStep = "delete second";
                doc.Delete(secondId);
                doc.Regenerate();
            }
            else
            {
                // The second duct is absorbed by the pivot.
                _mergeStep = "delete second";
                doc.Delete(secondId);
                doc.Regenerate();
                _mergeStep = "extend pivot";
                SetPivotCurve(doc, pivotId, merged);
            }

            // The pivot must now reach the old far end of the second duct.
            _mergeStep = "verify pivot end";
            Element pivotNow = doc.GetElement(pivotId);
            Connector newC = ClosestConnector(GetConnectors(pivotNow), newEnd);
            if (newC == null || newC.Origin.DistanceTo(newEnd) > SizeTol)
                throw new InvalidOperationException(
                    "the pivot did not reach the far end of the second duct after the change.");

            // Restore whatever was attached at the far end.
            _mergeStep = "re-attach far end";
            foreach (KeyValuePair<ElementId, int> fr in farRefs)
            {
                Element owner = doc.GetElement(fr.Key);
                if (owner == null) continue;
                Connector target = null;
                foreach (Connector c in GetConnectors(owner))
                {
                    if (c.Id == fr.Value) { target = c; break; }
                }
                if (target == null || newC.IsConnectedTo(target)) continue;
                newC.ConnectTo(target);
            }
            _mergeStep = "done";
        }

        /// <summary>Sets the pivot's location curve using a freshly read element.</summary>
        private static void SetPivotCurve(Document doc, ElementId pivotId, Line line)
        {
            Element fresh = doc.GetElement(pivotId);
            LocationCurve freshLoc = fresh == null ? null : fresh.Location as LocationCurve;
            if (freshLoc == null)
                throw new InvalidOperationException("the pivot duct has no location curve.");
            freshLoc.Curve = line;
            doc.Regenerate();
        }

        /// <summary>Stretch to touch, then direct connection / union / reducer.</summary>
        private static string StretchAndConnect(Document doc, Element pivot, Element second,
                                                List<string> reasons, bool pivotIsFitting)
        {
            Connector cp, c2;
            GetFacingPair(pivot, second, out cp, out c2);

            LocationCurve loc = second.Location as LocationCurve;
            if (loc == null)
                return "The second duct has no location curve.";

            Curve curve = loc.Curve;
            XYZ p0 = curve.GetEndPoint(0);
            XYZ p1 = curve.GetEndPoint(1);
            bool facingIsStart = p0.DistanceTo(c2.Origin) <= p1.DistanceTo(c2.Origin);
            XYZ fixedPt = facingIsStart ? p1 : p0;
            XYZ oldDir = fixedPt.Subtract(c2.Origin).Normalize();
            XYZ pivotEnd = cp.Origin;

            XYZ toFixed = fixedPt.Subtract(pivotEnd);
            if (toFixed.GetLength() < MinDuctLength || toFixed.DotProduct(oldDir) <= 0)
                return "Cannot stretch: the resulting duct would be too short or reversed.";

            Func<XYZ, Line> buildLine = end => facingIsStart
                ? Line.CreateBound(end, fixedPt)
                : Line.CreateBound(fixedPt, end);

            // Step 1: stretch the facing end onto the pivot connector.
            loc.Curve = buildLine(pivotEnd);
            doc.Regenerate();

            Connector cp2 = ClosestConnector(GetConnectors(pivot), pivotEnd);
            Connector c22 = ClosestConnector(GetConnectors(second), pivotEnd);

            string pivotSizeText = DescribeSize(cp2);
            string secondSizeText = DescribeSize(c22);
            bool sameSize = SameSize(cp2, c22);

            if (pivotIsFitting)
            {
                // The duct connector must meet the fitting connector directly
                // (a union / reducer cannot be placed between a duct and a fitting here).
                if (TryDirect(doc, pivot, second, pivotEnd, reasons))
                    return null;
            }
            else if (sameSize)
            {
                if (TryDirect(doc, pivot, second, pivotEnd, reasons))
                    return null;
                if (TryFittings(doc, pivot, second, facingIsStart, fixedPt, pivotEnd, true, reasons))
                    return null;
            }
            else
            {
                if (TryFittings(doc, pivot, second, facingIsStart, fixedPt, pivotEnd, false, reasons))
                    return null;
                if (TryDirect(doc, pivot, second, pivotEnd, reasons))
                    return null;
            }

            return BuildFailureMessage(pivotSizeText, secondSizeText, sameSize, reasons, pivotIsFitting);
        }

        /// <summary>Direct connector-to-connector connection at the touching point.</summary>
        private static bool TryDirect(Document doc, Element pivot, Element second,
                                      XYZ pivotEnd, List<string> reasons)
        {
            string error = Attempt(doc, () =>
            {
                Connector a = ClosestConnector(GetConnectors(pivot), pivotEnd);
                Connector b = ClosestConnector(GetConnectors(second), pivotEnd);

                double gap = a.Origin.DistanceTo(b.Origin);
                if (gap > LengthTol)
                    throw new InvalidOperationException(
                        "the connectors are not coincident (gap = " + (gap * FeetToMm).ToString("0.###") + " mm).");

                b.ConnectTo(a);

                if (!a.IsConnectedTo(b))
                    throw new InvalidOperationException(
                        "ConnectTo completed but the connectors are not connected.");
            });

            if (error == null) return true;
            reasons.Add("Direct connector-to-connector: " + error);
            return false;
        }

        /// <summary>
        /// Opens a small gap and places a union (same size) or a reducer (different size).
        /// Tries increasing gaps until one works.
        /// </summary>
        private static bool TryFittings(Document doc, Element pivot, Element second,
                                        bool facingIsStart, XYZ fixedPt, XYZ pivotEnd,
                                        bool sameSize, List<string> reasons)
        {
            string kind = sameSize ? "Union fitting" : "Reducer (transition fitting)";

            foreach (double gapLen in FittingGaps)
            {
                double g = gapLen;
                string error = Attempt(doc, () =>
                {
                    XYZ dirAway = fixedPt.Subtract(pivotEnd).Normalize();
                    XYZ gapEnd = pivotEnd.Add(dirAway.Multiply(g));
                    if (fixedPt.DistanceTo(gapEnd) < MinDuctLength)
                        throw new InvalidOperationException(
                            "the second duct is too short to leave room for a fitting.");

                    LocationCurve l = second.Location as LocationCurve;
                    l.Curve = facingIsStart
                        ? Line.CreateBound(gapEnd, fixedPt)
                        : Line.CreateBound(fixedPt, gapEnd);
                    doc.Regenerate();

                    Connector a = ClosestConnector(GetConnectors(pivot), pivotEnd);
                    Connector b = ClosestConnector(GetConnectors(second), gapEnd);

                    FamilyInstance fitting = sameSize
                        ? doc.Create.NewUnionFitting(a, b)
                        : doc.Create.NewTransitionFitting(a, b);

                    if (fitting == null)
                        throw new InvalidOperationException("Revit did not return a fitting.");
                });

                if (error == null) return true;
                reasons.Add(kind + " (gap " + g.ToString("0.00") + " ft): " + error);
            }
            return false;
        }

        private static string BuildFailureMessage(string pivotD, string secondD,
                                                  bool sameSize, List<string> reasons,
                                                  bool pivotIsFitting)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("The ducts were aligned and stretched until they touch, " +
                          "but Revit could not join them.");
            sb.AppendLine("You can close this window and keep the result, or press Ctrl+Z to undo it.");
            sb.AppendLine();

            sb.AppendLine("Sizes: pivot = " + pivotD + ", second = " + secondD +
                          (sameSize ? " (same size)." : " (different size)."));
            sb.AppendLine();

            sb.AppendLine("What was tried:");
            foreach (string r in reasons)
                sb.AppendLine(" - " + r);
            sb.AppendLine();

            sb.AppendLine("Possible causes:");
            if (pivotIsFitting)
            {
                sb.AppendLine(" - The duct size does not match the fitting connector size.");
                sb.AppendLine(" - The fitting connector belongs to a different duct type or kind.");
                sb.AppendLine(" - The duct is not perpendicular to the fitting connector face.");
            }
            else if (!sameSize)
                sb.AppendLine(" - The duct type's Routing Preferences have no transition (reducer) " +
                              "fitting for these sizes.");
            else
                sb.AppendLine(" - The duct type's Routing Preferences have no union fitting.");
            sb.AppendLine(" - The duct types or duct kinds (with / without fittings) are not compatible.");
            sb.AppendLine(" - The ducts are not perfectly collinear or are too short to fit a fitting.");

            return sb.ToString().TrimEnd();
        }

        // ------------------------------------------------------------------
        // Shared window helpers
        // ------------------------------------------------------------------
        private static BitmapImage LoadLogo()
        {
            try
            {
                string dir = Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location) ?? "";
                string logoPath = Path.Combine(dir, "AlignAxesDucts.png");
                if (!File.Exists(logoPath)) return null;
                BitmapImage bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(logoPath, UriKind.Absolute);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        private static void ApplyLogo(System.Windows.Window win)
        {
            BitmapImage logo = LoadLogo();
            System.Windows.Controls.Image img =
                (System.Windows.Controls.Image)win.FindName("LogoImage");
            if (logo != null)
            {
                img.Source = logo;
                win.Icon = logo;
            }
            else
            {
                img.Visibility = System.Windows.Visibility.Collapsed;
            }
        }

        private static void SetOwner(System.Windows.Window win)
        {
            try
            {
                new WindowInteropHelper(win).Owner = Process.GetCurrentProcess().MainWindowHandle;
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // Message window (same dark style as the action panel)
        // ------------------------------------------------------------------
        private const string MessageXaml = @"
<Window xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
        xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml""
        WindowStyle=""None"" AllowsTransparency=""True"" Background=""Transparent""
        ResizeMode=""NoResize"" SizeToContent=""Height"" Width=""460"" Topmost=""True""
        ShowInTaskbar=""False"" WindowStartupLocation=""CenterScreen""
        FontFamily=""Segoe UI"">
  <Window.Resources>
    <Style x:Key=""FlatBtn"" TargetType=""Button"">
      <Setter Property=""Background"" Value=""Transparent""/>
      <Setter Property=""Foreground"" Value=""#D0D6DD""/>
      <Setter Property=""BorderThickness"" Value=""0""/>
      <Setter Property=""Focusable"" Value=""False""/>
      <Setter Property=""Cursor"" Value=""Hand""/>
      <Setter Property=""Template"">
        <Setter.Value>
          <ControlTemplate TargetType=""Button"">
            <Border x:Name=""Bd"" Background=""{TemplateBinding Background}"" CornerRadius=""4"">
              <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property=""IsMouseOver"" Value=""True"">
                <Setter TargetName=""Bd"" Property=""Background"" Value=""#38414B""/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
  </Window.Resources>
  <Border Background=""#1E2227"" BorderBrush=""#3A424C"" BorderThickness=""1"" CornerRadius=""6"">
    <Grid>
      <Grid.RowDefinitions>
        <RowDefinition Height=""28""/>
        <RowDefinition Height=""Auto""/>
        <RowDefinition Height=""Auto""/>
      </Grid.RowDefinitions>

      <Border x:Name=""Header"" Grid.Row=""0"" Background=""#2B3139"" CornerRadius=""5,5,0,0"">
        <Grid>
          <StackPanel Orientation=""Horizontal"" VerticalAlignment=""Center"" Margin=""8,0,0,0"">
            <Image x:Name=""LogoImage"" Width=""16"" Height=""16"" Margin=""0,0,6,0""
                   RenderOptions.BitmapScalingMode=""HighQuality""/>
            <TextBlock x:Name=""TitleText"" Text=""Align Axes Ducts"" Foreground=""#E6EAEE""
                       FontSize=""11"" FontWeight=""SemiBold"" VerticalAlignment=""Center""/>
          </StackPanel>
          <Button x:Name=""CloseButton"" Style=""{StaticResource FlatBtn}"" Content=""&#x2715;""
                  Width=""28"" Height=""22"" HorizontalAlignment=""Right"" Margin=""0,0,3,0""
                  FontSize=""11""/>
        </Grid>
      </Border>

      <StackPanel Grid.Row=""1"" Margin=""14,12,14,4"">
        <TextBlock x:Name=""HeadingText"" Foreground=""#E6EAEE"" FontSize=""13""
                   FontWeight=""SemiBold"" TextWrapping=""Wrap""/>
        <TextBox x:Name=""BodyText"" IsReadOnly=""True"" TextWrapping=""Wrap""
                 Background=""Transparent"" BorderThickness=""0"" Foreground=""#B8C0C9""
                 FontSize=""11"" Margin=""0,8,0,0"" MaxHeight=""300""
                 VerticalScrollBarVisibility=""Auto"" Padding=""0""
                 CaretBrush=""#B8C0C9"" SelectionBrush=""#4A5563""/>
      </StackPanel>

      <Button x:Name=""OkButton"" Grid.Row=""2"" Style=""{StaticResource FlatBtn}""
              Background=""#272D34"" Width=""110"" Height=""30"" Margin=""14,8,14,12""
              HorizontalAlignment=""Right"">
        <StackPanel Orientation=""Horizontal"">
          <TextBlock Text=""Close"" Foreground=""#E6EAEE"" FontWeight=""SemiBold"" FontSize=""11""/>
          <TextBlock Text=""  Esc"" Foreground=""#7C8793"" FontSize=""9"" VerticalAlignment=""Center""/>
        </StackPanel>
      </Button>
    </Grid>
  </Border>
</Window>";

        private static void ShowMessagePanel(string heading, string body)
        {
            System.Windows.Window win = (System.Windows.Window)XamlReader.Parse(MessageXaml);

            ((System.Windows.Controls.TextBlock)win.FindName("HeadingText")).Text = heading;
            ((System.Windows.Controls.TextBox)win.FindName("BodyText")).Text = body;

            ApplyLogo(win);
            SetOwner(win);

            bool closed = false;
            Action close = () =>
            {
                if (closed) return;
                closed = true;
                win.Close();
            };

            ((System.Windows.Controls.Button)win.FindName("OkButton")).Click += (s, e) => close();
            ((System.Windows.Controls.Button)win.FindName("CloseButton")).Click += (s, e) => close();

            ((System.Windows.Controls.Border)win.FindName("Header")).MouseLeftButtonDown +=
                (s, e) =>
                {
                    try { win.DragMove(); } catch { }
                };

            win.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Escape ||
                    e.Key == System.Windows.Input.Key.Enter)
                {
                    e.Handled = true;
                    close();
                }
            };

            win.Loaded += (s, e) => win.Activate();
            win.ShowDialog();
        }

        // ------------------------------------------------------------------
        // Revert window (same dark style): shown only when Revit raised an error
        // ------------------------------------------------------------------
        private const string RevertXaml = @"
<Window xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
        xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml""
        WindowStyle=""None"" AllowsTransparency=""True"" Background=""Transparent""
        ResizeMode=""NoResize"" SizeToContent=""Height"" Width=""460"" Topmost=""True""
        ShowInTaskbar=""False"" WindowStartupLocation=""CenterScreen""
        FontFamily=""Segoe UI"">
  <Window.Resources>
    <Style x:Key=""FlatBtn"" TargetType=""Button"">
      <Setter Property=""Background"" Value=""Transparent""/>
      <Setter Property=""Foreground"" Value=""#D0D6DD""/>
      <Setter Property=""BorderThickness"" Value=""0""/>
      <Setter Property=""Focusable"" Value=""False""/>
      <Setter Property=""Cursor"" Value=""Hand""/>
      <Setter Property=""Template"">
        <Setter.Value>
          <ControlTemplate TargetType=""Button"">
            <Border x:Name=""Bd"" Background=""{TemplateBinding Background}"" CornerRadius=""4"">
              <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property=""IsMouseOver"" Value=""True"">
                <Setter TargetName=""Bd"" Property=""Background"" Value=""#38414B""/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
  </Window.Resources>
  <Border Background=""#1E2227"" BorderBrush=""#3A424C"" BorderThickness=""1"" CornerRadius=""6"">
    <Grid>
      <Grid.RowDefinitions>
        <RowDefinition Height=""28""/>
        <RowDefinition Height=""Auto""/>
        <RowDefinition Height=""Auto""/>
      </Grid.RowDefinitions>

      <Border x:Name=""Header"" Grid.Row=""0"" Background=""#2B3139"" CornerRadius=""5,5,0,0"">
        <Grid>
          <StackPanel Orientation=""Horizontal"" VerticalAlignment=""Center"" Margin=""8,0,0,0"">
            <Image x:Name=""LogoImage"" Width=""16"" Height=""16"" Margin=""0,0,6,0""
                   RenderOptions.BitmapScalingMode=""HighQuality""/>
            <TextBlock Text=""Align Axes Ducts"" Foreground=""#E6EAEE""
                       FontSize=""11"" FontWeight=""SemiBold"" VerticalAlignment=""Center""/>
          </StackPanel>
          <Button x:Name=""CloseButton"" Style=""{StaticResource FlatBtn}"" Content=""&#x2715;""
                  Width=""28"" Height=""22"" HorizontalAlignment=""Right"" Margin=""0,0,3,0""
                  FontSize=""11""/>
        </Grid>
      </Border>

      <StackPanel Grid.Row=""1"" Margin=""14,12,14,4"">
        <TextBlock x:Name=""HeadingText"" Foreground=""#E6EAEE"" FontSize=""13""
                   FontWeight=""SemiBold"" TextWrapping=""Wrap""/>
        <TextBox x:Name=""BodyText"" IsReadOnly=""True"" TextWrapping=""Wrap""
                 Background=""Transparent"" BorderThickness=""0"" Foreground=""#B8C0C9""
                 FontSize=""11"" Margin=""0,8,0,0"" MaxHeight=""300""
                 VerticalScrollBarVisibility=""Auto"" Padding=""0""
                 CaretBrush=""#B8C0C9"" SelectionBrush=""#4A5563""/>
      </StackPanel>

      <StackPanel Grid.Row=""2"" Orientation=""Horizontal"" HorizontalAlignment=""Right""
                  Margin=""14,8,14,12"">
        <Button x:Name=""KeepButton"" Style=""{StaticResource FlatBtn}""
                Background=""#272D34"" Width=""110"" Height=""30"" Margin=""0,0,8,0"">
          <StackPanel Orientation=""Horizontal"">
            <TextBlock Text=""Keep"" Foreground=""#E6EAEE"" FontWeight=""SemiBold"" FontSize=""11""/>
            <TextBlock Text=""  Esc"" Foreground=""#7C8793"" FontSize=""9"" VerticalAlignment=""Center""/>
          </StackPanel>
        </Button>
        <Button x:Name=""RevertButton"" Style=""{StaticResource FlatBtn}""
                Background=""#3B2A2C"" Width=""110"" Height=""30"">
          <StackPanel Orientation=""Horizontal"">
            <TextBlock Text=""Revert"" Foreground=""#F2B8BA"" FontWeight=""SemiBold"" FontSize=""11""/>
            <TextBlock Text=""  Enter"" Foreground=""#9C7C7E"" FontSize=""9"" VerticalAlignment=""Center""/>
          </StackPanel>
        </Button>
      </StackPanel>
    </Grid>
  </Border>
</Window>";

        /// <summary>
        /// Asks whether to revert everything the command did. Returns true to revert
        /// (Enter / Revert button), false to keep the current result (Esc / Keep / X).
        /// </summary>
        private static bool ShowRevertPanel(string revitMessage)
        {
            System.Windows.Window win = (System.Windows.Window)XamlReader.Parse(RevertXaml);

            string body = string.IsNullOrEmpty(revitMessage) ? "" : "Revit reported: " + revitMessage.Trim() + "\n\n";
            body += "Do you want to revert everything this command just did? " +
                    "Revert restores the model to how it was before the command " +
                    "(the same as pressing Ctrl+Z back to that point). " +
                    "Keep leaves the current result.";

            ((System.Windows.Controls.TextBlock)win.FindName("HeadingText")).Text =
                "Revit could not apply the change";
            ((System.Windows.Controls.TextBox)win.FindName("BodyText")).Text = body;

            ApplyLogo(win);
            SetOwner(win);

            bool revert = false;
            bool closed = false;
            Action<bool> finish = result =>
            {
                if (closed) return;
                closed = true;
                revert = result;
                win.Close();
            };

            ((System.Windows.Controls.Button)win.FindName("RevertButton")).Click += (s, e) => finish(true);
            ((System.Windows.Controls.Button)win.FindName("KeepButton")).Click += (s, e) => finish(false);
            ((System.Windows.Controls.Button)win.FindName("CloseButton")).Click += (s, e) => finish(false);

            ((System.Windows.Controls.Border)win.FindName("Header")).MouseLeftButtonDown +=
                (s, e) =>
                {
                    try { win.DragMove(); } catch { }
                };

            win.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter)
                {
                    e.Handled = true;
                    finish(true);
                }
                else if (e.Key == System.Windows.Input.Key.Escape)
                {
                    e.Handled = true;
                    finish(false);
                }
            };

            win.Loaded += (s, e) => win.Activate();
            win.ShowDialog();
            return revert;
        }

        // ------------------------------------------------------------------
        // Compact floating dark panel
        // ------------------------------------------------------------------
        private const string PanelXaml = @"
<Window xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
        xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml""
        WindowStyle=""None"" AllowsTransparency=""True"" Background=""Transparent""
        ResizeMode=""NoResize"" SizeToContent=""WidthAndHeight"" Topmost=""True""
        ShowInTaskbar=""False"" WindowStartupLocation=""CenterScreen""
        FontFamily=""Segoe UI"">
  <Window.Resources>
    <Style x:Key=""FlatBtn"" TargetType=""Button"">
      <Setter Property=""Background"" Value=""Transparent""/>
      <Setter Property=""Foreground"" Value=""#D0D6DD""/>
      <Setter Property=""BorderThickness"" Value=""0""/>
      <Setter Property=""Focusable"" Value=""False""/>
      <Setter Property=""Cursor"" Value=""Hand""/>
      <Setter Property=""Template"">
        <Setter.Value>
          <ControlTemplate TargetType=""Button"">
            <Border x:Name=""Bd"" Background=""{TemplateBinding Background}"" CornerRadius=""4"">
              <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center""/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property=""IsMouseOver"" Value=""True"">
                <Setter TargetName=""Bd"" Property=""Background"" Value=""#38414B""/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
  </Window.Resources>
  <Border Background=""#1E2227"" BorderBrush=""#3A424C"" BorderThickness=""1""
          CornerRadius=""6"" Width=""230"">
    <Grid>
      <Grid.RowDefinitions>
        <RowDefinition Height=""28""/>
        <RowDefinition Height=""Auto""/>
      </Grid.RowDefinitions>

      <Border x:Name=""Header"" Grid.Row=""0"" Background=""#2B3139"" CornerRadius=""5,5,0,0"">
        <Grid>
          <StackPanel Orientation=""Horizontal"" VerticalAlignment=""Center"" Margin=""8,0,0,0"">
            <Image x:Name=""LogoImage"" Width=""16"" Height=""16"" Margin=""0,0,6,0""
                   RenderOptions.BitmapScalingMode=""HighQuality""/>
            <TextBlock Text=""Align Axes Ducts"" Foreground=""#E6EAEE"" FontSize=""11""
                       FontWeight=""SemiBold"" VerticalAlignment=""Center""/>
          </StackPanel>
          <Button x:Name=""CloseButton"" Style=""{StaticResource FlatBtn}"" Content=""&#x2715;""
                  Width=""28"" Height=""22"" HorizontalAlignment=""Right"" Margin=""0,0,3,0""
                  FontSize=""11""/>
        </Grid>
      </Border>

      <Grid Grid.Row=""1"" Margin=""6"">
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width=""*""/>
          <ColumnDefinition Width=""*""/>
        </Grid.ColumnDefinitions>

        <Button x:Name=""ConnectButton"" Grid.Column=""0"" Style=""{StaticResource FlatBtn}""
                Background=""#272D34"" Margin=""3"" Height=""64"">
          <StackPanel>
            <Viewbox Width=""22"" Height=""22"">
              <Canvas Width=""24"" Height=""24"">
                <Path Data=""M2,12 H9 M9,6 V18 M22,12 H15 M15,6 V18 M10.5,12 H13.5""
                      Stroke=""#4CC38A"" StrokeThickness=""2"" StrokeStartLineCap=""Round""
                      StrokeEndLineCap=""Round""/>
              </Canvas>
            </Viewbox>
            <TextBlock Text=""Connect"" Foreground=""#E6EAEE"" FontWeight=""SemiBold""
                       FontSize=""11"" HorizontalAlignment=""Center"" Margin=""0,3,0,0""/>
            <TextBlock Text=""Enter / Space"" Foreground=""#7C8793"" FontSize=""8.5""
                       HorizontalAlignment=""Center""/>
          </StackPanel>
        </Button>

        <Button x:Name=""LeaveButton"" Grid.Column=""1"" Style=""{StaticResource FlatBtn}""
                Background=""#272D34"" Margin=""3"" Height=""64"">
          <StackPanel>
            <Viewbox Width=""22"" Height=""22"">
              <Canvas Width=""24"" Height=""24"">
                <Ellipse Canvas.Left=""2"" Canvas.Top=""2"" Width=""20"" Height=""20""
                         Stroke=""#E5484D"" StrokeThickness=""2""/>
                <Line X1=""5.5"" Y1=""5.5"" X2=""18.5"" Y2=""18.5"" Stroke=""#E5484D""
                      StrokeThickness=""2"" StrokeStartLineCap=""Round""
                      StrokeEndLineCap=""Round""/>
              </Canvas>
            </Viewbox>
            <TextBlock Text=""Leave"" Foreground=""#E6EAEE"" FontWeight=""SemiBold""
                       FontSize=""11"" HorizontalAlignment=""Center"" Margin=""0,3,0,0""/>
            <TextBlock Text=""Esc"" Foreground=""#7C8793"" FontSize=""8.5""
                       HorizontalAlignment=""Center""/>
          </StackPanel>
        </Button>
      </Grid>
    </Grid>
  </Border>
</Window>";

        /// <summary>Shows the panel and returns "connect" or "leave".</summary>
        private static string ShowActionPanel()
        {
            System.Windows.Window win = (System.Windows.Window)XamlReader.Parse(PanelXaml);
            string action = "leave";
            bool done = false;
            bool active = false;

            ApplyLogo(win);
            SetOwner(win);

            Action<string> finish = result =>
            {
                if (done) return;
                done = true;
                action = result;
                win.Close();
            };

            ((System.Windows.Controls.Button)win.FindName("ConnectButton")).Click +=
                (s, e) => finish("connect");
            ((System.Windows.Controls.Button)win.FindName("LeaveButton")).Click +=
                (s, e) => finish("leave");
            ((System.Windows.Controls.Button)win.FindName("CloseButton")).Click +=
                (s, e) => finish("leave");

            ((System.Windows.Controls.Border)win.FindName("Header")).MouseLeftButtonDown +=
                (s, e) =>
                {
                    try { win.DragMove(); } catch { }
                };

            win.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter ||
                    e.Key == System.Windows.Input.Key.Space)
                {
                    e.Handled = true;
                    finish("connect");
                }
                else if (e.Key == System.Windows.Input.Key.Escape)
                {
                    e.Handled = true;
                    finish("leave");
                }
            };

            win.Activated += (s, e) => active = true;
            // Losing focus (clicking outside) leaves the ducts aligned.
            win.Deactivated += (s, e) =>
            {
                if (active) finish("leave");
            };
            win.Loaded += (s, e) => win.Activate();

            win.ShowDialog();
            return action;
        }
    }
}