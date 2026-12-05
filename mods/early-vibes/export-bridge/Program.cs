using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace EarlyVibes;

internal sealed record BridgeConfig(string PaksDirectory, string? AppManifest, string QueueDirectory,
    string? OodleLibrary, string? MappingsFile, string? MappingsBuildId, string? Game = null,
    Dictionary<string, string>? EaTocHashes = null, string? EaRoot = null)
{
    [JsonIgnore]
    internal GameSource Source => Game is null ? GameSource.Itr2 : GameSources.Parse(Game);

    internal static BridgeConfig Parse(string json)
    {
        var config = JsonSerializer.Deserialize<BridgeConfig>(json, QueueRunner.JsonOptions)
            ?? throw new BridgeException("local-config-missing");
        // Older PowerShell setup could serialize an omitted codec path as an empty string.
        return string.IsNullOrWhiteSpace(config.OodleLibrary) ? config with { OodleLibrary = null } : config;
    }
}
internal sealed class BridgeException(string code) : Exception(code) { }

internal static class QueueRunner
{
    internal const long MaxExportBytes = 64L * 1024 * 1024;
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true
    };
    private static readonly Regex MemberPath = new(
        @"\A(?:[^/\\:*?""<>|\x00-\x1f]+/){0,50}[^/\\:*?""<>|\x00-\x1f]+\.[A-Za-z0-9]{1,16}\z",
        RegexOptions.CultureInvariant);

    internal static string ReadBuildId(string filename, GameSource game = GameSource.Itr2)
    {
        using var stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 256 * 1024) throw new BridgeException("steam-manifest-too-large");
        using var reader = new StreamReader(stream);
        var manifest = reader.ReadToEnd();
        var buildId = Regex.Matches(manifest, "(?m)^[ \\t]*\"buildid\"[ \\t]+\"([1-9][0-9]{0,19})\"[ \\t]*\\r?$");
        var appId = Regex.Matches(manifest, "(?m)^[ \\t]*\"appid\"[ \\t]+\"([0-9]+)\"[ \\t]*\\r?$");
        if (appId.Count != 1 || appId[0].Groups[1].Value != game.AppId() || buildId.Count != 1)
            throw new BridgeException("steam-buildid-not-found");
        return buildId[0].Groups[1].Value;
    }

    internal static bool Within(string child, string parent)
    {
        var relative = Path.GetRelativePath(parent, child);
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    internal static void ValidateConfig(BridgeConfig config, string configPath)
    {
        var target = config.Source;
        var ea = target == GameSource.Itr2Ea;
        if (new[] { config.PaksDirectory, config.QueueDirectory }.Any(s => string.IsNullOrWhiteSpace(s) || !Path.IsPathFullyQualified(s)) ||
            (!ea && (string.IsNullOrWhiteSpace(config.AppManifest) || !Path.IsPathFullyQualified(config.AppManifest))))
            throw new BridgeException("local-setup-path-required");
        var paks = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.PaksDirectory));
        var queue = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.QueueDirectory));
        var content = Directory.GetParent(paks);
        var project = content?.Parent;
        var game = project?.Parent;
        var gameRoot = ea ? config.EaRoot : game?.FullName;
        var local = Path.GetDirectoryName(configPath)!;
        if (string.IsNullOrWhiteSpace(gameRoot) || !Path.IsPathFullyQualified(gameRoot) ||
            queue == Path.GetPathRoot(queue) || Within(queue, gameRoot) || Within(gameRoot, queue) ||
            Within(local, queue) || Within(queue, local) || Within(local, gameRoot) ||
            (config.AppManifest is not null && Within(config.AppManifest, queue)))
            throw new BridgeException("queue-must-be-separate-from-game-and-installation");
        if (ea)
        {
            EaSource.Validate(config, new DirectoryInfo(paks));
        }
        else
        {
            if (config.EaTocHashes is not null || config.EaRoot is not null) throw new BridgeException("ea-pins-in-steam-profile");
            ValidateSteam();
        }
        if (config.MappingsFile is not null && (!Path.IsPathFullyQualified(config.MappingsFile) ||
            !config.MappingsFile.EndsWith(".usmap", StringComparison.OrdinalIgnoreCase) || Within(config.MappingsFile, queue) ||
            config.MappingsBuildId is null || !Request.IsBuildId(config.MappingsBuildId)))
            throw new BridgeException("mappings-must-be-local-and-build-pinned");
        if (config.OodleLibrary is not null &&
            (!Path.IsPathFullyQualified(config.OodleLibrary) || Within(config.OodleLibrary, queue) ||
             (ea && Within(config.OodleLibrary, Directory.GetParent(queue)!.FullName))))
            throw new BridgeException("oodle-must-be-local");
        return;

        void ValidateSteam()
        {
            var manifestName = $"appmanifest_{target.AppId()}.acf";
            if (!SamePath(Path.GetFileName(config.AppManifest), manifestName) ||
                !File.Exists(Path.Combine(paks, StockAssets.BaseContainer(target))))
                throw new BridgeException($"wrong-{target.Key()}-installation");
            if (target != GameSource.Itr1) return;
            var steamApps = game!.Parent?.Parent;
            if (!SamePath(Path.GetFileName(paks), "Paks") || !SamePath(content?.Name, "Content") ||
                !SamePath(project?.Name, target.Project()) || !SamePath(game.Parent?.Name, "common") ||
                !SamePath(steamApps?.Name, "steamapps") ||
                !SamePath(Path.GetFullPath(config.AppManifest!), Path.Combine(steamApps!.FullName, manifestName)))
                throw new BridgeException("wrong-itr1-installation");
        }
    }

    internal static string ReadIdentity(BridgeConfig config) => config.Source == GameSource.Itr2Ea
        ? EaSource.Fingerprint(config) : ReadBuildId(config.AppManifest!, config.Source);

    private static Dictionary<string, object?> ReceiptHeader(string id, GameSource source, string? identity)
    {
        var result = new Dictionary<string, object?> { ["version"] = 1, ["id"] = id, ["game"] = source.Key() };
        if (source == GameSource.Itr2Ea)
        {
            result["reportedVersion"] = EaSource.ReportedVersion;
            result["sourceFingerprint"] = identity;
        }
        else result["buildId"] = identity;
        return result;
    }

    private static bool SamePath(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static void RunOnce(BridgeConfig config, string stateDirectory,
        Func<BridgeConfig, string, IStockAssets> open)
    {
        var target = config.Source;
        var queue = new DirectoryInfo(config.QueueDirectory);
        var inbox = new DirectoryInfo(Path.Combine(config.QueueDirectory, "inbox"));
        var outbox = new DirectoryInfo(Path.Combine(config.QueueDirectory, "outbox"));
        if (!inbox.Exists || !outbox.Exists) return; // e.g. Drive has not mounted yet
        if ((target != GameSource.Itr2 && queue.LinkTarget is not null) || inbox.LinkTarget is not null || outbox.LinkTarget is not null)
            throw new BridgeException("queue-subfolders-must-not-be-links");
        Directory.CreateDirectory(stateDirectory);
        using var exclusive = new FileStream(Path.Combine(stateDirectory, "bridge.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
        foreach (var file in inbox.EnumerateFiles("*.json", SearchOption.TopDirectoryOnly).OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(file.Name);
            if (!Request.IsId(id) || file.Name != id + ".json" || file.LinkTarget is not null) continue;
            var receipt = Path.Combine(stateDirectory, id + ".done");
            var output = Path.Combine(outbox.FullName, id + ".zip");
            var rejected = Path.Combine(outbox.FullName, id + ".rejected.json");
            if (File.Exists(receipt) || File.Exists(output) || File.Exists(rejected)) continue;
            byte[]? bytes;
            try
            {
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is > 0 and <= Request.MaxRequestBytes)
                {
                    bytes = new byte[(int)stream.Length];
                    stream.ReadExactly(bytes);
                }
                else bytes = null;
            }
            catch (IOException) { continue; } // downloading or replaced by sync, retry next poll

            Request request;
            try { request = bytes is not null ? Request.Parse(file.Name, bytes) : throw new FormatException(); }
            catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
            {
                // Don't pronounce an incompletely synchronized request invalid too early.
                if (DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromMinutes(1)) continue;
                Reject("invalid-request", null);
                return;
            }
            if (request.Game != target)
            {
                Reject("wrong-game-queue", null);
                return;
            }
            var identity = ReadIdentity(config);
            var ea = target == GameSource.Itr2Ea;
            var requestedIdentity = ea ? request.SourceFingerprint : request.BuildId;
            if (requestedIdentity is not null && identity != requestedIdentity)
            {
                Reject(ea ? "source-fingerprint-mismatch" : "build-id-mismatch", identity);
                return;
            }
            ExportRequest(config, open, output, request, identity);
            SaveReceipt();
            return; // bounded work for each poll; no container mount while idle

            void Reject(string error, string? identity)
            {
                var record = ReceiptHeader(id, target, identity);
                record["status"] = "rejected";
                record["error"] = error;
                WriteAtomic(rejected, JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions));
                SaveReceipt();
            }

            void SaveReceipt()
            {
                // Retained locally so deleting/moving a result doesn't replay the old request.
                File.WriteAllText(receipt, bytes is null ? "invalid-size" : Sha256(bytes));
            }
        }
    }

    private static void ExportRequest(BridgeConfig config, Func<BridgeConfig, string, IStockAssets> open,
        string output, Request request, string identity)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<object>();
        var succeeded = 0;
        long left = MaxExportBytes;
        try
        {
            using var assets = open(config, identity);
            if (request.Search is { } search)
            {
                try
                {
                    var index = assets.SearchAssets(search);
                    if (index.LongLength is 0 or > 256 * 1024) throw new BridgeException("asset-index-size-limit");
                    files.Add("asset-search.json", index);
                    succeeded++;
                }
                catch (Exception ex) { errors.Add(new { stage = "search", error = PublicError(ex) }); }
            }
            else if (request.Catalog is { } catalog)
            {
                try
                {
                    var index = request.SkyIndex ? assets.ReadSkyIndex() : assets.ReadPouchIndex();
                    if (index.LongLength is 0 or > 256 * 1024) throw new BridgeException("catalog-size-limit");
                    files.Add(catalog + "-index.json", index);
                    succeeded++;
                }
                catch (Exception ex) { errors.Add(new { stage = "catalog", error = PublicError(ex) }); }
            }
            else
            {
                foreach (var item in request.Assets)
                {
                    if (item.Raw) Attempt(item, "raw", () => assets.ReadRaw(item, left));
                    if (item.Properties)
                        Attempt(item, "properties", () => new Dictionary<string, byte[]>
                        {
                            [item.MountedPath[..item.MountedPath.LastIndexOf('.')] + ".json"] = assets.ReadProperties(item, left)
                        });
                }
            }
            assets.EnsureUnchanged();
        }
        catch (BridgeException ex) when (ex.Message is "steam-containers-changed-during-export" or "ea-source-changed-during-export") { throw; }
        catch (Exception ex) { errors.Add(new { stage = "mount", error = PublicError(ex) }); }
        if (ReadIdentity(config) != identity) throw new BridgeException(request.Game == GameSource.Itr2Ea
            ? "ea-source-changed-during-export" : "steam-build-changed-during-export");
        var manifest = ReceiptHeader(request.Id, request.Game, identity);
        manifest["status"] = errors.Count == 0 ? "ok" : succeeded > 0 ? "partial" : "failed";
        manifest["requested"] = request.Assets.Select(r => new { path = r.Path, export = r.Export }).ToArray();
        if (request.Search is { } searchMetadata)
            manifest["search"] = new { query = searchMetadata.Query, pathPrefix = searchMetadata.PathPrefix,
                offset = searchMetadata.Offset, limit = searchMetadata.Limit };
        manifest["files"] = files.Select(kv => new { path = kv.Key, size = kv.Value.Length, sha256 = Sha256(kv.Value) }).ToArray();
        manifest["errors"] = errors;
        files["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        WriteAtomic(output, tmp =>
        {
            using var zip = ZipFile.Open(tmp, ZipArchiveMode.Create);
            foreach (var (name, payload) in files)
            {
                using var member = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                member.Write(payload);
            }
        });
        return;

        void Attempt(AssetRequest item, string stage, Func<IReadOnlyDictionary<string, byte[]>> get)
        {
            try
            {
                var payloads = get();
                if (payloads.Count == 0 || payloads.Keys.Any(k => !IsSafeMemberPath(k) || files.ContainsKey(k)) ||
                    payloads.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != payloads.Count ||
                    payloads.Keys.Any(k => !string.Equals(Path.GetDirectoryName(k), Path.GetDirectoryName(item.MountedPath),
                        StringComparison.OrdinalIgnoreCase))) throw new BridgeException("unexpected-export-path");
                var cost = payloads.Values.Sum(b => (long)b.Length);
                if (cost > left) throw new BridgeException("export-size-limit");
                foreach (var kv in payloads) files.Add(kv.Key, kv.Value);
                left -= cost;
                succeeded++;
            }
            catch (Exception ex) { errors.Add(new { path = item.Path, stage, error = PublicError(ex) }); }
        }
    }

    private static readonly Regex WindowsDeviceName = new(@"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsSafeMemberPath(string path) => MemberPath.IsMatch(path) && !Path.IsPathRooted(path) &&
        path.Split('/').All(segment => segment.Length > 0 && segment is not ("." or "..") &&
            !WindowsDeviceName.IsMatch(segment.Split('.')[0]));

    internal static string PublicError(Exception ex) => ex is BridgeException ? ex.Message : ex.GetType().Name;
    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void WriteAtomic(string target, byte[] raw) => WriteAtomic(target, file => File.WriteAllBytes(file, raw));
    private static void WriteAtomic(string target, Action<string> write)
    {
        var tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { write(tmp); File.Move(tmp, target, overwrite: false); }
        finally { File.Delete(tmp); }
    }
}

internal static class Program
{
    private static int Main(string[] args)
    {
        var log = Path.Combine(AppContext.BaseDirectory, "last-error.txt");
        try
        {
            switch (args)
            {
                case ["--self-test"]:
                    SelfTest.Run();
                    break;
                case ["--locate-ea", var copy, var livePaks]:
                    var layout = EaSource.Discover(copy, livePaks);
                    var report = Path.Combine(AppContext.BaseDirectory, "ea-layout.json");
                    var tmp = report + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(layout, QueueRunner.JsonOptions));
                        File.Move(tmp, report, overwrite: true);
                    }
                    finally { File.Delete(tmp); }
                    break;
                case ["--check-config", var path]:
                    var check = LoadConfig(path);
                    var build = QueueRunner.ReadIdentity(check);
                    using (var stock = new StockAssets(check, build))
                    {
                        if (check.Source == GameSource.Itr2Ea) stock.ReadPouchIndex();
                        else if (check.Source == GameSource.Itr1 && check.MappingsFile is not null) stock.LoadMappings();
                        stock.EnsureUnchanged();
                    }
                    if (QueueRunner.ReadIdentity(check) != build)
                        throw new BridgeException(check.Source == GameSource.Itr2Ea ?
                            "ea-source-changed-during-export" : "steam-build-changed-during-export");
                    break;
                case ["--config", var configPath]:
                    var cfg = LoadConfig(configPath);
                    var processes = Process.GetProcessesByName(cfg.Source.Project() + "-Win64-Shipping");
                    foreach (var p in processes) p.Dispose();
                    if (processes.Length != 0) return 0;
                    QueueRunner.RunOnce(cfg, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "state"),
                        (config, build) => new StockAssets(config, build));
                    break;
                default: throw new BridgeException("usage: EarlyVibes.ExportBridge --config <local-config.json>");
            }
            if (File.Exists(log)) File.Delete(log);
            return 0;
        }
        catch (Exception ex)
        {
            var error = QueueRunner.PublicError(ex);
            Console.Error.WriteLine(error);
            // Windowless scheduled app: keep the last setup/poll failure in the installation, not in Drive.
            try { File.WriteAllText(log, $"{DateTimeOffset.UtcNow:O} {error}\n"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return 1;
        }
    }

    private static BridgeConfig LoadConfig(string path)
    {
        var full = Path.GetFullPath(path);
        var config = BridgeConfig.Parse(File.ReadAllText(full));
        QueueRunner.ValidateConfig(config, full);
        return config;
    }
}
