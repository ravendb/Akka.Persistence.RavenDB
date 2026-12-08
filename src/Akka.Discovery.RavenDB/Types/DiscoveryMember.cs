// Based on ClusterMember from Akka.Discovery.Redis (https://github.com/akkadotnet/Akka.Management),
// licensed under the Apache License 2.0.

using System.Net;

namespace Akka.Discovery.RavenDb.Types
{
    /// <summary>
    /// The document that registers one node of a service: <c>akka/discovery/{service}/{host}:{port}</c>.
    /// </summary>
    internal sealed class DiscoveryMember
    {
        /// <summary>
        /// The prefix of all discovery document IDs.
        /// </summary>
        public const string IdPrefix = "akka/discovery/";

        /// <summary>
        /// The service name of the cluster.
        /// </summary>
        public string ServiceName { get; set; } = "";

        /// <summary>
        /// The public host name or IP address of the node.
        /// </summary>
        public string Host { get; set; } = "";

        /// <summary>
        /// The public Akka.Management HTTP port of the node.
        /// </summary>
        public int Port { get; set; }

        /// <summary>
        /// When the node first registered (UTC).
        /// </summary>
        public DateTimeOffset Created { get; set; }

        /// <summary>
        /// When the node last refreshed its document (UTC).
        /// </summary>
        public DateTimeOffset LastUpdate { get; set; }

        /// <summary>
        /// The host as an IP address, or <c>null</c> when the host is a name.
        /// </summary>
        public IPAddress? GetAddress() => IPAddress.TryParse(Host, out var address) ? address : null;

        /// <summary>
        /// The prefix of the document IDs of all nodes of a service.
        /// </summary>
        public static string GetServicePrefix(string serviceName) => IdPrefix + serviceName + "/";

        /// <summary>
        /// The document ID of a node.
        /// </summary>
        public static string GetId(string serviceName, string host, int port) => $"{GetServicePrefix(serviceName)}{host}:{port}";

        /// <inheritdoc/>
        public override string ToString()
            => $"DiscoveryMember(ServiceName: {ServiceName}, Host: {Host}, Port: {Port}, Created: {Created:O}, LastUpdate: {LastUpdate:O})";
    }
}
