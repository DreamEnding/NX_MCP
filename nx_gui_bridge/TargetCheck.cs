using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace NxMcp.GuiBridge
{
    internal sealed class TargetCheck : Panel
    {
        private readonly TableLayoutPanel grid = new TableLayoutPanel();
        private readonly Label verdict = new Label();
        private double[] reading;

        internal TargetCheck()
        {
            Dock = DockStyle.Fill;
            Visible = false;
            BackColor = Color.White;
            Padding = new Padding(8);
            AutoScroll = true;
            grid.Dock = DockStyle.Top;
            grid.AutoSize = true;
            grid.ColumnCount = 6;
            foreach (int width in new[] { 17, 16, 16, 17, 17, 17 })
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, width));
            verdict.Dock = DockStyle.Top;
            verdict.Height = 42;
            verdict.TextAlign = ContentAlignment.MiddleLeft;
            var help = new Label { Dock = DockStyle.Top, Height = 62,
                Text = UiText.Pick(
                    "偏差 = 实测 − 目标。绝对偏差不超过公差即通过。\n使用小数点，整行留空可跳过。手工修改后请重新测量。",
                    "Deviation = measured − target. Pass if absolute deviation ≤ tolerance.\nUse a decimal point. Leave a row blank to skip. Measure again after edits.") };
            Controls.AddRange(new Control[] { help, grid, verdict });
        }

        private Label Cell(string text)
        {
            return new Label { Text = text, AutoEllipsis = true, Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft, Height = Font.Height + 12 };
        }

        private TextBox Input(string name)
        {
            var box = new TextBox { AccessibleName = name, Dock = DockStyle.Fill, MaxLength = 24 };
            box.TextChanged += delegate { Evaluate(); };
            return box;
        }

        internal void SetReading(double[] values, string unit, bool reset)
        {
            if (reset || reading == null || reading.Length != values.Length)
            {
                grid.SuspendLayout();
                while (grid.Controls.Count != 0) grid.Controls[0].Dispose();
                grid.RowCount = values.Length + 1;
                string[] headers = { UiText.Pick("项目", "Item"),
                    UiText.Pick("目标", "Target"),
                    UiText.Pick("± 公差", "± Tolerance"),
                    UiText.Pick("实测", "Measured"),
                    UiText.Pick("偏差", "Deviation"),
                    UiText.Pick("结论", "Result") };
                for (int i = 0; i < headers.Length; i++) grid.Controls.Add(Cell(headers[i]), i, 0);
                string[] names = values.Length == 1 ? new[] { UiText.Pick("间距", "Gap") } : new[] { "X", "Y", "Z",
                    UiText.Pick("体积", "Volume") };
                for (int i = 0; i < names.Length; i++)
                {
                    string name = names[i];
                    grid.Controls.Add(Cell(name + " " + unit + (i == 3 ? "³" : "")), 0, i + 1);
                    grid.Controls.Add(Input(name + " " + UiText.Pick("目标", "Target")), 1, i + 1);
                    grid.Controls.Add(Input(name + " " + UiText.Pick("公差", "tolerance")), 2, i + 1);
                    for (int col = 3; col < 6; col++) grid.Controls.Add(Cell("—"), col, i + 1);
                }
                grid.ResumeLayout();
            }
            reading = values;
            Evaluate();
        }

        private void Evaluate()
        {
            int passed = 0, failed = 0, invalid = 0;
            for (int i = 0; i < reading.Length; i++)
            {
                int row = i + 1;
                string delta;
                string state = PanelMeasurement.Compare(reading[i],
                    grid.GetControlFromPosition(1, row).Text,
                    grid.GetControlFromPosition(2, row).Text, reading.Length == 1, out delta);
                grid.GetControlFromPosition(3, row).Text =
                    reading[i].ToString("G10", CultureInfo.InvariantCulture);
                grid.GetControlFromPosition(4, row).Text = delta;
                var label = grid.GetControlFromPosition(5, row);
                label.Text = state;
                label.ForeColor = state == PanelMeasurement.Pass ? Color.Teal :
                    state == PanelMeasurement.Skipped ? Color.SlateGray : Color.Firebrick;
                if (state == PanelMeasurement.Pass) passed++;
                else if (state == PanelMeasurement.Fail) failed++;
                else if (state != PanelMeasurement.Skipped) invalid++;
            }
            verdict.Text = PanelMeasurement.Verdict(reading.Length, passed, failed) + "  ·  " +
                string.Format(UiText.Pick(
                "测量快照    {0} 项通过    {1} 项超差    {2} 项未核对",
                "Snapshot    {0} passed    {1} failed    {2} skipped"),
                passed, failed, reading.Length - passed - failed);
            verdict.ForeColor = failed + invalid > 0 ? Color.Firebrick :
                passed == reading.Length ? Color.Teal : Color.DarkSlateGray;
        }
    }
}
