using System;
using System.Globalization;
using System.Reactive;
using System.Reactive.Subjects;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Sprig
{
    public enum MessageKind
    {
        Request,
        Reply,
        Error,
        Event,
        Notification,
    }

    /// <summary>What every message has, whatever its kind and payload.</summary>
    public interface IMessage
    {
        MessageKind Kind { get; }

        /// <summary>The operation (request, reply, error) or channel (event, notification).</summary>
        string Name { get; }

        /// <summary>The sender's UTC clock.</summary>
        DateTimeOffset Timestamp { get; }

        /// <summary>Who sent it: a server or client name.</summary>
        string Source { get; }

        object Payload { get; }
    }

    /// <summary>A running server or client that can publish on a channel.</summary>
    public interface IEndpoint
    {
        string Name { get; }
        ProtocolInfo Protocol { get; }
        void Publish(string channel, object payload);

        /// <summary>
        /// Every message sent or received: direction <c>in</c>/<c>out</c>, the message as on the wire. Raised on
        /// transport threads, so handlers must return quickly and must not send through the endpoint;
        /// <c>_alive</c> is not tapped.
        /// </summary>
        event Action<string, JObject> Tap;
    }

    /// <summary>A message as received, before <c>Subscribe</c> gives its payload a type.</summary>
    public sealed class RawMessage : IMessage
    {
        internal RawMessage(JObject body)
        {
            Kind = Wire.ParseKind((string)body["kind"]);
            Name = (string)body["name"] ?? "";
            Timestamp = Wire.ParseTimestamp((string)body["timestamp"]);
            Source = (string)body["source"] ?? "";
            Id = (string)body["id"];
            Seq = (long?)body["seq"] ?? 0;
            Payload = body["payload"] ?? new JObject();
            Body = body;
        }

        /// <summary>The message as it was on the wire.</summary>
        internal JObject Body { get; }

        public MessageKind Kind { get; }
        public string Name { get; }
        public DateTimeOffset Timestamp { get; }
        public string Source { get; }

        /// <summary>Correlation id of a request, reply or error.</summary>
        public string Id { get; }

        /// <summary>Sequence number of an event or notification.</summary>
        public long Seq { get; }

        public JToken Payload { get; }
        object IMessage.Payload => Payload;

        internal RpcServer Server { get; set; }
        internal IServerTransport Transport { get; set; }
        internal object Peer { get; set; }

        /// <summary>Emits once if the server answers this request itself (timeout, server_stopped), so its handler can stop.</summary>
        internal AsyncSubject<Unit> Abandoned { get; } = new AsyncSubject<Unit>();

        internal void Abandon()
        {
            Abandoned.OnNext(Unit.Default);
            Abandoned.OnCompleted();
        }

        internal T PayloadAs<T>() => Payload.ToObject<T>(Wire.Serializer);

        public override string ToString() => $"{Kind} {Name} from {Source} at {Timestamp:O}";
    }

    /// <summary>Gives the runtime the received message behind a typed one.</summary>
    internal interface IRawMessage
    {
        RawMessage Raw { get; }
    }

    /// <summary>A message with a typed payload.</summary>
    public class Message<T> : IMessage, IRawMessage
    {
        internal Message(RawMessage raw, T payload)
        {
            Raw = raw;
            Payload = payload;
        }

        internal RawMessage Raw { get; }
        RawMessage IRawMessage.Raw => Raw;
        public MessageKind Kind => Raw.Kind;
        public string Name => Raw.Name;
        public DateTimeOffset Timestamp => Raw.Timestamp;
        public string Source => Raw.Source;
        public T Payload { get; }
        object IMessage.Payload => Payload;

        public override string ToString() => $"{Name}({Payload}) from {Source} at {Timestamp:O}";
    }

    /// <summary>A channel message: an event from a server, or a notification from a client.</summary>
    public sealed class Event<T> : Message<T>
    {
        internal Event(RawMessage raw) : base(raw, raw.PayloadAs<T>()) { }

        public long Seq => Raw.Seq;
    }

    /// <summary>Lets the runtime answer a request without knowing its types.</summary>
    public interface IRpcCall : IMessage
    {
        string Id { get; }

        /// <summary>True while the request awaits its one response.</summary>
        bool IsOpen { get; }

        bool Reply(object reply);
        bool Fail(string code, string message, object data);
    }

    /// <summary>
    /// One incoming request. Generated code derives one class per operation (e.g. <c>StartCall</c>),
    /// so the operation is known from the type alone.
    /// </summary>
    public abstract class RpcCall<TRequest, TReply> : Message<TRequest>, IRpcCall
    {
        protected RpcCall(RawMessage message) : base(message, message.PayloadAs<TRequest>()) { }

        public string Id => Raw.Id;

        /// <summary>True while the request awaits its one response: false once replied, failed, timed out or stopped.</summary>
        public bool IsOpen => Raw.Server.IsPending(Raw);

        /// <summary>Sends the reply. Returns false if the request was already answered.</summary>
        public bool Reply(TReply reply) => Raw.Server.Reply(Raw, reply);

        bool IRpcCall.Reply(object reply) => Reply((TReply)reply);

        public bool Fail(string code, string message, object data) => Raw.Server.Fail(Raw, code, message, data);
    }

    /// <summary>Names the operation a generated call class belongs to, and the errors it declares.</summary>
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class RpcOperationAttribute : Attribute
    {
        public RpcOperationAttribute(string name, params Type[] errors)
        {
            Name = name;
            Errors = errors ?? Type.EmptyTypes;
        }

        public string Name { get; }
        public Type[] Errors { get; }

        internal static RpcOperationAttribute Of(Type type) => type.GetCustomAttribute<RpcOperationAttribute>();
    }

    /// <summary>Thrown by <c>Raise</c> to return a declared error from inside a <c>Reply</c>.</summary>
    public sealed class RpcFault : Exception
    {
        public RpcFault(object error, string message = null)
            : base(message ?? error.GetType().Name)
        {
            Error = error;
        }

        public object Error { get; }
    }

    /// <summary>What an error reply says: a code (an <see cref="ErrorCode"/> or a declared error's type name), a message, and data.</summary>
    public sealed class ErrorInfo
    {
        public ErrorInfo(string code, string message, JToken data)
        {
            Code = code;
            Message = message;
            Data = data;
        }

        public string Code { get; }
        public string Message { get; }
        public JToken Data { get; }

        /// <summary>The data as a declared error type: <c>reply.Error.As&lt;AlreadyRunning&gt;()</c>.</summary>
        public T As<T>() => Data == null ? default : Data.ToObject<T>(Wire.Serializer);

        public override string ToString() => $"{Code}: {Message}";
    }

    /// <summary>
    /// A reply, as a client receives it. Errors are values, like HTTP responses: an error reply or a timeout is a
    /// Reply with <see cref="Error"/> set and no payload. <see cref="RaiseFromError"/> throws on an error.
    /// </summary>
    public sealed class Reply<T> : Message<T>
    {
        internal Reply(RawMessage raw, T payload, IMessage request, ErrorInfo error)
            : base(raw, payload)
        {
            Request = request;
            Error = error;
        }

        /// <summary>The request this answers, as it was sent (id, timestamp, payload).</summary>
        public IMessage Request { get; }

        /// <summary>Null on success.</summary>
        public ErrorInfo Error { get; }

        public bool Ok => Error == null;

        /// <summary>The payload, or throws <see cref="RpcException"/> if this is an error reply.</summary>
        public T RaiseFromError()
        {
            if (Error != null) throw new RpcException(Name, Error.Code, Error.Message, Error.Data);
            return Payload;
        }

        public override string ToString() => Error == null ? base.ToString() : $"{Name} error {Error} from {Source} at {Timestamp:O}";
    }

    /// <summary>One request sent by a client and what came back: the reply, or an error (reply or timeout).</summary>
    public sealed class Exchange
    {
        internal Exchange(RawMessage request, RawMessage reply, ErrorInfo error)
        {
            Request = request;
            Reply = reply;
            Error = error;
        }

        public RawMessage Request { get; }
        /// <summary>The reply or error reply; for a client-side timeout, an error message the client made.</summary>
        public RawMessage Reply { get; }
        public ErrorInfo Error { get; }
    }

    /// <summary>An error reply, thrown by <c>Reply.RaiseFromError</c> (and <c>RpcClient.Request</c>).</summary>
    public sealed class RpcException : Exception
    {
        public RpcException(string operation, string code, string message, JToken data)
            : base($"{operation}: {code}: {message}")
        {
            Operation = operation;
            Code = code;
            Data = data;
        }

        public string Operation { get; }
        public string Code { get; }
        public new JToken Data { get; }

        public T DataAs<T>() => Data == null ? default : Data.ToObject<T>(Wire.Serializer);
    }

    public static class ErrorCode
    {
        public const string MethodNotFound = "method_not_found";
        public const string InvalidParams = "invalid_params";
        public const string InternalError = "internal_error";
        public const string Timeout = "timeout";
        public const string NoReply = "no_reply";
        /// <summary>The server stopped before answering.</summary>
        public const string ServerStopped = "server_stopped";
    }

    /// <summary>Names of the channels servers and clients manage themselves.</summary>
    public static class ManagedChannels
    {
        public const string Heartbeat = "Heartbeat";
        public const string Lifecycle = "Lifecycle";
        /// <summary>The notification idle clients send every heartbeat period. Internal: never a channel.</summary>
        public const string Alive = "_Alive";
        /// <summary>The operation every server answers with its manifest.</summary>
        public const string Describe = "Describe";
    }

    /// <summary>A client as a server last heard from it.</summary>
    public sealed class ClientInfo
    {
        public ClientInfo(string name, DateTimeOffset lastSeen, bool alive)
        {
            Name = name;
            LastSeen = lastSeen;
            Alive = alive;
        }

        public string Name { get; }
        public DateTimeOffset LastSeen { get; }
        public bool Alive { get; }

        public override string ToString() => $"{Name} ({(Alive ? "alive" : "gone")}, last seen {LastSeen:O})";
    }

    /// <summary>The server's health, sent as a string: "ok", "warning", "error" or "critical".</summary>
    [JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public enum HeartbeatCode
    {
        [System.Runtime.Serialization.EnumMember(Value = "ok")] Ok,
        [System.Runtime.Serialization.EnumMember(Value = "warning")] Warning,
        [System.Runtime.Serialization.EnumMember(Value = "error")] Error,
        [System.Runtime.Serialization.EnumMember(Value = "critical")] Critical,
    }

    /// <summary>No parameters or no result. Built into every protocol.</summary>
    public class Empty
    {
        public override string ToString() => "Empty";
    }

    [JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public enum LifecycleState
    {
        /// <summary>Published by the server when it starts.</summary>
        [System.Runtime.Serialization.EnumMember(Value = "started")] Started,
        /// <summary>Published by the server when it stops.</summary>
        [System.Runtime.Serialization.EnumMember(Value = "stopping")] Stopping,
        /// <summary>Added by a client when the server's heartbeats stop arriving.</summary>
        [System.Runtime.Serialization.EnumMember(Value = "lost")] Lost,
    }

    /// <summary>The lifecycle channel every protocol carries. Servers and clients publish it themselves.</summary>
    public class Lifecycle
    {
        [JsonProperty("State")]
        public LifecycleState State { get; set; }

        /// <summary>Unique per server run; a new value means the server restarted.</summary>
        [JsonProperty("Instance")]
        public string Instance { get; set; } = "";

        /// <summary>How often the server sends a heartbeat, in seconds; 0 for never.</summary>
        [JsonProperty("HeartbeatPeriodS")]
        public double HeartbeatPeriodS { get; set; }

        public override string ToString() => $"Lifecycle {{ State = {State}, Instance = {Instance}, HeartbeatPeriodS = {HeartbeatPeriodS} }}";
    }

    /// <summary>The heartbeat channel every protocol carries. The server re-sends the latest status every period.</summary>
    public class Heartbeat
    {
        [JsonProperty("Code")]
        public HeartbeatCode Code { get; set; }

        [JsonProperty("Message")]
        public string Message { get; set; } = "";

        public override string ToString() => $"Heartbeat {{ Code = {Code}, Message = {Message} }}";
    }

    internal static class Wire
    {
        internal static readonly JsonSerializer Serializer = JsonSerializer.CreateDefault();

        static readonly JsonSerializerSettings ReadSettings = new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None, // keep timestamps and date-like strings as text
        };

        internal static JObject Parse(string text) => JsonConvert.DeserializeObject<JObject>(text, ReadSettings);

        internal static string Kind(MessageKind kind) => kind.ToString().ToLowerInvariant();

        internal static MessageKind ParseKind(string kind)
        {
            switch (kind)
            {
                case "request": return MessageKind.Request;
                case "reply": return MessageKind.Reply;
                case "error": return MessageKind.Error;
                case "event": return MessageKind.Event;
                case "notification": return MessageKind.Notification;
                default: throw new JsonException($"unknown message kind '{kind}'");
            }
        }

        internal static DateTimeOffset ParseTimestamp(string text) =>
            text == null ? DateTimeOffset.MinValue : DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

        internal static JObject Envelope(MessageKind kind, string name, string source, object payload)
        {
            return new JObject
            {
                ["kind"] = Kind(kind),
                ["name"] = name,
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
                ["source"] = source,
                ["payload"] = payload == null ? new JObject() : JToken.FromObject(payload, Serializer),
            };
        }
    }
}
