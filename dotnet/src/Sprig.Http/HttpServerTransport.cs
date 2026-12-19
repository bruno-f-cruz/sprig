using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Sprig.Http
{
    /// <summary>
    /// Serves spec.md 10.2 with HttpListener: <c>GET /describe</c>, <c>POST /rpc/{operation}</c>,
    /// <c>GET /events/{channel}</c> (server-sent events) and <c>POST /events/{channel}</c>.
    /// Binding anything but localhost needs administrator rights or a URL reservation (netsh http add urlacl).
    /// </summary>
    public sealed class HttpServerTransport : IServerTransport
    {
        static readonly Encoding Utf8 = new UTF8Encoding(false);
        static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        static readonly byte[] Opened = Utf8.GetBytes(":\n\n");
        static readonly JsonSerializerSettings ReadSettings = new JsonSerializerSettings { DateParseHandling = DateParseHandling.None };

        readonly string host;
        readonly int port;
        readonly HashSet<EventStream> streams = new HashSet<EventStream>();
        readonly object gate = new object();
        readonly Dictionary<string, string> bound;
        HttpListener listener;
        IServerHost server;
        int closed;

        public HttpServerTransport(string host, int port)
        {
            this.host = host;
            this.port = port;
            bound = new Dictionary<string, string> { ["http"] = $"http://{host}:{port.ToString(CultureInfo.InvariantCulture)}" };
        }

        public IReadOnlyDictionary<string, string> Bound => bound;

        string Prefix(string name) => $"http://{name}:{port.ToString(CultureInfo.InvariantCulture)}/";

        bool IsLoopback => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1";

        public void Start(IServerHost host)
        {
            server = host;
            if (this.host == "*") listener = Listen(Prefix("+"));
            else if (!IsLoopback) listener = Listen(Prefix(this.host));
            else
            {
                // HTTP.sys answers 400 to a Host header it has no prefix for, so loopback serves both names when allowed.
                try { listener = Listen(Prefix("localhost"), Prefix("127.0.0.1")); }
                catch (InvalidOperationException e) when (e.InnerException is HttpListenerException denied && denied.ErrorCode == 5)
                {
                    Trace.TraceWarning($"sprig server {Prefix("localhost")}: not allowed to listen on {Prefix("127.0.0.1")}, so only http://localhost:{port} is served; clients must use localhost.");
                    listener = Listen(Prefix("localhost"));
                    bound["http"] = $"http://localhost:{port.ToString(CultureInfo.InvariantCulture)}";
                }
            }
            Task.Run(Accept);
        }

        static HttpListener Listen(params string[] prefixes)
        {
            var listener = new HttpListener();
            foreach (var prefix in prefixes) listener.Prefixes.Add(prefix);
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException e)
            {
                listener.Close();
                var prefix = string.Join(", ", prefixes);
                if (e.ErrorCode == 5) throw AccessDenied(prefixes.Last(), e);
                throw new InvalidOperationException($"Cannot listen on {prefix}: {e.Message}. Another server may be using the port.", e);
            }
        }

        internal static InvalidOperationException AccessDenied(string prefix, Exception inner = null) =>
            new InvalidOperationException($"Cannot listen on {prefix}: run as administrator or reserve the URL once with: netsh http add urlacl url={prefix} user=<DOMAIN\\user>", inner);

        async Task Accept()
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync().ConfigureAwait(false); }
                catch (Exception e) when (e is HttpListenerException || e is ObjectDisposedException || e is InvalidOperationException)
                {
                    if (Volatile.Read(ref closed) == 1 || !listener.IsListening) return;
                    Trace.TraceWarning($"sprig server {Bound["http"]}: {e.Message}");
                    await Task.Delay(100).ConfigureAwait(false);
                    continue;
                }
                _ = Task.Run(() => Handle(context));
            }
        }

        async Task Handle(HttpListenerContext context)
        {
            try
            {
                var request = context.Request;
                var segments = request.Url.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
                var method = request.HttpMethod;
                if (segments.Length == 1 && segments[0] == "describe" && method == "GET")
                    server.OnRequest(new Exchange(context, true), Request(ManagedChannels.Describe, request, new JObject()));
                else if (segments.Length == 2 && segments[0] == "rpc" && method == "POST")
                {
                    var payload = await ReadBody(context).ConfigureAwait(false);
                    if (payload != null) server.OnRequest(new Exchange(context, false), Request(segments[1], request, payload));
                }
                else if (segments.Length == 2 && segments[0] == "events" && method == "POST")
                {
                    var payload = await ReadBody(context).ConfigureAwait(false);
                    if (payload == null) return;
                    server.OnRequest(new Exchange(context, false), Notification(segments[1], request, payload));
                    context.Response.StatusCode = 202;
                    context.Response.Close();
                }
                else if (segments.Length == 2 && segments[0] == "events" && method == "GET")
                    OpenStream(segments[1], context);
                else Plain(context.Response, 404, "Not found. Use GET /describe, POST /rpc/{operation}, GET or POST /events/{channel}.");
            }
            catch (Exception e) when (e is HttpListenerException || e is ObjectDisposedException || e is IOException)
            {
                Trace.TraceWarning($"sprig server {Bound["http"]}: dropped a request whose client went away: {e.Message}");
            }
            catch (Exception e)
            {
                Trace.TraceError($"sprig server {Bound["http"]}: {context.Request.HttpMethod} {context.Request.Url.AbsolutePath} failed: {e}");
                try { Plain(context.Response, 500, e.Message); }
                catch (Exception) { } // already answered, or the client went away
            }
        }

        /// <summary>The body as JSON (empty: <c>{}</c>), or null after answering 400.</summary>
        static async Task<JToken> ReadBody(HttpListenerContext context)
        {
            try
            {
                string text;
                using (var reader = new StreamReader(context.Request.InputStream, StrictUtf8)) text = await reader.ReadToEndAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(text)) return new JObject();
                return JsonConvert.DeserializeObject<JToken>(text, ReadSettings);
            }
            catch (Exception e) when (e is JsonException || e is DecoderFallbackException)
            {
                Plain(context.Response, 400, $"The body is not UTF-8 JSON: {e.Message}");
                return null;
            }
        }

        static JObject Envelope(string kind, string name, HttpListenerRequest request, JToken payload) => new JObject
        {
            ["kind"] = kind,
            ["name"] = name,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
            ["source"] = Header(request, "x-sprig-source") ?? "http",
            ["payload"] = payload,
        };

        static string Request(string name, HttpListenerRequest request, JToken payload)
        {
            var message = Envelope("request", name, request, payload);
            message["id"] = Header(request, "x-sprig-id") ?? Guid.NewGuid().ToString("N").Substring(0, 12);
            return message.ToString(Formatting.None);
        }

        static string Notification(string name, HttpListenerRequest request, JToken payload)
        {
            var message = Envelope("notification", name, request, payload);
            message["seq"] = long.TryParse(Header(request, "x-sprig-seq"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq) ? seq : 0;
            return message.ToString(Formatting.None);
        }

        static string Header(HttpListenerRequest request, string name)
        {
            var value = request.Headers[name];
            return string.IsNullOrEmpty(value) ? null : value;
        }

        static void Plain(HttpListenerResponse response, int status, string text)
        {
            response.StatusCode = status;
            response.ContentType = "text/plain; charset=utf-8";
            Write(response, Utf8.GetBytes(text));
        }

        static void Write(HttpListenerResponse response, byte[] body)
        {
            response.ContentLength64 = body.Length;
            response.OutputStream.Write(body, 0, body.Length);
            response.Close();
        }

        /// <summary>One HTTP request awaiting its response; the peer token handed to the server.</summary>
        sealed class Exchange
        {
            public Exchange(HttpListenerContext context, bool describe)
            {
                Context = context;
                Describe = describe;
            }

            public HttpListenerContext Context { get; }
            public bool Describe { get; }
        }

        static int Status(JObject message)
        {
            if ((string)message["kind"] == "reply") return 200;
            switch ((string)message["payload"]?["code"])
            {
                case ErrorCode.MethodNotFound: return 404;
                case ErrorCode.InvalidParams: return 422;
                case ErrorCode.InternalError:
                case ErrorCode.NoReply: return 500;
                case ErrorCode.Timeout: return 504;
                case ErrorCode.ServerStopped: return 503;
                default: return 409;
            }
        }

        public void SendReply(object peer, string json)
        {
            var exchange = (Exchange)peer;
            var message = JsonConvert.DeserializeObject<JObject>(json, ReadSettings);
            var status = Status(message);
            // Describe answers with the manifest alone, as Python's server does.
            var body = exchange.Describe && status == 200 ? message["payload"].ToString(Formatting.None) : json;
            var response = exchange.Context.Response;
            try
            {
                response.StatusCode = status;
                response.ContentType = "application/json";
                Write(response, Utf8.GetBytes(body));
            }
            catch (Exception e) when (e is HttpListenerException || e is ObjectDisposedException || e is IOException || e is InvalidOperationException)
            {
                Trace.TraceWarning($"sprig server {Bound["http"]}: dropped the response to '{message["name"]}' #{message["id"]}: the client went away ({e.Message})");
            }
        }

        public void SendEvent(string channel, string json)
        {
            var frame = Frame(channel, json);
            lock (gate)
            {
                foreach (var stream in streams.Where(s => s.Channel == channel)) stream.Enqueue(frame);
            }
        }

        static byte[] Frame(string channel, string json)
        {
            var seq = (long?)JsonConvert.DeserializeObject<JObject>(json, ReadSettings)["seq"] ?? 0;
            return Utf8.GetBytes($"id: {seq.ToString(CultureInfo.InvariantCulture)}\nevent: {channel}\ndata: {json}\n\n");
        }

        void OpenStream(string channel, HttpListenerContext context)
        {
            var response = context.Response;
            var stream = new EventStream(channel, response, Forget);
            lock (gate)
            {
                if (Volatile.Read(ref closed) == 1)
                {
                    Plain(response, 503, "The server is stopping.");
                    return;
                }
                response.StatusCode = 200;
                response.ContentType = "text/event-stream";
                response.Headers["Cache-Control"] = "no-cache";
                response.SendChunked = true;
                streams.Add(stream);
                // Safe under gate only because RpcServer never calls SendEvent while holding its own lock.
                var retained = server.Retained(channel);
                // HttpListener sends the headers with the first bytes, so without a retained value an SSE comment
                // opens the stream at once, as Python's server does by sending its headers.
                stream.Enqueue(retained != null ? Frame(channel, retained) : Opened);
            }
        }

        void Forget(EventStream stream)
        {
            lock (gate) streams.Remove(stream);
        }

        /// <summary>One SSE response. Frames go out in order on one writer at a time, so publishers never wait on a slow client.</summary>
        sealed class EventStream
        {
            readonly HttpListenerResponse response;
            readonly Action<EventStream> ended;
            readonly Queue<byte[]> queue = new Queue<byte[]>();
            bool writing;
            bool closing;
            readonly TaskCompletionSource<bool> done = new TaskCompletionSource<bool>();

            public EventStream(string channel, HttpListenerResponse response, Action<EventStream> ended)
            {
                Channel = channel;
                this.response = response;
                this.ended = ended;
            }

            public string Channel { get; }

            /// <summary>Completes once the response is closed.</summary>
            public Task Done => done.Task;

            public void Enqueue(byte[] frame)
            {
                lock (queue)
                {
                    if (closing) return;
                    queue.Enqueue(frame);
                    if (writing) return;
                    writing = true;
                }
                Task.Run(Pump);
            }

            /// <summary>Ends the stream after the frames already queued.</summary>
            public void End()
            {
                lock (queue)
                {
                    if (closing) return;
                    closing = true;
                    queue.Enqueue(null);
                    if (writing) return;
                    writing = true;
                }
                Task.Run(Pump);
            }

            async Task Pump()
            {
                while (true)
                {
                    byte[] frame;
                    lock (queue)
                    {
                        if (queue.Count == 0)
                        {
                            writing = false;
                            return;
                        }
                        frame = queue.Dequeue();
                    }
                    if (frame == null)
                    {
                        Close();
                        return;
                    }
                    try
                    {
                        await response.OutputStream.WriteAsync(frame, 0, frame.Length).ConfigureAwait(false);
                        await response.OutputStream.FlushAsync().ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is HttpListenerException || e is ObjectDisposedException || e is IOException || e is InvalidOperationException)
                    {
                        lock (queue)
                        {
                            closing = true;
                            queue.Clear();
                        }
                        Close();
                        return;
                    }
                }
            }

            void Close()
            {
                ended(this);
                try { response.Close(); }
                catch (Exception e) when (e is HttpListenerException || e is ObjectDisposedException || e is IOException || e is InvalidOperationException) { }
                done.TrySetResult(true);
            }
        }

        public void Close(TimeSpan flush, Action farewell)
        {
            try { farewell(); }
            catch (Exception e) { Trace.TraceWarning($"sprig server {Bound["http"]}: could not send the stop messages: {e.Message}"); }
            // Keep serving through the flush: clients read the farewell, and requests that arrive meanwhile are
            // answered server_stopped by the server.
            Thread.Sleep(flush);
            Shutdown(flush);
        }

        void Shutdown(TimeSpan linger)
        {
            if (Interlocked.Exchange(ref closed, 1) == 1) return;
            List<EventStream> open;
            lock (gate) open = streams.ToList();
            foreach (var stream in open) stream.End();
            Task.WaitAll(open.Select(s => s.Done).ToArray(), linger);
            listener?.Close();
        }

        /// <summary>Releases the listener without a farewell (a server that failed to start).</summary>
        public void Dispose() => Shutdown(TimeSpan.Zero);
    }
}
