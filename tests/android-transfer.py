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


def wait_for(check, label, timeout=90):
    limit=time.monotonic()+timeout
    while time.monotonic()<limit:
        try:
            if check():
                print("PASS",label,flush=True)
                return
        except (RuntimeError, OSError, ET.ParseError, subprocess.CalledProcessError):
            pass
        time.sleep(1)
    raise RuntimeError(label+" timed out. Last screen: "+str([n.get("text") for n in ui().iter("node") if n.get("text")]))


def tap_when(label):
    deadline = time.monotonic() + 24
    for attempt in range(8):
        try:
            tap(control(label))
            return
        except RuntimeError:
            if time.monotonic() >= deadline:
                break
            start, end = (600, 1640) if attempt < 3 else (1640, 600)
            adb("shell", "input", "swipe", "540", str(start), "540", str(end), "360")
    raise RuntimeError("Control not visible: " + label)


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
        tap_when("Choose what syncs")
        tap_when("Android folder only")
        wait_for(lambda:control("Ready to pair") is not None,"First startup configures Android-only sync")
        tap_when("Link a phone folder")
        tap_when("DeskSyncQA")
        tap_when("Use this folder")
        tap_when("Allow")
        wait_for(lambda:any("1 linked phone items" in n.get("text","") for n in ui().iter("node")),"Persisted SAF folder grant")
        adb("shell","echo individual > /sdcard/Documents/DeskSync-single.txt")
        tap_when("Link a phone file")
        tap_when("DeskSync-single.txt")
        wait_for(lambda:any("2 linked phone items" in n.get("text","") for n in ui().iter("node")),"Persisted single document grant")
        tap_when("Join shared folder")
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
        selected=share/"Android"/"DeskSyncQA"
        selected.mkdir(parents=True,exist_ok=True)
        (share/"excluded-proof.txt").write_text("desktop only")
        device_dir="/sdcard/Documents/DeskSyncQA/"
        adb("shell","input","keyevent","KEYCODE_HOME")
        adb("shell","echo phone-created > "+device_dir+"phone.txt")
        def content(path):
            return path.read_text().strip() if path.exists() else None
        wait_for(lambda:content(selected/"phone.txt")=="phone-created","Phone creates file while app is in background",150)
        single=share/"Android"/"DeskSync-single.txt"
        wait_for(lambda:content(single)=="individual","Selected individual phone file reaches desktop")
        single.write_text("individual edit")
        wait_for(lambda:adb("shell","cat","/sdcard/Documents/DeskSync-single.txt")=="individual edit","Desktop changes reach individually linked file",120)
        (selected/"phone.txt").write_text("desktop edit")
        wait_for(lambda:adb("shell","cat",device_dir+"phone.txt")=="desktop edit","Desktop edit reaches original phone storage",120)
        (selected/"desktop.txt").write_text("from desktop")
        wait_for(lambda:adb("shell","cat",device_dir+"desktop.txt")=="from desktop","Desktop creates phone file",120)
        adb("shell","echo phone-edit > "+device_dir+"desktop.txt")
        wait_for(lambda:content(selected/"desktop.txt")=="phone-edit","Phone edit reaches desktop",120)
        adb("shell","rm",device_dir+"desktop.txt")
        wait_for(lambda:not (selected/"desktop.txt").exists(),"Phone deletion reaches desktop",120)
        (selected/"phone.txt").unlink()
        wait_for(lambda:adb("shell","if [ -e "+device_dir+"phone.txt ]; then echo yes; else echo no; fi")=="no","Desktop deletion reaches phone",120)
        adb("shell","am","force-stop","com.afrosoftware.desksync")
        adb("shell","am","start","-n","com.afrosoftware.desksync/crc64ebffa86cbaf1c271.MainActivity")
        wait_for(lambda:any("2 linked phone items" in n.get("text","") for n in ui().iter("node")),"Selection and link survive restart")
        wait_for(lambda:control("Join shared folder").get("enabled")=="true","Engine restarts")
        tap_when("View synced files")
        assert control("Android/") is not None
        assert all(n.get("text")!="excluded-proof.txt" for n in ui().iter("node"))
        print("PASS Excluded desktop file stays off Android",flush=True)
    finally:
        child.terminate()
        child.wait(timeout=15)


with tempfile.TemporaryDirectory() as directory:
    verify(pathlib.Path(directory))
