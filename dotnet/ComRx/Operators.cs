using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Linq.Expressions;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reflection;
using System.Xml.Serialization;
using Bonsai;
using Bonsai.Expressions;

namespace ComRx
{
    public sealed class OperationInfo
    {
        public OperationInfo(string name, string member, Type call, Type request, Type reply, params Type[] errors)
        {
            Name = name;
            Member = member;
            Call = call;
            Request = request;
            Reply = reply;
            Errors = errors;
        }

        public string Name { get; }
        /// <summary>The enum member that selects this operation in generated operators.</summary>
        public string Member { get; }
        public Type Call { get; }
        public Type Request { get; }
        public Type Reply { get; }
        public Type[] Errors { get; }
    }

    public sealed class ChannelInfo
    {
        public ChannelInfo(string name, string member, Type payload, bool serverToClient)
        {
            Name = name;
            Member = member;
            Payload = payload;
            ServerToClient = serverToClient;
        }

        public string Name { get; }
        public string Member { get; }
        public Type Payload { get; }
        public bool ServerToClient { get; }
    }

    /// <summary>Everything the generic operators need to know about one protocol. Generated.</summary>
    public sealed class ProtocolInfo
    {
        public ProtocolInfo(string name, string version, string manifestJson, OperationInfo[] operations, ChannelInfo[] channels)
        {
            Name = name;
            Version = version;
            ManifestJson = manifestJson;
            Operations = operations;
            Channels = channels;
        }

        public string Name { get; }
        public string Version { get; }
        public string ManifestJson { get; }
        public OperationInfo[] Operations { get; }
        public ChannelInfo[] Channels { get; }

        internal OperationInfo Operation(string member) => Operations.FirstOrDefault(o => o.Member == member);
        internal ChannelInfo Channel(string member) => Channels.FirstOrDefault(c => c.Member == member);
    }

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
    }

    /// <summary>
    /// Materializes messages: keeps those of the selected operation or channel and gives them their type.
    /// Requests become the operation's call class (e.g. <c>StartCall</c>); channel messages become <c>Event&lt;T&gt;</c>.
    /// </summary>
    [WorkflowElementCategory(ElementCategory.Combinator)]
    public abstract class ParseBuilder : SingleArgumentExpressionBuilder
    {
        protected abstract ProtocolInfo Protocol { get; }
        protected abstract string Selected { get; }

        public override Expression Build(IEnumerable<Expression> arguments)
        {
            var source = arguments.First();
            var input = Generic.ElementType(source);
            if (!typeof(IMessage).IsAssignableFrom(input))
                throw new InvalidOperationException($"Parse takes messages from a server or client, not {input.Name}.");
            var op = Protocol.Operation(Selected);
            if (op != null)
                return Expression.Call(Generic.Method(typeof(MessageOps), nameof(MessageOps.Requests)).MakeGenericMethod(input, op.Call), source, Expression.Constant(op.Name));
            var ch = Protocol.Channel(Selected) ?? throw new InvalidOperationException($"{Protocol.Name} has no '{Selected}'.");
            return Expression.Call(Generic.Method(typeof(MessageOps), nameof(MessageOps.Events)).MakeGenericMethod(input, ch.Payload), source, Expression.Constant(ch.Name));
        }
    }

    /// <summary>
    /// Answers one operation. The workflow inside runs once per request, with the request as input; the first
    /// value it produces is the reply. Exceptions become error replies. The inside must output the operation's
    /// reply type; anything else is a build error.
    /// </summary>
    [WorkflowElementCategory(ElementCategory.Combinator)]
    public abstract class ReplyBuilder : WorkflowExpressionBuilder
    {
        static readonly MethodInfo ReturnMethod = typeof(Observable).GetMethods()
            .First(m => m.Name == nameof(Observable.Return) && m.GetParameters().Length == 1);

        static readonly List<WeakReference<ReplyBuilder>> Live = new List<WeakReference<ReplyBuilder>>();

        protected ReplyBuilder() : base(new ExpressionBuilderGraph())
        {
            Register(this);
        }

        /// <summary>
        /// Used by Bonsai when it clones the workflow to run it. Bonsai's clone keeps only Name and Description,
        /// so the settings are copied from the original Reply, found through the inner operators both share.
        /// </summary>
        protected ReplyBuilder(ExpressionBuilderGraph workflow) : base(workflow)
        {
            var original = FindOriginal(workflow);
            if (original != null)
            {
                Server = original.Server;
                MaxConcurrency = original.MaxConcurrency;
                RaiseErrors = original.RaiseErrors;
                CopySelection(original);
            }
            Register(this);
        }

        /// <summary>Copies the generated selection property (e.g. Operation) from <paramref name="original"/>.</summary>
        protected abstract void CopySelection(ReplyBuilder original);

        static void Register(ReplyBuilder builder)
        {
            lock (Live)
            {
                Live.RemoveAll(w => !w.TryGetTarget(out _));
                Live.Add(new WeakReference<ReplyBuilder>(builder));
            }
        }

        static ReplyBuilder FindOriginal(ExpressionBuilderGraph workflow)
        {
            var inner = new HashSet<ExpressionBuilder>(workflow.Select(n => Unwrap(n.Value)));
            if (inner.Count == 0) return null;
            lock (Live)
            {
                foreach (var weak in Live)
                {
                    if (weak.TryGetTarget(out var candidate) && candidate.Workflow != workflow &&
                        candidate.Workflow.Any(n => inner.Contains(Unwrap(n.Value))))
                        return candidate;
                }
            }
            return null;
        }

        public override Bonsai.Range<int> ArgumentRange => Bonsai.Range.Create(1, 1);

        protected abstract ProtocolInfo Protocol { get; }

        /// <summary>The selected operation's enum member, or null when the input type already names it.</summary>
        protected abstract string Selected { get; }

        [Description("Name of the server whose requests this answers.")]
        public string Server { get; set; }

        [Description("How many requests may be handled at once. 1 queues them.")]
        public int MaxConcurrency { get; set; } = 1;

        [Description("If true, an exception inside also stops this operator after the error is sent to the caller.")]
        public bool RaiseErrors { get; set; }

        public override Expression Build(IEnumerable<Expression> arguments)
        {
            var source = arguments.First();
            var input = Generic.ElementType(source);
            var selected = Selected == null ? null : Protocol.Operation(Selected);
            OperationInfo op;
            var inferred = RpcOperationAttribute.Of(input);
            if (inferred != null)
            {
                op = Protocol.Operations.FirstOrDefault(o => o.Name == inferred)
                     ?? throw new InvalidOperationException($"{input.Name} is not a request of {Protocol.Name}.");
                if (selected != null && selected != op)
                    throw new InvalidOperationException($"The input is a '{op.Name}' request, but Operation is set to '{selected.Name}'.");
            }
            else if (typeof(IMessage).IsAssignableFrom(input))
            {
                op = selected ?? throw new InvalidOperationException("Set Operation to choose which requests this Reply answers.");
                source = Expression.Call(Generic.Method(typeof(MessageOps), nameof(MessageOps.Requests)).MakeGenericMethod(input, op.Call), source, Expression.Constant(op.Name));
            }
            else throw new InvalidOperationException($"Reply takes requests from a server, not {input.Name}.");

            var settings = new ReplySettings(Server ?? Protocol.Name, op, MaxConcurrency, RaiseErrors);
            var parameter = Expression.Parameter(op.Call);
            var workflowInput = Expression.Call(ReturnMethod.MakeGenericMethod(op.Call), parameter);
            return BuildWorkflow(arguments, workflowInput, body =>
            {
                var output = Generic.ElementType(body);
                if (output != op.Reply)
                    throw new InvalidOperationException($"The workflow inside Reply for '{op.Name}' must output {op.Reply.Name}, but it outputs {output.Name}.");
                var handler = Expression.Lambda(body, parameter);
                return Expression.Call(Generic.Method(typeof(ReplyOps), nameof(ReplyOps.Process)).MakeGenericMethod(op.Call, op.Reply),
                                       source, handler, Expression.Constant(settings));
            });
        }
    }

    /// <summary>Sends each input as a request and emits the reply. Error replies are raised as <see cref="RpcException"/>.</summary>
    [WorkflowElementCategory(ElementCategory.Combinator)]
    public abstract class RequestBuilder : SingleArgumentExpressionBuilder
    {
        protected abstract ProtocolInfo Protocol { get; }
        protected abstract string Selected { get; }

        [Description("Name of the client that sends the requests.")]
        public string Client { get; set; }

        public override Expression Build(IEnumerable<Expression> arguments)
        {
            var source = arguments.First();
            var input = Generic.ElementType(source);
            var matches = Protocol.Operations.Where(o => o.Request == input).ToArray();
            var selected = Selected == null ? null : Protocol.Operation(Selected);
            OperationInfo op;
            if (selected != null)
            {
                op = selected.Request == input ? selected
                    : throw new InvalidOperationException($"'{selected.Name}' takes {selected.Request.Name}, but the input is {input.Name}.");
            }
            else if (matches.Length == 1) op = matches[0];
            else if (matches.Length == 0)
                throw new InvalidOperationException($"No operation of {Protocol.Name} takes {input.Name}.");
            else
                throw new InvalidOperationException($"Several operations take {input.Name} ({string.Join(", ", matches.Select(m => m.Name))}). Set Operation.");

            return Expression.Call(Generic.Method(typeof(RequestOps), nameof(RequestOps.Process)).MakeGenericMethod(op.Request, op.Reply),
                                   source, Expression.Constant(op.Name), Expression.Constant(Client ?? Protocol.Name));
        }
    }

    /// <summary>Publishes each input on the selected channel. The input type must be the channel's payload type.</summary>
    [WorkflowElementCategory(ElementCategory.Sink)]
    public abstract class PublishBuilder : SingleArgumentExpressionBuilder
    {
        protected abstract ProtocolInfo Protocol { get; }
        protected abstract string Selected { get; }

        [Description("Name of the server or client that publishes.")]
        public string Connection { get; set; }

        public override Expression Build(IEnumerable<Expression> arguments)
        {
            var source = arguments.First();
            var input = Generic.ElementType(source);
            var ch = Protocol.Channel(Selected) ?? throw new InvalidOperationException($"{Protocol.Name} has no channel '{Selected}'.");
            if (!ch.Payload.IsAssignableFrom(input))
                throw new InvalidOperationException($"'{ch.Name}' carries {ch.Payload.Name}, but the input is {input.Name}.");
            return Expression.Call(Generic.Method(typeof(PublishOps), nameof(PublishOps.Process)).MakeGenericMethod(input),
                                   source, Expression.Constant(ch.Name), Expression.Constant(Connection ?? Protocol.Name));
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

    sealed class ReplySettings
    {
        public ReplySettings(string server, OperationInfo operation, int maxConcurrency, bool raiseErrors)
        {
            Server = server;
            Operation = operation;
            MaxConcurrency = maxConcurrency;
            RaiseErrors = raiseErrors;
        }

        public string Server { get; }
        public OperationInfo Operation { get; }
        public int MaxConcurrency { get; }
        public bool RaiseErrors { get; }
    }

    static class MessageOps
    {
        internal static IObservable<TCall> Requests<TInput, TCall>(IObservable<TInput> source, string operation) where TInput : IMessage
        {
            return source.Select(m => m as RawMessage)
                .Where(m => m != null && m.Kind == MessageKind.Request && m.Name == operation)
                .Select(m =>
                {
                    try { return (TCall)Activator.CreateInstance(typeof(TCall), m); }
                    catch (TargetInvocationException e)
                    {
                        m.Server?.Fail(m, ErrorCode.InvalidParams, e.InnerException?.Message ?? e.Message, null);
                        return default;
                    }
                })
                .Where(call => call != null);
        }

        internal static IObservable<Event<T>> Events<TInput, T>(IObservable<TInput> source, string channel) where TInput : IMessage
        {
            return source.Select(m => m as RawMessage)
                .Where(m => m != null && (m.Kind == MessageKind.Event || m.Kind == MessageKind.Notification) && m.Name == channel)
                .Select(m => new Event<T>(m));
        }
    }

    static class ReplyOps
    {
        internal static IObservable<TReply> Process<TCall, TReply>(IObservable<TCall> source, Func<TCall, IObservable<TReply>> handler, ReplySettings settings)
            where TCall : IRpcCall
        {
            return Observable.Create<TReply>(observer =>
            {
                // Bonsai connects a shared source only after every branch has subscribed, so the server may
                // not exist yet: claim the operation the moment the named server registers.
                var claim = new SerialDisposable();
                var watch = Endpoints.Get<RpcServer>(settings.Server).Subscribe(server =>
                {
                    try { claim.Disposable = server.Claim(settings.Operation.Name); }
                    catch (Exception e) { observer.OnError(e); }
                }, observer.OnError);
                var calls = source.Select(call => Handle(call, handler, settings));
                var merged = settings.MaxConcurrency > 0 ? calls.Merge(settings.MaxConcurrency) : calls.Merge();
                return new CompositeDisposable(watch, merged.Subscribe(observer), claim);
            });
        }

        static IObservable<TReply> Handle<TCall, TReply>(TCall call, Func<TCall, IObservable<TReply>> handler, ReplySettings settings)
            where TCall : IRpcCall
        {
            return Observable.Create<TReply>(observer =>
            {
                var answered = false;
                return Observable.Defer(() => handler(call))
                    .SubscribeOn(TaskPoolScheduler.Default) // keep handlers off the socket thread
                    .Take(1)
                    .Subscribe(
                        reply =>
                        {
                            answered = true;
                            call.Reply(reply);
                            observer.OnNext(reply);
                        },
                        error =>
                        {
                            SendError(call, error, settings.Operation);
                            if (settings.RaiseErrors) observer.OnError(error);
                            else observer.OnCompleted();
                        },
                        () =>
                        {
                            if (!answered) call.Fail(ErrorCode.NoReply, "the handler finished without a reply", null);
                            observer.OnCompleted();
                        });
            });
        }

        static void SendError(IRpcCall call, Exception error, OperationInfo op)
        {
            for (var e = error; e != null; e = e.InnerException)
            {
                if (e is RpcFault fault)
                {
                    var type = fault.Error.GetType();
                    if (op.Errors.Contains(type)) call.Fail(type.Name, fault.Message, fault.Error);
                    else call.Fail(ErrorCode.InternalError, $"'{op.Name}' does not declare {type.Name}", null);
                    return;
                }
            }
            var inner = error;
            while (inner.InnerException != null && inner is WorkflowRuntimeException) inner = inner.InnerException;
            call.Fail(ErrorCode.InternalError, inner.Message, null);
        }
    }

    static class RequestOps
    {
        internal static IObservable<Message<TReply>> Process<TRequest, TReply>(IObservable<TRequest> source, string operation, string client)
        {
            return source.Select(request => Endpoints.Get<RpcClient>(client)
                    .SelectMany(c => c.Request(operation, request))
                    .Select(raw => new Message<TReply>(raw, raw.PayloadAs<TReply>())))
                .Concat();
        }
    }

    static class PublishOps
    {
        internal static IObservable<T> Process<T>(IObservable<T> source, string channel, string connection)
        {
            // Start forwarding once the named server or client is running.
            return Endpoints.Get<IEndpoint>(connection).SelectMany(endpoint => source.Do(x => endpoint.Publish(channel, x)));
        }
    }
}
