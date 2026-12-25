using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace YggdrasilUpdater;

// The first run on a player's computer: find the Ultima Online and ClassicUO folders, or ask for
// them, and remember them in yggdrasil-updater.json. Nothing is asked again while the folders are there.
public static class PlayerSetup
{
    // ClassicUO's own folder holds the programs for every system, so only this one's are looked for.
    private static readonly string[] _clients =
        OperatingSystem.IsWindows() ? ["ClassicUO.exe", "cuo.exe"] :
        OperatingSystem.IsMacOS() ? ["ClassicUO", "ClassicUO.bin.osx", "cuo"] :
        ["ClassicUO", "ClassicUO.bin.x86_64", "cuo"];

    internal static bool IsUltimaFolder(string folder) =>
        !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) && Has(folder, "tiledata.mul") && Has(folder, "artLegacyMUL.uop");

    private static bool Has(string folder, string name) => Find(folder, name) != null;

    private static string Find(string folder, string name)
    {
        foreach (var path in Directory.EnumerateFiles(folder, name, new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive }))
        {
            return path;
        }

        return null;
    }

    // What is wrong with a game folder, or null when it will do. needed is the oldest game version the shard lets in;
    // empty means any.
    internal static string UltimaProblem(string folder, string needed)
    {
        if (!IsUltimaFolder(folder))
        {
            return "That folder doesn't hold the Ultima Online Classic Client.";
        }

        if (!Version.TryParse(needed, out var oldest))
        {
            return null;
        }

        var version = GameVersion(folder);
        if (version == null)
        {
            return "That folder has no working client.exe, so it isn't a full Ultima Online Classic Client. Install it from https://uo.com/client-download/";
        }

        return version >= oldest
            ? null
            : $"That folder has game version {version}, and the shard needs {oldest} or newer. Start Ultima Online's own patcher, let it finish, and try again.";
    }

    // The version written in client.exe (the fixed part of a Windows program's version information), on any system.
    internal static Version GameVersion(string folder)
    {
        var path = Directory.Exists(folder) ? Find(folder, "client.exe") : null;
        if (path == null)
        {
            return null;
        }

        var bytes = File.ReadAllBytes(path);
        var at = bytes.AsSpan().IndexOf(new byte[] { 0xBD, 0x04, 0xEF, 0xFE });
        if (at < 0 || at + 16 > bytes.Length)
        {
            return null;
        }

        var high = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 8));
        var low = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 12));
        return new Version((int)(high >> 16), (int)(high & 0xFFFF), (int)(low >> 16), (int)(low & 0xFFFF));
    }

    // A Windows program can't be started on another system. Updater 1.0.0 picked one there.
    private static bool IsForeign(string path) =>
        !OperatingSystem.IsWindows() && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    // Why the game's program can't be started, or null when it can.
    public static string ClientProblem(string path)
    {
        if (!File.Exists(path))
        {
            return $"{path} is missing.";
        }

        if (IsForeign(path))
        {
            return $"{path} is the Windows program. Set client in yggdrasil-updater.json to ClassicUO's program for this system.";
        }

        return OperatingSystem.IsWindows() || path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || CanRun(path)
            ? null
            : $"{path} isn't allowed to run. Allow it with: chmod +x \"{path}\"";
    }

    private static bool CanRun(string path) =>
        OperatingSystem.IsWindows() ||
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    // The program in a ClassicUO folder; a launcher's folder has it one level down.
    internal static string FindClient(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        if (File.Exists(folder))
        {
            if (!IsForeign(folder))
            {
                return folder;
            }

            folder = Path.GetDirectoryName(Path.GetFullPath(folder))!;
        }

        string first = null;
        foreach (var place in new[] { folder, Path.Combine(folder, "ClassicUO") })
        {
            foreach (var name in _clients)
            {
                var path = Path.Combine(place, name);
                if (!File.Exists(path))
                {
                    continue;
                }

                if (CanRun(path))
                {
                    return path;
                }

                first ??= path;
            }
        }

        return first;
    }

    private static IEnumerable<string> UsualFolders(string baseDirectory)
    {
        yield return Path.Combine(baseDirectory, "Ultima Online Classic");
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            var folder = Environment.GetFolderPath(root);
            if (folder.Length > 0)
            {
                yield return Path.Combine(folder, "Electronic Arts", "Ultima Online Classic");
            }
        }
    }

    // Fills in what the settings file leaves empty. ask returns the answer, or null when nobody can be asked.
    // Returns what still keeps the player from playing, or null.
    public static string Run(string configPath, string baseDirectory, Func<string, string> ask, TextWriter log)
    {
        var json = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
        if (json == null || json["askForFolders"]?.GetValueKind() != JsonValueKind.True)
        {
            return null;
        }

        var changed = false;
        string Text(string name) => json[name]?.GetValueKind() == JsonValueKind.String ? json[name].GetValue<string>() : "";
        string Full(string path) => path.Length == 0 ? "" : Path.GetFullPath(Path.Combine(baseDirectory, path));

        var needed = Text("gameVersion");
        var saved = Full(Text("ultimaOnlineDirectory"));
        var problem = UltimaProblem(saved, needed);
        if (problem != null)
        {
            if (saved.Length > 0)
            {
                log.WriteLine($"Ultima Online: {saved}");
                log.WriteLine(problem);
            }

            string found = null;
            foreach (var folder in UsualFolders(baseDirectory))
            {
                if (UltimaProblem(folder, needed) == null)
                {
                    found = folder;
                    break;
                }
            }

            found ??= Ask(ask, log, "Where is Ultima Online installed? Paste the folder's path:",
                f => UltimaProblem(f, needed), f => f);
            if (found != null)
            {
                problem = null;
                json["ultimaOnlineDirectory"] = found;
                log.WriteLine($"Ultima Online: {found}");
                changed = true;
            }
        }

        if (!File.Exists(Full(Text("client"))) || IsForeign(Text("client")))
        {
            var found = FindClient(Full(Text("client"))) ?? FindClient(baseDirectory) ?? FindClient(Path.Combine(baseDirectory, "ClassicUO")) ??
                        Ask(ask, log, "Where is ClassicUO? Paste the folder's path:",
                            f => FindClient(f) == null ? "ClassicUO was not found in that folder." : null, FindClient);
            if (found != null)
            {
                json["client"] = found;
                log.WriteLine($"ClassicUO: {found}");
                changed = true;
            }
        }

        if (changed)
        {
            using var stream = File.Create(configPath);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            json.WriteTo(writer);
        }

        return problem;
    }

    private static string Ask(Func<string, string> ask, TextWriter log, string question, Func<string, string> wrong, Func<string, string> pick)
    {
        for (var i = 0; i < 5; i++)
        {
            var answer = ask(question)?.Trim().Trim('"');
            if (string.IsNullOrEmpty(answer))
            {
                return null;
            }

            if (wrong(answer) is not { } problem)
            {
                return Path.GetFullPath(pick(answer));
            }

            log.WriteLine(problem);
        }

        return null;
    }

    // The shard's address and the player's game folder, unless clientArguments already says them.
    public static List<string> Arguments(UpdaterConfig config, string baseDirectory)
    {
        var words = Program.SplitArguments(config.ClientArguments);
        void Add(string name, string value)
        {
            if (value.Length > 0 && !words.Contains(name))
            {
                words.Add(name);
                words.Add(value);
            }
        }

        Add("-uopath", config.UltimaOnlineDirectory.Length == 0 ? "" : Path.GetFullPath(Path.Combine(baseDirectory, config.UltimaOnlineDirectory)));
        // ClassicUO remembers the version it was first set up with; an old one there gets the player dropped.
        var version = config.GameVersion.Length == 0 || config.UltimaOnlineDirectory.Length == 0
            ? null
            : GameVersion(Path.GetFullPath(Path.Combine(baseDirectory, config.UltimaOnlineDirectory)));
        Add("-clientversion", version?.ToString() ?? "");
        Add("-ip", config.Server);
        Add("-port", config.Server.Length == 0 ? "" : config.Port);
        return words;
    }
}
