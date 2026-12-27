using System;
using System.Globalization;

namespace NxMcp.GuiBridge
{
    internal sealed class PlatePlan
    {
        internal readonly double X, Y, Z, Volume;
        internal readonly double Diameter, Margin, OffsetX, OffsetY;
        internal readonly bool Linked;

        private PlatePlan(double x, double y, double z, double diameter, double margin, bool linked = false)
        {
            Linked = linked;
            X = x;
            Y = y;
            Z = z;
            Diameter = diameter;
            Margin = margin;
            OffsetX = x / 2 - margin;
            OffsetY = y / 2 - margin;
            Volume = (x * y - Math.PI * diameter * diameter) * z;
        }

        internal PlatePlan WithExpressions()
        {
            return new PlatePlan(X, Y, Z, Diameter, Margin, true);
        }

        internal string DimensionsText()
        {
            return string.Format("{0} × {1} × {2} mm", X, Y, Z) +
                (Diameter > 0 ? string.Format(UiText.Pick("，Ø{0}，边距 {1} mm", ", Ø{0}, margin {1} mm"),
                Diameter, Margin) : "");
        }

        private static bool Dimension(string text, out double value)
        {
            return double.TryParse(text, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out value) && value > 0 && !double.IsInfinity(value);
        }

        internal static PlatePlan Parse(string length, string width, string height,
            string diameter = null, string margin = null)
        {
            double x, y, z;
            if (!Dimension(length, out x) || !Dimension(width, out y) || !Dimension(height, out z))
                return null;
            double d = 0, m = 0;
            if (diameter != null || margin != null)
            {
                if (!Dimension(diameter, out d) || !Dimension(margin, out m) ||
                    2 * m <= d || 2 * m + d >= Math.Min(x, y)) return null;
            }
            var plan = new PlatePlan(x, y, z, d, m);
            return plan.Volume > 0 && !double.IsInfinity(plan.Volume) ? plan : null;
        }

        internal int HoleIndex(double x, double y, double radius)
        {
            if (Diameter > 0 && Math.Abs(radius - Diameter / 2) <= 1e-6 &&
                Math.Abs(Math.Abs(x) - OffsetX) <= 1e-6 && Math.Abs(Math.Abs(y) - OffsetY) <= 1e-6)
                return (x > 0 ? 1 : 0) + (y > 0 ? 2 : 0);
            return -1;
        }

        internal bool Matches(double[] min, double[] values)
        {
            const double tolerance = 1e-6;
            return values != null && values.Length == 4 &&
                Math.Abs(min[0] + X / 2) <= tolerance && Math.Abs(min[1] + Y / 2) <= tolerance &&
                Math.Abs(min[2]) <= tolerance && Math.Abs(values[0] - X) <= tolerance &&
                Math.Abs(values[1] - Y) <= tolerance && Math.Abs(values[2] - Z) <= tolerance &&
                Math.Abs(values[3] - Volume) <= 1e-3;
        }
    }
}
