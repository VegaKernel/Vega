using System.Diagnostics;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Terraria.Graphics.Shaders;
using Terraria.ID;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Terraria.Players;
using Slots = Vega.Contracts.Players.CharacterInventorySlots;
using static Vega.Terraria.Players.TerrariaSandboxSscCharacterAdapter;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class TerrariaSscSnapshotTests
{
    [TestCase(0), TestCase(1), TestCase(2), NonParallelizable]
    public void OfflineCharacterUsesThe350SlotTShockLayoutForEveryActiveSet(int active)
    {
        static ItemState[] Section(int start, int count) => Enumerable.Range(start, count)
            .Select(slot => new ItemState(ItemID.Wood, slot + 1, 0, false)).ToArray();
        var source = SerializeImportedCharacter(new CharacterState
        {
            Version = 1, Life = 100, MaxLife = 100, CurrentLoadoutIndex = active,
            Inventory = Section(0, 59), Armor = Section(59, 20), Dye = Section(79, 10),
            MiscEquips = Section(89, 5), MiscDyes = Section(94, 5), Piggy = Section(99, 40),
            Safe = Section(139, 40), Trash = Section(179, 1)[0], Forge = Section(180, 40), VoidVault = Section(220, 40),
            Loadouts = Enumerable.Range(0, 3).Select(index =>
                new LoadoutState { Armor = Section(260 + 30 * index, 20), Dye = Section(280 + 30 * index, 10) }).ToArray()
        });
        var adapter = new TerrariaSandboxSscCharacterAdapter(new ManualDispatcher());
        var actual = adapter.ReadInventory(source, InventoryScope.Character, out int? index);
        Assert.That(index, Is.EqualTo(active));
        Assert.That(actual.Select(item => item.Stack), Is.EqualTo(Enumerable.Range(0, 350).Select(slot =>
            slot >= 260 && (slot - 260) / 30 == active ? 0 : slot + 1)));
    }

    [Test, NonParallelizable]
    public async Task OfflineCharacterInventoryPatchesCompactSectionsWithoutDuplicatingTheActiveLoadout()
    {
        // The fixture bypasses Main.Initialize. Seed just the two native classifications used below.
        var armor = GameShaders.Armor;
        bool hook = global::Terraria.Main.projHook[ProjectileID.Hook];
        try
        {
            GameShaders.Armor = new ArmorShaderDataSet();
            GameShaders.Armor.BindShader(ItemID.RedDye, new ArmorShaderData(null!, string.Empty));
            global::Terraria.Main.projHook[ProjectileID.Hook] = true;
            await VerifyCompactCharacterEdit();
        }
        finally
        {
            GameShaders.Armor = armor;
            global::Terraria.Main.projHook[ProjectileID.Hook] = hook;
        }
    }

    private static async Task VerifyCompactCharacterEdit()
    {
        var dispatcher = new ManualDispatcher();
        var adapter = new TerrariaSandboxSscCharacterAdapter(dispatcher, isItemBanned: type => type == ItemID.Gel);
        var profile = JsonNode.Parse(CreateStarterPayload(false))!.AsObject();
        profile["currentLoadoutIndex"] = 1;
        profile.Remove("trash");
        profile.Remove("voidVault");
        profile["armor"] = new JsonArray(new JsonObject { ["type"] = ItemID.CopperHelmet, ["stack"] = 1, ["extra"] = 17 });
        profile["loadouts"] = new JsonArray(new JsonObject { ["tag"] = "unchanged" },
            new JsonObject { ["armor"] = new JsonArray(new JsonObject { ["type"] = ItemID.GoldHelmet, ["stack"] = 1 }) });
        string source = profile.ToJsonString();
        var main = adapter.ReadInventory(source, InventoryScope.Main, out int? hidden);
        Assert.That(hidden, Is.Null);
        var original = adapter.ReadInventory(source, InventoryScope.Character, out int? active);
        Assert.That(active, Is.EqualTo(1));
        Assert.That(original.Count, Is.EqualTo(350));
        Assert.That(original.Take(main.Count), Is.EqualTo(main));
        Assert.That(original[Slots.Armor].ItemType, Is.EqualTo(ItemID.CopperHelmet));
        Assert.That(original[Slots.Loadout2Armor].ItemType, Is.Zero);
        InventorySlotReplacement[] changes =
        [
            new(Slots.Armor, ItemID.IronHelmet, 1), new(Slots.Armor + 3, ItemID.HermesBoots, 1),
            new(Slots.Dye, ItemID.RedDye, 1), new(Slots.MiscEquips + 4, ItemID.GrapplingHook, 1),
            new(Slots.MiscDyes + 4, ItemID.RedDye, 1), new(Slots.Piggy + 39, ItemID.Torch, 17),
            new(Slots.Safe, ItemID.StoneBlock, 2), new(Slots.Trash, ItemID.Wood, 4),
            new(Slots.Forge, ItemID.GoldCoin, 6), new(Slots.VoidVault + 39, ItemID.Torch, 8),
            new(Slots.Loadout1Armor, ItemID.GoldHelmet, 1), new(Slots.Loadout1Dye, ItemID.RedDye, 1),
            new(Slots.Loadout3Armor, ItemID.CopperHelmet, 1), new(Slots.Loadout3Dye + 7, ItemID.RedDye, 1)
        ];
        var pending = adapter.ReplaceInventoryAsync(source, changes, scope: InventoryScope.Character);
        dispatcher.RunPending();
        var payload = (await pending)!;
        Assert.That(payload, Is.Not.Null);
        var saved = JsonNode.Parse(payload)!;
        Assert.That(saved["armor"]![0]!["extra"]!.GetValue<int>(), Is.EqualTo(17));
        Assert.That(saved["armor"]![3]!["type"]!.GetValue<int>(), Is.EqualTo(ItemID.HermesBoots));
        Assert.That(saved["piggy"]!.AsArray().Count, Is.EqualTo(40));
        Assert.That(saved["loadouts"]![0]!["tag"]!.GetValue<string>(), Is.EqualTo("unchanged"));
        Assert.That(JsonNode.DeepEquals(saved["loadouts"]![1], profile["loadouts"]![1]), Is.True);
        Assert.That(saved["loadouts"]![2]!["dye"]![7]!["type"]!.GetValue<int>(), Is.EqualTo(ItemID.RedDye));
        Assert.That(saved["trash"]!["stack"]!.GetValue<int>(), Is.EqualTo(4));
        Assert.That(JsonNode.DeepEquals(saved["inventory"], profile["inventory"]), Is.True);
        var updated = adapter.ReadInventory(payload, InventoryScope.Character);
        foreach (var change in changes)
            Assert.That(updated[change.Slot], Is.EqualTo(new InventoryItemSnapshot(change.Slot, change.ItemType,
                change.Stack, change.Prefix, change.Favorited, string.Empty)));
        Assert.That(updated.Skip(Slots.Loadout2Armor).Take(30).All(i => i.ItemType == 0), Is.True);

        foreach (var invalid in new InventorySlotReplacement[]
        {
            new(Slots.Loadout2Armor, 0, 0), new(Slots.Loadout2Armor, ItemID.GoldHelmet, 1), new(Slots.Loadout2Dye, ItemID.RedDye, 1),
            new(Slots.VoidVault, ItemID.Gel, 1), new(Slots.Armor, ItemID.Wood, 1)
        })
        {
            var denied = adapter.ReplaceInventoryAsync(payload, [new(Slots.Trash, 0, 0), invalid], scope: InventoryScope.Character);
            if (!denied.IsCompleted) dispatcher.RunPending();
            Assert.That(await denied, Is.Null, $"Invalid edit of slot {invalid.Slot} must reject the whole batch.");
        }
        Assert.That(await adapter.ReplaceInventoryAsync(source, [new(Slots.Count, 0, 0)], scope: InventoryScope.Character), Is.Null);
    }

    [Test, NonParallelizable]
    public void OfflineCharacterRejectsCorruptStorageIncludingMalformedSwapBuffers()
    {
        var adapter = new TerrariaSandboxSscCharacterAdapter(new ManualDispatcher());
        var source = JsonNode.Parse(CreateStarterPayload(false))!;
        foreach (string fragment in new[]
        {
            """{"currentLoadoutIndex":3}""", """{"trash":{}}""", """{"piggy":[{}]}""",
            """{"safe":[{"type":0,"stack":12}]}""", """{"loadouts":[{"armor":[{"type":1,"stack":0}]}]}""",
            """{"loadouts":[{},{"dye":[{}]}]}"""
        })
        {
            var bad = source.DeepClone();
            foreach (var (key, value) in JsonNode.Parse(fragment)!.AsObject()) bad[key] = value!.DeepClone();
            Assert.Throws<InvalidDataException>(() => adapter.ReadInventory(bad.ToJsonString(), InventoryScope.Character));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task OfflineInventoryPreparesOneBoundedEditWithoutRewritingOtherCharacterData()
    {
        var dispatcher = new ManualDispatcher();
        var adapter = new TerrariaSandboxSscCharacterAdapter(dispatcher, isItemBanned: type =>
        {
            dispatcher.AssertGameThread();
            return type == ItemID.Gel;
        });
        var profile = JsonNode.Parse(SerializeImportedCharacter(new CharacterState
        {
            Version = 1, Life = 100, MaxLife = 200, Mana = 20, MaxMana = 40,
            Inventory = [new(ItemID.StoneBlock, 3, 0, false), new(ItemID.Wood, 8, 0, true)],
            Piggy = [new(ItemID.GoldCoin, 7, 0, false)]
        }))!;
        profile["extension"] = new JsonObject { ["note"] = "Сохранить" };
        profile["inventory"]![0]!["extra"] = 123;
        string source = profile.ToJsonString();
        var before = adapter.ReadInventory(source);
        Assert.That(before, Has.Count.EqualTo(59));
        Assert.That(before[1].Favorited, Is.True);
        Assert.That(before[58].ItemType, Is.Zero);
        InventorySlotReplacement[] changes = [new(0, 0, 0), new(10, ItemID.Torch, 7, Favorited: true)];
        var edit = adapter.ReplaceInventoryAsync(source, changes);
        Assert.That(edit.IsCompleted, Is.False);
        changes[1] = new(10, ItemID.Gel, 1);
        dispatcher.RunPending();
        var result = (await edit)!;
        var after = adapter.ReadInventory(result);
        Assert.That(after[0].ItemType, Is.Zero);
        Assert.That(after[1], Is.EqualTo(before[1]));
        Assert.That(after[10] is { ItemType: ItemID.Torch, Stack: 7, Favorited: true }, Is.True);
        var saved = JsonNode.Parse(result)!;
        Assert.That(saved["inventory"]![0]!["extra"]!.GetValue<int>(), Is.EqualTo(123));
        Assert.That(JsonNode.DeepEquals(profile["extension"], saved["extension"]), Is.True);
        Assert.That(JsonNode.DeepEquals(profile["piggy"], saved["piggy"]), Is.True);
        Assert.That(saved["life"]!.GetValue<int>(), Is.EqualTo(100));

        Assert.That(await adapter.ReplaceInventoryAsync(source, [changes[0], changes[0]]), Is.Null);
        Assert.That(await adapter.ReplaceInventoryAsync(source, [new(59, 0, 0)]), Is.Null);
        foreach (var rejected in new InventorySlotReplacement[] { changes[1], new(7, ItemID.Wood, int.MaxValue), new(7, ItemID.Count, 1) })
        {
            var denied = adapter.ReplaceInventoryAsync(source, [changes[0], rejected]);
            dispatcher.RunPending();
            Assert.That(await denied, Is.Null);
        }
        var missingPolicy = new TerrariaSandboxSscCharacterAdapter(dispatcher);
        var unavailable = missingPolicy.ReplaceInventoryAsync(source, [new(3, ItemID.Wood, 1)]);
        dispatcher.RunPending();
        Assert.That(await unavailable, Is.Null);
        Assert.That(adapter.ReadInventory(source), Is.EqualTo(before));
    }

    [Test]
    public async Task OfflineInventoryRejectsMalformedProfilesBeforeDispatch()
    {
        var adapter = new TerrariaSandboxSscCharacterAdapter(new ManualDispatcher());
        foreach (string invalid in new[] { "null", "[]", "[null]", "[{}]", "[{\"type\":1,\"stack\":-1}]",
            "[" + string.Join(',', Enumerable.Repeat("{\"type\":0,\"stack\":0}", 60)) + "]" })
        {
            string profile = "{\"version\":1,\"life\":100,\"maxLife\":100,\"inventory\":" + invalid + "}";
            Assert.Throws<InvalidDataException>(() => adapter.ReadInventory(profile));
        }
        Assert.Throws<InvalidDataException>(() => adapter.ReadInventory("{"));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await adapter.ReplaceInventoryAsync("{}", [new(0, 0, 0)]));
    }

    [Test]
    public async Task WorkerCaptureEncodesOnlyTheDetachedSnapshotAndPreservesPayload()
    {
        var dispatcher = new ManualDispatcher();
        var adapter = new TerrariaSandboxSscCharacterAdapter(dispatcher);
        CharacterState snapshot = CreateCharacter();
        string expected = SerializeImportedCharacter(snapshot);

        var pending = adapter.CaptureDetachedAsync("test.capture", () =>
        {
            dispatcher.AssertGameThread();
            return new CaptureSnapshotResult(snapshot);
        }, CancellationToken.None);

        Assert.That(pending.IsCompleted, Is.False);
        dispatcher.RunPending();
        var captured = await pending;
        Assert.That(captured.Succeeded, Is.True);
        Assert.That(captured.Payload, Is.EqualTo(expected));
    }

    [Test]
    public void GameThreadCaptureCompletesSynchronouslyForPreResetLifecycle()
    {
        var dispatcher = new ManualDispatcher();
        var adapter = new TerrariaSandboxSscCharacterAdapter(dispatcher);
        CharacterState snapshot = CreateCharacter();
        dispatcher.Run(() =>
        {
            var pending = adapter.CaptureDetachedAsync("test.pre-reset", () => new(snapshot), CancellationToken.None);
            Assert.That(pending.IsCompletedSuccessfully, Is.True);
            Assert.That(pending.Result.Payload, Is.EqualTo(SerializeImportedCharacter(snapshot)));
        });
    }

    [Test]
    public async Task CancelledQueuedCaptureNeverReadsNativeState()
    {
        var dispatcher = new ManualDispatcher();
        var adapter = new TerrariaSandboxSscCharacterAdapter(dispatcher);
        using var cancellation = new CancellationTokenSource();
        int reads = 0;
        var pending = adapter.CaptureDetachedAsync("test.cancel", () =>
        {
            reads++;
            return new(CreateCharacter());
        }, cancellation.Token);
        cancellation.Cancel();
        dispatcher.RunPending();
        await Assert.CatchAsync<OperationCanceledException>(async () => { await pending; });
        Assert.That(reads, Is.Zero);
    }

    [Test]
    public async Task FullCharacterCheckpointEncodingIsRemovedFromTheGameThread()
    {
        const int players = 255;
        var dispatcher = new ManualDispatcher();
        var adapter = new TerrariaSandboxSscCharacterAdapter(dispatcher);
        CharacterState snapshot = CreateCharacter();
        string expected = SerializeImportedCharacter(snapshot);
        for (int i = 0; i < 30; i++)
        {
            var warmup = adapter.CaptureDetachedAsync("test.warmup", () => new(snapshot), CancellationToken.None);
            dispatcher.RunPending();
            Assert.That((await warmup).Payload, Is.EqualTo(expected));
        }

        // Measure just the dispatched callback. Native snapshot capture is identical in
        // both variants, so use the same detached character, not live Terraria globals.
        long baselineBytes = 0, baselineTicks = 0, workerBytes = 0, workerTicks = 0;
        for (int i = 0; i < players; i++)
        {
            string? inline = null;
            Action encodeInline = () => inline = SerializeImportedCharacter(snapshot);
            (long bytes, long ticks) = dispatcher.Measure(encodeInline);
            baselineBytes += bytes;
            baselineTicks += ticks;
            Assert.That(inline, Is.EqualTo(expected));

            var pending = adapter.CaptureDetachedAsync("test.checkpoint", () => new(snapshot), CancellationToken.None);
            (bytes, ticks) = dispatcher.MeasurePending();
            workerBytes += bytes;
            workerTicks += ticks;
            Assert.That((await pending).Payload, Is.EqualTo(expected));
        }

        TestContext.Out.WriteLine($"Game-thread callback, {players} full-size character encodes: " +
            $"{baselineBytes:N0} -> {workerBytes:N0} B, " +
            $"{TimeSpan.FromSeconds((double)baselineTicks / Stopwatch.Frequency).TotalMilliseconds:F3} -> " +
            $"{TimeSpan.FromSeconds((double)workerTicks / Stopwatch.Frequency).TotalMilliseconds:F3} ms; " +
            $"payload={expected.Length:N0} chars. Native snapshot copying excluded.");
        Assert.That(workerBytes, Is.LessThan(baselineBytes / 10));
    }

    private static CharacterState CreateCharacter()
    {
        ItemState[] Slots(int count) => Enumerable.Range(0, count)
            .Select(i => new ItemState(i + 1, i + 1, 0, false)).ToArray();
        return new CharacterState
        {
            Version = 1, Life = 400, MaxLife = 400, Mana = 200, MaxMana = 200,
            Inventory = Slots(59), Armor = Slots(20), Dye = Slots(10), MiscEquips = Slots(5), MiscDyes = Slots(5),
            Piggy = Slots(40), Safe = Slots(40), Forge = Slots(40), VoidVault = Slots(40),
            Loadouts = Enumerable.Range(0, 3).Select(_ => new LoadoutState { Armor = Slots(20), Dye = Slots(10) }).ToArray()
        };
    }

    private sealed class ManualDispatcher : IGameThreadDispatcher
    {
        private Action? pending;
        public bool IsGameThreadKnown => true;
        public bool IsGameThread { get; private set; }
        public void AssertGameThread() => Assert.That(IsGameThread, Is.True);
        public bool TryPost(string name, Action action)
        {
            Assert.That((object?)pending, Is.Null);
            pending = action;
            return true;
        }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
        public void Run(Action action) => Measure(action);
        public void RunPending() => MeasurePending();
        public (long Bytes, long Ticks) MeasurePending()
        {
            Action action = pending ?? throw new InvalidOperationException("No queued action.");
            pending = null;
            return Measure(action);
        }
        public (long Bytes, long Ticks) Measure(Action action)
        {
            IsGameThread = true;
            try
            {
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                action();
                return (GC.GetAllocatedBytesForCurrentThread() - bytes, Stopwatch.GetTimestamp() - start);
            }
            finally { IsGameThread = false; }
        }
    }
}
