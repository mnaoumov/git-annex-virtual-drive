# git-annex-virtual-drive

A read-only Windows drive over a [git-annex](https://git-annex.branchable.com/) repository. It shows every file with its real name and size, also the ones whose content is on a NAS only, and reads the content when a program opens the file.

The repository itself can hold no content at all, and it can be inside WSL.

## What the drive shows

1. `All`: every file of the current commit, and the files that wait to be added.
2. `Local`: the files whose content is on this machine.
3. `Outbox`: the files that lack copies, and the files that wait to be added.

Each folder has the same paths. A file whose content is not on this machine has the cloud mark (the attributes `Offline` and `RecallOnDataAccess`), so Explorer does not read it for a thumbnail.

The drive never writes. Every change to a name or to content is refused with "Access is denied". It runs no `git annex get`, and it opens the store for reading only.

## How it stays fresh

1. **Names.** One open `git cat-file --batch` process is asked for `HEAD` every few seconds. When the commit changed, only the difference is read.
2. **Local.** The `annex/objects` folders on this machine are listed, watched, and listed again every hour.
3. **Outbox.** `git annex find --lackingcopies=1` runs in the background, because it can take minutes. Its answer is saved, so the next start has it at once. On the very first start `Outbox` holds only the waiting files until the first answer.

Open windows are told about each change.

## Requirements

1. Windows 10 or later, x64, with the .NET 10 runtime.
2. WinFsp 2.2 or later: `winget install WinFsp.WinFsp`.
3. A git-annex repository, on this machine or in WSL. Locked and unlocked files both work.
4. A store with the whole content that this machine sees as a folder, such as a bare repository on a network share. Its objects are found by the lower-case hash folders of a bare repository.

## Use

1. Build it: `dotnet publish src/Windows -c Release -o <folder>`.
2. Copy `settings.example.json` and change it. Its comments explain each setting. An unknown setting is an error.
3. Show the drive: `git-annex-virtual-drive mount <settings.json>`. It runs until it is stopped.
4. Ask it for its state, as JSON: `git-annex-virtual-drive status <settings.json>`.
5. Stop it: `git-annex-virtual-drive stop <settings.json>`.

Exit codes: 0 done, 1 failed, 2 wrong usage, 3 no such drive is running.

Start it without elevation. Windows shows a drive letter of an elevated program to elevated programs only.

## Good to know

1. When the store does not answer, a read fails after 10 seconds, and reads in the next 5 seconds fail at once. Names, sizes and local files stay available.
2. The open `git` process keeps WSL running. Stop the drive before `wsl --shutdown`, or it starts WSL again.
3. A name that Windows cannot show gets full-width look-alikes for the characters it refuses. When two names differ only by case, one is shown, and `status` lists the other in `hiddenPaths`.
4. Windows reports the drive as a fixed disk. A full antivirus scan or a backup program that takes every disk would read the whole store through it, so leave the drive out there.
5. Everything can index it as a folder (Tools, Options, Folders). It reads names and sizes only.

## Build and test

1. `dotnet build git-annex-virtual-drive.slnx`
2. `dotnet run --project tests/Common.Tests`
3. `dotnet run --project tests/Windows.Tests`, which mounts a real drive and needs WinFsp
4. `pwsh scripts/check-csharp-style.ps1`

The tests make small throwaway repositories. Those that need git-annex run it on Linux or in WSL, and are skipped on Windows without it.

`src/Common` has no Windows code, so that a Linux drive can be added beside `src/Windows`.

## Licence

[MIT](LICENSE).

The drive is made with [WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos](https://github.com/winfsp/winfsp), which has its own licence, the GPLv3 with an exception for free software.
