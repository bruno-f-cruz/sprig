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
    /// <c>POST /events/{channel}</c>, and one server-sent event stream per channel, reopened whenever it drops.
    /// A request that cannot reach the server is not retried: the client reports <c>timeout</c> at its deadline.
    /// </summary>
    public sealed class HttpClientTransport : IClientTransport
    {
        /// <summary>How long to wait before reopening an event stream that ended or failed, or retrying Describe.</summary>
        public static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);

        static readonly Encoding Utf8 = new UTF8Encoding(false);
        static readonly JsonSerializerSettings ReadSettings = new JsonSerializerSettings { DateParseHandling = DateParseHandling.None };

        readonly HttpClient http;
        readonly CancellationTokenSource closing = new CancellationTokenSource();
        readonly object notifyGate = new object();
        Task notifying = Task.FromResult(true);
        IClientHost host;
        int streaming;

        public HttpClientTransport(string baseUrl)
        {
            BaseUrl = baseUrl.TrimEnd('/');
            // net472 allows two connections per host by default, which the event streams alone would use up.
            var handler = new HttpClientHandler { MaxConnectionsPerServer = int.MaxValue };
            http = new HttpClient(handler) { BaseAddress = new Uri(BaseUrl + "/"), Timeout = System.Threading.Timeout.InfiniteTimeSpan };
#if NETFRAMEWORK
            var servicePoint = ServicePointManager.FindServicePoint(http.BaseAddress);
            servicePoint.UseNagleAlgorithm = false;
            servicePoint.Expect100Continue = false;
#endif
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
            while (!IsClosed && host.IsPending(id))
            {
                using (var request = describe
                    ? new HttpRequestMessage(HttpMethod.Get, "describe")
                    : new HttpRequestMessage(HttpMethod.Post, "rpc/" + Uri.EscapeDataString(name)) { Content = Json(message["payload"]) })
                using (var cancel = Deadline())
                {
                    request.Headers.Add("x-sprig-id", id);
                    request.Headers.Add("x-sprig-source", (string)message["source"]);
                    try
                    {
                        using (var response = await http.SendAsync(request, cancel.Token).ConfigureAwait(false))
                        {
                            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (IsClosed) return;
                            host.OnReply(describe && response.IsSuccessStatusCode ? DescribeReply(id, body) : body);
                            return;
                        }
                    }
                    catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is IOException || e is ObjectDisposedException || e is JsonException)
                    {
                        if (!describe) return;
                    }
                }
                // The client's own Describe has no deadline: keep asking until a server answers, as ZeroMQ waits to connect.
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
                try
                {
                    using (await http.SendAsync(request, cancel.Token).ConfigureAwait(false)) { }
                }
                catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is IOException || e is ObjectDisposedException) { }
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

        async Task Stream(string channel)
        {
            var failing = false;
            while (!IsClosed)
            {
                try
                {
                    await Read(channel).ConfigureAwait(false);
                    failing = false;
                }
                catch (Exception e)
                {
                    if (IsClosed) return;
                    if (!failing) Trace.TraceWarning($"sprig client {BaseUrl}/events/{channel}: {e.Message}; retrying every {ReconnectDelay.TotalSeconds:0.###} s");
                    failing = true;
                }
                try { await Task.Delay(ReconnectDelay, closing.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>Reads one stream until the server ends it, passing each event's data to the host.</summary>
        async Task Read(string channel)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, "events/" + Uri.EscapeDataString(channel)))
            using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, closing.Token).ConfigureAwait(false))
            {
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new HttpRequestException($"the server answered {(int)response.StatusCode} {response.ReasonPhrase}");
                using (closing.Token.Register(response.Dispose))
                using (var reader = new StreamReader(await response.Content.ReadAsStreamAsync().ConfigureAwait(false), Utf8))
                {
                    var data = new StringBuilder();
                    string line;
                    while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        if (line.Length == 0)
                        {
                            if (data.Length > 0 && !IsClosed) host.OnEvent(data.ToString());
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

        public void Dispose()
        {
            if (IsClosed) return;
            closing.Cancel();
            http.Dispose();
        }
    }
}
