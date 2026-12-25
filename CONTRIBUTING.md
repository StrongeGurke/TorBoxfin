# Contributing

Thanks for helping. Please read the [Code of Conduct](CODE_OF_CONDUCT.md) first.

## Build

Install the .NET SDK 10 (and SDK 9 for Jellyfin 10.11).

```sh
dotnet build src/Jellyfin.Plugin.TorBoxfin -c Release                        # Jellyfin 12
dotnet build src/Jellyfin.Plugin.TorBoxfin -c Release -p:JellyfinAbi=10.11   # Jellyfin 10.11
dotnet test tests/Unit
```

For the end-to-end test see [docs/TESTING.md](docs/TESTING.md).

## Pull requests

- Keep changes focused. Code must build for both Jellyfin generations without warnings.
- Never commit keys, tokens, download links or names from your own library.
- Features that search for, index or add content are out of scope.
- By contributing you agree that your work is licensed under the GPL-3.0.

## Releasing (maintainers)

1. In one pull request, update `CHANGELOG.md` (a `## [x.y.z]` section) and `PluginBaseVersion` in the project file.
2. Merge it. The release workflow sees the new version, tests and builds both generations, creates the tag and the release, and updates `manifest.json`.

Merges that keep the version release nothing. Pushing a tag `vMAJOR.MINOR.PATCH` also starts a release.

`MAJOR.MINOR.PATCH.0` is for Jellyfin 10.11 and `.1` for Jellyfin 12.
