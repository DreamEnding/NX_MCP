using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NXOpen;
using NXOpen.UF;
using TagSet = System.Collections.Generic.HashSet<NXOpen.Tag>;

namespace NxMcp.GuiBridge
{
    internal sealed partial class MainThreadDispatcher
    {
        internal Executor PanelExecutor;
        private Executor.PlateState preview;
        private PlatePlan approved;

        internal void PreviewPlate(Part expectedPart, PlatePlan plan)
        {
            preview = RunPanelCommand(delegate {
                var work = Session.GetSession().Parts.Work;
                if (work == null || !object.ReferenceEquals(work, expectedPart))
                    throw new InvalidOperationException(UiText.Pick("工作部件已切换，请刷新。", "Work part changed. Refresh first."));
                return new Executor.PlateState(work);
            });
            approved = plan;
        }

        // Called only by the panel on the NX thread. Keep the entire workflow exclusive,
        // including when NX pumps Windows messages during sketch activation.
        internal string RunPlate(Tag expectedPart, PlatePlan plan, bool undo)
        {
            return RunPanelCommand(delegate {
                if (!undo)
                {
                    var work = Session.GetSession().Parts.Work;
                    bool valid = work != null && preview != null && approved == plan && preview.Matches(work);
                    preview = null;
                    approved = null;
                    if (!valid) throw new InvalidOperationException(UiText.Pick(
                        "预览后模型已变化，请重新核对。", "Model changed after preview. Review the plan again."));
                }
                return PanelExecutor.RunPlate(expectedPart, plan, undo);
            });
        }

        internal T RunPanelCommand<T>(Func<T> command)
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
                return command();
            }
            finally
            {
                Unlock(uf);
                executing = false;
                NotifyCompleted();
            }
        }
    }

    internal sealed partial class Executor
    {
        private readonly Queue<string> fileHistory = new Queue<string>();
        internal void ClearFileHistory() { fileHistory.Clear(); }

        private void RecordFile(string kind, string path)
        {
            fileHistory.Enqueue(DateTime.Now.ToString("s") + "  " + kind + "  " + path);
            if (fileHistory.Count > 30) fileHistory.Dequeue();
        }

        internal string SaveInventory(Part expectedPart, string snapshot)
        {
            Part work = WorkPart(true);
            if (!object.ReferenceEquals(work, expectedPart) || !System.IO.Path.IsPathRooted(work.FullPath))
                throw Invalid(UiText.Pick("请先保存工作部件并刷新快照。", "Save the work part and refresh the snapshot."));
            string source = workspace.EnsureInside(work.FullPath);
            string path = workspace.EnsureInside(System.IO.Path.ChangeExtension(source,
                "history-" + Guid.NewGuid().ToString("N") + ".txt"));
            using (var stream = new System.IO.FileStream(path, System.IO.FileMode.CreateNew,
                System.IO.FileAccess.Write, System.IO.FileShare.None))
            using (var writer = new System.IO.StreamWriter(stream, Encoding.UTF8))
                writer.Write(snapshot);
            RecordFile(UiText.Pick("只读快照", "Read-only snapshot"), path);
            return path;
        }

        internal string ModelInventory(Part expectedPart)
        {
            Part work = WorkPart(true);
            if (!object.ReferenceEquals(work, expectedPart))
                throw Invalid(UiText.Pick("工作部件已切换，请刷新。", "Work part changed. Refresh first."));
            var report = new StringBuilder();
            report.AppendLine(work.Leaf + "  ·  " + DateTime.Now.ToString("s"));
            if (fileHistory.Count != 0)
            {
                report.AppendLine(UiText.Pick("本次会话的文件操作（所有部件，撤销建模不会删除文件）",
                    "Session file operations (all parts, files survive geometry undo)"));
                foreach (var entry in fileHistory) report.AppendLine(entry);
            }
            var root = work.ComponentAssembly.RootComponent;
            if (root != null)
            {
                report.AppendLine(UiText.Pick("装配结构（当前可读层级，未核验干涉）",
                    "Assembly structure (available nodes, interference unverified)"));
                AppendComponents(report, root, 0);
            }
            foreach (var sketch in work.Sketches.ToArray())
            {
                int remaining;
                var status = sketch.GetStatus(out remaining);
                report.AppendLine(sketch.Name + "  " + status + UiText.Pick("  自由度 ", "  DOF ") + remaining);
            }
            if (plateTask != null && plateTask.After.Matches(work))
            {
                report.AppendLine(UiText.Pick("本次底板 · 已核验的修改", "Current plate · verified changes"));
                foreach (string entry in plateTask.Changes) report.AppendLine(entry);
                report.AppendLine(UiText.Pick("新增特征", "Created features") + "  " + plateTask.Created);
                report.AppendLine(UiText.Pick(
                    "底板撤销范围为整组操作。保存或手工编辑后请检查 NX 历史。文件副本不随撤销删除。",
                    "Plate undo covers the entire group. After a save or manual edit, inspect NX history. File copies remain."));
                report.AppendLine();
            }
            report.AppendLine(UiText.Pick("特征  ←  直接父特征", "Feature  ←  direct parents"));
            foreach (var feature in work.Features.ToArray())
            {
                var parents = feature.GetParents().Select(f => f.GetFeatureName());
                report.AppendLine(feature.FeatureType + "  " + feature.GetFeatureName() +
                    "  ←  " + string.Join(", ", parents));
            }
            report.AppendLine();
            report.AppendLine(UiText.Pick("表达式 [单位]  →  使用特征", "Expression [unit]  →  using features"));
            foreach (var expression in work.Expressions.ToArray())
            {
                var unit = expression.Type == "Number" ? expression.Units : null;
                var users = expression.GetUsingFeatures().Select(f => f.GetFeatureName());
                report.AppendLine(expression.Equation + (unit == null ? "" : " [" + unit.Symbol + "]") +
                    "  →  " + string.Join(", ", users));
            }
            return report.ToString();
        }

        private static void AppendComponents(StringBuilder report, NXOpen.Assemblies.Component node, int depth)
        {
            report.Append(' ', depth * 2).Append(node.DisplayName);
            if (depth > 0)
            {
                try
                {
                    var dof = node.GetDegreesOfFreedom();
                    if (dof.Result == NXOpen.Assemblies.DegreesOfFreedomResult.Success)
                        report.AppendFormat(UiText.Pick("  平移 {0}  旋转 {1}", "  Translation {0}  Rotation {1}"),
                            dof.NumTranslational, dof.NumRotational);
                    else report.Append(UiText.Pick("  自由度未验证", "  DOF unverified"));
                }
                catch (NXException) { report.Append(UiText.Pick("  自由度未验证", "  DOF unverified")); }
            }
            report.AppendLine();
            if (depth == 32 || report.Length > 64000)
            {
                report.AppendLine(UiText.Pick("…结构已截断", "…structure truncated"));
                return;
            }
            foreach (var child in node.GetChildren())
            {
                AppendComponents(report, child, depth + 1);
                if (report.Length > 64000) break;
            }
        }

        internal sealed class PlateState
        {
            private readonly Part owner;
            private readonly TagSet features;
            private readonly TagSet curves;
            private readonly Dictionary<Tag, string> expressions;

            internal PlateState(Part work)
            {
                owner = work;
                features = new TagSet(work.Features.ToArray().Select(f => f.Tag));
                curves = new TagSet(work.Curves.ToArray().Select(c => c.Tag));
                expressions = work.Expressions.ToArray().ToDictionary(e => e.Tag, e => e.Equation);
            }

            internal bool Matches(Part work)
            {
                if (!object.ReferenceEquals(owner, work) || !features.SetEquals(work.Features.ToArray().Select(f => f.Tag)) ||
                    !curves.SetEquals(work.Curves.ToArray().Select(c => c.Tag))) return false;
                var current = work.Expressions.ToArray();
                return expressions.Count == current.Length && current.All(e =>
                    expressions.ContainsKey(e.Tag) && expressions[e.Tag] == e.Equation);
            }

            internal bool HadFeature(Tag tag) { return features.Contains(tag); }
        }

        private sealed class PlateTask
        {
            internal PlateState Before, After;
            internal PlatePlan Plan;
            internal Tag Body;
            internal Session.UndoMarkId Mark;
            internal string Created;
            internal readonly List<string> Changes = new List<string>();
        }

        private PlateTask plateTask;

        private static string VerifyPlate(Part work, Body[] bodies, PlatePlan plan)
        {
            if (plan == null || bodies.Length != 1 || !DefaultFrame(work))
                throw Invalid(UiText.Pick("实体数量或坐标系与预期不符。", "Unexpected solid count or coordinate system."));
            double[] values;
            var min = new double[3];
            string report = PanelMeasurement.Read(work, bodies, out values, min);
            if (!plan.Matches(min, values))
                throw Invalid(UiText.Pick(
                    "位置、尺寸或体积核验失败。",
                    "Position, size or volume check failed. ") + report);
            if (plan.Diameter > 0)
                VerifyHoles(bodies[0], plan);
            return report;
        }

        private static Face PlateFace(Body body, double z)
        {
            Face match = null;
            foreach (Face face in body.GetFaces())
            {
                if (face.SolidFaceType != Face.FaceType.Planar) continue;
                int type, normal;
                double radius, extra;
                var point = new double[3];
                var axis = new double[3];
                UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out type, point, axis,
                    new double[6], out radius, out extra, out normal);
                if (Math.Abs(Math.Abs(axis[2]) - 1) > 1e-8 || Math.Abs(point[2] - z) > 1e-6)
                    continue;
                if (match != null) throw Invalid(UiText.Pick("底板面不唯一。", "Ambiguous plate face."));
                match = face;
            }
            if (match == null) throw Invalid(UiText.Pick("找不到底板面。", "Missing plate face."));
            return match;
        }

        private static void DrillHoles(Body body, PlatePlan plan)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            foreach (double x in new[] { -plan.OffsetX, plan.OffsetX })
            foreach (double y in new[] { -plan.OffsetY, plan.OffsetY })
            {
                // Each cut can replace the faces used by the next feature.
                Tag feature;
                UFSession.GetUFSession().Modl.CreateSimpleHole(
                    new[] { x, y, plan.Z }, new[] { 0.0, 0.0, -1.0 },
                    plan.Diameter.ToString("R", culture), plan.Z.ToString("R", culture), "118",
                    PlateFace(body, plan.Z).Tag, PlateFace(body, 0).Tag, out feature);
                if (feature == Tag.Null) throw Invalid(UiText.Pick("创建通孔失败。", "Hole creation failed."));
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
                var task = plateTask;
                if (task == null || task.Plan != plan || !work.IsModified || bodies.Length != 1 ||
                    bodies[0].Tag != task.Body || !task.After.Matches(work) ||
                    !session.DoesUndoMarkExist(task.Mark, null) ||
                    !session.NewestVisibleUndoMark.Equals(task.Mark))
                    throw Invalid(UiText.Pick(
                        "模型或撤销记录已变化，已取消撤销。请检查 NX 历史。",
                        "Model or undo history changed. Undo canceled. Check NX history."));
                VerifyPlate(work, bodies, plan);
                plateTask = null;
                try
                {
                    session.UndoToMark(task.Mark, null);
                    session.DeleteUndoMark(task.Mark, null);
                    if (work.Bodies.ToArray().Length != 0 || work.Sketches.ToArray().Length != 0 ||
                        !task.Before.Matches(work)) throw Invalid(UiText.Pick(
                            "撤销后未恢复初始状态。", "Undo did not restore the initial state."));
                }
                catch (Exception error)
                {
                    unsafeParts.Add(id);
                    throw Invalid(UiText.Pick("撤销结果未确认，已暂停写入。", "Undo unverified. Writes blocked. ") + error.Message);
                }
                finally { objects.InvalidatePart(id); }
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

            plateTask = null;
            var before = new PlateState(work);
            var mark = session.SetUndoMark(Session.MarkVisibility.Visible, "NX Copilot: Base plate");
            string report;
            try
            {
                var created = CreateSketch(Result("plane", "XY", "name", "Base plate profile"));
                var sketch = ((Dictionary<string, object>)created["object"])["id"];
                SketchRectangle(Result("sketch_id", sketch,
                    "corner1", Result("x", -plan.X / 2, "y", -plan.Y / 2),
                    "corner2", Result("x", plan.X / 2, "y", plan.Y / 2)));
                if (plan.Linked) LinkPlate(work, ResolveSketch(Result("sketch_id", sketch), work), plan);
                FinishSketch(Result("sketch_id", sketch));
                Extrude(Result("sketch_id", sketch, "distance", plan.Z, "reverse", false, "linked_plate", plan.Linked));
                work.Features.ToArray().OfType<NXOpen.Features.Extrude>()
                    .Single(f => !before.HadFeature(f.Tag)).SetName("Base plate extrusion");
                if (plan.Diameter > 0 && !plan.Linked) DrillHoles(work.Bodies.ToArray().Single(), plan);
                bodies = work.Bodies.ToArray();
                report = VerifyPlate(work, bodies, plan);
                if (plan.Linked) report += UiText.Pick(" · 完全约束，0 自由度", " · Fully constrained, 0 DOF");
                if (plan.Diameter > 0)
                {
                    report += string.Format(UiText.Pick(
                        "\n4 × Ø{0} mm 通孔，孔心 (±{1}, ±{2}) mm。",
                        "\n4 × Ø{0} mm through holes at (±{1}, ±{2}) mm."),
                        plan.Diameter, plan.OffsetX, plan.OffsetY);
                }
                var added = work.Features.ToArray().Where(f => !before.HadFeature(f.Tag))
                    .Select(f => f.FeatureType + " " + f.GetFeatureName());
                plateTask = new PlateTask { Before = before, After = new PlateState(work),
                    Plan = plan, Body = bodies[0].Tag, Mark = mark, Created = string.Join(" → ", added),
                    Changes = { plan.DimensionsText() + Environment.NewLine + report } };
            }
            catch (Exception error)
            {
                Rollback(mark, error, id);
                try
                {
                    if (!before.Matches(work) || work.Bodies.ToArray().Length != 0 ||
                        work.Sketches.ToArray().Length != 0) throw Invalid("Model changed");
                }
                catch
                {
                    unsafeParts.Add(id);
                    throw Invalid(UiText.Pick("创建失败，恢复未验证，已禁止写入。请检查部件。",
                        "Creation failed. Recovery unverified. Writes blocked. Inspect the part."));
                }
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
        internal Func<PlatePlan, PlatePlan, string> ResizeLinked;
        private readonly CheckBox linked = new CheckBox { Dock = DockStyle.Top, AutoSize = true,
            Text = UiText.Pick("关联尺寸（孔用草图圆，可联动改参）", "Link dimensions (holes use sketch circles)") };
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
        private bool editing;
        private bool undo;
        private Part workPart;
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
                    if (editing) return;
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
            linked.CheckedChanged += delegate { ResetPlan(); };
            suggest.Text = UiText.Pick("底板对话", "Plate chat");
            suggest.Dock = DockStyle.Top;
            suggest.Height = action.Height;
            suggest.Click += delegate {
                if (editing)
                {
                    var culture = System.Globalization.CultureInfo.InvariantCulture;
                    length.Text = confirmed.X.ToString("R", culture);
                    width.Text = confirmed.Y.ToString("R", culture);
                    thickness.Text = confirmed.Z.ToString("R", culture);
                    diameter.Text = confirmed.Diameter > 0 ? confirmed.Diameter.ToString("R", culture) : "";
                    margin.Text = confirmed.Diameter > 0 ? confirmed.Margin.ToString("R", culture) : "";
                    length.ReadOnly = width.ReadOnly = thickness.ReadOnly = true;
                    diameter.ReadOnly = margin.ReadOnly = true;
                    editing = false;
                    suggest.Text = UiText.Pick("修改底板尺寸", "Edit plate dimensions");
                    action.Text = UiText.Pick("撤销本次底板", "Undo plate");
                    info.Text = UiText.Pick("已取消改参，未修改模型。", "Changes canceled. Model unchanged.");
                    return;
                }
                if (undo)
                {
                    editing = true;
                    length.ReadOnly = width.ReadOnly = thickness.ReadOnly = false;
                    diameter.ReadOnly = margin.ReadOnly = false;
                    suggest.Text = UiText.Pick("取消改参", "Cancel changes");
                    action.Text = UiText.Pick("核对修改", "Review changes");
                    info.Text = UiText.Pick("修改尺寸后核对差异。撤销会移除整块底板。",
                        "Edit dimensions, then review. Undo removes the entire plate.");
                    return;
                }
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
            manual.Controls.AddRange(new Control[] { suggest, action, info, linked, inputs });
            assistant.VisibleChanged += delegate { manual.Visible = !assistant.Visible; };
            Controls.AddRange(new Control[] { assistant, manual });
            VisibleChanged += delegate { if (!Visible) assistant.Dismiss(); };
            EnabledChanged += delegate { if (!Enabled) assistant.Dismiss(); };
            ResetPlan();
        }

        internal void SetContext(Part work, int currentRevision, string name, bool saved = false)
        {
            bool samePart = object.ReferenceEquals(workPart, work);
            if (samePart && currentRevision == revision && name == partName && !(saved && undo)) return;
            assistant.Dismiss(true);
            if (workPart != null && !samePart)
            {
                length.Clear();
                width.Clear();
                thickness.Clear();
                holes.Checked = false;
                diameter.Clear();
                margin.Clear();
            }
            workPart = work;
            revision = currentRevision;
            partName = name;
            ResetPlan();
        }

        internal void ResetPlan()
        {
            confirmed = null;
            undo = false;
            editing = false;
            linked.Enabled = true;
            suggest.Text = UiText.Pick("底板对话", "Plate chat");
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

        private PlatePlan ReadPlan()
        {
            var plan = PlatePlan.Parse(length.Text, width.Text, thickness.Text,
                holes.Checked ? diameter.Text : null, holes.Checked ? margin.Text : null);
            if (plan == null)
            {
                info.ForeColor = Color.Firebrick;
                info.Text = holes.Checked
                    ? UiText.Pick(
                        "尺寸必须为正数。孔心边距须大于半径，且两倍边距加孔径须小于底板短边。",
                        "Use positive dimensions. Edge distance must exceed the radius. Twice the edge distance plus diameter must be less than the shorter side.")
                    : UiText.Pick("请输入大于零的毫米尺寸，使用小数点。", "Enter positive values in mm. Use a decimal point.");
                return null;
            }
            return linked.Checked ? plan.WithExpressions() : plan;
        }

        private void Preview()
        {
            confirmed = ReadPlan();
            if (confirmed == null) return;
            try
            {
                var dispatcher = BridgeHost.Dispatcher;
                if (dispatcher == null) throw new InvalidOperationException(UiText.Pick("桥接已断开。", "Bridge disconnected."));
                dispatcher.PreviewPlate(workPart, confirmed);
            }
            catch (Exception error)
            {
                confirmed = null;
                info.ForeColor = Color.Firebrick;
                info.Text = error.Message;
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
                string report;
                bool removing = undo && !editing;
                if (editing)
                {
                    var next = ReadPlan();
                    if (next == null) return;
                    var previous = confirmed;
                    var question = partName + "\n" + previous.DimensionsText() + "\n→ " + next.DimensionsText() +
                        UiText.Pick("\n更新草图和拉伸，不保存。继续？", "\nUpdate the sketch and extrusion without saving?");
                    if (MessageBox.Show(this, question, UiText.Pick("确认改参", "Review changes"),
                        MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK ||
                        IsDisposed || !editing || previous != confirmed) return;
                    report = ResizeLinked(previous, next);
                    confirmed = next;
                    editing = false;
                }
                else report = Execute(confirmed, undo);
                if (IsDisposed) return;
                if (removing) ResetPlan();
                else
                {
                    undo = true;
                    linked.Enabled = false;
                    if (confirmed.Linked)
                    {
                        suggest.Enabled = true;
                        suggest.Text = UiText.Pick("修改底板尺寸", "Edit plate dimensions");
                    }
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
            finally
            {
                if (!IsDisposed)
                {
                    action.Enabled = true;
                    if (editing) suggest.Enabled = true;
                }
            }
        }
    }
}
