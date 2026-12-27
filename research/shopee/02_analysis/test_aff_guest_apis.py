"""Test Live sp_items and ranking_entry WITHOUT any login cookie using Unidbg AegisSignerTest."""
import json
from save_full_responses import call_live

pl = call_live("03_fullscreen_playlist", "POST", "/api/v1/full_screen/playlist", "", {"ctx_id": "test-123", "device_id": "test-device", "page_no": 1, "source": "content_merge_tab"})
items = pl.get("response_body", {}).get("data", {}).get("list", [])
if items:
    first = json.loads(items[0]["item"])
    sid = first["session_id"]
    uid = first["uid"]
    print(f"Testing guest access on session_id={sid}, host_uid={uid}")
    call_live("05_sp_items_guest", "GET", f"/api/v1/session/{sid}/sp_items", "limit=20&item_no=0&reverse=false&from_source=0")
    call_live("06_ranking_entry_guest", "GET", f"/api/v1/session/{sid}/ranking_entry", f"host_id={uid}")

