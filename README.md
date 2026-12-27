# Yggdrasil updater

A small program for players of the Sorsaria shard. Run it instead of starting the game directly.

It does three things:

1. Downloads the shard's map and art patch, and checks its signature.
2. Makes changed copies of a few game files in its own folder, `YggdrasilPatch`. Your Ultima Online folder is never changed.
3. Starts ClassicUO on the shard.

What the shard is, and how to get an invitation: https://yggdrasil.home.mikthebug.se/

## What you need

- Ultima Online, the Classic Client, from https://uo.com/client-download/ and fully updated. No game files are included here.
- ClassicUO, from https://www.classicuo.eu/
- About 1 GB of free disk space for the changed copies (they take about 550 MB).

## How to use it

1. Download the file for your system from Releases, and unpack it into a folder of its own.
2. Start `YggdrasilUpdater.exe` (Windows) or `./YggdrasilUpdater` (Linux).
3. The first time, it may ask where Ultima Online and ClassicUO are. Paste the folder paths. It remembers them.
   If your game is older than the shard's, it says so: let Ultima Online's own patcher finish, then try again.

Windows may warn that the program is from an unknown publisher, because it isn't signed with a paid certificate. Only run it
if you downloaded it from this page. The release lists a SHA-256 sum you can compare with.

## Build it yourself

With the .NET 10 SDK:

    dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true -o publish

Use `linux-x64` for Linux.

## Licence

GPL 3, see `LICENSE`. The file readers come from a shard built on [ModernUO](https://github.com/modernuo/ModernUO).
Ultima Online is a trademark of Electronic Arts, which has no part in this project.
