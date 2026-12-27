// Test-only startup DLL. Never deploy in a user's startup directory.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using NXOpen;

public static class CopilotGuiAcceptance
{
    static Timer timer;
    static string root, log;
    static Assembly bridge;
    const BindingFlags Flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static int Startup()
    {
        root = Environment.GetEnvironmentVariable("NX_MCP_GUI_TEST_ROOT");
        if (string.IsNullOrEmpty(root) || root != Environment.GetEnvironmentVariable("NX_MCP_WORKSPACE") ||
            !Path.IsPathRooted(root) || !File.Exists(Path.Combine(root, "disposable.test"))) return 0;
        log = Path.Combine(root, "gui-check.txt");
        if (File.Exists(log)) return 0;
        bridge = Assembly.LoadFrom(Path.Combine(root, "plugin", "NxMcpGuiBridge.dll"));
        bridge.GetType("NxMcpGuiBridge", true).GetMethod("Startup", Flags).Invoke(null, null);
        timer = new Timer { Interval = 8000 };
        timer.Tick += Check;
        timer.Start();
        return 0;
    }

    static Type Find(string name) { return bridge.GetType("NxMcp.GuiBridge." + name, true); }
    static void Record(string text) { File.AppendAllText(log, text + Environment.NewLine); }

    static void CheckModalQueue(object dispatcher, Type panel)
    {
        var history = dispatcher.GetType().GetField("History", Flags).GetValue(dispatcher);
        Func<Array> rows = () => (Array)history.GetType().GetMethod("Snapshot", Flags)
            .Invoke(history, new object[] { false });
        Func<string> phase = delegate {
            var snapshot = rows();
            if (snapshot.Length == 0) return "";
            object row = snapshot.GetValue(0);
            return (string)row.GetType().GetField("Phase", Flags).GetValue(row);
        };
        if (rows().Length != 0) throw new Exception("Expected a dedicated empty call history");
        Task<object> pending = null;
        using (var wait = new Timer { Interval = 100 })
        using (var dialog = new Form { ShowInTaskbar = false, Text = "NX MCP modal acceptance" })
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            wait.Tick += delegate {
                if (phase() == "Waiting" || DateTime.UtcNow > deadline) dialog.Close();
            };
            Func<bool> hold = delegate {
                pending = Task.Run(() => dispatcher.GetType().GetMethod("Call", Flags).Invoke(dispatcher,
                    new object[] { "nx_status", new System.Collections.Generic.Dictionary<string, object>() }));
                wait.Start();
                dialog.ShowDialog();
                wait.Stop();
                return !pending.IsCompleted && phase() == "Waiting";
            };
            var command = dispatcher.GetType().GetMethod("RunPanelCommand", Flags).MakeGenericMethod(typeof(bool));
            if (!(bool)command.Invoke(dispatcher, new object[] { hold }))
                throw new Exception("A queued status call must wait for the modal panel command");
        }
        var timeout = DateTime.UtcNow.AddSeconds(15);
        while (!pending.IsCompleted && DateTime.UtcNow < timeout)
        {
            Application.DoEvents();
            System.Threading.Thread.Sleep(10);
        }
        if (!pending.IsCompleted || pending.Result == null || phase() != "Completed" || rows().Length != 1)
            throw new Exception("Expected one completed request after modal close");
        for (int i = 0; i < 2; i++)
        {
            panel.GetMethod("ClosePanel", Flags).Invoke(null, null);
            panel.GetMethod("Open", Flags).Invoke(null, null);
            var view = panel.GetField("instance", Flags).GetValue(null);
            panel.GetMethod("ShowHistory", Flags).Invoke(view, new object[] { dispatcher });
            var list = (ListView)panel.GetField("calls", Flags).GetValue(view);
            if (list.Items.Count != 1 || list.Items[0].Text != "nx_status")
                throw new Exception("Missing or duplicated request after panel reopen");
        }
        Record("modal wait -> completed once, two panel reopens preserved one request");
    }

    static void Check(object sender, EventArgs args)
    {
        timer.Stop();
        try
        {
            var nx = Session.GetSession();
            if (nx.IsBatch || nx.Parts.Work != null || nx.Parts.Display != null)
                throw new Exception("Expected empty GUI");
            var dispatcher = Find("BridgeHost").GetProperty("Dispatcher", Flags).GetValue(null, null);
            var executor = dispatcher.GetType().GetField("PanelExecutor", Flags).GetValue(dispatcher);
            var run = dispatcher.GetType().GetMethod("RunPlate", Flags);
            var parse = Find("PlatePlan").GetMethod("Parse", Flags);
            var panel = Find("CopilotPanel");
            var selection = UI.GetUI().SelectionManager;
            Record(nx.GetEnvironmentVariableValue("UGII_VERSION"));
            CheckModalQueue(dispatcher, panel);
            foreach (string scenario in new[] { "preview", "undo", "save", "user-feature", "selection", "linked" })
            {
                string path = Path.Combine(root, scenario + ".prt");
                if (nx.Parts.Work != null || File.Exists(path)) throw new Exception("Refusing existing part");
                var part = nx.Parts.NewDisplay(path, Part.Units.Millimeters);
                var baseline = part.Features.ToArray().Length;
                var plan = parse.Invoke(null, new object[] { "120", "80", "10", null, null });
                if (scenario == "preview")
                {
                    var view = panel.GetField("instance", Flags).GetValue(null);
                    panel.GetMethod("RefreshPanel", Flags).Invoke(view, new object[] { null, EventArgs.Empty });
                    var form = panel.GetField("plateForm", Flags).GetValue(view);
                    var click = form.GetType().GetMethod("Run", Flags);
                    click.Invoke(form, new object[] { null, EventArgs.Empty });
                    if (form.GetType().GetField("confirmed", Flags).GetValue(form) == null)
                        throw new Exception("Missing plate preview");
                    var manual = part.Expressions.Create("manual_parameter=42");
                    click.Invoke(form, new object[] { null, EventArgs.Empty });
                    if (part.Bodies.ToArray().Length != 0 || part.Features.ToArray().Length != baseline ||
                        manual.Value != 42 || form.GetType().GetField("confirmed", Flags).GetValue(form) != null)
                        throw new Exception("Stale preview changed the model");
                    Record("preview rejected after expression edit");
                    part.Close(BasePart.CloseWholeTree.False, BasePart.CloseModified.CloseModified, null);
                    continue;
                }
                if (scenario == "linked")
                {
                    plan = parse.Invoke(null, new object[] { "120", "80", "10", "9", "12" });
                    plan = plan.GetType().GetMethod("WithExpressions", Flags).Invoke(plan, null);
                }
                dispatcher.GetType().GetMethod("PreviewPlate", Flags)
                    .Invoke(dispatcher, new object[] { part, plan });
                run.Invoke(dispatcher, new object[] { part.Tag, plan, false });
                Record(scenario + " created");
                if (scenario == "linked")
                {
                    var next = parse.Invoke(null, new object[] { "160", "80", "10", "9", "12" });
                    next = next.GetType().GetMethod("WithExpressions", Flags).Invoke(next, null);
                    var resize = executor.GetType().GetMethod("ResizePlate", Flags);
                    Record((string)resize.Invoke(executor, new object[] { part.Tag, plan, next }));
                    plan = next;
                    var inventory = (string)executor.GetType().GetMethod("ModelInventory", Flags)
                        .Invoke(executor, new object[] { part });
                    if (!inventory.Contains("nxp_length") || !inventory.Contains("nxp_margin"))
                        throw new Exception("Missing linked dimensions");
                    if (!inventory.Contains("120 × 80 × 10") || !inventory.Contains("160 × 80 × 10") ||
                        !inventory.Contains("EXTRUDE") || !inventory.Contains("Ø9"))
                        throw new Exception("Missing verified task history");
                    Record("inventory includes original and updated dimensions");
                }
                if (scenario == "undo")
                {
                    panel.GetMethod("ClosePanel", Flags).Invoke(null, null);
                    panel.GetMethod("Open", Flags).Invoke(null, null);
                    var window = (Form)panel.GetField("instance", Flags).GetValue(null);
                    if (window == null || !window.Visible) throw new Exception("Reopen failed");
                    Record("window reopened");
                }
                if (scenario == "save")
                    using (var status = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
                        if (part.IsModified) throw new Exception("Save failed");
                if (scenario == "user-feature" || scenario == "selection")
                {
                    var body = part.Bodies.ToArray().Single();
                    var face = executor.GetType().GetMethod("PlateFace", Flags);
                    var top = (Face)face.Invoke(null, new object[] { body, 10.0 });
                    var bottom = (Face)face.Invoke(null, new object[] { body, 0.0 });
                    if (scenario == "user-feature")
                    {
                        Tag tag;
                        NXOpen.UF.UFSession.GetUFSession().Modl.CreateSimpleHole(
                            new double[] { 0, 0, 10 }, new double[] { 0, 0, -1 },
                            "9", "10", "118", top.Tag, bottom.Tag, out tag);
                    }
                    else
                    {
                        var read = executor.GetType().GetMethod("SelectedTop", Flags);
                        var drill = executor.GetType().GetMethod("DrillSelected", Flags);
                        selection.ClearGlobalSelectionList();
                        selection.RequestSelections(new TaggedObject[] { top });
                        var target = read.Invoke(executor, null);
                        selection.ClearGlobalSelectionList();
                        selection.RequestSelections(new TaggedObject[] { bottom });
                        bool refused = false;
                        try { drill.Invoke(executor, new object[] { target, 48.0, 28.0, 9.0 }); }
                        catch (TargetInvocationException error)
                        {
                            if (error.InnerException.GetType().Name != "NxToolError") throw;
                            refused = true;
                        }
                        if (!refused || body.GetFaces().Length != 6) throw new Exception("Stale selection accepted");
                        Record("changed selection refused");
                        selection.ClearGlobalSelectionList();
                        selection.RequestSelections(new TaggedObject[] { top });
                        target = read.Invoke(executor, null);
                        drill.Invoke(executor, new object[] { target, 48.0, 28.0, 9.0 });
                        selection.ClearGlobalSelectionList();
                    }
                    if (!part.Features.ToArray().Any(f => f.FeatureType == "SIMPLE HOLE"))
                        throw new Exception("Missing hole");
                }
                bool rejected = false;
                try { run.Invoke(dispatcher, new object[] { part.Tag, plan, true }); }
                catch (TargetInvocationException error)
                {
                    if (error.InnerException.GetType().Name != "NxToolError") throw;
                    rejected = true;
                }
                if (rejected != (scenario != "undo" && scenario != "linked") || part.Bodies.ToArray().Length != (rejected ? 1 : 0) ||
                    (!rejected && part.Features.ToArray().Length != baseline))
                    throw new Exception("Unexpected undo outcome");
                if (nx.Parts.Work != part) throw new Exception("Ownership changed");
                Record(scenario + " undo rejected=" + rejected);
                part.Close(BasePart.CloseWholeTree.False, BasePart.CloseModified.CloseModified, null);
            }
            Record("PASS");
        }
        catch (Exception error) { Record("FAIL " + error); }
    }

    public static int GetUnloadOption(string arg) { return (int)Session.LibraryUnloadOption.AtTermination; }
}
