# FAQ

**Does TorBoxfin search for or add downloads?** It never searches. It adds something only when an administrator pastes a link or picks a file and presses **Add**.

**Does it delete anything on TorBox?** No. Removing a film in Jellyfin removes the local `.strm` file only; the next sync writes it again as long as the download exists.

**What is in the start cache?** Per film up to 16 MB from the beginning, 4 MB from the end and 16 MB around the place to resume from, in `torboxfin` inside Jellyfin's cache folder, readable only by the Jellyfin user. **Empty cache** on the plugin page deletes it. It is not used while **Play directly from TorBox** is on.

**Skipping is inexact in the browser.** The key frame index is read when a film is opened and in the background after a sync. Only MKV files have one that Jellyfin can use; a few lack it.

**My server is behind a reverse proxy or uses a base URL.** The default address is the server's own loopback address including the base URL, which needs no proxy.

**Another machine does the transcoding.** Set **Server address in .strm files** to an address that machine can reach, save and sync.

**Can I change where the files are?** Yes, **Library folder** under Advanced. The folder must be writable by Jellyfin.

**Sonarr and Radarr?** Enable **Also write a file tree**. `<library folder>/Files` then mirrors your downloads with one `.strm` per video, which both accept for import. They cannot read media info from a `.strm`, so quality comes from the file name.

**How do I move from a mount?** On the plugin page open **Switching from a mounted TorBox**, enter the folder with your links and the mount folder, click **Preview**, then **Replace links**. Keep the mount running until you have checked the result. Back up your server first.

**How do I uninstall?** Remove the libraries, uninstall the plugin, restart, then delete the `torboxfin` folder in Jellyfin's data folder and the `TorBoxfin` folder in the plugin configurations.
