using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Server.Yggdrasil.MapPatch;

namespace YggdrasilUpdater;

// What the player's updater does: fetch patch.json and its
// signature, refuse it unless the shard's key signed it, apply its edits to the player's OWN stock statics files exactly
// as the server's build does, and write ClassicUO's file override list so the client reads the edited copies. The stock
// UO files are never touched.
// With the same stock files as the shard, every result is checked against the patch's SHA-256 sums. The official game
// updates itself, so a player's files can be newer than the shard's: then the same edits go onto the
// player's version, our art is added only where the game has nothing, and made.json remembers what was made from what.
public sealed class UpdaterConfig
{
    public string PatchUrl { get; init; } = "";
    public string PublicKey { get; init; } = "";
    public string UltimaOnlineDirectory { get; init; } = "";
    public string OutputDirectory { get; init; } = "YggdrasilPatch";
    public string Client { get; init; } = "";
    public string ClientArguments { get; init; } = "";
    public string Server { get; init; } = "";
    public string Port { get; init; } = "2593";
    public string GameVersion { get; init; } = "";

    public static UpdaterConfig Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        string Get(string name, string fallback) =>
            root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : fallback;

        return new UpdaterConfig
        {
            PatchUrl = Get("patchUrl", ""),
            PublicKey = Get("publicKey", ""),
            UltimaOnlineDirectory = Get("ultimaOnlineDirectory", ""),
            OutputDirectory = Get("outputDirectory", "YggdrasilPatch"),
            Client = Get("client", ""),
            ClientArguments = Get("clientArguments", ""),
            Server = Get("server", ""),
            Port = Get("port", "2593"),
            GameVersion = Get("gameVersion", "")
        };
    }
}

public sealed record UpdateResult(bool Ok, int Version, string Id, string OverrideFile, bool Changed, List<string> Problems);

public static class PatchUpdater
{
    internal const int PatchFormat = 1;
    internal const string OverrideFileName = "yggdrasil-files.txt";
    internal const string SignatureFileName = "patch.sig";
    internal const string MadeFileName = "made.json";

    // More missed edits than this and the files are not another version of the same map.
    internal const int MaxMissedPercent = 10;

    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMinutes(5),
        MaxResponseContentBufferSize = 256L << 20
    };

    public static UpdateResult Update(UpdaterConfig config, string baseDirectory, TextWriter log)
    {
        var problems = new List<string>();
        UpdateResult Fail(string problem)
        {
            problems.Add(problem);
            return new UpdateResult(false, 0, null, null, false, problems);
        }

        if (string.IsNullOrWhiteSpace(config.PatchUrl) || string.IsNullOrWhiteSpace(config.PublicKey))
        {
            return Fail("yggdrasil-updater.json needs the shard's patchUrl and publicKey.");
        }

        byte[] patch;
        string signature;
        try
        {
            log.WriteLine($"Fetching {config.PatchUrl}");
            patch = Fetch(config.PatchUrl, baseDirectory);
            signature = System.Text.Encoding.UTF8.GetString(Fetch(Sibling(config.PatchUrl, SignatureFileName), baseDirectory));
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException
                                      or TaskCanceledException or UriFormatException)
        {
            return Fail($"The map patch could not be fetched: {e.Message}");
        }

        if (!SignatureMatches(patch, signature, config.PublicKey))
        {
            return Fail("The map patch's signature doesn't match the shard's key, so it was not applied.");
        }

        var uoDirectory = FindUltimaOnline(config, baseDirectory);
        if (uoDirectory == null)
        {
            return Fail("Your Ultima Online folder was not found. Set ultimaOnlineDirectory in yggdrasil-updater.json.");
        }

        var output = Path.GetFullPath(Path.Combine(baseDirectory, config.OutputDirectory));
        Directory.CreateDirectory(output);

        int version;
        string id;
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overrides = new List<(string Name, string Path)>();
        var changed = false;
        var made = Made.Load(output, Convert.ToHexStringLower(SHA256.HashData(patch)));

        try
        {
            using var doc = JsonDocument.Parse(patch);
            var root = doc.RootElement;
            if (root.GetProperty("format").GetInt32() != PatchFormat)
            {
                return Fail("This map patch needs a newer updater.");
            }

            id = root.GetProperty("id").GetString();
            version = root.TryGetProperty("version", out var v) ? v.GetInt32() : 0;

            foreach (var map in root.GetProperty("maps").EnumerateArray())
            {
                var n = map.GetProperty("fileIndex").GetInt32();
                var result = map.GetProperty("result");
                var stock = map.GetProperty("stock");
                var names = new List<string>();
                foreach (var file in result.EnumerateObject())
                {
                    names.Add(file.Name);
                    keep.Add(file.Name);
                    overrides.Add((file.Name, Path.Combine(output, file.Name)));
                }

                // Already made by an earlier run.
                var current = true;
                foreach (var name in names)
                {
                    var path = Path.Combine(output, name);
                    current &= File.Exists(path) && Sha256(path) == result.GetProperty(name).GetString();
                }

                if (current)
                {
                    continue;
                }

                var sameStock = true;
                var stockPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in names)
                {
                    var path = FindFile(uoDirectory, name);
                    if (path == null)
                    {
                        return Fail($"{name} is missing from {uoDirectory}.");
                    }

                    var stockSum = made.Stock(name, path);
                    sameStock &= stockSum == stock.GetProperty(name).GetString();
                    stockPaths[name] = path;
                }

                if (!sameStock && names.TrueForAll(made.IsCurrent))
                {
                    continue;
                }

                var otherVersion = false;
                foreach (var name in names)
                {
                    otherVersion |= name.EndsWith(".mul", StringComparison.OrdinalIgnoreCase) &&
                                    made.Stock(name, stockPaths[name]) != stock.GetProperty(name).GetString();
                }

                var blockHeight = map.GetProperty("blockHeight").GetInt32();
                var edits = map.GetProperty("edits");
                var missed = 0;
                string indexName = $"staidx{n}.mul", dataName = $"statics{n}.mul", landName = $"map{n}LegacyMUL.uop";
                if (stockPaths.ContainsKey(indexName) && stockPaths.ContainsKey(dataName))
                {
                    var file = YggdrasilStaticsFile.Load(stockPaths[indexName], stockPaths[dataName], blockHeight);
                    missed += Apply(file, edits);
                    WriteReplacing(file, Path.Combine(output, indexName), Path.Combine(output, dataName));
                }

                if (stockPaths.TryGetValue(landName, out var landStock))
                {
                    var landOut = Path.Combine(output, landName);
                    using (var land = YggdrasilLandFile.Open(landStock, blockHeight))
                    {
                        otherVersion |= made.Stock(landName, landStock) != stock.GetProperty(landName).GetString() &&
                                        !(map.TryGetProperty("landContent", out var content) && content.GetString() == land.ContentDigest());
                        missed += ApplyLand(land, edits);
                        using var stream = File.Create(landOut + ".tmp");
                        land.Write(stream);
                    }

                    File.Move(landOut + ".tmp", landOut, true);
                }

                var mapName = map.GetProperty("map").GetString();
                if (!sameStock && (otherVersion ? missed * 100 > edits.GetArrayLength() * MaxMissedPercent : missed > 0))
                {
                    foreach (var name in names)
                    {
                        File.Delete(Path.Combine(output, name));
                    }

                    return Fail($"Your {mapName} map is too different from the shard's to be patched ({missed} changes didn't fit).");
                }

                foreach (var name in names)
                {
                    var path = Path.Combine(output, name);
                    if (!sameStock && File.Exists(path))
                    {
                        made.Remember(name, path);
                        continue;
                    }

                    if (!File.Exists(path) || Sha256(path) != result.GetProperty(name).GetString())
                    {
                        File.Delete(path);
                        return Fail($"The patched {name} came out different from the shard's ({missed} edits didn't apply).");
                    }
                }

                log.WriteLine($"Patched {mapName} ({string.Join(", ", names)}).");
                if (otherVersion)
                {
                    log.WriteLine($"Your game is another version than the shard's, so a few places in {mapName} may look different until the shard updates too.");
                }

                changed = true;
            }

            // Own art: our images appended to copies of the stock archives, our item entries, buff icons.
            if (root.TryGetProperty("art", out var art))
            {
                var problem = ApplyArt(art, uoDirectory, output, keep, overrides, ClientFolder(config, baseDirectory), log, ref changed, made);
                if (problem != null)
                {
                    return Fail(problem);
                }
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
        {
            return Fail($"The map patch could not be read: {e.Message}");
        }

        // Maps the patch no longer changes go back to the stock files.
        foreach (var pattern in (ReadOnlySpan<string>)
                 ["statics*.mul", "staidx*.mul", "map*LegacyMUL.uop", "artLegacyMUL.uop", "gumpartLegacyMUL.uop", "tiledata.mul", "animdata.mul",
                  YggdrasilArtFiles.MultiFile, YggdrasilArtFiles.EquipmentFile,
                  YggdrasilArtFiles.CreatureDataName, YggdrasilArtFiles.CreatureIndexName, YggdrasilArtFiles.CreatureTypesName])
        {
            foreach (var stale in Directory.GetFiles(output, pattern))
            {
                if (!keep.Contains(Path.GetFileName(stale)))
                {
                    File.Delete(stale);
                    changed = true;
                }
            }
        }

        made.Save();
        var overrideFile = Path.Combine(output, OverrideFileName);
        using (var writer = new StreamWriter(overrideFile))
        {
            writer.WriteLine($"# Yggdrasil map patch version {version} ({id}), written by the Yggdrasil updater.");
            foreach (var (name, path) in overrides)
            {
                if (path.Contains('='))
                {
                    return Fail($"ClassicUO can't read a file path with '=' in it: {path}");
                }

                writer.WriteLine($"{name}={path}");
            }
        }

        return new UpdateResult(true, version, id, overrideFile, changed, problems);
    }

    // ClassicUO's folder, from "client" in yggdrasil-updater.json; null when the game is started from a launcher.
    private static string ClientFolder(UpdaterConfig config, string baseDirectory) =>
        string.IsNullOrWhiteSpace(config.Client)
            ? null
            : Path.GetDirectoryName(Path.GetFullPath(Path.Combine(baseDirectory, config.Client)));

    // Returns a problem, or null when the art is in place.
    internal static string ApplyArt(
        JsonElement art, string uoDirectory, string output, HashSet<string> keep, List<(string Name, string Path)> overrides,
        string clientFolder, TextWriter log, ref bool changed, Made made = null
    )
    {
        made ??= Made.Load(output, "");
        var stock = art.GetProperty("stock");
        var result = art.GetProperty("result");
        var hasComposed = art.TryGetProperty("composed", out var composed);
        foreach (var file in result.EnumerateObject())
        {
            var name = file.Name;
            var path = Path.Combine(output, name);
            var composes = hasComposed && composed.GetProperty("result").TryGetProperty(name, out _);
            var wanted = composes ? composed.GetProperty("result").GetProperty(name).GetString() : file.Value.GetString();
            keep.Add(name);
            overrides.Add((name, path));
            if (File.Exists(path) && Sha256(path) == wanted)
            {
                continue;
            }

            var stockPath = FindFile(uoDirectory, name);
            if (stockPath == null)
            {
                return $"{name} is missing from {uoDirectory}.";
            }

            // Our images and item entries only add to the file, so they go onto another version of the game as well.
            // AppendUop refuses a number the game already uses; art comes before tiledata, which that covers too.
            var sameStock = made.Stock(name, stockPath) == stock.GetProperty(name).GetString();
            if (!sameStock && made.IsCurrent(name))
            {
                continue;
            }

            if (name.Equals("tiledata.mul", StringComparison.OrdinalIgnoreCase))
            {
                var tiles = new List<(int, byte[])>();
                foreach (var tile in art.GetProperty("tiles").EnumerateArray())
                {
                    tiles.Add((tile.GetProperty("id").GetInt32(), tile.GetProperty("data").GetBytesFromBase64()));
                }

                YggdrasilArtFiles.PatchTileData(stockPath, path, tiles);
            }
            else
            {
                var gumps = name.Equals("gumpartLegacyMUL.uop", StringComparison.OrdinalIgnoreCase);
                var entries = new List<(string, byte[])>();
                foreach (var entry in art.GetProperty(gumps ? "gumps" : "items").EnumerateArray())
                {
                    var id = entry.GetProperty("id").GetInt32();
                    entries.Add((gumps ? YggdrasilArtFiles.GumpName(id) : YggdrasilArtFiles.ArtName(id), entry.GetProperty("data").GetBytesFromBase64()));
                }

                if (composes)
                {
                    try
                    {
                        entries.AddRange(gumps ? ComposeGumps(composed, stockPath) : ComposeItems(composed, stockPath));
                    }
                    catch (InvalidDataException e) when (!sameStock)
                    {
                        // Another version of the game: everything else still works.
                        log.WriteLine($"Some of the shard's pictures won't show with your version of the game: {e.Message}");
                    }
                }

                YggdrasilArtFiles.AppendUop(stockPath, path, entries);
            }

            if (!sameStock)
            {
                made.Remember(name, path);
            }
            else if (Sha256(path) != wanted)
            {
                File.Delete(path);
                return $"The patched {name} came out different from the shard's.";
            }

            log.WriteLine($"Added the shard's art to {name}.");
            changed = true;
        }

        if (hasComposed && composed.TryGetProperty("equipment", out var equipment))
        {
            var problem = ApplyEquipment(equipment, uoDirectory, output, keep, overrides, log, ref changed, made);
            if (problem != null)
            {
                return problem;
            }
        }

        // Spell effect animations.
        if (art.TryGetProperty("animdata", out var anim))
        {
            const string name = "animdata.mul";
            var path = Path.Combine(output, name);
            var wanted = anim.GetProperty("result").GetString();
            keep.Add(name);
            overrides.Add((name, path));
            if (!File.Exists(path) || Sha256(path) != wanted)
            {
                var stockPath = FindFile(uoDirectory, name);
                if (stockPath == null)
                {
                    return $"{name} is missing from {uoDirectory}.";
                }

                var sameStock = made.Stock(name, stockPath) == anim.GetProperty("stock").GetString();
                if (sameStock || !made.IsCurrent(name))
                {
                    var entries = new List<(int, byte[])>();
                    foreach (var entry in anim.GetProperty("entries").EnumerateArray())
                    {
                        entries.Add((entry.GetProperty("id").GetInt32(), entry.GetProperty("data").GetBytesFromBase64()));
                    }

                    YggdrasilArtFiles.PatchAnimData(stockPath, path, entries);
                    if (!sameStock)
                    {
                        made.Remember(name, path);
                    }
                    else if (Sha256(path) != wanted)
                    {
                        File.Delete(path);
                        return $"The patched {name} came out different from the shard's.";
                    }

                    log.WriteLine($"Added the shard's spell effects to {name}.");
                    changed = true;
                }
            }
        }

        if (art.TryGetProperty("creatures", out var creatures))
        {
            var problem = ApplyCreatures(creatures, uoDirectory, output, keep, overrides, log, ref changed, made);
            if (problem != null)
            {
                return problem;
            }
        }

        // House foundations of the shard's own sizes.
        if (art.TryGetProperty("multis", out var multis))
        {
            const string name = YggdrasilArtFiles.MultiFile;
            var path = Path.Combine(output, name);
            var wanted = multis.GetProperty("result").GetString();
            keep.Add(name);
            overrides.Add((name, path));
            if (!File.Exists(path) || Sha256(path) != wanted)
            {
                var stockPath = FindFile(uoDirectory, name);
                if (stockPath == null)
                {
                    return $"{name} is missing from {uoDirectory}.";
                }

                var sameStock = made.Stock(name, stockPath) == multis.GetProperty("stock").GetString();
                if (sameStock || !made.IsCurrent(name))
                {
                    var entries = new List<(string, byte[])>();
                    var lengths = new List<int>();
                    foreach (var entry in multis.GetProperty("entries").EnumerateArray())
                    {
                        entries.Add((YggdrasilArtFiles.MultiName(entry.GetProperty("id").GetInt32()), entry.GetProperty("data").GetBytesFromBase64()));
                        lengths.Add(entry.GetProperty("length").GetInt32());
                    }

                    YggdrasilArtFiles.AppendUop(stockPath, path, entries, lengths);
                    if (!sameStock)
                    {
                        made.Remember(name, path);
                    }
                    else if (Sha256(path) != wanted)
                    {
                        File.Delete(path);
                        return $"The patched {name} came out different from the shard's.";
                    }

                    log.WriteLine($"Added the shard's house foundations to {name}.");
                    changed = true;
                }
            }
        }

        var icons = new Dictionary<int, int>();
        foreach (var buff in art.GetProperty("buffIcons").EnumerateArray())
        {
            icons[buff.GetProperty("icon").GetInt32()] = buff.GetProperty("gump").GetInt32();
        }

        if (icons.Count > 0)
        {
            if (clientFolder == null)
            {
                log.WriteLine("Set \"client\" in yggdrasil-updater.json so the updater can add the shard's buff icons to ClassicUO.");
            }
            else
            {
                var folder = Path.Combine(clientFolder, "Data", "Client");
                Directory.CreateDirectory(folder);
                var buffPath = Path.Combine(folder, "buff.txt");
                var text = YggdrasilArtFiles.BuffText(icons);
                if (!File.Exists(buffPath) || File.ReadAllText(buffPath) != text)
                {
                    File.WriteAllText(buffPath, text);
                    log.WriteLine($"Wrote the shard's buff icons to {buffPath}.");
                    changed = true;
                }
            }
        }

        return null;
    }

    // Pictures put together from the player's own files.
    private static List<(string, byte[])> ComposeItems(JsonElement composed, string stockPath)
    {
        var copies = new List<(int, int)>();
        foreach (var copy in composed.GetProperty("copies").EnumerateArray())
        {
            copies.Add((copy.GetProperty("id").GetInt32(), copy.GetProperty("from").GetInt32()));
        }

        return YggdrasilArtFiles.ComposeItems(stockPath, copies);
    }

    private static List<(string, byte[])> ComposeGumps(JsonElement composed, string stockPath)
    {
        var overlays = new List<(int, int, int, int, byte[])>();
        foreach (var o in composed.GetProperty("overlays").EnumerateArray())
        {
            overlays.Add((
                o.GetProperty("id").GetInt32(), o.GetProperty("under").GetInt32(), o.GetProperty("x").GetInt32(),
                o.GetProperty("y").GetInt32(), o.GetProperty("data").GetBytesFromBase64()
            ));
        }

        return YggdrasilArtFiles.ComposeGumps(stockPath, overlays);
    }

    private static string ApplyEquipment(
        JsonElement equipment, string uoDirectory, string output, HashSet<string> keep,
        List<(string Name, string Path)> overrides, TextWriter log, ref bool changed, Made made
    )
    {
        const string name = YggdrasilArtFiles.EquipmentFile;
        var path = Path.Combine(output, name);
        var wanted = equipment.GetProperty("result").GetString();
        keep.Add(name);
        overrides.Add((name, path));
        if (File.Exists(path) && Sha256(path) == wanted)
        {
            return null;
        }

        var stockPath = FindFile(uoDirectory, name);
        if (stockPath == null)
        {
            return $"{name} is missing from {uoDirectory}.";
        }

        var sameStock = made.Stock(name, stockPath) == equipment.GetProperty("stock").GetString();
        if (!sameStock && made.IsCurrent(name))
        {
            return null;
        }

        var lines = new List<string>();
        foreach (var line in equipment.GetProperty("lines").EnumerateArray())
        {
            lines.Add(line.GetString());
        }

        YggdrasilArtFiles.PatchEquipment(stockPath, path, lines);
        if (!sameStock)
        {
            made.Remember(name, path);
        }
        else if (Sha256(path) != wanted)
        {
            File.Delete(path);
            return $"The patched {name} came out different from the shard's.";
        }

        log.WriteLine($"Added the shard's clothes to {name}.");
        changed = true;
        return null;
    }

    // The shard's own creatures: three files that belong together, so they are made together.
    private static string ApplyCreatures(
        JsonElement creatures, string uoDirectory, string output, HashSet<string> keep,
        List<(string Name, string Path)> overrides, TextWriter log, ref bool changed, Made made
    )
    {
        string[] names = [YggdrasilArtFiles.CreatureDataName, YggdrasilArtFiles.CreatureIndexName, YggdrasilArtFiles.CreatureTypesName];
        var stock = creatures.GetProperty("stock");
        var result = creatures.GetProperty("result");
        var current = Array.TrueForAll(
            names,
            name => File.Exists(Path.Combine(output, name)) && Sha256(Path.Combine(output, name)) == result.GetProperty(name).GetString()
        );

        if (!current)
        {
            var stockPaths = new string[names.Length];
            var sameStock = true;
            for (var i = 0; i < names.Length; i++)
            {
                stockPaths[i] = FindFile(uoDirectory, names[i]);
                if (stockPaths[i] == null)
                {
                    return $"{names[i]} is missing from {uoDirectory}.";
                }

                sameStock &= made.Stock(names[i], stockPaths[i]) == stock.GetProperty(names[i]).GetString();
            }

            if (sameStock || !Array.TrueForAll(names, made.IsCurrent))
            {
                var bodies = new List<(int, List<(int, byte[])>)>();
                foreach (var body in creatures.GetProperty("bodies").EnumerateArray())
                {
                    var blocks = new List<(int, byte[])>();
                    foreach (var block in body.GetProperty("blocks").EnumerateArray())
                    {
                        blocks.Add((block.GetProperty("id").GetInt32(), block.GetProperty("data").GetBytesFromBase64()));
                    }

                    bodies.Add((body.GetProperty("id").GetInt32(), blocks));
                }

                try
                {
                    YggdrasilArtFiles.PatchCreatures(stockPaths[0], stockPaths[1], stockPaths[2], output, bodies);
                }
                catch (InvalidDataException e) when (!sameStock)
                {
                    // A newer game took the number: everything else still works, so only the creatures are left out.
                    log.WriteLine($"The shard's own creatures won't show with your version of the game: {e.Message}");
                    return null;
                }

                foreach (var name in names)
                {
                    var path = Path.Combine(output, name);
                    if (!sameStock)
                    {
                        made.Remember(name, path);
                    }
                    else if (Sha256(path) != result.GetProperty(name).GetString())
                    {
                        File.Delete(path);
                        return $"The patched {name} came out different from the shard's.";
                    }
                }

                log.WriteLine("Added the shard's own creatures.");
                changed = true;
            }
        }

        foreach (var name in names)
        {
            keep.Add(name);
            overrides.Add((name, Path.Combine(output, name)));
        }

        return null;
    }

    private static byte[] Fetch(string location, string baseDirectory)
    {
        if (location.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            location.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return _http.GetByteArrayAsync(location).GetAwaiter().GetResult();
        }

        var path = location.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(location).LocalPath : location;
        return File.ReadAllBytes(Path.Combine(baseDirectory, path));
    }

    private static string Sibling(string location, string name)
    {
        if (location.Contains("://", StringComparison.Ordinal))
        {
            return new Uri(new Uri(location), name).ToString();
        }

        return Path.Combine(Path.GetDirectoryName(location) ?? "", name);
    }

    internal static bool SignatureMatches(byte[] patch, string signature, string publicKey)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey.Trim()), out _);
            return key.VerifyData(patch, Convert.FromBase64String(signature.Trim()), HashAlgorithmName.SHA256);
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return false;
        }
    }

    // The configured folder, or the one ClassicUO's settings.json next to the client names.
    private static string FindUltimaOnline(UpdaterConfig config, string baseDirectory)
    {
        if (!string.IsNullOrWhiteSpace(config.UltimaOnlineDirectory))
        {
            var folder = Path.GetFullPath(Path.Combine(baseDirectory, config.UltimaOnlineDirectory));
            return Directory.Exists(folder) ? folder : null;
        }

        if (string.IsNullOrWhiteSpace(config.Client))
        {
            return null;
        }

        var settings = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Path.Combine(baseDirectory, config.Client)))!, "settings.json");
        if (!File.Exists(settings))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(settings));
            return doc.RootElement.TryGetProperty("ultimaonlinedirectory", out var e) && Directory.Exists(e.GetString())
                ? e.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string FindFile(string folder, string name)
    {
        var options = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive };
        foreach (var file in Directory.EnumerateFiles(folder, name, options))
        {
            return file;
        }

        return null;
    }

    // The same edits, in the same order, with the same rules as the server's YggdrasilMapEdits.Apply. Returns how many
    // didn't apply; the result sums catch any difference anyway.
    internal static int Apply(YggdrasilStaticsFile file, JsonElement edits)
    {
        var missed = 0;
        foreach (var e in edits.EnumerateArray())
        {
            var kind = e.GetProperty("kind").GetString();
            var at = e.GetProperty("at");
            var (x, y, z) = (at[0].GetInt32(), at[1].GetInt32(), at[2].GetInt32());
            var art = ParseArt(e.GetProperty("art").GetString());
            var hue = e.TryGetProperty("hue", out var h) ? h.GetInt32() : 0;

            try
            {
                if (kind is "Land" or "Height")
                {
                    continue; // ApplyLand
                }

                switch (kind)
                {
                    case "Remove" when file.Remove(x, y, z, art, hue):
                    case "Add" when file.Add(x, y, z, art, hue):
                        {
                            break;
                        }
                    case "Move" when file.Remove(x, y, z, art, hue):
                        {
                            var to = e.GetProperty("to");
                            if (!file.Add(to[0].GetInt32(), to[1].GetInt32(), to[2].GetInt32(), art, hue))
                            {
                                file.Add(x, y, z, art, hue);
                                missed++;
                            }

                            break;
                        }
                    default:
                        {
                            missed++;
                            break;
                        }
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                missed++;
            }
        }

        return missed;
    }

    // Land edits in list order, as the server's YggdrasilMapEdits.ApplyLand.
    internal static int ApplyLand(YggdrasilLandFile land, JsonElement edits)
    {
        var missed = 0;
        foreach (var e in edits.EnumerateArray())
        {
            var kind = e.GetProperty("kind").GetString();
            var at = e.GetProperty("at");
            if (kind == "Height")
            {
                if (!land.SetHeight(at[0].GetInt32(), at[1].GetInt32(), at[2].GetInt32()))
                {
                    missed++;
                }

                continue;
            }

            if (kind != "Land")
            {
                continue;
            }

            if (!land.Paint(at[0].GetInt32(), at[1].GetInt32(), ParseArt(e.GetProperty("art").GetString())))
            {
                missed++;
            }
        }

        return missed;
    }

    private static int ParseArt(string text) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt32(text[2..], 16)
            : int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    private static void WriteReplacing(YggdrasilStaticsFile file, string indexPath, string dataPath)
    {
        using (var index = File.Create(indexPath + ".tmp"))
        using (var data = File.Create(dataPath + ".tmp"))
        {
            file.Write(index, data);
        }

        File.Move(indexPath + ".tmp", indexPath, true);
        File.Move(dataPath + ".tmp", dataPath, true);
    }

    // What the updater made from which stock file and patch, for players whose game is another version than the shard's.
    internal sealed class Made
    {
        private readonly Dictionary<string, (string Stock, string Patch, string Result)> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _stock = new(StringComparer.OrdinalIgnoreCase);
        private string _folder;
        private string _patch;

        public static Made Load(string folder, string patch)
        {
            var made = new Made { _folder = folder, _patch = patch };
            var path = Path.Combine(folder, MadeFileName);
            if (!File.Exists(path))
            {
                return made;
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                foreach (var file in doc.RootElement.EnumerateObject())
                {
                    made._files[file.Name] = (
                        file.Value.GetProperty("stock").GetString(),
                        file.Value.GetProperty("patch").GetString(),
                        file.Value.GetProperty("result").GetString()
                    );
                }
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                made._files.Clear(); // make the files again
            }

            return made;
        }

        // The stock file's sum, worked out once each run.
        public string Stock(string name, string path) =>
            _stock.TryGetValue(name, out var sum) ? sum : _stock[name] = Sha256(path);

        public bool IsCurrent(string name)
        {
            var path = Path.Combine(_folder, name);
            return _files.TryGetValue(name, out var file) && file.Patch == _patch && _stock.TryGetValue(name, out var stock) &&
                   file.Stock == stock && File.Exists(path) && Sha256(path) == file.Result;
        }

        public void Remember(string name, string path) => _files[name] = (_stock[name], _patch, Sha256(path));

        public void Save()
        {
            var path = Path.Combine(_folder, MadeFileName);
            if (_files.Count == 0)
            {
                return;
            }

            using var stream = File.Create(path);
            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            json.WriteStartObject();
            foreach (var (name, file) in _files)
            {
                json.WriteStartObject(name);
                json.WriteString("stock", file.Stock);
                json.WriteString("patch", file.Patch);
                json.WriteString("result", file.Result);
                json.WriteEndObject();
            }

            json.WriteEndObject();
        }
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
