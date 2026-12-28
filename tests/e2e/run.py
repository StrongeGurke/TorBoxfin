#!/usr/bin/env python3
"""End-to-end test: a real Jellyfin in Docker with the built plugin against a fake TorBox.

    python3 tests/e2e/run.py --abi 12   --plugin-dir publish
    python3 tests/e2e/run.py --abi 10.11 --plugin-dir publish
"""
import argparse, json, os, shutil, subprocess, sys, tempfile, time, urllib.error, urllib.parse, urllib.request, uuid

HERE = os.path.dirname(os.path.abspath(__file__))
KEY = "e2e-key-0000000000000000"
GUID = "7d3f6c2a-5b19-4e8e-9a43-1c0e2f9b8d51"
IMAGES = {"12": "jellyfin/jellyfin:latest", "10.11": "jellyfin/jellyfin:10.11"}
PASSWORD = uuid.uuid4().hex
# Irregular on purpose: guessing every few seconds would miss them.
KEYFRAMES = [0, 4.5, 11.25, 13, 21.75, 30.5, 34, 43.25, 50, 56.5]


def docker(*args, **kwargs):
    return subprocess.run(["docker", *args], check=True, capture_output=True, text=True, **kwargs).stdout.strip()


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


class Jellyfin:
    def __init__(self, base):
        self.base, self.token, self.user = base, None, None

    def raw(self, path, method="GET", body=None, headers=None, token=True):
        auth = 'MediaBrowser Client="e2e", Device="e2e", DeviceId="%s", Version="1"' % (self.user or "e2e")
        if token and self.token:
            auth += ', Token="%s"' % self.token
        headers = dict(headers or {}, Authorization=auth)
        data = None
        if body is not None:
            data, headers["Content-Type"] = json.dumps(body).encode(), "application/json"
        request = urllib.request.Request(self.base + path, data, headers, method=method)
        try:
            with urllib.request.build_opener(NoRedirect).open(request, timeout=120) as response:
                return response.status, {k.lower(): v for k, v in response.headers.items()}, response.read()
        except urllib.error.HTTPError as error:
            return error.code, {k.lower(): v for k, v in error.headers.items()}, error.read()

    def api(self, path, method="GET", body=None):
        status, _, data = self.raw(path, method, body)
        if status >= 300:
            raise AssertionError("%s %s -> %s %s" % (method, path, status, data[:300]))
        return json.loads(data) if data else None

    def login(self, name, password):
        self.token = None
        result = self.api("/Users/AuthenticateByName", "POST", {"Username": name, "Pw": password})
        self.token, self.user = result["AccessToken"], result["User"]["Id"]


def wait(what, check, seconds=180):
    end = time.time() + seconds
    while True:
        try:
            value = check()
            if value:
                return value
        except (AssertionError, OSError, KeyError):
            pass
        if time.time() > end:
            raise AssertionError("timed out waiting for " + what)
        time.sleep(2)


def ok(what, condition, detail=""):
    print(("  ok   " if condition else "  FAIL ") + what + ("" if condition else "  " + str(detail)))
    if not condition:
        raise AssertionError("%s  %s" % (what, str(detail)[:600]))


def download(identifier, kind, name, files):
    return {"id": identifier, "download_type": kind, "download_present": True, "name": name,
            "files": [{"id": i, "name": name + "/" + path, "size": size, "blob": blob} for i, (path, size, blob) in enumerate(files)]}


def run(abi, plugin_dir, work, tag, keep=False):
    data, config, links, mount, cache = (os.path.join(work, x) for x in ("data", "config", "links", "mount", "cache"))
    media = os.path.join(data, "media")
    plugin = os.path.join(config, "plugins", "TorBoxfin_1.0.0")
    for folder in (media, plugin, links, mount, cache):
        os.makedirs(folder, exist_ok=True)
    shutil.copy(os.path.join(plugin_dir, "Jellyfin.Plugin.TorBoxfin.dll"), plugin)
    image = IMAGES[abi]

    docker("run", "--rm", "-v", media + ":/out", "--entrypoint", "/usr/lib/jellyfin-ffmpeg/ffmpeg", image,
           "-f", "lavfi", "-i", "testsrc=size=640x360:rate=24", "-f", "lavfi", "-i", "sine=frequency=440",
           "-t", "60", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-vf", "noise=alls=20:allf=t", "-b:v", "700k", "-preset", "veryfast", "-g", "1000", "-sc_threshold", "0",
           "-force_key_frames", ",".join(map(str, KEYFRAMES)), "-c:a", "aac", "/out/video.mkv")
    docker("run", "--rm", "-v", media + ":/out", "--entrypoint", "/usr/lib/jellyfin-ffmpeg/ffmpeg", image,
           "-f", "lavfi", "-i", "testsrc=size=320x180:rate=24", "-t", "30", "-c:v", "libx264", "-preset", "veryfast", "/out/better.mkv")
    with open(os.path.join(media, "sub.srt"), "w") as handle:
        handle.write("1\n00:00:01,000 --> 00:00:03,000\nHello\n")
    with open(os.path.join(media, "video.mkv"), "rb") as handle:
        video = handle.read()
    size, subsize = len(video), os.path.getsize(os.path.join(media, "sub.srt"))

    movie = download(1, "torrent", "Sintel.2010.1080p.BluRay.x264-E2E",
                     [("Sintel.2010.1080p.BluRay.x264-E2E.mkv", size, "video.mkv"), ("Sintel.2010.1080p.BluRay.x264-E2E.en.srt", subsize, "sub.srt")])
    show = download(2, "usenet", "Pioneer.One.S01.720p.WEB", [("Pioneer.One.S01E%02d.720p.WEB.mkv" % i, size, "video.mkv") for i in (1, 2)])

    def publish(items):
        with open(os.path.join(data, "state.json.tmp"), "w") as handle:
            json.dump(items, handle)
        os.replace(os.path.join(data, "state.json.tmp"), os.path.join(data, "state.json"))

    publish([movie, show])

    # The "mount" holds what a WebDAV mount of this account would show.
    for item in (movie, show):
        for entry in item["files"]:
            path = os.path.join(mount, entry["name"])
            os.makedirs(os.path.dirname(path), exist_ok=True)
            shutil.copy(os.path.join(media, entry["blob"]), path)
    season = os.path.join(links, "Old Show", "Season 01")
    os.makedirs(season)
    for i in (1, 2):
        os.symlink("/mnt/torbox/Pioneer.One.S01.720p.WEB/Pioneer.One.S01E%02d.720p.WEB.mkv" % i, os.path.join(season, "Old Show S01E%02d.mkv" % i))

    docker("network", "create", tag)
    docker("run", "-d", "--name", tag + "-fake", "--network", tag, "--network-alias", "fake", "-v", data + ":/data:ro",
           "-v", HERE + ":/app:ro", "python:3.12-alpine", "python3", "-I", "/app/fake_torbox.py")
    docker("run", "-d", "--name", tag + "-jf", "--network", tag, "-p", "127.0.0.1::8096", "--user", "%d:%d" % (os.getuid(), os.getgid()),
           "-e", "TORBOXFIN_API_BASE=http://fake:8000", "-v", config + ":/config", "-v", links + ":/links", "-v", mount + ":/mnt/torbox:ro",
           "-v", cache + ":/cache", image)
    jf = Jellyfin("http://" + docker("port", tag + "-jf", "8096/tcp").splitlines()[0])

    print("Jellyfin " + abi)
    wait("Jellyfin", lambda: jf.api("/System/Info/Public")["Version"])

    def wizard():
        jf.api("/Startup/Configuration", "POST", {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
        jf.api("/Startup/User")
        jf.api("/Startup/User", "POST", {"Name": "admin", "Password": PASSWORD})
        jf.api("/Startup/Complete", "POST")
        return True

    wait("the setup wizard", wizard)
    jf.login("admin", PASSWORD)

    path = "/Plugins/%s/Configuration" % GUID
    settings = jf.api(path)
    settings.update(MinVideoSizeMb=0, WriteFileTree=True, ReadMediaInfo=False, RefreshMinutes=1440, InstantStart=False)
    jf.api(path, "POST", settings)

    ok("a wrong key is refused", jf.raw("/TorBoxfin/Key", "POST", {"ApiKey": "wrong"})[0] == 400)
    jf.api("/TorBoxfin/Key", "POST", {"ApiKey": KEY})
    ok("endpoints need an administrator", jf.raw("/TorBoxfin/Status", token=False)[0] == 401)

    def status():
        return jf.api("/TorBoxfin/Status")

    def synced():
        jf.api("/TorBoxfin/Sync", "POST")
        time.sleep(3)
        s = status()
        return s["lastSync"] if not s["syncing"] and s.get("lastSync") else None

    report = wait("the first sync", synced)
    ok("sync finds one film and two episodes", (report["movies"], report["episodes"]) == (1, 2) and not report["errors"], report)
    ok("the key is never sent back", KEY not in json.dumps(status()) and KEY not in json.dumps(jf.api(path)))

    for folder in ("Movies", "Shows"):
        jf.api("/TorBoxfin/Libraries?folder=%s&library=%s" % (folder, folder), "POST")

    def items(kind):
        return jf.api("/Items?userId=%s&Recursive=true&IncludeItemTypes=%s&Fields=Path,MediaSources" % (jf.user, kind))["Items"]

    film = wait("the film in Jellyfin", lambda: items("Movie"))[0]
    wait("the episodes in Jellyfin", lambda: len(items("Episode")) == 2)

    info = jf.api("/Items/%s/PlaybackInfo?userId=%s" % (film["Id"], jf.user), "POST", {})["MediaSources"][0]
    ok("players are told to ask the server", info["Protocol"] == "File" and not info["IsRemote"] and info["SupportsDirectPlay"], info)
    ok("media info was read through the plugin", info.get("RunTimeTicks", 0) > 500000000, info.get("RunTimeTicks"))
    ok("the subtitle file is there", any(s["Type"] == "Subtitle" and s.get("IsExternal") for s in info["MediaStreams"]), info["MediaStreams"])

    stream = "/Videos/%s/stream?static=true&mediaSourceId=%s&api_key=%s" % (film["Id"], info["Id"], jf.token)
    for first, last in ((0, 999), (size // 2, size // 2 + 999), (size - 100, size - 1)):
        code, headers, body = jf.raw(stream, headers={"Range": "bytes=%d-%d" % (first, last)})
        ok("seeking to %d gives the original bytes" % first, code == 206 and body == video[first:last + 1], (code, len(body)))
    code, headers, _ = jf.raw(stream, "HEAD")
    ok("HEAD reports the size", code == 200 and int(headers["content-length"]) == size, headers)

    address = urllib.parse.urlsplit(info["Path"])
    signed = address.path
    signature = signed.split("/")[-2]
    old = signed.replace("/" + signature, "") + "?sig=" + signature
    code, headers, _ = jf.raw(signed, token=False)
    ok("the .strm address redirects to TorBox", code == 302 and "/cdn/" in headers["location"], (code, headers))
    ok("a changed signature is refused", jf.raw(signed.replace(signature, "0" * 32), token=False)[0] == 404)
    ok("addresses from version 1.1 still work", jf.raw(old, token=False)[0] == 302 and jf.raw(old[:-4] + "0000", token=False)[0] == 404)
    strm = os.path.join(config, *film["Path"].split("/")[2:])
    with open(strm) as handle:
        modern = handle.read()
    times = os.stat(strm)
    with open(strm, "w") as handle:
        handle.write(modern.replace(signed, old))
    report = synced()
    with open(strm) as handle:
        ok("a sync leaves old addresses alone", old in handle.read() and report["removed"] == 0 and not report["errors"], report)
    with open(strm, "w") as handle:
        handle.write(modern)
    os.utime(strm, ns=(times.st_atime_ns, times.st_mtime_ns))

    listing = os.path.join(config, "plugins", "configurations", "TorBoxfin", "manifest.json")
    synced()
    written = os.stat(listing).st_ino
    report = synced()
    ok("a sync without news writes nothing", os.stat(listing).st_ino == written and report["added"] == 0, report)
    os.remove(strm)
    report = synced()
    ok("a deleted entry comes back", os.path.exists(strm) and report["added"] == 1, report)
    os.utime(strm, ns=(times.st_atime_ns, times.st_mtime_ns))

    def inside(address, *options):
        return subprocess.run(["docker", "exec", tag + "-jf", "curl", "-s", *options, "http://127.0.0.1:8096" + address], check=True, capture_output=True).stdout

    ok("this server itself gets the bytes, not a redirect", inside(signed) == video and inside(old) == video)
    open(os.path.join(data, "flaky"), "w").close()
    ok("a film survives broken connections", jf.raw(stream)[2] == video and inside(signed) == video)
    code, _, body = jf.raw(stream, headers={"Range": "bytes=1000-%d" % (size - 1000)})
    ok("so does a jump into the film", code == 206 and body == video[1000:size - 999], (code, len(body)))
    os.remove(os.path.join(data, "flaky"))

    # What a browser does: it cannot play MKV, so Jellyfin repackages the film for it.
    browser = {"MaxStreamingBitrate": 120000000, "DeviceProfile": {"MaxStreamingBitrate": 120000000, "DirectPlayProfiles": [], "TranscodingProfiles": [
        {"Container": "ts", "Type": "Video", "VideoCodec": "h264", "AudioCodec": "aac", "Protocol": "hls", "Context": "Streaming"}],
        "SubtitleProfiles": [{"Format": "vtt", "Method": "External"}]}}
    repackaged = jf.api("/Items/%s/PlaybackInfo?userId=%s" % (film["Id"], jf.user), "POST", browser)["MediaSources"][0]["TranscodingUrl"]
    code, _, body = jf.raw(repackaged)
    main = next(line for line in body.decode().splitlines() if line and not line.startswith("#"))
    code, _, body = jf.raw("/Videos/%s/%s" % (film["Id"], main))
    at, cuts = 0.0, []
    for line in body.decode().splitlines():
        if line.startswith("#EXTINF:"):
            at += float(line[8:].split(",")[0])
            cuts.append(at)
    ok("skipping is exact when a film is repackaged", code == 200 and len(cuts) > 4 and all(min(abs(c - k) for k in KEYFRAMES) < 0.05 for c in cuts[:-1]), (cuts, main.replace(jf.token, "")))
    ok("downloading needs a login", jf.raw("/Items/%s/Download" % film["Id"], token=False)[0] == 401)
    code, headers, body = jf.raw("/Items/%s/Download" % film["Id"])
    ok("downloading gives the video under its name", body == video and "Sintel (2010) - 1080p BluRay.mkv" in headers.get("content-disposition", ""), headers)
    code, _, body = jf.raw("/Items/%s/Download" % film["Id"], headers={"Range": "bytes=5000-5999"})
    ok("a download can be resumed", code == 206 and body == video[5000:6000], (code, len(body)))

    settings["InstantStart"] = True
    jf.api(path, "POST", settings)
    episode = items("Episode")[1]
    before = jf.api("/TorBoxfin/Stats")
    jf.api("/Items/%s?userId=%s" % (episode["Id"], jf.user))
    wait("the prepared episode", lambda: jf.api("/TorBoxfin/Stats")["cacheBytes"] == size, 30)
    _, _, body = jf.raw("/Videos/%s/stream?static=true&mediaSourceId=%s" % (episode["Id"], episode["MediaSources"][0]["Id"]))
    after = jf.api("/TorBoxfin/Stats")
    ok("opening a page prepares the film", body == video and after["fromCache"] - before["fromCache"] >= size, (before, after))
    ok("the live view shows real names", all(".mkv" in s["name"] for s in after["streams"]) and after["streams"], after)
    jf.api("/TorBoxfin/ClearCache", "POST")
    ok("the cache can be emptied", jf.api("/TorBoxfin/Stats")["cacheBytes"] == 0)
    ok("live numbers need an administrator", jf.raw("/TorBoxfin/Stats", token=False)[0] == 401)

    if keep:
        with open(os.path.join(work, "kept.json"), "w", opener=lambda p, f: os.open(p, f, 0o600)) as handle:
            json.dump({"url": jf.base, "user": "admin", "password": PASSWORD}, handle)
        return

    guest = jf.api("/Users/New", "POST", {"Name": "guest", "Password": PASSWORD})
    policy = dict(guest["Policy"], EnableAllFolders=False, EnabledFolders=[], EnableContentDownloading=True)
    jf.api("/Users/%s/Policy" % guest["Id"], "POST", policy)
    jf.login("guest", PASSWORD)
    code, _, _ = jf.raw("/Items/%s/Download" % film["Id"])
    ok("a user without the library cannot download", code in (401, 403, 404), code)
    jf.login("admin", PASSWORD)

    settings["DirectFromTorBox"] = True
    jf.api(path, "POST", settings)
    stream = "/Videos/%s/stream?static=true&mediaSourceId=%s&api_key=%s" % (film["Id"], info["Id"], jf.token)
    code, headers, _ = jf.raw(stream)
    ok("direct mode redirects the player", code == 302 and "/cdn/" in headers["location"], (code, headers))
    settings["DirectFromTorBox"] = False
    jf.api(path, "POST", settings)

    hls = ("/Videos/%s/master.m3u8?mediaSourceId=%s&api_key=%s&VideoCodec=h264&AudioCodec=aac&VideoBitrate=200000&MaxWidth=320"
           "&SegmentContainer=ts&PlaySessionId=e2e&DeviceId=e2e") % (film["Id"], info["Id"], jf.token)

    def playlist(url):
        code, _, body = jf.raw(url)
        assert code == 200, (code, body[:200])
        return [line for line in body.decode().splitlines() if line and not line.startswith("#")]

    base = "/Videos/%s/" % film["Id"]
    segments = playlist(base + playlist(hls)[0])
    code, _, body = jf.raw(base + segments[0])
    ok("transcoding reads through the plugin", code == 200 and len(body) > 1000, (code, len(body)))
    jf.raw("/Videos/ActiveEncodings?deviceId=e2e&playSessionId=e2e", "DELETE")

    extra = download(3, "webdl", "Elephants.Dream.2006.720p", [("Elephants.Dream.2006.720p.mkv", size, "video.mkv")])
    publish([movie, show, extra])
    wait("the new download on disk", lambda: synced()["movies"] == 2)
    wait("the new film in Jellyfin", lambda: len(items("Movie")) == 2, 240)
    ok("a new download appears by itself", True)
    publish([movie, show])
    wait("the removal", lambda: synced()["movies"] == 1)
    wait("the film to leave Jellyfin", lambda: len(items("Movie")) == 1, 240)
    ok("a removed download disappears", True)

    def runtime():
        return next(x for x in items("Episode") if x["Path"].endswith("S01E01.strm")).get("RunTimeTicks", 0) / 1e7

    first = next(x for x in items("Episode") if x["Path"].endswith("S01E01.strm"))
    jf.api("/Items/%s/PlaybackInfo?userId=%s" % (first["Id"], jf.user), "POST", {})
    wait("the length of the episode", lambda: 59 < runtime() < 61)
    settings["ReadMediaInfo"] = True
    jf.api(path, "POST", settings)
    better = download(5, "torrent", "Pioneer.One.S01E01.1080p.WEB", [("Pioneer.One.S01E01.1080p.WEB.mkv", size * 2, "better.mkv")])
    publish([movie, show, better])
    wait("the better version", lambda: synced()["downloads"] == 3)

    def renewed():
        synced()
        return 29 < runtime() < 31

    wait("the length of the better version", renewed)
    ok("a better version replaces the media info too", True)
    settings["ReadMediaInfo"] = False
    jf.api(path, "POST", settings)
    publish([movie, show])
    wait("the first version again", lambda: synced()["downloads"] == 2)

    settings.update(IncludeTorrents=False, IncludeUsenet=False)
    jf.api(path, "POST", settings)
    report = wait("a sync with everything hidden", lambda: (lambda r: r if r and r["downloads"] == 0 else None)(synced()))
    ok("hiding everything empties the library", not os.path.exists(strm), report)
    settings.update(IncludeTorrents=True, IncludeUsenet=True)
    jf.api(path, "POST", settings)
    wait("everything to come back", lambda: synced()["movies"] == 1 and os.path.exists(strm))
    wait("the episodes to come back", lambda: len(items("Episode")) == 2, 240)

    publish([])
    time.sleep(1)
    report = wait("a sync of an empty account", synced)
    ok("an empty list keeps the library", report["removed"] == 0 and report["warnings"], report)
    publish([movie, show])

    for request in ({"Link": "magnet:?xt=urn:btih:0000"}, {"Link": "https://example.invalid/a.nzb"}, {"Link": "https://example.invalid/film.mkv"},
                    {"FileName": "a.torrent", "FileData": "ZDQ6aW5mb2Vl"}):
        jf.api("/TorBoxfin/Downloads", "POST", request)
    ok("something that is no link is refused", jf.raw("/TorBoxfin/Downloads", "POST", {"Link": "file:///etc/passwd"})[0] == 400)

    def running():
        synced()
        found = jf.api("/TorBoxfin/Downloads")
        return found if found["runningCount"] == 4 else None

    found = wait("the added downloads", running)
    ok("added downloads show with their progress", sorted(r["type"] for r in found["running"]) == ["Torrent", "Torrent", "Usenet", "WebDl"] and found["running"][0]["progress"] == 40, found)

    pack = download(4, "torrent", "Big.Pack.S01.720p", [("Big.Pack.S01E%02d.720p.mkv" % i, size, "video.mkv") for i in range(1, 26)])
    publish([movie, show, pack])
    wait("the large pack", lambda: synced()["episodes"] == 27)
    publish([movie, show])
    report = wait("the pack to vanish", lambda: (lambda r: r if r and r["episodes"] == 2 else None)(synced()))
    ok("a large removal is held back", report["heldBack"] == 50 and report["removed"] == 0, report)
    jf.api("/TorBoxfin/RemoveHeld", "POST")
    wait("the confirmed removal", lambda: (lambda s: s["lastSync"] and s["lastSync"]["heldBack"] == 0 and s["lastSync"])(status()))
    again = synced()
    ok("it is removed once confirmed", again["heldBack"] == 0 and again["removed"] == 0, again)

    manifest = os.path.join(config, "plugins", "configurations", "TorBoxfin", "manifest.json")
    os.remove(manifest)
    report = wait("a sync without manifest", lambda: (lambda r: r if r and r["movies"] == 1 else None)(synced()))
    ok("a lost manifest is recovered", not any(".strm" in w for w in report["warnings"]), report["warnings"])

    jf.api("/Library/VirtualFolders/Paths?refreshLibrary=true", "POST", {"Name": "Shows", "PathInfo": {"Path": "/links"}})

    def linked():
        return sorted((x for x in items("Episode") if x["Path"].startswith("/links/")), key=lambda x: x["Path"])

    def idle():
        return all(t["State"] == "Idle" for t in jf.api("/ScheduledTasks") if t["Key"] == "RefreshLibrary")

    wait("the linked episodes", lambda: len(linked()) == 2)
    wait("the library scan to finish", idle)
    first, second = linked()
    jf.api("/UserPlayedItems/%s?userId=%s" % (first["Id"], jf.user), "POST")
    jf.api("/Collections?name=Keep&ids=%s" % second["Id"], "POST")

    def members():
        collection = items("BoxSet")[0]
        return [m["Path"][-5:] for m in jf.api("/Items?userId=%s&ParentId=%s&Fields=Path" % (jf.user, collection["Id"]))["Items"]]

    def filled():
        if len(members()) == 1:
            return True
        # Jellyfin can drop the first member while it is still creating its collections library.
        jf.api("/Collections/%s/Items?ids=%s" % (items("BoxSet")[0]["Id"], second["Id"]), "POST")
        return False

    wait("the library scan to finish", idle)
    wait("the collection", filled)
    wait("the library scan to finish", idle)
    body = {"Folder": "/links", "Mount": "/mnt/torbox", "Apply": False}
    preview = jf.api("/TorBoxfin/Switch", "POST", body)
    ok("preview finds both links and changes nothing", preview["matched"] == 2 and os.path.islink(os.path.join(season, "Old Show S01E01.mkv")), preview)
    body["Apply"] = True
    done = jf.api("/TorBoxfin/Switch", "POST", body)
    ok("links become .strm files", done["matched"] == 2 and sorted(os.listdir(season))[0].endswith("E01.strm"), (done, os.listdir(season)))
    wait("the switched episodes", lambda: [x["Path"][-5:] for x in linked()] == [".strm", ".strm"])
    ok("watched marks stay", linked()[0]["UserData"]["Played"])
    time.sleep(10)
    ok("collections stay", members() == [".strm"], members())
    undone = jf.api("/TorBoxfin/Switch/Undo", "POST", {"Record": done["record"]})
    ok("undo puts the links back", undone["restored"] == 2 and os.path.islink(os.path.join(season, "Old Show S01E01.mkv")), undone)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--abi", choices=IMAGES, default="12")
    parser.add_argument("--plugin-dir", required=True)
    parser.add_argument("--keep", action="store_true", help="stop half way and leave the server running, to look at it")
    args = parser.parse_args()
    tag = "torboxfin-e2e-" + uuid.uuid4().hex[:8]
    work = tempfile.mkdtemp(prefix=tag)
    failed = True
    try:
        run(args.abi, os.path.abspath(args.plugin_dir), work, tag, args.keep)
        failed = False
        if args.keep:
            print("Kept %s-jf, %s-fake and %s" % (tag, tag, work), flush=True)
            os._exit(0)
        print("All end-to-end checks passed for Jellyfin " + args.abi)
    except Exception as error:
        if os.environ.get("GITHUB_ACTIONS"):
            print("::error title=End-to-end test, Jellyfin %s::%s" % (args.abi, str(error).replace("\n", " ")[:900]))
        raise
    finally:
        if failed:
            logs = subprocess.run(["docker", "logs", "--tail", "300", tag + "-jf"], capture_output=True, text=True).stdout
            print("\n".join(line for line in logs.splitlines() if "ERR" in line or "TorBoxfin" in line)[-6000:])
        for name in (tag + "-jf", tag + "-fake"):
            subprocess.run(["docker", "rm", "-f", name], capture_output=True)
        subprocess.run(["docker", "network", "rm", tag], capture_output=True)
        shutil.rmtree(work, ignore_errors=True)
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
