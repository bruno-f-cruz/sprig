using System;
using System.Collections.Generic;
using System.Linq;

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
        /// <summary>The name operators show for this operation.</summary>
        public string Member { get; }
        public Type Call { get; }
        public Type Request { get; }
        public Type Reply { get; }
        public Type[] Errors { get; }
    }

    public sealed class ChannelInfo
    {
        public ChannelInfo(string name, string member, Type payload, bool serverToClient, bool retainLast)
        {
            Name = name;
            Member = member;
            Payload = payload;
            ServerToClient = serverToClient;
            RetainLast = retainLast;
        }

        public string Name { get; }
        public string Member { get; }
        public Type Payload { get; }
        public bool ServerToClient { get; }
        public bool RetainLast { get; }
    }

    /// <summary>Everything the runtime and the operators need to know about one protocol. Generated from its spec.</summary>
    public sealed class ProtocolInfo
    {
        public ProtocolInfo(string name, string version, string manifestJson, string specYaml, Type server, Type client,
                            OperationInfo[] operations, ChannelInfo[] channels)
        {
            Name = name;
            Version = version;
            ManifestJson = manifestJson;
            SpecYaml = specYaml;
            Server = server;
            Client = client;
            Operations = operations;
            Channels = channels;
        }

        public string Name { get; }
        public string Version { get; }
        /// <summary>The normalized manifest, as describe returns it.</summary>
        public string ManifestJson { get; }
        /// <summary>The exact spec text the code was generated from; written into recordings.</summary>
        public string SpecYaml { get; }
        /// <summary>The generated server class, e.g. <c>FipProtocolServer</c>.</summary>
        public Type Server { get; }
        /// <summary>The generated client class, e.g. <c>FipProtocolClient</c>.</summary>
        public Type Client { get; }
        public OperationInfo[] Operations { get; }
        public ChannelInfo[] Channels { get; }

        /// <summary>The major version: clients refuse a server whose major version differs.</summary>
        public int Major => int.Parse(Version.Split('.')[0]);

        public OperationInfo Operation(string member) => Operations.FirstOrDefault(o => o.Member == member);
        public ChannelInfo Channel(string member) => Channels.FirstOrDefault(c => c.Member == member);
        public IEnumerable<string> Members => Operations.Select(o => o.Member).Concat(Channels.Select(c => c.Member));
    }
}
