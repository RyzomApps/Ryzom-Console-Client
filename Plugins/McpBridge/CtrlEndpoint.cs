// CtrlEndpoint.cs - control endpoint of the Ryzom Console Client (C#/.NET), control protocol v4.
//
// A port of the NeL control endpoint, wire compatible with nel_mcp
// (nel/tools/misc/nel_mcp/nel_mcp.cpp), so an unmodified nel_mcp serves an RCC instance:
//   nel/include/nel/misc/ctrl_protocol.h    framing, registry, record
//   nel/include/nel/misc/ctrl_endpoint.h     endpoint, methods, lease, trust
//   nel/src/misc/ctrl_endpoint.cpp           the behaviour the tools expect
//
// What it implements, as the C++ endpoint does:
//   - one message per line, fields separated by tab, \t \n \r \\ escaped inside a field
//   - data frames: "data <id> <content type> <length>" then exactly <length> raw bytes,
//     before the result that names them
//   - hello on accept: "hello 4 <identity json>"; the tool answers hello <version> <name>
//   - call/result/error/cancel, every answer wrapped as {result, frame, time, state, attention}
//     with time in ms since the epoch, and incrementing the count of answers
//   - the built-in methods, answered inline on the Update (main) thread like every other call:
//     ctrl.identity, ctrl.state, ctrl.wait_state, ctrl.log, ctrl.events, ctrl.methods, ctrl.lease
//   - methods of the program on the main thread (Update), in the order their connection sent them
//   - argument check before a call runs: only the names the method's schema holds are accepted
//   - the lease: a call that is not read-only takes it; another connection is refused while one
//     holds it; it lapses after SetLeaseLapse seconds without such a call or a wait
//   - trust: privileged methods run only when the content of the process is trusted, and every
//     answer about it says trusted, so nel_mcp frames what it shows as content
//   - registry record, so a tool finds the instance by name; pruned records of dead processes;
//     a name lock so two endpoints of one name do not both claim it
//
// Deviations from the C++ endpoint, all of them on purpose:
//   - a method that throws fails its call instead of taking the process down; the engine of a
//     console client must not die on a plugin
//   - no ctrl.commands and no ctrl.run_command: they are the NeL command registry, which RCC does
//     not have. A host with a command table adds both itself; ctrl.methods then lists them
//   - log lines come with AddLog (RCC has no NeL CLog to forward), events with AddEvent
//   - no captureOutput: it exists for the chat of ctrl.run_command only
//
// Usage:
//   Endpoint = new CtrlEndpoint();
//   Endpoint.SetTrusted(false);                    // a shard writes what the client shows
//   Endpoint.SetContentSource("a game shard, written by its players and web pages");
//   Endpoint.AddMethod(new CtrlFunctionMethod("chat.send", "Send a line to a chat channel.",
//       new CtrlSchema().Str("channel", "Channel to send to.", true).Str("text", "Text to send.", true),
//       false, call => { ...; call.Reply(new JsonObject { ["sent"] = true }); }));
//   Endpoint.AddMethod(new CtrlFunctionMethod("client.quit", "Quit the client.", new CtrlSchema(),
//       true, call => { call.Reply(); RequestExit(); }));
//   if (!Endpoint.Start("rcc", null, out string error)) ...
//   Endpoint.SetQuitMethod("client.quit");
//   // every frame, on the thread that owns the game state:
//   Endpoint.Update(allowControl: true);
//   // on exit:
//   Endpoint.Stop("exited normally");
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace McpBridge
{
    /// The limits of the C++ endpoint (nel/src/misc/ctrl_endpoint.cpp), so a tool that works
    /// against the client works here.
    public static class CtrlLimits
    {
        public const int MaxInLine = 8 * 1024 * 1024;
        public const int MaxReadChunk = 1024 * 1024;
        public const int MaxMessagesPerRead = 256;
        public const int MaxConnections = 32;
        public const int MaxPendingCalls = 64;
        public const long MaxPendingBytes = 32L * 1024 * 1024;
        public const int MaxWaiters = 32;
        public const int MaxUnknownMessages = 100;
        public const int MaxIdLength = 128;
        public const int MaxNameLength = 128;
        public const long MaxAttachmentBytes = 64L * 1024 * 1024;
        public const long StallTimeoutMs = 10000;
        public const long LogBudgetBytes = 16L * 1024 * 1024;
        public const long EventBudgetBytes = 4L * 1024 * 1024;
        public const int DefaultMaxLines = 200;
        public const int MaxLines = 5000;
        public const long DefaultWaitMs = 30000;
        public const long MaxWaitMs = 600000;
        public const int TickMs = 5;
    }

    // ---------------------------------------------------------------- framing

    /// One message of the channel: the fields of a line, and for a data frame its bytes.
    public struct CtrlMessage
    {
        public string[] Fields;
        public bool IsData;
        public byte[] Data;
    }

    /// Cuts the bytes that arrive into messages; an empty line is no message.
    /// Bytes are kept as bytes: a field is unescaped at the byte level, then read as UTF-8, so
    /// what a tool sent arrives as it sent it.
    public sealed class CtrlMessageReader
    {
        public enum TNext
        {
            NeedMore,
            Message,
            Failure
        }

        private byte[] _buffer = new byte[64 * 1024];
        private int _pos;
        private int _len;
        private readonly int _maxLine;
        private readonly int _maxData;
        private bool _inData;
        private int _dataLength;
        private string[] _dataFields;

        public CtrlMessageReader(int maxLine, int maxData)
        {
            _maxLine = maxLine;
            _maxData = maxData;
        }

        /// Why the stream is out of step; after a Failure it is closed.
        public string Error { get; private set; }

        public int Buffered => _len - _pos;

        public void Append(byte[] data, int offset, int count)
        {
            if (count <= 0)
                return;
            if (_pos > 0 && (_len == _pos || _pos >= _buffer.Length / 2))
                Compact();
            if (_len + count > _buffer.Length)
            {
                int wanted = _len + count;
                int size = _buffer.Length;
                while (size < wanted)
                    size *= 2;
                byte[] bigger = new byte[size];
                Array.Copy(_buffer, 0, bigger, 0, _len);
                _buffer = bigger;
            }
            Array.Copy(data, offset, _buffer, _len, count);
            _len += count;
        }

        /// Drops the bytes that messages already took
        public void Compact()
        {
            if (_pos == 0)
                return;
            if (_len > _pos)
                Array.Copy(_buffer, _pos, _buffer, 0, _len - _pos);
            _len -= _pos;
            _pos = 0;
        }

        public TNext Next(out CtrlMessage message)
        {
            message = default;
            while (Error == null)
            {
                if (_inData)
                {
                    if (_len - _pos < _dataLength)
                        return TNext.NeedMore;
                    byte[] payload = new byte[_dataLength];
                    Array.Copy(_buffer, _pos, payload, 0, _dataLength);
                    _pos += _dataLength;
                    message.Fields = _dataFields;
                    message.IsData = true;
                    message.Data = payload;
                    _inData = false;
                    _dataFields = null;
                    return TNext.Message;
                }
                int nl = Array.IndexOf(_buffer, (byte)'\n', _pos, _len - _pos);
                if (nl < 0)
                {
                    if (_len - _pos > _maxLine)
                    {
                        Error = "a line longer than " + _maxLine + " bytes";
                        return TNext.Failure;
                    }
                    return TNext.NeedMore;
                }
                string[] fields = SplitLine(_buffer, _pos, nl - _pos);
                _pos = nl + 1;
                if (fields.Length == 1 && fields[0].Length == 0)
                    continue;
                if (fields[0] == "data" && fields.Length >= 4)
                {
                    int length;
                    if (!int.TryParse(fields[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out length) || length < 0 || length > _maxData)
                    {
                        Error = "a data frame of a length this endpoint does not take";
                        return TNext.Failure;
                    }
                    _inData = true;
                    _dataLength = length;
                    _dataFields = fields;
                    continue;
                }
                message.Fields = fields;
                return TNext.Message;
            }
            return TNext.Failure;
        }

        /// Splits a line on its tabs, unescaping each field at the byte level, then reading UTF-8.
        public static string[] SplitLine(byte[] bytes, int offset, int count)
        {
            string[] fields = new string[4];
            int count_ = 0;
            byte[] field = new byte[count + 4];
            int n = 0;
            for (int i = 0; i < count; ++i)
            {
                byte b = bytes[offset + i];
                if (b == (byte)'\\' && i + 1 < count)
                {
                    ++i;
                    byte escaped = bytes[offset + i];
                    switch (escaped)
                    {
                    case (byte)'t': field[n++] = (byte)'\t'; break;
                    case (byte)'n': field[n++] = (byte)'\n'; break;
                    case (byte)'r': field[n++] = (byte)'\r'; break;
                    default: field[n++] = escaped; break;
                    }
                }
                else if (b == (byte)'\t')
                {
                    if (count_ == fields.Length)
                        Array.Resize(ref fields, fields.Length * 2);
                    fields[count_++] = Encoding.UTF8.GetString(field, 0, n);
                    n = 0;
                }
                else
                {
                    field[n++] = b;
                }
            }
            if (count_ == fields.Length)
                Array.Resize(ref fields, fields.Length + 1);
            fields[count_++] = Encoding.UTF8.GetString(field, 0, n);
            if (count_ == fields.Length)
                return fields;
            string[] exact = new string[count_];
            Array.Copy(fields, exact, count_);
            return exact;
        }

        /// Joins escaped fields into a line, without the newline.
        public static byte[] JoinFields(params string[] fields)
        {
            using (MemoryStream stream = new MemoryStream())
            {
                for (int f = 0; f < fields.Length; ++f)
                {
                    if (f > 0)
                        stream.WriteByte((byte)'\t');
                    byte[] raw = Encoding.UTF8.GetBytes(fields[f] ?? string.Empty);
                    for (int i = 0; i < raw.Length; ++i)
                    {
                        byte b = raw[i];
                        switch (b)
                        {
                        case (byte)'\\': stream.WriteByte((byte)'\\'); stream.WriteByte((byte)'\\'); break;
                        case (byte)'\t': stream.WriteByte((byte)'\\'); stream.WriteByte((byte)'t'); break;
                        case (byte)'\n': stream.WriteByte((byte)'\\'); stream.WriteByte((byte)'n'); break;
                        case (byte)'\r': stream.WriteByte((byte)'\\'); stream.WriteByte((byte)'r'); break;
                        default: stream.WriteByte(b); break;
                        }
                    }
                }
                return stream.ToArray();
            }
        }

        /// Joins escaped fields into a line, with the newline that ends a message
        public static byte[] JoinLine(params string[] fields)
        {
            byte[] line = JoinFields(fields);
            byte[] ended = new byte[line.Length + 1];
            Array.Copy(line, ended, line.Length);
            ended[line.Length] = (byte)'\n';
            return ended;
        }
    }

    // ---------------------------------------------------------------- schema

    /// Builds the JSON schema of the arguments of a method: an object with typed properties,
    /// as CCtrlSchema does. A call with an argument the schema does not hold fails.
    public sealed class CtrlSchema
    {
        private readonly JsonObject _schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject()
        };

        private CtrlSchema Add(string name, JsonObject property, bool required)
        {
            ((JsonObject)_schema["properties"])[name] = property;
            if (required)
            {
                JsonArray required_ = _schema["required"] as JsonArray;
                if (required_ == null)
                {
                    required_ = new JsonArray();
                    _schema["required"] = required_;
                }
                required_.Add(name);
            }
            return this;
        }

        private static JsonObject Typed(string type, string description)
        {
            JsonObject property = new JsonObject { ["description"] = description };
            if (type != null)
                property["type"] = type;
            return property;
        }

        public CtrlSchema Str(string name, string description, bool required = false) =>
            Add(name, Typed("string", description), required);

        public CtrlSchema Number(string name, string description, bool required = false) =>
            Add(name, Typed("number", description), required);

        public CtrlSchema Integer(string name, string description, bool required = false) =>
            Add(name, Typed("integer", description), required);

        public CtrlSchema Boolean(string name, string description, bool required = false) =>
            Add(name, Typed("boolean", description), required);

        /// A string out of a list, given as "a|b|c"
        public CtrlSchema Choice(string name, string values, string description, bool required = false)
        {
            JsonObject property = Typed("string", description);
            JsonArray choices = new JsonArray();
            foreach (string value in values.Split('|'))
                choices.Add(value);
            property["enum"] = choices;
            return Add(name, property, required);
        }

        public CtrlSchema Strings(string name, string description, bool required = false)
        {
            JsonObject property = Typed("array", description);
            property["items"] = new JsonObject { ["type"] = "string" };
            return Add(name, property, required);
        }

        public CtrlSchema Numbers(string name, string description, bool required = false)
        {
            JsonObject property = Typed("array", description);
            property["items"] = new JsonObject { ["type"] = "number" };
            return Add(name, property, required);
        }

        /// An argument of any type: no "type", as the C++ schema
        public CtrlSchema Any(string name, string description, bool required = false) =>
            Add(name, Typed(null, description), required);

        public CtrlSchema Object(string name, string description, bool required = false) =>
            Add(name, Typed("object", description), required);

        public JsonObject Json => _schema;

        public JsonObject Clone() => (JsonObject)_schema.DeepClone();

        /// The names the method takes
        public IEnumerable<string> Names
        {
            get
            {
                foreach (KeyValuePair<string, JsonNode> property in (JsonObject)_schema["properties"])
                    yield return property.Key;
            }
        }
    }

    // ---------------------------------------------------------------- methods

    /// A call to a method of an endpoint, from its arrival to its answer (main thread).
    /// Every answer carries the frame, the time and the state of the process, and what waits for
    /// the user on the screen, so a tool sees it whatever it called.
    public sealed class CtrlCall
    {
        private readonly CtrlEndpoint _endpoint;
        private readonly List<(string ContentType, byte[] Bytes)> _attachments = new List<(string, byte[])>();
        private long _attachmentBytes;

        internal CtrlCall(CtrlEndpoint endpoint, uint connection, string id, string method, JsonObject args, long startTime)
        {
            _endpoint = endpoint;
            Connection = connection;
            Id = id;
            Method = method;
            Args = args ?? new JsonObject();
            StartTime = startTime;
        }

        public uint Connection { get; }
        public string Id { get; }
        public string Method { get; }
        public JsonObject Args { get; }
        public long StartTime { get; }
        public bool Done { get; internal set; }

        /// The connection the call came in on
        internal CtrlEndpoint.Connection ConnectionRef;

        internal IReadOnlyList<(string ContentType, byte[] Bytes)> Attachments => _attachments;

        /// Answers the call; the endpoint adds the frame, the time and the state
        public void Reply(JsonNode result = null)
        {
            if (Done)
                return;
            Done = true;
            _endpoint.Answer(this, result, null, null);
        }

        /// Answers with an error, and optionally what is known about it
        public void Fail(string message, JsonNode details = null)
        {
            if (Done)
                return;
            Done = true;
            _endpoint.Answer(this, null, message ?? "failed", details);
        }

        /// Binary data that goes with the result: the answer carries a data frame named in the
        /// returned {data, type, bytes}. The data of one answer is bounded (64 MB in all); a
        /// picture beyond it fails the call.
        public JsonObject Attach(string contentType, byte[] bytes)
        {
            if (Done)
                return null;
            if (_attachmentBytes + bytes.Length > CtrlLimits.MaxAttachmentBytes)
            {
                long total = (_attachmentBytes + bytes.Length) / (1024 * 1024);
                _attachments.Clear();
                _attachmentBytes = 0;
                Fail("the data of the answer would be " + total + " MB, more than the 64 MB an answer carries");
                return null;
            }
            _attachments.Add((contentType, bytes));
            _attachmentBytes += bytes.Length;
            return new JsonObject
            {
                ["data"] = Id + "." + _attachments.Count.ToString(CultureInfo.InvariantCulture),
                ["type"] = contentType,
                ["bytes"] = bytes.Length
            };
        }
    }

    /// A method of an endpoint. Methods are reachable from the endpoint only: they are not
    /// commands, and nothing else can call them. They run on the main thread, in Update, in the
    /// order their connection sent them. A method that throws fails its call.
    public abstract class CtrlMethod
    {
        protected CtrlMethod(string name, string description, CtrlSchema schema, bool readOnly)
        {
            if (string.IsNullOrEmpty(name))
                throw new ArgumentException("a method needs a name", nameof(name));
            Name = name;
            Description = description ?? string.Empty;
            Schema = schema ?? new CtrlSchema();
            ReadOnly = readOnly;
        }

        /// A group and a name, "ui.click"
        public string Name { get; }
        public string Description { get; }
        public CtrlSchema Schema { get; }
        /// It changes nothing, so every connection may call it and it needs no lease
        public bool ReadOnly { get; }

        /// A privileged method does what a session that reads the content of the process must not
        /// do while that content is untrusted: arbitrary script, action handlers, commands, raw
        /// database writes. It runs only in an endpoint whose content is trusted.
        public bool Privileged { get; set; }
        /// Set by CtrlEndpoint.SetQuitMethod: the way out of the process, which needs no lease
        public bool Quit { get; internal set; }

        /// Starts a call: answer it, or leave it open, and Poll follows at every update until it
        /// is answered
        public abstract void Call(CtrlCall call);
        /// Follows a call that is not answered yet
        public virtual void Poll(CtrlCall call) { }
        /// The call is dropped before its answer: its connection closed, a tool cancelled it, or
        /// the endpoint stops
        public virtual void Cancel(CtrlCall call) { }
    }

    /// A method made of delegates
    public sealed class CtrlFunctionMethod : CtrlMethod
    {
        private readonly Action<CtrlCall> _call;
        private readonly Action<CtrlCall> _poll;
        private readonly Action<CtrlCall> _cancel;

        public CtrlFunctionMethod(string name, string description, CtrlSchema schema, bool readOnly,
            Action<CtrlCall> call, Action<CtrlCall> poll = null, Action<CtrlCall> cancel = null)
            : base(name, description, schema, readOnly)
        {
            if (call == null)
                throw new ArgumentNullException(nameof(call));
            _call = call;
            _poll = poll;
            _cancel = cancel;
        }

        public override void Call(CtrlCall call) => _call(call);
        public override void Poll(CtrlCall call) => _poll?.Invoke(call);
        public override void Cancel(CtrlCall call) => _cancel?.Invoke(call);
    }

    // ---------------------------------------------------------------- registry

    public enum CtrlProcessState
    {
        Running,
        Gone,
        Unknown
    }

    /// The registry of control endpoints of the current user: one JSON record per process, in
    /// %LOCALAPPDATA%\nel\ctrl on Windows, $XDG_RUNTIME_DIR/nel.ctrl elsewhere (mode 0700, with the
    /// sockets in it). NEL_CTRL_REGISTRY, an absolute folder, replaces it for a run that must not
    /// meet the endpoints of the programs of the user.
    ///
    /// A record: name, pid, start_time, endpoint, protocol, program, cwd, build, log, state
    /// ("running", "exited", "failed"), exit_reason, error, updated, trusted, content_source.
    public static class CtrlRegistry
    {
        public static uint CurrentPid => (uint)Environment.ProcessId;

        /// Letters, digits, '_', '-' and '.', 1 to 64 of them
        public static bool IsValidName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 64)
                return false;
            foreach (char c in name)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.';
                if (!ok)
                    return false;
            }
            return true;
        }

        public static bool GetDirectory(out string dir, bool create, out string error)
        {
            dir = null;
            error = null;
            string given = Environment.GetEnvironmentVariable("NEL_CTRL_REGISTRY");
            if (!string.IsNullOrEmpty(given))
            {
                if (!Path.IsPathRooted(given))
                {
                    error = "NEL_CTRL_REGISTRY is '" + given + "', which is not an absolute path: give the absolute folder of a registry of control endpoints, or unset it for the registry of the user";
                    return false;
                }
                dir = Path.TrimEndingDirectorySeparator(given);
            }
            else if (OperatingSystem.IsWindows())
            {
                string base_ = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(base_))
                {
                    error = "LOCALAPPDATA is not set, so there is no registry of control endpoints (%LOCALAPPDATA%\\nel\\ctrl)";
                    return false;
                }
                dir = Path.Combine(base_, "nel", "ctrl");
            }
            else
            {
                string runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                if (string.IsNullOrEmpty(runtime))
                {
                    error = "XDG_RUNTIME_DIR is not set, so there is no registry of control endpoints ($XDG_RUNTIME_DIR/nel.ctrl)";
                    return false;
                }
                dir = Path.Combine(runtime, "nel.ctrl");
            }

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    if (Directory.Exists(dir))
                        return true;
                    if (!create)
                    {
                        error = "the registry of control endpoints '" + dir + "' does not exist";
                        return false;
                    }
                    Directory.CreateDirectory(dir);
                    return true;
                }
                catch (Exception e)
                {
                    error = "cannot create the registry of control endpoints '" + dir + "': " + e.Message;
                    return false;
                }
            }

            try
            {
                if (!Directory.Exists(dir))
                {
                    if (!create)
                    {
                        error = "the registry of control endpoints '" + dir + "' does not exist";
                        return false;
                    }
                    Directory.CreateDirectory(dir);
                    SetUserOnlyMode(dir);
                }
                else if (create)
                {
                    SetUserOnlyMode(dir);
                }
#if NET7_0_OR_GREATER
                UnixFileMode mode = File.GetUnixFileMode(dir);
                if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                {
                    error = "the registry of control endpoints '" + dir + "' must be a folder of this user with mode 0700";
                    return false;
                }
#endif
                return true;
            }
            catch (Exception e)
            {
                error = "cannot read the registry of control endpoints '" + dir + "': " + e.Message;
                return false;
            }
        }

        private static void SetUserOnlyMode(string dir)
        {
#if NET7_0_OR_GREATER
            try
            {
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception)
            {
                // best effort: the check in GetDirectory says whether it worked
            }
#endif
        }

        public static string RecordPath(string dir, string name, uint pid) =>
            Path.Combine(dir, name + "." + pid.ToString(CultureInfo.InvariantCulture) + ".json");

        /// The pipe or socket an endpoint listens on
        public static string EndpointPath(string dir, string name, uint pid) =>
            OperatingSystem.IsWindows()
                ? "\\\\.\\pipe\\nel.ctrl." + name + "." + pid.ToString(CultureInfo.InvariantCulture)
                : Path.Combine(dir, name + "." + pid.ToString(CultureInfo.InvariantCulture) + ".sock");

        /// The file an endpoint holds while it has its name
        public static string LockPath(string dir, string name) => Path.Combine(dir, name + ".lock");

        /// Writes a record whole: a reader never sees half of one
        public static bool WriteRecord(string path, JsonObject record, out string error)
        {
            error = null;
            try
            {
                string temporary = path + ".tmp";
                File.WriteAllText(temporary, record.ToJsonString() + "\n");
                File.Move(temporary, path, true);
                return true;
            }
            catch (Exception e)
            {
                error = "cannot write the record '" + path + "': " + e.Message;
                return false;
            }
        }

        public static bool ReadRecord(string path, out JsonObject record)
        {
            record = null;
            try
            {
                if (new FileInfo(path).Length > 1024 * 1024)
                    return false;
                record = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                return record != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static List<string> ListRecords(string dir)
        {
            List<string> records = new List<string>();
            try
            {
                foreach (string path in Directory.GetFiles(dir))
                    if (path.EndsWith(".json", StringComparison.Ordinal))
                        records.Add(path);
                records.Sort(StringComparer.Ordinal);
            }
            catch (Exception)
            {
                // no registry, no records
            }
            return records;
        }

        /// When a process started, as the C++ registry tells it: ms after the boot on Linux (field
        /// 22 of /proc/<pid>/stat, which is USER_HZ, 100 in the Linux ABI), ms since the epoch on
        /// Windows. 0 when the system does not say.
        public static ulong GetProcessStartTime(uint pid)
        {
            if (pid == 0)
                return 0;
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using (System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById((int)pid))
                    {
                        DateTime start = process.StartTime.ToUniversalTime();
                        long ms = (start.Ticks - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks) / TimeSpan.TicksPerMillisecond;
                        return ms > 0 ? (ulong)ms : 0;
                    }
                }
                catch (Exception)
                {
                    return 0;
                }
            }
            if (!OperatingSystem.IsLinux())
                return 0;
            try
            {
                string stat = File.ReadAllText("/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/stat");
                int close = stat.LastIndexOf(')');
                if (close < 0 || close + 1 >= stat.Length)
                    return 0;
                string[] fields = stat.Substring(close + 1).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                // the state is field 3, so field 22 is at index 19
                if (fields.Length < 20)
                    return 0;
                ulong ticks;
                if (!ulong.TryParse(fields[19], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
                    return 0;
                return ticks * 1000 / 100 + 1;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// Whether the process of a record still runs: Gone only when that is certain
        public static CtrlProcessState ProbeProcess(uint pid, ulong startTime)
        {
            if (pid == 0 || startTime == 0)
                return CtrlProcessState.Unknown;
            ulong started = GetProcessStartTime(pid);
            if (started == startTime)
                return CtrlProcessState.Running;
            if (started != 0)
                return CtrlProcessState.Gone;
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using (System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById((int)pid))
                        return process.HasExited ? CtrlProcessState.Gone : CtrlProcessState.Unknown;
                }
                catch (ArgumentException)
                {
                    return CtrlProcessState.Gone;
                }
                catch (Exception)
                {
                    return CtrlProcessState.Unknown;
                }
            }
            // a process that ended: no directory of it
            return Directory.Exists("/proc/" + pid.ToString(CultureInfo.InvariantCulture)) ? CtrlProcessState.Unknown : CtrlProcessState.Gone;
        }
    }

    // ---------------------------------------------------------------- transport

    internal interface ICtrlStream
    {
        /// The bytes that arrived now, 0 when the peer closed, -1 when none arrived yet
        int Read(byte[] buffer);
        void Write(byte[] buffer, int offset, int count);
        void Close();
    }

    internal interface ICtrlListener : IDisposable
    {
        bool Accept(out ICtrlStream stream);
    }

    internal sealed class CtrlSocketStream : ICtrlStream
    {
        private readonly Socket _socket;

        public CtrlSocketStream(Socket socket)
        {
            _socket = socket;
        }

        public int Read(byte[] buffer)
        {
            if (!_socket.Poll(0, SelectMode.SelectRead))
                return -1;
            return _socket.Receive(buffer, 0, buffer.Length, SocketFlags.None);
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            int sent = 0;
            while (sent < count)
                sent += _socket.Send(buffer, offset + sent, count - sent, SocketFlags.None);
        }

        public void Close()
        {
            try
            {
                _socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception)
            {
                // already gone
            }
            try
            {
                _socket.Close();
            }
            catch (Exception)
            {
                // already gone
            }
        }
    }

    internal sealed class CtrlSocketListener : ICtrlListener
    {
        private readonly Socket _socket;

        public CtrlSocketListener(string path)
        {
            // a socket left by a process that is gone does not answer: it is dropped
            try
            {
                File.Delete(path);
            }
            catch (Exception)
            {
                // nothing there
            }
            _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _socket.Bind(new UnixDomainSocketEndPoint(path));
            _socket.Listen(8);
            _socket.Blocking = false;
            try
            {
#if NET7_0_OR_GREATER
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
#endif
            }
            catch (Exception)
            {
                // the registry folder is 0700 already
            }
        }

        public bool Accept(out ICtrlStream stream)
        {
            stream = null;
            try
            {
                stream = new CtrlSocketStream(_socket.Accept());
                return true;
            }
            catch (SocketException e)
            {
                if (e.SocketErrorCode == SocketError.WouldBlock || e.SocketErrorCode == SocketError.TryAgain)
                    return false;
                throw;
            }
        }

        public void Dispose()
        {
            try
            {
                _socket.Close();
            }
            catch (Exception)
            {
                // already gone
            }
        }
    }

    internal sealed class CtrlPipeStream : ICtrlStream
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly byte[] _pending = new byte[64 * 1024];
        private System.Threading.Tasks.Task<int> _read;

        public CtrlPipeStream(NamedPipeServerStream pipe)
        {
            _pipe = pipe;
        }

        public int Read(byte[] buffer)
        {
            if (_read == null)
                _read = _pipe.ReadAsync(_pending, 0, _pending.Length);
            if (!_read.IsCompleted)
                return -1;
            int n;
            try
            {
                n = _read.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                return 0;
            }
            _read = null;
            if (n <= 0)
                return 0;
            Array.Copy(_pending, 0, buffer, 0, n);
            return n;
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            _pipe.Write(buffer, offset, count);
            _pipe.Flush();
        }

        public void Close()
        {
            try
            {
                _pipe.Dispose();
            }
            catch (Exception)
            {
                // already gone
            }
        }
    }

    internal sealed class CtrlPipeListener : ICtrlListener
    {
        private readonly string _name;
        private NamedPipeServerStream _pending;
        private System.Threading.Tasks.Task _wait;

        public CtrlPipeListener(string path)
        {
            const string prefix = "\\\\.\\pipe\\";
            _name = path.StartsWith(prefix, StringComparison.Ordinal) ? path.Substring(prefix.Length) : path;
        }

        public bool Accept(out ICtrlStream stream)
        {
            stream = null;
            if (_wait == null)
            {
                _pending = new NamedPipeServerStream(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                _wait = _pending.WaitForConnectionAsync();
            }
            if (!_wait.IsCompleted)
                return false;
            bool failed = _wait.IsFaulted || _wait.IsCanceled;
            _wait = null;
            if (failed)
            {
                _pending = null;
                return false;
            }
            stream = new CtrlPipeStream(_pending);
            _pending = null;
            return true;
        }

        public void Dispose()
        {
            try
            {
                _pending?.Dispose();
            }
            catch (Exception)
            {
                // already gone
            }
        }
    }

    // ---------------------------------------------------------------- endpoint

    /// The JSON of the channel: a tool reads it, so quotes and accents stay as they are
    internal static class CtrlJson
    {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        };

        public static string Text(JsonNode node) => node == null ? "null" : node.ToJsonString(Options);
    }

    /// A control endpoint: the side of a program that a tool drives.
    ///
    /// It listens on a pipe (Windows) or a Unix socket, holds the name for its process, writes the
    /// record that a registry lists and serves the methods it is given. Methods run on the main
    /// thread, in Update (the client's tick), so they may touch what the program touches.
    ///
    ///     var endpoint = new CtrlEndpoint("ryzom");
    ///     endpoint.AddMethod(new UiClickMethod());
    ///     endpoint.SetQuitMethod("client.quit");
    ///     if (!endpoint.Start(out string error)) ...
    ///     while (running) { ...; endpoint.Update(); }
    ///
    /// Protocol v4, nel/src/misc/ctrl_protocol.h: fields separated by tabs, escaped, one message per
    /// line; a data frame carries its bytes right after its line, before the answer that names it.
    public sealed class CtrlEndpoint : IDisposable
    {
        public const int Protocol = 4;
        public const long LeaseMs = 60000;

        internal sealed class Connection
        {
            public uint Id;
            public ICtrlStream Stream;
            public Thread Reader;
            public readonly object WriteLock = new object();
            public readonly CtrlMessageReader Parser = new CtrlMessageReader(CtrlLimits.MaxInLine, (int)CtrlLimits.MaxAttachmentBytes);
            public volatile bool Closed;
            public bool Helloed;
            public string Name = string.Empty;
            public int ControlPending;
            public int Pending;
            public long PendingBytes;
        }

        private readonly string _name;
        private readonly string _program;
        private readonly CtrlEndpointOptions _options;
        private readonly object _lock = new object();
        private readonly Dictionary<string, CtrlMethod> _methods = new Dictionary<string, CtrlMethod>(StringComparer.Ordinal);
        private readonly List<Connection> _connections = new List<Connection>();
        private readonly List<KeyValuePair<Connection, CtrlMessage>> _inbox = new List<KeyValuePair<Connection, CtrlMessage>>();
        private readonly object _inboxLock = new object();
        private readonly List<CtrlCall> _open = new List<CtrlCall>();
        private readonly Queue<(long Seq, string Kind, JsonObject Data, long Time)> _events = new Queue<(long, string, JsonObject, long)>();
        private readonly List<(long Idx, string Level, string Text, long Time)> _logLines = new List<(long, string, string, long)>();
        private readonly List<CtrlWaiter> _waiters = new List<CtrlWaiter>();
        private readonly Dictionary<string, CtrlMethod> _builtinMethods;
        private long _logBytes;
        private long _nextLog;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

        private ICtrlListener _listener;
        private Thread _acceptThread;
        private string _recordPath;
        private bool _exitHooked;
        private string _lockPath;
        private FileStream _lockFile;
        private volatile bool _stopping;
        private uint _nextConnection = 1;
        private long _nextEvent = 1;
        private long _eventBytes;
        private string _state = "starting";
        private long _stateSinceMs;
        private string _detail = string.Empty;
        private bool _settled = true;
        private string _attention = string.Empty;
        private bool _trusted;
        private string _contentSource = string.Empty;
        private uint _unknown;
        private uint _leaseHolder;
        private long _leaseUsed;
        private readonly long _leaseLapseMs = LeaseMs;
        private long _frame;

        public CtrlEndpoint(string name, CtrlEndpointOptions options = null)
        {
            if (!CtrlRegistry.IsValidName(name))
                throw new ArgumentException("an endpoint name is 1 to 64 letters, digits, '_', '-' or '.', not '" + name + "'", nameof(name));
            _name = name;
            _options = options ?? new CtrlEndpointOptions();
            _program = string.IsNullOrEmpty(_options.Program)
                ? Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "program")
                : _options.Program;
            _builtinMethods = CreateBuiltinMethods();
        }

        /// The name tools use, and the name the registry lists it under
        public string Name => _name;
        public string Program => _program;
        public bool Trusted => _trusted;
        public bool QuitRequested { get; private set; }
        /// Why the endpoint stopped listening, once it has
        public string StopReason { get; private set; }
        /// Once started, the pipe or socket it listens on
        public string EndpointPath { get; private set; }
        public int ConnectionCount { get { lock (_lock) return _connections.Count; } }
        public long Time => _clock.ElapsedMilliseconds;

        /// A method is reachable from every connection of the endpoint. The first one under a name
        /// stays; a second is dropped with a warning, as the C++ endpoint does.
        public void AddMethod(CtrlMethod method)
        {
            if (method == null)
                throw new ArgumentNullException(nameof(method));
            lock (_lock)
            {
                if (_methods.ContainsKey(method.Name))
                {
                    Console.Error.WriteLine("CTRL: the method '" + method.Name + "' is added twice; the second one is dropped");
                    return;
                }
                _methods[method.Name] = method;
            }
        }

        public CtrlMethod FindMethod(string name)
        {
            lock (_lock)
            {
                CtrlMethod method;
                if (_methods.TryGetValue(name ?? string.Empty, out method))
                    return method;
                return _builtinMethods.TryGetValue(name ?? string.Empty, out method) ? method : null;
            }
        }

        /// The method that leaves the process: it is served without a lease
        public void SetQuitMethod(string name)
        {
            CtrlMethod method = FindMethod(name);
            if (method == null)
            {
                Console.Error.WriteLine("CTRL: the quit method '" + name + "' is not a method of the endpoint '" + _name + "'");
                return;
            }
            method.Quit = true;
        }

        /// The content of the process is trusted, so privileged methods run. The source says what
        /// makes it trusted, and goes into every answer.
        public void SetTrusted(bool trusted, string contentSource = null)
        {
            _trusted = trusted;
            _contentSource = trusted ? (contentSource ?? string.Empty) : string.Empty;
        }

        /// The state a tool sees, and when it was set
        public string State => _state;
        public string Detail => _detail;
        public bool Settled => _settled;
        public long StateSinceMs => Time - _stateSinceMs;

        public void SetState(string state, string detail = null, bool settled = true)
        {
            _state = string.IsNullOrEmpty(state) ? "running" : state;
            _detail = detail ?? string.Empty;
            _settled = settled;
            _stateSinceMs = Time;
        }

        /// What waits for the user on the screen; every answer carries it
        public void SetAttention(string attention) => _attention = attention ?? string.Empty;

        public void AddEvent(string kind, JsonObject data = null)
        {
            lock (_lock)
            {
                _events.Enqueue((_nextEvent++, kind ?? "event", data, Time));
                _eventBytes += 64 + (data?.ToJsonString().Length ?? 0);
                while (_events.Count > 0 && _eventBytes > CtrlLimits.EventBudgetBytes)
                {
                    var dropped = _events.Dequeue();
                    _eventBytes -= 64 + (dropped.Data?.ToJsonString().Length ?? 0);
                }
            }
        }

        /// One line of the log ring, which ctrl.log selects from. RCC has no NeL CLog to forward,
        /// so the host adds what it wants a tool to read back (errors, milestones).
        public void AddLog(string text, string level = "info")
        {
            if (string.IsNullOrEmpty(text))
                return;
            lock (_lock)
            {
                _logLines.Add((_nextLog++, level ?? "info", text, Time));
                _logBytes += 64 + text.Length;
                while (_logLines.Count > CtrlLimits.MaxLines || _logBytes > CtrlLimits.LogBudgetBytes)
                {
                    var dropped = _logLines[0];
                    _logLines.RemoveAt(0);
                    _logBytes -= 64 + dropped.Text.Length;
                }
            }
        }

        // ------------------------------------------------------------ lifecycle

        /// Takes the name, listens, and writes the record. False with the reason when another
        /// process holds the name, or the registry or the pipe cannot be had.
        public bool Start(out string error)
        {
            error = null;
            if (_listener != null)
            {
                error = "the endpoint '" + _name + "' is already started";
                return false;
            }
            string dir;
            if (!CtrlRegistry.GetDirectory(out dir, true, out error))
                return false;

            _lockPath = CtrlRegistry.LockPath(dir, _name);
            try
            {
                _lockFile = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                error = "the name '" + _name + "' is taken: another process holds '" + _lockPath + "'";
                return false;
            }
            catch (Exception e)
            {
                error = "cannot take the name '" + _name + "': " + e.Message;
                return false;
            }

            EndpointPath = CtrlRegistry.EndpointPath(dir, _name, CtrlRegistry.CurrentPid);
            try
            {
                _listener = OperatingSystem.IsWindows()
                    ? (ICtrlListener)new CtrlPipeListener(EndpointPath)
                    : new CtrlSocketListener(EndpointPath);
            }
            catch (Exception e)
            {
                ReleaseName();
                error = "cannot listen on '" + EndpointPath + "': " + e.Message;
                return false;
            }

            _recordPath = CtrlRegistry.RecordPath(dir, _name, CtrlRegistry.CurrentPid);
            WriteRecord("running", null);
            if (!_exitHooked)
            {
                _exitHooked = true;
                AppDomain.CurrentDomain.ProcessExit += (s, e) => DeleteRecordFile();
            }
            _stopping = false;

            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "ctrl-accept-" + _name };
            _acceptThread.Start();
            return true;
        }

        private void ReleaseName()
        {
            if (_lockFile != null)
            {
                try { _lockFile.Dispose(); } catch (Exception) { }
                _lockFile = null;
                try { File.Delete(_lockPath); } catch (Exception) { }
            }
        }

        private void WriteRecord(string state, string errorReason)
        {
            if (_recordPath == null)
                return;
            JsonObject record = new JsonObject
            {
                ["name"] = _name,
                ["pid"] = CtrlRegistry.CurrentPid,
                ["start_time"] = CtrlRegistry.GetProcessStartTime(CtrlRegistry.CurrentPid),
                ["endpoint"] = EndpointPath ?? string.Empty,
                ["protocol"] = Protocol,
                ["program"] = _program,
                ["cwd"] = Environment.CurrentDirectory,
                ["build"] = _options.Build ?? string.Empty,
                ["log"] = _options.LogPath ?? string.Empty,
                ["state"] = state,
                ["exit_reason"] = state == "running" ? string.Empty : (StopReason ?? string.Empty),
                ["error"] = errorReason ?? string.Empty,
                ["updated"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["trusted"] = _trusted,
                ["content_source"] = _contentSource
            };
            string ignored;
            CtrlRegistry.WriteRecord(_recordPath, record, out ignored);
        }

        /// Drops this endpoint's registry record. Run from Stop and from a process-exit hook so a
        /// cleanly ended endpoint leaves no stale record behind (nel_mcp would otherwise list it as
        /// "gone without a reason"). Idempotent: a missing file is not an error.
        private void DeleteRecordFile()
        {
            if (_recordPath == null)
                return;
            try { File.Delete(_recordPath); } catch (Exception) { }
        }

        public void Stop(string reason = null)
        {
            if (_stopping)
                return;
            _stopping = true;
            StopReason = reason ?? "requested";
            if (_listener != null)
            {
                try { _listener.Dispose(); } catch (Exception) { }
                _listener = null;
            }
            lock (_lock)
            {
                foreach (Connection connection in _connections.ToArray())
                    CloseConnection(connection);
                _connections.Clear();
            }
            lock (_inboxLock)
                _inbox.Clear();
            foreach (CtrlCall call in _open.ToArray())
                CancelCall(call);
            _open.Clear();
            DeleteRecordFile();
            ReleaseName();
        }

        public void Dispose() => Stop("disposed");

        // ------------------------------------------------------------ channel

        private void AcceptLoop()
        {
            while (!_stopping)
            {
                ICtrlStream stream = null;
                bool accepted;
                try
                {
                    accepted = _listener != null && _listener.Accept(out stream);
                }
                catch (Exception)
                {
                    break;
                }
                if (!accepted)
                {
                    if (_stopping)
                        break;
                    Thread.Sleep(CtrlLimits.TickMs);
                    continue;
                }

                Connection connection = new Connection
                {
                    Id = _nextConnection++,
                    Stream = stream
                };
                lock (_lock)
                {
                    if (_connections.Count >= CtrlLimits.MaxConnections)
                    {
                        connection.Closed = true;
                    }
                    else
                    {
                        _connections.Add(connection);
                    }
                }
                if (connection.Closed)
                {
                    try { stream.Close(); } catch (Exception) { }
                    continue;
                }
                SendHello(connection);
                connection.Reader = new Thread(() => ReadLoop(connection)) { IsBackground = true, Name = "ctrl-read-" + connection.Id };
                connection.Reader.Start();
            }
        }

        private void ReadLoop(Connection connection)
        {
            byte[] buffer = new byte[CtrlLimits.MaxReadChunk];
            try
            {
                while (!_stopping && !connection.Closed)
                {
                    int read = connection.Stream.Read(buffer);
                    if (read == 0)
                        break;
                    if (read < 0)
                    {
                        Thread.Sleep(CtrlLimits.TickMs);
                        continue;
                    }
                    lock (connection)
                    {
                        connection.Parser.Append(buffer, 0, read);
                        CtrlMessage message;
                        while (connection.Parser.Next(out message) == CtrlMessageReader.TNext.Message)
                            lock (_inboxLock)
                                _inbox.Add(new KeyValuePair<Connection, CtrlMessage>(connection, message));
                        if (connection.Parser.Error != null)
                            break;
                    }
                }
            }
            catch (Exception)
            {
                // a closed socket or pipe is how a tool leaves
            }
            finally
            {
                lock (_lock)
                    _connections.Remove(connection);
                connection.Closed = true;
                if (_leaseHolder == connection.Id)
                {
                    _leaseHolder = 0;
                    AddEvent("lease", new JsonObject { ["action"] = "released", ["holder"] = connection.Name, ["reason"] = "the connection closed" });
                }
                try { connection.Stream.Close(); } catch (Exception) { }
            }
        }

        private void CloseConnection(Connection connection)
        {
            connection.Closed = true;
            try { connection.Stream.Close(); } catch (Exception) { }
        }

        private void Send(Connection connection, params string[] fields)
        {
            StringBuilder line = new StringBuilder();
            for (int i = 0; i < fields.Length; ++i)
            {
                if (i > 0)
                    line.Append('\t');
                line.Append(Escape(fields[i] ?? string.Empty));
            }
            line.Append('\n');
            byte[] bytes = Encoding.UTF8.GetBytes(line.ToString());
            lock (connection.WriteLock)
            {
                if (connection.Closed)
                    return;
                try
                {
                    connection.Stream.Write(bytes, 0, bytes.Length);
                }
                catch (Exception)
                {
                    connection.Closed = true;
                }
            }
        }

        private void SendData(Connection connection, string name, string contentType, byte[] payload)
        {
            Send(connection, "data", name, contentType, payload.Length.ToString(CultureInfo.InvariantCulture));
            lock (connection.WriteLock)
            {
                if (connection.Closed)
                    return;
                try
                {
                    connection.Stream.Write(payload, 0, payload.Length);
                }
                catch (Exception)
                {
                    connection.Closed = true;
                }
            }
        }

        private static string Escape(string value)
        {
            StringBuilder text = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                switch (c)
                {
                    case '\\': text.Append("\\\\"); break;
                    case '\t': text.Append("\\t"); break;
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    default: text.Append(c); break;
                }
            }
            return text.ToString();
        }

        // ------------------------------------------------------------ main thread

        /// The main thread's turn: takes the messages that arrived, answers the calls, follows the
        /// ones still open. Call it every frame or every few milliseconds.
        ///
        /// allowControl is false while the program is busy with something a tool must not disturb
        /// (a loading screen, a cutscene): a call that would change something is refused then, a
        /// read-only one is not.
        public void Update(bool allowControl = true)
        {
            List<KeyValuePair<Connection, CtrlMessage>> messages;
            lock (_inboxLock)
            {
                if (_inbox.Count == 0)
                    messages = null;
                else
                {
                    messages = new List<KeyValuePair<Connection, CtrlMessage>>(_inbox);
                    _inbox.Clear();
                }
            }

            if (messages != null)
            {
                foreach (var entry in messages)
                    HandleMessage(entry.Key, entry.Value, allowControl);
            }

            CheckLease();

            ScanWaiters();

            foreach (CtrlCall call in _open.ToArray())
            {
                if (call.Done)
                {
                    _open.Remove(call);
                    continue;
                }
                CtrlMethod method = FindMethod(call.Method);
                if (method == null || (call.ConnectionRef != null && call.ConnectionRef.Closed))
                {
                    _open.Remove(call);
                    CancelCall(call);
                    continue;
                }
                try
                {
                    method.Poll(call);
                }
                catch (Exception e)
                {
                    call.Fail(e.Message);
                }
                if (call.Done)
                    _open.Remove(call);
            }
        }

        private void HandleMessage(Connection connection, CtrlMessage message, bool allowControl)
        {
            if (message.IsData)
            {
                // a tool sends no data frames: the endpoint's answers carry them
                return;
            }
            if (message.Fields == null || message.Fields.Length == 0)
                return;

            string kind = message.Fields[0];
            switch (kind)
            {
                case "hello":
                    HandleHello(connection, message.Fields);
                    break;
                case "call":
                    HandleCall(connection, message.Fields, allowControl);
                    break;
                case "cancel":
                    HandleCancel(connection, message.Fields);
                    break;
                case "result":
                case "error":
                case "data":
                    // those go the other way
                    break;
                default:
                    if (++_unknown <= CtrlLimits.MaxUnknownMessages)
                        Send(connection, "error", string.Empty, "unknown message '" + kind + "'");
                    break;
            }
        }

        private string Identity(uint connection)
        {
            JsonObject id = new JsonObject
            {
                ["name"] = _name,
                ["program"] = _program,
                ["pid"] = CtrlRegistry.CurrentPid,
                ["build"] = _options.Build ?? string.Empty,
                ["state"] = _state,
                ["detail"] = _detail,
                ["settled"] = _settled,
                ["connection"] = connection
            };
            if (_attention.Length > 0)
                id["attention"] = _attention;
            id["trusted"] = _trusted;
            if (_contentSource.Length > 0)
                id["content_source"] = _contentSource;
            return CtrlJson.Text(id);
        }

        /// The greeting of the endpoint, which a tool reads before it says anything: its version and
        /// what the process says of itself. The tool's own greeting follows, with the name it goes by
        /// in the refusals of the other connections.
        private void SendHello(Connection connection) =>
            Send(connection, "hello", Protocol.ToString(CultureInfo.InvariantCulture), Identity(connection.Id));

        private void HandleHello(Connection connection, string[] fields)
        {
            connection.Helloed = true;
            if (fields.Length >= 3 && fields[2].Length > 0)
                connection.Name = fields[2].Length <= CtrlLimits.MaxNameLength
                    ? fields[2] + " (connection " + connection.Id.ToString(CultureInfo.InvariantCulture) + ")"
                    : connection.Name;
        }

        private string ConnectionName(uint id)
        {
            lock (_lock)
            {
                foreach (Connection entry in _connections)
                    if (entry.Id == id)
                        return entry.Name;
            }
            return id == 0 ? "none" : "connection " + id.ToString(CultureInfo.InvariantCulture);
        }

        private void HandleCall(Connection connection, string[] fields, bool allowControl)
        {
            string id = fields.Length > 1 ? fields[1] : string.Empty;
            if (fields.Length < 3 || id.Length > CtrlLimits.MaxIdLength)
            {
                SendError(connection, id.Length <= CtrlLimits.MaxIdLength ? id : string.Empty,
                    "a call needs an id of " + CtrlLimits.MaxIdLength + " bytes at most and a method", null);
                return;
            }
            string methodName = fields[2];
            if (methodName.Length > CtrlLimits.MaxNameLength)
            {
                SendError(connection, id, "a method name is " + CtrlLimits.MaxNameLength + " bytes at most; ctrl.methods lists them", null);
                return;
            }
            string argsText = fields.Length > 3 ? fields[3] : string.Empty;

            if (connection.Pending > 0 && HasPending(connection, id))
            {
                SendError(connection, id, "a call of this connection with the id '" + id + "' is not answered yet: an id is for one call at a time", null);
                return;
            }

            JsonObject args;
            if (!ParseArgs(argsText, out args, out string parseError))
            {
                SendError(connection, id, parseError, null);
                return;
            }
            if (argsText.Length > CtrlLimits.MaxPendingBytes)
            {
                SendError(connection, id, "the arguments of one call are " + (CtrlLimits.MaxPendingBytes / (1024 * 1024)) + " MB at most", null);
                return;
            }

            if (HandleBuiltIn(connection, id, methodName, args))
                return;

            CtrlMethod method = FindMethod(methodName);
            if (method == null)
            {
                SendError(connection, id, "the endpoint '" + _name + "' has no method '" + methodName + "'; ctrl.methods lists them", null);
                return;
            }
            if (method.Privileged && !_trusted)
            {
                SendError(connection, id, "'" + methodName + "' is privileged: the content of this process is not trusted, so it does not run",
                    new JsonObject { ["method"] = methodName, ["privileged"] = true, ["content_source"] = _contentSource });
                return;
            }

            // The unknown-argument check of the C++ endpoint: a call with an argument the schema
            // does not have fails, naming the ones it takes, so a tool can correct itself.
            List<string> unknown = null;
            foreach (KeyValuePair<string, JsonNode> arg in args)
            {
                bool known = false;
                foreach (string name in method.Schema.Names)
                    if (string.Equals(name, arg.Key, StringComparison.Ordinal))
                    {
                        known = true;
                        break;
                    }
                if (!known)
                    (unknown ??= new List<string>()).Add(arg.Key);
            }
            if (unknown != null)
            {
                List<string> takes = new List<string>(method.Schema.Names);
                JsonArray takesJson = new JsonArray();
                foreach (string name in takes)
                    takesJson.Add(name);
                JsonArray unknownJson = new JsonArray();
                foreach (string name in unknown)
                    unknownJson.Add(name);
                SendError(connection, id,
                    "'" + methodName + "' does not take '" + string.Join("', '", unknown.ToArray()) + "'; it takes: " +
                    (takes.Count == 0 ? "nothing" : string.Join(", ", takes.ToArray())),
                    new JsonObject { ["method"] = methodName, ["unknown"] = unknownJson, ["takes"] = takesJson });
                return;
            }

            bool needsLease = !method.ReadOnly && !method.Quit;
            if (needsLease)
            {
                if (!allowControl)
                {
                    SendError(connection, id, "the program does not take control now: " + (_detail.Length > 0 ? _detail : _state),
                        new JsonObject { ["state"] = _state, ["detail"] = _detail, ["settled"] = _settled });
                    return;
                }
                CheckLease();
                if (_leaseHolder == 0)
                {
                    // a connection that calls a method which changes something takes an unheld lease
                    _leaseHolder = connection.Id;
                    _leaseUsed = Time;
                }
                if (_leaseHolder != connection.Id)
                {
                    JsonObject details = new JsonObject();
                    details["holder"] = _leaseHolder == 0 ? null : JsonValue.Create(ConnectionName(_leaseHolder));
                    _leaseHolderHolderDetails(details, out string reason);
                    SendError(connection, id, "the lease is needed: " + reason, details);
                    return;
                }
            }

            if (connection.PendingBytes + argsText.Length > CtrlLimits.MaxPendingBytes)
            {
                SendError(connection, id, "the calls open on this connection hold more than " + (CtrlLimits.MaxPendingBytes / (1024 * 1024)) + " MB of arguments", null);
                return;
            }
            if (connection.Pending >= CtrlLimits.MaxPendingCalls)
            {
                SendError(connection, id, "too many calls open on this connection: " + connection.Pending + " of " + CtrlLimits.MaxPendingCalls, null);
                return;
            }

            connection.Pending++;
            connection.PendingBytes += argsText.Length;
            if (needsLease)
            {
                connection.ControlPending++;
                _leaseUsed = Time;
            }

            CtrlCall call = new CtrlCall(this, connection.Id, id, methodName, args, Time) { ConnectionRef = connection };
            try
            {
                method.Call(call);
            }
            catch (Exception e)
            {
                call.Fail(e.Message);
            }
            if (!call.Done)
                _open.Add(call);
        }

        private bool HasPending(Connection connection, string id)
        {
            foreach (CtrlCall call in _open)
                if (ReferenceEquals(call.ConnectionRef, connection) && call.Id == id)
                    return true;
            return false;
        }

        private static string Str(JsonObject args, string name) =>
            args != null && args[name] is JsonValue value && value.TryGetValue(out string text) ? text : string.Empty;

        private static bool ParseArgs(string text, out JsonObject args, out string error)
        {
            args = new JsonObject();
            error = null;
            if (string.IsNullOrEmpty(text))
                return true;
            try
            {
                JsonNode parsed = JsonNode.Parse(text);
                if (parsed == null)
                    return true;
                args = parsed as JsonObject;
                if (args == null)
                {
                    error = "the arguments of a call are a JSON object";
                    return false;
                }
                return true;
            }
            catch (JsonException e)
            {
                error = "the arguments are not JSON: " + e.Message;
                return false;
            }
        }

        // ------------------------------------------------------------ built-ins

        /// ctrl.identity, ctrl.methods, ctrl.lease: what every endpoint has, whatever its program.
        private bool HandleBuiltIn(Connection connection, string id, string method, JsonObject args)
        {
            if (method == "ctrl.identity")
            {
                SendResult(connection, id, JsonNode.Parse(Identity(connection.Id)));
                return true;
            }
            if (method == "ctrl.methods")
            {
                string prefix = Str(args, "prefix");
                string contains = Str(args, "contains");
                bool schemas = args["schemas"] is JsonValue schemasValue && schemasValue.TryGetValue(out bool asked) && asked;

                List<(string Name, string Description, CtrlSchema Schema, bool ReadOnly, bool Privileged, bool Quit)> all =
                    new List<(string, string, CtrlSchema, bool, bool, bool)>();
                foreach (CtrlMethod entry in Methods())
                    all.Add((entry.Name, entry.Description, entry.Schema, entry.ReadOnly, entry.Privileged, entry.Quit));
                // the built-ins that may wait are real methods and list like them
                foreach (CtrlMethod entry in _builtinMethods.Values)
                    all.Add((entry.Name, entry.Description, entry.Schema, entry.ReadOnly, entry.Privileged, entry.Quit));
                all.Add(("ctrl.identity", "What the endpoint says of itself: name, program, pid, state, attention, trusted, content_source, and the connection of the call.", new CtrlSchema(), true, false, false));
                all.Add(("ctrl.methods", "The methods of this endpoint, filtered by name prefix or a word of the name or description; schemas only when asked. Each says whether it is read-only, privileged and quit.",
                    new CtrlSchema().Str("prefix", "Only names starting with this.").Str("contains", "Only methods whose name or description contains this.").Boolean("schemas", "Include the argument schemas."), true, false, false));
                all.Add(("ctrl.lease", "The lease that methods which change something need: take, release, or status.",
                    new CtrlSchema().Choice("action", "take|release|status", "What to do (status by default)."), true, false, false));

                JsonArray list = new JsonArray();
                foreach (var entry in all)
                {
                    if (prefix.Length > 0 && !entry.Name.StartsWith(prefix, StringComparison.Ordinal))
                        continue;
                    if (contains.Length > 0 && entry.Name.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0
                        && entry.Description.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    JsonObject item = new JsonObject
                    {
                        ["name"] = entry.Name,
                        ["description"] = entry.Description,
                        ["read_only"] = entry.ReadOnly,
                        ["privileged"] = entry.Privileged,
                        ["quit"] = entry.Quit,
                        ["available"] = !entry.Privileged || _trusted
                    };
                    if (schemas)
                        item["schema"] = entry.Schema.Clone();
                    list.Add(item);
                }
                SendResult(connection, id, new JsonObject { ["methods"] = list, ["total"] = list.Count, ["protocol"] = Protocol });
                return true;
            }
            if (method == "ctrl.lease")
            {
                string action = args["action"] is JsonValue value && value.TryGetValue(out string text) ? text : "status";
                CheckLease();
                if (action == "take")
                {
                    if (_leaseHolder != 0 && _leaseHolder != connection.Id)
                    {
                        JsonObject details = new JsonObject { ["holder"] = ConnectionName(_leaseHolder) };
                        _leaseHolderHolderDetails(details, out string reason);
                        SendError(connection, id, "the lease is held: " + reason, details);
                        return true;
                    }
                    _leaseHolder = connection.Id;
                    _leaseUsed = Time;
                }
                else if (action == "release")
                {
                    if (_leaseHolder == connection.Id)
                    {
                        if (connection.ControlPending > 0)
                        {
                            SendError(connection, id, connection.ControlPending + " calls of this connection that need the lease are not answered yet: wait for their answers or cancel them, then release it",
                                new JsonObject { ["unanswered"] = connection.ControlPending });
                            return true;
                        }
                        _leaseHolder = 0;
                    }
                }
                else if (action != "status")
                {
                    SendError(connection, id, "action is take, release or status", null);
                    return true;
                }

                JsonObject result = new JsonObject
                {
                    ["holder"] = _leaseHolder == 0 ? null : JsonValue.Create(ConnectionName(_leaseHolder)),
                    ["yours"] = _leaseHolder == connection.Id,
                    ["lapse_seconds"] = (int)(_leaseLapseMs / 1000)
                };
                if (_leaseHolder != 0 && _leaseHolder == connection.Id && connection.ControlPending > 0)
                    result["call_running"] = true;
                SendResult(connection, id, result);
                return true;
            }
            return false;
        }

        private void _leaseHolderHolderDetails(JsonObject details, out string reason)
        {
            if (_leaseHolder == 0)
            {
                reason = "no connection holds it: take it with ctrl.lease, action take";
                return;
            }
            string holder = ConnectionName(_leaseHolder);
            Connection other = null;
            lock (_lock)
            {
                foreach (Connection entry in _connections)
                    if (entry.Id == _leaseHolder)
                        other = entry;
            }
            if (other != null && other.ControlPending > 0)
            {
                details["call_running"] = true;
                reason = "it is held by " + holder + " while its call that needs it runs, and lapses " + (_leaseLapseMs / 1000) + " s after its answer unless another such call or a wait follows";
                return;
            }
            long lapsesIn = Math.Max(0, (_leaseUsed + _leaseLapseMs - Time) / 1000);
            if (lapsesIn > 0)
                details["lapses_in_seconds"] = lapsesIn;
            reason = "it is held by " + holder + (lapsesIn > 0 ? " and lapses in " + lapsesIn + " s unless it makes another call that needs it" : " until it gives it back or closes");
        }

        private List<CtrlMethod> Methods()
        {
            lock (_lock)
                return new List<CtrlMethod>(_methods.Values);
        }

        private void CheckLease()
        {
            if (_leaseHolder == 0 || _leaseLapseMs == 0)
                return;
            Connection holder = null;
            lock (_lock)
            {
                foreach (Connection entry in _connections)
                    if (entry.Id == _leaseHolder)
                        holder = entry;
            }
            if (holder == null)
            {
                _leaseHolder = 0;
                return;
            }
            if (holder.ControlPending > 0)
                return;
            long idle = Time - _leaseUsed;
            if (idle < _leaseLapseMs)
                return;
            _leaseHolder = 0;
            AddEvent("lease", new JsonObject { ["action"] = "lapsed", ["holder"] = holder.Name, ["idle_seconds"] = (long)(idle / 1000) });
        }

        private void HandleCancel(Connection connection, string[] fields)
        {
            string id = fields.Length > 1 ? fields[1] : string.Empty;
            foreach (CtrlCall call in _open.ToArray())
            {
                if (ReferenceEquals(call.ConnectionRef, connection) && call.Id == id)
                {
                    _open.Remove(call);
                    CancelCall(call);
                }
            }
        }

        private void CancelCall(CtrlCall call)
        {
            if (call.Done)
                return;
            call.Done = true;
            CtrlMethod method = FindMethod(call.Method);
            Release(call);
            try
            {
                method?.Cancel(call);
            }
            catch (Exception)
            {
                // a cancelled call cannot fail any more
            }
        }

        /// The bookkeeping an answer or a cancel undoes
        private void Release(CtrlCall call)
        {
            Connection connection = call.ConnectionRef;
            if (connection == null)
                return;
            if (connection.Pending > 0)
                connection.Pending--;
            connection.PendingBytes = Math.Max(0, connection.PendingBytes - call.Args.ToJsonString().Length);
            if (connection.ControlPending > 0 && _leaseHolder == connection.Id)
            {
                connection.ControlPending--;
                _leaseUsed = Time;
            }
            else if (connection.ControlPending > 0)
            {
                connection.ControlPending--;
            }
        }

        // ------------------------------------------------------------ built-ins that may wait

        /// The four built-ins that are not plain answers. ctrl.state answers at once; ctrl.log,
        /// ctrl.events and ctrl.wait_state may wait, so they live as methods (findable by
        /// FindMethod, scanned by Update) instead of branches of HandleBuiltIn.
        private Dictionary<string, CtrlMethod> CreateBuiltinMethods()
        {
            Dictionary<string, CtrlMethod> builtins = new Dictionary<string, CtrlMethod>(StringComparer.Ordinal);

            builtins["ctrl.state"] = new CtrlFunctionMethod("ctrl.state",
                "What the endpoint says of itself right now: state, detail, settled, since_ms, frame, attention, trusted, content_source.",
                new CtrlSchema(), true,
                call => call.Reply(StateResult()));

            builtins["ctrl.log"] = new CtrlFunctionMethod("ctrl.log",
                "The log ring of the endpoint: recent lines with idx, time, level and text, oldest first. " +
                "Selection with from_idx/to_idx, from_time/to_time, levels, contains, last and max; " +
                "the answer says first_idx, newest_idx and truncated. RCC has no NeL CLog to forward; " +
                "the host adds the lines it wants readable (AddLog).",
                new CtrlSchema()
                    .Integer("from_idx", "First line index (inclusive).")
                    .Integer("to_idx", "Last line index (inclusive).")
                    .Integer("from_time", "First line time in ms (inclusive).")
                    .Integer("to_time", "Last line time in ms (inclusive).")
                    .Strings("levels", "Levels to keep, e.g. [\"info\", \"error\"] or \"info,error\".")
                    .Strings("kinds", "Not applicable to log lines; accepted because the tools of the " +
                        "server send the same selection keys to ctrl.log and ctrl.events.")
                    .Str("contains", "Only lines whose text contains this.")
                    .Integer("last", "Only the last N lines of the selection.")
                    .Integer("max", "At most N lines (default 200, cap 5000).")
                    .Integer("wait_ms", "Wait for a new line up to this many ms; 0 (default) answers now."),
                true,
                call => StartRingWait(call, 1),
                cancel: call => RemoveWaiter(call));

            builtins["ctrl.events"] = new CtrlFunctionMethod("ctrl.events",
                "The event ring of the endpoint: recent events with idx, kind, time and data, oldest first. " +
                "Selection with from_idx/to_idx, kinds, contains, last and max; the answer says " +
                "first_idx, newest_idx and truncated.",
                new CtrlSchema()
                    .Integer("from_idx", "First event index (inclusive).")
                    .Integer("to_idx", "Last event index (inclusive).")
                    .Strings("kinds", "Event kinds to keep, e.g. [\"chat\", \"state\"] or \"chat,state\"; absent: all.")
                    .Strings("levels", "Not applicable to events; accepted because the tools of the " +
                        "server send the same selection keys to ctrl.log and ctrl.events.")
                    .Str("contains", "Only events whose kind or data text contains this.")
                    .Integer("last", "Only the last N events of the selection.")
                    .Integer("max", "At most N events (default 200, cap 5000).")
                    .Integer("wait_ms", "Wait for a matching event up to this many ms; 0 (default) answers now."),
                true,
                call => StartRingWait(call, 2),
                cancel: call => RemoveWaiter(call));

            builtins["ctrl.wait_state"] = new CtrlFunctionMethod("ctrl.wait_state",
                "Waits until the state matches state/states (not: the states to avoid), has been settled " +
                "for settle_seconds, or the event kind stop_on arrives; wait_seconds (default 30, cap 600) " +
                "is the deadline. Answers {matched, stopped, timed_out, waited_ms, state, detail, settled}. " +
                "A pending waiter keeps the lease alive, as the C++ waits() do.",
                new CtrlSchema()
                    .Str("state", "The state to wait for, e.g. \"in_game\".")
                    .Strings("states", "States to wait for (array or comma list).")
                    .Boolean("not", "Wait until the state is NOT one of them.")
                    .Number("settle_seconds", "Only match a state that has been settled this long.")
                    .Str("stop_on", "An event kind that ends the wait with stopped=true.")
                    .Integer("since_idx", "Match as soon as an event with this index (inclusive) arrives.")
                    .Number("wait_seconds", "Deadline in seconds (default 30, cap 600).")
                    .Number("timeout_ms", "Deadline in ms; wins over wait_seconds (what the server sends)."),
                true,
                call => StartStateWait(call),
                cancel: call => RemoveWaiter(call));

            return builtins;
        }

        private JsonObject StateResult()
        {
            JsonObject result = new JsonObject
            {
                ["state"] = _state,
                ["detail"] = _detail,
                ["settled"] = _settled,
                ["since_ms"] = Time - _stateSinceMs,
                ["frame"] = _frame,
                ["trusted"] = _trusted
            };
            if (_attention.Length > 0)
                result["attention"] = _attention;
            if (_contentSource.Length > 0)
                result["content_source"] = _contentSource;
            return result;
        }

        /// ctrl.log (mode 1) and ctrl.events (mode 2): answer now, or wait for the ring to grow.
        private void StartRingWait(CtrlCall call, int mode)
        {
            long waitMs = LongArg(call.Args, "wait_ms", 0, 0, CtrlLimits.MaxWaitMs);
            JsonObject selection = mode == 1 ? SelectLines(call.Args) : SelectEvents(call.Args);
            if (waitMs <= 0)
            {
                selection["waited_ms"] = 0L;
                call.Reply(selection);
                return;
            }
            lock (_lock)
            {
                if (_waiters.Count >= CtrlLimits.MaxWaiters)
                {
                    call.Fail("too many waits are open: " + _waiters.Count + " of " + CtrlLimits.MaxWaiters);
                    return;
                }
                CtrlWaiter waiter = new CtrlWaiter
                {
                    Call = call,
                    Args = call.Args,
                    Mode = mode,
                    StartMs = Time,
                    DeadlineMs = Time + waitMs,
                    LogWatermark = mode == 1 ? _nextLog : 0,
                    EventWatermark = mode == 2 ? _nextEvent : 0,
                    Kinds = mode == 2 ? ListArg(call.Args, "kinds") : null,
                    LineFilter = mode == 1 ? BuildLineFilter(call.Args) : null
                };
                _waiters.Add(waiter);
            }
        }

        private void StartStateWait(CtrlCall call)
        {
            List<string> states = ListArg(call.Args, "states");
            string single = Str(call.Args, "state");
            if (states == null && single.Length > 0)
                states = new List<string> { single };
            if (states == null || states.Count == 0)
            {
                call.Fail("ctrl.wait_state needs a state or states");
                return;
            }
            bool not = call.Args["not"] is JsonValue value && value.TryGetValue(out bool notValue) && notValue;
            long waitSeconds = LongArg(call.Args, "wait_seconds", 30, 1, 600);
            long timeoutMs = LongArg(call.Args, "timeout_ms", -1, -1, CtrlLimits.MaxWaitMs);
            long settleSeconds = LongArg(call.Args, "settle_seconds", 0, 0, 600);
            string stopOn = Str(call.Args, "stop_on");
            long sinceIdx = LongArg(call.Args, "since_idx", -1, 0, long.MaxValue);
            long deadlineMs = timeoutMs >= 0 ? Time + timeoutMs : Time + waitSeconds * 1000;
            lock (_lock)
            {
                if (_waiters.Count >= CtrlLimits.MaxWaiters)
                {
                    call.Fail("too many waits are open: " + _waiters.Count + " of " + CtrlLimits.MaxWaiters);
                    return;
                }
                _waiters.Add(new CtrlWaiter
                {
                    Call = call,
                    Args = call.Args,
                    Mode = 0,
                    StartMs = Time,
                    DeadlineMs = deadlineMs,
                    States = states,
                    Not = not,
                    SettleMs = settleSeconds * 1000,
                    StopOn = stopOn.Length > 0 ? stopOn : null,
                    SinceIdx = sinceIdx,
                    EventWatermark = _nextEvent
                });
            }
        }

        private void RemoveWaiter(CtrlCall call)
        {
            lock (_lock)
            {
                for (int i = _waiters.Count - 1; i >= 0; --i)
                    if (ReferenceEquals(_waiters[i].Call, call))
                        _waiters.RemoveAt(i);
            }
        }

        /// Runs from Update, on the main thread: answers the waiters whose condition came true,
        /// whose event kind arrived (stop_on), or whose deadline passed.
        private void ScanWaiters()
        {
            if (_waiters.Count == 0)
                return;
            long now = Time;
            for (int i = _waiters.Count - 1; i >= 0; --i)
            {
                CtrlWaiter waiter = _waiters[i];
                // A waiter whose connection closed is dropped without an answer (the open-call scan
                // below cancels the call); it must not hold a waiter slot until its deadline.
                if (waiter.Call.ConnectionRef != null && waiter.Call.ConnectionRef.Closed)
                {
                    _waiters.RemoveAt(i);
                    continue;
                }
                bool matched = false;
                bool stopped = false;

                if (waiter.Mode == 0)
                {
                    bool inList = ContainsAny(waiter.States, _state);
                    bool hit = waiter.Not ? !inList : inList;
                    if (hit && (waiter.SettleMs == 0 || now - _stateSinceMs >= waiter.SettleMs))
                        matched = true;
                    if (waiter.SinceIdx >= 0)
                    {
                        lock (_lock)
                        {
                            foreach (var entry in _events)
                                if (entry.Seq >= waiter.SinceIdx)
                                {
                                    matched = true;
                                    break;
                                }
                        }
                    }
                    if (waiter.StopOn != null)
                    {
                        lock (_lock)
                        {
                            foreach (var entry in _events)
                                if (entry.Seq >= waiter.EventWatermark && string.Equals(entry.Kind, waiter.StopOn, StringComparison.Ordinal))
                                {
                                    stopped = true;
                                    break;
                                }
                        }
                    }
                }
                else if (waiter.Mode == 1)
                {
                    lock (_lock)
                        foreach (var line in _logLines)
                            if (line.Idx > waiter.LogWatermark && waiter.LineFilter(line.Idx, line.Level, line.Text, line.Time))
                            {
                                matched = true;
                                break;
                            }
                }
                else
                {
                    lock (_lock)
                    {
                        foreach (var entry in _events)
                        {
                            if (entry.Seq < waiter.EventWatermark)
                                continue;
                            if (waiter.Kinds != null && !ContainsAny(waiter.Kinds, entry.Kind))
                                continue;
                            matched = true;
                            break;
                        }
                    }
                }

                bool timedOut = !matched && !stopped && now >= waiter.DeadlineMs;
                if (!matched && !stopped && !timedOut)
                    continue;

                _waiters.RemoveAt(i);
                JsonObject result = new JsonObject
                {
                    ["matched"] = matched,
                    ["stopped"] = stopped,
                    ["timed_out"] = timedOut,
                    ["waited_ms"] = now - waiter.StartMs,
                    ["state"] = _state,
                    ["detail"] = _detail,
                    ["settled"] = _settled
                };
                if (waiter.Mode != 0)
                {
                    JsonObject selection = waiter.Mode == 1 ? SelectLines(waiter.Args) : SelectEvents(waiter.Args);
                    foreach (KeyValuePair<string, JsonNode> field in (JsonObject)selection)
                        result[field.Key] = field.Value?.DeepClone();
                }
                waiter.Call.Reply(result);
            }
            if (_waiters.Count > 0 && _leaseHolder != 0)
                _leaseUsed = Time; // a pending waiter keeps the lease alive, as the C++ waits() do
        }

        /// The selection arguments parsed once, so a waiter can check new lines against the same
        /// filter SelectLines answers with.
        private static Func<long, string, string, long, bool> BuildLineFilter(JsonObject args)
        {
            long fromIdx = LongArg(args, "from_idx", long.MinValue, long.MinValue, long.MaxValue);
            long toIdx = LongArg(args, "to_idx", long.MaxValue, long.MinValue, long.MaxValue);
            long fromTime = LongArg(args, "from_time", long.MinValue, long.MinValue, long.MaxValue);
            long toTime = LongArg(args, "to_time", long.MaxValue, long.MinValue, long.MaxValue);
            List<string> levels = ListArg(args, "levels");
            string contains = Str(args, "contains");
            return (idx, level, text, time) =>
                idx >= fromIdx && idx <= toIdx && time >= fromTime && time <= toTime
                && (levels == null || ContainsAny(levels, level))
                && (contains.Length == 0 || text.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private JsonObject SelectLines(JsonObject args)
        {
            int max = IntArg(args, "max", CtrlLimits.DefaultMaxLines, 1, CtrlLimits.MaxLines);
            int last = IntArg(args, "last", 0, 0, CtrlLimits.MaxLines);
            int cap = last > 0 ? Math.Min(last, max) : max;
            long fromIdx = LongArg(args, "from_idx", long.MinValue, long.MinValue, long.MaxValue);
            long toIdx = LongArg(args, "to_idx", long.MaxValue, long.MinValue, long.MaxValue);
            long fromTime = LongArg(args, "from_time", long.MinValue, long.MinValue, long.MaxValue);
            long toTime = LongArg(args, "to_time", long.MaxValue, long.MinValue, long.MaxValue);
            List<string> levels = ListArg(args, "levels");
            string contains = Str(args, "contains");

            lock (_lock)
            {
                // newest first, keep the newest cap matches, count the rest as truncated
                List<JsonObject> picked = new List<JsonObject>();
                int matches = 0;
                long firstIdx = 0;
                for (int i = _logLines.Count - 1; i >= 0; --i)
                {
                    (long idx, string level, string text, long time) = _logLines[i];
                    if (idx < fromIdx || idx > toIdx || time < fromTime || time > toTime)
                        continue;
                    if (levels != null && !ContainsAny(levels, level))
                        continue;
                    if (contains.Length > 0 && text.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    ++matches;
                    if (picked.Count < cap)
                    {
                        if (picked.Count == 0)
                            firstIdx = idx;
                        picked.Add(new JsonObject { ["idx"] = idx, ["time"] = time, ["level"] = level, ["text"] = text });
                    }
                }
                picked.Reverse();
                JsonArray lines = new JsonArray();
                foreach (JsonObject line in picked)
                    lines.Add(line);
                return new JsonObject
                {
                    ["lines"] = lines,
                    ["total"] = _logLines.Count,
                    ["next_idx"] = _nextLog,
                    ["first_idx"] = firstIdx,
                    ["newest_idx"] = _logLines.Count > 0 ? _logLines[_logLines.Count - 1].Idx : 0,
                    ["truncated"] = matches > picked.Count
                };
            }
        }

        private JsonObject SelectEvents(JsonObject args)
        {
            int max = IntArg(args, "max", CtrlLimits.DefaultMaxLines, 1, CtrlLimits.MaxLines);
            int last = IntArg(args, "last", 0, 0, CtrlLimits.MaxLines);
            int cap = last > 0 ? Math.Min(last, max) : max;
            List<string> kinds = ListArg(args, "kinds");
            string contains = Str(args, "contains");

            long fromIdx = LongArg(args, "from_idx", 0, 0, long.MaxValue);
            long toIdx = LongArg(args, "to_idx", long.MaxValue, 0, long.MaxValue);
            lock (_lock)
            {
                // oldest first, keep the newest cap matches, count the rest as truncated
                List<JsonObject> picked = new List<JsonObject>();
                int matches = 0;
                long firstIdx = 0;
                foreach (var entry in _events)
                {
                    if (entry.Seq < fromIdx || entry.Seq > toIdx)
                        continue;
                    if (kinds != null && !ContainsAny(kinds, entry.Kind))
                        continue;
                    if (contains.Length > 0
                        && entry.Kind.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0
                        && (entry.Data == null || entry.Data.ToJsonString().IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0))
                        continue;
                    ++matches;
                    if (picked.Count < cap)
                    {
                        if (picked.Count == 0)
                            firstIdx = entry.Seq;
                        picked.Add(new JsonObject { ["idx"] = entry.Seq, ["kind"] = entry.Kind, ["time"] = entry.Time, ["data"] = entry.Data?.DeepClone() });
                    }
                }
                JsonArray events = new JsonArray();
                foreach (JsonObject item in picked)
                    events.Add(item);
                return new JsonObject
                {
                    ["events"] = events,
                    ["total"] = _events.Count,
                    ["next_idx"] = _nextEvent,
                    ["first_idx"] = firstIdx,
                    ["newest_idx"] = _events.Count > 0 ? _nextEvent - 1 : 0,
                    ["truncated"] = matches > picked.Count
                };
            }
        }

        private static bool ContainsAny(List<string> values, string candidate)
        {
            foreach (string value in values)
                if (string.Equals(value, candidate, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static long LongArg(JsonObject args, string name, long fallback, long min, long max)
        {
            if (args != null && args[name] is JsonValue value && value.TryGetValue(out long number))
                return Math.Max(min, Math.Min(max, number));
            return fallback;
        }

        private static int IntArg(JsonObject args, string name, int fallback, int min, int max) =>
            (int)LongArg(args, name, fallback, min, max);

        /// A list out of the arguments: a JSON array of strings, or one comma-separated string;
        /// null when the argument is absent.
        private static List<string> ListArg(JsonObject args, string name)
        {
            if (args == null || args[name] == null)
                return null;
            List<string> values = new List<string>();
            if (args[name] is JsonArray array)
            {
                foreach (JsonNode item in array)
                    if (item is JsonValue value && value.TryGetValue(out string text) && text.Length > 0)
                        values.Add(text);
                return values;
            }
            if (args[name] is JsonValue single && single.TryGetValue(out string commaList))
            {
                foreach (string part in commaList.Split(','))
                    if (part.Trim().Length > 0)
                        values.Add(part.Trim());
                return values;
            }
            return null;
        }

        /// One open wait: ctrl.wait_state, or a ctrl.log/ctrl.events call that asked for wait_ms.
        private sealed class CtrlWaiter
        {
            public CtrlCall Call;
            public JsonObject Args = new JsonObject();
            public long StartMs;
            public long DeadlineMs;
            /// 0: state wait, 1: log wait, 2: event wait.
            public int Mode;
            public List<string> States;
            public bool Not;
            public long SettleMs;
            public string StopOn;
            /// Match when an event with Seq >= it arrives (state waits only); -1: off.
            public long SinceIdx = -1;
            public List<string> Kinds;
            /// Mode 1: only new lines passing this filter match (the C++ blocking get_log waits
            /// for the next *matching* line, not for any line).
            public Func<long, string, string, long, bool> LineFilter;
            /// Watermarks: events with Seq >= it, log lines with Idx >= it.
            public long EventWatermark;
            public long LogWatermark;
        }

        // ------------------------------------------------------------ answers

        internal void Answer(CtrlCall call, JsonNode result, string errorReason, JsonNode details)
        {
            Connection connection = call.ConnectionRef;
            if (connection == null || connection.Closed)
                return;
            Release(call);

            if (errorReason != null)
            {
                SendError(connection, call.Id, errorReason, details);
                return;
            }

            JsonObject answer = Frame();
            var attachments = call.Attachments;
            if (attachments.Count > 0)
            {
                JsonObject first = null;
                for (int i = 0; i < attachments.Count; ++i)
                {
                    string name = call.Id + "." + (i + 1).ToString(CultureInfo.InvariantCulture);
                    SendData(connection, name, attachments[i].ContentType, attachments[i].Bytes);
                    first = first ?? new JsonObject
                    {
                        ["data"] = name,
                        ["type"] = attachments[i].ContentType,
                        ["bytes"] = attachments[i].Bytes.Length
                    };
                }
                answer["result"] = result != null ? result.DeepClone() : first;
                if (result != null && attachments.Count > 0)
                    answer["data"] = first;
            }
            else
            {
                answer["result"] = result?.DeepClone();
            }
            Send(connection, "result", call.Id, CtrlJson.Text(answer));

            CtrlMethod method = FindMethod(call.Method);
            if (method != null && method.Quit)
            {
                QuitRequested = true;
                Send(connection, "event", "quit", CtrlJson.Text(new JsonObject { ["reason"] = "quit method '" + call.Method + "'" }));
            }
        }

        private JsonObject Frame()
        {
            JsonObject answer = new JsonObject
            {
                ["frame"] = ++_frame,
                ["time"] = Time,
                ["state"] = _state,
                ["detail"] = _detail,
                ["settled"] = _settled
            };
            if (_attention.Length > 0)
                answer["attention"] = _attention;
            if (_contentSource.Length > 0)
                answer["content_source"] = _contentSource;
            return answer;
        }

        private void SendResult(Connection connection, string id, JsonNode result)
        {
            JsonObject answer = Frame();
            answer["result"] = result?.DeepClone();
            Send(connection, "result", id, CtrlJson.Text(answer));
        }

        private void SendError(Connection connection, string id, string message, JsonNode details)
        {
            JsonObject answer = Frame();
            answer["error"] = message;
            if (details != null)
                answer["details"] = details.DeepClone();
            Send(connection, "error", id, CtrlJson.Text(answer));
        }
    }

    /// What an endpoint is told about itself and its program
    public sealed class CtrlEndpointOptions
    {
        public string Program { get; set; }
        public string Build { get; set; }
        public string LogPath { get; set; }
    }
}
