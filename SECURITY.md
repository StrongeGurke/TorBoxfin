# Security Policy

Only the latest release receives fixes.

## Reporting a vulnerability

Please do not open a public issue. Open the **Security** tab of this repository and choose **Report a vulnerability**. Include the affected version, your Jellyfin version, steps to reproduce and the impact. Never include API keys, download links or `.strm` contents.

Expect a first answer within about a week. Good faith research that uses only your own accounts and systems will not be pursued.

## Trust model

- Only Jellyfin administrators can configure the plugin.
- The TorBox API key is stored in the plugin configuration folder, readable only by the Jellyfin user. It is not part of the plugin settings, the status page or any `.strm` file.
- The stream address inside a `.strm` file works without a Jellyfin login, because ffmpeg has to open it. It is protected by an HMAC signature over that one file. Treat `.strm` contents like a private link: whoever can read them **and** reach your server can play that file.
- Downloads through Jellyfin require a login and respect library access. Direct streaming follows Jellyfin's own stream endpoint and its rules.
- Disconnecting removes the key. To invalidate all existing stream addresses, delete the file `secret` in the plugin configuration folder, restart Jellyfin and sync.

## Verifying releases

Releases come with `SHA256SUMS.txt` and a build provenance attestation: `gh attestation verify <file> --repo StrongeGurke/TorBoxfin`.
