# git-annex-virtual-drive

A Windows drive over a [git-annex](https://git-annex.branchable.com/) repository. It shows every file with its real name and size, also the ones whose content is on a NAS only, and reads the content when a program opens the file. Names can change there too, and each series of changes becomes one commit that can be undone.

The repository itself can hold no content at all, and it can be inside WSL.

![Four files of the drive in Explorer. Three have the offline mark, because their content is not on this machine](images/explorer.png)

Here only the content of `fjord.jpg` is on this machine. The other three have Explorer's offline mark, the small box.

## What the drive shows

1. `All`: every file of the current commit, and the files that wait to be added.
2. `Local`: the files whose content is on this machine.
3. `Outbox`: the files that lack copies, and the files that wait to be added.

Each folder has the same paths. A file whose content is not on this machine has the attributes `Offline` and `RecallOnDataAccess`. Explorer shows them as the offline mark, and it does not read the file for a thumbnail.

Content is never changed: writing to a file, replacing one and adding one are refused with "Access is denied". The drive runs no `git annex get`, and it opens the store for reading only. Names can change in `All` when the settings allow it.

## Renaming, moving and deleting

Without `changes` in the settings the drive is read-only. With it:

1. **In `All` you can rename, move and delete files and folders, and make folders.** `Local` and `Outbox` stay read-only and follow.
2. **No content is read, copied or hashed for it,** however many files there are. A delete removes the name only. The content stays in every store until you remove it there with git-annex itself.
3. **A series becomes one commit.** It ends when no change came for `quietSeconds` (60), and when the drive is stopped.
4. **Undo:** `git-annex-virtual-drive undo <settings.json>` takes back the last series with a new commit, and run again, the one before. With the id of a commit of the drive it undoes that one, an undo too. It refuses when one of the paths was changed again since.
5. **Nothing is lost when the drive or the PC stops.** A change is on the disk, in `changes.jsonl` in the state folder, before the program that asked for it hears that it is done. The next start goes on from there.
6. **Other writers in the repository are safe.** The commit is built beside the index and taken in with `git merge --ff-only`, so what others have staged or committed stays. When a new commit has a file where the drive moved one, the moved file gets another name, such as `name (2).txt`. A file that was deleted in the drive and changed by somebody else comes back.
7. **The `pre-commit` hook of the repository judges each commit.** When it refuses, the changes stay pending, `status` says why, and it is tried again. Rename the file in question, and it goes on.

What is refused:

1. Changes of a file that waits outside the repository, or of a folder with one in it ("in use by another program").
2. Changes under `readOnlyPaths`, and of the names of `fixedFolders` and the folders above them.
3. Names that begin with `.git`, and names over 255 bytes, which are 127 Cyrillic letters.

An emptied folder stays until you delete it, but git knows no empty folders, so only the drive shows it. An unlocked file is taken out of the old path and checked out at the new one, as `git merge` does it.

## How it stays fresh

1. **Names.** One open `git cat-file --batch` process is asked for `HEAD` every few seconds. When the commit changed, only the difference is read.
2. **Local.** The `annex/objects` folders on this machine are listed, watched, and listed again every hour.
3. **Outbox.** `git annex find --lackingcopies=1` runs in the background, because it can take minutes. Its answer is saved, so the next start has it at once. On the very first start `Outbox` holds only the waiting files until the first answer.

Open windows are told about each change.

## Requirements

1. Windows 10 or later, x64, with the .NET 10 runtime. There is no ready-made download yet, so you also need the .NET SDK, 10 or later, to build it.
2. WinFsp 2.2 or later: `winget install WinFsp.WinFsp`.
3. A git-annex repository, on this machine or in WSL, with git 2.38 or later. Locked and unlocked files both work.
4. A store with the whole content that this machine sees as a folder, such as a bare repository on a network share. Its objects are found by the lower-case hash folders of a bare repository.

## Use

1. Build it: `dotnet publish src/Windows -c Release -o <folder>`.
2. Copy `settings.example.json` and change it. Its comments explain each setting. An unknown setting is an error.
3. Show the drive: `git-annex-virtual-drive mount <settings.json>`. It runs until it is stopped.
4. Ask it for its state, as JSON: `git-annex-virtual-drive status <settings.json>`.
5. Stop it: `git-annex-virtual-drive stop <settings.json>`. Pending changes are committed first.
6. Undo the last series of changes: `git-annex-virtual-drive undo <settings.json>`.

Exit codes: 0 done, 1 failed, 2 wrong usage, 3 no such drive is running.

Start it without elevation. Windows keeps drive letters apart for elevated programs: they do not see the drive of a program that is not elevated, and the other way round.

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

## See also

| Tool | What it does | How this drive differs |
| --- | --- | --- |
| [`datalad-fuse`](https://github.com/datalad/datalad-fuse) | Mounts a DataLad dataset or a git-annex repository with FUSE, and reads only the needed parts of a file from the web addresses that git-annex knows | For Windows. Reads from a store that this machine sees as a folder, shows which files are local and which lack copies, and can change names |
| [`git-annex-browser`](https://github.com/janttsu/git-annex-browser) | A terminal interface to browse a repository | A drive, so every program can open the files |
| [`git-annex-turtle`](https://github.com/andrewringler/git-annex-turtle) | Badges and menus for git-annex in Finder, on macOS | For Windows, and the repository needs no content or work tree that Windows can read |
| [`sharebox-fs`](https://github.com/chmduquesne/sharebox-fs) | A FUSE file system over git-annex that synchronises machines. No longer developed | For Windows. Never changes content |

Last searched for similar tools on 2026-12-30.

## Changelog

All notable changes to this project will be documented in the [CHANGELOG](./CHANGELOG.md).

## Support

<!-- markdownlint-disable MD033 -->

<a href="https://www.buymeacoffee.com/mnaoumov" target="_blank"><img src="https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png" alt="Buy Me A Coffee" height="60" width="217"></a>

<!-- markdownlint-enable MD033 -->

### Filing an issue (for AI agents and humans)

Open issues through the [issue forms](https://github.com/mnaoumov/git-annex-virtual-drive/issues/new/choose), not as blank issues.

Filing from the CLI or the API (`gh issue create --body`, or an AI agent filing for you) skips the form, and `gh issue create --template` cannot load an issue form. In that case, open the matching form in [`.github/ISSUE_TEMPLATE/`](https://github.com/mnaoumov/git-annex-virtual-drive/tree/HEAD/.github/ISSUE_TEMPLATE), copy every field as a `### <label>` heading in the form's order, and fill in each one. Always state the version you used and your operating system.

## Licence

[MIT](LICENSE).

The drive is made with [WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos](https://github.com/winfsp/winfsp), which has its own licence, the GPLv3 with an exception for free software.
