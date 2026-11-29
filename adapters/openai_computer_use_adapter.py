"""
OpenAI GPT Computer Use -> GhostStage Zero-Hijack Adapter
Executes GPT Computer Use actions (screenshot, click, double_click, type, keypress, scroll, wait)
inside a GhostStage off-screen background window without ever stealing your mouse or focus.

Usage:
    from openai_computer_use_adapter import GhostStageComputerUse
    cu = GhostStageComputerUse(title_contains="记事本")
    shot_b64 = cu.screenshot()
    res = cu.execute_openai_action({"type": "click", "x": 120, "y": 80, "button": "left"})
"""

import json
import urllib.request


class GhostStageComputerUse:
    def __init__(self, hwnd=None, title_contains=None, base_url="http://127.0.0.1:18923", auto_stage=True):
        self.base_url = base_url.rstrip("/")
        self.hwnd = hwnd
        if self.hwnd is None and title_contains:
            self.hwnd = self._find_hwnd(title_contains)
        if self.hwnd is None:
            raise ValueError("Provide either hwnd or a matching title_contains.")
        if auto_stage:
            self._post("/stage", {"hwnd": self.hwnd})

    def _get(self, path):
        with urllib.request.urlopen(f"{self.base_url}{path}", timeout=15) as r:
            return json.loads(r.read().decode("utf-8"))

    def _post(self, path, payload):
        data = json.dumps(payload).encode("utf-8")
        req = urllib.request.Request(
            f"{self.base_url}{path}",
            data=data,
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=20) as r:
            return json.loads(r.read().decode("utf-8"))

    def _find_hwnd(self, needle):
        wins = self._get("/windows").get("windows", [])
        for w in wins:
            if needle.lower() in (w.get("title") or "").lower():
                return w["hwnd"]
        return None

    def screenshot(self):
        res = self._post("/computer-use", {"hwnd": self.hwnd, "action": "screenshot"})
        return res["screenshotBase64"]

    def execute_openai_action(self, action_obj, return_screenshot=True):
        """
        Accepts an OpenAI Responses API `computer_call.action` dict or object, e.g.:
          {"type": "click", "x": 200, "y": 150, "button": "left"}
          {"type": "type", "text": "hello"}
          {"type": "keypress", "keys": ["ENTER"]}
          {"type": "scroll", "x": 300, "y": 300, "scroll_y": 3}
        """
        if not isinstance(action_obj, dict):
            action_obj = action_obj.model_dump() if hasattr(action_obj, "model_dump") else dict(action_obj)

        action_type = action_obj.get("type") or action_obj.get("action") or "screenshot"
        payload = {
            "hwnd": self.hwnd,
            "action": action_type,
            "returnScreenshot": return_screenshot,
        }
        for key in ("x", "y", "button", "text", "keys", "scroll_x", "scroll_y"):
            if key in action_obj and action_obj[key] is not None:
                payload[key] = action_obj[key]

        return self._post("/computer-use", payload)

    def recall(self):
        return self._post("/recall", {"hwnd": self.hwnd, "activate": True})
