using System;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using NXOpen;

namespace NxMcp.GuiBridge
{
    internal sealed partial class Executor
    {
        internal sealed class HoleTarget
        {
            internal PlateState State;
            internal Tag Face, Body;
            internal Tag[] Faces;
            internal string Name;
            internal double[] Bounds;
        }

        internal HoleTarget SelectedTop()
        {
            Part work = WorkPart(true);
            var manager = UI.GetUI().SelectionManager;
            Face face = manager.GetNumSelectedObjects() == 1 ? manager.GetSelectedTaggedObject(0) as Face : null;
            if (face == null || face.IsOccurrence || face.OwningPart != work ||
                face.SolidFaceType != Face.FaceType.Planar || work != session.Parts.Display ||
                work.PartUnits != BasePart.Units.Millimeters || work.ComponentAssembly.RootComponent != null ||
                session.ActiveSketch != null || !DefaultFrame(work))
                throw Invalid(UiText.Pick("请在默认 WCS 下选择毫米制独立底板顶面。",
                    "Select a standalone mm plate top face with the default WCS."));
            workspace.EnsureInside(work.FullPath);
            SyncUndoPart(PartId(work));
            if (undoMarks.Count != 0 || unsafeParts.Contains(PartId(work)))
                throw Invalid(UiText.Pick("请先处理待撤销的操作或恢复部件。", "Resolve pending MCP undo or recovery first."));
            Body body = face.GetBody();
            var min = new double[3];
            double[] size;
            PanelMeasurement.Read(work, new[] { body }, out size, min);
            if (size == null || PlateFace(body, min[2] + size[2]).Tag != face.Tag)
                throw Invalid(UiText.Pick("请选择唯一的水平顶面。", "Select the unique horizontal top face."));
            return new HoleTarget {
                State = new PlateState(work), Face = face.Tag, Body = body.Tag, Name = work.Leaf,
                Bounds = min.Concat(size).ToArray(),
                Faces = body.GetFaces().Select(f => f.Tag).OrderBy(t => t).ToArray()
            };
        }

        internal string DrillSelected(HoleTarget target, double x, double y, double diameter)
        {
            var current = SelectedTop();
            Part work = WorkPart(true);
            if (current.Face != target.Face || current.Body != target.Body ||
                !current.Faces.SequenceEqual(target.Faces) || !current.Bounds.SequenceEqual(target.Bounds) ||
                !target.State.Matches(work))
                throw Invalid(UiText.Pick("选择或模型已变化，请重新选择。", "Selection or model changed. Select again."));
            var body = work.Bodies.ToArray().Single(b => b.Tag == target.Body);
            var reference = Reference(body, "body", work, "Body");
            Execute("nx_through_hole", Result("body_id", reference["id"], "center", Result("x", x, "y", y),
                "diameter", diameter));
            // The panel owns this edit. A remote undo must not consume its mark.
            undoMarks.Clear();
            plateTask = null;
            return UiText.Pick("通孔已核验，未保存。请用 NX 撤销。", "Hole verified, unsaved. Use NX Undo.");
        }
    }

    internal sealed class HoleDialog : Form
    {
        private readonly TextBox[] inputs = { new TextBox(), new TextBox(), new TextBox() };
        internal readonly double[] Values = new double[3];

        internal HoleDialog(Executor.HoleTarget target)
        {
            Text = UiText.Pick("顶面通孔", "Top face through hole");
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(12) };
            var v = target.Bounds;
            string text = string.Format(CultureInfo.InvariantCulture, UiText.Pick(
                "{0} · 顶面法向 +Z · 绝对坐标 mm\nX [{1:G8}, {2:G8}]  Y [{3:G8}, {4:G8}]  Z {5:G8}\n沿 −Z 贯穿至底面，不自动保存。",
                "{0} · Normal +Z · Absolute mm\nX [{1:G8}, {2:G8}]  Y [{3:G8}, {4:G8}]  Z {5:G8}\nCut along −Z to the bottom. No automatic save."),
                target.Name, v[0], v[0]+v[3], v[1], v[1]+v[4], v[2]+v[5]);
            var header = new Label { Text = text, AutoSize = true, UseMnemonic = false };
            grid.Controls.Add(header, 0, 0);
            grid.SetColumnSpan(header, 2);
            for (int i = 0; i < 3; i++)
            {
                string name = i == 2 ? UiText.Pick("孔径 Ø", "Diameter Ø") : (i == 0 ? "X" : "Y");
                grid.Controls.Add(new Label { Text = name, AutoSize = true }, 0, i+1);
                inputs[i].AccessibleName = name;
                inputs[i].Dock = DockStyle.Fill;
                grid.Controls.Add(inputs[i], 1, i+1);
            }
            var cancel = new Button { Text = UiText.Pick("取消", "Cancel"), DialogResult = DialogResult.Cancel };
            var create = new Button { Text = UiText.Pick("确认创建通孔", "Create through hole"), AutoSize = true };
            create.Click += delegate {
                for (int i = 0; i < 3; i++)
                {
                    if (!double.TryParse(inputs[i].Text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out Values[i]) || double.IsInfinity(Values[i]) ||
                        double.IsNaN(Values[i]) || (i == 2 && Values[i] <= 0))
                    {
                        inputs[i].Focus();
                        MessageBox.Show(this, UiText.Pick("请填写有效坐标和正孔径。", "Enter coordinates and a positive diameter."));
                        return;
                    }
                }
                DialogResult = DialogResult.OK;
            };
            CancelButton = cancel;
            grid.Controls.Add(cancel, 0, 4);
            grid.Controls.Add(create, 1, 4);
            Controls.Add(grid);
        }
    }
}
