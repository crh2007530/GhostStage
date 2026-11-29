"""
DeepSeek Harness / Generic Callback Adapter for GhostStage.
Provides lightweight callback/tool functions so any agent harness can inspect and control
staged Windows apps silently in the background without stealing the user's mouse or focus.
"""

import json
import urllib.request


class GhostStageHarnessTools:
    def __init__(self, base_url="http://127.0.0.1:18923"):
        self.base_url = base_url.rstrip("/")

    def _call(self, method, path, payload=None):
        data = json.dumps(payload).encode("utf-8") if payload is not None else None
        headers = {"Content-Type": "application/json"} if data is not None else {}
        req = urllib.request.Request(f"{self.base_url}{path}", data=data, headers=headers, method=method)
        with urllib.request.urlopen(req, timeout=20) as r:
            return json.loads(r.read().decode("utf-8"))

    def list_windows(self):
        return self._call("GET", "/windows")

    def stage_window(self, hwnd=None, title_contains=None):
        body = {"hwnd": hwnd} if hwnd else {"titleContains": title_contains}
        return self._call("POST", "/stage", body)

    def inspect_uia(self, hwnd):
        return self._call("GET", f"/uia?hwnd={hwnd}")

    def computer_use(self, hwnd, action, **kwargs):
        body = {"hwnd": hwnd, "action": action, **kwargs}
        return self._call("POST", "/computer-use", body)

    def recall_window(self, hwnd):
        return self._call("POST", "/recall", {"hwnd": hwnd, "activate": True})

    def as_callback_dict(self):
        """Returns a dict of tool callbacks ready to register into harness/callback loops."""
        return {
            "ghost_list_windows": self.list_windows,
            "ghost_stage_window": self.stage_window,
            "ghost_inspect_uia": self.inspect_uia,
            "ghost_computer_use": self.computer_use,
            "ghost_recall_window": self.recall_window,
        }
