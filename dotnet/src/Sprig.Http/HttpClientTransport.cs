using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Sprig.Http
{
    /// <summary>
    /// Speaks spec.md 10.2 to a server with HttpClient: requests as <c>POST /rpc/{operation}</c>, notifications as
    /// <c>POST /events/{channel}</c>, and one server-sent event stream per channel, reopened whenever it drops
    /// or the server's heartbeat goes silent. A request that cannot reach the server is not retried: the client
    /// reports <c>timeout</c> at its deadline.
    /// </summary>
    public sealed class HttpClientTransport : IClientTransport
    {
        /// <summary>How long to wait before reopening an event stream that ended or failed, or retrying Describe.</summary>
        public static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);

        static readonly Encoding Utf8 = new UTF8Encoding(false);
        static readonly JsonSerializerSettings ReadSettings = new JsonSerializerSettings { DateParseHandling = DateParseHandling.None };

        readonly CancellationTokenSource closing = new CancellationTokenSource();
        readonly object notifyGate = new object();
        readonly object streamsGate = new object();
        readonly HashSet<string> open = new HashSet<string>(); // under streamsGate
        bool outage; // under streamsGate: a warning went out, and not every stream is open again yet
        Connection connection; // under streamsGate, with streams: both are replaced when the server goes silent
        CancellationTokenSource streams; // a replaced one stays undisposed: streams may still register on its token
        Task notifying = Task.FromResult(true);
        IClientHost host;
        int streaming;
#if NETFRAMEWORK
        // Held so the settings below stay: an idle ServicePoint can be collected and recreated with the defaults.
        readonly ServicePoint servicePoint;
#endif

        public HttpClientTransport(string baseUrl)
        {
            BaseUrl = baseUrl.TrimEnd('/');
            connection = new Connection(NewClient());
            streams = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
#if NETFRAMEWORK
            // net472 sends headers and body in separate packets; with Nagle on, each small POST waits for an ACK.
            servicePoint = ServicePointManager.FindServicePoint(new Uri(BaseUrl));
            servicePoint.UseNagleAlgorithm = false;
#endif
        }

        HttpClient NewClient()
        {
            // net472 allows two connections per host by default, which the event streams alone would use up.
            var handler = new HttpClientHandler { MaxConnectionsPerServer = int.MaxValue };
            var client = new HttpClient(handler) { BaseAddress = new Uri(BaseUrl + "/"), Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.ExpectContinue = false;
            return client;
        }

        /// <summary>
        /// An HttpClient and the requests in flight on it. One replaced when the server went silent is disposed once
        /// its last request ends (with a reply, an error or its deadline), so a slow but live server's replies still arrive.
        /// </summary>
        sealed class Connection
        {
            int requests;
            int retired;

            public Connection(HttpClient client)
            {
                Client = client;
            }

            public HttpClient Client { get; }

            public void Begin() => Interlocked.Increment(ref requests);

            public void End()
            {
                if (Interlocked.Decrement(ref requests) == 0 && Volatile.Read(ref retired) == 1) Client.Dispose();
            }

            public void Retire()
            {
                Interlocked.Exchange(ref retired, 1); // a full fence: the read below cannot move before this write
                if (Volatile.Read(ref requests) == 0) Client.Dispose();
            }
        }

        /// <summary>The current connection, counted as in use until <see cref="Connection.End"/>.</summary>
        Connection Acquire()
        {
            lock (streamsGate)
            {
                connection.Begin();
                return connection;
            }
        }

        /// <summary>The server's address, e.g. <c>http://rig-3:6557</c>.</summary>
        public string BaseUrl { get; }

        bool IsClosed => closing.IsCancellationRequested;

        public void Start(IClientHost host) => this.host = host;

        /// <summary>Any thread; returns at once. After disposal the message is dropped.</summary>
        public void Send(string json, string requestId)
        {
            if (IsClosed) return;
            var message = JsonConvert.DeserializeObject<JObject>(json, ReadSettings);
            if (requestId != null)
            {
                _ = Call(message, requestId);
                return;
            }
            var queuedAt = DateTime.UtcNow;
            // One at a time, so the server reads notifications in the order they were sent.
            lock (notifyGate) notifying = notifying.ContinueWith(_ => Notify(message, queuedAt), TaskScheduler.Default).Unwrap();
        }

        async Task Call(JObject message, string id)
        {
            var name = (string)message["name"];
            var describe = name == ManagedChannels.Describe;
            var warned = false;
            while (!IsClosed && host.IsPending(id))
            {
                string failure;
                using (var request = describe
                    ? new HttpRequestMessage(HttpMethod.Get, "describe")
                    : new HttpRequestMessage(HttpMethod.Post, "rpc/" + Uri.EscapeDataString(name)) { Content = Json(message["payload"]) })
                using (var cancel = Deadline())
                {
                    request.Headers.Add("x-sprig-id", id);
                    request.Headers.Add("x-sprig-source", (string)message["source"]);
                    var used = Acquire();
                    try
                    {
                        using (var response = await used.Client.SendAsync(request, cancel.Token).ConfigureAwait(false))
                        {
                            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (IsClosed) return;
                            if (!describe)
                            {
                                host.OnReply(body);
                                return;
                            }
                            if (response.IsSuccessStatusCode)
                            {
                                host.OnReply(DescribeReply(id, body));
                                return;
                            }
                            failure = $"the server answered {(int)response.StatusCode} {response.ReasonPhrase}";
                        }
                    }
                    catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is IOException || e is ObjectDisposedException || e is JsonException)
                    {
                        if (!describe) return;
                        failure = e.Message;
                    }
                    finally
                    {
                        used.End();
                    }
                }
                // The client's own Describe has no deadline: keep asking until a server answers, as ZeroMQ waits to connect.
                if (!warned && !IsClosed) Trace.TraceWarning($"sprig client {BaseUrl}/describe: {failure}; retrying every {ReconnectDelay.TotalSeconds:0.###} s");
                warned = true;
                try { await Task.Delay(ReconnectDelay, closing.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        static string DescribeReply(string id, string manifest) => new JObject
        {
            ["kind"] = "reply",
            ["name"] = ManagedChannels.Describe,
            ["id"] = id,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
            ["source"] = "http",
            ["payload"] = JsonConvert.DeserializeObject<JToken>(manifest, ReadSettings),
        }.ToString(Formatting.None);

        async Task Notify(JObject message, DateTime queuedAt)
        {
            if (IsClosed || host.Timeout > TimeSpan.Zero && DateTime.UtcNow - queuedAt > host.Timeout) return;
            using (var request = new HttpRequestMessage(HttpMethod.Post, "events/" + Uri.EscapeDataString((string)message["name"])) { Content = Json(message["payload"]) })
            using (var cancel = Deadline())
            {
                request.Headers.Add("x-sprig-source", (string)message["source"]);
                request.Headers.Add("x-sprig-seq", ((long?)message["seq"] ?? 0).ToString(CultureInfo.InvariantCulture));
                var used = Acquire();
                try
                {
                    using (await used.Client.SendAsync(request, cancel.Token).ConfigureAwait(false)) { }
                }
                catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is IOException || e is ObjectDisposedException) { }
                finally
                {
                    used.End();
                }
            }
        }

        static HttpContent Json(JToken payload) =>
            new StringContent((payload ?? new JObject()).ToString(Formatting.None), Utf8, "application/json");

        /// <summary>Cancels at the client's timeout, or when the transport closes.</summary>
        CancellationTokenSource Deadline()
        {
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            if (host.Timeout > TimeSpan.Zero) cancel.CancelAfter(host.Timeout);
            return cancel;
        }

        /// <summary>Opens the event streams once, on the first Describe reply.</summary>
        public void OnDescribed(IReadOnlyDictionary<string, string> bound)
        {
            if (Interlocked.Exchange(ref streaming, 1) == 1) return;
            foreach (var channel in host.EventChannels) _ = Task.Run(() => Stream(channel));
        }

        /// <summary>
        /// A connection whose peer vanished (power loss, a pulled cable) never ends on its own, so a silent heartbeat
        /// ends every stream at once and they reopen on a new client. New requests use it too, avoiding pooled
        /// connections that may be dead; requests in flight finish on the old one, which goes once they have.
        /// </summary>
        public void OnLost()
        {
            CancellationTokenSource silent;
            Connection old;
            lock (streamsGate)
            {
                if (IsClosed) return;
                silent = streams;
                old = connection;
                streams = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
                connection = new Connection(NewClient());
                old.Retire();
            }
            silent.Cancel();
        }

        async Task Stream(string channel)
        {
            while (!IsClosed)
            {
                HttpClient client;
                CancellationToken token;
                lock (streamsGate)
                {
                    client = connection.Client;
                    token = streams.Token;
                }
                try { await Read(client, channel, token).ConfigureAwait(false); }
                catch (Exception e)
                {
                    if (IsClosed) return;
                    Failed(channel, token.IsCancellationRequested ? "the server's heartbeat stopped" : e.Message);
                }
                finally
                {
                    lock (streamsGate) open.Remove(channel);
                }
                try { await Task.Delay(ReconnectDelay, closing.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>Warns once per outage, however many streams it ends: the outage lasts until every stream is open again.</summary>
        void Failed(string channel, string reason)
        {
            bool first;
            lock (streamsGate)
            {
                first = !outage;
                outage = true;
            }
            if (first) Trace.TraceWarning($"sprig client {BaseUrl}: lost the event streams ({channel}: {reason}); retrying every {ReconnectDelay.TotalSeconds:0.###} s");
        }

        /// <summary>Reads one stream until the server ends it, passing each event's data to the host.</summary>
        async Task Read(HttpClient client, string channel, CancellationToken token)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, "events/" + Uri.EscapeDataString(channel)))
            using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new HttpRequestException($"the server answered {(int)response.StatusCode} {response.ReasonPhrase}");
                lock (streamsGate)
                {
                    open.Add(channel);
                    if (open.Count == host.EventChannels.Count) outage = false;
                }
                using (token.Register(response.Dispose))
                using (var reader = new StreamReader(await response.Content.ReadAsStreamAsync().ConfigureAwait(false), Utf8))
                {
                    var data = new StringBuilder();
                    string line;
#if NETFRAMEWORK
                    while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
#else
                    // Disposing an unfinished response first drains it for up to 2 s, so cancel the read itself.
                    while ((line = await reader.ReadLineAsync(token).ConfigureAwait(false)) != null)
#endif
                    {
                        if (line.Length == 0)
                        {
                            if (data.Length > 0) Deliver(channel, data.ToString());
                            data.Clear();
                        }
                        else if (line.StartsWith("data:", StringComparison.Ordinal))
                        {
                            var value = line.Substring(5);
                            if (data.Length > 0) data.Append('\n');
                            data.Append(value.StartsWith(" ", StringComparison.Ordinal) ? value.Substring(1) : value);
                        }
                    }
                }
            }
        }

        /// <summary>A subscriber that throws must not end the stream.</summary>
        void Deliver(string channel, string json)
        {
            if (IsClosed) return;
            try { host.OnEvent(json); }
            catch (Exception e) { Trace.TraceError($"sprig client {BaseUrl}/events/{channel}: a subscriber failed: {e}"); }
        }

        public void Dispose()
        {
            if (IsClosed) return;
            closing.Cancel();
            lock (streamsGate) connection.Client.Dispose();
        }
    }
}
