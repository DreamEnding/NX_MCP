using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace NxMcp.GuiBridge
{
    internal sealed class PlateAssistant : Panel
    {
        internal Action<Dictionary<string, string>> Apply;
        private readonly TextBox address = new TextBox { MaxLength = 512 };
        private readonly TextBox model = new TextBox { MaxLength = 128 };
        private readonly TextBox key = new TextBox { UseSystemPasswordChar = true, MaxLength = 1024 };
        private readonly TextBox prompt = new TextBox { Multiline = true, MaxLength = 2000,
            ScrollBars = ScrollBars.Vertical };
        private readonly Label notice = new Label { UseMnemonic = false };
        private readonly Button test = new Button { Text = "测试连接" };
        private readonly Button fill = new Button { Text = "发送" };
        private readonly Button back = new Button { Text = "手动填写" };
        private readonly Button review = new Button { Text = "查看方案", Enabled = false };
        private readonly Button reset = new Button { Text = "新对话" };
        private readonly Button settings = new Button { Text = "进入对话" };
        private readonly TableLayoutPanel fields = new TableLayoutPanel();
        private readonly TextBox history = new TextBox { Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, BackColor = Color.White, BorderStyle = BorderStyle.None };
        private Dictionary<string, string> draft;
        private bool configuring = true;
        private Process active;

        internal PlateAssistant()
        {
            Visible = false;
            Dock = DockStyle.Fill;
            Font = SystemFonts.MessageBoxFont;
            AutoScroll = true;
            int line = Font.Height + 14;
            fields.Dock = DockStyle.Top;
            fields.ColumnCount = 2;
            fields.RowCount = 3;
            fields.Height = 3 * line;
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            string[] captions = { "Base URL", "模型名称", "API Key" };
            TextBox[] inputs = { address, model, key };
            for (int i = 0; i < inputs.Length; i++)
            {
                fields.RowStyles.Add(new RowStyle(SizeType.Absolute, line));
                fields.Controls.Add(new Label { Text = captions[i], AutoSize = true, Anchor = AnchorStyles.Left }, 0, i);
                inputs[i].AccessibleName = captions[i];
                inputs[i].Dock = DockStyle.Fill;
                fields.Controls.Add(inputs[i], 1, i);
            }
            address.TextChanged += delegate { key.Clear(); ClearDraft(); };
            model.TextChanged += delegate { ClearDraft(); };
            key.TextChanged += delegate { ClearDraft(); };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = line + 14,
                WrapContents = false, AutoScroll = true };
            foreach (Button button in new[] { back, reset, settings, test, fill, review })
            {
                button.Width = TextRenderer.MeasureText("手动填写", Font).Width + 17;
                button.Height = line + 6;
                buttons.Controls.Add(button);
            }
            reset.Click += delegate { ClearDraft(); };
            settings.Click += delegate {
                if (configuring && (address.Text.Trim() == "" || model.Text.Trim() == ""))
                {
                    ShowNotice("请先填写服务地址和模型名称。");
                    return;
                }
                SetPage(!configuring);
            };
            review.Click += delegate {
                if (active != null || draft == null || prompt.Text.Trim() != "") return;
                Apply(draft);
                Visible = false;
            };
            prompt.TextChanged += delegate { UpdateReview(); };
            test.Click += delegate { Start(true); };
            fill.Click += delegate { Start(false); };
            back.Click += delegate {
                if (active == null) Dismiss();
                else { Stop(); ShowNotice("已停止，未更改底板参数。"); }
            };
            history.Dock = DockStyle.Fill;
            prompt.Dock = DockStyle.Bottom;
            prompt.Height = line * 2;
            prompt.AccessibleName = "底板需求";
            notice.Dock = DockStyle.Bottom;
            notice.Height = Font.Height * 2 + 12;
            Controls.AddRange(new Control[] { history, fields, notice, prompt, buttons });
            ClearDraft();
            VisibleChanged += delegate {
                if (Visible) SetPage(configuring);
            };
        }

        private void SetPage(bool configure)
        {
            configuring = configure;
            fields.Visible = test.Visible = configure;
            history.Visible = prompt.Visible = reset.Visible = fill.Visible = review.Visible = !configure;
            settings.Text = configure ? "进入对话" : "模型设置";
            ShowNotice(configure ? "填写兼容 Chat Completions 的地址（含 /v1）。\n测试发送固定样例。更改模型设置会清空对话。" :
                "发送当前消息和草案尺寸，不上传零件或完整对话。\n新零件请先点“新对话”。");
        }

        internal void ClearDraft()
        {
            draft = null;
            prompt.Clear();
            review.Text = "查看方案";
            history.Text = "助手   请描述底板长、宽、厚。四角通孔请给出孔径和孔心边距。";
            UpdateReview();
        }

        private void UpdateReview()
        {
            review.Enabled = active == null && draft != null && prompt.Text.Trim() == "";
        }

        private void AcceptTurn(Dictionary<string, object> result)
        {
            string x = (string)result["length"], y = (string)result["width"], z = (string)result["thickness"];
            draft = new Dictionary<string, string> { { "length", x }, { "width", y }, { "thickness", z } };
            var missing = new List<string>();
            if (x == "") missing.Add("长度");
            if (y == "") missing.Add("宽度");
            if (z == "") missing.Add("厚度");
            string reply = string.Format("长 {0}、宽 {1}、厚 {2} mm。", x == "" ? "?" : x,
                y == "" ? "?" : y, z == "" ? "?" : z);
            if (result.ContainsKey("diameter"))
            {
                string d = (string)result["diameter"], m = (string)result["margin"];
                draft["diameter"] = d;
                draft["margin"] = m;
                if (d == "") missing.Add("孔径");
                if (m == "") missing.Add("孔心边距");
                reply += string.Format("四角通孔 Ø{0}，孔心边距 {1} mm。", d == "" ? "?" : d, m == "" ? "?" : m);
            }
            else reply += "无孔。";
            reply += missing.Count == 0 ? "可继续修改或查看方案。" :
                "请补充" + string.Join("、", missing) + "。";
            history.AppendText("\r\n\r\n你   " + prompt.Text.Trim() + "\r\n助手   " + reply);
            history.SelectionStart = history.TextLength;
            history.ScrollToCaret();
            prompt.Clear();
            review.Text = missing.Count == 0 ? "查看方案" : "手动补全";
            ShowNotice("当前草案仅用于预览。输入修改要求后请先发送。");
        }

        private void ShowNotice(string message)
        {
            notice.Text = message;
        }

        private void SetBusy(bool busy)
        {
            address.ReadOnly = model.ReadOnly = key.ReadOnly = prompt.ReadOnly = busy;
            test.Enabled = fill.Enabled = settings.Enabled = reset.Enabled = !busy;
            UpdateReview();
            back.Text = busy ? "停止" : "手动填写";
        }

        private void Stop()
        {
            var process = active;
            active = null;
            if (process == null) return;
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            SetBusy(false);
        }

        internal void Dismiss(bool clearPrompt = false)
        {
            if (IsDisposed) return;
            Stop();
            if (clearPrompt) ClearDraft();
            Visible = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed) Stop();
            base.Dispose(disposing);
        }

        private async void Start(bool testing)
        {
            if (active != null) return;
            if (address.Text.Trim() == "" || model.Text.Trim() == "" ||
                (!testing && prompt.Text.Trim() == ""))
            {
                ShowNotice("请填写服务地址、模型名称和要提取的底板需求。");
                return;
            }
            var process = new Process();
            active = process;
            try
            {
                string folder = Path.Combine(Path.GetDirectoryName(typeof(PlateAssistant).Assembly.Location), "assistant");
                string script = Path.Combine(folder, "plate_assistant.py");
                string python = Environment.GetEnvironmentVariable("NX_MCP_COPILOT_PYTHON");
                if (string.IsNullOrEmpty(python)) python = File.ReadAllText(Path.Combine(folder, "python.txt")).Trim();
                if (!Path.IsPathRooted(python) || !File.Exists(python) || !File.Exists(script))
                    throw new FileNotFoundException();
                var data = new Dictionary<string, object> {
                    { "base", address.Text.Trim() }, { "model", model.Text.Trim() },
                    { "key", key.Text.Trim() }, { "prompt", testing ? "" : prompt.Text.Trim() },
                    { "test", testing }, { "draft", testing ? null : draft }
                };
                byte[] input = Encoding.UTF8.GetBytes(Json.Serialize(data));
                process.StartInfo = new ProcessStartInfo(python, "-I -S -X utf8 \"" + script + "\"") {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                process.Start();
                SetBusy(true);
                ShowNotice(testing ? "正在验证模型的工具调用能力…" : "正在提取底板尺寸…");
                string output = await Task.Run(delegate {
                    using (var pipe = process.StandardInput.BaseStream) pipe.Write(input, 0, input.Length);
                    if (!process.WaitForExit(40000))
                    {
                        process.Kill();
                        return "";
                    }
                    return process.StandardOutput.ReadToEnd();
                });
                if (active != process || IsDisposed) return;
                var result = (Dictionary<string, object>)Json.Parse(output);
                if (result.ContainsKey("error")) ShowNotice((string)result["error"]);
                else if (testing) ShowNotice("连接成功，模型正确返回了样例尺寸。");
                else AcceptTurn(result);
            }
            catch (Exception)
            {
                if (!IsDisposed && active == process)
                    ShowNotice("请求未完成，请检查 Python 3.10+ 路径、助手文件和连接。");
            }
            finally
            {
                if (active == process)
                {
                    active = null;
                    if (!IsDisposed) SetBusy(false);
                }
                process.Dispose();
            }
        }
    }
}
