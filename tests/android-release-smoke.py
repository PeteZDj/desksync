"""Upgrade both production packages and exercise a signed store download."""
import os
import re
import subprocess
import time
from pathlib import Path
from xml.etree import ElementTree

packages = Path(os.environ["RUNNER_TEMP"])
suite = "com.afrosoftware.suite"
desksync = "com.afrosoftware.desksync"


def adb(*args):
    return subprocess.check_output(["adb", *args], text=True, timeout=110).strip()


def snapshot():
    adb("shell", "uiautomator", "dump", "/sdcard/release-smoke.xml")
    return ElementTree.fromstring(adb("shell", "cat", "/sdcard/release-smoke.xml"))


def find(predicate, seconds=60, scroll=False):
    deadline = time.monotonic() + seconds
    root = None
    while time.monotonic() < deadline:
        try:
            root = snapshot()
            node = next((node for node in root.iter("node") if predicate(node)), None)
            if node is not None:
                return node
        except (ElementTree.ParseError, subprocess.SubprocessError):
            pass
        if scroll and root is not None:
            area = next((n for n in root.iter("node") if n.get("class") == "android.widget.ScrollView"), None)
            if area is not None:
                x1, y1, x2, y2 = map(int, re.findall(r"\d+", area.get("bounds")))
                x = str((x1 + x2) // 2)
                adb("shell", "input", "swipe", x, str(y1 + (y2 - y1) * 4 // 5), x, str(y1 + (y2 - y1) // 4), "300")
        time.sleep(.5)
    raise AssertionError(f"Missing control. Last screen: {[n.get('text') for n in root.iter('node')] if root is not None else 'unavailable'}")


def text(node, value):
    return value.casefold() in node.get("text", "").casefold()


def click(node):
    x1, y1, x2, y2 = map(int, re.findall(r"\d+", node.get("bounds")))
    adb("shell", "input", "tap", str((x1 + x2) // 2), str((y1 + y2) // 2))


def upgrade(package, file, code):
    assert "Success" in adb("install", str(packages / (file + "-old.apk")))
    assert "Success" in adb("install", "-r", str(packages / (file + ".apk")))
    assert re.search(r"versionCode=" + str(code) + r"\b", adb("shell", "dumpsys", "package", package))


def launch(package):
    component = adb("shell", "cmd", "package", "resolve-activity", "--brief", "-a", "android.intent.action.MAIN",
                    "-c", "android.intent.category.LAUNCHER", package).splitlines()[-1]
    assert component.startswith(package + "/")
    adb("shell", "am", "start", "-W", "-n", component)


adb("shell", "wm", "size", "1080x2280")
adb("shell", "wm", "density", "300")
upgrade(desksync, "desksync", 3)
launch(desksync)
find(lambda n: text(n, "Continue with Google"))
click(find(lambda n: text(n, "Choose what syncs"), scroll=True))
find(lambda n: text(n, "Android folder only"))
adb("shell", "input", "keyevent", "KEYCODE_HOME")
upgrade(suite, "suite", 6)
launch(suite)
find(lambda n: text(n, "Apps for Android"))
click(find(lambda n: text(n, "Account")))
find(lambda n: text(n, "Open browser"))
click(find(lambda n: text(n, "Cancel")))
search = find(lambda n: n.get("class") == "android.widget.EditText")
click(search)
adb("shell", "input", "text", "ISPvu")
adb("shell", "input", "keyevent", "KEYCODE_ENTER")
if "mInputShown=true" in adb("shell", "dumpsys", "input_method"):
    adb("shell", "input", "keyevent", "KEYCODE_BACK")
find(lambda n: n.get("content-desc") == "Install ISPvu", scroll=True)
click(find(lambda n: text(n, "Download APK"), scroll=True))
find(lambda n: text(n, "APK saved in Downloads"), seconds=90, scroll=True)
adb("shell", "appops", "set", suite, "REQUEST_INSTALL_PACKAGES", "allow")
click(find(lambda n: n.get("content-desc") == "Install ISPvu", scroll=True))
click(find(lambda n: n.get("text", "").casefold() == "install" and
           n.get("package", "").startswith(("com.android.packageinstaller", "com.google.android.packageinstaller",
                                            "com.android.permissioncontroller", "com.google.android.permissioncontroller"))))
deadline = time.monotonic() + 50
while time.monotonic() < deadline:
    if "com.afrosoftware.ispvu" in adb("shell", "pm", "list", "packages", "com.afrosoftware.ispvu"):
        break
    time.sleep(1)
else:
    raise AssertionError("The Android installer did not install the verified APK.")
print("Passed in-place upgrades, account UI, signed catalog, saved APK and Android installer.")
