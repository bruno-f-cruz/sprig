using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reflection;
using Bonsai;
using Bonsai.Expressions;
using Sprig;

namespace Bonsai.Sprig
{
    static class Generic
    {
        internal static Type ElementType(Expression source) => source.Type.GetGenericArguments()[0];

        internal static MethodInfo Method(Type type, string name) =>
            type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        internal static Type[] CallTypes(Type call)
        {
            for (var t = call; t != null; t = t.BaseType)
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(RpcCall<,>)) return t.GetGenericArguments();
            return null;
        }

        /// <summary>What a type is, for error messages: "a fip server", "a number", ...</summary>
        internal static string Describe(Type type)
        {
            if (typeof(RpcServer).IsAssignableFrom(type)) return $"a server ({type.Name})";
            if (typeof(RpcClient).IsAssignableFrom(type)) return $"a client ({type.Name})";
            return type.Name;
        }

        /// <summary>
        /// Splits two inputs into the values (first) and the endpoint (last). The endpoint is always the last input.
        /// </summary>
        internal static void SplitEndpoint(string op, Expression[] inputs, Func<Type, bool> isEndpoint, string endpointName, string valuesName,
                                           out Expression values, out Expression endpoint)
        {
            var usage = $"{op} takes {valuesName} as its first input and {endpointName} as its last.";
            if (inputs.Length != 2) throw new InvalidOperationException(usage);
            var first = isEndpoint(ElementType(inputs[0]));
            var last = isEndpoint(ElementType(inputs[1]));
            if (first && !last)
                throw new InvalidOperationException($"{usage} The inputs are reversed: connect {endpointName} last.");
            if (!last || first) throw new InvalidOperationException(usage);
            values = inputs[0];
            endpoint = inputs[1];
        }
    }

    /// <summary>Lists a protocol's operations and channels, plus an empty entry, in the property grid.</summary>
    public abstract class MessageNameConverter : StringConverter
    {
        protected abstract ProtocolInfo Protocol { get; }

        public override bool GetStandardValuesSupported(ITypeDescriptorContext context) => true;

        public override bool GetStandardValuesExclusive(ITypeDescriptorContext context) => false;

        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext context) =>
            new StandardValuesCollection(new[] { "" }.Concat(Protocol.Members).ToArray());
    }

    /// <summary>
    /// Subscribes to a server or client. With <c>Type</c> empty, emits every message as <see cref="IMessage"/>.
    /// With an operation, claims it on the server and emits its requests as the call class (e.g. <c>StartCall</c>).
    /// With a channel, emits its messages as <c>Event&lt;T&gt;</c>.
    /// </summary>
    [WorkflowElementCategory(ElementCategory.Combinator)]
    [WorkflowElementIcon(typeof(Reply), "Bonsai.Sprig")]
    public abstract class SubscribeBuilder : SingleArgumentExpressionBuilder
    {
        protected abstract ProtocolInfo Protocol { get; }
        protected abstract string Selected { get; }

        public override Expression Build(IEnumerable<Expression> arguments)
        {
            var source = arguments.First();
            var input = Generic.ElementType(source);
            var isServer = Protocol.Server.IsAssignableFrom(input);
            var isClient = Protocol.Client.IsAssignableFrom(input);
            if (!isServer && !isClient)
                throw new InvalidOperationException(
                    $"Subscribe takes a {Protocol.Name} server or client (from Create{Protocol.Server.Name} or Create{Protocol.Client.Name}), not {Generic.Describe(input)}.");

            var selected = Selected;
            if (string.IsNullOrEmpty(selected))
                return Call(isServer ? nameof(ParseOps.ServerMessages) : nameof(ParseOps.ClientMessages), new[] { input }, source);

            var op = Protocol.Operation(selected);
            if (op != null)
            {
                if (isClient)
                    throw new InvalidOperationException($"A client does not receive '{op.Member}' requests; it sends them with Request.");
                return Call(nameof(ParseOps.Calls), new[] { input, op.Call }, source, Expression.Constant(op.Name));
            }

            var ch = Protocol.Channel(selected) ?? throw new InvalidOperationException(
                $"{Protocol.Name} has no '{selected}'. Choose one of: {string.Join(", ", Protocol.Members)}, or leave it empty for every message.");
            if (isServer && ch.ServerToClient)
                throw new InvalidOperationException($"'{ch.Member}' goes from server to client: the server sends it with Publish and cannot parse it.");
            if (isClient && !ch.ServerToClient)
                throw new InvalidOperationException($"'{ch.Member}' goes from client to server: the client sends it with Publish and cannot parse it.");
            return Call(isServer ? nameof(ParseOps.Notifications) : nameof(ParseOps.Events), new[] { input, ch.Payload }, source, Expression.Constant(ch.Name));
        }

        static Expression Call(string method, Type[] types, params Expression[] args) =>
            Expression.Call(Generic.Method(typeof(ParseOps), method).MakeGenericMethod(types), args);
    }

    /// <summary>
    /// Answers requests from <c>Subscribe</c>. Two inputs: the requests, then (last) the server they came from.
    /// The workflow inside runs once per request, with the request as its first input (the server is the second),
    /// and its first output is the reply. Requests are handled concurrently: a new one starts while earlier ones
    /// are still running. With <see cref="Sequential"/>, they run one at a time in arrival order instead; the server
    /// timeout still counts from arrival, and a queued request already answered (timeout, server_stopped) is skipped.
    /// Either way, a request the server answers itself (timeout, server_stopped) has its workflow cancelled, so a
    /// stuck workflow does not hold a sequential Reply.
    /// The operation comes from the request type; the inside must output its reply type.
    /// Exceptions become error replies (declared errors via <see cref="Raise"/>) and do not stop the Reply.
    /// </summary>
    [WorkflowElementCategory(ElementCategory.Combinator)]
    [Description("Answers parsed requests (two inputs: requests, server) with the workflow inside, concurrently unless Sequential.")]
    public class Reply : WorkflowExpressionBuilder
    {
        static readonly MethodInfo ReturnMethod = typeof(Observable).GetMethods()
            .First(m => m.Name == nameof(Observable.Return) && m.GetParameters().Length == 1);

        /// <summary>
        /// Every live Reply, for the copy constructor. Bonsai copies a nested node keeping only its inner workflow (when
        /// it runs, edits or saves one); the copy finds its source by the inner nodes they share and takes its settings.
        /// </summary>
        static readonly List<WeakReference<Reply>> Live = new List<WeakReference<Reply>>();
        static long clock;

        long stamp;
        bool sequential;

        public Reply() : base(new ExpressionBuilderGraph())
        {
            Track();
        }

        /// <summary>
        /// Used by Bonsai when it copies the node. The settings come from the Reply with the same inner nodes that was
        /// created or changed last; with none (another nested node turned into a Reply), they are the defaults.
        /// Known misses: a Reply with an empty inner workflow has no nodes to match, so its copy takes the defaults; and
        /// turning a Reply into another nested node and back brings back the old Reply's settings while that Reply is
        /// still alive (for example on the undo stack).
        /// </summary>
        public Reply(ExpressionBuilderGraph workflow) : base(workflow)
        {
            sequential = Source(workflow)?.sequential ?? false;
            Track();
        }

        [DefaultValue(false)]
        [Description("Run one request at a time; a request that timed out is cancelled so the next can start.")]
        public bool Sequential
        {
            get => sequential;
            set
            {
                sequential = value;
                lock (Live) stamp = ++clock;
            }
        }

        void Track()
        {
            lock (Live)
            {
                stamp = ++clock;
                Live.RemoveAll(r => !r.TryGetTarget(out _));
                Live.Add(new WeakReference<Reply>(this));
            }
        }

        static Reply Source(ExpressionBuilderGraph workflow)
        {
            var inner = new HashSet<ExpressionBuilder>(workflow.Select(n => Unwrap(n.Value)));
            lock (Live)
            {
                return Live.Select(r => r.TryGetTarget(out var reply) ? reply : null)
                    .Where(r => r != null && r.Workflow.Any(n => inner.Contains(Unwrap(n.Value))))
                    .OrderByDescending(r => r.stamp)
                    .FirstOrDefault();
            }
        }

        public override Bonsai.Range<int> ArgumentRange => Bonsai.Range.Create(2, 2);

        public override Expression Build(IEnumerable<Expression> arguments)
        {
            Generic.SplitEndpoint("Reply", arguments.ToArray(), t => typeof(RpcServer).IsAssignableFrom(t),
                                  "the server the requests came from", "the requests (from Subscribe with Type set to an operation)",
                                  out var source, out var server);
            var input = Generic.ElementType(source);
            var types = Generic.CallTypes(input);
            var operation = RpcOperationAttribute.Of(input);
            if (types == null || operation == null)
                throw new InvalidOperationException($"Reply takes requests from Subscribe (Type set to an operation), not {Generic.Describe(input)}.");

            var reply = types[1];
            var parameter = Expression.Parameter(input);
            var workflowInput = Expression.Call(ReturnMethod.MakeGenericMethod(input), parameter);
            // BuildWorkflow puts workflowInput in the inside's first input and passes the server through as the second.
            return BuildWorkflow(new[] { source, server }, workflowInput, body =>
            {
                var output = Generic.ElementType(body);
                if (output != reply)
                    throw new InvalidOperationException($"The workflow inside Reply for '{operation.Name}' must output {reply.Name}, but it outputs {output.Name}.");
                var handler = Expression.Lambda(body, parameter);
                return Expression.Call(Generic.Method(typeof(ReplyOps), nameof(ReplyOps.Process)).MakeGenericMethod(Generic.ElementType(server), input, reply),
                                       server, source, handler, Expression.Constant(operation), Expression.Constant(Sequential));
            });
        }
    }

    /// <summary>
    /// Sends requests through a client and emits the replies. Two inputs: the requests, then (last) the client.
    /// Requests run concurrently; replies come out as they arrive. Error replies are raised as <see cref="RpcException"/>.
    /// </summary>
    [WorkflowElementCategory(ElementCategory.Combinator)]
    [WorkflowElementIcon(typeof(Reply), "Bonsai.Sprig")]
    public abstract class RequestBuilder : ExpressionBuilder
    {
        protected abstract ProtocolInfo Protocol { get; }
        protected abstract string Selected { get; }

        public override Bonsai.Range<int> ArgumentRange => Bonsai.Range.Create(2, 2);

        public override Expression Build(IEnumerable<Expression> arguments)
        {
            Generic.SplitEndpoint("Request", arguments.ToArray(), t => Protocol.Client.IsAssignableFrom(t),
                                  $"a {Protocol.Name} client (from Create{Protocol.Client.Name})", "the requests to send",
                                  out var requests, out var client);
            var input = Generic.ElementType(requests);
            var matches = Protocol.Operations.Where(o => o.Request == input).ToArray();
            var selected = Selected == null ? null : Protocol.Operation(Selected);
            OperationInfo op;
            if (selected != null)
            {
                op = selected.Request == input ? selected
                    : throw new InvalidOperationException($"'{selected.Member}' takes {selected.Request.Name}, but the input is {Generic.Describe(input)}.");
            }
            else if (matches.Length == 1) op = matches[0];
            else if (matches.Length == 0)
                throw new InvalidOperationException($"No operation of {Protocol.Name} takes {Generic.Describe(input)}.");
            else
                throw new InvalidOperationException($"Several operations take {input.Name} ({string.Join(", ", matches.Select(m => m.Member))}). Set Operation.");

            return Expression.Call(Generic.Method(typeof(RequestOps), nameof(RequestOps.Process)).MakeGenericMethod(Generic.ElementType(client), op.Request, op.Reply),
                                   client, requests, Expression.Constant(op.Name));
        }
    }

    /// <summary>
    /// Publishes values on a channel. Two inputs: the values, then (last) the server or client. The values must be the
    /// channel's payload type, and the channel must go in the endpoint's direction.
    /// </summary>
    [WorkflowElementCategory(ElementCategory.Sink)]
    [WorkflowElementIcon(typeof(Reply), "Bonsai.Sprig")]
    public abstract class PublishBuilder : ExpressionBuilder
    {
        protected abstract ProtocolInfo Protocol { get; }
        protected abstract string Selected { get; }

        public override Bonsai.Range<int> ArgumentRange => Bonsai.Range.Create(2, 2);

        public override Expression Build(IEnumerable<Expression> arguments)
        {
            Generic.SplitEndpoint("Publish", arguments.ToArray(), t => Protocol.Server.IsAssignableFrom(t) || Protocol.Client.IsAssignableFrom(t),
                                  $"a {Protocol.Name} server or client", "the values to send",
                                  out var values, out var endpoint);
            var ch = Protocol.Channel(Selected) ?? throw new InvalidOperationException($"{Protocol.Name} has no channel '{Selected}'.");
            if (ch.Name == ManagedChannels.Lifecycle)
                throw new InvalidOperationException("'Lifecycle' is published by the server automatically.");
            var isServer = Protocol.Server.IsAssignableFrom(Generic.ElementType(endpoint));
            if (isServer != ch.ServerToClient)
                throw new InvalidOperationException(isServer
                    ? $"'{ch.Member}' goes from client to server; a server cannot publish it."
                    : $"'{ch.Member}' goes from server to client; a client cannot publish it.");
            var input = Generic.ElementType(values);
            if (!ch.Payload.IsAssignableFrom(input))
                throw new InvalidOperationException($"'{ch.Member}' carries {ch.Payload.Name}, but the input is {Generic.Describe(input)}.");
            return Expression.Call(Generic.Method(typeof(PublishOps), nameof(PublishOps.Process)).MakeGenericMethod(Generic.ElementType(endpoint), input),
                                   endpoint, values, Expression.Constant(ch.Name));
        }
    }

    /// <summary>
    /// After a Request: emits each reply's payload, and fails with <see cref="RpcException"/> on an error reply
    /// (like raise_for_status). Without it, error replies are values (<c>Reply.Error</c>) and the workflow goes on.
    /// </summary>
    [Combinator]
    [Description("After a Request: emits the payload, or raises the error reply as an exception.")]
    [WorkflowElementCategory(ElementCategory.Combinator)]
    public class RaiseFromError
    {
        public IObservable<T> Process<T>(IObservable<Reply<T>> source)
        {
            return source.Select(reply => reply.RaiseFromError());
        }
    }

    /// <summary>
    /// Records a server or client: everything it sends and receives, with the spec, into <c>Path/Folder</c> (Folder
    /// defaults to the protocol name). The layout is the Python recorder's; read it with <c>sprig.open_recording</c>.
    /// With an endpoint alone it records into <c>Path/Folder</c>. With a (endpoint, folder) tuple, which a workflow
    /// can build once it learns the session folder at run time, the tuple's folder replaces <c>Path</c> (which is
    /// ignored), and each new tuple closes the previous recording before starting the next.
    /// </summary>
    [Description("Records everything a server or client sends and receives, with its spec, as JSON lines.")]
    [WorkflowElementCategory(ElementCategory.Sink)]
    public class Record : Sink<IEndpoint>
    {
        [Description("The folder recordings go in.")]
        [Editor("Bonsai.Design.FolderNameEditor, Bonsai.Design", DesignTypes.UITypeEditor)]
        public string Path { get; set; }

        [Description("The recording's folder inside Path. Empty: the protocol name.")]
        public string Folder { get; set; }

        [Description("Add to an existing recording folder instead of refusing it.")]
        public bool Append { get; set; }

        public override IObservable<IEndpoint> Process(IObservable<IEndpoint> source)
        {
            return source.SelectMany(endpoint => Observable.Using(
                () => Start(endpoint),
                recorder => Observable.Return(endpoint).Concat(Observable.Never<IEndpoint>())));
        }

        public IObservable<Tuple<TEndpoint, string>> Process<TEndpoint>(IObservable<Tuple<TEndpoint, string>> source) where TEndpoint : IEndpoint
        {
            return source.Select(input => Observable.Using(
                () => Start(input.Item1, input.Item2),
                recorder => Observable.Return(input).Concat(Observable.Never<Tuple<TEndpoint, string>>()))).Switch();
        }

        Recorder Start(IEndpoint endpoint) => Start(endpoint, string.IsNullOrEmpty(Path) ? "." : Path);

        Recorder Start(IEndpoint endpoint, string root)
        {
            if (endpoint is RpcServer server) return Recorder.Attach(server, root, Folder, Append);
            if (endpoint is RpcClient client) return Recorder.Attach(client, root, Folder, Append);
            throw new InvalidOperationException($"Record takes a server or client, not {endpoint.GetType().Name}.");
        }
    }

    /// <summary>Inside a Reply: sends the input value back as the operation's declared error.</summary>
    [Description("Inside a Reply: sends the input value back as the operation's declared error.")]
    [WorkflowElementCategory(ElementCategory.Sink)]
    public class Raise : Combinator
    {
        public override IObservable<TSource> Process<TSource>(IObservable<TSource> source)
        {
            return source.Select<TSource, TSource>(error => throw new RpcFault(error));
        }
    }

    static class ParseOps
    {
        internal static IObservable<IMessage> ServerMessages<TServer>(IObservable<TServer> source) where TServer : RpcServer =>
            EndpointOps.Once(source).SelectMany(server => server.Messages);

        internal static IObservable<IMessage> ClientMessages<TClient>(IObservable<TClient> source) where TClient : RpcClient =>
            EndpointOps.Once(source).SelectMany(client => client.Events(null));

        internal static IObservable<TCall> Calls<TServer, TCall>(IObservable<TServer> source, string operation) where TServer : RpcServer
        {
            return EndpointOps.Once(source).SelectMany(server => Observable.Create<TCall>(observer =>
            {
                // Listen first, then claim: the server forwards requests as soon as the operation is claimed.
                var subscription = server.Messages.OfType<RawMessage>()
                    .Where(m => m.Kind == MessageKind.Request && m.Name == operation)
                    .Select(m =>
                    {
                        try { return (TCall)Activator.CreateInstance(typeof(TCall), m); }
                        catch (TargetInvocationException e)
                        {
                            m.Server.Fail(m, ErrorCode.InvalidParams, e.InnerException?.Message ?? e.Message, null);
                            return default;
                        }
                    })
                    .Where(call => call != null)
                    .Subscribe(observer);
                try
                {
                    return new CompositeDisposable(subscription, server.Claim(operation));
                }
                catch (Exception e)
                {
                    subscription.Dispose();
                    observer.OnError(e);
                    return Disposable.Empty;
                }
            }));
        }

        internal static IObservable<Event<T>> Notifications<TServer, T>(IObservable<TServer> source, string channel) where TServer : RpcServer =>
            EndpointOps.Once(source).SelectMany(server => server.Messages.OfType<RawMessage>()
                .Where(m => m.Kind == MessageKind.Notification && m.Name == channel)
                .Select(m => new Event<T>(m)));

        internal static IObservable<Event<T>> Events<TClient, T>(IObservable<TClient> source, string channel) where TClient : RpcClient =>
            EndpointOps.Once(source).SelectMany(client => client.Events(channel).Select(m => new Event<T>(m)));
    }

    static class ReplyOps
    {
        internal static IObservable<TReply> Process<TServer, TCall, TReply>(IObservable<TServer> servers, IObservable<TCall> source, Func<TCall, IObservable<TReply>> handler, RpcOperationAttribute operation, bool sequential)
            where TServer : RpcServer
            where TCall : IRpcCall
        {
            // Each request gets its own run of the inside, started as soon as it arrives, or once the previous one
            // completed if sequential; Handle completes after its one response.
            return EndpointOps.WithEndpoint(servers, source, (server, call) =>
            {
                var from = ((IRawMessage)call).Raw.Server;
                // IsOpen races with the timeout: a request that times out just after the check runs anyway, and the
                // server drops its reply. Harmless; the check only spares the handler requests answered while queued.
                if (ReferenceEquals(from, server))
                    return sequential && !call.IsOpen ? Observable.Empty<TReply>() : Handle(call, handler, operation);
                var message = $"Reply got a '{operation.Name}' request from server '{from.Name}', but its server input is '{server.Name}'. Wire the Reply to the server its Subscribe reads from.";
                call.Fail(ErrorCode.InternalError, message, null);
                return Observable.Throw<TReply>(new InvalidOperationException(message));
            }, sequential);
        }

        static IObservable<TReply> Handle<TCall, TReply>(TCall call, Func<TCall, IObservable<TReply>> handler, RpcOperationAttribute operation)
            where TCall : IRpcCall
        {
            return Observable.Create<TReply>(observer =>
            {
                var answered = false;
                var handling = Observable.Defer(() => handler(call))
                    .SubscribeOn(TaskPoolScheduler.Default) // keep handlers off the socket thread and off each other
                    .Take(1)
                    .Subscribe(
                        reply =>
                        {
                            answered = true;
                            if (Send(observer, () => call.Reply(reply))) observer.OnNext(reply);
                        },
                        error =>
                        {
                            if (Send(observer, () => SendError(call, error, operation))) observer.OnCompleted();
                        },
                        () =>
                        {
                            if (answered || Send(observer, () => call.Fail(ErrorCode.NoReply, "the handler finished without a reply", null)))
                                observer.OnCompleted();
                        });
                // Answered by the server (timeout, server_stopped): cancel the handler, so a sequential Reply moves on.
                var abandoned = ((IRawMessage)call).Raw.Abandoned.Subscribe(_ =>
                {
                    handling.Dispose();
                    observer.OnCompleted();
                });
                return new CompositeDisposable(handling, abandoned);
            });
        }

        /// <summary>Answers through the call's server; if that server is disposed, fails the Reply instead of the thread.</summary>
        static bool Send<TReply>(IObserver<TReply> observer, Action send)
        {
            try
            {
                send();
                return true;
            }
            catch (ObjectDisposedException e)
            {
                observer.OnError(e);
                return false;
            }
        }

        static void SendError(IRpcCall call, Exception error, RpcOperationAttribute operation)
        {
            for (var e = error; e != null; e = e.InnerException)
            {
                if (e is RpcFault fault)
                {
                    var type = fault.Error.GetType();
                    if (operation.Errors.Contains(type)) call.Fail(type.Name, fault.Message, fault.Error);
                    else call.Fail(ErrorCode.InternalError, $"'{operation.Name}' does not declare {type.Name}", null);
                    return;
                }
            }
            var inner = error;
            while (inner.InnerException != null && inner is WorkflowRuntimeException) inner = inner.InnerException;
            Trace.TraceWarning($"'{operation.Name}' #{call.Id} failed: {inner.Message}");
            call.Fail(ErrorCode.InternalError, inner.Message, null);
        }
    }

    static class EndpointOps
    {
        /// <summary>
        /// The first endpoint, kept for the whole subscription. A different endpoint arriving later is an error:
        /// an operator is bound to one server or client.
        /// </summary>
        internal static IObservable<TEndpoint> Once<TEndpoint>(IObservable<TEndpoint> endpoints) where TEndpoint : class, IEndpoint
        {
            return Observable.Create<TEndpoint>(observer =>
            {
                TEndpoint bound = null;
                var failed = false;
                return endpoints.Subscribe(endpoint =>
                {
                    if (failed) return;
                    if (bound == null)
                    {
                        bound = endpoint;
                        observer.OnNext(endpoint);
                    }
                    else if (!ReferenceEquals(bound, endpoint))
                    {
                        failed = true;
                        observer.OnError(new InvalidOperationException(
                            $"A second {endpoint.Protocol.Name} endpoint arrived. An operator binds to the first server or client it receives and keeps it."));
                    }
                }, observer.OnError, observer.OnCompleted);
            });
        }

        /// <summary>
        /// Subscribes to the endpoint and the values at once, and runs <paramref name="send"/> for each value with
        /// the bound endpoint, waiting for it if needed. Subscribing to both at once matters: Bonsai connects a
        /// shared node only after all its branches subscribe, and both inputs often come from one node.
        /// With <paramref name="sequential"/>, each value's <paramref name="send"/> runs only after the previous one completed.
        /// </summary>
        internal static IObservable<TResult> WithEndpoint<TEndpoint, T, TResult>(IObservable<TEndpoint> endpoints, IObservable<T> values, Func<TEndpoint, T, IObservable<TResult>> send, bool sequential = false)
            where TEndpoint : class, IEndpoint
        {
            return Observable.Create<TResult>(observer =>
            {
                observer = Observer.Synchronize(observer);
                var bound = new System.Reactive.Subjects.AsyncSubject<TEndpoint>();
                var each = values.Select(x => bound.SelectMany(endpoint => send(endpoint, x)));
                var results = (sequential ? each.Concat() : each.Merge()).Subscribe(observer);
                var endpoint = Once(endpoints).Subscribe(e => { bound.OnNext(e); bound.OnCompleted(); }, observer.OnError);
                return new CompositeDisposable(endpoint, results); // the AsyncSubject holds no resources
            });
        }
    }

    static class RequestOps
    {
        internal static IObservable<Reply<TReply>> Process<TClient, TRequest, TReply>(IObservable<TClient> clients, IObservable<TRequest> requests, string operation)
            where TClient : RpcClient
        {
            // SelectMany: requests run concurrently and replies come out as they arrive. Errors are values.
            return EndpointOps.WithEndpoint(clients, requests, (client, request) => client.Send(operation, request)
                .Select(x => new Reply<TReply>(
                    x.Reply,
                    x.Error == null ? x.Reply.PayloadAs<TReply>() : default(TReply),
                    new Message<TRequest>(x.Request, request),
                    x.Error)));
        }
    }

    static class PublishOps
    {
        internal static IObservable<T> Process<TEndpoint, T>(IObservable<TEndpoint> endpoints, IObservable<T> values, string channel)
            where TEndpoint : class, IEndpoint
        {
            return EndpointOps.WithEndpoint(endpoints, values, (endpoint, x) =>
            {
                endpoint.Publish(channel, x);
                return Observable.Return(x);
            });
        }
    }
}
