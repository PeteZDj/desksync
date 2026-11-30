"""Smoke-test pairing and device-to-phone transfer with disposable devices."""
import hashlib
import json
import os
import pathlib
import re
import subprocess
import tempfile
import time
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET


def adb(*args):
    return subprocess.check_output(["adb", *args], text=True).strip()


def ui():
    adb("shell", "uiautomator", "dump", "/sdcard/window.xml")
    return ET.fromstring(adb("shell", "cat", "/sdcard/window.xml"))


def control(label=None, kind=None):
    for node in ui().iter("node"):
        if label is not None and node.get("text", "").casefold() == label.casefold():
            return node
        if kind and node.get("class") == kind:
            return node
    raise RuntimeError("Control not found: " + str(label or kind))


def tap(node):
    left, top, right, bottom = map(int, re.findall(r"\d+", node.get("bounds")))
    adb("shell", "input", "tap", str((left + right) // 2), str((top + bottom) // 2))


def verify(root):
    engine = os.environ["DESKSYNC_TEST_ENGINE"]
    home = root / "engine"
    share = root / "share"
    share.mkdir()
    subprocess.run([engine, "generate", "--home", str(home), "--no-port-probing"], check=True, stdout=subprocess.DEVNULL)
    config = ET.parse(home / "config.xml")
    for folder in config.findall("folder"):
        config.getroot().remove(folder)
    config.find("gui/address").text = "127.0.0.1:15394"
    for tag in ["globalAnnounceEnabled", "localAnnounceEnabled", "relaysEnabled", "natEnabled","startBrowser"]:
        config.find("options/" + tag).text = "false"
    config.find("options/listenAddress").text = "tcp://127.0.0.1:0"
    config.write(home / "config.xml", encoding="utf-8")
    headers = {"X-API-Key":config.findtext("gui/apikey"), "Content-Type":"application/json"}

    def api(route, data=None):
        req = urllib.request.Request("http://127.0.0.1:15394/rest/" + route, headers=headers,
            data=None if data is None else json.dumps(data).encode(), method="GET" if data is None else "PUT")
        with urllib.request.urlopen(req, timeout=5) as response:
            result = response.read()
            return json.loads(result) if result else None

    child = subprocess.Popen([engine,"serve","--home",str(home),"--no-restart","--no-browser","--no-upgrade"],
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        for _ in range(30):
            try:
                host = api("system/status")["myID"]
                break
            except OSError:
                time.sleep(1)
        else:
            raise RuntimeError("Fixture peer did not start")
        folder_id = "desksync-android-qa"
        host_code = "desksync://pair?v=1&device="+host+"&folder="+folder_id+"&name=Fixture"
        tap(control(kind="android.widget.EditText"))
        # Quote for the adb shell so ampersands stay in the typed pairing URI.
        adb("shell", "input text '" + host_code + "'")
        adb("shell","input","keyevent","KEYCODE_BACK")
        tap(control("Join shared folder"))
        for _ in range(15):
            button=control("Copy phone pairing code")
            if button.get("enabled")=="true":
                break
            time.sleep(1)
        else:
            raise RuntimeError("Joining the test folder failed")
        tap(button)
        tap(control(kind="android.widget.EditText"))
        adb("shell","input","keyevent","KEYCODE_PASTE")
        phone_code=control(kind="android.widget.EditText").get("text","")
        phone=urllib.parse.parse_qs(urllib.parse.urlparse(phone_code).query)["device"][0]
        assert re.fullmatch(r"[A-Z2-7]{7}(-[A-Z2-7]{7}){7}",phone) and phone!=host
        adb("shell","input","keyevent","KEYCODE_BACK")
        adb("forward","tcp:15220","tcp:22000")
        peer=api("config/defaults/device")
        peer.update(deviceID=phone,name="Phone fixture",addresses=["tcp://127.0.0.1:15220"])
        api("config/devices",api("config/devices")+[peer])
        folder=api("config/defaults/folder")
        folder.update(id=folder_id,label="Android QA",path=str(share),devices=[{"deviceID":host},{"deviceID":phone}])
        api("config/folders",[folder])
        name="android-sync-proof.txt"
        (share/name).write_text("Paired DeskSync file transfer\n",encoding="utf-8")
        for _ in range(80):
            try:
                if api("system/connections")["connections"].get(phone,{}).get("connected"):
                    tap(control("View synced files"))
                    try:
                        control(name)
                        print("Native Android paired and received a file from its approved desktop peer.")
                        return
                    except RuntimeError:
                        tap(control("Close"))
            except (OSError, KeyError):
                pass
            time.sleep(2)
        raise RuntimeError("File did not appear on the phone")
    finally:
        child.terminate()
        child.wait(timeout=15)


with tempfile.TemporaryDirectory() as directory:
    verify(pathlib.Path(directory))
