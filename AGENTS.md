# git-annex-virtual-drive

The [README](README.md) says what the drive does and how to run it. This file is for whoever changes it.

## Filing an issue (for AI agents and humans)

Open issues through the [issue forms](https://github.com/mnaoumov/git-annex-virtual-drive/issues/new/choose), not as blank issues.

Filing from the CLI or the API (`gh issue create --body`, or an AI agent filing for you) skips the form, and `gh issue create --template` cannot load an issue form. In that case, open the matching form in [`.github/ISSUE_TEMPLATE/`](https://github.com/mnaoumov/git-annex-virtual-drive/tree/HEAD/.github/ISSUE_TEMPLATE), copy every field as a `### <label>` heading in the form's order, and fill in each one. Always state the version you used and your operating system.

## Layout

1. `src/Common`: no Windows code. `Settings`, `AnnexKey` (key, size, object path), `Tree` (every name in memory, with its state), `Repository` (git and git-annex processes), `ContentReader` (blocks of content by key), `Store` (keeps the tree fresh), `Changes` (changes of names and their commits), `Journal` (the changes on the disk), `Series` (what a commit does to each path).
2. `src/Windows`: `Drive` (WinFsp), `WindowsNames`, `Program` (command line and named pipe).
3. `tests/Shared/TestStore.cs`: a throwaway repository with pointers and objects, made without git-annex.

## Rules

1. **Nothing about one store is in the code, the tests or the docs.** Each address, path and rule is a setting.
2. **The drive never writes content.** Every callback that changes something else than a name returns `STATUS_ACCESS_DENIED`. A new WinFsp version can add callbacks, so check its base class. Without `changes` in the settings no name changes either.
3. **A read of the store is asynchronous** (`STATUS_PENDING`) and has a time limit. A synchronous one hangs Explorer when the store is off.
4. **Any `IOException` but a missing file, a missing folder or the end of the file means that the store does not answer.** Do not ask the share again after an error: that call can block.
5. **A local object changed long after it was made is not trusted**, because a program can change a hard-linked file in place. It is read from the store.
6. `git annex find` takes `--print0`. Its output is read to the end: cutting it off through `wsl.exe` hangs.
7. A delete reaches the drive when the last handle closes (`Cleanup`), where no error can be told. Check everything in `CanDelete`.
8. Tests that mount a drive share one collection, or two of them take the same letter.
9. Stop `git cat-file` by closing its input. A kill reaches only the launcher of a shim or of `wsl.exe`.

## How a change becomes a commit

1. `Changes.Make` writes the journal line through to the disk, then changes the tree. A node remembers its committed path, so `Tree.GetPending` is the difference to the last commit, however often a file moved.
2. `Repository.BuildCommitAsync` makes the commit with `git fast-import`, which touches neither the branch nor the index. `CheckCommitAsync` runs the `pre-commit` hook over an index of its own, once for the same edits.
3. The journal names the commit **before** `git merge --ff-only`, because git can finish after this program was killed. The next start looks whether that commit is in the history. Replaying its changes then would, for example, swap two names back.
4. The merge moves the branch, the index and the work tree. When it was cut off after the index, the same merge finishes it.
5. `Series.Check` refuses a commit that would replace a path nobody asked to replace. `git fast-import` does that without a word.
6. An undo arrives as a commit like any other, so the tree learns it from the difference.

## Style

`.editorconfig`, `dotnet format`, and `scripts/check-csharp-style.ps1`. The build has no warnings.
