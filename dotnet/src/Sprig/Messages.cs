using System;
using System.Globalization;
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

        /// <summary>The receiver's clock when it arrived (for messages this process made, when they were made).</summary>
        DateTimeOffset ReceivedAt { get; }

        object Payload { get; }
    }

    /// <summary>A running server or client that can publish on a channel.</summary>
    public interface IEndpoint
    {
        string Name { get; }
        ProtocolInfo Protocol { get; }
        void Publish(string channel, object payload);
    }

    /// <summary>A message as received, before <c>Parse</c> gives its payload a type.</summary>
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
            ReceivedAt = DateTimeOffset.UtcNow;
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
        public DateTimeOffset ReceivedAt { get; }

        internal RpcServer Server { get; set; }
        internal byte[] Identity { get; set; }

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
        public DateTimeOffset ReceivedAt => Raw.ReceivedAt;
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
        internal Exchange(RawMessage request, RawMessage reply, ErrorInfo error, DateTimeOffset receivedAt)
        {
            Request = request;
            Reply = reply;
            Error = error;
            ReceivedAt = receivedAt;
        }

        public RawMessage Request { get; }
        /// <summary>The reply or error reply; for a client-side timeout, an error message the client made.</summary>
        public RawMessage Reply { get; }
        public ErrorInfo Error { get; }
        public DateTimeOffset ReceivedAt { get; }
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
        /// <summary>The request is older than the server's timeout: its caller has stopped waiting.</summary>
        public const string Expired = "expired";
        /// <summary>The server stopped before answering.</summary>
        public const string ServerStopped = "server_stopped";
    }

    /// <summary>Names of the channels servers and clients manage themselves.</summary>
    public static class ManagedChannels
    {
        public const string Heartbeat = "heartbeat";
        public const string Lifecycle = "lifecycle";
        /// <summary>The notification idle clients send every heartbeat period. Internal: never a channel.</summary>
        public const string Alive = "_alive";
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

    public enum HeartbeatCode
    {
        Ok = 0,
        Warning = 1,
        Error = 2,
        Critical = 3,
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
        [JsonProperty("state")]
        public LifecycleState State { get; set; }

        /// <summary>Unique per server run; a new value means the server restarted.</summary>
        [JsonProperty("instance")]
        public string Instance { get; set; } = "";

        /// <summary>How often the server sends a heartbeat, in seconds; 0 for never.</summary>
        [JsonProperty("heartbeat_period_s")]
        public double HeartbeatPeriodS { get; set; }

        public override string ToString() => $"Lifecycle {{ State = {State}, Instance = {Instance}, HeartbeatPeriodS = {HeartbeatPeriodS} }}";
    }

    /// <summary>The heartbeat channel every protocol carries. The server re-sends the latest status every period.</summary>
    public class Heartbeat
    {
        [JsonProperty("code")]
        public HeartbeatCode Code { get; set; }

        [JsonProperty("message")]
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
