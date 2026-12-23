using System;
using NxMcp.GuiBridge;
using NXOpen;

namespace NXOpen
{
    public enum Tag { Null, Part, Other, Wcs }
    public class BasePart { public enum Units { Millimeters, Inches, Unknown } }
    public class Part : BasePart
    {
        public Tag Tag = Tag.Part;
        public Units PartUnits;
        public Body[] Bodies = new Body[0];
        public Part WCS { get { return this; } }
        public Part CoordinateSystem { get { return new Part { Tag = Tag.Wcs }; } }
        public Part UnitCollection { get { return this; } }
        public string GetBase(string name) { return name; }
        public Part MeasureManager { get { return this; } }
        public static double Volume = 2500;
        public static bool Disposed;
        public MeasureBodies NewMassProperties(string[] units, double accuracy, IBody[] bodies)
        {
            if (units[1] != "Volume" || bodies.Length != 1) throw new Exception("units or count");
            return new MeasureBodies();
        }
    }
    public struct Point3d {}
    public class Session
    {
        public static Session GetSession() { return new Session(); }
        public Session Measurement { get { return this; } }
        public double GetMinimumDistance(Body a, Body b, out Point3d p, out Point3d q, out double acc)
        {
            p = q = new Point3d(); acc = 0; return 0;
        }
    }
    public interface IBody {}
    public class Body : IBody
    {
        public Tag Tag;
        public bool IsSolidBody = true;
        public bool IsOccurrence;
        public Part OwningPart = new Part();
    }
    public class MeasureBodies : IDisposable
    {
        public double Volume { get { return Part.Volume; } }
        public void Dispose() { Part.Disposed = true; }
    }
}

namespace NXOpen.UF
{
    public class UFSession
    {
        public static UFSession GetUFSession() { return new UFSession(); }
        public UFSession Modl { get { return this; } }
        public void AskBoundingBoxExact(Tag body, Tag csys, double[] min, double[,] axes, double[] size)
        {
            if (csys != Tag.Wcs) throw new Exception("wrong frame");
            size[0] = 20; size[1] = 10; size[2] = 12.5;
        }
    }
}

class MeasurementTests
{
    static Part part = new Part();
    static void Check(string expected, params Body[] selected)
    {
        string result = PanelMeasurement.Read(part, selected);
        if (!result.Contains(expected)) throw new Exception(expected + " vs " + result);
    }

    static void Main()
    {
        System.Threading.Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        var a = new Body();
        var b = new Body();
        Check("没有实体");
        part.Bodies = new[] { a };
        Check("20 × 10 × 12.5 mm");
        Check("2500 mm³");
        if (!Part.Disposed) throw new Exception("leaked measurement");
        part.Bodies = new[] { a, b };
        Check("多个实体");
        Check("2500 mm³", a);
        Check("最小距离 0 mm", a, b);
        Check("实体", new Body[] { null });
        Check("实体", new Body { IsSolidBody = false });
        Check("实体", new Body { IsOccurrence = true });
        Check("实体", new Body { OwningPart = new Part { Tag = Tag.Other } });
        Check("最多", a, b, a);
        part.PartUnits = BasePart.Units.Inches;
        Check("2500 inch³", b);
        Part.Volume = double.NaN;
        Check("无效", a);
        part.PartUnits = BasePart.Units.Unknown;
        Check("单位未知", a);
    }
}
