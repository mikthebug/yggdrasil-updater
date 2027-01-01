using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace YggdrasilUpdater;

// Run before playing: updates the map patch, then starts ClassicUO with it when "client" is set in
// yggdrasil-updater.json. Without a client it prints the argument to add to the launcher once.
// Options: --config <file> (default: yggdrasil-updater.json next to the program), --no-wait (don't wait for Enter),
// --no-start (update only; start the game from the launcher yourself).
public static class Program
{
    public static int Main(string[] args)
    {
        var baseDirectory = AppContext.BaseDirectory;
        var configPath = Path.Combine(baseDirectory, "yggdrasil-updater.json");
        var wait = true;
        var startGame = true;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--config" && i + 1 < args.Length)
            {
                configPath = Path.GetFullPath(args[++i]);
                baseDirectory = Path.GetDirectoryName(configPath)!;
            }
            else if (args[i] == "--no-wait")
            {
                wait = false;
            }
            else if (args[i] == "--no-start")
            {
                startGame = false;
            }
        }

        Console.WriteLine("Yggdrasil updater 1.0.4");
        if (!File.Exists(configPath))
        {
            return Finish($"{configPath} is missing. It comes with the updater.", 1, wait);
        }

        UpdaterConfig config;
        try
        {
            var problem = PlayerSetup.Run(configPath, baseDirectory, wait && !Console.IsInputRedirected ? Ask : _ => null, Console.Out);
            if (problem != null)
            {
                return Finish("Nothing was changed. Start the updater again when Ultima Online is ready.", 1, wait);
            }

            config = UpdaterConfig.Load(configPath);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return Finish($"{configPath} could not be read: {e.Message}", 1, wait);
        }

        var result = PatchUpdater.Update(config, baseDirectory, Console.Out);
        if (!result.Ok)
        {
            foreach (var problem in result.Problems)
            {
                Console.WriteLine(problem);
            }

            return Finish("Nothing was changed. There may be a newer updater: https://github.com/mikthebug/yggdrasil-updater/releases/latest If not, ask the shard's staff.", 1, wait);
        }

        Console.WriteLine(result.Changed
            ? $"Map patch version {result.Version} is ready."
            : $"Map patch version {result.Version} is already up to date.");

        if (string.IsNullOrWhiteSpace(config.Client) || !startGame)
        {
            Console.WriteLine("If you start the game from a launcher, add this to the profile's extra arguments once:");
            Console.WriteLine($"  -uofilesoverride \"{result.OverrideFile}\"");
            return Finish("Then start the game as usual.", 0, wait);
        }

        var client = Path.GetFullPath(Path.Combine(baseDirectory, config.Client));
        if (PlayerSetup.ClientProblem(client) is { } clientProblem)
        {
            return Finish($"The game could not be started. {clientProblem}", 1, wait);
        }

        var start = new ProcessStartInfo
        {
            WorkingDirectory = Path.GetDirectoryName(client)!,
            UseShellExecute = false
        };

        // On Linux the game gets its own session, so closing the updater's terminal window doesn't close the game.
        var program = client.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : client;
        if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid"))
        {
            start.FileName = "/usr/bin/setsid";
            start.ArgumentList.Add("-f");
            start.ArgumentList.Add(program);
        }
        else
        {
            start.FileName = program;
        }

        if (client.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(client);
        }

        start.ArgumentList.Add("-uofilesoverride");
        start.ArgumentList.Add(result.OverrideFile);
        foreach (var argument in PlayerSetup.Arguments(config, baseDirectory))
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            Process.Start(start);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            return Finish($"The game could not be started ({client}): {e.Message}", 1, wait);
        }

        Console.WriteLine("Starting the game.");
        return 0;
    }

    // Words split on spaces; "double quotes" keep a word with spaces together, like a UO folder or a server name.
    public static List<string> SplitArguments(string text)
    {
        var words = new List<string>();
        var word = new List<char>();
        var quoted = false;
        var any = false;
        foreach (var c in text ?? "")
        {
            if (c == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (c == ' ' && !quoted)
            {
                if (any)
                {
                    words.Add(new string(word.ToArray()));
                    word.Clear();
                    any = false;
                }
            }
            else
            {
                word.Add(c);
                any = true;
            }
        }

        if (any)
        {
            words.Add(new string(word.ToArray()));
        }

        return words;
    }

    private static string Ask(string question)
    {
        Console.WriteLine(question);
        Console.Write("> ");
        return Console.ReadLine();
    }

    private static int Finish(string message, int code, bool wait)
    {
        Console.WriteLine(message);
        if (wait && !Console.IsInputRedirected)
        {
            Console.WriteLine("Press Enter to close.");
            Console.ReadLine();
        }

        return code;
    }
}
