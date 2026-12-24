# Testing

```sh
dotnet test tests/Unit
dotnet publish src/Jellyfin.Plugin.TorBoxfin -c Release -o publish
python3 tests/e2e/run.py --abi 12 --plugin-dir publish
```

For Jellyfin 10.11 add `-p:JellyfinAbi=10.11` to the publish command and use `--abi 10.11`.

The end-to-end test needs Docker and Python 3. It starts a real Jellyfin and a fake TorBox on a private network, uses generated videos only, needs no TorBox account and removes everything afterwards. It covers sign-in, sync, libraries, seeking, exact skipping, broken connections, the start cache, signatures, access rights, direct mode, transcoding, new and removed downloads, recovery and the switch from a mount.

Add `--keep` to stop half way and leave the server running, for a look at the plugin page.

The plugin reads the environment variable `TORBOXFIN_API_BASE` to talk to the fake. Do not set it otherwise.
