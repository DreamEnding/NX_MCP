using System;
using System.Globalization;
using NXOpen;
using NXOpen.UF;

namespace NxMcp.GuiBridge
{
    // Only called from the optional monitor while the NX UI lock is held.
    internal static class PanelMeasurement
    {
        private static bool Valid(double value)
        {
            return value >= 0 && !double.IsInfinity(value);
        }

        internal static string Compare(double actual, string target, string tolerance, bool gap,
            out string delta)
        {
            delta = "—";
            if (string.IsNullOrWhiteSpace(target) && string.IsNullOrWhiteSpace(tolerance))
                return "未核对";

            decimal expected, limit, measured;
            var culture = CultureInfo.InvariantCulture;
            const NumberStyles format = NumberStyles.AllowDecimalPoint;
            if (!decimal.TryParse(target.Trim(), format, culture, out expected) ||
                !decimal.TryParse(tolerance.Trim(), format, culture, out limit) ||
                (expected == 0 && !gap)) return "输入无效";

            // Preserve the round-trip reading, independent of the panel's shorter display.
            if (!Valid(actual) || !decimal.TryParse(actual.ToString("R", culture),
                NumberStyles.Float, culture, out measured) || (actual > 0 && measured == 0))
                return "无法核对";
            decimal difference = measured - expected;
            delta = (difference > 0 ? "+" : "") + difference.ToString("G10", culture);
            return Math.Abs(difference) <= limit ? "通过" : "超差";
        }

        internal static string Read(Part work, Body[] selected, out double[] values, double[] minimum = null)
        {
            values = null;
            string unit;
            if (work.PartUnits == BasePart.Units.Millimeters) unit = "mm";
            else if (work.PartUnits == BasePart.Units.Inches) unit = "inch";
            else return "单位未知，无法测量。";

            if (selected.Length > 2) return "最多选择两个实体。";
            if (selected.Length == 0)
            {
                Body only = null;
                foreach (Body candidate in work.Bodies)
                {
                    if (!candidate.IsSolidBody) continue;
                    if (only != null) return "多个实体，请选择一个测尺寸或两个测间距。";
                    only = candidate;
                }
                if (only == null) return "工作部件中没有实体。";
                selected = new[] { only };
            }
            foreach (Body body in selected)
            {
                if (body == null || body.IsOccurrence || !body.IsSolidBody ||
                    body.OwningPart == null || body.OwningPart.Tag != work.Tag)
                    return "请选择当前工作部件中的独立实体。";
            }
            if (selected.Length == 2)
            {
                Point3d first, second;
                double accuracy;
                double gap = Session.GetSession().Measurement.GetMinimumDistance(
                    selected[0], selected[1], out first, out second, out accuracy);
                if (!Valid(gap)) return "距离无效。";
                values = new[] { gap };
                return string.Format("最小距离 {0:G10} {1}", gap, unit);
            }

            var size = new double[3];
            UFSession.GetUFSession().Modl.AskBoundingBoxExact(selected[0].Tag,
                work.WCS.CoordinateSystem.Tag, minimum ?? new double[3], new double[3, 3], size);
            foreach (double extent in size)
                if (!Valid(extent) || extent == 0) return "包围盒尺寸无效。";

            var units = work.UnitCollection;
            var massUnits = new[] { units.GetBase("Area"), units.GetBase("Volume"),
                units.GetBase("Mass"), units.GetBase("Length"), units.GetBase("Force") };
            using (var props = work.MeasureManager.NewMassProperties(massUnits, 0.999,
                new IBody[] { selected[0] }))
            {
                double volume = props.Volume;
                if (!Valid(volume) || volume == 0) return "体积无效。";
                values = new[] { size[0], size[1], size[2], volume };
                return string.Format("WCS 包围盒  {0:G10} × {1:G10} × {2:G10} {3}\n体积  {4:G10} {3}³",
                    size[0], size[1], size[2], unit, volume);
            }
        }
    }
}
