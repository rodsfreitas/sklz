# Contributing to sklz

## Prerequisites

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

## Build and test

```bash
dotnet build src/Sklz/Sklz.fsproj
dotnet test sklz.slnx --configuration Release
```

The test command is exactly what CI runs for every pull request on Linux,
macOS, and Windows.

## Contribution flow

1. Fork the repository and create a feature branch in your fork.
2. Make and test your change.
3. Open a pull request against `main`.

CI must be green before a pull request can be merged.

## Commit messages

**Conventional Commits are required.** Releases are generated from commit
messages, so a non-conventional commit can break or skew versioning.

- `feat:` creates a minor release.
- `fix:` creates a patch release.
- `BREAKING CHANGE:` in the commit body or `!` after the type/scope creates a
  major release.
- `chore:`, `docs:`, `refactor:`, and `test:` do not trigger a release.

Examples:

```text
feat(sync): add source filtering
fix(config): preserve comments when writing TOML
feat!: remove legacy single-source configuration
```

## Discuss non-trivial changes first

Open a GitHub issue before starting any non-trivial change so the approach and
scope can be discussed.

## License

sklz is licensed under the MIT License. By contributing, you agree that your
contributions are licensed under the same terms.
