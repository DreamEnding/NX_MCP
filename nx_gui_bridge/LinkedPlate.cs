using System;
using System.Globalization;
using System.IO;
using System.Linq;
using NXOpen;

namespace NxMcp.GuiBridge
{
    internal sealed partial class Executor
    {
        internal sealed class SavedCopy
        {
            internal Part Part;
            internal string Source, Destination;
            internal long Bytes;
            internal DateTime Modified;
        }

        internal SavedCopy PrepareCopy(Part expectedPart)
        {
            var work = WorkPart(true);
            if (!object.ReferenceEquals(expectedPart, work) || work != session.Parts.Display || work.IsModified ||
                work.ComponentAssembly.RootComponent != null || unsafeParts.Contains(PartId(work)) ||
                !Path.IsPathRooted(work.FullPath) ||
                !string.Equals(Path.GetExtension(work.FullPath), ".prt", StringComparison.OrdinalIgnoreCase))
                throw Invalid(UiText.Pick("只能复制已保存、无未保存修改的独立工作部件。",
                    "Use a saved standalone work part without pending changes."));
            var source = new FileInfo(workspace.EnsureInside(work.FullPath));
            if (!source.Exists || source.Length == 0) throw Invalid("Missing or empty saved part");
            var name = Path.GetFileNameWithoutExtension(source.Name) + "-review-" +
                DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0,8) + ".prt";
            return new SavedCopy { Part = work, Source = source.FullName, Bytes = source.Length,
                Modified = source.LastWriteTimeUtc, Destination = Path.Combine(source.DirectoryName, name) };
        }

        internal string WriteCopy(SavedCopy request)
        {
            var current = PrepareCopy(request.Part);
            var destination = workspace.EnsureInside(request.Destination);
            if (current.Source != request.Source || current.Modified != request.Modified ||
                current.Bytes != request.Bytes || File.Exists(destination) || Directory.Exists(destination))
                throw Invalid(UiText.Pick("源文件已变化或目标已存在。", "Source changed or destination exists."));
            var stage = workspace.EnsureInside(destination + "." + Guid.NewGuid().ToString("N") + ".tmp");
            bool staged = false;
            try
            {
                using (var input = File.OpenRead(current.Source))
                using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    staged = true;
                    input.CopyTo(output);
                    if (output.Length != current.Bytes || File.GetLastWriteTimeUtc(current.Source) != current.Modified)
                        throw Invalid("Source changed during copy");
                }
                File.Move(stage, destination);
                staged = false;
                RecordFile(UiText.Pick("检查副本", "Review copy"), destination);
                return destination;
            }
            finally { if (staged) File.Delete(stage); }
        }

        private static void LinkPlate(Part work, Sketch sketch, PlatePlan plan)
        {
            var originProperty = typeof(Sketch).GetProperty("OriginPoint");
            var origin = originProperty == null ? null : originProperty.GetValue(sketch, null) as Point;
            if (origin == null) throw Invalid(UiText.Pick(
                "此版本或草图缺少原点，无法关联尺寸。", "The sketch origin is unavailable on this build."));
            var unit = work.UnitCollection.GetBase("Length");
            foreach (var pair in Dimensions(plan))
                work.Expressions.CreateWithUnits(pair.Key + "=" + pair.Value.ToString("R", CultureInfo.InvariantCulture), unit);
            var lines = sketch.GetAllGeometry().OfType<Line>().ToArray();
            if (lines.Length != 4) throw Invalid("Expected the four plate edges");
            for (int i = 0; i < 4; i++)
            {
                var next = lines.Single(l => l.StartPoint.X == lines[i].EndPoint.X &&
                    l.StartPoint.Y == lines[i].EndPoint.Y);
                sketch.CreateCoincidentConstraint(
                    new Sketch.ConstraintGeometry { Geometry = lines[i], PointType = Sketch.ConstraintPointType.EndVertex },
                    new Sketch.ConstraintGeometry { Geometry = next, PointType = Sketch.ConstraintPointType.StartVertex });
                var edge = new Sketch.ConstraintGeometry { Geometry = lines[i] };
                if (lines[i].StartPoint.Y == lines[i].EndPoint.Y) sketch.CreateHorizontalConstraint(edge);
                else sketch.CreateVerticalConstraint(edge);
            }
            var bottom = lines.Single(l => l.StartPoint.Y == l.EndPoint.Y && l.StartPoint.Y < 0);
            var right = lines.Single(l => l.StartPoint.X == l.EndPoint.X && l.StartPoint.X > 0);
            var zero = new Sketch.DimensionGeometry { Geometry = origin, AssocType = Sketch.AssocType.StartPoint };
            var corner = new Sketch.DimensionGeometry { Geometry = bottom, AssocType = Sketch.AssocType.StartPoint };
            Drive(sketch, corner, new Sketch.DimensionGeometry { Geometry = bottom, AssocType = Sketch.AssocType.EndPoint },
                true, "nxp_length", 0, -plan.Y);
            Drive(sketch, new Sketch.DimensionGeometry { Geometry = right, AssocType = Sketch.AssocType.StartPoint },
                new Sketch.DimensionGeometry { Geometry = right, AssocType = Sketch.AssocType.EndPoint },
                false, "nxp_width", plan.X, 0);
            Drive(sketch, corner, zero, true, "nxp_length/2", -plan.X/4, -plan.Y*0.75);
            Drive(sketch, corner, zero, false, "nxp_width/2", -plan.X*0.75, -plan.Y/4);
            if (plan.Diameter > 0)
            {
                foreach (double x in new[] { -plan.OffsetX, plan.OffsetX })
                foreach (double y in new[] { -plan.OffsetY, plan.OffsetY })
                {
                    var center = ModelPoint(sketch.Origin, sketch.Orientation.Element, x, y);
                    var circle = work.Curves.CreateArc(center, sketch.Orientation, plan.Diameter / 2, 0, 2*Math.PI);
                    sketch.AddGeometry(circle, Sketch.InferConstraintsOption.InferNoConstraints);
                    var point = new Sketch.DimensionGeometry { Geometry = circle, AssocType = Sketch.AssocType.ArcCenter };
                    Drive(sketch, x < 0 ? point : zero, x < 0 ? zero : point, true, "nxp_length/2-nxp_margin", x/2, y);
                    Drive(sketch, y < 0 ? point : zero, y < 0 ? zero : point, false, "nxp_width/2-nxp_margin", x, y/2);
                    var dim = sketch.CreateDiameterDimension(new Sketch.DimensionGeometry { Geometry = circle, AssocType = Sketch.AssocType.None },
                        new Point3d(x + plan.Diameter, y + plan.Diameter, 0), null, Sketch.DimensionOption.CreateAsDriving);
                    dim.AssociatedExpression.RightHandSide = "nxp_diameter";
                }
            }
            sketch.Update();
            CheckConstraints(sketch);
        }

        private static void Drive(Sketch sketch, Sketch.DimensionGeometry start, Sketch.DimensionGeometry end,
            bool horizontal, string formula, double x, double y)
        {
            var dim = sketch.CreateDimension(horizontal ? Sketch.ConstraintType.HorizontalDim :
                Sketch.ConstraintType.VerticalDim, start, end, new Point3d(x,y,0), null,
                Sketch.DimensionOption.CreateAsDriving);
            dim.AssociatedExpression.RightHandSide = formula;
        }

        private static void CheckConstraints(Sketch sketch)
        {
            sketch.CalculateStatus();
            int remaining;
            var status = sketch.GetStatus(out remaining);
            if (status != Sketch.Status.WellConstrained || remaining != 0)
                throw Invalid("Sketch: " + status + ", DOF: " + remaining);
        }

        private static System.Collections.Generic.Dictionary<string, double> Dimensions(PlatePlan plan)
        {
            var values = new System.Collections.Generic.Dictionary<string, double> {
                { "nxp_length", plan.X }, { "nxp_width", plan.Y }, { "nxp_thickness", plan.Z } };
            if (plan.Diameter > 0)
            {
                values.Add("nxp_diameter", plan.Diameter);
                values.Add("nxp_margin", plan.Margin);
            }
            return values;
        }

        internal string ResizePlate(Tag expectedPart, PlatePlan previous, PlatePlan next)
        {
            var work = WorkPart(true);
            var task = plateTask;
            string id = PartId(work);
            if (work.Tag != expectedPart || work != session.Parts.Display || task == null ||
                previous == null || !previous.Linked || task.Plan != previous || next == null || !next.Linked ||
                (previous.Diameter > 0) != (next.Diameter > 0) || !work.IsModified || unsafeParts.Contains(id) ||
                work.PartUnits != BasePart.Units.Millimeters || work.ComponentAssembly.RootComponent != null ||
                session.ActiveSketch != null || !task.After.Matches(work) || !session.DoesUndoMarkExist(task.Mark, null) ||
                !session.NewestVisibleUndoMark.Equals(task.Mark))
                throw Invalid(UiText.Pick("模型或参数已变化，请重新检查。", "Model or parameters changed. Inspect again."));
            workspace.EnsureInside(work.FullPath);
            var bodies = work.Bodies.ToArray();
            VerifyPlate(work, bodies, previous);
            if (bodies[0].Tag != task.Body) throw Invalid("Plate body changed");
            var mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "NX Copilot: Resize plate");
            try
            {
                var original = Dimensions(previous);
                var expressions = work.Expressions.ToArray();
                foreach (var item in Dimensions(next))
                {
                    if (original[item.Key] == item.Value) continue;
                    var expr = expressions.Single(e => e.Name == item.Key);
                    expr.RightHandSide = item.Value.ToString("R", CultureInfo.InvariantCulture);
                }
                if (session.UpdateManager.DoUpdate(mark) != 0) throw Invalid("NX update failed");
                var sketch = work.Sketches.ToArray().Single();
                sketch.Activate(Sketch.ViewReorient.False);
                try { CheckConstraints(sketch); }
                finally { sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model); }
                var report = VerifyPlate(work, work.Bodies.ToArray(), next);
                var after = new PlateState(work);
                session.DeleteUndoMark(mark, null);
                task.After = after;
                task.Plan = next;
                task.Changes.Add("→ " + next.DimensionsText() + Environment.NewLine + report);
                objects.InvalidatePart(id);
                return UiText.Pick("改参核验通过，未保存。", "Resize verified, unsaved. ") + report;
            }
            catch (Exception error)
            {
                Rollback(mark, error, id);
                try
                {
                    if (!task.After.Matches(work)) throw Invalid("Model state changed");
                    VerifyPlate(work, work.Bodies.ToArray(), previous);
                }
                catch
                {
                    unsafeParts.Add(id);
                    throw Invalid(UiText.Pick("恢复未确认，已禁止写入。", "Recovery unverified. Writes blocked."));
                }
                throw Invalid(UiText.Pick("改参失败，已恢复原尺寸。", "Resize failed. Original dimensions restored. ") + error.Message);
            }
        }
    }
}
