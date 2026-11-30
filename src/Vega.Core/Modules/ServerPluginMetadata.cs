using static Vega.Contracts.Localization.VegaText;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.Versioning;
using Vega.Contracts.Modules;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal static class ServerPluginMetadata
{
    // Returns false for a dependency DLL. Invalid plugin declarations are reported to the operator.
    internal static bool ValidateIfPlugin(MetadataReader metadata, string path)
    {
        if (!ReferencesPluginContract(metadata)) return false;
        string? targetFramework = null;
        foreach (CustomAttributeHandle handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            CustomAttribute attribute = metadata.GetCustomAttribute(handle);
            if (!IsAttribute(metadata, attribute.Constructor, "System.Runtime.Versioning", nameof(TargetFrameworkAttribute)))
                continue;

            BlobReader value = metadata.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() == 1)
                targetFramework = value.ReadSerializedString();
            break;
        }

        ValidateTargetFramework(targetFramework, Path.GetFileName(path));
        return true;
    }

    private static bool ReferencesPluginContract(MetadataReader metadata)
    {
        foreach (TypeReferenceHandle handle in metadata.TypeReferences)
        {
            TypeReference reference = metadata.GetTypeReference(handle);
            bool referencesModuleContract =
                metadata.StringComparer.Equals(reference.Namespace, "Vega.Contracts.Modules") &&
                metadata.StringComparer.Equals(reference.Name, nameof(IHotReloadableVegaModule));
            bool referencesPluginSdk =
                metadata.StringComparer.Equals(reference.Namespace, "Vega.PluginSdk") &&
                metadata.StringComparer.Equals(reference.Name, nameof(VegaPlugin));
            if (referencesModuleContract || referencesPluginSdk)
            {
                return true;
            }
        }

        return false;
    }

    internal static void ValidateApiVersion(MetadataReader metadata, Type pluginType, string fileName)
    {
        var handle = (TypeDefinitionHandle)MetadataTokens.EntityHandle(pluginType.MetadataToken);
        Version? declared = null;
        foreach (var attributeHandle in metadata.GetTypeDefinition(handle).GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(attributeHandle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var parent = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
            if (!AttributeTypeMatches(metadata, type, "Vega.PluginSdk", nameof(ApiVersionAttribute)) ||
                type.ResolutionScope.Kind != HandleKind.AssemblyReference ||
                !metadata.StringComparer.Equals(metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name, "Vega.PluginSdk"))
                continue;

            var blob = metadata.GetBlobReader(attribute.Value);
            if (declared is not null || blob.RemainingBytes != 12 || blob.ReadUInt16() != 1)
                throw new InvalidOperationException(GetText($"Server plugin '{fileName}' has an invalid or duplicate plugin API version declaration."));
            int major = blob.ReadInt32(), minor = blob.ReadInt32();
            if (major < 0 || minor < 0 || blob.ReadUInt16() != 0)
                throw new InvalidOperationException(GetText($"Server plugin '{fileName}' has an invalid plugin API version declaration."));
            declared = new Version(major, minor);
        }

        if (declared is null)
            throw new InvalidOperationException(GetText($"Plugin class '{pluginType.FullName}' must declare [ApiVersion({ApiVersionAttribute.Current.Major}, {ApiVersionAttribute.Current.Minor})]."));
        if (declared != ApiVersionAttribute.Current)
            throw new InvalidOperationException(GetText($"Plugin '{fileName}' requires API {declared}. This host supports API {ApiVersionAttribute.Current}."));
    }

    private static void ValidateTargetFramework(string? targetFramework, string fileName)
    {
        string? hostTargetFramework = typeof(ServerPluginMetadata).Assembly
            .GetCustomAttribute<TargetFrameworkAttribute>()?
            .FrameworkName;
        if (string.IsNullOrWhiteSpace(targetFramework) || string.IsNullOrWhiteSpace(hostTargetFramework))
        {
            throw new InvalidOperationException(
                GetText($"Server plugin '{fileName}' does not declare a target framework that Vega can validate."));
        }

        FrameworkName pluginFramework;
        FrameworkName hostFramework;
        try
        {
            pluginFramework = new FrameworkName(targetFramework);
            hostFramework = new FrameworkName(hostTargetFramework);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                GetText($"Server plugin '{fileName}' declares invalid target framework '{targetFramework}'."),
                ex);
        }

        if (!string.Equals(pluginFramework.Identifier, hostFramework.Identifier, StringComparison.OrdinalIgnoreCase) ||
            pluginFramework.Version > hostFramework.Version)
        {
            throw new InvalidOperationException(
                GetText($"Server plugin '{fileName}' targets '{targetFramework}', but this Vega host targets ") +
                GetText($"'net{hostFramework.Version.Major}.{hostFramework.Version.Minor}'. Rebuild the plugin for the host ") +
                GetText("framework or an earlier compatible .NETCoreApp target."));
        }
    }

    private static bool IsAttribute(MetadataReader metadata, EntityHandle constructor, string expectedNamespace, string expectedName)
    {
        EntityHandle declaringType = constructor.Kind switch
        {
            HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            _ => default
        };

        return declaringType.Kind switch
        {
            HandleKind.TypeReference => AttributeTypeMatches(metadata, metadata.GetTypeReference((TypeReferenceHandle)declaringType), expectedNamespace, expectedName),
            HandleKind.TypeDefinition => AttributeTypeMatches(metadata, metadata.GetTypeDefinition((TypeDefinitionHandle)declaringType), expectedNamespace, expectedName),
            _ => false
        };
    }

    private static bool AttributeTypeMatches(MetadataReader metadata, TypeReference type, string expectedNamespace, string expectedName) =>
        metadata.StringComparer.Equals(type.Namespace, expectedNamespace) && metadata.StringComparer.Equals(type.Name, expectedName);

    private static bool AttributeTypeMatches(MetadataReader metadata, TypeDefinition type, string expectedNamespace, string expectedName) =>
        metadata.StringComparer.Equals(type.Namespace, expectedNamespace) && metadata.StringComparer.Equals(type.Name, expectedName);
}
