using NUnit.Framework;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Modules;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Game = Terraria.Main;
using TerrariaRuntime;

namespace Vega.Runtime.Tests.Core;

public sealed partial class PluginSdkWorldContextTests
{
    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public async Task GhostAppearanceOnlyChangesAuthorizedObserverMovementForOneActivation(bool ssc)
    {
        const int slot = 237, observer = 238;
        using var boundary = new TerrariaPlayerBoundary(new EventGameThread { OnThread = true });
        var previous = Game.player[slot];
        var previousObserver = Game.player[observer];
        var clients = global::Terraria.Netplay.Clients;
        var original = (global::Terraria.RemoteClient[])clients.Clone();
        var before = (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter, Game.ActiveWorldFileData);
        List<int> updates = [];
        List<int> recipients = [];
        void Record(object? _, Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != HookEvent.Before) return;
            updates.Add(e.MsgType);
            recipients.Add(e.RemoteClient);
            e.Result = HookResult.Cancel;
        }
        Hooks.NetMessage.SendData += Record;
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter) = (2, 255, true, ssc);
            Game.ActiveWorldFileData = new() { UniqueId = Guid.NewGuid() };
            for (int i = 0; i < clients.Length; i++) clients[i] ??= new global::Terraria.RemoteClient { Id = i };
            var live = Game.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = "Fantom" };
            live.inventory[0].stack = 7;
            var client = clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            client.Activate(new StrikeFixtureSocket());
            client.State = (int)TerrariaConnectionState.FullyConnected;
            Game.player[observer] = new global::Terraria.Player { active = true, whoAmI = observer, name = "Viewer" };
            clients[observer] = new global::Terraria.RemoteClient { Id = observer };
            clients[observer].Activate(new StrikeFixtureSocket());
            clients[observer].State = (int)TerrariaConnectionState.FullyConnected;
            boundary.Attach();
            Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            HotModuleRegistrationScope Create() => new(
                new(new CommandDispatcher([]), new NullLogger())
                {
                    Players = new(Directory: boundary, Operations: boundary), World = new(Id: WorldId.Primary)
                }, new("Ghost.Test", Path.GetTempPath()));
            await using var first = Create();
            await using var second = Create();
            Assert.That(first.Players.TryGet(new(slot), out var player), Is.True);
            Assert.That(second.Players.TryGet(new(slot), out var other), Is.True);

            byte Project(int recipient)
            {
                var frame = new byte[17];
                frame[0] = 17; frame[2] = 13; frame[3] = slot; frame[5] = 8;
                List<byte[]> sent = [];
                Hooks.NetMessage.InvokeSendBytes(new StrikeFixtureSocket(sent.Add), frame, 0, frame.Length, _ => { }, null, recipient);
                Assert.That(frame[5], Is.EqualTo(8));
                return sent.Single()[5];
            }

            var change = await player!.SetGhostModeAsync();
            Assert.That(change.Result.IsSuccess, Is.True);
            Assert.That(change.Mode, Is.EqualTo(ssc ? PlayerGhostMode.Native : PlayerGhostMode.Appearance));
            Assert.That(live.ghost, Is.EqualTo(ssc));
            Assert.That(boundary.HasNativeGhostMode(player.Snapshot), Is.EqualTo(ssc));
            Assert.That(recipients.Contains(slot), Is.EqualTo(ssc));
            Assert.That(recipients, Does.Contain(observer));
            Assert.That((await other!.SetGhostModeAsync(false)).Result.IsSuccess, Is.False);
            Assert.That((await player.SetGhostModeAsync()).Mode, Is.EqualTo(PlayerGhostMode.Off));
            Assert.That(live.ghost, Is.False);
            Assert.That(boundary.HasNativeGhostMode(player.Snapshot), Is.False);
            Assert.That(updates, Is.Not.Empty.And.All.EqualTo(13));
            recipients.Clear();
            updates.Clear();

            Assert.That((await player!.SetGhostAppearanceAsync()).Enabled, Is.True);
            Assert.That(Project(observer), Is.EqualTo(72));
            Assert.That(Project(slot), Is.EqualTo(8));
            Assert.That((await other!.SetGhostAppearanceAsync(false)).Result.IsSuccess, Is.False);
            Assert.That((await player.SetGhostAppearanceAsync()).Enabled, Is.False);
            Assert.That(Project(observer), Is.EqualTo(8));
            Assert.That((await player.SetGhostAppearanceAsync()).Enabled, Is.True);
            await first.DisposeAsync();
            Assert.That(Project(observer), Is.EqualTo(8));
            Assert.That((await other.SetGhostAppearanceAsync()).Enabled, Is.True);
            Game.ActiveWorldFileData = new() { UniqueId = Guid.NewGuid() };
            Assert.That(Project(observer), Is.EqualTo(8));
            live.hostile = true;
            Assert.That((await other.SetGhostAppearanceAsync()).Result.IsSuccess, Is.False);
            live.hostile = false;
            Assert.That((await other.SetGhostAppearanceAsync()).Enabled, Is.True);
            live.dead = true;
            Assert.That(Project(observer), Is.EqualTo(8));
            live.dead = false;
            clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            clients[slot].Activate(new StrikeFixtureSocket());
            Assert.That(Project(observer), Is.EqualTo(8));
            Assert.That((await other.SetGhostAppearanceAsync()).Result.IsSuccess, Is.False);
            Assert.That(live.ghost, Is.False);
            Assert.That(live.inventory[0].stack, Is.EqualTo(7));
            Assert.That(Game.ServerSideCharacter, Is.EqualTo(ssc));
            Assert.That(updates, Is.Not.Empty.And.All.EqualTo(13));
            Assert.That(recipients, Does.Contain(observer).And.Not.Contain(slot));
        }
        finally
        {
            Hooks.NetMessage.SendData -= Record;
            Game.player[slot] = previous;
            Game.player[observer] = previousObserver;
            Array.Copy(original, clients, clients.Length);
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter, Game.ActiveWorldFileData) = before;
        }
    }
}
