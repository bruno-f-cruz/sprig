using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Sprig;

namespace Bonsai.Sprig.Design
{
    /// <summary>
    /// Keeps the most recent monitor entries for display, pairs replies and errors with their requests, and filters
    /// what is shown.
    /// </summary>
    /// <remarks>
    /// <see cref="Add"/> may be called from any thread. Filters, <see cref="Paused"/> and <see cref="Visible"/>
    /// belong to the UI thread.
    /// </remarks>
    public sealed class MonitorLog
    {
        public const int DefaultCapacity = 1000;

        /// <summary>The most payload characters drawn in a table cell.</summary>
        public const int MaxCellLength = 300;

        /// <summary>One entry kept by the log.</summary>
        public sealed class Row
        {
            string detail;
            string payload;
            string cell;

            internal Row(long number, MonitorEntry entry)
            {
                Number = number;
                Entry = entry;
            }

            /// <summary>The position of the entry in arrival order, starting at 1.</summary>
            public long Number { get; }

            public MonitorEntry Entry { get; }

            internal TimeSpan? Latency { get; set; }

            /// <summary>The message as indented JSON; the text as received when it is not valid JSON.</summary>
            public string Detail => detail ??= FormatDetail(Entry.Json);

            /// <summary>
            /// The payload as one-line JSON; for an error with a text code and message, those two. Empty when there is
            /// no payload or it is an empty object; the text as received when it is not a JSON object. Never throws.
            /// </summary>
            public string Payload => payload ??= FormatPayload(Entry.Kind, Entry.Json);

            /// <summary>
            /// <see cref="Payload"/> cut to <see cref="MaxCellLength"/> characters, with "..." when cut. Computed once.
            /// </summary>
            public string Cell => cell ??= Payload.Length > MaxCellLength ? Payload.Substring(0, MaxCellLength) + "..." : Payload;

            /// <summary>Whether <see cref="Cell"/> is shorter than <see cref="Payload"/>.</summary>
            public bool IsCut => Payload.Length > MaxCellLength;

            internal static string FormatDetail(string json)
            {
                try
                {
                    var message = Parse(json);
                    return message != null ? message.ToString(Formatting.Indented) : json ?? "";
                }
                catch (Exception) { return json ?? ""; }
            }

            internal static string FormatPayload(MessageKind kind, string json)
            {
                try
                {
                    var message = Parse(json) as JObject;
                    if (message == null) return json ?? "";
                    var value = message["payload"];
                    if (value == null || value.Type == JTokenType.Null) return "";
                    if (value is JObject fields)
                    {
                        if (fields.Count == 0) return "";
                        if (kind == MessageKind.Error
                            && fields["code"]?.Type == JTokenType.String && fields["message"]?.Type == JTokenType.String)
                        {
                            return $"{(string)fields["code"]}: {(string)fields["message"]}";
                        }
                    }
                    return value.ToString(Formatting.None);
                }
                catch (Exception) { return json ?? ""; }
            }

            static JToken Parse(string json)
            {
                if (json == null) return null;
                try
                {
                    using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
                    {
                        return JToken.ReadFrom(reader);
                    }
                }
                catch (JsonException) { return null; }
            }
        }

        readonly object gate = new object();
        readonly Dictionary<string, Row> requests = new Dictionary<string, Row>(StringComparer.Ordinal);
        readonly SortedSet<string> names = new SortedSet<string>(StringComparer.Ordinal);
        Row[] buffer;
        int start;
        int count;
        long total;
        long version;
        Row[] frozen;
        string textFilter = "";
        IReadOnlyList<Row> cache;
        Row[] cacheFrozen;
        long cacheVersion;
        string cacheText;
        readonly HashSet<MessageKind> cacheKinds = new HashSet<MessageKind>();
        readonly HashSet<string> cacheNames = new HashSet<string>(StringComparer.Ordinal);

        public MonitorLog(int capacity = DefaultCapacity)
        {
            buffer = new Row[Math.Max(1, capacity)];
        }

        /// <summary>The number of entries kept. Shrinking drops the oldest.</summary>
        public int Capacity
        {
            get { lock (gate) return buffer.Length; }
            set
            {
                lock (gate)
                {
                    value = Math.Max(1, value);
                    if (value == buffer.Length) return;
                    var kept = Copy(Math.Min(count, value));
                    for (int i = 0; i < count - kept.Length; i++) Forget(buffer[(start + i) % buffer.Length]);
                    buffer = new Row[value];
                    Array.Copy(kept, buffer, kept.Length);
                    start = 0;
                    count = kept.Length;
                    version++;
                }
            }
        }

        /// <summary>The number of entries received since creation or the last clear, including those dropped.</summary>
        public long TotalCount
        {
            get { lock (gate) return total; }
        }

        /// <summary>Freezes <see cref="Visible"/> at the entries kept now. Entries are still recorded.</summary>
        public bool Paused
        {
            get => frozen != null;
            set
            {
                if (value == Paused) return;
                if (value) lock (gate) frozen = Copy(count);
                else frozen = null;
            }
        }

        /// <summary>Shows only entries whose name or JSON contains this text, ignoring case.</summary>
        public string TextFilter
        {
            get => textFilter;
            set => textFilter = value ?? "";
        }

        public HashSet<MessageKind> HiddenKinds { get; } = new HashSet<MessageKind>();

        public HashSet<string> HiddenNames { get; } = new HashSet<string>(StringComparer.Ordinal);

        public void Add(MonitorEntry entry)
        {
            if (entry == null) return;
            lock (gate)
            {
                var row = new Row(++total, entry);
                names.Add(entry.Name);
                Pair(row);
                if (count == buffer.Length)
                {
                    Forget(buffer[start]);
                    start = (start + 1) % buffer.Length;
                    count--;
                }
                buffer[(start + count) % buffer.Length] = row;
                count++;
                version++;
            }
        }

        public void Clear()
        {
            lock (gate)
            {
                Array.Clear(buffer, 0, buffer.Length);
                start = 0;
                count = 0;
                total = 0;
                requests.Clear();
                names.Clear();
                version++;
                if (frozen != null) frozen = new Row[0];
            }
        }

        /// <summary>
        /// The kept entries that pass the filters, oldest first; while paused, those kept when paused. The same list
        /// is returned until an entry arrives, the log is cleared or resized, or a filter or <see cref="Paused"/> changes.
        /// </summary>
        public IReadOnlyList<Row> Visible()
        {
            var paused = frozen;
            var text = textFilter;
            long current;
            lock (gate) current = version;
            if (cache != null && ReferenceEquals(paused, cacheFrozen) && (paused != null || current == cacheVersion)
                && text == cacheText && HiddenKinds.SetEquals(cacheKinds) && HiddenNames.SetEquals(cacheNames))
            {
                return cache;
            }

            var rows = paused;
            if (rows == null)
            {
                lock (gate)
                {
                    current = version;
                    rows = Copy(count);
                }
            }
            cache = text.Length == 0 && HiddenKinds.Count == 0 && HiddenNames.Count == 0
                ? rows
                : rows.Where(row => Matches(row.Entry, text)).ToList();
            cacheFrozen = paused;
            cacheVersion = current;
            cacheText = text;
            cacheKinds.Clear();
            cacheKinds.UnionWith(HiddenKinds);
            cacheNames.Clear();
            cacheNames.UnionWith(HiddenNames);
            return cache;
        }

        /// <summary>The names seen since creation or the last clear, sorted.</summary>
        public IReadOnlyList<string> Names()
        {
            lock (gate) return names.ToList();
        }

        /// <summary>
        /// For a request and for the reply or error with its id, the time between the two; null until the answer
        /// arrives, and for events and notifications.
        /// </summary>
        public TimeSpan? Latency(Row row)
        {
            lock (gate) return row.Latency;
        }

        bool Matches(MonitorEntry entry, string text)
        {
            if (HiddenKinds.Contains(entry.Kind) || HiddenNames.Contains(entry.Name)) return false;
            return text.Length == 0
                || entry.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0
                || entry.Json.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void Pair(Row row)
        {
            var entry = row.Entry;
            if (entry.Id == null) return;
            if (entry.Kind == MessageKind.Request)
            {
                requests[entry.Id] = row;
            }
            else if ((entry.Kind == MessageKind.Reply || entry.Kind == MessageKind.Error)
                     && requests.TryGetValue(entry.Id, out var request))
            {
                requests.Remove(entry.Id);
                row.Latency = request.Latency = entry.ArrivedAt - request.Entry.ArrivedAt;
            }
        }

        void Forget(Row row)
        {
            var id = row.Entry.Id;
            if (id != null && requests.TryGetValue(id, out var request) && ReferenceEquals(request, row)) requests.Remove(id);
        }

        Row[] Copy(int length)
        {
            var result = new Row[length];
            var first = start + (count - length);
            for (int i = 0; i < length; i++) result[i] = buffer[(first + i) % buffer.Length];
            return result;
        }
    }
}
