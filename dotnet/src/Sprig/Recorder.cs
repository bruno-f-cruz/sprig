using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Sprig
{
    /// <summary>
    /// Records everything one server or client sends and receives, in the same layout the Python recorder writes:
    /// <c>&lt;root&gt;/&lt;folder&gt;/</c> with <c>protocol.yml</c> (the exact spec), <c>session.json</c>,
    /// <c>rpc.jsonl</c> and one <c>&lt;channel&gt;.jsonl</c> per channel. Each line is
    /// <c>{"direction": "in"|"out", "received_at": ..., "message": &lt;the message as on the wire&gt;}</c>.
    /// Read recordings with Python: <c>sprig.open_recording(path)</c>.
    /// </summary>
    public sealed class Recorder : IDisposable
    {
        static readonly TimeSpan FlushPeriod = TimeSpan.FromMilliseconds(100);
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        readonly Dictionary<string, StreamWriter> files = new Dictionary<string, StreamWriter>();
        readonly object gate = new object();
        readonly JObject session;
        readonly Timer flush;
        readonly Action unhook;
        int disposed;

        Recorder(ProtocolInfo protocol, string root, string folder, bool append, string side, string name, Action<Action<string, JObject, DateTimeOffset>> hook, Action unhook)
        {
            Path = System.IO.Path.Combine(root, string.IsNullOrEmpty(folder) ? protocol.Name : folder);
            if (Directory.Exists(Path) && !append)
                throw new IOException($"{Path} exists; set Append to add to it, or choose another Folder.");
            Directory.CreateDirectory(Path);
            var specFile = System.IO.Path.Combine(Path, "protocol.yml");
            if (File.Exists(specFile) && File.ReadAllText(specFile) != protocol.SpecYaml)
                throw new IOException($"{Path} holds a recording of a different spec; record into another folder.");
            File.WriteAllText(specFile, protocol.SpecYaml, Utf8);

            var sessionFile = System.IO.Path.Combine(Path, "session.json");
            var runs = File.Exists(sessionFile) ? (JArray)(JObject.Parse(File.ReadAllText(sessionFile))["runs"] ?? new JArray()) : new JArray();
            runs.Add(new JObject { ["started"] = Now(), ["stopped"] = null });
            session = new JObject
            {
                ["sprig"] = 1,
                ["protocol"] = protocol.Name,
                ["version"] = protocol.Version,
                ["recorder"] = $"bonsai {typeof(Recorder).Assembly.GetName().Version}",
                ["side"] = side,
                ["name"] = name,
                ["runs"] = runs,
            };
            WriteSession();
            flush = new Timer(_ => Flush(), null, FlushPeriod, FlushPeriod);
            hook(Write);
            this.unhook = unhook;
        }

        /// <summary>The recording folder.</summary>
        public string Path { get; }

        /// <summary>Records <paramref name="server"/> into <c>root/folder</c> (folder: the protocol name when empty).</summary>
        public static Recorder Attach(RpcServer server, string root, string folder = null, bool append = false)
        {
            Action<string, JObject, DateTimeOffset> handler = null;
            return new Recorder(server.Protocol, root, folder, append, "server", server.Name, h =>
            {
                handler = h;
                foreach (var evt in server.RetainedEvents()) h("out", evt, DateTimeOffset.UtcNow); // start from the current state
                server.Tap += h;
            }, () => server.Tap -= handler);
        }

        /// <summary>Records <paramref name="client"/> into <c>root/folder</c> (folder: the protocol name when empty).</summary>
        public static Recorder Attach(RpcClient client, string root, string folder = null, bool append = false)
        {
            Action<string, JObject, DateTimeOffset> handler = null;
            return new Recorder(client.Protocol, root, folder, append, "client", client.Name,
                h => { handler = h; client.Tap += h; }, () => client.Tap -= handler);
        }

        static string Now() => DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'+00:00'");

        void Write(string direction, JObject message, DateTimeOffset receivedAt)
        {
            if (Volatile.Read(ref disposed) == 1) return;
            var kind = (string)message["kind"];
            var file = kind == "request" || kind == "reply" || kind == "error" ? "rpc" : (string)message["name"];
            var line = new JObject
            {
                ["direction"] = direction,
                ["received_at"] = receivedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'+00:00'"),
                ["message"] = message,
            }.ToString(Formatting.None);
            lock (gate)
            {
                if (!files.TryGetValue(file, out var writer))
                {
                    var stream = new FileStream(System.IO.Path.Combine(Path, file + ".jsonl"), FileMode.Append, FileAccess.Write, FileShare.Read);
                    files[file] = writer = new StreamWriter(stream, Utf8) { NewLine = "\n" };
                }
                writer.WriteLine(line);
            }
        }

        void Flush()
        {
            lock (gate)
                foreach (var writer in files.Values) writer.Flush();
        }

        void WriteSession() => File.WriteAllText(System.IO.Path.Combine(Path, "session.json"), session.ToString(Formatting.Indented) + "\n", Utf8);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1) return;
            unhook();
            flush.Dispose();
            lock (gate)
            {
                foreach (var writer in files.Values) writer.Dispose();
                files.Clear();
                ((JArray)session["runs"]).Last()["stopped"] = Now();
                WriteSession();
            }
        }
    }
}
