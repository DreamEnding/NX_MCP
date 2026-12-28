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
        private readonly CheckBox stored = new CheckBox { AutoSize = true,
            Text = UiText.Pick("用 Windows 凭据", "Use Windows credential") };
        private readonly TextBox prompt = new TextBox { Multiline = true, MaxLength = 2000,
            ScrollBars = ScrollBars.Vertical };
        private readonly Label notice = new Label { UseMnemonic = false };
        private readonly Button test = new Button { Text = UiText.Pick("测试连接", "Test connection") };
        private readonly Button fill = new Button { Text = UiText.Pick("发送", "Send") };
        private readonly Button back = new Button { Text = UiText.Pick("手动填写", "Manual entry") };
        private readonly Button review = new Button { Text = UiText.Pick("查看方案", "Review plan"), Enabled = false };
        private readonly Button reset = new Button { Text = UiText.Pick("新对话", "New chat") };
        private readonly Button settings = new Button { Text = UiText.Pick("进入对话", "Open chat") };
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
            fields.RowCount = 4;
            fields.Height = 4 * line + 10;
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            string[] captions = { "Base URL", UiText.Pick("模型名称", "Model"), "API Key" };
            TextBox[] inputs = { address, model, key };
            for (int i = 0; i < inputs.Length; i++)
            {
                fields.RowStyles.Add(new RowStyle(SizeType.Absolute, line));
                fields.Controls.Add(new Label { Text = captions[i], AutoSize = true, Anchor = AnchorStyles.Left }, 0, i);
                inputs[i].AccessibleName = captions[i];
                inputs[i].Dock = DockStyle.Fill;
                fields.Controls.Add(inputs[i], 1, i);
            }
            var credentials = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, WrapContents = false };
            var save = new Button { Text = UiText.Pick("保存密钥", "Save key"), AutoSize = true };
            var forget = new Button { Text = UiText.Pick("删除密钥", "Delete key"), AutoSize = true };
            credentials.Controls.AddRange(new Control[] { stored, save, forget });
            fields.Controls.Add(credentials, 0, 3);
            fields.SetColumnSpan(credentials, 2);
            save.Click += delegate { ChangeCredential(true); };
            forget.Click += delegate { ChangeCredential(false); };
            stored.CheckedChanged += delegate { key.Clear(); key.Enabled = !stored.Checked; ClearDraft(); };
            address.TextChanged += delegate { stored.Checked = false; key.Clear(); ClearDraft(); };
            model.TextChanged += delegate { stored.Checked = false; ClearDraft(); };
            key.TextChanged += delegate { ClearDraft(); };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = line + 14,
                WrapContents = false, AutoScroll = true };
            foreach (Button button in new[] { back, reset, settings, test, fill, review })
            {
                button.Width = TextRenderer.MeasureText(button.Text, Font).Width + 20;
                button.Height = line + 6;
                buttons.Controls.Add(button);
            }
            reset.Click += delegate { ClearDraft(); };
            settings.Click += delegate {
                if (configuring && (address.Text.Trim() == "" || model.Text.Trim() == ""))
                {
                    ShowNotice(UiText.Pick("请先填写服务地址和模型名称。", "Enter the service URL and model name first."));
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
                else { Stop(); ShowNotice(UiText.Pick("已停止，未更改底板参数。", "Stopped. Plate dimensions unchanged.")); }
            };
            history.Dock = DockStyle.Fill;
            prompt.Dock = DockStyle.Bottom;
            prompt.Height = line * 2;
            prompt.AccessibleName = UiText.Pick("底板需求", "Plate request");
            notice.Dock = DockStyle.Bottom;
            notice.Height = Font.Height * 3 + 12;
            Controls.AddRange(new Control[] { history, fields, notice, prompt, buttons });
            ClearDraft();
            VisibleChanged += delegate {
                if (Visible) SetPage(configuring);
            };
        }

        private void ChangeCredential(bool save)
        {
            if (active != null) return;
            try
            {
                string target = ModelCredential.Target(address.Text.Trim(), model.Text.Trim());
                var action = save ? UiText.Pick("保存或替换 Windows 凭据？", "Save or replace Windows credential?") :
                    UiText.Pick("删除此 Windows 凭据？", "Delete this Windows credential?");
                if (MessageBox.Show(this, address.Text.Trim() + "\n" + model.Text.Trim(), action,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK)
                    return;
                if (save) ModelCredential.Save(target, key.Text.Trim());
                else ModelCredential.Delete(target);
                stored.Checked = save;
                key.Clear();
                ShowNotice(save ? UiText.Pick("密钥已保存。", "Key saved.") : UiText.Pick("密钥已删除。", "Key deleted."));
            }
            catch (Exception error) { ShowNotice(error.Message); }
        }

        private void SetPage(bool configure)
        {
            configuring = configure;
            fields.Visible = test.Visible = configure;
            history.Visible = prompt.Visible = reset.Visible = fill.Visible = review.Visible = !configure;
            settings.Text = configure ? UiText.Pick("进入对话", "Open chat") : UiText.Pick("模型设置", "Settings");
            ShowNotice(configure ? UiText.Pick(
                "填写兼容 Chat Completions 的地址（含 /v1）。\n测试发送固定样例。更改模型设置会清空对话。",
                "Enter a Chat Completions URL including /v1. Test sends a fixed example.\nChanging settings clears the chat.") :
                UiText.Pick(
                    "发送当前消息和草案尺寸，不上传零件或完整对话。\n新零件请先点“新对话”。",
                    "Only your message and draft dimensions are sent, excluding the part and chat history.\nChoose New chat before starting a new part."));
        }

        internal void ClearDraft()
        {
            draft = null;
            prompt.Clear();
            review.Text = UiText.Pick("查看方案", "Review plan");
            history.Text = UiText.Pick(
                "助手   请描述底板长、宽、厚。四角通孔请给出孔径和孔心边距。",
                "Assistant   Enter length, width and thickness. For corner holes, include diameter and center-to-edge distance.");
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
            if (x == "") missing.Add(UiText.Pick("长度", "length"));
            if (y == "") missing.Add(UiText.Pick("宽度", "width"));
            if (z == "") missing.Add(UiText.Pick("厚度", "thickness"));
            string reply = string.Format(UiText.Pick(
                "长 {0}、宽 {1}、厚 {2} mm。",
                "Length {0}, width {1}, thickness {2} mm. "), x == "" ? "?" : x,
                y == "" ? "?" : y, z == "" ? "?" : z);
            if (result.ContainsKey("diameter"))
            {
                string d = (string)result["diameter"], m = (string)result["margin"];
                draft["diameter"] = d;
                draft["margin"] = m;
                if (d == "") missing.Add(UiText.Pick("孔径", "diameter"));
                if (m == "") missing.Add(UiText.Pick("孔心边距", "center-to-edge distance"));
                reply += string.Format(UiText.Pick(
                    "四角通孔 Ø{0}，孔心边距 {1} mm。",
                    "Corner holes Ø{0} mm, center to edge {1} mm. "), d == "" ? "?" : d, m == "" ? "?" : m);
            }
            else reply += UiText.Pick("无孔。", "No holes. ");
            reply += missing.Count == 0 ? UiText.Pick("可继续修改或查看方案。", "Edit the draft or review the plan.") :
                UiText.Pick("请补充", "Please specify ") + string.Join(UiText.Pick("、", ", "), missing) + UiText.Pick("。", ".");
            var sources = result["sources"] as Dictionary<string, object>;
            foreach (var field in draft)
            {
                if (field.Value == "") continue;
                string source = (string)sources[field.Key];
                if (source == "unchanged") source = UiText.Pick("沿用上轮", "Unchanged");
                else if (source == "proposal") source = UiText.Pick("模型提案，请核对", "Model proposal, check value");
                else source = UiText.Pick("原文 ", "Input ") + source;
                string label = field.Key;
                if (!UiText.English)
                {
                    switch (field.Key)
                    {
                        case "length": label = "长度"; break;
                        case "width": label = "宽度"; break;
                        case "thickness": label = "厚度"; break;
                        case "diameter": label = "孔径"; break;
                        case "margin": label = "孔心边距"; break;
                    }
                }
                reply += "\r\n" + label + "  " + field.Value + " mm  ·  " + source;
            }
            if (!draft.ContainsKey("diameter") && result.ContainsKey("removed_holes"))
                reply += UiText.Pick("\r\n模型提案：移除四角孔，请核对。", "\r\nReview proposed hole removal.");
            history.AppendText(UiText.Pick(
                "\r\n\r\n你   ",
                "\r\n\r\nYou   ") + prompt.Text.Trim() + UiText.Pick(
                "\r\n助手   ",
                "\r\nAssistant   ") + reply);
            history.SelectionStart = history.TextLength;
            history.ScrollToCaret();
            prompt.Clear();
            review.Text = missing.Count == 0 ? UiText.Pick("查看方案", "Review plan") : UiText.Pick("手动补全", "Complete");
            ShowNotice(UiText.Pick(
                "当前草案仅用于预览。输入修改要求后请先发送。",
                "Preview only. Send any edits before reviewing the plan."));
        }

        private void ShowNotice(string message)
        {
            notice.Text = message;
        }

        private void SetBusy(bool busy)
        {
            fields.Enabled = !busy;
            address.ReadOnly = model.ReadOnly = key.ReadOnly = prompt.ReadOnly = busy;
            test.Enabled = fill.Enabled = settings.Enabled = reset.Enabled = !busy;
            UpdateReview();
            back.Text = busy ? UiText.Pick("停止", "Stop") : UiText.Pick("手动填写", "Manual entry");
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
                ShowNotice(UiText.Pick(
                    "请填写服务地址、模型名称和要提取的底板需求。",
                    "Enter the service URL, model name and plate request."));
                return;
            }
            string message = testing ? UiText.Pick("固定测试：100 × 60 × 20 mm 底板", "Fixed test: 100 × 60 × 20 mm plate") :
                prompt.Text.Trim();
            if (!testing && draft != null) message += "\n\n" + UiText.Pick("草案 (mm) ", "Draft (mm) ") + Json.Serialize(draft);
            string preview = address.Text.Trim() + "\n" + model.Text.Trim() + "\n\n" + message +
                UiText.Pick("\n\n另发送固定提取规则和工具格式。不会发送 CAD 文件或截图。",
                    "\n\nIncludes extraction rules and tool schema. No CAD files or screenshots.");
            if (MessageBox.Show(this, preview, UiText.Pick("确认发送", "Confirm request"),
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK ||
                IsDisposed || !Visible) return;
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
                    { "key", stored.Checked ? ModelCredential.Read(ModelCredential.Target(address.Text.Trim(), model.Text.Trim())) : key.Text.Trim() },
                    { "prompt", testing ? "" : prompt.Text.Trim() },
                    { "language", UiText.Pick("zh", "en") },
                    { "test", testing }, { "draft", testing ? null : draft }
                };
                byte[] input = Encoding.UTF8.GetBytes(Json.Serialize(data));
                process.StartInfo = new ProcessStartInfo(python, "-I -S -X utf8 \"" + script + "\"") {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                process.Start();
                SetBusy(true);
                ShowNotice(testing ? UiText.Pick(
                    "正在验证模型的工具调用能力…",
                    "Testing model tool support…") : UiText.Pick(
                    "正在提取底板尺寸…",
                    "Extracting plate dimensions…"));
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
                else if (testing) ShowNotice(UiText.Pick(
                    "连接成功，模型正确返回了样例尺寸。",
                    "Connected. The model returned the expected dimensions."));
                else AcceptTurn(result);
            }
            catch (Exception)
            {
                if (!IsDisposed && active == process)
                    ShowNotice(UiText.Pick(
                        "请求未完成，请检查 Python 3.10+ 路径、助手文件和连接。",
                        "Request failed. Check Python 3.10+, the assistant files and the connection."));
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
