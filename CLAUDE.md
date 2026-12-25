# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

TorBoxfin is a Jellyfin plugin (C#) that shows the films and series of a TorBox account in Jellyfin without a mount or downloads. The repository is public, and `main` serves the plugin manifest that installed servers read.

## Commands

The .NET 10 SDK builds both Jellyfin generations.

```
# Plugin: must build for both generations without warnings
dotnet build src/Jellyfin.Plugin.TorBoxfin -c Release
dotnet build src/Jellyfin.Plugin.TorBoxfin -c Release -p:JellyfinAbi=10.11

# Unit tests (Jellyfin 12 only), all or one class
dotnet test tests/Unit
dotnet test tests/Unit --filter "FullyQualifiedName~MatroskaIndexTests"

# End to end with a real Jellyfin in Docker; a fake TorBox stands in, no account needed
dotnet publish src/Jellyfin.Plugin.TorBoxfin -c Release -o publish
python3 tests/e2e/run.py --abi 12 --plugin-dir publish
```

For Jellyfin 10.11 add `-p:JellyfinAbi=10.11` to the publish command and use `--abi 10.11`. There is no separate linter; `.editorconfig` holds the formatting rules.

## Architecture

`docs/ARCHITECTURE.md` has the data flow and the job of every part. In short: `SyncService` writes one signed `.strm` file per video from what `TorBoxClient` lists, and `StreamController` turns a request for that address into bytes from TorBox. `PluginServiceRegistrator` is the full list of services and filters.

## Things to know

- `SyncService` may only change or remove files listed in its manifest, or `.strm` files that carry this server's signature.
- `TorBoxClient.ListAsync` throws instead of returning a partial list, and `RemovalGuard` holds back large removals. A failed listing must never empty a library.
- `.strm` addresses must stay valid across versions, including the old form with the signature as a query parameter.
- The API key and download links must never appear in logs, messages or `.strm` files.
- Differences between Jellyfin generations are handled with `#if JELLYFIN_1011`. The last part of the plugin version is 0 for Jellyfin 10.11 and 1 for Jellyfin 12.
- The settings page is one file, `Configuration/configPage.html`, in English and German. The English text is the key in the `DE` object, so a changed text needs its key changed too.
- Features that search for, index or add content on their own are out of scope.

## Releases

A new `PluginBaseVersion` in `Jellyfin.Plugin.TorBoxfin.csproj` is released as soon as it reaches `main`: the workflow tests, builds, creates the tag and release, and commits the new `manifest.json`, which offers the update to every installed server. So raise the version only when it should ship. The same change needs a `## [x.y.z]` section in `CHANGELOG.md`, which becomes the release notes; the workflow fails without it. Merges that keep the version release nothing. Do not edit `manifest.json` by hand and do not push tags.
