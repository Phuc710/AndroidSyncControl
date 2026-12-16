import zipfile, re

data = zipfile.ZipFile(r"tools\gadget_patch\splits_orig\split_dfpluginshopee7.apk").read("classes.dex")
strs = sorted(set(m.decode("ascii", errors="ignore") for m in re.findall(rb'[\x20-\x7e]{4,180}', data)))

kw = ("push_url", "push_param", "rtmp", "obs", "srt", "webrtc", "anchor/heartbeat", "no_host",
      "update_live_type", "create_session", "start_live", "host_config", "streamer",
      "stream_key", "live_type", "tx_live", "txlive", "pc_live", "creator", "external_push",
      "replay", "dashboard_polling", "items_check", "add_items")

print("=== DF7 STREAMER / PUSH / OBS / HEARTBEAT STRINGS ===")
for s in strs:
    sl = s.lower()
    if any(k in sl for k in kw):
        if len(s) < 160:
            print(" ", s)

