#!/usr/bin/env bash
set -euo pipefail
adb install "$RUNNER_TEMP/new.apk"
adb shell am start -n com.afrosoftware.desksync/crc64ebffa86cbaf1c271.MainActivity
for i in {1..45}; do
  adb shell uiautomator dump /sdcard/window.xml >/dev/null || true
  if adb shell cat /sdcard/window.xml | grep -q 'Ready to pair'; then echo "Native app and local sync engine ready"; exit 0; fi
  sleep 2
done
adb shell cat /sdcard/window.xml
adb logcat -d -s AndroidRuntime:E mono-rt:E
exit 1
