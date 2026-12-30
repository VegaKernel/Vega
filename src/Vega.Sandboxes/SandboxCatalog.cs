using static Vega.Contracts.Localization.VegaText;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes;

internal sealed class SandboxCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private readonly string path;
    public SandboxCatalog(string path) => this.path = Path.GetFullPath(path);

    public IReadOnlyList<SandboxDescriptor> Snapshot() => Read().Values.Select(entry => entry.ToDescriptor())
        .OrderBy(descriptor => descriptor.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();

    public bool TryGet(WorldId id, out SandboxDescriptor? descriptor)
    {
        descriptor = Read().GetValueOrDefault(id.Value)?.ToDescriptor();
        return descriptor is not null;
    }

    public void Add(SandboxDescriptor descriptor) => Update(entries => entries.Add(descriptor.WorldId.Value, CatalogEntry.From(descriptor)));

    public void Replace(SandboxDescriptor descriptor) => Update(entries =>
    {
        var previous = entries[descriptor.WorldId.Value];
        entries[descriptor.WorldId.Value] = CatalogEntry.From(descriptor) with { CurrentBuildProtection = previous.CurrentBuildProtection };
    });

    public void Remove(WorldId id) => Update(entries => entries.Remove(id.Value));

    public BuildProtectionState ReadProtection(WorldId id)
    {
        var entry = Read().GetValueOrDefault(id.Value) ?? throw new InvalidDataException(GetText("Sandbox descriptor is missing."));
        return (entry.CurrentBuildProtection ?? entry.InitialBuildProtection ?? new()).Validate();
    }

    public void WriteProtection(WorldId id, BuildProtectionState state) => Update(entries =>
    {
        var entry = entries.GetValueOrDefault(id.Value) ?? throw new InvalidDataException(GetText("Sandbox descriptor is missing."));
        entries[id.Value] = entry with { CurrentBuildProtection = state.Validate() };
    });

    private Dictionary<string, CatalogEntry> Read()
    {
        if (!File.Exists(path)) return [];
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            var entries = JsonSerializer.Deserialize<CatalogEntry[]>(input, JsonOptions) ?? throw new InvalidDataException(GetText("Sandbox catalog is empty."));
            return entries.ToDictionary(entry => entry.WorldId, StringComparer.Ordinal);
        }
        catch (JsonException ex) { throw new InvalidDataException(GetText($"Sandbox catalog '{path}' is invalid: {ex.Message}"), ex); }
    }

    private void Update(Action<Dictionary<string, CatalogEntry>> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var lease = LockForUpdate();
        var entries = Read();
        change(entries);
        string temporary = path + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, entries.Values, JsonOptions);
                output.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private FileStream LockForUpdate()
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 && elapsed.Elapsed < TimeSpan.FromSeconds(3))
            { Thread.Sleep(15); }
        }
    }

    private sealed record CatalogEntry(
        string WorldId,
        string DisplayName,
        string SourceWorldPath,
        string InstanceWorldPath,
        SandboxPersistenceMode Persistence,
        int PlayerCapacity,
        SandboxAccessMode AccessMode,
        string? AccessPermission,
        string[] AllowedAccounts,
        TimeSpan? IdleTimeToLive,
        SandboxSscMode SscMode,
        string[] EnabledModules,
        int ListenerPort,
        long Revision,
        DateTimeOffset CreatedAt,
        string TemplateRevision, BuildProtectionState? InitialBuildProtection = null, BuildProtectionState? CurrentBuildProtection = null,
        SandboxIsolationLevel IsolationLevel = SandboxIsolationLevel.Process, bool OwnsSourceTemplate = false, SandboxWorldGeneration? Generation = null,
        string[]? ServerPlugins = null)
    {
        public static CatalogEntry From(SandboxDescriptor descriptor) => new(
            descriptor.WorldId.Value,
            descriptor.DisplayName,
            descriptor.SourceWorldPath,
            descriptor.InstanceWorldPath,
            descriptor.Persistence,
            descriptor.PlayerCapacity,
            descriptor.Access.Mode,
            descriptor.Access.Permission,
            descriptor.Access.AllowedAccounts?.ToArray() ?? [],
            descriptor.IdleTimeToLive,
            descriptor.SscMode,
            descriptor.EnabledModules.ToArray(),
            descriptor.ListenerPort,
            descriptor.Revision,
            descriptor.CreatedAt,
            descriptor.TemplateRevision, descriptor.InitialBuildProtection, IsolationLevel: descriptor.IsolationLevel, OwnsSourceTemplate: descriptor.OwnsSourceTemplate,
            Generation: descriptor.Generation, ServerPlugins: descriptor.ServerPlugins?.ToArray());

        public SandboxDescriptor ToDescriptor() => new(
            new WorldId(WorldId),
            DisplayName,
            SourceWorldPath,
            InstanceWorldPath,
            Persistence,
            PlayerCapacity,
            new SandboxAccessPolicy(
                AccessMode,
                AccessPermission,
                new HashSet<string>(AllowedAccounts ?? [], StringComparer.OrdinalIgnoreCase)),
            IdleTimeToLive,
            SscMode,
            SandboxModulePlan.Names(EnabledModules ?? []),
            ListenerPort,
            Revision,
            CreatedAt,
            TemplateRevision) { InitialBuildProtection = (InitialBuildProtection ?? new()).Validate(), IsolationLevel = IsolationLevel,
                OwnsSourceTemplate = OwnsSourceTemplate, Generation = Generation,
                ServerPlugins = ServerPlugins is null ? null : SandboxModulePlan.Names(ServerPlugins) };
    }
}

internal sealed class SandboxMaterializer(
    string instancesRoot,
    int maximumInstanceMegabytes,
    Func<string, long>? availableFreeSpace = null)
{
    private readonly string root = EnsureRoot(instancesRoot);
    private readonly long maximumBytes = checked((long)maximumInstanceMegabytes * 1024 * 1024);

    public string InstancePath(WorldId worldId) =>
        Path.Combine(root, worldId.Value, "world.wld");

    public string PrepareGeneratedWorldPath(SandboxDescriptor descriptor)
    {
        string target = ValidateTarget(descriptor.InstanceWorldPath);
        if (File.Exists(target))
        {
            ValidateGeneratedWorldFile(target);
            return target;
        }
        string targetRoot = Path.GetPathRoot(target)!;
        const long required = 64L * 1024 * 1024;
        if ((availableFreeSpace?.Invoke(targetRoot) ?? new DriveInfo(targetRoot).AvailableFreeSpace) < required)
            throw new IOException(GetText($"Insufficient free space to stage sandbox world; {required} bytes are required."));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        return target;
    }

    public void ValidateGeneratedWorldFile(string target)
    {
        var info = new FileInfo(ValidateTarget(target));
        if (!info.Exists || info.Length <= 0) throw new InvalidDataException(GetText("Sandbox did not reach readiness."));
        if (info.Length > maximumBytes)
            throw new InvalidDataException(GetText($"World image is {info.Length} bytes and exceeds the {maximumBytes}-byte sandbox limit."));
    }

    public void ResetGenerated(SandboxDescriptor descriptor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string target = ValidateTarget(descriptor.InstanceWorldPath);
        if (!Directory.Exists(Path.GetDirectoryName(target))) return;
        // Preserve the previous save, but remove stale generated caches and pending replacements.
        File.Delete(Path.ChangeExtension(target, ".vworld"));
        File.Delete(target + ".pending-reset");
        File.Delete(target + ".bak");
        if (File.Exists(target)) File.Move(target, target + ".previous", overwrite: true);
    }

    public static string ComputeGenerationRevision(SandboxWorldGeneration generation) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(generation))).ToLowerInvariant();

    public async ValueTask<string> MaterializeAsync(
        WorldId worldId,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        ValidateWorldId(worldId);
        string source = ValidateSource(sourcePath);
        string target = InstancePath(worldId);
        if (File.Exists(target))
        {
            return target;
        }

        await PromoteCopyAsync(source, target, cancellationToken).ConfigureAwait(false);
        return target;
    }

    public async ValueTask ResetAsync(
        SandboxDescriptor descriptor,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        if (descriptor.Persistence == SandboxPersistenceMode.External)
        {
            throw new InvalidOperationException(GetText("Externally managed worlds cannot be reset by Vega."));
        }

        string source = ValidateSource(sourcePath);
        string target = ValidateTarget(descriptor.InstanceWorldPath);
        await PromoteCopyAsync(source, target, cancellationToken).ConfigureAwait(false);
    }

    public void Destroy(SandboxDescriptor descriptor)
    {
        if (descriptor.Persistence == SandboxPersistenceMode.External)
        {
            return;
        }

        string target = ValidateTarget(descriptor.InstanceWorldPath);
        string directory = Path.GetDirectoryName(target)!;
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, true);
        }
    }

    public static string ComputeRevision(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private async ValueTask PromoteCopyAsync(string source, string target, CancellationToken cancellationToken)
    {
        var sourceInfo = new FileInfo(source);
        if (sourceInfo.Length > maximumBytes)
        {
            throw new InvalidDataException(
                GetText($"World image is {sourceInfo.Length} bytes and exceeds the {maximumBytes}-byte sandbox limit."));
        }

        string targetRoot = Path.GetPathRoot(Path.GetFullPath(target))!;
        long requiredFreeSpace = checked(sourceInfo.Length + 64L * 1024 * 1024);
        long freeSpace = availableFreeSpace?.Invoke(targetRoot) ?? new DriveInfo(targetRoot).AvailableFreeSpace;
        if (freeSpace < requiredFreeSpace)
        {
            throw new IOException(
                GetText($"Insufficient free space to stage sandbox world; {requiredFreeSpace} bytes are required."));
        }

        string directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        string staging = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.staging");
        string backup = target + ".previous";
        try
        {
            await using (FileStream input = new(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
            await using (FileStream output = new(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
            {
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (File.Exists(target))
            {
                File.Replace(staging, target, backup, true);
            }
            else
            {
                File.Move(staging, target);
            }
        }
        finally
        {
            if (File.Exists(staging))
            {
                File.Delete(staging);
            }
        }
    }

    private string ValidateTarget(string path)
    {
        string resolved = Path.GetFullPath(path);
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(GetText("Sandbox instance path escapes the managed instance root."));
        }

        return resolved;
    }

    private static string ValidateSource(string path)
    {
        string resolved = Path.GetFullPath(path);
        if (!File.Exists(resolved) || !string.Equals(Path.GetExtension(resolved), ".wld", StringComparison.OrdinalIgnoreCase))
        {
            throw new FileNotFoundException(GetText("Sandbox source must be an existing .wld file."), resolved);
        }

        return resolved;
    }

    private static string EnsureRoot(string path)
    {
        string resolved = Path.GetFullPath(path);
        Directory.CreateDirectory(resolved);
        return resolved;
    }

    internal static void ValidateWorldId(WorldId worldId)
    {
        if (worldId == WorldId.Primary || string.IsNullOrWhiteSpace(worldId.Value) || worldId.Value.Length > 64 ||
            worldId.Value.Any(static value => !char.IsAsciiLetterOrDigit(value) && value is not '-' and not '_'))
        {
            throw new ArgumentException(GetText("Sandbox WorldId must contain 1-64 ASCII letters, digits, '-' or '_' and cannot be 'primary'."));
        }
    }
}
