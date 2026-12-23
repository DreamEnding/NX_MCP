using System;
using System.Collections.Generic;
using NXOpen;
using NXOpen.UF;

namespace NxMcp.GuiBridge
{
    internal sealed partial class MainThreadDispatcher
    {
        internal Executor PanelExecutor;

        // Called only by the panel on the NX thread. Keep the entire workflow exclusive,
        // including when NX pumps Windows messages during sketch activation.
        internal string RunPlate(Tag expectedPart, PlatePlan plan, bool undo)
        {
            if (stopping || executing) throw Unavailable();
            var uf = UFSession.GetUFSession();
            if (uf.Ui.LockUgAccess(UFConstants.UF_UI_FROM_CUSTOM) != UFConstants.UF_UI_LOCK_SET)
                throw new InvalidOperationException(UiText.Pick(
                    "NX 正忙，请结束当前命令后再试。",
                    "NX is busy. Finish the current command and try again."));
            executing = true;
            try
            {
                return PanelExecutor.RunPlate(expectedPart, plan, undo);
            }
            finally
            {
                Unlock(uf);
                executing = false;
                if (callCompleted != null) callCompleted();
            }
        }
    }

    internal sealed partial class Executor
    {
        private Session.UndoMarkId plateMark;
        private Tag platePart = Tag.Null;
        private Tag plateBody;
        private int plateFeatureCount;

        private static void DrawHoles(Part work, Sketch sketch, PlatePlan plan)
        {
            foreach (double x in new[] { -plan.OffsetX, plan.OffsetX })
            foreach (double y in new[] { -plan.OffsetY, plan.OffsetY })
            {
                var center = ModelPoint(sketch.Origin, sketch.Orientation.Element, x, y);
                var circle = work.Curves.CreateArc(center, sketch.Orientation,
                    plan.Diameter / 2, 0, 2 * Math.PI);
                sketch.AddGeometry(circle, Sketch.InferConstraintsOption.InferNoConstraints);
            }
        }

        private static void VerifyHoles(Body body, PlatePlan plan)
        {
            int found = 0;
            foreach (Face face in body.GetFaces())
            {
                if (face.SolidFaceType != Face.FaceType.Cylindrical) continue;
                int type, normal;
                double radius, extra;
                var point = new double[3];
                var axis = new double[3];
                var box = new double[6];
                UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out type, point, axis,
                    box, out radius, out extra, out normal);
                int index = plan.HoleIndex(point[0], point[1], radius);
                if (index < 0 || Math.Abs(Math.Abs(axis[2]) - 1) > 1e-8 ||
                    Math.Abs(box[2]) > 1e-6 || Math.Abs(box[5] - plan.Z) > 1e-6)
                    throw Invalid(UiText.Pick(
                        "孔径、孔位或贯穿深度与方案不符。",
                        "Hole diameter, location or depth differs from the plan."));
                // NX can split a single cylindrical wall into multiple faces.
                found |= 1 << index;
            }
            if (found != 15) throw Invalid(UiText.Pick(
                "未检测到四个指定位置的通孔。",
                "Four through holes were not found at the specified locations."));
        }

        private static bool DefaultFrame(Part work)
        {
            var origin = work.WCS.Origin;
            var m = work.WCS.CoordinateSystem.Orientation.Element;
            return origin.X == 0 && origin.Y == 0 && origin.Z == 0 &&
                m.Xx == 1 && m.Yy == 1 && m.Zz == 1 &&
                m.Xy == 0 && m.Xz == 0 && m.Yx == 0 && m.Yz == 0 && m.Zx == 0 && m.Zy == 0;
        }

        internal string RunPlate(Tag expectedPart, PlatePlan plan, bool undo)
        {
            var work = WorkPart(true);
            if (work.Tag != expectedPart || session.Parts.Display != work ||
                work.PartUnits != BasePart.Units.Millimeters || work.ComponentAssembly.RootComponent != null)
                throw Invalid(UiText.Pick(
                    "请确认当前显示的是原来的毫米制独立工作部件。",
                    "Display the original standalone work part in millimeters."));
            workspace.EnsureInside(work.FullPath);
            string id = PartId(work);
            SyncUndoPart(id);
            if (unsafeParts.Contains(id)) throw Invalid(UiText.Pick(
                "此部件需要恢复，已禁止写入。",
                "Writes blocked. This part needs recovery."));

            var bodies = work.Bodies.ToArray();
            if (undo)
            {
                if (platePart != work.Tag || !work.IsModified || bodies.Length != 1 ||
                    bodies[0].Tag != plateBody || work.Features.ToArray().Length != plateFeatureCount ||
                    !session.DoesUndoMarkExist(plateMark, null) ||
                    !session.NewestVisibleUndoMark.Equals(plateMark))
                    throw Invalid(UiText.Pick(
                        "模型或撤销记录已变化，已取消撤销。请检查 NX 历史。",
                        "Model or undo history changed. Undo canceled. Check NX history."));
                platePart = Tag.Null;
                session.UndoToMark(plateMark, null);
                objects.InvalidatePart(id);
                session.DeleteUndoMark(plateMark, null);
                return UiText.Pick("已撤销底板，工作部件保持打开。", "Plate undone. The work part remains open.");
            }

            if (plan == null || bodies.Length != 0 || work.Sketches.ToArray().Length != 0 ||
                session.ActiveSketch != null || undoMarks.Count != 0)
                throw Invalid(UiText.Pick(
                    "请使用没有实体、草图或待撤销 MCP 操作的空白部件。",
                    "Use a blank part with no solids, sketches or pending MCP undo steps."));
            if (!DefaultFrame(work)) throw Invalid(UiText.Pick(
                "请先让 WCS 与绝对坐标系重合。",
                "Align the WCS with the absolute coordinate system first."));

            platePart = Tag.Null;
            var mark = session.SetUndoMark(Session.MarkVisibility.Visible, "NX Copilot: Base plate");
            string report;
            try
            {
                var created = CreateSketch(Result("plane", "XY", "name", "Base plate profile"));
                var sketch = ((Dictionary<string, object>)created["object"])["id"];
                SketchRectangle(Result("sketch_id", sketch,
                    "corner1", Result("x", -plan.X / 2, "y", -plan.Y / 2),
                    "corner2", Result("x", plan.X / 2, "y", plan.Y / 2)));
                if (plan.Diameter > 0)
                    DrawHoles(work, ResolveSketch(Result("sketch_id", sketch), work), plan);
                FinishSketch(Result("sketch_id", sketch));
                Extrude(Result("sketch_id", sketch, "distance", plan.Z, "reverse", false));
                bodies = work.Bodies.ToArray();
                if (bodies.Length != 1 || !DefaultFrame(work))
                    throw Invalid(UiText.Pick("实体数量或坐标系与预期不符。", "Unexpected solid count or coordinate system."));
                double[] values;
                var min = new double[3];
                report = PanelMeasurement.Read(work, bodies, out values, min);
                if (!plan.Matches(min, values))
                    throw Invalid(UiText.Pick(
                        "位置、尺寸或体积核验失败。",
                        "Position, size or volume check failed. ") + report);
                if (plan.Diameter > 0)
                {
                    VerifyHoles(bodies[0], plan);
                    report += string.Format(UiText.Pick(
                        "\n4 × Ø{0} mm 通孔，孔心 (±{1}, ±{2}) mm。",
                        "\n4 × Ø{0} mm through holes at (±{1}, ±{2}) mm."),
                        plan.Diameter, plan.OffsetX, plan.OffsetY);
                }
                plateFeatureCount = work.Features.ToArray().Length;
                plateBody = bodies[0].Tag;
                plateMark = mark;
                platePart = work.Tag;
            }
            catch (Exception error)
            {
                Rollback(mark, error, id);
                throw Invalid(UiText.Pick("底板创建失败，已回滚。", "Plate creation failed. Rolled back. ") + error.Message);
            }
            try { work.ModelingViews.WorkView.Fit(); }
            catch (NXException error) { BridgeHost.Log("Plate view fit: " + error.ErrorCode); }
            return UiText.Pick("核验通过，未保存。 ", "Verified. Part not saved. ") + report;
        }
    }
}

namespace NxMcp.GuiBridge
{
    using System.Drawing;
    using System.Windows.Forms;

    internal sealed class PlateForm : Panel
    {
        internal Func<PlatePlan, bool, string> Execute;
        private readonly TextBox length = new TextBox { Text = "100" };
        private readonly TextBox width = new TextBox { Text = "60" };
        private readonly TextBox thickness = new TextBox { Text = "20" };
        private readonly CheckBox holes = new CheckBox { Text = UiText.Pick("四角通孔", "Corner through holes") };
        private readonly TextBox diameter = new TextBox { Enabled = false };
        private readonly TextBox margin = new TextBox { Enabled = false };
        private readonly Label info = new Label();
        private readonly Button action = new Button();
        private readonly Button suggest = new Button();
        private readonly PlateAssistant assistant = new PlateAssistant();
        private PlatePlan confirmed;
        private bool applyingDraft;
        private bool undo;
        private Tag workTag;
        private int revision;
        private string partName;

        internal PlateForm()
        {
            Visible = false;
            Dock = DockStyle.Fill;
            BackColor = Color.White;
            Font = SystemFonts.MessageBoxFont;
            Padding = new Padding(12);
            AutoScroll = true;
            var inputs = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3,
                Height = 4 * Font.Height + 42, RowCount = 4 };
            string[] names = { UiText.Pick("长度 X (mm)", "Length X (mm)"),
                UiText.Pick("宽度 Y (mm)", "Width Y (mm)"),
                UiText.Pick("厚度 Z (mm)", "Thickness Z (mm)"),
                UiText.Pick("孔径 Ø (mm)", "Diameter Ø (mm)"),
                UiText.Pick("孔心边距 (mm)", "Center to edge (mm)") };
            var boxes = new[] { length, width, thickness, diameter, margin };
            holes.Dock = DockStyle.Fill;
            inputs.Controls.Add(holes, 0, 2);
            inputs.SetRowSpan(holes, 2);
            holes.CheckedChanged += delegate {
                diameter.Enabled = margin.Enabled = holes.Checked;
                if (!applyingDraft) assistant.ClearDraft();
                ResetPlan();
            };
            for (int i = 0; i < boxes.Length; i++)
            {
                if (i < 3) inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
                int col = i < 3 ? i : i - 2;
                int row = i < 3 ? 0 : 2;
                inputs.Controls.Add(new Label { Text = names[i], Dock = DockStyle.Fill }, col, row);
                boxes[i].Dock = DockStyle.Fill;
                boxes[i].MaxLength = 16;
                boxes[i].AccessibleName = names[i];
                boxes[i].TextChanged += delegate {
                    if (!applyingDraft) assistant.ClearDraft();
                    ResetPlan();
                };
                inputs.Controls.Add(boxes[i], col, row + 1);
            }
            info.Dock = DockStyle.Top;
            info.Height = 4 * Font.Height + 12;
            info.UseMnemonic = false;
            action.Dock = DockStyle.Top;
            action.Height = Font.Height + 20;
            action.Click += Run;
            suggest.Text = UiText.Pick("底板对话", "Plate chat");
            suggest.Dock = DockStyle.Top;
            suggest.Height = action.Height;
            suggest.Click += delegate {
                ResetPlan();
                assistant.Visible = true;
                assistant.BringToFront();
            };
            assistant.Apply = delegate(Dictionary<string, string> draft) {
                if (undo || !Enabled || !Visible || BridgeHost.Dispatcher == null ||
                    BridgeHost.Dispatcher.History.Revision != revision) return;
                applyingDraft = true;
                try
                {
                    length.Text = draft["length"];
                    width.Text = draft["width"];
                    thickness.Text = draft["thickness"];
                    holes.Checked = draft.ContainsKey("diameter");
                    diameter.Text = holes.Checked ? draft["diameter"] : "";
                    margin.Text = holes.Checked ? draft["margin"] : "";
                }
                finally { applyingDraft = false; }
                ResetPlan();
                if (draft.ContainsValue(""))
                    info.Text = UiText.Pick(
                        "请补全空白项并核对单位。手动修改尺寸将清空对话草案。",
                        "Fill in missing values and check units. Manual edits clear the chat draft.");
                else Preview();
            };
            var manual = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            manual.Controls.AddRange(new Control[] { suggest, action, info, inputs });
            assistant.VisibleChanged += delegate { manual.Visible = !assistant.Visible; };
            Controls.AddRange(new Control[] { assistant, manual });
            VisibleChanged += delegate { if (!Visible) assistant.Dismiss(); };
            EnabledChanged += delegate { if (!Enabled) assistant.Dismiss(); };
            ResetPlan();
        }

        internal void SetContext(Tag tag, int currentRevision, string name)
        {
            if (tag == workTag && currentRevision == revision && name == partName) return;
            assistant.Dismiss(true);
            if (workTag != NXOpen.Tag.Null && workTag != tag)
            {
                length.Clear();
                width.Clear();
                thickness.Clear();
                holes.Checked = false;
                diameter.Clear();
                margin.Clear();
            }
            workTag = tag;
            revision = currentRevision;
            partName = name;
            ResetPlan();
        }

        private void ResetPlan()
        {
            confirmed = null;
            undo = false;
            suggest.Enabled = true;
            length.ReadOnly = width.ReadOnly = thickness.ReadOnly = false;
            holes.Enabled = true;
            diameter.ReadOnly = margin.ReadOnly = false;
            action.Text = UiText.Pick("预览方案", "Preview plan");
            info.ForeColor = Color.DarkSlateGray;
            info.Text = UiText.Pick(
                "在工作区内的空白毫米部件中创建底板。\nXY 平面居中，沿 +Z 拉伸。请使用默认 WCS。",
                "Use a blank mm part in the workspace and the default WCS.\nThe plate is centered on XY and extruded along +Z.");
        }

        private void Preview()
        {
            confirmed = PlatePlan.Parse(length.Text, width.Text, thickness.Text,
                holes.Checked ? diameter.Text : null, holes.Checked ? margin.Text : null);
            if (confirmed == null)
            {
                info.ForeColor = Color.Firebrick;
                info.Text = holes.Checked
                    ? UiText.Pick(
                        "尺寸必须为正数。孔心边距须大于半径，且两倍边距加孔径须小于底板短边。",
                        "Use positive dimensions. Edge distance must exceed the radius. Twice the edge distance plus diameter must be less than the shorter side.")
                    : UiText.Pick("请输入大于零的毫米尺寸，使用小数点。", "Enter positive values in mm. Use a decimal point.");
                return;
            }
            info.ForeColor = Color.DarkSlateGray;
            string pattern = holes.Checked ? string.Format(UiText.Pick(
                "4 × Ø{0} 通孔，孔心 (±{1}, ±{2}) mm",
                "4 × Ø{0} mm through holes at (±{1}, ±{2}) mm"),
                confirmed.Diameter, confirmed.OffsetX, confirmed.OffsetY) : UiText.Pick("无孔", "No holes");
            info.Text = string.Format(UiText.Pick(
                "目标部件  {0}，不会自动保存\nXY 居中矩形 {1} × {2} mm，沿 +Z 拉伸 {3} mm\n{5}\n核验几何和体积 {4:G10} mm³，失败回滚。",
                "Part: {0} (no automatic save)\nCentered on XY: {1} × {2} mm, extrude {3} mm along +Z\n{5}\nCheck geometry and volume ({4:G10} mm³). Roll back on failure."),
                partName, confirmed.X, confirmed.Y, confirmed.Z, confirmed.Volume, pattern);
            action.Text = UiText.Pick("确认创建底板", "Create plate");
        }

        private void Run(object sender, EventArgs args)
        {
            if (confirmed == null && !undo)
            {
                Preview();
                return;
            }
            action.Enabled = false;
            suggest.Enabled = false;
            try
            {
                string report = Execute(confirmed, undo);
                if (IsDisposed) return;
                if (undo) ResetPlan();
                else
                {
                    undo = true;
                    length.ReadOnly = width.ReadOnly = thickness.ReadOnly = true;
                    holes.Enabled = false;
                    diameter.ReadOnly = margin.ReadOnly = true;
                    action.Text = UiText.Pick("撤销本次底板", "Undo plate");
                }
                info.ForeColor = Color.Teal;
                info.Text = report;
            }
            catch (Exception error)
            {
                if (IsDisposed) return;
                ResetPlan();
                info.ForeColor = Color.Firebrick;
                info.Text = error.Message;
            }
            finally { if (!IsDisposed) action.Enabled = true; }
        }
    }
}
