#!/usr/bin/env bash
set -euo pipefail
adb shell wm size 1080x1920
adb shell wm density 320
adb install "$RUNNER_TEMP/old.apk"
adb install -r "$RUNNER_TEMP/new.apk"
adb shell pm grant com.afrosoftware.desksync android.permission.POST_NOTIFICATIONS
adb shell mkdir -p /sdcard/Documents/DeskSyncQA
adb shell am start -n com.afrosoftware.desksync/crc64ebffa86cbaf1c271.MainActivity
for i in {1..45}; do
  adb shell uiautomator dump /sdcard/window.xml >/dev/null || true
  if adb shell cat /sdcard/window.xml | grep -q 'Choose what to sync'; then
    archive="$RUNNER_TEMP/syncthing-linux-amd64-v2.1.7.tar.gz"
    curl -fsSL https://github.com/syncthing/syncthing/releases/download/v2.1.7/syncthing-linux-amd64-v2.1.7.tar.gz -o "$archive"
    echo "2edc416e7ed136b7c858ed5f3f02a3b8316589605e54c380228ceea7acbf0142  $archive" | sha256sum -c -
    tar -xzf "$archive" -C "$RUNNER_TEMP"
    export DESKSYNC_TEST_ENGINE="$RUNNER_TEMP/syncthing-linux-amd64-v2.1.7/syncthing"
    python3 tests/android-transfer.py
    exit 0
  fi
  sleep 2
done
adb shell cat /sdcard/window.xml
adb logcat -d -s AndroidRuntime:E mono-rt:E
exit 1
