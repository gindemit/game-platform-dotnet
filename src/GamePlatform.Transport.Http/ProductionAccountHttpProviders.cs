using System;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http.Internal;

namespace GamePlatform.Transport.Http
{

    /// <summary>Immutable account-owned portion created only after provisioning.</summary>
    public sealed class ProductionAccountHttpProviders
    {
        internal ProductionAccountHttpProviders(
            AppId appId,
            PlatformUserId accountId,
            Guid installationId,
            AuthenticatedHttpSender sender,
            MessagePackWireCodec codec,
            StoreQuestCapability storeQuest)
        {
            if (!appId.IsValid)
                throw new ArgumentException("A valid app ID is required.", nameof(appId));
            if (!accountId.IsValid)
                throw new ArgumentException("A valid account ID is required.", nameof(accountId));
            if (installationId == Guid.Empty)
                throw new ArgumentException("A valid installation ID is required.", nameof(installationId));
            PrivateSync = new PrivateSyncHttpProvider(appId, accountId, sender, new FriendsSupportingWireCodec());
            Teams = new TeamsHttpProvider(appId, accountId, sender);
            Friends = new FriendsHttpProvider(appId, accountId, sender);
            Leaderboards = new LeaderboardsHttpProvider(appId, accountId, sender);
            PublicProfiles = new PublicProfileHttpProvider(appId, accountId, sender);
            Daily = new DailyHttpProvider(appId, accountId, sender);
            Quest = new QuestHttpProvider(appId, accountId, sender);
            Storefront = new StorefrontHttpProvider(appId, accountId, sender);
            NativePurchases = new NativePurchaseHttpProvider(appId, accountId, sender);
            CommandPush = new CommandPushHttpProvider(appId, accountId, sender, codec, storeQuest);
            CommandReceipts = new CommandReceiptHttpProvider(appId, accountId, installationId, sender, codec, BackendWireRepresentation.MessagePack, storeQuest);
            CommandStreamRecovery = new CommandStreamRecoveryHttpProvider(appId, accountId, installationId, sender, codec);
            RewardReceipts = new G3RewardReceiptHttpProvider(appId, accountId, sender, new G3RewardReceiptMessagePackCodec(), codec);
        }

        public IPrivateSyncRemote PrivateSync { get; }
        public TeamsHttpProvider Teams { get; }
        public FriendsHttpProvider Friends { get; }
        public LeaderboardsHttpProvider Leaderboards { get; }
        public PublicProfileHttpProvider PublicProfiles { get; }
        public DailyHttpProvider Daily { get; }
        public QuestHttpProvider Quest { get; }
        public StorefrontHttpProvider Storefront { get; }
        public NativePurchaseHttpProvider NativePurchases { get; }
        public ICommandRemote CommandPush { get; }
        public ICommandReceiptRemote CommandReceipts { get; }
        public ICommandStreamRecoveryRemote CommandStreamRecovery { get; }
        public G3RewardReceiptHttpProvider RewardReceipts { get; }
    }
}
