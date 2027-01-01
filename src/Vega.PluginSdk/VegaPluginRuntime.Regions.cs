using System.Runtime.CompilerServices;
using System.Collections.Frozen;
using Vega.Contracts.Modules;
using Vega.Contracts.Players;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

internal sealed class RegionSnapshotUnavailableException() : InvalidOperationException("Region data is temporarily unavailable.");

internal static partial class VegaPluginRuntime
{
    private sealed class PluginRegions(IPluginWorldContext context) : IPluginRegions
    {
        public IPluginRegionEvents Events => context.WorldEvents;

        public IRegionEnvironment CreateEnvironment()
        {
            ObjectDisposedException.ThrowIf(!context.IsActive, context);
            var environment = context.WorldServices.CreateRegionEnvironment?.Invoke()
                ?? throw new NotSupportedException("Region effects are not available in this world.");
            try { return context.Track(environment); }
            catch { environment.Dispose(); throw; }
        }

        public bool IsAvailable => context.WorldServices.Regions is not null;

        private (IReadOnlyList<RegionSnapshot> Snapshot, WorldId World) RequireRegions()
        {
            var current = context.WorldServices;
            var regions = current.Regions ?? throw new NotSupportedException("Region snapshots are unavailable in this host.");
            // Policies run on the game thread. Missing data cannot mean unprotected terrain.
            if (!regions.TrySnapshotRegions(current.WorldId, out var snapshot)) throw new RegionSnapshotUnavailableException();
            return (snapshot, current.WorldId);
        }

        public IReadOnlyList<RegionSnapshot> Snapshot()
        {
            var (snapshot, world) = RequireRegions();
            return Array.AsReadOnly(snapshot.Where(region => region.WorldId == world).Select(Detach).ToArray());
        }

        public RegionSnapshot? FindByName(string name) =>
            string.IsNullOrWhiteSpace(name) ? null : Find(null, name.Trim());

        public RegionSnapshot? FindById(int id) => Find(id, null);

        private RegionSnapshot? Find(int? id, string? name)
        {
            var (snapshot, world) = RequireRegions();
            for (int i = 0; i < snapshot.Count; i++)
            {
                var region = snapshot[i];
                if (region.WorldId == world && (id.HasValue ? region.Id == id.Value : region.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    return Detach(region);
            }
            return null;
        }

        public RegionSnapshot? FindTop(int tileX, int tileY)
        {
            var (snapshot, world) = RequireRegions();
            var region = RegionSnapshot.TopAt(snapshot, tileX, tileY);
            if (region is not null && region.WorldId != world)
                region = RegionSnapshot.TopAt(snapshot.Where(r => r.WorldId == world).ToArray(), tileX, tileY);
            return region is null ? null : Detach(region);
        }

        public IReadOnlyList<RegionSnapshot> FindContaining(int tileX, int tileY)
        {
            var (snapshot, world) = RequireRegions();
            List<RegionSnapshot>? matches = null;
            for (int i = 0; i < snapshot.Count; i++)
            {
                var region = snapshot[i];
                if (region.WorldId == world && region.Contains(tileX, tileY))
                    (matches ??= []).Add(Detach(region));
            }
            if (matches is null) return Array.Empty<RegionSnapshot>();
            matches.Sort(static (left, right) =>
            {
                int priority = right.Priority.CompareTo(left.Priority);
                if (priority != 0) return priority;
                int area = ((long)left.Width * left.Height).CompareTo((long)right.Width * right.Height);
                return area != 0 ? area : left.Id.CompareTo(right.Id);
            });
            return matches.AsReadOnly();
        }

        public ValueTask<bool> CanBuildAsync(PluginPlayer player, SceneBounds bounds, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(player);
            var current = context.WorldServices;
            if (player.WorldId != current.WorldId || player.SessionId is null || current.Regions is null || current.Tiles is not { } tiles)
                return ValueTask.FromResult(false);
            return context.RunWorldOperation((tiles, player.Snapshot, bounds),
                static (state, token) => state.tiles.CanBuildAsync(state.Snapshot, state.bounds, token), cancellationToken);
        }

        public ValueTask<RegionMutationResult> CreateAsync(string name, int x, int y, int width, int height, int priority = 0,
            string? owner = null, CancellationToken cancellationToken = default) =>
            CreateCoreAsync(name, x, y, width, height, priority, owner, false, cancellationToken);

        public ValueTask<RegionMutationResult> CreateExclusiveAsync(string name, int x, int y, int width, int height, int priority = 0,
            string? owner = null, CancellationToken cancellationToken = default) =>
            CreateCoreAsync(name, x, y, width, height, priority, owner, true, cancellationToken);

        private async ValueTask<RegionMutationResult> CreateCoreAsync(string name, int x, int y, int width, int height, int priority,
            string? owner, bool exclusive, CancellationToken cancellationToken)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            if (current.Regions is null) return Unavailable();
            if (!await ValidBoundsAsync(current, x, y, width, height, cancellationToken).ConfigureAwait(false))
                return new(false, "region.invalid-bounds");
            return DetachResult(current.WorldId, await context.RunWorldOperation(bound => exclusive
                ? current.Regions.CreateExclusiveAsync(current.WorldId, name, x, y, width, height, priority, owner, Actor(context), bound)
                : current.Regions.CreateAsync(current.WorldId, name, x, y, width, height, priority, owner, Actor(context), bound),
                cancellationToken).ConfigureAwait(false));
        }

        public async ValueTask<RegionMutationResult> UpdateAsync(RegionSnapshot expected, RegionUpdate update, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(expected);
            ArgumentNullException.ThrowIfNull(update);
            VegaPluginRuntimeServices current = context.WorldServices;
            if (current.Regions is null) return Unavailable();
            if (expected.WorldId != current.WorldId) return WrongWorld();
            if ((update.Flag is null) != (update.FlagValue is null) || (update.ClearOwner && update.Owner is not null))
                return new(false, "region.invalid-update");
            if (update.X is not null || update.Y is not null || update.Width is not null || update.Height is not null)
            {
                // Derive geometry from the trusted current snapshot, not a record fabricated by the plugin.
                if (!current.Regions.TrySnapshotRegions(current.WorldId, out var snapshot)) return Unavailable();
                RegionSnapshot? actual = snapshot.FirstOrDefault(x =>
                    x.WorldId == current.WorldId && x.Id == expected.Id && x.Name.Equals(expected.Name, StringComparison.OrdinalIgnoreCase));
                if (actual is null) return new(false, "region.identity-conflict");
                if (actual.Revision != expected.Revision) return new(false, "region.revision-conflict", Detach(actual));
                if (!await ValidBoundsAsync(current, update.X ?? actual.X, update.Y ?? actual.Y, update.Width ?? actual.Width,
                        update.Height ?? actual.Height, cancellationToken).ConfigureAwait(false)) return new(false, "region.invalid-bounds");
            }
            return DetachResult(current.WorldId, await context.RunWorldOperation(bound => current.Regions.UpdateAsync(expected, update, Actor(context), bound), cancellationToken).ConfigureAwait(false));
        }

        public async ValueTask<RegionMutationResult> RenameAsync(RegionSnapshot expected, string newName, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(expected);
            VegaPluginRuntimeServices current = context.WorldServices;
            if (current.Regions is null) return Unavailable();
            if (expected.WorldId != current.WorldId) return WrongWorld();
            return DetachResult(current.WorldId, await context.RunWorldOperation(bound => current.Regions.RenameAsync(expected, newName, Actor(context), bound), cancellationToken).ConfigureAwait(false));
        }

        public async ValueTask<RegionMutationResult> SetAccessAsync(RegionSnapshot expected, RegionAccessKind kind, string subject, bool enabled,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(expected);
            VegaPluginRuntimeServices current = context.WorldServices;
            if (current.Regions is null) return Unavailable();
            if (expected.WorldId != current.WorldId) return WrongWorld();
            return DetachResult(current.WorldId, await context.RunWorldOperation(bound => current.Regions.SetAccessAsync(expected, kind, subject, enabled, Actor(context), bound), cancellationToken).ConfigureAwait(false));
        }

        public async ValueTask<RegionMutationResult> DeleteAsync(RegionSnapshot expected, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(expected);
            VegaPluginRuntimeServices current = context.WorldServices;
            if (current.Regions is null) return Unavailable();
            if (expected.WorldId != current.WorldId) return WrongWorld();
            return DetachResult(current.WorldId, await context.RunWorldOperation(bound => current.Regions.DeleteAsync(expected, Actor(context), bound), cancellationToken).ConfigureAwait(false));
        }

        private async ValueTask<bool> ValidBoundsAsync(VegaPluginRuntimeServices current, int x, int y, int width, int height, CancellationToken token)
        {
            if (x < 0 || y < 0 || width <= 0 || height <= 0) return false;
            var world = current.Environment is null ? null : await context.RunWorldOperation(bound => current.Environment.CaptureAsync(current.WorldId, bound), token).ConfigureAwait(false);
            return world is not null && world.WorldId == current.WorldId && (long)x + width <= world.WidthTiles && (long)y + height <= world.HeightTiles;
        }

        private static RegionMutationResult WrongWorld() => new(false, "region.wrong-world");
        private static RegionMutationResult Unavailable() => new(false, "region.mutation-unavailable");
        private static RegionMutationResult DetachResult(WorldId world, RegionMutationResult value) => value with
        {
            Before = value.Before is { } before && before.WorldId == world ? Detach(before) : null,
            After = value.After is { } after && after.WorldId == world ? Detach(after) : null
        };

        private static RegionSnapshot Detach(RegionSnapshot region) => region with
        {
            Members = region.Members.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            Groups = region.Groups.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            Flags = region.Flags.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
        };
    }
}
