using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EarlyVibes;

internal static class SelfTest
{
    private const string Asset = "/Game/ITR2/BPs/Misc/Environment/BP_Environment_Ash.uasset";
    private const string Mounted = "IntoTheRadius2/Content/ITR2/BPs/Misc/Environment/BP_Environment_Ash.uasset";

    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("EV-bridge-test-").FullName;
        try
        {
            var queue = Path.Combine(root, "queue");
            var inbox = Directory.CreateDirectory(Path.Combine(queue, "inbox")).FullName;
            var outbox = Directory.CreateDirectory(Path.Combine(queue, "outbox")).FullName;
            var state = Path.Combine(root, "state");
            var manifest = Path.Combine(root, "appmanifest_2307350.acf");
            SetBuild("12345678");
            var paks = Directory.CreateDirectory(Path.Combine(root, "game", "IntoTheRadius2", "Content", "Paks")).FullName;
            WriteEaToc(paks, EaSource.BaseToc, marker: 0x5a);
            var cfg = new BridgeConfig(paks, manifest, queue, null, null, null);
            var configPath = Path.Combine(root, "install", "bridge.json");
            var localOodle = Path.Combine(root, "codec dir", "oo2core_9_win64.dll");
            foreach (var path in new[] { null, "", " ", localOodle })
            {
                var parsed = BridgeConfig.Parse(JsonSerializer.Serialize(cfg with { OodleLibrary = path }, QueueRunner.JsonOptions));
                Check(parsed.OodleLibrary == (path == localOodle ? localOodle : null), "Optional Oodle path decoded incorrectly");
                QueueRunner.ValidateConfig(parsed, configPath);
            }
            try
            {
                QueueRunner.ValidateConfig(cfg with { OodleLibrary = Path.Combine(inbox, "oo2core_9_win64.dll") }, configPath);
                throw new Exception("A codec from the queue was accepted");
            }
            catch (BridgeException ex) when (ex.Message == "oodle-must-be-local") { }

            var opens = 0;
            RunQueue();
            Check(opens == 0, "Idle queue mounted game data");

            var valid = Job("test-valid");
            var asset = Request.Parse("test-valid.json", Encoding.UTF8.GetBytes(valid)).Assets.Single();
            Check(asset.Path == Asset && asset.MountedPath == Mounted && asset.Raw && asset.Properties,
                "Valid asset path did not parse");
            Check(!Request.IsId("nul"), "Windows reserved name was accepted");
            foreach (var invalid in new[]
            {
                valid.Replace(Asset, "C:/Windows/a.uasset"),
                valid.Replace(Asset, "/Game/ITR2/../a.uasset"),
                valid.Replace(Asset, "/Game/ITR2/*.uasset"),
                valid.Replace(".uasset", ".umap"),
                valid.Replace("\"version\":1", "\"version\":1,\"command\":\"ignored\""),
                valid.Replace("\"version\":1", "\"version\":1,\"version\":1"),
                valid.Replace("\"export\":\"both\"", "\"export\":\"arbitrary\""),
                Job("wrong-name")
            })
            {
                try { Request.Parse("test-valid.json", Encoding.UTF8.GetBytes(invalid)); }
                catch (FormatException) { continue; }
                throw new Exception("Invalid request was accepted");
            }

            var genericAssetJob = JsonSerializer.Serialize(new
            {
                version = 1, id = "generic-asset-test", game = "itr2",
                assets = new[] { new { path = "/Game/Art/Shared/T_Forest_Detail.wem", export = "raw" } }
            });
            var genericAsset = Request.Parse("generic-asset-test.json", Encoding.UTF8.GetBytes(genericAssetJob)).Assets.Single();
            Check(genericAsset.MountedPath == "IntoTheRadius2/Content/Art/Shared/T_Forest_Detail.wem" && genericAsset.Raw &&
                !genericAsset.Properties, "A non-package content asset was not routed as Raw");
            Check(new AssetRequest("/Engine/EditorResources/S_Actor.uasset", "properties").MountedPath ==
                "Engine/Content/EditorResources/S_Actor.uasset", "Engine asset path was not mounted");
            Check(new AssetRequest("/Game/Plugins/VR/Content/UI/BP_VRMenu.uasset", "raw").MountedPath ==
                "IntoTheRadius2/Plugins/VR/Content/UI/BP_VRMenu.uasset", "Plugin asset path was not mounted");
            var searchJob = JsonSerializer.Serialize(new
            {
                version = 1, id = "asset-search-test", game = "itr2",
                search = new { query = " Fragment   Invisible ", limit = 20 }
            });
            var searchRequest = Request.Parse("asset-search-test.json", Encoding.UTF8.GetBytes(searchJob));
            Check(searchRequest.Search is { Query: "Fragment   Invisible", Limit: 20, Offset: 0 } &&
                searchRequest.Assets.Length == 0, "Generic asset search did not parse");
            var browseJob = JsonSerializer.Serialize(new
            {
                version = 1, id = "asset-browse-test",
                search = new { pathPrefix = "/Game/ITR2/Characters", offset = 5 }
            });
            var browseRequest = Request.Parse("asset-browse-test.json", Encoding.UTF8.GetBytes(browseJob));
            Check(browseRequest.Search is { Query: null, PathPrefix: "/Game/ITR2/Characters/", Offset: 5, Limit: Request.DefaultSearchLimit },
                "Prefix-only asset browsing did not parse");
            foreach (var invalidSearch in new[]
            {
                searchJob.Replace("\"limit\":20", "\"limit\":501"),
                searchJob.Replace("\"limit\":20", "\"limit\":-1"),
                JsonSerializer.Serialize(new { version = 1, id = "asset-search-test", search = new { query = " " } }),
                browseJob.Replace("/Game/ITR2/Characters", "C:/Windows"),
                searchJob.Replace("\"search\":{", "\"search\":{\"command\":\"run\", ")
            })
            {
                try { Request.Parse("asset-search-test.json", Encoding.UTF8.GetBytes(invalidSearch)); }
                catch (FormatException) { continue; }
                throw new Exception("Invalid generic search was accepted");
            }
            var queryAndAssets = searchJob.Replace("\"search\":", "\"assets\":[{\"path\":\"" + Asset +
                "\",\"export\":\"raw\"}],\"search\":");
            ExpectInvalid("asset-search-test", queryAndAssets);
            TestGenericAssetDiscovery();
            TestContainerDiscovery();

            Put("test-too-long", new string(' ', Request.MaxRequestBytes + 1));
            File.SetLastWriteTimeUtc(Path.Combine(inbox, "test-too-long.json"), DateTime.UtcNow.AddMinutes(-2));
            RunQueue();
            Check(opens == 0 && File.Exists(Path.Combine(outbox, "test-too-long.rejected.json")),
                "Oversize request mounted game data");

            Put("test-wrong", Job("test-wrong", "12345679"));
            RunQueue();
            Check(opens == 0 && File.Exists(Path.Combine(outbox, "test-wrong.rejected.json")),
                "Build mismatch mounted game data");

            Put("test-valid", valid);
            RunQueue();
            var zipFile = Path.Combine(outbox, "test-valid.zip");
            using (var z = ZipFile.OpenRead(zipFile))
            {
                Check(z.Entries.Count == 3, "Unexpected archive scope");
                using var member = z.GetEntry("manifest.json")!.Open();
                using var json = JsonDocument.Parse(member);
                var result = json.RootElement;
                Check(result.GetProperty("status").GetString() == "ok", "False export failure");
                Check(result.GetProperty("buildId").GetString() == "12345678", "Wrong build ID");
                var files = result.GetProperty("files");
                Check(files.GetArrayLength() == 2 && z.GetEntry(Mounted) is not null &&
                    z.GetEntry(Path.ChangeExtension(Mounted, ".json")) is not null, "Wrong manifest scope");
                foreach (var file in files.EnumerateArray())
                {
                    var entry = z.GetEntry(file.GetProperty("path").GetString()!)!;
                    using var entryStream = entry.Open();
                    var hash = Convert.ToHexString(SHA256.HashData(entryStream)).ToLowerInvariant();
                    Check(entry.Length == file.GetProperty("size").GetInt64() &&
                        hash == file.GetProperty("sha256").GetString(), "Wrong result checksum");
                }
            }
            File.Delete(zipFile);
            RunQueue();
            Check(opens == 1 && !File.Exists(zipFile), "Old request was processed again");

            Put("test-partial", Job("test-partial"));
            QueueRunner.RunOnce(cfg, state, (_, _) => new MockAssets(failProperties: true));
            using (var z = ZipFile.OpenRead(Path.Combine(outbox, "test-partial.zip")))
            {
                using var member = z.GetEntry("manifest.json")!.Open();
                using var json = JsonDocument.Parse(member);
                var result = json.RootElement;
                Check(result.GetProperty("status").GetString() == "partial" && z.Entries.Count == 2 &&
                    result.GetProperty("errors")[0].GetProperty("error").GetString() == "mappings-missing",
                    "Raw-only success was not reported as partial");
            }

            var queuedSearch = JsonSerializer.Serialize(new
            {
                version = 1, id = "test-search-assets", search = new { query = "Environment Ash", limit = 10 }
            });
            Put("test-search-assets", queuedSearch);
            QueueRunner.RunOnce(cfg, state, (_, _) => new MockAssets());
            using (var z = ZipFile.OpenRead(Path.Combine(outbox, "test-search-assets.zip")))
            using (var manifestMember = z.GetEntry("manifest.json")!.Open())
            using (var json = JsonDocument.Parse(manifestMember))
            {
                var result = json.RootElement;
                Check(z.Entries.Count == 2 && z.GetEntry("asset-search.json") is not null &&
                    result.GetProperty("status").GetString() == "ok" &&
                    result.GetProperty("search").GetProperty("query").GetString() == "Environment Ash" &&
                    result.GetProperty("files")[0].GetProperty("path").GetString() == "asset-search.json",
                    "Queued generic search did not produce a discoverable asset index");
            }

            var rawFileJob = JsonSerializer.Serialize(new
            {
                version = 1, id = "test-audio-file",
                assets = new[] { new { path = "/Game/Audio/Music/Theme.wem", export = "raw" } }
            });
            Put("test-audio-file", rawFileJob);
            QueueRunner.RunOnce(cfg, state, (_, _) => new MockAssets());
            using (var z = ZipFile.OpenRead(Path.Combine(outbox, "test-audio-file.zip")))
            using (var manifestMember = z.GetEntry("manifest.json")!.Open())
            using (var json = JsonDocument.Parse(manifestMember))
                Check(z.GetEntry("IntoTheRadius2/Content/Audio/Music/Theme.wem") is not null &&
                    json.RootElement.GetProperty("status").GetString() == "ok",
                    "A generic non-Unreal audio asset could not be exported as Raw");

            var rawTextureCacheJob = JsonSerializer.Serialize(new
            {
                version = 1, id = "test-texture-cache",
                assets = new[] { new { path = "/Game/Art/Materials/Shared_TextureCache.tfc", export = "raw" } }
            });
            Put("test-texture-cache", rawTextureCacheJob);
            QueueRunner.RunOnce(cfg, state, (_, _) => new MockAssets());
            using (var z = ZipFile.OpenRead(Path.Combine(outbox, "test-texture-cache.zip")))
            using (var manifestMember = z.GetEntry("manifest.json")!.Open())
            using (var json = JsonDocument.Parse(manifestMember))
                Check(z.GetEntry("IntoTheRadius2/Content/Art/Materials/Shared_TextureCache.tfc") is not null &&
                    json.RootElement.GetProperty("status").GetString() == "ok",
                    "A shared non-package .tfc content file could not be exported as Raw");

            Put("test-source-change", Job("test-source-change"));
            try
            {
                QueueRunner.RunOnce(cfg, state, (_, _) =>
                {
                    SetBuild("12345679");
                    return new MockAssets();
                });
                throw new Exception("Build change was accepted");
            }
            catch (BridgeException ex) when (ex.Message == "steam-build-changed-during-export") { }
            Check(!File.Exists(Path.Combine(outbox, "test-source-change.zip")), "Mixed build was published");
            Check(!Directory.EnumerateFiles(outbox, "*.tmp").Any(), "Temporary result leaked");
            File.Delete(Path.Combine(inbox, "test-source-change.json"));
            TestItr1(root, cfg);
            TestEa(root, cfg);
            Console.WriteLine("Export bridge self-test passed (ITR2, ITR1 and ITR2 EA).");

            void SetBuild(string id) => File.WriteAllText(manifest, "\"AppState\"\r\n{\r\n\t\"appid\"\t\"2307350\"\r\n\t\"buildid\"\t\"" + id + "\"\r\n}\r\n");
            void Put(string id, string json) => File.WriteAllText(Path.Combine(inbox, id + ".json"), json);
            void RunQueue() => QueueRunner.RunOnce(cfg, state, (_, _) => { opens++; return new MockAssets(); });
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void TestGenericAssetDiscovery()
    {
        var files = new (string Path, long Size)[]
        {
            ("IntoTheRadius2/Content/ITR2/Enemies/M_Fragment_Invisible_01.uasset", 140),
            ("IntoTheRadius2/Content/ITR2/Enemies/Fragment_Invisible_01_Core.wem", 70),
            ("IntoTheRadius2/Content/ITR2/Enemies/Wolf.uasset", 90),
            ("IntoTheRadius2/Plugins/VR/Content/UI/BP_VRMenu.uasset", 170),
            ("Engine/Content/EditorResources/S_Actor.uasset", 8),
            ("Engine/Plugins/Editor/Content/Resources/Brush.uasset", 9),
            ("IntoTheRadius2/Content/ITR2/Enemies/Package.ubulk", 10),
            ("IntoTheRadius2/Content/ITR2/Enemies/Native.dll", 4)
        };
        var query = StockAssets.MakeAssetIndex(GameSource.Itr2,
            new AssetSearch("Fragment Invisible", null, 0, 20), files);
        using (var result = JsonDocument.Parse(query))
        {
            var root = result.RootElement;
            var hits = root.GetProperty("assets");
            Check(root.GetProperty("totalMatches").GetInt32() == 2 && hits.GetArrayLength() == 2 &&
                hits.EnumerateArray().Any(hit => hit.GetProperty("kind").GetString() == "unreal-package") &&
                hits.EnumerateArray().Any(hit => hit.GetProperty("kind").GetString() == "content-file") &&
                hits.EnumerateArray().All(hit => hit.GetProperty("path").GetString()!.Contains("Fragment", StringComparison.OrdinalIgnoreCase)),
                "Asset search did not find both package and non-package content files");
        }

        var page = StockAssets.MakeAssetIndex(GameSource.Itr2,
            new AssetSearch(null, "/Game/", 1, 2), files);
        using (var result = JsonDocument.Parse(page))
        {
            var root = result.RootElement;
            Check(root.GetProperty("totalMatches").GetInt32() == 4 && root.GetProperty("assets").GetArrayLength() == 2 &&
                root.GetProperty("hasMore").GetBoolean() && root.GetProperty("nextOffset").GetInt32() == 3,
                "Asset search did not page through the whole game content index");
        }

        var engine = StockAssets.MakeAssetIndex(GameSource.Itr2,
            new AssetSearch(null, "/Engine/EditorResources/", 0, 10), files);
        using (var result = JsonDocument.Parse(engine))
            Check(result.RootElement.GetProperty("assets")[0].GetProperty("path").GetString() ==
                "/Engine/EditorResources/S_Actor.uasset", "Engine content did not receive a resolvable virtual path");
        var enginePlugin = StockAssets.MakeAssetIndex(GameSource.Itr2,
            new AssetSearch("Brush", null, 0, 10), files);
        using (var result = JsonDocument.Parse(enginePlugin))
            Check(result.RootElement.GetProperty("assets")[0].GetProperty("path").GetString() ==
                "/Engine/Plugins/Editor/Content/Resources/Brush.uasset", "Engine plugin content was not indexed");

        var plugin = StockAssets.MakeAssetIndex(GameSource.Itr2,
            new AssetSearch("BP_VRMenu", null, 0, 10), files);
        using (var result = JsonDocument.Parse(plugin))
            Check(result.RootElement.GetProperty("assets")[0].GetProperty("path").GetString() ==
                "/Game/Plugins/VR/Content/UI/BP_VRMenu.uasset", "Plugin content did not receive a resolvable virtual path");
    }

    private static void TestContainerDiscovery()
    {
        var names = new[]
        {
            "global.utoc", "global.ucas", "global_s1.ucas", "pakchunk0-Windows.utoc",
            "pakchunk0-Windows_s1.ucas", "pakchunk0optional-Windows.utoc", "pakchunk1-Windows.utoc",
            "pakchunk15-Windows_s1.ucas", "pakchunk1024-Windows.utoc", "pakchunk0-Windows_P.utoc",
            "pakchunk0-Windows_1_P.utoc", "pakchunk10000-Windows.utoc", "pakchunk0-WindowsNoEditor.pak",
            "~mods/pakchunk2-Windows.utoc"
        };
        var selected = StockAssets.SelectStockIndexes(GameSource.Itr2, names);
        Check(selected.SequenceEqual(new[]
            { "global.utoc", "pakchunk0-Windows.utoc", "pakchunk0optional-Windows.utoc", "pakchunk1-Windows.utoc", "pakchunk1024-Windows.utoc" },
            StringComparer.OrdinalIgnoreCase) && StockAssets.IsStockContainer(GameSource.Itr2, "pakchunk15-Windows_s1.ucas") &&
            !StockAssets.IsStockContainer(GameSource.Itr2, "pakchunk0-Windows_P.utoc") &&
            !StockAssets.IsStockContainer(GameSource.Itr2, "pakchunk0-WindowsNoEditor.pak") &&
            !StockAssets.RequiresMountedVfs(GameSource.Itr2, "global.utoc") &&
            StockAssets.RequiresMountedVfs(GameSource.Itr2, "pakchunk0-Windows.utoc") &&
            StockAssets.RequiresMountedVfs(GameSource.Itr1, "pakchunk0-WindowsNoEditor.pak"),
            "ITR2 container discovery missed stock chunks, treated global metadata as content, or admitted patch/mod containers");
    }

    private static void TestItr1(string root, BridgeConfig itr2)
    {
        const string sky = "/Game/ART2/Environment/SkySphere_Radius/BP_Sky.uasset";
        const string world = "/Game/Levels/Forest/L_Forest_LightScenario.umap";
        const string build = "87654321";
        const string job = "itr1-sky-assets-test";
        const string probe = "itr1-sky-index-01";
        var queue = Path.Combine(itr2.QueueDirectory, "itr1");
        var inbox = Directory.CreateDirectory(Path.Combine(queue, "inbox")).FullName;
        var outbox = Directory.CreateDirectory(Path.Combine(queue, "outbox")).FullName;
        var state = Path.Combine(root, "state-itr1");
        var steamApps = Path.Combine(root, "library", "steamapps");
        var paks = Directory.CreateDirectory(Path.Combine(steamApps, "common", "IntoTheRadius", "IntoTheRadius", "Content", "Paks")).FullName;
        var manifest = Path.Combine(steamApps, "appmanifest_1012790.acf");
        var mapping = Path.Combine(root, "itr1-install", "ITR1.usmap");
        var cfgPath = Path.Combine(root, "itr1-install", "bridge.json");
        var cfg = new BridgeConfig(paks, manifest, queue, null, mapping, build, "itr1");
        File.WriteAllBytes(Path.Combine(paks, StockAssets.BaseContainer(GameSource.Itr1)), []);
        WriteBuild(build);
        QueueRunner.ValidateConfig(BridgeConfig.Parse(JsonSerializer.Serialize(cfg, QueueRunner.JsonOptions)), cfgPath);
        Check(QueueRunner.ReadBuildId(manifest, GameSource.Itr1) == build, "Wrong ITR1 Steam app/build");
        Fails("steam-buildid-not-found", () => QueueRunner.ReadBuildId(manifest));
        Fails("wrong-itr1-installation", () => QueueRunner.ValidateConfig(cfg with { AppManifest = itr2.AppManifest }, cfgPath));
        Fails("wrong-itr1-installation", () => QueueRunner.ValidateConfig(cfg with { PaksDirectory = itr2.PaksDirectory }, cfgPath));
        Fails("wrong-itr1-installation", () => QueueRunner.ValidateConfig(cfg with
            { AppManifest = Path.Combine(root, "appmanifest_1012790.acf") }, cfgPath));
        Fails("mappings-must-be-local-and-build-pinned", () => QueueRunner.ValidateConfig(cfg with { MappingsBuildId = null }, cfgPath));
        Fails("mappings-must-be-local-and-build-pinned", () => QueueRunner.ValidateConfig(cfg with
            { MappingsFile = Path.Combine(inbox, "Mappings.usmap") }, cfgPath));
        Check(StockAssets.IsStockContainer(GameSource.Itr1, "pakchunk0-WindowsNoEditor.pak") &&
            StockAssets.IsStockContainer(GameSource.Itr1, "pakchunk12-WindowsNoEditor.pak") &&
            !StockAssets.IsStockContainer(GameSource.Itr1, "pakchunk0-WindowsNoEditor_1_P.pak") &&
            !StockAssets.IsStockContainer(GameSource.Itr1, "pakchunk0-Windows.utoc") &&
            !StockAssets.IsStockContainer(GameSource.Itr1, "~mods/pakchunk0-WindowsNoEditor.pak") &&
            !StockAssets.IsStockContainer(GameSource.Itr2, "pakchunk0-WindowsNoEditor.pak"), "Container allowlists overlap or accept mods");

        var assetsJob = JsonSerializer.Serialize(new
        {
            version = 1, id = job, game = "itr1", buildId = build,
            assets = new[] { new { path = sky, export = "both" }, new { path = world, export = "properties" } }
        });
        var catalogJob = Catalog(probe, build);
        var valid = Request.Parse(job + ".json", Encoding.UTF8.GetBytes(assetsJob));
        Check(valid.Game == GameSource.Itr1 && !valid.SkyIndex && valid.Assets[0].MountedPath == "IntoTheRadius/Content/" + sky[6..] &&
            valid.Assets[1].Properties && !valid.Assets[1].Raw, "ITR1 asset route did not parse");
        var sameAssetsOnItr2 = Request.Parse(job + ".json",
            Encoding.UTF8.GetBytes(assetsJob.Replace("\"itr1\"", "\"itr2\"")));
        Check(sameAssetsOnItr2.Game == GameSource.Itr2,
            "A valid ITR2-labelled exact-asset request was not left to queue routing");
        foreach (var invalid in new[]
        {
            assetsJob.Replace("\"itr1\"", "\"itr2-ea\""),
            assetsJob.Replace("\"itr1\"", "null"),
            assetsJob.Replace(sky, "/Game/../a.uasset"),
            assetsJob.Replace(sky, "/Game/Mods/a.uasset"),
            assetsJob.Replace(sky, "/Game/ART2/nuL.uasset"),
            assetsJob.Replace(sky, "/Game/ART2/*.uasset"),
            assetsJob.Replace("\"export\":\"properties\"", "\"export\":\"both\""),
            assetsJob.Replace("\"game\":\"itr1\"", "\"game\":\"itr1\",\"catalog\":\"sky\""),
        }) ExpectInvalid(job, invalid);
        ExpectInvalid(probe, catalogJob.Replace("\"sky\"", "\"all\""));
        ExpectInvalid(probe, catalogJob.Replace("\"itr1\"", "\"itr2\""));
        Check(Request.Parse(probe + ".json", Encoding.UTF8.GetBytes(catalogJob)).SkyIndex, "No ITR1 catalog route");

        var index = StockAssets.MakeSkyIndex(new (string, long)[]
        {
            ("IntoTheRadius/Content/" + sky[6..], 1024),
            ("IntoTheRadius/Content/" + world[6..], 2048),
            ("IntoTheRadius/Content/Levels/A.umap", 4096),
            ("IntoTheRadius/Content/Items/T_Firearm.uasset", 40),
            ("IntoTheRadius/Content/Mods/BP_Sky.uasset", 130),
            ("IntoTheRadius/Content/../../LightScenario.umap", 140),
            (Mounted, 550)
        });
        using (var paths = JsonDocument.Parse(index))
        {
            var r = paths.RootElement;
            Check(r.GetProperty("worlds").GetArrayLength() == 2 && r.GetProperty("worlds")[0].GetProperty("path").GetString() == world &&
                r.GetProperty("skyAssets").GetArrayLength() == 1 && r.GetProperty("skyAssets")[0].GetProperty("path").GetString() == sky,
                "Catalog did not isolate stock ITR1 package candidates");
        }
        using (var huge = JsonDocument.Parse(StockAssets.MakeSkyIndex(Enumerable.Range(0, 310)
                   .Select(i => ($"IntoTheRadius/Content/Levels/L_{i}.umap", 1L)))))
            Check(huge.RootElement.GetProperty("truncated").GetBoolean() &&
                huge.RootElement.GetProperty("worlds").GetArrayLength() == 300, "Catalog was not capped");

        var opens = 0;
        Put("itr1-wrong-build", Catalog("itr1-wrong-build", "87654322"));
        RunQueue();
        Rejected("itr1-wrong-build", "build-id-mismatch");
        Put("legacy-not-itr1", Job("legacy-not-itr1"));
        RunQueue();
        Rejected("legacy-not-itr1", "wrong-game-queue");
        Check(opens == 0, "Wrong game/build opened stock containers");

        // The old runner does not recurse into the ITR1 inbox.
        Put(probe, catalogJob);
        QueueRunner.RunOnce(itr2, Path.Combine(root, "state"), (_, _) => throw new Exception("Nested ITR1 request was seen by ITR2"));
        Check(!File.Exists(Path.Combine(itr2.QueueDirectory, "outbox", probe + ".zip")) &&
            !File.Exists(Path.Combine(itr2.QueueDirectory, "outbox", probe + ".rejected.json")), "ITR2 consumed the nested request");
        RunQueue();
        using (var zip = ZipFile.OpenRead(Path.Combine(outbox, probe + ".zip")))
        using (var data = zip.GetEntry("manifest.json")!.Open())
        using (var result = JsonDocument.Parse(data))
        {
            var r = result.RootElement;
            Check(zip.Entries.Count == 2 && zip.GetEntry("sky-index.json") is not null &&
                r.GetProperty("buildId").GetString() == build && r.GetProperty("game").GetString() == "itr1" &&
                r.GetProperty("status").GetString() == "ok", "Wrong ITR1 bootstrap ZIP");
        }

        Put(job, assetsJob);
        RunQueue();
        using (var zip = ZipFile.OpenRead(Path.Combine(outbox, job + ".zip")))
        {
            var skyBase = valid.Assets[0].MountedPath[..^7];
            Check(zip.Entries.Count == 5 && zip.GetEntry(skyBase + ".uasset") is not null &&
                zip.GetEntry(skyBase + ".uexp") is not null && zip.GetEntry(skyBase + ".json") is not null &&
                zip.GetEntry("IntoTheRadius/Content/" + world[6..^5] + ".json") is not null &&
                zip.Entries.All(e => !e.FullName.EndsWith(".umap", StringComparison.Ordinal)), "Wrong ITR1 payloads or raw map leaked");
        }
        const string changed = "itr1-build-changed";
        Put(changed, Catalog(changed, build));
        Fails("steam-build-changed-during-export", () => QueueRunner.RunOnce(cfg, state, (_, _) =>
        {
            WriteBuild("87654322");
            return new Itr1Mock(index);
        }));
        Check(opens == 2 && !File.Exists(Path.Combine(outbox, changed + ".zip")) &&
            !Directory.EnumerateFiles(outbox, "*.tmp").Any(), "ITR1 replay, output on a changing build, or left-over temp");

        void WriteBuild(string id) => File.WriteAllText(manifest, "\"AppState\"\r\n{\r\n\t\"appid\"\t\"1012790\"\r\n\t\"buildid\"\t\"" + id + "\"\r\n}\r\n");
        void Put(string id, string json) => File.WriteAllText(Path.Combine(inbox, id + ".json"), json);
        void RunQueue() => QueueRunner.RunOnce(cfg, state, (source, installedBuild) =>
        {
            Check(source.Source == GameSource.Itr1 && installedBuild == build, "Wrong ITR1 source passed to reader");
            opens++;
            return new Itr1Mock(index);
        });
        void Rejected(string id, string code)
        {
            using var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(outbox, id + ".rejected.json")));
            Check(result.RootElement.GetProperty("error").GetString() == code, "Wrong rejection reason");
        }
    }

    private static void TestEa(string root, BridgeConfig live)
    {
        const string pouch = "/Game/ITR2/BPs/Items/Equipment/BP_DropPouch.uasset";
        const string weight = "/Game/ITR2/BPs/Items/Components/BPC_WeightTrackerComponent.uasset";
        const string seed = "ea-pouch-index-01";
        const string job = "ea-pouch-raw-01";
        var queue = Path.Combine(live.QueueDirectory, "itr2-ea");
        var inbox = Directory.CreateDirectory(Path.Combine(queue, "inbox")).FullName;
        var outbox = Directory.CreateDirectory(Path.Combine(queue, "outbox")).FullName;
        var install = Directory.CreateDirectory(Path.Combine(root, "EA-install")).FullName;
        var configPath = Path.Combine(install, "bridge.json");
        var state = Path.Combine(install, "state");
        TestEaLayout(root, live.PaksDirectory);
        var old = Directory.CreateDirectory(Path.Combine(root, "ITR2 Old")).FullName;
        var paks = Directory.CreateDirectory(Path.Combine(old, "IntoTheRadius2", "Content", "Paks")).FullName;
        // Reproduce the stock filenames reported by the v2 Windows installer.
        const string toc = EaSource.ProjectToc;
        const string casName = "IntoTheRadius2-Windows.ucas";
        WriteEaToc(paks, toc);
        foreach (var leaf in new[] { "global.utoc", "global.ucas", "IntoTheRadius2-Windows.pak", "pakchunk923-EarlyVibes_P.utoc" })
            File.WriteAllBytes(Path.Combine(paks, leaf), [0]);
        var layout = EaSource.Discover(old, live.PaksDirectory);
        Check(layout.PaksDirectory == paks && layout.EaTocHashes.Keys.SequenceEqual(new[] { toc }),
            "EA did not pin just the project-named index");
        var cfg = new BridgeConfig(paks, null, queue, null, null, null, "itr2-ea", layout.EaTocHashes, old);
        Check(EaSource.IsPinnedMember(cfg, casName) && EaSource.IsPinnedMember(cfg, "IntoTheRadius2-Windows_s1.ucas") &&
            !EaSource.IsPinnedMember(cfg, "IntoTheRadius2-Windows.pak") && !EaSource.IsPinnedMember(cfg, "global.utoc"),
            "Unexpected member of the project-named snapshot");
        foreach (var extra in new[] { EaSource.BaseToc, "pakchunk0optional-Windows.utoc", "global.utoc", "IntoTheRadius2-Windows.pak" })
            Fails("ea-requires-local-toc-pins-not-steam-manifest-or-mappings", () =>
                QueueRunner.ValidateConfig(cfg with { EaTocHashes = new() { [toc] = layout.EaTocHashes[toc], [extra] = new string('0', 64) } }, configPath));
        QueueRunner.ValidateConfig(BridgeConfig.Parse(JsonSerializer.Serialize(cfg, QueueRunner.JsonOptions)), configPath);
        Fails("wrong-itr2-ea-copy-or-queue", () => QueueRunner.ValidateConfig(cfg with { QueueDirectory = live.QueueDirectory }, configPath));
        Fails("wrong-itr2-ea-copy-or-queue", () => QueueRunner.ValidateConfig(cfg with { PaksDirectory = live.PaksDirectory }, configPath));
        Fails("ea-requires-local-toc-pins-not-steam-manifest-or-mappings", () => QueueRunner.ValidateConfig(cfg with { AppManifest = live.AppManifest }, configPath));
        Fails("ea-requires-local-toc-pins-not-steam-manifest-or-mappings", () => QueueRunner.ValidateConfig(cfg with { MappingsFile = Path.Combine(root, "live.usmap") }, configPath));
        var pin = QueueRunner.ReadIdentity(cfg);
        Check(Request.IsFingerprint(pin), "Missing EA TOC fingerprint");
        var cas = Path.Combine(paks, casName);
        File.Delete(cas);
        Fails("ea-stock-ucas-missing-or-linked: " + casName, () => QueueRunner.ReadIdentity(cfg));
        File.WriteAllBytes(cas, [1, 2, 3]);
        Check(QueueRunner.ReadIdentity(cfg) == pin, "Restoring the matching UCAS changed the EA pin");

        var prefix = cfg.Source.ContentPrefix();
        var index = EaSource.MakeIndex([(prefix + pouch[6..], 310L), (prefix + weight[6..], 120L),
            (prefix + "ITR2/Art/Characters/Backpack/Material/Weigher.uasset", 420L),
            (prefix + "ITR2/BPs/Items/Equipment/BP_Pouch.uasset.ubulk", 15L),
            (prefix + "ITR2/BPs/Player/IA_Jump.uasset", 15L), (prefix + "Mods/Weigher.uasset", 9L)]);
        using (var parsed = JsonDocument.Parse(index))
        {
            var entries = parsed.RootElement.GetProperty("candidates");
            Check(entries.GetArrayLength() == 3 && entries[0].GetProperty("weightName").GetBoolean() &&
                entries[1].GetProperty("path").GetString() == weight && entries[2].GetProperty("path").GetString() == pouch,
                "EA catalog is not focused on scale and pouch package names");
        }
        var catalog = $$"""{"version":1,"id":"{{seed}}","game":"itr2-ea","catalog":"pouch-scale"}""";
        var raw = Raw(job, pin);
        ExpectInvalid(seed, catalog.Replace("pouch-scale", "all"));
        ExpectInvalid(seed, catalog.Replace("itr2-ea", "itr2"));
        ExpectInvalid(job, Raw(job, null));
        ExpectInvalid(job, raw.Replace("\"export\":\"raw\"", "\"export\":\"both\""));
        ExpectInvalid(job, raw.Replace(pouch, "/Game/ITR2/../../Test.uasset"));
        ExpectInvalid(job, raw.Replace(pouch, "/Game/Mods/Weigher.uasset"));
        ExpectInvalid(job, raw.Replace(pouch, "/Game/ITR2/Foo.umap"));
        ExpectInvalid(job, raw.Replace("\"sourceFingerprint\"", "\"buildId\""));
        var invalidEaModsSearch = JsonSerializer.Serialize(new
        {
            version = 1, id = "ea-search-test", game = "itr2-ea", sourceFingerprint = pin,
            search = new { pathPrefix = "/Game/Mods/" }
        });
        ExpectInvalid("ea-search-test", invalidEaModsSearch);
        var opens = 0;
        Put("ea-wrong-fingerprint", Raw("ea-wrong-fingerprint", new string('0', 64)));
        Run();
        Check(opens == 0 && File.ReadAllText(Path.Combine(outbox, "ea-wrong-fingerprint.rejected.json"))
            .Contains("source-fingerprint-mismatch", StringComparison.Ordinal), "Wrong EA fingerprint opened payloads");
        Put("ea-wrong-game", Job("ea-wrong-game"));
        Run();
        Check(opens == 0 && File.Exists(Path.Combine(outbox, "ea-wrong-game.rejected.json")), "Steam request opened EA payloads");
        Put(seed, catalog);
        QueueRunner.RunOnce(live, Path.Combine(root, "state"), (_, _) => throw new Exception("EA request seen by live ITR2"));
        Run();
        using (var zip = ZipFile.OpenRead(Path.Combine(outbox, seed + ".zip")))
        using (var member = zip.GetEntry("manifest.json")!.Open())
        using (var manifest = JsonDocument.Parse(member))
        {
            var stamp = manifest.RootElement;
            Check(zip.Entries.Count == 2 && zip.GetEntry("pouch-scale-index.json") is not null &&
                stamp.GetProperty("sourceFingerprint").GetString() == pin &&
                stamp.GetProperty("reportedVersion").GetString() == "0.11.0" &&
                !stamp.TryGetProperty("buildId", out _) && stamp.GetProperty("status").GetString() == "ok",
                "EA metadata-only bootstrap reported the wrong source or a Steam build");
        }
        var eaSearchJob = JsonSerializer.Serialize(new
        {
            version = 1, id = "ea-search-assets", game = "itr2-ea", sourceFingerprint = pin,
            search = new { query = "BP_DropPouch", limit = 10 }
        });
        var parsedEaSearch = Request.Parse("ea-search-assets.json", Encoding.UTF8.GetBytes(eaSearchJob));
        Check(parsedEaSearch.Game == GameSource.Itr2Ea && parsedEaSearch.Search is { Query: "BP_DropPouch", Limit: 10 },
            "Fingerprint-pinned EA asset search did not parse");
        Put("ea-search-assets", eaSearchJob);
        Run();
        using (var zip = ZipFile.OpenRead(Path.Combine(outbox, "ea-search-assets.zip")))
        using (var member = zip.GetEntry("asset-search.json")!.Open())
        using (var eaSearchIndex = JsonDocument.Parse(member))
            Check(eaSearchIndex.RootElement.GetProperty("game").GetString() == "itr2-ea" &&
                eaSearchIndex.RootElement.GetProperty("assets")[0].GetProperty("path").GetString() == pouch,
                "Fingerprint-pinned EA search did not emit a virtual pouch path");
        Put(job, raw);
        Run();
        using (var zip = ZipFile.OpenRead(Path.Combine(outbox, job + ".zip")))
            Check(zip.Entries.Count == 2 && zip.GetEntry(prefix + pouch[6..]) is not null, "EA raw exported anything beyond the requested package");
        File.Delete(Path.Combine(outbox, job + ".zip"));
        Run();
        Check(opens == 3, "EA request replayed after result removal");
        Put("ea-changed-source", Raw("ea-changed-source", pin));
        Fails("ea-source-changed-during-export", () => QueueRunner.RunOnce(cfg, state, (_, _) =>
        {
            File.WriteAllBytes(cas, [1, 2, 3, 4]);
            return new EaMock(index);
        }));
        Check(!File.Exists(Path.Combine(outbox, "ea-changed-source.zip")) && !Directory.EnumerateFiles(outbox, "*.tmp").Any(),
            "EA result was published from a changing source");
        File.WriteAllBytes(cas, [1, 2, 3]);
        using (var stream = File.OpenWrite(Path.Combine(paks, toc))) { stream.Position = 143; stream.WriteByte(1); }
        Fails("ea-toc-pin-mismatch", Run);
        Check(opens == 3, "Altered EA TOC was opened");

        void Put(string id, string json) => File.WriteAllText(Path.Combine(inbox, id + ".json"), json);
        void Run() => QueueRunner.RunOnce(cfg, state, (source, observed) =>
        {
            Check(source.Source == GameSource.Itr2Ea && observed == pin, "Wrong EA source passed to reader");
            opens++;
            return new EaMock(index);
        });
        string Raw(string id, string? fingerprint)
        {
            var fields = new Dictionary<string, object?>
            {
                ["version"] = 1, ["id"] = id, ["game"] = "itr2-ea",
                ["assets"] = new[] { new { path = pouch, export = "raw" } }
            };
            if (fingerprint is not null) fields["sourceFingerprint"] = fingerprint;
            return JsonSerializer.Serialize(fields);
        }
    }

    private static void TestEaLayout(string root, string livePaks)
    {
        const string optional = "pakchunk0optional-Windows.utoc";
        var old = Directory.CreateDirectory(Path.Combine(root, "layouts", "ITR2 Old")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(old, "Windows", "ITR2", "IntoTheRadius2", "Content", "Paks")).FullName;
        var mod = Directory.CreateDirectory(Path.Combine(old, "~mods", "Paks")).FullName;
        var pak = Path.Combine(nested, "pakchunk0-WindowsNoEditor.pak");
        File.WriteAllBytes(pak, [0]);
        WriteEaToc(mod, EaSource.BaseToc);
        WriteEaToc(nested, "pakchunk0-WindowsClient.utoc");
        LayoutFails("no complete supported PC", () => EaSource.Discover(old, livePaks));
        LayoutFails("pakchunk0-WindowsClient.utoc", () => EaSource.Discover(old, livePaks));
        WriteEaToc(nested, EaSource.BaseToc, partitions: 2);
        var cas = Path.ChangeExtension(Path.Combine(nested, EaSource.BaseToc), ".ucas");
        File.Delete(cas);
        LayoutFails("no matching .ucas beside", () => EaSource.Discover(old, livePaks));
        File.WriteAllBytes(cas, [1, 2, 3]);
        WriteEaToc(nested, optional);
        // A common old layout is a nested copy without global.utoc.
        var found = EaSource.Discover(old, livePaks);
        Check(found.PaksDirectory == nested && found.EaTocHashes.Count == 2 &&
            found.EaTocHashes.ContainsKey(EaSource.BaseToc) && found.EaTocHashes.ContainsKey(optional),
            "Old nested PC layout or optional index not resolved");
        var cfg = new BridgeConfig(nested, null, Path.Combine(root, "itr2-ea"), null, null, null,
            "itr2-ea", found.EaTocHashes, old);
        var configPath = Path.Combine(root, "EA-install", "bridge.json");
        QueueRunner.ValidateConfig(cfg, configPath);
        Fails("queue-must-be-separate-from-game-and-installation", () =>
            QueueRunner.ValidateConfig(cfg with { QueueDirectory = Path.Combine(old, "itr2-ea") }, configPath));
        Fails("queue-must-be-separate-from-game-and-installation", () =>
            QueueRunner.ValidateConfig(cfg, Path.Combine(old, "install", "bridge.json")));
        Check(Request.IsFingerprint(QueueRunner.ReadIdentity(cfg)), "No old-layout fingerprint");
        Check(EaSource.IsPinnedMember(cfg, "pakchunk0-Windows_s1.ucas") &&
            !EaSource.IsPinnedMember(cfg, "pakchunk0-Windows_s123.ucas") &&
            !EaSource.IsPinnedMember(cfg, "pakchunk0-WindowsNoEditor.utoc") && !EaSource.IsPinnedMember(cfg, "global.utoc"),
            "Non-pinned containers entered the EA snapshot");
        var secondary = Path.Combine(nested, "pakchunk0-Windows_s1.ucas");
        File.Delete(secondary);
        Fails("ea-stock-ucas-missing-or-linked: pakchunk0-Windows_s1.ucas", () => QueueRunner.ReadIdentity(cfg));
        File.WriteAllBytes(secondary, [1, 2, 3]);
        var flat = Directory.CreateDirectory(Path.Combine(old, "Paks")).FullName;
        WriteEaToc(flat, EaSource.ProjectToc);
        LayoutFails("more than one stock PC archive", () => EaSource.Discover(old, livePaks));
        Directory.Delete(nested, recursive: true);
        Check(EaSource.Discover(old, livePaks).PaksDirectory == flat, "Flat copied Paks folder not located");
        WriteEaToc(flat, EaSource.BaseToc);
        LayoutFails("more than one stock PC archive", () => EaSource.Discover(old, livePaks));
        Directory.Delete(flat, recursive: true);
        var outside = Directory.CreateDirectory(Path.Combine(root, "unrelated", "Paks")).FullName;
        WriteEaToc(outside, EaSource.BaseToc);
        LayoutFails("no complete supported PC", () => EaSource.Discover(old, livePaks));
        // Desktop Windows without Developer Mode may not let a user create
        // symlinks for a test. Still exercise the negative on Unix fixtures.
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Path.Combine(old, "LinkToOtherGame"), outside);
            LayoutFails("Linked folders skipped", () => EaSource.Discover(old, livePaks));
            var linkedCopy = Path.Combine(root, "linked-copy", "ITR2 Old");
            Directory.CreateDirectory(Path.GetDirectoryName(linkedCopy)!);
            Directory.CreateSymbolicLink(linkedCopy, outside);
            Fails("ea-copy-must-not-be-linked", () => EaSource.Discover(linkedCopy, livePaks));

            var linkedCas = Path.Combine(old, "pakchunk0-Windows.ucas");
            WriteEaToc(old, EaSource.BaseToc);
            File.Delete(linkedCas);
            File.CreateSymbolicLink(linkedCas, Path.Combine(outside, "pakchunk0-Windows.ucas"));
            LayoutFails("no matching .ucas beside", () => EaSource.Discover(old, livePaks));
            File.Delete(linkedCas);
        }
        // A renamed copy of the current TOC must not pass provenance checks.
        File.Delete(Path.Combine(old, EaSource.BaseToc));
        WriteEaToc(old, EaSource.ProjectToc, marker: 0x5a);
        LayoutFails("identical to the current ITR2", () => EaSource.Discover(old, livePaks));
        static void LayoutFails(string part, Action action)
        {
            try { action(); }
            catch (BridgeException ex) when (ex.Message.StartsWith("EA-LAYOUT:", StringComparison.Ordinal) &&
                ex.Message.Contains(part, StringComparison.Ordinal)) { return; }
            throw new Exception("EA setup did not refuse: " + part);
        }
    }

    private static void WriteEaToc(string dir, string name, int partitions = 1, byte marker = 0)
    {
        var header = new byte[144];
        "-==--==--==--==-"u8.CopyTo(header);
        header[16] = 6; header[20] = 144; header[52] = (byte)partitions; header[80] = 8; header[143] = marker;
        File.WriteAllBytes(Path.Combine(dir, name), header);
        for (var i = 0; i < partitions; i++)
            File.WriteAllBytes(Path.Combine(dir, name[..^5] + (i == 0 ? "" : $"_s{i}") + ".ucas"), [1, 2, 3]);
    }

    private sealed class EaMock(byte[] index) : IStockAssets
    {
        public IReadOnlyDictionary<string, byte[]> ReadRaw(AssetRequest request, long available) =>
            new Dictionary<string, byte[]> { [request.MountedPath] = [1, 2, 3] };
        public byte[] ReadProperties(AssetRequest request, long available) => throw new InvalidOperationException("EA cannot load retail mappings");
        public byte[] ReadPouchIndex() => index;
        public byte[] SearchAssets(AssetSearch search) => StockAssets.MakeAssetIndex(GameSource.Itr2Ea, search,
            [("IntoTheRadius2/Content/ITR2/BPs/Items/Equipment/BP_DropPouch.uasset", 310L)]);
        public void EnsureUnchanged() { }
        public void Dispose() { }
    }

    private static string Catalog(string id, string buildId) => JsonSerializer.Serialize(new
    {
        version = 1, id, game = "itr1", buildId, catalog = "sky"
    });

    private static void ExpectInvalid(string id, string job)
    {
        try { Request.Parse(id + ".json", Encoding.UTF8.GetBytes(job)); }
        catch (FormatException) { return; }
        throw new Exception("Invalid ITR1 request was accepted");
    }

    private static void Fails(string code, Action action)
    {
        try { action(); }
        catch (BridgeException ex) when (ex.Message == code) { return; }
        throw new Exception("Missing rejection: " + code);
    }

    private sealed class Itr1Mock(byte[] index) : IStockAssets
    {
        public IReadOnlyDictionary<string, byte[]> ReadRaw(AssetRequest request, long available) =>
            new Dictionary<string, byte[]> { [request.MountedPath] = [1, 2, 3],
                [request.MountedPath[..^7] + ".uexp"] = [4, 5, 6] };
        public byte[] ReadProperties(AssetRequest request, long available) => "[]"u8.ToArray();
        public byte[] ReadSkyIndex() => index;
        public void EnsureUnchanged() { }
        public void Dispose() { }
    }

    private static string Job(string id, string? build = null) => "{\"version\":1,\"id\":\"" + id +
        "\",\"assets\":[{\"path\":\"" + Asset + "\",\"export\":\"both\"}]" +
        (build is null ? "" : ",\"buildId\":\"" + build + "\"") + "}";

    private static void Check(bool expected, string message)
    {
        if (!expected) throw new Exception(message);
    }

    private sealed class MockAssets(bool failProperties = false) : IStockAssets
    {
        public IReadOnlyDictionary<string, byte[]> ReadRaw(AssetRequest request, long available) =>
            new Dictionary<string, byte[]> { [request.MountedPath] = [1, 2, 3] };
        public byte[] ReadProperties(AssetRequest request, long available) => failProperties
            ? throw new BridgeException("mappings-missing") : "[]"u8.ToArray();
        public byte[] SearchAssets(AssetSearch search) => StockAssets.MakeAssetIndex(GameSource.Itr2, search,
            [(Mounted, 64L), ("IntoTheRadius2/Content/ITR2/VFX/NS_Environment_Ash_02_a.uasset", 32L)]);
        public void EnsureUnchanged() { }
        public void Dispose() { }
    }
}
