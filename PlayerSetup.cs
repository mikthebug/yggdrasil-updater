using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace YggdrasilUpdater;

// The first run on a player's computer: find the Ultima Online and ClassicUO folders, or ask for
// them, and remember them in yggdrasil-updater.json. Nothing is asked again while the folders are there.
public static class PlayerSetup
{
    private static readonly string[] _clients = ["ClassicUO.exe", "ClassicUO", "ClassicUO.bin.x86_64", "ClassicUO.bin.osx", "cuo.exe", "cuo"];

    internal static bool IsUltimaFolder(string folder) =>
        !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) && Has(folder, "tiledata.mul") && Has(folder, "artLegacyMUL.uop");

    private static bool Has(string folder, string name)
    {
        foreach (var _ in Directory.EnumerateFiles(folder, name, new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive }))
        {
            return true;
        }

        return false;
    }

    // The program in a ClassicUO folder; a launcher's folder has it one level down.
    internal static string FindClient(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        if (File.Exists(folder))
        {
            return folder;
        }

        foreach (var place in new[] { folder, Path.Combine(folder, "ClassicUO") })
        {
            foreach (var name in _clients)
            {
                var path = Path.Combine(place, name);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        return null;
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
    public static void Run(string configPath, string baseDirectory, Func<string, string> ask, TextWriter log)
    {
        var json = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
        if (json == null || json["askForFolders"]?.GetValueKind() != JsonValueKind.True)
        {
            return;
        }

        var changed = false;
        string Text(string name) => json[name]?.GetValueKind() == JsonValueKind.String ? json[name].GetValue<string>() : "";
        string Full(string path) => path.Length == 0 ? "" : Path.GetFullPath(Path.Combine(baseDirectory, path));

        if (!IsUltimaFolder(Full(Text("ultimaOnlineDirectory"))))
        {
            string found = null;
            foreach (var folder in UsualFolders(baseDirectory))
            {
                if (IsUltimaFolder(folder))
                {
                    found = folder;
                    break;
                }
            }

            found ??= Ask(ask, log, "Where is Ultima Online installed? Paste the folder's path:",
                "That folder doesn't hold the Ultima Online Classic Client.", f => IsUltimaFolder(f) ? f : null);
            if (found != null)
            {
                json["ultimaOnlineDirectory"] = found;
                log.WriteLine($"Ultima Online: {found}");
                changed = true;
            }
        }

        if (!File.Exists(Full(Text("client"))))
        {
            var found = FindClient(baseDirectory) ?? FindClient(Path.Combine(baseDirectory, "ClassicUO")) ??
                        Ask(ask, log, "Where is ClassicUO? Paste the folder's path:", "ClassicUO was not found in that folder.", FindClient);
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
    }

    private static string Ask(Func<string, string> ask, TextWriter log, string question, string wrong, Func<string, string> check)
    {
        for (var i = 0; i < 5; i++)
        {
            var answer = ask(question)?.Trim().Trim('"');
            if (string.IsNullOrEmpty(answer))
            {
                return null;
            }

            if (check(answer) is { } found)
            {
                return Path.GetFullPath(found);
            }

            log.WriteLine(wrong);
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
        Add("-ip", config.Server);
        Add("-port", config.Server.Length == 0 ? "" : config.Port);
        return words;
    }
}
