using System.Reflection;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Plugins;
using Xunit;

namespace UniqueSingles.Test;

/// <summary>
/// Reflection-based smoke tests to verify the plugin assembly exports the core
/// Lidarr integration contracts needed for discovery.
/// </summary>
public class AssemblySmokeTests
{
    // LidarrAssemblyVersion from Directory.Build.props, carried as test-assembly metadata
    // (see UniqueSingles.Test.csproj), so a build against another Lidarr checks that version.
    private static readonly Version SupportedLidarrVersion = Version.Parse(
        typeof(AssemblySmokeTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "LidarrAssemblyVersion").Value!);

    [Fact]
    public void Assembly_ContainsCommandSubclass()
    {
        var assembly = typeof(UniqueSinglesScanCommand).Assembly;

        var commandTypes = assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(Command).IsAssignableFrom(t))
            .ToList();

        Assert.NotEmpty(commandTypes);
        Assert.Contains(commandTypes, t => t.Name.Contains("ScanCommand", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(commandTypes, t => t == typeof(UniqueSinglesClearRemonitorCommand));
    }

    [Fact]
    public void Assembly_ContainsClearRemonitorCommandExecutor_WithoutAddingScheduledTask()
    {
        var assembly = typeof(UniqueSinglesClearRemonitorCommand).Assembly;
        var executeInterface = typeof(IExecute<UniqueSinglesClearRemonitorCommand>);

        var executorTypes = assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && executeInterface.IsAssignableFrom(t))
            .ToList();

        var executor = Assert.Single(executorTypes);
        Assert.Equal(typeof(UniqueSinglesClearRemonitorCommandService), executor);
        Assert.False(typeof(NzbDrone.Core.Plugins.Scheduling.IProvideScheduledTask).IsAssignableFrom(executor));

        // UniqueSinglesScanTask must remain the sole scheduled task provider in the plugin assembly.
        var scheduledProviders = assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(NzbDrone.Core.Plugins.Scheduling.IProvideScheduledTask).IsAssignableFrom(t))
            .ToList();
        Assert.Equal(new[] { typeof(UniqueSinglesScanTask) }, scheduledProviders);
    }

    [Fact]
    public void Assembly_ContainsExecuteInterfaceImplementation()
    {
        var assembly = typeof(UniqueSinglesScanCommand).Assembly;

        var commandType = assembly.GetTypes()
            .FirstOrDefault(t => t.Name == "UniqueSinglesScanCommand");

        Assert.NotNull(commandType);

        var executeInterfaceType = typeof(IExecute<>);
        var executorTypes = assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract)
            .Where(t => t.GetInterfaces()
                .Any(i => i.IsGenericType &&
                          i.GetGenericTypeDefinition() == executeInterfaceType &&
                          i.GetGenericArguments()[0] == commandType))
            .ToList();

        Assert.NotEmpty(executorTypes);
        Assert.Contains(executorTypes, t => t.Name.Contains("UniqueSinglesScanTask", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Assembly_ExportsConcretePluginRootWithExpectedMetadata()
    {
        var assembly = typeof(UniqueSinglesScanCommand).Assembly;

        var pluginRoots = assembly.GetExportedTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t))
            .ToList();

        var pluginType = Assert.Single(pluginRoots);
        Assert.Equal(typeof(UniqueSinglesPlugin), pluginType);

        var plugin = Assert.IsType<UniqueSinglesPlugin>(Activator.CreateInstance(pluginType));
        Assert.Equal(UniqueSinglesPlugin.DisplayName, plugin.Name);
        Assert.Equal(UniqueSinglesPlugin.RepositoryOwner, plugin.Owner);
        Assert.Equal(UniqueSinglesPlugin.RepositoryUrl, plugin.GithubUrl);
        Assert.Equal("Lidarr.Plugin.UniqueSingles", assembly.GetName().Name);
    }

    [Fact]
    public void Assembly_ReferencesSupportedLidarrAssemblyVersions()
    {
        var assembly = typeof(UniqueSinglesScanCommand).Assembly;
        var references = assembly.GetReferencedAssemblies()
            .Where(reference => reference.Name is "Lidarr.Core" or "Lidarr.Common")
            .ToDictionary(reference => reference.Name!, reference => reference.Version);

        Assert.Equal(SupportedLidarrVersion, references["Lidarr.Core"]);
        Assert.Equal(SupportedLidarrVersion, references["Lidarr.Common"]);
        Assert.DoesNotContain(references.Values, version => version?.Major == 10);
    }

    [Theory]
    [InlineData("Lidarr.Core")]
    [InlineData("Lidarr.Common")]
    [InlineData("Lidarr.Http")]
    [InlineData("Lidarr.Api.V1")]
    public void LoadedLidarrAssemblies_AreSupportedVersion(string assemblyName)
    {
        // The plugin only compiles against Core and Common, but Http and Api.V1 are also
        // referenced by the build; all four must be the pinned release (see
        // LidarrReferences.targets, which enforces the same at build time).
        var loaded = System.Reflection.Assembly.Load(new System.Reflection.AssemblyName(assemblyName));

        Assert.Equal(SupportedLidarrVersion, loaded.GetName().Version);
    }

    [Fact]
    public void Plugin_InstalledVersion_MatchesInformationalVersion()
    {
        // Lidarr compares InstalledVersion with the latest release tag to decide whether an
        // update is available. If InformationalVersion cannot be parsed (for example a
        // "+<commit>" suffix), Lidarr falls back to the assembly version and can report the
        // wrong installed version.
        var assembly = typeof(UniqueSinglesPlugin).Assembly;
        var informationalVersion = assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>()
            .Single()
            .InformationalVersion;

        var parsed = PluginVersion.Parse(informationalVersion);

        Assert.NotNull(parsed);
        Assert.Equal(parsed, new UniqueSinglesPlugin().InstalledVersion);
    }
    [Fact]
    public void Assembly_VersionsMatchExpectedReleaseWhenProvided()
    {
        var expected = Environment.GetEnvironmentVariable("EXPECTED_PLUGIN_VERSION");
        if (string.IsNullOrEmpty(expected))
        {
            return;
        }

        var assembly = typeof(UniqueSinglesPlugin).Assembly;
        Assert.Equal(Version.Parse(expected), assembly.GetName().Version);
        Assert.Equal(expected, assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyFileVersionAttribute), false)
            .Cast<System.Reflection.AssemblyFileVersionAttribute>().Single().Version);
        Assert.Equal(expected, assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion);
        Assert.Equal(PluginVersion.Parse(expected), new UniqueSinglesPlugin().InstalledVersion);
    }

}
