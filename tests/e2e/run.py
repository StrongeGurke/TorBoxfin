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


def run(abi, plugin_dir, work, tag):
    data, config, links, mount = (os.path.join(work, x) for x in ("data", "config", "links", "mount"))
    media = os.path.join(data, "media")
    plugin = os.path.join(config, "plugins", "TorBoxfin_1.0.0")
    for folder in (media, plugin, links, mount):
        os.makedirs(folder, exist_ok=True)
    shutil.copy(os.path.join(plugin_dir, "Jellyfin.Plugin.TorBoxfin.dll"), plugin)
    image = IMAGES[abi]

    docker("run", "--rm", "-v", media + ":/out", "--entrypoint", "/usr/lib/jellyfin-ffmpeg/ffmpeg", image,
           "-f", "lavfi", "-i", "testsrc=size=640x360:rate=24", "-f", "lavfi", "-i", "sine=frequency=440",
           "-t", "60", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "/out/video.mkv")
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
           "--tmpfs", "/cache:mode=1777", image)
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
    settings.update(MinVideoSizeMb=0, WriteFileTree=True, ReadMediaInfo=False, RefreshMinutes=1440)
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
    ok("players are told to ask the server", not info["SupportsDirectPlay"] and info["SupportsDirectStream"], info)
    ok("media info was read through the plugin", info.get("RunTimeTicks", 0) > 500000000, info.get("RunTimeTicks"))
    ok("the subtitle file is there", any(s["Type"] == "Subtitle" and s.get("IsExternal") for s in info["MediaStreams"]), info["MediaStreams"])

    stream = "/Videos/%s/stream?static=true&mediaSourceId=%s&api_key=%s" % (film["Id"], info["Id"], jf.token)
    for first, last in ((0, 999), (size // 2, size // 2 + 999), (size - 100, size - 1)):
        code, headers, body = jf.raw(stream, headers={"Range": "bytes=%d-%d" % (first, last)})
        ok("seeking to %d gives the original bytes" % first, code == 206 and body == video[first:last + 1], (code, len(body)))
    code, headers, _ = jf.raw(stream, "HEAD")
    ok("HEAD reports the size", code == 200 and int(headers["content-length"]) == size, headers)

    address = urllib.parse.urlsplit(info["Path"])
    signed = address.path + "?" + address.query
    code, headers, _ = jf.raw(signed, token=False)
    ok("the .strm address redirects to TorBox", code == 302 and "/cdn/" in headers["location"], (code, headers))
    ok("a changed signature is refused", jf.raw(signed[:-4] + "0000", token=False)[0] == 404)
    ok("downloading needs a login", jf.raw("/Items/%s/Download" % film["Id"], token=False)[0] == 401)
    ok("downloading gives the video", jf.raw("/Items/%s/Download" % film["Id"])[2] == video)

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
    args = parser.parse_args()
    tag = "torboxfin-e2e-" + uuid.uuid4().hex[:8]
    work = tempfile.mkdtemp(prefix=tag)
    failed = True
    try:
        run(args.abi, os.path.abspath(args.plugin_dir), work, tag)
        failed = False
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
