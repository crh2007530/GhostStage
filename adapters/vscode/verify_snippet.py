"""Install and read back a snippet-only VSIX in two disposable VS Code profiles."""

import argparse
import ctypes as ct
from ctypes import wintypes as wt
import json
import os
from pathlib import Path
import subprocess
from tempfile import mkdtemp
from zipfile import ZipFile


def foreground():
    user = ct.WinDLL("user32")
    user.GetForegroundWindow.restype = wt.HWND
    cursor = wt.POINT()
    user.GetCursorPos(ct.byref(cursor))
    return user.GetForegroundWindow(), cursor.x, cursor.y


def package(path):
    manifest = {"name": "gs-snippet-verify", "displayName": "GhostStage snippet verification",
                "publisher": "ghoststage-local", "version": "1.0.0", "engines": {"vscode": "^1.80.0"},
                "contributes": {"snippets": [{"language": "plaintext", "path": "./snippets.json"}]}}
    snippets = {"GhostStage": {"prefix": "gs-demo", "body": ["GhostStage snippet ready"]}}
    with ZipFile(path, "x") as archive:
        archive.writestr("extension/package.json", json.dumps(manifest))
        archive.writestr("extension/snippets.json", json.dumps(snippets))
        archive.writestr("[Content_Types].xml", '''<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="json" ContentType="application/json"/>
  <Default Extension="vsixmanifest" ContentType="text/xml"/>
</Types>''')
        archive.writestr("extension.vsixmanifest", '''<?xml version="1.0" encoding="utf-8"?>
<PackageManifest Version="2.0.0" xmlns="http://schemas.microsoft.com/developer/vsx-schema/2011">
  <Metadata><Identity Language="en-US" Id="gs-snippet-verify" Version="1.0.0" Publisher="ghoststage-local"/>
  <DisplayName>GhostStage snippet verification</DisplayName></Metadata>
  <Installation><InstallationTarget Id="Microsoft.VisualStudio.Code"/></Installation>
  <Dependencies/><Assets><Asset Type="Microsoft.VisualStudio.Code.Manifest" Path="extension/package.json" Addressable="true"/></Assets>
</PackageManifest>''')
    return snippets


def verify(install, output):
    code = install / "Code.exe"
    candidates = [install / "resources/app/out/cli.js", *install.glob("*/resources/app/out/cli.js")]
    scripts = [item for item in candidates if item.is_file()]
    if not code.is_file() or len(scripts) != 1:
        raise FileNotFoundError("Expected Code.exe and exactly one VS Code CLI entry point.")
    before = foreground()
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith("VSCODE_")}
    env["ELECTRON_RUN_AS_NODE"] = "1"
    run = Path(mkdtemp(prefix="vscode-native-", dir=output))
    extension = run / "ghoststage-local.gs-snippet-verify-1.0.0.vsix"
    snippets = package(extension)
    results = []
    for attempt in ("first", "replay"):
        extensions = run / attempt / "extensions"
        options = [str(code), str(scripts[0]), "--user-data-dir", str(run / attempt / "data"),
                   "--extensions-dir", str(extensions), "--disable-telemetry"]
        commands = (["--install-extension", str(extension)], ["--list-extensions", "--show-versions"])
        for command in commands:
            result = subprocess.run(options + command, env=env, encoding="utf-8", capture_output=True,
                                    timeout=30, creationflags=subprocess.CREATE_NO_WINDOW)
            if result.returncode != 0:
                raise RuntimeError(result.stdout + result.stderr)
        installed = result.stdout.splitlines()
        installed_files = list(extensions.glob("ghoststage-local.gs-snippet-verify-1.0.0*/snippets.json"))
        if "ghoststage-local.gs-snippet-verify@1.0.0" not in installed or len(installed_files) != 1 or \
                json.loads(installed_files[0].read_text(encoding="utf-8")) != snippets:
            raise RuntimeError("CLI listing or installed snippet content did not match the test VSIX.")
        results.append({"profile": attempt, "extensions": installed})
    return {"run": str(run), "results": results, "foregroundCursorUnchanged": foreground() == before}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("installation", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    print(json.dumps(verify(args.installation.resolve(strict=True), args.output.resolve(strict=True))))
