// NX MCP GUI bridge: an NX Open .NET add-in that serves NX MCP bridge protocol v1
// from inside an interactive NX session without blocking the NX user interface.
//
// A background thread owns the authenticated loopback socket. Every NXOpen call is
// marshaled onto NX's UI thread through a hidden WinForms control and runs only
// while NX grants UF_UI_lock_ug_access, i.e. between user commands. The JSON-RPC
// envelope, error codes and command results match src/nx_mcp/nx_bridge.py, so the
// Python MCP sidecar works unchanged. See docs/gui-bridge.md.
//
// Written for the in-box .NET Framework compiler (C# 5); build with build.ps1.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NXOpen.UF;
using Thread = System.Threading.Thread;

/// <summary>NX entry points: Startup (startup folder), Main (File > Execute > NX Open).</summary>
public static class NxMcpGuiBridge
{
    public static int Startup()
    {
        NxMcp.GuiBridge.BridgeHost.StartFromStartup();
        return 0;
    }

    public static void Main(string[] args)
    {
        NxMcp.GuiBridge.BridgeHost.Toggle();
#if COPILOT
        if (NxMcp.GuiBridge.BridgeHost.Running) NxMcp.GuiBridge.CopilotPanel.Open();
#endif
    }

    public static int GetUnloadOption(string arg)
    {
        return (int)Session.LibraryUnloadOption.AtTermination;
    }
}

namespace NxMcp.GuiBridge
{
    internal static class Protocol
    {
        public const int Version = 1;
        public const int MaxMessageBytes = 1024 * 1024;
        public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
        public static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    }

    /// <summary>
    /// Set built on Dictionary (mscorlib). NX's journal compiler references mscorlib but
    /// not System.Core, where System.Collections.Generic.HashSet lives, so the source can
    /// only run as a journal with a set of its own. It keeps the HashSet name because a
    /// type in the enclosing namespace takes precedence over the using directive in both
    /// builds, and because tests/test_bridge_parity.py reads the Mutations declaration by
    /// that literal name. IEnumerable exists only for the collection initializer syntax.
    /// </summary>
    internal sealed class HashSet<T> : IEnumerable
    {
        private readonly Dictionary<T, bool> items = new Dictionary<T, bool>();

        public bool Add(T value)
        {
            if (items.ContainsKey(value)) return false;
            items[value] = true;
            return true;
        }

        public bool Contains(T value) { return items.ContainsKey(value); }

        public bool Remove(T value) { return items.Remove(value); }

        public int Count { get { return items.Count; } }

        public IEnumerator GetEnumerator() { return items.Keys.GetEnumerator(); }
    }

    internal sealed class NxToolError : Exception
    {
        public readonly string Code;
        public string Suggestion;
        public readonly object NxCode;
        public readonly bool Retryable;
        public readonly Dictionary<string, object> Details;

        public NxToolError(string code, string message)
            : this(code, message, null, null, false, null)
        {
        }

        public NxToolError(
            string code,
            string message,
            string suggestion,
            object nxCode,
            bool retryable,
            Dictionary<string, object> details)
            : base(message)
        {
            Code = code;
            Suggestion = suggestion;
            NxCode = nxCode;
            Retryable = retryable;
            Details = details ?? new Dictionary<string, object>();
        }

        public Dictionary<string, object> ToDictionary()
        {
            var result = new Dictionary<string, object>();
            result["status"] = "error";
            result["code"] = Code;
            result["message"] = Message;
            result["retryable"] = Retryable;
            if (!string.IsNullOrEmpty(Suggestion))
            {
                result["suggestion"] = Suggestion;
            }
            if (NxCode != null)
            {
                result["nx_code"] = NxCode;
            }
            if (Details.Count > 0)
            {
                result["details"] = Details;
            }
            return result;
        }

        public static Dictionary<string, object> State(string executionState)
        {
            var details = new Dictionary<string, object>();
            details["execution_state"] = executionState;
            return details;
        }
    }

    internal sealed class WorkspaceViolation : Exception
    {
        public WorkspaceViolation()
            : base("Path must stay inside the configured workspace")
        {
        }
    }

    /// <summary>Strict, culture-invariant JSON for the bridge envelope.</summary>
    internal static class Json
    {
        private const int MaxDepth = 100;

        public static object Parse(string text)
        {
            var parser = new Parser(text);
            parser.SkipWhitespace();
            object value = parser.ParseValue(0);
            parser.SkipWhitespace();
            if (!parser.AtEnd)
            {
                throw new FormatException("Unexpected trailing JSON content");
            }
            return value;
        }

        public static string Serialize(object value)
        {
            var builder = new StringBuilder();
            Write(builder, value, 0);
            return builder.ToString();
        }

        private static void Write(StringBuilder builder, object value, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new ArgumentException("JSON value is nested too deeply");
            }
            if (value == null)
            {
                builder.Append("null");
            }
            else if (value is string)
            {
                WriteString(builder, (string)value);
            }
            else if (value is bool)
            {
                builder.Append((bool)value ? "true" : "false");
            }
            else if (value is int || value is long || value is uint || value is ulong || value is short)
            {
                builder.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
            }
            else if (value is double || value is float || value is decimal)
            {
                double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (double.IsNaN(number) || double.IsInfinity(number))
                {
                    throw new ArgumentException("Non-finite JSON numbers are not allowed");
                }
                builder.Append(number.ToString("R", CultureInfo.InvariantCulture));
            }
            else if (value is IDictionary)
            {
                builder.Append('{');
                bool first = true;
                foreach (DictionaryEntry entry in (IDictionary)value)
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }
                    first = false;
                    WriteString(builder, Convert.ToString(entry.Key, CultureInfo.InvariantCulture));
                    builder.Append(':');
                    Write(builder, entry.Value, depth + 1);
                }
                builder.Append('}');
            }
            else if (value is IEnumerable)
            {
                builder.Append('[');
                bool first = true;
                foreach (object item in (IEnumerable)value)
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }
                    first = false;
                    Write(builder, item, depth + 1);
                }
                builder.Append(']');
            }
            else
            {
                throw new ArgumentException("Unsupported JSON value type: " + value.GetType().Name);
            }
        }

        private static void WriteString(StringBuilder builder, string text)
        {
            builder.Append('"');
            foreach (char character in text)
            {
                switch (character)
                {
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (character < 0x20)
                        {
                            builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(character);
                        }
                        break;
                }
            }
            builder.Append('"');
        }

        private sealed class Parser
        {
            private readonly string text;
            private int index;

            public Parser(string text)
            {
                this.text = text;
            }

            public bool AtEnd
            {
                get { return index >= text.Length; }
            }

            public void SkipWhitespace()
            {
                while (!AtEnd && (text[index] == ' ' || text[index] == '\t' || text[index] == '\n' || text[index] == '\r'))
                {
                    index++;
                }
            }

            public object ParseValue(int depth)
            {
                if (depth > MaxDepth)
                {
                    throw new FormatException("JSON value is nested too deeply");
                }
                if (AtEnd)
                {
                    throw new FormatException("Unexpected end of JSON");
                }
                char character = text[index];
                if (character == '{')
                {
                    return ParseObject(depth + 1);
                }
                if (character == '[')
                {
                    return ParseArray(depth + 1);
                }
                if (character == '"')
                {
                    return ParseString();
                }
                if (character == '-' || (character >= '0' && character <= '9'))
                {
                    return ParseNumber();
                }
                if (Consume("true"))
                {
                    return true;
                }
                if (Consume("false"))
                {
                    return false;
                }
                if (Consume("null"))
                {
                    return null;
                }
                throw new FormatException("Invalid JSON value");
            }

            private bool Consume(string literal)
            {
                if (string.CompareOrdinal(text, index, literal, 0, literal.Length) != 0)
                {
                    return false;
                }
                index += literal.Length;
                return true;
            }

            private void Expect(char character)
            {
                if (AtEnd || text[index] != character)
                {
                    throw new FormatException("Expected '" + character + "' in JSON");
                }
                index++;
            }

            private Dictionary<string, object> ParseObject(int depth)
            {
                Expect('{');
                var result = new Dictionary<string, object>(StringComparer.Ordinal);
                SkipWhitespace();
                if (!AtEnd && text[index] == '}')
                {
                    index++;
                    return result;
                }
                while (true)
                {
                    SkipWhitespace();
                    if (AtEnd || text[index] != '"')
                    {
                        throw new FormatException("Expected a JSON object key");
                    }
                    string key = ParseString();
                    SkipWhitespace();
                    Expect(':');
                    SkipWhitespace();
                    result[key] = ParseValue(depth);
                    SkipWhitespace();
                    if (!AtEnd && text[index] == ',')
                    {
                        index++;
                        continue;
                    }
                    Expect('}');
                    return result;
                }
            }

            private List<object> ParseArray(int depth)
            {
                Expect('[');
                var result = new List<object>();
                SkipWhitespace();
                if (!AtEnd && text[index] == ']')
                {
                    index++;
                    return result;
                }
                while (true)
                {
                    SkipWhitespace();
                    result.Add(ParseValue(depth));
                    SkipWhitespace();
                    if (!AtEnd && text[index] == ',')
                    {
                        index++;
                        continue;
                    }
                    Expect(']');
                    return result;
                }
            }

            private string ParseString()
            {
                Expect('"');
                var builder = new StringBuilder();
                while (true)
                {
                    if (AtEnd)
                    {
                        throw new FormatException("Unterminated JSON string");
                    }
                    char character = text[index++];
                    if (character == '"')
                    {
                        return builder.ToString();
                    }
                    if (character < 0x20)
                    {
                        throw new FormatException("Control character in JSON string");
                    }
                    if (character != '\\')
                    {
                        builder.Append(character);
                        continue;
                    }
                    if (AtEnd)
                    {
                        throw new FormatException("Unterminated JSON escape");
                    }
                    char escape = text[index++];
                    switch (escape)
                    {
                        case '"':
                            builder.Append('"');
                            break;
                        case '\\':
                            builder.Append('\\');
                            break;
                        case '/':
                            builder.Append('/');
                            break;
                        case 'b':
                            builder.Append('\b');
                            break;
                        case 'f':
                            builder.Append('\f');
                            break;
                        case 'n':
                            builder.Append('\n');
                            break;
                        case 'r':
                            builder.Append('\r');
                            break;
                        case 't':
                            builder.Append('\t');
                            break;
                        case 'u':
                            if (index + 4 > text.Length)
                            {
                                throw new FormatException("Invalid JSON unicode escape");
                            }
                            builder.Append((char)int.Parse(
                                text.Substring(index, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                            index += 4;
                            break;
                        default:
                            throw new FormatException("Invalid JSON escape");
                    }
                }
            }

            private object ParseNumber()
            {
                int start = index;
                if (text[index] == '-')
                {
                    index++;
                }
                if (AtEnd)
                {
                    throw new FormatException("Invalid JSON number");
                }
                if (text[index] == '0')
                {
                    index++;
                }
                else if (text[index] >= '1' && text[index] <= '9')
                {
                    SkipDigits();
                }
                else
                {
                    throw new FormatException("Invalid JSON number");
                }
                bool integral = true;
                if (!AtEnd && text[index] == '.')
                {
                    integral = false;
                    index++;
                    RequireDigits();
                }
                if (!AtEnd && (text[index] == 'e' || text[index] == 'E'))
                {
                    integral = false;
                    index++;
                    if (!AtEnd && (text[index] == '+' || text[index] == '-'))
                    {
                        index++;
                    }
                    RequireDigits();
                }
                string token = text.Substring(start, index - start);
                long whole;
                if (integral && long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out whole))
                {
                    return whole;
                }
                double number = double.Parse(token, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (double.IsNaN(number) || double.IsInfinity(number))
                {
                    throw new FormatException("Non-finite JSON numbers are not allowed");
                }
                return number;
            }

            private void RequireDigits()
            {
                if (AtEnd || text[index] < '0' || text[index] > '9')
                {
                    throw new FormatException("Invalid JSON number");
                }
                SkipDigits();
            }

            private void SkipDigits()
            {
                while (!AtEnd && text[index] >= '0' && text[index] <= '9')
                {
                    index++;
                }
            }
        }
    }

    internal sealed class Workspace
    {
        public readonly string Root;

        public Workspace(string root)
        {
            Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        /// <summary>Normalize a path and reject anything outside the root or behind a link.</summary>
        public string EnsureInside(string path)
        {
            if (string.IsNullOrEmpty(path) || path.IndexOf('\0') >= 0)
            {
                throw new WorkspaceViolation();
            }
            string full;
            try
            {
                full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception)
            {
                throw new WorkspaceViolation();
            }
            bool inside = string.Equals(full, Root, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (!inside)
            {
                throw new WorkspaceViolation();
            }
            // Path.GetFullPath does not follow junctions or symlinks, so refuse to cross one.
            string current = Root;
            foreach (string part in full.Substring(Root.Length).Split(
                new[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new WorkspaceViolation();
                }
            }
            return full;
        }
    }

    internal sealed class ObjectRef
    {
        public string Id;
        public string Kind;
        public string Name;
        public string PartId;

        public Dictionary<string, object> ToDictionary()
        {
            var result = new Dictionary<string, object>();
            result["id"] = Id;
            result["kind"] = Kind;
            result["name"] = Name;
            result["part_id"] = PartId;
            return result;
        }
    }

    /// <summary>Opaque, session-scoped IDs for live NXOpen objects (mirrors ObjectRegistry).</summary>
    internal sealed class ObjectRegistry
    {
        private sealed class Entry
        {
            public object Value;
            public ObjectRef Reference;
        }

        private readonly Dictionary<string, Entry> objects = new Dictionary<string, Entry>();
        private readonly HashSet<string> staleIds = new HashSet<string>();
        private readonly Dictionary<string, string> identities = new Dictionary<string, string>();

        public ObjectRef Register(object value, string kind, string name, string partId)
        {
            string identityKey = partId + "|" + kind + "|" + Executor.Identity(value);
            string existing;
            if (identities.TryGetValue(identityKey, out existing))
            {
                return objects[existing].Reference;
            }
            var reference = new ObjectRef
            {
                Id = "obj_" + Guid.NewGuid().ToString("N"),
                Kind = kind,
                Name = name,
                PartId = partId,
            };
            objects[reference.Id] = new Entry { Value = value, Reference = reference };
            identities[identityKey] = reference.Id;
            return reference;
        }

        public object Resolve(string objectId, string expectedKind, string partId)
        {
            Entry entry;
            if (!objects.TryGetValue(objectId, out entry))
            {
                string code = staleIds.Contains(objectId) ? "NX_OBJECT_STALE" : "NX_OBJECT_NOT_FOUND";
                throw new NxToolError(code, "Object reference is not valid: " + objectId);
            }
            if (expectedKind != null && entry.Reference.Kind != expectedKind)
            {
                throw new NxToolError(
                    "NX_OBJECT_TYPE_MISMATCH", "Expected " + expectedKind + ", got " + entry.Reference.Kind);
            }
            if (partId != null && entry.Reference.PartId != partId)
            {
                throw new NxToolError("NX_OBJECT_STALE", "Object reference belongs to a different work part");
            }
            return entry.Value;
        }

        public void InvalidatePart(string partId)
        {
            var invalid = new List<string>();
            foreach (KeyValuePair<string, Entry> pair in objects)
            {
                if (pair.Value.Reference.PartId == partId)
                {
                    invalid.Add(pair.Key);
                }
            }
            foreach (string objectId in invalid)
            {
                objects.Remove(objectId);
                staleIds.Add(objectId);
            }
            var keep = new Dictionary<string, string>();
            foreach (KeyValuePair<string, string> pair in identities)
            {
                if (!pair.Key.StartsWith(partId + "|", StringComparison.Ordinal))
                {
                    keep[pair.Key] = pair.Value;
                }
            }
            identities.Clear();
            foreach (KeyValuePair<string, string> pair in keep)
            {
                identities[pair.Key] = pair.Value;
            }
        }
    }

    /// <summary>C# port of NXOpenExecutor: the certified commands against the live session.</summary>
    internal sealed partial class Executor
    {
        private delegate Dictionary<string, object> Handler(Dictionary<string, object> values);

        private sealed class Command
        {
            public string[] Required;
            public Dictionary<string, object> Optional;
            public Handler Run;
        }

        private static readonly HashSet<string> Mutations = new HashSet<string>
        {
            "nx_create_sketch", "nx_sketch_line", "nx_sketch_rectangle", "nx_finish_sketch", "nx_extrude",
            "nx_add_arc",
            "nx_through_hole",
            "nx_finish_edge",
            "nx_hole_group",
            "nx_revolve_solid", "nx_combine_solids",
        };

        private static readonly HashSet<string> Queries = new HashSet<string>
        {
            "nx_inspect_box", "nx_inspect_volume", "nx_inspect_distance",
            "nx_status", "nx_list_sketches", "nx_list_bodies", "nx_list_features",
        };

        private readonly Session session;
        private readonly string nxVersion;
        private readonly Workspace workspace;
        private readonly ObjectRegistry objects = new ObjectRegistry();
        private readonly List<Session.UndoMarkId> undoMarks = new List<Session.UndoMarkId>();
        private readonly HashSet<string> unsafeParts = new HashSet<string>();
        private readonly Dictionary<string, Command> commands = new Dictionary<string, Command>();
        private string undoPartId;

        public Executor(Session session, string nxVersion, Workspace workspace)
        {
            this.session = session;
            this.nxVersion = nxVersion;
            this.workspace = workspace;
            Add("nx_status", Status);
            Add("nx_create_part", CreatePart, "path", Opt("units", "mm"));
            Add("nx_open_part", OpenPart, "path");
            Add("nx_save_part", SavePart);
            Add("nx_close_part", ClosePart, Opt("save", true));
            Add("nx_export_step", ExportStep, "path");
            Add("nx_list_sketches", delegate { return ListObjects("sketch"); });
            Add("nx_list_bodies", delegate { return ListObjects("body"); });
            Add("nx_list_features", delegate { return ListObjects("feature"); });
            Add("nx_inspect_box", InspectBox, "body_id");
            Add("nx_inspect_volume", InspectVolume, "body_id");
            Add("nx_inspect_distance", InspectDistance, "body_id", "other_body_id");
            Add("nx_create_sketch", CreateSketch, Opt("plane", "XY"), Opt("name", null));
            Add("nx_sketch_line", SketchLine, "sketch_id", "start", "end");
            Add("nx_add_arc", AddArc, "sketch_id", "center", "radius", "start_deg", "end_deg");
            Add("nx_through_hole", ThroughHole, "body_id", "center", "diameter");
            Add("nx_finish_edge", FinishEdge, "body_id", "corner", "kind", "size");
            Add("nx_hole_group", HoleGroup, "body_id", "centers", "diameter", Opt("pattern", ""));
            Add("nx_revolve_solid", RevolveSolid, "sketch_id", "axis");
            Add("nx_combine_solids", CombineSolids, "body_id", "other_body_id", "operation");
            Add("nx_sketch_rectangle", SketchRectangle, "sketch_id", "corner1", "corner2");
            Add("nx_finish_sketch", FinishSketch, "sketch_id");
            Add("nx_extrude", Extrude, "sketch_id", "distance", Opt("reverse", false));
            Add("nx_undo", Undo);
            Add("nx_fit_view", FitView);
        }

        private static KeyValuePair<string, object> Opt(string name, object defaultValue)
        {
            return new KeyValuePair<string, object>(name, defaultValue);
        }

        private void Add(string method, Handler run, params object[] parameters)
        {
            var command = new Command
            {
                Run = run,
                Optional = new Dictionary<string, object>(),
            };
            var required = new List<string>();
            foreach (object parameter in parameters)
            {
                if (parameter is string)
                {
                    required.Add((string)parameter);
                }
                else
                {
                    var optional = (KeyValuePair<string, object>)parameter;
                    command.Optional[optional.Key] = optional.Value;
                }
            }
            command.Required = required.ToArray();
            commands[method] = command;
        }

        public Dictionary<string, object> Execute(string method, Dictionary<string, object> parameters)
        {
            if ((method == "nx_add_arc" || method == "nx_through_hole" || method == "nx_finish_edge" ||
                method == "nx_hole_group" || method == "nx_revolve_solid" || method == "nx_combine_solids") &&
                Environment.GetEnvironmentVariable("NX_MCP_ENABLE_MECHANICAL") != "1")
                throw new NxToolError("NX_TOOL_NOT_FOUND", "Mechanical tools are disabled on this bridge");
            Part part = WorkPart(false);
            string partId = part != null ? PartId(part) : null;
            SyncUndoPart(partId);
            object save;
            bool discardClose = method == "nx_close_part" &&
                parameters.TryGetValue("save", out save) && save is bool && !(bool)save;
            if (partId != null && unsafeParts.Contains(partId) && !Queries.Contains(method) && !discardClose)
            {
                throw new NxToolError(
                    "NX_ROLLBACK_FAILED",
                    "This part requires recovery: close without saving and reopen, or restart the bridge.");
            }
            Command command;
            if (!commands.TryGetValue(method, out command))
            {
                throw new NxToolError("NX_TOOL_NOT_FOUND", "Unsupported bridge command: " + method);
            }
            Dictionary<string, object> values = Bind(command, parameters);
            Validate(values);
            Session.UndoMarkId undoMark = default(Session.UndoMarkId);
            bool marked = false;
            try
            {
                if (Mutations.Contains(method))
                {
                    Part work = WorkPart(true);
                    if (method != "nx_finish_sketch") NativeUnits(work);
                    if (values.ContainsKey("body_id") || method == "nx_revolve_solid")
                        workspace.EnsureInside(work.FullPath);
                    if (values.ContainsKey("body_id")) ResolveBody(work, values["body_id"]);
                    if (values.ContainsKey("other_body_id")) ResolveBody(work, values["other_body_id"]);
                    undoMark = session.SetUndoMark(Session.MarkVisibility.Visible, "NX MCP: " + method);
                    marked = true;
                }
                Dictionary<string, object> result = command.Run(values);
                Part current = WorkPart(false);
                SyncUndoPart(current != null ? PartId(current) : null);
                if (marked)
                {
                    undoMarks.Add(undoMark);
                }
                return result;
            }
            catch (WorkspaceViolation error)
            {
                throw new NxToolError("NX_PATH_OUTSIDE_WORKSPACE", error.Message);
            }
            catch (NxToolError error)
            {
                if (marked)
                {
                    Rollback(undoMark, error, partId);
                }
                throw;
            }
            catch (Exception error)
            {
                if (marked)
                {
                    Rollback(undoMark, error, partId);
                }
                NXException native = error as NXException;
                throw new NxToolError(
                    "NX_API_ERROR", error.Message, null, native != null ? (object)native.ErrorCode : null, false, null);
            }
        }

        private static Dictionary<string, object> Bind(Command command, Dictionary<string, object> parameters)
        {
            foreach (string name in parameters.Keys)
            {
                if (Array.IndexOf(command.Required, name) < 0 && !command.Optional.ContainsKey(name))
                {
                    throw SignatureMismatch();
                }
            }
            var values = new Dictionary<string, object>();
            foreach (string name in command.Required)
            {
                if (!parameters.ContainsKey(name))
                {
                    throw SignatureMismatch();
                }
                values[name] = parameters[name];
            }
            foreach (KeyValuePair<string, object> optional in command.Optional)
            {
                object value;
                values[optional.Key] = parameters.TryGetValue(optional.Key, out value) ? value : optional.Value;
            }
            return values;
        }

        private static NxToolError SignatureMismatch()
        {
            return Invalid("Command parameters do not match its signature");
        }

        private static NxToolError Invalid(string message)
        {
            return new NxToolError("NX_INVALID_ARGUMENT", message);
        }

        private void Validate(Dictionary<string, object> values)
        {
            CheckChoice(values, "units", "mm", "inch");
            CheckChoice(values, "plane", "XY", "XZ", "YZ");
            CheckChoice(values, "axis", "x", "y");
            CheckChoice(values, "operation", "unite", "subtract", "intersect");
            if (values.ContainsKey("operation") && object.Equals(values["body_id"], values["other_body_id"]))
                throw Invalid("Choose two distinct bodies");
            foreach (string field in new[] { "path", "sketch_id", "body_id", "other_body_id" })
            {
                if (values.ContainsKey(field))
                {
                    string text = values[field] as string;
                    if (text == null || text.Trim().Length == 0 || text.IndexOf('\0') >= 0)
                    {
                        throw Invalid(field + " must be a non-empty string");
                    }
                }
            }
            if (values.ContainsKey("name") && values["name"] != null && !(values["name"] is string))
            {
                throw Invalid("name must be a string or null");
            }
            foreach (string field in new[] { "save", "reverse" })
            {
                if (values.ContainsKey(field) && !(values[field] is bool))
                {
                    throw Invalid(field + " must be a boolean");
                }
            }
            if (values.ContainsKey("distance") && Number(values["distance"]) <= 0)
            {
                throw Invalid("distance must be greater than zero");
            }
            var points = new Dictionary<string, double[]>();
            if (values.ContainsKey("centers"))
            {
                CheckChoice(values, "pattern", "", "grid", "ring");
                if ((string)values["pattern"] != "" && Environment.GetEnvironmentVariable("NX_MCP_ENABLE_PATTERNS") != "1")
                    throw Invalid("Experimental patterns disabled");
                var centers = values["centers"] as List<object>;
                if (centers == null || centers.Count < 2 || centers.Count > 16)
                    throw Invalid("Expected 2 to 16 hole centers");
                foreach (var item in centers)
                {
                    var center = item as Dictionary<string, object>;
                    if (center == null || center.Count != 2 || !center.ContainsKey("x") || !center.ContainsKey("y"))
                        throw Invalid("Each center must contain x and y");
                    Number(center["x"]);
                    Number(center["y"]);
                }
                if ((string)values["pattern"] != "")
                    PatternLayout(centers, Number(values["diameter"]), (string)values["pattern"], Tag.Null);
            }
            CheckChoice(values, "kind", "fillet", "chamfer");
            if (values.ContainsKey("size") && Number(values["size"]) <= 0)
                throw Invalid("Edge size must be positive");
            if (values.ContainsKey("diameter") && Number(values["diameter"]) <= 0)
                throw Invalid("Diameter must be positive");
            if (values.ContainsKey("radius"))
            {
                double start = Number(values["start_deg"]), end = Number(values["end_deg"]);
                if (Number(values["radius"]) <= 0 || start < 0 || start >= end || end > 360)
                    throw Invalid("Require radius > 0 and 0 <= start < end <= 360");
            }
            foreach (string field in new[] { "start", "end", "corner1", "corner2", "center", "corner" })
            {
                if (values.ContainsKey(field))
                {
                    var point = values[field] as Dictionary<string, object>;
                    if (point == null || point.Count != 2 || !point.ContainsKey("x") || !point.ContainsKey("y"))
                    {
                        throw Invalid(field + " must contain x and y");
                    }
                    points[field] = new[] { Number(point["x"]), Number(point["y"]) };
                }
            }
            if (points.ContainsKey("start") && points["start"][0] == points["end"][0] &&
                points["start"][1] == points["end"][1])
            {
                throw Invalid("Line length must be non-zero");
            }
            if (points.ContainsKey("corner1") && (points["corner1"][0] == points["corner2"][0] ||
                points["corner1"][1] == points["corner2"][1]))
            {
                throw Invalid("Rectangle width and height must be non-zero");
            }
            if (values.ContainsKey("sketch_id"))
            {
                objects.Resolve((string)values["sketch_id"], "sketch", PartId(WorkPart(true)));
            }
        }

        private static void CheckChoice(Dictionary<string, object> values, string field, params string[] choices)
        {
            if (values.ContainsKey(field))
            {
                string text = values[field] as string;
                if (text == null || Array.IndexOf(choices, text) < 0)
                {
                    throw Invalid("Invalid " + field);
                }
            }
        }

        private static double Number(object value)
        {
            if (value is long || value is int || value is double)
            {
                double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (!double.IsNaN(number) && !double.IsInfinity(number))
                {
                    return number;
                }
            }
            throw Invalid("Coordinates and distances must be finite numbers");
        }

        private static string FormatNumber(object value)
        {
            if (value is double)
            {
                return ((double)value).ToString("R", CultureInfo.InvariantCulture);
            }
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private void Rollback(Session.UndoMarkId undoMark, Exception originalError, string partId)
        {
            try
            {
                session.UndoToMark(undoMark, null);
                session.DeleteUndoMark(undoMark, null);
            }
            catch (Exception rollbackError)
            {
                undoMarks.Clear();
                if (partId != null)
                {
                    unsafeParts.Add(partId);
                }
                var details = new Dictionary<string, object>();
                details["operation_error"] = originalError.Message;
                details["rollback_error"] = rollbackError.Message;
                throw new NxToolError(
                    "NX_ROLLBACK_FAILED",
                    "Operation failed and rollback requires recovery: close without saving and reopen, or restart the bridge.",
                    null,
                    null,
                    false,
                    details);
            }
            finally
            {
                if (partId != null)
                {
                    objects.InvalidatePart(partId);
                }
            }
        }

        private void SyncUndoPart(string partId)
        {
            if (undoPartId != partId)
            {
                if (undoPartId != null) objects.InvalidatePart(undoPartId);
#if COPILOT
                plateTask = null;
#endif
                undoMarks.Clear();
                undoPartId = partId;
            }
        }

        private Part WorkPart(bool required)
        {
            Part part = session.Parts.Work;
            if (part == null && required)
            {
                throw new NxToolError(
                    "NX_NO_WORK_PART", "No work part is open.", "Use nx_open_part or nx_create_part first.", null, false, null);
            }
            return part;
        }

        internal static string Identity(object value)
        {
            var native = value as TaggedObject;
            return native != null
                ? ((ulong)native.Tag).ToString(CultureInfo.InvariantCulture)
                : "clr" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value).ToString(CultureInfo.InvariantCulture);
        }

        // NX can recycle both part and sketch tags when a user closes a part outside MCP.
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Part, string> partIds =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Part, string>();

        private string PartId(Part part)
        {
            return partIds.GetValue(part, ignored => "part_" + Guid.NewGuid().ToString("N"));
        }

        private static string Name(NXObject value, string fallback)
        {
            string name = null;
            try
            {
                name = value.Name;
            }
            catch (Exception)
            {
            }
            return string.IsNullOrEmpty(name) ? fallback : name;
        }

        private Dictionary<string, object> Reference(NXObject value, string kind, Part part, string fallback)
        {
            return objects.Register(value, kind, Name(value, fallback), PartId(part)).ToDictionary();
        }

        private static Dictionary<string, object> Result(params object[] pairs)
        {
            var result = new Dictionary<string, object>();
            for (int index = 0; index < pairs.Length; index += 2)
            {
                result[(string)pairs[index]] = pairs[index + 1];
            }
            return result;
        }

        private void SwitchToModeling()
        {
            try
            {
                if (session.ApplicationName != "UG_APP_MODELING")
                {
                    session.ApplicationSwitchImmediate("UG_APP_MODELING");
                }
            }
            catch (Exception)
            {
            }
        }

        private Dictionary<string, object> Status(Dictionary<string, object> values)
        {
            Part part = WorkPart(false);
            string units = part == null ? null : NativeUnits(part);
            return Result(
                "connected", true,
                "nx_version", nxVersion,
                "bridge_protocol", Protocol.Version,
                "bridge_implementation", "csharp_gui",
                "units", units,
                "active_part", part != null ? Reference(part, "part", part, "Part") : null);
        }

        private static string NativeUnits(Part part)
        {
            if (part.PartUnits == BasePart.Units.Millimeters) return "mm";
            if (part.PartUnits == BasePart.Units.Inches) return "inch";
            throw new NxToolError("NX_UNSUPPORTED_UNITS", "Unrecognized work part units");
        }

        private Body ResolveBody(Part part, object id)
        {
            return (Body)objects.Resolve((string)id, "body", PartId(part));
        }

        private static Dictionary<string, object> Coordinates(double[] xyz)
        {
            return Result("x", xyz[0], "y", xyz[1], "z", xyz[2]);
        }

        private Dictionary<string, object> InspectBox(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Body body = ResolveBody(part, values["body_id"]);
            string units = NativeUnits(part);
            // Query exact extrema along absolute axes. Creating even a temporary CSYS
            // marks a saved part as modified on NX 2506.
            var modl = UFSession.GetUFSession().Modl;
            var low = new double[3];
            var high = new double[3];
            var size = new double[3];
            var axes = new[] { new double[] { 1, 0, 0 }, new double[] { 0, 1, 0 }, new double[] { 0, 0, 1 } };
            Face[] faces = body.GetFaces();
            for (int i = 0; i < 3; i++)
            {
                high[i] = double.NegativeInfinity;
                low[i] = double.PositiveInfinity;
                double[] direction = (double[])axes[i].Clone();
                double[] second = axes[(i + 1) % 3], third = axes[(i + 2) % 3];
                var point = new double[3];
                Tag extreme;
                foreach (Face face in faces)
                {
                    direction[i] = 1;
                    modl.AskExtreme(face.Tag, direction, second, third, out extreme, point);
                    high[i] = Math.Max(high[i], point[i]);
                    direction[i] = -1;
                    modl.AskExtreme(face.Tag, direction, second, third, out extreme, point);
                    low[i] = Math.Min(low[i], point[i]);
                }
                size[i] = high[i] - low[i];
                if (!(size[i] >= 0) || double.IsInfinity(size[i]))
                    throw new NxToolError("NX_API_ERROR", "Invalid bounding box");
            }
            return Result("min", Coordinates(low), "max", Coordinates(high),
                "dimensions", Coordinates(size), "units", units,
                "coordinate_system", "work_part_absolute", "exact", true);
        }

        private Dictionary<string, object> InspectVolume(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Body body = ResolveBody(part, values["body_id"]);
            string units = NativeUnits(part);
            if (!body.IsSolidBody)
                throw new NxToolError("NX_NOT_SOLID", "Volume requires a solid body");
            // UF mass units 4 and 1 report cubic metres and cubic inches respectively.
            var accuracy = new double[11];
            accuracy[0] = 0.999;
            var properties = new double[47];
            UFSession.GetUFSession().Modl.AskMassProps3d(new[] { body.Tag }, 1, 1,
                units == "mm" ? 4 : 1, 1.0, 1, accuracy, properties, new double[13]);
            double volume = properties[1] * (units == "mm" ? 1e9 : 1);
            if (!(volume > 0) || double.IsInfinity(volume))
                throw new NxToolError("NX_API_ERROR", "Invalid body volume");
            return Result("volume", volume, "units", units + "^3");
        }

        private Body MechanicalBody(Part part, Dictionary<string, object> values)
        {
            Body body = ResolveBody(part, values["body_id"]);
            if (NativeUnits(part) != "mm" || !body.IsSolidBody || body.IsOccurrence ||
                session.Parts.Display != part || part.ComponentAssembly.RootComponent != null)
                throw Invalid("Select a native solid in a standalone mm work part");
            return body;
        }

        private Dictionary<string, object> FinishEdge(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Body body = MechanicalBody(part, values);
            var dims = (Dictionary<string, object>)InspectBox(values)["dimensions"];
            double dx = (double)dims["x"], dy = (double)dims["y"], dz = (double)dims["z"];
            double before = (double)InspectVolume(values)["volume"];
            double size = Number(values["size"]);
            if (body.GetFaces().Length != 6 || size >= Math.Min(dx, dy) || Math.Abs(before - dx*dy*dz) > 1e-3)
                throw Invalid("Expected a plain mm block and size below both XY spans");
            double x = Coordinate(values["corner"], "x"), y = Coordinate(values["corner"], "y");
            Edge selected = null;
            foreach (Edge edge in body.GetEdges())
            {
                Point3d a, b;
                edge.GetVertices(out a, out b);
                if (Math.Abs(Math.Abs(a.Z - b.Z) - dz) > 1e-6 ||
                    Math.Abs(a.X - x) > 1e-6 || Math.Abs(b.X - x) > 1e-6 ||
                    Math.Abs(a.Y - y) > 1e-6 || Math.Abs(b.Y - y) > 1e-6) continue;
                if (selected != null) throw Invalid("Ambiguous edge");
                selected = edge;
            }
            if (selected == null) throw Invalid("Select a unique vertical corner edge");
            bool fillet = (string)values["kind"] == "fillet";
            FeatureBuilder builder = fillet ? (FeatureBuilder)part.Features.CreateEdgeBlendBuilder(null)
                : part.Features.CreateChamferBuilder(null);
            Feature feature;
            try
            {
                var collector = part.ScCollectors.CreateCollector();
                var rule = part.ScRuleFactory.CreateRuleEdgeDumb(new[] { selected });
                collector.ReplaceRules(new SelectionIntentRule[] { rule }, false);
                string dimension = size.ToString("R", CultureInfo.InvariantCulture);
                if (fillet) ((EdgeBlendBuilder)builder).AddChainset(collector, dimension);
                else
                {
                    var chamfer = (ChamferBuilder)builder;
                    chamfer.SmartCollector = collector;
                    chamfer.Option = ChamferBuilder.ChamferOption.SymmetricOffsets;
                    chamfer.FirstOffsetExp.RightHandSide = dimension;
                }
                feature = builder.CommitFeature();
            }
            finally { builder.Destroy(); }
            double removed = before - (double)InspectVolume(values)["volume"];
            double target = size * size * dz * (fillet ? 1 - Math.PI / 4 : 0.5);
            if (!(removed > 0) || Math.Abs(removed - target) > 1e-3)
                throw Invalid("Edge volume check failed");
            return Result("object", Reference(feature, "feature", part, (string)values["kind"]));
        }

        private Dictionary<string, object> HoleGroup(Dictionary<string, object> values)
        {
            if ((string)values["pattern"] != "") return PatternHoles(values);
            var holes = new List<object>();
            foreach (object center in (List<object>)values["centers"])
            {
                var hole = Result("body_id", values["body_id"], "center", center, "diameter", values["diameter"]);
                holes.Add(ThroughHole(hole)["object"]);
            }
            return Result("objects", holes);
        }

        // A null seed validates the layout before the undo mark is created.
        private static Tag PatternLayout(List<object> points, double diameter, string kind, Tag seed)
        {
            int n = points.Count, cols = 0;
            double x = Coordinate(points[0], "x"), y = Coordinate(points[0], "y");
            double cx = 0, cy = 0;
            foreach (var p in points)
            {
                if (Coordinate(p, "y") == y) cols++;
                cx += Coordinate(p, "x") / n;
                cy += Coordinate(p, "y") / n;
            }
            int rows = n / cols;
            double dx = cols > 1 ? Coordinate(points[1], "x") - x : 1;
            double dy = rows > 1 ? Coordinate(points[cols], "y") - y : 1;
            bool grid = kind == "grid";
            if (grid && (cols * rows != n || dx <= 0 || dy <= 0)) throw Invalid("Invalid grid");
            for (int i = 0; i < n; i++)
            {
                double angle = 2 * Math.PI * i / n;
                double px = Coordinate(points[i], "x"), py = Coordinate(points[i], "y");
                double ex = grid ? x + i % cols * dx : cx + (x - cx) * Math.Cos(angle);
                double ey = grid ? y + i / cols * dy : cy + (x - cx) * Math.Sin(angle);
                if (!(Math.Pow(px - ex, 2) + Math.Pow(py - ey, 2) <= 1e-12))
                    throw Invalid("Irregular pattern");
                for (int j = 0; j < i; j++)
                    if (Math.Pow(px - Coordinate(points[j], "x"), 2) +
                        Math.Pow(py - Coordinate(points[j], "y"), 2) <= diameter * diameter)
                        throw Invalid("Pattern holes touch or overlap");
            }
            if (seed == Tag.Null) return Tag.Null;
            var modl = UFSession.GetUFSession().Modl;
            var culture = CultureInfo.InvariantCulture;
            Tag result;
            if (grid)
                modl.CreateLinearIset(0, cols.ToString(culture), dx.ToString("R", culture),
                    rows.ToString(culture), dy.ToString("R", culture), new[] { seed }, out result);
            else
                modl.CreateCircularIset(0, new[] { cx, cy, 0.0 }, new[] { 0.0, 0.0, 1.0 },
                    n.ToString(culture), (360.0 / n).ToString("R", culture), new[] { seed }, out result);
            return result;
        }

        private Dictionary<string, object> PatternHoles(Dictionary<string, object> values)
        {
            var part = WorkPart(true);
            var body = MechanicalBody(part, values);
            var points = (List<object>)values["centers"];
            double d = Number(values["diameter"]);
            var box = InspectBox(values);
            var low = (Dictionary<string, object>)box["min"];
            var high = (Dictionary<string, object>)box["max"];
            foreach (var point in points)
            foreach (var axis in new[] { "x", "y" })
                if (Coordinate(point, axis) <= (double)low[axis] + d / 2 ||
                    Coordinate(point, axis) >= (double)high[axis] - d / 2)
                    throw Invalid("Pattern crosses plate boundary");
            foreach (var face in body.GetFaces())
                if (face.SolidFaceType != Face.FaceType.Planar) throw Invalid("Pattern requires a plain plate");
            double before = (double)InspectVolume(values)["volume"];
            var previous = new HashSet<Tag>();
            foreach (Feature existing in part.Features) previous.Add(existing.Tag);
            var feature = DrillHole(part, body, Result("body_id", values["body_id"], "center", points[0], "diameter", d));
            Tag tag = PatternLayout(points, d, (string)values["pattern"], feature.Tag);
            double removed = before - (double)InspectVolume(values)["volume"];
            double target = points.Count * Math.PI * d * d * ((double)high["z"] - (double)low["z"]) / 4;
            if (tag == Tag.Null || !(Math.Abs(removed - target) <= 1e-3))
                throw Invalid("Pattern feature or volume mismatch");
            var found = new HashSet<int>();
            foreach (var face in body.GetFaces())
            {
                int type, normal;
                double r, extra;
                var p = new double[3];
                var axis = new double[3];
                var bounds = new double[6];
                UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out type, p, axis, bounds, out r, out extra, out normal);
                if (type == 16 && Math.Abs(axis[2]) > 1 - 1e-8 && Math.Abs(2*r - d) <= 1e-6 &&
                    Math.Abs(bounds[2] - (double)low["z"]) <= 1e-6 && Math.Abs(bounds[5] - (double)high["z"]) <= 1e-6)
                    for (int i = 0; i < points.Count; i++)
                        if (Math.Pow(p[0] - Coordinate(points[i], "x"), 2) +
                            Math.Pow(p[1] - Coordinate(points[i], "y"), 2) <= 1e-12) found.Add(i);
            }
            if (found.Count != points.Count) throw Invalid("Pattern hole verification failed");
            // NX replaces the seed when it builds the instance set.
            Feature seed = null, array = null;
            foreach (Feature current in part.Features)
            {
                if (previous.Contains(current.Tag)) continue;
                if (current.Tag == tag) array = current;
                else if (current.FeatureType == "SIMPLE HOLE")
                {
                    if (seed != null) throw Invalid("Ambiguous pattern seed");
                    seed = current;
                }
            }
            if (seed == null || array == null) throw Invalid("Missing rebuilt seed or pattern");
            return Result("objects", new List<object> {
                Reference(seed, "feature", part, "Through hole"),
                Reference(array, "feature", part, "Hole pattern") });
        }

        private Dictionary<string, object> ThroughHole(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Feature feature = DrillHole(part, MechanicalBody(part, values), values);
            return Result("object", Reference(feature, "feature", part, "Through hole"));
        }

        private Feature DrillHole(Part part, Body body, Dictionary<string, object> values)
        {
            double x = Coordinate(values["center"], "x"), y = Coordinate(values["center"], "y");
            double d = Number(values["diameter"]);
            var box = InspectBox(values);
            var low = (Dictionary<string, object>)box["min"];
            var high = (Dictionary<string, object>)box["max"];
            double z0 = (double)low["z"], z1 = (double)high["z"];
            if (x - d / 2 <= (double)low["x"] || x + d / 2 >= (double)high["x"] ||
                y - d / 2 <= (double)low["y"] || y + d / 2 >= (double)high["y"])
                throw Invalid("Hole must lie strictly inside the plate");
            Tag top = Tag.Null, bottom = Tag.Null;
            var modl = UFSession.GetUFSession().Modl;
            int sides = 0;
            foreach (Face face in body.GetFaces())
            {
                int type, normal;
                double radius, extra;
                var point = new double[3];
                var axis = new double[3];
                var bounds = new double[6];
                modl.AskFaceData(face.Tag, out type, point, axis, bounds, out radius, out extra, out normal);
                if (type == 16 && Math.Abs(axis[2]) > 1 - 1e-8 &&
                    Math.Abs(bounds[2] - z0) <= 1e-6 && Math.Abs(bounds[5] - z1) <= 1e-6)
                {
                    if (Math.Pow(point[0] - x, 2) + Math.Pow(point[1] - y, 2) <= Math.Pow(radius + d / 2, 2))
                        throw Invalid("Hole intersects an existing cylinder");
                }
                else if (type == 22 && Math.Abs(axis[2]) > 1 - 1e-8)
                {
                    if (Math.Abs(point[2] - z1) <= 1e-6 && top == Tag.Null) top = face.Tag;
                    else if (Math.Abs(point[2] - z0) <= 1e-6 && bottom == Tag.Null) bottom = face.Tag;
                    else throw Invalid("Ambiguous plate faces");
                }
                else if (type == 22 && (Math.Abs(axis[0]) > 1 - 1e-8 || Math.Abs(axis[1]) > 1 - 1e-8))
                    sides++;
                else throw Invalid("Expected a horizontal rectangular plate");
            }
            if (sides != 4 || top == Tag.Null || bottom == Tag.Null)
                throw Invalid("Expected four sides and unique top and bottom faces");

            double before = (double)InspectVolume(values)["volume"];
            Tag tag;
            modl.CreateSimpleHole(new[] { x, y, z1 }, new[] { 0.0, 0.0, -1.0 },
                d.ToString("R", CultureInfo.InvariantCulture), (z1 - z0).ToString("R", CultureInfo.InvariantCulture),
                "118", top, bottom, out tag);
            double removed = before - (double)InspectVolume(values)["volume"];
            if (!(removed > 0) || Math.Abs(removed - Math.PI * d * d * (z1 - z0) / 4) > 1e-3)
                throw Invalid("Hole volume check failed");
            foreach (Feature feature in part.Features)
            {
                if (feature.Tag != tag || feature.FeatureType != "SIMPLE HOLE") continue;
                foreach (Face face in feature.GetFaces())
                {
                    int type, normal;
                    double radius, extra;
                    var point = new double[3];
                    var axis = new double[3];
                    var bounds = new double[6];
                    modl.AskFaceData(face.Tag, out type, point, axis, bounds, out radius, out extra, out normal);
                    if (type == 16 && Math.Abs(axis[2]) > 1 - 1e-8 && Math.Abs(2 * radius - d) <= 1e-6 &&
                        Math.Abs(point[0] - x) <= 1e-6 && Math.Abs(point[1] - y) <= 1e-6 &&
                        Math.Abs(bounds[2] - z0) <= 1e-6 && Math.Abs(bounds[5] - z1) <= 1e-6)
                        return feature;
                }
            }
            throw Invalid("Hole axis, position, diameter or depth check failed");
        }

        private Dictionary<string, object> InspectDistance(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Body first = ResolveBody(part, values["body_id"]);
            Body second = ResolveBody(part, values["other_body_id"]);
            string units = NativeUnits(part);
            Point3d a, b;
            double accuracy;
            double gap = first.Tag == second.Tag ? 0 :
                session.Measurement.GetMinimumDistance(first, second, out a, out b, out accuracy);
            if (!(gap >= 0) || double.IsInfinity(gap))
                throw new NxToolError("NX_API_ERROR", "Invalid body distance");
            return Result("distance", gap, "units", units);
        }

        private Dictionary<string, object> ListObjects(string kind)
        {
            Part part = WorkPart(true);
            IEnumerable collection = kind == "sketch" ? (IEnumerable)part.Sketches
                : kind == "body" ? (IEnumerable)part.Bodies : part.Features;
            string fallback = char.ToUpperInvariant(kind[0]) + kind.Substring(1);
            var references = new List<object>();
            foreach (NXObject value in collection)
            {
                references.Add(Reference(value, kind, part, fallback));
            }
            return Result("objects", references, "message", "Found " + references.Count + " " + kind + "(s).");
        }

        private Dictionary<string, object> CreatePart(Dictionary<string, object> values)
        {
            string units = (string)values["units"];
            string destination = workspace.EnsureInside((string)values["path"]);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            string stem = Path.GetFileNameWithoutExtension(destination);
            FileNew builder = session.Parts.FileNew();
            NXObject committed;
            try
            {
                builder.TemplateFileName = units == "mm" ? "model-plain-1-mm-template.prt" : "model-plain-1-inch-template.prt";
                builder.Units = units == "mm" ? Part.Units.Millimeters : Part.Units.Inches;
                builder.NewFileName = destination;
                builder.DisplayPartOption = DisplayPartOption.AllowAdditional;
                committed = builder.Commit();
            }
            finally
            {
                builder.Destroy();
            }
            Part part = committed as Part ?? WorkPart(true);
            SwitchToModeling();
            return Result("part", Reference(part, "part", part, stem), "message", "Created part: " + Name(part, stem));
        }

        private Dictionary<string, object> OpenPart(Dictionary<string, object> values)
        {
            string source = workspace.EnsureInside((string)values["path"]);
            string stem = Path.GetFileNameWithoutExtension(source);
            if (!File.Exists(source))
            {
                throw new NxToolError("NX_FILE_NOT_FOUND", "Part file does not exist: " + Path.GetFileName(source));
            }
            PartLoadStatus loadStatus = null;
            BasePart opened;
            try
            {
                opened = session.Parts.OpenBaseDisplay(source, out loadStatus);
            }
            finally
            {
                if (loadStatus != null)
                {
                    loadStatus.Dispose();
                }
            }
            Part part = WorkPart(false) ?? (opened as Part);
            SwitchToModeling();
            return Result("part", Reference(part, "part", part, stem), "message", "Opened part: " + Name(part, stem));
        }

        private Dictionary<string, object> SavePart(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            string path = part.FullPath;
            bool absolute = !string.IsNullOrEmpty(path) &&
                ((path.Length > 2 && path[1] == ':' && (path[2] == '\\' || path[2] == '/')) || path.StartsWith(@"\\"));
            if (!absolute)
            {
                throw Invalid("The work part has no absolute save path");
            }
            workspace.EnsureInside(path);
            PartSaveStatus saveStatus = null;
            try
            {
                saveStatus = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False);
                if (saveStatus != null &&
                    (saveStatus.NumberUnsavedParts > 0 || saveStatus.NumberUnsavedObjects > 0))
                {
                    int nativeCode = saveStatus.NumberUnsavedParts > 0
                        ? saveStatus.GetStatus(0)
                        : saveStatus.GetObjectStatus(0);
                    throw new NxToolError(
                        "NX_API_ERROR",
                        "The work part could not be fully saved; it remains open.",
                        null, nativeCode, false, null);
                }
            }
            finally
            {
                if (saveStatus != null)
                {
                    saveStatus.Dispose();
                }
            }
            undoMarks.Clear();
            return Result("message", "Saved part: " + Name(part, "Part"));
        }

        private Dictionary<string, object> ClosePart(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            string partName = Name(part, "Part");
            string partId = PartId(part);
            if ((bool)values["save"])
            {
                SavePart(values);
            }
            part.Close(BasePart.CloseWholeTree.False, BasePart.CloseModified.CloseModified, null);
            objects.InvalidatePart(partId);
            unsafeParts.Remove(partId);
            undoMarks.Clear();
            return Result("message", "Closed part: " + partName);
        }

        private Dictionary<string, object> ExportStep(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            string destination = workspace.EnsureInside((string)values["path"]);
            string extension = Path.GetExtension(destination);
            if (!string.Equals(extension, ".step", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(extension, ".stp", StringComparison.OrdinalIgnoreCase))
            {
                throw new NxToolError("NX_INVALID_ARGUMENT", "STEP output must have a .step or .stp extension");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            // Translate into a temporary directory beside the destination and move the result
            // into place only once the translator wrote a non-empty file, so an earlier export
            // can never make a failed translation look successful. The file keeps its name
            // there: NX records that name in the STEP header. Same rule as nx_mcp.nx_bridge.
            string stagingDirectory = Path.Combine(
                Path.GetDirectoryName(destination),
                ".nx-mcp-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string staging = Path.Combine(stagingDirectory, Path.GetFileName(destination));
            string log = Path.ChangeExtension(destination, ".log");
            Directory.CreateDirectory(stagingDirectory);
            try
            {
                TranslateStep(part, staging);
                if (!File.Exists(staging) || new FileInfo(staging).Length == 0)
                {
                    throw new NxToolError(
                        "NX_OPERATION_FAILED",
                        "The STEP translator wrote no output; see " +
                        Path.GetFileName(log) + " in the workspace.");
                }
                if (File.Exists(destination))
                {
                    File.Replace(staging, destination, null);
                }
                else
                {
                    File.Move(staging, destination);
                }
#if COPILOT
                RecordFile("STEP", destination);
#endif
            }
            finally
            {
                // NX writes its translator log next to the output. Keep that log under the
                // destination's name, and never leave a partial export behind. Cleanup must not
                // mask the failure that brought us here.
                try
                {
                    string stagingLog = Path.ChangeExtension(staging, ".log");
                    if (File.Exists(stagingLog))
                    {
                        File.Delete(log);
                        File.Move(stagingLog, log);
                    }
                    Directory.Delete(stagingDirectory, true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
            return Result("path", destination, "message", "Exported STEP: " + Path.GetFileName(destination));
        }

        private void TranslateStep(Part part, string destination)
        {
            StepCreator builder = session.DexManager.CreateStepCreator();
            try
            {
                // NXOpen does not load the interactive STEP defaults (ugstep214.def): the layer
                // mask starts empty and every object type is off. A saved, unmodified part is
                // translated from InputFile; a modified part still exports its in-session model.
                builder.InputFile = part.FullPath;
                builder.LayerMask = "1-256";
                builder.ObjectTypes.Solids = true;
                builder.ObjectTypes.Surfaces = true;
                builder.ProcessHoldFlag = true;
                builder.OutputFile = destination;
                builder.Commit();
            }
            finally
            {
                builder.Destroy();
            }
        }

        private Dictionary<string, object> CreateSketch(Dictionary<string, object> values)
        {
            string plane = (string)values["plane"];
            string name = values["name"] as string;
            var x = plane == "YZ" ? new Vector3d(0, 1, 0) : new Vector3d(1, 0, 0);
            var y = plane == "XY" ? new Vector3d(0, 1, 0) : new Vector3d(0, 0, plane == "XZ" ? -1 : 1);
            Part part = WorkPart(true);
            var update = SmartObject.UpdateOption.WithinModeling;
            var transform = part.Xforms.CreateXform(new Point3d(0, 0, 0), x, y, update, 1.0);
            SketchInPlaceBuilder builder = part.Sketches.CreateSketchInPlaceBuilder2(null);
            NXObject committed;
            try
            {
                // NX 2506 infers the attachment from Csystem. Forcing NewCsys fails at commit.
                builder.Csystem = part.CoordinateSystems.CreateCoordinateSystem(transform, update);
                committed = builder.Commit();
            }
            finally
            {
                builder.Destroy();
            }
            var sketch = (Sketch)committed;
            var o = sketch.Origin;
            var m = sketch.Orientation.Element;
            foreach (double delta in new[] { o.X, o.Y, o.Z, m.Xx - x.X, m.Xy - x.Y, m.Xz - x.Z,
                m.Yx - y.X, m.Yy - y.Y, m.Yz - y.Z })
                if (!(Math.Abs(delta) <= 1e-8))
                    throw new NxToolError("NX_OPERATION_FAILED", "Unexpected " + plane + " sketch frame");
            if (!string.IsNullOrEmpty(name))
            {
                sketch.SetName(name);
            }
            sketch.Activate(Sketch.ViewReorient.True);
            ObjectRef reference = objects.Register(
                sketch, "sketch", Name(sketch, string.IsNullOrEmpty(name) ? "Sketch" : name), PartId(part));
            return Result("object", reference.ToDictionary(), "message", "Created sketch: " + reference.Name);
        }

        private Sketch ResolveSketch(Dictionary<string, object> values, Part part)
        {
            return (Sketch)objects.Resolve((string)values["sketch_id"], "sketch", PartId(part));
        }

        private static double Coordinate(object point, string axis)
        {
            return Number(((Dictionary<string, object>)point)[axis]);
        }

        private static Point3d ModelPoint(Point3d origin, Matrix3x3 axes, double x, double y)
        {
            return new Point3d(
                origin.X + x * axes.Xx + y * axes.Yx,
                origin.Y + x * axes.Xy + y * axes.Yy,
                origin.Z + x * axes.Xz + y * axes.Yz);
        }

        private Dictionary<string, object> AddLine(Sketch sketch, Part part, double x1, double y1, double x2, double y2)
        {
            Point3d origin = sketch.Origin;
            Matrix3x3 axes = sketch.Orientation.Element;
            Line line = part.Curves.CreateLine(ModelPoint(origin, axes, x1, y1), ModelPoint(origin, axes, x2, y2));
            sketch.AddGeometry(line, Sketch.InferConstraintsOption.InferNoConstraints);
            return Reference(line, "curve", part, "Line");
        }

        private Dictionary<string, object> AddArc(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Sketch sketch = ResolveSketch(values, part);
            Point3d center = ModelPoint(sketch.Origin, sketch.Orientation.Element,
                Coordinate(values["center"], "x"), Coordinate(values["center"], "y"));
            Arc arc = part.Curves.CreateArc(center, sketch.Orientation, Number(values["radius"]),
                Number(values["start_deg"]) * Math.PI / 180, Number(values["end_deg"]) * Math.PI / 180);
            sketch.AddGeometry(arc, Sketch.InferConstraintsOption.InferNoConstraints);
            return Result("object", Reference(arc, "curve", part, "Arc"));
        }

        private Dictionary<string, object> SketchLine(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Sketch sketch = ResolveSketch(values, part);
            Dictionary<string, object> reference = AddLine(
                sketch,
                part,
                Coordinate(values["start"], "x"),
                Coordinate(values["start"], "y"),
                Coordinate(values["end"], "x"),
                Coordinate(values["end"], "y"));
            return Result("object", reference, "message", "Created line: " + reference["name"]);
        }

        private Dictionary<string, object> SketchRectangle(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Sketch sketch = ResolveSketch(values, part);
            double x1 = Coordinate(values["corner1"], "x");
            double y1 = Coordinate(values["corner1"], "y");
            double x2 = Coordinate(values["corner2"], "x");
            double y2 = Coordinate(values["corner2"], "y");
            if (x1 == x2 || y1 == y2)
            {
                throw Invalid("Rectangle width and height must be non-zero");
            }
            double[,] corners = { { x1, y1 }, { x2, y1 }, { x2, y2 }, { x1, y2 } };
            var references = new List<object>();
            for (int index = 0; index < 4; index++)
            {
                int next = (index + 1) % 4;
                references.Add(AddLine(sketch, part, corners[index, 0], corners[index, 1], corners[next, 0], corners[next, 1]));
            }
            return Result("objects", references, "message", "Created sketch rectangle");
        }

        private Dictionary<string, object> FinishSketch(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Sketch sketch = ResolveSketch(values, part);
            sketch.Deactivate(Sketch.ViewReorient.True, Sketch.UpdateLevel.Model);
            ObjectRef reference = objects.Register(sketch, "sketch", Name(sketch, "Sketch"), PartId(part));
            return Result("object", reference.ToDictionary(), "message", "Finished sketch: " + reference.Name);
        }

        private static Section ProfileSection(Part part, Sketch sketch)
        {
            Section section = part.Sections.CreateSection();
            SelectionIntentRuleOptions ruleOptions = part.ScRuleFactory.CreateRuleOptions();
            CurveFeatureRule rule = part.ScRuleFactory.CreateRuleCurveFeature(
                new Feature[] { sketch.Feature }, null, ruleOptions);
            ruleOptions.Dispose();
            section.AddToSection(
                new SelectionIntentRule[] { rule },
                null,
                null,
                null,
                new Point3d(0.0, 0.0, 0.0),
                Section.Mode.Create,
                false);
            return section;
        }

        private Dictionary<string, object> SolidResult(Part part, Feature feature, int count)
        {
            var result = feature as BodyFeature;
            var bodies = result == null ? new Body[0] : result.GetBodies();
            if (bodies.Length != 1 || !bodies[0].IsSolidBody || part.Bodies.ToArray().Length != count)
                throw new NxToolError("NX_OPERATION_FAILED", "Expected exactly one result solid");
            return Result("feature", Reference(feature, "feature", part, feature.FeatureType),
                "body", Reference(bodies[0], "body", part, "Body"));
        }

        private Dictionary<string, object> RevolveSolid(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Sketch sketch = ResolveSketch(values, part);
            int count = part.Bodies.ToArray().Length;
            Matrix3x3 m = sketch.Orientation.Element;
            var vector = (string)values["axis"] == "x" ? new Vector3d(m.Xx, m.Xy, m.Xz) : new Vector3d(m.Yx, m.Yy, m.Yz);
            var builder = part.Features.CreateRevolveBuilder(null);
            Feature feature;
            try
            {
                builder.Section = ProfileSection(part, sketch);
                var update = SmartObject.UpdateOption.WithinModeling;
                var origin = part.Points.CreatePoint(sketch.Origin);
                var direction = part.Directions.CreateDirection(sketch.Origin, vector, update);
                builder.Axis = part.Axes.CreateAxis(origin, direction, update);
                builder.Limits.StartExtend.Value.RightHandSide = "0";
                builder.Limits.EndExtend.Value.RightHandSide = "360";
                builder.BooleanOperation.Type = BooleanOperation.BooleanType.Create;
                feature = builder.CommitFeature();
            }
            finally { builder.Destroy(); }
            return SolidResult(part, feature, count + 1);
        }

        private static ScCollector BodyCollector(Part part, Body body)
        {
            var collector = part.ScCollectors.CreateCollector();
            var rule = part.ScRuleFactory.CreateRuleBodyDumb(new[] { body });
            collector.ReplaceRules(new SelectionIntentRule[] { rule }, false);
            return collector;
        }

        private Dictionary<string, object> CombineSolids(Dictionary<string, object> values)
        {
            Part part = WorkPart(true);
            Body target = MechanicalBody(part, values);
            Body tool = MechanicalBody(part, Result("body_id", values["other_body_id"]));
            if (target.Tag == tool.Tag) throw Invalid("Choose two distinct bodies");
            int count = part.Bodies.ToArray().Length;
            var builder = part.Features.CreateBooleanBuilderUsingCollector(null);
            Feature feature;
            try
            {
                string operation = (string)values["operation"];
                builder.Operation = operation == "unite" ? Feature.BooleanType.Unite :
                    operation == "subtract" ? Feature.BooleanType.Subtract : Feature.BooleanType.Intersect;
                builder.TargetBodyCollector = BodyCollector(part, target);
                builder.ToolBodyCollector = BodyCollector(part, tool);
                builder.CopyTargets = builder.CopyTools = false;
                feature = builder.CommitFeature();
            }
            finally { builder.Destroy(); }
            objects.InvalidatePart(PartId(part));
            return SolidResult(part, feature, count - 1);
        }

        private Dictionary<string, object> Extrude(Dictionary<string, object> values)
        {
            double distance = Number(values["distance"]);
            if (distance <= 0)
            {
                throw Invalid("distance must be greater than zero");
            }
            bool reverse = (bool)values["reverse"];
            Part part = WorkPart(true);
            Sketch sketch = ResolveSketch(values, part);
            var bodiesBefore = new HashSet<string>();
            foreach (Body existing in part.Bodies)
            {
                bodiesBefore.Add(Identity(existing));
            }
            Section section = ProfileSection(part, sketch);
            Direction direction = part.Directions.CreateDirection(
                sketch, reverse ? Sense.Reverse : Sense.Forward, SmartObject.UpdateOption.WithinModeling);
            ExtrudeBuilder builder = part.Features.CreateExtrudeBuilder(null);
            Feature feature;
            try
            {
                builder.Section = section;
                builder.Direction = direction;
                builder.Limits.StartExtend.Value.RightHandSide = "0";
                builder.Limits.EndExtend.Value.RightHandSide =
                    values.ContainsKey("linked_plate") && (bool)values["linked_plate"]
                    ? "nxp_thickness" : FormatNumber(values["distance"]);
                builder.BooleanOperation.Type = BooleanOperation.BooleanType.Create;
                builder.AllowSelfIntersectingSection(true);
                feature = builder.CommitFeature();
            }
            finally
            {
                builder.Destroy();
            }
            Body body = null;
            var bodyFeature = feature as BodyFeature;
            if (bodyFeature != null && bodyFeature.GetBodies().Length > 0)
            {
                body = bodyFeature.GetBodies()[0];
            }
            else
            {
                foreach (Body candidate in part.Bodies)
                {
                    if (!bodiesBefore.Contains(Identity(candidate)))
                    {
                        body = candidate;
                        break;
                    }
                }
            }
            if (body == null)
            {
                throw new NxToolError("NX_OPERATION_FAILED", "Extrude did not create a body");
            }
            return Result(
                "feature", Reference(feature, "feature", part, "Extrude"),
                "body", Reference(body, "body", part, "Body"),
                "message", "Extruded " + Name(sketch, "Sketch") + " by " + FormatNumber(values["distance"]));
        }

        private Dictionary<string, object> Undo(Dictionary<string, object> values)
        {
            if (undoMarks.Count == 0)
            {
                throw new NxToolError("NX_UNDO_UNAVAILABLE", "No NX MCP operation is available to undo");
            }
            Part part = WorkPart(true);
            session.UndoToMark(undoMarks[undoMarks.Count - 1], null);
            undoMarks.RemoveAt(undoMarks.Count - 1);
            objects.InvalidatePart(PartId(part));
            return Result("message", "Undo successful");
        }

        private Dictionary<string, object> FitView(Dictionary<string, object> values)
        {
            WorkPart(true).ModelingViews.WorkView.Fit();
            return Result("message", "View fitted");
        }
    }

    /// <summary>Runs executor calls on NX's UI thread, only while NX is idle.</summary>
    internal sealed partial class MainThreadDispatcher
    {
        private enum CallState
        {
            Queued,
            Running,
            Done,
            Cancelled,
        }

        private sealed class PendingCall
        {
#if COPILOT
            public CallHistory.Entry Activity;
#endif
            [Conditional("COPILOT")]
            public void Report(string phase)
            {
#if COPILOT
                Activity.Update(phase);
#endif
            }

            public string Method;
            public Dictionary<string, object> Parameters;
            public CallState State = CallState.Queued;
            public Dictionary<string, object> Result;
            public Exception Error;
            public string BusyReason;
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public readonly AutoResetEvent Busy = new AutoResetEvent(false);
        }

#if COPILOT
        internal readonly CallHistory History = new CallHistory();
#endif
        public static readonly TimeSpan QueueTimeout = TimeSpan.FromSeconds(60);
        public static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(110);
        private static readonly TimeSpan BusyRetry = TimeSpan.FromMilliseconds(250);

        private readonly Control marshal;
        private readonly Func<string, Dictionary<string, object>, Dictionary<string, object>> executor;
        private readonly Action callCompleted;
        private readonly ManualResetEvent stopped = new ManualResetEvent(false);
        private volatile bool stopping;
        private bool executing;

        /// <param name="callCompleted">
        /// Runs on the UI thread after a call returned, so a stop requested during that call can
        /// finish without reposting itself while the call is still on the stack.
        /// </param>
        public MainThreadDispatcher(
            Control marshal,
            Func<string, Dictionary<string, object>, Dictionary<string, object>> executor,
            Action callCompleted)
        {
            this.marshal = marshal;
            this.executor = executor;
            this.callCompleted = callCompleted;
        }

        /// <summary>True while an NXOpen call runs; only meaningful on the UI thread.</summary>
        public bool Executing
        {
            get { return executing; }
        }

        public void Stop()
        {
            stopping = true;
            stopped.Set();
        }

        /// <summary>Called on the socket thread; blocks until the UI thread has run the call.</summary>
        public Dictionary<string, object> Call(string method, Dictionary<string, object> parameters)
        {
            var pending = new PendingCall { Method = method, Parameters = parameters };
#if COPILOT
            pending.Activity = History.Begin(method);
#endif
            Stopwatch clock = Stopwatch.StartNew();
            bool post = true;
            while (true)
            {
                if (stopping)
                {
                    lock (pending)
                    {
                        if (pending.State == CallState.Queued)
                        {
                            pending.State = CallState.Cancelled;
                            pending.Report("Stopped");
                            throw Unavailable();
                        }
                    }
                }
                if (post)
                {
                    post = false;
                    if (!Post(pending))
                    {
                        lock (pending)
                        {
                            if (pending.State == CallState.Queued)
                            {
                                pending.State = CallState.Cancelled;
                                pending.Report("Unavailable");
                                throw Unavailable();
                            }
                        }
                    }
                }
                double remaining = (QueueTimeout - clock.Elapsed).TotalMilliseconds;
                int signaled = WaitHandle.WaitAny(
                    new WaitHandle[] { pending.Done, pending.Busy, stopped },
                    (int)Math.Max(0, Math.Min(remaining, 500)));
                CallState state;
                lock (pending)
                {
                    state = pending.State;
                    if (state == CallState.Queued && clock.Elapsed >= QueueTimeout)
                    {
                        pending.State = CallState.Cancelled;
                        pending.Report("Not started (timeout)");
                        throw Timeout(false, pending.BusyReason);
                    }
                }
                if (state == CallState.Done)
                {
                    break;
                }
                if (state == CallState.Running)
                {
                    TimeSpan left = ExecutionTimeout - clock.Elapsed;
                    if (!pending.Done.WaitOne(left > TimeSpan.Zero ? left : TimeSpan.Zero))
                    {
                        pending.Report("Unknown");
                        throw Timeout(true, null);
                    }
                    break;
                }
                if (signaled == 1)
                {
                    // NX refused the UI lock: a dialog or command is active. Ask again shortly.
                    Thread.Sleep(BusyRetry);
                    post = true;
                }
            }
            if (pending.Error != null)
            {
                throw pending.Error;
            }
            if (pending.Result == null)
            {
                throw new NxToolError("NX_OPERATION_FAILED", "NX bridge returned no result");
            }
            return pending.Result;
        }

        private bool Post(PendingCall pending)
        {
            try
            {
                marshal.BeginInvoke(new MethodInvoker(delegate { Attempt(pending); }));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void Attempt(PendingCall pending)
        {
            lock (pending)
            {
                if (pending.State != CallState.Queued)
                {
                    return;
                }
            }
            if (executing)
            {
                ReportBusy(pending, "NX MCP is already running a request");
                return;
            }
            UFSession uf = UFSession.GetUFSession();
            int lockStatus;
            try
            {
                lockStatus = uf.Ui.LockUgAccess(UFConstants.UF_UI_FROM_CUSTOM);
            }
            catch (Exception)
            {
                lockStatus = -1;
            }
            if (lockStatus != UFConstants.UF_UI_LOCK_SET)
            {
                ReportBusy(pending, "NX is busy with a dialog or command");
                return;
            }
            lock (pending)
            {
                if (pending.State != CallState.Queued)
                {
                    Unlock(uf);
                    return;
                }
                pending.State = CallState.Running;
                pending.Report("Running");
            }
            executing = true;
            Dictionary<string, object> result = null;
            Exception error = null;
            Stopwatch clock = Stopwatch.StartNew();
            try
            {
                BridgeHost.SetStatus("NX MCP: " + pending.Method);
                result = executor(pending.Method, pending.Parameters);
            }
            catch (Exception caught)
            {
                error = caught;
            }
            finally
            {
                executing = false;
                Unlock(uf);
                BridgeHost.SetStatus(BridgeHost.ReadyStatus);
            }
            var failure = error as NxToolError;
            pending.Report(error == null ? "Completed" : failure != null ? failure.Code : "Failed");
            BridgeHost.Log(pending.Method + " " + (error == null ? "ok" : failure != null ? failure.Code : error.GetType().Name) +
                " " + clock.ElapsedMilliseconds + " ms");
            lock (pending)
            {
                pending.Result = result;
                pending.Error = error;
                pending.State = CallState.Done;
            }
            pending.Done.Set();
            NotifyCompleted();
        }

        private void NotifyCompleted()
        {
            if (callCompleted != null)
            {
                try
                {
                    callCompleted();
                }
                catch (Exception caught)
                {
                    // Never let this escape into NX's message loop.
                    BridgeHost.Log("after-call handler failed: " + caught.Message);
                }
            }
        }

        private static void Unlock(UFSession uf)
        {
            try
            {
                uf.Ui.UnlockUgAccess(UFConstants.UF_UI_FROM_CUSTOM);
            }
            catch (Exception)
            {
            }
        }

        private static void ReportBusy(PendingCall pending, string reason)
        {
            lock (pending)
            {
                pending.BusyReason = reason;
                if (pending.State == CallState.Queued) pending.Report("Waiting");
            }
            pending.Busy.Set();
        }

        private static NxToolError Unavailable()
        {
            return new NxToolError(
                "NX_BRIDGE_UNAVAILABLE", "NX bridge is stopping.", null, null, true, NxToolError.State("not_started"));
        }

        private static NxToolError Timeout(bool started, string busyReason)
        {
            var error = new NxToolError(
                "NX_MAIN_THREAD_UNAVAILABLE",
                "NX did not complete the request before the timeout.",
                null,
                null,
                !started,
                NxToolError.State(started ? "unknown" : "not_started"));
            if (!started && busyReason != null)
            {
                error.Suggestion = busyReason + "; finish or cancel it in NX, then retry.";
            }
            return error;
        }
    }

    /// <summary>Serialized loopback JSON-RPC listener (mirrors nx_mcp.bridge.BridgeServer).</summary>
    internal sealed class BridgeServer
    {
        private readonly MainThreadDispatcher dispatcher;
        private readonly string token;
        private readonly string stopFile;
        private readonly Action stopRequested;
        private readonly object connectionLock = new object();
        private TcpListener listener;
        private Thread thread;
        private Socket connection;
        private volatile bool stopping;

        public BridgeServer(MainThreadDispatcher dispatcher, string token, string stopFile, Action stopRequested)
        {
            this.dispatcher = dispatcher;
            this.token = token;
            this.stopFile = stopFile;
            this.stopRequested = stopRequested;
        }

        public int Port { get; private set; }

        public void Start()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(4);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            thread = new Thread(Serve);
            thread.IsBackground = true;
            thread.Name = "nx-mcp-gui-bridge";
            thread.Start();
        }

        public void Stop()
        {
            lock (connectionLock)
            {
                stopping = true;
                if (connection != null)
                {
                    try
                    {
                        connection.Shutdown(SocketShutdown.Both);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            try
            {
                listener.Stop();
            }
            catch (Exception)
            {
            }
            if (thread != null && thread != Thread.CurrentThread)
            {
                thread.Join(TimeSpan.FromSeconds(2));
            }
        }

        /// <summary>
        /// Stops taking new work but leaves the active connection alone, so a response the socket
        /// thread still holds goes out in full. Blocks until that request is finished.
        /// </summary>
        public void StopAfterResponse()
        {
            stopping = true;
            try
            {
                listener.Stop();
            }
            catch (Exception)
            {
            }
            if (thread != null && thread != Thread.CurrentThread)
            {
                thread.Join(TimeSpan.FromSeconds(10));
            }
        }

        private void Serve()
        {
            Stopwatch stopCheck = Stopwatch.StartNew();
            bool stopSignalled = false;
            while (!stopping)
            {
                try
                {
                    if (!stopSignalled && stopFile != null && stopCheck.ElapsedMilliseconds >= 250)
                    {
                        stopCheck.Restart();
                        if (File.Exists(stopFile))
                        {
                            stopSignalled = true;
                            stopRequested();
                        }
                    }
                    if (!listener.Pending())
                    {
                        Thread.Sleep(20);
                        continue;
                    }
                    Socket client = listener.AcceptSocket();
                    lock (connectionLock)
                    {
                        if (stopping)
                        {
                            client.Close();
                            return;
                        }
                        connection = client;
                    }
                    try
                    {
                        Respond(client);
                    }
                    finally
                    {
                        lock (connectionLock)
                        {
                            connection = null;
                        }
                        client.Close();
                    }
                }
                catch (Exception error)
                {
                    if (stopping)
                    {
                        return;
                    }
                    BridgeHost.Log("listener error: " + error.Message);
                    Thread.Sleep(100);
                }
            }
        }

        private void Respond(Socket client)
        {
            object requestId = null;
            bool started = false;
            var response = new Dictionary<string, object>();
            response["jsonrpc"] = "2.0";
            response["protocol_version"] = Protocol.Version;
            response["id"] = null;
            try
            {
                byte[] raw = Receive(client);
                if (raw == null)
                {
                    return;
                }
                Dictionary<string, object> request = Decode(raw);
                object candidate;
                request.TryGetValue("id", out candidate);
                if (!(candidate is string || candidate is long))
                {
                    throw new NxToolError("NX_INVALID_REQUEST", "Bridge request ID is invalid");
                }
                requestId = candidate;
                response["id"] = requestId;
                object jsonrpc;
                request.TryGetValue("jsonrpc", out jsonrpc);
                if (!"2.0".Equals(jsonrpc))
                {
                    throw new NxToolError("NX_PROTOCOL_ERROR", "Expected JSON-RPC 2.0");
                }
                object version;
                request.TryGetValue("protocol_version", out version);
                if (!(version is long) || (long)version != Protocol.Version)
                {
                    throw new NxToolError("NX_PROTOCOL_VERSION_MISMATCH", "Bridge protocol version does not match");
                }
                object offered;
                request.TryGetValue("token", out offered);
                if (!TokenMatches(offered as string))
                {
                    throw new NxToolError("NX_AUTH_FAILED", "Bridge authentication failed");
                }
                object method;
                request.TryGetValue("method", out method);
                object parameters = request.ContainsKey("params") ? request["params"] : new Dictionary<string, object>();
                if (!(method is string) || ((string)method).Length == 0 || !(parameters is Dictionary<string, object>))
                {
                    throw new NxToolError("NX_INVALID_REQUEST", "Bridge method and params are invalid");
                }
                started = true;
                Dictionary<string, object> result = dispatcher.Call((string)method, (Dictionary<string, object>)parameters);
                response["ok"] = true;
                response["result"] = result;
            }
            catch (NxToolError error)
            {
                if (!started)
                {
                    error.Details["execution_state"] = "not_started";
                }
                response["ok"] = false;
                response["error"] = error.ToDictionary();
            }
            catch (Exception error)
            {
                bool protocolError = error is IOException || error is SocketException || error is TimeoutException ||
                    error is ArgumentException || error is FormatException || error is ObjectDisposedException;
                response["ok"] = false;
                response["error"] = protocolError
                    ? new NxToolError(
                        "NX_PROTOCOL_ERROR",
                        error.Message,
                        null,
                        null,
                        false,
                        NxToolError.State(started ? "unknown" : "not_started")).ToDictionary()
                    : new NxToolError(
                        "NX_OPERATION_FAILED",
                        "Bridge execution failed",
                        null,
                        null,
                        false,
                        NxToolError.State("unknown")).ToDictionary();
            }
            byte[] encoded = Encode(response, requestId, started);
            try
            {
                client.SendTimeout = (int)Protocol.ReadTimeout.TotalMilliseconds;
                // Socket.Send may take only part of the buffer. A truncated response would leave
                // the sidecar unable to tell whether the command ran, so send all of it.
                int sent = 0;
                while (sent < encoded.Length)
                {
                    int written = client.Send(
                        encoded, sent, encoded.Length - sent, SocketFlags.None);
                    if (written <= 0)
                    {
                        break;
                    }
                    sent += written;
                }
            }
            catch (Exception)
            {
            }
        }

        private bool TokenMatches(string offered)
        {
            if (offered == null)
            {
                return false;
            }
            foreach (char character in offered)
            {
                if (character > 0x7f)
                {
                    return false;
                }
            }
            int difference = offered.Length ^ token.Length;
            for (int index = 0; index < token.Length; index++)
            {
                difference |= token[index] ^ (index < offered.Length ? offered[index] : 0);
            }
            return difference == 0;
        }

        private byte[] Receive(Socket client)
        {
            Stopwatch clock = Stopwatch.StartNew();
            var buffer = new MemoryStream();
            var chunk = new byte[65536];
            while (Array.IndexOf(buffer.GetBuffer(), (byte)'\n', 0, (int)buffer.Length) < 0)
            {
                double remaining = (Protocol.ReadTimeout - clock.Elapsed).TotalMilliseconds;
                if (remaining <= 0)
                {
                    throw new TimeoutException("Bridge request receive deadline expired");
                }
                if (stopping)
                {
                    return null;
                }
                client.ReceiveTimeout = (int)Math.Max(1, Math.Min(remaining, 100));
                int received;
                try
                {
                    received = client.Receive(
                        chunk, 0, (int)Math.Min(chunk.Length, Protocol.MaxMessageBytes + 1 - buffer.Length), SocketFlags.None);
                }
                catch (SocketException error)
                {
                    if (error.SocketErrorCode == SocketError.TimedOut)
                    {
                        continue;
                    }
                    throw;
                }
                if (received == 0)
                {
                    throw new NxToolError("NX_PROTOCOL_ERROR", "Incomplete bridge request");
                }
                buffer.Write(chunk, 0, received);
                if (buffer.Length > Protocol.MaxMessageBytes)
                {
                    throw new NxToolError("NX_REQUEST_TOO_LARGE", "Bridge request is too large");
                }
            }
            return buffer.ToArray();
        }

        private static Dictionary<string, object> Decode(byte[] raw)
        {
            object payload;
            try
            {
                payload = Json.Parse(Protocol.Utf8.GetString(raw));
            }
            catch (Exception)
            {
                throw new NxToolError("NX_PROTOCOL_ERROR", "Invalid bridge JSON");
            }
            var request = payload as Dictionary<string, object>;
            if (request == null)
            {
                throw new NxToolError("NX_PROTOCOL_ERROR", "Bridge message must be an object");
            }
            return request;
        }

        private static byte[] Encode(Dictionary<string, object> response, object requestId, bool started)
        {
            try
            {
                byte[] encoded = Protocol.Utf8.GetBytes(Json.Serialize(response) + "\n");
                if (encoded.Length > Protocol.MaxMessageBytes)
                {
                    throw new ArgumentException("Bridge response is too large");
                }
                return encoded;
            }
            catch (Exception)
            {
                var fallback = new Dictionary<string, object>();
                fallback["jsonrpc"] = "2.0";
                fallback["protocol_version"] = Protocol.Version;
                fallback["id"] = requestId;
                fallback["ok"] = false;
                fallback["error"] = new NxToolError(
                    "NX_PROTOCOL_ERROR",
                    "Bridge response cannot be encoded within the size limit",
                    null,
                    null,
                    false,
                    NxToolError.State(started ? "unknown" : "not_started")).ToDictionary();
                return Protocol.Utf8.GetBytes(Json.Serialize(fallback) + "\n");
            }
        }
    }

    /// <summary>Bridge lifecycle, configuration, descriptor and user feedback. UI thread only.</summary>
    internal static class BridgeHost
    {
        public const string ReadyStatus = "NX MCP bridge ready";
        private const string ConfigName = "gui-bridge.json";
        private static readonly object LogLock = new object();
        private static readonly string DefaultStateDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nx-mcp");

        private static string stateDirectory = DefaultStateDirectory;
        private static string workspaceRoot;
        private static Control marshal;
        private static MainThreadDispatcher dispatcher;
#if COPILOT
        internal static MainThreadDispatcher Dispatcher { get { return dispatcher; } }
#endif
        private static BridgeServer server;
        private static string token;
        private static bool exitHooked;
        private static string pendingStopReason;
        private static volatile bool stopInProgress;

        public static bool Running
        {
            get { return server != null; }
        }

        private static string DescriptorPath
        {
            get { return Path.Combine(stateDirectory, "bridge.json"); }
        }

        private static string LogPath
        {
            get { return Path.Combine(stateDirectory, "gui-bridge.log"); }
        }

        public static void StartFromStartup()
        {
#if COPILOT
            CopilotPanel.RegisterMenu();
#endif
            try
            {
                Start();
#if COPILOT
                marshal.BeginInvoke(new MethodInvoker(delegate { if (Running) CopilotPanel.Open(); }));
#endif
            }
            catch (Exception error)
            {
                Log("start failed: " + error.Message);
                SetStatus("NX MCP bridge did not start: " + error.Message);
            }
        }

        public static void Toggle()
        {
            if (Running)
            {
                Stop("run again from NX");
                Show(NXMessageBox.DialogType.Information, "NX MCP bridge stopped.");
                return;
            }
            try
            {
                Start();
                Show(NXMessageBox.DialogType.Information, "NX MCP bridge is running on 127.0.0.1:" + server.Port +
                    ".\nWorkspace: " + workspaceRoot + "\nDescriptor: " + DescriptorPath +
                    "\nRun this file again to stop it.");
            }
            catch (Exception error)
            {
                Log("start failed: " + error.Message);
                Show(NXMessageBox.DialogType.Error, "NX MCP bridge did not start:\n" + error.Message);
            }
        }

        private static void Start()
        {
            if (Running)
            {
                return;
            }
            pendingStopReason = null;
            stopInProgress = false;
            Dictionary<string, object> config = LoadConfig();
            string root = Setting(config, "NX_MCP_WORKSPACE", "workspace");
            if (string.IsNullOrEmpty(root))
            {
                throw new InvalidOperationException(
                    "Set NX_MCP_WORKSPACE or create " + ConfigCandidates()[0] +
                    " containing {\"workspace\": \"C:\\\\NX_MCP_WORKSPACE\"}.");
            }
            string state = Setting(config, "NX_MCP_STATE_DIR", "state_dir");
            if (string.IsNullOrEmpty(state))
            {
                stateDirectory = DefaultStateDirectory;
            }
            else
            {
                // A relative value would resolve against NX's working directory, which the
                // sidecar does not share, so the two sides could disagree on the path.
                if (!IsFullyQualified(state))
                {
                    throw new InvalidOperationException(
                        "state_dir (or NX_MCP_STATE_DIR) must be an absolute path so that the " +
                        "bridge and the sidecar agree on it: " + state);
                }
                stateDirectory = Path.GetFullPath(state);
            }
            var workspace = new Workspace(root);
            Directory.CreateDirectory(workspace.Root);
            CreateProtectedDirectory(stateDirectory);
            using (FileStream startupLock = AcquireDescriptorStartupLock())
            {
                RefuseLiveDescriptor();
                string stopFile = Setting(config, "NX_MCP_BRIDGE_STOP_FILE", "stop_file");
                if (!string.IsNullOrEmpty(stopFile) && File.Exists(stopFile))
                {
                    File.Delete(stopFile);
                }

                Session session = Session.GetSession();
                string nxVersion = null;
                try
                {
                    nxVersion = session.GetEnvironmentVariableValue("UGII_VERSION");
                }
                catch (Exception)
                {
                }
                if (string.IsNullOrEmpty(nxVersion))
                {
                    nxVersion = "NX build unknown";
                }

                var control = new Control();
                MainThreadDispatcher callDispatcher = null;
                BridgeServer listener = null;
                IntPtr handle;
                string secret;
                try
                {
                    handle = control.Handle;  // bind the marshaling window to this (UI) thread
                    var executor = new Executor(session, nxVersion, workspace);
                    callDispatcher = new MainThreadDispatcher(control, executor.Execute, CompletePendingStop);
#if COPILOT
                    callDispatcher.PanelExecutor = executor;
#endif
                    secret = NewToken();
                    listener = new BridgeServer(
                        callDispatcher,
                        secret,
                        string.IsNullOrEmpty(stopFile) ? null : stopFile,
                        delegate { control.BeginInvoke(new MethodInvoker(delegate { Stop("stop file"); })); });
                    listener.Start();
                    WriteDescriptor(listener.Port, secret, nxVersion);
                }
                catch (Exception)
                {
                    // Attempt every cleanup without hiding the startup failure.
                    try { if (callDispatcher != null) { callDispatcher.Stop(); } }
                    catch (Exception) { }
                    try { if (listener != null) { listener.Stop(); } }
                    catch (Exception) { }
                    try { control.Dispose(); }
                    catch (Exception) { }
                    throw;
                }
                marshal = control;
                dispatcher = callDispatcher;
                server = listener;
                token = secret;
                workspaceRoot = workspace.Root;
                if (!exitHooked)
                {
                    exitHooked = true;
                    AppDomain.CurrentDomain.ProcessExit += delegate { RemoveDescriptor(); };
                    AppDomain.CurrentDomain.DomainUnload += delegate { RemoveDescriptor(); };
                }
                Log("started on 127.0.0.1:" + listener.Port + " (NX " + nxVersion + ", pid " +
                    Process.GetCurrentProcess().Id + ", handle " + handle + "), workspace " + workspace.Root +
                    ", descriptor " + DescriptorPath);
            }
            SetStatus(ReadyStatus);
        }

        public static void Stop(string reason)
        {
            if (!Running || stopInProgress)
            {
                return;
            }
            if (dispatcher.Executing)
            {
                // Reentered from an NX message pump while a call runs. Reposting here can run
                // again before that call returns, so only refuse new work now and let the
                // dispatcher hand the shutdown back once the call is done.
                if (pendingStopReason == null)
                {
                    pendingStopReason = reason;
                    dispatcher.Stop();
                    Log("stop deferred until the running call finishes (" + reason + ")");
                }
                return;
            }
            dispatcher.Stop();
            // No request is in flight here, so the active connection can go straight away.
            server.Stop();
            FinishStop(reason);
        }

        /// <summary>Runs on the UI thread once a call returned: completes a deferred stop.</summary>
        private static void CompletePendingStop()
        {
            if (pendingStopReason == null || stopInProgress || !Running || dispatcher.Executing)
            {
                return;
            }
            stopInProgress = true;
            string reason = pendingStopReason;
            Control control = marshal;
            BridgeServer listener = server;
            // The socket thread still has to encode and send this call's response, and cutting the
            // connection here would leave the sidecar unsure whether the command ran. Wait for
            // that off the UI thread, then finish teardown back on it: the marshaling control has
            // to be disposed by the thread that owns it.
            var closer = new Thread(new ThreadStart(delegate
            {
                listener.StopAfterResponse();
                try
                {
                    control.BeginInvoke(new MethodInvoker(delegate { FinishStop(reason); }));
                }
                catch (Exception)
                {
                }
            }));
            closer.IsBackground = true;
            closer.Name = "nx-mcp-bridge-stop";
            closer.Start();
        }

        /// <summary>Releases the bridge on the UI thread. Safe to reach only once per start.</summary>
        private static void FinishStop(string reason)
        {
            if (marshal == null)
            {
                return;
            }
            RemoveDescriptor();
#if COPILOT
            CopilotPanel.ClosePanel();
#endif
            marshal.Dispose();
            marshal = null;
            dispatcher = null;
            server = null;
            token = null;
            pendingStopReason = null;
            stopInProgress = false;
            SetStatus("NX MCP bridge stopped");
            Log("stopped (" + reason + ")");
        }

        /// <summary>
        /// Config beside the DLL wins: an MSIX-packaged MCP client (such as a Store-installed
        /// desktop app) and an NX started from Explorer see different copies of AppData.
        /// </summary>
        private static string[] ConfigCandidates()
        {
            // The add-in folder is where this assembly was loaded from. The application domain
            // base directory belongs to NX, not to the DLL.
            string addInDirectory = null;
            try
            {
                string location = typeof(BridgeHost).Assembly.Location;
                if (!string.IsNullOrEmpty(location))
                {
                    addInDirectory = Path.GetDirectoryName(location);
                }
            }
            catch (Exception)
            {
            }
            if (string.IsNullOrEmpty(addInDirectory))
            {
                addInDirectory = AppDomain.CurrentDomain.BaseDirectory;
            }
            return new[] { Path.Combine(addInDirectory, ConfigName), Path.Combine(DefaultStateDirectory, ConfigName) };
        }

        /// <summary>
        /// True for a drive-rooted or UNC path. Path.IsPathRooted also accepts a drive-relative
        /// path such as C:state, which still depends on the working directory.
        /// </summary>
        private static bool IsFullyQualified(string path)
        {
            if (path.Length >= 2 && (path[0] == '\\' || path[0] == '/') &&
                (path[1] == '\\' || path[1] == '/'))
            {
                return true;
            }
            return path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' &&
                (path[2] == '\\' || path[2] == '/');
        }

        private static Dictionary<string, object> LoadConfig()
        {
            foreach (string candidate in ConfigCandidates())
            {
                if (File.Exists(candidate))
                {
                    var config = Json.Parse(File.ReadAllText(candidate, Encoding.UTF8)) as Dictionary<string, object>;
                    if (config == null)
                    {
                        throw new InvalidOperationException(candidate + " must contain a JSON object.");
                    }
                    return config;
                }
            }
            return new Dictionary<string, object>();
        }

        private static string Setting(Dictionary<string, object> config, string environmentName, string configKey)
        {
            string value = Environment.GetEnvironmentVariable(environmentName);
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
            object configured;
            return config.TryGetValue(configKey, out configured) ? configured as string : null;
        }

        private static string NewToken()
        {
            var bytes = new byte[32];
            using (var random = new RNGCryptoServiceProvider())
            {
                random.GetBytes(bytes);
            }
            var builder = new StringBuilder(64);
            foreach (byte value in bytes)
            {
                builder.Append(value.ToString("x2", CultureInfo.InvariantCulture));
            }
            return builder.ToString();
        }

        /// <summary>Serializes descriptor validation, listener startup and publication across NX processes.</summary>
        private static FileStream AcquireDescriptorStartupLock()
        {
            string path = Path.Combine(stateDirectory, "bridge.lock");
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    // Never delete the lock file: its open handle, not its existence, owns the lock.
                    return new FileStream(
                        path, FileMode.OpenOrCreate,
                        FileSystemRights.ReadData | FileSystemRights.WriteData | FileSystemRights.Synchronize,
                        FileShare.None, 4096, FileOptions.None, UserOnlyFileSecurity());
                }
                catch (IOException error)
                {
                    int code = System.Runtime.InteropServices.Marshal.GetHRForException(error) & 0xffff;
                    if (code != 32 && code != 33)  // sharing/lock violation only
                    {
                        throw;
                    }
                    if (elapsed.ElapsedMilliseconds >= 5000)
                    {
                        throw new TimeoutException(
                            "Timed out waiting for NX MCP bridge startup lock; another NX process may be starting the bridge.",
                            error);
                    }
                    Thread.Sleep(50);
                }
            }
        }

        /// <summary>Never replace a descriptor whose bridge still answers on its port.</summary>
        private static void RefuseLiveDescriptor()
        {
            if (!File.Exists(DescriptorPath))
            {
                return;
            }
            Dictionary<string, object> existing;
            try
            {
                existing = Json.Parse(File.ReadAllText(DescriptorPath, Encoding.UTF8)) as Dictionary<string, object>;
            }
            catch (Exception)
            {
                return;
            }
            object port;
            if (existing == null || !existing.TryGetValue("port", out port) || !(port is long))
            {
                return;
            }
            long candidate = (long)port;
            if (candidate < 1 || candidate > 65535)
            {
                Log("ignoring a stale descriptor: port " + candidate + " is out of range");
                return;
            }
            if (!IsForeignPort((int)candidate))
            {
                object pid;
                existing.TryGetValue("pid", out pid);
                throw new InvalidOperationException(
                    "Another NX MCP bridge is already running (pid " + pid + ", port " + port +
                    "). Delete " + DescriptorPath + " if that bridge is gone.");
            }
            Log("ignoring a stale descriptor: port " + port + " does not answer as an NX MCP bridge");
        }

        /// <summary>
        /// True only when the descriptor's port provably belongs to something else, so a
        /// descriptor another process has taken over cannot keep this bridge from starting.
        /// Nothing listening, or an answer that is not a bridge response, is proof. A port that
        /// accepts and stays silent is not: the bridge behind it may be busy, and overwriting its
        /// descriptor would strand its sidecar.
        /// </summary>
        private static bool IsForeignPort(int port)
        {
            try
            {
                using (var probe = new TcpClient())
                {
                    IAsyncResult attempt = probe.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (!attempt.AsyncWaitHandle.WaitOne(300) || !probe.Connected)
                    {
                        return true;
                    }
                    probe.EndConnect(attempt);
                    var request = new Dictionary<string, object>();
                    request["jsonrpc"] = "2.0";
                    request["id"] = "nx-mcp-descriptor-probe";
                    request["protocol_version"] = Protocol.Version;
                    // Deliberately invalid: a bridge answers NX_AUTH_FAILED from its socket
                    // thread, so a busy bridge replies without waiting for NX's UI thread.
                    request["token"] = "nx-mcp-descriptor-probe";
                    request["method"] = "nx_status";
                    request["params"] = new Dictionary<string, object>();
                    byte[] payload = Protocol.Utf8.GetBytes(Json.Serialize(request) + "\n");
                    NetworkStream stream = probe.GetStream();
                    stream.WriteTimeout = 1000;
                    stream.ReadTimeout = 2000;
                    var answer = new StringBuilder();
                    var buffer = new byte[4096];
                    bool wrote = false;
                    try
                    {
                        stream.Write(payload, 0, payload.Length);
                        wrote = true;
                        while (answer.Length < 64 * 1024 && answer.ToString().IndexOf('\n') < 0)
                        {
                            int read = stream.Read(buffer, 0, buffer.Length);
                            if (read <= 0)
                            {
                                break;
                            }
                            answer.Append(Protocol.Utf8.GetString(buffer, 0, read));
                        }
                    }
                    catch (IOException)
                    {
                        // A peer that was already gone is not a bridge. Silence after the request
                        // went out proves nothing, because a busy bridge answers late.
                        return !wrote;
                    }
                    if (answer.Length == 0)
                    {
                        return true;
                    }
                    Dictionary<string, object> reply;
                    try
                    {
                        reply = Json.Parse(answer.ToString().Trim()) as Dictionary<string, object>;
                    }
                    catch (Exception)
                    {
                        return true;
                    }
                    return !(reply != null && reply.ContainsKey("ok") &&
                        (reply.ContainsKey("error") || reply.ContainsKey("result")));
                }
            }
            catch (SocketException)
            {
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void WriteDescriptor(int port, string secret, string nxVersion)
        {
            CreateProtectedDirectory(stateDirectory);
            var descriptor = new Dictionary<string, object>();
            descriptor["port"] = port;
            descriptor["token"] = secret;
            descriptor["pid"] = Process.GetCurrentProcess().Id;
            descriptor["nx_version"] = nxVersion;
            descriptor["protocol_version"] = Protocol.Version;
            descriptor["host"] = "127.0.0.1";
            string temporary = DescriptorPath + ".tmp." + Process.GetCurrentProcess().Id + "." +
                Guid.NewGuid().ToString("N");
            try
            {
                byte[] payload = new UTF8Encoding(false).GetBytes(Json.Serialize(descriptor));
                // The token is protected before the temporary file contains any data.
                using (var stream = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileSystemRights.WriteData | FileSystemRights.Synchronize,
                    FileShare.None,
                    4096,
                    FileOptions.None,
                    UserOnlyFileSecurity()))
                {
                    stream.Write(payload, 0, payload.Length);
                }
                if (File.Exists(DescriptorPath))
                {
                    // Replace preserves destination ACLs. Protect the stale destination first,
                    // so an ACL failure cannot occur after publishing this listener's descriptor.
                    File.SetAccessControl(DescriptorPath, UserOnlyFileSecurity());
                    File.Replace(temporary, DescriptorPath, null);
                }
                else
                {
                    File.Move(temporary, DescriptorPath);
                }
            }
            finally
            {
                // Only our unique temporary is eligible; cleanup must not hide the original error.
                try { File.Delete(temporary); }
                catch (Exception) { }
            }
        }

        /// <summary>Allows this account alone, with inherited rules turned off.</summary>
        private static FileSecurity UserOnlyFileSecurity()
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            return security;
        }

        /// <summary>
        /// Creates a missing state directory for this account alone. An existing directory keeps
        /// the rules it already has, so a shared one stays the caller's choice to fix.
        /// </summary>
        private static void CreateProtectedDirectory(string path)
        {
            if (Directory.Exists(path))
            {
                return;
            }
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            Directory.CreateDirectory(path, security);
        }

        private static void RemoveDescriptor()
        {
            try
            {
                if (token == null)
                {
                    return;
                }
                // Serialize the token check and delete with replacement by a new startup.
                using (FileStream ownershipLock = AcquireDescriptorStartupLock())
                {
                    string secret = token;
                    if (secret == null || !File.Exists(DescriptorPath))
                    {
                        return;
                    }
                    var current = Json.Parse(File.ReadAllText(DescriptorPath, Encoding.UTF8)) as Dictionary<string, object>;
                    object stored;
                    if (current != null && current.TryGetValue("token", out stored) && secret.Equals(stored))
                    {
                        File.Delete(DescriptorPath);
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        public static void SetStatus(string message)
        {
            try
            {
                UFSession.GetUFSession().Ui.SetStatus(message);
            }
            catch (Exception)
            {
            }
        }

        private static void Show(NXMessageBox.DialogType type, string message)
        {
            try
            {
                UI.GetUI().NXMessageBox.Show("NX MCP", type, message);
            }
            catch (Exception)
            {
            }
        }

        public static void Log(string message)
        {
            try
            {
                lock (LogLock)
                {
                    CreateProtectedDirectory(stateDirectory);
                    File.AppendAllText(
                        LogPath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + message +
                        Environment.NewLine);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
