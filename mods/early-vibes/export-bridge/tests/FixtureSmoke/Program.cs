using System.Reflection;
using System.Text.Json;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Versions;

namespace EarlyVibes.ExportBridge.FixtureSmoke;

internal static class Program
{
    private const string FixtureMount = "CUE4ParseFixtures/Content/";
    private const string ProjectContent = "IntoTheRadius2/Content/";
    private const string SearchPath = "/Game/Fixtures/Properties/DA_AllProperties.uasset";

    private static int Main(string[] args)
    {
        if (args.Length != 1 || !Directory.Exists(args[0]))
        {
            Console.Error.WriteLine("usage: FixtureSmoke <UE5_8/IoStore/Tagged fixture directory>");
            return 2;
        }

        TestUncompressed(Path.Combine(args[0], "Uncompressed"), Path.Combine(args[0], "global.utoc"));
        TestOodlePartitioned(Path.Combine(args[0], "OodlePartitioned"), Path.Combine(args[0], "global.utoc"));
        Console.WriteLine("Official CUE4Parse NuGet fixture smoke passed (Bridge search/path/raw + partition metadata).");
        return 0;
    }

    private static void TestUncompressed(string containerDirectory, string globalToc)
    {
        using var provider = Open(containerDirectory, globalToc);
        Check(provider.Mount() == 1, "Uncompressed fixture should mount exactly one content VFS.");
        CheckGlobalMetadata(provider);
        var mappedPath = TestBridgeSearchAndRequest(provider);

        if (!provider.Files.TryGetValue(ToFixturePath(mappedPath), out var package) || !package.IsUePackage)
            throw new InvalidOperationException($"Bridge request did not resolve to the fixture package: {mappedPath}");

        var packageFiles = new List<GameFile> { package };
        if (package is FIoStoreEntry entry && !entry.IsOptionalSegmentPackage &&
            provider.Files.TryGetOptionalSegmentPackage(entry.ChunkId.AsPackageId(), out var optional))
            packageFiles.Add(optional);
        var allowed = new List<GameFile>();
        foreach (var item in packageFiles)
        {
            allowed.Add(item);
            provider.Files.FindPayloads(item, out var uexp, out var ubulks, out var uptnls, cookedIndexLookup: true);
            if (uexp is not null) allowed.Add(uexp);
            allowed.AddRange(ubulks);
            allowed.AddRange(uptnls);
        }

        var exports = provider.SavePackage(package);
        var expectedSizes = allowed.ToDictionary(file => file.Path, file => file.Size, StringComparer.OrdinalIgnoreCase);
        Check(exports.Keys.Contains(package.Path, StringComparer.OrdinalIgnoreCase) && exports.Count == expectedSizes.Count &&
            exports.All(pair => expectedSizes.TryGetValue(pair.Key, out var size) && pair.Value.LongLength == size),
            "Raw package members did not match CUE4Parse's package/sidecar inventory.");
        Check(exports.Values.Sum(bytes => (long)bytes.Length) <= 64L * 1024 * 1024,
            "Fixture package exceeded the Bridge export budget.");
        Console.WriteLine($"Uncompressed: files={provider.Files.Count}, rawMembers={exports.Count}, " +
            $"rawBytes={exports.Values.Sum(bytes => (long)bytes.Length)}, request={mappedPath}.");
    }

    private static void TestOodlePartitioned(string containerDirectory, string globalToc)
    {
        using var provider = Open(containerDirectory, globalToc);
        var readers = provider.UnloadedVfs.OfType<IoStoreReader>().ToArray();
        var main = readers.Single(reader => !Path.GetFileName(reader.Name)
            .Equals("global.utoc", StringComparison.OrdinalIgnoreCase));
        Check(main.TocResource.Header.PartitionCount == 5, "OodlePartitioned fixture should declare five UCAS partitions.");
        Check(provider.Mount() == 1, "Partitioned fixture should mount exactly one content VFS.");
        CheckGlobalMetadata(provider);
        var mappedPath = TestBridgeSearchAndRequest(provider);
        Check(provider.Files.ContainsKey(ToFixturePath(mappedPath)),
            "Bridge search result did not round-trip to the partitioned fixture file index.");
        Console.WriteLine($"OodlePartitioned metadata: partitions={main.TocResource.Header.PartitionCount}, " +
            $"files={provider.Files.Count}; payload decoding intentionally not exercised.");
    }

    private static DefaultFileProvider Open(string containerDirectory, string globalToc)
    {
        var provider = new DefaultFileProvider(containerDirectory, SearchOption.TopDirectoryOnly,
            new VersionContainer(EGame.GAME_IntotheRadius2), StringComparer.OrdinalIgnoreCase);
        try
        {
            provider.Initialize();
            provider.RegisterVfs(globalToc);
            return provider;
        }
        catch
        {
            provider.Dispose();
            throw;
        }
    }

    private static void CheckGlobalMetadata(DefaultFileProvider provider)
    {
        var global = provider.GlobalData ?? throw new InvalidOperationException("CUE4Parse did not load global.utoc data.");
        var mounted = provider.MountedVfs.ToArray();
        Check(mounted.Length == 1 && mounted.All(vfs => !Path.GetFileName(vfs.Name)
                .Equals("global.utoc", StringComparison.OrdinalIgnoreCase)) &&
            global.GlobalNameMap.Length == 34_639 && global.ScriptObjectEntriesMap.Count == 36_979,
            "Unexpected global metadata or MountedVfs state.");
    }

    private static string TestBridgeSearchAndRequest(DefaultFileProvider provider)
    {
        var assembly = Assembly.Load("EarlyVibes.ExportBridge");
        var gameType = assembly.GetType("EarlyVibes.GameSource", throwOnError: true)!;
        var itr2 = Enum.Parse(gameType, "Itr2");
        var searchType = assembly.GetType("EarlyVibes.AssetSearch", throwOnError: true)!;
        var searchCtor = searchType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(ctor => ctor.GetParameters().Length == 4);
        var search = searchCtor.Invoke(["DA_AllProperties", "/Game/Fixtures/Properties/", 0, 10]);
        var files = provider.Files.Values.Select(file =>
        {
            var path = file.Path.StartsWith(FixtureMount, StringComparison.OrdinalIgnoreCase)
                ? ProjectContent + file.Path[FixtureMount.Length..]
                : file.Path;
            return (Path: path, file.Size);
        }).ToArray();
        var stockAssetsType = assembly.GetType("EarlyVibes.StockAssets", throwOnError: true)!;
        var makeIndex = stockAssetsType.GetMethod("MakeAssetIndex", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException("Bridge StockAssets.MakeAssetIndex was not found.");
        var indexBytes = (byte[]?)makeIndex.Invoke(null, [itr2, search, files])
            ?? throw new InvalidOperationException("Bridge asset search returned no index bytes.");
        using (var index = JsonDocument.Parse(indexBytes))
        {
            var assets = index.RootElement.GetProperty("assets");
            Check(assets.GetArrayLength() == 1 && assets[0].GetProperty("path").GetString() == SearchPath &&
                assets[0].GetProperty("kind").GetString() == "unreal-package",
                "Bridge search did not return the canonical fixture package path.");
        }

        var requestType = assembly.GetType("EarlyVibes.AssetRequest", throwOnError: true)!;
        var requestCtor = requestType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(ctor => ctor.GetParameters().Length == 3);
        var request = requestCtor.Invoke([SearchPath, "raw", itr2]);
        var mountedPath = (string?)requestType.GetProperty("MountedPath", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(request) ?? throw new MissingMemberException("Bridge AssetRequest.MountedPath was not found.");
        Check(mountedPath == ProjectContent + "Fixtures/Properties/DA_AllProperties.uasset",
            $"Bridge request mapped to an unexpected mounted path: {mountedPath}");
        return mountedPath;
    }

    private static string ToFixturePath(string mountedPath) =>
        FixtureMount + mountedPath[ProjectContent.Length..];

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
