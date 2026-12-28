using System;
using System.Linq;
using NxMcp.GuiBridge;
using NXOpen;

namespace NXOpen
{
    public enum Tag { Null, Part, Other, Wcs }
    public class BasePart { public enum Units { Millimeters, Inches, Unknown } }
    public class Part : BasePart
    {
        public Tag Tag = Tag.Part;
        public bool IsModified = true, Aligned = true;
        public Body[] Curves = new Body[0];
        public Body[] Features = new Body[0];
        public Body[] Sketches = new Body[0];
        public Body[] Expressions = new Body[0];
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
        public enum UndoMarkId { Plate, Other }
        public UndoMarkId NewestVisibleUndoMark;
        public bool Undone;
        public bool DoesUndoMarkExist(UndoMarkId mark, string name) { return true; }
        public Part Work;
        public void UndoToMark(UndoMarkId mark, string name) { Undone = true; Work.Bodies = new Body[0]; }
        public void DeleteUndoMark(UndoMarkId mark, string name) {}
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
        public string Equation;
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
            min[0] = -10; min[1] = -5;
            size[0] = 20; size[1] = 10; size[2] = 12.5;
        }
    }
}

namespace NxMcp.GuiBridge
{
    partial class Executor
    {
        internal Session session = new Session();
        private Executor objects { get { return this; } }
        private void InvalidatePart(string id) {}
        private static Exception Invalid(string message) { return new InvalidOperationException(message); }
        private static bool DefaultFrame(Part work) { return work.Aligned; }
        private static void VerifyHoles(Body body, PlatePlan plan) { throw Invalid("moved hole"); }

        internal System.Collections.Generic.HashSet<string> unsafeParts = new System.Collections.Generic.HashSet<string>();
        internal Executor(Part work, PlatePlan plan)
        {
            session.Work = work;
            plateTask = new PlateTask { Before = new PlateState(work), After = new PlateState(work),
                Mark = Session.UndoMarkId.Plate, Plan = plan, Body = work.Bodies[0].Tag };
        }
    }
}

class MeasurementTests
{
    static Part part = new Part();
    static void Check(string expected, params Body[] selected)
    {
        double[] values;
        string result = PanelMeasurement.Read(part, selected, out values);
        if (values != null && values.Length != 1 && values.Length != 4)
            throw new Exception("unexpected measurement shape");
        if (!result.Contains(expected)) throw new Exception(expected + " vs " + result);
    }

    static void Compare(double value, string target, string tolerance, bool gap, string expected)
    {
        string delta;
        string state = PanelMeasurement.Compare(value, target, tolerance, gap, out delta);
        if (state != expected) throw new Exception(target + " / " + tolerance + " -> " + state);
        if (value == 12.5 && target == "13" && delta != "-0.5") throw new Exception(delta);
    }

    static void CheckUndo(string scenario, bool allowed)
    {
        var work = new Part { Bodies = new[] { new Body { Tag = Tag.Other } } };
        work.Features = new[] { new Body { Tag = Tag.Wcs } };
        work.Curves = new[] { new Body { Tag = Tag.Wcs } };
        var plan = PlatePlan.Parse("20", "10", "12.5");
        if (scenario == "moved hole") plan = PlatePlan.Parse("20", "10", "12.5", "2", "3");
        var executor = new Executor(work, plan);
        if (scenario == "recycled part")
        {
            work = new Part { Tag = work.Tag, Features = work.Features, Curves = work.Curves, Bodies = work.Bodies };
            executor.session.Work = work;
        }
        if (scenario == "curve") work.Curves = new[] { work.Curves[0], new Body() };
        if (scenario == "replace") work.Curves = new[] { new Body { Tag = Tag.Other } };
        if (scenario == "feature") work.Features[0].Tag = Tag.Other;
        if (scenario == "expression") work.Expressions = new[] { new Body { Equation = "a=1" } };
        if (scenario == "WCS") work.Aligned = false;
        if (scenario == "saved") work.IsModified = false;
        if (scenario == "edit") executor.session.NewestVisibleUndoMark = Session.UndoMarkId.Other;
        Part.Volume = scenario == "volume" ? 2499 : plan.Volume;
        try { executor.Undo(work, plan); }
        catch (InvalidOperationException) { if (allowed) throw; }
        finally { Part.Volume = 2500; }
        if (executor.session.Undone != allowed)
        {
            Console.Error.WriteLine("Unexpected undo result: " + scenario);
            Environment.Exit(1);
        }
    }

    static void Main()
    {
        System.Threading.Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        CheckUndo("original", true);
        CheckUndo("recycled part", false);
        foreach (string change in new[] { "saved", "edit", "volume", "moved hole", "WCS", "curve", "replace", "feature", "expression" })
            CheckUndo(change, false);
        foreach (string bad in new[] { "", "0", "-1", "NaN", "Infinity", "1,000", "20mm", "1e999" })
        {
            if (PlatePlan.Parse(bad, "60", "20") != null ||
                PlatePlan.Parse("100", bad, "20") != null ||
                PlatePlan.Parse("100", "60", bad) != null) throw new Exception("invalid plate");
        }
        var plate = PlatePlan.Parse("100", "60", "20");
        var origin = new[] { -50.0, -30.0, 0.0 };
        var correct = new[] { 100.0, 60.0, 20.0, 120000.0 };
        if (!plate.Matches(origin, correct)) throw new Exception("plate rejected");
        foreach (int axis in new[] { 0, 1, 2 })
        {
            var shifted = (double[])origin.Clone();
            shifted[axis] -= 20;
            if (plate.Matches(shifted, correct)) throw new Exception("wrong placement");
        }
        foreach (int field in new[] { 0, 1, 2, 3 })
        {
            var wrong = (double[])correct.Clone();
            wrong[field] += 1;
            if (plate.Matches(origin, wrong)) throw new Exception("wrong geometry");
        }
        if (plate.Matches(origin, null)) throw new Exception("missing reading");
        var drilled = PlatePlan.Parse("120", "80", "10", "9", "12");
        if (drilled == null || drilled.OffsetX != 48 || drilled.OffsetY != 28 ||
            Math.Abs(drilled.Volume - (96000 - 810 * Math.PI)) > 1e-8)
            throw new Exception("wrong drilled plate");
        foreach (string margin in new[] { "", "-1", "4.5", "3", "35.5", "40", "65" })
            if (PlatePlan.Parse("120", "80", "10", "9", margin) != null)
                throw new Exception("invalid margin " + margin);
        if (PlatePlan.Parse("80", "120", "10", "9", "36") != null ||
            PlatePlan.Parse("80", "120", "10", "", "12") != null ||
            PlatePlan.Parse("80", "120", "10", "0", "12") != null)
            throw new Exception("overlap or missing diameter");
        if (drilled.HoleIndex(48, -28, 4.5) == drilled.HoleIndex(-48, -28, 4.5) ||
            drilled.HoleIndex(48, -28, 4.5) < 0 || drilled.HoleIndex(48, 27, 4.5) >= 0 ||
            drilled.HoleIndex(48, 28, 4) >= 0) throw new Exception("hole check");
        var a = new Body();
        var b = new Body();
        Check("没有实体");
        double[] values;
        PanelMeasurement.Read(part, new Body[0], out values);
        if (values != null) throw new Exception("no reading expected");
        part.Bodies = new[] { a };
        Check("20 × 10 × 12.5 mm");
        Check("2500 mm³");
        PanelMeasurement.Read(part, new Body[0], out values);
        if (string.Join(",", values) != "20,10,12.5,2500") throw new Exception("wrong axes");
        Compare(values[2], "13", "0.5", false, "通过");
        Compare(values[2], "13", "0.49", false, "超差");
        Compare(values[3], "2500", "0", false, "通过");
        Compare(1.1, "1", "0.1", false, "通过");
        Compare(1.00000000001, "1", "0", false, "超差");
        Compare(0, "0", "0", true, "通过");
        Compare(0, "0", "0", false, "输入无效");
        Compare(1, "", "", false, "未核对");
        Compare(1, "", "1", false, "输入无效");
        Compare(1, "1", "", false, "输入无效");
        Compare(1, "1", "-1", false, "输入无效");
        foreach (string bad in new[] { "NaN", "Infinity", "-1", "1,000", "2mm", "1e999" })
            Compare(1, bad, "1", false, "输入无效");
        if (!Part.Disposed) throw new Exception("leaked measurement");
        part.Bodies = new[] { a, b };
        Check("多个实体");
        Check("2500 mm³", a);
        Check("最小距离 0 mm", a, b);
        PanelMeasurement.Read(part, new[] { a, b }, out values);
        if (values.Length != 1 || values[0] != 0) throw new Exception("zero gap");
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
        string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "language.txt");
        UiText.Load(path);
        if (UiText.English || !UiText.Switch(path)) throw new Exception("default language");
        UiText.Load(path);
        if (!UiText.English) throw new Exception("English preference");
        Check("Unknown units", a);
        Compare(12.5, "13", "0.5", false, "Pass");
        Compare(12.5, "13", "0.49", false, "Fail");
        Compare(1, "", "", false, "Skipped");
        if (PanelMeasurement.Verdict(4, 4, 0) != "Pass" ||
            PanelMeasurement.Verdict(4, 3, 0) != "Unverified" ||
            PanelMeasurement.Verdict(4, 0, 1) != "Mismatch" ||
            PanelMeasurement.Verdict(0, 0, 0) != "Unverified") throw new Exception("verdict");
        Compare(1, "", "1", false, "Invalid");
        part.PartUnits = BasePart.Units.Millimeters;
        Check("Minimum distance 0 mm", a, b);
        if (!UiText.Switch(path)) throw new Exception("switch back");
        UiText.Load(path);
        Check("最小距离 0 mm", a, b);
        System.IO.File.WriteAllText(path, "unknown");
        UiText.Load(path);
        if (UiText.English) throw new Exception("invalid language");
    }
}
