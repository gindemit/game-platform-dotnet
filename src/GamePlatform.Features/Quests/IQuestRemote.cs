using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;

namespace GamePlatform.Features.Quests
{
    public interface IQuestRemote
    {
        OwnerScope Scope { get; }

        Task<RemoteResult<QuestListResponse>> FetchAsync(CancellationToken cancellationToken);
    }
}
