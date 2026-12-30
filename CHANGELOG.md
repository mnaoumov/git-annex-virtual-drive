# Changelog

All notable changes to this project are documented in this file.

## 0.2.0 - 2026-12-30

### New

- Rename, move and delete in `All`, and make folders, when the settings have `changes`. Without it the drive is read-only as before.
- A series of changes becomes one commit, and `undo` takes it back.
- A command can run after such a commit, for example to publish it.

### Fixed

- A read that is repeated right after it failed could get the old error once more.

## 0.1.0 - 2026-12-28

### New

- A read-only drive over a git-annex repository, with the folders `All`, `Local` and `Outbox`.
- Content is read from a store on a network share, or from this machine when it is there.
- New commits, waiting files and copies show by themselves.
- The commands `mount`, `status` and `stop`.
