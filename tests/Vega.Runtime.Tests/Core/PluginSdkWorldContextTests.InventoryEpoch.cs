using NUnit.Framework;
using Terraria.ID;
using Vega.Contracts.Accounts;
using Vega.Contracts.Players;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Game = Terraria.Main;

namespace Vega.Runtime.Tests.Core;

public sealed partial class PluginSdkWorldContextTests
{
    [TestCase(InventoryScope.Main), TestCase(InventoryScope.Character), NonParallelizable]
    public async Task InventorySnapshotsCannotCrossPlayerOrAuthenticationBoundaries(InventoryScope scope)
    {
        const int first = 234, second = 235;
        var dispatcher = new EventGameThread();
        using var boundary = new TerrariaPlayerBoundary(dispatcher);
        var sessions = new InventoryEpochs();
        bool ready = false;
        var service = new TerrariaPlayerInventoryService(dispatcher, boundary, sessions, _ => ready);
        var clients = global::Terraria.Netplay.Clients;
        var previousClients = (global::Terraria.RemoteClient[])clients.Clone();
        var previous = (Game.player[first], Game.player[second], Game.netMode, Game.myPlayer, Game.dedServ);

        PlayerSnapshot Join(int slot)
        {
            Game.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = $"Trader{slot}" };
            var client = clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            client.Activate(new StrikeFixtureSocket());
            client.State = (int)TerrariaConnectionState.FullyConnected;
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Assert.That(boundary.TryGet(new(slot), out var observed), Is.True);
            return observed!;
        }

        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ) = (2, 255, true);
            for (int i = 0; i < clients.Length; i++) clients[i] ??= new global::Terraria.RemoteClient { Id = i };
            boundary.Attach();
            var target = Join(first);
            var other = Join(second);
            Assert.That(await service.CaptureAsync(target, scope: scope), Is.Null);
            ready = true;
            var original = (await service.CaptureAsync(target, scope: scope))!;
            var another = (await service.CaptureAsync(other, scope: scope))!;
            var change = new InventorySlotReplacement(1, ItemID.Wood, 1);
            ready = false;
            var restoring = await service.ReplaceSlotAsync(original, change);
            Assert.That(restoring.ErrorCode, Is.EqualTo("ssc.authenticated_session_not_ready"));
            Assert.That(restoring.Snapshot, Is.Null);
            Assert.That(Game.player[first].inventory[1].IsAir, Is.True);
            ready = true;
            var wrong = await service.ReplaceSlotAsync(another with { Revision = original.Revision }, change);
            Assert.That(wrong.Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            Assert.That(wrong.Snapshot, Is.Null);

            dispatcher.OnThread = false;
            var pendingRead = service.CaptureAsync(target, scope: scope);
            sessions.Epoch++;
            dispatcher.RunPending();
            Assert.That(await pendingRead, Is.Null);
            var pendingWrite = service.ReplaceSlotAsync(original, change);
            sessions.Epoch++;
            dispatcher.RunPending();
            var rejected = await pendingWrite;
            Assert.That(rejected.Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            Assert.That(rejected.Snapshot, Is.Null);

            dispatcher.OnThread = true;
            var current = (await service.CaptureAsync(target, scope: scope))!;
            Assert.That(current.Revision, Is.Not.EqualTo(original.Revision));
            Assert.That((await service.ReplaceSlotAsync(original, change)).Snapshot, Is.Null);
            sessions.ChangeAtCommit = true;
            var lost = await service.ReplaceSlotAsync(current, change);
            Assert.That(lost.Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            Assert.That(lost.Snapshot, Is.Null);
            Assert.That(Game.player[first].inventory[1].IsAir, Is.True);
            Assert.That(Game.player[second].inventory[1].IsAir, Is.True);
        }
        finally
        {
            if (dispatcher.HasPending) dispatcher.RunPending();
            (Game.player[first], Game.player[second], Game.netMode, Game.myPlayer, Game.dedServ) = previous;
            Array.Copy(previousClients, clients, clients.Length);
        }
    }

    private sealed class InventoryEpochs : IPlayerAccountSessionService
    {
        public long Epoch { get; set; }
        public bool ChangeAtCommit { get; set; }
        public long? GetAuthenticationEpoch(PlayerSnapshot player) => Epoch;
        public bool TryRunWithAuthenticationEpoch(PlayerSnapshot player, long epoch, Action operation)
        {
            if (ChangeAtCommit) Epoch++;
            if (epoch != Epoch) return false;
            operation();
            return true;
        }
        public bool TryGetAccount(PlayerId playerId, out AccountSnapshot? account) => throw new NotSupportedException();
        public ValueTask<bool> SetCultureAsync(PlayerId playerId, string? culture, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
