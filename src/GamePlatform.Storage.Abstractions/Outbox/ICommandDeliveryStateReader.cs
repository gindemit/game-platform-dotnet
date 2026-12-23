using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Core;

namespace GamePlatform.Storage.Abstractions.Outbox
{
    /// <summary>Reads the durable delivery state of an admitted command without exposing the outbox schema.</summary>
    public interface ICommandDeliveryStateReader
    {
        Task<CommandDeliveryState> ReadDeliveryStateAsync(OperationId operationId, CancellationToken cancellationToken);
    }
}
