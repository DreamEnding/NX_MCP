using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using NXOpen;
using NXOpen.MenuBar;
using NXOpen.UF;

namespace NxMcp.GuiBridge
{
    internal sealed class CopilotPanel : Form
    {
        private static readonly string LanguagePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "nx-mcp", "copilot-language.txt");
        private static CopilotPanel instance;
        private readonly Label status = new Label();
        private readonly Label part = new Label();
        private readonly ListView calls = new ListView();
        private readonly Label summary = new Label();
        private readonly Label selection = new Label();
        private readonly Label empty = new Label();
        private readonly CheckBox errors = new CheckBox();
        private readonly Button refresh = new Button();
        private readonly Button measure = new Button();
        private readonly Button compare = new Button();
        private readonly Button plate = new Button();
        private readonly Button drill = new Button();
        private readonly Button inventory = new Button();
        private readonly PlateForm plateForm = new PlateForm();
        private readonly TargetCheck check = new TargetCheck();
        private readonly Label result = new Label();
        private readonly string MeasureHint = UiText.Pick(
            "单个实体测尺寸和体积，两个实体测最小距离。",
            "Select one solid for size and volume, or two for minimum distance.");
        private string selectionKey;
        private Part countedPart;
        private int countedRevision = -1;
        private CallHistory displayedHistory;
        private readonly Timer timer = new Timer { Interval = 750 };
        private bool refreshing;

        internal static void RegisterMenu()
        {
            try
            {
                UI.GetUI().MenuBarManager.AddMenuAction("NX_MCP_OPEN_PANEL", OnMenu);
            }
            catch (Exception error) { BridgeHost.Log("Copilot menu: " + error.Message); }
        }

        private static MenuBarManager.CallbackStatus OnMenu(MenuButtonEvent button)
        {
            Open();
            return MenuBarManager.CallbackStatus.Continue;
        }

        internal static void Open()
        {
            try
            {
                if (instance == null || instance.IsDisposed)
                {
                    UiText.Load(LanguagePath);
                    instance = new CopilotPanel();
                    NXOpenUI.FormUtilities.ReparentForm(instance);
                    instance.Show();
                    instance.timer.Start();
                    BridgeHost.Log("Copilot panel opened");
                }
                else instance.Activate();
            }
            catch (Exception error)
            {
                ClosePanel();
                BridgeHost.Log("Copilot panel: " + error.Message);
                BridgeHost.SetStatus("NX MCP: could not open Copilot panel");
            }
        }

        internal static void ClosePanel()
        {
            try { if (instance != null) instance.Dispose(); }
            catch (Exception error) { BridgeHost.Log("Copilot close: " + error.Message); }
            instance = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                if (instance == this) instance = null;
            }
            base.Dispose(disposing);
        }

        private void SwitchLanguage(object sender, EventArgs args)
        {
            if (refreshing) return;
            string message = UiText.Pick(
                "切换到 English 并重新打开面板？\n这会停止助手请求，清空输入和模型设置，并移除面板内的底板撤销按钮。NX 模型不变。",
                "Switch to 中文 and reopen the panel?\nThis stops assistant requests, clears inputs and settings, " +
                "and removes the panel's Undo plate button. The NX model stays unchanged.");
            if (MessageBox.Show(this, message, Text, MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            if (!UiText.Switch(LanguagePath))
            {
                MessageBox.Show(this, UiText.Pick("无法保存语言设置。", "Cannot save language settings."), Text);
                return;
            }
            var bounds = Bounds;
            Dispose();
            Open();
            if (instance != null) instance.Bounds = bounds;
        }

        private CopilotPanel()
        {
            Text = "NX MCP Copilot";
            ShowInTaskbar = false;
            Font = SystemFonts.MessageBoxFont;
            int line = Math.Max(20, Font.Height);
            MinimumSize = new Size(Math.Max(540, 26 * line), 23 * line + 100);
            ClientSize = new Size(Math.Max(560, 28 * line), 26 * line + 70);
            Padding = new Padding(15);
            BackColor = Color.FromArgb(242, 246, 249);
            ForeColor = Color.FromArgb(27, 49, 67);

            var bar = new Panel { Dock = DockStyle.Top, Height = line + 14 };
            var language = new Button { Text = UiText.Pick("English", "中文"),
                AccessibleName = UiText.Pick("切换语言", "Switch language"), Dock = DockStyle.Right,
                Width = TextRenderer.MeasureText("English", Font).Width + 30 };
            language.Click += SwitchLanguage;
            status.Dock = DockStyle.Fill;
            bar.Controls.AddRange(new Control[] { status, language });
            status.Text = UiText.Pick("正在检查 NX 连接…", "Checking NX connection…");
            var model = new Panel { Dock = DockStyle.Top, Height = 5 * line + 86,
                BackColor = Color.White, Padding = new Padding(12) };
            var heading = new Panel { Dock = DockStyle.Top, Height = line + 16 };
            part.Dock = DockStyle.Fill;
            part.TextAlign = ContentAlignment.MiddleLeft;
            part.AutoEllipsis = true;
            part.UseMnemonic = false;
            refresh.Text = UiText.Pick("刷新统计", "Refresh stats");
            refresh.Dock = DockStyle.Right;
            refresh.Width = TextRenderer.MeasureText(UiText.Pick("刷新统计", "Measure again"), Font).Width + 30;
            refresh.Enabled = false;
            refresh.Click += delegate { countedRevision = -1; timer.Start(); RefreshPanel(null, EventArgs.Empty); };
            plate.Text = UiText.Pick("矩形底板", "Plate");
            plate.Dock = DockStyle.Right;
            plate.Width = refresh.Width;
            plate.Enabled = false;
            plate.Click += delegate {
                check.Visible = false;
                compare.Text = UiText.Pick("核对目标", "Check targets");
                plateForm.Visible = !plateForm.Visible;
                plate.Text = plateForm.Visible ? UiText.Pick("调用记录", "Call history") : UiText.Pick("矩形底板", "Plate");
            };
            plateForm.Execute = ExecutePlate;
            plateForm.ResizeLinked = (previous, next) => ExecutePlateCommand(dispatcher =>
                dispatcher.RunPanelCommand(() => dispatcher.PanelExecutor.ResizePlate(countedPart.Tag, previous, next)));
            heading.Controls.AddRange(new Control[] { part, plate, refresh });
            summary.Dock = selection.Dock = DockStyle.Top;
            summary.Height = selection.Height = line + 10;
            summary.TextAlign = selection.TextAlign = ContentAlignment.MiddleLeft;
            selection.ForeColor = Color.SlateGray;
            var inspection = new Panel { Dock = DockStyle.Top, Height = 2 * line + 22 };
            measure.Text = UiText.Pick("测量", "Measure");
            measure.Enabled = false;
            measure.Dock = DockStyle.Right;
            measure.Width = refresh.Width;
            measure.Click += RefreshPanel;
            result.Dock = DockStyle.Fill;
            result.AutoEllipsis = true;
            result.TextAlign = ContentAlignment.MiddleLeft;
            result.ForeColor = Color.DarkSlateGray;
            inspection.Controls.AddRange(new Control[] { result, measure });
            var selected = new Panel { Dock = DockStyle.Top, Height = line + 12 };
            selection.Dock = DockStyle.Fill;
            compare.Text = UiText.Pick("核对目标", "Check targets");
            compare.Enabled = false;
            compare.Width = refresh.Width;
            compare.Dock = DockStyle.Right;
            compare.Click += delegate {
                plateForm.Visible = false;
                plate.Text = UiText.Pick("矩形底板", "Plate");
                check.Visible = !check.Visible;
                compare.Text = check.Visible ? UiText.Pick("调用记录", "Call history") : UiText.Pick("核对目标", "Check targets");
            };
            drill.Text = UiText.Pick("顶面通孔", "Drill top");
            drill.Dock = DockStyle.Right;
            drill.Width = refresh.Width;
            drill.Visible = Environment.GetEnvironmentVariable("NX_MCP_ENABLE_MECHANICAL") == "1";
            drill.Enabled = false;
            drill.Click += Drill;
            selection.AutoEllipsis = true;
            selection.UseMnemonic = false;
            selected.Controls.AddRange(new Control[] { selection, drill, compare });
            model.Controls.AddRange(new Control[] { inspection, selected, summary, heading });

            var tools = new Panel { Dock = DockStyle.Top, Height = line + 24 };
            var title = new Label { Text = UiText.Pick(
                "外部 MCP  ·  最近 30 次调用",
                "External MCP  ·  Last 30 calls"), Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft };
            errors.Text = UiText.Pick("只看异常", "Errors only");
            errors.Dock = DockStyle.Right;
            errors.Width = TextRenderer.MeasureText(errors.Text, Font).Width + 36;
            errors.CheckedChanged += delegate { ShowHistory(BridgeHost.Dispatcher); };
            inventory.Text = UiText.Pick("表达式与依赖", "Expressions");
            inventory.Dock = DockStyle.Right;
            inventory.Width = TextRenderer.MeasureText(inventory.Text, Font).Width + 24;
            inventory.Enabled = false;
            inventory.Click += ShowInventory;
            var diagnostics = new Button { Text = UiText.Pick("诊断", "Diagnostics"),
                Dock = DockStyle.Right, AutoSize = true };
            diagnostics.Click += delegate {
                var source = displayedHistory;
                if (source == null) return;
                using (var view = new Form { Text = diagnostics.Text,
                    StartPosition = FormStartPosition.CenterParent, Size = new Size(420, 300) })
                {
                    var snapshot = new TextBox { Multiline = true, ReadOnly = true,
                        Dock = DockStyle.Fill, Text = source.Diagnostics() };
                    var clear = new Button { Dock = DockStyle.Bottom, AutoSize = true,
                        Text = UiText.Pick("清除已结束调用与文件记录", "Clear finished calls and file history") };
                    clear.Click += delegate {
                        var dispatcher = BridgeHost.Dispatcher;
                        if (dispatcher == null || dispatcher.History != source) return;
                        dispatcher.PanelExecutor.ClearFileHistory();
                        source.ClearFinished();
                        snapshot.Text = source.Diagnostics();
                        ShowHistory(BridgeHost.Dispatcher);
                    };
                    view.Controls.AddRange(new Control[] { snapshot, clear });
                    view.ShowDialog(this);
                }
            };
            tools.Controls.AddRange(new Control[] { title, inventory, diagnostics, errors });
            calls.Dock = DockStyle.Fill;
            calls.View = System.Windows.Forms.View.Details;
            calls.FullRowSelect = true;
            calls.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            calls.BorderStyle = BorderStyle.None;
            calls.ShowItemToolTips = true;
            calls.Columns.Add(UiText.Pick("命令", "Command"), 169);
            calls.Columns.Add(UiText.Pick("状态", "Status"), TextRenderer.MeasureText("NX_TOOL_NOT_FOUND", Font).Width + 12);
            calls.Columns.Add(UiText.Pick("耗时", "Duration"), TextRenderer.MeasureText("999.99 s", Font).Width + 12, HorizontalAlignment.Right);
            calls.Resize += delegate {
                calls.Columns[0].Width = Math.Max(130, calls.ClientSize.Width -
                    calls.Columns[1].Width - calls.Columns[2].Width - 3);
            };
            empty.Dock = DockStyle.Fill;
            empty.TextAlign = ContentAlignment.MiddleCenter;
            empty.BackColor = Color.White;
            empty.ForeColor = Color.SlateGray;
            var history = new Panel { Dock = DockStyle.Fill };
            history.Controls.AddRange(new Control[] { empty, calls, tools });
            Controls.AddRange(new Control[] { plateForm, check, history, model, bar });
            timer.Tick += RefreshPanel;
        }

        private void ShowInventory(object sender, EventArgs args)
        {
            var dispatcher = BridgeHost.Dispatcher;
            if (dispatcher == null || refreshing) return;
            try
            {
                var owner = countedPart;
                string snapshot = dispatcher.RunPanelCommand(delegate {
                    return dispatcher.PanelExecutor.ModelInventory(owner);
                });
                using (var view = new Form { Text = UiText.Pick("只读快照", "Read-only snapshot"),
                    StartPosition = FormStartPosition.CenterParent, Size = new Size(760, 520) })
                {
                    view.Controls.Add(new TextBox { Dock = DockStyle.Fill, ReadOnly = true,
                        Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, Text = snapshot });
                    var copy = new Button { Dock = DockStyle.Bottom, AutoSize = true,
                        Text = UiText.Pick("创建已保存版本的检查副本", "Copy saved version for review") };
                    copy.Click += delegate {
                        try
                        {
                            var request = dispatcher.RunPanelCommand(() => dispatcher.PanelExecutor.PrepareCopy(owner));
                            string prompt = request.Source + "\n→ " + request.Destination + UiText.Pick(
                                "\n不会保存或替换源文件。副本保留至手动删除，撤销建模不会删除副本。",
                                "\nThe original stays unchanged. Keep until manually deleted. NX Undo leaves this file in place.");
                            if (MessageBox.Show(view, prompt, copy.Text, MessageBoxButtons.OKCancel,
                                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
                            string path = dispatcher.RunPanelCommand(() => dispatcher.PanelExecutor.WriteCopy(request));
                            MessageBox.Show(view, path, UiText.Pick("已创建副本", "Copy created"));
                        }
                        catch (Exception error) { MessageBox.Show(view, error.Message); }
                    };
                    var save = new Button { Dock = DockStyle.Bottom, AutoSize = true,
                        Text = UiText.Pick("保存当前快照为文本", "Save displayed snapshot as text") };
                    save.Click += delegate {
                        string warning = UiText.Pick(
                            "快照可能包含表达式、部件名称和本次会话中其他部件的文件路径。保存到工作区部件旁，保留至手动删除，不能用于恢复模型。继续？",
                            "The displayed text may contain equations, part names and paths for other parts in this session. Save beside the work part until manually deleted? This file cannot restore a model.");
                        if (MessageBox.Show(view, warning, save.Text, MessageBoxButtons.OKCancel,
                            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
                        try
                        {
                            string path = dispatcher.RunPanelCommand(() => dispatcher.PanelExecutor.SaveInventory(owner, snapshot));
                            MessageBox.Show(view, path, save.Text);
                        }
                        catch (Exception error) { MessageBox.Show(view, error.Message); }
                    };
                    view.Controls.Add(save);
                    view.Controls.Add(copy);
                    view.ShowDialog(this);
                }
            }
            catch (Exception error) { if (!IsDisposed) MessageBox.Show(this, error.Message); }
        }

        private void Drill(object sender, EventArgs args)
        {
            var dispatcher = BridgeHost.Dispatcher;
            if (refreshing || dispatcher == null) return;
            refreshing = true;
            try
            {
                var executor = dispatcher.PanelExecutor;
                var target = dispatcher.RunPanelCommand(executor.SelectedTop);
                int revision = dispatcher.History.Revision;
                using (var dialog = new HoleDialog(target))
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK || IsDisposed) return;
                    if (dispatcher != BridgeHost.Dispatcher || dispatcher.History.Revision != revision)
                        throw new InvalidOperationException(UiText.Pick("会话已变化，请重新选择。", "Session changed. Select again."));
                    double[] input = dialog.Values;
                    string report = dispatcher.RunPanelCommand(delegate {
                        return executor.DrillSelected(target, input[0], input[1], input[2]);
                    });
                    plateForm.ResetPlan();
                    MessageBox.Show(this, report);
                }
            }
            catch (Exception error)
            {
                if (!IsDisposed) MessageBox.Show(this, error.Message);
            }
            finally
            {
                refreshing = false;
                countedRevision = -1;
                if (!IsDisposed) RefreshPanel(null, EventArgs.Empty);
            }
        }

        private string ExecutePlate(PlatePlan plan, bool undo)
        {
            return ExecutePlateCommand(dispatcher => dispatcher.RunPlate(countedPart.Tag, plan, undo));
        }

        private string ExecutePlateCommand(Func<MainThreadDispatcher, string> command)
        {
            var dispatcher = BridgeHost.Dispatcher;
            if (refreshing || dispatcher == null || !plate.Enabled)
                throw new InvalidOperationException(UiText.Pick("请等待 NX 就绪。", "Wait for NX to be ready."));
            refreshing = true;
            try
            {
                return command(dispatcher);
            }
            finally
            {
                refreshing = false;
                countedRevision = -1;
                if (!IsDisposed) RefreshPanel(null, EventArgs.Empty);
            }
        }

        private static string Phase(string phase)
        {
            if (phase == "Unknown") return UiText.Pick("执行结果未知", "Outcome unknown");
            if (UiText.English) return phase;
            switch (phase)
            {
                case "Queued": return "排队中";
                case "Waiting": return UiText.Pick("等待 NX", "Waiting for NX");
                case "Running": return "执行中";
                case "Completed": return "已完成";
                case "Stopped": return UiText.Pick("已停止", "Stopped");
                case "Unavailable": return "不可用";
                case "Not started (timeout)": return "排队超时，未执行";
                case "Failed": return "失败";
                default: return phase;
            }
        }

        private void ShowHistory(MainThreadDispatcher dispatcher)
        {
            var history = dispatcher == null ? null : dispatcher.History;
            if (displayedHistory != history)
            {
                displayedHistory = history;
                calls.Items.Clear();
                countedPart = null;
                countedRevision = -1;
                selectionKey = null;
                plateForm.SetContext(null, -1, "");
            }
            var rows = dispatcher == null ? new CallHistory.Row[0] : dispatcher.History.Snapshot(errors.Checked);
            empty.Text = errors.Checked ? UiText.Pick(
                "最近的调用中没有异常",
                "No recent errors") : UiText.Pick(
                "等待外部 MCP 客户端发起调用",
                "Waiting for an MCP client call");
            empty.Visible = rows.Length == 0;
            calls.Visible = rows.Length != 0;
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                if (i == calls.Items.Count || (int)calls.Items[i].Tag != row.Id)
                {
                    var item = new ListViewItem(new[] { row.Name, "", "" }) { Tag = row.Id };
                    calls.Items.Insert(i, item);
                }
                var current = calls.Items[i];
                string phase = Phase(row.Phase) + (row.TimedOut ? UiText.Pick("（客户端超时）", " (client timeout)") : "");
                string duration = row.Milliseconds < 1000 ? row.Milliseconds + " ms" :
                    (row.Milliseconds / 1000.0).ToString("0.00") + " s";
                if (current.SubItems[1].Text != phase)
                {
                    current.SubItems[1].Text = phase;
                    current.ToolTipText = row.Name + "  ·  " + phase + Environment.NewLine +
                        UiText.Pick("会话 ", "Session ") + row.SessionId + UiText.Pick("  请求 #", "  Request #") + row.Id;
                    current.ForeColor = row.Attention ? Color.Firebrick : ForeColor;
                }
                if (current.SubItems[2].Text != duration) current.SubItems[2].Text = duration;
            }
            while (calls.Items.Count > rows.Length) calls.Items.RemoveAt(calls.Items.Count - 1);
        }

        private void ClearReading()
        {
            compare.Enabled = false;
            compare.Text = UiText.Pick("核对目标", "Check targets");
            check.Visible = false;
            measure.Text = UiText.Pick("测量", "Measure");
        }

        private void Unavailable(string message)
        {
            status.ForeColor = Color.DarkSlateGray;
            status.Text = message;
            part.Text = summary.Text = selection.Text = "";
            ClearReading();
            result.Text = string.Empty;
            measure.Enabled = false;
            refresh.Enabled = false;
            plate.Enabled = false;
            plateForm.Enabled = false;
            drill.Enabled = false;
            inventory.Enabled = false;
            countedPart = null;
        }

        private void ReadModel(int revision, bool measureNow)
        {
            Part work = Session.GetSession().Parts.Work;
            if (work == null)
            {
                plateForm.SetContext(null, -1, "");
                Unavailable(UiText.Pick("●  Bridge 已连接    /    NX 就绪", "●  Bridge connected    /    NX ready"));
                part.Text = UiText.Pick("无工作部件", "No work part");
                summary.Text = UiText.Pick("在 NX 中打开或新建部件后查看统计。", "Open or create an NX part to see statistics.");
                return;
            }
            status.Text = UiText.Pick("●  Bridge 已连接    /    NX 就绪", "●  Bridge connected    /    NX ready");
            status.ForeColor = Color.Teal;
            refresh.Enabled = true;
            measure.Enabled = true;
            inventory.Enabled = true;
            string units = work.PartUnits == BasePart.Units.Millimeters ? "mm" :
                work.PartUnits == BasePart.Units.Inches ? "inch" : UiText.Pick("单位未知", "Unknown units");
            part.Text = work.Leaf + "  ·  " + units;
            plate.Enabled = plateForm.Enabled = units == "mm";
            plateForm.SetContext(work, revision, work.Leaf, !work.IsModified);
            if (!object.ReferenceEquals(countedPart, work) || countedRevision != revision)
            {
                ClearReading();
                result.Text = MeasureHint;
                int solids = 0;
                foreach (Body body in work.Bodies) if (body.IsSolidBody) solids++;
                summary.Text = string.Format(UiText.Pick(
                    "实体 {0}     特征 {1}     草图 {2}      ·     {3:HH:mm:ss}",
                    "Solids {0}     Features {1}     Sketches {2}      ·     {3:HH:mm:ss}"),
                    solids, work.Features.ToArray().Length, work.Sketches.ToArray().Length, DateTime.Now);
                countedPart = work;
                countedRevision = revision;
            }
            var manager = UI.GetUI().SelectionManager;
            int count = manager.GetNumSelectedObjects();
            var first = count > 0 ? manager.GetSelectedTaggedObject(0) : null;
            var second = count == 2 ? manager.GetSelectedTaggedObject(1) : null;
            string key = count + "/" + (first == null ? "" : first.Tag.ToString()) +
                "/" + (second == null ? "" : second.Tag.ToString());
            if (selectionKey != key)
            {
                selectionKey = key;
                ClearReading();
                result.Text = MeasureHint;
            }
            string kind = count == 1 && first != null ? "  ·  " + first.GetType().Name : "";
            var selectedObject = count == 1 ? first as NXObject : null;
            if (selectedObject != null && selectedObject.OwningPart != null)
                kind += "  ·  " + selectedObject.OwningPart.Leaf;
            drill.Enabled = selectedObject is Face && units == "mm" && selectedObject.OwningPart == work;
            selection.Text = count == 0 ? UiText.Pick("当前未选择对象", "Nothing selected") : UiText.Pick("NX 已选择 ", "Selected: ") + count + UiText.Pick(" 个对象", "") + kind;
            if (!measureNow) return;
            var bodies = new Body[Math.Min(count, 3)];
            if (count > 0) bodies[0] = first as Body;
            if (count == 2) bodies[1] = second as Body;
            try
            {
                double[] values;
                if (count == 2 && bodies[0] != null && bodies[1] != null &&
                    (bodies[0].IsOccurrence || bodies[1].IsOccurrence))
                {
                    ClearReading();
                    result.Text = CheckInterference(work, bodies[0], bodies[1]);
                    return;
                }
                result.Text = PanelMeasurement.Read(work, bodies, out values);
                if (values == null) ClearReading();
                else
                {
                    check.SetReading(values, units, !compare.Enabled);
                    compare.Enabled = true;
                }
                measure.Text = UiText.Pick("重新测量\n", "Measure again\n") + DateTime.Now.ToString("HH:mm:ss");
            }
            catch (NXException error)
            {
                ClearReading();
                result.Text = UiText.Pick("NX 测量失败，错误码 ", "NX measurement failed. Error code ") + error.ErrorCode;
                BridgeHost.Log("Copilot measurement: " + error.ErrorCode);
            }
        }

        private static string CheckInterference(Part work, Body first, Body second)
        {
            string unavailable = UiText.Pick("干涉未验证，请选择当前装配中两个不同的实体实例。",
                "Interference unverified. Select two distinct solid occurrences in the current assembly.");
            if (work != Session.GetSession().Parts.Display || first.Tag == second.Tag ||
                !first.IsOccurrence || !second.IsOccurrence || !first.IsSolidBody || !second.IsSolidBody ||
                first.OwningPart != work || second.OwningPart != work) return unavailable;
            var check = work.AnalysisManager.CreateSimpleInterferenceObject();
            try
            {
                check.InterferenceType = NXOpen.GeometricAnalysis.SimpleInterference.InterferenceMethod.InterferingFaces;
                check.FirstBody.Value = first;
                check.SecondBody.Value = second;
                switch (check.PerformCheck())
                {
                    case NXOpen.GeometricAnalysis.SimpleInterference.Result.NoInterference:
                        return UiText.Pick("选中实体间无干涉", "No interference between selected solids");
                    case NXOpen.GeometricAnalysis.SimpleInterference.Result.InterferenceExists:
                        return UiText.Pick("选中实体存在干涉", "Interference detected between selected solids");
                    case NXOpen.GeometricAnalysis.SimpleInterference.Result.OnlyEdgesOrFacesInterfere:
                        return UiText.Pick("仅边或面接触", "Edge or face contact only");
                    default: return unavailable;
                }
            }
            finally { check.Destroy(); }
        }

        private void RefreshPanel(object sender, EventArgs args)
        {
            if (refreshing || IsDisposed) return;
            refreshing = true;
            try
            {
                MainThreadDispatcher dispatcher = BridgeHost.Dispatcher;
                ShowHistory(dispatcher);
                if (dispatcher == null)
                {
                    Unavailable(UiText.Pick(
                        "Bridge 未启动，请先启动 NX MCP 插件",
                        "Start the NX MCP add-in to connect the bridge."));
                    return;
                }
                if (!dispatcher.Executing)
                {
                    UFSession uf = UFSession.GetUFSession();
                    if (uf.Ui.LockUgAccess(UFConstants.UF_UI_FROM_CUSTOM) == UFConstants.UF_UI_LOCK_SET)
                    {
                        try
                        {
                            ReadModel(dispatcher.History.Revision, sender == measure);
                            timer.Interval = 750;
                        }
                        finally { uf.Ui.UnlockUgAccess(UFConstants.UF_UI_FROM_CUSTOM); }
                        return;
                    }
                }
                Unavailable(UiText.Pick(
                    "●  Bridge 已连接    /    等待 NX 完成当前操作",
                    "●  Bridge connected    /    Waiting for NX"));
            }
            catch (Exception error)
            {
                timer.Interval = 5000;
                BridgeHost.Log("Copilot refresh: " + error.Message);
                Unavailable(UiText.Pick("读取失败，请点击刷新重试", "Could not read NX data. Click Refresh stats to retry."));
                refresh.Enabled = true;
            }
            finally { refreshing = false; }
        }
    }
}
