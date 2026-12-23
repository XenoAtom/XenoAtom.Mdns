# XenoAtom.Mdns

A library for .NET that announces and finds services in the local network, with mDNS (RFC 6762) and DNS-SD (RFC 6763).

Paths/commands below are relative to this directory.

## Orientation

- Library: `src/XenoAtom.Mdns/`. Public types are in its root. What only the library needs is internal, and in `Protocol/` and `Sockets/`.
- Tests: `src/XenoAtom.Mdns.Tests/` (MSTest). Its `readme.md` has the table of all rules of both RFCs with their tests.
- Checks against other implementations: `eng/interop/`, run by hand, see the `readme.md` of the tests
- Sample: `samples/HelloMdns/`, also published with NativeAOT in the CI
- Docs to keep in sync with behavior: `readme.md`, the docs under `doc/`, and the table of the rules

## Build & Test

```sh
# from the project root (this folder)
cd src
dotnet build -c Release
dotnet test -c Release
dotnet test -c Release -p:MdnsRuntimeAsync=false
```

All tests must pass and docs must be updated before submitting.

## Contribution Rules (Do/Don't)

- Keep diffs focused; avoid drive-by refactors/formatting and unnecessary dependencies. The library has no dependency.
- Follow existing patterns and naming; prefer clarity over cleverness.
- New/changed behavior requires tests; bug fix = regression test first, then fix.
- All public APIs require XML docs (avoid CS1591) and should document thrown exceptions.

## Everything that arrives is hostile

- A packet never causes an exception, an endless loop, or memory without a limit. The reader returns `false` for a broken message, and does not throw.
- A number in a message never decides how much memory is taken.
- Nothing is sent to an address outside of the network of a card, and a flood of questions does not lead to a flood of answers.
- Who changes the reader or the rules for answers also runs the long fuzzing and the checks with other implementations: see `src/XenoAtom.Mdns.Tests/readme.md`.

## Tests

- **No automatic test sends anything into the network of the PC.** They use the network in memory (`Helpers/`), or the loopback address. A test on Windows that listens on all addresses would make the firewall ask the user.
- Never commit something from a real network: no names, no addresses, no packets. Packets in tests come from the RFCs or from an isolated network, and say from where.
- Never wait a fixed time, and never count the turns of a loop. The clock of a test moves only when the test says so. Real sockets need a wait for the effect, with a generous limit.
- A test that fails once has a cause. A random test prints its seed, and the seed repeats it.

## C# Conventions (Project Defaults)

- Naming: `PascalCase` public/types/namespaces, `camelCase` locals/params, `_camelCase` private fields, `s_camelCase` private static fields, `I*` interfaces.
- Style: file-scoped namespaces; `using` outside namespace (`System` first); `var` when the type is obvious.
- Nullability: enabled — respect annotations; use `ArgumentNullException.ThrowIfNull()`; prefer `is null`/`is not null`; don't suppress warnings without a justification comment.
- Exceptions: validate inputs of the program early; throw specific exceptions (e.g., `ArgumentException`/`ArgumentNullException`) with meaningful messages.
- Async: `Async` suffix; no `async void` (except event handlers); use `ConfigureAwait(false)` in library code; consider `ValueTask<T>` on hot paths.

### No spans in a method with an `await`

`net11.0` compiles with runtime async (`src/Directory.Build.targets`). The compiler of SDK 11.0.101 does not report a `Span<T>` that is used after an `await` ([roslyn#86469](https://github.com/dotnet/roslyn/issues/86469)): the program compiles, and the content of the span is lost. The build with `-p:MdnsRuntimeAsync=false` reports it as `CS4007`.

## Performance / AOT / Trimming

- After the start, a question that does not concern the program allocates nothing. A test measures it.
- No timer runs while there is nothing to do.
- No reflection and no warnings about trimming or NativeAOT.
- Use `sealed` for non-inheritable classes; prefer `ReadOnlySpan<byte>` for parsing messages.

## API Design

- Follow .NET guidelines; keep APIs small and hard to misuse. A type that only the library needs is internal.
- Prefer overloads over optional parameters (binary compatibility); consider `Try*` methods alongside throwing versions.
- Mark APIs `[Obsolete("message", error: false)]` before removal once stable (can be skipped before 1.0.0).

## Git / Pre-Submit

- Commits: commit after each self-contained logical step; imperative subject, < 72 chars; one logical change per commit; reference issues when relevant; don't delete unrelated local files.
- Commit subjects must start with a dotnet-releaser autolabel prefix: `Breaking Change`, `Add`, `Fix`/`Bugfix`, `Enhance`/`Refactor`, `Improve Perf`, `Add`/`Improve`/`Fix`/`Update` followed by `ci`/`doc`/`test`/`example`/`translation`/`accessibility`, or `Update Depend...`/`Bump <dependency>` for dependencies. Put any GitHub issue reference at the end in parentheses, e.g. `Fix parser error (#18)`.
- A push to `main` builds and tests, except when it changes only `readme.md`, `doc/`, `img/` or `.alta/`.
- A version tag on the newest commit of `main` publishes the package: `git tag 1.2.3 && git push origin 1.2.3`. Push nothing to `main` until its run has ended: dotnet-releaser refuses a commit that is no longer the newest one of the branch.
- Checklist: each self-contained step is committed; build+tests pass; docs updated if behavior changed; public APIs have XML docs; changes covered by unit tests.
