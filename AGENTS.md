# git-annex-virtual-drive

The [README](README.md) says what the drive does and how to run it. This file is for whoever changes it.

## Layout

1. `src/Common`: no Windows code. `Settings`, `AnnexKey` (key, size, object path), `Tree` (every name in memory, with its state), `Repository` (git and git-annex processes), `ContentReader` (blocks of content by key), `Store` (keeps the tree fresh).
2. `src/Windows`: `ReadOnlyDrive` (WinFsp), `WindowsNames`, `Program` (command line and named pipe).
3. `tests/Shared/TestStore.cs`: a throwaway repository with pointers and objects, made without git-annex.

## Rules

1. **Nothing about one store is in the code, the tests or the docs.** Each address, path and rule is a setting.
2. **The drive never writes.** Every callback that changes something returns `STATUS_ACCESS_DENIED`. A new WinFsp version can add callbacks, so check its base class.
3. **A read of the store is asynchronous** (`STATUS_PENDING`) and has a time limit. A synchronous one hangs Explorer when the store is off.
4. **Any `IOException` but a missing file, a missing folder or the end of the file means that the store does not answer.** Do not ask the share again after an error: that call can block.
5. **A local object changed long after it was made is not trusted**, because a program can change a hard-linked file in place. It is read from the store.
6. `git annex find` takes `--print0`. Its output is read to the end: cutting it off through `wsl.exe` hangs.
7. Stop `git cat-file` by closing its input. A kill reaches only the launcher of a shim or of `wsl.exe`.

## Style

`.editorconfig`, `dotnet format`, and `scripts/check-csharp-style.ps1`. The build has no warnings.
