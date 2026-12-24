using Raven.Client.Documents.Conventions;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Operations.Expiration;
using Raven.Client.Http;
using Sparrow.Json;

namespace Akka.Discovery.RavenDb.Api
{
    /// <summary>
    /// Returns whether document expiration is enabled on the database.
    /// Read access to the database is enough, while <c>GetDatabaseRecordOperation</c> requires an operator certificate.
    /// </summary>
    internal sealed class IsExpirationEnabledOperation : IMaintenanceOperation<bool>
    {
        public RavenCommand<bool> GetCommand(DocumentConventions conventions, JsonOperationContext context) => new IsExpirationEnabledCommand();

        private sealed class IsExpirationEnabledCommand : RavenCommand<bool>
        {
            public override bool IsReadRequest => true;

            public override HttpRequestMessage CreateRequest(JsonOperationContext ctx, ServerNode node, out string url)
            {
                url = $"{node.Url}/databases/{node.Database}/expiration/config";
                return new HttpRequestMessage { Method = HttpMethod.Get };
            }

            // The response is null when expiration was never configured
            public override void SetResponse(JsonOperationContext context, BlittableJsonReaderObject? response, bool fromCache)
                => Result = response is not null && response.TryGet(nameof(ExpirationConfiguration.Disabled), out bool disabled) && disabled == false;
        }
    }
}
