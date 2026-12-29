# Contributing

The rules are those of [Fuju](https://github.com/eimsound/Fuju), in its `AGENTS.md` and `docs/contributing.md`: English
only; warnings are errors; no reflection, and everything safe for trimming and Native AOT; XML documentation on the
public API; one test per mechanism, as a guard against its regression; documentation that describes what the software
does now; a commit message of one imperative line.

## What you need

- The .NET SDK that `global.json` names.
- A C toolchain, with which the build links Fuju's native library for the tests and the samples: Xcode on macOS, the
  Visual C++ build tools on Windows, a C compiler on Linux. Native AOT on Linux needs `clang` and `zlib1g-dev`, and for
  the samples `lld`.

`global.json` also names the version of Fuju (`Fuju.Sdk`) that the library is built against and depends on. It is
written in that one place, and it has to be a version on nuget.org.

## The repository

- `src/Fuju.Collaboration/`: the library, which is the package.
- `src/Fuju.Collaboration.Generators/`: the source generator and its analyzer, which run inside the compiler. The
  library and the tests reference the project as an analyzer. An application gets it from the package, which carries it
  under `analyzers/dotnet/cs` and does not depend on it.
- `samples/`: applications that use the library, each in a directory of its own.
- `tests/Fuju.Collaboration.Tests/`: the tests, which also compile the samples' components.

## Building and testing

```sh
dotnet build Fuju.Collaboration.slnx
dotnet test --solution Fuju.Collaboration.slnx
dotnet publish tests/Fuju.Collaboration.Tests -c Release -r linux-x64
artifacts/publish/Fuju.Collaboration.Tests/release_linux-x64/Fuju.Collaboration.Tests
dotnet pack src/Fuju.Collaboration -c Release
```

The third and fourth lines run the tests as a Native AOT executable, the form an application ships in; use your system's
runtime identifier. The last writes the package and its symbols to `artifacts/package/release/`.

`.github/workflows/build.yml` runs on every push to `main` and every pull request, on Linux arm64: it builds the
solution and runs the tests once, as a Native AOT executable. The library's code is the same on every system, so one
system runs them. A skipped test fails the run, so a test that cannot reach its verdict on a CI machine is left out, not
skipped. The package is packed and checked when it is released.

## Releasing

The version is `VersionPrefix` in `src/Fuju.Collaboration/Fuju.Collaboration.csproj` with a suffix: `dev` for a local
pack, the one given with `-p:VersionSuffix=preview.1` for a preview, none with `-p:FujuRelease=true` for a release. A
release needs a Fuju that is not a preview: while `global.json` names one, the pack stops (NU5104). A version on
nuget.org cannot be replaced, so each one is new.

`.github/workflows/release.yml` packs, checks and publishes. It uses nuget.org's trusted publishing, so there is no API
key to keep. Before the first release, set up:

- on nuget.org, a trusted publishing policy that names this repository's owner and name and the workflow `release.yml`,
  without an environment;
- in the repository's settings, the Actions variable `NUGET_USER`: the nuget.org profile name to publish as.

Then, for each version:

1. Push the commit to `main` and wait for "Build and test" to pass on it.
2. Actions > Release > Run workflow on `main`, with the `suffix` (`preview.1`) or `release`, and `publish` ticked. Or:

   ```sh
   gh workflow run release.yml -f suffix=preview.1 -f publish=true
   ```

   The run packs, checks the package's version, commit, files, dependency and symbols, and publishes it when the commit
   is on `main` and passed "Build and test", nuget.org does not have the version, and `NUGET_USER` is set. If the push
   to nuget.org itself fails, use Re-run failed jobs.
3. After a release without a suffix, raise `VersionPrefix`.

What the package may hold and depend on is listed in the workflow; change it there when the package changes. Without
`publish`, a run stops after the checks and keeps the package as its `packages` artifact; that is not part of a release.
