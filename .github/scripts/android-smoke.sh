#!/usr/bin/env bash
# Installs the APK on the running emulator, starts Klemme15, accepts the one-time notice and checks it stays up.
set -euo pipefail
adb install -r dist/*.apk
adb logcat -c
adb shell monkey -p com.krieten.klemme15 -c android.intent.category.LAUNCHER 1
sleep 45
adb exec-out screencap -p > screen-start.png
read -r w h < <(python3 -c "import struct;d=open('screen-start.png','rb').read(24);print(*struct.unpack('>II',d[16:24]))")
echo "screen ${w}x${h}"
# The notice's checkbox and Continue button (positions measured on a 640x320 screenshot).
adb shell input tap $((w * 123 / 640)) $((h * 277 / 320))
sleep 2
adb shell input tap $((w * 495 / 640)) $((h * 303 / 320))
sleep 8
adb exec-out screencap -p > screen-garage.png
adb logcat -d > logcat.txt
if ! adb shell pidof com.krieten.klemme15; then
  echo "::error::Klemme15 is not running"
  grep -iE "FATAL|AndroidRuntime|MonoDroid" logcat.txt | tail -80
  exit 1
fi
if grep -E "FATAL EXCEPTION|UNHANDLED EXCEPTION" logcat.txt; then echo "::error::Klemme15 crashed"; exit 1; fi
echo "Klemme15 is up"
