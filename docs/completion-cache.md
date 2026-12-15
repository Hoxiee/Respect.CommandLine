# Cached shell completion

This is an opt-in, local optimization for applications whose catalog is a pure function of their
build and a set of declared inputs. The host still owns discovery, trust, dynamic providers and
execution. A frontend answers static completion without starting any of that.

- After admitting modules and calling `AddCompletion()`, write a snapshot:
  `await CompletionSnapshot.TryWriteAsync(app, path, inputs)`. Use an absolute path in an existing
  private directory. `inputs` lists the files, directories and environment variables that can
  change the catalog; the host executable, its entry assembly and `POSIXLY_CORRECT` (when
  honoured) are recorded automatically.
- A small executable receives `--snapshot PATH --app NAME -- LINE` when `--cache` is configured,
  and `--app NAME -- LINE` otherwise. It calls
  `CompletionSnapshot.TryComplete(path, NAME, line, out reply)`; on a hit it writes `reply` and
  returns zero, otherwise it returns nonzero. `LINE` includes the program name.
- Install a script that tries it first:
  `app completion bash --frontend app-complete --cache PATH --install` (or `zsh`, `fish`, `powershell`). Omit
  `--install` to print the script. `--cache` bakes the path into the script, so a new shell does
  not need an environment variable.

The snapshot records the host inputs and the resolved routes, aliases, qualified names,
declaration order, parser options and candidate limit. It does not store handler bindings or
provider results. The header binds the body with a SHA-256 digest and is checked before the body
is parsed; declared inputs are checked before the read and again after it. Paths are normalized to
an absolute path, and a symlinked snapshot file is rejected rather than followed. Any request for a
provider, a missing or changed input, an app mismatch, a corrupt or spliced file, or a frontend
without a valid trailer falls back through `app completion complete`.

The frontend must be published ahead-of-time as a self-contained executable; a framework-dependent
frontend starts slowly enough to erase the win. A miss costs the frontend start plus the host
start, so install it only when static lines are the common case. Measure hit, miss and
provider-backed lines against the real host.

## Inputs are the freshness proof

The inputs are checked before the catalog body is read. Declare everything that can add, remove,
rename or change a command:

- module files and directories (a directory covers its **direct entries**; list nested files that
  matter);
- profile, configuration and trust files;
- environment variables such as the selected profile.

```csharp
var inputs = new CompletionSnapshotInputs
{
    Files = [configFile, trustStore],
    Directories = [new(modulesDirectory)],
    EnvironmentVariables = ["APP_PROFILE"],
};

await CompletionSnapshot.TryWriteAsync(application, path, inputs);
```

The check is size and last-write time, not a content hash: enough to invalidate a normal install or
edit, not a security boundary. Coarse-timestamp filesystems (FAT/exFAT, some network mounts) and
external tools that hold the file open can defeat replacement; the reader then sees a miss, not a
wrong answer. Declared input paths must be absolute or relative to the host's working directory;
`~` is rejected rather than expanded. Do not list secrets as environment inputs; only a hash is stored.
A host that injects a custom environment reader or builds parser options from a file must list the
variables and files it consults; only the process environment is checked automatically. A custom
reader that can disagree with the process environment for `POSIXLY_CORRECT` is not observable by
the frontend: do not use a snapshot when POSIX mode depends on it, or make the reader part of a
declared input whose file changes.

A snapshot represents one catalog. If the catalog depends on a command-line profile, a lazy module
set or state the host cannot declare as an input, do not install the frontend, or write one
snapshot per context. An installed script bakes exactly one `--cache` path, so a per-context setup
has two supported shapes: install a separate script per profile with its own `--cache` path, or
omit `--cache` from the script and have the frontend choose the snapshot from the same environment
that selects the profile (`frontend --app NAME -- LINE`). The sample frontend does the latter for
`RESPECT_SAMPLE_COMPLETION_CACHE`.

There is no built-in `completion refresh` command and the library does not remember the path a
script was installed with: the host owns the hook that calls `CompletionSnapshot.Invalidate(path)`
and then `TryWriteAsync` after a module install, update, removal, or a trust-mode change. The
writer's `bool` result is intentionally small; a host that needs to explain a failure should
classify the same state it passed as inputs, because the library does not return a reason. `TryWriteAsync` invalidates on semantic failures — catalog errors,
a missing completion command, an oversized or unreadable projection — so an old file cannot
outlive the state it described.

A snapshot is capped at 4 MiB including the header, the header at 256 KiB, and the input list at
4096 entries. The body parser also caps a snapshot at 10,000 command nodes and 32 levels of
nesting, matching the live catalog limits. Exceeding a cap is a miss, never a wrong answer.
Declared input paths must be local absolute paths: UNC/device paths (`\\...`, `//...`) are rejected
when writing and ignored when reading, and environment input names are restricted to identifier
characters. Invalidation deletes the snapshot; if deletion is denied it returns false rather than
following a potentially swapped path to truncate something else. Snapshot reads, writes, atomic
replacement and invalidation are confined to anchored directory handles on Linux, macOS and
Windows; unsupported platforms fail closed (reads miss, writes and deletes return false) instead of
falling back to path-based checks. A snapshot is local disposable data: the digest detects
corruption and splicing, not an attacker who can rewrite both header and body, so keep the cache
directory private.

The host binary is recorded as the resolved executable path. A versioned install reached through a
symlink can be retargeted without changing that path or the entry assembly; rewrite or invalidate
the snapshot on upgrade, or pass a host-specific input that changes with the version. The snapshot
is a local disposable format with no compatibility promise. It is never consulted for
command execution. A hit scans the whole JSON body; the lazy reader materializes only the
descriptors on the typed route, but time still grows with the file rather than with the line. Very
large catalogs belong on the live path or in a smaller catalog.

## Sample

`Sample.Aot` and `Sample.CompletionFrontend` are a runnable pair for a fixed catalog. Publish both
locally and put both on `PATH` (`Sample.Aot` as `aot`, the frontend as `aot-complete`):

```sh
dotnet publish samples/Sample.Aot -c Release -r linux-x64 -p:PublishAot=true
dotnet publish samples/Sample.CompletionFrontend -c Release -r linux-x64 -p:PublishAot=true
export RESPECT_SAMPLE_COMPLETION_CACHE="$HOME/.cache/respect-example/completion.json"
mkdir -m 700 -p "$(dirname "$RESPECT_SAMPLE_COMPLETION_CACHE")"
aot --write-completion-snapshot
aot-complete --app aot -- 'aot '
aot completion bash --frontend aot-complete --cache "$RESPECT_SAMPLE_COMPLETION_CACHE" --install
```

The sample catalog is fixed, so the written inputs are the sample binary and `POSIXLY_CORRECT`.
Git Bash and other MSYS shells need a native path for the writer, the frontend and `--cache`;
convert it with `cygpath -wa`.
