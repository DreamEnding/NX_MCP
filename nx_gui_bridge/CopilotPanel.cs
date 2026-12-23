using System;
using System.Drawing;
using System.Windows.Forms;
using NXOpen;
using NXOpen.MenuBar;
using NXOpen.UF;

namespace NxMcp.GuiBridge
{
    internal sealed class CopilotPanel : Form
    {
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
        private readonly PlateForm plateForm = new PlateForm();
        private readonly TargetCheck check = new TargetCheck();
        private readonly Label result = new Label();
        private const string MeasureHint = "单个实体测尺寸和体积，两个实体测最小距离。";
        private string selectionKey;
        private Tag countedPart = NXOpen.Tag.Null;
        private int countedRevision = -1;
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

            status.Dock = DockStyle.Top;
            status.Height = line + 14;
            status.Text = "正在检查 NX 连接…";
            var model = new Panel { Dock = DockStyle.Top, Height = 5 * line + 86,
                BackColor = Color.White, Padding = new Padding(12) };
            var heading = new Panel { Dock = DockStyle.Top, Height = line + 16 };
            part.Dock = DockStyle.Fill;
            part.TextAlign = ContentAlignment.MiddleLeft;
            part.AutoEllipsis = true;
            part.UseMnemonic = false;
            refresh.Text = "刷新统计";
            refresh.Dock = DockStyle.Right;
            refresh.Width = TextRenderer.MeasureText(refresh.Text, Font).Width + 30;
            refresh.Enabled = false;
            refresh.Click += delegate { countedRevision = -1; timer.Start(); RefreshPanel(null, EventArgs.Empty); };
            plate.Text = "矩形底板";
            plate.Dock = DockStyle.Right;
            plate.Width = refresh.Width;
            plate.Enabled = false;
            plate.Click += delegate {
                check.Visible = false;
                compare.Text = "核对目标";
                plateForm.Visible = !plateForm.Visible;
                plate.Text = plateForm.Visible ? "调用记录" : "矩形底板";
            };
            plateForm.Execute = ExecutePlate;
            heading.Controls.AddRange(new Control[] { part, plate, refresh });
            summary.Dock = selection.Dock = DockStyle.Top;
            summary.Height = selection.Height = line + 10;
            summary.TextAlign = selection.TextAlign = ContentAlignment.MiddleLeft;
            selection.ForeColor = Color.SlateGray;
            var inspection = new Panel { Dock = DockStyle.Top, Height = 2 * line + 22 };
            measure.Text = "测量";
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
            compare.Text = "核对目标";
            compare.Enabled = false;
            compare.Width = refresh.Width;
            compare.Dock = DockStyle.Right;
            compare.Click += delegate {
                plateForm.Visible = false;
                plate.Text = "矩形底板";
                check.Visible = !check.Visible;
                compare.Text = check.Visible ? "调用记录" : "核对目标";
            };
            selected.Controls.AddRange(new Control[] { selection, compare });
            model.Controls.AddRange(new Control[] { inspection, selected, summary, heading });

            var tools = new Panel { Dock = DockStyle.Top, Height = line + 24 };
            var title = new Label { Text = "外部 MCP  ·  最近 30 次调用", Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft };
            errors.Text = "只看异常";
            errors.Dock = DockStyle.Right;
            errors.Width = TextRenderer.MeasureText(errors.Text, Font).Width + 36;
            errors.CheckedChanged += delegate { ShowHistory(BridgeHost.Dispatcher); };
            tools.Controls.AddRange(new Control[] { title, errors });
            calls.Dock = DockStyle.Fill;
            calls.View = System.Windows.Forms.View.Details;
            calls.FullRowSelect = true;
            calls.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            calls.BorderStyle = BorderStyle.None;
            calls.ShowItemToolTips = true;
            calls.Columns.Add("命令", 169);
            calls.Columns.Add("状态", TextRenderer.MeasureText("NX_TOOL_NOT_FOUND", Font).Width + 12);
            calls.Columns.Add("耗时", TextRenderer.MeasureText("999.99 s", Font).Width + 12, HorizontalAlignment.Right);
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
            Controls.AddRange(new Control[] { plateForm, check, history, model, status });
            timer.Tick += RefreshPanel;
        }

        private string ExecutePlate(PlatePlan plan, bool undo)
        {
            var dispatcher = BridgeHost.Dispatcher;
            if (refreshing || dispatcher == null || !plate.Enabled)
                throw new InvalidOperationException("请等待 NX 就绪。");
            refreshing = true;
            try
            {
                return dispatcher.RunPlate(countedPart, plan, undo);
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
            switch (phase)
            {
                case "Queued": return "排队中";
                case "Waiting": return "等待 NX";
                case "Running": return "执行中";
                case "Completed": return "已完成";
                case "Unknown": return "结果未知";
                case "Stopped": return "已停止";
                case "Unavailable": return "不可用";
                case "Not started (timeout)": return "排队超时，未执行";
                case "Failed": return "失败";
                default: return phase;
            }
        }

        private void ShowHistory(MainThreadDispatcher dispatcher)
        {
            var rows = dispatcher == null ? new CallHistory.Row[0] : dispatcher.History.Snapshot(errors.Checked);
            empty.Text = errors.Checked ? "最近的调用中没有异常" : "等待外部 MCP 客户端发起调用";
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
                string phase = Phase(row.Phase) + (row.TimedOut ? "（客户端超时）" : "");
                string duration = row.Milliseconds < 1000 ? row.Milliseconds + " ms" :
                    (row.Milliseconds / 1000.0).ToString("0.00") + " s";
                if (current.SubItems[1].Text != phase)
                {
                    current.SubItems[1].Text = phase;
                    current.ToolTipText = row.Name + "  ·  " + phase;
                    current.ForeColor = row.Attention ? Color.Firebrick : ForeColor;
                }
                if (current.SubItems[2].Text != duration) current.SubItems[2].Text = duration;
            }
            while (calls.Items.Count > rows.Length) calls.Items.RemoveAt(calls.Items.Count - 1);
        }

        private void ClearReading()
        {
            compare.Enabled = false;
            compare.Text = "核对目标";
            check.Visible = false;
            measure.Text = "测量";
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
            countedPart = NXOpen.Tag.Null;
        }

        private void ReadModel(int revision, bool measureNow)
        {
            Part work = Session.GetSession().Parts.Work;
            if (work == null)
            {
                Unavailable("●  Bridge 已连接    /    NX 就绪");
                part.Text = "无工作部件";
                summary.Text = "在 NX 中打开或新建部件后查看统计。";
                return;
            }
            status.Text = "●  Bridge 已连接    /    NX 就绪";
            status.ForeColor = Color.Teal;
            refresh.Enabled = true;
            measure.Enabled = true;
            string units = work.PartUnits == BasePart.Units.Millimeters ? "mm" :
                work.PartUnits == BasePart.Units.Inches ? "inch" : "单位未知";
            part.Text = work.Leaf + "  ·  " + units;
            plate.Enabled = plateForm.Enabled = units == "mm";
            plateForm.SetContext(work.Tag, revision, work.Leaf);
            if (countedPart != work.Tag || countedRevision != revision)
            {
                ClearReading();
                result.Text = MeasureHint;
                int solids = 0;
                foreach (Body body in work.Bodies) if (body.IsSolidBody) solids++;
                summary.Text = string.Format("实体 {0}     特征 {1}     草图 {2}      ·     {3:HH:mm:ss}",
                    solids, work.Features.ToArray().Length, work.Sketches.ToArray().Length, DateTime.Now);
                countedPart = work.Tag;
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
            selection.Text = count == 0 ? "当前未选择对象" : "NX 已选择 " + count + " 个对象" + kind;
            if (!measureNow) return;
            var bodies = new Body[Math.Min(count, 3)];
            if (count > 0) bodies[0] = first as Body;
            if (count == 2) bodies[1] = second as Body;
            try
            {
                double[] values;
                result.Text = PanelMeasurement.Read(work, bodies, out values);
                if (values == null) ClearReading();
                else
                {
                    check.SetReading(values, units, !compare.Enabled);
                    compare.Enabled = true;
                }
                measure.Text = "重新测量\n" + DateTime.Now.ToString("HH:mm:ss");
            }
            catch (NXException error)
            {
                ClearReading();
                result.Text = "NX 测量失败，错误码 " + error.ErrorCode;
                BridgeHost.Log("Copilot measurement: " + error.ErrorCode);
            }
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
                    Unavailable("Bridge 未启动，请先启动 NX MCP 插件");
                    return;
                }
                if (!dispatcher.Executing)
                {
                    UFSession uf = UFSession.GetUFSession();
                    if (uf.Ui.LockUgAccess(UFConstants.UF_UI_FROM_CUSTOM) == UFConstants.UF_UI_LOCK_SET)
                    {
                        try { ReadModel(dispatcher.History.Revision, sender == measure); }
                        finally { uf.Ui.UnlockUgAccess(UFConstants.UF_UI_FROM_CUSTOM); }
                        return;
                    }
                }
                Unavailable("●  Bridge 已连接    /    等待 NX 完成当前操作");
            }
            catch (Exception error)
            {
                timer.Stop();
                BridgeHost.Log("Copilot refresh: " + error.Message);
                Unavailable("读取失败，请点击刷新重试");
                refresh.Enabled = true;
            }
            finally { refreshing = false; }
        }
    }
}
